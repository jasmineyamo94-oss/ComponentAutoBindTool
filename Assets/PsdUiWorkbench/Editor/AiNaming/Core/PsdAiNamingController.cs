using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.AiNaming
{
    public sealed class PsdAiNamingController : IDisposable
    {
        private readonly PsdSession _session;
        private readonly Func<string, Sprite> _resolveSprite;
        private readonly IPsdAiNamingClient _client;
        private readonly IPsdAiPreviewProvider _previewProvider;
        private readonly Func<IReadOnlyDictionary<string, string>> _prefixRulesProvider;
        private readonly Func<string> _prefixRulesErrorProvider;
        private readonly Func<IReadOnlyDictionary<string, string>> _validationPrefixesProvider;
        private readonly Func<string> _validationPrefixesErrorProvider;
        private readonly bool _validationUsesRoleFallback;
        private string _validationPrefixesError = "";
        private string _prefixRulesError = "";
        private readonly List<PsdAiNamingRow> _rows = new List<PsdAiNamingRow>();
        private readonly IReadOnlyList<PsdAiNamingRow> _readOnlyRows;
        private readonly Dictionary<int, int> _draftOrder = new Dictionary<int, int>();
        private readonly Dictionary<int, DraftUndoChange> _draftUndoChanges = new Dictionary<int, DraftUndoChange>();
        private PsdAiNamingUndoState _draftUndoState;
        private int _draftStep, _nextDraftStep;

        private sealed class DraftUndoChange
        {
            public int PreviousStep;
            public PsdNodeNameState Before, After;
            public PsdAiNamingRow Removed;
        }
        private PsdAiNamingSettings _ownedSettings;
        private IEnumerator _operation;
        private IReadOnlyDictionary<int, string> _applyingNames;
        private HashSet<int> _applyingPins;
        private PsdAiRequestSettings _requestSettings;
        private bool _applyInvalidated, _ownApplyObserved;
        private PsdDocumentSnapshot _applyingDocument, _analysisDocument;
        private long _version, _pinsVersion, _nodeActivationVersion;
        private int _generation;
        private bool _disposed, _advancing, _completed, _clientReleased, _preparing;
        public event Action Changed;
        public IReadOnlyList<PsdAiNamingRow> Rows => _readOnlyRows;
        public string Status { get; private set; } = "选择节点后开始分析。";
        public string Error { get; private set; } = "";
        public bool IsBusy { get; private set; }
        public bool IsStale { get; private set; }
        public PsdAiNamingSettings Settings { get; private set; }
        public bool CanApplyAll => CanApplyContext && _rows.Any(row => row.HasSuggestion) &&
            _rows.Where(row => row.HasSuggestion).All(row => row.CanApply &&
                CanNameNode(row.LayerId) && !_session.IsNodeNamePinned(row.LayerId));
        public bool CanDiscard => !_disposed && !IsBusy && _applyingNames == null && _rows.Any(row => row.HasSuggestion);
        private bool CanApplyContext => !_disposed && !IsBusy && !IsStale && _completed &&
            _applyingNames == null && ReferenceEquals(_session.Document, _analysisDocument) &&
            _session.ContextVersion == _version;

        public PsdAiNamingController(PsdSession session, Func<string, Sprite> resolveSprite,
            PsdAiNamingSettings settings = null, IPsdAiNamingClient client = null, IPsdAiPreviewProvider previewProvider = null,
            Func<IReadOnlyDictionary<string, string>> prefixRulesProvider = null, Func<string> prefixRulesErrorProvider = null,
            Func<IReadOnlyDictionary<string, string>> validationPrefixesProvider = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _resolveSprite = resolveSprite ?? (_ => null);
            _client = client ?? new PsdAiNamingClient();
            _previewProvider = previewProvider ?? new PsdAiPreviewProvider();
            _prefixRulesProvider = prefixRulesProvider ?? PsdComponentPrefixRules.GetPrefixes;
            _prefixRulesErrorProvider = prefixRulesErrorProvider ??
                (prefixRulesProvider == null ? (Func<string>)(() => PsdComponentPrefixRules.LastError) : () => "");
            _validationPrefixesProvider = validationPrefixesProvider ?? prefixRulesProvider ?? PsdComponentPrefixRules.GetValidationPrefixes;
            _validationUsesRoleFallback = validationPrefixesProvider == null && prefixRulesProvider != null;
            _validationPrefixesErrorProvider = validationPrefixesProvider == null && prefixRulesProvider != null
                ? _prefixRulesErrorProvider
                : prefixRulesProvider == null && validationPrefixesProvider == null
                    ? (Func<string>)(() => PsdComponentPrefixRules.LastValidationError) : () => "";
            _readOnlyRows = _rows.AsReadOnly();
            SetSettings(settings);
            _session.ContextChanged += OnSessionContextChanged;
            Undo.undoRedoPerformed += RestoreDraftUndo;
            AssemblyReloadEvents.beforeAssemblyReload += Dispose;
            EditorApplication.quitting += Dispose;
        }
        public void SetSettings(PsdAiNamingSettings settings)
        {
            if (_disposed) return;
            Settings = settings != null ? settings : PsdAiNamingSettings.LoadDefault();
            if (Settings == null)
            {
                if (_ownedSettings == null)
                {
                    _ownedSettings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
                    _ownedSettings.hideFlags = HideFlags.HideAndDontSave;
                }
                Settings = _ownedSettings;
            }
            Changed?.Invoke();
        }
        public void Start(IReadOnlyList<int> selectedIds, bool includeDescendants)
        {
            if (_disposed) return;
            if (IsBusy || _preparing || _applyingNames != null)
            {
                Error = "已有命名任务正在进行，请等待完成或显式取消；不会重复发送请求。";
                Changed?.Invoke();
                return;
            }
            _preparing = true;
            try
            {
                StopOperation();
                ClearRows(); Error = ""; IsStale = false; _completed = false;
                var document = _session.Document;
                var names = _session.CaptureNames();
                _analysisDocument = document;
                RebaseContextVersion();
                var export = _session.CaptureExport();
                var prefabReuse = _session.CapturePrefabReuse();
                // 仅为 AI 派生排除范围，不写回用户的导出配置；预览与上下文消费同一快照。
                if (prefabReuse.References.Count > 0)
                    export = new PsdExportState(export.ExcludedLayerIds.Concat(prefabReuse.References.Keys));
                var targets = SelectTargets(document, selectedIds, includeDescendants, export, names, prefabReuse);
                if (targets.Count == 0)
                {
                    Fail("所选范围没有未固定且可导出的独立命名节点；预制体引用节点及其子树均跳过，不会发送 AI 请求。");
                    return;
                }
                IReadOnlyDictionary<string, string> prefixes;
                try
                {
                    prefixes = _prefixRulesProvider() ?? new Dictionary<string, string>();
                    _prefixRulesError = _prefixRulesErrorProvider() ?? "";
                }
                catch (Exception)
                {
                    prefixes = new Dictionary<string, string>();
                    _prefixRulesError = "组件推荐前缀规则不可用，请检查映射配置。";
                }
                IReadOnlyDictionary<string, string> validationPrefixes;
                try
                {
                    validationPrefixes = (_validationUsesRoleFallback ? prefixes : _validationPrefixesProvider()) ??
                        new Dictionary<string, string>();
                    _validationPrefixesError = _validationUsesRoleFallback ? _prefixRulesError :
                        _validationPrefixesErrorProvider() ?? "";
                }
                catch (Exception)
                {
                    validationPrefixes = new Dictionary<string, string>();
                    _validationPrefixesError = "名称前缀规则不可用，请检查映射配置。";
                }
                var settings = Settings.Snapshot(prefixes, validationPrefixes);
                _requestSettings = settings;
                if (settings.UseComponentPrefixes &&
                    (!string.IsNullOrEmpty(_prefixRulesError) || settings.ComponentPrefixes.Count == 0))
                {
                    Fail((string.IsNullOrEmpty(_prefixRulesError) ? "未配置有效组件命名前缀。" : _prefixRulesError) +
                        " 无法安全组合组件前缀，请修复映射后重新分析。");
                    return;
                }
                string validation = PsdAiModelCatalog.Validate(settings.Provider, settings.Model, settings.ReasoningEffort);
                if (validation != null) { Fail(validation); return; }
                // 真实客户端在任何 Sprite 解析或 GPU 操作之前检查本机凭据；普通替身不需要凭据。
                bool missingCredentials = _client is IPsdAiProviderPreflight providerPreflight
                    ? !providerPreflight.HasCredentialsFor(settings.Provider)
                    : _client is IPsdAiNamingPreflight preflight && !preflight.HasCredentials;
                if (missingCredentials)
                {
                    Fail("请先配置" + PsdAiModelCatalog.ProviderName(settings.Provider) + "本机 API Key 或 " +
                        PsdAiCredentials.EnvironmentVariable(settings.Provider) + "，再生成预览。");
                    return;
                }
                if (!ReferenceEquals(_session.Document, document) || _session.ContextVersion != _version)
                {
                    Invalidate();
                    return;
                }
                var visibility = _session.CaptureVisibility();
                var annotations = _session.CaptureAnnotations();
                // 导出状态与目标选择必须来自同一快照。
                int generation = _generation;
                _clientReleased = false;
                IsBusy = true;
                _preparing = false;
                Status = "正在按帧准备命名预览……";
                if (_previewProvider is IPsdAiIncrementalPreviewProvider incremental)
                {
                    _operation = PrepareAndAnalyze(incremental, document, targets, names, visibility, export,
                        annotations, settings, generation, prefabReuse);
                }
                else
                {
                    // 保留无图形同步替身边界；真实 GPU 提供器只走上面的按帧路径。
                    var previews = _previewProvider.Capture(document, targets.Select(n => n.Id).ToArray(), visibility, _resolveSprite);
                    if (!IsCurrent(generation)) return;
                    var operation = CreateAnalysis(document, targets, names, visibility, export, annotations,
                        settings, previews, generation, prefabReuse);
                    if (!IsCurrent(generation))
                    {
                        (operation as IDisposable)?.Dispose();
                        return;
                    }
                    _operation = operation ?? throw new InvalidOperationException();
                }
                EditorApplication.update += Advance;
            }
            catch (PsdAiNamingException failure)
            {
                // 只显示由固定错误码生成的安全提示，可注入依赖的任意异常文本仍不回显。
                Fail(failure.SafeMessage ?? "无法准备命名请求：选择必须为真实节点且不超过 60 个，正文不得超过 16 MiB。");
            }
            catch (Exception) { Fail("无法准备命名请求，请检查文档、预览和命名设置。"); }
            finally { _preparing = false; }
            Changed?.Invoke();
        }

        private bool IsCurrent(int generation) => !_disposed && IsBusy && !IsStale &&
            generation == _generation && ReferenceEquals(_session.Document, _analysisDocument) &&
            _session.ContextVersion == _version;

        private IEnumerator PrepareAndAnalyze(IPsdAiIncrementalPreviewProvider provider, PsdDocumentSnapshot document,
            IReadOnlyList<PsdNode> targets, PsdNodeNameState names, PsdVisibilityState visibility, PsdExportState export,
            PsdNodeAnnotationState annotations, PsdAiRequestSettings settings, int generation, PsdPrefabReuseState prefabReuse)
        {
            PsdAiPreviewResult previews = null;
            var ids = targets.Select(n => n.Id).ToArray();
            var capture = provider is IPsdAiExportAwarePreviewProvider aware
                ? aware.CaptureIncrementally(document, ids, visibility, export, _resolveSprite,
                    result => { if (IsCurrent(generation)) previews = result; })
                : provider.CaptureIncrementally(document, ids, visibility, _resolveSprite,
                    result => { if (IsCurrent(generation)) previews = result; });
            if (capture == null) throw new InvalidOperationException();
            try
            {
                while (capture.MoveNext()) yield return null;
            }
            finally { (capture as IDisposable)?.Dispose(); }
            if (!IsCurrent(generation)) yield break;
            if (previews == null) throw new InvalidOperationException();
            var analysis = CreateAnalysis(document, targets, names, visibility, export, annotations, settings, previews, generation, prefabReuse);
            if (analysis == null) throw new InvalidOperationException();
            try
            {
                while (IsCurrent(generation) && analysis.MoveNext()) yield return null;
            }
            finally { (analysis as IDisposable)?.Dispose(); }
        }

        private IEnumerator CreateAnalysis(PsdDocumentSnapshot document, IReadOnlyList<PsdNode> targets,
            PsdNodeNameState names, PsdVisibilityState visibility, PsdExportState export, PsdNodeAnnotationState annotations,
            PsdAiRequestSettings settings, PsdAiPreviewResult previews, int generation, PsdPrefabReuseState prefabReuse)
        {
            if (!IsCurrent(generation) || targets.Any(node => !CanNameNode(node.Id) || _session.IsNodeNamePinned(node.Id)))
                throw new InvalidOperationException();
            var hasPreview = new HashSet<int>(previews.PreviewIds);
            var snapshot = PsdAiContextBuilder.Build(document, names, visibility, export, annotations, targets, hasPreview, previews.Images, prefabReuse);
            foreach (var node in targets)
            {
                var row = new PsdAiNamingRow(node.Id, node.Name, names.Resolve(node), PathFor(document, node, names),
                    hasPreview.Contains(node.Id), hasSupportedText: snapshot.SupportedTmpLayerIds.Contains(node.Id),
                    prefixRules: settings.ValidationPrefixes);
                row.Changed += OnRowChanged;
                _draftOrder.Add(row.LayerId, _rows.Count);
                _rows.Add(row);
            }
            // 在创建请求之前检查 UTF8 字节限制，不依赖具体 client 是否执行检查。
            PsdAiProtocol.BuildBody(snapshot, settings);
            Status = "正在分析命名……";
            return _client.Analyze(snapshot, settings, suggestions => Complete(generation, suggestions));
        }
        private static IReadOnlyList<PsdNode> SelectTargets(PsdDocumentSnapshot document, IReadOnlyList<int> ids,
            bool descendants, PsdExportState export, PsdNodeNameState names, PsdPrefabReuseState prefabReuse)
        {
            if (document == null || ids == null || ids.Count == 0) throw new PsdAiNamingException("请先选择真实节点。");
            var selected = new HashSet<int>();
            foreach (int id in ids)
            {
                if (document.Find(id) == null) throw new PsdAiNamingException("不能分析虚拟根或不存在的节点。");
                selected.Add(id);
            }
            var result = new List<PsdNode>();
            foreach (var node in document.Nodes)
            {
                bool included = selected.Contains(node.Id);
                if (!included && descendants)
                    for (var parent = node.ParentId; parent.HasValue; parent = document.Find(parent.Value).ParentId)
                        if (selected.Contains(parent.Value)) { included = true; break; }
                if (included && export.Allows(document, node.Id) && !names.IsPinned(node.Id) &&
                    !prefabReuse.IsReplacedDescendant(document, node.Id)) result.Add(node);
                if (result.Count > 60) throw new PsdAiNamingException("最多分析 60 个节点。");
            }
            return result.AsReadOnly();
        }
        internal static string PathFor(PsdDocumentSnapshot document, PsdNode node, PsdNodeNameState names)
        {
            var parts = new List<string>();
            for (var current = node; current != null; current = current.ParentId.HasValue ? document.Find(current.ParentId.Value) : null)
                parts.Add(names.Resolve(current));
            parts.Reverse(); return string.Join("/", parts);
        }
        private void Advance()
        {
            if (!IsBusy || _disposed) return;
            if (_session.ContextVersion != _version) { Invalidate(); return; }
            try
            {
                _advancing = true;
                bool running = _operation.MoveNext();
                _advancing = false;
                if (_completed)
                {
                    StopOperation();
                    Changed?.Invoke();
                }
                else if (!running) Fail("命名服务未返回完整结果。");
            }
            catch (PsdAiNamingException failure)
            {
                _advancing = false;
                Fail(failure.SafeMessage ?? "命名请求失败、超时或响应格式无效。请检查凭据、模型和网络后手动重试。");
            }
            catch (Exception)
            {
                _advancing = false;
                Fail("命名请求失败、超时或响应格式无效。请检查凭据、模型和网络后手动重试。");
            }
        }
        private void Complete(int generation, IReadOnlyList<PsdAiSuggestion> suggestions)
        {
            if (_completed || !IsCurrent(generation) || _rows.Any(row => _session.IsNodeNamePinned(row.LayerId))) return;
            try
            {
                var known = new HashSet<string>(_rows.Select(r => Key(r.LayerId)), StringComparer.Ordinal);
                var byKey = new Dictionary<string, PsdAiSuggestion>(StringComparer.Ordinal);
                if (suggestions == null) throw new FormatException();
                foreach (var item in suggestions)
                {
                    if (item == null || !known.Contains(item.NodeKey) || byKey.ContainsKey(item.NodeKey) ||
                        !PsdAiProtocol.IsValidName(item.SuggestedName) || string.IsNullOrWhiteSpace(item.Reason))
                        throw new FormatException();
                    if (_requestSettings.UseComponentPrefixes
                        ? !PsdAiProtocol.IsValidComponentKind(item.ComponentKind) || !item.Confidence.HasValue ||
                          !Enum.IsDefined(typeof(PsdAiConfidence), item.Confidence.Value)
                        : item.ComponentKind != null || item.Confidence.HasValue)
                        throw new FormatException();
                    byKey.Add(item.NodeKey, item);
                }
                // 先构造整批完整名称，任意缺规则或无效角色均不发布部分建议。
                var finalNames = new Dictionary<int, string>();
                foreach (var row in _rows)
                {
                    if (!byKey.TryGetValue(Key(row.LayerId), out var item)) continue;
                    string name = item.SuggestedName;
                    if (_requestSettings.UseComponentPrefixes)
                        name = PsdComponentPrefixRules.Compose(name, item.ComponentKind, _requestSettings.ComponentPrefixes);
                    else if (PsdComponentPrefixRules.TrySplitName(row.CurrentName, _requestSettings.ValidationPrefixes,
                        out string prefixes, out _))
                        name = prefixes + "_" + name;
                    else if (MustPreserveUnknownPrefix(row))
                        name = row.CurrentName;
                    if (!MustPreserveUnknownPrefix(row) &&
                        !PsdAiProtocol.IsValidFinalName(name, _requestSettings.ValidationPrefixes)) throw new FormatException();
                    finalNames.Add(row.LayerId, name);
                }
                foreach (var row in _rows)
                {
                    row.Complete(byKey.TryGetValue(Key(row.LayerId), out var item) ? item : null,
                        finalNames.TryGetValue(row.LayerId, out var name) ? name : null);
                    if (item != null && MustPreserveUnknownPrefix(row))
                    {
                        row.NeedsReview = true;
                        row.Reason += " " + PrefixRulesWarning + " 无法识别旧前缀，已保留原名；请修复映射后重新分析。";
                    }
                }
                AddCrossBranchWarnings();
                _completed = true;
                Error = _rows.Any(MustPreserveUnknownPrefix) ? PrefixRulesWarning : _validationPrefixesError;
                Status = string.IsNullOrEmpty(Error)
                    ? "分析完成，请复核建议；应用保存名称，并按当前偏好自动固定。"
                    : "分析完成；名称前缀规则不可用，请修复映射后重新分析。";
                // 帧推进中只记录完成，由 Advance 释放请求并解除 busy 后再通知界面。
                if (!_advancing)
                {
                    StopOperation();
                    Changed?.Invoke();
                }
            }
            catch (Exception) { Fail("命名结果包含未知、重复节点或缺失字段。"); }
        }
        private string PrefixRulesWarning => string.IsNullOrEmpty(_validationPrefixesError) ? "名称前缀规则不可用。" : _validationPrefixesError;
        private bool MustPreserveUnknownPrefix(PsdAiNamingRow row) =>
            !_requestSettings.UseComponentPrefixes &&
            (!string.IsNullOrEmpty(_validationPrefixesError) || _requestSettings.ValidationPrefixes.Count == 0) &&
            row.CurrentName != null && row.CurrentName.Contains("_") &&
            !PsdComponentPrefixRules.TrySplitName(row.CurrentName, _requestSettings.ValidationPrefixes, out _, out _);
        private void AddCrossBranchWarnings()
        {
            var proposed = _rows.Where(r => r.CanApply).ToDictionary(r => r.LayerId, r => r.SuggestedName);
            foreach (var row in _rows.Where(r => r.CanApply))
            {
                var node = _session.Document.Find(row.LayerId);
                if (_session.Document.Nodes.Any(n => n.Id != row.LayerId && n.ParentId != node.ParentId &&
                    string.Equals(proposed.TryGetValue(n.Id, out var name) ? name : _session.GetNodeName(n.Id), row.SuggestedName, StringComparison.Ordinal)))
                {
                    row.NeedsReview = true;
                    if (!row.Reason.Contains("跨分支存在同名"))
                        row.Reason += " 跨分支存在同名，请复核语义。";
                }
            }
        }
        internal static string Key(int id) => "n" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public void StartWholeDocument()
        {
            var ids = _session.Document?.Nodes.Select(n => n.Id).ToArray();
            Start(ids, false);
        }

        public void Discard()
        {
            if (_disposed || IsBusy || _applyingNames != null || _rows.Count == 0) return;
            StopOperation();
            ClearRows();
            IsStale = false;
            _completed = false;
            Error = "";
            Status = "选择节点后开始分析。";
            Changed?.Invoke();
        }

        public bool DiscardNode(int id) => DiscardSuggestions(new[] { id }, undoable: true);
        public bool DiscardSubtree(int id) => DiscardSuggestions(GetSubtreeSuggestionIds(id));
        private bool DiscardSuggestions(IEnumerable<int> ids, bool undoable = false)
        {
            if (!CanDiscard) return false;
            var requested = new HashSet<int>(ids);
            var discarded = _rows.Where(row => row.HasSuggestion && requested.Contains(row.LayerId)).ToArray();
            if (discarded.Length == 0) return false;
            if (undoable && CanApplyContext)
            {
                var change = CaptureDraftUndo(discarded[0]);
                RegisterStandaloneDraftUndo(change, "PSD 工作台丢弃 AI 命名建议");
            }
            foreach (var row in discarded) row.Changed -= OnRowChanged;
            _rows.RemoveAll(row => row.HasSuggestion && requested.Contains(row.LayerId));
            _completed = _rows.Any(row => row.HasSuggestion);
            // 丢弃仅移除缓存；尤其不能将其他失效建议恢复为可应用状态。
            Status = IsStale ? "文档上下文已变化，请重新分析。" : "所选建议已丢弃，其余建议保留。";
            Changed?.Invoke();
            return true;
        }

        public IReadOnlyList<int> GetSubtreeSuggestionIds(int id)
        {
            var document = _session.Document;
            if (_disposed || document?.Find(id) == null) return Array.Empty<int>();
            var result = new List<int>();
            foreach (var row in _rows.Where(item => item.HasSuggestion))
                for (var node = document.Find(row.LayerId); node != null;
                    node = node.ParentId.HasValue ? document.Find(node.ParentId.Value) : null)
                    if (node.Id == id) { result.Add(row.LayerId); break; }
            return result.AsReadOnly();
        }

        public void SetSelection(bool selected)
        {
            if (_disposed) return;
            foreach (var row in _rows) row.Selected = selected && row.CanApply && !IsStale && !IsBusy;
            Changed?.Invoke();
        }
        private void OnRowChanged() => Changed?.Invoke();
        private void ClearRows()
        {
            foreach (var row in _rows) row.Changed -= OnRowChanged;
            _rows.Clear();
            _draftOrder.Clear();
            ResetDraftUndo();
        }

        private DraftUndoChange CaptureDraftUndo(PsdAiNamingRow row) => new DraftUndoChange
        {
            PreviousStep = _draftStep,
            Before = _session.CaptureNames(),
            Removed = row
        };

        private void RegisterDraftUndo(DraftUndoChange change, PsdNodeNameState after)
        {
            if (_draftUndoState == null)
            {
                _draftUndoState = ScriptableObject.CreateInstance<PsdAiNamingUndoState>();
                _draftUndoState.hideFlags = HideFlags.HideAndDontSave;
            }
            Undo.RegisterCompleteObjectUndo(_draftUndoState, Undo.GetCurrentGroupName());
            // 从较早的步骤产生新操作后，Unity 的旧 Redo 分支已被替换。
            foreach (int step in _draftUndoChanges.Keys.Where(step => step > _draftStep).ToArray())
                _draftUndoChanges.Remove(step);
            change.After = after;
            _draftStep = ++_nextDraftStep;
            _draftUndoChanges.Add(_draftStep, change);
            _draftUndoState.Step = _draftStep;
        }

        private void RegisterStandaloneDraftUndo(DraftUndoChange change, string name)
        {
            Undo.IncrementCurrentGroup();
            try
            {
                Undo.SetCurrentGroupName(name);
                RegisterDraftUndo(change, change.Before);
            }
            finally { Undo.IncrementCurrentGroup(); }
        }

        private void RestoreDraftUndo() => TryRestoreDraftUndo();

        private bool TryRestoreDraftUndo()
        {
            if (_disposed || _draftUndoState == null || _draftUndoState.Step == _draftStep ||
                _applyingNames != null || _preparing || IsBusy || IsStale ||
                !ReferenceEquals(_session.Document, _analysisDocument)) return false;
            int restoredStep = _draftUndoState.Step;
            bool undo = _draftUndoChanges.TryGetValue(_draftStep, out var change) && change.PreviousStep == restoredStep;
            if (!undo && (!_draftUndoChanges.TryGetValue(restoredStep, out change) || change.PreviousStep != _draftStep))
                return false;
            var expected = undo ? change.Before : change.After;
            // 名称和游标一起恢复。若仓库尚未发布名称，由随后的 ContextChanged 完成同步。
            long versionDelta = change.Before.Equals(change.After) ? 0 : 1;
            if (!_session.CaptureNames().Equals(expected) || _session.ContextVersion - _version != versionDelta)
                return false;
            if (undo)
            {
                var row = change.Removed;
                if (_rows.Any(item => item.LayerId == row.LayerId) || _session.IsNodeNamePinned(row.LayerId) ||
                    !CanNameNode(row.LayerId)) return false;
                int index = _rows.FindIndex(item => _draftOrder[item.LayerId] > _draftOrder[row.LayerId]);
                row.Changed += OnRowChanged;
                _rows.Insert(index < 0 ? _rows.Count : index, row);
            }
            else
            {
                if (_rows.Remove(change.Removed)) change.Removed.Changed -= OnRowChanged;
            }
            _draftStep = restoredStep;
            RebaseReview();
            _completed = _rows.Any(row => row.HasSuggestion);
            Error = "";
            Status = undo ? "已撤销所选节点的命名审核操作。" : "已重做所选节点的命名审核操作。";
            Changed?.Invoke();
            return true;
        }

        private void ForgetDraftUndo()
        {
            _draftUndoChanges.Clear();
            _draftStep = _draftUndoState != null ? _draftUndoState.Step : 0;
        }

        private void ResetDraftUndo()
        {
            if (_draftUndoState != null)
            {
                Undo.ClearUndo(_draftUndoState);
                UnityEngine.Object.DestroyImmediate(_draftUndoState);
                _draftUndoState = null;
            }
            ForgetDraftUndo();
            _nextDraftStep = 0;
        }

        private void RebaseContextVersion()
        {
            _version = _session.ContextVersion;
            _pinsVersion = _session.NamePinsVersion;
            _nodeActivationVersion = _session.NodeActivationVersion;
        }

        private void RebaseReview()
        {
            RebaseContextVersion();
            var names = _session.CaptureNames();
            foreach (var row in _rows)
            {
                var node = _session.Document.Find(row.LayerId);
                row.CurrentName = names.Resolve(node);
                row.Path = PathFor(_session.Document, node, names);
            }
        }
        private bool CanNameNode(int id)
        {
            var prefabReuse = _session.CapturePrefabReuse();
            return _session.CanPinNodeName(id) && !prefabReuse.References.ContainsKey(id) &&
                !prefabReuse.IsReplacedDescendant(_session.Document, id);
        }
        private void RemoveUnavailableRows()
        {
            foreach (var row in _rows.Where(row => !CanNameNode(row.LayerId) ||
                _session.IsNodeNamePinned(row.LayerId)).ToArray())
            {
                row.Changed -= OnRowChanged;
                _rows.Remove(row);
            }
        }

        public bool ApplySelected() => ApplyNodes(_rows.Where(row => row.Selected).Select(row => row.LayerId).ToArray());
        public bool ApplyNode(int id) => ApplyCandidates(new[] { id }, regularName: false, undoable: true);
        public bool ApplyAll() => ApplyNodes(_rows.Where(row => row.HasSuggestion).Select(row => row.LayerId).ToArray());
        public bool ApplySubtree(int id) => ApplyNodes(GetSubtreeSuggestionIds(id));
        public bool HasRegularNameOption(int id)
        {
            var row = _rows.FirstOrDefault(item => item.LayerId == id);
            return !_disposed && Settings.UseComponentPrefixes && row != null && row.HasSuggestion &&
                row.TryGetRegularName(out _);
        }
        public bool CanApplyRegularName(int id) => CanApplyContext && HasRegularNameOption(id) &&
            _rows.First(row => row.LayerId == id).CanApply && CanNameNode(id) &&
            !_session.IsNodeNamePinned(id);
        public bool ApplyRegularName(int id) => ApplyCandidates(new[] { id }, regularName: true, undoable: true);
        public bool ApplyNodes(IEnumerable<int> ids) => ApplyCandidates(ids, false);
        private bool ApplyCandidates(IEnumerable<int> ids, bool regularName, bool undoable = false)
        {
            if (_applyingNames != null) return false;
            if (!CanApplyContext)
            {
                if (!_disposed && _session.ContextVersion != _version) Invalidate();
                return false;
            }
            var requested = new HashSet<int>(ids ?? Enumerable.Empty<int>());
            var selected = _rows.Where(row => requested.Contains(row.LayerId)).ToArray();
            if (requested.Count == 0)
            {
                Error = "请先选择要应用的建议。"; Changed?.Invoke(); return false;
            }
            if (selected.Length != requested.Count ||
                (regularName && selected.Any(row => !HasRegularNameOption(row.LayerId))) ||
                selected.Any(row => !row.CanApply || !CanNameNode(row.LayerId) ||
                    _session.IsNodeNamePinned(row.LayerId)))
            {
                Error = "所选建议缺失或名称无效，请复核英文语义名及合法组件前缀。"; Changed?.Invoke(); return false;
            }
            AddCrossBranchWarnings();
            // 常规名使用独立候选批次，保存成功前后都不改写审核草稿。
            var batch = selected.ToDictionary(row => row.LayerId, row =>
                regularName && row.TryGetRegularName(out string semantic) ? semantic : row.SuggestedName);
            bool applied;
            var draftUndo = undoable ? CaptureDraftUndo(selected[0]) : null;
            bool pinAppliedNodes = Settings.AutoPinAfterApply;
            _applyingPins = new HashSet<int>(_session.CaptureNames().PinnedIds);
            if (pinAppliedNodes) _applyingPins.UnionWith(batch.Keys.Where(_session.CanPinNodeName));
            _applyingNames = batch;
            _applyingDocument = _session.Document;
            _applyInvalidated = false;
            _ownApplyObserved = false;
            try
            {
                applied = _session.SetNodeNames(batch, pinAppliedNodes,
                    draftUndo == null ? null : after => RegisterDraftUndo(draftUndo, after));
                // 无变化与保存失败均返回 false；名称及预期固定状态都相同才可消费草稿。
                if (!applied) applied = ReferenceEquals(_session.Document, _applyingDocument) &&
                    !_applyInvalidated && NamesMatch(batch) && PinsMatch();
            }
            catch (Exception) { applied = false; }
            finally
            {
                _applyingNames = null;
                _applyingPins = null;
                _applyingDocument = null;
            }
            if (!applied)
                Error = "整批应用失败：存在同级重名冲突或配置保存失败，建议已保留。";
            else
            {
                if (!_applyInvalidated && draftUndo != null && draftUndo.After == null &&
                    draftUndo.Before.Equals(_session.CaptureNames()))
                    RegisterStandaloneDraftUndo(draftUndo, "PSD 工作台确认 AI 命名建议");
                foreach (var row in selected) row.Changed -= OnRowChanged;
                _rows.RemoveAll(row => requested.Contains(row.LayerId));
                if (!_applyInvalidated)
                {
                    // 只对本控制器的原子命名提交重定基准，不容忍其他上下文变化。
                    RebaseReview();
                }
                IsStale = _applyInvalidated && _rows.Count > 0;
                Error = "";
                Status = IsStale ? "名称已保存；其余建议因外部上下文变化失效，请重新分析。" : "所选节点名称已保存，其余建议保留。";
                _completed = _rows.Count > 0;
            }
            Changed?.Invoke(); return applied;
        }
        private bool NamesMatch(IReadOnlyDictionary<int, string> names) =>
            names.All(pair => string.Equals(_session.GetNodeName(pair.Key), pair.Value, StringComparison.Ordinal));
        private bool PinsMatch() => _applyingPins != null &&
            _applyingPins.SetEquals(_session.CaptureNames().PinnedIds);
        public void Cancel()
        {
            if (_disposed) return;
            StopOperation();
            ForgetDraftUndo();
            foreach (var row in _rows) row.Invalidate();
            Status = "已取消命名分析。"; Error = "";
            Changed?.Invoke();
        }
        private void OnSessionContextChanged()
        {
            // 重入通知可能已经消费了外层变化；此时不能再把同一版本标为失效。
            if (_session.ContextVersion != _version) Invalidate();
        }

        public void Invalidate()
        {
            if (_disposed) return;
            // 最多延后一次由本控制器提交的同步通知；重入的外部变化仍必须失效。
            if (_applyingNames != null && !_ownApplyObserved && !_applyInvalidated &&
                ReferenceEquals(_session.Document, _applyingDocument) &&
                _session.ContextVersion == _version + 1 && NamesMatch(_applyingNames) && PinsMatch())
            {
                _ownApplyObserved = true;
                return;
            }
            if (TryRestoreDraftUndo()) return;
            // 已完成的草稿可跨节点激活变化保留；请求进行中、文档刷新及其他变化仍保守失效。
            long contextDelta = _session.ContextVersion - _version;
            long pinDelta = _session.NamePinsVersion - _pinsVersion;
            long activationDelta = _session.NodeActivationVersion - _nodeActivationVersion;
            if (_applyingNames == null && !_preparing && !IsBusy && !IsStale &&
                ReferenceEquals(_session.Document, _analysisDocument) && contextDelta > 0 &&
                contextDelta == pinDelta + activationDelta)
            {
                RebaseContextVersion();
                if (pinDelta > 0)
                {
                    RemoveUnavailableRows();
                    _completed = _rows.Any(row => row.HasSuggestion);
                    Status = "固定状态已更新，其余建议保留；取消固定不会恢复已移除的建议。";
                }
                Changed?.Invoke();
                return;
            }
            if (_applyingNames != null) _applyInvalidated = true;
            bool hadAnalysis = IsStale || IsBusy || _rows.Count > 0;
            ForgetDraftUndo();
            StopOperation();
            foreach (var row in _rows) row.Invalidate();
            RemoveUnavailableRows();
            IsStale = hadAnalysis;
            Error = "";
            Status = hadAnalysis ? "文档上下文已变化，请重新分析。" : "选择节点后开始分析。";
            Changed?.Invoke();
        }
        private void Fail(string error)
        {
            StopOperation();
            foreach (var row in _rows) row.Invalidate();
            Error = error; Status = "命名分析未完成。"; Changed?.Invoke();
        }
        private void StopOperation()
        {
            _generation++;
            EditorApplication.update -= Advance;
            var operation = _operation; _operation = null;
            bool active = IsBusy; IsBusy = false;
            try { (operation as IDisposable)?.Dispose(); }
            catch (Exception) { }
            if (active) ReleaseClient();
        }
        private void ReleaseClient()
        {
            if (_clientReleased) return;
            _clientReleased = true;
            try { _client.Dispose(); }
            catch (Exception) { }
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopOperation();
            ReleaseClient();
            foreach (var row in _rows) row.Invalidate();
            foreach (var row in _rows) row.Changed -= OnRowChanged;
            _session.ContextChanged -= OnSessionContextChanged;
            Undo.undoRedoPerformed -= RestoreDraftUndo;
            ResetDraftUndo();
            AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
            EditorApplication.quitting -= Dispose;
            if (_ownedSettings != null) UnityEngine.Object.DestroyImmediate(_ownedSettings);
            _ownedSettings = null;
            Changed = null;
        }
    }
}
