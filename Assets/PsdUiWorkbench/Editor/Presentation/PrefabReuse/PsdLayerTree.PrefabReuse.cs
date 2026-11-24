using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public sealed partial class PsdLayerTree
    {
        private PsdPrefabReuseWindow _prefabReuseWindow;
        private int _prefabReuseVersion;
        public PsdPrefabReuseWindow PrefabReuseWindow => _prefabReuseWindow;

        private sealed class ReuseBinding
        {
            internal PsdSession Session;
            internal PsdDocumentSnapshot Document;
            internal long Context;
            internal int Generation, Id;
        }

        private Button CreatePrefabReuseBadge()
        {
            var badge = new Button { name = "prefabReuseBadge", focusable = false };
            badge.AddToClassList("layer-reuse-badge");
            badge.AddToClassList("layer-naming-hidden");
            var icon = new VisualElement { name = "prefabReuseIcon", pickingMode = PickingMode.Ignore };
            icon.AddToClassList("layer-reuse-icon");
            badge.Add(icon);
            var key = new Label { name = "prefabReuseKey", pickingMode = PickingMode.Ignore };
            key.AddToClassList("layer-reuse-key");
            badge.Add(key);
            badge.RegisterCallback<PointerDownEvent>(evt => { if (evt.button == 0) evt.StopPropagation(); });
            badge.RegisterCallback<PointerUpEvent>(evt => { if (evt.button == 0) evt.StopPropagation(); });
            badge.clicked += () =>
            {
                if (!(badge.userData is ReuseBinding binding) || binding.Session != _session ||
                    binding.Document != _session.Document || binding.Context != _session.ContextVersion ||
                    binding.Generation != _prefabReuseVersion) return;
                var state = _session.CapturePrefabReuse();
                var source = state.GetSource(binding.Id);
                if (source == null) return;
                if (state.References.ContainsKey(binding.Id)) NavigateToPrefabReuseNode(source.NodeId);
                else OpenPrefabReuseDetails(source.NodeId);
            };
            return badge;
        }

        private void BindPrefabReuseBadge(Button badge, int? id)
        {
            badge.userData = null;
            badge.text = "";
            badge.Q<Label>("prefabReuseKey").text = "";
            badge.tooltip = null;
            badge.RemoveFromClassList("layer-reuse-source");
            badge.RemoveFromClassList("layer-reuse-reference");
            badge.RemoveFromClassList("layer-reuse-invalid");
            badge.AddToClassList("layer-naming-hidden");
            badge.SetEnabled(false);
            if (!id.HasValue || _session?.Document == null) return;
            var state = _session.CapturePrefabReuse();
            var source = state.GetSource(id.Value);
            if (source == null) return;
            bool reference = state.References.ContainsKey(id.Value);
            int count = state.References.Count(pair => pair.Value == source.NodeId);
            string sourcePath = PsdPrefabReusePresentation.Path(_session, source.NodeId);
            string invalid = PsdPrefabReusePresentation.UnavailableReason(_session, new[] { source.NodeId }, true);
            string rootInvalid = reference ? PsdPrefabReusePresentation.UnavailableReason(_session, new[] { id.Value }, false) : null;
            badge.Q<Label>("prefabReuseKey").text = $"P{source.Key}";
            badge.tooltip = (reference ? "预制体引用" : "复用源") +
                $"\n关系编号：P{source.Key}\n源路径：{sourcePath}\nPrefab 资产名：{source.PrefabName}\n引用数量：{count}" +
                (reference ? "\n引用路径：" + PsdPrefabReusePresentation.Path(_session, id.Value) + "\n点击定位源。" : "\n点击查看引用及资产名。") +
                "\n" + PsdPrefabReusePresentation.PreviewHint +
                (invalid == null && rootInvalid == null ? "" : "\n当前关系失效：" + (invalid ?? rootInvalid) + " 配置保留，不会自动修复。");
            badge.userData = new ReuseBinding { Session = _session, Document = _session.Document,
                Context = _session.ContextVersion, Generation = _prefabReuseVersion, Id = id.Value };
            badge.AddToClassList(reference ? "layer-reuse-reference" : "layer-reuse-source");
            badge.EnableInClassList("layer-reuse-invalid", invalid != null || rootInvalid != null);
            badge.RemoveFromClassList("layer-naming-hidden");
            badge.SetEnabled(true);
        }

        private void PopulatePrefabReuseMenu(DropdownMenu menu, int id, int[] selected)
        {
            var state = _session.CapturePrefabReuse();
            string sourceReason = selected.Length == 1 ?
                PsdPrefabReusePresentation.UnavailableReason(_session, selected, true) : "复用源需一次选择一个分组。";
            string referenceReason = PsdPrefabReusePresentation.UnavailableReason(_session, selected, false);
            bool availableSource = referenceReason == null && PsdPrefabReusePresentation.AvailableSources(_session, selected).Length > 0;
            menu.AppendSeparator();
            AppendNodeAction(menu, "预制体复用/设为复用源…", () => OpenPrefabReuseSource(id),
                sourceReason == null ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            AppendNodeAction(menu, "预制体复用/引用复用源…", () => OpenPrefabReuseReferences(selected),
                availableSource ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            if (sourceReason != null || !availableSource)
            {
                string reason = sourceReason ?? referenceReason ?? "没有可用复用源，请先设置允许导出且不重叠的源分组。";
                menu.AppendAction("预制体复用/" + reason, _ => { }, DropdownMenuAction.Status.Disabled);
            }
            var source = state.GetSource(id);
            if (state.References.ContainsKey(id) && source != null)
                AppendNodeAction(menu, "预制体复用/定位源", () => NavigateToPrefabReuseNode(source.NodeId),
                    _session.Document.Find(source.NodeId) != null ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            if (source != null)
                AppendNodeAction(menu, "预制体复用/查看引用", () => OpenPrefabReuseDetails(source.NodeId), DropdownMenuAction.Status.Normal);
            int[] related = selected.Where(candidate => state.Sources.ContainsKey(candidate) || state.References.ContainsKey(candidate)).ToArray();
            if (related.Length > 0)
            {
                bool hasSource = related.Any(state.Sources.ContainsKey);
                AppendNodeAction(menu, hasSource ? "预制体复用/取消复用源…" : "预制体复用/解除引用",
                    () => ClearPrefabReuse(related), DropdownMenuAction.Status.Normal);
            }
        }

        private Func<bool> CapturePrefabReuseOwner()
        {
            var session = _session;
            var document = session.Document;
            int version = _prefabReuseVersion;
            return () => _session == session && session.Document == document && _prefabReuseVersion == version;
        }

        public PsdPrefabReuseWindow OpenPrefabReuseSource(int id)
        {
            if (_session?.Document?.Find(id) == null) return null;
            ClosePrefabReuseWindow();
            return _prefabReuseWindow = PsdPrefabReuseWindow.OpenSource(_session, id, CapturePrefabReuseOwner(),
                NavigateToPrefabReuseNode, RefreshItems);
        }

        public PsdPrefabReuseWindow OpenPrefabReuseReferences(IReadOnlyList<int> ids)
        {
            if (_session?.Document == null || ids == null || ids.Count == 0) return null;
            ClosePrefabReuseWindow();
            return _prefabReuseWindow = PsdPrefabReuseWindow.OpenReferences(_session, ids.Distinct().ToArray(),
                CapturePrefabReuseOwner(), NavigateToPrefabReuseNode, RefreshItems);
        }

        public PsdPrefabReuseWindow OpenPrefabReuseDetails(int id)
        {
            var source = _session?.CapturePrefabReuse().GetSource(id);
            if (source == null) return null;
            ClosePrefabReuseWindow();
            return _prefabReuseWindow = PsdPrefabReuseWindow.OpenDetails(_session, source.NodeId,
                CapturePrefabReuseOwner(), NavigateToPrefabReuseNode, RefreshItems);
        }

        private void ClearPrefabReuse(int[] ids)
        {
            var state = _session.CapturePrefabReuse();
            bool needsConfirmation = ids.Any(source => state.Sources.ContainsKey(source) && state.References.Values.Contains(source));
            if (needsConfirmation)
            {
                ClosePrefabReuseWindow();
                _prefabReuseWindow = PsdPrefabReuseWindow.OpenClear(_session, ids, CapturePrefabReuseOwner(),
                    NavigateToPrefabReuseNode, RefreshItems);
                return;
            }
            if (!_session.ClearPrefabReuse(ids, out string error) && !string.IsNullOrEmpty(error))
            {
                UnityEditor.EditorUtility.DisplayDialog("无法解除复用", error, "确定");
                return;
            }
            RefreshItems();
        }

        public void NavigateToPrefabReuseNode(int id)
        {
            RevealNodes(new[] { id });
        }

        public void ClosePrefabReuseWindow()
        {
            if (_prefabReuseWindow != null) _prefabReuseWindow.Close();
            _prefabReuseWindow = null;
        }

        private void InvalidatePrefabReuseUi()
        {
            ++_prefabReuseVersion;
            ClosePrefabReuseWindow();
        }
    }
}
