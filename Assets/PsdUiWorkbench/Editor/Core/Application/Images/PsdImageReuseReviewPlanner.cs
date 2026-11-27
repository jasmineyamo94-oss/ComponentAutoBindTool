using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public static class PsdImageReuseReviewPlanner
    {
        public static PsdImageReuseReviewPlan Build(IEnumerable<PsdImageReviewImage> images,
            IEnumerable<PsdImageReviewComparison> comparisons, PsdImageExportOptions options, IEnumerable<int> targetIds,
            IEnumerable<PsdImageReuseReviewDecision> draftReferences = null)
        {
            if (images == null) throw new ArgumentNullException(nameof(images));
            if (options == null) throw new ArgumentNullException(nameof(options));
            var byId = new SortedDictionary<int, PsdImageReviewImage>();
            foreach (var image in images)
            {
                if (image == null) throw new ArgumentException("待审核图片不能为空。", nameof(images));
                if (byId.ContainsKey(image.Id)) throw new ArgumentException("待审核图片 ID 重复。", nameof(images));
                byId.Add(image.Id, image);
            }
            var targets = new SortedSet<int>(targetIds ?? byId.Keys);
            if (targets.Any(id => !byId.ContainsKey(id)))
                throw new ArgumentException("导出目标没有对应的图片描述。", nameof(targetIds));
            var edges = byId.Keys.ToDictionary(id => id, id => new HashSet<int>());
            var needsReview = new HashSet<int>();
            var lookup = new Dictionary<long, PsdImageSimilarityResult>();
            var localRejections = new Dictionary<int, PsdImageSimilarityResult>();
            var settings = options.NodeSettings ?? new PsdImageExportState();

            // 同名必须审核，不能因为算法认为不像而漏掉输出路径冲突。
            foreach (var bucket in byId.Values.Where(image => !string.IsNullOrWhiteSpace(image.ResourceName))
                .GroupBy(image => image.ResourceName, StringComparer.OrdinalIgnoreCase))
            {
                var members = bucket.ToArray();
                foreach (var image in members.Skip(1))
                {
                    Connect(edges, members[0].Id, image.Id);
                    needsReview.Add(image.Id);
                }
            }

            foreach (var comparison in comparisons ?? Enumerable.Empty<PsdImageReviewComparison>())
            {
                if (comparison == null || comparison.FirstId == comparison.SecondId ||
                    !byId.ContainsKey(comparison.FirstId) || !byId.ContainsKey(comparison.SecondId))
                    throw new ArgumentException("图片比较必须引用两个存在且不同的图片 ID。", nameof(comparisons));
                long key = PsdImageReuseReviewPlan.PairKey(comparison.FirstId, comparison.SecondId);
                if (lookup.ContainsKey(key)) throw new ArgumentException("同一对图片不能提供重复比较。", nameof(comparisons));
                lookup.Add(key, comparison.Result);
                var first = byId[comparison.FirstId];
                var second = byId[comparison.SecondId];
                bool sameName = !string.IsNullOrWhiteSpace(first.ResourceName) &&
                    string.Equals(first.ResourceName, second.ResourceName, StringComparison.OrdinalIgnoreCase);
                if ((!sameName && !(targets.Contains(first.Id) && targets.Contains(second.Id))) ||
                    !first.Compatible(second) || !comparison.Result.Compatible || !comparison.Result.IsCandidate) continue;
                Connect(edges, first.Id, second.Id);
                needsReview.Add(first.Id);
                if (!comparison.Result.SuggestReuse)
                {
                    if (!localRejections.TryGetValue(first.Id, out var firstRejection) ||
                        comparison.Result.MaximumBlockMeanAbsoluteError > firstRejection.MaximumBlockMeanAbsoluteError)
                        localRejections[first.Id] = comparison.Result;
                    if (!localRejections.TryGetValue(second.Id, out var secondRejection) ||
                        comparison.Result.MaximumBlockMeanAbsoluteError > secondRejection.MaximumBlockMeanAbsoluteError)
                        localRejections[second.Id] = comparison.Result;
                }
            }

            // 历史关系无条件展示，包括缺失来源、指纹失效或不再相似的单节点关系。
            foreach (var pair in settings.Nodes.Where(pair => pair.Value.VisualReuse != null))
            {
                if (!byId.ContainsKey(pair.Key)) continue;
                needsReview.Add(pair.Key);
                var reuse = pair.Value.VisualReuse;
                if (!reuse.IsAsset && byId.ContainsKey(reuse.SourceId)) Connect(edges, pair.Key, reuse.SourceId);
            }

            // 未保存的明确引用只保留审核依赖边，不能扩大实际导出范围或提前生成 VisualReuse。
            foreach (var reference in draftReferences ?? Enumerable.Empty<PsdImageReuseReviewDecision>())
            {
                if (reference == null || !reference.SourceId.HasValue || !byId.ContainsKey(reference.NodeId)) continue;
                needsReview.Add(reference.NodeId);
                if (byId.ContainsKey(reference.SourceId.Value)) Connect(edges, reference.NodeId, reference.SourceId.Value);
            }

            var groups = new List<PsdImageReuseReviewGroup>();
            var visited = new HashSet<int>();
            foreach (int id in byId.Keys)
            {
                if (!visited.Add(id)) continue;
                var component = new SortedSet<int>();
                var pending = new Queue<int>();
                pending.Enqueue(id);
                while (pending.Count != 0)
                {
                    int current = pending.Dequeue();
                    component.Add(current);
                    foreach (int neighbor in edges[current])
                        if (visited.Add(neighbor)) pending.Enqueue(neighbor);
                }
                if (!component.Any(needsReview.Contains)) continue;
                int? source = null;
                if (component.Count > 1)
                {
                    var recommendations = component.Where(candidate => settings.Get(candidate).VisualReuse == null &&
                        component.All(member => member == candidate || DirectlyRecommended(byId[member], byId[candidate], lookup)))
                        .Select(candidate => ScoreSource(candidate, component, targets, byId, lookup))
                        .OrderBy(candidate => candidate.MeanError)
                        .ThenBy(candidate => candidate.Id);
                    source = recommendations.Select(candidate => (int?)candidate.Id).FirstOrDefault();
                }
                string membersKey = string.Join(",", component.Select(member => member.ToString(CultureInfo.InvariantCulture)));
                bool historical = component.Any(member => settings.Get(member).VisualReuse != null);
                string summary = component.Count.ToString(CultureInfo.InvariantCulture) + " 张图片。" +
                    (historical ? HistorySummary(component, byId, settings) : "包含相似候选或同名资源冲突。") +
                    (source.HasValue
                        ? (PsdImageNameRules.Validate(ResourceName(byId[source.Value], settings.Get(source.Value)), out _)
                            ? "已为所有成员逐一验证建议来源；尚未应用。"
                            : "建议复用，源图待命名；请在保存或导出前填写合法资源名。")
                        : "没有可直接匹配所有成员的安全来源，默认独立。");
                if (!source.HasValue)
                {
                    PsdImageSimilarityResult localRejection = null;
                    foreach (int member in component)
                    {
                        if (!localRejections.TryGetValue(member, out var metric)) continue;
                        if (localRejection == null ||
                            metric.MaximumBlockMeanAbsoluteError > localRejection.MaximumBlockMeanAbsoluteError)
                            localRejection = metric;
                    }
                    if (localRejection != null) summary += " " + localRejection.Summary;
                }
                groups.Add(new PsdImageReuseReviewGroup("image-review:" + membersKey, component, source,
                    source.HasValue ? PsdImageReuseReviewAction.Reuse : PsdImageReuseReviewAction.Separate, summary));
            }
            return new PsdImageReuseReviewPlan(byId, groups, targets, lookup);
        }

        public static PsdImageExportState Apply(PsdImageReuseReviewPlan plan, PsdImageExportOptions options,
            IEnumerable<PsdImageReuseReviewDecision> decisions, IReadOnlyDictionary<int, string> resourceNames = null)
            => Apply(plan, options, decisions, resourceNames, null);

        // 候选证明由本轮分析提供；旧窗口没有证明时只能显式清除特殊选择，不能默许旧记录。
        public static PsdImageExportState Apply(PsdImageReuseReviewPlan plan, PsdImageExportOptions options,
            IEnumerable<PsdImageReuseReviewDecision> decisions, IReadOnlyDictionary<int, string> resourceNames,
            IEnumerable<PsdImageReuseCandidate> candidates,
            IReadOnlyDictionary<int, PsdImageVisualReuse> specialChoices = null)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (decisions == null) throw new ArgumentNullException(nameof(decisions));
            var reviewed = new HashSet<int>(plan.Groups.SelectMany(group => group.MemberIds));
            var verifiedCandidates = (candidates ?? Enumerable.Empty<PsdImageReuseCandidate>()).ToArray();
            if (verifiedCandidates.Any(candidate => candidate == null))
                throw new ArgumentException("复用候选不能为空。", nameof(candidates));
            reviewed.UnionWith(verifiedCandidates.Where(candidate => plan.Images.ContainsKey(candidate.TargetId))
                .Select(candidate => candidate.TargetId));
            if (specialChoices != null) reviewed.UnionWith(specialChoices.Keys);
            if (reviewed.Any(id => !plan.Images.ContainsKey(id)))
                throw new InvalidOperationException("审核决定引用了不存在的图片。");
            var choices = new Dictionary<int, PsdImageReuseReviewDecision>();
            foreach (var decision in decisions)
            {
                if (decision == null || !reviewed.Contains(decision.NodeId) || choices.ContainsKey(decision.NodeId))
                    throw new InvalidOperationException("审核决定必须为每个审核成员恰好提供一次，不能包含其他节点。");
                choices.Add(decision.NodeId, decision);
            }
            if (choices.Count != reviewed.Count)
                throw new InvalidOperationException("尚有审核成员没有明确决定，未应用任何修改。");

            var original = options.NodeSettings ?? new PsdImageExportState();
            var nodes = original.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
            foreach (var decision in choices.Values)
            {
                var before = original.Get(decision.NodeId);
                PsdImageVisualReuse reuse = null;
                if (specialChoices != null && specialChoices.TryGetValue(decision.NodeId, out var special))
                {
                    if (special == null || !special.IsSpecial)
                        throw new InvalidOperationException("特殊复用选择必须指定资源或九宫格来源。");
                    reuse = special;
                }
                else if (before.VisualReuse != null && before.VisualReuse.IsSpecial && !decision.ReplaceSpecial)
                    reuse = before.VisualReuse;
                else if (decision.SourceId.HasValue)
                {
                    int sourceId = decision.SourceId.Value;
                    if (sourceId == decision.NodeId || !plan.Images.TryGetValue(sourceId, out var source))
                        throw new InvalidOperationException("复用来源缺失或指向自身，未应用任何修改。");
                    var target = plan.Images[decision.NodeId];
                    if (!target.Compatible(source))
                        throw new InvalidOperationException("原始尺寸、处理后尺寸、九宫格边界或渲染方式不同，不能复用。");
                    reuse = new PsdImageVisualReuse(sourceId, source.Fingerprint, target.Fingerprint);
                }
                // 逻辑资源名、模式和手动边界保持目标自己的值，绝不拷贝来源名称。
                nodes[decision.NodeId] = new PsdImageNodeSettings(before.ResourceName, before.NineSliceMode, before.Border, reuse);
            }
            foreach (var pair in resourceNames ?? new Dictionary<int, string>())
            {
                if (!plan.Images.ContainsKey(pair.Key)) throw new InvalidOperationException("资源名覆盖引用了不存在的图片。");
                if (!PsdImageNameRules.Validate(pair.Value, out string error)) throw new InvalidOperationException(error);
                var before = nodes.TryGetValue(pair.Key, out var existing) ? existing : original.Get(pair.Key);
                nodes[pair.Key] = new PsdImageNodeSettings(pair.Value, before.NineSliceMode, before.Border, before.VisualReuse);
            }

            var participants = new HashSet<int>(reviewed);
            participants.UnionWith(plan.TargetIds);
            if (resourceNames != null) participants.UnionWith(resourceNames.Keys);
            ValidateReferences(plan, nodes, participants, verifiedCandidates);
            var effectiveNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (int id in participants.OrderBy(value => value))
            {
                var configured = nodes.TryGetValue(id, out var configuredNode) ? configuredNode : null;
                // 资源来源不导出本地资源名，也不能与不相关节点制造同名冲突。
                if (configured?.VisualReuse?.IsAsset == true) continue;
                int effectiveId = configured?.VisualReuse != null ? configured.VisualReuse.SourceId : id;
                var image = plan.Images[effectiveId];
                string name = nodes.TryGetValue(effectiveId, out var setting) && !string.IsNullOrWhiteSpace(setting.ResourceName)
                    ? setting.ResourceName : image.ResourceName;
                if (!PsdImageNameRules.Validate(name, out string error))
                    throw new InvalidOperationException("图片 " + effectiveId.ToString(CultureInfo.InvariantCulture) + "：" + error);
                if (effectiveNames.TryGetValue(name, out int existingId) && existingId != effectiveId)
                    throw new InvalidOperationException("相同资源名对应不同图片，请复用同一来源或明确修改资源名：" + name);
                effectiveNames[name] = effectiveId;
            }
            // 完成全部校验之后才返回新状态；输入及任何外部对象始终不变。
            return new PsdImageExportState(nodes);
        }

        private static void ValidateReferences(PsdImageReuseReviewPlan plan, IReadOnlyDictionary<int, PsdImageNodeSettings> nodes,
            IEnumerable<int> participants, IReadOnlyList<PsdImageReuseCandidate> candidates)
        {
            // 仅遍历引用 ID 构造正反向闭包；闭包外的旧配置不需要图片描述，也不参与校验。
            var references = new Dictionary<int, HashSet<int>>();
            foreach (var pair in nodes)
            {
                if (pair.Value.VisualReuse == null || pair.Value.VisualReuse.IsAsset) continue;
                int sourceId = pair.Value.VisualReuse.SourceId;
                if (!references.ContainsKey(pair.Key)) references.Add(pair.Key, new HashSet<int>());
                if (!references.ContainsKey(sourceId)) references.Add(sourceId, new HashSet<int>());
                Connect(references, pair.Key, sourceId);
            }
            var connected = new HashSet<int>(participants);
            var pending = new Queue<int>(connected);
            while (pending.Count != 0)
            {
                int id = pending.Dequeue();
                if (!references.TryGetValue(id, out var neighbors)) continue;
                foreach (int neighbor in neighbors)
                    if (connected.Add(neighbor)) pending.Enqueue(neighbor);
            }
            var slicedSourceBorders = new Dictionary<int, PsdImageBorder>();
            foreach (var pair in nodes.Where(pair => connected.Contains(pair.Key)))
            {
                var reuse = pair.Value.VisualReuse;
                if (reuse == null) continue;
                if (!plan.Images.TryGetValue(pair.Key, out var target))
                    throw new InvalidOperationException("已有复用关系的目标缺失，请先清除该关系。");
                if (reuse.IsSpecial && !candidates.Any(candidate => CandidateMatches(candidate, pair.Key, reuse)))
                    throw new InvalidOperationException("特殊复用来源未通过本轮分析，请重新选择或清除该关系。");
                if (reuse.TargetFingerprint != target.Fingerprint)
                    throw new InvalidOperationException("已有复用关系的目标指纹已失效，请重新审核或清除该关系。");
                if (reuse.IsAsset) continue;
                if (reuse.SourceId == pair.Key || !plan.Images.TryGetValue(reuse.SourceId, out var source))
                    throw new InvalidOperationException("已有复用关系包含缺失图片或自身引用，请先清除该关系。");
                if (nodes.TryGetValue(reuse.SourceId, out var sourceSettings) && sourceSettings.VisualReuse != null)
                    throw new InvalidOperationException("复用来源不能再次复用其他图片，禁止引用链和循环引用。");
                if (reuse.IsSlicedReuse)
                {
                    if ((long)reuse.ReuseBorder.Left + reuse.ReuseBorder.Right >= source.ExportWidth ||
                        (long)reuse.ReuseBorder.Bottom + reuse.ReuseBorder.Top >= source.ExportHeight)
                        throw new InvalidOperationException("九宫格复用边界超出来源的处理后尺寸。");
                    if (slicedSourceBorders.TryGetValue(reuse.SourceId, out var prior) && !prior.Equals(reuse.ReuseBorder))
                        throw new InvalidOperationException("同一源图不能使用不同的九宫格 Border。请为源图设置统一边界或选择另一来源。");
                    slicedSourceBorders[reuse.SourceId] = reuse.ReuseBorder;
                }
                else if (!target.Compatible(source))
                    throw new InvalidOperationException("已有复用关系的尺寸、九宫格边界或渲染方式不兼容。");
                if (reuse.SourceFingerprint != source.Fingerprint)
                    throw new InvalidOperationException("已有复用关系的指纹已失效，请重新审核或清除该关系。");
            }
        }

        internal static bool CandidateMatches(PsdImageReuseCandidate candidate, int id, PsdImageVisualReuse reuse) =>
            candidate != null && candidate.TargetId == id && candidate.Reuse.Equals(reuse) &&
            candidate.Similarity.Compatible && candidate.Similarity.IsCandidate && !candidate.RequiresBorderUpgrade;

        private static void Connect(IDictionary<int, HashSet<int>> edges, int first, int second)
        {
            if (first == second) return;
            edges[first].Add(second);
            edges[second].Add(first);
        }

        private static bool DirectlyRecommended(PsdImageReviewImage target, PsdImageReviewImage source,
            IReadOnlyDictionary<long, PsdImageSimilarityResult> comparisons)
        {
            if (!target.Compatible(source)) return false;
            return comparisons.TryGetValue(PsdImageReuseReviewPlan.PairKey(target.Id, source.Id), out var comparison) &&
                comparison.Compatible && comparison.SuggestReuse;
        }

        private sealed class SourceRecommendation
        {
            public int Id;
            public double MeanError;
        }

        private static SourceRecommendation ScoreSource(int sourceId, IEnumerable<int> members, ISet<int> targetIds,
            IReadOnlyDictionary<int, PsdImageReviewImage> images, IReadOnlyDictionary<long, PsdImageSimilarityResult> comparisons)
        {
            var score = new SourceRecommendation { Id = sourceId };
            int[] targets = members.Where(targetIds.Contains).ToArray();
            if (targets.Length == 0) targets = members.ToArray();
            foreach (int targetId in targets)
            {
                if (targetId == sourceId) continue;
                var comparison = comparisons[PsdImageReuseReviewPlan.PairKey(targetId, sourceId)];
                score.MeanError += comparison.PerceptualMeanAbsoluteError;
            }
            return score;
        }

        private static string ResourceName(PsdImageReviewImage image, PsdImageNodeSettings settings) =>
            string.IsNullOrWhiteSpace(settings.ResourceName) ? image.ResourceName : settings.ResourceName;

        private static string HistorySummary(IEnumerable<int> members, IReadOnlyDictionary<int, PsdImageReviewImage> images,
            PsdImageExportState settings)
        {
            var descriptions = new List<string>();
            foreach (int member in members)
            {
                var reuse = settings.Get(member).VisualReuse;
                if (reuse == null) continue;
                string status;
                if (reuse.IsAsset)
                {
                    descriptions.Add(member.ToString(CultureInfo.InvariantCulture) + "→资源 " +
                        reuse.SourceAssetGuid + "（须重新验证资源与导入签名）");
                    continue;
                }
                if (!images.TryGetValue(reuse.SourceId, out var source)) status = "来源缺失";
                else if (member == reuse.SourceId) status = "自身引用";
                else if (settings.Get(reuse.SourceId).VisualReuse != null) status = "存在引用链或循环";
                else if (!reuse.IsSlicedReuse && !images[member].Compatible(source)) status = "处理方式或尺寸不兼容";
                else if (reuse.SourceFingerprint != source.Fingerprint || reuse.TargetFingerprint != images[member].Fingerprint)
                    status = "指纹已失效";
                else status = "须重新确认";
                descriptions.Add(member.ToString(CultureInfo.InvariantCulture) + "→" +
                    reuse.SourceId.ToString(CultureInfo.InvariantCulture) + "（" + status + "）");
            }
            return "历史关系：" + string.Join("；", descriptions) + "。";
        }

    }
}
