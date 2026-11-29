using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Ops;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Codex's sign-in copy: the person's auth.json goes into the member's home before a run, and after it only the
/// tokens of a copy that is a plain, bounded, well-formed file for the same account go back.
/// </summary>
public sealed class SignInCopyBackTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-signin-").FullName;
    private readonly string _hostFile;
    private readonly string _copy;
    private readonly RunLayout _layout;
    private readonly List<string> _log = [];

    public SignInCopyBackTests()
    {
        var home = Path.Combine(_root, "home");
        _hostFile = Path.Combine(home, ".codex", "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_hostFile)!);
        File.WriteAllText(_hostFile, Auth(Now.AddDays(-1), "host"));
        var layout = RunLayout.Standard(TargetOsExtensions.Host, home, Path.Combine(_root, "app"), Path.Combine(_root, "install"),
            new MemberRef("alpha", "dev1"), AgentCli.Codex, Agents.TestClis.InstallFor(_root, home, AgentCli.Codex), []);
        _layout = layout with
        {
            CliInstall = layout.CliInstall with
            {
                SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile(_hostFile, SignInAccess.CopyIn, true, "Codex")], new Dictionary<string, string>()),
            },
        };
        _copy = SignInCopy.CopyPath(_layout, _layout.CliInstall.SignInCopies[0]);
    }

    public void Dispose()
    {
        PathLinks.SeenAsLink.Value = null;
        TestLinks.DeleteTree(_root);
    }

    private static string B64(JsonObject o) => Convert.ToBase64String(Encoding.UTF8.GetBytes(o.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A token in the vendor's shape (not signed): whose it is, and a mark to tell one token from the next.</summary>
    private static string Token(string subject, string account, string mark) =>
        B64(new JsonObject { ["alg"] = "RS256" }) + "." + B64(new JsonObject
        {
            ["sub"] = subject,
            ["jti"] = mark,
            ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = account, ["chatgpt_user_id"] = "user-" + subject },
        }) + ".signature";

    private static string Auth(DateTimeOffset at, string mark, string subject = "person", string account = "acct-1", string? accountId = null) =>
        new JsonObject
        {
            ["auth_mode"] = "chatgpt",
            ["OPENAI_API_KEY"] = null,
            ["tokens"] = new JsonObject
            {
                ["id_token"] = Token(subject, account, mark + "-id"),
                ["access_token"] = Token(subject, account, mark + "-access"),
                ["refresh_token"] = mark + "-refresh",
                ["account_id"] = accountId ?? account,
            },
            ["last_refresh"] = at.ToString("O"),
        }.ToJsonString();

    /// <summary>One run: the host's file is copied in, <paramref name="during"/> stands in for the CLI and the agent, then the copy-back.</summary>
    private async Task RunAsync(Action during)
    {
        await using (await SignInCopy.PrepareAsync(_layout, TimeProvider.System, _log.Add, Ct))
        {
            Assert.Equal(File.ReadAllText(_hostFile), File.ReadAllText(_copy));
            during();
        }
    }

    private JsonObject Host() => JsonNode.Parse(File.ReadAllText(_hostFile))!.AsObject();

    [Fact]
    public async Task ARefreshedCopyForTheSameAccount_GivesTheHostItsTokens_AndNothingElse()
    {
        var refreshed = JsonNode.Parse(Auth(Now, "refreshed"))!.AsObject();
        refreshed["OPENAI_API_KEY"] = "sk-planted";
        refreshed["planted"] = "by the agent";
        var before = Host();

        await RunAsync(() => File.WriteAllText(_copy, refreshed.ToJsonString()));

        var host = Host();
        Assert.Equal("refreshed-refresh", host["tokens"]!["refresh_token"]!.GetValue<string>());
        Assert.Equal(refreshed["tokens"]!["access_token"]!.GetValue<string>(), host["tokens"]!["access_token"]!.GetValue<string>());
        Assert.Equal(refreshed["tokens"]!["id_token"]!.GetValue<string>(), host["tokens"]!["id_token"]!.GetValue<string>());
        Assert.Equal(refreshed["last_refresh"]!.GetValue<string>(), host["last_refresh"]!.GetValue<string>());
        Assert.Null(host["OPENAI_API_KEY"]);
        Assert.False(host.ContainsKey("planted"));
        Assert.Equal("chatgpt", host["auth_mode"]!.GetValue<string>());
        Assert.Equal(before["tokens"]!["account_id"]!.GetValue<string>(), host["tokens"]!["account_id"]!.GetValue<string>());
        Assert.Contains(_log, l => l.Contains("copied back"));
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(_hostFile)!), f => f.Contains(".yawble-"));
    }

    [Fact]
    public async Task ACopyThatIsNoNewer_IsNotTaken_AndNothingIsSaidAboutIt()
    {
        var before = File.ReadAllText(_hostFile);

        await RunAsync(() => File.WriteAllText(_copy, Auth(Now.AddDays(-30), "stale")));
        await RunAsync(() => { }); // the CLI did not refresh

        Assert.Equal(before, File.ReadAllText(_hostFile));
        Assert.Empty(_log);
    }

    [Fact]
    public async Task ACopyForAnotherAccount_IsNotTaken()
    {
        var before = File.ReadAllText(_hostFile);

        // Another person's real tokens; then the same with the person's account id written beside them; then another workspace of the same person.
        await RunAsync(() => File.WriteAllText(_copy, Auth(Now, "swap", subject: "someone-else", account: "acct-2")));
        await RunAsync(() => File.WriteAllText(_copy, Auth(Now, "swap", subject: "someone-else", account: "acct-2", accountId: "acct-1")));
        await RunAsync(() => File.WriteAllText(_copy, Auth(Now, "swap", subject: "someone-else", account: "acct-1")));
        await RunAsync(() => File.WriteAllText(_copy, Auth(Now, "swap", subject: "person", account: "acct-2")));

        Assert.Equal(before, File.ReadAllText(_hostFile));
        Assert.Equal(4, _log.Count(l => l.Contains("it is for another account")));
    }

    [Fact]
    public async Task ACopyThatIsALink_IsNotRead()
    {
        var before = File.ReadAllText(_hostFile);
        var elsewhere = Path.Combine(_root, "elsewhere.json");
        File.WriteAllText(elsewhere, Auth(Now, "linked"));
        var made = true;

        await RunAsync(() =>
        {
            File.Delete(_copy);
            made = TestLinks.TryFileLink(_copy, elsewhere);
        });
        if (!made) Assert.Skip("this file system refuses a symbolic link");

        Assert.Equal(before, File.ReadAllText(_hostFile));
        Assert.Contains(_log, l => l.Contains("is a link, which is not followed"));
    }

    [Fact]
    public async Task ACopyBelowAFolderThatBecameALink_IsNotRead()
    {
        var before = File.ReadAllText(_hostFile);
        var codexHome = Path.GetDirectoryName(_copy)!;

        await RunAsync(() =>
        {
            File.WriteAllText(_copy, Auth(Now, "linked"));
            PathLinks.SeenAsLink.Value = p => string.Equals(Path.GetFullPath(p), codexHome, StringComparison.OrdinalIgnoreCase);
        });

        Assert.Equal(before, File.ReadAllText(_hostFile));
        Assert.Contains(_log, l => l.Contains("is a link, which is not followed"));
    }

    [Fact]
    public async Task ACopyOverTheSizeLimit_IsNotRead()
    {
        var before = File.ReadAllText(_hostFile);
        var large = JsonNode.Parse(Auth(Now, "large"))!.AsObject();
        large["padding"] = new string('x', (int)SignInCopy.MaxCopyBytes);

        await RunAsync(() => File.WriteAllText(_copy, large.ToJsonString()));

        Assert.Equal(before, File.ReadAllText(_hostFile));
        Assert.Contains(_log, l => l.Contains("is larger than"));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"last_refresh":"2999-01-01T00:00:00Z"}""")]
    [InlineData("""{"tokens":"none","last_refresh":"2999-01-01T00:00:00Z"}""")]
    [InlineData("""{"tokens":{"id_token":"a","access_token":7,"refresh_token":"c"},"last_refresh":"2999-01-01T00:00:00Z"}""")]
    [InlineData("""{"tokens":{"id_token":"a","access_token":"","refresh_token":"c"},"last_refresh":"2999-01-01T00:00:00Z"}""")]
    [InlineData("""{"tokens":{"id_token":"a","access_token":"b","refresh_token":"c"},"last_refresh":"soon"}""")]
    [InlineData("""{"tokens":{"id_token":"a","access_token":"b","refresh_token":"c"}}""")]
    public async Task ACopyThatIsNotASignInFile_IsNotTaken(string malformed)
    {
        var before = File.ReadAllText(_hostFile);

        await RunAsync(() => File.WriteAllText(_copy, malformed));

        Assert.Equal(before, File.ReadAllText(_hostFile));
        Assert.Contains(_log, l => l.Contains("is not a Codex sign-in"));
    }

    [Fact]
    public async Task ACopyDatedAheadOfTheClock_IsNotTaken()
    {
        var before = File.ReadAllText(_hostFile);

        await RunAsync(() => File.WriteAllText(_copy, Auth(Now.AddDays(400), "future")));

        Assert.Equal(before, File.ReadAllText(_hostFile));
        Assert.Contains(_log, l => l.Contains("its last_refresh is in the future"));
    }

    [Fact]
    public async Task WhenTheHostsOwnAccountCannotBeRead_NoCopyIsTaken()
    {
        // The host's tokens are opaque text: nothing says whose they are, so nothing can be compared.
        var opaque = """{"tokens":{"id_token":"opaque","access_token":"opaque","refresh_token":"host"},"last_refresh":"2020-01-01T00:00:00Z"}""";
        File.WriteAllText(_hostFile, opaque);

        await RunAsync(() => File.WriteAllText(_copy, Auth(Now, "refreshed")));
        await RunAsync(() => File.WriteAllText(_copy, """{"tokens":{"id_token":"opaque","access_token":"opaque","refresh_token":"new"},"last_refresh":"2026-01-01T00:00:00Z"}"""));

        Assert.Equal(opaque, File.ReadAllText(_hostFile));
        Assert.Equal(2, _log.Count(l => l.Contains("was not copied back")));
        Assert.Contains(_log, l => l.Contains("the account of the sign-in on this computer cannot be read"));
    }

    [Fact]
    public async Task ASignInThePersonRemovedDuringTheRun_IsNotPutBack()
    {
        await RunAsync(() =>
        {
            File.WriteAllText(_copy, Auth(Now, "refreshed"));
            File.Delete(_hostFile); // the person signed out
        });

        Assert.False(File.Exists(_hostFile));
    }

    [Fact]
    public async Task TheCopyIn_GoesThroughNoLinkInTheMembersHome()
    {
        Directory.CreateDirectory(_layout.Workspace);
        var person = Directory.CreateDirectory(Path.Combine(_root, "person")).FullName;
        var behind = TestLinks.FolderLinkOrStandIn(Path.GetDirectoryName(_copy)!, person);

        await Assert.ThrowsAsync<HostWriteRefusedException>(() => SignInCopy.PrepareAsync(_layout, TimeProvider.System, _log.Add, Ct));

        Assert.Empty(Directory.GetFileSystemEntries(behind));
        // The refused start released its lease: the next run of the CLI does not wait for it.
        PathLinks.SeenAsLink.Value = _ => false;
        if (new DirectoryInfo(Path.GetDirectoryName(_copy)!).LinkTarget is null)
            await (await SignInCopy.PrepareAsync(_layout, TimeProvider.System, _log.Add, Ct)).DisposeAsync();
    }

    [Fact]
    public async Task TheCopyIn_ReplacesALinkAtTheCopysName_AndThePersonsOtherFileStays()
    {
        var theirs = Path.Combine(_root, "other.txt");
        File.WriteAllText(theirs, "the person's own");
        Directory.CreateDirectory(Path.GetDirectoryName(_copy)!);
        if (!TestLinks.TryFileLink(_copy, theirs)) Assert.Skip("this file system refuses a symbolic link");

        await RunAsync(() => { });

        Assert.Equal("the person's own", File.ReadAllText(theirs));
        Assert.False(PathLinks.IsLink(_copy));
    }
}
