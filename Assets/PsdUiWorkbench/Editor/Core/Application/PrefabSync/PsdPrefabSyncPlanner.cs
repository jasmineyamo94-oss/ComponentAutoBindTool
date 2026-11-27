using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    /// <summary>同一稳定身份在一个数据列中的值；null 列表示该对象不存在。</summary>
    [Serializable]
    public sealed class PsdSyncValues
    {
        public string Name;
        public bool Visible;
        public bool HasPosition;
        public float X, Y;
        public int ParentId, Order;
    }

    /// <summary>三列分别保存原始 PSD、工作台有效计划、最终 Prefab；不得用工作台值替代 PSD 原值。</summary>
    [Serializable]
    public sealed class PsdSyncEntry
    {
        public int LayerId;
        public long FileId;
        // Unity 的内联序列化会为 null 普通类生成空对象；显式保存存在性，防止重载后把缺失列当成节点。
        public int PresentColumns;
        public PsdSyncValues PsdData, WorkbenchData, PrefabData;
        public PsdSyncValues Psd { get => (PresentColumns & 1) != 0 ? PsdData : null; set => SetColumn(1, ref PsdData, value); }
        public PsdSyncValues Workbench { get => (PresentColumns & 2) != 0 ? WorkbenchData : null; set => SetColumn(2, ref WorkbenchData, value); }
        public PsdSyncValues Prefab { get => (PresentColumns & 4) != 0 ? PrefabData : null; set => SetColumn(4, ref PrefabData, value); }
        private void SetColumn(int bit, ref PsdSyncValues column, PsdSyncValues value)
        {
            column = value;
            PresentColumns = value == null ? PresentColumns & ~bit : PresentColumns | bit;
        }
        // -1 兼容完整导出基线；0 表示仅关联。每一位为 1 << (int)PsdSyncField。
        public int BaselineFields = -1;
        // 已审核字段若采用原始 PSD 而工作台覆盖未变，记住该选择，避免下次比较反向推荐旧覆盖。
        public int PsdPreferredFields;
    }

    // Visibility 的编号保留给历史序列化数据，不再参与审核。
    public enum PsdSyncField { Presence, Name, Visibility, Position, Parent, Order, ScrollList }
    public enum PsdSyncStatus { SourceOnly, PrefabOnly, Conflict, Unbased, Unmapped, Consistent }

    /// <summary>审核结果。CanApply 表示可明确采用候选，不表示自动批准；冲突及无基线必须由界面确认。</summary>
    public sealed class PsdSyncDifference
    {
        public int LayerId;
        public PsdSyncField Field;
        public PsdSyncStatus Status;
        public string Baseline, Psd, Workbench, Prefab;
        public string Proposed;
        public bool CanApply;
        public bool HasSourceConflict;
        // 独立副本，位置补丁等读取此值；完整 Unity 名称必须读取 Proposed。
        public PsdSyncValues ApplyValues;
    }

    /// <summary>
    /// 纯比较，不查找资产、不补配身份、不写入。PrefabOnly 默认不允许覆盖；双源各自改变且不等时禁止写入。
    /// 无基线采用当前 Workbench 作为候选（不是变化归因），调用方必须明确确认。
    /// 名称及同父级、已知基线的位置可逐字段写入；显隐不参与审核。
    /// </summary>
    public static class PsdPrefabSyncPlanner
    {
        private const int AllFields = (1 << 6) - 1;
        private static readonly PsdSyncField[] ReviewFields =
        {
            PsdSyncField.Presence, PsdSyncField.Name, PsdSyncField.Position, PsdSyncField.Parent, PsdSyncField.Order
        };

        public static IReadOnlyList<PsdSyncDifference> Compare(IEnumerable<PsdSyncEntry> baseline,
            IEnumerable<PsdSyncEntry> current)
        {
            var previous = Materialize(baseline);
            var latest = Materialize(current);
            var oldGroups = previous.GroupBy(e => e.LayerId).ToDictionary(g => g.Key, g => g.ToList());
            var newGroups = latest.GroupBy(e => e.LayerId).ToDictionary(g => g.Key, g => g.ToList());
            var duplicateFiles = DuplicateFiles(previous).Concat(DuplicateFiles(latest)).ToHashSet();
            var result = new List<PsdSyncDifference>();
            // 排序仅用于稳定呈现，不作身份推断。
            foreach (int id in oldGroups.Keys.Union(newGroups.Keys).OrderBy(id => id))
            {
                oldGroups.TryGetValue(id, out var oldRows);
                newGroups.TryGetValue(id, out var newRows);
                var before = oldRows == null ? null : oldRows[0];
                var now = newRows == null ? null : newRows[0];
                bool unmapped = now == null || now.FileId == 0 ||
                    (oldRows != null && oldRows.Count != 1) || (newRows != null && newRows.Count != 1) ||
                    (now != null && duplicateFiles.Contains(now.FileId)) ||
                    (before != null && before.FileId != 0 && now != null && before.FileId != now.FileId);
                foreach (var field in ReviewFields)
                    result.Add(CompareField(id, before, now, field, unmapped));
            }
            return result.AsReadOnly();
        }

        /// <summary>
        /// 只推进一个已重读核实且目标等于所选源的字段，返回深复制；不将未处理字段一并标为已审核。
        /// Presence 变化使原有字段基线失效，必须分别重新确认，绝不继承删除前对象的字段基线。
        /// </summary>
        public static PsdSyncEntry Advance(PsdSyncEntry baseline, PsdSyncEntry verified, PsdSyncField field)
        {
            if (verified == null) throw new ArgumentNullException(nameof(verified));
            if (!Enum.IsDefined(typeof(PsdSyncField), field)) throw new ArgumentOutOfRangeException(nameof(field));
            if (field == PsdSyncField.Visibility) throw new InvalidOperationException("显隐不参与审核，不推进该字段基线。");
            if (field == PsdSyncField.ScrollList) throw new InvalidOperationException("滚动列表结构仅供审核，不能推进字段基线。");
            if (verified.FileId == 0 || (baseline != null &&
                (baseline.LayerId != verified.LayerId || (baseline.FileId != 0 && baseline.FileId != verified.FileId))))
                throw new InvalidOperationException("身份未关联或已改变，不能推进基线。");
            var difference = CompareField(verified.LayerId, baseline, verified, field, false);
            if (difference.HasSourceConflict || !VerifiedEquivalent(verified, difference, field))
                throw new InvalidOperationException("当前字段尚未核实为等价，不能推进基线。");
            bool preferPsd = SelectPsd(baseline, verified, field, CanUseBaseline(baseline, field));
            var result = baseline == null
                ? new PsdSyncEntry { LayerId = verified.LayerId, FileId = verified.FileId, BaselineFields = 0 }
                : Clone(baseline);
            result.FileId = verified.FileId;
            bool presenceChanged = field == PsdSyncField.Presence &&
                ((result.Psd == null) != (verified.Psd == null) ||
                 (result.Workbench == null) != (verified.Workbench == null) ||
                 (result.Prefab == null) != (verified.Prefab == null));
            result.Psd = AdvanceColumn(result.Psd, verified.Psd, field);
            result.Workbench = AdvanceColumn(result.Workbench, verified.Workbench, field);
            result.Prefab = AdvanceColumn(result.Prefab, verified.Prefab, field);
            result.BaselineFields = (presenceChanged ? 0 : result.BaselineFields & AllFields) | (1 << (int)field);
            result.PsdPreferredFields = (presenceChanged ? 0 : result.PsdPreferredFields) & ~(1 << (int)field);
            if (preferPsd) result.PsdPreferredFields |= 1 << (int)field;
            return result;
        }

        private static PsdSyncDifference CompareField(int id, PsdSyncEntry before, PsdSyncEntry now,
            PsdSyncField field, bool unmapped)
        {
            var row = new PsdSyncDifference
            {
                LayerId = id, Field = field,
                Baseline = before == null || !HasBaseline(before, field) ? null :
                    "PSD: " + Describe(before.Psd, field) + " | Workbench: " + Describe(before.Workbench, field) +
                    " | Prefab: " + Describe(before.Prefab, field),
                Psd = Describe(now?.Psd, field), Workbench = Describe(now?.Workbench, field),
                Prefab = Describe(now?.Prefab, field)
            };
            // 已知的非导出层保持原状时不报未配对；实际变化仍可见，且不会作为可写对象。
            if (unmapped && before?.FileId == 0 && now?.FileId == 0 && HasBaseline(before, field) &&
                before.Psd != null && now.Psd != null && before.Workbench == null && now.Workbench == null &&
                before.Prefab == null && now.Prefab == null && ObservationsEqual(before.Psd, now.Psd, field))
            {
                row.Status = PsdSyncStatus.Consistent;
                return row;
            }
            if (unmapped || now == null)
            {
                row.Status = PsdSyncStatus.Unmapped;
                return row;
            }
            bool based = CanUseBaseline(before, field);
            bool available = field == PsdSyncField.Presence || AllPresent(now);
            bool knownPosition = field != PsdSyncField.Position ||
                (KnownPosition(now.Psd) && KnownPosition(now.Workbench) && KnownPosition(now.Prefab));

            bool psdChanged = based && !Equal(before.Psd, now.Psd, field);
            bool workbenchChanged = based && !Equal(before.Workbench, now.Workbench, field);
            bool targetChanged = based && !Equal(before.Prefab, now.Prefab, field);
            if (!knownPosition && before != null && HasBaseline(before, field) &&
                ObservationsEqual(before.Psd, now.Psd, field) && ObservationsEqual(before.Workbench, now.Workbench, field) &&
                ObservationsEqual(before.Prefab, now.Prefab, field))
            {
                row.Status = PsdSyncStatus.Consistent;
                return row;
            }
            row.HasSourceConflict = psdChanged && workbenchChanged && !SourcesAgree(now.Psd, now.Workbench, field);
            if (row.HasSourceConflict)
            {
                row.Status = PsdSyncStatus.Conflict;
                return row;
            }
            // 原始 PSD 改动不能被未变的工作台覆盖遮蔽；两列同改等价或无基线时优先有效计划。
            var source = SelectPsd(before, now, field, based) ? now.Psd : now.Workbench;
            row.ApplyValues = Clone(source);
            row.Proposed = field == PsdSyncField.Name && source != null
                ? ProposedName(source.Name, before?.Prefab?.Name, now.Prefab?.Name)
                : Describe(source, field);
            bool equivalent = field == PsdSyncField.Name
                ? available && string.Equals(row.Proposed, now.Prefab.Name, StringComparison.Ordinal)
                : available && Equal(source, now.Prefab, field);
            if (based && !psdChanged && !workbenchChanged && !targetChanged)
            {
                row.Status = PsdSyncStatus.Consistent;
                return row;
            }
            if (!available)
            {
                row.Status = based ? PsdSyncStatus.Conflict : PsdSyncStatus.Unbased;
                return row;
            }
            if (!knownPosition)
            {
                row.Status = PsdSyncStatus.Unbased;
                return row;
            }
            if (!based) row.Status = PsdSyncStatus.Unbased;
            else if (equivalent) row.Status = PsdSyncStatus.Consistent;
            else if ((psdChanged || workbenchChanged) && targetChanged) row.Status = PsdSyncStatus.Conflict;
            else if (psdChanged || workbenchChanged) row.Status = PsdSyncStatus.SourceOnly;
            else if (targetChanged) row.Status = PsdSyncStatus.PrefabOnly;
            else row.Status = PsdSyncStatus.Conflict;
            row.CanApply = AllPresent(now) && !equivalent &&
                (field == PsdSyncField.Name ||
                 (field == PsdSyncField.Position && based && SamePositionParent(before, now))) &&
                row.Status != PsdSyncStatus.PrefabOnly &&
                (field != PsdSyncField.Name || !string.IsNullOrEmpty(row.Proposed));
            return row;
        }

        private static bool VerifiedEquivalent(PsdSyncEntry verified, PsdSyncDifference row, PsdSyncField field)
        {
            if (field == PsdSyncField.Presence)
                return (verified.Psd == null) == (verified.Workbench == null) &&
                    (verified.Psd == null) == (verified.Prefab == null);
            if (!AllPresent(verified)) return false;
            if (field == PsdSyncField.Name)
                return string.Equals(row.Proposed, verified.Prefab.Name, StringComparison.Ordinal);
            if (field == PsdSyncField.Position && (!KnownPosition(verified.Psd) ||
                !KnownPosition(verified.Workbench) || !KnownPosition(verified.Prefab))) return false;
            return Equal(row.ApplyValues, verified.Prefab, field);
        }

        private static string ProposedName(string source, string originalPrefab, string currentPrefab)
        {
            if (source == null) return null;
            // 完整的配置前缀是源的一部分，不能仅比较 semantic 掩盖组件前缀更改。
            if (PsdComponentPrefixRules.TrySplitName(source, out _, out _)) return source;
            string reference = originalPrefab ?? currentPrefab;
            if (PsdComponentPrefixRules.TrySplitName(reference, out string prefix, out _))
                return prefix + "_" + source;
            return source;
        }

        private static bool SourcesAgree(PsdSyncValues left, PsdSyncValues right, PsdSyncField field)
        {
            if (Equal(left, right, field)) return true;
            if (field != PsdSyncField.Name || left == null || right == null) return false;
            bool leftPrefixed = PsdComponentPrefixRules.TrySplitName(left.Name, out _, out string leftSemantic);
            bool rightPrefixed = PsdComponentPrefixRules.TrySplitName(right.Name, out _, out string rightSemantic);
            return leftPrefixed != rightPrefixed && string.Equals(leftSemantic, rightSemantic, StringComparison.Ordinal);
        }

        private static bool ObservationsEqual(PsdSyncValues left, PsdSyncValues right, PsdSyncField field)
            => Equal(left, right, field) || (field == PsdSyncField.Position && left != null && right != null &&
                !KnownPosition(left) && !KnownPosition(right));

        private static bool Equal(PsdSyncValues left, PsdSyncValues right, PsdSyncField field)
        {
            if (field == PsdSyncField.Presence) return (left == null) == (right == null);
            if (left == null || right == null) return left == right;
            switch (field)
            {
                case PsdSyncField.Name: return string.Equals(left.Name, right.Name, StringComparison.Ordinal);
                case PsdSyncField.Position: return KnownPosition(left) && KnownPosition(right) && left.X == right.X && left.Y == right.Y;
                case PsdSyncField.Parent: return left.ParentId == right.ParentId;
                case PsdSyncField.Order: return left.Order == right.Order;
                default: throw new ArgumentOutOfRangeException(nameof(field));
            }
        }

        private static string Describe(PsdSyncValues value, PsdSyncField field)
        {
            if (field == PsdSyncField.Presence) return value == null ? "不存在" : "存在";
            if (value == null) return "不存在";
            switch (field)
            {
                case PsdSyncField.Name: return value.Name;
                case PsdSyncField.Position: return KnownPosition(value)
                    ? value.X.ToString("R", CultureInfo.InvariantCulture) + ", " + value.Y.ToString("R", CultureInfo.InvariantCulture)
                    : "未知位置";
                case PsdSyncField.Parent: return value.ParentId.ToString(CultureInfo.InvariantCulture);
                case PsdSyncField.Order: return value.Order.ToString(CultureInfo.InvariantCulture);
                default: throw new ArgumentOutOfRangeException(nameof(field));
            }
        }

        private static bool HasBaseline(PsdSyncEntry entry, PsdSyncField field)
            => (entry.BaselineFields & (1 << (int)field)) != 0;
        private static bool AllPresent(PsdSyncEntry entry)
            => entry.Psd != null && entry.Workbench != null && entry.Prefab != null;
        private static bool KnownPosition(PsdSyncValues value)
            => value != null && value.HasPosition && !float.IsNaN(value.X) && !float.IsNaN(value.Y) &&
               !float.IsInfinity(value.X) && !float.IsInfinity(value.Y);


        private static bool SamePositionParent(PsdSyncEntry before, PsdSyncEntry now)
        {
            int parent = now.Prefab.ParentId;
            return parent != int.MinValue && now.Psd.ParentId == parent && now.Workbench.ParentId == parent &&
                before.Psd.ParentId == parent && before.Workbench.ParentId == parent && before.Prefab.ParentId == parent;
        }
        private static bool CanUseBaseline(PsdSyncEntry entry, PsdSyncField field)
            => entry != null && HasBaseline(entry, field) &&
               (field == PsdSyncField.Presence || AllPresent(entry)) &&
               (field != PsdSyncField.Position ||
                (KnownPosition(entry.Psd) && KnownPosition(entry.Workbench) && KnownPosition(entry.Prefab)));

        private static bool SelectPsd(PsdSyncEntry before, PsdSyncEntry now, PsdSyncField field, bool based)
        {
            if (!based) return false;
            bool psdChanged = !Equal(before.Psd, now.Psd, field);
            bool workbenchChanged = !Equal(before.Workbench, now.Workbench, field);
            return psdChanged && !workbenchChanged ||
                (!psdChanged && !workbenchChanged && (before.PsdPreferredFields & (1 << (int)field)) != 0);
        }

        private static List<PsdSyncEntry> Materialize(IEnumerable<PsdSyncEntry> entries)
        {
            var result = entries == null ? new List<PsdSyncEntry>() : entries.ToList();
            if (result.Any(entry => entry == null)) throw new ArgumentException("快照不能包含空记录。", nameof(entries));
            return result;
        }

        private static IEnumerable<long> DuplicateFiles(IEnumerable<PsdSyncEntry> entries)
            => entries.Where(e => e.FileId != 0).GroupBy(e => e.FileId).Where(g => g.Count() > 1).Select(g => g.Key);

        private static PsdSyncEntry Clone(PsdSyncEntry entry)
            => new PsdSyncEntry { LayerId = entry.LayerId, FileId = entry.FileId, BaselineFields = entry.BaselineFields,
                PsdPreferredFields = entry.PsdPreferredFields,
                Psd = Clone(entry.Psd), Workbench = Clone(entry.Workbench), Prefab = Clone(entry.Prefab) };

        private static PsdSyncValues Clone(PsdSyncValues value)
            => value == null ? null : new PsdSyncValues { Name = value.Name, Visible = value.Visible,
                HasPosition = value.HasPosition, X = value.X, Y = value.Y, ParentId = value.ParentId, Order = value.Order };

        private static PsdSyncValues AdvanceColumn(PsdSyncValues before, PsdSyncValues verified, PsdSyncField field)
        {
            if (field == PsdSyncField.Presence) return verified == null ? null : before ?? new PsdSyncValues();
            if (verified == null) return before;
            var result = before ?? new PsdSyncValues();
            switch (field)
            {
                case PsdSyncField.Name: result.Name = verified.Name; break;
                case PsdSyncField.Position: result.HasPosition = verified.HasPosition; result.X = verified.X; result.Y = verified.Y; break;
                case PsdSyncField.Parent: result.ParentId = verified.ParentId; break;
                case PsdSyncField.Order: result.Order = verified.Order; break;
                default: throw new ArgumentOutOfRangeException(nameof(field));
            }
            return result;
        }
    }
}
