using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Sprites;
using UnityEngine.UI;

namespace PsdUiWorkbench.Infrastructure
{
    // 只负责从已配对的 PSD Sprite 到 PNG 的引用切换；不改关联、基线、树或导出模式。
    internal static class PsdPrefabSpriteMigration
    {
        internal enum Status { Eligible, CurrentPng, Manual, Blocked }

        internal sealed class Row
        {
            internal readonly int Layer;
            internal readonly long Node, Component;
            internal readonly string Name, Reason;
            internal readonly Status State;
            internal readonly Sprite Original;

            internal Row(int layer, long node, long component, string name, Status state, string reason, Sprite original)
            {
                Layer = layer; Node = node; Component = component; Name = name;
                State = state; Reason = reason; Original = original;
            }
        }

        internal sealed class Preview
        {
            internal readonly PrefabSyncAssetSnapshot Target;
            internal readonly IReadOnlyList<Row> Rows;
            internal readonly string[] PsdDependencies;
            internal readonly string BlockedReason;

            internal Preview(PrefabSyncAssetSnapshot target, IReadOnlyList<Row> rows, string blockedReason)
            {
                Target = target; Rows = rows; BlockedReason = blockedReason;
                PsdDependencies = Dependencies(target.Path);
            }
        }

        internal sealed class Result
        {
            internal readonly int Changed;
            internal readonly string Summary;
            internal readonly string[] RemainingPsd;

            internal Result(int changed, string summary, string[] remainingPsd)
            {
                Changed = changed; Summary = summary; RemainingPsd = remainingPsd;
            }
        }

        internal static Preview Inspect(PsdDocumentSnapshot document, PsdPrefabPlan plan, PsdPrefabSyncVersion version,
            string path, PsdImageExportOptions options, Func<string, Sprite> resolve)
        {
            if (version == null || plan.AssetGuid != document.AssetGuid)
                throw new InvalidOperationException("没有主 Prefab 的有效配对。请先完成关联。");
            var target = PrefabSyncAssetSnapshot.Capture(path);
            if (target.Guid != version.PrefabGuid)
                throw new InvalidOperationException("所选资源不是已关联的主 Prefab。");
            target.ContentFileId = version.ContentFileId;
            var rows = new List<Row>();
            var seen = new HashSet<long>();
            var mutableGraphic = target.Root.GetComponentsInChildren<Selectable>(true)
                .Where(x => x.transition == Selectable.Transition.SpriteSwap && x.targetGraphic != null)
                .Select(x => x.targetGraphic).ToHashSet();
            var excluded = PsdPrefabSyncSnapshotReader.ReplacedLayers(plan);
            var images = PsdTextPrefabExport.GetImageLayerIds(plan).ToHashSet();
            var planned = plan.Nodes.ToDictionary(node => node.Id);
            string blockedReason = null;
            try { CheckTarget(target); }
            catch (InvalidOperationException error) { blockedReason = error.Message; }
            foreach (var pair in version.Entries)
            {
                if (!images.Contains(pair.LayerId) || !planned.TryGetValue(pair.LayerId, out var node)) continue;
                var raw = document.Find(pair.LayerId);
                if (raw == null || raw.SourceKind == PsdLayerKind.Text || (raw.IsGroup && !raw.Flatten)) continue;
                var transform = target.Find(pair.FileId);
                if (transform != null) seen.Add(pair.FileId);
                var image = PsdPrefabSyncPatcher.DirectImage(transform);
                var original = resolve(raw.SpriteId);
                Sprite sprite = image == null ? null : image.sprite;
                Status state = Status.Blocked;
                string reason;
                long componentId = 0;
                if (image != null)
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(image, out _, out componentId);
                string observed = transform == null ? node.Name : node.Name + " → " + HierarchyPath(transform);
                if (excluded.Contains(pair.LayerId) || !target.InContent(pair.FileId) || image == null || componentId == 0)
                    reason = "未配对、超出审核范围、复用节点、嵌套 Prefab 或非标准 Image。";
                else if (!Same(sprite, original) || original == null ||
                    !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(original, out string owner, out long fileId) ||
                    owner != document.AssetGuid || fileId == 0 || node.SpriteId != raw.SpriteId)
                {
                    if (Same(sprite, PsdImageLibrary.FindRegisteredSprite(options, document.AssetGuid, pair.LayerId)))
                    { state = Status.CurrentPng; reason = "当前引用与该 PSD 图层登记的受管 PNG 一致。"; }
                    else { state = Status.Manual; reason = "当前引用不是此图层原始 PSD Sprite；保持原样。"; }
                }
                else if (blockedReason != null) reason = blockedReason;
                else if ((reason = RenderingBlock(image, sprite, mutableGraphic.Contains(image), options, pair.LayerId)) == null)
                {
                    var settings = options.NodeSettings.Get(pair.LayerId);
                    string parent = node.ParentId.HasValue && planned.TryGetValue(node.ParentId.Value, out var container) ? container.Name : "";
                    string name = string.IsNullOrWhiteSpace(settings.ResourceName) ? PsdImageNameRules.Suggest(node.Name, parent) : settings.ResourceName;
                    if (settings.VisualReuse == null && !PsdImageNameRules.Validate(name, out var error))
                        reason = "请先完成图片命名：" + error;
                    else { state = Status.Eligible; reason = "只切换此 Image 的 Sprite 引用；确认时还会核对 PNG 几何。"; }
                }
                rows.Add(new Row(pair.LayerId, pair.FileId, componentId, observed, state, reason, sprite));
            }
            // 未配对的源图不猜名字或外观；明确列出为何不能一起切换。
            foreach (var image in target.Root.GetComponentsInChildren<Image>(true))
            {
                long id = target.FileId(image.transform);
                if (seen.Contains(id) || image.sprite == null || AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(image.sprite)) != document.AssetGuid) continue;
                rows.Add(new Row(0, id, 0, HierarchyPath(image.transform), Status.Blocked, "仍引用当前 PSD，但没有可用的已审核图片配对。", image.sprite));
            }
            target.EnsureUnchanged();
            return new Preview(target, rows.ToArray(), blockedReason);
        }

