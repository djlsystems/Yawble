using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// Each agent CLI's own model host and path, through a real run gateway: a complete answer is told to the run as one,
/// once. Codex's host needs a sign-in file, so its path is only checked against the gateway's list
/// (ModelAnswerScanTests).
/// </summary>
public sealed class ModelCallPathTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Messages = "data: {\"type\":\"content_block_start\"}\n\ndata: {\"type\":\"message_stop\"}\n\n";
    private const string Responses = "data: {\"type\":\"response.output_item.done\"}\n\ndata: {\"type\":\"response.completed\",\"response\":{\"error\":null,\"output\":[]}}\n\n";
    private const string Chat = "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}],\"error\":null}\n\ndata: {\"choices\":[],\"usage\":{}}\n\ndata: [DONE]\n\n";

    /// <summary>What the run was told of one POST: null for an answer, else why not.</summary>
    private static async Task<(int Status, string?[] Told)> PostAsync(string vhost, string path, string reply)
    {
        await using var f = await GatewayFixture.StartAsync(copilotToken: () => FakeSecrets.CopilotToken);
        f.Credentials.Set(CredentialSlot.ClaudeSetupToken, FakeSecrets.SetupToken);
        f.Credentials.Set(CredentialSlot.XaiApiKey, FakeSecrets.XaiKey);
        FakeSecrets.WriteGrokAuth(f.GrokHome, FakeSecrets.GrokSession1, DateTimeOffset.UtcNow.AddHours(5));
        f.Upstream.ModelReply = http => http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(reply)).AsTask();
        var told = new ConcurrentQueue<string?>();
        await using var gateway = f.Host.Start(new RunGatewaySpec(1, "Alpha/m1", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { vhost }, [], TimeSpan.FromHours(1))
            { CopilotFromHost = vhost == Vhosts.Copilot, ModelRequest = () => told.Enqueue }, new NoBus());
        using var http = ProxyClient.For(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{vhost}{path}")
        {
            Content = new StringContent("{\"model\":\"grok-4.7\"}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        using var response = await http.SendAsync(request, Ct);
        await response.Content.ReadAsStringAsync(Ct);
        await Yawble.Core.Tests.Bus.Wait.UntilAsync(() => !told.IsEmpty, "the call's end");
        return ((int)response.StatusCode, [.. told]);
    }

    [Theory]
    [InlineData(Vhosts.Model, "/v1/messages?beta=true", Messages)]
    [InlineData(Vhosts.Grok, "/v1/responses", Responses)]
    [InlineData(Vhosts.Grok, "/v1/chat/completions", Chat)]
    [InlineData(Vhosts.Xai, "/v1/responses", Responses)]
    [InlineData(Vhosts.Xai, "/v1/chat/completions", Chat)]
    [InlineData(Vhosts.Copilot, "/responses", Responses)]
    [InlineData(Vhosts.Copilot, "/chat/completions", Chat)]
    public async Task ACompleteAnswer_OnEachClisOwnPath_IsToldOnce(string vhost, string path, string reply)
    {
        var (status, told) = await PostAsync(vhost, path, reply);
        Assert.Equal(200, status);
        Assert.Equal([null], told);
    }

    /// <summary>The gateway's own refusal is a failed call with its status, never "no connection".</summary>
    [Theory]
    [InlineData(Vhosts.Model, "/v1/responses")]
    [InlineData(Vhosts.Copilot, "/v1/messages")]
    [InlineData("nothing.yawble.internal", "/v1/messages")] // a model host with no upstream
    public async Task ARefusedCall_IsToldWithItsStatus(string vhost, string path)
    {
        var (status, told) = await PostAsync(vhost, path, Messages);
        Assert.Equal(403, status);
        Assert.Equal(["status 403"], told);
    }
}
