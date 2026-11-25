using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.AiNaming;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public sealed partial class PsdWorkbenchWindow : EditorWindow
    {
        [SerializeField] private string _assetGuid;
        [SerializeField] private int _selectedLayer;
        [SerializeField] private bool _hasSelection;
        [SerializeField] private int[] _selectedLayers = new int[0];
        [SerializeField] private bool _documentRootSelected;
        [SerializeField] private PsdAiNamingSettings _aiSettings;
        [SerializeField] private bool _showAiNaming;
        private PsdSession _session;
        private PsdVisibilityRepository _visibilityRepository;
        private PsdNodeNameRepository _nameRepository;
        private PsdNodeAnnotationRepository _annotationRepository;
        private PsdPrefabReuseRepository _prefabReuseRepository;
        private PsdPrefabReuseState _displayedPrefabReuse;
        private Label _prefabReuseHint;
        private PsdNodeNameState _displayedNames;
        private PsdNodeAnnotationState _displayedAnnotations;
        private PsdAiNamingController _aiController;
        private PsdAiNamingPanel _aiPanel;
        private VisualElement _aiHost;
        private PsdNodeRenameWindow _renameWindow;
        private readonly UnityPsdDocumentSource _source = new UnityPsdDocumentSource();
        private ObjectField _assetField;
        private PsdLayerTree _tree;
        private PsdPreview _preview;
        private Label _status;
        private Label _exportResult;
        private string _exportFeedback;
        private Button _exportButton;
        private PsdWorkbenchStructureRepository _structureRepository;
        private string _structureReadProblem;
        private string _structureFileStamp;
        private int? _canvasAliasId;
        internal int? CanvasAliasId => _canvasAliasId;
        private Button _prefabSyncButton;
        private Label _prefabSyncStatus;
        private PsdPrefabSyncWindow _prefabSyncWindow;
        private long _prefabSyncWindowContext;
        private string _prefabSyncStamp;
        private string _reviewPsdStamp;
        private Toggle _attachWindowScripts;
        private bool _synchronizing, _refreshQueued;
        private string _lastPath;
        private long _exportContextVersion;
        public string Status => _status?.text;
        public int NodeCount => _session?.Document?.Nodes.Count ?? 0;
        public int? SelectedLayerId => _session?.SelectedId;
        public bool IsBusy => _refreshQueued;
        public bool DocumentRootSelected => _documentRootSelected;
        public PsdSession Session => _session;
        public PsdAiNamingController AiNaming => _aiController;
        private static string StateKey => "PsdUiWorkbench:" + Application.dataPath;

        private void RestoreSelection()
        {
            _documentRootSelected = SessionState.GetBool(StateKey + ":" + _assetGuid + ":rootSelected", false);
            _hasSelection = SessionState.GetBool(StateKey + ":" + _assetGuid + ":hasSelection", false);
            _selectedLayer = SessionState.GetInt(StateKey + ":" + _assetGuid + ":selection", 0);
            _selectedLayers = SessionState.GetIntArray(StateKey + ":" + _assetGuid + ":selections",
                _hasSelection ? new[] { _selectedLayer } : new int[0]);
        }

        [MenuItem("Tools/PSD UI Workbench")]
        public static void Open() => GetWindow<PsdWorkbenchWindow>("PSD UI Workbench");

        private void OnEnable()
        {
            ++_exportContextVersion;
            if (string.IsNullOrEmpty(_assetGuid))
            {
                _assetGuid = SessionState.GetString(StateKey + ":asset", "");
                RestoreSelection();
            }
            _visibilityRepository = new PsdVisibilityRepository();
            _nameRepository = new PsdNodeNameRepository();
            _annotationRepository = new PsdNodeAnnotationRepository();
            _prefabReuseRepository = new PsdPrefabReuseRepository();
            _structureRepository = new PsdWorkbenchStructureRepository();
            _structureRepository.Changed += OnStructureChanged;
            _session = new PsdSession(_visibilityRepository, nameRepository: _nameRepository,
                annotationRepository: _annotationRepository, prefabReuseRepository: _prefabReuseRepository);
            _displayedNames = _session.CaptureNames();
            _displayedAnnotations = _session.CaptureAnnotations();
            _displayedPrefabReuse = _session.CapturePrefabReuse();
            _session.ContextChanged += RefreshNames;
            _nameRepository.Changed += RestoreNames;
            _annotationRepository.Changed += _session.RestoreAnnotations;
            _prefabReuseRepository.Changed += _session.RestorePrefabReuse;
            _visibilityRepository.Changed += RestoreVisibility;
            PsdAssetChanges.Changed += OnAssetsChanged;
        }

        private void OnDisable()
        {
            ++_exportContextVersion;
            CloseNodeRename();
            if (_prefabSyncWindow != null) _prefabSyncWindow.Close();
            _tree?.ClosePrefabReuseWindow();
            DisconnectNamingUi();
            _aiPanel?.Dispose();
            _aiController?.Dispose();
            _session.ContextChanged -= RefreshNames;
            _nameRepository.Changed -= RestoreNames;
            _annotationRepository.Changed -= _session.RestoreAnnotations;
            _prefabReuseRepository.Changed -= _session.RestorePrefabReuse;
            _prefabReuseRepository.Dispose();
            _structureRepository.Changed -= OnStructureChanged;
            _structureRepository.Dispose();
            _annotationRepository.Dispose();
            _nameRepository.Dispose();
            PsdAssetChanges.Changed -= OnAssetsChanged;
            EditorApplication.delayCall -= RefreshQueued;
            _refreshQueued = false;
            _visibilityRepository.Changed -= RestoreVisibility;
            _visibilityRepository.Dispose();
        }

        public void CreateGUI()
        {
            rootVisualElement.UnregisterCallback<KeyDownEvent>(OnPreviewFrameKey, TrickleDown.TrickleDown);
            CloseNodeRename();
            DisconnectNamingUi();
            _aiPanel?.Dispose();
            _aiController?.Dispose();
            _aiPanel = null;
            _aiController = null;
            minSize = new Vector2(_showAiNaming ? 1100 : 750, 500);
            var layout = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>("Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uxml");
            rootVisualElement.Clear();
            layout.CloneTree(rootVisualElement);
            _assetField = rootVisualElement.Q<ObjectField>("psdAsset");
            _assetField.objectType = typeof(UnityEngine.Object);
            _assetField.allowSceneObjects = false;
            _status = rootVisualElement.Q<Label>("status");
            _exportResult = rootVisualElement.Q<Label>("exportResult");
            SetExportFeedback(_exportFeedback);
            _prefabSyncStatus = rootVisualElement.Q<Label>("prefabSyncStatus");
            _prefabSyncButton = rootVisualElement.Q<Button>("prefabSyncReview");
            rootVisualElement.Q<Button>("resetStructure").clicked += ResetStaleStructure;
            var editInterfaceName = rootVisualElement.Q<Button>("editInterfaceName");
            editInterfaceName.SetEnabled(false);
            editInterfaceName.clicked += () => OpenDocumentRootRename();
            _prefabSyncButton.clicked += OpenPrefabSyncReview;
            _prefabSyncButton.schedule.Execute(RefreshPrefabSyncStatus).Every(1200);
            _prefabSyncStamp = null;
            _prefabReuseHint = new Label(PsdPrefabReusePresentation.PreviewHint)
                { name = "prefabReusePreviewHint" };
            _prefabReuseHint.AddToClassList("prefab-reuse-preview-hint");
            _prefabReuseHint.AddToClassList("prefab-reuse-preview-hidden");
            _status.parent.Insert(_status.parent.IndexOf(_status) + 1, _prefabReuseHint);
            _preview = rootVisualElement.Q<PsdPreview>();
            _tree = rootVisualElement.Q<PsdLayerTree>("layers");
            _tree.selectionChanged += values =>
            {
                if (_synchronizing) return;
                var ids = values.OfType<PsdNode>().Select(node => node.Id).ToArray();
                _documentRootSelected = ids.Length == 0 && _tree.SelectedNodeIds.Contains(_tree.DocumentRootId);
                _session.SelectMany(ids, ids.Length > 0 ? (int?)ids[ids.Length - 1] : null);
                RememberSelection();
                _preview.UpdateVisibility(_session);
                _aiPanel?.RefreshSelection();
                RefreshPrefabReuseHint();
            };
            _tree.VisibilityChanged += (id, visible) =>
            {
                if (id.HasValue) SetNodeVisible(id.Value, visible);
                else SetDocumentVisible(visible);
            };
            _tree.NodesVisibilityChanged += SetNodesVisible;
            _tree.NodesExportChanged += SetNodesExportable;
            _tree.NamesResetRequested += ResetNodeNames;
            _tree.NamesPinnedChanged += (ids, pinned) => SetNodesNamePinned(ids, pinned);
            _tree.RenameRequested += ids => OpenNodeRename(ids);
            _tree.NamingSuggestionRequested += ShowNamingSuggestion;
            _tree.NamingApplyRequested += ApplyNamingSuggestion;
            _tree.NamingRegularApplyRequested += ApplyRegularNamingSuggestion;
            _tree.NamingDiscardRequested += DiscardNamingSuggestion;
            _tree.NamingApplySubtreeRequested += ApplySubtreeNamingSuggestions;
            _tree.NamingDiscardSubtreeRequested += DiscardSubtreeNamingSuggestions;
            _tree.NamingApplyAllRequested += ApplyAllNamingSuggestions;
            _tree.NamingDiscardAllRequested += DiscardAllNamingSuggestions;
            _tree.AiNamingRequested += (ids, descendants) =>
            {
                ShowAiNaming();
                if (ids.Count == 1 && ids[0] == _tree.DocumentRootId) _aiController.StartWholeDocument();
                else _aiController.Start(ids, descendants);
            };
            _tree.ImageSettingsRequested += ids => OpenImageExportSettings(scope: ids, imagesOnly: true);
            _tree.tooltip = "Ctrl/Cmd 多选，Shift 连续选择；选中文档根并分析子树可覆盖整份 PSD；F 聚焦预览，F2 重命名；右键可设置激活和是否导出。";
            rootVisualElement.RegisterCallback<KeyDownEvent>(OnPreviewFrameKey, TrickleDown.TrickleDown);
            rootVisualElement.Q<Button>("frameSelection").clicked += () => FocusSelected();
            rootVisualElement.Q<Button>("fit").clicked += _preview.Fit;
            rootVisualElement.Q<Button>("openInspector").clicked += OpenOfficialInspector;
            rootVisualElement.Q<Button>("resetVisibility").clicked += ResetVisibility;
            rootVisualElement.Q<Button>("aiNaming").clicked += () => ShowAiNaming(!_showAiNaming);
            _exportButton = rootVisualElement.Q<Button>("exportPrefab");
            _exportButton.clicked += ShowExportMenu;
            bool attachWindowScripts = _attachWindowScripts?.value == true;
            _attachWindowScripts = rootVisualElement.Q<Toggle>("attachWindowScripts");
            _attachWindowScripts.SetValueWithoutNotify(attachWindowScripts);
            _exportButton.tooltip = "每个文本层导出一个 TMP，优先使用层内可用字体；不支持的文本层跳过且不保留 Image。";
            _exportButton.schedule.Execute(UpdateExportAvailability).Every(250);
            _preview.Picked += (x, y) => SelectLayer(_session.HitTest(x, y));
            _assetField.RegisterValueChangedCallback(evt =>
            {
                if (_synchronizing) return;
                string path = AssetDatabase.GetAssetPath(evt.newValue);
                if (IsPsd(path)) OpenAsset(path);
                else
                {
                    _status.text = "请选择 Assets 目录中的 PSD/PSB 资源。";
                    SyncAssetField();
                }
            });
            RefreshDocument(true);
            CreateAiNamingPanel();
        }

        private void CreateAiNamingPanel()
        {
            _aiPanel?.Dispose();
            _aiController?.Dispose();
            _aiController = new PsdAiNamingController(_session, _source.Resolve, _aiSettings);
            _aiPanel = new PsdAiNamingPanel(_session, _aiController,
                () => _tree.SelectedNodeIds.Where(id => _session.Document?.Find(id) != null).ToArray(),
                () => _documentRootSelected);
            _aiPanel.CloseRequested += () => ShowAiNaming(false);
            _aiPanel.SettingsChanged += settings => _aiSettings = settings;
            _aiPanel.NamesApplied += RefreshNames;
            _aiPanel.DraftChanged += RefreshNamingSuggestions;
            _aiController.Changed += RefreshNamingSuggestions;
            _aiHost = rootVisualElement.Q("aiHost");
            _aiHost.Clear();
            _aiHost.Add(_aiPanel);
            _aiHost.style.display = _showAiNaming ? DisplayStyle.Flex : DisplayStyle.None;
            RefreshNamingSuggestions();
        }
        private void ShowNamingSuggestion(int id)
        {
            ShowAiNaming();
            _aiPanel?.ShowNodeDetails(id);
        }

        private void ApplyNamingSuggestion(int id) => _aiController?.ApplyNode(id);
        private void ApplyRegularNamingSuggestion(int id) => _aiController?.ApplyRegularName(id);
        private void DiscardNamingSuggestion(int id) => _aiController?.DiscardNode(id);
        private void ApplyAllNamingSuggestions() => _aiController?.ApplyAll();
        private void DiscardAllNamingSuggestions() => _aiController?.Discard();
        private void ApplySubtreeNamingSuggestions(int id)
        {
            if (id == _tree.DocumentRootId) ApplyAllNamingSuggestions();
            else _aiController?.ApplySubtree(id);
        }
        private void DiscardSubtreeNamingSuggestions(int id)
        {
            if (id == _tree.DocumentRootId) DiscardAllNamingSuggestions();
            else _aiController?.DiscardSubtree(id);
        }

        private void DisconnectNamingUi()
        {
            if (_tree != null)
            {
                _tree.NamingSuggestionRequested -= ShowNamingSuggestion;
                _tree.NamingApplyRequested -= ApplyNamingSuggestion;
                _tree.NamingRegularApplyRequested -= ApplyRegularNamingSuggestion;
                _tree.NamingDiscardRequested -= DiscardNamingSuggestion;
                _tree.NamingApplySubtreeRequested -= ApplySubtreeNamingSuggestions;
                _tree.NamingDiscardSubtreeRequested -= DiscardSubtreeNamingSuggestions;
                _tree.NamingApplyAllRequested -= ApplyAllNamingSuggestions;
                _tree.NamingDiscardAllRequested -= DiscardAllNamingSuggestions;
                _tree.SetNamingSuggestions(null);
            }
            if (_aiController != null) _aiController.Changed -= RefreshNamingSuggestions;
            if (_aiPanel != null) _aiPanel.DraftChanged -= RefreshNamingSuggestions;
        }

        private void RefreshNamingSuggestions()
        {
            _tree?.SetNamingSuggestions(_aiController?.Rows.Where(row => row.HasSuggestion).Select(row =>
                new PsdNamingSuggestion(row.LayerId, row.SuggestedName, row.Reason, row.NeedsReview,
                    row.CanApply && !_aiController.IsBusy && !_aiController.IsStale,
                    hasRegularNameOption: _aiController.HasRegularNameOption(row.LayerId),
                    canApplyRegularName: _aiController.CanApplyRegularName(row.LayerId))),
                _aiController?.CanDiscard ?? false);
        }

        public void ShowAiNaming(bool show = true)
        {
            _showAiNaming = show;
            if (_aiHost == null) return;
            _aiHost.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
            minSize = new Vector2(show ? 1100 : 750, 500);
            if (!show && _aiController.IsBusy) _aiController.Cancel();
            _aiPanel.RefreshSelection();
            _preview.schedule.Execute(_preview.Fit);
        }

        private void RestoreNames() => _session.RestoreNames();

        private void RefreshNames()
        {
            var names = _session.CaptureNames();
            var annotations = _session.CaptureAnnotations();
            var prefabReuse = _session.CapturePrefabReuse();
            bool changed = !Equals(names, _displayedNames) || !Equals(annotations, _displayedAnnotations) ||
                !Equals(prefabReuse, _displayedPrefabReuse);
            if (changed)
            {
                _displayedNames = names;
                _displayedAnnotations = annotations;
                _displayedPrefabReuse = prefabReuse;
                _tree?.RefreshItems();
            }
            _aiPanel?.RefreshSelection();
            RefreshPrefabReuseHint();
            RefreshInterfaceName();
        }

        private void RefreshInterfaceName()
        {
            var label = rootVisualElement.Q<Label>("interfaceName");
            if (label == null) return;
            bool ready = _session?.Document != null;
            label.text = ready ? _session.GetDocumentRootName() : "—";
            label.tooltip = ready ? label.text : null;
            rootVisualElement.Q<Button>("editInterfaceName")?.SetEnabled(ready);
        }

        private void RefreshPrefabReuseHint()
        {
            if (_prefabReuseHint == null || _session?.Document == null) return;
            var state = _session.CapturePrefabReuse();
            bool replaced = _session.SelectedIds.Any(id => state.References.ContainsKey(id) ||
                state.IsReplacedDescendant(_session.Document, id));
            _prefabReuseHint.EnableInClassList("prefab-reuse-preview-hidden", !replaced);
        }

        public bool SetNodeNames(IReadOnlyDictionary<int, string> names)
        {
            bool changed = _session.SetNodeNames(names);
            RefreshNames();
            return changed;
        }
        public bool SetNodesNamePinned(IReadOnlyList<int> ids, bool pinned)
        {
            bool changed = _session.SetNodesNamePinned(ids, pinned);
            RefreshNames();
            return changed;
        }
        public bool SetDocumentRootName(string name)
        {
            bool changed = _session.SetDocumentRootName(name);
            RefreshNames();
            return changed;
        }
        public bool FocusSelected()
        {
            if (_preview == null || _session?.Document == null || _session.SelectedIds.Count == 0) return false;
            var bounds = default(PixelRect);
            foreach (int id in _session.SelectedIds)
            {
                var nodeBounds = _session.Document.GetBounds(id);
                if (!nodeBounds.IsValid) nodeBounds = _session.Document.Find(id)?.Bounds ?? default;
                bounds = PixelRect.Union(bounds, nodeBounds);
            }
            return _preview.Frame(bounds);
        }

        private void OnPreviewFrameKey(KeyDownEvent evt)
        {
            if (evt.keyCode != KeyCode.F || evt.altKey || evt.ctrlKey || evt.commandKey || evt.shiftKey ||
                !string.IsNullOrEmpty(Input.compositionString)) return;
            var target = evt.target as VisualElement;
            if (target == null || (_tree != target && !_tree.Contains(target) &&
                _preview != target && !_preview.Contains(target))) return;
            for (var element = target; element != null; element = element.parent)
                if (element is TextField || element is TextElement text && text.selection.isSelectable) return;
            if (!FocusSelected()) return;
            evt.StopPropagation();
            evt.PreventDefault();
        }

        public void ResetNodeNames(IReadOnlyList<int> ids)
        {
            _session.ResetNodeNames(ids);
            RefreshNames();
        }

        public PsdNodeRenameWindow OpenDocumentRootRename()
        {
            if (_session?.Document == null || _refreshQueued) return null;
            CloseNodeRename();
            _renameWindow = PsdNodeRenameWindow.OpenRoot(this, _session,
                System.IO.Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(_assetGuid)));
            return _renameWindow;
        }

        public PsdNodeRenameWindow OpenNodeRename(IReadOnlyList<int> ids)
        {
            if (_session?.Document == null || ids == null || ids.Count == 0 ||
                ids.Any(id => _session.Document.Find(id) == null)) return null;
            CloseNodeRename();
            _renameWindow = PsdNodeRenameWindow.Open(this, _session, ids.Distinct().ToArray());
            return _renameWindow;
        }

        private void CloseNodeRename()
        {
            if (_renameWindow != null) _renameWindow.Close();
            _renameWindow = null;
        }

        private static bool IsPsd(string path) => !string.IsNullOrEmpty(path) && path.StartsWith("Assets/", StringComparison.Ordinal) &&
            (path.EndsWith(".psd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".psb", StringComparison.OrdinalIgnoreCase));

        public void OpenAsset(string path)
        {
            if (!IsPsd(path)) return;
            string guid = AssetDatabase.AssetPathToGUID(path);
            bool changed = guid != _assetGuid;
            if (changed) { ++_exportContextVersion; SetExportFeedback(null); }
            _assetGuid = guid;
            SessionState.SetString(StateKey + ":asset", guid);
            if (changed) RestoreSelection();
            RefreshDocument(true);
        }

        public void OpenOfficialInspector()
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(_assetGuid));
            if (asset != null) EditorUtility.OpenPropertyEditor(asset);
        }

        private void QueueRefresh()
        {
            if (_refreshQueued) return;
            _refreshQueued = true;
            EditorApplication.delayCall += RefreshQueued;
        }

        private void OnAssetsChanged(string[] paths)
        {
            string current = AssetDatabase.GUIDToAssetPath(_assetGuid);
            if (paths.Any(path => string.Equals(path, current, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, _lastPath, StringComparison.OrdinalIgnoreCase))) QueueRefresh();
        }

        private void RefreshQueued()
        {
            _refreshQueued = false;
            if (this != null && _status != null) RefreshDocument(false);
        }

        private void RefreshDocument(bool fit)
        {
            _lastPath = AssetDatabase.GUIDToAssetPath(_assetGuid);
            string beforeRead = ReadReviewPsdStamp(_lastPath);
            var result = _source.Load(_assetGuid);
            PsdWorkbenchStructureState structure = null;
            _structureReadProblem = null;
            if (result.Document != null)
            {
                try { structure = _structureRepository.Load(_assetGuid); }
                catch (Exception exception) { _structureReadProblem = exception.Message; }
            }
            _session.Refresh(result.Document, structure);
            RefreshInterfaceName();
            _structureFileStamp = result.Document == null ? null : ReadStructureFileStamp(_assetGuid);
            _reviewPsdStamp = result.Document != null && beforeRead == ReadReviewPsdStamp(_lastPath) ? beforeRead : null;
            if (_hasSelection) _session.SelectMany(_selectedLayers?.Length > 0 ? _selectedLayers : new[] { _selectedLayer }, _selectedLayer);
            _status.text = result.Diagnostic + "　激活与是否导出分别保存，使用已应用的导入结果。";
            if (StructureProblem != null) _status.text += "\nWorkbench 结构未应用，已暂停导出：" + StructureProblem;
            rootVisualElement.Q<Button>("resetStructure").EnableInClassList("export-result-hidden", _session.StructureProblem == null);
            SyncAssetField();
            RefreshCanvasLayerProjection();
            _preview.SetDocument(_session.Document, _source.Resolve);
            if (_documentRootSelected && result.Document != null) SelectDocumentRoot();
            else SelectLayers(_session.SelectedIds, _session.SelectedId);
            UpdateVisibility();
            UpdateExportAvailability();
            RefreshPrefabSyncStatus();
            if (fit) _preview.schedule.Execute(_preview.Fit);
        }

        internal string StructureProblem => _structureReadProblem ?? _session?.StructureProblem;
        internal PsdWorkbenchStructureState ActiveStructure => StructureProblem == null ? _session?.Structure : null;

        internal void RefreshCanvasLayerProjection()
        {
            if (_tree == null || _session == null) return;
            _canvasAliasId = null;
            if (ActiveStructure?.Groups.Count > 0)
            {
                PsdPrefabSyncConfig config = null;
                try
                {
                    config = PsdPrefabSyncRepository.Load(_assetGuid);
                    var version = config.Versions.FirstOrDefault(item =>
                        string.Equals(item.PrefabGuid, config.PrimaryPrefabGuid, StringComparison.OrdinalIgnoreCase));
                    if (version != null)
                        _canvasAliasId = PsdPrefabSyncSnapshotReader.ResolveWorkbenchCanvasAlias(version.PrefabGuid,
                            version.ContentFileId, ActiveStructure, _session.Document);
                }
                catch (Exception exception) when (exception is System.IO.IOException || exception is InvalidOperationException || exception is ArgumentException)
                {
                    _status.text += "\n无法核实工作台画布容器：" + exception.Message;
                }
                finally { if (config != null) DestroyImmediate(config); }
            }
            _synchronizing = true;
            try
            {
                _tree.SetDocument(_session, System.IO.Path.GetFileNameWithoutExtension(_lastPath), _canvasAliasId);
                RefreshNamingSuggestions();
            }
            finally { _synchronizing = false; }
        }

        private void OnStructureChanged(string guid)
        {
            if (!string.Equals(_assetGuid, guid, StringComparison.OrdinalIgnoreCase) || _status == null) return;
            // Undo/Redo 通知只在仓储重读核实后发出，不需要再等待 PSD 导入事件。
            if (EditorApplication.isUpdating) { QueueRefresh(); return; }
            EditorApplication.delayCall -= RefreshQueued;
            RefreshQueued();
        }

        internal void SaveReviewedStructure(PsdWorkbenchStructureState before, PsdWorkbenchStructureState next, Func<bool> isCurrent)
        {
            if (!HasCurrentReviewSource() || StructureProblem != null)
                throw new InvalidOperationException("当前 PSD 或 Workbench 结构不是可保存的快照。");
            PsdWorkbenchStructurePlanner.Project(_session.RawDocument, next);
            _structureRepository.Save(_assetGuid, before, next, isCurrent);
        }

        internal void ReloadReviewedStructure() => RefreshDocument(false);

        private void ResetStaleStructure()
        {
            if (!HasCurrentReviewSource() || _session.StructureProblem == null) return;
            string guid = _assetGuid;
            var raw = _session.RawDocument;
            var before = _session.Structure;
            bool Current() => _assetGuid == guid && _session.RawDocument == raw && HasCurrentReviewSource();
            if (!EditorUtility.DisplayDialog("重做结构审核",
                "源 PSD 层级已变，旧结构不能安全重放。\n清除当前 PSD 的 Workbench 结构决定后重新审核；不改动 Prefab 或源 PSD，可以撤销。",
                "清除结构配置", "取消")) return;
            try
            {
                _structureRepository.Save(guid, before, new PsdWorkbenchStructureState(), Current);
                RefreshDocument(false);
                _status.text = "已清除过期的 Workbench 结构；请重新打开差异审核。";
            }
            catch (Exception exception) { _status.text = "未清除结构：" + exception.Message; }
        }

        private static string ReadStructureFileStamp(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            string path = PsdWorkbenchStructureRepository.GetConfigPath(guid);
            string stamp = ReadReviewPsdStamp(path);
            return stamp ?? (System.IO.File.Exists(path) || System.IO.File.Exists(path + ".meta") ? null : "<absent>");
        }

        private bool HasCurrentStructureFile() => _structureFileStamp != null &&
            _structureFileStamp == ReadStructureFileStamp(_assetGuid);

        private void SyncAssetField()
        {
            _assetField.SetValueWithoutNotify(AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(_assetGuid)));
        }

        private PsdPrefabPlan BuildPrefabSyncPlan() => PsdPrefabPlanner.Build(_session.Document, _session.CaptureVisibility(),
            _session.CaptureExport(), _session.CaptureNames(), _session.CapturePrefabReuse());

        private string GetSuggestedPrefabPath(string prefabRoot)
        {
            string root = _session.GetDocumentRootName();
            return PsdPrefabExportDestination.GetPrefabPath(PsdPrefabExportDestination.GetDirectory(prefabRoot, root), root);
        }

        private static bool IsExistingPrefab(string path) => !string.IsNullOrEmpty(path) &&
            path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && AssetDatabase.LoadAssetAtPath<GameObject>(path) != null;

        private string SuggestExistingPrefab()
        {
            if (_session?.Document == null) return null;
            string path = GetSuggestedPrefabPath(PsdImageExportSettings.instance.PrefabRoot);
            return IsExistingPrefab(path) ? path : null;
        }

        private string FindExistingPrefabForExport(Func<string> proposedPath)
        {
            var config = PsdPrefabSyncRepository.Load(_assetGuid);
            try
            {
                string primary = AssetDatabase.GUIDToAssetPath(config.PrimaryPrefabGuid ?? "");
                if (IsExistingPrefab(primary) && string.Equals(config.PrimaryPrefabGuid,
                    AssetDatabase.AssetPathToGUID(primary, AssetPathToGUIDOptions.OnlyExistingAssets), StringComparison.OrdinalIgnoreCase))
                    return primary;
            }
            finally { DestroyImmediate(config); }

            string path = proposedPath();
            return IsExistingPrefab(path) ? path : null;
        }

        private bool TryReviewExistingPrefab(Func<string> proposedPath, PsdImageExportOptions options,
            PsdTmpRenderingMode mode, bool attachScripts)
        {
            string path = FindExistingPrefabForExport(proposedPath);
            if (path == null) return false;
            if (!HasCurrentReviewSource())
                throw new InvalidOperationException("已找到现有 Prefab，请等待当前 PSD 完成导入后再审核。");
            var plan = BuildPrefabSyncPlan();
            var config = PsdPrefabSyncRepository.Load(_assetGuid);
            try
            {
                string guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
                var version = config.Versions.FirstOrDefault(item => string.Equals(item.PrefabGuid, guid, StringComparison.OrdinalIgnoreCase));
                plan = PlanForVersion(plan, version);
                if (PsdPrefabSyncRepository.IsUnchangedExport(_session.RawDocument, plan, path,
                    CaptureExportInput(plan, options, mode, attachScripts), version, ActiveStructure))
                {
                    _status.text = "无改动，未写入：" + path;
                    SetExportFeedback("无改动，未写入", path);
                    return true;
                }
            }
            finally { DestroyImmediate(config); }
            OpenPrefabSyncReviewFor(path);
            _status.text = "已打开差异审核：" + path + "\n未创建 Prefab。需要独立版本时，请选择「另存为副本」。";
            SetExportFeedback("已打开差异审核", path);
            return true;
        }

        internal PsdPrefabPlan PlanForVersion(PsdPrefabPlan plan, PsdPrefabSyncVersion version)
            => version != null && version.ContentFileId != 0 && CanvasAliasId.HasValue &&
                (ActiveStructure == null || !ActiveStructure.Groups.Any(group => group.Id == CanvasAliasId &&
                    string.Equals(group.PrefabGuid, version.PrefabGuid, StringComparison.OrdinalIgnoreCase)))
                ? PsdCanvasContentProjection.ForExport(plan, CanvasAliasId) : plan;

        private void SetExportFeedback(string text, string tooltip = null)
        {
            _exportFeedback = text;
            if (_exportResult == null) return;
            _exportResult.text = text ?? "";
            _exportResult.tooltip = tooltip;
            _exportResult.EnableInClassList("export-result-hidden", string.IsNullOrEmpty(text));
        }

        private static string CaptureExportInput(PsdPrefabPlan plan, PsdImageExportOptions options,
            PsdTmpRenderingMode mode, bool attachScripts)
        {
            var text = new System.Text.StringBuilder();
            void Add(params object[] values)
            {
                foreach (var value in values)
                {
                    var culture = System.Globalization.CultureInfo.InvariantCulture;
                    string part = value is float x ? x.ToString("R", culture) : Convert.ToString(value, culture) ?? "";
                    text.Append(part.Length).Append(':').Append(part);
                }
            }
            string psdPath = AssetDatabase.GUIDToAssetPath(plan.AssetGuid);
            Add("workbench-export-1", PsdPrefabManifest.HashPlan(plan), (int)mode, attachScripts,
                AssetDatabase.GetAssetDependencyHash(psdPath), ReadReviewPsdStamp(psdPath), options != null && options.UsePng);
            foreach (var pair in plan.PrefabReuse.Sources.OrderBy(pair => pair.Key))
                Add("reuse", pair.Key, pair.Value.Key, pair.Value.PrefabName);
            foreach (var pair in plan.PrefabReuse.References.OrderBy(pair => pair.Key))
                Add("reference", pair.Key, pair.Value);
            foreach (var pair in PsdComponentPrefixRules.GetPrefixes().OrderBy(pair => pair.Key, StringComparer.Ordinal))
                Add("prefix", pair.Key, pair.Value);
            foreach (var guid in AssetDatabase.FindAssets("t:Font", new[] { "Assets" }).OrderBy(guid => guid, StringComparer.Ordinal))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (path.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                    Add("font", guid, path, AssetDatabase.GetAssetDependencyHash(path));
            }
            if (options != null && options.UsePng)
            {
                Add(options.PrefabRoot, options.ImageRoot, options.CommonRoot, options.DocumentFolder, options.Deduplicate,
                    options.SimilarityThreshold, options.SimilarityFingerprintSize, options.PromoteManagedResources,
                    options.AutoNineSlice, options.AllowUnverifiedEffects);
                foreach (var root in options.ReadOnlyCommonRoots ?? Array.Empty<string>()) Add("common", root);
                foreach (var pair in options.NodeSettings.Nodes.OrderBy(pair => pair.Key))
                {
                    var value = pair.Value;
                    Add("image", pair.Key, value.ResourceName, (int)value.NineSliceMode, value.Border);
                    if (value.VisualReuse is PsdImageVisualReuse reuse)
                        Add(reuse.IsAsset, reuse.SourceId, reuse.SourceFingerprint, reuse.TargetFingerprint,
                            reuse.SourceAssetGuid, reuse.SourceAssetFileId, reuse.SourceSignature, reuse.IsSlicedReuse, reuse.ReuseBorder);
                }
            }
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text.ToString()))).Replace("-", "");
        }

        private static string ReadReviewPsdStamp(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                var psd = new System.IO.FileInfo(path);
                var meta = new System.IO.FileInfo(path + ".meta");
                return psd.Exists && meta.Exists
                    ? $"{path}:{psd.Length}:{psd.LastWriteTimeUtc.Ticks}:{meta.Length}:{meta.LastWriteTimeUtc.Ticks}" : null;
            }
            catch (System.IO.IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private bool HasCurrentReviewSource() => _session?.Document != null && !_refreshQueued &&
            _reviewPsdStamp != null && _reviewPsdStamp == ReadReviewPsdStamp(AssetDatabase.GUIDToAssetPath(_assetGuid));

        private void OpenPrefabSyncReview() => OpenPrefabSyncReviewFor(null);

        private void OpenPrefabSyncReviewFor(string targetPath)
        {
            if (!HasCurrentReviewSource()) return;
            if (!HasCurrentStructureFile()) RefreshDocument(false);
            if (StructureProblem != null || !HasCurrentReviewSource()) return;
            string guid = _assetGuid;
            long version = _exportContextVersion;
            if (_prefabSyncWindow != null && _prefabSyncWindowContext == version)
            {
                _prefabSyncWindow.SelectExportTarget(targetPath);
                _prefabSyncWindow.Focus();
                return;
            }
            if (_prefabSyncWindow != null) _prefabSyncWindow.Close();
            bool Current() => this != null && HasCurrentReviewSource() &&
                _exportContextVersion == version && _assetGuid == guid && _session.Document.AssetGuid == guid;
            _prefabSyncWindow = PsdPrefabSyncWindow.Open(this, guid, () => Current() ? _session.RawDocument : null,
                () => Current() ? BuildPrefabSyncPlan() : null, () => targetPath ?? SuggestExistingPrefab(), Current, () =>
                {
                    _prefabSyncStamp = null;
                    RefreshPrefabSyncStatus();
                });
            _prefabSyncWindowContext = version;
            _prefabSyncWindow.SelectExportTarget(targetPath);
        }

        private void RefreshPrefabSyncStatus()
        {
            if (_prefabSyncStatus == null || _prefabSyncButton == null) return;
            if (_session?.Document != null && _structureFileStamp != null && !HasCurrentStructureFile()) QueueRefresh();
            bool ready = HasCurrentReviewSource();
            _prefabSyncButton.SetEnabled(ready && StructureProblem == null);
            if (!ready)
            {
                _prefabSyncStatus.text = "差异审核：等待 PSD 以最新文件完成导入。";
                _prefabSyncStamp = null;
                return;
            }
            PsdPrefabSyncConfig config = null;
            try
            {
                config = PsdPrefabSyncRepository.Load(_assetGuid);
                var version = config.Versions.FirstOrDefault(item => item.PrefabGuid == config.PrimaryPrefabGuid);
                if (version == null)
                {
                    _prefabSyncStamp = null;
                    var suggestion = SuggestExistingPrefab();
                    _prefabSyncStatus.text = suggestion == null ? "差异审核：未关联主 Prefab"
                        : "差异审核：待确认关联 · " + System.IO.Path.GetFileName(suggestion);
                    return;
                }
                string path = AssetDatabase.GUIDToAssetPath(version.PrefabGuid);
                if (!IsExistingPrefab(path) || AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) != version.PrefabGuid)
                {
                    _prefabSyncStatus.text = "差异审核：主 Prefab 已缺失，请重新关联。";
                    _prefabSyncStamp = null;
                    return;
                }
                string name = System.IO.Path.GetFileName(path);
                string stamp = $"{_assetGuid}:{_session.ContextVersion}:{path}:{AssetDatabase.GetAssetDependencyHash(path)}:" +
                    AssetDatabase.GetAssetDependencyHash(PsdPrefabSyncRepository.GetConfigPath(_assetGuid));
                if (stamp == _prefabSyncStamp) return;
                var mappings = PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(version, ActiveStructure);
                var rows = PsdPrefabSyncSnapshotReader.Read(_session.RawDocument, PlanForVersion(BuildPrefabSyncPlan(), version),
                    path, mappings, version.ObjectsAtExport, version.ContentFileId);
                if (PsdPrefabSyncSnapshotReader.HasLostAllPairs(rows))
                {
                    _prefabSyncStatus.text = $"差异审核：{name} · 旧审核记录与当前 Prefab 对不上";
                    _prefabSyncStamp = stamp;
                    return;
                }
                var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(rows);
                var differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, rows, ActiveStructure, hierarchy, _session.Document);
                int conflicts = differences.Count(item => item.Status == PsdSyncStatus.Conflict);
                string canvasIssue = PsdPrefabSyncSnapshotReader.CanvasContentIssue(rows);
                int pending = differences.Count(item => item.Status != PsdSyncStatus.Consistent) +
                    PsdPrefabSyncSnapshotReader.PrefabOnlyTopology(rows, version.ObjectsAtExport).Count +
                    (canvasIssue == null ? 0 : 1);
                _prefabSyncStatus.text = $"差异审核：{name} · " +
                    (conflicts > 0 ? $"冲突 {conflicts} 项" : pending > 0 ? $"有改动或待配对 {pending} 项" : "可审核字段无差异") +
                    (canvasIssue == null ? "" : " · " + canvasIssue);
                _prefabSyncStamp = stamp;
            }
            catch (Exception exception)
            {
                _prefabSyncStamp = null;
                _prefabSyncStatus.text = "差异审核：待检查 · " + exception.Message;
            }
            finally { if (config != null) DestroyImmediate(config); }
        }

        private void RegisterPrefabSyncExport(PsdDocumentSnapshot document, PsdPrefabPlan plan, PsdPrefabArtifact artifact,
            string inputStamp)
        {
            if (artifact?.Manifest == null) return;
            try
            {
                PsdPrefabSyncRepository.RegisterNewExport(document, plan, artifact, inputStamp, ActiveStructure);
                _prefabSyncStamp = null;
                RefreshPrefabSyncStatus();
            }
            catch (Exception exception)
            {
                _status.text += "\nPrefab 已导出，但未建立差异审核基线：" + exception.Message;
            }
        }

        public void SelectLayer(int? id) => SelectLayers(id.HasValue ? new[] { id.Value } : null, id);

        public void SelectDocumentRoot()
        {
            if (_tree == null || _session?.Document == null) return;
            _session.Select(null);
            _documentRootSelected = true;
            RememberSelection();
            _synchronizing = true;
            _tree.SelectNodeIds(new[] { _tree.DocumentRootId });
            _tree.ScrollToNode(_tree.DocumentRootId);
            _synchronizing = false;
            _preview.UpdateVisibility(_session);
            _aiPanel?.RefreshSelection();
            RefreshPrefabReuseHint();
        }

        public void SelectLayers(IEnumerable<int> ids, int? primaryId = null)
        {
            _session.SelectMany(ids, primaryId);
            _documentRootSelected = false;
            RememberSelection();
            _synchronizing = true;
            if (_hasSelection)
            {
                _tree.SelectNodeIds(_selectedLayers);
                _tree.ScrollToNode(_selectedLayer);
            }
            else _tree.ClearSelection();
            _synchronizing = false;
            _preview.UpdateVisibility(_session);
            _aiPanel?.RefreshSelection();
            RefreshPrefabReuseHint();
        }

        private void RememberSelection()
        {
            _selectedLayers = _session.SelectedIds.ToArray();
            _hasSelection = _session.SelectedId.HasValue;
            _selectedLayer = _session.SelectedId ?? 0;
            SessionState.SetBool(StateKey + ":" + _assetGuid + ":rootSelected", _documentRootSelected);
            SessionState.SetBool(StateKey + ":" + _assetGuid + ":hasSelection", _hasSelection);
            SessionState.SetInt(StateKey + ":" + _assetGuid + ":selection", _selectedLayer);
            SessionState.SetIntArray(StateKey + ":" + _assetGuid + ":selections", _selectedLayers);
        }

        public void SetNodeVisible(int id, bool visible) => SetNodesVisible(new[] { id }, visible);
        public void SetNodesVisible(IReadOnlyList<int> ids, bool visible)
        {
            _session.SetNodesVisible(ids, visible);
            UpdateVisibility();
        }

        public void SetNodeExportable(int id, bool exportable) => SetNodesExportable(new[] { id }, exportable);
        public void SetNodesExportable(IReadOnlyList<int> ids, bool exportable)
        {
            _session.SetNodesExportable(ids, exportable);
            UpdateVisibility();
        }

        public void SetDocumentVisible(bool visible)
        {
            _session.SetDocumentVisible(visible);
            UpdateVisibility();
        }

        public void ResetVisibility()
        {
            _session.ResetVisibility();
            UpdateVisibility();
        }

        private void RestoreVisibility()
        {
            _session.RestoreVisibility();
            if (_tree != null) UpdateVisibility();
        }

        private void UpdateVisibility()
        {
            _tree.RefreshItems();
            _preview.UpdateVisibility(_session);
            UpdateExportAvailability();
        }

        private bool CanExport => !_imageExportActive && !_refreshQueued && !EditorApplication.isCompiling && !EditorApplication.isUpdating &&
            StructureProblem == null && HasCurrentStructureFile() && _session?.ExportableDrawNodeCount > 0;

        private void UpdateExportAvailability()
        {
            if (_exportButton == null) return;
            _exportButton.SetEnabled(CanExport);
            _attachWindowScripts?.SetEnabled(CanExport && PsdPrefabExportExtensions.WindowScriptAttachment != null);
            _exportButton.tooltip = _session?.Document?.DrawNodes.Count > 0 && _session.ExportableDrawNodeCount == 0 ?
                "所有可导出内容均已设为不导出；请通过节点右键恢复导出。" :
                "首次导出新建 Prefab；已有主 Prefab 或同名目标时先打开差异审核。仅「另存为副本」创建独立版本。";
        }

        private void ShowExportMenu()
        {
            if (!CanExport) return;
            var menu = new GenericMenu();
            try
            {
                var current = CaptureImageExportCurrent(false);
                AddImageExportMenu(menu, current);
                var extensions = PsdPrefabExportExtensions.Snapshot();
                if (extensions.Length > 0)
                {
                    menu.AddSeparator("");
                    foreach (var extension in extensions)
                        AddPrefabExportSourceMenu(menu, "扩展/" + extension.Label + "/导出 UI Prefab（按 PSD 效果）/",
                            current, extension);
                }
            }
            catch (Exception exception)
            {
                _status.text = "无法导出：" + exception.Message;
                return;
            }
            menu.ShowAsContext();
        }

        private PsdPrefabExportContext CreatePrefabExportContext(PsdTmpRenderingMode renderingMode)
            => CreateExportContext(renderingMode, null, null);

        private static bool UsesWorkbenchDestination(IPsdPrefabExportExtension extension) =>
            extension == null || ReferenceEquals(extension, PsdPrefabExportExtensions.WindowScriptAttachment);

        private PsdPrefabExportContext CreateExportContext(PsdTmpRenderingMode renderingMode,
            PsdImageExportOptions imageOptions, IPsdPrefabExportExtension extension, bool saveCopy = false)
        {
            var session = _session;
            var structure = ActiveStructure;
            string assetGuid = _assetGuid;
            var names = session.CaptureNames();
            var visibility = session.CaptureVisibility();
            var export = session.CaptureExport();
            var prefabReuse = session.CapturePrefabReuse();
            var options = imageOptions != null && imageOptions.UsePng ? imageOptions.Snapshot() : null;
            var current = CaptureImageExportCurrent(options != null);
            var plan = PsdPrefabPlanner.Build(session.Document, visibility, export, names, prefabReuse: prefabReuse);
            bool attachScripts = extension != null && ReferenceEquals(extension, PsdPrefabExportExtensions.WindowScriptAttachment);
            bool useWorkbenchDestination = UsesWorkbenchDestination(extension);
            int? exportAlias = useWorkbenchDestination ? CanvasAliasId : null;
            if (exportAlias.HasValue) plan = PsdCanvasContentProjection.ForExport(plan, exportAlias);
            string savedRoot = useWorkbenchDestination ? PsdImageExportSettings.instance.PrefabRoot : null;
            string directory = useWorkbenchDestination
                ? PsdPrefabExportDestination.GetDirectory(imageOptions?.PrefabRoot ?? savedRoot, plan.RootName) : null;
            bool IsCurrent() => current() && (!useWorkbenchDestination || PsdImageExportSettings.instance.PrefabRoot == savedRoot);
            PsdTextPrefabExportResult ExportCore(string path, Func<string, float, bool> cancel)
            {
                if (!useWorkbenchDestination)
                    return PsdTextPrefabExport.Export(assetGuid, visibility, path, renderingMode, export, names, prefabReuse,
                        options, options == null ? null : current, cancel, structure);
                string expected = PsdPrefabExportDestination.GetPrefabPath(directory, System.IO.Path.GetFileNameWithoutExtension(path));
                if (!string.Equals(path, expected, StringComparison.Ordinal))
                    throw new ArgumentException("Prefab 必须导出到当前界面目录：" + directory);
                if (!saveCopy)
                {
                    var existing = FindExistingPrefabForExport(() => PsdPrefabExportDestination.GetPrefabPath(directory, plan.RootName));
                    if (existing != null)
                        throw new InvalidOperationException("已出现可审核的 Prefab，请从工作台重新打开导出入口：" + existing);
                }
                return PsdTextPrefabExport.ExportWithGeneratedTextAssets(assetGuid, visibility, path, renderingMode,
                    export, names, prefabReuse, options, IsCurrent, cancel, requireExactPath: !saveCopy || attachScripts,
                    structure: structure, canvasAliasId: exportAlias);
            }
            PsdTextPrefabExportResult ExportCaptured(string path)
            {
                if (!IsCurrent()) throw new InvalidOperationException("导出上下文已过期，请重新打开导出入口。");
                string stamp = useWorkbenchDestination && !saveCopy ? CaptureExportInput(plan, options, renderingMode, attachScripts) : null;
                var result = options == null ? ExportCore(path, null) : RunImageExport(cancel => ExportCore(path, cancel));
                ReportTextExport(result);
                if (useWorkbenchDestination && !saveCopy && IsCurrent())
                    RegisterPrefabSyncExport(session.RawDocument, plan, result.Artifact,
                        stamp == CaptureExportInput(plan, options, renderingMode, attachScripts) ? stamp : null);
                return result;
            }
            string suggestedName = saveCopy && attachScripts
                ? (plan.RootName.EndsWith("View", StringComparison.Ordinal) ? plan.RootName.Substring(0, plan.RootName.Length - 4) : plan.RootName) + "CopyView"
                : plan.RootName;
            return new PsdPrefabExportContext(suggestedName, assetGuid,
                path => ExportCaptured(path).AssetPath, IsCurrent, plan, path => ExportCaptured(path).Artifact, directory);
        }

        private void OpenExportExtension(IPsdPrefabExportExtension extension, PsdPrefabExportContext context)
        {
            try
            {
                context.EnsureCurrent();
                extension.Open(context);
            }
            catch (Exception e) { _status.text = "打开导出扩展失败：" + e.Message; }
        }

        private void ChoosePrefabPath(PsdPrefabExportContext context, bool saveCopy)
        {
            try
            {
                context.EnsureCurrent();
                if (!CanExport) return;
                string path = PsdPrefabExportDestination.GetPrefabPath(context.SuggestedPrefabDirectory, context.SuggestedName);
                string action = saveCopy ? "另存为副本" : "新建 UGUI Prefab";
                string note = saveCopy ? "\n同名时使用唯一文件名；不覆盖现有资产，不改变审核关联。" : "";
                if (!EditorUtility.DisplayDialog(action, "目标：" + path + note, action, "取消")) return;
                context.ExportPrefab(path);
            }
            catch (Exception e) { _status.text = "导出失败：" + e.Message; }
        }

        public PsdPrefabExportResult ExportPrefabTo(string assetPath)
        {
            if (!CanExport) throw new InvalidOperationException("当前没有可导出的文档，或编辑器正在导入／编译，请稍后再试。");
            var source = new UnityPsdDocumentSource();
            var loaded = source.Load(_assetGuid);
            if (loaded.Document == null) throw new InvalidOperationException(loaded.Diagnostic);
            var plan = PsdPrefabPlanner.Build(PsdWorkbenchStructurePlanner.Project(loaded.Document, ActiveStructure), _session.CaptureVisibility(), _session.CaptureExport(),
                _session.CaptureNames(), prefabReuse: _session.CapturePrefabReuse());
            var result = PsdPrefabExporter.Export(plan, assetPath, source.Resolve);
            _status.text = $"已导出 {result.AssetPath} · {result.ImageCount} 个 Image，{result.NodeCount} 个 PSD 节点。" +
                (string.IsNullOrEmpty(result.Diagnostic) ? "" : "\n" + result.Diagnostic);
            EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(result.AssetPath));
            return result;
        }

        public PsdTextPrefabExportResult ExportTextPrefabTo(string assetPath, PsdTmpRenderingMode renderingMode = PsdTmpRenderingMode.OuterOutline)
        {
            if (!CanExport) throw new InvalidOperationException("当前没有可导出的文档，或编辑器正在导入／编译，请稍后再试。");
            var result = PsdTextPrefabExport.Export(_assetGuid, _session.CaptureVisibility(), assetPath, renderingMode,
                _session.CaptureExport(), _session.CaptureNames(), prefabReuse: _session.CapturePrefabReuse(), structure: ActiveStructure);
            ReportTextExport(result);
            return result;
        }

        private void ReportTextExport(PsdTextPrefabExportResult result)
        {
            SetExportFeedback("已导出 Prefab", result.AssetPath);
            _status.text = $"已导出 {result.AssetPath} · {result.TextLayers} 个文本层／{result.TextComponents} 个 TMP，" +
                $"{result.FontSubstitutedLayers} 层字体替代，{result.SkippedTextLayers} 层跳过，{result.ImageCount} 个 Image。" +
                (string.IsNullOrEmpty(result.Diagnostic) ? "" : "\n" + result.Diagnostic);
            EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(result.AssetPath));
        }
    }
}
