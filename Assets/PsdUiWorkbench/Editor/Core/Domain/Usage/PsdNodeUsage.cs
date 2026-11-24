using System;

namespace PsdUiWorkbench.Core
{
    public enum PsdNodeUsageKind { Ordinary, Button, Image, TmpText }
    public enum PsdNodeUsageSource { Manual, AcceptedAi }

    // 仅承载旧配置的用途数据；新命名、导出和脚本挂载不消费这些字段。
    public sealed class PsdNodeUsage : IEquatable<PsdNodeUsage>
    {
        public PsdNodeUsageKind Kind { get; }
        public bool ExposeToCode { get; }
        public int? HitTargetLayerId { get; }
        public PsdNodeUsageSource Source { get; }

        public PsdNodeUsage(PsdNodeUsageKind kind, bool exposeToCode = true, int? hitTargetLayerId = null,
            PsdNodeUsageSource source = PsdNodeUsageSource.Manual)
        {
            Kind = kind;
            ExposeToCode = exposeToCode;
            HitTargetLayerId = hitTargetLayerId;
            Source = source;
        }

        // 仅供旧编辑接口兼容校验；读取和纯命名保存按原值保留未知旧数据。
        public bool IsValid =>
            (Kind == PsdNodeUsageKind.Ordinary || Kind == PsdNodeUsageKind.Button ||
             Kind == PsdNodeUsageKind.Image || Kind == PsdNodeUsageKind.TmpText) &&
            (Source == PsdNodeUsageSource.Manual || Source == PsdNodeUsageSource.AcceptedAi) &&
            (Kind != PsdNodeUsageKind.Ordinary || !ExposeToCode) &&
            (Kind == PsdNodeUsageKind.Button || !HitTargetLayerId.HasValue);

        public bool Equals(PsdNodeUsage other)
            => other != null && Kind == other.Kind && ExposeToCode == other.ExposeToCode &&
               HitTargetLayerId == other.HitTargetLayerId && Source == other.Source;

        public override bool Equals(object obj) => obj is PsdNodeUsage other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)Kind;
                hash = hash * 397 ^ ExposeToCode.GetHashCode();
                hash = hash * 397 ^ HitTargetLayerId.GetHashCode();
                return hash * 397 ^ (int)Source;
            }
        }
    }
}
