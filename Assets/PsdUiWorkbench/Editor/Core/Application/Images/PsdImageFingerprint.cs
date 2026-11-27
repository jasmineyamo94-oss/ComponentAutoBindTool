using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PsdUiWorkbench.Core
{
    public static class PsdImageFingerprint
    {
        // 比较 PSD 解码像素时不包含任何九宫格决策；与旧 Simple 指纹同格式，可有据兼容。
        public static string ComputeSourcePixels(PsdImagePixels pixels) => Compute(pixels, default, false);

        public static string Compute(PsdImagePixels pixels, PsdImageBorder border, bool isSliced)
        {
            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            // 固定小端序头部包含尺寸、四边界和渲染方式；透明像素的 RGB 也原样参与哈希。
            var header = new byte[25];
            WriteInt(header, 0, pixels.Width);
            WriteInt(header, 4, pixels.Height);
            WriteInt(header, 8, border.Left);
            WriteInt(header, 12, border.Bottom);
            WriteInt(header, 16, border.Right);
            WriteInt(header, 20, border.Top);
            header[24] = isSliced ? (byte)1 : (byte)0;
            using (var sha = SHA256.Create())
            {
                sha.TransformBlock(header, 0, header.Length, header, 0);
                sha.TransformFinalBlock(pixels.Rgba, 0, pixels.Rgba.Length);
                var result = new StringBuilder(64);
                foreach (byte value in sha.Hash) result.Append(value.ToString("x2", CultureInfo.InvariantCulture));
                return result.ToString();
            }
        }

        private static void WriteInt(byte[] target, int offset, int value)
        {
            target[offset] = (byte)value;
            target[offset + 1] = (byte)(value >> 8);
            target[offset + 2] = (byte)(value >> 16);
            target[offset + 3] = (byte)(value >> 24);
        }
    }
}
