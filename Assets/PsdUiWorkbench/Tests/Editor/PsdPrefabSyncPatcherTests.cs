using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabSyncPatcherTests
    {
        private string _folder, _path, _psdGuid;
        private IReadOnlyList<PsdSyncEntry> _mapping, _baseline;
        private bool _configFolderExisted, _structureConfigFolderExisted;

        [SetUp]
        public void SetUp()
        {
            _psdGuid = Guid.NewGuid().ToString("N");
            _configFolderExisted = AssetDatabase.IsValidFolder(PsdPrefabSyncRepository.ConfigFolder);
            _structureConfigFolderExisted = AssetDatabase.IsValidFolder(PsdWorkbenchStructureRepository.ConfigFolder);
            _folder = "Assets/PsdUiWorkbench/Tests/PrefabSync_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_folder));
            _path = _folder + "/Isolated.prefab";
            var document = Document();
            var plan = Plan(document);
            var root = Rect("Root", null);
            try
            {
                var content = Rect("Content", root);
                var paths = new Dictionary<int, int[]>();
                foreach (var node in plan.Nodes)
                {
                    var target = Rect(node.Name, content);
                    target.sizeDelta = new Vector2(node.Bounds.Width, node.Bounds.Height);
                    target.anchoredPosition = new Vector2(node.LocalX, node.LocalY);
                    target.gameObject.SetActive(node.ActiveSelf);
                    paths.Add(node.Id, new[] { 0, node.SiblingIndex });
                }
                // 实际组件间引用也必须穿过保存保持，不只检查同步字段。
                var image = content.GetChild(0).gameObject.AddComponent<UnityEngine.UI.Image>();
                image.color = new Color(0.12f, 0.34f, 0.56f, 0.78f);
                var button = content.GetChild(1).gameObject.AddComponent<UnityEngine.UI.Button>();
                button.targetGraphic = image;
                PrefabUtility.SaveAsPrefabAsset(root.gameObject, _path);
                _mapping = PsdPrefabSyncSnapshotReader.CaptureExport(plan, _path, paths);
                _baseline = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, _mapping);
            }
            finally { UnityEngine.Object.DestroyImmediate(root.gameObject); }
        }

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(_folder);
            // 只清理本用例随机 GUID 的配置，不操作任何生产关联。
            string config = PsdPrefabSyncRepository.GetConfigPath(_psdGuid);
            if (File.Exists(config) || File.Exists(config + ".meta")) AssetDatabase.DeleteAsset(config);
            if (!_configFolderExisted && Directory.Exists(PsdPrefabSyncRepository.ConfigFolder) &&
                Directory.GetFileSystemEntries(PsdPrefabSyncRepository.ConfigFolder).Length == 0)
                AssetDatabase.DeleteAsset(PsdPrefabSyncRepository.ConfigFolder);
            string structureConfig = PsdWorkbenchStructureRepository.GetConfigPath(_psdGuid);
            if (File.Exists(structureConfig) || File.Exists(structureConfig + ".meta")) AssetDatabase.DeleteAsset(structureConfig);
            if (!_structureConfigFolderExisted && Directory.Exists(PsdWorkbenchStructureRepository.ConfigFolder) &&
                Directory.GetFileSystemEntries(PsdWorkbenchStructureRepository.ConfigFolder).Length == 0)
                AssetDatabase.DeleteAsset(PsdWorkbenchStructureRepository.ConfigFolder);
            string images = PsdImageSettingsRepository.GetConfigPath(_psdGuid);
            if (File.Exists(images) || File.Exists(images + ".meta")) AssetDatabase.DeleteAsset(images);
        }

        [Test]
        public void PlannerToPatcherChangesOnlySelectedFieldsAndPreservesDuplicateNameIdentityAndReferences()
        {
            var planned = Plan(Document()).Nodes.Single(node => node.Id == 1);
            Mutate(root => root.transform.Find("Content").GetChild(planned.SiblingIndex).gameObject.SetActive(false));
            var document = Document("Changed", true, 27);
            var current = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            var differences = PsdPrefabSyncPlanner.Compare(_baseline, current)
                .Where(d => d.LayerId == 1 && (d.Field == PsdSyncField.Name || d.Field == PsdSyncField.Position)).ToArray();
            Assert.That(differences.Length, Is.EqualTo(2));
            Assert.That(differences.All(d => d.CanApply), Is.True);
            bool baselineCommitted = false;
            PsdPrefabSyncPatcher.Apply(_path, current, differences, () => true, () => baselineCommitted = true);
            Assert.That(baselineCommitted, Is.True);
            var verified = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            Assert.That(verified.Single(e => e.LayerId == 1).Prefab.Name, Is.EqualTo("Changed"));
            Assert.That(verified.Single(e => e.LayerId == 1).Prefab.Visible, Is.False, "名称和位置不应重新打开禁用节点。");
            Assert.That(verified.Single(e => e.LayerId == 1).Prefab.X, Is.EqualTo(-63));
            Assert.That(verified.Single(e => e.LayerId == 2).Prefab.Name, Is.EqualTo("Same"));
            Assert.That(verified.Single(e => e.LayerId == 2).Prefab.Visible, Is.True);
            Assert.That(verified.Select(e => e.FileId), Is.EqualTo(_baseline.Select(e => e.FileId)));
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(_path);
            var content = prefab.transform.GetChild(0);
            Assert.That(content.GetChild(1).GetComponent<UnityEngine.UI.Button>().targetGraphic,
                Is.SameAs(content.GetChild(0).GetComponent<UnityEngine.UI.Image>()));
            Assert.That(content.GetChild(0).GetComponent<UnityEngine.UI.Image>().color,
                Is.EqualTo(new Color(0.12f, 0.34f, 0.56f, 0.78f)));
            Assert.That(((RectTransform)content.GetChild(1)).sizeDelta, Is.EqualTo(new Vector2(20, 18)));
        }

        [Test]
        public void LegacyVisibilityPatchCannotWriteEvenWhenItsSourceIsValid()
        {
            var document = Document(visible: false);
            var current = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            var original = File.ReadAllBytes(_path);
            var legacy = new PsdSyncDifference
            {
                LayerId = 1, Field = PsdSyncField.Visibility, CanApply = true,
                ApplyValues = current.Single(row => row.LayerId == 1).Psd
            };
            Assert.Throws<InvalidOperationException>(() =>
                PsdPrefabSyncPatcher.Apply(_path, current, new[] { legacy }, () => true,
                    () => Assert.Fail("旧显隐操作不得提交。")));
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original));
        }

        [Test]
        public void RawPsdChangeIsNotHiddenByUnchangedWorkbenchValuesAndAdvancesOnlyVerifiedFields()
        {
            var document = Document("RawChanged", false, 27);
            var unchangedPlan = Plan(Document());
            var current = PsdPrefabSyncSnapshotReader.Read(document, unchangedPlan, _path, _mapping);
            var differences = PsdPrefabSyncPlanner.Compare(_baseline, current)
                .Where(d => d.LayerId == 1 && (d.Field == PsdSyncField.Name || d.Field == PsdSyncField.Position)).ToArray();
            Assert.That(differences.Length, Is.EqualTo(2));
            Assert.That(differences.All(d => d.CanApply), Is.True);
            PsdSyncEntry advanced = _baseline.Single(e => e.LayerId == 1);
            PsdPrefabSyncPatcher.Apply(_path, current, differences, () => true, () =>
            {
                var verified = PsdPrefabSyncSnapshotReader.Read(document, unchangedPlan, _path, _mapping)
                    .Single(e => e.LayerId == 1);
                foreach (var difference in differences)
                    advanced = PsdPrefabSyncPlanner.Advance(advanced, verified, difference.Field);
            });
            var result = PsdPrefabSyncSnapshotReader.Read(document, unchangedPlan, _path, _mapping);
            var row = result.Single(e => e.LayerId == 1);
            Assert.That(row.Prefab.Name, Is.EqualTo("RawChanged"));
            Assert.That(row.Prefab.Visible, Is.True, "PSD 隐藏不得关闭原先激活的 Prefab 节点。");
            Assert.That(row.Prefab.X, Is.EqualTo(-63));
            Assert.That(row.Workbench.Name, Is.EqualTo("Same"));
            Assert.That(row.Workbench.Visible, Is.True);
            Assert.That(PsdPrefabSyncPlanner.Compare(new[] { advanced }, new[] { row })
                .Where(d => differences.Any(selected => selected.Field == d.Field)).Select(d => d.Status),
                Is.All.EqualTo(PsdSyncStatus.Consistent));
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void SourceAndWorkbenchGateFailureAtEveryTransactionBoundaryPreventsBaselineAndRestoresBytes(int rejectAt)
        {
            var document = Document("Changed");
            var current = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            var selection = NameDifference(current);
            byte[] before = File.ReadAllBytes(_path), meta = File.ReadAllBytes(_path + ".meta");
            int checks = 0;
            bool committed = false;
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPatcher.Apply(_path, current,
                new[] { selection }, () => ++checks != rejectAt, () => committed = true));
            Assert.That(committed, Is.False);
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(before));
            Assert.That(File.ReadAllBytes(_path + ".meta"), Is.EqualTo(meta));
        }

        [Test]
        public void FailureOfVerifiedBaselineCommitRollsBackExactPrefabBytesAndIdentity()
        {
            var document = Document("Changed");
            var current = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            byte[] before = File.ReadAllBytes(_path);
            bool observedVerified = false;
            Assert.Throws<IOException>(() => PsdPrefabSyncPatcher.Apply(_path, current,
                new[] { NameDifference(current) }, () => true, () =>
                {
                    observedVerified = AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform.GetChild(0).GetChild(1).name == "Changed";
                    throw new IOException("隔离测试的基线写入故障");
                }));
            Assert.That(observedVerified, Is.True);
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(before));
            var restored = PsdPrefabSyncSnapshotReader.Read(Document(), Plan(Document()), _path, _mapping);
            Assert.That(restored.Single(e => e.LayerId == 1).Prefab.Name, Is.EqualTo("Same"));
            Assert.That(restored.Select(e => e.FileId), Is.EqualTo(_baseline.Select(e => e.FileId)));
        }

        [Test]
        public void ExternalEditOfSamePrefabFieldAfterReviewIsNotOverwritten()
        {
            var document = Document("SourceName");
            var current = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            Mutate(root => root.transform.GetChild(0).GetChild(1).name = "ExternalName");
            byte[] external = File.ReadAllBytes(_path);
            bool committed = false;
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPatcher.Apply(_path, current,
                new[] { NameDifference(current) }, () => true, () => committed = true));
            Assert.That(committed, Is.False);
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(external));
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform.GetChild(0).GetChild(1).name,
                Is.EqualTo("ExternalName"));
        }

        [Test]
        public void SameFieldChangesOnBothSidesRequirePlannerConflictThenExplicitSourceSelection()
        {
            var document = Document("SourceName");
            Mutate(root => root.transform.GetChild(0).GetChild(1).name = "PrefabName");
            var current = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            var difference = NameDifference(current);
            Assert.That(difference.Status, Is.EqualTo(PsdSyncStatus.Conflict));
            PsdPrefabSyncPatcher.Apply(_path, current, new[] { difference }, () => true, () => { });
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform.GetChild(0).GetChild(1).name,
                Is.EqualTo("SourceName"));
        }

        [Test]
        public void DuplicateSelectionAndUnpairedLayerNeverSaveOrCommitBaseline()
        {
            var document = Document("Changed");
            var current = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            var difference = NameDifference(current);
            byte[] before = File.ReadAllBytes(_path);
            bool committed = false;
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPatcher.Apply(_path, current,
                new[] { difference, difference }, () => true, () => committed = true));
            Assert.That(committed, Is.False);
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(before));
            var unpaired = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path,
                new[] { new PsdSyncEntry { LayerId = 1, FileId = 0 } });
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPatcher.Apply(_path, unpaired,
                new[] { difference }, () => true, () => committed = true));
            Assert.That(committed, Is.False);
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(before));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StretchedOrLayoutDrivenPositionCannotBeForcedByCaller(bool driven)
        {
            Mutate(root =>
            {
                var target = (RectTransform)root.transform.GetChild(0).GetChild(1);
                if (driven) root.transform.GetChild(0).gameObject.AddComponent<UnityEngine.UI.HorizontalLayoutGroup>();
                else { target.anchorMin = Vector2.zero; target.anchorMax = Vector2.one; }
            });
            var document = Document(x: 27);
            var current = PsdPrefabSyncSnapshotReader.Read(document, Plan(document), _path, _mapping);
            var entry = current.Single(e => e.LayerId == 1);
            Assert.That(entry.Prefab.HasPosition, Is.False);
            var forced = new PsdSyncDifference
            {
                LayerId = 1, Field = PsdSyncField.Position, Status = PsdSyncStatus.SourceOnly,
                CanApply = true, ApplyValues = entry.Workbench
            };
            byte[] before = File.ReadAllBytes(_path);
            bool committed = false;
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPatcher.Apply(_path, current,
                new[] { forced }, () => true, () => committed = true));
            Assert.That(committed, Is.False);
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(before));
        }

        [TestCase("plain", true)]
        [TestCase("offset", false)]
        [TestCase("layout", false)]
        [TestCase("nested", false)]
        public void OnlySafeRootStretchCanBackAWorkbenchStructureReceipt(string scenario, bool supported)
        {
            string nestedPath = _folder + "/Wrapper.prefab";
            if (scenario == "nested")
            {
                var wrapper = Rect("Wrapper", null);
                try { PrefabUtility.SaveAsPrefabAsset(wrapper.gameObject, nestedPath); }
                finally { UnityEngine.Object.DestroyImmediate(wrapper.gameObject); }
            }
            Mutate(root =>
            {
                var content = (RectTransform)root.transform.GetChild(0);
                if (scenario == "nested")
                {
                    var wrapper = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(nestedPath), root.transform);
                    var newContent = (RectTransform)wrapper.transform;
                    while (content.childCount != 0) content.GetChild(0).SetParent(newContent, false);
                    UnityEngine.Object.DestroyImmediate(content.gameObject);
                    content = newContent;
                }
                content.anchorMin = Vector2.zero;
                content.anchorMax = Vector2.one;
                content.offsetMin = Vector2.zero;
                content.offsetMax = scenario == "offset" ? new Vector2(10, 0) : Vector2.zero;
                if (scenario == "layout") root.AddComponent<UnityEngine.UI.HorizontalLayoutGroup>();
            });
            byte[] before = File.ReadAllBytes(_path);
            var raw = Document();
            var rows = PsdPrefabSyncSnapshotReader.Read(raw, Plan(raw), _path, _mapping);
            var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(rows);
            var container = hierarchy.Children.Single();
            string guid = AssetDatabase.AssetPathToGUID(_path);
            var structure = new PsdWorkbenchStructureState();
            structure.Groups.Add(new PsdWorkbenchStructureGroup { Id = -1, FileId = container.FileId, PrefabGuid = guid });
            var receipt = new PsdWorkbenchStructureReceipt { PrefabGuid = guid, LayerIds = new[] { -1, 1 } };
            Assert.That(container.IsLogicalRootStretch, Is.EqualTo(supported));
            Assert.That(PsdPrefabSyncSnapshotReader.CanUseStructureReceipt(hierarchy, structure, receipt), Is.EqualTo(supported));
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(before));
        }

        [Test]
        public void LegacySuggestionDoesNotGuessDuplicateSiblingNames()
        {
            var document = Document();
            var suggestions = PsdPrefabSyncSnapshotReader.Suggest(document, Plan(document), _path);
            Assert.That(suggestions.Where(e => e.LayerId == 1 || e.LayerId == 2).Select(e => e.FileId),
                Is.All.EqualTo(0));
        }

        [Test]
        public void ReportsUnmappedPrefabAddAndDeleteWithoutTreatingGeneratedObjectsAsChanges()
        {
            Mutate(root => Rect("OldUnmapped", root.transform.GetChild(0)));
            var document = Document();
            var plan = Plan(document);
            var first = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, _mapping);
            var baseline = PsdPrefabSyncSnapshotReader.PrefabObjects(first);
            Assert.That(PsdPrefabSyncSnapshotReader.PrefabOnlyTopology(first, baseline), Is.Empty);
            Mutate(root => Rect("NewUnmapped", root.transform.GetChild(0)));
            Mutate(root => UnityEngine.Object.DestroyImmediate(root.transform.GetChild(0).Find("OldUnmapped").gameObject));
            var current = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, _mapping);
            var topology = PsdPrefabSyncSnapshotReader.PrefabOnlyTopology(current, baseline);
            Assert.That(topology.Count, Is.EqualTo(2));
            Assert.That(topology.Any(row => row.StartsWith("新增") && row.Contains("/NewUnmapped")), Is.True);
            Assert.That(topology.Any(row => row.StartsWith("删除") && row.Contains("/OldUnmapped")), Is.True);
        }

        [Test]
        public void RepositoryRoundTripPreservesMissingColumnsAndUnbasedSignedMapping()
        {
            PsdPrefabSyncRepository.Register(_psdGuid, AssetDatabase.AssetPathToGUID(_path), new[]
            {
                new PsdSyncEntry
                {
                    LayerId = 99, FileId = -17, BaselineFields = 0,
                    Psd = null, Workbench = new PsdSyncValues { Name = "OnlyWorkbench", Visible = true }, Prefab = null
                }
            });
            var config = PsdPrefabSyncRepository.Load(_psdGuid);
            try
            {
                var entry = config.Versions.Single().Entries.Single();
                Assert.That(entry.Psd, Is.Null);
                Assert.That(entry.Prefab, Is.Null);
                Assert.That(entry.Workbench.Name, Is.EqualTo("OnlyWorkbench"));
                Assert.That(entry.FileId, Is.EqualTo(-17));
                Assert.That(entry.BaselineFields, Is.Zero);
            }
            finally { UnityEngine.Object.DestroyImmediate(config); }
        }

        [Test]
        public void RepositoryRejectsStaleDetachedConfigAndPreservesExistingPrimaryAndBaseline()
        {
            string firstGuid = AssetDatabase.AssetPathToGUID(_path);
            PsdPrefabSyncRepository.Register(_psdGuid, firstGuid, _baseline);
            var first = PsdPrefabSyncRepository.Load(_psdGuid);
            var stale = PsdPrefabSyncRepository.Load(_psdGuid);
            try
            {
                first.OriginalStem = "FirstWriter";
                PsdPrefabSyncRepository.Save(first);
                stale.OriginalStem = "StaleWriter";
                Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncRepository.Save(stale));
                PsdPrefabSyncRepository.Register(_psdGuid, firstGuid, Array.Empty<PsdSyncEntry>());
                PsdPrefabSyncRepository.Register(_psdGuid, Guid.NewGuid().ToString("N"), Array.Empty<PsdSyncEntry>());
                var result = PsdPrefabSyncRepository.Load(_psdGuid);
                try
                {
                    Assert.That(result.OriginalStem, Is.EqualTo("FirstWriter"));
                    Assert.That(result.PrimaryPrefabGuid, Is.EqualTo(firstGuid));
                    Assert.That(result.Versions.Single(v => v.PrefabGuid == firstGuid).Entries.Count,
                        Is.EqualTo(_baseline.Count));
                    Assert.That(result.Versions.Count, Is.EqualTo(2));
                }
                finally { UnityEngine.Object.DestroyImmediate(result); }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(first);
                UnityEngine.Object.DestroyImmediate(stale);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StructureReceiptAcknowledgesOnlySelectedFieldsWhileLegacyAcknowledgesBoth(bool scoped)
        {
            var document = Document();
            var version = new PsdPrefabSyncVersion
            {
                PrefabGuid = AssetDatabase.AssetPathToGUID(_path),
                Entries = _baseline.ToList()
            };
            var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(_baseline);
            var current = _baseline.Select(entry => JsonUtility.FromJson<PsdSyncEntry>(JsonUtility.ToJson(entry))).ToArray();
            current.Single(entry => entry.LayerId == 1).Prefab.ParentId = 99;
            current.Single(entry => entry.LayerId == 1).Prefab.Order = 7;
            // 真正缺少新增字段的旧 JSON，不能用仅设置 ScopedFields=false 代替兼容性覆盖。
            var receipt = JsonUtility.FromJson<PsdWorkbenchStructureReceipt>(
                "{\"PrefabGuid\":\"" + version.PrefabGuid + "\",\"LayerIds\":[1]}");
            receipt.HierarchyStamp = PsdPrefabSyncSnapshotReader.CaptureStructureIdentity(hierarchy, version);
            receipt.WorkbenchStamp = PsdWorkbenchStructurePlanner.CaptureAcceptedShape(document, receipt.LayerIds);
            if (scoped)
            {
                receipt.ScopedFields = true;
                receipt.ParentLayerIds = new[] { 1 };
                receipt.OrderLayerIds = Array.Empty<int>();
            }
            var structure = new PsdWorkbenchStructureState { Receipts = new List<PsdWorkbenchStructureReceipt> { receipt } };

            var differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, current, structure, hierarchy, document);
            Assert.That(differences.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Parent), Is.False);
            Assert.That(differences.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Order), Is.EqualTo(scoped));
            if (scoped)
                Assert.That(differences.Single(row => row.LayerId == 1 && row.Field == PsdSyncField.Order).Status,
                    Is.EqualTo(PsdSyncStatus.PrefabOnly));

            receipt.HierarchyStamp = "stale hierarchy";
            differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, current, structure, hierarchy, document);
            Assert.That(differences.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Parent), Is.True);
            receipt.HierarchyStamp = PsdPrefabSyncSnapshotReader.CaptureStructureIdentity(hierarchy, version);
            receipt.WorkbenchStamp = "stale workbench";
            differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, current, structure, hierarchy, document);
            Assert.That(differences.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Parent), Is.True);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void StructureRepositoryRejectsInvalidScopedReceiptBeforeCreatingAsset(int invalid)
        {
            var receipt = new PsdWorkbenchStructureReceipt
            {
                PrefabGuid = AssetDatabase.AssetPathToGUID(_path),
                HierarchyStamp = "hierarchy", WorkbenchStamp = "workbench",
                ScopedFields = true, LayerIds = new[] { 1 },
                ParentLayerIds = new[] { 1 }, OrderLayerIds = Array.Empty<int>()
            };
            switch (invalid)
            {
                case 0: receipt.ParentLayerIds = null; break;
                case 1: receipt.ParentLayerIds = new[] { 1, 1 }; break;
                case 2: receipt.OrderLayerIds = new[] { 2 }; break;
                case 3: receipt.LayerIds = new[] { 1, 1 }; break;
            }
            using var repository = new PsdWorkbenchStructureRepository();
            var before = repository.Load(_psdGuid);
            var next = new PsdWorkbenchStructureState { Receipts = new List<PsdWorkbenchStructureReceipt> { receipt } };
            Assert.Throws<ArgumentException>(() => repository.Save(_psdGuid, before, next));
            Assert.That(File.Exists(PsdWorkbenchStructureRepository.GetConfigPath(_psdGuid)), Is.False);
            Assert.That(repository.Load(_psdGuid).Receipts, Is.Empty);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StructureRepositoryLoadsScopedAndLegacyReceiptsWithoutRewritingAsset(bool scoped)
        {
            using var repository = new PsdWorkbenchStructureRepository();
            var before = repository.Load(_psdGuid);
            var receipt = new PsdWorkbenchStructureReceipt
            {
                PrefabGuid = AssetDatabase.AssetPathToGUID(_path),
                HierarchyStamp = "hierarchy", WorkbenchStamp = "workbench",
                ScopedFields = scoped, LayerIds = new[] { 1, 2 },
                ParentLayerIds = new[] { 1 }, OrderLayerIds = new[] { 1, 2 }
            };
            repository.Save(_psdGuid, before,
                new PsdWorkbenchStructureState { Receipts = new List<PsdWorkbenchStructureReceipt> { receipt } });
            string path = PsdWorkbenchStructureRepository.GetConfigPath(_psdGuid);
            var config = AssetDatabase.LoadAssetAtPath<PsdWorkbenchStructureConfig>(path);
            if (!scoped)
            {
                // 模拟磁盘上的旧配置；Load 不得通过迁移补字段并回写。
                config.Write(_psdGuid, "{\"Receipts\":[{\"PrefabGuid\":\"" + receipt.PrefabGuid +
                    "\",\"HierarchyStamp\":\"hierarchy\",\"WorkbenchStamp\":\"workbench\",\"LayerIds\":[1,2]}]}");
                EditorUtility.SetDirty(config);
                AssetDatabase.SaveAssetIfDirty(config);
            }
            byte[] bytes = File.ReadAllBytes(path);
            byte[] meta = File.ReadAllBytes(path + ".meta");
            var loaded = repository.Load(_psdGuid).Receipts.Single();
            Assert.That(loaded.LayerIds, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(loaded.ScopedFields, Is.EqualTo(scoped));
            if (scoped)
            {
                Assert.That(loaded.ParentLayerIds, Is.EqualTo(new[] { 1 }));
                Assert.That(loaded.OrderLayerIds, Is.EqualTo(new[] { 1, 2 }));
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
            Assert.That(EditorUtility.IsDirty(config), Is.False);
        }

        [TestCase("rollback")]
        [TestCase("interleaved")]
        [TestCase("collision")]
        public void GroupPatchIsScopedAndLeavesAssetBytesUntouchedWhenRejected(string scenario)
        {
            const int groupId = 127;
            Mutate(root =>
            {
                var content = (RectTransform)root.transform.GetChild(0);
                content.anchorMin = Vector2.zero;
                content.anchorMax = Vector2.one;
                content.offsetMin = content.offsetMax = Vector2.zero;
                content.GetChild(0).name = "Second";
                content.GetChild(1).name = "First";
                UnityEngine.Object.DestroyImmediate(content.GetChild(1).GetComponent<UnityEngine.UI.Button>());
                if (scenario == "interleaved") Rect("Unrelated", content).SetSiblingIndex(1);
                if (scenario == "collision") Rect("Group", content);
            });
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(_path);
            long Id(string name)
            {
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset.transform.Find("Content/" + name).gameObject,
                    out _, out long id), Is.True);
                return id;
            }
            var document = new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(1, groupId, "First", false, true, true, false, "sprite1", new PixelRect(10, 15, 20, 18), 0),
                new PsdNode(2, groupId, "Second", false, true, true, false, "sprite2", new PixelRect(80, 30, 24, 16), 1),
                new PsdNode(groupId, null, "Group", true, true, true, false, "", default, 2)
            });
            var plan = Plan(document);
            var mapping = new[]
            {
                new PsdSyncEntry { LayerId = 1, FileId = Id("First") },
                new PsdSyncEntry { LayerId = 2, FileId = Id("Second") }
            };
            byte[] bytes = File.ReadAllBytes(_path), meta = File.ReadAllBytes(_path + ".meta");
            var snapshot = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, mapping, Array.Empty<PsdSyncPrefabObject>());
            var candidates = PsdPrefabSyncPatcher.PlanGroups(snapshot, document, plan);
            if (scenario != "rollback") Assert.That(candidates, Is.Empty);
            else
            {
                bool reachedVerified = false;
                Assert.Throws<InvalidOperationException>(() =>
                    PsdPrefabSyncPatcher.ApplyGroup(snapshot, candidates.Single(), () => true, _ =>
                    {
                        reachedVerified = true;
                        throw new InvalidOperationException("模拟核实后的配置保存失败");
                    }));
                Assert.That(reachedVerified, Is.True, "先完成真实 Prefab 写后核验，再模拟配置失败。");
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform.Find("Content/Group"), Is.Null);
            }
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(_path + ".meta"), Is.EqualTo(meta));
        }

        [Test]
        public void PositionReviewUsesCanvasWhenPairedParentOriginsDifferAndRefusesUnsafeWrite()
        {
            var document = new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(127, null, "Group", true, true, true, false, "", default, 0),
                new PsdNode(1, 127, "Image", false, true, true, false, "sprite", new PixelRect(10, 15, 20, 18), 1)
            });
            var plan = Plan(document);
            var child = plan.Nodes.Single(node => node.Id == 1);
            var parent = plan.Nodes.Single(node => node.Id == 127);
            var root = Rect("Root", null);
            try
            {
                var group = Rect("Group", root);
                Rect("Image", group).anchoredPosition = new Vector2(parent.LocalX + child.LocalX, parent.LocalY + child.LocalY);
                PrefabUtility.SaveAsPrefabAsset(root.gameObject, _path);
            }
            finally { UnityEngine.Object.DestroyImmediate(root.gameObject); }
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform;
            long Id(Transform target)
            {
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target.gameObject, out _, out long id), Is.True);
                return id;
            }
            var mapping = new[]
            {
                new PsdSyncEntry { LayerId = 127, FileId = Id(prefab.GetChild(0)) },
                new PsdSyncEntry { LayerId = 1, FileId = Id(prefab.GetChild(0).GetChild(0)) }
            };
            var current = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, mapping);
            var baseline = current.Select(entry => JsonUtility.FromJson<PsdSyncEntry>(JsonUtility.ToJson(entry))).ToList();
            var old = baseline.Single(row => row.LayerId == 1);
            old.Psd.X = old.Workbench.X = old.Prefab.X;
            old.Psd.Y = old.Workbench.Y = old.Prefab.Y;
            baseline.Single(row => row.LayerId == 127).BaselineFields &= ~(1 << (int)PsdSyncField.Position);
            var version = new PsdPrefabSyncVersion { PrefabGuid = AssetDatabase.AssetPathToGUID(_path), Entries = baseline };
            version.ObjectsAtExport.Add(new PsdSyncPrefabObject { FileId = old.FileId, HierarchyPath = "Root/Image" });
            var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(current);
            var reviewed = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, current, null, hierarchy, document);
            Assert.That(reviewed.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Position &&
                row.Status != PsdSyncStatus.Consistent), Is.False, "画布位置一致不应显示可提交变化。");
            Assert.That(reviewed.Any(row => row.LayerId == 127 && row.Field == PsdSyncField.Position &&
                row.Status != PsdSyncStatus.Consistent), Is.False, "新建纯分组只改变容器原点时不应显示无基线。");
            var unsafeLocal = PsdPrefabSyncPlanner.Compare(baseline, current).Single(row =>
                row.LayerId == 1 && row.Field == PsdSyncField.Position);
            Assert.That(unsafeLocal.CanApply, Is.True, "夹具必须能证明旧的局部坐标判定会允许错误写入。");
            var bytes = File.ReadAllBytes(_path);
            Assert.Throws<InvalidOperationException>(() =>
                PsdPrefabSyncPatcher.Apply(_path, current, new[] { unsafeLocal }, () => true, () => Assert.Fail("不得提交")));
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(bytes));

            Mutate(contents => ((RectTransform)contents.transform.GetChild(0).GetChild(0)).anchoredPosition =
                new Vector2(child.LocalX, child.LocalY));
            current = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, mapping);
            hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(current);
            var moved = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, current, null, hierarchy, document)
                .Single(row => row.LayerId == 1 && row.Field == PsdSyncField.Position);
            Assert.That(moved.Status, Is.Not.EqualTo(PsdSyncStatus.Consistent), "局部数值一样也不能漏报实际位移。");
            Assert.That(moved.CanApply, Is.False, "不同原点下不得直接写入源侧局部坐标。");
            Assert.That(PsdPrefabSyncSnapshotReader.CompareWithStructure(version, current, null, hierarchy, document)
                .Any(row => row.LayerId == 127 && row.Field == PsdSyncField.Position && row.Status == PsdSyncStatus.Unbased),
                Is.True, "成员实际移动时不能把容器位置标成已核实。");
        }

        [TestCase("same")]
        [TestCase("reordered")]
        [TestCase("unpaired")]
        public void StaleScopedOrderReceiptRequiresCompleteMatchingPairedSiblings(string scenario)
        {
            var document = new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(127, null, "Group", true, true, true, false, "", default, 0),
                new PsdNode(1, 127, "First", false, true, true, false, "sprite", new PixelRect(10, 15, 20, 18), 1),
                new PsdNode(2, 127, "Second", false, true, true, false, "sprite", new PixelRect(80, 30, 24, 16), 2),
                new PsdNode(3, 127, "SourceOnly", false, true, true, false, "sprite", new PixelRect(40, 50, 20, 18), 3)
            });
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), new PsdExportState(new[] { 3 }));
            var root = Rect("Root", null);
            try
            {
                var parent = Rect("Group", root);
                foreach (var node in plan.Nodes.Where(node => node.ParentId == 127).OrderBy(node => node.SiblingIndex))
                    Rect(node.Name, parent);
                if (scenario == "reordered") parent.GetChild(1).SetSiblingIndex(0);
                if (scenario == "unpaired") Rect("LocalOnly", parent);
                PrefabUtility.SaveAsPrefabAsset(root.gameObject, _path);
            }
            finally { UnityEngine.Object.DestroyImmediate(root.gameObject); }
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform;
            var mapping = plan.Nodes.Select(node =>
            {
                var target = prefab.Find(node.ParentId.HasValue ? "Group/" + node.Name : node.Name);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target.gameObject, out _, out long id), Is.True);
                return new PsdSyncEntry { LayerId = node.Id, FileId = id };
            }).ToArray();
            var current = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, mapping);
            var baseline = current.Select(row => JsonUtility.FromJson<PsdSyncEntry>(JsonUtility.ToJson(row))).ToList();
            var old = baseline.Single(row => row.LayerId == 1);
            old.Psd.Order = old.Workbench.Order = old.Prefab.Order = 8;
            var version = new PsdPrefabSyncVersion { PrefabGuid = AssetDatabase.AssetPathToGUID(_path), Entries = baseline };
            var receipt = new PsdWorkbenchStructureReceipt
            {
                PrefabGuid = version.PrefabGuid, HierarchyStamp = "之前已确认的结构", ScopedFields = true,
                LayerIds = new[] { 1 }, OrderLayerIds = new[] { 1 }, ParentLayerIds = Array.Empty<int>()
            };
            receipt.WorkbenchStamp = PsdWorkbenchStructurePlanner.CaptureAcceptedShape(document, receipt.LayerIds);
            var structure = new PsdWorkbenchStructureState { Receipts = new List<PsdWorkbenchStructureReceipt> { receipt } };
            var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(current);
            var differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, current, structure, hierarchy, document);
            Assert.That(differences.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Order &&
                row.Status != PsdSyncStatus.Consistent), Is.EqualTo(scenario != "same"));
        }

        [TestCase("same")]
        [TestCase("moved")]
        [TestCase("extra")]
        [TestCase("reordered")]
        [TestCase("rawReordered")]
        public void ExplicitImageParentEquivalencePreservesRealPositionAndHierarchyDifferences(string scenario)
        {
            var document = new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(127, null, "Group", true, true, true, false, "", default, 0),
                new PsdNode(3, 127, "Top", false, true, true, false, "sprite3", new PixelRect(65, 48, 22, 20), 1),
                new PsdNode(2, 127, "Text", false, true, true, false, "sprite2", new PixelRect(80, 20, 22, 20), 2),
                new PsdNode(1, 127, "Background", false, true, true, false, "sprite1", new PixelRect(10, 15, 20, 18), 3),
                new PsdNode(4, null, "Outside", false, true, true, false, "sprite4", new PixelRect(6, 60, 15, 18), 4)
            });
            var plan = Plan(document);
            Vector2 Local(int id)
            {
                var node = plan.Nodes.Single(item => item.Id == id);
                return new Vector2(node.LocalX, node.LocalY);
            }
            var root = Rect("Root", null);
            try
            {
                Rect("Outside", root).anchoredPosition = Local(4);
                var bg = Rect("Background", root);
                bg.gameObject.AddComponent<UnityEngine.UI.Image>();
                bg.anchoredPosition = Local(127) + Local(1);
                var text = Rect("Text", bg);
                text.anchoredPosition = Local(2) - Local(1) + (scenario == "moved" ? Vector2.one : Vector2.zero);
                Rect("Top", bg).anchoredPosition = Local(3) - Local(1);
                if (scenario == "extra") Rect("Unmapped", bg);
                if (scenario == "reordered") text.SetAsLastSibling();
                PrefabUtility.SaveAsPrefabAsset(root.gameObject, _path);
            }
            finally { UnityEngine.Object.DestroyImmediate(root.gameObject); }
            var prefabRoot = AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform;
            var host = prefabRoot.Find("Background");
            PsdSyncEntry Pair(int layerId, Transform target)
            {
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target.gameObject, out _, out long id), Is.True);
                return new PsdSyncEntry { LayerId = layerId, FileId = id, BaselineFields = 0 };
            }
            var pairs = new[] { Pair(1, host), Pair(2, host.Find("Text")), Pair(3, host.Find("Top")), Pair(4, prefabRoot.Find("Outside")) };
            var rows = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, pairs);
            var baseline = rows.Where(row => row.FileId != 0).Select(row =>
                JsonUtility.FromJson<PsdSyncEntry>(JsonUtility.ToJson(row))).ToList();
            foreach (var row in baseline) row.BaselineFields = -1;
            var version = new PsdPrefabSyncVersion { PrefabGuid = AssetDatabase.AssetPathToGUID(_path), Entries = baseline };
            var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(rows);
            Assert.That(PsdPrefabSyncSnapshotReader.CompareWithStructure(version, rows, null, hierarchy, document)
                .Any(row => row.LayerId == 127 && row.Status == PsdSyncStatus.Unmapped), Is.True);
            version.ImageParentGroups.Add(new PsdSyncImageParentGroup
            {
                GroupLayerId = 127, HostLayerId = 1, HostFileId = pairs[0].FileId,
                ChildLayerIds = new[] { 2, 3 }, ChildFileIds = new[] { pairs[1].FileId, pairs[2].FileId }
            });
            if (scenario == "rawReordered")
            {
                var editedPsd = new PsdDocumentSnapshot(_psdGuid, 200, 100, document.Nodes.Select(node => node.Id == 4
                    ? new PsdNode(4, null, node.Name, false, true, true, false, node.SpriteId, node.Bounds, -1) : node));
                var edited = PsdPrefabSyncSnapshotReader.Read(editedPsd, plan, _path, pairs);
                var reordered = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, edited, null,
                    PsdPrefabSyncSnapshotReader.ReadHierarchy(edited), document);
                Assert.That(reordered.Single(row => row.LayerId == 4 && row.Field == PsdSyncField.Order).Status,
                    Is.EqualTo(PsdSyncStatus.SourceOnly), "外层原稿顺序真实变化不能被图片分组规则隐藏。");
                return;
            }
            var changed = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, rows, null, hierarchy, document)
                .Where(row => row.Status != PsdSyncStatus.Consistent).ToArray();
            if (scenario == "same") Assert.That(changed, Is.Empty);
            else if (scenario == "moved")
            {
                Assert.That(changed.Select(row => (row.LayerId, row.Field)), Is.EqualTo(new[] { (2, PsdSyncField.Position) }));
                Assert.That(changed.Single().CanApply, Is.False);
            }
            else Assert.That(changed.Any(row => row.LayerId == 127 && row.Status == PsdSyncStatus.Unmapped), Is.True,
                "未登记成员或实际重排不能借用旧规则视为等价。");
        }

        [TestCase("none", PsdSyncStatus.Consistent)]
        [TestCase("prefab", PsdSyncStatus.PrefabOnly)]
        [TestCase("psd", PsdSyncStatus.SourceOnly)]
        [TestCase("noBaseline", PsdSyncStatus.Unbased)]
        public void UnresolvedImageParentDoesNotCreateConflictsOnStableSiblings(string changedSide, PsdSyncStatus expected)
        {
            var document = new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(12, null, "Unlock", true, true, true, false, "", default, 0),
                new PsdNode(112, 12, "UnlockLeaf", false, true, true, false, "sprite112", new PixelRect(40, 15, 20, 18), 1),
                new PsdNode(11, null, "Group127", true, true, true, false, "", default, 2),
                new PsdNode(111, 11, "GroupLeaf", false, true, true, false, "sprite111", new PixelRect(50, 15, 20, 18), 3),
                new PsdNode(127, null, "GiveUpButton", true, true, true, false, "", default, 4),
                new PsdNode(2, 127, "Text", false, true, true, false, "sprite2", new PixelRect(80, 20, 22, 20), 5),
                new PsdNode(1, 127, "Background", false, true, true, false, "sprite1", new PixelRect(10, 15, 20, 18), 6),
                new PsdNode(13, null, "NotExported", false, true, true, false, "sprite13", new PixelRect(30, 15, 20, 18), 7)
            });
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), new PsdExportState(new[] { 13 }));
            var root = Rect("Root", null);
            try
            {
                Rect("PrefabOnly", root);
                var button = Rect("Btn_GiveUp", root);
                button.gameObject.AddComponent<UnityEngine.UI.Button>();
                Rect("ButtonBg", button).gameObject.AddComponent<UnityEngine.UI.Image>();
                Rect("Text", button);
                Rect("GroupLeaf", Rect("Group127", root));
                Rect("UnlockLeaf", Rect("Unlock", root));
                if (changedSide is "prefab" or "noBaseline") root.Find("Unlock").SetSiblingIndex(2);
                PrefabUtility.SaveAsPrefabAsset(root.gameObject, _path);
            }
            finally { UnityEngine.Object.DestroyImmediate(root.gameObject); }
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform;
            PsdSyncEntry Pair(int id, string path)
            {
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(prefab.Find(path).gameObject, out _, out long fileId), Is.True);
                return new PsdSyncEntry { LayerId = id, FileId = fileId };
            }
            var pairs = new[] { Pair(1, "Btn_GiveUp"), Pair(2, "Btn_GiveUp/Text"),
                Pair(11, "Group127"), Pair(12, "Unlock"), Pair(111, "Group127/GroupLeaf"), Pair(112, "Unlock/UnlockLeaf") };
            var raw = changedSide != "psd" ? document : new PsdDocumentSnapshot(_psdGuid, 200, 100,
                document.Nodes.Select(node => node.Id is 11 or 12 ? new PsdNode(node.Id, node.ParentId, node.Name,
                    true, true, true, false, "", default, node.Id == 11 ? 0 : 2) : node));
            var snapshot = PsdPrefabSyncSnapshotReader.Read(raw, plan, _path, pairs);
            var baseline = snapshot.Where(row => row.FileId != 0).Select(row =>
                JsonUtility.FromJson<PsdSyncEntry>(JsonUtility.ToJson(row))).ToList();
            var previousHost = baseline.Single(row => row.LayerId == 1);
            previousHost.Prefab.ParentId = previousHost.Workbench.ParentId;
            previousHost.Prefab.Order = previousHost.Workbench.Order;
            foreach (var row in baseline.Where(row => row.LayerId == 11 || row.LayerId == 12))
            {
                int oldOrder = row.LayerId == 11 ? 4 : 5;
                row.Psd.Order = oldOrder + 1;
                row.Workbench.Order = row.Prefab.Order = oldOrder;
                if (changedSide == "noBaseline") row.BaselineFields = 0;
            }
            var version = new PsdPrefabSyncVersion { PrefabGuid = AssetDatabase.AssetPathToGUID(_path), Entries = baseline };
            version.ImageParentGroups.Add(new PsdSyncImageParentGroup
            {
                GroupLayerId = 127, HostLayerId = 1, HostFileId = pairs[0].FileId,
                ChildLayerIds = new[] { 2 }, ChildFileIds = new[] { pairs[1].FileId }
            });
            var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(snapshot);
            var result = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, snapshot, null, hierarchy, document);
            Assert.That(result.Any(row => row.LayerId == 127 && row.Status == PsdSyncStatus.Unmapped), Is.True);
            Assert.That(result.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Parent &&
                row.Status == PsdSyncStatus.PrefabOnly), Is.True, "图片宿主移到组外的真实父级变化必须保留。");
            Assert.That(result.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Order &&
                row.Status != PsdSyncStatus.Consistent), Is.False, "组内与组外的索引不应重复标为重排。");
            var neighbors = result.Where(row => (row.LayerId == 11 || row.LayerId == 12) &&
                row.Field == PsdSyncField.Order && row.Status != PsdSyncStatus.Consistent).ToArray();
            Assert.That(neighbors.Length, Is.EqualTo(expected == PsdSyncStatus.Consistent ? 0 : 2),
                "位置编号偏移不等于同级重排，原稿真实重排也不能被工作台覆盖遮蔽。");
            Assert.That(neighbors.All(row => row.Status == expected && !row.CanApply && !row.HasSourceConflict), Is.True,
                "真实调换按可信基线归因；缺少证据时保留差异，但不标冲突或直接提交。");
        }

        [TestCase("preset")]
        [TestCase("shellMove")]
        [TestCase("childMove")]
        [TestCase("movedOutside")]
        public void RegisteredCanvasAuditsOnlyRealLayoutAndPairedDescendants(string action)
        {
            var raw = Document();
            var plan = Plan(raw);
            long contentId = PsdPrefabSyncSnapshotReader.ReadHierarchy(_baseline).Children.Single().FileId;
            var initial = PsdPrefabSyncSnapshotReader.Read(raw, plan, _path, _mapping, contentFileId: contentId);
            var version = new PsdPrefabSyncVersion
            {
                PrefabGuid = AssetDatabase.AssetPathToGUID(_path), ContentFileId = contentId,
                Entries = initial.ToList(), ObjectsAtExport = PsdPrefabSyncSnapshotReader.PrefabObjects(initial).ToList()
            };
            Mutate(root =>
            {
                var content = (RectTransform)root.transform.GetChild(0);
                var layer = (RectTransform)content.GetChild(plan.Nodes.Single(node => node.Id == 1).SiblingIndex);
                content.gameObject.AddComponent<CanvasGroup>().alpha = 0.35f;
                Rect("OutsideUnpaired", root.transform);
                content.anchorMin = content.anchorMax = content.pivot = Vector2.one;
                content.anchoredPosition = Vector2.zero;
                if (action is "shellMove" or "childMove") content.anchoredPosition = new Vector2(20, 0);
                if (action == "childMove")
                {
                    layer.anchorMin = layer.anchorMax = Vector2.one;
                    layer.anchoredPosition += new Vector2(-95, -50);
                }
                if (action == "movedOutside") layer.SetParent(root.transform, true);
            });
            var current = PsdPrefabSyncSnapshotReader.Read(raw, plan, _path, _mapping, version.ObjectsAtExport, contentId);
            var differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, current, null,
                PsdPrefabSyncSnapshotReader.ReadHierarchy(current), raw);
            Assert.That(PsdPrefabSyncSnapshotReader.PrefabOnlyTopology(current, version.ObjectsAtExport), Is.Empty);
            Assert.That(PsdPrefabSyncSnapshotReader.CanvasContentIssue(current) != null, Is.EqualTo(action is "shellMove" or "childMove"));
            Assert.That(differences.Any(row => row.LayerId == 1 && row.Field == PsdSyncField.Parent &&
                row.Status != PsdSyncStatus.Consistent), Is.EqualTo(action == "movedOutside"));
            if (action != "movedOutside")
                Assert.That(differences.Where(row => row.Field == PsdSyncField.Position && row.Status != PsdSyncStatus.Consistent)
                    .Select(row => row.LayerId), Is.EqualTo(action == "childMove" ? new[] { 1 } : Array.Empty<int>()));
        }

        [Test]
        public void ConfirmedShellRenamePreservesPersistentIdentitiesAndLinks()
        {
            Mutate(root => root.transform.GetChild(0).GetChild(0).name = "ImageNode");
            string guid = AssetDatabase.AssetPathToGUID(_path);
            var raw = Document();
            var before = PsdPrefabSyncSnapshotReader.ReadHierarchy(PsdPrefabSyncSnapshotReader.Read(raw, Plan(raw), _path, _mapping));
            string target = PsdPrefabShellRename.PreviewPath(guid, "UpdatedView");
            string moved = PsdPrefabShellRename.Apply(guid, "UpdatedView", () => true, target);
            Assert.That(moved, Is.EqualTo(_folder + "/UpdatedView.prefab"));
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(moved));
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(moved);
            Assert.That(prefab.name, Is.EqualTo("UpdatedView"));
            var after = PsdPrefabSyncSnapshotReader.ReadHierarchy(PsdPrefabSyncSnapshotReader.Read(raw, Plan(raw), moved, _mapping));
            Assert.That(after.FileId, Is.EqualTo(before.FileId));
            Assert.That(after.Children.Single().Children.Select(node => node.FileId),
                Is.EqualTo(before.Children.Single().Children.Select(node => node.FileId)));
            Assert.That(prefab.GetComponentInChildren<UnityEngine.UI.Button>().targetGraphic,
                Is.EqualTo(prefab.GetComponentInChildren<UnityEngine.UI.Image>()));
            Assert.That(File.Exists(_path), Is.False);
        }

        [Test]
        public void ShellRenameCancellationAfterMoveRestoresSameAssetAndBytes()
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            byte[] bytes = File.ReadAllBytes(_path), meta = File.ReadAllBytes(_path + ".meta");
            string target = PsdPrefabShellRename.PreviewPath(guid, "CanceledView");
            Assert.Throws<OperationCanceledException>(() =>
                PsdPrefabShellRename.Apply(guid, "CanceledView", () => !File.Exists(target), target));
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(_path));
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(_path + ".meta"), Is.EqualTo(meta));
            Assert.That(File.Exists(target), Is.False);
        }

        [Test]
        public void RepairSuggestionsHonorRegisteredCanvasAfterPresetAndNameChange()
        {
            var raw = new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(1, null, "OnlyLayer", false, true, true, false, "one", new PixelRect(20, 20, 20, 20), 0)
            });
            var plan = Plan(raw);
            long contentId = PsdPrefabSyncSnapshotReader.ReadHierarchy(_baseline).Children.Single().FileId;
            Mutate(root =>
            {
                var content = (RectTransform)root.transform.GetChild(0);
                content.name = "ContainerRenamed";
                content.anchorMin = Vector2.zero;
                content.anchorMax = Vector2.one;
                content.GetChild(0).name = "OnlyLayer";
                Rect("OnlyLayer", root.transform).SetAsFirstSibling();
            });
            var version = new PsdPrefabSyncVersion { ContentFileId = contentId, PrefabGuid = AssetDatabase.AssetPathToGUID(_path) };
            var result = PsdPrefabSyncSnapshotReader.Suggest(raw, plan, _path, version);
            var hierarchy = PsdPrefabSyncSnapshotReader.ReadHierarchy(result);
            Assert.That(result.Single().FileId, Is.EqualTo(hierarchy.Children.Single(node => node.FileId == contentId).Children[0].FileId));
        }

        [TestCase("verified", true)]
        [TestCase("differentPrefab", false)]
        [TestCase("differentFileId", false)]
        [TestCase("nested", false)]
        public void MissingPrimaryProjectsOnlyTheSameRegisteredCanvasIdentity(string scenario, bool matched)
        {
            const long canvasFile = 42;
            const int layer = 1, other = 2;
            string guid = Guid.NewGuid().ToString("N");
            var raw = new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(layer, null, "StarIcon", false, true, true, false, "star", new PixelRect(10, 10, 12, 12), 0),
                new PsdNode(other, null, "OrdinaryGroup", true, true, true, false, "", default, 1)
            });
            var previous = new PsdPrefabSyncVersion { PrefabGuid = guid, ContentFileId = canvasFile };
            var before = new PsdWorkbenchStructureState();
            var next = PsdWorkbenchStructurePlanner.Adopt(raw, before,
                scenario == "differentPrefab" ? Guid.NewGuid().ToString("N") : guid,
                scenario == "differentFileId" ? canvasFile + 1 : canvasFile, "Content",
                scenario == "nested" ? other : (int?)null, null, new[] { layer }, null, 0).State;
            var effective = PsdWorkbenchStructurePlanner.Project(raw, next);
            var alias = PsdPrefabSyncSnapshotReader.ResolveMissingCanvasAlias(previous, next, effective);
            var projected = PsdCanvasContentProjection.ForExport(Plan(effective), alias?.Id);
            var sourceGroup = next.Groups.Single();
            Assert.That(projected.Nodes.Any(node => node.Id == sourceGroup.Id), Is.EqualTo(!matched));
            Assert.That(projected.Nodes.Single(node => node.Id == layer).ParentId,
                Is.EqualTo(matched ? (int?)null : sourceGroup.Id));
        }

        [Test]
        public void RebuildPublishesNestedPartsWithNewGuidsAndNeverOverwritesAnOccupiedPartsFolder()
        {
            string oldGuid = AssetDatabase.AssetPathToGUID(_path);
            PsdPrefabSyncRepository.Register(_psdGuid, oldGuid, _baseline);
            string configPath = PsdPrefabSyncRepository.GetConfigPath(_psdGuid);
            byte[] config = File.ReadAllBytes(configPath);
            Assert.That(AssetDatabase.DeleteAsset(_path), Is.True);
            var operation = PsdPrefabSyncRepository.PrimaryRebuild.Capture(_psdGuid, oldGuid);
            var plan = Plan(Document());
            string build = operation.GetBuildPath(plan, _path);
            string staging = Path.GetDirectoryName(build).Replace('\\', '/');
            AssetDatabase.CreateFolder(_folder, Path.GetFileName(staging));
            string stageParts = Path.ChangeExtension(build, null) + " Parts";
            string targetParts = Path.ChangeExtension(_path, null) + " Parts";
            AssetDatabase.CreateFolder(staging, Path.GetFileName(stageParts));
            string partPath = stageParts + "/Part.prefab";
            var scene = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            try
            {
                var leaf = new GameObject("Part", typeof(RectTransform));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(leaf, scene);
                var part = PrefabUtility.SaveAsPrefabAsset(leaf, partPath);
                string partGuid = AssetDatabase.AssetPathToGUID(partPath);
                var root = new GameObject("Isolated", typeof(RectTransform));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, scene);
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(part, scene);
                instance.transform.SetParent(root.transform, false);
                Assert.That(PrefabUtility.SaveAsPrefabAsset(root, build), Is.Not.Null);
                string generatedGuid = AssetDatabase.AssetPathToGUID(build);
                var artifact = PsdPrefabArtifactFactory.Create(build);

                string blockingGuid = AssetDatabase.CreateFolder(_folder, Path.GetFileName(targetParts));
                Assert.Throws<IOException>(() => operation.Publish(plan, artifact, _path));
                Assert.That(File.Exists(_path), Is.False);
                Assert.That(File.Exists(build), Is.True);
                Assert.That(AssetDatabase.GUIDToAssetPath(blockingGuid), Is.EqualTo(targetParts));
                Assert.That(AssetDatabase.GUIDToAssetPath(partGuid), Is.EqualTo(partPath));
                Assert.That(AssetDatabase.DeleteAsset(targetParts), Is.True);

                var published = operation.Publish(plan, artifact, _path);
                Assert.That(published.AssetPath, Is.EqualTo(_path));
                Assert.That(AssetDatabase.AssetPathToGUID(_path), Is.EqualTo(generatedGuid).And.Not.EqualTo(oldGuid));
                Assert.That(AssetDatabase.GUIDToAssetPath(partGuid), Is.EqualTo(targetParts + "/Part.prefab"));
                var child = AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform.GetChild(0);
                Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(child.gameObject),
                    Is.EqualTo(AssetDatabase.LoadAssetAtPath<GameObject>(targetParts + "/Part.prefab")));
                Assert.That(Directory.Exists(staging), Is.False);
                Assert.That(File.ReadAllBytes(configPath), Is.EqualTo(config), "发布资产本身不登记主关联。");
            }
            finally { UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene); }
        }

        [TestCase("migrate")]
        [TestCase("canvasAlias")]
        [TestCase("kept")]
        [TestCase("ambiguous")]
        [TestCase("occupied")]
        [TestCase("changedAfterPreview")]
        [TestCase("independent")]
        [TestCase("indexedPng")]
        [TestCase("arcLabel")]
        public void ButtonGroupRemapOnlyCommitsVerifiedCorrespondence(string scenario)
        {
            const int group = 10, background = 11, text = 12;
            string png = _folder + "/Background.png";
            var texture = new Texture2D(2, 2);
            try { File.WriteAllBytes(png, texture.EncodeToPNG()); }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(png, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(png);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(png);
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string spriteGuid, out long spriteFile), Is.True);
            bool indexed = scenario == "indexedPng";
            if (indexed) _psdGuid = spriteGuid;
            else
            {
                using var imageSettings = new PsdImageSettingsRepository();
                imageSettings.Save(_psdGuid, new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [background] = new PsdImageNodeSettings(visualReuse: new PsdImageVisualReuse(spriteGuid, spriteFile,
                        new string('a', 64), new string('a', 64), "file|import"))
                }));
            }
            var document = new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(group, null, "DesignButton", true, true, true, false, "", default, 0),
                new PsdNode(text, group, "Label", false, true, true, false, "label", new PixelRect(58, 25, 18, 10), 1, PsdLayerKind.Text),
                new PsdNode(background, group, "OldBackground", false, true, true, false, "background", new PixelRect(40, 20, 60, 24), 2, PsdLayerKind.NonText)
            });
            const int canvasAlias = -1;
            var effective = scenario != "canvasAlias" ? document : new PsdDocumentSnapshot(_psdGuid, 200, 100,
                new[] { new PsdNode(canvasAlias, null, "Content", true, true, true, false, "", new PixelRect(0, 0, 200, 100), -1) }
                .Concat(document.Nodes.Select(layer => layer.Id != group ? layer : new PsdNode(group, canvasAlias,
                    layer.Name, true, true, true, false, "", layer.Bounds, layer.Order))));
            var plan = Plan(effective);
            PsdImageExportOptions indexedOptions = null;
            if (indexed)
            {
                indexedOptions = new PsdImageExportOptions { ImageRoot = _folder + "/Images", CommonRoot = _folder + "/Images/Common" };
                using var session = PsdImageExportSession.PrepareForPrefabMigration(plan, _ => sprite, indexedOptions, new[] { background });
                sprite = session.Assets[background].Sprite;
                session.Complete();
            }
            bool kept = scenario == "kept";
            var root = Rect("Root", null);
            try
            {
                var content = Rect("Content", root);
                content.anchorMin = Vector2.zero;
                content.anchorMax = Vector2.one;
                content.sizeDelta = Vector2.zero;
                var container = Rect("RuntimeButton", content);
                container.anchoredPosition = new Vector2(-30, 18);
                container.sizeDelta = new Vector2(60, 24);
                var button = container.gameObject.AddComponent<UnityEngine.UI.Button>();
                var bg = Rect("ButtonBg", container);
                bg.anchorMin = Vector2.zero;
                bg.anchorMax = Vector2.one;
                bg.sizeDelta = Vector2.zero;
                var image = bg.gameObject.AddComponent<UnityEngine.UI.Image>();
                image.sprite = sprite;
                var label = Rect("Label", container);
                label.sizeDelta = new Vector2(18, 10);
                label.anchoredPosition = new Vector2(-3, 2);
                label.gameObject.AddComponent<TMPro.TextMeshProUGUI>();
                if (scenario == "arcLabel")
                    label.gameObject.AddComponent<PsdUiWorkbench.TextRuntime.PsdTmpArc>();
                if (scenario == "independent")
                {
                    bg.anchoredPosition = new Vector2(4, 0);
                    bg.gameObject.SetActive(false);
                    label.SetAsFirstSibling();
                }
                if (scenario == "ambiguous")
                    Rect("SameSpriteAgain", container).gameObject.AddComponent<UnityEngine.UI.Image>().sprite = sprite;
                else button.targetGraphic = image;
                Assert.That(PrefabUtility.SaveAsPrefabAsset(root.gameObject, _path), Is.Not.Null);
            }
            finally { UnityEngine.Object.DestroyImmediate(root.gameObject); }

            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(_path);
            long Id(string path)
            {
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset.transform.Find(path).gameObject, out _, out long id), Is.True);
                return id;
            }
            long contentFile = Id("Content"), wrapperFile = Id("Content/RuntimeButton");
            long bgFile = Id("Content/RuntimeButton/ButtonBg"), textFile = Id("Content/RuntimeButton/Label");
            string prefabGuid = AssetDatabase.AssetPathToGUID(_path);
            long oldBg = kept ? bgFile : wrapperFile;
            var pairs = new List<PsdSyncEntry>
            {
                new PsdSyncEntry { LayerId = background, FileId = oldBg },
                new PsdSyncEntry { LayerId = text, FileId = textFile }
            };
            if (scenario == "occupied") pairs.Add(new PsdSyncEntry { LayerId = 20, FileId = bgFile });
            if (scenario == "canvasAlias") pairs.Add(new PsdSyncEntry { LayerId = canvasAlias, FileId = contentFile });
            var baseline = PsdPrefabSyncSnapshotReader.Read(document, plan, _path, pairs, contentFileId: contentFile)
                .Where(row => row.FileId != 0).Select(PsdPrefabSyncRepository.CloneEntry).ToArray();
            foreach (var row in baseline.Where(row => row.LayerId == background || row.LayerId == text))
            {
                row.Prefab.ParentId = row.Psd.ParentId = row.Workbench.ParentId = 0;
                row.Prefab.Visible = true;
                row.Prefab.Name = row.Workbench.Name;
                row.Prefab.HasPosition = true;
                row.Prefab.X = row.LayerId == background ? -30 : -33;
                row.Prefab.Y = row.LayerId == background ? 18 : 20;
                row.Prefab.Order = row.Psd.Order;
            }
            PsdPrefabSyncRepository.Register(_psdGuid, prefabGuid, baseline);
            var config = PsdPrefabSyncRepository.Load(_psdGuid);
            try
            {
                var version = config.Versions.Single();
                version.ContentFileId = contentFile;
                if (!kept)
                    version.ImageParentGroups.Add(new PsdSyncImageParentGroup
                    {
                        GroupLayerId = group, HostLayerId = background, HostFileId = oldBg,
                        ChildLayerIds = new[] { text }, ChildFileIds = new[] { textFile }
                    });
                PsdPrefabSyncRepository.Save(config);
                string configPath = PsdPrefabSyncRepository.GetConfigPath(_psdGuid);
                byte[] before = File.ReadAllBytes(configPath), prefab = File.ReadAllBytes(_path);
                var current = (PrefabSyncReadResult)PsdPrefabSyncSnapshotReader.Read(document, plan, _path, baseline, contentFileId: contentFile);
                var hint = PsdPrefabButtonGroupRemap.Find(version, current, effective, plan, indexedOptions).Single();
                Assert.That(hint.Container, Is.EqualTo(wrapperFile));
                if (indexed)
                {
                    Assert.That(hint.Recommended, Is.EqualTo(bgFile), "只有登记到此 PSD 图层的 PNG 才能推荐改配。");
                    string index = PsdImageCommonCatalog.IndexPath(indexedOptions);
                    File.Delete(index);
                    var unverified = PsdPrefabButtonGroupRemap.Find(version, current, effective, plan, indexedOptions).Single();
                    Assert.That(unverified.Recommended, Is.Zero);
                    Assert.That(File.ReadAllBytes(configPath), Is.EqualTo(before));
                    Assert.That(File.ReadAllBytes(_path), Is.EqualTo(prefab));
                    return;
                }
                if (scenario == "occupied")
                {
                    Assert.That(hint.Choices, Is.Empty);
                    Assert.That(File.ReadAllBytes(configPath), Is.EqualTo(before));
                    return;
                }
                if (scenario == "ambiguous")
                {
                    Assert.That(hint.Recommended, Is.Zero);
                    Assert.That(hint.Choices.Keys, Is.EquivalentTo(new[] { bgFile, Id("Content/RuntimeButton/SameSpriteAgain") }));
                    Assert.Throws<InvalidOperationException>(() => PsdPrefabButtonGroupRemap.Build(hint, 0, version, current, document, effective, plan, null));
                }
                else Assert.That(hint.Recommended, Is.EqualTo(bgFile));
                var draft = PsdPrefabButtonGroupRemap.Build(hint, bgFile, version, current, document, effective, plan, null);
                Assert.That(File.ReadAllBytes(configPath), Is.EqualTo(before), "预览不写配置。");
                Assert.That(draft.Rows.ByLayer[background].FileId, Is.EqualTo(bgFile));
                Assert.That(draft.Rows.ByLayer[text].FileId, Is.EqualTo(textFile));
                Assert.That(draft.Differences.Where(row => row.LayerId == text && row.Field == PsdSyncField.Parent)
                    .All(row => row.Status == PsdSyncStatus.Consistent), Is.True);
                Assert.That(draft.Differences.Where(row => row.LayerId == group && row.Field == PsdSyncField.Parent)
                    .All(row => row.Status == PsdSyncStatus.Consistent), Is.True, "已登记的 Content 是同一个画布父级。");
                if (scenario == "independent")
                {
                    var issues = draft.Differences.Where(row => row.LayerId == background && row.Status != PsdSyncStatus.Consistent)
                        .Select(row => row.Field).ToArray();
                    CollectionAssert.IsSubsetOf(new[] { PsdSyncField.Position, PsdSyncField.Order }, issues);
                    Assert.That(issues, Has.No.Member(PsdSyncField.Visibility));
                }
                if (scenario == "changedAfterPreview")
                {
                    Mutate(item => ((RectTransform)item.transform.Find("Content/RuntimeButton/Label")).anchoredPosition += Vector2.one);
                    Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncRepository.CommitButtonGroupRemap(_psdGuid,
                        draft, document, effective, plan, null, () => true));
                    Assert.That(File.ReadAllBytes(configPath), Is.EqualTo(before), "过期草稿不得部分保存。");
                    return;
                }
                PsdPrefabSyncRepository.CommitButtonGroupRemap(_psdGuid, draft, document, effective, plan, null, () => true);
                var persisted = PsdPrefabSyncRepository.Load(_psdGuid);
                try
                {
                    var after = persisted.Versions.Single();
                    var rows = (PrefabSyncReadResult)PsdPrefabSyncSnapshotReader.Read(document, plan, _path, after.Entries, contentFileId: contentFile);
                    Assert.That(rows.ByLayer[group].FileId, Is.EqualTo(wrapperFile));
                    Assert.That(rows.ByLayer[background].FileId, Is.EqualTo(bgFile));
                    Assert.That(rows.ByLayer[text].FileId, Is.EqualTo(textFile));
                    Assert.That(PsdPrefabButtonGroupRemap.Find(after, rows, effective, plan), Is.Empty, "重读不得重复提示已确认的结构。");
                    Assert.That(after.ImageParentGroups, Is.Empty);
                    Assert.That(File.ReadAllBytes(_path), Is.EqualTo(prefab), "确认改配不能改写 Prefab。");
                }
                finally { UnityEngine.Object.DestroyImmediate(persisted); }
            }
            finally { UnityEngine.Object.DestroyImmediate(config); }
        }

        private PsdDocumentSnapshot Document(string name = "Same", bool visible = true, float x = 10)
            => new PsdDocumentSnapshot(_psdGuid, 200, 100, new[]
            {
                new PsdNode(1, null, name, false, true, visible, false, "sprite1", new PixelRect(x, 15, 20, 18), 0),
                new PsdNode(2, null, "Same", false, true, true, false, "sprite2", new PixelRect(80, 30, 24, 16), 1)
            });

        private static PsdPrefabPlan Plan(PsdDocumentSnapshot document)
            => PsdPrefabPlanner.Build(document, new PsdVisibilityState(true, document.Nodes.Where(n => !n.IsVisible).Select(n => n.Id)));

        private PsdSyncDifference NameDifference(IReadOnlyList<PsdSyncEntry> current)
            => PsdPrefabSyncPlanner.Compare(_baseline, current).Single(d => d.LayerId == 1 && d.Field == PsdSyncField.Name);

        private void Mutate(Action<GameObject> change)
        {
            var root = PrefabUtility.LoadPrefabContents(_path);
            try { change(root); PrefabUtility.SaveAsPrefabAsset(root, _path); }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        private static RectTransform Rect(string name, Transform parent)
        {
            var target = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            target.SetParent(parent, false);
            target.anchorMin = target.anchorMax = target.pivot = Vector2.one * 0.5f;
            target.localScale = Vector3.one;
            target.localRotation = Quaternion.identity;
            target.anchoredPosition3D = Vector3.zero;
            target.sizeDelta = new Vector2(200, 100);
            return target;
        }
    }
}
