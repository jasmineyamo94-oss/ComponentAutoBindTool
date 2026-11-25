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
                typeof(PsdWorkbenchWindow).GetMethod("OpenPrefabSyncReview", flags).Invoke(owner, null);
                yield return null;
                var reviewer = (EditorWindow)windowField.GetValue(owner);
                Assert.That(reviewer != null, Is.True);
                Assert.That(reviewer.rootVisualElement.Q<Button>("apply").enabledSelf, Is.False);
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
                Assert.That(Hash(output), Is.EqualTo(beforeField), "暂存源值不能先写 Prefab");
                Assert.That(reviewer.rootVisualElement.Q<TreeView>("prefabTree").Query<Label>("sync-node-name").ToList()
                    .Any(label => label.text == name.Proposed), Is.True, "字段应立即投影到右树。");

                var reviewUi = reviewer.rootVisualElement;
                var rightTree = reviewUi.Q<TreeView>("prefabTree");
                Button ContentAction(string label) => rightTree.Query<Button>("structureRowAction").ToList()
                    .SingleOrDefault(button => !button.ClassListContains("sync-hidden") && button.text == label &&
                        button.tooltip.Contains("/StructureProbe"));
                var receive = ContentAction("应用到 Workbench");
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
                Assert.That(applyStructure.text, Does.Contain("（1）"));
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
                Assert.That(ContentAction("应用到 Workbench"), Is.Not.Null, "取消后应恢复原差异");
                Assert.That(reviewUi.Q<Button>("apply").enabledSelf, Is.True, "移除结构不应清除字段草稿。");
                ClickReviewRow(ContentAction("应用到 Workbench"));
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
                Assert.That(priorButton.text, Is.EqualTo("应用到现有 Prefab"));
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
                    Node(13, order: 2, name: "Duplicate")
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
                ui.Q<DropdownField>("version").index = 1;
                System.Reflection.MethodInfo Method(string name) => typeof(PsdPrefabSyncWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
                Method("ReadCandidate").Invoke(review, new object[] { output });
                var validRow = ui.Q("pair_11");
                var repair = ui.Q("pair_12");
                var ambiguous = ui.Q("pair_13");
                Assert.That(validRow, Is.Null, "有效记录不进入修复草稿。");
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
                ambiguous = ui.Q("pair_13");
                Assert.That(ambiguous.Q<PopupField<PsdPrefabSyncSnapshotReader.HierarchyNode>>("pairTarget").value?.FileId, Is.EqualTo(expected));
                accept = ui.Q("pair_12").Q<Toggle>("approvePair");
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
                Click(RowAction("应用到 Workbench"));
                yield return null;
                Assert.That(confirm.enabledSelf, Is.True, ui.Q<Label>("message").text);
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
                Click(RowAction("应用到 Workbench"));
                yield return null;
                Click(confirm);
                yield return null;
                Assert.That(RowAction("应用到 Workbench"), Is.Null, ui.Q<Label>("message").text);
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
