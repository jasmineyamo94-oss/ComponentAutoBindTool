using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("PsdUiWorkbench.Presentation")]
[assembly: InternalsVisibleTo("PsdUiWorkbench.Tests")]

namespace PsdUiWorkbench.Core
{
    /// <summary>冻结单项采纳的证据；复核只比较快照，不替用户改变候选或确认。</summary>
    internal sealed class PsdPrefabSyncReviewDraft
    {
        internal int LayerId { get; }
        internal long FileId { get; }
        internal PsdSyncField Field { get; }
        internal string Previous { get; }
        internal string Proposed { get; }
        internal bool ConfirmOnly { get; }

        private readonly bool _canApply;
        private readonly (PsdSyncStatus, string, string, string, bool) _evidence;
        private readonly (int?, int?, int?) _positionParents;
        private readonly (int Id, PixelRect Bounds)[] _positionFrame;

        internal PsdPrefabSyncReviewDraft(PsdSyncEntry entry, PsdSyncDifference difference, bool confirmOnly,
            IReadOnlyDictionary<int, PsdPrefabNode> plan)
        {
            LayerId = difference.LayerId;
            FileId = entry.FileId;
            Field = difference.Field;
            Previous = difference.Prefab;
            Proposed = difference.Proposed;
            ConfirmOnly = confirmOnly;
            _canApply = difference.CanApply;
            _evidence = (difference.Status, difference.Baseline, difference.Psd, difference.Workbench, difference.HasSourceConflict);
            if (Field != PsdSyncField.Position) return;
            _positionParents = (entry.Psd?.ParentId, entry.Workbench?.ParentId, entry.Prefab?.ParentId);
            var frame = new List<(int, PixelRect)>();
            if (plan.TryGetValue(LayerId, out var node))
                while (node.ParentId.HasValue && plan.TryGetValue(node.ParentId.Value, out node))
                    frame.Add((node.Id, node.Bounds));
            _positionFrame = frame.ToArray();
        }

        internal string ReviewAgainst(PsdPrefabSyncReviewDraft next)
        {
            if (next == null || LayerId != next.LayerId || FileId == 0 || FileId != next.FileId || Field != next.Field)
                return "字段或配对已变化，请重新审核。";
            if (Field == PsdSyncField.Position &&
                (_positionParents != next._positionParents || !_positionFrame.SequenceEqual(next._positionFrame)))
                return "父级或位置基准发生变化，请重新审核局部位置。";
            if (!_canApply && !ConfirmOnly || !next._canApply && !next.ConfirmOnly)
                return "合并后的字段不再满足原提交条件，请重新审核。";
            if (_canApply != next._canApply || ConfirmOnly != next.ConfirmOnly || _evidence != next._evidence ||
                Previous != next.Previous || Proposed != next.Proposed)
                return "候选值或确认依据发生变化，请重新审核。";
            return null;
        }
    }
}
