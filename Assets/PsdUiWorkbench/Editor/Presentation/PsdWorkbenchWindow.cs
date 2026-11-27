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
        // 工具生成的节点默认激活；工作台预览勾选不参与资产计划。
        private static readonly PsdVisibilityState DefaultPrefabActivation = new PsdVisibilityState();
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
        private Button _prefabActionsButton;
        private enum PrefabEntryAction { Unavailable, Create, Review, Associate, Relink, Rebuild }
        private (PrefabEntryAction Action, string Path, string Guid) _prefabEntry;
        private Label _prefabSyncStatus;
        private PsdPrefabSyncWindow _prefabSyncWindow;
        private long _prefabSyncWindowContext;
        private string _prefabSyncStamp;
        private string _reviewPsdStamp;
        private Toggle _attachWindowScripts;
        private PsdImageExportOptionsView _globalExportSettings;
        private IDisposable _aiSettingsLifetime;
        private bool _settingsOpen;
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
            ReleaseSettingsPages();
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
            rootVisualElement.UnregisterCallback<KeyDownEvent>(OnPreviewShortcut, TrickleDown.TrickleDown);
            ReleaseSettingsPages();
            _settingsOpen = false;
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
            _prefabActionsButton = rootVisualElement.Q<Button>("prefabActions");
            rootVisualElement.Q<Button>("resetStructure").clicked += ResetStaleStructure;
            var editInterfaceName = rootVisualElement.Q<Button>("editInterfaceName");
            editInterfaceName.SetEnabled(false);
            editInterfaceName.clicked += () => OpenDocumentRootRename();
            _prefabActionsButton.clicked += ShowPrefabActionsMenu;
            _prefabActionsButton.schedule.Execute(RefreshPrefabSyncStatus).Every(1200);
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
            _tree.ImagePlaceholdersChanged += SetImagePlaceholders;
            _tree.ScrollListChanged += SetScrollList;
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
            _tree.tooltip = "Ctrl/Cmd 多选，Shift 连续选择；选中文档根并分析子树可覆盖整份 PSD；F 聚焦预览，F2 重命名；右键可设置预览显隐和是否导出。";
            _preview.tooltip = "滚轮缩放，鼠标中键或右键拖动；F 聚焦选中，Space 适应整张 PSD。";
            rootVisualElement.RegisterCallback<KeyDownEvent>(OnPreviewShortcut, TrickleDown.TrickleDown);
            rootVisualElement.Q<Button>("openInspector").clicked += OpenOfficialInspector;
            BindWorkbenchSettings();
            rootVisualElement.Q<Button>("aiNaming").clicked += () => ShowAiNaming(!_showAiNaming);
            _exportButton = rootVisualElement.Q<Button>("exportPrefab");
            _exportButton.clicked += ActivatePrefabEntry;
            bool attachWindowScripts = _attachWindowScripts?.value == true;
            _attachWindowScripts = rootVisualElement.Q<Toggle>("attachWindowScripts");
            _attachWindowScripts.SetValueWithoutNotify(attachWindowScripts);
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
            RefreshDocument();
            CreateAiNamingPanel();
        }

        private void BindWorkbenchSettings()
        {
            var category = rootVisualElement.Q<DropdownField>("settingsCategory");
            category.choices = new List<string> { "显示", "导出与图片", "AI 命名" };
            category.index = 0;
            category.RegisterValueChangedCallback(_ => ShowSettingsPage());
            rootVisualElement.Q<Button>("workbenchSettings").clicked += () => SetSettingsOpen(!_settingsOpen);
            rootVisualElement.Q<Button>("closeSettings").clicked += () => SetSettingsOpen(false);
            rootVisualElement.Q<Button>("resetVisibility").clicked += () => ConfirmResetVisibility(message =>
                EditorUtility.DisplayDialog("重置当前 PSD 显隐", message, "重置显隐", "取消"));
        }

        private void SetSettingsOpen(bool open)
        {
            _settingsOpen = open;
            rootVisualElement.Q("settingsPanel").EnableInClassList("export-result-hidden", !open);
            rootVisualElement.Q("workbenchBody").EnableInClassList("export-result-hidden", open);
            rootVisualElement.Q<Button>("workbenchSettings").text = open ? "收起设置" : "设置";
            if (open)
            {
                ShowSettingsPage();
                rootVisualElement.Q<DropdownField>("settingsCategory").Focus();
            }
            else
            {
                ReleaseSettingsPages();
                rootVisualElement.Q<Foldout>("advancedDisplaySettings").value = false;
                rootVisualElement.Q<Button>("workbenchSettings").Focus();
            }
        }

        private void ShowSettingsPage()
        {
            if (!_settingsOpen) return;
            int page = rootVisualElement.Q<DropdownField>("settingsCategory").index;
            rootVisualElement.Q("displaySettings").EnableInClassList("export-result-hidden", page != 0);
            rootVisualElement.Q("exportSettings").EnableInClassList("export-result-hidden", page != 1);
            var aiHost = rootVisualElement.Q("aiNamingSettingsHost");
            aiHost.EnableInClassList("export-result-hidden", page != 2);
            if (page == 1 && _globalExportSettings == null) BuildGlobalExportSettings();
            if (page == 2 && _aiSettingsLifetime == null && _aiController != null)
            {
                aiHost.Clear();
                try
                {
                    aiHost.Add(PsdAiNamingSettingsWindow.CreateSettingsView(_aiController,
                        settings => _aiSettings = settings, out _aiSettingsLifetime));
                }
                catch (Exception exception) { aiHost.Add(new HelpBox(exception.Message, HelpBoxMessageType.Error)); }
            }
            else if (page != 2)
            {
                _aiSettingsLifetime?.Dispose();
                _aiSettingsLifetime = null;
                aiHost.Clear();
            }
            rootVisualElement.Q<Button>("resetVisibility").SetEnabled(_session?.Document != null && !_refreshQueued);
        }

        private void BuildGlobalExportSettings()
        {
            var host = rootVisualElement.Q("exportSettingsHost");
            _globalExportSettings?.Dispose();
            host.Clear();
            var settings = PsdImageExportSettings.instance;
            var saved = settings.CaptureGlobal();
            string guid = _assetGuid;
            string interfaceName = _session?.Document == null ? null : _session.GetDocumentRootName();
            bool Current() => this != null && _settingsOpen && _assetGuid == guid &&
                (_session?.Document == null ? null : _session.GetDocumentRootName()) == interfaceName &&
                !_imageExportActive && !_refreshQueued && !EditorApplication.isCompiling && !EditorApplication.isUpdating &&
                PsdImageExportSettings.Same(saved, settings.CaptureGlobal());
            _globalExportSettings = new PsdImageExportOptionsView(saved.Snapshot(), next =>
            {
                settings.Store(next);
                if (!PsdImageExportSettings.Same(saved, settings.CaptureGlobal())) ++_exportContextVersion;
                saved = settings.CaptureGlobal();
                RefreshPrefabSyncStatus();
            }, Current, BuildGlobalExportSettings, interfaceName, inline: true);
            host.Add(_globalExportSettings);
        }

        private void ReleaseSettingsPages()
        {
            _globalExportSettings?.Dispose();
            _globalExportSettings = null;
            _aiSettingsLifetime?.Dispose();
            _aiSettingsLifetime = null;
            rootVisualElement.Q("exportSettingsHost")?.Clear();
            rootVisualElement.Q("aiNamingSettingsHost")?.Clear();
        }

        private void ConfirmResetVisibility(Func<string, bool> confirm)
        {
            var document = _session?.Document;
            if (document == null || _refreshQueued) return;
            if (confirm("只恢复 Workbench 的预览显示，不修改导出排除、命名、源 PSD 或 Prefab。") &&
                ReferenceEquals(document, _session.Document) && !_refreshQueued)
                ResetVisibility();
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
            _preview?.RequestFit();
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

        private void OnPreviewShortcut(KeyDownEvent evt)
        {
            if ((evt.keyCode != KeyCode.F && evt.keyCode != KeyCode.Space) ||
                evt.altKey || evt.ctrlKey || evt.commandKey || evt.shiftKey ||
                !string.IsNullOrEmpty(Input.compositionString)) return;
            var target = evt.target as VisualElement;
            if (target == null || (_tree != target && _tree?.Contains(target) != true &&
                _preview != target && _preview?.Contains(target) != true)) return;
            for (var element = target; element != null; element = element.parent)
                if (element is TextField || element is Button || element is BaseField<bool> ||
                    element is TextElement text && text.selection.isSelectable) return;
            if (!(evt.keyCode == KeyCode.F ? FocusSelected() : _preview?.TryFit() == true)) return;
            evt.StopPropagation();
            target.focusController?.IgnoreEvent(evt);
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
            if (changed && _settingsOpen) SetSettingsOpen(false);
            if (changed) { ++_exportContextVersion; SetExportFeedback(null); }
            _assetGuid = guid;
            SessionState.SetString(StateKey + ":asset", guid);
            if (changed) RestoreSelection();
            RefreshDocument();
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
            if (this != null && _status != null) RefreshDocument();
        }

        private void RefreshDocument()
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
            _status.text = result.Diagnostic + "　勾选只控制预览显示，不影响是否导出或 Prefab 激活。";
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
            if (_settingsOpen) ShowSettingsPage();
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
                            version.ContentFileId, ActiveStructure, _session.Document, version.CanvasAliasGroupKey);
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

        internal void ReloadReviewedStructure() => RefreshDocument();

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
                RefreshDocument();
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

        private PsdPrefabPlan BuildPrefabSyncPlan() => BuildWorkbenchPrefabPlan(_session.Document);

        internal PsdPrefabPlan BuildWorkbenchPrefabPlan(PsdDocumentSnapshot document) =>
            PsdPrefabPlanner.Build(document, DefaultPrefabActivation, _session.CaptureExport(),
                _session.CaptureNames(), _session.CapturePrefabReuse());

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

        private static (PrefabEntryAction Action, string Path, string Guid) ResolvePrefabEntry(
            PsdPrefabSyncConfig config, Func<string> proposedPath)
        {
            string guid = config.PrimaryPrefabGuid;
            if (!string.IsNullOrEmpty(guid))
            {
                if (!PsdPrefabSyncRepository.IsLivePrefab(guid, out string primary))
                {
                    string target = proposedPath();
                    return (IsOccupiedPrefabTarget(target) ? PrefabEntryAction.Relink : PrefabEntryAction.Rebuild, target, guid);
                }
                bool registered = config.Versions.Any(version => string.Equals(version.PrefabGuid, guid, StringComparison.OrdinalIgnoreCase));
                return (registered ? PrefabEntryAction.Review : PrefabEntryAction.Associate, primary, guid);
            }
            string path = proposedPath();
            return IsExistingPrefab(path)
                ? (PrefabEntryAction.Associate, path, AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets))
                : (PrefabEntryAction.Create, path, null);
        }

        private static bool IsOccupiedPrefabTarget(string path)
            => System.IO.File.Exists(path) || System.IO.File.Exists(path + ".meta") ||
                System.IO.Directory.Exists(path) || System.IO.Directory.Exists(path + ".meta") ||
                !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));

        private void RequireRebuildTarget(PsdPrefabSyncRepository.PrimaryRebuild rebuild, string path)
        {
            if (_assetGuid != rebuild.PsdGuid || !string.Equals(path, SuggestedPrimaryPath(), StringComparison.Ordinal) ||
                IsOccupiedPrefabTarget(path))
            {
                RefreshPrefabSyncStatus();
                throw new InvalidOperationException("重建目标已变化或被占用，未写入 Prefab；请返回工作台重新确认。");
            }
            rebuild.RequireCurrent();
        }

        private (PrefabEntryAction Action, string Path, string Guid) ResolvePrefabEntry(Func<string> proposedPath)
        {
            var config = PsdPrefabSyncRepository.Load(_assetGuid);
            try { return ResolvePrefabEntry(config, proposedPath); }
            finally { DestroyImmediate(config); }
        }

        private string SuggestedPrimaryPath() => GetSuggestedPrefabPath(PsdImageExportSettings.instance.PrefabRoot);

        private void RequireNewPrefabTarget(Func<string> proposedPath)
        {
            var entry = ResolvePrefabEntry(proposedPath);
            if (entry.Action == PrefabEntryAction.Create) return;
            RefreshPrefabSyncStatus();
            throw new InvalidOperationException("新建目标或主关联已变化，未写入。请返回工作台确认新的入口。");
        }

        private bool TryReviewExistingPrefab(Func<string> proposedPath, PsdImageExportOptions options,
            PsdTmpRenderingMode mode, bool attachScripts)
        {
            var entry = ResolvePrefabEntry(proposedPath);
            if (entry.Action == PrefabEntryAction.Create) return false;
            if (entry.Action is PrefabEntryAction.Relink or PrefabEntryAction.Rebuild)
                throw new InvalidOperationException("主 Prefab 已缺失；请从工作台明确重新关联或重新生成，未写入 Prefab。");
            string path = entry.Path;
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
                Add("solid-fill", options.SolidFillPolicy == PsdSolidFillPolicy.SimplifyRoundedRectangles);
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

        private void OpenPrefabAssociation() => OpenPrefabSyncReviewFor(SuggestExistingPrefab(), association: true);

        private void OpenPrefabSyncReviewFor(string targetPath, bool association = false)
        {
            if (!HasCurrentReviewSource()) return;
            if (!HasCurrentStructureFile()) RefreshDocument();
            if (StructureProblem != null || !HasCurrentReviewSource()) return;
            string guid = _assetGuid;
            long version = _exportContextVersion;
            if (_prefabSyncWindow != null && _prefabSyncWindowContext == version)
            {
                if (association) _prefabSyncWindow.OpenAssociation(targetPath);
                else _prefabSyncWindow.SelectExportTarget(targetPath);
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
            if (association) _prefabSyncWindow.OpenAssociation(targetPath);
            else _prefabSyncWindow.SelectExportTarget(targetPath);
        }

        private void SetPrefabReviewNotice(string message, int pending = 0, int conflicts = 0)
        {
            _prefabSyncStatus.text = message;
            var badge = rootVisualElement.Q<Label>("prefabDiffBadge");
            bool conflict = conflicts > 0;
            bool changed = !conflict && pending > 0;
            badge.text = conflict ? $"冲突 · {conflicts} 项" : changed ? $"有差异 · {pending} 项" : "";
            badge.tooltip = badge.text.Length == 0 ? null : message;
            badge.EnableInClassList("export-result-hidden", !conflict && !changed);
            badge.EnableInClassList("diff-pending", changed);
            badge.EnableInClassList("diff-conflict", conflict);
            _exportButton.EnableInClassList("diff-pending", changed);
            _exportButton.EnableInClassList("diff-conflict", conflict);
        }

        private void RefreshPrefabSyncStatus()
        {
            if (_prefabSyncStatus == null || _exportButton == null) return;
            if (_session?.Document != null && _structureFileStamp != null && !HasCurrentStructureFile()) QueueRefresh();
            bool ready = HasCurrentReviewSource();
            if (!ready)
            {
                SetPrefabEntry(default);
                SetPrefabReviewNotice("差异审核：等待 PSD 以最新文件完成导入。");
                _prefabSyncStamp = null;
                return;
            }
            PsdPrefabSyncConfig config = null;
            bool entryResolved = false;
            try
            {
                config = PsdPrefabSyncRepository.Load(_assetGuid);
                var entry = ResolvePrefabEntry(config, SuggestedPrimaryPath);
                SetPrefabEntry(entry);
                entryResolved = true;
                if (entry.Action != PrefabEntryAction.Review)
                {
                    _prefabSyncStamp = null;
                    SetPrefabReviewNotice(entry.Action switch
                    {
                        PrefabEntryAction.Associate => "待关联 Prefab：" + System.IO.Path.GetFileName(entry.Path),
                        PrefabEntryAction.Relink => "主 Prefab 缺失，当前导出路径已占用；可重新关联已有 Prefab，不会覆盖。",
                        PrefabEntryAction.Rebuild => "主 Prefab 缺失；可从当前 Workbench 重新生成并登记。",
                        _ => "尚无主 Prefab。"
                    });
                    return;
                }
                if (StructureProblem != null)
                {
                    _prefabSyncStamp = null;
                    SetPrefabReviewNotice("差异审核：待检查 · Workbench 结构未能读取。");
                    return;
                }
                var version = config.Versions.First(item => string.Equals(item.PrefabGuid, entry.Guid, StringComparison.OrdinalIgnoreCase));
                string path = entry.Path;
                string name = System.IO.Path.GetFileName(path);
                string stamp = $"{_assetGuid}:{_session.PrefabInputVersion}:{path}:{AssetDatabase.GetAssetDependencyHash(path)}:" +
                    AssetDatabase.GetAssetDependencyHash(PsdPrefabSyncRepository.GetConfigPath(_assetGuid));
                if (stamp == _prefabSyncStamp) return;
                var mappings = PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(version, ActiveStructure);
                var rows = PsdPrefabSyncSnapshotReader.Read(_session.RawDocument, PlanForVersion(BuildPrefabSyncPlan(), version),
                    path, mappings, version.ObjectsAtExport, version.ContentFileId);
                if (PsdPrefabSyncSnapshotReader.HasLostAllPairs(rows))
                {
                    SetPrefabReviewNotice($"差异审核：{name} · 旧审核记录与当前 Prefab 对不上");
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
                SetPrefabReviewNotice($"差异审核：{name} · " +
                    (conflicts > 0 ? $"冲突 {conflicts} 项" : pending > 0 ? $"有改动或待配对 {pending} 项" : "当前可审核项目无差异") +
                    (canvasIssue == null ? "" : " · " + canvasIssue), pending, conflicts);
                _prefabSyncStamp = stamp;
            }
            catch (Exception exception)
            {
                if (!entryResolved) SetPrefabEntry(default);
                _prefabSyncStamp = null;
                SetPrefabReviewNotice("差异审核：待检查 · " + exception.Message);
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

        private void SetImagePlaceholders(IReadOnlyList<int> ids, bool placeholder)
        {
            try
            {
                if (placeholder)
                {
                    var selected = ids.ToHashSet();
                    var settings = PsdImageExportSettings.instance.Capture(_assetGuid).NodeSettings;
                    var conflicts = settings.Nodes.Where(pair => pair.Value.VisualReuse != null &&
                        (selected.Contains(pair.Key) || (!pair.Value.VisualReuse.IsAsset &&
                            selected.Contains(pair.Value.VisualReuse.SourceId)))).Select(pair => pair.Key).ToArray();
                    if (conflicts.Length > 0)
                        throw new InvalidOperationException("请先在图片资源审核中解除这些图层的图片复用，再标记占位：" +
                            string.Join("、", conflicts.Select(id => $"{_session.GetNodeName(id) ?? "未知图层"}（ID {id}）")));
                }
                _session.SetImagePlaceholders(ids, placeholder);
                UpdateVisibility();
            }
            catch (Exception exception) { _status.text = "未能修改 Image 占位：" + exception.Message; }
        }

        private void SetScrollList(int id, bool enabled)
        {
            try
            {
                _session.SetScrollLists(new[] { id }, enabled);
                UpdateVisibility();
            }
            catch (Exception exception) { _status.text = "未能修改滚动列表标记：" + exception.Message; }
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

        private bool CanExport => CanOpenPrefabReview && _session.ExportableDrawNodeCount > 0;

        private void SetPrefabEntry((PrefabEntryAction Action, string Path, string Guid) entry)
        {
            _prefabEntry = entry;
            _exportButton.text = entry.Action switch
            {
                PrefabEntryAction.Review => "审核主 Prefab",
                PrefabEntryAction.Associate => "关联已有 Prefab…",
                PrefabEntryAction.Relink => "重新关联 Prefab…",
                PrefabEntryAction.Rebuild => "重新生成主 Prefab…",
                _ => "新建 Prefab…"
            };
            var target = rootVisualElement.Q<Label>("prefabTarget");
            if (target != null)
            {
                bool showTarget = entry.Action is PrefabEntryAction.Review or PrefabEntryAction.Associate or PrefabEntryAction.Rebuild;
                target.text = showTarget ? System.IO.Path.GetFileName(entry.Path) : "";
                target.tooltip = showTarget ? entry.Path : null;
                target.EnableInClassList("export-result-hidden", !showTarget);
            }
            UpdateExportAvailability();
        }

        private bool CanOpenPrefabReview => !_imageExportActive && !_refreshQueued && !EditorApplication.isCompiling &&
            !EditorApplication.isUpdating && StructureProblem == null && HasCurrentStructureFile() && _session?.Document != null;

        private void UpdateExportAvailability()
        {
            if (_exportButton == null) return;
            bool create = _prefabEntry.Action is PrefabEntryAction.Create or PrefabEntryAction.Rebuild;
            bool ready = CanOpenPrefabReview;
            bool canExport = ready && _session.ExportableDrawNodeCount > 0;
            _exportButton.SetEnabled(create ? canExport : ready && _prefabEntry.Action != PrefabEntryAction.Unavailable);
            _prefabActionsButton?.SetEnabled(ready);
            _attachWindowScripts?.SetEnabled(canExport && _prefabEntry.Action != PrefabEntryAction.Rebuild &&
                PsdPrefabExportExtensions.WindowScriptAttachment != null);
            string hint = _prefabEntry.Action switch
            {
                PrefabEntryAction.Create or PrefabEntryAction.Rebuild when _session?.ExportableDrawNodeCount == 0 => "没有可导出的图层。",
                PrefabEntryAction.Rebuild => "从当前 Workbench 生成新的视觉 Prefab，核实后登记为主，不恢复旧引用。",
                PrefabEntryAction.Create => "只创建新资产，不覆盖或更新已有 Prefab。",
                PrefabEntryAction.Review => "只打开差异审核，不写入资产。",
                PrefabEntryAction.Associate => "先核对配对，不自动写入或建立基线。",
                PrefabEntryAction.Relink => "主 Prefab 已缺失；选择已有资产，不自动新建。",
                _ => "等待 PSD 和目标状态就绪。"
            };
            _exportButton.tooltip = _prefabEntry.Path == null ? hint : hint + "\n" + _prefabEntry.Path;
        }

        private void ActivatePrefabEntry()
        {
            if (_prefabEntry.Action == PrefabEntryAction.Unavailable || !CanOpenPrefabReview || !HasCurrentReviewSource()) return;
            try
            {
                var expected = _prefabEntry;
                if (!expected.Equals(ResolvePrefabEntry(SuggestedPrimaryPath)))
                {
                    RefreshPrefabSyncStatus();
                    _status.text = "Prefab 目标已变化，未执行。请查看更新后的入口。";
                    return;
                }
                switch (expected.Action)
                {
                    case PrefabEntryAction.Create when CanExport:
                        var menu = new GenericMenu();
                        var sourceCurrent = CaptureImageExportCurrent(false);
                        string prefabRoot = PsdImageExportSettings.instance.PrefabRoot;
                        AddPrefabExportSourceMenu(menu, "", () => sourceCurrent() &&
                            PsdImageExportSettings.instance.PrefabRoot == prefabRoot, createOnly: true);
                        menu.ShowAsContext();
                        break;
                    case PrefabEntryAction.Review:
                        OpenPrefabSyncReviewFor(expected.Path);
                        break;
                    case PrefabEntryAction.Associate:
                        OpenPrefabSyncReviewFor(expected.Path, association: true);
                        break;
                    case PrefabEntryAction.Relink:
                        OpenPrefabSyncReviewFor(IsExistingPrefab(expected.Path) ? expected.Path : SuggestExistingPrefab(), association: true);
                        break;
                    case PrefabEntryAction.Rebuild when CanExport:
                        ShowPrimaryRebuildMenu(expected.Guid, expected.Path);
                        break;
                }
            }
            catch (Exception exception) { _status.text = "未执行 Prefab 操作：" + exception.Message; }
        }

        private void ShowPrefabActionsMenu()
        {
            if (!CanOpenPrefabReview || !HasCurrentReviewSource()) return;
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("手动关联已有 Prefab…"), false, OpenPrefabAssociation);
            try
            {
                var current = CaptureImageExportCurrent(false);
                AddImageExportMenu(menu, current);
                if (CanExport)
                {
                    foreach (var extension in PsdPrefabExportExtensions.Snapshot())
                        AddPrefabExportSourceMenu(menu, "扩展/" + extension.Label + "/导出 UI Prefab（按 PSD 效果）/",
                            current, extension);
                }
            }
            catch (Exception exception)
            {
                _status.text = "无法读取 Prefab 菜单：" + exception.Message;
            }
            menu.ShowAsContext();
        }

        private PsdPrefabExportContext CreatePrefabExportContext(PsdTmpRenderingMode renderingMode)
            => CreateExportContext(renderingMode, null, null);

        private static bool UsesWorkbenchDestination(IPsdPrefabExportExtension extension) =>
            extension == null || ReferenceEquals(extension, PsdPrefabExportExtensions.WindowScriptAttachment);

        private PsdPrefabExportContext CreateExportContext(PsdTmpRenderingMode renderingMode,
            PsdImageExportOptions imageOptions, IPsdPrefabExportExtension extension, bool saveCopy = false)
            => BuildExportContext(renderingMode, imageOptions, extension, saveCopy, null);

        private static PsdPrefabPlan ProjectForRebuild(PsdPrefabPlan plan, PsdPrefabSyncRepository.PrimaryRebuild rebuild,
            PsdWorkbenchStructureState structure, PsdDocumentSnapshot effective, out int? aliasId)
        {
            aliasId = rebuild.FindCanvasAlias(structure, effective)?.Id;
            var projected = PsdCanvasContentProjection.ForExport(plan, aliasId);
            if (ReferenceEquals(projected, plan)) aliasId = null;
            return projected;
        }

        private PsdPrefabExportContext BuildExportContext(PsdTmpRenderingMode renderingMode,
            PsdImageExportOptions imageOptions, IPsdPrefabExportExtension extension, bool saveCopy,
            PsdPrefabSyncRepository.PrimaryRebuild rebuild)
        {
            var session = _session;
            var structure = ActiveStructure;
            string assetGuid = _assetGuid;
            var names = session.CaptureNames();
            var export = session.CaptureExport();
            var prefabReuse = session.CapturePrefabReuse();
            var options = imageOptions != null && imageOptions.UsePng ? imageOptions.Snapshot() : null;
            var current = CaptureImageExportCurrent(options != null);
            var plan = PsdPrefabPlanner.Build(session.Document, DefaultPrefabActivation, export, names, prefabReuse: prefabReuse);
            bool attachScripts = extension != null && ReferenceEquals(extension, PsdPrefabExportExtensions.WindowScriptAttachment);
            bool useWorkbenchDestination = UsesWorkbenchDestination(extension);
            int? exportAlias = useWorkbenchDestination ? CanvasAliasId : null;
            plan = rebuild != null ? ProjectForRebuild(plan, rebuild, structure, session.Document, out exportAlias)
                : PsdCanvasContentProjection.ForExport(plan, exportAlias);
            string savedRoot = useWorkbenchDestination ? PsdImageExportSettings.instance.PrefabRoot : null;
            string directory = useWorkbenchDestination
                ? PsdPrefabExportDestination.GetDirectory(imageOptions?.PrefabRoot ?? savedRoot, plan.RootName) : null;
            bool IsCurrent() => current() && (!useWorkbenchDestination || PsdImageExportSettings.instance.PrefabRoot == savedRoot);
            PsdTextPrefabExportResult ExportCore(string path, Func<string, float, bool> cancel)
            {
                if (!useWorkbenchDestination)
                    return PsdTextPrefabExport.Export(assetGuid, DefaultPrefabActivation, path, renderingMode, export, names, prefabReuse,
                        options, options == null ? null : current, cancel, structure);
                string expected = PsdPrefabExportDestination.GetPrefabPath(directory, System.IO.Path.GetFileNameWithoutExtension(path));
                if (!string.Equals(path, expected, StringComparison.Ordinal))
                    throw new ArgumentException("Prefab 必须导出到当前界面目录：" + directory);
                string output = path;
                if (rebuild != null)
                {
                    RequireRebuildTarget(rebuild, path);
                    output = rebuild.GetBuildPath(plan, path);
                }
                else if (!saveCopy) RequireNewPrefabTarget(() => PsdPrefabExportDestination.GetPrefabPath(directory, plan.RootName));
                bool WriteStillCurrent()
                {
                    if (!IsCurrent()) return false;
                    if (rebuild == null) return true;
                    try
                    {
                        rebuild.RequireCurrent();
                        return !IsOccupiedPrefabTarget(path);
                    }
                    catch (Exception exception) when (exception is System.IO.IOException || exception is InvalidOperationException)
                    { return false; }
                }
                return PsdTextPrefabExport.ExportWithGeneratedTextAssets(assetGuid, DefaultPrefabActivation, output, renderingMode,
                    export, names, prefabReuse, options, WriteStillCurrent, cancel, requireExactPath: !saveCopy || attachScripts,
                    structure: structure, canvasAliasId: exportAlias);
            }
            PsdTextPrefabExportResult ExportCaptured(string path)
            {
                if (!IsCurrent()) throw new InvalidOperationException("导出上下文已过期，请重新打开导出入口。");
                string stamp = useWorkbenchDestination && !saveCopy ? CaptureExportInput(plan, options, renderingMode, attachScripts) : null;
                var result = options == null ? ExportCore(path, null) : RunImageExport(cancel => ExportCore(path, cancel));
                if (rebuild != null)
                {
                    try
                    {
                        if (!IsCurrent()) throw new InvalidOperationException("工作台在生成期间已变化。");
                        RequireRebuildTarget(rebuild, path);
                        result.Artifact = rebuild.Publish(plan, result.Artifact, path);
                        result.AssetPath = result.Artifact.AssetPath;
                        PsdPrefabSyncRepository.RegisterRebuiltPrimary(rebuild, session.RawDocument, plan,
                            result.Artifact, stamp == CaptureExportInput(plan, options, renderingMode, attachScripts) ? stamp : null,
                            structure, exportAlias);
                    }
                    catch (Exception exception)
                    {
                        RefreshPrefabSyncStatus();
                        throw new InvalidOperationException("Prefab 已生成，未设为主：" + result.AssetPath + "\n" + exception.Message, exception);
                    }
                    RefreshCanvasLayerProjection();
                    _prefabSyncStamp = null;
                    RefreshPrefabSyncStatus();
                    ReportTextExport(result);
                    _status.text += "\n已重新生成并登记为主 Prefab；旧记录保留在历史中。";
                }
                else
                {
                    ReportTextExport(result);
                    if (useWorkbenchDestination && !saveCopy && IsCurrent())
                        RegisterPrefabSyncExport(session.RawDocument, plan, result.Artifact,
                            stamp == CaptureExportInput(plan, options, renderingMode, attachScripts) ? stamp : null);
                }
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
            var plan = BuildWorkbenchPrefabPlan(PsdWorkbenchStructurePlanner.Project(loaded.Document, ActiveStructure));
            var result = PsdPrefabExporter.Export(plan, assetPath, source.Resolve);
            _status.text = $"已导出 {result.AssetPath} · {result.ImageCount} 个 Image，{result.NodeCount} 个 PSD 节点。" +
                (string.IsNullOrEmpty(result.Diagnostic) ? "" : "\n" + result.Diagnostic);
            EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(result.AssetPath));
            return result;
        }

        public PsdTextPrefabExportResult ExportTextPrefabTo(string assetPath, PsdTmpRenderingMode renderingMode = PsdTmpRenderingMode.OuterOutline)
        {
            if (!CanExport) throw new InvalidOperationException("当前没有可导出的文档，或编辑器正在导入／编译，请稍后再试。");
            var result = PsdTextPrefabExport.Export(_assetGuid, DefaultPrefabActivation, assetPath, renderingMode,
                _session.CaptureExport(), _session.CaptureNames(), prefabReuse: _session.CapturePrefabReuse(), structure: ActiveStructure);
            ReportTextExport(result);
            return result;
        }

        private void ReportTextExport(PsdTextPrefabExportResult result)
        {
            string feedback = result.SkippedTextLayers > 0 ? $"已导出 · {result.SkippedTextLayers} 个文本未生成" : "已导出 Prefab";
            SetExportFeedback(feedback, string.IsNullOrEmpty(result.Diagnostic)
                ? result.AssetPath : result.AssetPath + "\n" + result.Diagnostic);
            _status.text = $"已导出 {result.AssetPath} · {result.TextLayers} 个文本层／{result.TextComponents} 个 TMP，" +
                $"{result.FontSubstitutedLayers} 层字体替代，{result.SkippedTextLayers} 层跳过，{result.ImageCount} 个 Image。" +
                (string.IsNullOrEmpty(result.Diagnostic) ? "" : "\n" + result.Diagnostic);
            EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(result.AssetPath));
        }
    }
}
