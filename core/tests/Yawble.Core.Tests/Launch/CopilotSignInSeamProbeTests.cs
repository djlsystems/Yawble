using System.Net;
using Yawble.Core.Credentials;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Launch;

[Collection(SignInStoreCollection.Name)]
public sealed class CopilotSignInSeamProbeTests
{
    [Fact]
    public async Task ResponsesErrorsAndBlankTokensUseOnlyTheFake()
    {
        var before = CopilotSignInCheck.Send;
        var count = CopilotSignInCheck.RealRequests;
        Assert.Same(CopilotSignInCheck.RealSend, before);
        try
        {
            foreach (var status in new[] { 200, 301, 302, 307, 403, 500, 401 })
            {
                var calls = 0;
                CopilotSignInCheck.Send = (request, ct) =>
                {
                    calls++;
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.Equal("https://api.github.com/user", request.RequestUri!.ToString());
                    Assert.Equal("token", request.Headers.Authorization!.Scheme);
                    Assert.Equal(FakeSecrets.CopilotToken, request.Headers.Authorization.Parameter);
                    Assert.Equal("yawble/" + Yawble.Core.CoreInfo.Version, request.Headers.UserAgent.ToString());
                    return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
                };
                Assert.Equal(status == 401, await CopilotSignInCheck.IsRejectedAsync(FakeSecrets.CopilotToken, CancellationToken.None));
                Assert.Equal(1, calls);
            }
            foreach (var error in new Exception[] { new HttpRequestException("fake network failure"), new TaskCanceledException("fake timeout") })
            {
                CopilotSignInCheck.Send = (_, _) => throw error;
                Assert.False(await CopilotSignInCheck.IsRejectedAsync(FakeSecrets.CopilotToken, CancellationToken.None));
                CopilotSignInCheck.Send = (_, _) => Task.FromException<HttpResponseMessage>(error);
                Assert.False(await CopilotSignInCheck.IsRejectedAsync(FakeSecrets.CopilotToken, CancellationToken.None));
            }
            foreach (var token in new[] { "", "   " })
            {
                var calls = 0;
                CopilotSignInCheck.Send = (_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)); };
                Assert.False(await CopilotSignInCheck.IsRejectedAsync(token, CancellationToken.None));
                Assert.Equal(1, calls);
            }
            var client = (HttpClient)typeof(CopilotSignInCheck).GetField("s_http", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            Assert.Equal(TimeSpan.FromSeconds(10), client.Timeout);
            Assert.Equal(count, CopilotSignInCheck.RealRequests);
        }
        finally { CopilotSignInCheck.Send = before; }
    }

    [Fact]
    public void AThrowingBodyDisposesTheActualFixtureAndRestoresTheRealSender()
    {
        var before = CopilotSignInCheck.Send;
        var store = Yawble.Core.Agents.SignInCatalog.Store;
        Assert.Same(CopilotSignInCheck.RealSend, before);
        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var fixture = new NoBusToolsRunTests();
            Assert.NotSame(before, CopilotSignInCheck.Send);
            throw new InvalidOperationException("fake test failure");
        }));
        Assert.Same(before, CopilotSignInCheck.Send);
        Assert.Same(store, Yawble.Core.Agents.SignInCatalog.Store);
    }
}