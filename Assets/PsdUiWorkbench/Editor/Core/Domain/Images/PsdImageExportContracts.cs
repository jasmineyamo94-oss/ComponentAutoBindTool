using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public enum PsdImageNineSliceMode
    {
        Inherit,
        Disabled,
        Automatic,
        Manual
    }

    [Serializable]
    public readonly struct PsdImageBorder : IEquatable<PsdImageBorder>
    {
        public readonly int Left;
        public readonly int Bottom;
        public readonly int Right;
        public readonly int Top;
        public bool IsZero => Left == 0 && Bottom == 0 && Right == 0 && Top == 0;

        public PsdImageBorder(int left, int bottom, int right, int top)
        {
            if (left < 0 || bottom < 0 || right < 0 || top < 0)
                throw new ArgumentOutOfRangeException(nameof(left), "九宫格边界不能为负数。");
            Left = left;
            Bottom = bottom;
            Right = right;
            Top = top;
        }

        public bool Equals(PsdImageBorder other) => Left == other.Left && Bottom == other.Bottom &&
            Right == other.Right && Top == other.Top;
        public override bool Equals(object obj) => obj is PsdImageBorder other && Equals(other);
        public override int GetHashCode() => unchecked(((Left * 397 ^ Bottom) * 397 ^ Right) * 397 ^ Top);
        public override string ToString() => $"{Left},{Bottom},{Right},{Top}";
    }

    public sealed class PsdImagePixels
    {
        public int Width { get; }
        public int Height { get; }
        // RGBA32，行顺序与 Unity 一致：从左下角向右、向上。
        public byte[] Rgba { get; }

        public PsdImagePixels(int width, int height, byte[] rgba)
        {
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
                throw new ArgumentOutOfRangeException(nameof(width), "图片尺寸必须在 1 到 16384 之间。");
            if (rgba == null || rgba.LongLength != (long)width * height * 4)
                throw new ArgumentException("RGBA 像素长度与图片尺寸不一致。", nameof(rgba));
            Width = width;
            Height = height;
            Rgba = (byte[])rgba.Clone();
        }
    }

    public sealed class PsdImageNodeSettings : IEquatable<PsdImageNodeSettings>
    {
        public string ResourceName { get; }
        public PsdImageNineSliceMode NineSliceMode { get; }
        public PsdImageBorder Border { get; }
        public PsdImageVisualReuse VisualReuse { get; }

        public PsdImageNodeSettings(string resourceName = "", PsdImageNineSliceMode nineSliceMode = PsdImageNineSliceMode.Inherit,
            PsdImageBorder border = default, PsdImageVisualReuse visualReuse = null)
        {
            if (!Enum.IsDefined(typeof(PsdImageNineSliceMode), nineSliceMode))
                throw new ArgumentOutOfRangeException(nameof(nineSliceMode));
            ResourceName = resourceName ?? "";
            NineSliceMode = nineSliceMode;
            Border = border;
            VisualReuse = visualReuse;
        }

        public bool Equals(PsdImageNodeSettings other) => other != null && ResourceName == other.ResourceName &&
            NineSliceMode == other.NineSliceMode && Border.Equals(other.Border) && Equals(VisualReuse, other.VisualReuse);
        public override bool Equals(object obj) => Equals(obj as PsdImageNodeSettings);
        public override int GetHashCode() => unchecked(((ResourceName.GetHashCode() * 397 ^ (int)NineSliceMode) * 397 ^
            Border.GetHashCode()) * 397 ^ (VisualReuse?.GetHashCode() ?? 0));
    }

    public sealed class PsdImageExportState : IEquatable<PsdImageExportState>
    {
        public IReadOnlyDictionary<int, PsdImageNodeSettings> Nodes { get; }

        public PsdImageExportState(IEnumerable<KeyValuePair<int, PsdImageNodeSettings>> nodes = null)
        {
            var values = new Dictionary<int, PsdImageNodeSettings>();
            foreach (var pair in nodes ?? Enumerable.Empty<KeyValuePair<int, PsdImageNodeSettings>>())
            {
                if (pair.Value == null) throw new ArgumentException("图片节点配置不能为空。", nameof(nodes));
                values.Add(pair.Key, pair.Value);
            }
            Nodes = new ReadOnlyDictionary<int, PsdImageNodeSettings>(values);
        }

        public PsdImageNodeSettings Get(int id) => Nodes.TryGetValue(id, out var value) ? value : new PsdImageNodeSettings();
        public bool Equals(PsdImageExportState other) => other != null && Nodes.Count == other.Nodes.Count &&
            Nodes.All(pair => other.Nodes.TryGetValue(pair.Key, out var value) && pair.Value.Equals(value));
        public override bool Equals(object obj) => Equals(obj as PsdImageExportState);
        public override int GetHashCode()
        {
            int hash = 0;
            foreach (var pair in Nodes) hash ^= unchecked(pair.Key * 397 ^ pair.Value.GetHashCode());
            return hash;
        }
    }

    public enum PsdSolidFillPolicy
    {
        Disabled,
        Rectangles,
        SimplifyRoundedRectangles
    }

    public enum PsdRegisteredImageAction { KeepExisting, PublishNew }

    public sealed class PsdRegisteredImageChoice
    {
        public string Proof { get; }
        public PsdRegisteredImageAction Action { get; }

        public PsdRegisteredImageChoice(string proof, PsdRegisteredImageAction action)
        {
            if (string.IsNullOrEmpty(proof) || !Enum.IsDefined(typeof(PsdRegisteredImageAction), action))
                throw new ArgumentException("已登记图片的更新选择无效。");
            Proof = proof;
            Action = action;
        }
    }

    public sealed class PsdImageExportOptions
    {
        public const string DefaultPrefabRoot = "Assets/AAGame/Prefabs/Views";
        public string PrefabRoot { get; set; } = DefaultPrefabRoot;
        public bool UsePng { get; set; } = true;
        public string ImageRoot { get; set; } = "Assets/AAGame/UI/Images";
        public string CommonRoot { get; set; } = "Assets/AAGame/UI/Images/Common";
        public string[] ReadOnlyCommonRoots { get; set; } = Array.Empty<string>();
        public string DocumentFolder { get; set; } = "";
        public bool Deduplicate { get; set; } = true;
        public float SimilarityThreshold { get; set; } = 0.04f;
        public int SimilarityFingerprintSize { get; set; } = 8;
        public bool PromoteManagedResources { get; set; } = true;
        public bool AutoNineSlice { get; set; }
        public bool AllowUnverifiedEffects { get; set; }
        // 本次 Prefab 审核的草稿，不写入项目默认值或图片配置。
        public PsdSolidFillPolicy SolidFillPolicy { get; set; }
        public PsdImageExportState NodeSettings { get; set; } = new PsdImageExportState();
        // 仅在本次导出中使用，不保存到图片设置。
        public IReadOnlyDictionary<int, PsdRegisteredImageChoice> RegisteredImageChoices { get; set; }

        public PsdImageExportOptions Snapshot() => new PsdImageExportOptions
        {
            UsePng = UsePng,
            PrefabRoot = PrefabRoot,
            ImageRoot = ImageRoot,
            CommonRoot = CommonRoot,
            ReadOnlyCommonRoots = (ReadOnlyCommonRoots ?? Array.Empty<string>()).ToArray(),
            DocumentFolder = DocumentFolder,
            Deduplicate = Deduplicate,
            SimilarityThreshold = SimilarityThreshold,
            SimilarityFingerprintSize = SimilarityFingerprintSize,
            PromoteManagedResources = PromoteManagedResources,
            AutoNineSlice = AutoNineSlice,
            AllowUnverifiedEffects = AllowUnverifiedEffects,
            SolidFillPolicy = SolidFillPolicy,
            NodeSettings = NodeSettings ?? new PsdImageExportState(),
            RegisteredImageChoices = RegisteredImageChoices == null ? null :
                new ReadOnlyDictionary<int, PsdRegisteredImageChoice>(RegisteredImageChoices.ToDictionary(p => p.Key, p => p.Value))
        };
    }

    public sealed class PsdImageNineSliceResult
    {
        public PsdImagePixels Pixels { get; }
        public PsdImageBorder Border { get; }
        public bool IsSliced { get; }
        public string Diagnostic { get; }
        public long OriginalPixelCount { get; }
        public long ExportedPixelCount => (long)Pixels.Width * Pixels.Height;

        public PsdImageNineSliceResult(PsdImagePixels pixels, PsdImageBorder border, bool sliced,
            string diagnostic, long originalPixelCount)
        {
            Pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
            Border = border;
            IsSliced = sliced;
            Diagnostic = diagnostic ?? "";
            OriginalPixelCount = originalPixelCount;
        }
    }
}
