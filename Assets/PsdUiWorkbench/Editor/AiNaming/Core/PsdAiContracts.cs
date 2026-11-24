using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEngine;

namespace PsdUiWorkbench.AiNaming
{
    public enum PsdAiProvider
    {
        [InspectorName("DeepSeek")] DeepSeek = 0,
        [InspectorName("智谱")] Zhipu = 1
    }

    public enum PsdAiReasoningEffort
    {
        [InspectorName("关闭")] None = 0,
        [InspectorName("低")] Low = 1,
        [InspectorName("高")] High = 2,
        [InspectorName("最高")] Max = 3
    }

    // 模型对本次业务判断的自评，不代表测量得到的准确率。
    public enum PsdAiConfidence
    {
        High,
        Medium,
        Low
    }

    public enum PsdAiFailureCode
    {
        Unknown,
        TooManyImages,
        ImageTooLarge,
        BodyTooLarge,
        Timeout,
        Connection,
        Authentication,
        InsufficientBalance,
        RateLimited,
        RequestRejected,
        HttpError,
        TruncatedResponse,
        InvalidResponseJson,
        InvalidResponseSchema,
        MissingConfidence,
        InvalidConfidence
    }

    public sealed class PsdAiNamingException : InvalidOperationException
    {
        // 自由文本不可信，不能直接作为界面诊断。
        public PsdAiNamingException(string message) : base(message) { }

        public PsdAiNamingException(PsdAiFailureCode code, int httpStatus = 0)
            : base(CreateSafeMessage(code, httpStatus) ?? "AI 命名失败。")
        {
            SafeMessage = CreateSafeMessage(code, httpStatus);
            Code = SafeMessage == null ? PsdAiFailureCode.Unknown : code;
            HttpStatus = Code != PsdAiFailureCode.Unknown && httpStatus >= 100 && httpStatus <= 599 ? httpStatus : 0;
        }

        public PsdAiFailureCode Code { get; }
        public int HttpStatus { get; }
        public string SafeMessage { get; }

        private static string CreateSafeMessage(PsdAiFailureCode code, int httpStatus)
        {
            string message;
            switch (code)
            {
                case PsdAiFailureCode.TooManyImages:
                    message = "该智谱视觉型号每次最多支持 50 张图片，请缩小范围；不会自动拆批。"; break;
                case PsdAiFailureCode.ImageTooLarge:
                    message = "该智谱视觉型号单张图片须小于 5 MiB，请缩小预览；不会自动拆批。"; break;
                case PsdAiFailureCode.BodyTooLarge:
                    message = "请求正文超过 16 MiB，请缩小选择范围；不会自动拆批。"; break;
                case PsdAiFailureCode.Timeout:
                    message = "AI 请求超时，请缩小范围或检查网络后手动重试。"; break;
                case PsdAiFailureCode.Connection:
                    message = "AI 请求连接失败，请检查网络后手动重试。"; break;
                case PsdAiFailureCode.Authentication:
                    message = "AI 服务鉴权失败，请检查本机凭据和权限。"; break;
                case PsdAiFailureCode.InsufficientBalance:
                    message = "AI 服务账户余额不足。"; break;
                case PsdAiFailureCode.RateLimited:
                    message = "AI 服务请求受限，请稍后手动重试。"; break;
                case PsdAiFailureCode.RequestRejected:
                    message = "AI 服务拒绝请求，请检查模型图片能力及设置。"; break;
                case PsdAiFailureCode.HttpError:
                    message = "AI 服务返回 HTTP 错误，请稍后手动重试。"; break;
                case PsdAiFailureCode.TruncatedResponse:
                    message = "模型输出被截断或未正常结束，请缩小范围后重试。"; break;
                case PsdAiFailureCode.InvalidResponseJson:
                    message = "模型响应 JSON 无效，请缩小范围后重试。"; break;
                case PsdAiFailureCode.InvalidResponseSchema:
                    message = "模型响应字段不符合约定，存在未知、重复节点或缺失、无效字段。"; break;
                case PsdAiFailureCode.MissingConfidence:
                    message = "模型响应缺少 confidence 字段，必须为 High、Medium、Low 之一。"; break;
                case PsdAiFailureCode.InvalidConfidence:
                    message = "模型响应 confidence 无效，必须为字符串 High、Medium、Low 之一。"; break;
                default: return null;
            }
            return httpStatus >= 100 && httpStatus <= 599
                ? message + "（HTTP " + httpStatus.ToString(System.Globalization.CultureInfo.InvariantCulture) + "）"
                : message;
        }
    }

