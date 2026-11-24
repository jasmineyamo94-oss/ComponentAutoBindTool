using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.AiNaming;
using PsdUiWorkbench.Core;
using UnityEngine;
using UnityEngine.TestTools;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdAiFailureTests
    {
        private const string PrivateResponse = "private-response-not-for-display";

        private sealed class ResponseClient : IPsdAiNamingClient
        {
            public string Response;
            public Exception Failure;
            public int Calls;
            public int Disposals;

            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings,
                Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                Calls++;
                yield return null;
                if (Failure != null) throw Failure;
                completed(PsdAiProtocol.ParseResponse(Response, snapshot, settings));
            }

            public void Dispose() => Disposals++;
        }

        private sealed class Preview : IPsdAiPreviewProvider
        {
            public PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
                PsdVisibilityState visibility, Func<string, Sprite> resolve)
                => new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), new[] { 1 });
        }

        private static string Envelope(string content, string finish = "stop")
            => "{\"choices\":[{\"finish_reason\":" + PsdAiProtocol.Quote(finish) +
                ",\"message\":{\"content\":" + PsdAiProtocol.Quote(content) + "}}]}";

        [UnityTest]
        public IEnumerator MissingConfidenceReportsFieldInsteadOfSuggestingNetworkFailure()
            => VerifyFailure(new ResponseClient { Response = Envelope("{\"suggestions\":[{\"nodeKey\":\"n1\",\"suggestedName\":\"SkillLevel\",\"reason\":\"" +
                PrivateResponse + "\",\"needsReview\":true,\"componentKind\":\"TmpText\"}]}") }, "confidence");

        [UnityTest]
        public IEnumerator TruncatedResponseReportsTruncationInsteadOfSuggestingCredentialFailure()
            => VerifyFailure(new ResponseClient { Response = Envelope(PrivateResponse, "length") }, "截断");

        [UnityTest]
        public IEnumerator InvalidJsonReportsResponseFormatWithoutLeakingRawResponse()
            => VerifyFailure(new ResponseClient { Response = Envelope(PrivateResponse) }, "JSON");

        [UnityTest]
        public IEnumerator UnclosedEnvelopeCannotMakeOtherwiseValidSuggestionApplicable()
        {
            string response = Envelope("{\"suggestions\":[{\"nodeKey\":\"n1\",\"suggestedName\":\"SkillLevel\",\"reason\":\"" +
                PrivateResponse + "\",\"needsReview\":true,\"componentKind\":\"TmpText\",\"confidence\":\"High\"}]}");
            yield return VerifyFailure(new ResponseClient { Response = response.Substring(0, response.Length - 1) }, "JSON");
        }

        [TestCase("理由含 [ 和 }，仅是文字")]
        [TestCase("引号 \"、反斜杠 \\ 和转义后的 [")]
        public void ContainerCharactersInsideJsonStringsDoNotRejectValidResponse(string reason)
        {
            string content = "{\"suggestions\":[{\"nodeKey\":\"n1\",\"suggestedName\":\"SkillLevel\",\"reason\":" +
                PsdAiProtocol.Quote(reason) + ",\"needsReview\":false}]}";
            var result = PsdAiProtocol.ParseResponse(Envelope(content), new[] { "n1" });
            Assert.That(result.Single().Reason, Is.EqualTo(reason));
        }

        [UnityTest]
        public IEnumerator InjectedExceptionMessageNeverBecomesUserVisible()
            => VerifyFailure(new ResponseClient { Failure = new PsdAiNamingException("Bearer " + PrivateResponse) }, "命名请求失败");

        [UnityTest]
        public IEnumerator TransportFailuresRemainDistinctWithoutAutomaticRetries()
        {
            yield return VerifyFailure(new ResponseClient {
                Failure = new PsdAiNamingException(PsdAiFailureCode.Timeout) }, "超时");
            yield return VerifyFailure(new ResponseClient {
                Failure = new PsdAiNamingException(PsdAiFailureCode.Connection) }, "连接");
            yield return VerifyFailure(new ResponseClient {
                Failure = new PsdAiNamingException(PsdAiFailureCode.HttpError, 503) }, "503");
            yield return VerifyFailure(new ResponseClient {
                Failure = new PsdAiNamingException(PsdAiFailureCode.Authentication, 401) }, "401");
        }

        [UnityTest]
        public IEnumerator UndefinedFailureCodeCannotTurnExceptionTextIntoTrustedDiagnostic()
            => VerifyFailure(new ResponseClient {
                Failure = new PsdAiNamingException((PsdAiFailureCode)int.MaxValue, -1) }, "命名请求失败");

        private static IEnumerator VerifyFailure(ResponseClient client, string expected)
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            settings.UseComponentPrefixes = true;
            var session = new PsdSession();
            session.Refresh(new PsdDocumentSnapshot("glm-failure-test", 100, 100, new[] {
                new PsdNode(1, null, "Original", false, true, true, false, "", new PixelRect(0, 0, 20, 20), 0) }));
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview(),
                    () => new Dictionary<string, string> { ["TmpText"] = "TMTxt" }))
                {
                    controller.Start(new[] { 1 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(controller.Error, Does.Contain(expected));
                    Assert.That(controller.Error, Does.Not.Contain(PrivateResponse));
                    Assert.That(controller.Status, Does.Not.Contain(PrivateResponse));
                    Assert.That(controller.Rows.All(row => !row.CanApply), Is.True);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original"));
                    for (int i = 0; i < 3; i++) yield return null;
                    Assert.That(client.Calls, Is.EqualTo(1), "失败后不能自动重试或重复上传。");
                    Assert.That(client.Disposals, Is.EqualTo(1), "失败时释放请求资源。");
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }
    }
}
