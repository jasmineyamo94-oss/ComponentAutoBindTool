using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PsdUiWorkbench.Infrastructure
{
    internal sealed class PsdIccProfileInfo
    {
        public bool IsVerifiedSrgb { get; }
        public string Description { get; }
        public string Diagnostic { get; }

        internal PsdIccProfileInfo(bool verified, string description, string diagnostic)
        {
            IsVerifiedSrgb = verified;
            Description = description;
            Diagnostic = diagnostic;
        }
    }

    internal static class PsdIccProfile
    {
        private const int MaximumSize = 4 * 1024 * 1024;
        private static readonly string[] TransformOrder = { "wtpt", "rXYZ", "gXYZ", "bXYZ", "rTRC", "gTRC", "bTRC" };
        private const string GoogleHash = "d189fa86d550f7345ca100a5a91a36201a038c2d55153dae6f83b809ae73de37";
        private const string LegacyHash = "ac0fecc9df69ecc2a921bd8260149817855c9c17b5dabdd84a8f3ef146b36105";
        private const string Advice = "未将嵌入 ICC 转换为 sRGB。请用支持 ICC 的工具“转换为sRGB”（不是仅指定配置），或仅在已有可信 sRGB 参考图时显式原始输出对照；该选项不会校色。";

        private struct Tag
        {
            internal int Offset;
            internal int Length;
        }

        internal static PsdIccProfileInfo Inspect(byte[] data)
        {
            if (data == null) return new PsdIccProfileInfo(false, "无 ICC", "未嵌入 ICC。");
            string description = "未知 ICC";
            try
            {
                if (data.Length < 132 || data.Length > MaximumSize || U32(data, 0) != (uint)data.Length)
                    return Reject(description, "ICC 声明长度无效。");
                int major = data[8];
                if ((major != 2 && major != 4) || Text(data, 12) != "mntr" || Text(data, 16) != "RGB " ||
                    Text(data, 20) != "XYZ " || Text(data, 36) != "acsp" || U32(data, 64) > 2 ||
                    U32(data, 68) != 63190 || U32(data, 72) != 65536 || U32(data, 76) != 54061)
                    return Reject(description, "ICC 头部、版本、D50 或渲染意图不受支持。");
                uint count = U32(data, 128);
                if (count > 17 || count > (uint)(data.Length - 132) / 12) return Reject(description, "ICC 标签表越界或含未验证标签。");
                int tableEnd = 132 + (int)count * 12;
                var tags = new Dictionary<string, Tag>(StringComparer.Ordinal);
                for (int i = 0; i < (int)count; i++)
                {
                    int entry = 132 + i * 12;
                    string name = Text(data, entry);
                    uint offset = U32(data, entry + 4), length = U32(data, entry + 8);
                    if (tags.ContainsKey(name) || offset < (uint)tableEnd || (offset & 3) != 0 || length < 8 ||
                        offset > (uint)data.Length || length > (uint)data.Length - offset)
                        return Reject(description, "ICC 标签重复或数据范围无效。");
                    var tag = new Tag { Offset = (int)offset, Length = (int)length };
                    // 仅完全相同的数据区可共享；禁止元数据与变换数据部分重叠。
                    foreach (var existing in tags.Values)
                        if (tag.Offset < existing.Offset + existing.Length && existing.Offset < tag.Offset + tag.Length &&
                            (tag.Offset != existing.Offset || tag.Length != existing.Length))
                            return Reject(description, "ICC 标签数据重叠。");
                    if (U32(data, tag.Offset + 4) != 0) return Reject(description, "ICC 标签保留字段无效。");
                    tags.Add(name, tag);
                }
                if (tags.TryGetValue("desc", out var desc)) description = ReadDescription(data, desc) ?? description;
                foreach (var pair in tags)
                {
                    string name = pair.Key;
                    bool transform = Array.IndexOf(TransformOrder, name) >= 0;
                    bool metadata = name == "desc" || name == "cprt" || (major == 2 &&
                        (name == "bkpt" || name == "dmnd" || name == "dmdd" || name == "vued" || name == "view" ||
                         name == "lumi" || name == "meas" || name == "tech"));
                    if (!transform && !metadata) return Reject(description, "ICC 含未验证标签：" + name + "。");
                    if (name == "bkpt" && (pair.Value.Length != 20 || Text(data, pair.Value.Offset) != "XYZ " ||
                        U32(data, pair.Value.Offset + 8) != 0 || U32(data, pair.Value.Offset + 12) != 0 || U32(data, pair.Value.Offset + 16) != 0))
                        return Reject(description, "ICC 黑点不受支持。");
                    // 元数据不得复用任何变换标签的数据区。
                    if (metadata)
                        foreach (string key in TransformOrder)
                            if (tags.TryGetValue(key, out var t) && t.Offset == pair.Value.Offset)
                                return Reject(description, "ICC 元数据覆盖变换标签。");
                }
                using (var bytes = new MemoryStream())
                {
                    foreach (string name in TransformOrder)
                    {
                        if (!tags.TryGetValue(name, out var tag)) return Reject(description, "ICC 缺少变换标签。");
                        int expectedLength = name.EndsWith("TRC", StringComparison.Ordinal) ? (major == 4 ? 40 : 2060) : 20;
                        if (tag.Length != expectedLength) return Reject(description, "ICC 变换标签长度不匹配。");
                        byte[] signature = Encoding.ASCII.GetBytes(name);
                        bytes.Write(signature, 0, 4);
                        uint length = (uint)tag.Length;
                        bytes.WriteByte((byte)(length >> 24)); bytes.WriteByte((byte)(length >> 16));
                        bytes.WriteByte((byte)(length >> 8)); bytes.WriteByte((byte)length);
                        bytes.Write(data, tag.Offset, tag.Length);
                    }
                    using (var sha = SHA256.Create())
                    {
                        string hash = BitConverter.ToString(sha.ComputeHash(bytes.ToArray())).Replace("-", "").ToLowerInvariant();
                        if ((major == 4 && hash == GoogleHash) || (major == 2 && hash == LegacyHash))
                            return new PsdIccProfileInfo(true, description, "已验证标准 sRGB 变换；保持原始 RGB/alpha，不额外转换。");
                    }
                }
                return Reject(description, "ICC 变换不在精确验证名单中。");
            }
            catch (Exception exception) when (exception is ArgumentException || exception is IndexOutOfRangeException || exception is CryptographicException || exception is OverflowException)
            {
                return Reject(description, "ICC 数据无法安全解析。");
            }
        }

        private static PsdIccProfileInfo Reject(string description, string reason) => new PsdIccProfileInfo(false, description, reason + Advice);
        private static uint U32(byte[] data, int offset) => ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
        private static string Text(byte[] data, int offset) => Encoding.ASCII.GetString(data, offset, 4);

        private static string ReadDescription(byte[] data, Tag tag)
        {
            string type = Text(data, tag.Offset);
            if (type == "desc" && tag.Length >= 12)
            {
                uint length = U32(data, tag.Offset + 8);
                if (length > 0 && length <= 1024 && length <= (uint)tag.Length - 12)
                    return Clean(Encoding.ASCII.GetString(data, tag.Offset + 12, (int)length));
            }
            if (type == "mluc" && tag.Length >= 16)
            {
                uint count = U32(data, tag.Offset + 8), size = U32(data, tag.Offset + 12);
                if (size != 12 || count == 0 || count > (uint)(tag.Length - 16) / 12) return null;
                uint length = U32(data, tag.Offset + 20), offset = U32(data, tag.Offset + 24);
                if (length > 0 && length <= 2048 && (length & 1) == 0 && offset >= 16 + count * 12 &&
                    offset <= (uint)tag.Length && length <= (uint)tag.Length - offset)
                    return Clean(Encoding.BigEndianUnicode.GetString(data, tag.Offset + (int)offset, (int)length));
            }
            return null;
        }

        private static string Clean(string value)
        {
            var text = new StringBuilder();
            foreach (char c in value) if (!char.IsControl(c)) text.Append(c);
            return text.Length == 0 ? null : text.ToString();
        }
    }
}
