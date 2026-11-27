using System;
using System.IO;
using System.Text;

namespace PsdUiWorkbench.Tests
{
    // 独立写入最小 PSD/PSB 数据，不使用被测解码器生成预期像素。
    internal static class PsdImagePixelSourceFixture
    {
        internal sealed class Layer
        {
            public int Id;
            public string Name = "L";
            public int Left;
            public int Top;
            public int Width = 1;
            public int Height = 1;
            public byte[] Rgba = { 11, 22, 33, 255 };
            public byte Opacity = 255;
            public string Blend = "norm";
            public bool Clipped;
            public int Divider;
            public string ExtraTag;
            public byte[] ExtraData = { 0, 0, 0, 0 };
            public (string Key, byte[] Data)[] Tags = Array.Empty<(string, byte[])>();
            public byte[] Mask;
            public int MaskLeft;
            public int MaskTop;
            public byte MaskDefault = 255;
            public byte MaskFlags;
        }

        internal static byte[] Build(Layer[] layers, int depth = 8, bool psb = false, bool icc = false, int colorMode = 3,
            byte[] iccProfile = null)
        {
            return Bytes(w =>
            {
                Text(w, "8BPS"); U16(w, psb ? 2 : 1); w.Write(new byte[6]);
                U16(w, 3); U32(w, 8); U32(w, 8); U16(w, depth); U16(w, colorMode);
                U32(w, 0);
                byte[] resources = icc || iccProfile != null ? Bytes(r =>
                {
                    byte[] profile = iccProfile ?? new byte[4];
                    Text(r, "8BIM"); U16(r, 1039); U16(r, 0); U32(r, profile.Length); r.Write(profile);
                    if ((profile.Length & 1) != 0) r.Write((byte)0);
                }) : Array.Empty<byte>();
                U32(w, resources.Length); w.Write(resources);
                byte[] layerInfo = Bytes(info =>
                {
                    U16(info, layers.Length);
                    foreach (var layer in layers) WriteRecord(info, layer, depth, psb);
                    foreach (var layer in layers)
                    {
                        for (int c = 0; layer.Divider == 0 && c < 4; c++)
                        {
                            U16(info, 0);
                            for (int p = 0; p < layer.Width * layer.Height; p++)
                            {
                                info.Write(layer.Rgba[p * 4 + c]);
                                if (depth == 16) info.Write((byte)0);
                            }
                        }
                        if (layer.Mask != null) { U16(info, 0); info.Write(layer.Mask); }
                    }
                    if ((info.BaseStream.Length & 1) != 0) info.Write((byte)0);
                });
                byte[] section = Bytes(s =>
                {
                    Length(s, layerInfo.Length, psb); s.Write(layerInfo); U32(s, 0);
                });
                Length(w, section.Length, psb); w.Write(section);
                U16(w, 0); w.Write(new byte[8 * 8 * 3 * (depth / 8)]);
            });
        }

        private static void WriteRecord(BinaryWriter w, Layer layer, int depth, bool psb)
        {
            bool marker = layer.Divider != 0;
            U32(w, layer.Top); U32(w, layer.Left);
            U32(w, layer.Top + (marker ? 0 : layer.Height)); U32(w, layer.Left + (marker ? 0 : layer.Width));
            U16(w, (marker ? 0 : 4) + (layer.Mask == null ? 0 : 1));
            if (!marker)
            {
                for (int c = 0; c < 4; c++)
                {
                    U16(w, c == 3 ? -1 : c);
                    Length(w, 2 + layer.Width * layer.Height * (depth / 8), psb);
                }
            }
            if (layer.Mask != null) { U16(w, -2); Length(w, layer.Mask.Length + 2, psb); }
            Text(w, "8BIM"); Text(w, layer.Blend);
            w.Write(layer.Opacity); w.Write((byte)(layer.Clipped ? 1 : 0)); U16(w, 0);
            byte[] extra = Bytes(e =>
            {
                if (layer.Mask == null) U32(e, 0);
                else
                {
                    U32(e, 20); U32(e, layer.MaskTop); U32(e, layer.MaskLeft);
                    U32(e, layer.MaskTop + 1); U32(e, layer.MaskLeft + layer.Mask.Length);
                    e.Write(layer.MaskDefault); e.Write(layer.MaskFlags); U16(e, 0);
                }
                U32(e, 0);
                e.Write((byte)layer.Name.Length);
                Text(e, layer.Name);
                e.Write(new byte[(4 - ((layer.Name.Length + 1) % 4)) % 4]);
                Tag(e, "lyid", Bytes(id => U32(id, layer.Id)));
                if (marker) Tag(e, "lsct", Bytes(d => U32(d, layer.Divider)));
                if (layer.ExtraTag != null) Tag(e, layer.ExtraTag, layer.ExtraData);
                foreach (var item in layer.Tags) Tag(e, item.Key, item.Data);
            });
            U32(w, extra.Length); w.Write(extra);
        }

