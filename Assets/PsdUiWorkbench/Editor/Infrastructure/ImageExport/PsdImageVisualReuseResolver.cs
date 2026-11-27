using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Infrastructure
{
    // 只有人工确认才替换资源；内容指纹仅校验确认是否因图片变化而失效。
    internal static class PsdImageVisualReuseResolver
    {
        internal static IReadOnlyList<PsdPrefabNode> IncludeSources(IReadOnlyList<PsdPrefabNode> targets,
            IEnumerable<PsdPrefabNode> planNodes, PsdImageExportOptions options)
        {
            var byId = planNodes.ToDictionary(node => node.Id);
            var included = targets.ToDictionary(node => node.Id);
            var result = targets.ToList();
            foreach (var target in targets)
            {
                var choice = options.NodeSettings.Get(target.Id).VisualReuse;
                if (choice == null) continue;
                if (!options.Deduplicate)
                    throw new InvalidOperationException("存在人工确认的图片复用，请开启图片去重，或先取消这些复用记录。");
                if (choice.IsAsset) continue;
                if (choice.SourceId == target.Id)
                    throw new InvalidOperationException($"图片不能引用自身（ID {target.Id}），请重新复核。");
                if (byId.TryGetValue(choice.SourceId, out var placeholder) && placeholder.IsImagePlaceholder)
                    throw new InvalidOperationException($"图片「{target.Name}」（ID {target.Id}）的复用源「{placeholder.Name}」（ID {placeholder.Id}）已设为 Image 占位，请取消复用或更换来源。");
                if (!byId.TryGetValue(choice.SourceId, out var source) || !source.RequiresSprite)
                    throw new InvalidOperationException($"图片复用源已不存在或不再导出（ID {choice.SourceId}），请取消复用或重新指定。");
                if (options.NodeSettings.Get(source.Id).VisualReuse != null)
                    throw new InvalidOperationException("图片复用不支持链式或循环引用，请直接选择独立源图。");
                if (!choice.IsSlicedReuse && (target.Bounds.Width != source.Bounds.Width || target.Bounds.Height != source.Bounds.Height))
                    throw new InvalidOperationException($"图片复用的原始尺寸不同（ID {target.Id} 与 {source.Id}），请重新复核；不会自动缩放。");
                if (included.ContainsKey(source.Id)) continue;
                included.Add(source.Id, source);
                result.Add(source);
            }
            return result;
        }

        internal static List<PsdImageRequest> Apply(IReadOnlyList<PsdImageRequest> decoded,
            IEnumerable<int> targetIds, PsdImageExportOptions options, ICollection<string> diagnostics)
        {
            var byId = decoded.ToDictionary(request => request.Node.Id);
            var originals = decoded.ToDictionary(request => request.Node.Id, request => request.Result);
            var fingerprints = decoded.ToDictionary(request => request.Node.Id, request => request.Fingerprint);
            var result = targetIds.Select(id => byId[id]).ToList();
            var slicedSources = new Dictionary<int, PsdImageBorder>();
            foreach (var target in result)
            {
                var choice = options.NodeSettings.Get(target.Node.Id).VisualReuse;
                target.Choice = choice;
                if (choice == null) continue;
                if (!string.Equals(choice.TargetFingerprint, fingerprints[target.Node.Id], StringComparison.Ordinal))
                    throw new InvalidOperationException($"图片复用确认已失效（ID {target.Node.Id}）：目标图片或处理设置已变化，请重新复核。");
                if (choice.IsAsset) continue;
                var source = byId[choice.SourceId];
                var sourceResult = originals[source.Node.Id];
                if (!string.Equals(choice.SourceFingerprint, fingerprints[source.Node.Id], StringComparison.Ordinal))
                    throw new InvalidOperationException($"图片复用确认已失效（ID {target.Node.Id} → {source.Node.Id}）：源图或处理设置已变化，请重新复核。");
                if (choice.IsSlicedReuse)
                {
                    var border = choice.ReuseBorder;
                    ValidateSliced(sourceResult.Pixels, sourceResult.Border, border,
                        (int)Math.Ceiling(target.Node.Bounds.Width), (int)Math.Ceiling(target.Node.Bounds.Height));
                    if (slicedSources.TryGetValue(source.Node.Id, out var existing) && !existing.Equals(border))
                        throw new InvalidOperationException("同一源图片存在不一致的九宫格复用边界，请重新复核。");
                    slicedSources[source.Node.Id] = border;
                    target.RenderSliced = true;
                }
                else if (originals[target.Node.Id].Pixels.Width != sourceResult.Pixels.Width ||
                    originals[target.Node.Id].Pixels.Height != sourceResult.Pixels.Height ||
                    originals[target.Node.Id].IsSliced != sourceResult.IsSliced ||
                    !originals[target.Node.Id].Border.Equals(sourceResult.Border))
                    throw new InvalidOperationException($"图片复用的 PNG 尺寸、Border 或渲染模式不同（ID {target.Node.Id} 与 {source.Node.Id}），不能共用。");
                target.Name = source.Name;
                target.Result = sourceResult;
                target.Fingerprint = fingerprints[source.Node.Id];
                diagnostics.Add($"人工确认复用：{target.Node.Name}（ID {target.Node.Id}）采用 {source.Node.Name}（ID {source.Node.Id}）的图片；布局保持独立。");
            }
            foreach (var pair in slicedSources)
            {
                var original = originals[pair.Key];
                var physical = new PsdImageNineSliceResult(original.Pixels, pair.Value, true, "", original.OriginalPixelCount);
                foreach (var participant in result.Where(request => request.SourceId == pair.Key && request.Choice?.IsAsset != true))
                {
                    // 物理 Sprite 共用 Border；未选择九宫格的既有源与普通消费者仍按 Simple 绘制。
                    participant.RenderSliced = participant.RenderSliced ?? original.IsSliced;
                    if (!original.IsSliced) participant.SimpleSourceFingerprint = fingerprints[pair.Key];
                    participant.Result = physical;
                    participant.Fingerprint = PsdImageFingerprint.Compute(physical.Pixels, physical.Border, true);
                }
            }
            return result;
        }

        internal static void ValidateSliced(PsdImagePixels pixels, PsdImageBorder actual, PsdImageBorder border,
            int targetWidth, int targetHeight)
        {
            if (border.IsZero || (!actual.IsZero && !actual.Equals(border)) ||
                (long)border.Left + border.Right >= pixels.Width || (long)border.Bottom + border.Top >= pixels.Height ||
                (long)border.Left + border.Right >= targetWidth || (long)border.Bottom + border.Top >= targetHeight)
                throw new InvalidOperationException("图片复用的 Border 与现有 Sprite 或目标原始几何不兼容，请重新复核。");
        }
    }
}