        internal static Result Apply(Preview preview, IEnumerable<int> selectedLayers, Func<Preview> inspectCurrent,
            PsdPrefabPlan plan, PsdImageExportOptions options, Func<string, Sprite> resolve, Func<bool> isCurrent,
            Func<string, float, bool> cancel = null)
        {
            var selected = selectedLayers.ToHashSet();
            if (selected.Count == 0) return new Result(0, "没有选中的图片，未写入。", Dependencies(preview.Target.Path));
            var initial = preview.Rows.Where(row => row.State == Status.Eligible && selected.Contains(row.Layer)).ToDictionary(row => row.Layer);
            if (initial.Count != selected.Count) throw new InvalidOperationException("选择包含不可切换的图片，请重新预览。");
            void Revalidate()
            {
                if (!isCurrent()) throw new InvalidOperationException("PSD、配对、工作台或图片设置已变化，请重新预览。");
                CheckTarget(preview.Target);
            }
            Revalidate();
            var current = inspectCurrent();
            if (current.Target.Guid != preview.Target.Guid || current.Target.Path != preview.Target.Path ||
                current.Target.Identities != preview.Target.Identities)
                throw new InvalidOperationException("主 Prefab 身份已变化，请重新预览。");
            foreach (var row in current.Rows.Where(row => selected.Contains(row.Layer)))
                if (!initial.TryGetValue(row.Layer, out var before) || row.State != Status.Eligible || row.Node != before.Node ||
                    row.Component != before.Component || !Same(row.Original, before.Original))
                    throw new InvalidOperationException("已选图片的配对、引用或可切换性已变化，请重新预览。");
            if (current.Rows.Count(row => selected.Contains(row.Layer)) != selected.Count)
                throw new InvalidOperationException("部分已选配对已失效，请重新预览。");
            var pngOptions = options.Snapshot();
            pngOptions.UsePng = true; // 显式迁移命令，不改变已保存的默认导出方式。
            var replacements = new List<PsdPrefabSyncPatcher.SpriteReferenceChange>();
            string summary;
            using (var png = PsdImageExportSession.PrepareForPrefabMigration(plan, resolve, pngOptions, selected, () =>
                   { Revalidate(); return true; }, cancel))
            {
                foreach (var row in initial.Values)
                {
                    if (!png.Assets.TryGetValue(row.Layer, out var asset) || asset.Sprite == null || asset.IsSliced ||
                        !asset.AssetPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !SameGeometry(row.Original, asset.Sprite))
                        throw new InvalidOperationException("PNG 与原 Sprite 的几何或渲染方式不兼容，未切换：" + row.Name);
                    replacements.Add(new PsdPrefabSyncPatcher.SpriteReferenceChange(row.Node, row.Component, row.Original, asset.Sprite));
                }
                Revalidate();
                png.Complete(); // 先持久化 PNG 和索引，再写入引用；中断不会产生指向未提交图片的引用。
                summary = png.Summary;
                bool pngVerified = false;
                try
                {
                    foreach (var row in initial.Values)
                    {
                        var actual = PsdImageLibrary.FindRegisteredSprite(pngOptions, plan.AssetGuid, row.Layer);
                        var expected = png.Assets[row.Layer].Sprite;
                        if (!Same(actual, expected) || !SameGeometry(row.Original, actual))
                            throw new InvalidOperationException("索引提交后 PNG 的身份、签名或导入结果已变化：" + row.Name);
                    }
                    pngVerified = true;
                    Revalidate();
                    PsdPrefabSyncPatcher.ApplySpriteReferences(preview.Target, replacements, () =>
                        isCurrent() && PrefabStageUtility.GetCurrentPrefabStage() == null);
                }
                catch (Exception failure)
                {
                    bool unchanged;
                    try { preview.Target.EnsureUnchanged(); unchanged = true; }
                    catch (Exception) { unchanged = false; }
                    string pngState = pngVerified ? "PNG 已就绪" : "PNG 索引已提交，但部分输出未通过重读";
                    throw new InvalidOperationException((unchanged
                        ? pngState + "，Prefab 未切换。可重新预览后重试。"
                        : pngState + "，但无法确认 Prefab 保持原样；请检查文件与版本控制，不要直接重试。") +
                        "\n" + failure.Message, failure);
                }
            }
            try { return new Result(replacements.Count, summary, Dependencies(preview.Target.Path)); }
            catch (Exception error) { return new Result(replacements.Count, summary + "\n无法核实剩余 PSD 依赖：" + error.Message, null); }
        }