        internal static Layer SolidRectangle(int id, bool rounded = false)
        {
            var color = Bytes(w =>
            {
                U32(w, 16);
                DescriptorHeader(w, "null", 1); Key(w, "Clr "); Text(w, "Objc");
                DescriptorHeader(w, "RGBC", 3);
                foreach (var channel in new[] { ("Rd  ", 32d), ("Grn ", 128d), ("Bl  ", 224d) })
                {
                    Key(w, channel.Item1); Text(w, "doub");
                    long bits = BitConverter.DoubleToInt64Bits(channel.Item2);
                    U32(w, (int)(bits >> 32)); U32(w, (int)bits);
                }
            });
            var mask = Bytes(w =>
            {
                U32(w, 3); U32(w, 0);
                U16(w, 6); w.Write(new byte[24]);
                U16(w, 8); w.Write(new byte[24]);
                var points = rounded
                    ? new[] { (2, 1), (6, 1), (7, 2), (7, 5), (6, 6), (2, 6), (1, 5), (1, 2) }
                    : new[] { (1, 1), (7, 1), (7, 6), (1, 6) };
                U16(w, 0); U16(w, points.Length); U16(w, 1); w.Write(new byte[20]);
                for (int i = 0; i < points.Length; i++)
                {
                    var (x, y) = points[i];
                    var (prevX, prevY) = points[(i + points.Length - 1) % points.Length];
                    var (nextX, nextY) = points[(i + 1) % points.Length];
                    void Coord(double a, double b) { U32(w, (int)(b * (1 << 21))); U32(w, (int)(a * (1 << 21))); }
                    U16(w, 1);
                    bool horizontal = y == 1 || y == 6;
                    Coord(rounded && horizontal ? (x + prevX) * 0.5 : x,
                        rounded && !horizontal ? (y + prevY) * 0.5 : y);
                    Coord(x, y);
                    Coord(rounded && horizontal ? (x + nextX) * 0.5 : x,
                        rounded && !horizontal ? (y + nextY) * 0.5 : y);
                }
                // Photoshop 保存的 vmsk 块可含四字节对齐填充。
                if (rounded) U16(w, 0);
            });
            var tags = new System.Collections.Generic.List<(string, byte[])> { ("SoCo", color), ("vmsk", mask) };
            if (rounded) tags.Add(("vogk", Bytes(w =>
            {
                U32(w, 1); U32(w, 16);
                DescriptorHeader(w, "null", 1); Key(w, "keyDescriptorList"); Text(w, "VlLs"); U32(w, 1);
                Text(w, "Objc"); DescriptorHeader(w, "null", 1); Key(w, "keyOriginType"); Text(w, "long"); U32(w, 2);
            })));
            return new Layer { Id = id, Name = rounded ? "Rounded" : "Rectangle", Width = 8, Height = 8,
                Rgba = new byte[8 * 8 * 4], Opacity = 128, Tags = tags.ToArray() };
        }

        private static void Key(BinaryWriter w, string value) { U32(w, value.Length == 4 ? 0 : value.Length); Text(w, value); }
        private static void DescriptorHeader(BinaryWriter w, string type, int count)
        { U32(w, 0); Key(w, type); U32(w, count); }

        private static void Tag(BinaryWriter w, string key, byte[] data)
        {
            Text(w, "8BIM"); Text(w, key); U32(w, data.Length); w.Write(data);
        }

        private static byte[] Bytes(Action<BinaryWriter> action)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            { action(writer); writer.Flush(); return stream.ToArray(); }
        }

        private static void Text(BinaryWriter w, string value) => w.Write(Encoding.ASCII.GetBytes(value));
        private static void U16(BinaryWriter w, int value) { w.Write((byte)(value >> 8)); w.Write((byte)value); }
        private static void U32(BinaryWriter w, int value)
        { w.Write((byte)(value >> 24)); w.Write((byte)(value >> 16)); w.Write((byte)(value >> 8)); w.Write((byte)value); }
        private static void Length(BinaryWriter w, int value, bool psb)
        { if (psb) U32(w, 0); U32(w, value); }
    }
}