    // 在启动时复制设置，禁止将凭据、窗口或 Unity 图形对象放入请求快照。
    public sealed class PsdAiRequestSettings
    {
        public const string DefaultBusinessContext =
            "游戏界面可能含供业务读取、更新或交互的元素，也可能含静态装饰；请结合画面、文字、层级与节点描述判断，不预设具体项目或节点类型。";
        public string Model { get; }
        public PsdAiProvider Provider { get; }
        public PsdAiReasoningEffort ReasoningEffort { get; }
        public int TimeoutSeconds { get; }
        public string Rules { get; }
        public string BusinessContext { get; }
        // 仅为旧调用方保留，不再驱动协议或持久化用途。
        public bool SuggestComponentUsages { get; }
        public bool UseComponentPrefixes { get; }
        public IReadOnlyDictionary<string, string> ComponentPrefixes { get; }
        public IReadOnlyDictionary<string, string> ValidationPrefixes { get; }
        public PsdAiRequestSettings(string model, PsdAiReasoningEffort effort, int timeoutSeconds, string rules,
            bool suggestComponentUsages = false, bool useComponentPrefixes = false,
            IReadOnlyDictionary<string, string> componentPrefixes = null, string businessContext = null,
            IReadOnlyDictionary<string, string> validationPrefixes = null)
            : this(PsdAiProvider.DeepSeek, model, effort, timeoutSeconds, rules, suggestComponentUsages,
                useComponentPrefixes, componentPrefixes, businessContext, validationPrefixes) { }
        public PsdAiRequestSettings(PsdAiProvider provider, string model, PsdAiReasoningEffort effort, int timeoutSeconds, string rules,
            bool suggestComponentUsages = false, bool useComponentPrefixes = false,
            IReadOnlyDictionary<string, string> componentPrefixes = null, string businessContext = null,
            IReadOnlyDictionary<string, string> validationPrefixes = null)
        {
            Provider = provider; Model = model?.Trim() ?? ""; ReasoningEffort = effort;
            TimeoutSeconds = Math.Max(10, Math.Min(600, timeoutSeconds)); Rules = rules ?? "";
            BusinessContext = businessContext ?? DefaultBusinessContext;
            SuggestComponentUsages = suggestComponentUsages;
            UseComponentPrefixes = useComponentPrefixes;
            ComponentPrefixes = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
                (componentPrefixes ?? PsdComponentPrefixRules.GetPrefixes()).ToDictionary(
                    pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
            ValidationPrefixes = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
                (validationPrefixes ?? componentPrefixes ?? PsdComponentPrefixRules.GetValidationPrefixes()).ToDictionary(
                    pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
        }
    }

    public sealed class PsdAiImage
    {
        public string Label { get; }
        public string Base64Png { get; }
        public PsdAiImage(string label, byte[] png)
        {
            Label = label ?? "";
            Base64Png = Convert.ToBase64String(png ?? throw new ArgumentNullException(nameof(png)));
        }
    }

    public sealed class PsdAiNamingSnapshot
    {
        public string ContextJson { get; }
        public IReadOnlyList<string> NodeKeys { get; }
        public IReadOnlyList<PsdAiImage> Images { get; }
        public IReadOnlyDictionary<string, IReadOnlyList<int>> HitTargetCandidates { get; }
        public IReadOnlyCollection<int> SupportedTmpLayerIds { get; }
        public PsdAiNamingSnapshot(string contextJson, IEnumerable<string> nodeKeys, IEnumerable<PsdAiImage> images,
            IReadOnlyDictionary<string, IReadOnlyList<int>> hitTargetCandidates = null, IEnumerable<int> supportedTmpLayerIds = null)
        {
            ContextJson = contextJson ?? "{}";
            NodeKeys = Array.AsReadOnly(nodeKeys.ToArray()); Images = Array.AsReadOnly(images.ToArray());
            HitTargetCandidates = new System.Collections.ObjectModel.ReadOnlyDictionary<string, IReadOnlyList<int>>(
                (hitTargetCandidates ?? new Dictionary<string, IReadOnlyList<int>>()).ToDictionary(
                    pair => pair.Key, pair => (IReadOnlyList<int>)Array.AsReadOnly(pair.Value.ToArray()), StringComparer.Ordinal));
            SupportedTmpLayerIds = Array.AsReadOnly((supportedTmpLayerIds ?? Array.Empty<int>()).Distinct().ToArray());
        }
    }

    public sealed class PsdAiSuggestion
    {
        public string NodeKey { get; }
        public string SuggestedName { get; }
        public string Reason { get; }
        public bool NeedsReview { get; }
        // 只用于本次命名组合，不表示实际组件，也不写入节点配置。
        public string ComponentKind { get; }
        public PsdAiConfidence? Confidence { get; }
        public PsdNodeUsageKind? Kind { get; }
        public bool ExposeToCode { get; }
        public int? HitTargetLayerId { get; }
        public string SourceReason { get; }
        public PsdAiSuggestion(string nodeKey, string suggestedName, string reason, bool needsReview)
        {
            NodeKey = nodeKey; SuggestedName = suggestedName; Reason = reason; NeedsReview = needsReview;
        }
        public PsdAiSuggestion(string nodeKey, string suggestedName, string reason, bool needsReview, string componentKind,
            PsdAiConfidence? confidence = PsdAiConfidence.Medium)
            : this(nodeKey, suggestedName, reason, needsReview || confidence == PsdAiConfidence.Low)
        {
            ComponentKind = componentKind;
            Confidence = confidence;
        }
        public PsdAiSuggestion(string nodeKey, string suggestedName, string reason, bool needsReview,
            PsdNodeUsageKind kind, bool exposeToCode, int? hitTargetLayerId, string sourceReason)
            : this(nodeKey, suggestedName, reason, needsReview)
        {
            Kind = kind; ExposeToCode = exposeToCode; HitTargetLayerId = hitTargetLayerId; SourceReason = sourceReason;
        }
    }

    public interface IPsdAiNamingClient : IDisposable
    {
        IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings, Action<IReadOnlyList<PsdAiSuggestion>> completed);
    }

