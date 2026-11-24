using System;
using System.IO;
using ComponentAutoBindTool.Core;
using ComponentAutoBindTool.Editor;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Presentation;
using PsdWorkbenchAutoBind.Editor;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PsdWorkbenchAutoBind.Tests
{
    public sealed class PsdScriptOnlyAttachTests
    {
        [Test]
        public void PrefixProviderReadsActualKeyMapInsteadOfHardCodedPrefixes()
        {
            var map = ScriptableObject.CreateInstance<AutoBindKeyMapSetting>();
            try
            {
                map.DefaultComponentKeyMap.Clear();
                map.DefaultComponentKeyMap.Add("Action", typeof(UnityEngine.UI.Button).FullName);
                map.DefaultComponentKeyMap.Add("Picture", typeof(UnityEngine.UI.Image).FullName);
                map.DefaultComponentKeyMap.Add("Label", typeof(TMPro.TextMeshProUGUI).FullName);
                var rules = PsdWorkbenchAutoBindRegistration.ReadPrefixes(map);
                Assert.That(rules["Button"], Is.EqualTo("Action"));
                Assert.That(rules["Image"], Is.EqualTo("Picture"));
                Assert.That(rules["TmpText"], Is.EqualTo("Label"));
                map.DefaultComponentKeyMap.Add("SecondAction", typeof(UnityEngine.UI.Button).Name);
                Assert.That(Assert.Throws<InvalidOperationException>(() => PsdWorkbenchAutoBindRegistration.ReadPrefixes(map)).Message,
                    Does.Contain("唯一前缀"));
                map.DefaultComponentKeyMap.Remove("SecondAction");
                map.DefaultComponentKeyMap.Remove("Label");
                Assert.That(Assert.Throws<InvalidOperationException>(() => PsdWorkbenchAutoBindRegistration.ReadPrefixes(map)).Message,
                    Does.Contain("TmpText"));
            }
            finally { Object.DestroyImmediate(map); }
        }

        [Test]
        public void CompleteNamePrefixesReadDefaultsAndDynamicExtrasWithoutRequiringRoleAliases()
        {
            var map = ScriptableObject.CreateInstance<AutoBindKeyMapSetting>();
            try
            {
                map.extraComponentKeyMap = new GenericDictionary<string, string>
                {
                    ["BusinessRef"] = "Project.CustomType",
                    ["OtherImage"] = typeof(UnityEngine.UI.Image).AssemblyQualifiedName
                };
                var all = PsdWorkbenchAutoBindRegistration.ReadValidationPrefixes(map);
                Assert.That(all["Rtf"], Is.EqualTo("Rtf"));
                Assert.That(all["BusinessRef"], Is.EqualTo("BusinessRef"));
                Assert.That(PsdComponentPrefixRules.TrySplitName("Rtf_Img_GoldIcon", all, out _, out _), Is.True);
                Assert.Throws<InvalidOperationException>(() => PsdWorkbenchAutoBindRegistration.ReadPrefixes(map));
                map.DefaultComponentKeyMap.Remove("Btn");
                map.extraComponentKeyMap.Remove("OtherImage");
                map.extraComponentKeyMap["LateRef"] = "Unknown.TypeFromOtherAssembly";
                var changed = PsdWorkbenchAutoBindRegistration.ReadValidationPrefixes(map);
                Assert.That(changed.ContainsKey("LateRef"), Is.True);
                Assert.That(changed.ContainsKey("Btn"), Is.False);
                Assert.That(PsdComponentPrefixRules.TrySplitName("BusinessRef_LateRef_Title", changed, out _, out _), Is.True);
                Assert.That(all.ContainsKey("LateRef"), Is.False, "桥接返回的映射不能被后续配置编辑污染。");
                Assert.Throws<InvalidOperationException>(() => PsdWorkbenchAutoBindRegistration.ReadPrefixes(map));
            }
            finally { Object.DestroyImmediate(map); }
        }

        [Test]
        public void VisualArtifactWithoutUsageManifestStartsOnlyAttachAndRetainsTheMissingButton()
        {
            if (AutoBindExistingPrefabService.HasPending) Assert.Ignore("已有框架任务，不改变用户状态。");
            string folder = "Assets/AATest/PsdBridgeVerification/OnlyAttach" + Guid.NewGuid().ToString("N");
            string path = folder + "/SampleView.prefab";
            GameObject root = null;
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                Directory.CreateDirectory(folder);
                var request = new AutoBindExistingPrefabRequest
                {
                    BaseName = "Sample", Namespace = "OnlyAttachTests." + Path.GetFileName(folder),
                    ScriptRoot = folder + "/Scripts", PrefabPath = path
                };
                var context = new PsdPrefabExportContext("Sample", Guid.NewGuid().ToString("N"),
                    _ => throw new InvalidOperationException("必须使用产物回调。"), () => true, null, output =>
                    {
                        root = new GameObject("纯视觉", typeof(RectTransform), typeof(Canvas), typeof(UnityEngine.UI.GraphicRaycaster));
                        var child = new GameObject("Btn_Confirm", typeof(RectTransform), typeof(UnityEngine.UI.Image));
                        child.transform.SetParent(root.transform, false);
                        PrefabUtility.SaveAsPrefabAsset(root, output);
                        return new PsdPrefabArtifact(output, null, PsdPrefabBindingPreview.FileHash(output));
                    });
                AutoBindExistingPrefabRequest prepared = null;
                bool delivered = false;
                PsdScriptOnlyAttachPipeline.ExportAndBegin(context, request, artifact =>
                {
                    Assert.That(artifact.Manifest, Is.Null);
                    delivered = true;
                }, value =>
                {
                    Assert.That(delivered, Is.True, "框架失败前也必须先交付视觉产物。");
                    prepared = value;
                    AutoBindExistingPrefabService.Validate(value);
                });
                Assert.That(prepared, Is.SameAs(request));
                Assert.That(prepared.Mode, Is.EqualTo(AutoBindExistingPrefabMode.OnlyAttach));
                Assert.That(prepared.Renames, Is.Empty);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true), Is.Empty);
                Assert.That(prefab.transform.GetChild(0).name, Is.EqualTo("Btn_Confirm"));
                Assert.That(prefab.GetComponent<global::ComponentAutoBindTool.Core.ComponentAutoBindTool>(), Is.Null);
                Assert.That(Directory.Exists(request.ScriptRoot), Is.False, "预检不能写脚本或开始编译。");
                Assert.That(AutoBindExistingPrefabService.HasPending, Is.False);
            }
            finally
            {
                if (root != null) Object.DestroyImmediate(root);
                FileUtil.DeleteFileOrDirectory(folder);
                FileUtil.DeleteFileOrDirectory(folder + ".meta");
                AssetDatabase.AllowAutoRefresh();
            }
        }
    }
}
