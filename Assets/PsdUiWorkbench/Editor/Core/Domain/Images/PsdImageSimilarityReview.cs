using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public enum PsdImageReuseReviewAction
    {
        Reuse,
        Separate
    }

    public sealed class PsdImageReviewImage
    {
        public int Id { get; }
        public string Name { get; }
        public string ResourceName { get; }
        public int Width { get; }
        public int Height { get; }
        public int ExportWidth { get; }
        public int ExportHeight { get; }
        public PsdImageBorder Border { get; }
        public bool IsSliced { get; }
        public string Fingerprint { get; }

        public PsdImageReviewImage(int id, string name, string resourceName, int width, int height,
            int exportWidth, int exportHeight, PsdImageBorder border, bool isSliced, string fingerprint)
        {
            if (width <= 0 || height <= 0 || exportWidth <= 0 || exportHeight <= 0 ||
                width > 16384 || height > 16384 || exportWidth > 16384 || exportHeight > 16384)
                throw new ArgumentOutOfRangeException(nameof(width), "图片原始尺寸和处理后尺寸必须在 1 到 16384 之间。");
            if (fingerprint == null) throw new ArgumentNullException(nameof(fingerprint));
            if (fingerprint.Length != 64 || fingerprint.Any(character =>
                !((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f') ||
                  (character >= 'A' && character <= 'F'))))
                throw new ArgumentException("图片指纹必须是 64 位十六进制 SHA256 字符串。", nameof(fingerprint));
            Id = id;
            Name = name ?? "";
            ResourceName = resourceName ?? "";
            Width = width;
            Height = height;
            ExportWidth = exportWidth;
            ExportHeight = exportHeight;
            Border = border;
            IsSliced = isSliced;
            Fingerprint = fingerprint.ToLowerInvariant();
        }

        public bool Compatible(PsdImageReviewImage other) => other != null &&
            Width == other.Width && Height == other.Height && ExportWidth == other.ExportWidth &&
            ExportHeight == other.ExportHeight && Border.Equals(other.Border) && IsSliced == other.IsSliced;

        public bool EqualsImage(PsdImageReviewImage other) => Compatible(other) && Fingerprint == other.Fingerprint;
    }

    public sealed class PsdImageSimilarityResult
    {
        public bool Compatible { get; }
        public bool IsCandidate { get; }
        public bool SuggestReuse { get; }
        public double PerceptualMeanAbsoluteError { get; }
        public double MaximumBlockMeanAbsoluteError { get; }
        public double BlockThreshold { get; }
        public double Threshold { get; }
        public int FingerprintSize { get; }
        public string Summary { get; }

        internal PsdImageSimilarityResult(bool compatible, bool isCandidate, bool suggestReuse,
            double perceptualMeanAbsoluteError, double threshold, int fingerprintSize, string summary,
            double maximumBlockMeanAbsoluteError = 0, double blockThreshold = 0)
        {
            Compatible = compatible;
            IsCandidate = isCandidate;
            SuggestReuse = suggestReuse;
            PerceptualMeanAbsoluteError = perceptualMeanAbsoluteError;
            MaximumBlockMeanAbsoluteError = maximumBlockMeanAbsoluteError;
            BlockThreshold = blockThreshold;
            Threshold = threshold;
            FingerprintSize = fingerprintSize;
            Summary = summary ?? "";
        }

        public static PsdImageSimilarityResult Incompatible(string reason) =>
            new PsdImageSimilarityResult(false, false, false, 0, 0.04f, 8, reason);
    }

    public sealed class PsdImageReviewComparison
    {
        public int FirstId { get; }
        public int SecondId { get; }
        public PsdImageSimilarityResult Result { get; }

        public PsdImageReviewComparison(int firstId, int secondId, PsdImageSimilarityResult result)
        {
            FirstId = firstId;
            SecondId = secondId;
            Result = result ?? throw new ArgumentNullException(nameof(result));
        }
    }

    public sealed class PsdImageReuseReviewGroup
    {
        public string Key { get; }
        public IReadOnlyList<int> MemberIds { get; }
        public int? RecommendedSourceId { get; }
        public PsdImageReuseReviewAction DefaultAction { get; }
        public string Summary { get; }

        internal PsdImageReuseReviewGroup(string key, IEnumerable<int> memberIds, int? recommendedSourceId,
            PsdImageReuseReviewAction defaultAction, string summary)
        {
            Key = key;
            MemberIds = Array.AsReadOnly(memberIds.ToArray());
            RecommendedSourceId = recommendedSourceId;
            DefaultAction = defaultAction;
            Summary = summary ?? "";
        }
    }

    public sealed class PsdImageReuseReviewPlan
    {
        private readonly IReadOnlyDictionary<long, PsdImageSimilarityResult> _comparisons;
        public IReadOnlyDictionary<int, PsdImageReviewImage> Images { get; }
        public IReadOnlyList<PsdImageReuseReviewGroup> Groups { get; }
        public IReadOnlyList<int> TargetIds { get; }

        internal PsdImageReuseReviewPlan(IDictionary<int, PsdImageReviewImage> images,
            IEnumerable<PsdImageReuseReviewGroup> groups, IEnumerable<int> targetIds,
            IDictionary<long, PsdImageSimilarityResult> comparisons)
        {
            Images = new ReadOnlyDictionary<int, PsdImageReviewImage>(new Dictionary<int, PsdImageReviewImage>(images));
            Groups = Array.AsReadOnly(groups.ToArray());
            TargetIds = Array.AsReadOnly(targetIds.ToArray());
            _comparisons = new ReadOnlyDictionary<long, PsdImageSimilarityResult>(
                new Dictionary<long, PsdImageSimilarityResult>(comparisons));
        }

        public PsdImageSimilarityResult Comparison(int firstId, int secondId) =>
            firstId != secondId && _comparisons.TryGetValue(PairKey(firstId, secondId), out var result) ? result : null;

        internal static long PairKey(int firstId, int secondId)
        {
            int first = Math.Min(firstId, secondId), second = Math.Max(firstId, secondId);
            return ((long)first << 32) | (uint)second;
        }
    }

    public sealed class PsdImageReuseCandidate
    {
        public int TargetId { get; }
        public PsdImageVisualReuse Reuse { get; }
        public PsdImageSimilarityResult Similarity { get; }
        public string SourceName { get; }
        public string SourcePath { get; }
        public string PromotionPath { get; }
        public bool IsPublicSource { get; }
        public bool RequiresBorderUpgrade { get; }
        public bool CanUpgradeBorder { get; }

        public PsdImageReuseCandidate(int targetId, PsdImageVisualReuse reuse, PsdImageSimilarityResult similarity,
            string sourceName, string sourcePath, string promotionPath, bool requiresBorderUpgrade,
            bool canUpgradeBorder = false, bool isPublicSource = false)
        {
            TargetId = targetId;
            Reuse = reuse ?? throw new ArgumentNullException(nameof(reuse));
            Similarity = similarity ?? throw new ArgumentNullException(nameof(similarity));
            SourceName = sourceName ?? "";
            SourcePath = sourcePath ?? "";
            PromotionPath = promotionPath ?? "";
            IsPublicSource = reuse.IsAsset && isPublicSource;
            RequiresBorderUpgrade = requiresBorderUpgrade;
            CanUpgradeBorder = requiresBorderUpgrade && canUpgradeBorder;
        }
    }

    public sealed class PsdImageReuseReviewDecision
    {
        public int NodeId { get; }
        public int? SourceId { get; }
        public bool ReplaceSpecial { get; }

        public PsdImageReuseReviewDecision(int nodeId, int? sourceId)
        {
            NodeId = nodeId;
            SourceId = sourceId;
        }

        public PsdImageReuseReviewDecision(int nodeId, int? sourceId, bool replaceSpecial) : this(nodeId, sourceId)
        {
            ReplaceSpecial = replaceSpecial;
        }
    }
}
