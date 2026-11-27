using System;
using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public enum PsdTextAlignment { Left, Center }
    public enum PsdTextStrokePosition { None, Outside, Center }

    public readonly struct PsdTextColor
    {
        public readonly float R, G, B, A;
        public PsdTextColor(float r, float g, float b, float a)
        {
            if (!Valid(r) || !Valid(g) || !Valid(b) || !Valid(a)) throw new ArgumentException("文字颜色必须在 0～1 之间。");
            R = r; G = g; B = b; A = a;
        }
        private static bool Valid(float value) => !float.IsNaN(value) && value >= 0 && value <= 1;
        public static PsdTextColor White => new PsdTextColor(1, 1, 1, 1);
    }

    public sealed class PsdTextStyle
    {
        public string FontKey { get; }
        public float FontSize { get; }
        public bool FauxBold { get; }
        public float Tracking { get; }
        public bool UseKerning { get; }
        public PsdTextColor Color { get; }
        public float StrokePixels { get; }
        public PsdTextColor StrokeColor { get; }
        public PsdTextStrokePosition StrokePosition { get; }
        public PsdTextStyle(string fontKey, float fontSize, bool fauxBold, float tracking, PsdTextColor color, float strokePixels, PsdTextColor strokeColor,
            bool useKerning = false, PsdTextStrokePosition strokePosition = PsdTextStrokePosition.Outside)
        {
            if (!float.IsFinite(fontSize) || fontSize <= 0 || !float.IsFinite(tracking) || !float.IsFinite(strokePixels) || strokePixels < 0)
                throw new ArgumentException("文字字号、字距或描边尺寸无效。");
            if (strokePixels > 0 && strokePosition != PsdTextStrokePosition.Outside && strokePosition != PsdTextStrokePosition.Center)
                throw new ArgumentException("正宽描边必须使用外描边或居中描边。", nameof(strokePosition));
            FontKey = fontKey ?? ""; FontSize = fontSize; FauxBold = fauxBold; Tracking = tracking;
            UseKerning = useKerning;
            Color = color; StrokePixels = strokePixels; StrokeColor = strokeColor;
            StrokePosition = strokePixels == 0 ? PsdTextStrokePosition.None : strokePosition;
        }
    }

    public sealed class PsdTextSourceSpan
    {
        public int Start { get; }
        public int Length { get; }
        public PsdTextStyle Style { get; }
        public PsdTextSourceSpan(int start, int length, PsdTextStyle style)
        {
            if (start < 0 || length <= 0) throw new ArgumentException("文字段范围无效。");
            Start = start; Length = length; Style = style ?? throw new ArgumentNullException(nameof(style));
        }
    }

    // 相对源基线锚点的排版矩形，单位为 PSD 画布像素，Y 向下。
    public sealed class PsdTextArc
    {
        public PixelRect Bounds { get; }
        public float Bend { get; }
        public float Rotation { get; }

        public PsdTextArc(PixelRect bounds, float bend, float rotation)
        {
            if (!bounds.IsValid || !float.IsFinite(bounds.X) || !float.IsFinite(bounds.Y) ||
                !float.IsFinite(bounds.X + bounds.Width) || !float.IsFinite(bounds.Y + bounds.Height) ||
                !float.IsFinite(bend) || bend == 0 || Math.Abs(bend) > 30 ||
                !float.IsFinite(rotation) || Math.Abs(rotation) > 180)
                throw new ArgumentException("弧形文字参数无效。");
            Bounds = bounds;
            Bend = bend;
            Rotation = rotation;
        }
    }

    public sealed class PsdTextSource
    {
        public int LayerId { get; }
        public string Text { get; }
        public float BaselineX { get; }
        public float BaselineY { get; }
        public PsdTextAlignment Alignment { get; }
        public float? ReferenceWidth { get; }
        public float? BaselineStep { get; }
        public PsdTextArc Arc { get; }
        public string ArcNotice { get; }
        public IReadOnlyList<PsdTextSourceSpan> Spans { get; }
        public PsdTextSource(int layerId, string text, float baselineX, float baselineY, PsdTextAlignment alignment,
            IEnumerable<PsdTextSourceSpan> spans, float? referenceWidth = null, float? baselineStep = null,
            PsdTextArc arc = null, string arcNotice = null)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Contains('\r'))
                throw new ArgumentException("点文本必须包含内容，换行须规范为 LF。");
            if (!float.IsFinite(baselineX) || !float.IsFinite(baselineY) || !Enum.IsDefined(typeof(PsdTextAlignment), alignment))
                throw new ArgumentException("文字基线或对齐方式无效。");
            if (referenceWidth.HasValue && (!float.IsFinite(referenceWidth.Value) || referenceWidth.Value <= 0))
                throw new ArgumentException("源排版框宽度无效。");
            if (baselineStep.HasValue && (!float.IsFinite(baselineStep.Value) || baselineStep.Value <= 0))
                throw new ArgumentException("源文本基线间距无效。");
            var list = (spans ?? throw new ArgumentNullException(nameof(spans))).ToArray();
            int end = 0;
            foreach (var span in list)
            {
                if (span == null || span.Start != end || span.Length > text.Length - end) throw new ArgumentException("文字段必须连续且完整覆盖文本。");
                end += span.Length;
                if (end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
                    throw new ArgumentException("文字段不能拆开 UTF-16 代理对。");
            }
            if (end != text.Length) throw new ArgumentException("文字段没有完整覆盖文本。");
            LayerId = layerId; Text = text; BaselineX = baselineX; BaselineY = baselineY; Alignment = alignment;
            ReferenceWidth = referenceWidth;
            BaselineStep = baselineStep;
            Arc = arc;
            ArcNotice = arcNotice ?? "";
            Spans = Array.AsReadOnly(list);
        }
    }

    public readonly struct PsdTextColorSpan
    {
        public int Start { get; }
        public int Length { get; }
        public PsdTextColor Color { get; }

        internal PsdTextColorSpan(int start, int length, PsdTextColor color)
        {
            Start = start; Length = length; Color = color;
        }
    }

    public sealed class PsdTextRunPlan
    {
        public string Text { get; }
        public PsdTextStyle Style { get; }
        public bool IsPlaceholder { get; }
        // 为空时沿用整层颜色；否则范围对应未插入 TMP 标签的源文本。
        public IReadOnlyList<PsdTextColorSpan> ColorSpans { get; }
        internal PsdTextRunPlan(string text, PsdTextStyle style, bool placeholder, PsdTextColorSpan[] colorSpans = null)
        {
            Text = text; Style = style; IsPlaceholder = placeholder;
            ColorSpans = colorSpans == null ? Array.Empty<PsdTextColorSpan>() : Array.AsReadOnly(colorSpans);
        }
    }

    public sealed class PsdTextLayoutPlan
    {
        public int LayerId { get; }
        public float BaselineX { get; }
        public float BaselineY { get; }
        public PsdTextAlignment Alignment { get; }
        public float? ReferenceWidth { get; }
        public float? BaselineStep { get; }
        public PsdTextArc Arc { get; }
        public string ArcNotice { get; }
        public bool FontSubstituted { get; }
        public IReadOnlyList<PsdTextRunPlan> Runs { get; }
        internal PsdTextLayoutPlan(PsdTextSource source, PixelRect root, PsdTextRunPlan[] runs, bool fontSubstituted = false)
        {
            LayerId = source.LayerId; Alignment = source.Alignment;
            FontSubstituted = fontSubstituted;
            // 多行的包围宽度不是单行 advance；不能用它校正整段字距。
            ReferenceWidth = fontSubstituted || source.Text.Contains('\n') ? null : source.ReferenceWidth;
            BaselineStep = source.BaselineStep;
            Arc = fontSubstituted ? null : source.Arc;
            ArcNotice = fontSubstituted && source.Arc != null ? "字体替代后未应用弧形，已保留平直文字。" : source.ArcNotice;
            BaselineX = source.BaselineX - root.X - root.Width / 2;
            BaselineY = root.Y + root.Height / 2 - source.BaselineY;
            Runs = Array.AsReadOnly(runs);
        }
    }
}