    // 可选预检只暴露是否可用，不将凭据放入配置或请求快照；普通测试替身无需实现。
    public interface IPsdAiNamingPreflight
    {
        bool HasCredentials { get; }
    }

    public interface IPsdAiProviderPreflight : IPsdAiNamingPreflight
    {
        bool HasCredentialsFor(PsdAiProvider provider);
    }

    public sealed class PsdAiPreviewResult
    {
        public IReadOnlyList<PsdAiImage> Images { get; }
        public IReadOnlyCollection<int> PreviewIds { get; }
        public PsdAiPreviewResult(IEnumerable<PsdAiImage> images, IEnumerable<int> previewIds)
        {
            Images = Array.AsReadOnly(images.ToArray()); PreviewIds = Array.AsReadOnly(previewIds.Distinct().ToArray());
        }
    }

    // 提供器仅在启动时接收图形依赖，返回值为纯数据，不保留 Sprite。
    public interface IPsdAiPreviewProvider
    {
        PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets, PsdVisibilityState visibility,
            Func<string, Sprite> resolveSprite);
    }

    // 每次 MoveNext 最多生成一张图片；Dispose 必须释放当前图形资源。
    public interface IPsdAiIncrementalPreviewProvider : IPsdAiPreviewProvider
    {
        IEnumerator CaptureIncrementally(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
            PsdVisibilityState visibility, Func<string, Sprite> resolveSprite, Action<PsdAiPreviewResult> completed);
    }
    // 真实预览按有效导出范围过滤图片；普通替身仍可使用基础接口。
    public interface IPsdAiExportAwarePreviewProvider : IPsdAiIncrementalPreviewProvider
    {
        IEnumerator CaptureIncrementally(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
            PsdVisibilityState visibility, PsdExportState export, Func<string, Sprite> resolveSprite,
            Action<PsdAiPreviewResult> completed);
    }


