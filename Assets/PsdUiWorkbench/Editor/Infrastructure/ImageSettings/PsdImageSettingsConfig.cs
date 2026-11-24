using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdImageSettingsConfig : ScriptableObject
    {
        [Serializable]
        private struct Entry
        {
            public int Id;
            public string ResourceName;
            public PsdImageNineSliceMode Mode;
            public int Left, Bottom, Right, Top;
            public bool HasVisualReuse;
            public int ReuseSourceId;
            public string ReuseSourceFingerprint, ReuseTargetFingerprint;
            // 0 保留旧本地复用格式；其余值是稳定的显式判别码。
            public int ReuseKind;
            public string ReuseSourceAssetGuid, ReuseSourceSignature;
            public long ReuseSourceAssetFileId;
            public int ReuseLeft, ReuseBottom, ReuseRight, ReuseTop;
        }

        [SerializeField] private string _assetGuid;
        [SerializeField] private List<Entry> _nodes = new List<Entry>();
        public string AssetGuid => _assetGuid;

        public PsdImageExportState Read()
        {
            var nodes = new Dictionary<int, PsdImageNodeSettings>();
            if (_nodes == null) throw new InvalidOperationException("图片配置节点列表缺失。");
            foreach (var entry in _nodes)
            {
                if (nodes.ContainsKey(entry.Id)) throw new InvalidOperationException("图片配置包含重复节点 ID。");
                try
                {
                    PsdImageVisualReuse visualReuse = null;
                    if (entry.HasVisualReuse)
                    {
                        var reuseBorder = new PsdImageBorder(entry.ReuseLeft, entry.ReuseBottom, entry.ReuseRight, entry.ReuseTop);
                        switch (entry.ReuseKind)
                        {
                            case 0:
                                if (!reuseBorder.IsZero || !string.IsNullOrEmpty(entry.ReuseSourceAssetGuid) ||
                                    entry.ReuseSourceAssetFileId != 0 || !string.IsNullOrEmpty(entry.ReuseSourceSignature))
                                    throw new ArgumentException("旧本地复用记录含不一致的来源类型。");
                                visualReuse = new PsdImageVisualReuse(entry.ReuseSourceId,
                                    entry.ReuseSourceFingerprint, entry.ReuseTargetFingerprint);
                                break;
                            case 1:
                                if (!string.IsNullOrEmpty(entry.ReuseSourceAssetGuid) || entry.ReuseSourceAssetFileId != 0 ||
                                    !string.IsNullOrEmpty(entry.ReuseSourceSignature))
                                    throw new ArgumentException("本地九宫格复用记录含资源来源。");
                                visualReuse = new PsdImageVisualReuse(entry.ReuseSourceId,
                                    entry.ReuseSourceFingerprint, entry.ReuseTargetFingerprint, reuseBorder);
                                break;
                            case 2:
                            case 3:
                                if (entry.ReuseSourceId != 0 || (entry.ReuseKind == 2 && !reuseBorder.IsZero))
                                    throw new ArgumentException("资源复用记录的来源或边界类型不一致。");
                                visualReuse = new PsdImageVisualReuse(entry.ReuseSourceAssetGuid,
                                    entry.ReuseSourceAssetFileId, entry.ReuseSourceFingerprint, entry.ReuseTargetFingerprint,
                                    entry.ReuseSourceSignature, entry.ReuseKind == 3 ? (PsdImageBorder?)reuseBorder : null);
                                break;
                            default:
                                throw new ArgumentException("图片复用来源类型未知。");
                        }
                    }
                    nodes.Add(entry.Id, new PsdImageNodeSettings(entry.ResourceName, entry.Mode,
                        new PsdImageBorder(entry.Left, entry.Bottom, entry.Right, entry.Top), visualReuse));
                }
                catch (ArgumentException exception)
                {
                    throw new InvalidOperationException($"图片配置节点 {entry.Id} 的图片或视觉复用记录无效。", exception);
                }
            }
            return new PsdImageExportState(nodes);
        }

        internal void Write(string assetGuid, PsdImageExportState state)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            var nodes = state.Nodes.OrderBy(pair => pair.Key).Select(pair => new Entry
            {
                Id = pair.Key, ResourceName = pair.Value.ResourceName, Mode = pair.Value.NineSliceMode,
                Left = pair.Value.Border.Left, Bottom = pair.Value.Border.Bottom,
                Right = pair.Value.Border.Right, Top = pair.Value.Border.Top,
                HasVisualReuse = pair.Value.VisualReuse != null,
                ReuseSourceId = pair.Value.VisualReuse?.SourceId ?? 0,
                ReuseSourceFingerprint = pair.Value.VisualReuse?.SourceFingerprint,
                ReuseTargetFingerprint = pair.Value.VisualReuse?.TargetFingerprint,
                ReuseKind = pair.Value.VisualReuse == null ? 0 : pair.Value.VisualReuse.IsAsset
                    ? (pair.Value.VisualReuse.IsSlicedReuse ? 3 : 2) : (pair.Value.VisualReuse.IsSlicedReuse ? 1 : 0),
                ReuseSourceAssetGuid = pair.Value.VisualReuse?.SourceAssetGuid,
                ReuseSourceAssetFileId = pair.Value.VisualReuse?.SourceAssetFileId ?? 0,
                ReuseSourceSignature = pair.Value.VisualReuse?.SourceSignature,
                ReuseLeft = pair.Value.VisualReuse?.ReuseBorder.Left ?? 0,
                ReuseBottom = pair.Value.VisualReuse?.ReuseBorder.Bottom ?? 0,
                ReuseRight = pair.Value.VisualReuse?.ReuseBorder.Right ?? 0,
                ReuseTop = pair.Value.VisualReuse?.ReuseBorder.Top ?? 0
            }).ToList();
            _assetGuid = assetGuid;
            _nodes = nodes;
        }
    }
}
