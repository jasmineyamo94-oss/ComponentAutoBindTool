using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine.Networking;

namespace PsdUiWorkbench.AiNaming
{
    public sealed class PsdAiNamingClient : IPsdAiNamingClient, IPsdAiProviderPreflight
    {
        private UnityWebRequest _request;
        public bool HasCredentials => !string.IsNullOrWhiteSpace(PsdAiCredentials.ResolveKey());
        public bool HasCredentialsFor(PsdAiProvider provider) => !string.IsNullOrWhiteSpace(PsdAiCredentials.ResolveKey(provider));
        public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings,
            Action<IReadOnlyList<PsdAiSuggestion>> completed)
        {
            byte[] body = PsdAiProtocol.BuildBody(snapshot, settings);
            string key = PsdAiCredentials.ResolveKey(settings.Provider);
            string providerName = PsdAiModelCatalog.ProviderName(settings.Provider);
            if (string.IsNullOrWhiteSpace(key)) throw new PsdAiNamingException("请先配置" + providerName +
                "本机 API Key 或 " + PsdAiCredentials.EnvironmentVariable(settings.Provider) + "。");
            if (_request != null) throw new PsdAiNamingException("已有请求正在执行。");
            var request = new UnityWebRequest(PsdAiModelCatalog.ChatCompletionsUrl(settings.Provider), "POST");
            _request = request;
            try
            {
                request.uploadHandler = new UploadHandlerRaw(body);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.timeout = settings.TimeoutSeconds;
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Authorization", "Bearer " + key);
                key = null;
                var operation = request.SendWebRequest();
                while (!operation.isDone) yield return null;
                if (request.result != UnityWebRequest.Result.Success ||
                    (request.responseCode > 0 && (request.responseCode < 200 || request.responseCode >= 300)))
                {
                    PsdAiFailureCode code;
                    if (request.responseCode <= 0)
                    {
                        string error = request.error;
                        bool timedOut = error != null &&
                            (error.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             error.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0);
                        code = timedOut ? PsdAiFailureCode.Timeout : PsdAiFailureCode.Connection;
                    }
                    else
                    {
                        switch (request.responseCode)
                        {
                            case 401: case 403: code = PsdAiFailureCode.Authentication; break;
                            case 402: code = PsdAiFailureCode.InsufficientBalance; break;
                            case 429: code = PsdAiFailureCode.RateLimited; break;
                            case 400: case 422: code = PsdAiFailureCode.RequestRejected; break;
                            default:
                                code = request.responseCode >= 200 && request.responseCode < 300
                                    ? PsdAiFailureCode.InvalidResponseJson : PsdAiFailureCode.HttpError;
                                break;
                        }
                    }
                    int httpStatus = request.responseCode >= 100 && request.responseCode <= 599
                        ? (int)request.responseCode : 0;
                    throw new PsdAiNamingException(code, httpStatus);
                }
                completed(PsdAiProtocol.ParseResponse(request.downloadHandler.text, snapshot, settings));
            }
            finally
            {
                if (ReferenceEquals(_request, request)) { _request = null; request.Dispose(); }
            }
        }
        public void Dispose()
        {
            var request = _request; _request = null;
            if (request == null) return;
            request.Abort(); request.Dispose();
        }
    }
}