    public sealed class PsdAiNamingRow
    {
        private bool _available;
        private string _suggestedName;
        private readonly IReadOnlyDictionary<string, string> _prefixRules;
        public event Action Changed;
        public int LayerId { get; }
        public string OriginalName { get; }
        public string CurrentName { get; internal set; }
        public string Path { get; internal set; }
        public string SuggestedName
        {
            get => _suggestedName;
            set
            {
                if (string.Equals(_suggestedName, value, StringComparison.Ordinal)) return;
                _suggestedName = value;
                Changed?.Invoke();
            }
        }
        public string Reason { get; internal set; }
        public bool NeedsReview { get; internal set; }
        public PsdAiConfidence? Confidence { get; private set; }
        public string ComponentKind { get; private set; }
        // 失效或草稿被清空仍是待审核建议；未返回结果的占位行则不是。
        public bool HasSuggestion { get; private set; }
        public bool Selected { get; set; }
        public string NameValidationError => _available ? PsdAiProtocol.GetFinalNameError(SuggestedName, _prefixRules) : "";
        public bool CanApply => _available && string.IsNullOrEmpty(NameValidationError);
        public bool HasPreview { get; }
        public bool HasSupportedText { get; }
        // 旧审核界面的兼容壳；不参与命名校验、候选选择或保存。
        public string SourceReason { get; internal set; } = "";
        public PsdNodeUsage ConfirmedUsage { get; }
        public IReadOnlyList<int> HitTargetCandidates { get; } = Array.Empty<int>();
        public bool ReplaceConfirmedUsage { get; set; }
        public bool UsageIsProtected => false;
        public PsdNodeUsageKind? Kind { get; set; }
        public bool ExposeToCode { get; set; }
        public int? HitTargetLayerId { get; set; }
        public bool HasUsageEdit => false;
        public bool UsageIsValid => true;
        internal PsdAiNamingRow(int id, string original, string current, string path, bool hasPreview,
            PsdNodeUsage confirmedUsage = null, IReadOnlyList<int> hitTargetCandidates = null, bool hasSupportedText = false,
            IReadOnlyDictionary<string, string> prefixRules = null)
        {
            LayerId = id; OriginalName = original; CurrentName = current; Path = path; HasPreview = hasPreview;
            HasSupportedText = hasSupportedText;
            _prefixRules = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
                (prefixRules ?? PsdComponentPrefixRules.GetValidationPrefixes()).ToDictionary(
                    pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
            _suggestedName = ""; Reason = "等待命名建议。"; NeedsReview = !hasPreview;
        }
        internal bool TryGetRegularName(out string semantic) =>
            PsdComponentPrefixRules.TrySplitName(SuggestedName, _prefixRules, out _, out semantic);
        internal void Complete(PsdAiSuggestion suggestion, string finalName = null)
        {
            _available = suggestion != null;
            HasSuggestion = suggestion != null;
            _suggestedName = finalName ?? suggestion?.SuggestedName ?? "";
            Reason = suggestion?.Reason ?? "模型未返回该节点的建议。";
            Confidence = suggestion?.Confidence;
            ComponentKind = suggestion?.ComponentKind;
            Selected = false;
            NeedsReview = !HasPreview || suggestion == null || suggestion.NeedsReview ||
                suggestion.Confidence == PsdAiConfidence.Low ||
                suggestion.ComponentKind == "TmpText" && !HasSupportedText;
        }
        internal void Invalidate() { _available = false; Selected = false; }
    }
}
