using System;

namespace PsdUiWorkbench.Core
{
    public sealed class PsdImageVisualReuse : IEquatable<PsdImageVisualReuse>
    {
        // 持久化时必须显式记录来源类型，不能以节点 ID 或路径猜测。
        public bool IsAsset { get; }
        public string SourceAssetGuid { get; } = "";
        public long SourceAssetFileId { get; }
        public string SourceSignature { get; } = "";
        public bool IsSlicedReuse { get; }
        public PsdImageBorder ReuseBorder { get; }
        public bool IsSpecial => IsAsset || IsSlicedReuse;
        public int SourceId { get; }
        public string SourceFingerprint { get; }
        public string TargetFingerprint { get; }

        public PsdImageVisualReuse(int sourceId, string sourceFingerprint, string targetFingerprint)
        {
            SourceId = sourceId;
            SourceFingerprint = NormalizeFingerprint(sourceFingerprint, nameof(sourceFingerprint));
            TargetFingerprint = NormalizeFingerprint(targetFingerprint, nameof(targetFingerprint));
        }

        public PsdImageVisualReuse(int sourceId, string sourceFingerprint, string targetFingerprint,
            PsdImageBorder slicedBorder) : this(sourceId, sourceFingerprint, targetFingerprint)
        {
            if (slicedBorder.IsZero) throw new ArgumentException("九宫格复用必须指定非零边界。", nameof(slicedBorder));
            IsSlicedReuse = true;
            ReuseBorder = slicedBorder;
        }

        public PsdImageVisualReuse(string sourceAssetGuid, long sourceAssetFileId, string sourceFingerprint,
            string targetFingerprint, string sourceSignature, PsdImageBorder? slicedBorder = null)
        {
            if (sourceAssetGuid == null || sourceAssetGuid.Length != 32)
                throw new ArgumentException("资源 GUID 必须是 32 位十六进制字符串。", nameof(sourceAssetGuid));
            foreach (char character in sourceAssetGuid)
                if (!Uri.IsHexDigit(character))
                    throw new ArgumentException("资源 GUID 必须是 32 位十六进制字符串。", nameof(sourceAssetGuid));
            if (sourceAssetFileId == 0) throw new ArgumentOutOfRangeException(nameof(sourceAssetFileId));
            if (string.IsNullOrWhiteSpace(sourceSignature) || sourceSignature.IndexOf('|') <= 0 ||
                sourceSignature.EndsWith("|", StringComparison.Ordinal))
                throw new ArgumentException("资源复用必须包含文件及导入设置签名。", nameof(sourceSignature));
            if (slicedBorder.HasValue && slicedBorder.Value.IsZero)
                throw new ArgumentException("九宫格复用必须指定非零边界。", nameof(slicedBorder));
            IsAsset = true;
            SourceAssetGuid = sourceAssetGuid.ToLowerInvariant();
            SourceAssetFileId = sourceAssetFileId;
            SourceFingerprint = NormalizeFingerprint(sourceFingerprint, nameof(sourceFingerprint));
            TargetFingerprint = NormalizeFingerprint(targetFingerprint, nameof(targetFingerprint));
            SourceSignature = sourceSignature;
            IsSlicedReuse = slicedBorder.HasValue;
            ReuseBorder = slicedBorder.GetValueOrDefault();
        }

        private static string NormalizeFingerprint(string value, string parameterName)
        {
            if (value == null) throw new ArgumentNullException(parameterName);
            if (value.Length != 64)
                throw new ArgumentException("图片指纹必须是 64 位十六进制 SHA256 字符串。", parameterName);
            foreach (char character in value)
            {
                if (!((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f') ||
                    (character >= 'A' && character <= 'F')))
                    throw new ArgumentException("图片指纹必须是 64 位十六进制 SHA256 字符串。", parameterName);
            }
            // 大小写不改变 SHA256 值；统一格式以便与导出的精确指纹比较。
            return value.ToLowerInvariant();
        }

        public bool Equals(PsdImageVisualReuse other) => other != null && SourceId == other.SourceId &&
            IsAsset == other.IsAsset && SourceAssetGuid == other.SourceAssetGuid &&
            SourceAssetFileId == other.SourceAssetFileId && SourceSignature == other.SourceSignature &&
            IsSlicedReuse == other.IsSlicedReuse && ReuseBorder.Equals(other.ReuseBorder) &&
            SourceFingerprint == other.SourceFingerprint && TargetFingerprint == other.TargetFingerprint;
        public override bool Equals(object obj) => Equals(obj as PsdImageVisualReuse);
        public override int GetHashCode()
        {
            int hash = unchecked((SourceId * 397 ^ SourceFingerprint.GetHashCode()) * 397 ^ TargetFingerprint.GetHashCode());
            hash = unchecked((hash * 397 ^ IsAsset.GetHashCode()) * 397 ^ SourceAssetGuid.GetHashCode());
            hash = unchecked((hash * 397 ^ SourceAssetFileId.GetHashCode()) * 397 ^ SourceSignature.GetHashCode());
            return unchecked((hash * 397 ^ IsSlicedReuse.GetHashCode()) * 397 ^ ReuseBorder.GetHashCode());
        }
    }
}
