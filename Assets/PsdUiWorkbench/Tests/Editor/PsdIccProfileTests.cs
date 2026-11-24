using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using PsdUiWorkbench.Infrastructure;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdIccProfileTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void ExactStandardTransformsPreserveChannels(bool legacy)
        {
            var result = PsdIccProfile.Inspect(PsdIccProfileFixture.Build(legacy));
            Assert.That(result.IsVerifiedSrgb, Is.True, result.Diagnostic);
            Assert.That(result.Diagnostic, Does.Contain("RGB/alpha"));
            Assert.That(result.Diagnostic, Does.Contain("不额外转换"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NamesAndTimestampsAreNotTransformIdentity(bool legacy)
        {
            var bytes = PsdIccProfileFixture.Build(legacy, description: "自有测试配置，不含标准名称");
            bytes[24] = 7; bytes[25] = 232;
            var result = PsdIccProfile.Inspect(bytes);
            Assert.That(result.IsVerifiedSrgb, Is.True, result.Diagnostic);
            Assert.That(result.Description, Is.EqualTo("自有测试配置，不含标准名称"));
        }

        [TestCase(false, "rTRC")]
        [TestCase(true, "rTRC")]
        [TestCase(false, "rXYZ")]
        [TestCase(true, "rXYZ")]
        public void SrgbNameCannotAuthorizeChangedTransform(bool legacy, string signature)
        {
            var bytes = PsdIccProfileFixture.Build(legacy);
            int offset = PsdIccProfileFixture.TagOffset(bytes, signature);
            bytes[offset + (signature == "rTRC" ? 15 : 19)] ^= 1;
            AssertRejected(bytes);
        }

        [TestCase("A2B0")]
        [TestCase("B2A0")]
        [TestCase("chad")]
        [TestCase("zzzz")]
        public void AdditionalTransformOrUnknownTagIsRejected(string tag)
        {
            AssertRejected(PsdIccProfileFixture.Build(extraTag: tag));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SharedCurveStorageIsLegal(bool legacy)
        {
            var result = PsdIccProfile.Inspect(PsdIccProfileFixture.Build(legacy, sharedTrc: true));
            Assert.That(result.IsVerifiedSrgb, Is.True, result.Diagnostic);
        }

        [TestCase(8, 3)]
        [TestCase(8, 2)]
        [TestCase(12, 0)]
        [TestCase(16, 0)]
        [TestCase(20, 0)]
        [TestCase(36, 0)]
        [TestCase(68, 1)]
        [TestCase(67, 3)]
        [TestCase(67, 255)]
        public void UnsupportedHeadersAreRejected(int offset, byte value)
        {
            var bytes = PsdIccProfileFixture.Build();
            bytes[offset] = value;
            AssertRejected(bytes);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void RelativeRenderingIntentsAreSupported(int intent)
        {
            var bytes = PsdIccProfileFixture.Build();
            PsdIccProfileFixture.Put32(bytes, 64, (uint)intent);
            Assert.That(PsdIccProfile.Inspect(bytes).IsVerifiedSrgb, Is.True);
        }

        [Test]
        public void LegacyTransformCannotUseMajorFour()
        {
            var bytes = PsdIccProfileFixture.Build(true);
            bytes[8] = 4;
            AssertRejected(bytes);
        }

        [Test]
        public void AllTruncationsFailSafely()
        {
            var bytes = PsdIccProfileFixture.Build();
            for (int size = 0; size < bytes.Length; size++)
            {
                var truncated = new byte[size];
                Buffer.BlockCopy(bytes, 0, truncated, 0, size);
                if (size >= 4) PsdIccProfileFixture.Put32(truncated, 0, (uint)size);
                Assert.That(PsdIccProfile.Inspect(truncated).IsVerifiedSrgb, Is.False, "截断长度：" + size);
            }
        }

        [Test]
        public void BadCountsOffsetsSizesAndDuplicateSignaturesFailSafely()
        {
            foreach (var mutation in new Action<byte[]>[]
            {
                b => PsdIccProfileFixture.Put32(b, 0, uint.MaxValue),
                b => PsdIccProfileFixture.Put32(b, 128, uint.MaxValue),
                b => PsdIccProfileFixture.Put32(b, 136, uint.MaxValue),
                b => PsdIccProfileFixture.Put32(b, 140, uint.MaxValue),
                b => PsdIccProfileFixture.Put32(b, 136, 128),
                b => PsdIccProfileFixture.Put32(b, 136, 229),
                b => PsdIccProfileFixture.Put32(b, 140, 4),
                b => Buffer.BlockCopy(b, 132, b, 144, 4),
                b => b[PsdIccProfileFixture.TagOffset(b, "rTRC") + 4] = 1
            })
            {
                var bytes = PsdIccProfileFixture.Build();
                mutation(bytes);
                AssertRejected(bytes);
            }
            AssertRejected(new byte[4 * 1024 * 1024 + 1]);
        }

        [Test]
        public void MetadataCannotHideOrPartiallyOverlapTransform()
        {
            var bytes = PsdIccProfileFixture.Build();
            int descEntry = 132 + 7 * 12;
            PsdIccProfileFixture.Put32(bytes, descEntry + 4, (uint)PsdIccProfileFixture.TagOffset(bytes, "rXYZ"));
            PsdIccProfileFixture.Put32(bytes, descEntry + 8, 20);
            AssertRejected(bytes);
            bytes = PsdIccProfileFixture.Build();
            PsdIccProfileFixture.Put32(bytes, descEntry + 4, (uint)PsdIccProfileFixture.TagOffset(bytes, "rXYZ") + 4);
            PsdIccProfileFixture.Put32(bytes, descEntry + 8, 8);
            AssertRejected(bytes);
        }

        [Test]
        public void OnlyLegacyZeroBlackPointIsAllowed()
        {
            var bytes = PsdIccProfileFixture.Build(true, extraTag: "bkpt");
            Assert.That(PsdIccProfile.Inspect(bytes).IsVerifiedSrgb, Is.True);
            bytes[PsdIccProfileFixture.TagOffset(bytes, "bkpt") + 19] = 1;
            AssertRejected(bytes);
            AssertRejected(PsdIccProfileFixture.Build(extraTag: "bkpt"));
        }

        [Test]
        public void NullAndMalformedDescriptionAreSafe()
        {
            Assert.That(PsdIccProfile.Inspect(null).IsVerifiedSrgb, Is.False);
            var bytes = PsdIccProfileFixture.Build();
            PsdIccProfileFixture.Put32(bytes, PsdIccProfileFixture.TagOffset(bytes, "desc") + 20, uint.MaxValue);
            Assert.That(PsdIccProfile.Inspect(bytes).IsVerifiedSrgb, Is.True);
        }

        private static void AssertRejected(byte[] bytes)
        {
            var result = PsdIccProfile.Inspect(bytes);
            Assert.That(result.IsVerifiedSrgb, Is.False);
            Assert.That(result.Diagnostic, Does.Contain("转换为sRGB"));
            Assert.That(result.Diagnostic, Does.Contain("不是仅指定配置"));
            Assert.That(result.Diagnostic, Does.Contain("不会校色"));
        }
    }

    // 仅生成测试所有的最小配置，不加载或分发系统 ICC 文件。
    internal static class PsdIccProfileFixture
    {
        internal static byte[] Build(bool legacy = false, string description = "sRGB", bool sharedTrc = false, string extraTag = null)
        {
            var tags = new List<KeyValuePair<string, byte[]>>();
            tags.Add(Pair("wtpt", Xyz(legacy ? 62289u : 63190u, 65536, legacy ? 71372u : 54061u)));
            tags.Add(Pair("rXYZ", Xyz(28578, 14581, 912)));
            tags.Add(Pair("gXYZ", Xyz(25241, 46981, 6362)));
            tags.Add(Pair("bXYZ", Xyz(9376, 3972, 46799)));
            byte[] curve;
            if (legacy)
            {
                curve = Type("curv", 12 + 1024 * 2);
                Put32(curve, 8, 1024);
                for (int i = 0; i < 1024; i++)
                {
                    double x = i / 1023.0;
                    double linear = x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
                    int value = (int)Math.Floor(linear * 65535 + 0.5);
                    curve[12 + i * 2] = (byte)(value >> 8);
                    curve[13 + i * 2] = (byte)value;
                }
            }
            else
            {
                curve = Type("para", 40);
                curve[9] = 4;
                var parameters = new uint[] { 157286, 62119, 3417, 5072, 2651, 0, 0 };
                for (int i = 0; i < parameters.Length; i++) Put32(curve, 12 + i * 4, parameters[i]);
            }
            tags.Add(Pair("rTRC", curve)); tags.Add(Pair("gTRC", curve)); tags.Add(Pair("bTRC", curve));
            byte[] text = Encoding.BigEndianUnicode.GetBytes(description);
            var desc = Type("mluc", 28 + text.Length);
            Put32(desc, 8, 1); Put32(desc, 12, 12);
            desc[16] = (byte)'z'; desc[17] = (byte)'h'; desc[18] = (byte)'C'; desc[19] = (byte)'N';
            Put32(desc, 20, (uint)text.Length); Put32(desc, 24, 28);
            Buffer.BlockCopy(text, 0, desc, 28, text.Length);
            tags.Add(Pair("desc", desc));
            if (extraTag != null) tags.Add(Pair(extraTag, extraTag == "bkpt" ? Xyz(0, 0, 0) : Type("sf32", 12)));
            int size = 132 + tags.Count * 12;
            foreach (var tag in tags) if (!sharedTrc || (tag.Key != "gTRC" && tag.Key != "bTRC")) size += Align(tag.Value.Length);
            var bytes = new byte[size];
            Put32(bytes, 0, (uint)size); bytes[8] = (byte)(legacy ? 2 : 4); bytes[9] = 0x10;
            Signature(bytes, 12, "mntr"); Signature(bytes, 16, "RGB "); Signature(bytes, 20, "XYZ "); Signature(bytes, 36, "acsp");
            Put32(bytes, 68, 63190); Put32(bytes, 72, 65536); Put32(bytes, 76, 54061);
            Put32(bytes, 128, (uint)tags.Count);
            int cursor = 132 + tags.Count * 12, curveOffset = 0;
            for (int i = 0; i < tags.Count; i++)
            {
                var tag = tags[i];
                bool share = sharedTrc && (tag.Key == "gTRC" || tag.Key == "bTRC");
                int offset = share ? curveOffset : cursor;
                Signature(bytes, 132 + i * 12, tag.Key);
                Put32(bytes, 136 + i * 12, (uint)offset); Put32(bytes, 140 + i * 12, (uint)tag.Value.Length);
                if (!share)
                {
                    Buffer.BlockCopy(tag.Value, 0, bytes, offset, tag.Value.Length);
                    cursor += Align(tag.Value.Length);
                }
                if (tag.Key == "rTRC") curveOffset = offset;
            }
            return bytes;
        }

        internal static int TagOffset(byte[] bytes, string signature)
        {
            int count = (int)Get32(bytes, 128);
            for (int i = 0; i < count; i++)
                if (Encoding.ASCII.GetString(bytes, 132 + i * 12, 4) == signature) return (int)Get32(bytes, 136 + i * 12);
            throw new ArgumentException("测试标签不存在：" + signature);
        }

        internal static void Put32(byte[] bytes, int offset, uint value)
        {
            bytes[offset] = (byte)(value >> 24); bytes[offset + 1] = (byte)(value >> 16);
            bytes[offset + 2] = (byte)(value >> 8); bytes[offset + 3] = (byte)value;
        }
        private static uint Get32(byte[] bytes, int offset) => ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];
        private static int Align(int length) => (length + 3) & ~3;
        private static KeyValuePair<string, byte[]> Pair(string signature, byte[] data) => new KeyValuePair<string, byte[]>(signature, data);
        private static void Signature(byte[] bytes, int offset, string value) => Buffer.BlockCopy(Encoding.ASCII.GetBytes(value), 0, bytes, offset, 4);
        private static byte[] Type(string type, int size) { var bytes = new byte[size]; Signature(bytes, 0, type); return bytes; }
        private static byte[] Xyz(uint x, uint y, uint z)
        {
            var bytes = Type("XYZ ", 20); Put32(bytes, 8, x); Put32(bytes, 12, y); Put32(bytes, 16, z); return bytes;
        }
    }
}
