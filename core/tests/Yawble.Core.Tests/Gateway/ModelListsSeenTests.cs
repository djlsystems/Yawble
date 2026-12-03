using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Yawble.Core.Gateway;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// The model lists agents fetch through the gateway, kept (ids only) for the model pickers: Copilot CLI names its models
/// only in its interactive picker, so its list is the one its last run was answered.
/// </summary>
public sealed class ModelListsSeenTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-model-lists-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task CopilotsModelsReply_ThroughARunsGateway_IsKeptAsItsPickersChatModels()
    {
        await using var f = await GatewayFixture.StartAsync(copilotToken: () => FakeSecrets.CopilotToken);
        await using var gateway = f.StartRun(1, vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Copilot }, copilotFromHost: true);
        using var http = ProxyClient.For(gateway);
        Assert.Null(f.Host.ModelLists.For(AgentCli.Copilot));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{Vhosts.Copilot}/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AgentPresets.CopilotPlaceholder(gateway.Token.Value));
        using var response = await http.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The CLI gets the reply as sent.
        Assert.Equal(FakeUpstream.CopilotModels, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(["gpt-5.6-sol", "claude-sonnet-5-5"], f.Host.ModelLists.For(AgentCli.Copilot));
        Assert.Null(f.Host.ModelLists.For(AgentCli.Grok));
    }

    [Fact]
    public void OnlyCopilotsGetModels_IsAListRequest()
    {
        Assert.True(ModelListsSeen.IsListRequest(Vhosts.Copilot, "GET", "/models"));
        Assert.True(ModelListsSeen.IsListRequest(Vhosts.Copilot, "GET", "/models?x=1"));
        Assert.False(ModelListsSeen.IsListRequest(Vhosts.Copilot, "POST", "/models"));
        Assert.False(ModelListsSeen.IsListRequest(Vhosts.Copilot, "GET", "/models/gpt-5.6-sol"));
        Assert.False(ModelListsSeen.IsListRequest(Vhosts.Codex, "GET", "/models"));
    }

    [Fact]
    public void AGzippedReply_IsRead_AndTheListIsWrittenToItsFile_AndReadBackByTheNextStart()
    {
        var file = Path.Combine(_dir, "model-lists.json");
        var first = new ModelListsSeen(file);
        first.Record(Vhosts.Copilot, Gzip(FakeUpstream.CopilotModels), "gzip");
        Assert.Equal(["gpt-5.6-sol", "claude-sonnet-5-5"], first.For(AgentCli.Copilot));
        var written = File.ReadAllText(file);
        Assert.DoesNotContain("capabilities", written); // ids only, never the reply

        Assert.Equal(["gpt-5.6-sol", "claude-sonnet-5-5"], new ModelListsSeen(file).For(AgentCli.Copilot));
    }

    [Fact]
    public void AReplyWithNoModels_OrNotJson_OrUnreadable_KeepsTheListBefore()
    {
        var seen = new ModelListsSeen(Path.Combine(_dir, "model-lists.json"));
        seen.Record(Vhosts.Copilot, Encoding.UTF8.GetBytes(FakeUpstream.CopilotModels), null);
        seen.Record(Vhosts.Copilot, Encoding.UTF8.GetBytes("""{"data":[]}"""), null);
        seen.Record(Vhosts.Copilot, Encoding.UTF8.GetBytes("<html>not json</html>"), null);
        seen.Record(Vhosts.Copilot, [1, 2, 3], "gzip");
        seen.Record(Vhosts.Copilot, Encoding.UTF8.GetBytes(FakeUpstream.CopilotModels), "compress");
        Assert.Equal(["gpt-5.6-sol", "claude-sonnet-5-5"], seen.For(AgentCli.Copilot));

        // A broken file is no list, not a failure.
        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{ not json");
        Assert.Null(new ModelListsSeen(Path.Combine(_dir, "broken.json")).For(AgentCli.Copilot));
    }

    private static byte[] Gzip(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress)) gz.Write(Encoding.UTF8.GetBytes(text));
        return ms.ToArray();
    }
}
