using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Credentials;

/// <summary>A keyring described as data. It records every search and every read of a secret; nothing real is looked up.</summary>
internal sealed class FakeSecretService : ISecretServiceItems
{
    private readonly List<(SecretServiceItem Item, string Secret)> _items = [];
    private int _finds;
    private int _reads;

    public int Finds => Volatile.Read(ref _finds);
    public int Reads => Volatile.Read(ref _reads);
    public int Cancelled;
    public SecretServiceFault? Fault { get; set; }
    public bool ReadFails { get; set; }

    /// <summary>Calls wait until they are cancelled.</summary>
    public bool Silent { get; set; }

    /// <summary>The token of each silent call, added as the call starts to wait for its cancel.</summary>
    public System.Collections.Concurrent.BlockingCollection<CancellationToken> SilentCalls { get; } = [];

    /// <summary>Calls wait for this, whatever their token says.</summary>
    public ManualResetEventSlim? Deaf { get; set; }

    /// <summary>Runs inside each read, before it answers.</summary>
    public Action? DuringRead { get; set; }

    public FakeSecretService Add(string id, string? username, string secret, bool locked = false, string? account = null, ulong changed = 1)
    {
        lock (_items) _items.Add((new SecretServiceItem(id, locked, username, account, changed), secret));
        return this;
    }

    public FakeSecretService Clear()
    {
        lock (_items) _items.Clear();
        return this;
    }

    public IReadOnlyList<SecretServiceItem> Find(string service, CancellationToken ct)
    {
        Interlocked.Increment(ref _finds);
        Answer(service, ct);
        lock (_items) return [.. _items.Select(i => i.Item)];
    }

    public string? ReadSecret(string service, string id, CancellationToken ct)
    {
        Interlocked.Increment(ref _reads);
        Answer(service, ct);
        DuringRead?.Invoke();
        if (ReadFails) throw new SecretServiceException(SecretServiceFault.ReadFailed);
        lock (_items) return _items.Where(i => i.Item.Id == id && !i.Item.Locked).Select(i => i.Secret).FirstOrDefault();
    }

    private void Answer(string service, CancellationToken ct)
    {
        Assert.Equal("copilot-cli", service);
        Deaf?.Wait(CancellationToken.None);
        if (Silent)
        {
            SilentCalls.Add(ct, CancellationToken.None);
            ct.WaitHandle.WaitOne();
            Interlocked.Increment(ref Cancelled);
            ct.ThrowIfCancellationRequested();
        }
        if (Fault is { } fault) throw new SecretServiceException(fault);
    }
}

