using System;
using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    // 候选决策与已保存节点配置分离；只有确认时才生成新的 VisualReuse 状态。
    public sealed class PsdImageReviewDraft
    {
        // 此表只表达旧式本地关系，特殊选择绝不能伪装成节点 ID。
        private readonly Dictionary<int, int?> _sources = new Dictionary<int, int?>();
        private readonly Dictionary<int, PsdImageVisualReuse> _specials = new Dictionary<int, PsdImageVisualReuse>();
        private readonly Dictionary<int, PsdImageReuseCandidate> _defaults = new Dictionary<int, PsdImageReuseCandidate>();
        private readonly HashSet<int> _independent = new HashSet<int>();
        private readonly HashSet<int> _blocked = new HashSet<int>();
        private readonly HashSet<int> _explicit = new HashSet<int>();
        private readonly Dictionary<int, string> _fingerprints = new Dictionary<int, string>();
        private readonly HashSet<int> _reviewed = new HashSet<int>();
        private HashSet<PsdImageReuseCandidate> _candidates = new HashSet<PsdImageReuseCandidate>();
        private PsdImageExportState _settings = new PsdImageExportState();
        private PsdImageReuseReviewPlan _plan;

        public PsdImageReuseReviewPlan Plan => _plan;
        public long RetainedBytes => checked(_fingerprints.Count * 512L + _sources.Count * 64L +
            _specials.Count * 1024L + _defaults.Count * 64L + _candidates.Count * 40L +
            (_independent.Count + _explicit.Count + _blocked.Count + _reviewed.Count) * 32L);
        public void InvalidateAnalysis()
        {
            ClearDefaults();
            _plan = null;
        }
        public bool HasUnresolvedRelationships => _blocked.Count != 0;
        public int? SourceOf(int id) => _sources.TryGetValue(id, out var source) ? source : null;
        public PsdImageVisualReuse SpecialOf(int id) => _specials.TryGetValue(id, out var choice) ? choice : null;
        public PsdImageReuseCandidate DefaultCandidateOf(int id) => _defaults.TryGetValue(id, out var candidate) ? candidate : null;
        public bool IsBlocked(int id) => _blocked.Contains(id);
        public IReadOnlyList<PsdImageReuseReviewDecision> AnalysisDependencies => _sources
            .Where(pair => pair.Value.HasValue)
            .Select(pair => new PsdImageReuseReviewDecision(pair.Key, pair.Value))
            .Concat(_specials.Where(pair => !pair.Value.IsAsset)
                .Select(pair => new PsdImageReuseReviewDecision(pair.Key, pair.Value.SourceId))).ToArray();

        public void ResetUnconfirmedSuggestions(PsdImageExportOptions currentOptions)
        {
            if (currentOptions == null) throw new ArgumentNullException(nameof(currentOptions));
            ClearDefaults();
            var preserved = new HashSet<int>(_explicit);
            preserved.UnionWith(_independent);
            preserved.UnionWith(_specials.Keys);
            preserved.UnionWith(currentOptions.NodeSettings.Nodes
                .Where(pair => pair.Value.VisualReuse != null).Select(pair => pair.Key));
            // 人工关系的独立来源也是决定的一部分，不能被下一轮默认建议改成引用链。
            foreach (int id in preserved.ToArray())
            {
                if (_specials.TryGetValue(id, out var special))
                {
                    if (!special.IsAsset) preserved.Add(special.SourceId);
                }
                else if (_sources.TryGetValue(id, out var source))
                {
                    if (source.HasValue) preserved.Add(source.Value);
                }
                else
                {
                    var history = currentOptions.NodeSettings.Get(id).VisualReuse;
                    if (history != null && !history.IsAsset) preserved.Add(history.SourceId);
                }
            }
            // 只清除隐式默认；已确认关系继续保留原指纹和失效标记。
            foreach (int id in _sources.Keys.Concat(_fingerprints.Keys).Concat(_blocked).Distinct()
                .Where(id => !preserved.Contains(id)).ToArray())
            {
                _sources.Remove(id);
                _fingerprints.Remove(id);
                _blocked.Remove(id);
            }
            InvalidateAnalysis();
        }

        public void Bind(PsdImageReuseReviewPlan plan, PsdImageExportOptions options) => Bind(plan, options, null);

        public void Bind(PsdImageReuseReviewPlan plan, PsdImageExportOptions options,
            IEnumerable<PsdImageReuseCandidate> candidates)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (options == null) throw new ArgumentNullException(nameof(options));
            var supplied = new HashSet<PsdImageReuseCandidate>(candidates ?? Enumerable.Empty<PsdImageReuseCandidate>());
            if (supplied.Any(candidate => candidate == null))
                throw new ArgumentException("复用候选不能为空。", nameof(candidates));
            ClearDefaults();
            _plan = plan;
            _settings = options.NodeSettings ?? new PsdImageExportState();
            _candidates = supplied;
            _reviewed.Clear();
            _reviewed.UnionWith(plan.Groups.SelectMany(group => group.MemberIds));
            _reviewed.UnionWith(supplied.Where(candidate => plan.Images.ContainsKey(candidate.TargetId))
                .Select(candidate => candidate.TargetId));
            foreach (int id in _sources.Keys.Where(id => !_reviewed.Contains(id)).ToArray())
            {
                if (_sources[id].HasValue) _blocked.Add(id);
                else _sources.Remove(id);
            }
            foreach (int id in _specials.Keys.Where(id => !_reviewed.Contains(id))) _blocked.Add(id);

            // 先恢复特殊记录，再保护所有本地关系的独立根，防止组顺序改变关系。
            foreach (int id in _reviewed)
            {
                var history = _settings.Get(id).VisualReuse;
                if (!_explicit.Contains(id) && !_specials.ContainsKey(id) && history?.IsSpecial == true)
                {
                    _sources.Remove(id);
                    _specials[id] = history;
                }
            }
            BindPublicDefaults();
            var roots = _reviewed.Select(id => LocalSourceOf(id)).Where(source => source.HasValue)
                .Select(source => source.Value).Distinct().ToArray();
            foreach (int sourceId in roots)
                if (_reviewed.Contains(sourceId) && !_sources.ContainsKey(sourceId) && !_specials.ContainsKey(sourceId) &&
                    _settings.Get(sourceId).VisualReuse == null)
                    _sources[sourceId] = null;

            foreach (int id in _reviewed)
            {
                if (_specials.TryGetValue(id, out var special))
                {
                    _sources.Remove(id);
                    _fingerprints.Remove(id);
                    if (ValidSpecial(id, special)) _blocked.Remove(id);
                    else _blocked.Add(id);
                    continue;
                }
                if (_defaults.ContainsKey(id)) continue; // 九宫格预选不写入实际关系。
                var history = _settings.Get(id).VisualReuse;
                if (!_sources.ContainsKey(id))
                {
                    var group = plan.Groups.FirstOrDefault(item => item.MemberIds.Contains(id));
                    if (_independent.Contains(id)) _sources[id] = null;
                    else if (history != null && !history.IsSpecial && !_explicit.Contains(id)) _sources[id] = history.SourceId;
                    else
                    {
                        int? recommendation = group?.RecommendedSourceId;
                        _sources[id] = recommendation.HasValue && recommendation.Value != id &&
                            !HasRelationship(recommendation.Value) ? recommendation : null;
                    }
                }
                int? source = _sources[id];
                if (source.HasValue && (!Compatible(id, source.Value) || HasRelationship(source.Value)))
                    _blocked.Add(id);
                if (!_explicit.Contains(id) && history != null && !history.IsSpecial && source == history.SourceId &&
                    (!plan.Images.TryGetValue(history.SourceId, out var original) ||
                     history.SourceFingerprint != original.Fingerprint || history.TargetFingerprint != plan.Images[id].Fingerprint))
                    _blocked.Add(id);
                string fingerprint = RelationshipFingerprint(id, source);
                if (source.HasValue && _fingerprints.TryGetValue(id, out string previous) && previous != fingerprint)
                    _blocked.Add(id);
                if (!_fingerprints.ContainsKey(id)) _fingerprints[id] = fingerprint;
            }
            // 第二遍检查，避免来源排在目标之后时漏掉间接依赖。
            foreach (int id in _reviewed)
            {
                int? source = LocalSourceOf(id);
                if (source.HasValue && HasRelationship(source.Value)) _blocked.Add(id);
            }
        }

        private void ClearDefaults()
        {
            foreach (int id in _defaults.Keys) _specials.Remove(id);
            _defaults.Clear();
        }

        private void BindPublicDefaults()
        {
            var explicitRoots = new HashSet<int>(_reviewed.Concat(_settings.Nodes.Keys)
                .Where(id => _explicit.Contains(id) || _settings.Get(id).VisualReuse != null)
                .Select(LocalSourceOf).Where(source => source.HasValue).Select(source => source.Value));
            var targets = new HashSet<int>(_plan.TargetIds);
            foreach (var matches in _candidates.Where(candidate => candidate.IsPublicSource &&
                candidate.Similarity.SuggestReuse && candidate.PromotionPath.Length == 0 &&
                targets.Contains(candidate.TargetId)).GroupBy(candidate => candidate.TargetId))
            {
                int id = matches.Key;
                if (_explicit.Contains(id) || _independent.Contains(id) || _settings.Get(id).VisualReuse != null ||
                    explicitRoots.Contains(id) || _blocked.Contains(id)) continue;
                var best = matches.Where(candidate =>
                        candidate.Reuse.TargetFingerprint == _plan.Images[id].Fingerprint &&
                        PsdImageReuseReviewPlanner.CandidateMatches(candidate, id, candidate.Reuse))
                    .OrderBy(candidate => candidate.Reuse.IsSlicedReuse)
                    .ThenBy(candidate => candidate.Similarity.PerceptualMeanAbsoluteError)
                    .ThenBy(candidate => candidate.Similarity.MaximumBlockMeanAbsoluteError)
                    .ThenBy(candidate => candidate.SourcePath, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (best == null) continue;
                _defaults.Add(id, best);
                _sources.Remove(id);
                _fingerprints.Remove(id);
                if (!best.Reuse.IsSlicedReuse) _specials[id] = best.Reuse;
            }
            // Common 已成为直接源时，先撤掉旧的隐式 PSD 建议；不能产生新的链式引用。
            foreach (var pair in _sources.Where(pair => pair.Value.HasValue &&
                _defaults.TryGetValue(pair.Value.Value, out var source) && !source.Reuse.IsSlicedReuse).ToArray())
            {
                _sources.Remove(pair.Key);
                _fingerprints.Remove(pair.Key);
            }
        }

        public bool SetSource(int id, int? source)
        {
            if (_plan == null || !_reviewed.Contains(id)) return false;
            if (source.HasValue && (!Compatible(id, source.Value) || HasRelationship(source.Value) ||
                _blocked.Contains(source.Value) || HasConsumers(id))) return false;
            _specials.Remove(id);
            _defaults.Remove(id);
            _sources[id] = source;
            if (source.HasValue) _independent.Remove(id);
            else _independent.Add(id);
            _blocked.Remove(id);
            _explicit.Add(id);
            _fingerprints[id] = RelationshipFingerprint(id, source);
            return true;
        }

        public bool SetSpecial(PsdImageReuseCandidate candidate)
        {
            if (CandidateSelectionIssue(candidate).Length != 0) return false;
            int id = candidate.TargetId;
            if (!candidate.Reuse.IsSpecial) return SetSource(id, candidate.Reuse.SourceId);
            _defaults.Remove(id);
            _sources.Remove(id);
            _fingerprints.Remove(id);
            _specials[id] = candidate.Reuse;
            _independent.Remove(id);
            _blocked.Remove(id);
            _explicit.Add(id);
            return true;
        }

        public string CandidateSelectionIssue(PsdImageReuseCandidate candidate)
        {
            if (candidate?.RequiresBorderUpgrade == true)
                return "仅预览：源图需先启用兼容的 Border。";
            if (_plan == null || candidate == null || !_reviewed.Contains(candidate.TargetId) ||
                !_candidates.Contains(candidate) || !candidate.Similarity.IsCandidate)
                return "候选已失效，请重新分析。";
            int id = candidate.TargetId;
            var reuse = candidate.Reuse;
            if (!reuse.IsAsset && HasRelationship(reuse.SourceId))
                return $"{candidate.SourceName} 正在引用其他图片。请直接选最终来源，或先将它设为独立。";
            if (!reuse.IsAsset && IsBlocked(reuse.SourceId)) return "来源的旧关系已失效，请先修正或设为独立。";
            if (HasConsumers(id)) return "这张图正被其他图层引用，请先处理引用它的图层。";
            if (reuse.TargetFingerprint != _plan.Images[id].Fingerprint ||
                (reuse.IsSpecial ? !reuse.IsAsset && !ValidLocalSlice(id, reuse) : !Compatible(id, reuse.SourceId)))
                return "候选的像素或尺寸已不兼容，请重新分析。";
            if (reuse.IsSlicedReuse && !reuse.IsAsset && _settings.Nodes.Keys.Concat(_specials.Keys).Distinct().Any(otherId =>
            {
                if (id == otherId) return false;
                var other = SpecialOf(otherId) ?? (_explicit.Contains(otherId) ? null : _settings.Get(otherId).VisualReuse);
                return other?.IsSlicedReuse == true && !other.IsAsset && other.SourceId == reuse.SourceId &&
                    !other.ReuseBorder.Equals(reuse.ReuseBorder);
            })) return "同一源图已被其他图层用不同的九宫格 Border 引用。";
            return "";
        }

        public bool ClearSpecial(int id)
        {
            // 清除无需依赖已失效的分析，避免资产变化后无法解除待定关系。
            bool hadSpecial = _specials.Remove(id);
            if (!_defaults.Remove(id) && !hadSpecial) return false;
            _sources[id] = null;
            _independent.Add(id);
            _blocked.Remove(id);
            _explicit.Add(id);
            _fingerprints[id] = "";
            return true;
        }

        internal (int? SourceId, string Issue) FullReuseAvailability(PsdImageReuseReviewGroup group)
        {
            if (_plan == null || group.MemberIds.Count < 2) return (null, "");
            var ordinary = group.MemberIds.Where(id => !_specials.ContainsKey(id)).ToArray();
            if (ordinary.Length < 2) return (null, "不足两张可合并的图片；保留已有的公共图和特殊九宫格引用。");
            if (ordinary.Any(source => !LocalSourceOf(source).HasValue && !IsBlocked(source) &&
                ordinary.All(id => id == source || (LocalSourceOf(id) == source && !IsBlocked(id)))))
                return (null, "可合并图片已共用同一来源。");

            bool chain = false;
            foreach (int source in ordinary.OrderBy(id => LocalSourceOf(id).HasValue))
            {
                var issue = GroupSourceIssue(group, source, ordinary);
                if (issue == GroupReuseIssue.None) return (source, "");
                chain |= issue == GroupReuseIssue.ReferenceChain;
            }
            return (null, chain ? GroupReuseIssueText(GroupReuseIssue.ReferenceChain) : GroupReuseIssueText(GroupReuseIssue.Incompatible));
        }

        internal string ChooseGroupSourceIssue(int sourceId, bool includeIndependent)
        {
            var group = _plan?.Groups.FirstOrDefault(item => item.MemberIds.Contains(sourceId));
            return GroupReuseIssueText(GroupSourceIssue(group, sourceId, GroupSourceMembers(group, sourceId, includeIndependent)));
        }

        private enum GroupReuseIssue { None, NoGroup, SpecialSource, Incompatible, ReferenceChain }

        private static string GroupReuseIssueText(GroupReuseIssue issue) => issue switch
        {
            GroupReuseIssue.NoGroup => "该图层不在当前复用组中。",
            GroupReuseIssue.SpecialSource => "该图层已引用公共图或特殊九宫格，不能作为组内源。",
            GroupReuseIssue.Incompatible => "没有可供本组共用的来源：原始尺寸、导出尺寸或九宫格设置不一致。",
            GroupReuseIssue.ReferenceChain => "现有引用会形成引用链；请先解除相关引用。",
            _ => ""
        };

        private int[] GroupSourceMembers(PsdImageReuseReviewGroup group, int sourceId, bool includeIndependent) =>
            group?.MemberIds.Where(id => id == sourceId ||
                (!_specials.ContainsKey(id) && (includeIndependent || !_independent.Contains(id)))).ToArray() ?? Array.Empty<int>();

        private GroupReuseIssue GroupSourceIssue(PsdImageReuseReviewGroup group, int sourceId, int[] members)
        {
            if (group == null) return GroupReuseIssue.NoGroup;
            if (_specials.ContainsKey(sourceId)) return GroupReuseIssue.SpecialSource;
            if (members.Any(id => id != sourceId && !Compatible(id, sourceId))) return GroupReuseIssue.Incompatible;
            // 保留原有的组外引用和特殊引用检查，预检和实际变更共用同一规则。
            var allNodes = _settings.Nodes.Keys.Concat(_sources.Keys).Concat(_specials.Keys).Distinct();
            foreach (int id in allNodes)
            {
                int? source = LocalSourceOf(id);
                if (source.HasValue && members.Contains(source.Value) &&
                    (!group.MemberIds.Contains(id) || (!members.Contains(id) && source.Value != sourceId)))
                    return GroupReuseIssue.ReferenceChain;
            }
            return GroupReuseIssue.None;
        }

        public bool ChooseGroupSource(int sourceId, bool includeIndependent = false)
        {
            var group = _plan?.Groups.FirstOrDefault(item => item.MemberIds.Contains(sourceId));
            var members = GroupSourceMembers(group, sourceId, includeIndependent);
            if (GroupSourceIssue(group, sourceId, members) != GroupReuseIssue.None) return false;
            foreach (int id in members)
            {
                _specials.Remove(id);
                _defaults.Remove(id);
                _sources[id] = id == sourceId ? (int?)null : sourceId;
                _blocked.Remove(id);
                _explicit.Add(id);
                _fingerprints[id] = RelationshipFingerprint(id, _sources[id]);
                if (includeIndependent) _independent.Remove(id);
            }
            _independent.Remove(sourceId);
            return true;
        }

        public bool SeparateGroup(int memberId)
        {
            var group = _plan?.Groups.FirstOrDefault(item => item.MemberIds.Contains(memberId));
            if (group == null) return false;
            foreach (int id in group.MemberIds.Where(id => !_specials.ContainsKey(id))) SetSource(id, null);
            return true;
        }

        public PsdImageExportState Confirm(PsdImageExportOptions options)
        {
            if (_plan == null) throw new InvalidOperationException("相似图片分析尚未完成。");
            if (HasUnresolvedRelationships)
                throw new InvalidOperationException("旧复用关系已失效，请在对应卡片重新指定来源或保持独立；未应用任何修改。");
            var decisions = _reviewed.Select(id => new PsdImageReuseReviewDecision(id, SourceOf(id), _explicit.Contains(id)));
            return PsdImageReuseReviewPlanner.Apply(_plan, options, decisions, null, _candidates, _specials);
        }

        private bool ValidSpecial(int id, PsdImageVisualReuse reuse)
        {
            if (!_plan.Images.TryGetValue(id, out var target) || target.Fingerprint != reuse.TargetFingerprint ||
                !_candidates.Any(candidate => PsdImageReuseReviewPlanner.CandidateMatches(candidate, id, reuse))) return false;
            if (reuse.IsAsset) return true;
            return ValidLocalSlice(id, reuse);
        }

        private bool ValidLocalSlice(int id, PsdImageVisualReuse reuse) =>
            reuse.IsSlicedReuse && reuse.SourceId != id && !HasRelationship(reuse.SourceId) &&
            _plan.Images.TryGetValue(reuse.SourceId, out var source) && source.Fingerprint == reuse.SourceFingerprint &&
            (long)reuse.ReuseBorder.Left + reuse.ReuseBorder.Right < source.ExportWidth &&
            (long)reuse.ReuseBorder.Bottom + reuse.ReuseBorder.Top < source.ExportHeight;

        private bool HasRelationship(int id) => _specials.ContainsKey(id) ||
            (_sources.TryGetValue(id, out var source) ? source.HasValue :
                !_explicit.Contains(id) && _settings.Get(id).VisualReuse != null);

        private int? LocalSourceOf(int id)
        {
            if (_specials.TryGetValue(id, out var special)) return special.IsAsset ? (int?)null : special.SourceId;
            if (_sources.TryGetValue(id, out var source)) return source;
            var history = _settings.Get(id).VisualReuse;
            return !_explicit.Contains(id) && history != null && !history.IsAsset ? (int?)history.SourceId : null;
        }

        private bool HasConsumers(int id) => _settings.Nodes.Keys.Concat(_sources.Keys).Concat(_specials.Keys)
            .Distinct().Any(consumer => consumer != id && LocalSourceOf(consumer) == id);

        private string RelationshipFingerprint(int id, int? source) => source.HasValue &&
            _plan.Images.TryGetValue(id, out var target) && _plan.Images.TryGetValue(source.Value, out var image)
                ? image.Fingerprint + ":" + target.Fingerprint : "";

        private bool Compatible(int id, int source) => id != source &&
            _plan.Images.TryGetValue(id, out var target) && _plan.Images.TryGetValue(source, out var image) && target.Compatible(image);
    }
}
