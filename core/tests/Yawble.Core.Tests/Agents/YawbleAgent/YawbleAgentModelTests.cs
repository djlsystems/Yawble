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
/// Yawble Agent's model source on this computer is Yawble Cloud only: the status the screens read (mode always yawbleCloud,
/// one sentence saying what to do while not linked or not signed in), the switch and the own key refused bad_params, the
/// upstream refused with the same sentence, an own endpoint and key an older app kept removed from the credential store
/// (never shown), the Agents tile and the launcher's refusal. Fake tokens and keys only.
/// </summary>
public sealed class YawbleAgentModelTests : IDisposable
{
    private const string Token = "yat_FAKE-agent-token-for-tests-0000";
    private const string OldKey = "FAKE-foundry-key-for-tests-0000";
    private const string Site = "https://cloud.example.com/";

    private readonly TempDb _db = new();
    private readonly CredentialService _credentials;
    private readonly YawbleAgentModel _model;
    private YawbleCloudLink? _link;

    public YawbleAgentModelTests()
    {
        _credentials = CredentialService.FileFallback(Path.Combine(_db.Dir, "data"), _db.ConnectionString);
        _model = new YawbleAgentModel(_credentials) { CloudLink = () => _link };
    }

    public void Dispose() => _db.Dispose();

    private ModelCredentials Screens() => new(_credentials, GrokHome.InDataDir(Path.Combine(_db.Dir, "data")).EnsureCreated(), yawbleAgent: _model);

    private void Link() => _link = YawbleCloudLink.From(Site, "inst-42", "desk-1");

    private void SignIn()
    {
        Link();
        _credentials.Set(CredentialSlot.YawbleCloudAgentToken, Token);
        _credentials.Set(CredentialSlot.YawbleCloudAgentSite, Site);
    }

