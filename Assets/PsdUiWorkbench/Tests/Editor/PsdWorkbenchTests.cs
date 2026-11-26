using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEditor.U2D.PSD;
using PsdUiWorkbench.Presentation;
using UnityEngine;
using UnityEngine.TestTools;
using System.Collections;
using System.IO;
using System.Security.Cryptography;
using System.Reflection;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdWorkbenchTests
    {
        private static PsdNode Node(int id, int? parent = null, int order = 0, string name = "同名", bool group = false, bool flatten = false)
            => new PsdNode(id, parent, name, group, true, true, flatten, group && !flatten ? "" : "sprite" + id,
                group && !flatten ? default : new PixelRect(10, 20, 30, 40), order);
        private static PsdDocumentSnapshot Document(params PsdNode[] nodes) => new PsdDocumentSnapshot("asset", 100, 200, nodes);
        [Test]
        public void CoordinatesUseDocumentHeightRatherThanAtlasPosition()
        {
            var r = PixelRect.FromBottomLeft(426, 1946, 229, 35, 2400);
            Assert.That(r.Y, Is.EqualTo(419));
            Assert.That(r.Contains(426, 419), Is.True);
            Assert.That(r.Contains(655, 419), Is.False);
        }
        [Test]
        public void OverlapPicksTopmostAndGroupsUseDescendantBounds()
        {
            var session = new PsdSession();
            session.Refresh(Document(Node(1, group: true), Node(2, 1, 1), Node(3, 1, 2)));
            Assert.That(session.HitTest(15, 25), Is.EqualTo(2));
            Assert.That(session.Document.GetBounds(1).Width, Is.EqualTo(30));
        }
        [Test]
        public void FlattenedGroupDoesNotDrawChildrenTwice()
        {
            var doc = Document(Node(1, group: true, flatten: true), Node(2, 1, 1));
            Assert.That(doc.DrawNodes.Select(n => n.Id), Is.EqualTo(new[] { 1 }));
        }
        [Test]
        public void SelectionUsesIdentityAcrossRenameAndReorderAndClearsOnDelete()
        {
            var session = new PsdSession();
            session.Refresh(Document(Node(1), Node(2, order: 1))); session.Select(2);
            session.Refresh(Document(Node(2, order: 0, name: "新名称"), Node(1, order: 1)));
            Assert.That(session.SelectedId, Is.EqualTo(2));
            session.Refresh(Document(Node(1))); Assert.That(session.SelectedId, Is.Null);
        }
        [Test]
        public void InvalidHierarchyIsRejected()
        {
            Assert.Throws<System.ArgumentException>(() => Document(Node(1, 2), Node(2, 1)));
        }
        [Test]
        public void MissingAssetReturnsDiagnostic()
        {
            var result = new UnityPsdDocumentSource().Load("00000000000000000000000000000000");
            Assert.That(result.Document, Is.Null); Assert.That(result.Diagnostic, Is.Not.Empty);
        }
        [Test]
        public void BattleDocumentMatchesOriginalLayout()
        {
            const string path = "Assets/Psd/战斗-主菜单界面.psd";
            if (!(AssetImporter.GetAtPath(path) is PSDImporter)) Assert.Ignore("验收 PSD 未使用官方导入器。");
            var source = new UnityPsdDocumentSource();
            var result = source.Load(AssetDatabase.AssetPathToGUID(path));
            Assert.That(result.Document, Is.Not.Null, result.Diagnostic);
            Assert.That(result.Document.Width, Is.EqualTo(1080));
            Assert.That(result.Document.Height, Is.EqualTo(2400));
            var energy = result.Document.Nodes.Single(n => n.Name == "Energy Level");
            Assert.That(energy.Bounds.X, Is.EqualTo(426)); Assert.That(energy.Bounds.Y, Is.EqualTo(419));
            foreach (var node in result.Document.DrawNodes) Assert.That(source.Resolve(node.SpriteId), Is.Not.Null);
        }
        [UnityTest]
        public IEnumerator TemporaryCopySupportsVisibilityUndoRenameReimportAndExternalInspector()
        {
            const string sourcePath = "Assets/Psd/战斗-主菜单界面.psd";
            if (!(AssetImporter.GetAtPath(sourcePath) is PSDImporter)) Assert.Ignore("缺少官方导入的验收资源。");
            string folder = "Assets/PsdUiWorkbench/Tests/Temporary_" + System.Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", System.IO.Path.GetFileName(folder));
            string path = folder + "/copy.psd";
            string guid = null;
            PsdWorkbenchWindow window = null;
            PSDImporterEditor officialEditor = null;
            var priorInspectors = Resources.FindObjectsOfTypeAll<EditorWindow>().Where(w => w.GetType().Name == "PropertyEditor").ToArray();
            int psdImports = 0;
            System.Action<string[]> observe = paths => psdImports += paths.Count(p => p == path);
            try
            {
                Assert.That(AssetDatabase.CopyAsset(sourcePath, path), Is.True);
                guid = AssetDatabase.AssetPathToGUID(path);
                window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                window.ShowUtility();
                yield return null;
                window.OpenAsset(path);
                yield return null;
                yield return WaitUntilIdle(window);
                int selected = window.Session.Document.Nodes.First(n => n.Name == "Energy Level").Id;
                window.SelectLayer(selected);
                Assert.That(AssetDatabase.LoadAssetAtPath<PsdVisibilityConfig>(PsdVisibilityRepository.GetConfigPath(guid)), Is.Null, "首次打开不能创建配置。");
                byte[] psdBefore = System.IO.File.ReadAllBytes(path);
                byte[] metaBefore = System.IO.File.ReadAllBytes(path + ".meta");
                string settingsBefore = EditorJsonUtility.ToJson(AssetImporter.GetAtPath(path));
                var overrideBefore = AssetDatabase.GetImporterOverride(path);
                PsdAssetChanges.Changed += observe;
                Undo.IncrementCurrentGroup();
                window.SetNodeVisible(selected, false);
                Undo.FlushUndoRecordObjects();
                yield return null;
                Assert.That(window.SelectedLayerId, Is.EqualTo(selected));
                Assert.That(window.Session.GetVisibleBounds(selected).IsValid, Is.False);
                Assert.That(AssetDatabase.LoadAssetAtPath<PsdVisibilityConfig>(PsdVisibilityRepository.GetConfigPath(guid)), Is.Not.Null);
                Undo.IncrementCurrentGroup();
                Undo.PerformUndo();
                yield return null;
                Assert.That(window.Session.IsNodeEnabled(selected), Is.True, "Undo 应恢复显示。");
                Undo.PerformRedo();
                yield return null;
                Assert.That(window.Session.IsNodeEnabled(selected), Is.False, "Redo 应再次隐藏。");
                var selectedIds = new[] { selected, window.Session.Document.DrawNodes.First(n => n.Id != selected).Id };
                window.SelectLayers(selectedIds, selected);
                window.SetNodesExportable(selectedIds, false);
                window.Close();
                window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                window.ShowUtility();
                yield return null;
                window.OpenAsset(path);
                Assert.That(window.Session.IsNodeEnabled(selected), Is.False, "重开应恢复配置。");
                Assert.That(window.SelectedLayerId, Is.EqualTo(selected), "重开应恢复图层选择。");
                Assert.That(window.Session.SelectedIds, Is.EquivalentTo(selectedIds), "重开应恢复多选。");
                Assert.That(window.Session.CaptureExport().ExcludedLayerIds, Is.EquivalentTo(selectedIds));
                window.SelectLayers(selectedIds, selected);
                Assert.That(System.IO.File.ReadAllBytes(path), Is.EqualTo(psdBefore));
                Assert.That(System.IO.File.ReadAllBytes(path + ".meta"), Is.EqualTo(metaBefore));
                Assert.That(EditorJsonUtility.ToJson(AssetImporter.GetAtPath(path)), Is.EqualTo(settingsBefore));
                Assert.That(AssetDatabase.GetImporterOverride(path), Is.EqualTo(overrideBefore));
                Assert.That(psdImports, Is.Zero, "显隐和 Undo/Redo 不得触发 PSD 导入。");
                PsdAssetChanges.Changed -= observe;
                string renamed = folder + "/renamed.psd";
                Assert.That(AssetDatabase.MoveAsset(path, renamed), Is.Empty);
                path = renamed;
                yield return null;
                yield return WaitUntilIdle(window);
                Assert.That(window.SelectedLayerId, Is.EqualTo(selected));
                Assert.That(window.Session.SelectedIds, Is.EquivalentTo(selectedIds));
                Assert.That(window.Session.CaptureExport().ExcludedLayerIds, Is.EquivalentTo(selectedIds));
                Assert.That(window.Session.IsNodeEnabled(selected), Is.False);
                window.OpenOfficialInspector();
                Assert.That(Resources.FindObjectsOfTypeAll<EditorWindow>().Any(w => w.GetType().Name == "PropertyEditor" && !priorInspectors.Contains(w)), Is.True);
                // 原生窗口可能已经持有此 Importer 的 Editor；先释放本测试打开的窗口，避免重复所有权。
                foreach (var inspector in Resources.FindObjectsOfTypeAll<EditorWindow>().Where(w => w.GetType().Name == "PropertyEditor" && !priorInspectors.Contains(w))) inspector.Close();
                yield return null;
                Assert.That(Resources.FindObjectsOfTypeAll<Editor>().OfType<PSDImporterEditor>().Any(editor => editor.target == AssetImporter.GetAtPath(path)), Is.False,
                    "测试接管 Editor 前，原生窗口必须先释放同一 Importer。");
                // EditMode Runner 中原生 Inspector 的跟踪器不保证构建；此处由测试拥有官方 Editor。
                // 外置窗口实际构建和 Apply 另用常规 Editor 会话验收，生产窗口不创建 Editor。
                officialEditor = (PSDImporterEditor)Editor.CreateEditor(AssetImporter.GetAtPath(path), typeof(PSDImporterEditor));
                var property = officialEditor.serializedObject.FindProperty("m_ImportHiddenLayers");
                bool next = !property.boolValue;
                property.boolValue = next;
                officialEditor.serializedObject.ApplyModifiedProperties();
                officialEditor.SaveChanges();
                yield return null;
                yield return WaitUntilIdle(window);
                using (var applied = new SerializedObject(AssetImporter.GetAtPath(path)))
                    Assert.That(applied.FindProperty("m_ImportHiddenLayers").boolValue, Is.EqualTo(next));
                Assert.That(window.SelectedLayerId, Is.EqualTo(selected));
                Assert.That(window.Session.IsNodeEnabled(selected), Is.False, "官方 Apply 后独立显隐仍生效。");
                Assert.That(window.Session.SelectedIds, Is.EquivalentTo(selectedIds), "重新导入后按稳定 ID 保留多选。");
                Assert.That(window.Session.CaptureExport().ExcludedLayerIds, Is.EquivalentTo(selectedIds));
                Assert.That(window.NodeCount, Is.GreaterThan(0));
                window.ResetVisibility();
                Assert.That(window.Session.IsNodeEnabled(selected), Is.True);
                Assert.That(window.Session.CaptureExport().ExcludedLayerIds, Is.EquivalentTo(selectedIds), "重置显示不能清除导出设置。");
            }
            finally
            {
                PsdAssetChanges.Changed -= observe;
                if (officialEditor != null) Object.DestroyImmediate(officialEditor);
                foreach (var inspector in Resources.FindObjectsOfTypeAll<EditorWindow>().Where(w => w.GetType().Name == "PropertyEditor" && !priorInspectors.Contains(w))) inspector.Close();
                if (window != null) window.Close();
                if (guid != null) AssetDatabase.DeleteAsset(PsdVisibilityRepository.GetConfigPath(guid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator InterfaceNameDoesNotRenamePsdOrLinkedPrefab()
        {
            const string fixture = "Assets/Psd/战斗-背包1.psd";
            Assert.That(AssetImporter.GetAtPath(fixture), Is.InstanceOf<PSDImporter>());
            string folder = "Assets/PsdUiWorkbench/Tests/Temporary_" + System.Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            string source = folder + "/战斗-背包1.psd";
            string guid = null;
            PsdWorkbenchWindow owner = null;
            PsdNodeRenameWindow rename = null;
            string sessionKey = "PsdUiWorkbench:" + Application.dataPath + ":asset";
            string previousAsset = SessionState.GetString(sessionKey, "");
            try
            {
                Assert.That(AssetDatabase.CopyAsset(fixture, source), Is.True);
                guid = AssetDatabase.AssetPathToGUID(source);
                string original = Hash(source), meta = Hash(source + ".meta");
                string prefabPath = folder + "/Original.prefab";
                var root = new GameObject("Original");
                try { PrefabUtility.SaveAsPrefabAsset(root, prefabPath); }
                finally { Object.DestroyImmediate(root); }
                string prefabGuid = AssetDatabase.AssetPathToGUID(prefabPath);
                string prefabHash = Hash(prefabPath);
                PsdPrefabSyncRepository.Register(guid, prefabGuid, System.Array.Empty<PsdSyncEntry>());
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                owner.ShowUtility();
                yield return null;
                owner.OpenAsset(source);
                yield return WaitUntilIdle(owner, 30);
                rename = owner.OpenDocumentRootRename();
                Assert.That(rename, Is.Not.Null);
                rename.CreateGUI();
                rename.rootVisualElement.Q<TextField>("nodeName_root").value = "LevelBackpackView";
                Assert.That(rename.rootVisualElement.Q<Button>("syncPsdFilename"), Is.Null);
                Assert.That(rename.Submit(), Is.True, rename.Error);
                yield return null;
                yield return WaitUntilIdle(owner, 30);
                Assert.That(owner.rootVisualElement.Q<Label>("interfaceName").text, Is.EqualTo("LevelBackpackView"));
                Assert.That(owner.Session.GetDocumentRootName(), Is.EqualTo("LevelBackpackView"));
                Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(source));
                Assert.That(Hash(source), Is.EqualTo(original));
                Assert.That(Hash(source + ".meta"), Is.EqualTo(meta));
                Assert.That(AssetDatabase.GUIDToAssetPath(prefabGuid), Is.EqualTo(prefabPath));
                Assert.That(Hash(prefabPath), Is.EqualTo(prefabHash));
            }
            finally
            {
                if (rename != null) rename.Close();
                if (owner != null) owner.Close();
                if (!string.IsNullOrEmpty(guid))
                {
                    AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdNodeNameRepository.GetConfigPath(guid));
                }
                AssetDatabase.DeleteAsset(folder);
                SessionState.SetString(sessionKey, previousAsset);
            }
        }

        [UnityTest]
        public IEnumerator FormalPrefabExportRegistersStableMappingAndOpensReviewOnlyOnRequest()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("正式 TMP 导出需要图形设备。");
            const string fixture = "Assets/Psd/战斗-背包1.psd";
            string folder = "Assets/PsdUiWorkbench/Tests/Temporary_" + System.Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            string path = folder + "/Copy.psd", output = folder + "/Copy.prefab";
            string guid = null;
            PsdWorkbenchWindow owner = null;
            PsdPrefabSyncConfig config = null;
            string sessionKey = "PsdUiWorkbench:" + Application.dataPath + ":asset";
            string previousAsset = SessionState.GetString(sessionKey, "");
            bool hadStructureFolder = AssetDatabase.IsValidFolder(PsdWorkbenchStructureRepository.ConfigFolder);
            try
            {
                Assert.That(AssetDatabase.CopyAsset(fixture, path), Is.True);
                guid = AssetDatabase.AssetPathToGUID(path);
                if (!AssetDatabase.LoadAllAssetsAtPath(path).OfType<PsdTextMetadataAsset>().Any())
                    PsdImporterMigration.Switch(path, true);
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                owner.ShowUtility();
                yield return null;
                owner.OpenAsset(path);
                yield return WaitUntilIdle(owner, 30);
                var document = owner.Session.Document;
                Assert.That(document, Is.Not.Null);
                int excluded = document.DrawNodes.First(node => node.SourceKind == PsdLayerKind.NonText).Id;
                owner.SetNodeExportable(excluded, false);
                var plan = PsdPrefabPlanner.Build(document, owner.Session.CaptureVisibility(), owner.Session.CaptureExport(),
                    owner.Session.CaptureNames(), owner.Session.CapturePrefabReuse());
                var textAssets = new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials");
                PsdTextPrefabExportResult Export() => PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, owner.Session.CaptureVisibility(),
                    output, PsdTmpRenderingMode.OuterOutline, owner.Session.CaptureExport(), owner.Session.CaptureNames(),
                    owner.Session.CapturePrefabReuse(), null, null, null, textAssets, requireExactPath: true);
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var windowField = typeof(PsdWorkbenchWindow).GetField("_prefabSyncWindow", flags);
                var openExport = typeof(PsdWorkbenchWindow).GetMethod("OpenPrefabExportSource", flags);
                var input = (string)typeof(PsdWorkbenchWindow).GetMethod("CaptureExportInput", BindingFlags.Static | BindingFlags.NonPublic)
                    .Invoke(null, new object[] { plan, null, PsdTmpRenderingMode.OuterOutline, false });
                var original = Export();
                Assert.That(original.Artifact.Manifest.Entries.Count, Is.EqualTo(plan.Nodes.Count));
                PsdPrefabSyncRepository.RegisterNewExport(document, plan, original.Artifact, input);
                string assetGuid = AssetDatabase.AssetPathToGUID(output), configPath = PsdPrefabSyncRepository.GetConfigPath(guid);
                string previousConfig = Hash(configPath);
                Assert.Throws<System.InvalidOperationException>(() =>
                    PsdPrefabSyncRepository.RegisterNewExport(document, plan, original.Artifact, input));
                Assert.That(Hash(configPath), Is.EqualTo(previousConfig), "有效旧基线不可重置。");

                // 模拟删除旧文件后重建、测试或版本控制恢复旧 .meta，但独立审核记录仍在。
                byte[] previousMeta = File.ReadAllBytes(output + ".meta");
                Assert.That(AssetDatabase.DeleteAsset(output), Is.True);
                var result = Export();
                File.WriteAllBytes(output + ".meta", previousMeta);
                AssetDatabase.ImportAsset(output, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                Assert.That(AssetDatabase.AssetPathToGUID(output), Is.EqualTo(assetGuid));
                var oldConfig = PsdPrefabSyncRepository.Load(guid);
                try
                {
                    var lost = PsdPrefabSyncSnapshotReader.Read(document, plan, output, oldConfig.Versions.Single().Entries);
                    Assert.That(PsdPrefabSyncSnapshotReader.HasLostAllPairs(lost), Is.True);
                    openExport.Invoke(owner, new object[] { false, (System.Func<bool>)(() => true), null, false });
                    yield return null;
                    var staleReview = (PsdPrefabSyncWindow)windowField.GetValue(owner);
                    Assert.That(staleReview != null, Is.True);
                    var ui = staleReview.rootVisualElement;
                    Assert.That(ui.Q("identityWarning").ClassListContains("sync-hidden"), Is.False);
                    Assert.That(ui.Q<TreeView>("sourceTree").viewController.GetItemsCount(), Is.GreaterThan(0));
                    Assert.That(ui.Q<TreeView>("prefabTree").viewController.GetItemsCount(),
                        Is.EqualTo(AssetDatabase.LoadAssetAtPath<GameObject>(output).GetComponentsInChildren<Transform>(true).Length));
                    Assert.That(ui.Q<ScrollView>("details").contentContainer.childCount, Is.Zero);
                    Assert.That(ui.Q<ScrollView>("identityHistory").contentContainer.childCount, Is.EqualTo(plan.Nodes.Count));
                    Assert.That(ui.Q<Button>("apply").enabledSelf, Is.False);
                    staleReview.Close();
                    Assert.That(Hash(configPath), Is.EqualTo(previousConfig));
                }
                finally { Object.DestroyImmediate(oldConfig); }
                PsdPrefabSyncRepository.RegisterNewExport(document, plan, result.Artifact, input);
                config = PsdPrefabSyncRepository.Load(guid);
                Assert.That(config.PrimaryPrefabGuid, Is.EqualTo(AssetDatabase.AssetPathToGUID(output)), owner.Status);
                var baseline = config.Versions.Single().Entries;
                Assert.That(baseline.Count(entry => entry.FileId != 0), Is.EqualTo(plan.Nodes.Count));
                var current = PsdPrefabSyncSnapshotReader.Read(document, plan, output, baseline);
                var differences = PsdPrefabSyncPlanner.Compare(baseline, current);
                Assert.That(differences.Where(row => row.Status != PsdSyncStatus.Consistent)
                    .Select(row => $"{row.LayerId}/{row.Field}/{row.Status}"), Is.Empty);
                Assert.That((EditorWindow)windowField.GetValue(owner) == null, Is.True);
                var tracked = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(item => item, Hash);
                string auditedBefore = Hash(configPath);
                openExport.Invoke(owner, new object[] { false, (System.Func<bool>)(() => true), null, false });
                Assert.That((EditorWindow)windowField.GetValue(owner) == null, Is.True, "首次正式登记后，原样再导出不应自动打开审核。");
                Assert.That(owner.Status, Does.Contain("无改动，未写入"));
                Assert.That(owner.rootVisualElement.Q<Label>("exportResult").text, Is.EqualTo("无改动，未写入"));
                owner.OpenAsset(path);
                Assert.That(owner.rootVisualElement.Q<Label>("exportResult").text, Is.EqualTo("无改动，未写入"));
                Assert.That(Hash(configPath), Is.EqualTo(auditedBefore));
                Assert.That(Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(item => item, Hash), Is.EquivalentTo(tracked));
                var entryButton = owner.rootVisualElement.Q<Button>("exportPrefab");
                Assert.That(entryButton.text, Is.EqualTo("审核主 Prefab"));
                using (var submit = NavigationSubmitEvent.GetPooled())
                {
                    submit.target = entryButton;
                    entryButton.SendEvent(submit);
                }
                yield return null;
                var reviewer = (EditorWindow)windowField.GetValue(owner);
                Assert.That(reviewer != null, Is.True);
                Assert.That(reviewer.rootVisualElement.Q<Button>("apply").enabledSelf, Is.False);
                Assert.That(reviewer.rootVisualElement.Q<Label>("status").text, Is.EqualTo("当前可审核项目无差异"));
                Assert.That(Hash(configPath), Is.EqualTo(auditedBefore));
                Assert.That(Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(item => item, Hash), Is.EquivalentTo(tracked));
                reviewer.Close();

                var plannedLayer = plan.Nodes.First(node => !node.ParentId.HasValue && node.IsImage &&
                    document.Find(node.Id).SourceKind == PsdLayerKind.NonText);
                int layer = plannedLayer.Id;
                var contents = PrefabUtility.LoadPrefabContents(output);
                try
                {
                    var canvasContent = contents.transform.Find("Content");
                    var moving = canvasContent.GetChild(plannedLayer.SiblingIndex);
                    var manual = new GameObject("StructureProbe", typeof(RectTransform));
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(manual, contents.scene);
                    var rect = (RectTransform)manual.transform;
                    rect.SetParent(canvasContent, false);
                    rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.one * 0.5f;
                    moving.SetParent(rect, false);
                    rect.SetSiblingIndex(plannedLayer.SiblingIndex);
                    Assert.That(PrefabUtility.SaveAsPrefabAsset(contents, output), Is.Not.Null);
                }
                finally { PrefabUtility.UnloadPrefabContents(contents); }
                Assert.That(owner.SetNodeNames(new System.Collections.Generic.Dictionary<int, string> { [layer] = "VerifiedName" }), Is.True);
                openExport.Invoke(owner, new object[] { false, (System.Func<bool>)(() => true), null, false });
                yield return null;
                reviewer = (EditorWindow)windowField.GetValue(owner);
                Assert.That(reviewer != null, Is.True, "真实的源侧变化应进入审核。");
                Assert.That(Hash(configPath), Is.EqualTo(auditedBefore));
                plan = PsdPrefabPlanner.Build(document, owner.Session.CaptureVisibility(), owner.Session.CaptureExport(),
                    owner.Session.CaptureNames(), owner.Session.CapturePrefabReuse());
                current = PsdPrefabSyncSnapshotReader.Read(document, plan, output, baseline,
                    config.Versions.Single().ObjectsAtExport, config.Versions.Single().ContentFileId);
                Assert.That(current.Single(entry => entry.LayerId == layer).Prefab.ParentId, Is.EqualTo(int.MinValue),
                    "新分组不能被当作已登记的画布容器。");
                var name = PsdPrefabSyncPlanner.Compare(baseline, current)
                    .Single(row => row.LayerId == layer && row.Field == PsdSyncField.Name);
                Assert.That(name.Status, Is.EqualTo(PsdSyncStatus.SourceOnly));
                void ClickReviewRow(Button button)
                {
                    using var click = NavigationSubmitEvent.GetPooled();
                    click.target = button;
                    button.SendEvent(click);
                }
                var fieldAction = reviewer.rootVisualElement.Q<TreeView>("sourceTree").Query<Button>("fieldRowAction").ToList()
                    .Single(button => !button.ClassListContains("sync-hidden") && button.tooltip.Contains("VerifiedName"));
                string beforeField = Hash(output);
                ClickReviewRow(fieldAction);
                yield return null;
                Assert.That(reviewer.rootVisualElement.Q<Button>("apply").enabledSelf, Is.True);
                Assert.That(reviewer.rootVisualElement.Q<Button>("apply").text, Does.StartWith("提交选中改动到 Prefab"));
                Assert.That(Hash(output), Is.EqualTo(beforeField), "暂存源值不能先写 Prefab");
                Assert.That(reviewer.rootVisualElement.Q<TreeView>("prefabTree").Query<Label>("sync-node-name").ToList()
                    .Any(label => label.text == name.Proposed), Is.True, "字段应立即投影到右树。");

                var reviewUi = reviewer.rootVisualElement;
                var rightTree = reviewUi.Q<TreeView>("prefabTree");
                Button ContentAction(string label) => rightTree.Query<Button>("structureRowAction").ToList()
                    .SingleOrDefault(button => !button.ClassListContains("sync-hidden") && button.text == label &&
                        button.tooltip.Contains("/StructureProbe"));
                var receive = ContentAction("预览到 Workbench");
                Assert.That(receive, Is.Not.Null, reviewUi.Q<Label>("message").text + "\n" +
                    string.Join("\n", rightTree.Query<Button>("structureRowAction").ToList()
                        .Where(button => !button.ClassListContains("sync-hidden")).Select(button => button.text + "：" + button.tooltip)));
                string structurePath = PsdWorkbenchStructureRepository.GetConfigPath(guid);
                var protectedFiles = new[] { path, path + ".meta", output, output + ".meta", configPath, configPath + ".meta" }
                    .ToDictionary(asset => asset, Hash);
                ClickReviewRow(receive);
                yield return null;
                var applyStructure = reviewUi.Q<Button>("applyStructure");
                Assert.That(applyStructure.enabledSelf, Is.True, reviewUi.Q<Label>("message").text);
                Assert.That(applyStructure.text, Is.EqualTo("保存结构到 Workbench（1）"));
                Assert.That(reviewUi.Q<Button>("apply").enabledSelf, Is.False, "混合草稿不能先提交字段。");
                Assert.That(reviewUi.Q<Label>("sourceTreeTitle").text, Does.Contain("未保存"));
                Assert.That(reviewUi.Q<TreeView>("previewTree"), Is.Null);
                Assert.That(reviewUi.Q<TreeView>("sourceTree").Query<Label>("sync-node-name").ToList().Any(label => label.text == "StructureProbe"), Is.True);
                Assert.That(reviewUi.Q<Foldout>("structurePanel").ClassListContains("sync-hidden"), Is.True, "安全单解不应先要求选择。");
                var structureSummary = reviewUi.Q<ScrollView>("queuedStructures");
                var fieldSummary = reviewUi.Q<ScrollView>("queuedFields");
                Assert.That(fieldSummary.Query<Label>().ToList().Any(label => label.text.Contains("提交到 Prefab") && label.text.Contains("VerifiedName")), Is.True);
                Assert.That(structureSummary.Query<Label>().ToList().Any(label => label.text.Contains("保存到 Workbench") && label.text.Contains("StructureProbe")), Is.True);
                var projection = reviewUi.Q<DropdownField>("treeProjection");
                projection.index = 1;
                reviewUi.Q<TextField>("search").value = "不会匹配的筛选";
                Assert.That(structureSummary.Query<Button>().ToList().Count + fieldSummary.Query<Button>().ToList().Count,
                    Is.EqualTo(2), "投影和筛选不会清除草稿。");
                reviewUi.Q<TextField>("search").value = "";
                projection.index = 0;
                yield return null;
                Assert.That(owner.Session.Document.Find(layer).ParentId, Is.Null);
                Assert.That(File.Exists(structurePath), Is.False);
                Assert.That(protectedFiles.Keys.ToDictionary(asset => asset, Hash), Is.EquivalentTo(protectedFiles));

                var remove = ContentAction("取消预览");
                Assert.That(remove, Is.Not.Null);
                ClickReviewRow(remove);
                yield return null;
                Assert.That(applyStructure.enabledSelf, Is.False);
                Assert.That(ContentAction("预览到 Workbench"), Is.Not.Null, "取消后应恢复原差异");
                Assert.That(reviewUi.Q<Button>("apply").enabledSelf, Is.True, "移除结构不应清除字段草稿。");
                ClickReviewRow(ContentAction("预览到 Workbench"));
                yield return null;
                var applyMethod = typeof(PsdPrefabSyncWindow).GetMethod("ApplyStructure", flags);
                applyMethod.Invoke(reviewer, new object[] { (System.Func<string, bool>)(_ => false) });
                Assert.That(File.Exists(structurePath), Is.False);
                var time = File.GetLastWriteTimeUtc(output);
                try
                {
                    applyMethod.Invoke(reviewer, new object[] { (System.Func<string, bool>)(_ =>
                    {
                        File.SetLastWriteTimeUtc(output, time.AddSeconds(-10));
                        return true;
                    }) });
                    Assert.That(File.Exists(structurePath), Is.False, "确认期间快照改变，不得部分写入");
                    Assert.That(reviewUi.Q<Label>("message").text, Does.Contain("未保存"));
                }
                finally { File.SetLastWriteTimeUtc(output, time); }
                ClickReviewRow(applyStructure);
                Assert.That(File.Exists(structurePath), Is.True, reviewUi.Q<Label>("message").text);
                var adopted = owner.Session.Structure.Groups.Single();
                Assert.That(owner.Session.Document.Find(layer).ParentId, Is.EqualTo(adopted.Id));
                Assert.That(owner.Session.RawDocument.Find(layer).ParentId, Is.Null);
                Assert.That(protectedFiles.Keys.ToDictionary(asset => asset, Hash), Is.EquivalentTo(protectedFiles));
                var reviewed = (System.Collections.Generic.IReadOnlyList<PsdSyncDifference>)
                    typeof(PsdPrefabSyncWindow).GetField("_differences", flags).GetValue(reviewer);
                Assert.That(reviewed.Any(diff => diff.LayerId == layer && diff.Field == PsdSyncField.Parent), Is.False);
                Assert.That(reviewUi.Q<Button>("apply").enabledSelf, Is.True, "重读后应保留不受移动影响的改名选择。");
                var afterStructure = PsdPrefabPlanner.Build(owner.Session.Document, owner.Session.CaptureVisibility(),
                    owner.Session.CaptureExport(), owner.Session.CaptureNames(), owner.Session.CapturePrefabReuse());
                PsdWorkbenchStructureBatch.EnsureEquivalentExportLayout(plan, afterStructure);
                var applySelection = typeof(PsdPrefabSyncWindow).GetMethod("ApplySelection", flags);
                applySelection.Invoke(reviewer, new object[] { (System.Func<string, bool>)(_ => false) });
                Assert.That(Hash(output), Is.EqualTo(beforeField));
                ClickReviewRow(reviewUi.Q<Button>("apply"));
                var changed = AssetDatabase.LoadAssetAtPath<GameObject>(output).transform.Find("Content/StructureProbe/" + name.Proposed);
                Assert.That(changed != null, Is.True, reviewUi.Q<Label>("message").text);
                Assert.That(((RectTransform)changed.parent.parent).anchorMax, Is.EqualTo(Vector2.one));
                foreach (var asset in protectedFiles.Keys.Where(item => item != output && item != configPath))
                    Assert.That(Hash(asset), Is.EqualTo(protectedFiles[asset]), asset);
                protectedFiles[output] = Hash(output);
                protectedFiles[configPath] = Hash(configPath);

                Undo.PerformUndo();
                yield return null;
                yield return WaitUntilIdle(owner, 30);
                Assert.That(owner.Session.Document.Find(layer).ParentId, Is.Null);
                Undo.PerformRedo();
                yield return null;
                yield return WaitUntilIdle(owner, 30);
                Assert.That(owner.Session.Document.Find(layer).ParentId, Is.EqualTo(adopted.Id));
                var quickCopy = PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, owner.Session.CaptureVisibility(),
                    folder + "/StructuredSpriteCopy.prefab", PsdTmpRenderingMode.OuterOutline,
                    owner.Session.CaptureExport(), owner.Session.CaptureNames(), owner.Session.CapturePrefabReuse(),
                    null, null, null, textAssets, requireExactPath: true, structure: owner.Session.Structure);
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(quickCopy.AssetPath).transform.Find("Content/StructureProbe/" + name.Proposed), Is.Not.Null);
                string textCopy = folder + "/StructuredTextCopy.prefab";
                var pngOptions = new PsdImageExportOptions
                {
                    UsePng = true, ImageRoot = folder + "/PNG", CommonRoot = folder + "/Common",
                    DocumentFolder = "Copy", PrefabRoot = folder, Deduplicate = false, AllowUnverifiedEffects = true,
                    NodeSettings = new PsdImageExportState(new System.Collections.Generic.Dictionary<int, PsdImageNodeSettings>
                    {
                        [layer] = new PsdImageNodeSettings("ui_icon_structure")
                    })
                };
                var imageOnly = new PsdExportState(owner.Session.Document.DrawNodes.Where(node => node.Id != layer).Select(node => node.Id));
                var exported = PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, owner.Session.CaptureVisibility(),
                    textCopy, PsdTmpRenderingMode.OuterOutline, imageOnly, owner.Session.CaptureNames(),
                    owner.Session.CapturePrefabReuse(), pngOptions, () => true, null, textAssets, requireExactPath: true,
                    structure: owner.Session.Structure);
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(exported.AssetPath).transform.Find("Content/StructureProbe/" + name.Proposed), Is.Not.Null);
                Assert.That(protectedFiles.Keys.ToDictionary(asset => asset, Hash), Is.EquivalentTo(protectedFiles));
            }
            finally
            {
                if (config != null) Object.DestroyImmediate(config);
                if (owner != null) owner.Close();
                SessionState.SetString(sessionKey, previousAsset);
                if (!string.IsNullOrEmpty(guid))
                {
                    AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdWorkbenchStructureRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdNodeNameRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdVisibilityRepository.GetConfigPath(guid));
                }
                AssetDatabase.DeleteAsset(folder);
                string structureFolder = PsdWorkbenchStructureRepository.ConfigFolder;
                if (!hadStructureFolder && Directory.Exists(structureFolder) && Directory.GetFileSystemEntries(structureFolder).Length == 0)
                    AssetDatabase.DeleteAsset(structureFolder);
            }
        }

        [UnityTest]
        public IEnumerator ExistingPrimaryRoutesBothExportSourcesToReviewWithoutWritingAssets()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string fixture = AssetDatabase.FindAssets("", new[] { "Assets/Psd" })
                .Select(AssetDatabase.GUIDToAssetPath).Single(path => path.EndsWith("（LevelMenuView）.psd"));
            string leaf = "Temporary_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            string source = folder + "/Copy.psd";
            string output = folder + "/Published.prefab";
            string sessionKey = "PsdUiWorkbench:" + Application.dataPath + ":asset";
            string previousAsset = SessionState.GetString(sessionKey, "");
            var priorImageWindows = Resources.FindObjectsOfTypeAll<PsdImageExportWindow>();
            string guid = null;
            PsdWorkbenchWindow owner = null;
            var root = new GameObject("Published");
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                Assert.That(AssetDatabase.CopyAsset(fixture, source), Is.True);
                guid = AssetDatabase.AssetPathToGUID(source);
                Assert.That(PrefabUtility.SaveAsPrefabAsset(root, output), Is.Not.Null);
                PsdPrefabSyncRepository.Register(guid, AssetDatabase.AssetPathToGUID(output), new PsdSyncEntry[0]);
                string before = Hash(output);
                string config = PsdPrefabSyncRepository.GetConfigPath(guid);
                string configBefore = Hash(config);

                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                owner.ShowUtility();
                yield return null;
                owner.OpenAsset(source);
                yield return WaitUntilIdle(owner, 30);

                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var export = typeof(PsdWorkbenchWindow).GetMethod("OpenPrefabExportSource", flags);
                var review = typeof(PsdWorkbenchWindow).GetField("_prefabSyncWindow", flags);
                foreach (bool usePng in new[] { true, false })
                {
                    export.Invoke(owner, new object[] { usePng, (System.Func<bool>)(() => true), null, false });
                    yield return null;
                    var window = (PsdPrefabSyncWindow)review.GetValue(owner);
                    Assert.That(window != null, Is.True, "有主 Prefab 时应打开差异审核，而不是开始导出。");
                    Assert.That(window.rootVisualElement.Q<DropdownField>("version").value, Does.EndWith(output));
                    Assert.That(window.rootVisualElement.Q<Button>("apply").enabledSelf, Is.False);
                    Assert.That(Hash(output), Is.EqualTo(before));
                    Assert.That(Hash(config), Is.EqualTo(configBefore));
                    Assert.That(Directory.GetFiles(folder, "*.prefab"), Has.Length.EqualTo(1));
                    window.Close();
                }
            }
            finally
            {
                foreach (var window in Resources.FindObjectsOfTypeAll<PsdImageExportWindow>().Except(priorImageWindows))
                    window.Close();
                if (owner != null) owner.Close();
                Object.DestroyImmediate(root);
                SessionState.SetString(sessionKey, previousAsset);
                if (!string.IsNullOrEmpty(guid)) AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator ToolbarNeverSilentlySubstitutesCreateReviewOrAssociation()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_PrefabEntry_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf, source = folder + "/Copy.psd";
            string fixture = AssetDatabase.GUIDToAssetPath("38f39a6a2f2a2244fb71cc86e8d820b4");
            var settings = PsdImageExportSettings.instance;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var prefabRoot = typeof(PsdImageExportSettings).GetField("_prefabRoot", flags);
            string oldRoot = settings.PrefabRoot;
            string sessionKey = "PsdUiWorkbench:" + Application.dataPath + ":asset";
            string previousAsset = SessionState.GetString(sessionKey, "");
            string guid = null;
            PsdWorkbenchWindow owner = null;
            GameObject specimen = null;
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                Assert.That(AssetDatabase.CopyAsset(fixture, source), Is.True);
                guid = AssetDatabase.AssetPathToGUID(source);
                string config = PsdPrefabSyncRepository.GetConfigPath(guid);
                prefabRoot.SetValue(settings, folder); // 只为测试重定向路径，不保存全局设置。
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                owner.ShowUtility();
                yield return null;
                owner.OpenAsset(source);
                yield return WaitUntilIdle(owner, 30);
                var ui = owner.rootVisualElement;
                var button = ui.Q<Button>("exportPrefab");
                var target = ui.Q<Label>("prefabTarget");
                var status = typeof(PsdWorkbenchWindow).GetMethod("RefreshPrefabSyncStatus", flags);
                var review = typeof(PsdWorkbenchWindow).GetField("_prefabSyncWindow", flags);
                void Click()
                {
                    using var submit = NavigationSubmitEvent.GetPooled();
                    submit.target = button;
                    button.SendEvent(submit);
                }
                Assert.That(button.text, Is.EqualTo("新建 Prefab…"));
                Assert.That(ui.Q<Button>("frameSelection"), Is.Null);
                Assert.That(ui.Q<Button>("fit"), Is.Null);
                string stem = owner.Session.GetDocumentRootName();
                AssetDatabase.CreateFolder(folder, stem);
                string exact = folder + "/" + stem + "/" + stem + ".prefab";
                specimen = new GameObject(stem);
                Assert.That(PrefabUtility.SaveAsPrefabAsset(specimen, exact), Is.Not.Null);
                string prefabHash = Hash(exact);
                string psdHash = Hash(source);
                Assert.That(button.text, Is.EqualTo("新建 Prefab…"), "点击前模拟同名目标刚出现。");
                Click();
                Assert.That(button.text, Is.EqualTo("关联已有 Prefab…"));
                Assert.That(ui.Q<Label>("status").text, Does.Contain("目标已变化"));
                Assert.That(review.GetValue(owner), Is.Null, "不能把旧的「新建」点击改成打开关联。");
                Assert.That(target.text, Is.EqualTo(stem + ".prefab"));
                Click();
                yield return null;
                var selection = (PsdPrefabSyncWindow)review.GetValue(owner);
                Assert.That(selection != null, Is.True);
                var association = selection.rootVisualElement.Q<Foldout>("association");
                Assert.That(association.value, Is.True);
                Assert.That(AssetDatabase.GetAssetPath(association.Q<UnityEditor.UIElements.ObjectField>("candidate").value), Is.EqualTo(exact));
                Assert.That(File.Exists(config), Is.False, "打开关联不登记基线。");
                Assert.That(Hash(exact), Is.EqualTo(prefabHash));
                selection.Close();

                PsdPrefabSyncRepository.Register(guid, AssetDatabase.AssetPathToGUID(exact), new PsdSyncEntry[0]);
                string configHash = Hash(config);
                status.Invoke(owner, null);
                Assert.That(button.text, Is.EqualTo("审核主 Prefab"));
                Assert.That(target.tooltip, Is.EqualTo(exact));
                Click();
                yield return null;
                selection = (PsdPrefabSyncWindow)review.GetValue(owner);
                Assert.That(selection != null, Is.True);
                Assert.That(Hash(exact), Is.EqualTo(prefabHash));
                Assert.That(Hash(config), Is.EqualTo(configHash));
                Assert.That(Hash(source), Is.EqualTo(psdHash));
                selection.Close();

                // 副本走真实创建事务。只保留一个非文本图层，避免生成字库落到工程默认目录。
                var kept = owner.Session.Document.DrawNodes.First(node => node.SourceKind == PsdLayerKind.NonText);
                owner.SetNodesExportable(owner.Session.Document.DrawNodes.Where(node => node.Id != kept.Id)
                    .Select(node => node.Id).ToArray(), false);
                var context = (PsdPrefabExportContext)typeof(PsdWorkbenchWindow).GetMethod("CreateExportContext", flags)
                    .Invoke(owner, new object[] { PsdTmpRenderingMode.OuterOutline, null, null, true });
                string copy = context.ExportPrefab(exact);
                Assert.That(copy, Is.Not.EqualTo(exact));
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(copy), Is.Not.Null);
                Assert.That(Hash(exact), Is.EqualTo(prefabHash));
                Assert.That(Hash(config), Is.EqualTo(configHash), "另存为副本不应重新登记主关联或审核基线。");

                Assert.That(AssetDatabase.DeleteAsset(exact), Is.True);
                status.Invoke(owner, null);
                Assert.That(button.text, Is.EqualTo("重新生成主 Prefab…"));
                Assert.That(target.tooltip, Is.EqualTo(exact));
                var oldConfig = PsdPrefabSyncRepository.Load(guid);
                string oldGuid = oldConfig.PrimaryPrefabGuid;
                Object.DestroyImmediate(oldConfig);
                var rebuild = typeof(PsdWorkbenchWindow).GetMethod("RebuildPrimary", flags);
                void Rebuild(System.Func<string, bool> confirm) => rebuild.Invoke(owner, new object[]
                    { false, oldGuid, exact, (System.Func<bool>)(() => true), confirm });
                bool offered = false;
                Rebuild(message => { offered = message.Contains(exact) && message.Contains("旧 GUID"); return false; });
                Assert.That(offered, Is.True);
                Assert.That(File.Exists(exact), Is.False);
                Assert.That(Hash(config), Is.EqualTo(configHash));

                string interveningHash = null;
                var stopped = Assert.Throws<TargetInvocationException>(() => Rebuild(_ =>
                {
                    string incoming = folder + "/Incoming.prefab";
                    Assert.That(PrefabUtility.SaveAsPrefabAsset(specimen, incoming), Is.Not.Null);
                    Assert.That(AssetDatabase.MoveAsset(incoming, exact), Is.Empty);
                    interveningHash = Hash(exact);
                    return true;
                }));
                Assert.That(stopped.InnerException.Message, Does.Contain("被占用"));
                Assert.That(Hash(exact), Is.EqualTo(interveningHash));
                Assert.That(Hash(config), Is.EqualTo(configHash));
                Assert.That(button.text, Is.EqualTo("重新关联 Prefab…"));
                Click();
                yield return null;
                selection = (PsdPrefabSyncWindow)review.GetValue(owner);
                Assert.That(selection != null && selection.rootVisualElement.Q<Foldout>("association").value, Is.True);
                Assert.That(AssetDatabase.GetAssetPath(selection.rootVisualElement
                    .Q<UnityEditor.UIElements.ObjectField>("candidate").value), Is.EqualTo(exact));
                selection.Close();
                Assert.That(AssetDatabase.DeleteAsset(exact), Is.True);
                status.Invoke(owner, null);
                Rebuild(_ => true);
                Assert.That(button.text, Is.EqualTo("审核主 Prefab"));
                Assert.That(File.Exists(exact), Is.True);
                var after = PsdPrefabSyncRepository.Load(guid);
                try
                {
                    Assert.That(after.PrimaryPrefabGuid, Is.EqualTo(AssetDatabase.AssetPathToGUID(exact)));
                    Assert.That(after.PrimaryPrefabGuid, Is.Not.EqualTo(oldGuid));
                    Assert.That(after.Versions.Count, Is.EqualTo(2), "旧主只保留在历史，另存的副本不被登记。");
                    Assert.That(after.Versions.Single(version => version.PrefabGuid == oldGuid).Entries, Is.Empty);
                    Assert.That(after.Versions.Single(version => version.PrefabGuid == after.PrimaryPrefabGuid)
                        .Entries.Single(row => row.LayerId == kept.Id).FileId, Is.Not.Zero);
                    Assert.That(Hash(source), Is.EqualTo(psdHash));
                }
                finally { Object.DestroyImmediate(after); }
            }
            finally
            {
                if (owner != null) owner.Close();
                if (specimen != null) Object.DestroyImmediate(specimen);
                prefabRoot.SetValue(settings, oldRoot);
                SessionState.SetString(sessionKey, previousAsset);
                if (guid != null)
                {
                    AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdVisibilityRepository.GetConfigPath(guid));
                }
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator WorkbenchSettingsSwitchesPagesWithoutSavingAndKeepsTheResetOutOfTheToolbar()
        {
            string key = "PsdUiWorkbench:" + Application.dataPath + ":asset";
            string previousAsset = SessionState.GetString(key, "");
            string settingsPath = PsdImageExportSettings.SettingsPath;
            byte[] before = File.Exists(settingsPath) ? File.ReadAllBytes(settingsPath) : null;
            var globals = PsdImageExportSettings.instance.CaptureGlobal();
            PsdWorkbenchWindow window = null;
            try
            {
                SessionState.SetString(key, "");
                window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                window.ShowUtility();
                window.position = new Rect(20, 50, 750, 500);
                yield return null;
                var ui = window.rootVisualElement;
                var toolbar = ui.Q(className: "toolbar");
                var settings = ui.Q<Button>("workbenchSettings");
                var panel = ui.Q("settingsPanel");
                var body = ui.Q("workbenchBody");
                var layers = ui.Q<PsdLayerTree>("layers");
                var preview = ui.Q<PsdPreview>();
                void Click(Button button)
                {
                    using var submit = NavigationSubmitEvent.GetPooled();
                    submit.target = button;
                    button.SendEvent(submit);
                }
                Assert.That(toolbar.Q("resetVisibility"), Is.Null);
                Assert.That(toolbar.Q("attachWindowScripts"), Is.Null);
                Assert.That(panel.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(body.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Click(settings);
                yield return null;
                Assert.That(body.resolvedStyle.display, Is.EqualTo(DisplayStyle.None),
                    "设置打开时必须停用整棵工作台视图，TreeView 的原生子控件不能继续绘制。");
                Assert.That(panel.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                var category = panel.Q<DropdownField>("settingsCategory");
                var advanced = panel.Q<Foldout>("advancedDisplaySettings");
                Assert.That(category.value, Is.EqualTo("显示"));
                Assert.That(advanced.value, Is.False);
                Assert.That(advanced.Q<Button>("resetVisibility").enabledSelf, Is.False, "未选 PSD 时不能重置显隐。");
                category.index = 1;
                yield return null;
                var export = panel.Q("exportSettings");
                Assert.That(export.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(export.layout.width, Is.GreaterThan(0));
                Assert.That(settings.worldBound.xMax, Is.LessThanOrEqualTo(ui.worldBound.xMax + 1));
                var field = export.Q<TextField>("prefabRoot");
                string scratch = "Assets/NeverWrite_" + System.Guid.NewGuid().ToString("N");
                field.value = scratch;
                category.index = 2;
                yield return null;
                var ai = panel.Q("aiNamingSettingsHost");
                var credential = ai.Q<TextField>("key");
                Assert.That(ai.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(credential.isPasswordField, Is.True);
                credential.value = "临时占位，不测试写入凭据";
                category.index = 1;
                Assert.That(field.value, Is.EqualTo(scratch), "切页保留导出设置草稿。");
                category.index = 2;
                Assert.That(ai.Q<TextField>("key").value, Is.Empty, "离开 AI 页会丢弃尚未保存的 Key。");
                Click(panel.Q<Button>("closeSettings"));
                yield return null;
                Assert.That(panel.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(body.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(ui.Q<PsdLayerTree>("layers"), Is.SameAs(layers));
                Assert.That(ui.Q<PsdPreview>(), Is.SameAs(preview));
                Assert.That(panel.Q<TextField>("prefabRoot"), Is.Null);
                Assert.That(File.Exists(settingsPath), Is.EqualTo(before != null));
                if (before != null) Assert.That(File.ReadAllBytes(settingsPath), Is.EqualTo(before));
                Assert.That(Directory.Exists(scratch), Is.False);
                Assert.That(PsdImageExportSettings.Same(globals, PsdImageExportSettings.instance.CaptureGlobal()), Is.True);
            }
            finally
            {
                if (window != null) window.Close();
                SessionState.SetString(key, previousAsset);
            }
        }

        [UnityTest]
        public IEnumerator PrefabDifferenceBadgeAppearsAndClearsAfterTheDifferenceIsReverted()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_DifferenceBadge_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf, source = folder + "/Badge.psd";
            string key = "PsdUiWorkbench:" + Application.dataPath + ":asset";
            string previousAsset = SessionState.GetString(key, ""), guid = null;
            var globals = PsdImageExportSettings.instance;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var rootField = typeof(PsdImageExportSettings).GetField("_prefabRoot", flags);
            string oldRoot = globals.PrefabRoot;
            PsdWorkbenchWindow window = null;
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                Assert.That(AssetDatabase.CopyAsset(AssetDatabase.GUIDToAssetPath("e50fcc91117196040b1e1ed08ca0eaf5"), source), Is.True);
                guid = AssetDatabase.AssetPathToGUID(source);
                SessionState.SetString(key, "");
                rootField.SetValue(globals, folder);
                window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                window.ShowUtility();
                yield return null;
                window.OpenAsset(source);
                yield return WaitUntilIdle(window, 45);
                var kept = window.Session.Document.DrawNodes.Single(node => node.Id == 3827); // 根图层，避免把父组边界差异带入夹具。
                window.SelectLayer(kept.Id);
                yield return null;
                var preview = window.rootVisualElement.Q<PsdPreview>();
                Assert.That(preview.Frame(kept.Bounds), Is.True);
                yield return null;
                var canvas = preview.Children().First();
                Vector2 DocumentOrigin() => preview.WorldToLocal(canvas.LocalToWorld(Vector2.zero));
                Vector2 origin = DocumentOrigin();
                Vector3 zoom = canvas.style.scale.value.value;
                void SwitchSettings(string id)
                {
                    var control = window.rootVisualElement.Q<Button>(id);
                    using var submit = NavigationSubmitEvent.GetPooled();
                    submit.target = control;
                    control.SendEvent(submit);
                }
                SwitchSettings("workbenchSettings");
                yield return null;
                Assert.That(window.rootVisualElement.Q("workbenchBody").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                SwitchSettings("closeSettings");
                yield return null;
                Assert.That(window.SelectedLayerId, Is.EqualTo(kept.Id));
                Assert.That(DocumentOrigin(), Is.EqualTo(origin));
                Assert.That(canvas.style.scale.value.value, Is.EqualTo(zoom));
                window.SetNodesExportable(window.Session.Document.DrawNodes.Where(node => node.Id != kept.Id).Select(node => node.Id).ToArray(), false);
                string stem = window.Session.GetDocumentRootName();
                string path = folder + "/" + stem + "/" + stem + ".prefab";
                var context = (PsdPrefabExportContext)typeof(PsdWorkbenchWindow).GetMethod("CreateExportContext", flags)
                    .Invoke(window, new object[] { PsdTmpRenderingMode.OuterOutline, null, null, false });
                context.ExportPrefab(path);
                var refresh = typeof(PsdWorkbenchWindow).GetMethod("RefreshPrefabSyncStatus", flags);
                var ui = window.rootVisualElement;
                var badge = ui.Q<Label>("prefabDiffBadge");
                var button = ui.Q<Button>("exportPrefab");
                string config = PsdPrefabSyncRepository.GetConfigPath(guid);
                byte[] baseline = File.ReadAllBytes(config);
                Assert.That(badge.ClassListContains("export-result-hidden"), Is.True, ui.Q<Label>("prefabSyncStatus").text);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                var image = prefab.GetComponentInChildren<UnityEngine.UI.Image>(true);
                bool initial = image.gameObject.activeSelf;
                Assert.That(initial, Is.True);
                string initialName = image.name;
                void EditPrefab(bool active, string name)
                {
                    var selected = PrefabUtility.LoadPrefabContents(path);
                    try
                    {
                        var editable = selected.GetComponentInChildren<UnityEngine.UI.Image>(true);
                        editable.gameObject.SetActive(active);
                        editable.name = name;
                        Assert.That(PrefabUtility.SaveAsPrefabAsset(selected, path), Is.Not.Null);
                    }
                    finally { PrefabUtility.UnloadPrefabContents(selected); }
                    refresh.Invoke(window, null);
                }
                EditPrefab(!initial, initialName);
                byte[] prefabWithDisabledImage = File.ReadAllBytes(path);
                byte[] sourceBefore = File.ReadAllBytes(source);
                window.SetNodeVisible(kept.Id, false);
                window.SetDocumentVisible(false);
                refresh.Invoke(window, null);
                Assert.That(badge.ClassListContains("export-result-hidden"), Is.True, ui.Q<Label>("prefabSyncStatus").text);
                Assert.That(button.ClassListContains("diff-pending"), Is.False);
                typeof(PsdWorkbenchWindow).GetMethod("OpenPrefabSyncReviewFor", flags)
                    .Invoke(window, new object[] { path, false });
                yield return null;
                var review = (PsdPrefabSyncWindow)typeof(PsdWorkbenchWindow).GetField("_prefabSyncWindow", flags).GetValue(window);
                Assert.That(review.rootVisualElement.Q<Label>("status").text, Is.EqualTo("当前可审核项目无差异"));
                window.ResetVisibility();
                yield return null;
                typeof(PsdPrefabSyncWindow).GetMethod("CheckFreshness", flags).Invoke(review, null);
                Assert.That(review.rootVisualElement.Q<Label>("status").text, Is.EqualTo("当前可审核项目无差异"));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(prefabWithDisabledImage));
                Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBefore));
                review.Close();
                EditPrefab(!initial, "PrefabReviewBadge");
                Assert.That(badge.text, Does.StartWith("有差异 · "));
                Assert.That(button.ClassListContains("diff-pending"), Is.True);
                Assert.That(window.SetNodeNames(new System.Collections.Generic.Dictionary<int, string> { [kept.Id] = "SourceReviewBadge" }), Is.True);
                EditPrefab(initial, "PrefabReviewBadge");
                Assert.That(badge.text, Does.StartWith("冲突 · "), ui.Q<Label>("prefabSyncStatus").text);
                Assert.That(button.ClassListContains("diff-conflict"), Is.True);
                Assert.That(button.ClassListContains("diff-pending"), Is.False);
                EditPrefab(initial, "SourceReviewBadge");
                Assert.That(badge.ClassListContains("export-result-hidden"), Is.True, ui.Q<Label>("prefabSyncStatus").text);
                Assert.That(button.ClassListContains("diff-conflict"), Is.False);
                Assert.That(File.ReadAllBytes(config), Is.EqualTo(baseline), "刷新提示不推进审核基线。");

                window.SetNodeVisible(kept.Id, false);
                var reset = typeof(PsdWorkbenchWindow).GetMethod("ConfirmResetVisibility", flags);
                void Reset(bool confirm) => reset.Invoke(window, new object[] { (System.Func<string, bool>)(_ => confirm) });
                Reset(false);
                Assert.That(window.Session.IsNodeEnabled(kept.Id), Is.False);
                Reset(true);
                Assert.That(window.Session.IsNodeEnabled(kept.Id), Is.True);
                Assert.That(window.Session.CaptureExport().ExcludedLayerIds, Is.Not.Empty);
                Assert.That(File.ReadAllBytes(config), Is.EqualTo(baseline));
                Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                refresh.Invoke(window, null);
                Assert.That(badge.ClassListContains("export-result-hidden"), Is.True);
                Assert.That(ui.Q<Label>("prefabSyncStatus").text, Does.Contain("主 Prefab 缺失"));
            }
            finally
            {
                if (window != null) window.Close();
                rootField.SetValue(globals, oldRoot);
                SessionState.SetString(key, previousAsset);
                if (guid != null)
                {
                    AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdVisibilityRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdNodeNameRepository.GetConfigPath(guid));
                }
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator RebuildingPrimaryReusesVerifiedCanvasButKeepsTheSavedWorkbenchStructure()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_CanvasRebuild_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf, copy = folder + "/CanvasRepair.psd";
            string fixture = AssetDatabase.GUIDToAssetPath("e50fcc91117196040b1e1ed08ca0eaf5");
            string sessionKey = "PsdUiWorkbench:" + Application.dataPath + ":asset";
            string previousAsset = SessionState.GetString(sessionKey, "");
            var settings = PsdImageExportSettings.instance;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var prefabRoot = typeof(PsdImageExportSettings).GetField("_prefabRoot", flags);
            string oldRoot = settings.PrefabRoot, guid = null;
            PsdWorkbenchWindow owner = null;
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                Assert.That(AssetDatabase.CopyAsset(fixture, copy), Is.True);
                guid = AssetDatabase.AssetPathToGUID(copy);
                string sourceBefore = Hash(copy), sourceMeta = Hash(copy + ".meta");
                prefabRoot.SetValue(settings, folder);
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                owner.ShowUtility();
                yield return null;
                owner.OpenAsset(copy);
                yield return WaitUntilIdle(owner, 45);
                var kept = owner.Session.Document.DrawNodes.Single(node => node.Id == 3823);
                owner.SetNodesExportable(owner.Session.Document.DrawNodes.Where(node => node.Id != kept.Id)
                    .Select(node => node.Id).ToArray(), false);
                string stem = owner.Session.GetDocumentRootName();
                string path = folder + "/" + stem + "/" + stem + ".prefab";
                var create = (PsdPrefabExportContext)typeof(PsdWorkbenchWindow).GetMethod("CreateExportContext", flags)
                    .Invoke(owner, new object[] { PsdTmpRenderingMode.OuterOutline, null, null, false });
                owner.SetNodeVisible(kept.Id, false);
                owner.SetDocumentVisible(false);
                create.ExportPrefab(path);
                var created = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                Assert.That(created.transform.Find("Content").gameObject.activeSelf, Is.True);
                Assert.That(created.GetComponentInChildren<UnityEngine.UI.Image>(true).gameObject.activeSelf, Is.True);
                var config = PsdPrefabSyncRepository.Load(guid);
                var previous = config.Versions.Single();
                string retiredGuid = config.PrimaryPrefabGuid;
                Assert.That(previous.ContentFileId, Is.Not.Zero);
                Object.DestroyImmediate(config);
                string structurePath = PsdWorkbenchStructureRepository.GetConfigPath(guid);
                string key;
                using (var repository = new PsdWorkbenchStructureRepository())
                {
                    var before = repository.Load(guid);
                    var adopted = PsdWorkbenchStructurePlanner.Adopt(owner.Session.RawDocument, before,
                        retiredGuid, previous.ContentFileId, "Content", null, null, new[] { kept.Id }, null, 0);
                    repository.Save(guid, before, adopted.State);
                    key = adopted.State.Groups.Single().Key;
                }
                string structureBefore = Hash(structurePath);
                Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                typeof(PsdWorkbenchWindow).GetMethod("ReloadReviewedStructure", flags).Invoke(owner, null);
                yield return WaitUntilIdle(owner, 45);
                Assert.That(owner.rootVisualElement.Q<Button>("exportPrefab").text, Is.EqualTo("重新生成主 Prefab…"));
                Assert.That(owner.Status, Does.Not.Contain("Parameter name: path"));

                void Rebuild(string missing) => typeof(PsdWorkbenchWindow).GetMethod("RebuildPrimary", flags)
                    .Invoke(owner, new object[] { false, missing, path, (System.Func<bool>)(() => true), (System.Func<string, bool>)(_ => true) });
                Rebuild(retiredGuid);
                var first = PsdPrefabSyncRepository.Load(guid);
                string firstGuid = first.PrimaryPrefabGuid;
                try { Assert.That(first.Versions.Single(version => version.PrefabGuid == firstGuid).CanvasAliasGroupKey, Is.EqualTo(key)); }
                finally { Object.DestroyImmediate(first); }
                var generated = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                Assert.That(generated.name, Is.EqualTo(stem));
                Assert.That(generated.transform.Find("Content"), Is.Not.Null);
                Assert.That(generated.transform.Find("Content/Content"), Is.Null);
                Assert.That(generated.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single().transform.parent.name, Is.EqualTo("Content"));
                Assert.That(generated.transform.Find("Content").gameObject.activeSelf, Is.True);
                Assert.That(generated.GetComponentInChildren<UnityEngine.UI.Image>(true).gameObject.activeSelf, Is.True);
                Assert.That(Hash(structurePath), Is.EqualTo(structureBefore));

                // 再次丢失走已登记的别名收据，不需要迁移原 Workbench 分组的 GUID。
                Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                var options = new PsdImageExportOptions
                {
                    PrefabRoot = folder, ImageRoot = folder + "/Images", CommonRoot = folder + "/Images/Common",
                    NodeSettings = new PsdImageExportState(new[]
                    {
                        new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(
                            kept.Id, new PsdImageNodeSettings("ui_icon_emergency"))
                    })
                };
                PsdPrefabExportContext PngContext()
                {
                    var rebuild = PsdPrefabSyncRepository.PrimaryRebuild.Capture(guid, firstGuid);
                    return (PsdPrefabExportContext)typeof(PsdWorkbenchWindow).GetMethod("BuildExportContext", flags)
                        .Invoke(owner, new object[] { PsdTmpRenderingMode.OuterOutline, options, null, false, rebuild });
                }
                var inFlight = PngContext();
                bool changedDuringExport = false;
                try
                {
                    PsdImageExportFaults.Inject = (step, _) =>
                    {
                        if (step != "索引提交前") return;
                        var updated = PsdPrefabSyncRepository.Load(guid);
                        try
                        {
                            updated.OriginalStem = "ExternalEdit";
                            PsdPrefabSyncRepository.Save(updated);
                            changedDuringExport = true;
                        }
                        finally { Object.DestroyImmediate(updated); }
                    };
                    Assert.Throws<System.OperationCanceledException>(() => inFlight.ExportPrefab(path));
                }
                finally { PsdImageExportFaults.Inject = null; }
                Assert.That(changedDuringExport, Is.True);
                Assert.That(File.Exists(path), Is.False);
                Assert.That(File.Exists(PsdImageCommonCatalog.IndexPath(options)), Is.False);
                Assert.That(Directory.Exists(options.ImageRoot) &&
                    Directory.EnumerateFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories).Any(), Is.False);
                PngContext().ExportPrefab(path);
                generated = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                Assert.That(generated.transform.Find("Content/Content"), Is.Null);
                Assert.That(generated.transform.Find("Content").gameObject.activeSelf, Is.True);
                Assert.That(generated.GetComponentInChildren<UnityEngine.UI.Image>(true).gameObject.activeSelf, Is.True);
                Assert.That(AssetDatabase.GetAssetPath(generated.GetComponentInChildren<UnityEngine.UI.Image>(true).sprite),
                    Does.StartWith(options.ImageRoot + "/").And.EndWith(".png"));
                Assert.That(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path), "*Rebuild*"), Is.Empty);
                Assert.That(Hash(structurePath), Is.EqualTo(structureBefore));
                Assert.That(Hash(copy), Is.EqualTo(sourceBefore));
                Assert.That(Hash(copy + ".meta"), Is.EqualTo(sourceMeta));
            }
            finally
            {
                if (owner != null) owner.Close();
                prefabRoot.SetValue(settings, oldRoot);
                SessionState.SetString(sessionKey, previousAsset);
                if (guid != null)
                {
                    AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdVisibilityRepository.GetConfigPath(guid));
                    AssetDatabase.DeleteAsset(PsdWorkbenchStructureRepository.GetConfigPath(guid));
                }
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator ReviewHeaderShowsOnlyAvailableChoicesAndNeverFallsBackFromMissingPrimary()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_ReviewHeader_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf, source = folder + "/Source.txt";
            string primary = folder + "/Primary.prefab", secondary = folder + "/Secondary.prefab";
            const string missingGuid = "22222222222222222222222222222222";
            string sourceGuid = null;
            PsdWorkbenchWindow owner = null;
            PsdPrefabSyncWindow review = null;
            var scene = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                File.WriteAllText(source, "主 Prefab 审核标题测试源");
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
                sourceGuid = AssetDatabase.AssetPathToGUID(source);
                var root = new GameObject("Primary", typeof(RectTransform));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, scene);
                Assert.That(PrefabUtility.SaveAsPrefabAsset(root, primary), Is.Not.Null);
                string primaryGuid = AssetDatabase.AssetPathToGUID(primary);
                PsdPrefabSyncRepository.Register(sourceGuid, primaryGuid, new PsdSyncEntry[0]);
                PsdPrefabSyncRepository.Register(sourceGuid, missingGuid, new PsdSyncEntry[0]);
                var document = new PsdDocumentSnapshot(sourceGuid, 100, 100, new[] { Node(1, name: "NeverPaired") });
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), new PsdExportState());
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                PsdPrefabSyncWindow Open() => PsdPrefabSyncWindow.Open(owner, sourceGuid, () => document, () => plan, null, () => true, null);
                void Click(Button button)
                {
                    Assert.That(button, Is.Not.Null);
                    using var submit = NavigationSubmitEvent.GetPooled();
                    submit.target = button;
                    button.SendEvent(submit);
                }
                review = Open();
                yield return null;
                var ui = review.rootVisualElement;
                var version = ui.Q<DropdownField>("version");
                var advanced = ui.Q<Foldout>("advanced");
                var association = ui.Q<Foldout>("association");
                Assert.That(version.ClassListContains("sync-hidden"), Is.True,
                    "一个可用版本加缺失历史仍是单版本界面。");
                Assert.That(version.choices.Count, Is.EqualTo(1));
                Assert.That(AssetDatabase.GetAssetPath(ui.Q<UnityEditor.UIElements.ObjectField>("primaryPrefab").value), Is.EqualTo(primary));
                Assert.That(advanced.value, Is.False);
                Assert.That(advanced.Contains(ui.Q("psdAsset")) && advanced.Contains(ui.Q("primaryPath")), Is.True,
                    "重复的源身份与主路径只保留在高级信息中。");
                Assert.That(association.ClassListContains("sync-hidden"), Is.True);
                Assert.That(ui.Q("detailsPanel").ClassListContains("sync-hidden"), Is.True);
                Assert.That(ui.Q("structurePanel").ClassListContains("sync-hidden"), Is.True);
                Assert.That(ui.Q("identityWarning").ClassListContains("sync-hidden"), Is.True,
                    "从未配对的源节点不应被误认作历史对象丢失。");
                ui.Q<DropdownField>("filter").index = 4; // 含无差异的壳根节点，不依赖默认差异过滤。
                yield return null;
                Assert.That(ui.Q<TreeView>("sourceTree").viewController.GetItemsCount(), Is.GreaterThan(0));
                Assert.That(ui.Q<TreeView>("prefabTree").viewController.GetItemsCount(), Is.GreaterThan(0));
                advanced.value = true;
                Assert.That(ui.Q<Label>("missingVersion_" + missingGuid).text, Does.Contain("缺失（不可比较）"));
                Assert.That(ui.Q<Button>("reviewVersion_" + missingGuid), Is.Null);
                string configPath = PsdPrefabSyncRepository.GetConfigPath(sourceGuid);
                string configBefore = Hash(configPath), primaryBefore = Hash(primary);
                Click(ui.Q<Button>("openAssociation"));
                Assert.That(association.ClassListContains("sync-hidden"), Is.False);
                Assert.That(association.value, Is.True);
                Assert.That(Hash(configPath), Is.EqualTo(configBefore));
                Assert.That(Hash(primary), Is.EqualTo(primaryBefore));

                Assert.That(PrefabUtility.SaveAsPrefabAsset(root, secondary), Is.Not.Null);
                string secondaryGuid = AssetDatabase.AssetPathToGUID(secondary);
                PsdPrefabSyncRepository.Register(sourceGuid, secondaryGuid, new PsdSyncEntry[0]);
                Click(ui.Q<Button>("refresh"));
                Assert.That(version.ClassListContains("sync-hidden"), Is.False);
                Assert.That(version.choices.Count, Is.EqualTo(2));
                Assert.That(version.choices.Any(choice => choice.Contains(missingGuid)), Is.False);
                version.index = 1;
                Assert.That(AssetDatabase.GetAssetPath(ui.Q<UnityEditor.UIElements.ObjectField>("primaryPrefab").value), Is.EqualTo(secondary));
                Assert.That(association.ClassListContains("sync-hidden"), Is.True);
                version.index = 0;
                Assert.That(AssetDatabase.GetAssetPath(ui.Q<UnityEditor.UIElements.ObjectField>("primaryPrefab").value), Is.EqualTo(primary));
                configBefore = Hash(configPath);
                string secondaryBefore = Hash(secondary), sourceBefore = Hash(source);
                Assert.That(AssetDatabase.DeleteAsset(primary), Is.True);
                Click(ui.Q<Button>("refresh"));
                Assert.That(version.ClassListContains("sync-hidden"), Is.True);
                Assert.That(version.choices.Count, Is.EqualTo(1));
                Assert.That(ui.Q<UnityEditor.UIElements.ObjectField>("primaryPrefab").value, Is.Null,
                    "当前主资产删除后不能静默改看副版本。");
                Assert.That(ui.Q<TreeView>("prefabTree").viewController.GetItemsCount(), Is.Zero);
                Assert.That(ui.Q<Button>("apply").enabledSelf, Is.False);
                Assert.That(association.ClassListContains("sync-hidden"), Is.True, "缺失状态也必须显式进入关联。");
                review.Close();
                review = Open();
                yield return null;
                ui = review.rootVisualElement;
                Assert.That(ui.Q<UnityEditor.UIElements.ObjectField>("primaryPrefab").value, Is.Null,
                    "重新打开窗口仍保留缺失主记录，不能回退。");
                ui.Q<Foldout>("advanced").value = true;
                Click(ui.Q<Button>("reviewVersion_" + secondaryGuid));
                Assert.That(AssetDatabase.GetAssetPath(ui.Q<UnityEditor.UIElements.ObjectField>("primaryPrefab").value), Is.EqualTo(secondary),
                    "副版本只能由明确选择进入。");
                Assert.That(Hash(configPath), Is.EqualTo(configBefore), "切换审核不重写主关联。");
                Assert.That(Hash(secondary), Is.EqualTo(secondaryBefore));
                Assert.That(Hash(source), Is.EqualTo(sourceBefore));
            }
            finally
            {
                if (review != null) review.Close();
                if (owner != null) Object.DestroyImmediate(owner);
                UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene);
                if (sourceGuid != null) AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(sourceGuid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator EquivalentFieldConfirmationWritesOnlyReviewRecord()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_EquivalentReview_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf, source = folder + "/Source.txt", output = folder + "/Existing.prefab";
            string guid = null;
            PsdWorkbenchWindow owner = null;
            PsdPrefabSyncWindow review = null;
            var scene = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                File.WriteAllText(source, "配对测试源");
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
                guid = AssetDatabase.AssetPathToGUID(source);
                var document = new PsdDocumentSnapshot(guid, 100, 100, new[] { Node(1, name: "Matched") });
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), new PsdExportState());
                var shell = new GameObject("Existing", typeof(RectTransform));
                var paired = new GameObject("Matched", typeof(RectTransform));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(shell, scene);
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(paired, scene);
                paired.transform.SetParent(shell.transform, false);
                var prefab = PrefabUtility.SaveAsPrefabAsset(shell, output);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(prefab.transform.GetChild(0).gameObject,
                    out string prefabGuid, out long fileId), Is.True);
                PsdPrefabSyncRepository.Register(guid, prefabGuid, new[]
                {
                    new PsdSyncEntry { LayerId = 1, FileId = fileId, BaselineFields = 0 }
                });
                string config = PsdPrefabSyncRepository.GetConfigPath(guid);
                string before = Hash(config), prefabBefore = Hash(output), metaBefore = Hash(output + ".meta"), sourceBefore = Hash(source);
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                review = PsdPrefabSyncWindow.Open(owner, guid, () => document, () => plan, null, () => true, null);
                yield return null;
                var ui = review.rootVisualElement;
                void Click(Button button)
                {
                    Assert.That(button, Is.Not.Null);
                    using var submit = NavigationSubmitEvent.GetPooled();
                    submit.target = button;
                    button.SendEvent(submit);
                }
                var row = ui.Q<TreeView>("sourceTree").Query<Button>("fieldRowAction").ToList()
                    .Single(button => !button.ClassListContains("sync-hidden"));
                Click(row);
                var details = ui.Q<ScrollView>("details");
                details.Q<Label>("field_1:1").parent.Q<Toggle>("fieldAcknowledgement").value = true;
                details.Q<Toggle>("stageField_1:1").value = true;
                yield return null;
                var save = ui.Q<Button>("apply");
                Assert.That(save.enabledSelf, Is.True);
                Assert.That(save.text, Is.EqualTo("仅保存审核记录"));
                Assert.That(Hash(config), Is.EqualTo(before));
                Click(save);
                yield return null;
                Assert.That(Hash(config), Is.Not.EqualTo(before));
                Assert.That(Hash(output), Is.EqualTo(prefabBefore));
                Assert.That(Hash(output + ".meta"), Is.EqualTo(metaBefore));
                Assert.That(Hash(source), Is.EqualTo(sourceBefore));
                var persisted = PsdPrefabSyncRepository.Load(guid);
                try
                {
                    Assert.That(persisted.Versions.Single().Entries.Single().BaselineFields, Is.EqualTo(1 << (int)PsdSyncField.Name));
                }
                finally { Object.DestroyImmediate(persisted); }
            }
            finally
            {
                if (review != null) review.Close();
                if (owner != null) Object.DestroyImmediate(owner);
                UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene);
                if (guid != null) AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator EditedPngDestinationReviewsUnassociatedPrefabBeforeSavingSettings()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            const string fixture = "Assets/Psd/战斗-主菜单界面（LevelMenuView）.psd";
            string leaf = "Temporary_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            string source = folder + "/Copy.psd";
            string sessionKey = "PsdUiWorkbench:" + Application.dataPath + ":asset";
            string previousAsset = SessionState.GetString(sessionKey, "");
            var priorImageWindows = Resources.FindObjectsOfTypeAll<PsdImageExportWindow>();
            PsdWorkbenchWindow owner = null;
            string guid = null;
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                Assert.That(AssetDatabase.CopyAsset(fixture, source), Is.True);
                guid = AssetDatabase.AssetPathToGUID(source);
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                owner.ShowUtility();
                yield return null;
                owner.OpenAsset(source);
                yield return WaitUntilIdle(owner, 30);

                string rootName = owner.Session.GetDocumentRootName();
                AssetDatabase.CreateFolder(folder, rootName);
                string output = folder + "/" + rootName + "/" + rootName + ".prefab";
                var root = new GameObject(rootName);
                try { Assert.That(PrefabUtility.SaveAsPrefabAsset(root, output), Is.Not.Null); }
                finally { Object.DestroyImmediate(root); }
                string original = Hash(output);
                string settingsPath = PsdImageExportSettings.SettingsPath;
                string savedSettings = File.Exists(settingsPath) ? Hash(settingsPath) : null;

                owner.OpenImageExportSettings();
                yield return null;
                var images = Resources.FindObjectsOfTypeAll<PsdImageExportWindow>().Except(priorImageWindows).Single();
                var options = images.OpenExportSettings();
                Assert.That(options, Is.Not.Null, images.Error);
                options.CreateGUI();
                options.rootVisualElement.Q<TextField>("prefabRoot").value = folder;
                Assert.That(options.Apply(), Is.True, options.Error);
                Assert.That(images.CaptureOptions().UsePng, Is.True);
                Assert.That(images.Submit(), Is.False);
                yield return null;

                var review = (PsdPrefabSyncWindow)typeof(PsdWorkbenchWindow)
                    .GetField("_prefabSyncWindow", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(owner);
                Assert.That(review != null, Is.True, images.Error);
                var candidate = review.rootVisualElement.Q<UnityEditor.UIElements.ObjectField>("candidate").value;
                Assert.That(AssetDatabase.GetAssetPath(candidate), Is.EqualTo(output));
                Assert.That(review.rootVisualElement.Q<Button>("apply").enabledSelf, Is.False);
                Assert.That(Hash(output), Is.EqualTo(original));
                Assert.That(Directory.GetFiles(folder, "*.prefab", SearchOption.AllDirectories), Has.Length.EqualTo(1));
                Assert.That(File.Exists(PsdPrefabSyncRepository.GetConfigPath(guid)), Is.False);
                Assert.That(File.Exists(PsdImageSettingsRepository.GetConfigPath(guid)), Is.False);
                Assert.That(File.Exists(settingsPath) ? Hash(settingsPath) : null, Is.EqualTo(savedSettings));
            }
            finally
            {
                foreach (var window in Resources.FindObjectsOfTypeAll<PsdImageExportWindow>().Except(priorImageWindows))
                    window.Close();
                if (owner != null) owner.Close();
                SessionState.SetString(sessionKey, previousAsset);
                if (!string.IsNullOrEmpty(guid)) AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator ReviewTreesKeepActualParentsAndLinkOnlyPairedNodes()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_Review_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            string source = folder + "/Source.txt", output = folder + "/Fixture.prefab";
            string sourceGuid = null;
            PsdPrefabSyncWindow review = null;
            PsdWorkbenchWindow owner = null;
            var preview = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                File.WriteAllText(source, "供审核快照使用的临时源身份");
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
                sourceGuid = AssetDatabase.AssetPathToGUID(source);
                var root = new GameObject("Fixture", typeof(RectTransform));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, preview);
                Transform Add(Transform target, string name)
                {
                    var item = new GameObject(name, typeof(RectTransform)).transform;
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(item.gameObject, preview);
                    item.SetParent(target, false);
                    return item;
                }
                root.AddComponent<Canvas>().enabled = false;
                root.AddComponent<UnityEngine.UI.CanvasScaler>().referenceResolution = new Vector2(100, 100);
                var content = (RectTransform)Add(root.transform, "Content");
                content.sizeDelta = new Vector2(100, 100);
                var container = Add(content, "ManualGroup");
                Add(container, "Paired");
                var textWrapper = (RectTransform)Add(container, "Title");
                var textLeaf = (RectTransform)Add(textWrapper, "TMTxt_Title");
                var tmp = textLeaf.gameObject.AddComponent<TMPro.TextMeshProUGUI>();
                tmp.alignment = TMPro.TextAlignmentOptions.BaselineLeft;
                tmp.margin = Vector4.zero;
                textLeaf.anchorMin = textLeaf.anchorMax = textLeaf.pivot = new Vector2(0.5f, 0.5f);
                textLeaf.sizeDelta = textWrapper.sizeDelta;
                var legacy = Add(container, "LegacyOnly");
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, output);
                Assert.That(prefab, Is.Not.Null);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(prefab.transform.Find("Content/ManualGroup/Paired").gameObject,
                    out string prefabGuid, out long fileId), Is.True);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(prefab.transform.Find("Content/ManualGroup/Title").gameObject,
                    out _, out long wrapperId), Is.True);
                var document = new PsdDocumentSnapshot(sourceGuid, 100, 100, new[]
                {
                    Node(10, name: "PsdGroup", group: true),
                    Node(11, 10, 1, "Paired"),
                    Node(12, 10, 2, "Unpaired"),
                    Node(13, 10, 3, "NotExported"),
                    new PsdNode(14, 10, "TMTxt_Title", false, true, true, false, "sprite14",
                        new PixelRect(10, 20, 30, 40), 4, PsdLayerKind.Text)
                });
                var exportState = new PsdExportState(new[] { 13 });
                var baselinePlan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), exportState);
                var baseline = PsdPrefabSyncSnapshotReader.Read(document, baselinePlan, output,
                    new[] { new PsdSyncEntry { LayerId = 11, FileId = fileId }, new PsdSyncEntry { LayerId = 14, FileId = wrapperId } });
                var historical = PsdPrefabSyncSnapshotReader.PrefabObjects(baseline);
                PsdPrefabSyncRepository.Register(sourceGuid, prefabGuid, baseline, historical);
                Object.DestroyImmediate(legacy.gameObject);
                Add(container, "LocalOnly");
                PrefabUtility.SaveAsPrefabAsset(root, output);
                var reloaded = PsdPrefabSyncSnapshotReader.Read(document, baselinePlan, output, baseline);
                var wrapper = PsdPrefabSyncSnapshotReader.ReadHierarchy(reloaded).Children.Single().Children.Single().Children
                    .Single(node => node.Name == "Title");
                Assert.That(wrapper.FileId, Is.EqualTo(wrapperId));
                Assert.That(wrapper.IsPlainRect, Is.True);
                Assert.That(wrapper.Children.Single().HasCanonicalTextOffset, Is.True,
                    "夹具必须与旧导出的纯文本包装一致。");
                Assert.That(historical.Any(item => item.FileId == wrapper.Children.Single().FileId &&
                    item.HierarchyPath == wrapper.Children.Single().Path), Is.True);
                string config = PsdPrefabSyncRepository.GetConfigPath(sourceGuid);
                string original = Hash(output), configBefore = Hash(config);
                var names = new PsdNodeNameState(new System.Collections.Generic.Dictionary<int, string> { [11] = "RenamedPaired" });
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), exportState, names);
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                review = PsdPrefabSyncWindow.Open(owner, sourceGuid, () => document, () => plan, null, () => true, null);
                yield return null;
                var left = review.rootVisualElement.Q<TreeView>("sourceTree");
                var right = review.rootVisualElement.Q<TreeView>("prefabTree");
                Assert.That(left, Is.Not.Null, "源侧应使用原生层级树。");
                Assert.That(right, Is.Not.Null, "Prefab 侧应使用原生层级树。");
                review.rootVisualElement.Q<DropdownField>("filter").index = 4;
                left.ExpandAll();
                right.ExpandAll();
                yield return null;

                int Index(TreeView tree, string text) => Enumerable.Range(0, tree.viewController.GetItemsCount())
                    .Single(index => tree.GetRootElementForIndex(index)?.Q<Label>("sync-node-name")?.text == text);
                int Left(string text) => left.GetIdForIndex(Index(left, text));
                int Right(string text) => right.GetIdForIndex(Index(right, text));
                var projection = review.rootVisualElement.Q<DropdownField>("treeProjection");
                Assert.That(projection.value, Is.EqualTo("按导出对齐"));
                Assert.That(Index(left, "Unpaired"), Is.LessThan(Index(left, "RenamedPaired")));
                Assert.That(left.GetRootElementForId(Left("Content")).Q<Label>("sync-node-mark").text, Is.EqualTo("导出容器"));
                Assert.That(right.GetRootElementForId(Right("Content")).Q<Label>("sync-node-mark").text, Is.EqualTo("导出容器"));
                Assert.That(left.Query<Label>("sync-node-name").ToList().Any(label => label.text == "NotExported"), Is.False);
                Assert.That(right.GetRootElementForId(Right("TMTxt_Title")).Q<Label>("sync-node-mark").text, Is.EqualTo("文字包装"));
                Assert.That(right.GetParentIdForIndex(Index(right, "TMTxt_Title")), Is.EqualTo(Right("ManualGroup")));
                projection.index = 1;
                yield return null;
                Assert.That(Index(left, "RenamedPaired"), Is.LessThan(Index(left, "Unpaired")));
                Assert.That(Index(left, "NotExported"), Is.GreaterThan(Index(left, "Unpaired")));
                Assert.That(left.Query<Label>("sync-node-name").ToList().Any(label => label.text == "Content"), Is.False);
                int pairedLeft = Left("RenamedPaired"), pairedRight = Right("Paired");
                int rightParent = Right("ManualGroup"), localOnly = Right("LocalOnly");
                Assert.That(left.GetParentIdForIndex(Index(left, "RenamedPaired")), Is.EqualTo(Left("PsdGroup")));
                Assert.That(right.GetParentIdForIndex(Index(right, "TMTxt_Title")), Is.EqualTo(Right("Title")));
                Assert.That(right.GetParentIdForIndex(Index(right, "Paired")), Is.EqualTo(rightParent));
                Assert.That(right.GetParentIdForIndex(Index(right, "LocalOnly")), Is.EqualTo(rightParent));
                Assert.That(right.GetRootElementForId(localOnly).Q<Label>("sync-node-mark").text, Is.EqualTo("Prefab 新增"));
                int deleted = Right("LegacyOnly");
                Assert.That(right.GetParentIdForIndex(Index(right, "LegacyOnly")), Is.EqualTo(Right("Prefab 历史删除")));
                Assert.That(right.GetRootElementForId(deleted).Q<Label>("sync-node-mark").text, Is.EqualTo("已删除"));
                Assert.That(left.GetRootElementForId(pairedLeft).Q<Label>("sync-node-mark").text, Is.EqualTo("仅源侧"));
                Assert.That(left.GetRootElementForId(Left("Unpaired")).Q<Label>("sync-node-mark").text, Is.EqualTo("未配对"));
                Assert.That(right.Query<Label>("sync-node-name").ToList().Any(label => label.text == "Unpaired"), Is.False);

                right.CollapseItem(rightParent);
                left.ClearSelection();
                left.SetSelectionById(pairedLeft);
                Assert.That(right.IsExpanded(rightParent), Is.True);
                Assert.That(right.selectedIds, Is.EqualTo(new[] { pairedRight }));
                var ui = review.rootVisualElement;
                var detailsPanel = ui.Q<VisualElement>("detailsPanel");
                Assert.That(detailsPanel, Is.Not.Null);
                Assert.That(detailsPanel.ClassListContains("sync-hidden"), Is.True, "点选联动不应打开常驻详情。");
                var renameSummary = left.GetRootElementForId(pairedLeft).Q<Button>("nodeDifference");
                Assert.That(renameSummary.text, Does.Contain("Paired → RenamedPaired"));
                void ClickReview(Button button)
                {
                    using var evt = NavigationSubmitEvent.GetPooled();
                    evt.target = button;
                    button.SendEvent(evt);
                }
                ClickReview(renameSummary);
                Assert.That(detailsPanel.ClassListContains("sync-hidden"), Is.False);
                var reference = ui.Q<Foldout>("fieldReference");
                Assert.That(reference, Is.Not.Null);
                Assert.That(reference.value, Is.False);
                right.SetSelectionById(localOnly);
                Assert.That(left.selectedIds, Is.Empty);
                Assert.That(detailsPanel.ClassListContains("sync-hidden"), Is.True);
                ClickReview(right.GetRootElementForId(localOnly).Q<Button>("nodeDifference"));
                Assert.That(ui.Q<Label>("detailTitle").text, Is.EqualTo("LocalOnly"));
                ClickReview(ui.Q<Button>("closeDetails"));
                Assert.That(detailsPanel.ClassListContains("sync-hidden"), Is.True);
                Assert.That(review.rootVisualElement.Q<Button>("apply").enabledSelf, Is.False);
                Assert.That(Hash(output), Is.EqualTo(original));
                Assert.That(Hash(config), Is.EqualTo(configBefore));

                container.Find("Paired").name = "PrefabEdited";
                PrefabUtility.SaveAsPrefabAsset(root, output);
                string conflictBytes = Hash(output);
                ClickReview(ui.Q<Button>("refresh"));
                yield return null;
                var conflictSummary = left.GetRootElementForId(Left("RenamedPaired")).Q<Button>("nodeDifference");
                Assert.That(conflictSummary.text, Does.Contain("冲突"));
                ClickReview(conflictSummary);
                var choice = ui.Q<Toggle>(name: "stageField_11:" + (int)PsdSyncField.Name);
                Assert.That(choice, Is.Not.Null);
                Assert.That(choice.enabledSelf, Is.False, "打开详情不能代替独立确认。");
                ui.Q<Toggle>("fieldAcknowledgement").value = true;
                Assert.That(choice.enabledSelf, Is.True);
                choice.value = true;
                Assert.That(ui.Q<Button>("apply").enabledSelf, Is.True);
                Assert.That(Hash(output), Is.EqualTo(conflictBytes), "行内详情与草稿仍不得写入。");
                Assert.That(Hash(config), Is.EqualTo(configBefore));
                ClickReview(ui.Q<Button>("clearPrefabPreview"));
                Assert.That(ui.Q<Button>("apply").enabledSelf, Is.False);
            }
            finally
            {
                if (review != null) review.Close();
                if (owner != null) Object.DestroyImmediate(owner);
                UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(preview);
                if (!string.IsNullOrEmpty(sourceGuid)) AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(sourceGuid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator WorkbenchGroupPreviewsInExistingPrefabThenPreservesMemberIdentitiesAndReferences()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_GroupReview_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            string source = folder + "/Source.txt", output = folder + "/Existing.prefab";
            string guid = null;
            PsdPrefabSyncWindow review = null;
            PsdWorkbenchWindow owner = null;
            var scene = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                File.WriteAllText(source, "仅用于审核身份");
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
                guid = AssetDatabase.AssetPathToGUID(source);
                RectTransform Add(Transform parentNode, string name, Vector2 position)
                {
                    var node = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(node.gameObject, scene);
                    node.SetParent(parentNode, false);
                    node.anchorMin = node.anchorMax = node.pivot = Vector2.one * 0.5f;
                    node.anchoredPosition = position;
                    node.sizeDelta = new Vector2(24, 30);
                    return node;
                }
                var root = Add(null, "Existing", Vector2.zero);
                root.sizeDelta = new Vector2(100, 100);
                var content = Add(root, "Content", Vector2.zero);
                content.anchorMin = Vector2.zero;
                content.anchorMax = Vector2.one;
                content.offsetMin = content.offsetMax = Vector2.zero;
                Add(content, "Unrelated", Vector2.zero);
                var first = Add(content, "First", new Vector2(-12, 3));
                first.gameObject.SetActive(false);
                Add(content, "Second", new Vector2(6, -3));
                var after = Add(content, "Control", Vector2.zero);
                var image = first.gameObject.AddComponent<UnityEngine.UI.Image>();
                after.gameObject.AddComponent<UnityEngine.UI.Button>().targetGraphic = image;
                Assert.That(PrefabUtility.SaveAsPrefabAsset(root.gameObject, output), Is.Not.Null);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(output);
                long Id(Object item)
                {
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(item, out _, out long id), Is.True);
                    return id;
                }
                long firstId = Id(prefab.transform.Find("Content/First").gameObject);
                long secondId = Id(prefab.transform.Find("Content/Second").gameObject);
                long imageId = Id(prefab.transform.Find("Content/First").GetComponent<UnityEngine.UI.Image>());
                Vector3[] Corners(Transform node)
                {
                    var corners = new Vector3[4];
                    ((RectTransform)node).GetWorldCorners(corners);
                    return corners;
                }
                var originalCorners = Corners(prefab.transform.Find("Content/First"));
                var document = new PsdDocumentSnapshot(guid, 100, 100, new[]
                {
                    Node(2, 127, name: "Second"), Node(1, 127, name: "First"), Node(127, name: "组 127", group: true)
                });
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState());
                PsdPrefabSyncRepository.Register(guid, AssetDatabase.AssetPathToGUID(output), new[]
                {
                    new PsdSyncEntry { LayerId = 1, FileId = firstId, BaselineFields = 0 },
                    new PsdSyncEntry { LayerId = 2, FileId = secondId, BaselineFields = 0 }
                });
                string configPath = PsdPrefabSyncRepository.GetConfigPath(guid);
                string original = Hash(output), configBefore = Hash(configPath), meta = Hash(output + ".meta");
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                review = PsdPrefabSyncWindow.Open(owner, guid, () => document, () => plan, null, () => true, null);
                yield return null;
                var ui = review.rootVisualElement;
                Button GroupButton() => ui.Q<TreeView>("sourceTree").Query<Button>("fieldRowAction").ToList()
                    .Single(button => !button.ClassListContains("sync-hidden") && button.tooltip.StartsWith("组 127"));
                void Click(Button button)
                {
                    using var evt = NavigationSubmitEvent.GetPooled();
                    evt.target = button;
                    button.SendEvent(evt);
                }
                var priorButton = GroupButton();
                Assert.That(priorButton.text, Is.EqualTo("预览到 Prefab"));
                Click(priorButton);
                yield return null;
                Assert.That(ui.Q<Label>("prefabTreeTitle").text, Does.Contain("未保存"));
                var right = ui.Q<TreeView>("prefabTree");
                int Index(string name) => Enumerable.Range(0, right.viewController.GetItemsCount())
                    .Single(index => right.GetRootElementForIndex(index)?.Q<Label>("sync-node-name")?.text == name);
                int groupId = right.GetIdForIndex(Index("组 127"));
                Assert.That(right.GetParentIdForIndex(Index("组 127")), Is.EqualTo(right.GetIdForIndex(Index("Content"))));
                Assert.That(right.GetParentIdForIndex(Index("First")), Is.EqualTo(groupId));
                Assert.That(Hash(output), Is.EqualTo(original));
                Assert.That(Hash(configPath), Is.EqualTo(configBefore));
                Click(ui.Q<Button>("clearPrefabPreview"));
                yield return null;
                Assert.That(right.Query<Label>("sync-node-name").ToList().Any(label => label.text == "组 127"), Is.False);
                Assert.That(Hash(output), Is.EqualTo(original));
                Click(GroupButton());
                Click(ui.Q<Button>("apply"));
                yield return null;
                prefab = AssetDatabase.LoadAssetAtPath<GameObject>(output);
                var groupTransform = prefab.transform.Find("Content/组 127");
                Assert.That(groupTransform, Is.Not.Null, ui.Q<Label>("message").text);
                Assert.That(groupTransform.GetChild(0).name, Is.EqualTo("First"));
                Assert.That(groupTransform.GetChild(1).name, Is.EqualTo("Second"));
                Assert.That(Id(groupTransform.GetChild(0).gameObject), Is.EqualTo(firstId));
                Assert.That(Id(groupTransform.GetChild(1).gameObject), Is.EqualTo(secondId));
                Assert.That(groupTransform.gameObject.activeSelf, Is.True);
                Assert.That(groupTransform.GetChild(0).gameObject.activeSelf, Is.False);
                Assert.That(groupTransform.GetChild(1).gameObject.activeSelf, Is.True);
                Assert.That(Corners(groupTransform.GetChild(0)), Is.EqualTo(originalCorners));
                Assert.That(Id(prefab.transform.Find("Content/Control").GetComponent<UnityEngine.UI.Button>().targetGraphic), Is.EqualTo(imageId));
                Assert.That(groupTransform.parent.Cast<Transform>().Select(node => node.name), Is.EqualTo(new[] { "Unrelated", "组 127", "Control" }));
                Assert.That(Hash(output + ".meta"), Is.EqualTo(meta));
                var config = PsdPrefabSyncRepository.Load(guid);
                try
                {
                    Assert.That(config.Versions.Single().Entries.Single(row => row.LayerId == 127).FileId, Is.EqualTo(Id(groupTransform.gameObject)));
                }
                finally { Object.DestroyImmediate(config); }
            }
            finally
            {
                if (review != null) review.Close();
                if (owner != null) Object.DestroyImmediate(owner);
                UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene);
                if (!string.IsNullOrEmpty(guid)) AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(guid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator RepairingOldPrefabSavesOnlyExplicitNonConflictingPairs()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_PairRepair_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            string source = folder + "/Source.txt", output = folder + "/Fixture.prefab";
            string sourceGuid = null;
            PsdPrefabSyncWindow review = null;
            PsdWorkbenchWindow owner = null;
            var preview = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                File.WriteAllText(source, "供配对快照使用的临时源身份");
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
                sourceGuid = AssetDatabase.AssetPathToGUID(source);
                Transform Add(Transform target, string name)
                {
                    var item = new GameObject(name, typeof(RectTransform)).transform;
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(item.gameObject, preview);
                    item.SetParent(target, false);
                    return item;
                }
                var root = Add(null, "Fixture");
                var content = Add(root, "Content");
                Add(content, "Kept");
                Add(content, "RepairTarget");
                Add(Add(content, "Left"), "Duplicate");
                Add(Add(content, "Right"), "Duplicate");
                var prefab = PrefabUtility.SaveAsPrefabAsset(root.gameObject, output);
                Assert.That(prefab, Is.Not.Null);
                string prefabGuid = AssetDatabase.AssetPathToGUID(output);
                long Id(string path)
                {
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(
                        prefab.transform.Find(path).gameObject, out _, out long id), Is.True);
                    return id;
                }
                long valid = Id("Content/Kept"), expected = Id("Content/RepairTarget");
                const long lostA = -80001, lostB = -80002;
                var document = new PsdDocumentSnapshot(sourceGuid, 100, 100, new[]
                {
                    Node(11, order: 0, name: "Kept"), Node(12, order: 1, name: "RepairTarget"),
                    Node(13, order: 2, name: "Duplicate"), Node(14, order: 3, name: "NeverPaired")
                });
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), new PsdExportState());
                var baseline = PsdPrefabSyncSnapshotReader.Read(document, plan, output,
                    new[] { new PsdSyncEntry { LayerId = 11, FileId = valid } }).Single(item => item.LayerId == 11);
                PsdPrefabSyncRepository.Register(sourceGuid, "11111111111111111111111111111111", new[] { baseline });
                PsdPrefabSyncRepository.Register(sourceGuid, prefabGuid,
                    new[] { baseline, new PsdSyncEntry { LayerId = 12, FileId = lostA, BaselineFields = 1, PsdPreferredFields = 1 },
                        new PsdSyncEntry { LayerId = 13, FileId = lostB, BaselineFields = 2 } },
                    new[] { new PsdSyncPrefabObject { FileId = lostA, HierarchyPath = "Fixture/Content/RepairTarget" },
                        new PsdSyncPrefabObject { FileId = lostB, HierarchyPath = "Fixture/Content/Old/Duplicate" } });
                string config = PsdPrefabSyncRepository.GetConfigPath(sourceGuid);
                string prefabBefore = Hash(output), metaBefore = Hash(output + ".meta"), configBefore = Hash(config);
                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                review = PsdPrefabSyncWindow.Open(owner, sourceGuid, () => document, () => plan, null, () => true, null);
                yield return null;
                var ui = review.rootVisualElement;
                Assert.That(ui.Q<DropdownField>("version").ClassListContains("sync-hidden"), Is.True,
                    "缺失主记录不进入可比较版本下拉，不能自动回退到唯一可用版本。");
                Assert.That(ui.Q<UnityEditor.UIElements.ObjectField>("primaryPrefab").value, Is.Null);
                Assert.That(ui.Q<Button>("apply").enabledSelf, Is.False);
                void Click(Button button)
                {
                    Assert.That(button, Is.Not.Null);
                    using var submit = NavigationSubmitEvent.GetPooled();
                    submit.target = button;
                    button.SendEvent(submit);
                }
                ui.Q<Foldout>("advanced").value = true;
                Click(ui.Q<Button>("reviewVersion_" + prefabGuid));
                Assert.That(ui.Q("identityWarning").ClassListContains("sync-hidden"), Is.False,
                    "部分原配对失效也应有明确修复入口。");
                Assert.That(ui.Q<ScrollView>("identityHistory").contentContainer.childCount, Is.EqualTo(2));
                Assert.That(ui.Q<Foldout>("association").ClassListContains("sync-hidden"), Is.True);
                Assert.That(ui.Q("detailsPanel").ClassListContains("sync-hidden"), Is.True);
                Assert.That(ui.Q<Foldout>("structurePanel").ClassListContains("sync-hidden"), Is.True);
                System.Reflection.MethodInfo Method(string name) => typeof(PsdPrefabSyncWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
                Method("OpenPairRepair").Invoke(review, null);
                Assert.That(ui.Q<Foldout>("association").ClassListContains("sync-hidden"), Is.False);
                Assert.That(ui.Q<Foldout>("association").value, Is.True);
                yield return null;
                var mapping = ui.Q<ScrollView>("mapping").contentContainer;
                VisualElement Pair(int id) => mapping.Children().SingleOrDefault(element => element.name == "pair_" + id);
                Assert.That(Pair(14), Is.Null, "修复只处理历史持久配对，不夹带从未配对的源节点。");
                var validRow = Pair(11);
                var repair = Pair(12);
                var ambiguous = Pair(13);
                Assert.That(validRow, Is.Null, "有效记录不进入修复草稿。");
                string MappingRows() => ui.Q<Label>("message").text + "\n行：" + string.Join(", ", mapping.Children().Select(element => element.name));
                Assert.That(repair, Is.Not.Null, MappingRows());
                Assert.That(ambiguous, Is.Not.Null, MappingRows());
                Assert.That(repair.Query<Label>().ToList().Any(label => label.text == "原记录：Fixture/Content/RepairTarget"), Is.True);
                var target = repair.Q<PopupField<PsdPrefabSyncSnapshotReader.HierarchyNode>>("pairTarget");
                var other = ambiguous.Q<PopupField<PsdPrefabSyncSnapshotReader.HierarchyNode>>("pairTarget");
                var accept = repair.Q<Toggle>("approvePair");
                var register = ui.Q<Button>("register");
                Assert.That(target.value?.FileId, Is.EqualTo(expected));
                Assert.That(other.value, Is.Null, "不能在不同父级的同名节点中猜测。");
                Assert.That(accept.value, Is.False);
                Assert.That(register.enabledSelf, Is.False);
                Assert.That(ui.Q<Toggle>("makePrimary").enabledSelf, Is.False);

                var drafts = (IList)typeof(PsdPrefabSyncWindow).GetField("_suggestions", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(review);
                object duplicateDraft = drafts.Cast<object>().Single(row => (int)row.GetType().GetField("LayerId").GetValue(row) == 13);
                Method("RevealPair").Invoke(review, new[] { duplicateDraft, (object)true });
                var left = ui.Q<TreeView>("sourceTree");
                var right = ui.Q<TreeView>("prefabTree");
                right.ExpandAll();
                yield return null;
                Assert.That(left.selectedIds.Count(), Is.EqualTo(1));
                int row = Enumerable.Range(0, right.viewController.GetItemsCount()).Single(index =>
                    right.GetRootElementForIndex(index)?.Q<Label>("sync-node-name")?.text == "RepairTarget");
                right.SetSelectionById(right.GetIdForIndex(row));
                Assert.That(ambiguous.parent, Is.Null, "右树选择后刷新草稿。");
                ambiguous = Pair(13);
                Assert.That(ambiguous.Q<PopupField<PsdPrefabSyncSnapshotReader.HierarchyNode>>("pairTarget").value?.FileId, Is.EqualTo(expected));
                accept = Pair(12).Q<Toggle>("approvePair");
                var otherAccept = ambiguous.Q<Toggle>("approvePair");
                Assert.That(otherAccept.value, Is.False, "点选不是确认。");
                accept.value = otherAccept.value = true;
                Assert.That(register.enabledSelf, Is.False, "同一对象不能在一个批次配给两层。");
                otherAccept.value = false;
                Assert.That(register.enabledSelf, Is.True, ui.Q<Label>("message").text);

                bool prompted = false;
                void Save(System.Func<string, bool> confirm) => Method("RegisterMapping").Invoke(review, new object[] { confirm });
                Save(message => { prompted = message.Contains("保存 1 项"); return false; });
                Assert.That(prompted, Is.True);
                Assert.That(Hash(config), Is.EqualTo(configBefore), "取消确认不写配置。");
                Save(_ => true);
                var loaded = PsdPrefabSyncRepository.Load(sourceGuid);
                try
                {
                    var version = loaded.Versions.Single(item => item.PrefabGuid == prefabGuid);
                    Assert.That(loaded.PrimaryPrefabGuid, Is.EqualTo("11111111111111111111111111111111"));
                    Assert.That(version.Entries.Single(item => item.LayerId == 11).BaselineFields, Is.EqualTo(baseline.BaselineFields));
                    var changed = version.Entries.Single(item => item.LayerId == 12);
                    Assert.That(changed.FileId, Is.EqualTo(expected), ui.Q<Label>("message").text);
                    Assert.That(changed.BaselineFields, Is.Zero);
                    Assert.That(changed.PsdPreferredFields, Is.Zero);
                    Assert.That(version.Entries.Single(item => item.LayerId == 13).FileId, Is.EqualTo(lostB));
                    Assert.That(version.Entries.Single(item => item.LayerId == 13).BaselineFields, Is.EqualTo(2));
                    Assert.That(version.ObjectsAtExport.Select(item => item.FileId), Is.EqualTo(new[] { lostA, lostB }));
                    Assert.That(Hash(output), Is.EqualTo(prefabBefore));
                    Assert.That(Hash(output + ".meta"), Is.EqualTo(metaBefore));
                }
                finally { Object.DestroyImmediate(loaded); }

                Method("OpenAssociation").Invoke(review, new object[] { output });
                Method("SuggestMapping").Invoke(review, null);
                var makePrimary = ui.Q<Toggle>("makePrimary");
                Assert.That(makePrimary.enabledSelf, Is.True);
                Assert.That(makePrimary.value, Is.False, "打开已有记录不等于同意替换主关联。");
                makePrimary.value = true;
                Assert.That(register.enabledSelf, Is.True, ui.Q<Label>("message").text);
                Save(message => message.Contains("明确设为主 Prefab"));
                loaded = PsdPrefabSyncRepository.Load(sourceGuid);
                try
                {
                    Assert.That(loaded.PrimaryPrefabGuid, Is.EqualTo(prefabGuid));
                    Assert.That(loaded.Versions.Count, Is.EqualTo(2), "保留原缺失主记录作为历史。");
                    Assert.That(loaded.Versions.Single(item => item.PrefabGuid == prefabGuid).Entries
                        .Single(item => item.LayerId == 11).BaselineFields, Is.EqualTo(baseline.BaselineFields));
                    Assert.That(Hash(output), Is.EqualTo(prefabBefore));
                }
                finally { Object.DestroyImmediate(loaded); }
            }
            finally
            {
                if (review != null) review.Close();
                if (owner != null) Object.DestroyImmediate(owner);
                UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(preview);
                if (!string.IsNullOrEmpty(sourceGuid)) AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(sourceGuid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator ButtonGroupRemapPreviewsInSourceTreeAndOnlyConfirmsTheMapping()
        {
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "Temporary_ButtonRemap_" + System.Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            string source = folder + "/Source.txt", output = folder + "/Fixture.prefab";
            string sourceGuid = null;
            PsdWorkbenchWindow owner = null;
            PsdPrefabSyncWindow review = null;
            var scene = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            try
            {
                AssetDatabase.CreateFolder(parent, leaf);
                File.WriteAllText(source, "供按钮改配使用的临时源身份");
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
                sourceGuid = AssetDatabase.AssetPathToGUID(source);
                var document = new PsdDocumentSnapshot(sourceGuid, 100, 100, new[]
                {
                    Node(21, name: "DesignButton", group: true),
                    Node(23, 21, 1, "Title"),
                    Node(22, 21, 2, "Background")
                });
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), new PsdExportState());
                RectTransform Add(Transform container, string name, Vector2 size)
                {
                    var item = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(item.gameObject, scene);
                    item.SetParent(container, false);
                    item.sizeDelta = size;
                    return item;
                }
                var root = Add(null, "Fixture", new Vector2(100, 100));
                var content = Add(root, "Content", new Vector2(100, 100));
                var button = Add(content, "RuntimeButton", new Vector2(30, 40));
                button.anchoredPosition = new Vector2(-25, 10);
                var background = Add(button, "Background", new Vector2(30, 40)).gameObject.AddComponent<UnityEngine.UI.Image>();
                Add(button, "Title", new Vector2(30, 40)).gameObject.AddComponent<TMPro.TextMeshProUGUI>();
                button.gameObject.AddComponent<UnityEngine.UI.Button>().targetGraphic = background;
                var asset = PrefabUtility.SaveAsPrefabAsset(root.gameObject, output);
                Assert.That(asset, Is.Not.Null);
                long Id(string path)
                {
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset.transform.Find(path).gameObject, out _, out long id), Is.True);
                    return id;
                }
                long buttonFile = Id("Content/RuntimeButton");
                long backgroundFile = Id("Content/RuntimeButton/Background");
                long titleFile = Id("Content/RuntimeButton/Title");
                long contentId = Id("Content");
                string prefabGuid = AssetDatabase.AssetPathToGUID(output);
                var pairs = new[] { new PsdSyncEntry { LayerId = 22, FileId = backgroundFile }, new PsdSyncEntry { LayerId = 23, FileId = titleFile } };
                var observations = PsdPrefabSyncSnapshotReader.Read(document, plan, output, pairs, contentFileId: contentId);
                PsdPrefabSyncRepository.Register(sourceGuid, prefabGuid, observations.Where(row => row.FileId != 0).ToArray());
                var config = PsdPrefabSyncRepository.Load(sourceGuid);
                try { config.Versions.Single().ContentFileId = contentId; PsdPrefabSyncRepository.Save(config); }
                finally { Object.DestroyImmediate(config); }
                string configPath = PsdPrefabSyncRepository.GetConfigPath(sourceGuid);
                var protectedPaths = new[] { source, source + ".meta", output, output + ".meta", configPath + ".meta" };
                var hashes = protectedPaths.ToDictionary(path => path, Hash);
                string initialConfig = Hash(configPath);

                owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                review = PsdPrefabSyncWindow.Open(owner, sourceGuid, () => document, () => plan, null, () => true, null);
                yield return null;
                var ui = review.rootVisualElement;
                Button RowAction(string title) => ui.Q<TreeView>("prefabTree").Query<Button>("structureRowAction").ToList()
                    .SingleOrDefault(action => !action.ClassListContains("sync-hidden") && action.text == title &&
                        action.tooltip.Contains("/RuntimeButton") && action.tooltip.Contains("按钮结构变更"));
                void Click(Button control)
                {
                    Assert.That(control, Is.Not.Null, ui.Q<Label>("message").text);
                    using var navigation = NavigationSubmitEvent.GetPooled();
                    navigation.target = control;
                    control.SendEvent(navigation);
                }
                var confirm = ui.Q<Button>("applyStructure");
                Assert.That(confirm.enabledSelf, Is.False);
                Click(RowAction("预览到 Workbench"));
                yield return null;
                Assert.That(confirm.enabledSelf, Is.True, ui.Q<Label>("message").text);
                Assert.That(confirm.text, Is.EqualTo("保存对应关系"));
                var left = ui.Q<TreeView>("sourceTree");
                Assert.That(left.Query<Button>("nodeDifference").ToList().Any(item =>
                    item.text?.Contains("对应 RuntimeButton") == true && !item.ClassListContains("sync-hidden")), Is.True);
                Assert.That(left.Query<Button>("nodeDifference").ToList().Count(item =>
                    item.text?.Contains("保留配对") == true && !item.ClassListContains("sync-hidden")), Is.EqualTo(2));
                Assert.That(Hash(configPath), Is.EqualTo(initialConfig), "预览不能写配置。");
                Click(ui.Q<Button>("clearStructureQueue"));
                yield return null;
                Assert.That(confirm.enabledSelf, Is.False);
                Assert.That(Hash(configPath), Is.EqualTo(initialConfig), "取消不能写配置。");
                Click(RowAction("预览到 Workbench"));
                yield return null;
                Click(confirm);
                yield return null;
                Assert.That(RowAction("预览到 Workbench"), Is.Null, ui.Q<Label>("message").text);
                var saved = PsdPrefabSyncRepository.Load(sourceGuid);
                try
                {
                    var entries = saved.Versions.Single().Entries.ToDictionary(row => row.LayerId, row => row.FileId);
                    Assert.That(entries[21], Is.EqualTo(buttonFile));
                    Assert.That(entries[22], Is.EqualTo(backgroundFile));
                    Assert.That(entries[23], Is.EqualTo(titleFile));
                    Assert.That(hashes, Is.EquivalentTo(protectedPaths.ToDictionary(path => path, Hash)));
                }
                finally { Object.DestroyImmediate(saved); }
            }
            finally
            {
                if (review != null) review.Close();
                if (owner != null) Object.DestroyImmediate(owner);
                UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene);
                if (sourceGuid != null) AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.GetConfigPath(sourceGuid));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        private static string Hash(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return System.Convert.ToBase64String(sha.ComputeHash(stream));
        }

        private static IEnumerator WaitUntilIdle(PsdWorkbenchWindow window, double timeout = 10)
        {
            double deadline = EditorApplication.timeSinceStartup + timeout;
            while (window.IsBusy && EditorApplication.timeSinceStartup < deadline)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                window.Repaint();
                yield return null;
            }
            Assert.That(window.IsBusy, Is.False, $"工作台在 {timeout} 秒内未完成导入刷新。");
        }

        [UnityTest]
        public IEnumerator TreeCanvasAndVirtualizedTogglesPreserveSelectionAndReuseImages()
        {
            const string path = "Assets/Psd/战斗-主菜单界面.psd";
            if (!(AssetImporter.GetAtPath(path) is PSDImporter)) Assert.Ignore("缺少验收资源。");
            var window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            window.ShowUtility();
            yield return null;
            // 用内存会话验证控件，避免给用户的 PSD 创建配置。
            try
            {
                window.OpenAsset(path);
                var preview = window.rootVisualElement.Q<PsdPreview>();
                var tree = window.rootVisualElement.Q<PsdLayerTree>("layers");
                Assert.That(window.rootVisualElement.Q("inspectorHost"), Is.Null);
                Assert.That(window.rootVisualElement.Q("importer"), Is.Null);
                var snapshot = window.Session.Document;
                int id = snapshot.Nodes.First(n => n.Name == "Energy Level").Id;
                preview.Fit();
                yield return null;
                var bounds = snapshot.Find(id).Bounds;
                var point = preview.Children().First().LocalToWorld(new Vector2(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2));
                using (var click = PointerDownEvent.GetPooled(new Event { type = EventType.MouseDown, button = 0, mousePosition = point }))
                    preview.SendEvent(click);
                Assert.That(window.SelectedLayerId, Is.EqualTo(id), "画布点选应更新会话。");
                int other = snapshot.DrawNodes.First(n => n.Id != id).Id;
                tree.SetSelectionById(new[] { other });
                Assert.That(window.SelectedLayerId, Is.EqualTo(other));
                var session = new PsdSession();
                session.Refresh(snapshot);
                session.Select(id);
                // 使用新的独立树隔离配置写入。
                var testTree = new PsdLayerTree();
                tree.parent.Insert(0, testTree);
                tree.style.display = DisplayStyle.None;
                testTree.style.width = 320;
                testTree.SetDocument(session, "测试文档");
                testTree.VisibilityChanged += (nodeId, visible) =>
                {
                    if (nodeId.HasValue) session.SetNodeVisible(nodeId.Value, visible);
                    else session.SetDocumentVisible(visible);
                    testTree.RefreshItems();
                    preview.UpdateVisibility(session);
                };
                testTree.ExpandAll();
                testTree.SetSelectionById(new[] { other });
                testTree.ScrollToItemById(id);
                yield return null;
                Assert.That(testTree.columns.Count, Is.EqualTo(1), "显示开关应位于唯一的 Layers 列内。");
                var images = preview.Query<Image>(className: "layer-image").ToList().ToArray();
                var toggle = testTree.Query<Toggle>().ToList().First(t => t.userData is int layerId && layerId == id);
                Assert.That(toggle.parent.ClassListContains("layer-name-cell"), Is.True);
                Assert.That(toggle.parent.Children().First(), Is.SameAs(toggle));
                int parentId = snapshot.Find(id).ParentId.Value;
                var parentToggle = testTree.Query<Toggle>().ToList().First(t => t.userData is int layerId && layerId == parentId);
                Assert.That(toggle.worldBound.x, Is.GreaterThan(parentToggle.worldBound.x), "子层勾选应随层级向右缩进。");
                int siblingId = snapshot.Nodes.First(n => n.ParentId == parentId && n.Id != id).Id;
                var siblingToggle = testTree.Query<Toggle>().ToList().First(t => t.userData is int layerId && layerId == siblingId);
                Assert.That(toggle.worldBound.x, Is.EqualTo(siblingToggle.worldBound.x).Within(0.1f), "同级勾选应对齐。");
                testTree.style.width = 240;
                testTree.style.flexGrow = 0;
                testTree.style.flexBasis = 240;
                var nameLabel = toggle.parent.Q<Label>("name");
                nameLabel.text = new string('W', 160);
                yield return null;
                Assert.That(testTree.resolvedStyle.width, Is.EqualTo(240));
                Assert.That(nameLabel.worldBound.xMax, Is.LessThanOrEqualTo(toggle.parent.worldBound.xMax + 0.1f), "长名称应限制在单元格内。");
                Assert.That(nameLabel.resolvedStyle.textOverflow, Is.EqualTo(TextOverflow.Ellipsis));
                Assert.That(toggle.resolvedStyle.width, Is.EqualTo(18));
                nameLabel.text = snapshot.Find(id).Name;
                ClickToggle(toggle);
                Assert.That(session.IsNodeEnabled(id), Is.False);
                Assert.That(testTree.selectedItem, Is.EqualTo(snapshot.Find(other)), "点击另一行的勾选不能改变行选择。");
                Assert.That(session.SelectedId, Is.EqualTo(id));
                Assert.That(preview.Query<VisualElement>(className: "selection-outline").First().style.display.value, Is.EqualTo(DisplayStyle.None));
                foreach (var node in snapshot.Nodes)
                {
                    testTree.ScrollToItemById(node.Id);
                    yield return null;
                }
                testTree.ScrollToItemById(id);
                yield return null;
                toggle = testTree.Query<Toggle>().ToList().First(t => t.userData is int layerId && layerId == id);
                Assert.That(toggle.value, Is.False, "虚拟化复用不能覆盖独立状态。");
                toggle.value = true;
                Assert.That(session.IsNodeEnabled(id), Is.True);
                Assert.That(session.VisibleDrawNodes.Count, Is.EqualTo(snapshot.DrawNodes.Count));
                Assert.That(preview.Query<Image>(className: "layer-image").ToList(), Is.EqualTo(images), "显隐应复用 Image。");
                Assert.That(preview.Query<VisualElement>(className: "selection-outline").First().style.display.value, Is.EqualTo(DisplayStyle.Flex));
                testTree.ScrollToItemById(parentId);
                yield return null;
                parentToggle = testTree.Query<Toggle>().ToList().First(t => t.userData is int layerId && layerId == parentId);
                Assert.That(testTree.IsExpanded(parentId), Is.True);
                ClickToggle(parentToggle);
                Assert.That(testTree.IsExpanded(parentId), Is.True, "勾选组不能触发展开或折叠。");
                Assert.That(session.IsNodeEnabled(id), Is.True, "隐藏组保留子层自身勾选。");
                Assert.That(session.IsEffectivelyVisible(id), Is.False);
                toggle = testTree.Query<Toggle>().ToList().First(t => t.userData is int layerId && layerId == id);
                Assert.That(toggle.enabledInHierarchy, Is.True);
                yield return null;
                Assert.That(toggle.resolvedStyle.opacity, Is.EqualTo(1), "父级隐藏不应将子层勾选置灰。");
                Assert.That(toggle.parent.Q<Label>("name").resolvedStyle.opacity, Is.EqualTo(0.5f));
                ClickToggle(toggle);
                Assert.That(session.IsNodeEnabled(id), Is.False, "父级隐藏期间仍可修改子级。");
                ClickToggle(parentToggle);
                Assert.That(session.IsNodeEnabled(parentId), Is.True);
                Assert.That(session.IsEffectivelyVisible(id), Is.False, "恢复父级不能覆盖子级的新组合。");
                Assert.That(testTree.selectedItem, Is.EqualTo(snapshot.Find(other)));
            }
            finally
            {
                window.Close();
            }
            yield return null;
            Assert.That(window == null, Is.True);
        }

        public sealed class LayerIndentHostWindow : EditorWindow { }

        [UnityTest]
        public IEnumerator LayersIndentAndRevealAdoptedContentWithReservedLayerId()
        {
            var session = new PsdSession();
            session.Refresh(Document(Node(-1, name: "Content", group: true), Node(127, -1, name: "组 127", group: true),
                Node(1, 127, name: "Emergency"), Node(2, -1, name: "HangingBoardDecor"),
                Node(int.MaxValue, name: "其他图层")));
            var window = ScriptableObject.CreateInstance<LayerIndentHostWindow>();
            try
            {
                window.position = new Rect(120, 90, 400, 330);
                var tree = new PsdLayerTree();
                tree.style.flexGrow = 1;
                window.rootVisualElement.Add(tree);
                window.ShowUtility();
                tree.SetDocument(session, "LevelBackpackView");
                tree.ExpandAll();

                Toggle RowToggle(int id) => tree.Query<Toggle>("visibility").ToList().SingleOrDefault(toggle => Equals(toggle.userData, id));
                int[] rowIds = { tree.DocumentRootId, -1, 127, 1, 2, int.MaxValue };
                double deadline = EditorApplication.timeSinceStartup + 5;
                do { yield return null; }
                while (EditorApplication.timeSinceStartup < deadline &&
                    rowIds.Any(id => RowToggle(id) == null || !(RowToggle(id).worldBound.width > 0)));
                Assert.That(rowIds.All(id => RowToggle(id) != null && RowToggle(id).worldBound.width > 0), Is.True);

                float X(int id) => RowToggle(id).worldBound.x;
                Assert.That(X(-1), Is.GreaterThan(X(tree.DocumentRootId)), "Content 应缩进到文档根下。");
                Assert.That(X(127), Is.GreaterThan(X(-1)), "Content 的直属分组不应贴到最左侧。");
                Assert.That(X(2), Is.EqualTo(X(127)).Within(0.1f), "Content 的直属图层与直属分组应对齐。");
                Assert.That(X(1), Is.GreaterThan(X(127)), "组 127 的成员应再缩进一级。");
                Assert.That(X(int.MaxValue), Is.EqualTo(X(-1)).Within(0.1f), "Content 外的图层不应跟着缩进。");

                tree.CollapseAll();
                Assert.That(tree.RevealNodes(new[] { -1, 1, int.MaxValue }, 1), Is.True);
                Assert.That(tree.selectedItems.OfType<PsdNode>().Select(node => node.Id), Is.EqualTo(new[] { -1, int.MaxValue, 1 }));
                Assert.That(tree.LocatedNodeIds, Is.EqualTo(new[] { -1, 1, int.MaxValue }));
                Assert.That(tree.RevealNodes(new[] { -1 }), Is.True);
                int[] renamed = null;
                tree.RenameRequested += ids => renamed = ids.ToArray();
                using var rename = KeyDownEvent.GetPooled('\0', KeyCode.F2, EventModifiers.None);
                rename.target = tree;
                tree.SendEvent(rename);
                Assert.That(renamed, Is.EqualTo(new[] { -1 }), "键盘操作应收到原始图层 ID。");

                tree.SetDocument(session, "LevelBackpackView", -1);
                tree.ExpandAll();
                yield return null;
                Assert.That(RowToggle(-1), Is.Null, "已核实的工作台容器和虚拟根只显示一行。");
                var rootToggle = RowToggle(tree.DocumentRootId);
                Assert.That(rootToggle, Is.Not.Null);
                Assert.That(rootToggle.parent.Q<Label>("name").text, Is.EqualTo("Content"));
                Assert.That(X(127), Is.EqualTo(X(int.MaxValue)).Within(0.1f));
                Assert.That(session.Document.Find(127).ParentId, Is.EqualTo(-1), "显示投影不能写底层父级。");
                tree.SetSelectionById(new[] { tree.DocumentRootId });
                renamed = null;
                using var rootRename = KeyDownEvent.GetPooled('\0', KeyCode.F2, EventModifiers.None);
                rootRename.target = tree;
                tree.SendEvent(rootRename);
                Assert.That(renamed, Is.Null);
            }
            finally { window.Close(); }
        }

        private static void ClickToggle(Toggle toggle)
        {
            var point = toggle.worldBound.center;
            using (var down = PointerDownEvent.GetPooled(new Event { type = EventType.MouseDown, button = 0, mousePosition = point })) toggle.SendEvent(down);
            using (var up = PointerUpEvent.GetPooled(new Event { type = EventType.MouseUp, button = 0, mousePosition = point })) toggle.SendEvent(up);
        }
    }
}