        private static void CheckTarget(PrefabSyncAssetSnapshot target)
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                throw new InvalidOperationException("请先退出 Prefab 模式，再切换图片引用。");
            PsdPrefabSyncPatcher.CheckSpriteWriteTarget(target);
        }

        private static string RenderingBlock(Image image, Sprite sprite, bool spriteSwap, PsdImageExportOptions options, int id)
        {
            if (image.type != Image.Type.Simple || image.useSpriteMesh || image.overrideSprite != sprite || image.alphaHitTestMinimumThreshold > 0 ||
                image.material != image.defaultMaterial || image.GetComponent<Mask>() != null)
                return "仅支持默认材质、无网格/覆写/Sprite 蒙版/透明命中测试的 Simple Image。";
            if (spriteSwap) return "有 Selectable 通过 Sprite Swap 控制此 Image。";
            if (image.GetComponent<ContentSizeFitter>() != null || image.GetComponent<AspectRatioFitter>() != null ||
                image.transform.parent != null && image.transform.parent.GetComponent<LayoutGroup>() != null &&
                !(image.GetComponent<LayoutElement>()?.ignoreLayout ?? false) ||
                image.GetComponentInParent<Animator>(true) != null || image.GetComponentInParent<Animation>(true) != null)
                return "尺寸受布局或动画控制，保留现有引用。";
            if (!CompatibleTexture(sprite))
                return "原纹理不是无 Mipmap 的双线性 sRGB 图片，切换会改变采样。若确认要调整，请先在 PSD 导入设置中处理，再重新预览。";
            if (sprite.packed || sprite.pixelsPerUnit <= 0f || sprite.border != Vector4.zero ||
                (sprite.pivot - sprite.rect.size * 0.5f).sqrMagnitude > 0.000001f ||
                DataUtility.GetPadding(sprite) != Vector4.zero)
                return "原 Sprite 存在装箱、非居中轴心、边框或裁剪，当前 PNG 规格无法保证显示一致。";
            var mode = options.NodeSettings.Get(id).NineSliceMode;
            if (mode == PsdImageNineSliceMode.Manual || mode == PsdImageNineSliceMode.Automatic ||
                mode == PsdImageNineSliceMode.Inherit && options.AutoNineSlice)
                return "此图层启用了九宫格处理；请先在图片设置中关闭后重新预览。";
            return null;
        }

        private static bool CompatibleTexture(Sprite sprite) => sprite.texture != null &&
            sprite.texture.filterMode == FilterMode.Bilinear && sprite.texture.mipmapCount == 1 && sprite.texture.isDataSRGB;

        private static bool SameGeometry(Sprite original, Sprite replacement) => !replacement.packed &&
            CompatibleTexture(original) && CompatibleTexture(replacement) &&
            // PSD Mosaic 可能被统一缩小，PPU 也同比缩小；保持的是 Image 的逻辑原生尺寸和相对轴心。
            (original.rect.size / original.pixelsPerUnit - replacement.rect.size / replacement.pixelsPerUnit).sqrMagnitude < 0.00000001f &&
            (original.pivot / original.pixelsPerUnit - replacement.pivot / replacement.pixelsPerUnit).sqrMagnitude < 0.00000001f &&
            original.border == Vector4.zero && replacement.border == Vector4.zero &&
            DataUtility.GetPadding(original) == Vector4.zero && DataUtility.GetPadding(replacement) == Vector4.zero;

        private static bool Same(Sprite a, Sprite b) => a != null && b != null &&
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(a, out string guidA, out long fileA) &&
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(b, out string guidB, out long fileB) && fileA != 0 && fileA == fileB && guidA == guidB;

        private static string HierarchyPath(Transform node) => node.parent == null ? node.name : HierarchyPath(node.parent) + "/" + node.name;

        private static string[] Dependencies(string path) => AssetDatabase.GetDependencies(path, true)
            .Where(asset => string.Equals(Path.GetExtension(asset), ".psd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetExtension(asset), ".psb", StringComparison.OrdinalIgnoreCase))
            .OrderBy(asset => asset, StringComparer.Ordinal).ToArray();
    }
}