    private static string Json(CredentialStatus status) => JsonSerializer.Serialize(status, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void TheStatus_IsYawbleCloud_WithOneSentence_NotLinked_NotSignedIn_AndNoneOnceSignedIn()
    {
        var notLinked = Screens().Status().YawbleAgent!;
        Assert.Equal(new YawbleAgentCredentials("yawbleCloud", new YawbleCloudAgentStatus("notLinked", null, null, null, null),
            "Link this computer to Yawble Cloud in Settings → Cloud Link, then sign in to use Yawble Agent."), notLinked);

        Link();
        var notSignedIn = Screens().Status().YawbleAgent!;
        Assert.Equal(new YawbleAgentCredentials("yawbleCloud", new YawbleCloudAgentStatus("notSignedIn", null, null, null, "cloud.example.com"),
            "Sign in to Yawble Cloud in Settings → Agents → Yawble Agent to use Yawble Agent."), notSignedIn);

        SignIn();
        var signedIn = Screens().Status().YawbleAgent!;
        Assert.Equal(new YawbleAgentCredentials("yawbleCloud", new YawbleCloudAgentStatus("signedIn", null, null, null, "cloud.example.com"), null), signedIn);

        // The wire shape: mode, cloud, message; none of the own key's fields, never the token.
        var json = Json(Screens().Status());
        Assert.Contains("\"yawbleAgent\":{\"mode\":\"yawbleCloud\",\"cloud\":{\"state\":\"signedIn\",\"message\":null,\"userCode\":null,\"verificationUrl\":null,\"siteHost\":\"cloud.example.com\"},\"message\":null}", json);
        foreach (var gone in new[] { "configured", "endpointHost", "\"key\"", "ownKey", Token })
            Assert.DoesNotContain(gone, json);
    }

    [Theory]
    [InlineData("notLinked", YawbleAgentModel.NotLinked)]
    [InlineData("notSignedIn", YawbleAgentModel.CloudNotSignedIn)]
    [InlineData("signingIn", YawbleAgentModel.CloudNotSignedIn)]
    [InlineData("signedIn", null)]
    [InlineData("refused", null)]
    public void TheStatusSentence_FollowsTheCloudState(string state, string? sentence) => Assert.Equal(sentence, YawbleAgentModel.StatusMessage(state));

    [Fact]
    public void NotReady_SaysWhatToDo_UntilSignedInOnTheLinkedSite()
    {
        Assert.Equal(YawbleAgentModel.NotLinked, _model.NotReady());
        Link();
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, _model.NotReady());
        SignIn();
        Assert.Null(_model.NotReady());
        // A token given by another site than the one linked now is not a sign-in here.
        _link = YawbleCloudLink.From("https://other.example.com/", "inst-42", "desk-1");
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, _model.NotReady());
    }

    [Fact]
    public void ResolvingGivesTheYawbleCloudProxy_OrTheSentence_AndToStringNeverShowsTheToken()
    {
        Assert.Equal((null, YawbleAgentModel.NotLinked), (_model.Resolve().Upstream, _model.Resolve().Problem));
        Link();
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, _model.Resolve().Problem);
        SignIn();
        var up = _model.Resolve().Upstream!;
        Assert.Equal((new Uri("https://cloud.example.com/api/agent/openai/v1"), "Authorization", "Bearer " + Token),
            (new Uri(up.BaseUrl.AbsoluteUri.TrimEnd('/')), up.Header, up.Value));
        Assert.DoesNotContain(Token, up.ToString());
        Assert.Equal("yawbleCloud", _model.Mode);
    }

    [Fact]
    public void TheSwitchAndTheOwnKey_AreRefusedBadParams_InTheRealAndTheFakeCredentials_AndNothingIsStored()
    {
        SignIn();
        foreach (IModelCredentials screens in new IModelCredentials[] { Screens(), new FakeModelCredentials() })
        {
            foreach (var mode in new[] { "ownKey", "yawbleCloud", "cloud", "" })
                AssertCloudOnly(() => screens.SetMode("yawble-agent", mode));
            AssertCloudOnly(() => screens.Remove("yawbleAgentKey"));
            AssertCloudOnly(() => screens.SetYawbleAgentKey("https://foundry-fake.services.ai.azure.com/openai/v1", OldKey));
            Assert.Equal("yawbleCloud", screens.Status().YawbleAgent!.Mode);
            // The other CLIs' switches are as they were.
            Assert.Equal("bad_mode", Assert.Throws<BusRefusal>(() => screens.SetMode("claude", "ownKey")).Code);
        }
        foreach (var key in YawbleAgentModel.RetiredStoreKeys) Assert.Null(_credentials.Store.Get(key));
        Assert.Null(_model.NotReady());
    }

    private static void AssertCloudOnly(Action call)
    {
        var refusal = Assert.Throws<BusRefusal>(call);
        Assert.Equal(("bad_params", "Yawble Agent uses Yawble Cloud only"), (refusal.Code, refusal.Message));
    }

    [Fact]
    public void TheFakeCredentials_GiveTheSameStatus()
    {
        var fake = new FakeModelCredentials { CloudLinked = false };
        Assert.Equal(new YawbleAgentCredentials("yawbleCloud", new YawbleCloudAgentStatus("notLinked", null, null, null, null), YawbleAgentModel.NotLinked),
            fake.Status().YawbleAgent);
        fake.CloudLinked = true;
        Assert.Equal(new YawbleAgentCredentials("yawbleCloud", new YawbleCloudAgentStatus("notSignedIn", null, null, null, FakeModelCredentials.FakeCloudHost),
            YawbleAgentModel.CloudNotSignedIn), fake.Status().YawbleAgent);
        fake.Remove("yawbleCloud");
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, fake.Status().YawbleAgent!.Message);
    }

    [Fact]
    public void AnOwnKeyAnOlderAppKept_IsRemovedFromTheStore_Once_ByName_NeverShown()
    {
        _credentials.Store.Set("yawble-agent.api-key", OldKey);
        _credentials.Store.Set("yawble-agent.base-url", "https://foundry-fake.services.ai.azure.com/openai/v1");
        _credentials.Store.Set("yawble-agent.mode", "ownKey");
        SignIn();

        var removed = _model.RemoveRetiredOwnKey();
        Assert.Equal(["yawble-agent.api-key", "yawble-agent.base-url", "yawble-agent.mode"], removed);
        Assert.DoesNotContain(removed, r => r.Contains(OldKey, StringComparison.Ordinal));
        foreach (var key in YawbleAgentModel.RetiredStoreKeys) Assert.Null(_credentials.Store.Get(key));
        // The Yawble Cloud sign-in is not touched.
        Assert.Equal(Token, _credentials.Get(CredentialSlot.YawbleCloudAgentToken));
        Assert.Null(_model.NotReady());
        // Nothing left: the next start removes nothing.
        Assert.Empty(_model.RemoveRetiredOwnKey());
        Assert.DoesNotContain(OldKey, Json(Screens().Status()));
    }

    [Fact]
    public async Task TheAgentsTile_SaysTheSentence_OrSignedInWithTheSite_NeverTheToken()
    {
        var detected = TestClis.Found(AgentClis.YawbleAgent, "/opt/yawble-agent", ["/opt"], []);
        var overlay = new GatewaySignInOverlay(new FakeCliDetector(detected, TestClis.Missing("claude")), null, yawbleAgent: _model);
        var ct = TestContext.Current.CancellationToken;

        var notLinked = (await overlay.DetectOneAsync("yawble-agent", ct))!.SignIn!;
        Assert.Equal((SignInStatus.NotSignedIn, YawbleAgentModel.NotLinked), (notLinked.Status, notLinked.Detail));
        Link();
        var notSignedIn = (await overlay.DetectOneAsync("yawble-agent", ct))!.SignIn!;
        Assert.Equal((SignInStatus.NotSignedIn, YawbleAgentModel.CloudNotSignedIn), (notSignedIn.Status, notSignedIn.Detail));

        SignIn();
        var after = (await overlay.DetectAllAsync(ct)).Single(c => c.CliId == "yawble-agent").SignIn!;
        Assert.Equal(SignInStatus.SignedIn, after.Status);
        Assert.Contains("cloud.example.com", after.Detail);
        Assert.DoesNotContain(Token, after.Detail);
        Assert.DoesNotContain("own key", after.Detail);
        Assert.Empty(after.Files);
        Assert.Empty(after.Environment);
        // Another CLI's detection is left as it is.
        Assert.Null((await overlay.DetectOneAsync("claude", ct))!.SignIn);
    }

    [Fact]
    public void TheLauncher_RefusesAYawbleAgentRun_WithTheSentence_ForYawbleAgentOnly()
    {
        var modes = new HostSignInModes(_model);
        Assert.Equal(CredentialMode.YawbleAgentGatewayModel, modes.ModeFor(AgentCli.YawbleAgent));
        Assert.Equal(YawbleAgentModel.NotLinked, ((ICredentialModes)modes).NotReady(AgentCli.YawbleAgent));
        Link();
        Assert.Equal(YawbleAgentModel.CloudNotSignedIn, ((ICredentialModes)modes).NotReady(AgentCli.YawbleAgent));
        foreach (var other in Enum.GetValues<AgentCli>().Where(c => c != AgentCli.YawbleAgent))
            Assert.Null(((ICredentialModes)modes).NotReady(other));
        SignIn();
        Assert.Null(((ICredentialModes)modes).NotReady(AgentCli.YawbleAgent));
        Assert.Null(((ICredentialModes)new HostSignInModes()).NotReady(AgentCli.YawbleAgent));
    }
}