/// <summary>
/// Copilot's own sign-in on Linux: which keyring entry counts, what a locked, missing or silent keyring says, how long a
/// token is kept, when the plain-text file is used, and that no text holds the token. Fakes only: no keyring, no Copilot.
/// </summary>
public class LinuxCopilotSignInReaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Home = "/home/alice/.copilot";
    private const string Config = Home + "/config.json";
    private const string Settings = Home + "/settings.json";
    private const string Alice = "https://github.com:alice";
    private const string AllowPlain = """{ "storeTokenPlaintext": true }""";

    private static readonly string Token = "gho_" + "FAKElinuxCopilotOne00000000000000000";
    private static readonly string Other = "gho_" + "FAKElinuxCopilotTwo00000000000000000";

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private readonly FakeSecretService _keyring = new();
    private readonly Dictionary<string, string> _files = [];
    private readonly List<string> _opened = [];
    private readonly Clock _clock = new();

    private LinuxCopilotSignInReader Reader(TimeSpan? limit = null, string home = Home) => new(_keyring, home, f =>
    {
        lock (_opened) _opened.Add(f);
        return _files.GetValueOrDefault(f);
    }, limit ?? TimeSpan.FromSeconds(20), _clock);

    private static string Plain(string account, string token) => $$"""{ "copilotTokens": { "{{account}}": "{{token}}" } }""";

    // ------------------------------------------------------------------ which entry

    [Theory]
    [InlineData("https://github.com:alice")]
    [InlineData("https://github.com:alice:github")]
    [InlineData("https://github.com:alice-b_corp")]
    public void AGitHubAccountOfCopilot_IsFoundWithoutReadingItsSecret_ThenRead(string account)
    {
        _keyring.Add("/1", account, Token);
        var reader = Reader();
        var entry = reader.Find();
        Assert.Equal((true, account, null), (entry.Found, entry.Where, entry.Problem));
        Assert.Equal(0, _keyring.Reads);
        Assert.Equal(Token, reader.Read().Token);
        Assert.Empty(_opened); // the files are not looked at while the keyring has it
    }

    [Fact]
    public void TheNameIsTakenFromEitherAttribute()
    {
        _keyring.Add("/1", null, Token, account: Alice);
        Assert.Equal(Token, Reader().Read().Token);
    }

    [Fact]
    public void OfTwoAccounts_TheFirstListedIsUsed_AndANamedOneIsReadByName()
    {
        _keyring.Add("/1", "https://github.com:zoe", Token).Add("/2", Alice, Other);
        var reader = Reader();
        Assert.Equal("https://github.com:zoe", reader.Find().Where);
        Assert.Equal(Token, reader.Read().Token);
        Assert.Equal(Other, reader.Read(Alice).Token);
    }

    [Theory]
    [InlineData("https://github.com:alice", "https://github.com:alice:github")]
    [InlineData("https://github.com:alice:github", "https://github.com:alice")]
    public void OfOneLoginsTwoEntries_TheNewerNameIsFoundAndRead_WhateverTheOrder(string first, string second)
    {
        const string newer = Alice + ":github";
        string Secret(string account) => account == newer ? Token : Other;
        _keyring.Add("/1", first, Secret(first)).Add("/2", second, Secret(second));
        var reader = Reader();
        Assert.Equal(newer, reader.Find().Where);
        Assert.Equal(Token, reader.Read().Token);
        reader.Find();
        Assert.Equal(Token, reader.Read(newer).Token);
        Assert.Equal(1, _keyring.Reads); // finding again chose the same entry: kept
        Assert.Equal(Other, reader.Read(Alice).Token); // the other one only by its own name
    }

    [Theory]
    [InlineData("https://github.com:alice", "https://github.com:alice:github")]
    [InlineData("https://github.com:alice:github", "https://github.com:alice")]
    public void TheFileChoosesAsTheKeyringDoes(string first, string second)
    {
        const string newer = Alice + ":github";
        string Secret(string account) => account == newer ? Token : Other;
        _files[Settings] = AllowPlain;
        _files[Config] = $$"""{ "copilotTokens": { "{{first}}": "{{Secret(first)}}", "{{second}}": "{{Secret(second)}}" } }""";
        Assert.True(Reader().Find().Found);
        Assert.Equal(Token, Reader().Read().Token);
        // The first login listed wins here too.
        _files[Config] = $$"""{ "copilotTokens": { "https://github.com:zoe": "{{Token}}", "{{newer}}": "{{Other}}" } }""";
        Assert.Equal(Token, Reader().Read().Token);
    }

    [Theory]
    [InlineData("https://github.com:zoe")]
    [InlineData("https://github.com:github")] // a login that is itself called github
    public void TheFirstLoginListedWins_AlsoWhenOnlyTheSecondHasTheNewerName(string first)
    {
        _keyring.Add("/1", first, Token).Add("/2", Alice + ":github", Other);
        var reader = Reader();
        Assert.Equal(first, reader.Find().Where);
        Assert.Equal(Token, reader.Read().Token);
    }

    [Theory]
    [InlineData("https://acme.ghe.com:alice")]
    [InlineData("https://github.com:alice:entra")]
    [InlineData("https://github.com.evil.example:alice")]
    [InlineData("https://xgithub.com:alice")]
    [InlineData("http://github.com:alice")]
    [InlineData("https://github.com:")]
    [InlineData("https://github.com:alice:copilot-mcp-oauth")]
    [InlineData("https://github.com:alice\n")]
    [InlineData("copilot-mcp-oauth")]
    [InlineData("copilot-mcp-oauth:https://github.com:alice")]
    [InlineData("alice")] // how the GitHub CLI names its entries
    [InlineData("")]
    [InlineData(null)]
    public void AnyOtherEntry_IsNeverRead(string? account)
    {
        _keyring.Add("/1", account, Token);
        var reader = Reader();
        var entry = reader.Find();
        Assert.False(entry.Found);
        Assert.Null(entry.Problem);
        Assert.Null(reader.Read().Token);
        Assert.Equal(0, _keyring.Reads);

        // Listed first, it does not hide Copilot's own.
        _keyring.Add("/2", Alice, Other);
        Assert.Equal(Other, reader.Read().Token);
    }

    // ------------------------------------------------------------------ a keyring that gives nothing

    [Theory]
    [InlineData(SecretServiceFault.NoLibrary, LinuxCopilotSignInReader.NoLibraryText)]
    [InlineData(SecretServiceFault.NoService, LinuxCopilotSignInReader.NoServiceText)]
    public void NoLibraryAndNoService_EachSayWhatToDo(SecretServiceFault fault, string text)
    {
        _keyring.Fault = fault;
        var reader = Reader();
        Assert.Equal((false, text), (reader.Find().Found, reader.Find().Problem));
        Assert.Equal((null, text), (reader.Read().Token, reader.Read().Problem));
        Assert.Equal((null, text), (reader.Read(Alice).Token, reader.Read(Alice).Problem));
    }

    [Theory]
    [InlineData("https://github.com:alice")]
    [InlineData(null)] // a locked keyring that keeps the names to itself
    public void ALockedKeyring_SaysSo_AndNeitherTheSecretNorTheFileIsRead(string? account)
    {
        _keyring.Add("/1", account, Token, locked: true);
        _files[Settings] = AllowPlain;
        _files[Config] = Plain(Alice, Other);
        var reader = Reader();
        Assert.Equal(LinuxCopilotSignInReader.LockedText, reader.Find().Problem);
        Assert.Equal((null, LinuxCopilotSignInReader.LockedText), (reader.Read().Token, reader.Read().Problem));
        Assert.Equal(0, _keyring.Reads);
        Assert.Empty(_opened);
    }

    [Fact]
    public void ALockedEntryOfAnotherHost_IsJustNotASignIn()
    {
        _keyring.Add("/1", "https://acme.ghe.com:alice", Token, locked: true);
        Assert.Null(Reader().Find().Problem);
    }

    [Fact]
    public void ASilentKeyring_IsCancelledAtTheLimit_AndTheFileIsNotUsedInstead() => SilentKeyring(lateThread: false);

    /// <summary>A busy computer: the limit passes before the call's own thread has got as far as the keyring.</summary>
    [Fact]
    public void ASilentKeyring_IsCancelledAtTheLimit_AlsoWhenTheCallsThreadIsLate() => SilentKeyring(lateThread: true);

    private void SilentKeyring(bool lateThread)
    {
        using var held = new ManualResetEventSlim(!lateThread);
        _keyring.Add("/1", Alice, Token).Silent = true;
        _keyring.Deaf = held;
        _files[Settings] = AllowPlain;
        _files[Config] = Plain(Alice, Other);
        var reader = Reader(TimeSpan.FromMilliseconds(100));
        Assert.Equal(LinuxCopilotSignInReader.NoAnswerText, reader.Find().Problem);
        if (lateThread) Assert.Equal(0, _keyring.Cancelled);
        held.Set();
        // Find does not wait for a thread that is late, so the test does. The token says whether Find had cancelled the call.
        Assert.True(_keyring.SilentCalls.TryTake(out var call, TimeSpan.FromSeconds(20)), "the call never reached the keyring");
        Assert.True(call.IsCancellationRequested);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _keyring.Cancelled) > 0, TimeSpan.FromSeconds(20)), "the cancelled call never ended");
        Assert.Equal(1, _keyring.Cancelled);
        Assert.Equal((null, LinuxCopilotSignInReader.NoAnswerText), (reader.Read().Token, reader.Read().Problem));
        Assert.Empty(_opened);
    }

    [Fact]
    public void ACallThatIgnoresItsCancel_IsLeftAlone_AndNoOtherStartsUntilItEnds()
    {
        using var deaf = new ManualResetEventSlim();
        _keyring.Add("/1", Alice, Token).Deaf = deaf;
        var reader = Reader(TimeSpan.FromSeconds(2));
        Assert.Equal(LinuxCopilotSignInReader.NoAnswerText, reader.Read().Problem);
        for (var i = 0; i < 5; i++) Assert.Equal(LinuxCopilotSignInReader.NoAnswerText, reader.Read().Problem);
        // The one call's thread may still be on its way on a busy computer.
        Assert.True(SpinWait.SpinUntil(() => _keyring.Finds > 0, TimeSpan.FromSeconds(20)), "the call never reached the keyring");
        Assert.Equal(1, _keyring.Finds);
        deaf.Set();
        Assert.True(SpinWait.SpinUntil(() => reader.Read().Token == Token, TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void AnEntryThatCannotBeReadOrIsEmpty_SaysSo()
    {
        _keyring.Add("/1", Alice, " ");
        Assert.Equal(LinuxCopilotSignInReader.ReadFailedText, Reader().Read().Problem);
        _keyring.ReadFails = true;
        Assert.Equal(LinuxCopilotSignInReader.ReadFailedText, Reader().Read().Problem);
    }

    // ------------------------------------------------------------------ kept in memory

    [Fact]
    public void ATokenIsReadOnce_AndAgainWhenItsTimeIsUp()
    {
        _keyring.Add("/1", Alice, Token);
        var reader = Reader();
        for (var i = 0; i < 5; i++) Assert.Equal(Token, reader.Read().Token);
        _clock.Advance(LinuxCopilotSignInReader.KeepFor - TimeSpan.FromSeconds(1));
        Assert.Equal(Token, reader.Read().Token);
        Assert.Equal((1, 1), (_keyring.Finds, _keyring.Reads));

        _keyring.Clear().Add("/1", Alice, Other, changed: 2);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(Other, reader.Read().Token);
    }

    [Fact]
    public void ARefusalDropsTheKeptToken()
    {
        _keyring.Add("/1", Alice, Token);
        var reader = Reader();
        reader.Read();
        _keyring.Clear().Add("/1", Alice, Other);
        reader.Forget();
        Assert.Equal(Other, reader.Read().Token);
    }

    [Fact]
    public void LookingAgain_DropsTheKeptToken_OnlyWhenTheEntryIsAnotherOrChanged()
    {
        _keyring.Add("/1", Alice, Token);
        var reader = Reader();
        reader.Read();
        reader.Find();
        Assert.Equal(Token, reader.Read().Token);
        Assert.Equal(1, _keyring.Reads); // the same entry: kept

        _keyring.Clear().Add("/1", Alice, Other, changed: 2); // signed in again
        reader.Find();
        Assert.Equal(Other, reader.Read().Token);

        _keyring.Clear(); // signed out
        reader.Find();
        Assert.Null(reader.Read().Token);
    }

    [Fact]
    public void ARefusalDuringARead_KeepsNothingOfThatRead()
    {
        _keyring.Add("/1", Alice, Token);
        var reader = Reader();
        _keyring.DuringRead = reader.Forget;
        reader.Read();
        _keyring.DuringRead = null;
        reader.Read();
        Assert.Equal(2, _keyring.Reads);
    }

    [Fact]
    public void AFailedReadIsNotKept()
    {
        _keyring.Fault = SecretServiceFault.NoService;
        var reader = Reader();
        Assert.Null(reader.Read().Token);
        _keyring.Fault = null;
        _keyring.Add("/1", Alice, Token);
        Assert.Equal(Token, reader.Read().Token);
    }

    // ------------------------------------------------------------------ the plain-text file

    [Theory]
    [InlineData(null)]
    [InlineData(SecretServiceFault.NoService)]
    [InlineData(SecretServiceFault.NoLibrary)]
    public void TheFileIsUsed_WhenTheKeyringHoldsNoEntry_AndTheSettingAllowsIt(SecretServiceFault? fault)
    {
        _keyring.Fault = fault;
        _files[Settings] = "// mine\n{ \"theme\": \"dark\", /* yes */ \"storeTokenPlaintext\": true, }";
        _files[Config] = $"// managed by copilot\n{{ \"copilotTokens\": {{ \"https://acme.ghe.com:alice\": \"{Other}\", \"{Alice}\": \"{Token}\", }}, }}";
        var reader = Reader();
        var entry = reader.Find();
        Assert.Equal((true, Config), (entry.Found, entry.Where));
        Assert.Equal(Token, reader.Read().Token);
        Assert.Equal(Token, reader.Read(entry.Where).Token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{ "storeTokenPlaintext": false }""")]
    [InlineData("""{ "storeTokenPlaintext": "true" }""")]
    [InlineData("{ broken")]
    [InlineData("[]")]
    public void WithoutTheSetting_TheFileIsNotEvenOpened(string? settings)
    {
        if (settings is not null) _files[Settings] = settings;
        _files[Config] = Plain(Alice, Token);
        var reader = Reader();
        Assert.False(reader.Find().Found);
        Assert.Null(reader.Read().Token);
        Assert.DoesNotContain(Config, _opened);
    }

    public static TheoryData<string?> UnusableFiles() =>
    [
        null!, "", "{ broken " + Token, "[]", "{}", """{ "copilotTokens": null }""",
        Plain(Alice, ""), Plain("https://acme.ghe.com:alice", Token), Plain("alice", Token), Plain(Alice + ":entra", Token),
        $$"""{ "copilotTokens": { "{{Alice}}": { "token": "{{Token}}" } } }""",
        $$"""{ "copilotTokens": "{{Token}}" }""", $$"""{ "copilotTokens": ["{{Token}}"] }""", $$"""{ "token": "{{Token}}" }""",
        // Other keys, in the form that would count under the right one.
        $$"""{ "authTokens": { "{{Alice}}": "{{Token}}" } }""", $$"""{ "copilot_tokens": { "{{Alice}}": "{{Token}}" } }""",
    ];

    [Theory]
    [MemberData(nameof(UnusableFiles))]
    public void AFileInAnyOtherForm_IsNotUsed_AndSaysSoWithoutItsContent(string? config)
    {
        _files[Settings] = AllowPlain;
        if (config is not null) _files[Config] = config;
        var reader = Reader();
        Assert.Equal((false, LinuxCopilotSignInReader.FileNotUsableText), (reader.Find().Found, reader.Find().Problem));
        Assert.Equal((null, LinuxCopilotSignInReader.FileNotUsableText), (reader.Read().Token, reader.Read().Problem));
        foreach (var text in new[] { reader.Find().ToString(), reader.Read().ToString(), SignInCatalog.Copilot(reader.Find()).Detail })
            Assert.DoesNotContain("FAKElinux", text);
    }

    [Fact]
    public void CopilotHomeMovesBothFiles()
    {
        _files["/srv/copilot/settings.json"] = AllowPlain;
        _files["/srv/copilot/config.json"] = Plain(Alice, Token);
        _files[Settings] = AllowPlain;
        _files[Config] = Plain(Alice, Other);
        Assert.Equal(Token, Reader(home: "/srv/copilot/").Read().Token);
        Assert.All(_opened, f => Assert.StartsWith("/srv/copilot/", f));
    }

    // ------------------------------------------------------------------ the switch, and what is shown

    [Fact]
    public void OnlyWindowsIsSwitchedOn_AndTheOthersAreRefusedAsBefore_WithoutALook()
    {
        Assert.True(CopilotSignInSystems.IsOn(TargetOs.Windows));
        SignInCatalog.CopilotReader = Reader();
        _keyring.Add("/1", Alice, Token);
        foreach (var (os, home) in new[] { (TargetOs.Linux, "/home/alice"), (TargetOs.MacOS, "/Users/alice") })
        {
            Assert.False(CopilotSignInSystems.IsOn(os));
            var s = SignInCatalog.Copilot(new FakeHost(os, home).Host());
            Assert.Equal(SignInStatus.Pending, s.Status);
            Assert.Equal("GitHub Copilot keeps its sign-in in the system keychain, which agents cannot use on this OS.", s.Detail);
            Assert.Empty(s.Files);
        }
        Assert.Equal(0, _keyring.Finds);
    }

    [Fact]
    public void TheAgentsDialogSaysWhereItIsOrWhatToDo()
    {
        Assert.Contains("the keyring entry \"copilot-cli\" is missing", SignInCatalog.Copilot(Reader().Find()).Detail);
        _keyring.Add("/1", Alice, Token);
        var found = SignInCatalog.Copilot(Reader().Find());
        Assert.Equal(SignInStatus.SignedIn, found.Status);
        Assert.Equal((Alice, SignInAccess.HostStore, true), (found.Files[0].Path, found.Files[0].Access, found.Files[0].Present));
        _keyring.Fault = SecretServiceFault.NoService;
        var none = SignInCatalog.Copilot(Reader().Find());
        Assert.Equal((SignInStatus.NotSignedIn, LinuxCopilotSignInReader.NoServiceText), (none.Status, none.Detail));
        Assert.False(none.Files[0].Present);
    }

    [Fact]
    public void NoTextFormHoldsTheToken()
    {
        _keyring.Add("/1", Alice, Token);
        var reader = Reader();
        var texts = new List<string?> { reader.Read().ToString(), reader.Find().ToString(), reader.ToString() };
        _files[Settings] = AllowPlain;
        _files[Config] = "{ broken " + Token;
        _keyring.Clear();
        reader.Forget();
        texts.AddRange([reader.Find().ToString(), reader.Read().ToString(), new SecretServiceException(SecretServiceFault.ReadFailed).ToString()]);
        Assert.All(texts, t => Assert.DoesNotContain("FAKElinux", t));
    }

    // ------------------------------------------------------------------ the gateway

    private static async Task<(HttpStatusCode Status, string Body)> AskAsync(HttpClient http, RunGateway gateway)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{Vhosts.Copilot}/responses")
        {
            Content = new StringContent("{\"model\":\"fake\"}", Encoding.UTF8, "application/json"),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", AgentPresets.CopilotPlaceholder(gateway.Token.Value)) },
        };
        using var response = await http.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static readonly IReadOnlySet<string> CopilotOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Copilot };

    [Fact]
    public async Task TheGatewayReadsOnceForManyRequests_AndAgainAfterA401()
    {
        SignInCatalog.CopilotReader = Reader();
        _keyring.Add("/1", Alice, FakeSecrets.CopilotToken);
        await using var f = await GatewayFixture.StartAsync(copilotFromReader: true);
        f.Upstream.ReleaseStream();
        await using var gateway = f.StartRun(1, vhosts: CopilotOnly, copilotFromHost: true);
        using var http = ProxyClient.For(gateway);
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await AskAsync(http, gateway)).Status);
        Assert.All(f.Upstream.Requests, r => Assert.Equal("Bearer " + FakeSecrets.CopilotToken, r.Authorization));
        Assert.Equal(1, _keyring.Reads);

        f.Upstream.RefuseAll = true;
        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync(http, gateway)).Status);
        f.Upstream.RefuseAll = false;
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(http, gateway)).Status);
        Assert.Equal(2, _keyring.Reads);
        Assert.DoesNotContain(f.Log.Read(1), e => ((e.Detail ?? "") + e.Target).Contains(FakeSecrets.CopilotToken));
    }

    [Fact]
    public async Task ALockedKeyring_IsTheGatewaysReason_AndNothingIsForwarded()
    {
        SignInCatalog.CopilotReader = Reader();
        _keyring.Add("/1", Alice, Token, locked: true);
        await using var f = await GatewayFixture.StartAsync(copilotFromReader: true);
        await using var gateway = f.StartRun(2, vhosts: CopilotOnly, copilotFromHost: true);
        using var http = ProxyClient.For(gateway);
        var (status, body) = await AskAsync(http, gateway);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains("in your keyring, which is locked. Unlock the keyring", body);
        Assert.Empty(f.Upstream.Requests);
    }

    // ------------------------------------------------------------------ the launcher and the readiness check

    private sealed class CopilotHeld : ICredentialModes
    {
        public CredentialMode? ModeFor(AgentCli cli) => AgentPresets.HostSignInMode(cli);
    }

    private static async Task<LaunchKit> KitAsync()
    {
        var kit = await LaunchKit.StartAsync(credentials: new CopilotHeld());
        ((FakeCliDetector)kit.Clis).Replace(TestClis.StandIn(kit.Root, kit.Host.Home, "copilot") with
        {
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [], new Dictionary<string, string>()),
        });
        await kit.Bus.AddMemberAsync("alpha", "mcopilot", "copilot", Ct);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        return kit;
    }

    [Fact]
    public async Task ALaunch_WithALockedKeyring_StopsBeforeTheSandbox_WithTheReason()
    {
        SignInCatalog.CopilotReader = Reader();
        _keyring.Add("/1", Alice, Token, locked: true);
        await using var kit = await KitAsync();
        await kit.Bus.PersonTellAsync("alpha", "mcopilot", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("mcopilot");
        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal("copilot: " + LinuxCopilotSignInReader.LockedText, Payload.Field(outcome, "reason"));
        Assert.Empty(kit.Backend.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, 1)]
    [InlineData(HttpStatusCode.Unauthorized, 2)] // refused: dropped, so the next read goes to the keyring
    public async Task ALaunch_GivesTheSandboxNoToken_AndGitHubsRefusalDropsIt(HttpStatusCode gitHub, int readsAfterAnother)
    {
        var reader = Reader();
        SignInCatalog.CopilotReader = reader;
        CopilotSignInCheck.Send = (_, _) => Task.FromResult(new HttpResponseMessage(gitHub));
        _keyring.Add("/1", Alice, Token);
        await using var kit = await KitAsync();
        await kit.Bus.PersonTellAsync("alpha", "mcopilot", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("mcopilot");
        Assert.DoesNotContain(Token, outcome.Payload);
        Assert.Equal(gitHub == HttpStatusCode.OK, kit.Backend.Requests.Count > 0);
        Assert.All(kit.Backend.Requests, r => Assert.DoesNotContain(Token, r.Json));
        Assert.Equal(1, _keyring.Reads);
        reader.Read();
        Assert.Equal(readsAfterAnother, _keyring.Reads);
    }

    [Fact]
    public async Task TheReadinessCheck_ReadsThroughTheSameReader_AndGitHubsRefusalDropsTheToken()
    {
        var reader = Reader();
        SignInCatalog.CopilotReader = reader;
        CopilotSignInCheck.Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        _keyring.Add("/1", Alice, Token);
        var cli = TestClis.Found("copilot", "/usr/local/bin/copilot", [], []) with { SignIn = SignInCatalog.Copilot(reader.Find()) };
        var choice = (await AgentReadiness.ChoicesAsync(new FakeCliDetector(cli), Ct)).Single(c => c.Cli == AgentClis.Copilot);
        Assert.Equal(new AgentChoice(AgentClis.Copilot, false, CopilotSignInCheck.Expired), choice);
        reader.Read();
        Assert.Equal(2, _keyring.Reads);
    }

    // ------------------------------------------------------------------ the native calls

    [Fact]
    public void TheNativeReader_HasNoCallThatStoresClearsOrUnlocks()
    {
        var calls = typeof(LinuxSecretServiceItems).GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Where(m => m.Attributes.HasFlag(System.Reflection.MethodAttributes.PinvokeImpl)).Select(m => m.Name).ToList();
        Assert.Contains("secret_service_search_sync", calls);
        // secret_password_lookup is here too: it may ask the person to unlock the keyring.
        Assert.DoesNotContain(calls, c => new[] { "store", "clear", "unlock", "prompt", "create", "delete", "set_", "password" }.Any(c.Contains));
    }
}
