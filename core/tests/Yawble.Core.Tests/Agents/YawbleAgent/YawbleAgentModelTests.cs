using System.Text.Json;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Yawble Agent's model source on this computer: the own endpoint and key kept in the app's credential store (never the
/// database, never a run's files), the endpoint's shape (https, a plain DNS host, no look-alike), the status the screens and
/// the Agents tile read (configured or not, the endpoint's host only), the Yawble Cloud source's clear refusal, and the
/// launcher's refusal of a run with no usable source. Fake keys only.
/// </summary>
public sealed class YawbleAgentModelTests : IDisposable
{
    private const string Key = "FAKE-foundry-key-for-tests-0000";
    private const string BaseUrl = "https://foundry-fake.services.ai.azure.com/openai/v1";

    private readonly TempDb _db = new();
    private readonly CredentialService _credentials;
    private readonly YawbleAgentModel _model;

    public YawbleAgentModelTests()
    {
        _credentials = CredentialService.FileFallback(Path.Combine(_db.Dir, "data"), _db.ConnectionString);
        _model = new YawbleAgentModel(_credentials);
    }

    public void Dispose() => _db.Dispose();

    private static readonly YawbleCloudAgentStatus NotLinked = new("notLinked", null, null, null, null);

    private ModelCredentials Screens() => new(_credentials, GrokHome.InDataDir(Path.Combine(_db.Dir, "data")).EnsureCreated());

    [Theory]
    [InlineData("https://foundry-fake.services.ai.azure.com/openai/v1", "https://foundry-fake.services.ai.azure.com/openai/v1")]
    [InlineData("  https://FOUNDRY-Fake.Services.AI.Azure.com/openai/v1/  ", "https://foundry-fake.services.ai.azure.com/openai/v1")]
    [InlineData("https://foundry-fake.services.ai.azure.com./openai/v1", "https://foundry-fake.services.ai.azure.com/openai/v1")]
    [InlineData("https://foundry-fake.services.ai.azure.com:443/openai/v1", "https://foundry-fake.services.ai.azure.com/openai/v1")]
    [InlineData("HTTPS://api.example.com", "https://api.example.com/")]
    public void AnEndpoint_IsNormalised(string text, string expected)
    {
        Assert.Null(AgentModelEndpoint.Parse(text, out var url));
        Assert.Equal(new Uri(expected), url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://foundry-fake.services.ai.azure.com/openai/v1")]
    [InlineData("ftp://foundry-fake.services.ai.azure.com/openai/v1")]
    [InlineData("foundry-fake.services.ai.azure.com/openai/v1")]
    [InlineData("https://127.0.0.1/openai/v1")]
    [InlineData("https://[::1]/openai/v1")]
    [InlineData("https://10.0.0.5/v1")]
    [InlineData("https://localhost/v1")]
    [InlineData("https://api.localhost/v1")]
    [InlineData("https://bus.yawble.internal/mcp")]
    [InlineData("https://yawble-agent.yawble.internal/v1")]
    [InlineData("https://intranet/v1")]
    [InlineData("https://user:pass@foundry-fake.services.ai.azure.com/v1")]
    [InlineData("https://foundry-fake.services.ai.azure.com@evil.example.com/v1")]
    [InlineData("https://foundry-fake.services.ai.azure.com/v1?api-version=1")]
    [InlineData("https://foundry-fake.services.ai.azure.com/v1#x")]
    [InlineData("https://foundry-fake.services.ai.azure.com:8443/v1")]
    [InlineData("https://foundry-fake.services.ai.azure.com/v1\u0000")]
    [InlineData("https://foundry-fake\u0000.services.ai.azure.com/v1")]
    [InlineData("https://foundry-fake.services.ai.azure.com/v1\nx")]
    [InlineData("https://foundry-fake.services.ai.azure.com\t/v1")]
    [InlineData("https://foundry fake.services.ai.azure.com/v1")]
    [InlineData("https://f\u043Eundry-fake.services.ai.azure.com/v1")] // a Cyrillic o
    [InlineData("https://foundry-fake.services.ai.azure.com/v1\u200B")]
    [InlineData("https://foundry-fake.services.ai.azure.com\uFF0Eevil.com/v1")]
    [InlineData("https://foundry-fake..azure.com/v1")]
    [InlineData("https://-foundry.azure.com/v1")]
    public void AnEndpointThatIsNotPlainHttpsToANamedHost_IsRefused_WithAReason(string? text)
    {
        var why = AgentModelEndpoint.Parse(text, out var url);
        Assert.False(string.IsNullOrWhiteSpace(why));
        Assert.Null(url);
        // The screens refuse it too, and store nothing.
        var refusal = Assert.Throws<BusRefusal>(() => Screens().SetYawbleAgentKey(text!, Key));
        Assert.Equal("bad_endpoint", refusal.Code);
        Assert.Null(_credentials.Get(CredentialSlot.YawbleAgentApiKey));
        Assert.Null(_credentials.Get(CredentialSlot.YawbleAgentBaseUrl));
    }

    [Fact]
    public void AnEndpointLongerThanTheLimit_IsRefused_AndOneAtTheLimitIsNot()
    {
        var head = "https://foundry-fake.services.ai.azure.com/";
        Assert.Null(AgentModelEndpoint.Parse(head + new string('a', AgentModelEndpoint.MaxLength - head.Length), out _));
        Assert.NotNull(AgentModelEndpoint.Parse(head + new string('a', AgentModelEndpoint.MaxLength - head.Length + 1), out _));
    }

    [Fact]
    public void TheOwnKey_IsKeptInTheCredentialStore_NeverInTheDatabase_AndTheStatusShowsTheHostOnly()
    {
        var screens = Screens();
        Assert.False(screens.Status().YawbleAgent!.Configured);
        var status = screens.Status();
        Assert.Equal(new YawbleAgentCredentials("ownKey", false, null, new SecretStatus(false), NotLinked), status.YawbleAgent);

        screens.SetYawbleAgentKey(BaseUrl + "/", "  " + Key + " ");
        Assert.Equal(Key, _credentials.Get(CredentialSlot.YawbleAgentApiKey));
        Assert.Equal(BaseUrl, _credentials.Get(CredentialSlot.YawbleAgentBaseUrl));
        Assert.Equal(new YawbleAgentCredentials("ownKey", true, "foundry-fake.services.ai.azure.com", new SecretStatus(true), NotLinked),
            screens.Status().YawbleAgent);
        var json = JsonSerializer.Serialize(screens.Status(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"yawbleAgent\":{\"mode\":\"ownKey\",\"configured\":true,\"endpointHost\":\"foundry-fake.services.ai.azure.com\"", json);
        Assert.DoesNotContain(Key, json);
        Assert.DoesNotContain("/openai/v1", json);

        // The database (and its WAL) holds no key: the store is the 0600 file here, in its own folder.
        var store = Path.Combine(_db.Dir, "data", "credentials");
        Assert.Contains(Directory.EnumerateFiles(_db.Dir, "*", SearchOption.AllDirectories), f => f.StartsWith(store, StringComparison.Ordinal));
        foreach (var file in Directory.EnumerateFiles(_db.Dir, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(store, StringComparison.Ordinal)))
        {
            using var read = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var text = new StreamReader(read);
            Assert.DoesNotContain(Key, text.ReadToEnd());
        }
    }

    [Fact]
    public void ResolvingGivesTheOneUpstream_WithTheKeyInApiKey_AndToStringNeverShowsIt()
    {
        Assert.Equal(YawbleAgentModel.NotConfigured, _model.Resolve().Problem);
        _model.SetOwnKey(BaseUrl, Key);
        var up = _model.Resolve().Upstream!;
        Assert.Equal((new Uri(BaseUrl), "api-key", Key), (up.BaseUrl, up.Header, up.Value));
        Assert.Equal(new Uri(BaseUrl + "/chat/completions"), up.Target("/chat/completions"));
        Assert.DoesNotContain(Key, up.ToString());
        Assert.DoesNotContain(Key, _model.Resolve().ToString());
    }

    [Fact]
    public void AnEndpointLeftInTheStoreThatIsNotUsable_IsRefused_NotUsed()
    {
        _credentials.Set(CredentialSlot.YawbleAgentApiKey, Key);
        _credentials.Set(CredentialSlot.YawbleAgentBaseUrl, "http://foundry-fake.services.ai.azure.com/openai/v1");
        var resolved = _model.Resolve();
        Assert.Null(resolved.Upstream);
        Assert.Contains("https", resolved.Problem);
        Assert.False(_model.OwnKeyStatus().Configured);
        Assert.Equal(SignInStatus.NotSignedIn, SignInCatalog.YawbleAgent(_model).Status);
    }

    [Fact]
    public void TheYawbleCloudSource_IsAClearRefusal_WhileThisComputerIsNotLinked()
    {
        _model.SetOwnKey(BaseUrl, Key);
        Assert.Equal("this computer is not linked to Yawble Cloud: link it in Settings → Yawble Cloud", _model.Resolve(YawbleAgentModel.YawbleCloud).Problem);
        Assert.NotNull(_model.Resolve("somethingElse").Problem);
        foreach (IModelCredentials screens in new IModelCredentials[] { Screens(), new FakeModelCredentials { CloudLinked = false } })
        {
            var refusal = Assert.Throws<BusRefusal>(() => screens.SetMode("yawble-agent", "yawbleCloud"));
            Assert.Equal(("not_linked", "link this computer to Yawble Cloud first"), (refusal.Code, refusal.Message));
            Assert.Equal("not_connected", Assert.Throws<BusRefusal>(() => new FakeModelCredentials().SetMode("yawble-agent", "ownKey")).Code);
            Assert.Equal("bad_mode", Assert.Throws<BusRefusal>(() => screens.SetMode("yawble-agent", "cloud")).Code);
            Assert.Equal(NotLinked, screens.Status().YawbleAgent!.Cloud);
        }
        Screens().SetMode("yawble-agent", "ownKey");
    }

    [Fact]
    public void AShortOrMultiLineKey_IsRefused_AndRemovingTheKey_ForgetsBoth()
    {
        var screens = Screens();
        Assert.Equal("bad_format", Assert.Throws<BusRefusal>(() => screens.SetYawbleAgentKey(BaseUrl, "short")).Code);
        Assert.Equal("bad_format", Assert.Throws<BusRefusal>(() => screens.SetYawbleAgentKey(BaseUrl, "two words-here")).Code);
        Assert.Equal("empty", Assert.Throws<BusRefusal>(() => screens.SetYawbleAgentKey(BaseUrl, " ")).Code);
        Assert.Null(_credentials.Get(CredentialSlot.YawbleAgentBaseUrl));
        screens.SetYawbleAgentKey(BaseUrl, Key);
        Assert.Equal("not_connected", Assert.Throws<BusRefusal>(() => { screens.Remove("yawbleAgentKey"); screens.SetMode("yawble-agent", "ownKey"); }).Code);
        Assert.Null(_credentials.Get(CredentialSlot.YawbleAgentApiKey));
        Assert.Null(_credentials.Get(CredentialSlot.YawbleAgentBaseUrl));
        Assert.False(screens.Status().YawbleAgent!.Configured);
    }

    [Fact]
    public void TheFakeCredentials_KeepTheSameContract_WithoutAKey()
    {
        var fake = new FakeModelCredentials();
        Assert.Equal("bad_endpoint", Assert.Throws<BusRefusal>(() => fake.SetYawbleAgentKey("http://x.example.com/v1", Key)).Code);
        fake.SetYawbleAgentKey(BaseUrl, Key);
        Assert.Equal(new YawbleAgentCredentials("ownKey", true, "foundry-fake.services.ai.azure.com", new SecretStatus(true),
            new YawbleCloudAgentStatus("notSignedIn", null, null, null, FakeModelCredentials.FakeCloudHost)), fake.Status().YawbleAgent);
        fake.SetMode("yawble-agent", "ownKey");
        fake.Remove("yawbleAgentKey");
        Assert.False(fake.Status().YawbleAgent!.Configured);
    }

    [Fact]
    public async Task TheAgentsTile_SaysConfiguredWithTheHost_OrHowToAddIt_NeverTheKey()
    {
        var detected = TestClis.Found(AgentClis.YawbleAgent, "/opt/yawble-agent", ["/opt"], []);
        var overlay = new GatewaySignInOverlay(new FakeCliDetector(detected, TestClis.Missing("claude")), null, yawbleAgent: _model);
        var ct = TestContext.Current.CancellationToken;

        var before = (await overlay.DetectOneAsync("yawble-agent", ct))!.SignIn!;
        Assert.Equal(SignInStatus.NotSignedIn, before.Status);
        Assert.StartsWith(SignInCatalog.YawbleAgentNotConfigured, before.Detail);
        Assert.Contains("Yawble Cloud", before.Detail);

        _model.SetOwnKey(BaseUrl, Key);
        var after = (await overlay.DetectAllAsync(ct)).Single(c => c.CliId == "yawble-agent").SignIn!;
        Assert.Equal(SignInStatus.SignedIn, after.Status);
        Assert.Contains("foundry-fake.services.ai.azure.com", after.Detail);
        Assert.DoesNotContain(Key, after.Detail);
        Assert.DoesNotContain("/openai/v1", after.Detail);
        Assert.Empty(after.Files);
        Assert.Empty(after.Environment);
        // Another CLI's detection is left as it is.
        Assert.Null((await overlay.DetectOneAsync("claude", ct))!.SignIn);
    }

    [Fact]
    public void TheLauncherAsksTheModelSource_ForYawbleAgentOnly()
    {
        var modes = new HostSignInModes(_model);
        Assert.Equal(CredentialMode.YawbleAgentGatewayModel, modes.ModeFor(AgentCli.YawbleAgent));
        Assert.Equal($"Yawble Agent cannot run: {YawbleAgentModel.NotConfigured}", ((ICredentialModes)modes).NotReady(AgentCli.YawbleAgent));
        foreach (var other in Enum.GetValues<AgentCli>().Where(c => c != AgentCli.YawbleAgent))
            Assert.Null(((ICredentialModes)modes).NotReady(other));
        _model.SetOwnKey(BaseUrl, Key);
        Assert.Null(((ICredentialModes)modes).NotReady(AgentCli.YawbleAgent));
        Assert.Null(((ICredentialModes)new HostSignInModes()).NotReady(AgentCli.YawbleAgent));
    }
}
