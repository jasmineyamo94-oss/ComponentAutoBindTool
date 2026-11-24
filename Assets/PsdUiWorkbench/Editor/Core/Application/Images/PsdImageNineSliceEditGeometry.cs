using System;

namespace PsdUiWorkbench.Core
{
    public enum PsdImageNineSliceEdge
    {
        Left,
        Bottom,
        Right,
        Top
    }

    public readonly struct PsdImageNineSliceDisplayRect
    {
        public readonly double X;
        public readonly double Y;
        public readonly double Width;
        public readonly double Height;

        public PsdImageNineSliceDisplayRect(double x, double y, double width, double height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }
    }

    public static class PsdImageNineSliceEditGeometry
    {
        public static bool IsValid(PsdImageBorder border, int width, int height)
        {
            return width > 0 && height > 0 && border.Left >= 0 && border.Right >= 0 &&
                border.Bottom >= 0 && border.Top >= 0 &&
                (long)border.Left + border.Right < width && (long)border.Bottom + border.Top < height;
        }

        public static PsdImageNineSliceDisplayRect Fit(int width, int height,
            double x, double y, double availableWidth, double availableHeight)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (!Finite(x) || !Finite(y) || !Finite(availableWidth) || !Finite(availableHeight) ||
                availableWidth <= 0 || availableHeight <= 0) return default;
            double scale = Math.Min(availableWidth / width, availableHeight / height);
            double displayWidth = width * scale;
            double displayHeight = height * scale;
            return new PsdImageNineSliceDisplayRect(x + (availableWidth - displayWidth) / 2,
                y + (availableHeight - displayHeight) / 2, displayWidth, displayHeight);
        }

        public static int PixelX(double localX, PsdImageNineSliceDisplayRect rect, int width)
        {
            ValidateMapping(localX, rect.Width, width);
            return Snap((localX - rect.X) / rect.Width * width, width);
        }

        // UI 的 Y 轴朝下，原始 RGBA 与边界的 Bottom 坐标朝上。
        public static int PixelY(double localY, PsdImageNineSliceDisplayRect rect, int height)
        {
            ValidateMapping(localY, rect.Height, height);
            return Snap((1 - (localY - rect.Y) / rect.Height) * height, height);
        }

        public static double DisplayX(int pixelX, PsdImageNineSliceDisplayRect rect, int width)
        {
            ValidateMapping(pixelX, rect.Width, width);
            return rect.X + (double)pixelX / width * rect.Width;
        }

        public static double DisplayY(int pixelY, PsdImageNineSliceDisplayRect rect, int height)
        {
            ValidateMapping(pixelY, rect.Height, height);
            return rect.Y + (1 - (double)pixelY / height) * rect.Height;
        }

        public static PsdImageBorder MoveLine(PsdImageBorder border, int width, int height,
            PsdImageNineSliceEdge edge, double localX, double localY, PsdImageNineSliceDisplayRect rect)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            int left = Clamp(border.Left, 0, width - 1);
            int right = Clamp(border.Right, 0, width - left - 1);
            int bottom = Clamp(border.Bottom, 0, height - 1);
            int top = Clamp(border.Top, 0, height - bottom - 1);
            switch (edge)
            {
                case PsdImageNineSliceEdge.Left:
                    left = Clamp(PixelX(localX, rect, width), 0, width - right - 1);
                    break;
                case PsdImageNineSliceEdge.Right:
                    right = Clamp(width - PixelX(localX, rect, width), 0, width - left - 1);
                    break;
                case PsdImageNineSliceEdge.Bottom:
                    bottom = Clamp(PixelY(localY, rect, height), 0, height - top - 1);
                    break;
                case PsdImageNineSliceEdge.Top:
                    top = Clamp(height - PixelY(localY, rect, height), 0, height - bottom - 1);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(edge));
            }
            return new PsdImageBorder(left, bottom, right, top);
        }

        private static int Snap(double value, int max) =>
            (int)Math.Round(Math.Max(0, Math.Min(max, value)), MidpointRounding.AwayFromZero);

        private static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(max, value));
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private static void ValidateMapping(double coordinate, double extent, int pixels)
        {
            if (!Finite(coordinate) || !Finite(extent) || extent <= 0 || pixels <= 0)
                throw new ArgumentOutOfRangeException(nameof(coordinate), "图片显示区域或坐标无效。");
        }
    }
}
