using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public sealed class PsdPrefabSyncWindow : EditorWindow
    {
        private const string LayoutPath = "Assets/PsdUiWorkbench/Editor/Presentation/PrefabSync/PsdPrefabSyncWindow.uxml";
        private const string ConfigFolder = "Assets/PsdUiWorkbench/Configs/PrefabSync/";
        private static readonly List<string> Filters = new List<string> { "全部差异", "仅冲突", "仅未建基线", "仅可提交", "包含一致" };
        private enum TreeTone { None, Source, Prefab, Change, Conflict, Unpaired, Pending }
        private static readonly string[] TreeTones = { "", "source", "prefab", "change", "conflict", "unpaired", "pending" };
        private PsdWorkbenchWindow _owner;
        private string _psdGuid, _versionGuid, _prefabPath, _recommendation;
        private string _exportTargetPath;
        private bool _openAssociationOnCreate;
        private Func<PsdDocumentSnapshot> _document;
        private Func<PsdPrefabPlan> _plan;
        private Func<string> _legacySuggestion;
        private Func<bool> _isCurrent;
        private Action _onAssociationChanged;
        private PsdPrefabSyncConfig _config;
        private PsdDocumentSnapshot _snapshot;
        private PsdPrefabPlan _currentPlan;
        private IReadOnlyList<PsdSyncEntry> _current = Array.Empty<PsdSyncEntry>();
        private IReadOnlyList<PsdSyncDifference> _differences = Array.Empty<PsdSyncDifference>();
        private PsdPrefabSyncSnapshotReader.HierarchyNode _hierarchy;
        private PsdDocumentSnapshot _effective;
        private PsdWorkbenchStructureState _structure;
        private StructureDraft _structureDraft;
        private PsdWorkbenchStructureOperation _detailOperation;
        private PsdWorkbenchStructurePreview _batchPreview;
        private PsdPrefabPlan _batchPlan;
        private IReadOnlyList<PsdSyncEntry> _previewEntries;
        private IReadOnlyList<PsdSyncDifference> _previewDifferences;
        private readonly Dictionary<string, (PsdPrefabSyncReviewDraft Field, string Reason)> _draftFields =
            new Dictionary<string, (PsdPrefabSyncReviewDraft, string)>();
        private readonly Dictionary<string, (PsdPrefabSyncReviewDraft Field, string Reason)> _reviewAgain =
            new Dictionary<string, (PsdPrefabSyncReviewDraft, string)>();
        private PsdWorkbenchStructurePreview _choicePreview;
        private PsdPrefabPlan _choicePlan;
        private string _structureDraftIssue;
        private int _appliedStructureCount;
        private IReadOnlyDictionary<int, PsdPrefabSyncPatcher.GroupPlan> _prefabGroups =
            new Dictionary<int, PsdPrefabSyncPatcher.GroupPlan>();
        private PsdPrefabSyncPatcher.GroupPlan _prefabGroup;
        private string _prefabGroupIssue;
        private readonly Dictionary<long, StructureDraft> _structureOptions = new Dictionary<long, StructureDraft>();
        private readonly Dictionary<long, PsdWorkbenchStructureOperation> _structureQueue = new Dictionary<long, PsdWorkbenchStructureOperation>();
        private readonly HashSet<(int, PsdSyncField)> _groupedFields = new HashSet<(int, PsdSyncField)>();
        private readonly HashSet<int> _queuedLayers = new HashSet<int>();
        private string _hierarchyStamp;
        private IReadOnlyDictionary<long, PsdPrefabButtonGroupRemap.Suggestion> _buttonOptions =
            new Dictionary<long, PsdPrefabButtonGroupRemap.Suggestion>();
        private readonly Dictionary<long, PsdPrefabButtonGroupRemap.Preview> _buttonPreviews =
            new Dictionary<long, PsdPrefabButtonGroupRemap.Preview>();
        private PsdPrefabButtonGroupRemap.Suggestion _buttonPending;
        private PsdPrefabButtonGroupRemap.Preview _buttonDraft;
        private AssetToken _buttonImageToken;

        private sealed class StructureDraft
        {
            public PsdPrefabSyncSnapshotReader.HierarchyNode Target;
            public int? ExistingGroup, Parent;
            public bool RootTarget, LogicalStretch;
            public PsdWorkbenchStructureOperation Quick;
            public string Reason;
            public readonly List<(string Name, string Path, string Reason, int? Id)> Choices =
                new List<(string, string, string, int?)>();
            public readonly List<(int Id, int Index)> Members = new List<(int, int)>();
            public int?[] ChildLayers, PrecedingSiblings, FollowingSiblings;
            public readonly HashSet<int> Selected = new HashSet<int>();
            public readonly List<int> Groups = new List<int>();
        }
        private bool _lostAllPairs;
        private IReadOnlyList<PsdSyncEntry> _missingPairs = Array.Empty<PsdSyncEntry>();
        private bool _repairLostPairsOnly;
        private int _prefabTopologyCount;
        private readonly HashSet<long> _scrollListWrappers = new HashSet<long>();
        private string _canvasContentIssue;
        private CompareTree _sourceTree, _prefabTree, _focusedTree;
        private CompareNode _focusedNode;
        private bool _linkingTrees;
        private bool _detailsOpen;
        private bool _detailsForApply;
        private sealed class PairDraft
        {
            public int LayerId;
            public long Original, Target;
            public bool Approved, ManuallySelected;
            public string Name, OriginalPath, Evidence;
        }
        private readonly List<PairDraft> _suggestions = new List<PairDraft>();
        private readonly Dictionary<long, PsdPrefabSyncSnapshotReader.HierarchyNode> _draftObjects =
            new Dictionary<long, PsdPrefabSyncSnapshotReader.HierarchyNode>();
        private IReadOnlyList<PsdSyncEntry> _retainedPairs = Array.Empty<PsdSyncEntry>();
        private PairDraft _treePick;
        private bool _repairingVersion;
        private readonly HashSet<string> _selected = new HashSet<string>();
        private readonly HashSet<string> _acknowledged = new HashSet<string>();
        private readonly Dictionary<string, bool> _equivalent = new Dictionary<string, bool>();
        private readonly HashSet<int> _visibleLayers = new HashSet<int>();
        private readonly List<string> _versionGuids = new List<string>();
        private ReviewToken _token, _associationToken;
        private int? _layerId;
        private bool _stale, _busy, _binding;
        private string _message = "";
        private IVisualElementScheduledItem _poll;

        public static PsdPrefabSyncWindow Open(PsdWorkbenchWindow owner, string psdGuid,
            Func<PsdDocumentSnapshot> document, Func<PsdPrefabPlan> plan, Func<string> legacySuggestion,
            Func<bool> isCurrent, Action onAssociationChanged)
        {
            var window = CreateInstance<PsdPrefabSyncWindow>();
            window._owner = owner;
            window._psdGuid = psdGuid?.ToLowerInvariant();
            window._document = document;
            window._plan = plan;
            window._legacySuggestion = legacySuggestion;
            window._isCurrent = isCurrent;
            window._onAssociationChanged = onAssociationChanged;
            window.titleContent = new GUIContent("审核主 Prefab");
            window.minSize = new Vector2(840, 650);
            window.Show();
            return window;
        }

        internal void SelectExportTarget(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (string.Equals(path, _prefabPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, _exportTargetPath, StringComparison.OrdinalIgnoreCase))
            {
                if (_stale) RefreshComparison();
                return;
            }
            _exportTargetPath = path;
            Q<ObjectField>("candidate")?.SetValueWithoutNotify(AssetDatabase.LoadAssetAtPath<GameObject>(path));
            RefreshComparison();
        }

        internal void OpenAssociation(string path)
        {
            if (!string.IsNullOrEmpty(path)) SelectExportTarget(path);
            else if (!string.IsNullOrEmpty(_prefabPath) && !IsPrefab(_prefabPath))
            {
                _exportTargetPath = null;
                RefreshComparison();
            }
            ShowAssociation(false);
        }

        private void ShowAssociation(bool repairOnly)
        {
            _repairLostPairsOnly = repairOnly;
            var panel = Q<Foldout>("association");
            if (panel == null) { _openAssociationOnCreate = true; return; }
            panel.RemoveFromClassList("sync-hidden");
            panel.value = true;
            CloseDetails();
        }

        private void OpenPairRepair()
        {
            ShowAssociation(true);
            ReadCandidate(_prefabPath);
        }

        public void CreateGUI()
        {
            _poll?.Pause();
            rootVisualElement.Clear();
            rootVisualElement.EnableInClassList("sync-dark", EditorGUIUtility.isProSkin);
            var layout = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(LayoutPath);
            if (layout == null)
            {
                rootVisualElement.Add(new Label("审核界面资源未导入，请等待导入后重新打开窗口。"));
                return;
            }
            layout.CloneTree(rootVisualElement);
            Q<ObjectField>("psdAsset").objectType = typeof(UnityEngine.Object);
            Q<ObjectField>("psdAsset").SetEnabled(false);
            Q<ObjectField>("primaryPrefab").objectType = typeof(GameObject);
            Q<ObjectField>("primaryPrefab").SetEnabled(false);
            var candidate = Q<ObjectField>("candidate");
            candidate.objectType = typeof(GameObject);
            candidate.allowSceneObjects = false;
            candidate.RegisterValueChangedCallback(_ => ClearSuggestions());
            Q<Button>("refresh").clicked += RefreshComparison;
            Q<Button>("recommend").clicked += UseRecommendation;
            Q<Button>("suggest").clicked += SuggestMapping;
            Q<Toggle>("makePrimary").RegisterValueChangedCallback(_ => UpdateActions());
            Q<Button>("openAssociation").clicked += () => ShowAssociation(false);
            Q<Button>("repair").clicked += OpenPairRepair;
            Q<Button>("openPairRepair").clicked += OpenPairRepair;
            Q<Button>("register").clicked += () => RegisterMapping(message =>
                EditorUtility.DisplayDialog("确认保存配对", message, "保存配对", "取消"));
            Q<Button>("discardPairs").clicked += () =>
            {
                ClearSuggestions();
                SetMessage("已丢弃配对草稿，未保存关联或字段基线。", false);
            };
            Q<Button>("apply").clicked += () =>
            {
                if (_prefabGroup != null) ApplyPrefabGroup();
                else ApplySelection(_ => true);
            };
            Q<Button>("keepStructureLocal").clicked += () =>
            {
                ClearStructureDraft();
                RefreshDraftPresentation();
            };
            Q<Button>("clearStructureQueue").clicked += () =>
            {
                if (_buttonPending != null) CancelButtonRemap();
                else UpdateStructureQueue(Array.Empty<PsdWorkbenchStructureOperation>());
            };
            Q<Button>("applyStructure").clicked += () =>
            {
                if (_buttonPending != null) { ApplyButtonRemap(); return; }
                if (_structureDraft != null && (_detailOperation == null || !StageStructure(_detailOperation))) return;
                ApplyStructure(_ => true);
            };
            var structureMode = Q<DropdownField>("structureMode");
            structureMode.choices = new List<string> { "接收所选结构", "组合两边结构" };
            structureMode.SetValueWithoutNotify(structureMode.choices[0]);
            structureMode.RegisterValueChangedCallback(_ => RecalculateStructure());
            Q<DropdownField>("structureGroup").RegisterValueChangedCallback(_ => RecalculateStructure());
            Q<Button>("cancel").clicked += Close;
            Q<Button>("selectSafe").clicked += SelectSafe;
            Q<Button>("closeDetails").clicked += CloseDetails;
            Q<Button>("clearPrefabPreview").clicked += () =>
            {
                _selected.Clear();
                _acknowledged.Clear();
                _reviewAgain.Clear();
                _prefabGroup = null;
                _prefabGroupIssue = null;
                RefreshDraftPresentation();
            };
            _sourceTree = CreateCompareTree("sourceTree");
            _prefabTree = CreateCompareTree("prefabTree");
            var projection = Q<DropdownField>("treeProjection");
            projection.choices = new List<string> { "按导出对齐", "真实层级" };
            projection.SetValueWithoutNotify(projection.choices[0]);
            projection.RegisterValueChangedCallback(_ =>
            {
                _treePick = null;
                RebuildProjection();
                RenderTrees();
                RenderDetails();
                UpdateActions();
            });
            Q<TextField>("search").RegisterValueChangedCallback(_ => { RenderTrees(); RenderDetails(); UpdateActions(); });
            var filter = Q<DropdownField>("filter");
            filter.choices = Filters;
            filter.SetValueWithoutNotify(Filters[0]);
            filter.RegisterValueChangedCallback(_ => { RenderTrees(); RenderDetails(); UpdateActions(); });
            Q<DropdownField>("version").RegisterValueChangedCallback(evt =>
            {
                if (_binding) return;
                int index = Q<DropdownField>("version").choices.IndexOf(evt.newValue);
                if (index < 0 || index >= _versionGuids.Count) return;
                SelectVersion(_versionGuids[index]);
            });
            _poll = rootVisualElement.schedule.Execute(CheckFreshness).Every(900);
            RefreshComparison();
            if (_openAssociationOnCreate)
            {
                ShowAssociation(false);
                _openAssociationOnCreate = false;
            }
        }


        private T Q<T>(string name) where T : VisualElement => rootVisualElement.Q<T>(name);
        private bool Connected()
        {
            try { return _owner != null && _document != null && _plan != null && _isCurrent != null && _isCurrent(); }
            catch { return false; }
        }

        private void OnDisable()
        {
            _poll?.Pause();
            ReleaseConfig();
        }

        private void ReleaseConfig()
        {
            if (_config != null && !EditorUtility.IsPersistent(_config)) DestroyImmediate(_config);
            _config = null;
        }

        private void RefreshComparison()
        {
            if (_busy || Q<Button>("apply") == null) return;
            CloseDetails();
            _selected.Clear();
            _acknowledged.Clear();
            _equivalent.Clear();
            _draftFields.Clear();
            _reviewAgain.Clear();
            _structureDraftIssue = null;
            _appliedStructureCount = 0;
            _prefabGroups = new Dictionary<int, PsdPrefabSyncPatcher.GroupPlan>();
            _prefabGroup = null;
            _prefabGroupIssue = null;
            _token = null;
            _buttonOptions = new Dictionary<long, PsdPrefabButtonGroupRemap.Suggestion>();
            _buttonPreviews.Clear();
            _buttonPending = null;
            _buttonDraft = null;
            _buttonImageToken = null;
            ClearStructureDraft();
            _structureOptions.Clear();
            _structureQueue.Clear();
            _groupedFields.Clear();
            _queuedLayers.Clear();
            _batchPreview = null;
            _batchPlan = null;
            _hierarchyStamp = null;
            _previewEntries = null;
            _previewDifferences = null;
            RenderDraftSummary();
            _effective = null;
            _structure = null;
            _stale = false;
            _current = Array.Empty<PsdSyncEntry>();
            _differences = Array.Empty<PsdSyncDifference>();
            _hierarchy = null;
            _lostAllPairs = false;
            _missingPairs = Array.Empty<PsdSyncEntry>();
            _repairLostPairsOnly = false;
            _prefabTopologyCount = 0;
            _scrollListWrappers.Clear();
            _canvasContentIssue = null;
            _sourceTree.Roots = _prefabTree.Roots = Array.Empty<CompareNode>();
            _focusedNode = null;
            _focusedTree = null;
            ClearSuggestions();
            ReleaseConfig();
            try
            {
                if (!Connected()) throw new InvalidOperationException("工作台连接已失效，请回到当前 PSD 的工作台重新打开审核窗口。");
                _snapshot = _document();
                bool fromOwner = ReferenceEquals(_owner.Session?.RawDocument, _snapshot);
                _effective = fromOwner ? _owner.Session.Document : _snapshot;
                _structure = fromOwner ? _owner.ActiveStructure : null;
                _currentPlan = _plan();
                RequireDocument(_snapshot, _currentPlan);
                _config = PsdPrefabSyncRepository.Load(_psdGuid);
                _recommendation = _legacySuggestion?.Invoke();
                BindHeader();
                var version = FindVersion(_config, _versionGuid);
                _prefabPath = version == null ? "" : AssetDatabase.GUIDToAssetPath(version.PrefabGuid);
                if (version != null && IsAvailableVersion(version))
                {
                    if (fromOwner) _currentPlan = _owner.PlanForVersion(_currentPlan, version);
                    _token = ReviewToken.Capture(this, _prefabPath);
                    var mappings = PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(version, _structure);
                    _current = PsdPrefabSyncSnapshotReader.Read(_snapshot, _currentPlan, _prefabPath, mappings,
                        version.ObjectsAtExport, version.ContentFileId);
                    _canvasContentIssue = PsdPrefabSyncSnapshotReader.CanvasContentIssue(_current);
                    var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(_current);
                    if (!_token.Matches(this, true, true)) throw new InvalidOperationException("比较期间文件或工作台发生变化，请重新读取。");
                    _lostAllPairs = PsdPrefabSyncSnapshotReader.HasLostAllPairs(_current);
                    // 复用本次比较快照，只提示已登记的持久配对；未配对源节点不是身份失效。
                    var registered = mappings.Where(entry => entry.FileId != 0)
                        .Select(entry => (entry.LayerId, entry.FileId)).ToHashSet();
                    _missingPairs = _current.Where(entry => entry.FileId != 0 && entry.Prefab == null &&
                        registered.Contains((entry.LayerId, entry.FileId))).ToArray();
                    if (!_lostAllPairs) _differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, _current, _structure, hierarchy, _effective);
                    _hierarchy = hierarchy;
                    if (!_lostAllPairs)
                    {
                        _scrollListWrappers.UnionWith(PsdPrefabSyncSnapshotReader.ScrollListWrapperIds(version, _current));
                        try { _prefabGroups = PsdPrefabSyncPatcher.PlanGroups(_current, _snapshot, _currentPlan).ToDictionary(group => group.LayerId); }
                        catch (InvalidOperationException exception)
                        {
                            if (!_token.Matches(this, true, true)) throw;
                            _prefabGroupIssue = "当前不能预览 Prefab 分组：" + exception.Message;
                        }
                    }
                    if (!_lostAllPairs) AnalyzeButtonRemaps(version);
                    if (CanStageStructure()) AnalyzeStructureOptions(version);
                    RebuildProjection();
                    if (!_layerId.HasValue || !_current.Any(entry => entry.LayerId == _layerId.Value))
                        _layerId = _differences.FirstOrDefault(d => d.Status != PsdSyncStatus.Consistent)?.LayerId
                            ?? _current.FirstOrDefault()?.LayerId;
                    SetMessage(_lostAllPairs ? "" : _differences.All(row => row.Status == PsdSyncStatus.Consistent) &&
                        _prefabTopologyCount == 0 && _canvasContentIssue == null
                        ? ""
                        : "先在节点行预览，再在目标列确认；预览不写入。", false);
                }
                else
                {
                    SetMessage(version != null
                        ? "当前审核记录的 Prefab 已缺失；未切换到其他版本。可从高级入口重新关联或明确选择其他可用记录。"
                        : string.IsNullOrEmpty(_exportTargetPath)
                            ? "尚无可读取的已登记主 Prefab。请从高级入口明确打开关联，先预览建议，再确认；不会自动建立基线。"
                            : "发现尚未关联的 Prefab：" + _exportTargetPath +
                              "\n请从高级入口打开关联并确认配对，不会自动改绑或建立基线。", false);
                }
                RenderIdentityWarning(version);
            }
            catch (Exception exception)
            {
                _stale = true;
                RenderIdentityWarning(null);
                SetMessage("读取失败：" + exception.Message, true);
            }
            RenderDraftSummary();
            RenderTrees();
            RenderDetails();
            UpdateActions();
        }

        private void RenderIdentityWarning(PsdPrefabSyncVersion version)
        {
            var warning = Q<VisualElement>("identityWarning");
            warning.EnableInClassList("sync-hidden", _missingPairs.Count == 0 || version == null);
            Q<Foldout>("identityDiagnostics").value = false;
            var history = Q<ScrollView>("identityHistory");
            history.Clear();
            Q<Label>("identityWarningText").text = _lostAllPairs
                ? "旧审核记录与当前 Prefab 对不上，暂不能判断内容差异。"
                : $"有 {_missingPairs.Count} 项原配对对象已找不到；可修复失效项，其他项目仍可审核。";
            if (_missingPairs.Count == 0 || version == null) return;
            var paths = version.ObjectsAtExport.Where(item => item != null).ToLookup(item => item.FileId);
            foreach (var pair in _missingPairs)
            {
                string path = paths[pair.FileId].FirstOrDefault()?.HierarchyPath;
                var label = new Label($"图层 {pair.LayerId} · 旧 fileID {pair.FileId}" + (string.IsNullOrEmpty(path) ? "" : " · " + path));
                label.AddToClassList("sync-note");
                history.Add(label);
            }
        }

        private void RequireDocument(PsdDocumentSnapshot document, PsdPrefabPlan plan)
        {
            if (document == null || plan == null || !string.Equals(document.AssetGuid, _psdGuid, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(plan.AssetGuid, _psdGuid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PSD 或导出计划已切换；不能使用旧工作台快照。");
        }

        private void BindHeader()
        {
            Q<ObjectField>("psdAsset").SetValueWithoutNotify(AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(_psdGuid)));
            string primaryPath = AssetDatabase.GUIDToAssetPath(_config?.PrimaryPrefabGuid ?? "");
            bool primaryMapped = FindVersion(_config, _config?.PrimaryPrefabGuid) != null;
            Q<Label>("primaryPath").text = IsPrefab(primaryPath)
                ? "主 Prefab：" + primaryPath + (primaryMapped ? "" : "（尚未登记审核映射）")
                : "主 Prefab 未登记或资源已缺失（不会自动改绑）";
            if (!IsPrefab(_recommendation) && IsPrefab(primaryPath)) _recommendation = primaryPath;
            var versions = (_config?.Versions ?? new List<PsdPrefabSyncVersion>()).Where(v => v != null).ToList();
            var available = versions.Where(IsAvailableVersion).ToList();
            _versionGuids.Clear();
            _versionGuids.AddRange(available.Select(v => v.PrefabGuid));
            if (!string.IsNullOrEmpty(_exportTargetPath))
            {
                string targetGuid = AssetDatabase.AssetPathToGUID(_exportTargetPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                _versionGuid = _versionGuids.FirstOrDefault(guid => SameGuid(guid, targetGuid));
                if (_versionGuid != null) _exportTargetPath = null;
                else
                {
                    _recommendation = _exportTargetPath;
                    var candidate = Q<ObjectField>("candidate");
                    if (candidate.value == null)
                        candidate.SetValueWithoutNotify(AssetDatabase.LoadAssetAtPath<GameObject>(_exportTargetPath));
                }
            }
            else if (string.IsNullOrEmpty(_versionGuid))
                _versionGuid = _config?.PrimaryPrefabGuid;
            // 主关联或当前记录缺失时保留其身份，绝不借可用列表顺序隐式回退。
            string selectedPath = AssetDatabase.GUIDToAssetPath(_versionGuid ?? "");
            bool selectedAvailable = available.Any(version => SameGuid(version.PrefabGuid, _versionGuid));
            Q<ObjectField>("primaryPrefab").SetValueWithoutNotify(selectedAvailable
                ? AssetDatabase.LoadAssetAtPath<GameObject>(selectedPath) : null);
            Q<ObjectField>("primaryPrefab").tooltip = selectedAvailable ? selectedPath : "当前记录不可读取；未自动切换。";
            string LabelFor(PsdPrefabSyncVersion version) =>
                (SameGuid(version.PrefabGuid, _config?.PrimaryPrefabGuid) ? "主 · " : "版本 · ") +
                AssetDatabase.GUIDToAssetPath(version.PrefabGuid);
            var field = Q<DropdownField>("version");
            var labels = available.Select(LabelFor).ToList();
            _binding = true;
            field.choices = labels;
            field.SetValueWithoutNotify(selectedAvailable ? labels[_versionGuids.FindIndex(guid => SameGuid(guid, _versionGuid))]
                : "当前记录不可读取（未切换）");
            field.EnableInClassList("sync-hidden", available.Count <= 1);
            _binding = false;
            var history = Q<ScrollView>("versionHistory");
            history.Clear();
            foreach (var version in versions)
            {
                if (IsAvailableVersion(version))
                {
                    string guid = version.PrefabGuid;
                    var button = new Button(() => SelectVersion(guid))
                    {
                        name = "reviewVersion_" + guid,
                        text = LabelFor(version) + (SameGuid(guid, _versionGuid) ? "（当前）" : " · 切换审核")
                    };
                    button.SetEnabled(!SameGuid(guid, _versionGuid));
                    history.Add(button);
                }
                else
                {
                    var missing = new Label((SameGuid(version.PrefabGuid, _config?.PrimaryPrefabGuid) ? "主 · " : "历史 · ") +
                        "缺失（不可比较）：" + version.PrefabGuid) { name = "missingVersion_" + version.PrefabGuid };
                    missing.AddToClassList("sync-note");
                    history.Add(missing);
                }
            }
            Q<Toggle>("makePrimary").SetValueWithoutNotify(!IsPrefab(primaryPath));
            Q<Label>("associationHint").text = "已有有效的配对保留。对失效项可定位或点选目标；勾选后才保存，只重置改配项的字段基线。"
                + (IsPrefab(_recommendation) ? "\n推荐候选：" + _recommendation : "\n未找到可确认的历史推荐，可手动选择已有 Prefab。");
        }

        private void SelectVersion(string guid)
        {
            if (_busy || !_versionGuids.Any(available => SameGuid(available, guid))) return;
            _exportTargetPath = null;
            _versionGuid = guid;
            Q<Foldout>("association").AddToClassList("sync-hidden");
            Q<Foldout>("association").value = false;
            RefreshComparison();
        }

        private static bool IsAvailableVersion(PsdPrefabSyncVersion version)
        {
            string path = AssetDatabase.GUIDToAssetPath(version.PrefabGuid ?? "");
            return IsPrefab(path) && SameGuid(version.PrefabGuid,
                AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
        }

        private static PsdPrefabSyncVersion FindVersion(PsdPrefabSyncConfig config, string guid)
            => config?.Versions?.FirstOrDefault(version => version != null && SameGuid(version.PrefabGuid, guid));
        private static bool SameGuid(string left, string right)
            => !string.IsNullOrEmpty(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        private static bool IsPrefab(string path)
            => !string.IsNullOrEmpty(path) && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                && AssetDatabase.LoadAssetAtPath<GameObject>(path) != null;

        private void UseRecommendation() => ReadCandidate(_recommendation);

        private void ReadCandidate(string path)
        {
            if (!Connected()) return;
            if (!IsPrefab(path)) { SetMessage("没有可用候选，请手动选择项目中的 Prefab 资产。", true); return; }
            Q<ObjectField>("candidate").SetValueWithoutNotify(AssetDatabase.LoadAssetAtPath<GameObject>(path));
            SuggestMapping();
        }

        private void ClearSuggestions()
        {
            _suggestions.Clear();
            _draftObjects.Clear();
            _retainedPairs = Array.Empty<PsdSyncEntry>();
            _treePick = null;
            _repairingVersion = false;
            _associationToken = null;
            Q<ScrollView>("mapping")?.Clear();
            UpdateActions();
        }

        private void SuggestMapping()
        {
            if (_busy) return;
            ClearSuggestions();
            try
            {
                if (!Connected()) throw new InvalidOperationException("工作台连接已失效。");
                var document = _document();
                var plan = _plan();
                RequireDocument(document, plan);
                string path = AssetDatabase.GetAssetPath(Q<ObjectField>("candidate").value);
                if (!IsPrefab(path)) throw new InvalidOperationException("请选择项目中的 .prefab 资产，不接受场景对象。");
                _associationToken = ReviewToken.Capture(this, path);
                var existing = FindVersion(_config, AssetDatabase.AssetPathToGUID(path));
                bool repairThisVersion = _repairLostPairsOnly && existing != null && SameGuid(existing.PrefabGuid, _versionGuid);
                plan = _owner.PlanForVersion(plan, existing);
                var proposed = PsdPrefabSyncSnapshotReader.Suggest(document, plan, path, existing);
                var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(proposed);
                var unsafePaths = new HashSet<string>(StringComparer.Ordinal);
                var scope = existing != null && existing.ContentFileId != 0
                    ? hierarchy.Children.SingleOrDefault(node => node.FileId == existing.ContentFileId) : null;
                var liveFiles = new HashSet<long>();
                void Collect(PsdPrefabSyncSnapshotReader.HierarchyNode node, bool safePath, bool inScope)
                {
                    safePath &= !node.Name.Contains("/");
                    inScope |= node == scope;
                    if (!safePath) unsafePaths.Add(node.Path);
                    if (node.FileId != 0)
                    {
                        liveFiles.Add(node.FileId);
                        if (inScope && node != scope) _draftObjects.Add(node.FileId, node);
                    }
                    foreach (var child in node.Children) Collect(child, safePath, inScope);
                }
                Collect(hierarchy, true, existing == null || existing.ContentFileId == 0);
                var oldEntries = existing?.Entries ?? new List<PsdSyncEntry>();
                _repairingVersion = existing != null;
                if (_repairingVersion) Q<Toggle>("makePrimary").SetValueWithoutNotify(false);
                _retainedPairs = oldEntries;
                var savedByLayer = oldEntries.ToDictionary(item => item.LayerId);
                var used = oldEntries.Where(item => item.FileId != 0 && liveFiles.Contains(item.FileId))
                    .Select(item => item.FileId).ToHashSet();
                var oldPaths = (existing?.ObjectsAtExport ?? new List<PsdSyncPrefabObject>()).Where(item => item != null)
                    .ToLookup(item => item.FileId, item => item.HierarchyPath);
                var uniquePaths = _draftObjects.Values.GroupBy(node => node.Path, StringComparer.Ordinal)
                    .Where(group => group.Count() == 1 && !unsafePaths.Contains(group.Key))
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                var structural = proposed.ToDictionary(entry => entry.LayerId);
                foreach (var planned in plan.Nodes)
                {
                    savedByLayer.TryGetValue(planned.Id, out var saved);
                    long original = saved?.FileId ?? 0;
                    if (repairThisVersion && original == 0) continue;
                    if (used.Contains(original)) continue;
                    var paths = oldPaths[original].Take(2).ToArray();
                    string oldPath = paths.Length == 1 ? paths[0] : null;
                    long pathMatch = oldPath != null && uniquePaths.TryGetValue(oldPath, out var historical) ? historical.FileId : 0;
                    long structureMatch = structural.TryGetValue(planned.Id, out var suggested) &&
                        _draftObjects.ContainsKey(suggested.FileId) && !unsafePaths.Contains(_draftObjects[suggested.FileId].Path)
                        ? suggested.FileId : 0;
                    bool disagreement = pathMatch != 0 && structureMatch != 0 && pathMatch != structureMatch;
                    long target = disagreement ? 0 : pathMatch != 0 ? pathMatch : structureMatch;
                    bool occupied = used.Contains(target);
                    _suggestions.Add(new PairDraft
                    {
                        LayerId = planned.Id, Name = planned.Name, Original = original, OriginalPath = oldPath,
                        Target = occupied ? 0 : target, Evidence = disagreement || occupied ? "候选冲突，需手选" :
                            pathMatch != 0 ? "唯一历史路径" : structureMatch != 0 ? "唯一逐级层级匹配" : "无可靠建议"
                    });
                }
                foreach (var group in _suggestions.Where(row => row.Target != 0).GroupBy(row => row.Target).Where(group => group.Count() > 1).ToArray())
                    foreach (var row in group) { row.Target = 0; row.Evidence = "候选冲突，需手选"; }
                if (!_associationToken.Matches(this, true, true)) throw new InvalidOperationException("读取建议期间上下文发生变化，请重新比较后再试。");
                RenderMapping();
                SetMessage($"保留 {used.Count} 项有效配对；{_suggestions.Count} 项待核对。仅保存勾选的改配项。", false);
            }
            catch (Exception exception) { ClearSuggestions(); SetMessage("建议读取失败：" + exception.Message, true); }
            UpdateActions();
        }

        private void RenderMapping()
        {
            var rows = Q<ScrollView>("mapping");
            rows.Clear();
            var options = _draftObjects.Values.OrderBy(node => node.Path, StringComparer.Ordinal).ToList();
            options.Insert(0, null);
            string Format(PsdPrefabSyncSnapshotReader.HierarchyNode node) => node?.Path ?? "未选目标（不保存）";
            bool canUseTree = IsReviewingPairTarget();
            foreach (var entry in _suggestions)
            {
                var row = new VisualElement { name = "pair_" + entry.LayerId };
                row.AddToClassList("sync-field");
                var title = new Label(entry.Name + " · " + entry.Evidence)
                {
                    tooltip = $"图层 ID：{entry.LayerId}\n原 fileID：{entry.Original}"
                };
                title.AddToClassList("sync-mapping-name");
                row.Add(title);
                var oldPath = new Label("原记录：" + (entry.OriginalPath ?? (entry.Original == 0 ? "未配对" : $"fileID {entry.Original}")));
                oldPath.AddToClassList("sync-note");
                row.Add(oldPath);
                var line = new VisualElement();
                line.AddToClassList("sync-line");
                var target = new PopupField<PsdPrefabSyncSnapshotReader.HierarchyNode>(options,
                    entry.Target == 0 ? 0 : options.FindIndex(node => node?.FileId == entry.Target),
                    Format, node => node == null ? Format(null) : Format(node) + $"  ·  fileID {node.FileId}");
                target.name = "pairTarget";
                target.AddToClassList("sync-grow");
                var accept = new Toggle("确认此项") { name = "approvePair" };
                accept.SetValueWithoutNotify(entry.Approved);
                accept.SetEnabled(entry.Target != 0);
                accept.RegisterValueChangedCallback(evt => { entry.Approved = evt.newValue; UpdateActions(); });
                target.RegisterValueChangedCallback(evt =>
                {
                    _treePick = null;
                    entry.Approved = false;
                    entry.Target = evt.newValue?.FileId ?? 0;
                    entry.ManuallySelected = true;
                    entry.Evidence = "手选";
                    title.text = entry.Name + " · " + entry.Evidence;
                    accept.SetValueWithoutNotify(false);
                    accept.SetEnabled(entry.Target != 0);
                    UpdateActions();
                });
                line.Add(target);
                if (canUseTree)
                {
                    line.Add(new Button(() => RevealPair(entry, false)) { text = "两侧定位" });
                    line.Add(new Button(() => RevealPair(entry, true)) { text = "在右树选" });
                }
                line.Add(accept);
                row.Add(line);
                rows.Add(row);
            }
        }

        private bool IsReviewingPairTarget() => _associationToken != null && _hierarchy != null && !_stale &&
            string.Equals(_associationToken.Prefab.Path, _prefabPath, StringComparison.OrdinalIgnoreCase);

        private void RevealPair(PairDraft entry, bool pick)
        {
            if (!IsReviewingPairTarget()) return;
            Q<DropdownField>("treeProjection").index = 1;
            Q<DropdownField>("filter").index = 4;
            Q<TextField>("search").value = "";
            _layerId = entry.LayerId;
            CloseDetails();
            _focusedNode = null;
            ShowSelection(_sourceTree, reveal: true);
            SelectTreeNode(_prefabTree, !pick && entry.Target != 0
                ? _prefabTree.VisibleNodes.Values.FirstOrDefault(node => node.AssetPath != null && node.FileId == entry.Target) : null, true);
            _treePick = pick ? entry : null;
            if (pick) SetMessage($"请在右树选择「{entry.Name}」的对应对象，选择后还需勾选确认。", false);
            RenderDetails();
        }

        private bool CanPromoteExistingCandidate() => !_repairLostPairsOnly && _repairingVersion &&
            !IsPrefab(AssetDatabase.GUIDToAssetPath(_config?.PrimaryPrefabGuid ?? "")) &&
            _retainedPairs.Any(row => row.FileId != 0 && _draftObjects.ContainsKey(row.FileId));

        private bool CanSaveDraft()
        {
            var selected = _suggestions.Where(row => row.Approved && row.Target != 0 && row.Target != row.Original).ToArray();
            if (selected.Length == 0)
                return CanPromoteExistingCandidate() && Q<Toggle>("makePrimary").value;
            var layers = selected.Select(row => row.LayerId).ToHashSet();
            var used = _retainedPairs.Where(row => !layers.Contains(row.LayerId) && row.FileId != 0)
                .Select(row => row.FileId).ToHashSet();
            return selected.All(row => used.Add(row.Target));
        }

        private bool CanStageStructure() => !_stale && !_busy && !_lostAllPairs && _token != null && _owner != null &&
            _owner.StructureProblem == null && ReferenceEquals(_snapshot, _owner.Session?.RawDocument);

        private void ClearStructureDraft()
        {
            _structureDraft = null;
            _detailOperation = null;
            _choicePreview = null;
            _choicePlan = null;
            var panel = Q<Foldout>("structurePanel");
            if (panel == null) return;
            panel.value = false;
            panel.AddToClassList("sync-hidden");
        }

        private void AnalyzeButtonRemaps(PsdPrefabSyncVersion version)
        {
            if (!(_current is PrefabSyncReadResult read)) return;
            _buttonImageToken = AssetToken.Capture(PsdImageSettingsRepository.GetConfigPath(_psdGuid));
            _buttonOptions = PsdPrefabButtonGroupRemap.Find(version, read, _effective, _currentPlan)
                .ToDictionary(item => item.Container);
            foreach (var choice in _buttonOptions.Values.Where(item => item.Recommended != 0))
                _buttonPreviews.Add(choice.Container, PreviewButtonRemap(choice, choice.Recommended));
            if (!_buttonImageToken.Matches(true))
                throw new InvalidOperationException("背景图片配置已变化，请重新读取。");
        }

        private PsdPrefabButtonGroupRemap.Preview PreviewButtonRemap(PsdPrefabButtonGroupRemap.Suggestion choice, long target)
        {
            if (_buttonPreviews.TryGetValue(choice.Container, out var preview) && preview.Target == target) return preview;
            var version = FindVersion(_config, _versionGuid);
            return PsdPrefabButtonGroupRemap.Build(choice, target, version, (PrefabSyncReadResult)_current,
                _snapshot, _effective, _currentPlan, _structure);
        }

        private void OpenButtonRemap(PsdPrefabButtonGroupRemap.Suggestion choice)
        {
            if (ReferenceEquals(_buttonPending, choice)) { CancelButtonRemap(); return; }
            if (_busy || _stale || _token == null || _treePick != null || choice.Choices.Count == 0) return;
            if (_buttonPending != null || _structureQueue.Count != 0 || _structureDraft != null)
            {
                SetMessage("先确认或取消左列已有的预览。", true);
                return;
            }
            try
            {
                if (!_token.Matches(this, true, true) || _buttonImageToken?.Matches(true) != true)
                    throw new InvalidOperationException("比较快照已过期，请重新读取。");
                _buttonDraft = choice.Recommended == 0 ? null : PreviewButtonRemap(choice, choice.Recommended);
                _buttonPending = choice;
                CloseDetails();
                RefreshDraftPresentation();
                if (_buttonDraft == null) SelectTreeNode(_prefabTree, null, false);
                SetMessage(_buttonDraft == null ? "请在右树选择标有「可选背景」的节点。" :
                    "左树已预览对应关系。确认只保存 Workbench 配对。", false);
            }
            catch (Exception exception) { SetMessage("无法预览配对：" + exception.Message, true); }
        }

        private void ChooseButtonBackground(CompareNode node)
        {
            if (!_buttonPending.Choices.ContainsKey(node.FileId))
            {
                SetMessage("请选择此按钮下标有「可选背景」的节点。", true);
                return;
            }
            try
            {
                if (_stale || !_token.Matches(this, true, true) || _buttonImageToken?.Matches(true) != true)
                    throw new InvalidOperationException("比较快照已过期，请重新读取。");
                _buttonDraft = PreviewButtonRemap(_buttonPending, node.FileId);
                RefreshDraftPresentation();
                SetMessage("左树已预览手选的背景。确认只保存 Workbench 配对。", false);
            }
            catch (Exception exception) { SetMessage("无法预览配对：" + exception.Message, true); }
        }

        private void CancelButtonRemap()
        {
            _buttonDraft = null;
            _buttonPending = null;
            RefreshDraftPresentation();
            SetMessage("已取消改配预览，未保存。", false);
        }

        private void ApplyButtonRemap()
        {
            if (_busy || _stale || _token == null || _buttonDraft == null) return;
            var draft = _buttonDraft;
            var token = _token;
            var imageToken = _buttonImageToken;
            var fields = _draftFields.ToArray();
            var acknowledged = _acknowledged.ToHashSet();
            var previousReview = _reviewAgain.ToArray();
            var pendingGroup = _prefabGroup;
            try
            {
                _busy = true;
                bool Current() => ReferenceEquals(draft, _buttonDraft) && ReferenceEquals(token, _token) &&
                    !_stale && token.Matches(this, true, true) && imageToken?.Matches(true) == true;
                PsdPrefabSyncRepository.CommitButtonGroupRemap(_psdGuid, draft, _snapshot, _effective,
                    _currentPlan, _structure, Current);
            }
            catch (Exception exception) { SetMessage("改配未保存：" + exception.Message, true); return; }
            finally { _busy = false; UpdateActions(); }
            NotifyAssociationChanged();
            RefreshComparison();
            if (!_stale)
            {
                var freshGroup = pendingGroup != null && _prefabGroups.TryGetValue(pendingGroup.LayerId, out var refreshed) &&
                    refreshed.ParentFileId == pendingGroup.ParentFileId && refreshed.Members.SequenceEqual(pendingGroup.Members)
                    ? refreshed : null;
                _prefabGroup = freshGroup;
                RestorePrefabDrafts(fields, acknowledged, previousReview);
            }
            SetMessage(_stale ? "改配已保存，但无法重新读取审核。请重新比较。" : "已保存按钮组的对应关系；未修改 Prefab 或 PSD。", _stale);
        }

        private bool ButtonOwnsLayer(int id)
            => _buttonOptions.Values.Any(choice => choice.Choices.Count != 0 && (choice.Group == id || choice.Members.Contains(id)));

        private IEnumerable<PsdSyncDifference> DisplayDifferences()
        {
            var projections = _buttonPreviews.Values.Where(item => item.Choice.Container != _buttonDraft?.Choice.Container)
                .Concat(_buttonDraft == null ? Array.Empty<PsdPrefabButtonGroupRemap.Preview>() : new[] { _buttonDraft }).ToArray();
            var projectedLayers = projections.SelectMany(item => item.Choice.Members.Append(item.Choice.Group)).ToHashSet();
            return _differences.Where(row => !projectedLayers.Contains(row.LayerId)).Concat(projections.SelectMany(item =>
                item.Differences.Where(row => row.LayerId == item.Choice.Group || item.Choice.Members.Contains(row.LayerId))));
        }

        private void AnalyzeStructureOptions(PsdPrefabSyncVersion version)
        {
            _hierarchyStamp = PsdPrefabSyncSnapshotReader.CaptureStructureIdentity(_hierarchy, version);
            var mapped = _current.Where(row => row.FileId != 0 && row.Prefab != null && row.Workbench != null)
                .ToDictionary(row => row.FileId, row => row.LayerId);
            var current = _current.ToDictionary(row => row.LayerId);
            var baseline = version.Entries.ToDictionary(row => row.LayerId);
            var history = (version.ObjectsAtExport ?? new List<PsdSyncPrefabObject>()).Where(item => item != null).ToLookup(item => item.FileId);
            long contentFileId = version.ContentFileId;
            if (contentFileId == 0 && _owner?.CanvasAliasId is int canvasAlias)
                contentFileId = _structure?.Groups.FirstOrDefault(group => group.Id == canvasAlias &&
                    SameGuid(group.PrefabGuid, version.PrefabGuid))?.FileId ?? 0;
            bool Historical(PsdPrefabSyncSnapshotReader.HierarchyNode node) => history[node.FileId].Any(item =>
                PsdPrefabSyncSnapshotReader.SameBelowShell(item.HierarchyPath, node.Path));
            bool LegacyWrapper(PsdPrefabSyncSnapshotReader.HierarchyNode node) => node.IsExportContent && Historical(node) &&
                !mapped.ContainsKey(node.FileId);
            var reuse = _currentPlan.PrefabReuse;
            bool IsReplaced(int id) => reuse.Sources.ContainsKey(id) || reuse.References.ContainsKey(id) || reuse.IsReplacedDescendant(_effective, id);
            int? Mapped(PsdPrefabSyncSnapshotReader.HierarchyNode node) =>
                mapped.TryGetValue(node.FileId, out int id) ? id : (int?)null;
            int? PairedGroup(PsdPrefabSyncSnapshotReader.HierarchyNode node) =>
                Mapped(node) is int id && _effective.Find(id)?.IsGroup == true && !IsReplaced(id) ? id : (int?)null;
            var plannedChildren = _currentPlan.Nodes.ToLookup(node => node.ParentId);
            bool HistoricalTextChild(PsdPrefabSyncSnapshotReader.HierarchyNode parent, PsdPrefabSyncSnapshotReader.HierarchyNode child) =>
                history[parent.FileId].Any(oldParent => history[child.FileId].Any(oldChild =>
                    oldParent.HierarchyPath?.EndsWith("/" + parent.Name, StringComparison.Ordinal) == true &&
                    oldChild.HierarchyPath == oldParent.HierarchyPath + "/" + child.Name));
            bool SafeSubtree(PsdPrefabSyncSnapshotReader.HierarchyNode node, int id)
            {
                var layer = _effective.Find(id);
                if (!node.SafeForStructure || layer == null || IsReplaced(id)) return false;
                if (node.Children.Count == 0) return !plannedChildren[id].Any();
                if (node.Children.Count == 1 && !Mapped(node.Children[0]).HasValue && node.IsPlainRect &&
                    layer.SourceKind == PsdLayerKind.Text && node.Children[0].HasCanonicalTextOffset &&
                    HistoricalTextChild(node, node.Children[0])) return true;
                if (!layer.IsGroup || !node.IsPlainRect) return false;
                var currentChildren = node.Children.Select(Mapped).ToHashSet();
                return plannedChildren[id].All(child => currentChildren.Contains(child.Id)) && node.Children.All(child =>
                    Mapped(child) is int childId && _effective.Find(childId)?.ParentId == id && SafeSubtree(child, childId));
            }

            var differences = _differences.Where(diff => (diff.Field == PsdSyncField.Parent || diff.Field == PsdSyncField.Order) &&
                diff.Status != PsdSyncStatus.Consistent).ToLookup(diff => diff.LayerId);
            var byParent = _effective.Nodes.ToLookup(node => node.ParentId);
            bool SourceParentChanged(int id) => !baseline.TryGetValue(id, out var before) ||
                before.Psd?.ParentId != current[id].Psd?.ParentId || before.Workbench?.ParentId != current[id].Workbench?.ParentId;

            void Visit(PsdPrefabSyncSnapshotReader.HierarchyNode node, PsdPrefabSyncSnapshotReader.HierarchyNode parent, int index, bool knownAncestors)
            {
                bool designatedContent = contentFileId != 0 && node.FileId == contentFileId;
                int? paired = PairedGroup(node);
                bool root = node == _hierarchy || LegacyWrapper(node) || designatedContent && !paired.HasValue;
                int? existing = root ? null : paired;
                int? parentId = parent == null ? null : PairedGroup(parent);
                bool newGroup = !root && !existing.HasValue && !Mapped(node).HasValue && !history.Contains(node.FileId);
                bool logicalStretch = node.IsLogicalRootStretch && (newGroup || _structure?.Groups.Any(group =>
                    SameGuid(group.PrefabGuid, _versionGuid) && group.FileId == node.FileId && group.Id == existing) == true);
                bool plain = node == _hierarchy || (node.SafeForStructure && node.IsPlainRect) || logicalStretch ||
                    designatedContent && node.IsLogicalRootStretch;
                var children = node.Children.Select(Mapped).ToArray();
                bool hasDirectDiff = children.Any(id => id.HasValue && differences[id.Value].Any());
                if (node.FileId != 0 && !_scrollListWrappers.Contains(node.FileId) && node.Children.Count != 0 &&
                    (newGroup || ((root || existing.HasValue) && hasDirectDiff)))
                {
                    var draft = new StructureDraft
                    {
                        Target = node, ExistingGroup = existing, Parent = parentId, RootTarget = root, ChildLayers = children,
                        LogicalStretch = logicalStretch,
                        PrecedingSiblings = parent?.Children.Take(index).Select(Mapped).ToArray() ?? Array.Empty<int?>(),
                        FollowingSiblings = parent?.Children.Skip(index + 1).Select(Mapped).ToArray() ?? Array.Empty<int?>()
                    };
                    _structureOptions.Add(node.FileId, draft);
                    if (!knownAncestors) draft.Reason = "上级容器未配对或不受支持，先处理上级。";
                    else if (!plain) draft.Reason = node.IsStretched
                        ? "拉伸容器不可采纳：只支持根下无布局驱动、无额外组件、四边零偏移的全拉伸容器。"
                        : "此容器不是普通居中分组，不能接收布局组件、组件包装或嵌套实例。";
                    else if (existing.HasValue && _effective.Find(existing.Value)?.ParentId != parentId)
                        draft.Reason = "此分组自身换了父级，请先在右树的上级处理移动。";
                    else
                    {
                        for (int i = 0; i < node.Children.Count; i++)
                        {
                            var child = node.Children[i];
                            int? id = children[i];
                            string reason = !id.HasValue ? "未配对" : !SafeSubtree(child, id.Value) ? "含不受支持的布局、组件或子树" :
                                !logicalStretch && !newGroup && !differences[id.Value].Any() ? "无待处理结构" : null;
                            if (reason == null) draft.Members.Add((id.Value, i));
                            draft.Choices.Add((child.Name, child.Path, reason, reason == null ? id : null));
                        }
                        var memberIds = draft.Members.Select(member => member.Id).ToHashSet();
                        var foreignParents = draft.Members.Select(member => _effective.Find(member.Id).ParentId)
                            .Where(id => id.HasValue && id != parentId && id != existing).Select(id => id.Value).Distinct().ToArray();
                        foreach (int group in foreignParents)
                            if (_snapshot.Find(group)?.IsGroup == true && byParent[group].All(child => memberIds.Contains(child.Id)))
                                draft.Groups.Add(group);
                        if (logicalStretch)
                        {
                            try
                            {
                                if (draft.Members.Count != node.Children.Count)
                                {
                                    var first = draft.Choices.First(choice => choice.Reason != null);
                                    throw new InvalidOperationException($"全拉伸容器不能部分采纳：「{first.Name}」{first.Reason}。");
                                }
                                if (foreignParents.Length > 1 || foreignParents.Length != draft.Groups.Count ||
                                    draft.Groups.Any(id => _effective.Find(id)?.ParentId != parentId && _effective.Find(id)?.ParentId != existing))
                                    throw new InvalidOperationException("全拉伸容器不能隐式拆散 PSD 分组；当前无法完整保留所涉及的分组。");
                                int? preserve = draft.Groups.Count == 1 ? draft.Groups[0] : null;
                                bool parentOnly = newGroup && !preserve.HasValue &&
                                    draft.Members.All(member => _effective.Find(member.Id)?.ParentId == parentId);
                                var operation = MakeStructureOperation(draft, draft.Members.Select(member => member.Id), preserve, parentOnly);
                                var options = new[] { operation };
                                var preview = PreviewBatch(options);
                                EnsurePreviewPlan(BuildStructurePlan(preview.Document), options);
                                draft.Quick = operation;
                            }
                            catch (InvalidOperationException exception)
                            {
                                draft.Reason = exception.Message;
                                draft.Members.Clear();
                            }
                        }
                        else if (draft.Members.Count == 0) draft.Reason = "没有可接收的已配对图层；请先查看成员或修复配对。";
                        else if (newGroup && draft.Members.Count == node.Children.Count && draft.Groups.Count == 0 &&
                            draft.Members.All(member => _effective.Find(member.Id)?.ParentId == parentId && !SourceParentChanged(member.Id)))
                        {
                            try
                            {
                                var quick = MakeStructureOperation(draft, draft.Members.Select(member => member.Id), null, true);
                                var preview = PreviewBatch(new[] { quick });
                                var plan = BuildStructurePlan(preview.Document);
                                EnsurePreviewPlan(plan);
                                if (!DrawOrder(_currentPlan).SequenceEqual(DrawOrder(plan)))
                                    throw new InvalidOperationException("接收此容器会改变绘制顺序，请先核对。");
                                draft.Quick = quick;
                                var receipt = preview.State.Receipts.Single(item => SameGuid(item.PrefabGuid, version.PrefabGuid));
                                foreach (int id in receipt.ParentLayerIds.Where(memberIds.Contains)) _groupedFields.Add((id, PsdSyncField.Parent));
                                foreach (int id in receipt.OrderLayerIds.Where(memberIds.Contains)) _groupedFields.Add((id, PsdSyncField.Order));
                                // 同级序号的连带变化仅在剩余已配对兄弟的完整相对顺序一致时归到容器。
                                var siblings = parent.Children.Where(sibling => sibling != node).Select(Mapped).ToArray();
                                int alias = preview.State.Groups.Single(group =>
                                    group.FileId == node.FileId && SameGuid(group.PrefabGuid, version.PrefabGuid)).Id;
                                var finalSiblings = plan.Nodes.Where(item => item.ParentId == parentId && item.Id != alias)
                                    .OrderBy(item => item.SiblingIndex).ToArray();
                                if (siblings.All(id => id.HasValue) && finalSiblings.Select(item => (int?)item.Id).SequenceEqual(siblings))
                                    foreach (var sibling in finalSiblings)
                                    {
                                        var values = current[sibling.Id];
                                        if (baseline.TryGetValue(sibling.Id, out var before) &&
                                            differences[sibling.Id].Any(diff => diff.Field == PsdSyncField.Order && diff.Status == PsdSyncStatus.PrefabOnly) &&
                                            before.Psd?.Order == values.Psd?.Order && before.Workbench?.Order == values.Workbench?.Order &&
                                            !SourceParentChanged(sibling.Id) && sibling.SiblingIndex == values.Prefab?.Order)
                                            _groupedFields.Add((sibling.Id, PsdSyncField.Order));
                                    }
                            }
                            catch (InvalidOperationException exception) { draft.Reason = exception.Message; }
                        }
                    }
                }
                for (int i = 0; i < node.Children.Count; i++)
                    if (node != _hierarchy || version.ContentFileId == 0 || node.Children[i].FileId == version.ContentFileId)
                        Visit(node.Children[i], node, i, knownAncestors && plain && (root || existing.HasValue));
            }
            Visit(_hierarchy, null, 0, true);
            foreach (long fileId in _structureOptions.Keys.ToArray())
            {
                var draft = _structureOptions[fileId];
                if (((draft.RootTarget || draft.ExistingGroup.HasValue) && draft.ChildLayers.All(id =>
                        !id.HasValue || differences[id.Value].All(IsGroupedDifference))) ||
                    fileId == contentFileId && draft.Members.Count == 0)
                    _structureOptions.Remove(fileId);
            }
        }

        private static PsdWorkbenchStructureOperation MakeStructureOperation(StructureDraft draft, IEnumerable<int> members,
            int? preserve, bool parentOnly = false) => new PsdWorkbenchStructureOperation(draft.Target.FileId, draft.Target.Name,
                draft.Parent, draft.ExistingGroup, draft.RootTarget, draft.ChildLayers, draft.PrecedingSiblings,
                members.ToArray(), preserve, parentOnly, draft.FollowingSiblings, draft.LogicalStretch);

        private void OpenStructureOption(StructureDraft draft)
        {
            if (!CanStageStructure()) return;
            if (_buttonPending != null) { SetMessage("先确认或取消按钮改配预览。", true); return; }
            if (!RequireCurrentStructure()) return;
            if (_structureQueue.ContainsKey(draft.Target.FileId)) { RemoveStructure(draft.Target.FileId); return; }
            if (draft.Quick != null) { StageStructure(draft.Quick); return; }
            ClearStructureDraft();
            _structureDraft = draft;
            draft.Selected.Clear();
            if (draft.LogicalStretch) draft.Selected.UnionWith(draft.Members.Select(member => member.Id));
            Q<Label>("structureHint").text = $"目标：{draft.Target.Path}。只接收层级，不复制组件或坐标。" +
                (draft.LogicalStretch ? " 全拉伸容器只作为 Workbench 逻辑分组，不复制锚点；须完整采纳。" : "") +
                (draft.Reason == null ? "" : " " + draft.Reason);
            var ui = Q<ScrollView>("structureMembers");
            ui.Clear();
            foreach (var choice in draft.Choices)
            {
                if (!choice.Id.HasValue)
                {
                    ui.Add(new Label(choice.Name + " · " + choice.Reason) { tooltip = choice.Path });
                    continue;
                }
                int id = choice.Id.Value;
                var check = new Toggle(choice.Name) { tooltip = choice.Path, name = "structureMember", userData = id };
                check.RegisterValueChangedCallback(evt =>
                {
                    if (evt.newValue) draft.Selected.Add(id); else draft.Selected.Remove(id);
                    RecalculateStructure();
                });
                ui.Add(check);
            }
            var groups = Q<DropdownField>("structureGroup");
            groups.choices = new[] { "请选择完整 PSD 分组" }.Concat(draft.Groups.Select(id => $"{StructurePath(_effective, id)}（{id}）")).ToList();
            groups.SetValueWithoutNotify(groups.choices[0]);
            var mode = Q<DropdownField>("structureMode");
            mode.SetValueWithoutNotify(mode.choices[draft.Groups.Count == 0 ? 0 : 1]);
            mode.SetEnabled(draft.Groups.Count > 0 && !draft.LogicalStretch);
            var panel = Q<Foldout>("structurePanel");
            panel.RemoveFromClassList("sync-hidden");
            panel.value = true;
            RecalculateStructure();
        }

        private static string StructurePath(PsdDocumentSnapshot document, int id)
        {
            var path = new Stack<string>();
            for (var node = document.Find(id); node != null; node = node.ParentId.HasValue ? document.Find(node.ParentId.Value) : null)
                path.Push(node.Name);
            return path.Count == 0 ? "（尚不存在）" : string.Join("/", path);
        }

        private bool RequireCurrentStructure()
        {
            if (CanStageStructure() && _token.Matches(this, true, true)) return true;
            SetMessage("结构快照已过期，请重新读取比较；未写入任何资产。", true);
            return false;
        }

        private PsdWorkbenchStructurePreview PreviewBatch(IReadOnlyList<PsdWorkbenchStructureOperation> operations) =>
            PsdWorkbenchStructureBatch.Preview(_snapshot, _structure, _versionGuid, _hierarchyStamp, operations,
                receipt => PsdPrefabSyncSnapshotReader.CanUseStructureReceipt(_hierarchy, _structure, receipt));

        private PsdPrefabPlan BuildStructurePlan(PsdDocumentSnapshot document)
        {
            var plan = _owner.BuildWorkbenchPrefabPlan(document);
            return _owner.PlanForVersion(plan, FindVersion(_config, _versionGuid));
        }

        private static IEnumerable<int> DrawOrder(PsdPrefabPlan plan) => plan.Nodes.Where(node =>
            node.IsImage || plan.PrefabReuse.References.ContainsKey(node.Id)).Select(node => node.Id);

        private void EnsurePreviewPlan(PsdPrefabPlan plan, IReadOnlyList<PsdWorkbenchStructureOperation> operations = null)
        {
            if (_currentPlan.Nodes.Select(node => (node.Id, node.ParentId, node.SiblingIndex))
                .SequenceEqual(plan.Nodes.Select(node => (node.Id, node.ParentId, node.SiblingIndex))))
                throw new InvalidOperationException("所选结构不会改变当前导出计划，无需写入。");
            if (!DrawOrder(_currentPlan).ToHashSet().SetEquals(DrawOrder(plan)))
                throw new InvalidOperationException("操作会改变可导出图层的范围，请核对上级的排除和复用设置。");
            if (operations != null && operations.Any(operation => operation.RequireEquivalentLayout))
                PsdWorkbenchStructureBatch.EnsureEquivalentExportLayout(_currentPlan, plan);
        }

        private IEnumerable<string> DescribeDrawing(PsdWorkbenchStructurePreview preview, PsdPrefabPlan plan)
        {
            var before = DrawOrder(_currentPlan).Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
            var after = DrawOrder(plan).ToArray();
            bool changed = after.Where((id, i) => before[id] != i).Any();
            yield return changed ? "绘制顺序有变化（后绘制项在上方）：" : "可导出内容绘制顺序不变。";
            if (!changed) yield break;
            for (int i = 0; i < after.Length; i++)
                if (before[after[i]] != i)
                    yield return $"  {before[after[i]] + 1} → {i + 1}：{StructurePath(preview.Document, after[i])}";
        }

        private static Label StructureNote(string text)
        {
            var label = new Label(text) { tooltip = text };
            label.AddToClassList("sync-note");
            return label;
        }

        private void RecalculateStructure()
        {
            var draft = _structureDraft;
            if (draft == null) return;
            _detailOperation = null;
            _choicePreview = null;
            _choicePlan = null;
            var ui = Q<ScrollView>("structureResult");
            ui.Clear();
            bool combine = Q<DropdownField>("structureMode").index == 1;
            var groups = Q<DropdownField>("structureGroup");
            groups.EnableInClassList("sync-hidden", !combine);
            int? preserve = combine && groups.index > 0 ? draft.Groups[groups.index - 1] : (int?)null;
            bool IsPreserved(int id) => preserve.HasValue && _effective.Find(id)?.ParentId == preserve.Value;
            foreach (var toggle in Q<ScrollView>("structureMembers").Query<Toggle>("structureMember").ToList())
            {
                int id = (int)toggle.userData;
                bool preserved = IsPreserved(id);
                toggle.SetValueWithoutNotify(preserved || draft.Selected.Contains(id));
                toggle.SetEnabled(!preserved && !draft.LogicalStretch);
            }
            try
            {
                if (combine && !preserve.HasValue) throw new InvalidOperationException("先选择要完整保留的 PSD 分组。");
                var members = draft.Members.Where(member => draft.Selected.Contains(member.Id) || IsPreserved(member.Id))
                    .Select(member => member.Id).ToArray();
                if (members.Length == 0) throw new InvalidOperationException("请选择至少一个成员。");
                var operation = MakeStructureOperation(draft, members, preserve);
                var options = _structureQueue.Values.Append(operation).ToArray();
                var preview = PreviewBatch(options);
                var plan = BuildStructurePlan(preview.Document);
                EnsurePreviewPlan(plan, options);
                foreach (string line in DescribeDrawing(preview, plan)) ui.Add(StructureNote(line));
                if (preserve.HasValue) ui.Add(StructureNote("完整保留分组：" + StructurePath(preview.Document, preserve.Value)));
                _detailOperation = operation;
                _choicePreview = preview;
                _choicePlan = plan;
            }
            catch (InvalidOperationException exception) { ui.Add(StructureNote(exception.Message)); }
            RefreshDraftPresentation();
        }

        private bool StageStructure(PsdWorkbenchStructureOperation operation)
        {
            if (!RequireCurrentStructure() || _structureQueue.ContainsKey(operation.TargetFileId)) return false;
            try
            {
                UpdateStructureQueue(_structureQueue.Values.Append(operation).ToArray());
                ShowSelection(_sourceTree, reveal: true);
                SetMessage($"已暂存「{operation.Name}」，尚未写入。", false);
                return true;
            }
            catch (Exception exception) when (exception is InvalidOperationException || exception is IOException || exception is UnauthorizedAccessException)
            {
                _structureDraftIssue = $"需重新审核 · Workbench 结构「{operation.Name}」未加入草稿：{exception.Message}";
                RenderDraftSummary();
                UpdateActions();
                SetMessage(exception.Message, true);
                return false;
            }
        }

        private void RemoveStructure(long fileId)
        {
            try { UpdateStructureQueue(_structureQueue.Values.Where(operation => operation.TargetFileId != fileId).ToArray()); }
            catch (Exception exception) when (exception is InvalidOperationException || exception is IOException || exception is UnauthorizedAccessException)
            {
                SetMessage(exception.Message, true);
            }
        }

        private void UpdateStructureQueue(IReadOnlyList<PsdWorkbenchStructureOperation> operations)
        {
            var preview = operations.Count == 0 ? null : PreviewBatch(operations);
            var plan = preview == null ? null : BuildStructurePlan(preview.Document);
            IReadOnlyList<PsdSyncEntry> projected = null;
            IReadOnlyList<PsdSyncDifference> differences = null;
            if (plan != null)
            {
                EnsurePreviewPlan(plan, operations);
                var version = FindVersion(_config, _versionGuid);
                var mapping = PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(version, preview.State);
                projected = PsdPrefabSyncSnapshotReader.Read(_snapshot, plan, _prefabPath, mapping,
                    version.ObjectsAtExport, version.ContentFileId);
                if (!RequireCurrentStructure()) throw new InvalidOperationException("预览期间数据已变化，请重新读取比较。");
                differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, projected, preview.State, _hierarchy, preview.Document);
            }
            _structureQueue.Clear();
            _structureDraftIssue = null;
            _queuedLayers.Clear();
            foreach (var operation in operations)
            {
                _structureQueue.Add(operation.TargetFileId, operation);
                _queuedLayers.UnionWith(operation.Members);
                if (operation.PreserveGroupId.HasValue) _queuedLayers.Add(operation.PreserveGroupId.Value);
                if (operation.ExistingGroupId.HasValue) _queuedLayers.Add(operation.ExistingGroupId.Value);
            }
            if (preview != null)
                _queuedLayers.UnionWith(preview.State.Groups.Where(group => _structureQueue.ContainsKey(group.FileId) &&
                    SameGuid(group.PrefabGuid, _versionGuid)).Select(group => group.Id));
            _batchPreview = preview;
            _batchPlan = plan;
            _previewEntries = projected;
            _previewDifferences = differences;
            ClearStructureDraft();
            RefreshDraftPresentation();
        }

        private Dictionary<string, PsdPrefabSyncReviewDraft> CaptureFieldEvidence(IReadOnlyList<PsdSyncEntry> entries,
            IReadOnlyList<PsdSyncDifference> differences, PsdPrefabPlan plan, ICollection<string> keys)
        {
            var result = new Dictionary<string, PsdPrefabSyncReviewDraft>();
            if (keys.Count == 0 || plan == null || differences == null) return result;
            var byLayer = entries.ToDictionary(entry => entry.LayerId);
            var planNodes = plan.Nodes.ToDictionary(node => node.Id);
            var baseline = FindVersion(_config, _versionGuid)?.Entries.ToDictionary(entry => entry.LayerId);
            foreach (var diff in differences)
            {
                string key = Key(diff);
                if (!keys.Contains(key) || !byLayer.TryGetValue(diff.LayerId, out var entry)) continue;
                PsdSyncEntry before = null;
                baseline?.TryGetValue(diff.LayerId, out before);
                result.Add(key, new PsdPrefabSyncReviewDraft(entry, diff, IsEquivalentReview(diff, entries, entry, before), planNodes));
            }
            return result;
        }

        private void RefreshDraftPresentation(bool renderDetails = true)
        {
            _draftFields.Clear();
            var current = CaptureFieldEvidence(_current, _differences, _currentPlan, _selected);
            var projected = CaptureFieldEvidence(_previewEntries, _previewDifferences, _batchPlan, _selected);
            foreach (var pair in current)
            {
                projected.TryGetValue(pair.Key, out var next);
                _draftFields.Add(pair.Key, (pair.Value, _batchPlan == null ? null : pair.Value.ReviewAgainst(next)));
            }
            RenderDraftSummary();
            RebuildProjection();
            RenderTrees();
            if (renderDetails) RenderDetails();
            UpdateActions();
        }

        private void SetFieldDraft(string key, bool selected)
        {
            if (!selected)
            {
                _selected.Remove(key);
                return;
            }
            _selected.Add(key);
            _reviewAgain.Remove(key);
        }

        private void RenderDraftSummary()
        {
            var host = Q<ScrollView>("queuedStructures");
            host.Clear();
            var fields = Q<ScrollView>("queuedFields");
            fields.Clear();
            fields.EnableInClassList("sync-hidden", _prefabGroup == null && _prefabGroupIssue == null && _draftFields.Count + _reviewAgain.Count == 0);
            host.EnableInClassList("sync-hidden",
                _structureDraftIssue == null && _batchPreview == null && _choicePreview == null && _buttonPending == null);
            if (_structureDraftIssue != null)
            {
                var issue = StructureNote(_structureDraftIssue);
                issue.AddToClassList("sync-warning");
                host.Add(issue);
            }
            void Add(ScrollView target, string text, Action remove)
            {
                var row = new VisualElement();
                row.AddToClassList("sync-draft-line");
                var label = new Label(text) { tooltip = text };
                label.AddToClassList("sync-draft-text");
                row.Add(label);
                row.Add(new Button(remove) { text = "移除", tooltip = text });
                target.Add(row);
            }
            if (_buttonPending != null)
            {
                if (_buttonDraft == null) host.Add(StructureNote(_buttonPending.Reason ?? "请在右树选择背景节点。"));
                else
                {
                    var group = _buttonDraft.Rows.ByLayer[_buttonPending.Group];
                    var background = _buttonDraft.Rows.ByLayer[_buttonPending.Background];
                    Add(host, $"{group.Workbench.Name} → {group.Prefab.Name}；背景 → {background.Prefab.Name}；" +
                        $"{_buttonPending.Members.Count - 1} 个成员保持原配对。", CancelButtonRemap);
                }
            }
            var preview = _choicePreview ?? _batchPreview;
            if (preview != null)
            {
                foreach (var op in _structureQueue.Values.OrderBy(item => item.TargetFileId))
                    Add(host, "保存到 Workbench · " + DescribeStructureOperation(op, preview), () => RemoveStructure(op.TargetFileId));
                if (_detailOperation != null)
                    host.Add(StructureNote(DescribeStructureOperation(_detailOperation, preview)));
                foreach (string line in DescribeDrawing(preview, _choicePlan ?? _batchPlan)) host.Add(StructureNote(line));
            }
            if (_prefabGroupIssue != null) fields.Add(StructureNote(_prefabGroupIssue));
            if (_prefabGroup != null)
                Add(fields, $"在现有 Prefab 添加「{_prefabGroup.Name}」，归入 {_prefabGroup.Members.Count} 个原节点；保留位置与顺序。",
                    () => TogglePrefabGroup(_prefabGroup));
            if (_prefabGroup != null && _draftFields.Count != 0)
                fields.Add(StructureNote("本次确认只提交分组；字段另行核对、确认。"));
            var entries = _current.ToDictionary(entry => entry.LayerId);
            foreach (var pair in _draftFields.Concat(_reviewAgain).OrderBy(item => item.Value.Field.LayerId).ThenBy(item => item.Value.Field.Field))
            {
                entries.TryGetValue(pair.Value.Field.LayerId, out var entry);
                string name = entry?.Prefab?.Name ?? entry?.Workbench?.Name ?? $"图层 {pair.Value.Field.LayerId}";
                Add(fields, $"{name} · {DescribeFieldDraft(pair.Value.Field, pair.Value.Reason)}", () =>
                {
                    _selected.Remove(pair.Key);
                    _acknowledged.Remove(pair.Key);
                    _reviewAgain.Remove(pair.Key);
                    RefreshDraftPresentation();
                });
            }
        }

        private static string DescribeFieldDraft(PsdPrefabSyncReviewDraft field, string reason)
        {
            string name = FieldName(field.Field);
            if (reason != null) return $"需重新审核 · {name}：{reason}";
            return field.ConfirmOnly ? $"仅更新审核基线 · {name}" :
                $"提交到 Prefab · {name}：{field.Previous} → {field.Proposed}";
        }

        private string DescribeStructureOperation(PsdWorkbenchStructureOperation operation, PsdWorkbenchStructurePreview preview)
        {
            string path = _structureOptions.TryGetValue(operation.TargetFileId, out var draft) ? draft.Target.Path : operation.Name;
            var group = preview.State.Groups.FirstOrDefault(item => item.FileId == operation.TargetFileId && SameGuid(item.PrefabGuid, _versionGuid));
            bool added = group != null && _effective.Find(group.Id) == null;
            return $"{path} · {(added ? "新增分组 · " : "")}{operation.Members.Count} 个成员" +
                (operation.PreserveGroupId.HasValue ? " · 保留 " + StructurePath(preview.Document, operation.PreserveGroupId.Value) : "");
        }

        private void ApplyStructure(Func<string, bool> confirm)
        {
            if (!CanStageStructure() || _batchPreview == null || _structureQueue.Count == 0) return;
            var token = _token;
            var preview = _batchPreview;
            int count = _structureQueue.Count;
            try
            {
                bool SameBatch() => ReferenceEquals(_token, token) && ReferenceEquals(_batchPreview, preview);
                if (!SameBatch() || !token.Matches(this, true, true))
                    throw new InvalidOperationException("结构草稿已过期，请重新读取比较。");
                string summary = string.Join("\n", _structureQueue.Values.OrderBy(item => item.TargetFileId)
                    .Select(operation => DescribeStructureOperation(operation, preview)));
                string drawing = DescribeDrawing(preview, _batchPlan).First();
                int blocked = _draftFields.Values.Count(item => item.Reason != null);
                string pendingFields = _selected.Count == 0 ? "" :
                    $"\n保存后会重读字段且不会自动提交；当前有 {blocked} 项预计需要重新审核。";
                if (!confirm($"应用 {count} 项结构：\n{summary}\n{drawing}\n只写 Workbench 结构配置；不写 Prefab 或源 PSD。可用 Unity 撤销。{pendingFields}")) return;
                if (!SameBatch() || !token.Matches(this, true, true))
                    throw new InvalidOperationException("确认期间源数据发生变化，未保存结构。");
                _busy = true;
                _owner.SaveReviewedStructure(_structure, preview.State,
                    () => SameBatch() && token.Matches(this, true, true, includeStructure: false));
            }
            catch (Exception exception) { SetMessage("结构未保存：" + exception.Message, true); return; }
            finally { _busy = false; UpdateActions(); }
            var fields = _draftFields.ToArray();
            var confirmed = _acknowledged.ToHashSet();
            var previousReview = _reviewAgain.ToArray();
            var pendingGroup = _prefabGroup;
            try
            {
                _owner.ReloadReviewedStructure();
                RefreshComparison();
            }
            catch (Exception exception)
            {
                _stale = true;
                UpdateActions();
                SetMessage($"已保存 {count} 项 Workbench 结构，但重新读取失败；未提交 Prefab 字段：{exception.Message}", true);
                return;
            }
            if (_stale)
            {
                SetMessage($"已保存 {count} 项 Workbench 结构，但新快照不可用，未提交任何 Prefab 字段。", true);
                return;
            }
            _appliedStructureCount = count;
            RestorePrefabDrafts(fields, confirmed, previousReview);
            if (pendingGroup != null)
            {
                if (_prefabGroups.TryGetValue(pendingGroup.LayerId, out var freshGroup) && freshGroup.Name == pendingGroup.Name &&
                    freshGroup.ParentFileId == pendingGroup.ParentFileId && freshGroup.Members.SequenceEqual(pendingGroup.Members))
                    _prefabGroup = freshGroup;
                else _prefabGroupIssue = $"「{pendingGroup.Name}」的应用目标已变化，需重新预览。";
            }
            RefreshDraftPresentation();
            SetMessage($"已应用 {count} 项结构到 Workbench，未写 Prefab 或 PSD。"
                + (fields.Length == _selected.Count ? "" : $"有 {fields.Length - _selected.Count} 个字段需重新审核，见右列。"), false);
        }

        private void RestorePrefabDrafts(KeyValuePair<string, (PsdPrefabSyncReviewDraft Field, string Reason)>[] fields,
            HashSet<string> confirmed, KeyValuePair<string, (PsdPrefabSyncReviewDraft Field, string Reason)>[] previousReview)
        {
            foreach (var pair in previousReview) _reviewAgain[pair.Key] = pair.Value;
            var fresh = CaptureFieldEvidence(_current, _differences, _currentPlan, fields.Select(pair => pair.Key).ToHashSet());
            foreach (var pair in fields)
            {
                fresh.TryGetValue(pair.Key, out var next);
                string reason = pair.Value.Reason ?? pair.Value.Field.ReviewAgainst(next);
                if (reason != null)
                {
                    _reviewAgain[pair.Key] = (pair.Value.Field, reason);
                    continue;
                }
                _selected.Add(pair.Key);
                if (confirmed.Contains(pair.Key)) _acknowledged.Add(pair.Key);
            }
        }

        private void TogglePrefabGroup(PsdPrefabSyncPatcher.GroupPlan group)
        {
            if (_busy || _stale || _token == null || group == null || _treePick != null) return;
            _prefabGroup = ReferenceEquals(_prefabGroup, group) ? null : group;
            _prefabGroupIssue = null;
            RefreshDraftPresentation();
            ShowSelection(_prefabTree, reveal: true);
        }

        private void ApplyPrefabGroup()
        {
            var group = _prefabGroup;
            var token = _token;
            if (_stale || _busy || group == null || token == null || _structureQueue.Count != 0 ||
                _structureDraft != null || _buttonPending != null || ButtonOwnsLayer(group.LayerId)) return;
            var fields = _draftFields.ToArray();
            var confirmed = _acknowledged.ToHashSet();
            var previousReview = _reviewAgain.ToArray();
            bool committed = false;
            try
            {
                if (!token.Matches(this, true, true)) throw new InvalidOperationException("快照已过期，请重新读取后预览。");
                _busy = true;
                UpdateActions();
                bool Current() => ReferenceEquals(_token, token) && ReferenceEquals(_prefabGroup, group) && token.Matches(this, false, true);
                PsdPrefabSyncPatcher.ApplyGroup(_current, group, Current, newId =>
                {
                    var config = LoadOrCreate();
                    try
                    {
                        var version = FindVersion(config, _versionGuid) ?? throw new InvalidOperationException("关联版本已改变。");
                        int groupIndex = version.Entries.FindIndex(item => item.LayerId == group.LayerId);
                        if (groupIndex >= 0 && version.Entries[groupIndex].FileId != 0 || version.Entries.Any(item => item.FileId == newId))
                            throw new InvalidOperationException("新分组或其配对已被占用。");
                        var pairing = new PsdSyncEntry { LayerId = group.LayerId, FileId = newId, BaselineFields = 0 };
                        if (groupIndex < 0) version.Entries.Add(pairing);
                        else version.Entries[groupIndex] = pairing;
                        var mappings = PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(version, _structure);
                        var verified = PsdPrefabSyncSnapshotReader.Read(_snapshot, _currentPlan, _prefabPath, mappings,
                            version.ObjectsAtExport, version.ContentFileId);
                        var byLayer = verified.ToDictionary(item => item.LayerId);
                        for (int index = 0; index < version.Entries.Count; index++)
                        {
                            var before = version.Entries[index];
                            bool isGroup = before.LayerId == group.LayerId;
                            if (!isGroup && !group.Members.Contains(before.FileId)) continue;
                            if (!byLayer.TryGetValue(before.LayerId, out var row) || row.Prefab == null ||
                                (!isGroup && row.Prefab.ParentId != group.LayerId))
                                throw new InvalidOperationException("重读未能验证新分组及其原有成员。");
                            // 只推进本次明确写入且能证实等价的结构字段，不接收其他现状。
                            var keys = isGroup ? new[] { PsdSyncField.Presence, PsdSyncField.Name, PsdSyncField.Parent, PsdSyncField.Order }
                                : new[] { PsdSyncField.Parent, PsdSyncField.Order };
                            foreach (var key in keys)
                            {
                                try { before = PsdPrefabSyncPlanner.Advance(before, row, key); }
                                catch (InvalidOperationException) { /* 两侧仍不同，保留旧基线。 */ }
                            }
                            version.Entries[index] = before;
                        }
                        if (!Current()) throw new InvalidOperationException("工作台或配对配置已变化，未提交。");
                        PsdPrefabSyncRepository.Save(config);
                    }
                    finally { DestroyImmediate(config); }
                });
                committed = true;
                _busy = false;
                NotifyAssociationChanged();
                RefreshComparison();
                if (!_stale)
                {
                    RestorePrefabDrafts(fields, confirmed, previousReview);
                    RefreshDraftPresentation();
                }
                SetMessage($"已在现有 Prefab 添加「{group.Name}」；未写 Workbench 或 PSD。" +
                    (_stale ? " 请重新读取审核。" : ""), _stale);
            }
            catch (Exception exception)
            {
                _stale = true;
                _prefabGroup = null;
                _selected.Clear();
                _acknowledged.Clear();
                RefreshDraftPresentation();
                SetMessage((committed ? "分组已保存，但重新读取失败：" : "Prefab 分组未能提交：") + exception.Message, true);
            }
            finally { _busy = false; UpdateActions(); }
        }

        private void RegisterMapping(Func<string, bool> confirm)
        {
            if (_busy || _associationToken == null) return;
            if (_buttonPending != null) { SetMessage("先确认或取消按钮改配预览。", true); return; }
            try
            {
                if (!_associationToken.Matches(this, true, true)) throw new InvalidOperationException("建议快照已过期，请重新读取建议；未保存任何关联。");
                if (!CanSaveDraft()) throw new InvalidOperationException("没有确认的改配项，或多个图层选中了同一个对象。");
                var approved = _suggestions.Where(row => row.Approved && row.Target != 0 && row.Target != row.Original).Select(row =>
                    new PsdSyncEntry { LayerId = row.LayerId, FileId = row.Target, BaselineFields = 0 }).ToList();
                string path = _associationToken.Prefab.Path;
                var previous = FindVersion(_config, AssetDatabase.AssetPathToGUID(path));
                long contentId = previous?.ContentFileId ?? 0;
                var read = (PrefabSyncReadResult)PsdPrefabSyncSnapshotReader.Read(_document(), _owner.PlanForVersion(_plan(), previous),
                    path, approved, previous?.ObjectsAtExport, contentId);
                var content = PsdPrefabContentScope.Find(read.Snapshot.Root, read.Snapshot.Find(contentId));
                foreach (var entry in approved)
                {
                    var target = read.Snapshot.Find(entry.FileId);
                    if (target == null || !_draftObjects.ContainsKey(entry.FileId) ||
                        contentId != 0 && (content == null || target == content || !target.IsChildOf(content)))
                        throw new InvalidOperationException($"图层 {entry.LayerId} 的目标不再属于此 Prefab 的审核范围。");
                }
                bool makePrimary = _repairingVersion
                    ? CanPromoteExistingCandidate() && Q<Toggle>("makePrimary").value
                    : Q<Toggle>("makePrimary").value || string.IsNullOrEmpty(_config?.PrimaryPrefabGuid);
                if (!confirm($"目标：{path}\n保存 {approved.Count} 项明确确认的改配。\n只更新选中的配对及其字段基线，不写 Prefab。"
                    + (makePrimary ? "\n明确设为主 Prefab，保留其他版本记录。" : "\n保留现有主关联。"))) return;
                if (!_associationToken.Matches(this, true, true)) throw new InvalidOperationException("确认期间文件或工作台已变化，请重新读取建议。");
                if (makePrimary && _repairingVersion && !CanPromoteExistingCandidate())
                    throw new InvalidOperationException("主 Prefab 已恢复或候选不可用，未替换主关联。");
                _busy = true;
                var config = LoadOrCreate();
                try
                {
                    string guid = AssetDatabase.AssetPathToGUID(path);
                    var version = FindVersion(config, guid);
                    if (version == null) { version = new PsdPrefabSyncVersion { PrefabGuid = guid }; config.Versions.Add(version); }
                    var approvedByLayer = approved.ToDictionary(item => item.LayerId);
                    var entries = version.Entries.Select(old => approvedByLayer.TryGetValue(old.LayerId, out var next) ? next : old).ToList();
                    var registeredLayers = entries.Select(item => item.LayerId).ToHashSet();
                    entries.AddRange(approved.Where(item => !registeredLayers.Contains(item.LayerId)));
                    version.Entries = entries;
                    if (makePrimary) config.PrimaryPrefabGuid = guid;
                    PsdPrefabSyncRepository.Save(config);
                    _exportTargetPath = null;
                    _versionGuid = guid;
                }
                finally { DestroyImmediate(config); }
                NotifyAssociationChanged();
                _busy = false;
                RefreshComparison();
                if (!_stale) SetMessage((makePrimary ? "已设为主 Prefab；" : "") +
                    $"保存了 {approved.Count} 项配对；未勾选项不变，没有自动建立字段基线。", false);
            }
            catch (Exception exception) { SetMessage("关联未完成：" + exception.Message, true); }
            finally { _busy = false; UpdateActions(); }
        }

        private PsdPrefabSyncConfig LoadOrCreate()
        {
            var config = PsdPrefabSyncRepository.Load(_psdGuid);
            if (config == null)
            {
                config = CreateInstance<PsdPrefabSyncConfig>();
                config.PsdGuid = _psdGuid;
            }
            if (config.Versions == null) config.Versions = new List<PsdPrefabSyncVersion>();
            return config;
        }

        private void NotifyAssociationChanged()
        {
            try { _onAssociationChanged?.Invoke(); }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        private bool Passes(PsdSyncDifference difference)
        {
            string filter = Q<DropdownField>("filter")?.value ?? Filters[0];
            if (filter == Filters[0] && IsGroupedDifference(difference)) return false;
            if (filter == Filters[1]) return difference.Status == PsdSyncStatus.Conflict;
            if (filter == Filters[2]) return difference.Status == PsdSyncStatus.Unbased;
            if (filter == Filters[3]) return difference.CanApply || CanConfirmEquivalent(difference);
            return filter == Filters[4] || difference.Status != PsdSyncStatus.Consistent;
        }

        private bool IsGroupedDifference(PsdSyncDifference difference) =>
            !_stale && _groupedFields.Contains((difference.LayerId, difference.Field));

        private void OpenFieldAction(CompareNode node)
        {
            if (_busy || _stale || !node.LayerId.HasValue || _token == null) return;
            if (ButtonOwnsLayer(node.LayerId.Value)) return;
            var fields = _differences.Where(diff => diff.LayerId == node.LayerId.Value && (diff.CanApply || CanConfirmEquivalent(diff))).ToArray();
            if (fields.Length == 0) return;
            FocusReviewNode(_sourceTree, node, true);
            if (fields.Length != 1 || NeedsAcknowledgement(fields[0]))
            {
                OpenDetails(_sourceTree, node, forApply: true);
                return;
            }
            CloseDetails();
            string key = Key(fields[0]);
            SetFieldDraft(key, !_selected.Contains(key));
            SetMessage(_selected.Contains(key) ? "源值已暂存，尚未写入 Prefab。" : "已取消暂存该字段。", false);
            RefreshDraftPresentation();
            ShowSelection(_prefabTree, reveal: true);
        }

        private bool CanRegisterContent(long fileId, PsdPrefabSyncVersion version)
        {
            if (fileId == 0 || version == null || version.ContentFileId != 0 || _lostAllPairs ||
                !(_current is PrefabSyncReadResult read)) return false;
            var root = read.Snapshot.Root;
            var candidate = PsdPrefabContentScope.Find(root, read.Snapshot.Find(fileId));
            return candidate != null && PsdPrefabContentScope.IsSafeContainer(candidate, root) &&
                !read.Any(row => row.FileId == fileId && row.Psd != null) &&
                read.Any(row => row.Workbench != null && row.FileId != fileId &&
                    read.Snapshot.Find(row.FileId) is Transform paired && paired.IsChildOf(candidate));
        }

        private void RegisterCanvasContent(long fileId)
        {
            var version = FindVersion(_config, _versionGuid);
            if (_buttonPending != null) { SetMessage("先确认或取消按钮改配预览。", true); return; }
            if (!CanStageStructure() || !RequireCurrentStructure() || !CanRegisterContent(fileId, version) ||
                _structureQueue.Count != 0 || _draftFields.Count != 0 || _prefabGroup != null) return;
            var snapshot = ((PrefabSyncReadResult)_current).Snapshot;
            string name = snapshot.Find(fileId).name;
            if (!EditorUtility.DisplayDialog("确认画布容器",
                $"将「{name}」登记为当前版本的画布容器？只保存身份，不修改 PSD、Prefab 或差异基线。",
                "确认", "取消")) return;
            try
            {
                if (!RequireCurrentStructure() || !CanRegisterContent(fileId, version)) return;
                snapshot.EnsureUnchanged();
                version.ContentFileId = fileId;
                try { PsdPrefabSyncRepository.Save(_config); }
                catch { version.ContentFileId = 0; throw; }
                _owner.RefreshCanvasLayerProjection();
                RefreshComparison();
            }
            catch (Exception exception) when (exception is InvalidOperationException || exception is IOException || exception is ArgumentException)
            {
                SetMessage(exception.Message, true);
            }
        }


        private sealed class CompareNode
        {
            public int Id;
            public int? LayerId;
            public CompareNode Parent;
            public string Name, Kind, Badge, Tooltip, ActionText;
            public string DifferenceText, StructureReason;
            public string AssetPath;
            public long FileId;
            public bool Pending;
            public bool RegisterCanvas;
            public bool Folder, ExtraChange, Neutral;
            public TreeTone Tone;
            public readonly List<CompareNode> Children = new List<CompareNode>();
        }

        private sealed class CompareTree
        {
            public TreeView View;
            public Label Empty;
            public IReadOnlyList<CompareNode> Roots = Array.Empty<CompareNode>();
            public readonly Dictionary<int, CompareNode> VisibleNodes = new Dictionary<int, CompareNode>();
            public readonly Dictionary<int, CompareNode> VisibleLayers = new Dictionary<int, CompareNode>();
            public readonly Dictionary<long, CompareNode> VisibleFiles = new Dictionary<long, CompareNode>();
        }

        private CompareTree CreateCompareTree(string name)
        {
            var tree = new CompareTree { View = Q<TreeView>(name), Empty = Q<Label>(name + "Empty") };
            var view = tree.View;
            var folderIcon = EditorGUIUtility.IconContent("Folder Icon").image;
            view.fixedItemHeight = 22;
            view.showAlternatingRowBackgrounds = AlternatingRowBackground.All;
            view.selectionType = SelectionType.Single;
            bool right = name == "prefabTree";
            string actionName = right ? "structureRowAction" : "fieldRowAction";
            view.makeItem = () =>
            {
                var row = new VisualElement();
                row.AddToClassList("layer-name-cell");
                row.AddToClassList("sync-tree-row");
                row.Add(new Image { name = "icon", image = folderIcon, pickingMode = PickingMode.Ignore });
                row.Q<Image>("icon").AddToClassList("layer-folder-icon");
                row.Add(new Label { name = "kind", pickingMode = PickingMode.Ignore });
                row.Q<Label>("kind").AddToClassList("layer-kind-icon");
                row.Add(new Label { name = "sync-node-name", pickingMode = PickingMode.Ignore });
                row.Add(new Label { name = "sync-node-mark", pickingMode = PickingMode.Ignore });
                row.Q<Label>("sync-node-mark").AddToClassList("sync-mark");
                var summary = new Button { name = "nodeDifference" };
                summary.AddToClassList("sync-row-difference");
                summary.clicked += () =>
                {
                    if (_treePick != null || !(summary.userData is CompareNode node) || !Contains(tree, node)) return;
                    OpenDetails(tree, node);
                };
                row.Add(summary);
                var action = new Button { name = actionName };
                action.AddToClassList("sync-row-action");
                action.clicked += () =>
                {
                    if (!(action.userData is CompareNode node) || !Contains(tree, node)) return;
                    if (!right)
                    {
                        if (node.LayerId.HasValue && _prefabGroups.TryGetValue(node.LayerId.Value, out var group))
                        {
                            CloseDetails();
                            FocusReviewNode(tree, node, true);
                            TogglePrefabGroup(group);
                        }
                        else OpenFieldAction(node);
                    }
                    else if (node.RegisterCanvas)
                    {
                        RegisterCanvasContent(node.FileId);
                    }
                    else if (_treePick == null && _buttonOptions.TryGetValue(node.FileId, out var choice))
                    {
                        FocusReviewNode(tree, node, true);
                        OpenButtonRemap(choice);
                    }
                    else if (_treePick == null && _structureOptions.TryGetValue(node.FileId, out var draft))
                    {
                        FocusReviewNode(tree, node, true);
                        CloseDetails();
                        OpenStructureOption(draft);
                        ShowSelection(_sourceTree, reveal: true);
                    }
                };
                row.Add(action);
                return row;
            };
            view.bindItem = (row, index) =>
            {
                var node = view.GetItemDataForIndex<CompareNode>(index);
                var badge = row.Q<Label>("sync-node-mark");
                row.Q<Label>("sync-node-name").text = node.Name;
                row.Q<Image>("icon").EnableInClassList("sync-hidden", !node.Folder);
                var kind = row.Q<Label>("kind");
                kind.text = node.Kind;
                kind.EnableInClassList("sync-hidden", node.Folder);
                badge.text = node.Badge;
                badge.EnableInClassList("sync-hidden", node.Tone == TreeTone.None && !node.Neutral);
                badge.EnableInClassList("sync-neutral-mark", node.Neutral);
                row.EnableInClassList("sync-colored", node.Tone != TreeTone.None);
                for (int i = 1; i < TreeTones.Length; i++)
                    row.EnableInClassList("sync-tone-" + TreeTones[i], (int)node.Tone == i);
                row.tooltip = node.Tooltip;
                var summary = row.Q<Button>("nodeDifference");
                summary.userData = node;
                summary.text = node.DifferenceText ?? (node.StructureReason != null ? "原因" : node.ExtraChange &&
                    string.IsNullOrEmpty(node.ActionText) ? "查看" : null);
                summary.tooltip = string.IsNullOrEmpty(summary.text) ? null : node.Tooltip;
                summary.EnableInClassList("sync-hidden", _lostAllPairs || string.IsNullOrEmpty(summary.text));
                var action = row.Q<Button>(actionName);
                if (action == null) return;
                action.userData = node;
                action.text = node.ActionText;
                action.tooltip = node.Tooltip;
                action.EnableInClassList("sync-hidden", string.IsNullOrEmpty(node.ActionText));
                action.SetEnabled(!_stale && !_busy);
            };
            view.unbindItem = (row, _) =>
            {
                row.Q<Button>("nodeDifference").userData = null;
                var action = row.Q<Button>(actionName);
                if (action != null) action.userData = null;
            };
            view.selectionChanged += selected =>
            {
                if (_linkingTrees) return;
                var clicked = selected.OfType<CompareNode>().FirstOrDefault();
                if (tree == _prefabTree && _buttonPending != null && _buttonDraft == null && clicked != null && _treePick == null)
                {
                    ChooseButtonBackground(clicked);
                    return;
                }
                if (tree == _prefabTree && _treePick != null && clicked != null)
                {
                    if (!IsReviewingPairTarget()) { _treePick = null; return; }
                    if (clicked.AssetPath == null || !_draftObjects.ContainsKey(clicked.FileId))
                    {
                        SetMessage("请选取当前 Prefab 树中的持久对象，历史节点不能配对。", true);
                        return;
                    }
                    var pair = _treePick;
                    _treePick = null;
                    pair.Target = clicked.FileId;
                    pair.ManuallySelected = true;
                    pair.Evidence = "右树手选";
                    pair.Approved = false;
                    RenderMapping();
                    UpdateActions();
                    SetMessage("已选入草稿：" + _draftObjects[pair.Target].Path + "。请核对并勾选。", false);
                    return;
                }
                FocusReviewNode(tree, clicked, false);
                CloseDetails();
                UpdateActions();
            };
            return tree;
        }

        private void FocusReviewNode(CompareTree tree, CompareNode node, bool selectOwnRow)
        {
            _focusedTree = tree;
            _focusedNode = node;
            _layerId = node?.LayerId;
            if (selectOwnRow || tree != _sourceTree) ShowSelection(_sourceTree, reveal: true);
            if (selectOwnRow || tree != _prefabTree) ShowSelection(_prefabTree, reveal: true);
        }

        private void RebuildProjection()
        {
            bool aligned = Q<DropdownField>("treeProjection").index == 0 && !_lostAllPairs;
            bool workbenchPreview = _choicePreview != null || _batchPreview != null;
            Q<Label>("sourceTreeTitle").text = workbenchPreview ? "Workbench 预览 · 未保存" :
                aligned ? "Workbench 导出计划" : "PSD 原始层级";
            bool prefabPreview = _draftFields.Count != 0 || _prefabGroup != null;
            Q<Label>("prefabTreeTitle").text = prefabPreview ? "Prefab 预览 · 未保存" : "当前 Prefab 层级";
            Q<VisualElement>("sourcePane").EnableInClassList("sync-previewing", workbenchPreview);
            Q<VisualElement>("prefabPane").EnableInClassList("sync-previewing", prefabPreview);
            var version = FindVersion(_config, _versionGuid);
            if (_hierarchy != null && version != null)
                BuildCompareTrees(_hierarchy, version, _lostAllPairs, aligned);
            if (_focusedNode == null || _focusedTree == null) return;
            long fileId = _focusedNode.FileId;
            int? layerId = _focusedNode.LayerId;
            if (fileId == 0 && !layerId.HasValue) { _focusedNode = null; return; }
            CompareNode Find(CompareNode node)
            {
                if (fileId != 0 ? node.FileId == fileId : node.LayerId == layerId) return node;
                foreach (var child in node.Children)
                {
                    var match = Find(child);
                    if (match != null) return match;
                }
                return null;
            }
            _focusedNode = _focusedTree.Roots.Select(Find).FirstOrDefault(node => node != null);
            _layerId = _focusedNode?.LayerId ?? (fileId == 0 ? layerId : null);
        }

        private void BuildCompareTrees(PsdPrefabSyncSnapshotReader.HierarchyNode hierarchy, PsdPrefabSyncVersion version,
            bool lostAllPairs, bool aligned)
        {
            var byLayer = _current.ToDictionary(entry => entry.LayerId);
            var byFile = _current.Where(entry => entry.FileId != 0).ToDictionary(entry => entry.FileId);
            var baseline = version.Entries.ToDictionary(entry => entry.LayerId);
            var differences = _differences.Where(row => row.Status != PsdSyncStatus.Consistent).ToLookup(row => row.LayerId);
            var stagedFieldLayers = _draftFields.Values.Select(item => item.Field.LayerId).ToHashSet();
            var scrollLayers = (_choicePlan ?? _batchPlan ?? _currentPlan).Nodes.Where(node => node.IsScrollList)
                .Select(node => node.Id).ToHashSet();
            var sourceChildren = _snapshot.Nodes.ToLookup(node => node.ParentId);
            var displayDifferences = DisplayDifferences().Where(row => row.Status != PsdSyncStatus.Consistent && !IsGroupedDifference(row))
                .ToLookup(row => row.LayerId);
            string ValueLabel(PsdSyncField field, string value, bool prefab)
            {
                if (string.IsNullOrEmpty(value)) return "—";
                if (field != PsdSyncField.Parent || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                    return value;
                if (id == 0) return "根节点";
                if (id == int.MinValue) return "未配对父级";
                if (byLayer.TryGetValue(id, out var entry))
                    return (prefab ? entry.Prefab?.Name : entry.Workbench?.Name) ?? entry.Psd?.Name ?? value;
                return value;
            }
            string DifferenceSummary(PsdSyncDifference diff)
            {
                if ((diff.Field == PsdSyncField.Position || diff.Field == PsdSyncField.ScrollList) &&
                    diff.Prefab?.StartsWith("无法核实位置", StringComparison.Ordinal) == true)
                    return "无法核实位置";
                if (diff.Field == PsdSyncField.Order)
                    return diff.Status == PsdSyncStatus.Unbased ? "顺序待核对" : "顺序 · " + StatusName(diff.Status);
                if (diff.Status is PsdSyncStatus.Conflict or PsdSyncStatus.Unmapped or PsdSyncStatus.Unbased)
                    return FieldName(diff.Field) + " · " + StatusName(diff.Status);
                if (diff.Field == PsdSyncField.Position && diff.Status == PsdSyncStatus.PrefabOnly &&
                    diff.Prefab?.StartsWith("画布：", StringComparison.Ordinal) == true)
                    return "位置：" + diff.Prefab;
                bool targetFirst = diff.Status == PsdSyncStatus.SourceOnly;
                string from = targetFirst ? ValueLabel(diff.Field, diff.Prefab, true) : ValueLabel(diff.Field, diff.Workbench, false);
                string to = targetFirst ? ValueLabel(diff.Field, diff.Proposed ?? diff.Workbench, false) : ValueLabel(diff.Field, diff.Prefab, true);
                return $"{FieldName(diff.Field)}：{from} → {to}";
            }
            var projectedStructure = _choicePreview ?? _batchPreview;
            var pendingGroups = (projectedStructure?.State.Groups ?? new List<PsdWorkbenchStructureGroup>())
                .Where(group => (_structureQueue.ContainsKey(group.FileId) || group.FileId == _detailOperation?.TargetFileId) &&
                    SameGuid(group.PrefabGuid, _versionGuid)).ToDictionary(group => group.FileId);
            var groupsById = pendingGroups.Values.ToDictionary(group => group.Id);
            var fieldsByLayer = _draftFields.Values.ToLookup(item => item.Field.LayerId);
            var groupedPrefabMembers = _prefabGroup?.Members.ToHashSet();
            var pendingLayers = _queuedLayers.ToHashSet();
            if (_detailOperation != null)
            {
                pendingLayers.UnionWith(_detailOperation.Members);
                if (_detailOperation.PreserveGroupId.HasValue) pendingLayers.Add(_detailOperation.PreserveGroupId.Value);
                if (_detailOperation.ExistingGroupId.HasValue) pendingLayers.Add(_detailOperation.ExistingGroupId.Value);
            }
            pendingLayers.UnionWith(groupsById.Keys);
            var exported = (version.ObjectsAtExport ?? Enumerable.Empty<PsdSyncPrefabObject>())
                .Where(item => item != null && item.FileId != 0).ToArray();
            var historyById = exported.ToLookup(item => item.FileId);
            bool IsHistorical(PsdPrefabSyncSnapshotReader.HierarchyNode node) => node.FileId != 0 &&
                historyById[node.FileId].Count() == 1 &&
                PsdPrefabSyncSnapshotReader.SameBelowShell(historyById[node.FileId].First().HierarchyPath, node.Path);
            var scopedContent = version.ContentFileId == 0 ? null
                : hierarchy.Children.SingleOrDefault(child => child.FileId == version.ContentFileId);
            var exportContent = scopedContent ?? hierarchy.Children.SingleOrDefault(child => child.IsExportContent &&
                IsHistorical(child) && !byFile.ContainsKey(child.FileId));
            var scopedNodes = new HashSet<PsdPrefabSyncSnapshotReader.HierarchyNode>();
            void CollectContent(PsdPrefabSyncSnapshotReader.HierarchyNode parent)
            {
                foreach (var child in parent.Children)
                {
                    scopedNodes.Add(child);
                    CollectContent(child);
                }
            }
            if (scopedContent != null) CollectContent(scopedContent);
            bool InScope(PsdPrefabSyncSnapshotReader.HierarchyNode node) =>
                version.ContentFileId == 0 || scopedNodes.Contains(node);
            _prefabTopologyCount = 0;
            var previousIds = exported.Select(item => item.FileId).ToHashSet();
            var currentIds = new HashSet<long>();
            int nextId = 0;
            CompareNode Make(string name, CompareNode parent, PsdSyncEntry entry, long fileId, bool folder, string kind)
            {
                string identity = entry == null ? "" : $"\n图层 ID：{entry.LayerId}";
                if (fileId != 0 && !lostAllPairs) identity += $"\nfileID：{fileId}";
                var node = new CompareNode
                {
                    Id = ++nextId, LayerId = entry?.LayerId, Name = name, Parent = parent,
                    Folder = folder, Kind = kind, Tooltip = name + identity, FileId = fileId
                };
                if (entry != null)
                {
                    baseline.TryGetValue(entry.LayerId, out var before);
                    MarkLayer(node, entry, before, displayDifferences[entry.LayerId]);
                    var summaries = displayDifferences[entry.LayerId].ToArray();
                    if (summaries.Length != 0 && !lostAllPairs)
                    {
                        var lines = summaries.Select(DifferenceSummary).ToArray();
                        bool hasConflict = summaries.Any(diff => diff.Status == PsdSyncStatus.Conflict);
                        node.DifferenceText = lines.Length == 1 ? lines[0] : $"{lines.Length} 项差异" + (hasConflict ? " · 冲突" : "");
                        node.Tooltip += "\n" + string.Join("\n", lines);
                    }
                    if (!lostAllPairs && node.Tone == TreeTone.Unpaired && entry.FileId == 0 &&
                        version.ImageParentGroups?.Any(rule => rule?.GroupLayerId == entry.LayerId) == true)
                    {
                        SetMark(node, TreeTone.Unpaired, "结构待核对");
                        node.DifferenceText = "未能核实图片父节点映射";
                        node.Tooltip += "\n" + node.DifferenceText;
                    }
                }
                if (parent != null) parent.Children.Add(node);
                return node;
            }
            var sourceRoot = Make(PsdCanvasContentProjection.ContentName, null, null, scopedContent?.FileId ?? 0, true, null);
            var sourceContent = sourceRoot;
            MarkNeutral(sourceRoot, "PSD 画布");
            if (_canvasContentIssue != null)
            {
                SetMark(sourceRoot, TreeTone.Change, "画布容器变化");
                sourceRoot.DifferenceText = _canvasContentIssue;
                sourceRoot.ExtraChange = true;
            }
            CompareNode AddLayer(PsdNode layer, CompareNode parent)
            {
                byLayer.TryGetValue(layer.Id, out var entry);
                var buttonChoice = _buttonOptions.Values.FirstOrDefault(choice => choice.Group == layer.Id);
                var buttonRow = _buttonDraft?.Rows.ByLayer.TryGetValue(layer.Id, out var remapped) == true &&
                    (_buttonPending.Group == layer.Id || _buttonPending.Members.Contains(layer.Id)) ? remapped : null;
                entry = buttonRow ?? entry;
                string kind = layer.SourceKind == PsdLayerKind.Text ? "T" :
                    layer.SourceKind == PsdLayerKind.NonText ? "▧" : "?";
                groupsById.TryGetValue(layer.Id, out var projectedGroup);
                var node = Make(entry?.Workbench?.Name ?? layer.Name, parent, entry,
                    entry?.FileId ?? projectedGroup?.FileId ?? 0, layer.IsGroup, kind);
                node.LayerId = layer.Id;
                if (scrollLayers.Contains(layer.Id) && node.Tone == TreeTone.None) MarkNeutral(node, "滚动列表");
                var fields = differences[layer.Id].Where(diff => diff.CanApply || CanConfirmEquivalent(diff)).ToArray();
                if (fields.Length != 0 && !ButtonOwnsLayer(layer.Id))
                    node.ActionText = fields.Length == 1 && !NeedsAcknowledgement(fields[0])
                        ? (_selected.Contains(Key(fields[0])) ? "取消预览" : "预览到 Prefab") : "预览到 Prefab…";
                if (!ButtonOwnsLayer(layer.Id) && _prefabGroups.TryGetValue(layer.Id, out var group))
                {
                    node.ActionText = ReferenceEquals(_prefabGroup, group) ? "取消预览" : "预览到 Prefab";
                    node.ExtraChange = true;
                    node.Tooltip += "\n在对应成员的当前父级下补分组；先在右侧预览。";
                }
                node.Pending = pendingLayers.Contains(layer.Id);
                if (node.Pending) SetMark(node, TreeTone.Pending, "预览变更");
                if (buttonRow != null)
                {
                    node.Pending = true;
                    string pairText = layer.Id == _buttonPending.Group || layer.Id == _buttonPending.Background &&
                        buttonRow.FileId != _buttonPending.OldBackground ? "对应 " + buttonRow.Prefab.Name : "保留配对";
                    node.DifferenceText = node.DifferenceText == null ? pairText : $"{pairText} · {node.DifferenceText}";
                    SetMark(node, TreeTone.Pending, "预览变更");
                }
                else if (buttonChoice?.Choices.Count > 0)
                {
                    node.ExtraChange = true;
                    SetMark(node, TreeTone.Change, "按钮结构变更");
                }
                if (_snapshot.Find(layer.Id) == null)
                {
                    node.Tooltip += "\nWorkbench 设计分组，不是源 PSD 图层";
                    if (node.Tone == TreeTone.None) MarkNeutral(node, "设计分组");
                }
                else if (node.Name != layer.Name) node.Tooltip += "\nPSD 原名：" + layer.Name;
                return node;
            }
            if (aligned || projectedStructure != null)
            {
                var document = projectedStructure?.Document ?? _effective;
                var planChildren = (_choicePlan ?? _batchPlan ?? _currentPlan).Nodes.ToLookup(node => node.ParentId);
                void AddPlannedChildren(int? id, CompareNode parent)
                {
                    foreach (var planned in planChildren[id].OrderBy(node => node.SiblingIndex))
                    {
                        if (planned.Id == _owner?.CanvasAliasId) AddPlannedChildren(planned.Id, parent);
                        else AddPlannedChildren(planned.Id, AddLayer(document.Find(planned.Id), parent));
                    }
                }
                AddPlannedChildren(null, sourceContent);
            }
            else
            {
                void AddRawChildren(int? id, CompareNode parent)
                {
                    foreach (var layer in sourceChildren[id])
                        AddRawChildren(layer.Id, AddLayer(layer, parent));
                }
                AddRawChildren(null, sourceRoot);
            }

            CompareNode AddPrefab(PsdPrefabSyncSnapshotReader.HierarchyNode item, CompareNode parent)
            {
                byFile.TryGetValue(item.FileId, out var entry);
                var visualPreview = _buttonDraft;
                var previewHit = visualPreview != null && (visualPreview.Target == item.FileId ||
                    visualPreview.Choice.Container == item.FileId) ? visualPreview :
                    _buttonPreviews.Values.FirstOrDefault(preview => preview.Choice.Container == item.FileId || preview.Target == item.FileId);
                if (previewHit != null)
                    entry = previewHit.Rows.ByLayer[item.FileId == previewHit.Choice.Container ? previewHit.Choice.Group : previewHit.Choice.Background];
                var node = Make(item.Name, parent, entry, item.FileId, item.Children.Count != 0, "◇");
                node.AssetPath = item.Path;
                node.Tooltip += "\nPrefab 路径：" + item.Path;
                if (aligned && item == exportContent) MarkNeutral(node, "导出容器");
                if (_scrollListWrappers.Contains(item.FileId) && node.Tone == TreeTone.None) MarkNeutral(node, "滚动列表模板");
                if (item.FileId != 0)
                {
                    currentIds.Add(item.FileId);
                    if (!lostAllPairs && InScope(item) && entry == null && previousIds.Count != 0 && !previousIds.Contains(item.FileId))
                    {
                        SetMark(node, TreeTone.Prefab, "Prefab 新增");
                        node.ExtraChange = true;
                        _prefabTopologyCount++;
                    }
                }
                if (_buttonOptions.TryGetValue(item.FileId, out var buttonChoice))
                {
                    node.ExtraChange = true;
                    node.StructureReason = buttonChoice.Reason;
                    node.Pending = ReferenceEquals(_buttonPending, buttonChoice);
                    SetMark(node, node.Pending ? TreeTone.Pending : TreeTone.Change, "按钮结构变更");
                    if (buttonChoice.Reason != null) node.Tooltip += "\n" + buttonChoice.Reason;
                    if (buttonChoice.Choices.Count != 0)
                        node.ActionText = node.Pending ? "取消预览" : "预览到 Workbench";
                }
                else if (_buttonPending != null && _buttonDraft == null && _buttonPending.Choices.ContainsKey(item.FileId))
                {
                    node.Pending = true;
                    SetMark(node, TreeTone.Pending, "可选背景");
                }
                else if (_structureOptions.TryGetValue(item.FileId, out var draft))
                {
                    node.ExtraChange = true;
                    node.StructureReason = draft.Reason;
                    if (_structureQueue.ContainsKey(item.FileId))
                    {
                        node.Pending = true;
                        node.Tooltip += "\n左侧正在预览此结构。";
                        SetMark(node, TreeTone.Pending, "待应用");
                        node.ActionText = "取消预览";
                    }
                    else if (draft.Quick != null)
                    {
                        SetMark(node, TreeTone.Prefab, $"移动 {draft.Members.Count} 项");
                        node.Tooltip += $"\n新增容器；移动 {draft.Members.Count} 个已配对节点，不改变绘制顺序。";
                        node.ActionText = "预览到 Workbench";
                    }
                    else
                    {
                        if (draft.Members.Count == 0)
                            SetMark(node, TreeTone.Unpaired, "不可采纳");
                        else node.ActionText = "预览到 Workbench…";
                        if (draft.Reason != null) node.Tooltip += "\n" + draft.Reason;
                    }
                }
                if (item == scopedContent && _canvasContentIssue != null)
                {
                    SetMark(node, TreeTone.Change, "画布容器变化");
                    node.DifferenceText = _canvasContentIssue;
                    node.Tooltip += "\n" + _canvasContentIssue;
                    node.ExtraChange = true;
                }
                if (node.ActionText == null && item != scopedContent && CanRegisterContent(item.FileId, version))
                {
                    node.RegisterCanvas = true;
                    node.ActionText = "登记为画布容器";
                    node.ExtraChange = true;
                }
                if (entry != null && stagedFieldLayers.Contains(entry.LayerId))
                {
                    var changes = fieldsByLayer[entry.LayerId].ToArray();
                    var rename = changes.FirstOrDefault(change => change.Reason == null &&
                        !change.Field.ConfirmOnly && change.Field.Field == PsdSyncField.Name);
                    if (rename.Field != null)
                    {
                        node.Tooltip = rename.Field.Proposed + node.Tooltip.Substring(node.Name.Length);
                        node.Name = rename.Field.Proposed;
                    }
                    node.Pending = true;
                    bool blocked = changes.Any(change => change.Reason != null);
                    SetMark(node, blocked ? TreeTone.Conflict : TreeTone.Pending, blocked ? "需重新审核" : "预览变更");
                    foreach (var change in changes) node.Tooltip += "\n" + DescribeFieldDraft(change.Field, change.Reason);
                }
                var childText = item.Children.Count == 1 ? item.Children[0] : null;
                var layer = entry == null ? null : _snapshot.Find(entry.LayerId);
                bool collapse = aligned && layer?.SourceKind == PsdLayerKind.Text && item.IsPlainRect &&
                    childText != null && childText.HasCanonicalTextOffset && IsHistorical(item) && IsHistorical(childText) &&
                    !byFile.ContainsKey(childText.FileId) && !differences[entry.LayerId].Any(row =>
                        row.Field == PsdSyncField.Parent || row.Field == PsdSyncField.Order) &&
                    (childText.Name == entry.Workbench?.Name ||
                     (childText.Name == "Text" && item.Name == entry.Workbench?.Name));
                if (collapse)
                {
                    currentIds.Add(childText.FileId);
                    if (childText.Name == entry.Workbench?.Name && !stagedFieldLayers.Contains(entry.LayerId))
                        node.Name = childText.Name;
                    node.Tooltip += "\nTMP 实际路径：" + childText.Path;
                    node.Folder = false;
                    node.Kind = "T";
                    if (node.Tone == TreeTone.None) MarkNeutral(node, "文字包装");
                }
                else
                {
                    CompareNode previewGroup = null;
                    foreach (var child in item.Children)
                    {
                        if (_prefabGroup == null || _prefabGroup.ParentFileId != item.FileId || !groupedPrefabMembers.Contains(child.FileId))
                        {
                            AddPrefab(child, node);
                            continue;
                        }
                        if (previewGroup == null)
                        {
                            previewGroup = Make(_prefabGroup.Name, node, null, 0, true, null);
                            previewGroup.LayerId = _prefabGroup.LayerId;
                            previewGroup.Pending = true;
                            SetMark(previewGroup, TreeTone.Pending, "预览新增");
                        }
                        var moved = AddPrefab(child, previewGroup);
                        if (!moved.Pending) SetMark(moved, TreeTone.Pending, "预览移动");
                        moved.Pending = true;
                    }
                }
                return node;
            }
            var rightRoots = new List<CompareNode> { AddPrefab(hierarchy, null) };
            CompareNode removed = null;
            string historicalScope = historyById[version.ContentFileId].FirstOrDefault()?.HierarchyPath;
            foreach (var previous in exported.Where(item => !lostAllPairs && !currentIds.Contains(item.FileId) &&
                !byFile.ContainsKey(item.FileId) && !_scrollListWrappers.Contains(item.FileId) && (version.ContentFileId == 0 ||
                    historicalScope != null && item.HierarchyPath?.StartsWith(historicalScope + "/", StringComparison.Ordinal) == true)))
            {
                if (removed == null)
                {
                    removed = Make("Prefab 历史删除", null, null, 0, true, null);
                    rightRoots.Add(removed);
                }
                string path = previous.HierarchyPath ?? "";
                string leaf = path.Substring(path.LastIndexOf('/') + 1);
                var node = Make(leaf, removed, null, previous.FileId, false, "◇");
                node.Tooltip += "\n历史路径：" + path;
                SetMark(node, TreeTone.Prefab, "已删除");
                node.ExtraChange = true;
                _prefabTopologyCount++;
            }
            _sourceTree.Roots = new[] { sourceRoot };
            _prefabTree.Roots = rightRoots;
        }

        private static void MarkNeutral(CompareNode node, string badge)
        {
            node.Neutral = true;
            node.Badge = badge;
            node.Tooltip += "\n" + badge;
        }

        private static void SetMark(CompareNode node, TreeTone tone, string badge)
        {
            node.Tone = tone;
            node.Badge = badge;
            node.Tooltip += "\n" + badge;
        }

        private static void MarkLayer(CompareNode node, PsdSyncEntry entry, PsdSyncEntry before,
            IEnumerable<PsdSyncDifference> differences)
        {
            var changed = differences.ToArray();
            if (changed.Length == 0) return;
            if (entry.FileId != 0 && entry.Prefab == null)
                SetMark(node, TreeTone.Prefab, before?.Prefab != null ? "Prefab 已删除" : "Prefab 缺失");
            else if (entry.Psd == null && entry.Workbench == null)
                SetMark(node, TreeTone.Source, before?.Psd != null || before?.Workbench != null ? "源侧已删除" : "源侧缺失");
            else if (changed.Any(row => row.Status == PsdSyncStatus.Conflict))
                SetMark(node, TreeTone.Conflict, "冲突");
            else if (changed.Any(row => (row.Field == PsdSyncField.ScrollList || row.Field == PsdSyncField.Position) &&
                row.Prefab?.StartsWith("无法核实位置", StringComparison.Ordinal) == true))
                SetMark(node, TreeTone.Unpaired, "无法核实位置");
            else if (changed.Any(row => row.Status == PsdSyncStatus.Unmapped))
                SetMark(node, TreeTone.Unpaired, "未配对");
            else if (changed.Any(row => row.Status == PsdSyncStatus.Unbased))
                SetMark(node, TreeTone.Unpaired, changed.All(row => row.Field == PsdSyncField.Order)
                    ? "顺序待核对" : "无基线");
            else if (changed.Any(row => row.Field == PsdSyncField.ScrollList))
                SetMark(node, TreeTone.Change, "滚动结构变化");
            else if (changed.Any(row => row.Field == PsdSyncField.Parent || row.Field == PsdSyncField.Order))
                SetMark(node, TreeTone.Change, "结构变化");
            else if (changed.All(row => row.Status == PsdSyncStatus.SourceOnly))
                SetMark(node, TreeTone.Source, "仅源侧");
            else if (changed.All(row => row.Status == PsdSyncStatus.PrefabOnly))
                SetMark(node, TreeTone.Prefab, "仅 Prefab");
            else
                SetMark(node, TreeTone.Change, "字段变动");
            node.Tooltip += $" · {changed.Length} 项";
        }

        private void RenderTrees()
        {
            string search = (Q<TextField>("search").value ?? "").Trim();
            string filter = Q<DropdownField>("filter").value;
            bool Matches(string value) => value != null && value.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
            var matchingFields = DisplayDifferences().Where(Passes).Select(row => row.LayerId).ToHashSet();
            _visibleLayers.Clear();
            foreach (var entry in _current)
                if ((_lostAllPairs || matchingFields.Contains(entry.LayerId)) && (search.Length == 0 ||
                    Matches(entry.LayerId.ToString(CultureInfo.InvariantCulture)) ||
                    (entry.FileId != 0 && Matches(entry.FileId.ToString(CultureInfo.InvariantCulture))) ||
                    Matches(entry.Workbench?.Name) || Matches(entry.Psd?.Name) || Matches(entry.Prefab?.Name)))
                    _visibleLayers.Add(entry.LayerId);

            bool showPreviews = _batchPreview != null || _choicePreview != null || _draftFields.Count != 0 ||
                _prefabGroup != null || _buttonPending != null;
            bool Include(CompareNode node) => showPreviews && node.Pending ||
                (node.LayerId.HasValue && _visibleLayers.Contains(node.LayerId.Value)) ||
                (filter == Filters[3] && node.LayerId.HasValue && _prefabGroups.ContainsKey(node.LayerId.Value) && Matches(node.Name)) ||
                ((_lostAllPairs || filter == Filters[4]) && Matches(node.Name) && (node.LayerId == null || node.Pending)) ||
                (filter == Filters[0] && (node.ExtraChange || node.Pending || node.LayerId.HasValue && _queuedLayers.Contains(node.LayerId.Value)) &&
                    (search.Length == 0 || Matches(node.Tooltip)));
            _linkingTrees = true;
            try
            {
                FillTree(_sourceTree, Include);
                FillTree(_prefabTree, Include);
            }
            finally { _linkingTrees = false; }
            ShowSelection(_sourceTree, reveal: false);
            ShowSelection(_prefabTree, reveal: false);
        }

        private void FillTree(CompareTree tree, Func<CompareNode, bool> include)
        {
            tree.VisibleNodes.Clear();
            tree.VisibleLayers.Clear();
            tree.VisibleFiles.Clear();
            TreeViewItemData<CompareNode>? Project(CompareNode node)
            {
                var children = new List<TreeViewItemData<CompareNode>>();
                foreach (var child in node.Children)
                    if (Project(child) is TreeViewItemData<CompareNode> item) children.Add(item);
                if (children.Count == 0 && !include(node)) return null;
                tree.VisibleNodes.Add(node.Id, node);
                if (node.LayerId.HasValue) tree.VisibleLayers.Add(node.LayerId.Value, node);
                if (node.FileId != 0 && (tree != _prefabTree || node.AssetPath != null))
                    tree.VisibleFiles.TryAdd(node.FileId, node);
                return new TreeViewItemData<CompareNode>(node.Id, node, children);
            }
            var roots = new List<TreeViewItemData<CompareNode>>();
            foreach (var node in tree.Roots)
                if (Project(node) is TreeViewItemData<CompareNode> item) roots.Add(item);
            tree.View.SetRootItems(roots);
            tree.View.Rebuild();
            tree.View.ExpandAll();
            tree.View.EnableInClassList("sync-hidden", roots.Count == 0);
            tree.Empty.EnableInClassList("sync-hidden", roots.Count != 0);
            tree.Empty.text = _current.Count == 0 ? "暂无已关联快照。" : "此侧没有符合筛选的节点。";
        }

        private static bool Contains(CompareTree tree, CompareNode node)
            => node != null && tree.VisibleNodes.TryGetValue(node.Id, out var found) && found == node;

        private void ShowSelection(CompareTree tree, bool reveal)
        {
            CompareNode item = null;
            if (tree == _focusedTree && Contains(tree, _focusedNode)) item = _focusedNode;
            if (item == null && _layerId.HasValue) tree.VisibleLayers.TryGetValue(_layerId.Value, out item);
            if (item == null && !_lostAllPairs && _focusedNode != null && _focusedNode.FileId != 0 &&
                (_batchPreview != null || _choicePreview != null) && _focusedNode.Pending)
                tree.VisibleFiles.TryGetValue(_focusedNode.FileId, out item);
            SelectTreeNode(tree, item, reveal);
        }

        private void SelectTreeNode(CompareTree tree, CompareNode item, bool reveal)
        {
            _linkingTrees = true;
            try
            {
                if (item != null && reveal)
                {
                    var parents = new Stack<int>();
                    for (var parent = item.Parent; parent != null; parent = parent.Parent) parents.Push(parent.Id);
                    foreach (int id in parents) if (!tree.View.IsExpanded(id)) tree.View.ExpandItem(id);
                }
                tree.View.SetSelectionByIdWithoutNotify(item == null ? Array.Empty<int>() : new[] { item.Id });
                if (item != null && reveal) tree.View.ScrollToItemById(item.Id);
            }
            finally { _linkingTrees = false; }
        }

        private bool CanConfirmEquivalent(PsdSyncDifference difference)
        {
            if (difference.Field == PsdSyncField.ScrollList || ButtonOwnsLayer(difference.LayerId)) return false;
            if (difference.Status != PsdSyncStatus.Unbased || difference.CanApply ||
                difference.Field == PsdSyncField.Parent || difference.Field == PsdSyncField.Order) return false;
            string key = Key(difference);
            if (_equivalent.TryGetValue(key, out bool result)) return result;
            var current = _current.FirstOrDefault(entry => entry.LayerId == difference.LayerId);
            return _equivalent[key] = IsEquivalentReview(difference, _current, current, Baseline(difference.LayerId));
        }

        private static bool IsEquivalentReview(PsdSyncDifference difference, IReadOnlyList<PsdSyncEntry> entries,
            PsdSyncEntry current, PsdSyncEntry baseline)
        {
            if (current == null || difference.Status != PsdSyncStatus.Unbased || difference.CanApply ||
                difference.Field == PsdSyncField.Parent || difference.Field == PsdSyncField.Order ||
                difference.Field == PsdSyncField.ScrollList) return false;
            if (difference.Field == PsdSyncField.Position && !PsdPrefabSyncSnapshotReader.PositionFramesMatch(entries, current))
                return false;
            try
            {
                PsdPrefabSyncPlanner.Advance(baseline, current, difference.Field);
                return true;
            }
            catch (InvalidOperationException) { return false; }
        }

        private PsdSyncEntry Baseline(int layerId) => FindVersion(_config, _versionGuid)?.Entries?.FirstOrDefault(entry => entry.LayerId == layerId);
        private static string Key(PsdSyncDifference difference) => difference.LayerId.ToString(CultureInfo.InvariantCulture) + ":" + (int)difference.Field;
        private static bool NeedsAcknowledgement(PsdSyncDifference difference)
            => difference.Status == PsdSyncStatus.Conflict || difference.Status == PsdSyncStatus.Unbased || difference.Status == PsdSyncStatus.PrefabOnly;

        private void OpenDetails(CompareTree tree, CompareNode node, bool forApply = false)
        {
            bool same = _detailsOpen && _focusedTree == tree && _focusedNode == node;
            FocusReviewNode(tree, node, false);
            _detailsOpen = !same || forApply;
            _detailsForApply = forApply;
            RenderDetails();
        }

        private void CloseDetails()
        {
            _detailsOpen = false;
            _detailsForApply = false;
            RenderDetails();
        }

        private void RenderDetails() => RenderDetails(revealSource: _detailsForApply);

        private void RenderDetails(bool revealSource)
        {
            var host = Q<ScrollView>("details");
            var panel = Q<VisualElement>("detailsPanel");
            if (host == null) return;
            host.Clear();
            bool visible = _detailsOpen && !_lostAllPairs && _treePick == null &&
                _focusedTree != null && Contains(_focusedTree, _focusedNode);
            panel.EnableInClassList("sync-hidden", !visible);
            if (!visible)
            {
                _detailsOpen = false;
                _detailsForApply = false;
                return;
            }
            var header = Q<Label>("detailTitle");
            header.text = _focusedNode.Name;
            header.tooltip = _focusedNode.Name;
            if (!_layerId.HasValue)
            {
                var info = new Label(_focusedNode.Tooltip.Substring(_focusedNode.Name.Length).TrimStart());
                info.AddToClassList("sync-note");
                host.Add(info);
                return;
            }
            var entry = _current.FirstOrDefault(item => item.LayerId == _layerId.Value);
            var identity = new Label($"图层 ID：{_layerId.Value}" + (entry != null && entry.FileId != 0 ? $"　·　fileID：{entry.FileId}" : ""));
            identity.AddToClassList("sync-note");
            host.Add(identity);
            if (_focusedTree == _prefabTree && _focusedNode != null &&
                _structureOptions.TryGetValue(_focusedNode.FileId, out var structure) && structure.Reason != null)
                host.Add(StructureNote(structure.Reason));
            if (_focusedNode.StructureReason != null && _buttonOptions.ContainsKey(_focusedNode.FileId))
                host.Add(StructureNote(_focusedNode.StructureReason));
            if (_prefabTree.VisibleLayers.TryGetValue(_layerId.Value, out var prefabNode) && prefabNode.AssetPath != null)
            {
                var path = new Label("Prefab 实际路径：" + prefabNode.AssetPath);
                path.AddToClassList("sync-note");
                host.Add(path);
            }
            var fields = DisplayDifferences().Where(d => d.LayerId == _layerId.Value &&
                ((d.Status != PsdSyncStatus.Consistent && Passes(d)) || revealSource && (d.CanApply || CanConfirmEquivalent(d)) ||
                    _selected.Contains(Key(d)) || _reviewAgain.ContainsKey(Key(d)))).ToList();
            if (fields.Count == 0 && _focusedNode.StructureReason == null)
                host.Add(StructureNote("此节点没有待审核字段。"));
            foreach (var difference in fields)
            {
                string key = Key(difference);
                bool equivalent = CanConfirmEquivalent(difference);
                bool supported = !ButtonOwnsLayer(difference.LayerId) && (difference.CanApply || equivalent);
                bool canKeepPosition = difference.Field == PsdSyncField.Position && difference.Status == PsdSyncStatus.PrefabOnly &&
                    !ButtonOwnsLayer(difference.LayerId) && _current is PrefabSyncReadResult read &&
                    _differences.Contains(difference) && read.KeepPositionCandidates.ContainsKey(difference.LayerId);
                var row = new VisualElement();
                row.AddToClassList("sync-field");
                var heading = new Label(difference.Field == PsdSyncField.Order && difference.Status == PsdSyncStatus.Unbased
                    ? "顺序待核对" : FieldName(difference.Field) + " · " + StatusName(difference.Status)) { name = "field_" + key };
                heading.AddToClassList("sync-field-title");
                row.Add(heading);
                var columns = new VisualElement();
                columns.AddToClassList("sync-columns");
                AddColumn(columns, "Workbench 有效值", difference.Workbench);
                AddColumn(columns, "Prefab 当前值", difference.Prefab);
                row.Add(columns);
                var reference = new Foldout { name = "fieldReference", text = "基线 / PSD 原值", value = false };
                reference.AddToClassList("sync-field-reference");
                var references = new VisualElement();
                references.AddToClassList("sync-columns");
                AddColumn(references, "基线", difference.Baseline);
                AddColumn(references, "PSD 原值", difference.Psd);
                reference.Add(references);
                row.Add(reference);
                var proposed = new Label(canKeepPosition ? "仅保存审核记录，不改变两边的位置。" :
                    equivalent ? "仅确认当前字段等价并建立基线，不修改 Prefab。" : "拟采用：" + (difference.Proposed ?? "无可执行决议"));
                proposed.AddToClassList("sync-note");
                row.Add(proposed);
                if (_reviewAgain.TryGetValue(key, out var prior)) row.Add(StructureNote("需重新审核：" + prior.Reason));
                var choose = new Toggle(equivalent ? "加入预览：仅保存审核记录" : "加入预览：提交到 Prefab") { name = "stageField_" + key };
                choose.SetValueWithoutNotify(_selected.Contains(key));
                choose.SetEnabled(!_stale && !_busy && supported && (!NeedsAcknowledgement(difference) || _acknowledged.Contains(key)));
                choose.RegisterValueChangedCallback(evt =>
                {
                    SetFieldDraft(key, evt.newValue);
                    RefreshDraftPresentation(renderDetails: false);
                });
                if (NeedsAcknowledgement(difference) && supported)
                {
                    var acknowledgement = new Toggle(equivalent ? "我已核对字段与参考值，明确确认当前等价" :
                        difference.Status == PsdSyncStatus.Unbased ? "无历史基线：我明确采纳显示的源值（可能覆盖 Prefab）" :
                        "我明确采纳显示的 PSD / Workbench 源决议，覆盖 Prefab 此字段") { name = "fieldAcknowledgement" };
                    acknowledgement.AddToClassList("sync-warning");
                    acknowledgement.SetValueWithoutNotify(_acknowledged.Contains(key));
                    acknowledgement.SetEnabled(!_stale && !_busy);
                    acknowledgement.RegisterValueChangedCallback(evt =>
                    {
                        if (evt.newValue) _acknowledged.Add(key);
                        else
                        {
                            _acknowledged.Remove(key);
                            SetFieldDraft(key, false);
                            choose.SetValueWithoutNotify(false);
                            RefreshDraftPresentation(renderDetails: false);
                        }
                        choose.SetEnabled(evt.newValue && !_stale && !_busy);
                    });
                    row.Add(acknowledgement);
                }
                if (canKeepPosition)
                {
                    var keep = new Button(() => KeepPrefabPosition(difference.LayerId))
                    {
                        name = "keepPrefabPosition_" + difference.LayerId.ToString(CultureInfo.InvariantCulture),
                        text = "保留 Prefab 位置",
                        tooltip = "仅保存审核记录；任一侧位置或配对改变后会重新提示。"
                    };
                    keep.SetEnabled(!_stale && !_busy && _token != null);
                    row.Add(keep);
                    if (HasDraftBeforeKeepingPosition()) row.Add(StructureNote("请先确认或取消当前预览，再保留位置。"));
                }
                else if (!supported)
                {
                    string text = difference.Field == PsdSyncField.ScrollList
                        ? "只读：不会自动给已有 Prefab 加、删或重建滚动组件。要按当前标记重新生成，可另存为副本。"
                        : difference.Field == PsdSyncField.Parent || difference.Field == PsdSyncField.Order
                        ? "层级和顺序不能当字段提交：请使用右树容器行的结构操作。"
                        : difference.Status == PsdSyncStatus.Consistent ? "字段已一致，无需提交；不会自动接受其他字段。"
                        : difference.Status == PsdSyncStatus.PrefabOnly ? "仅 Prefab 发生变化：本批保留此值，不写回 PSD / Workbench，也不自动覆盖。"
                        : difference.HasSourceConflict ? "PSD 与 Workbench 各自变化且存在分歧：本批拒绝代替你决议，请先在工作台处理源侧差异。"
                        : difference.Status == PsdSyncStatus.Unmapped ? "稳定身份未配对：请先在关联区明确确认或修正 fileID，不按名称自动覆盖。"
                        : "仅审阅，不可提交：结构变化或无法验证的布局坐标。位置需同父级且中心布局坐标可验证；不满足条件时保持原值。";
                    var reason = new Label(text);
                    reason.AddToClassList(difference.Status == PsdSyncStatus.Consistent ? "sync-note" : "sync-warning");
                    row.Add(reason);
                }
                if (supported) row.Add(choose);
                host.Add(row);
            }
        }

        private bool HasDraftBeforeKeepingPosition() => _draftFields.Count != 0 || _reviewAgain.Count != 0 ||
            _structureQueue.Count != 0 || _structureDraft != null || _choicePreview != null || _prefabGroup != null ||
            _buttonPending != null || _buttonDraft != null || _treePick != null ||
            _suggestions.Any(row => row.Approved || row.ManuallySelected) ||
            CanPromoteExistingCandidate() && Q<Toggle>("makePrimary").value;

        private void KeepPrefabPosition(int layerId)
        {
            if (_busy || _stale || _token == null || !(_current is PrefabSyncReadResult read) ||
                !read.KeepPositionCandidates.TryGetValue(layerId, out var expected)) return;
            if (HasDraftBeforeKeepingPosition())
            {
                SetMessage("请先保存或放弃已有的预览或配对草稿，再保留 Prefab 位置。", true);
                return;
            }
            try
            {
                var token = _token;
                PsdPrefabSyncRepository.KeepPrefabPosition(_snapshot, _effective, _currentPlan, _structure, _versionGuid,
                    expected, () => token.Matches(this, true, true));
                RefreshComparison();
                SetMessage(_stale ? "已保存位置审核记录，但重新读取失败。" : "已保留 Prefab 位置；只保存了审核记录。", _stale);
            }
            catch (Exception exception) when (exception is InvalidOperationException || exception is IOException || exception is ArgumentException)
            {
                CheckFreshness();
                SetMessage("未保存位置审核记录：" + exception.Message, true);
            }
        }

        private static void AddColumn(VisualElement parent, string title, string value)
        {
            var column = new VisualElement();
            column.AddToClassList("sync-column");
            var label = new Label(title);
            label.AddToClassList("sync-column-title");
            column.Add(label);
            var content = new Label(value ?? "（不存在 / 无基线）");
            content.AddToClassList("sync-value");
            content.selection.isSelectable = true;
            column.Add(content);
            parent.Add(column);
        }

        private void SelectSafe()
        {
            if (_stale || _busy || _token == null || _treePick != null) return;
            foreach (var difference in _differences.Where(d => d.CanApply && d.Status == PsdSyncStatus.SourceOnly
                && !ButtonOwnsLayer(d.LayerId) && _visibleLayers.Contains(d.LayerId) && Passes(d)))
                SetFieldDraft(Key(difference), true);
            RefreshDraftPresentation();
        }

        private void ApplySelection(Func<string, bool> confirm)
        {
            if (_busy || _token == null || _selected.Count == 0) return;
            if (_structureQueue.Count != 0 || _structureDraft != null || _prefabGroup != null || _buttonPending != null)
            {
                SetMessage("请先确认或取消待应用的结构，再提交 Prefab 字段。", true);
                return;
            }
            var token = _token;
            string structureResult = _appliedStructureCount > 0 ? $"Workbench 结构已独立保存（{_appliedStructureCount} 项）。" : "";
            try
            {
                if (_stale || !token.Matches(this, true, true)) throw new InvalidOperationException("比较快照已过期。请重新读取 / 比较后再次勾选，尚未写入。");
                var selected = _differences.Where(d => _selected.Contains(Key(d))).ToList();
                if (selected.Count != _selected.Count || selected.Any(d => ButtonOwnsLayer(d.LayerId) ||
                    (!d.CanApply && !CanConfirmEquivalent(d)) || (NeedsAcknowledgement(d) && !_acknowledged.Contains(Key(d)))))
                    throw new InvalidOperationException("选择中包含不支持或尚未独立确认的字段。");
                var patch = selected.Where(d => d.CanApply).ToList();
                if (!confirm($"目标：{_prefabPath}\n提交 {selected.Count} 个字段，其中 {patch.Count} 个交由安全补丁核实。\n仅推进选中且重读验证成功的字段基线；其他差异保持待审。\n此操作不写回 PSD 或工作台配置。")) return;
                if (!ReferenceEquals(_token, token) || !token.Matches(this, true, true) || !_selected.SetEquals(selected.Select(Key)) ||
                    _structureQueue.Count != 0 || _structureDraft != null || _prefabGroup != null || _buttonPending != null)
                    throw new InvalidOperationException("确认期间文件、工作台或选择发生变化，未提交。请重新比较。");
                _busy = true;
                UpdateActions();
                // 补丁保存后 Prefab 字节会变化，因此回调 gate 只冻结 PSD、工作台及配置；Prefab 身份/字节由补丁自身再次核实。
                Func<bool> gate = () => ReferenceEquals(_token, token) && token.Matches(this, false, true);
                Action advance = () =>
                {
                    if (!gate()) throw new InvalidOperationException("基线保存前源上下文或配置已发生变化。");
                    var activeVersion = FindVersion(_config, _versionGuid);
                    var verified = PsdPrefabSyncSnapshotReader.Read(_document(), _currentPlan, _prefabPath, _current,
                        activeVersion?.ObjectsAtExport, activeVersion?.ContentFileId ?? 0);
                    var config = LoadOrCreate();
                    try
                    {
                        var version = FindVersion(config, _versionGuid);
                        if (version == null) throw new InvalidOperationException("关联版本已被移除。");
                        if (version.Entries == null) version.Entries = new List<PsdSyncEntry>();
                        foreach (var difference in selected)
                        {
                            var entry = verified.FirstOrDefault(e => e.LayerId == difference.LayerId);
                            if (entry == null) throw new InvalidOperationException("核实重读缺少所选图层。");
                            if (difference.Field == PsdSyncField.Position && !PsdPrefabSyncSnapshotReader.PositionFramesMatch(verified, entry))
                                throw new InvalidOperationException("核实重读无法确认同一位置坐标原点，拒绝保存基线。");
                            int index = version.Entries.FindIndex(e => e.LayerId == difference.LayerId);
                            var next = PsdPrefabSyncPlanner.Advance(index >= 0 ? version.Entries[index] : null, entry, difference.Field);
                            if (index >= 0) version.Entries[index] = next; else version.Entries.Add(next);
                        }
                        if (!gate()) throw new InvalidOperationException("核实过程中源或配置变化，拒绝保存基线。");
                        if (patch.Count == 0 && !token.Matches(this, true, true))
                            throw new InvalidOperationException("等价字段重读后 Prefab 已变化，拒绝保存基线。");
                        PsdPrefabSyncRepository.Save(config);
                    }
                    finally { DestroyImmediate(config); }
                };
                if (patch.Count > 0)
                {
                    if (!token.Matches(this, true, true)) throw new InvalidOperationException("提交前 Prefab 或源上下文已变化。");
                    PsdPrefabSyncPatcher.Apply(_prefabPath, _current, patch, gate, advance);
                }
                else
                {
                    if (!token.Matches(this, true, true)) throw new InvalidOperationException("等价确认前快照已变化。");
                    advance();
                }
                _busy = false;
                var pendingReview = _reviewAgain.ToArray();
                NotifyAssociationChanged();
                RefreshComparison();
                if (!_stale)
                {
                    foreach (var pair in pendingReview) _reviewAgain[pair.Key] = pair.Value;
                    if (pendingReview.Length != 0) RefreshDraftPresentation();
                    SetMessage($"{structureResult}已核实并提交 {selected.Count} 个 Prefab 字段。未选中的差异未被接受。", false);
                }
            }
            catch (Exception exception)
            {
                _stale = true;
                _selected.Clear();
                _acknowledged.Clear();
                UpdateStructureQueue(Array.Empty<PsdWorkbenchStructureOperation>());
                SetMessage(structureResult + "Prefab 字段提交失败：" + exception.Message + " 请重新读取后核对当前状态。", true);
                RenderDetails();
            }
            finally { _busy = false; UpdateActions(); }
        }

        private void CheckFreshness()
        {
            if (_busy) return;
            if (_token != null && !_stale && (!_token.Matches(this, true, false) ||
                _buttonOptions.Count != 0 && _buttonImageToken?.Matches(false) != true))
            {
                _stale = true;
                _selected.Clear();
                _acknowledged.Clear();
                _reviewAgain.Clear();
                _prefabGroup = null;
                _prefabGroupIssue = null;
                _buttonPending = null;
                _buttonDraft = null;
                UpdateStructureQueue(Array.Empty<PsdWorkbenchStructureOperation>());
                SetMessage("快照已过期：工作台、PSD、Prefab 或配置发生变化。已禁用提交，请重新读取 / 比较。", true);
                RenderDetails();
            }
            UpdateActions();
        }

        private void UpdateActions()
        {
            if (Q<Button>("apply") == null) return;
            bool connected = Connected();
            Q<Button>("refresh").SetEnabled(!_busy && connected);
            var applyFields = Q<Button>("apply");
            bool writesPrefab = _prefabGroup != null || _differences.Any(difference => difference.CanApply && _selected.Contains(Key(difference)));
            applyFields.text = _prefabGroup != null ? "提交分组到 Prefab" : writesPrefab
                ? $"提交选中改动到 Prefab（{_selected.Count}）" : "仅保存审核记录";
            bool pendingWorkbench = _structureQueue.Count != 0 || _structureDraft != null || _buttonPending != null;
            applyFields.SetEnabled(!_busy && connected && !_stale && !_lostAllPairs && _token != null && !pendingWorkbench &&
                (_selected.Count > 0 || _prefabGroup != null));
            applyFields.tooltip = pendingWorkbench ? "先保存或取消左列 Workbench 预览。" :
                writesPrefab ? "只提交已预览的支持项，不重新生成 Prefab。" : "只更新审核基线，不修改 Prefab。";
            var bulkPreview = Q<Button>("selectSafe");
            bool canBulkPreview = _differences.Any(d => d.CanApply && d.Status == PsdSyncStatus.SourceOnly &&
                !ButtonOwnsLayer(d.LayerId) && _visibleLayers.Contains(d.LayerId) && Passes(d) && !_selected.Contains(Key(d)));
            bulkPreview.EnableInClassList("sync-hidden", !canBulkPreview);
            bulkPreview.SetEnabled(!_busy && connected && !_stale && !_lostAllPairs && _token != null && _treePick == null);
            Q<VisualElement>("prefabDraft").EnableInClassList("sync-hidden",
                _prefabGroup == null && _prefabGroupIssue == null && _selected.Count + _reviewAgain.Count == 0);
            Q<Button>("clearPrefabPreview").SetEnabled(!_busy);
            Q<Button>("suggest").SetEnabled(!_busy && connected && Q<ObjectField>("candidate").value != null);
            Q<Button>("recommend").SetEnabled(!_busy && connected && IsPrefab(_recommendation));
            Q<Button>("repair").EnableInClassList("sync-hidden", _missingPairs.Count == 0);
            Q<Button>("repair").SetEnabled(!_busy && connected && !_stale && _missingPairs.Count > 0);
            Q<Button>("openPairRepair").SetEnabled(!_busy && connected && !_stale && _missingPairs.Count > 0);
            Q<Button>("openAssociation").SetEnabled(!_busy && connected);
            Q<Button>("register").SetEnabled(!_busy && connected && _associationToken != null && CanSaveDraft() &&
                _associationToken.Matches(this, true, false));
            Q<Button>("discardPairs").SetEnabled(!_busy && _associationToken != null);
            Q<ObjectField>("candidate").SetEnabled(!_busy && connected);
            bool canPromote = CanPromoteExistingCandidate();
            var makePrimary = Q<Toggle>("makePrimary");
            makePrimary.SetEnabled(!_busy && connected && (!_repairingVersion || canPromote));
            Q<Button>("register").text = canPromote && makePrimary.value ? "确认设为主 Prefab" : "保存已勾选配对（不建立基线）";
            Q<DropdownField>("version").SetEnabled(!_busy && _versionGuids.Count > 0);
            Q<DropdownField>("filter").SetEnabled(!_busy && !_lostAllPairs);
            Q<DropdownField>("treeProjection").SetEnabled(!_busy && !_lostAllPairs);
            bool canStage = CanStageStructure() && connected;
            int structureCount = _structureQueue.Count + (_detailOperation == null ? 0 : 1) + (_buttonDraft == null ? 0 : 1);
            var applyStructure = Q<Button>("applyStructure");
            applyStructure.text = _buttonPending != null ? "保存对应关系" : $"保存结构到 Workbench（{structureCount}）";
            applyStructure.tooltip = _buttonPending != null
                ? "只保存本版本的节点对应关系，不改 Prefab 或 PSD。"
                : "只保存 Workbench 结构，不改 Prefab 或 PSD。";
            bool canRemapButton = !_busy && connected && !_stale && _token != null;
            applyStructure.SetEnabled(_buttonPending != null ? canRemapButton && _buttonDraft != null :
                canStage && (_structureDraft != null ? _detailOperation != null : _batchPreview != null));
            Q<VisualElement>("workbenchDraft").EnableInClassList("sync-hidden",
                _structureQueue.Count == 0 && _structureDraft == null && _buttonPending == null);
            Q<Button>("clearStructureQueue").SetEnabled(!_busy);
            int differenceCount = DisplayDifferences().Count(d => d.Status != PsdSyncStatus.Consistent && !IsGroupedDifference(d)) +
                _prefabTopologyCount + _buttonOptions.Count + (_canvasContentIssue == null ? 0 : 1);
            Q<Label>("status").text = !connected ? "工作台未连接，写入已禁用" : _stale ? "快照已过期，提交已禁用" :
                _lostAllPairs ? "待修复配对，尚未判定差异" : _hierarchy == null ? "尚未比较" :
                differenceCount == 0 ? "当前可审核项目无差异" : $"{_current.Count} 层 · {differenceCount} 项差异";
        }

        private void SetMessage(string text, bool error)
        {
            _message = text;
            var label = Q<Label>("message");
            if (label == null) return;
            label.text = _message;
            label.EnableInClassList("sync-error", error);
        }

        private static string FieldName(PsdSyncField field)
        {
            switch (field)
            {
                case PsdSyncField.Presence: return "存在性";
                case PsdSyncField.Name: return "名称";
                case PsdSyncField.Position: return "位置";
                case PsdSyncField.Parent: return "父级";
                case PsdSyncField.Order: return "顺序";
                case PsdSyncField.ScrollList: return "滚动列表";
                default: return field.ToString();
            }
        }
        private static string StatusName(PsdSyncStatus status)
        {
            switch (status)
            {
                case PsdSyncStatus.SourceOnly: return "仅源侧变化";
                case PsdSyncStatus.PrefabOnly: return "仅 Prefab 变化";
                case PsdSyncStatus.Conflict: return "冲突（不自动覆盖）";
                case PsdSyncStatus.Unbased: return "无字段基线（待明确确认）";
                case PsdSyncStatus.Unmapped: return "未配对";
                case PsdSyncStatus.Consistent: return "一致";
                default: return status.ToString();
            }
        }

        private sealed class ReviewToken
        {
            internal AssetToken Psd, Prefab, Config, Structure;
            private string _source, _config;
            internal static ReviewToken Capture(PsdPrefabSyncWindow window, string prefabPath)
            {
                var token = new ReviewToken
                {
                    Psd = AssetToken.Capture(AssetDatabase.GUIDToAssetPath(window._psdGuid)),
                    Prefab = AssetToken.Capture(prefabPath),
                    Config = AssetToken.Capture(ConfigFolder + window._psdGuid + ".asset"),
                    Structure = AssetToken.Capture(PsdWorkbenchStructureRepository.GetConfigPath(window._psdGuid)),
                    _source = window.CaptureSource(),
                    _config = window.CaptureConfig()
                };
                if (window._config != null && JsonUtility.ToJson(window._config) != token._config)
                    throw new InvalidOperationException("关联配置已变化，请先重新读取 / 比较。");
                if (!token.Matches(window, true, false)) throw new InvalidOperationException("读取版本戳期间上下文变化，请重试比较。");
                return token;
            }
            internal bool Matches(PsdPrefabSyncWindow window, bool includePrefab, bool full, bool includeStructure = true)
            {
                try
                {
                    return window.Connected() && Psd.Matches(full) && Config.Matches(full) && (!includeStructure || Structure.Matches(full))
                        && (!includePrefab || Prefab.Matches(full))
                        && string.Equals(_source, window.CaptureSource(), StringComparison.Ordinal)
                        && string.Equals(_config, window.CaptureConfig(), StringComparison.Ordinal);
                }
                catch { return false; }
            }
        }

        private string CaptureConfig()
        {
            var config = PsdPrefabSyncRepository.Load(_psdGuid);
            try { return config == null ? "<absent>" : JsonUtility.ToJson(config); }
            finally { if (config != null && !EditorUtility.IsPersistent(config)) DestroyImmediate(config); }
        }

        private string CaptureSource()
        {
            var document = _document();
            var plan = _plan();
            RequireDocument(document, plan);
            var text = new StringBuilder();
            Append(text, document.AssetGuid, document.Width, document.Height, plan.RootName, plan.Width, plan.Height, plan.ContentActive);
            foreach (var node in document.Nodes)
                Append(text, node.Id, node.ParentId, node.Name, node.IsVisible, node.IsGroup, node.IsImported, node.Flatten,
                    node.Order, node.Bounds.X, node.Bounds.Y, node.Bounds.Width, node.Bounds.Height, node.SpriteId, node.SourceKind);
            text.Append("|plan|");
            foreach (var node in plan.Nodes)
                Append(text, node.Id, node.ParentId, node.Name, node.ActiveSelf, node.SiblingIndex, node.LocalX, node.LocalY,
                    node.Bounds.X, node.Bounds.Y, node.Bounds.Width, node.Bounds.Height, node.SpriteId);
            foreach (var skipped in plan.Skipped) Append(text, skipped.Id, skipped.Name, skipped.Reason, skipped.IsUserExcluded);
            return text.ToString();
        }

        private static void Append(StringBuilder target, params object[] values)
        {
            foreach (object value in values)
            {
                string text = value is float number ? number.ToString("R", CultureInfo.InvariantCulture)
                    : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                target.Append(text.Length).Append(':').Append(text).Append(';');
            }
        }

        private sealed class AssetToken
        {
            internal string Path;
            private string _stamp, _hash, _metaHash, _guid, _dependency;
            private bool _dirty;
            internal static AssetToken Capture(string path)
            {
                if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("资源路径已缺失。");
                string stamp = Stamp(path);
                var result = new AssetToken
                {
                    Path = path, _stamp = stamp, _hash = Hash(path), _metaHash = Hash(path + ".meta"),
                    _guid = AssetDatabase.AssetPathToGUID(path),
                    _dependency = AssetDatabase.GetAssetDependencyHash(path).ToString(),
                    _dirty = Dirty(path)
                };
                if (stamp != Stamp(path)) throw new IOException("读取时资源文件发生变化：" + path);
                return result;
            }
            internal bool Matches(bool full)
                => _stamp == Stamp(Path) && _guid == AssetDatabase.AssetPathToGUID(Path)
                    && _dependency == AssetDatabase.GetAssetDependencyHash(Path).ToString() && _dirty == Dirty(Path)
                    && (!full || (_hash == Hash(Path) && _metaHash == Hash(Path + ".meta")));
            private static bool Dirty(string path)
            {
                var asset = AssetDatabase.LoadMainAssetAtPath(path);
                return asset != null && EditorUtility.IsDirty(asset);
            }
            private static string Stamp(string path)
            {
                string One(string file)
                {
                    var info = new FileInfo(file);
                    return info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : "<absent>";
                }
                return One(path) + "|" + One(path + ".meta");
            }
            private static string Hash(string path)
            {
                if (!File.Exists(path)) return "<absent>";
                using (var sha = SHA256.Create())
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    return Convert.ToBase64String(sha.ComputeHash(stream));
            }
        }
    }
}
