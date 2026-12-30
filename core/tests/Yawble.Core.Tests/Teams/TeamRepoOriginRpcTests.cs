using System.Diagnostics;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The contract the shell builds against for a repository's address: teams.repos' <c>origin</c> and <c>suggestedOrigin</c>, and
/// teams.setRepoOrigin { teamId, name?, url } -> { repo, reached, reason }, through the window's dispatcher. Git only makes
/// repositories and writes a remote here; the question to the address is the reach seam, so nothing uses the network.
/// </summary>
public sealed class TeamRepoOriginRpcTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Pw = "pw-not-real-91";

    private readonly TempDb _db = new();
    private readonly string _work = Path.Combine(Path.GetTempPath(), "yorig" + Guid.NewGuid().ToString("N")[..6]);
    private BusEngine _bus = null!;
    private RpcDispatcher _rpc = null!;
    private string _cfg = null!;

    public async ValueTask InitializeAsync()
    {
        var appRoot = Path.Combine(_db.Dir, "app");
        Directory.CreateDirectory(appRoot);
        var terminals = new TerminalHub(new AppEvents());
        BusEngine? busRef = null;
        var runner = new FakePtyRunner(terminals, id => busRef!.MemberAsync(id).GetAwaiter().GetResult()?.Cli ?? "claude", ticks: 1, tick: TimeSpan.FromMilliseconds(10));
        _bus = await BusHost.StartAsync(_db.ConnectionString, _ => null, null, launcher: null, runner, () => 4, appDataRoot: appRoot);
        busRef = _bus;
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var ui = new UiRpc(_bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(Path.Combine(appRoot, "data"), _db.Dir, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384);
        _rpc = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        _cfg = Path.Combine(_db.Dir, "empty.gitconfig");
        File.WriteAllText(_cfg, "");
        Directory.CreateDirectory(_work);
    }

    public async ValueTask DisposeAsync()
    {
        NewTeamRepos.ReachSeam.Value = null;
        await _bus.DisposeAsync();
        foreach (var dir in new[] { _work, _work + "lib" }.Where(Directory.Exists))
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
        _db.Dispose();
    }

    private async Task<JsonObject> Call(string method, JsonObject p) => (await _rpc.DispatchAsync(method, p, Ct))!.AsObject();

    private async Task<RpcException> Refused(JsonObject p) => await Assert.ThrowsAsync<RpcException>(() => _rpc.DispatchAsync("teams.setRepoOrigin", p, Ct));

    /// <summary>A team whose main repository has no address, and an extra "lib" that has none either.</summary>
    private async Task<long> TeamWithTwoRepos()
    {
        Git(_work, "init", "-q", "-b", "main");
        Git(_work, "commit", "-q", "--allow-empty", "-m", "first");
        var teamId = await _bus.CreateTeamAsync("web", "Manager", "claude", _work, Ct);
        await _bus.Repos!.EnsureTeamRepoAsync(teamId, "web", Ct);
        var extra = _work + "lib";
        Directory.CreateDirectory(extra);
        Git(extra, "init", "-q", "-b", "main");
        Git(extra, "commit", "-q", "--allow-empty", "-m", "first");
        await Call("teams.addRepo", new JsonObject { ["teamId"] = teamId, ["path"] = extra, ["name"] = "lib" });
        return teamId;
    }

    private void Answer(bool ok, string? reason = null, List<string>? asked = null) =>
        NewTeamRepos.ReachSeam.Value = (url, _) => { asked?.Add(url); return Task.FromResult(new NewTeamRepoCheck(ok, reason)); };

    private void SetSource(string name, string? source)
    {
        using var c = Db.Open(_db.ConnectionString);
        c.Exec("UPDATE team_extra_repos SET source = $s WHERE name = $n;", ("$s", source), ("$n", name));
    }

    [Fact]
    public async Task TeamsRepos_NoOrigin_SaysNullOrigins_AndOnlyAnExtraWithAUsableSourceSuggestsOne()
    {
        var teamId = await TeamWithTwoRepos();
        var listed = await Call("teams.repos", new JsonObject { ["teamId"] = teamId });
        Assert.True(listed["main"]!.AsObject().ContainsKey("suggestedOrigin"));
        Assert.Null(listed["main"]!["origin"]);
        Assert.Null(listed["main"]!["suggestedOrigin"]);
        var lib = listed["extras"]![0]!.AsObject();
        Assert.True(lib.ContainsKey("origin") && lib.ContainsKey("suggestedOrigin"));
        Assert.Null(lib["origin"]);
        Assert.Null(lib["suggestedOrigin"]); // added from a folder: no source

        SetSource("lib", "https://bob:" + Pw + "@git.example.test/o/lib.git");
        lib = (await Call("teams.repos", new JsonObject { ["teamId"] = teamId }))["extras"]![0]!.AsObject();
        Assert.Equal("https://git.example.test/o/lib.git", lib["suggestedOrigin"]!.GetValue<string>());

        SetSource("lib", "file:///somewhere/lib");
        Assert.Null((await Call("teams.repos", new JsonObject { ["teamId"] = teamId }))["extras"]![0]!["suggestedOrigin"]);
        SetSource("lib", "C:\\folders\\lib");
        Assert.Null((await Call("teams.repos", new JsonObject { ["teamId"] = teamId }))["extras"]![0]!["suggestedOrigin"]);
    }

    [Fact]
    public async Task TeamsRepos_AnExtraWithAnOrigin_SaysItRedacted_AndSuggestsNothing()
    {
        var teamId = await TeamWithTwoRepos();
        Git(_work + "lib", "remote", "add", "origin", "https://bob:" + Pw + "@git.example.test/o/lib.git");
        SetSource("lib", "https://git.example.test/o/other.git");
        var lib = (await Call("teams.repos", new JsonObject { ["teamId"] = teamId }))["extras"]![0]!.AsObject();
        Assert.Contains("git.example.test/o/lib.git", lib["origin"]!.GetValue<string>());
        Assert.DoesNotContain(Pw, lib.ToJsonString());
        Assert.Null(lib["suggestedOrigin"]);
    }

    [Fact]
    public async Task SetRepoOrigin_Main_SetsTheAddress_AsksItOnce_AndAnswersTheEntry()
    {
        var teamId = await TeamWithTwoRepos();
        var asked = new List<string>();
        Answer(true, null, asked);

        var set = await Call("teams.setRepoOrigin", new JsonObject { ["teamId"] = teamId, ["url"] = " https://git.example.test/o/main.git " });

        Assert.True(set["reached"]!.GetValue<bool>());
        Assert.Null(set["reason"]);
        Assert.Equal(["https://git.example.test/o/main.git"], asked);
        var listed = await Call("teams.repos", new JsonObject { ["teamId"] = teamId });
        Assert.Equal(listed["main"]!.ToJsonString(), set["repo"]!.ToJsonString());
        Assert.Equal("https://git.example.test/o/main.git", set["repo"]!["origin"]!.GetValue<string>());
        Assert.Equal("https://git.example.test/o/main.git", Git(_work, "config", "--get", "remote.origin.url"));
        Assert.Null(listed["extras"]![0]!["origin"]); // the other repository is untouched
    }

    [Theory]
    [InlineData(null)]
    [InlineData("main")]
    [InlineData("MAIN")]
    public async Task SetRepoOrigin_NameAbsentNullOrMain_IsTheMainRepository(string? name)
    {
        var teamId = await TeamWithTwoRepos();
        Answer(true);
        var p = new JsonObject { ["teamId"] = teamId, ["url"] = "git@git.example.test:o/main.git" };
        if (name is not null) p["name"] = name;
        await Call("teams.setRepoOrigin", p);
        Assert.Equal("git@git.example.test:o/main.git", Git(_work, "config", "--get", "remote.origin.url"));
    }

    [Fact]
    public async Task SetRepoOrigin_AnExtra_ByName_SetsOnlyThatOne_AndItsSuggestionGoes()
    {
        var teamId = await TeamWithTwoRepos();
        SetSource("lib", "https://git.example.test/o/lib.git");
        Answer(true);

        var set = await Call("teams.setRepoOrigin", new JsonObject { ["teamId"] = teamId, ["name"] = "LIB", ["url"] = "ssh://git@git.example.test/o/lib.git" });

        Assert.Equal("lib", set["repo"]!["name"]!.GetValue<string>());
        Assert.Equal("ssh://***@git.example.test/o/lib.git", set["repo"]!["origin"]!.GetValue<string>()); // shown as the main one is: the login hidden
        Assert.Null(set["repo"]!["suggestedOrigin"]);
        Assert.Equal("ssh://git@git.example.test/o/lib.git", Git(_work + "lib", "config", "--get", "remote.origin.url"));
        Assert.Null((await Call("teams.repos", new JsonObject { ["teamId"] = teamId }))["main"]!["origin"]);
    }

    [Fact]
    public async Task SetRepoOrigin_NotReached_StillSetsTheAddress_AndSaysWhyPlainly()
    {
        var teamId = await TeamWithTwoRepos();
        Answer(false, "git could not reach https://git.example.test/o/main.git: no answer (check the address)");

        var set = await Call("teams.setRepoOrigin", new JsonObject { ["teamId"] = teamId, ["url"] = "https://git.example.test/o/main.git" });

        Assert.False(set["reached"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(set["reason"]!.GetValue<string>()));
        Assert.Equal("https://git.example.test/o/main.git", set["repo"]!["origin"]!.GetValue<string>());
        Assert.Equal("https://git.example.test/o/main.git", Git(_work, "config", "--get", "remote.origin.url"));
    }

    [Fact]
    public async Task SetRepoOrigin_TheQuestionThrows_StillSetsTheAddress_WithAReason()
    {
        var teamId = await TeamWithTwoRepos();
        NewTeamRepos.ReachSeam.Value = (_, _) => throw new InvalidOperationException("boom " + Pw);

        var set = await Call("teams.setRepoOrigin", new JsonObject { ["teamId"] = teamId, ["url"] = "https://git.example.test/o/main.git" });

        Assert.False(set["reached"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(set["reason"]!.GetValue<string>()));
        Assert.DoesNotContain(Pw, set.ToJsonString());
        Assert.Equal("https://git.example.test/o/main.git", Git(_work, "config", "--get", "remote.origin.url"));
    }

    [Fact]
    public async Task SetRepoOrigin_ARepositoryWithAnOrigin_IsRefusedHasOrigin_AndKeepsIt()
    {
        var teamId = await TeamWithTwoRepos();
        Git(_work, "remote", "add", "origin", "https://git.example.test/o/first.git");
        var asked = new List<string>();
        Answer(true, null, asked);

        var refused = await Refused(new JsonObject { ["teamId"] = teamId, ["url"] = "https://git.example.test/o/second.git" });

        Assert.Equal("has_origin", refused.Code);
        Assert.DoesNotContain("second.git", refused.Message);
        Assert.Equal("https://git.example.test/o/first.git", Git(_work, "config", "--get", "remote.origin.url"));
        Assert.Empty(asked);

        // The same for an extra, and for the same address typed again.
        Git(_work + "lib", "remote", "add", "origin", "https://git.example.test/o/lib.git");
        Assert.Equal("has_origin", (await Refused(new JsonObject { ["teamId"] = teamId, ["name"] = "lib", ["url"] = "https://git.example.test/o/lib.git" })).Code);
    }

    [Theory]
    [InlineData("https://bob:{pw}@git.example.test/o/r.git")]
    [InlineData("https://{pw}@git.example.test/o/r.git")]
    [InlineData("http://x-access-token:{pw}@git.example.test/o/r.git")]
    [InlineData("https://git.example.test/o/r.git?access_token={pw}")]
    [InlineData("https://git.example.test/o/r.git#{pw}")]
    [InlineData("ssh://git:{pw}@git.example.test/o/r.git")]
    [InlineData("ssh://bob:{pw}@git.example.test/o/r.git")]
    [InlineData("https:\\\\bob:{pw}@git.example.test/o/r.git")]
    [InlineData("https:/\\bob:{pw}@git.example.test/o/r.git")]
    [InlineData("https:bob:{pw}@git.example.test/o/r.git")]
    [InlineData("HTTPS://bob:{pw}@git.example.test/o/r.git")]
    [InlineData("https://bob%3A{pw}@git.example.test/o/r.git")]
    [InlineData("ssh://git%3A{pw}@git.example.test/o/r.git")]
    [InlineData("ssh://git.example.test/o/r.git?pw={pw}")]
    [InlineData("git@git.example.test:o/r.git?x={pw}")]
    [InlineData("git@git.example.test:o/r.git#{pw}")]
    [InlineData("file://bob:{pw}@git.example.test/o/r.git")]
    [InlineData("ssh:///git:{pw}@git.example.test/o/r.git")]
    [InlineData("https:///bob:{pw}@git.example.test/o/r.git")]
    public async Task SetRepoOrigin_AnAddressWithACredential_IsRefusedInvalid_NotCut_AndNothingHoldsIt(string template)
    {
        var teamId = await TeamWithTwoRepos();
        var asked = new List<string>();
        Answer(true, null, asked);
        var p = new JsonObject { ["teamId"] = teamId, ["url"] = template.Replace("{pw}", Pw) };

        var refused = await Refused(p);

        Assert.Equal("invalid", refused.Code);
        Assert.DoesNotContain(Pw, refused.Message);
        Assert.DoesNotContain(Pw, AuditLog.Target(p) ?? "");
        Assert.Empty(asked);
        Assert.Null((await Call("teams.repos", new JsonObject { ["teamId"] = teamId }))["main"]!["origin"]);
        Assert.DoesNotContain(Pw, File.ReadAllText(Path.Combine(_work, ".git", "config")));
    }

    [Theory]
    [InlineData("git@git.example.test:o/r.git")]
    [InlineData("ssh://git@git.example.test/o/r.git")]
    [InlineData("ssh://deploy@git.example.test:2222/o/r.git")]
    [InlineData("https://git.example.test/o/r.git")]
    [InlineData("http://git.example.test:8080/o/r")]
    public async Task SetRepoOrigin_AnAddressWithoutACredential_IsKeptAsTyped_AnSshLoginNameIsAllowed(string url)
    {
        var teamId = await TeamWithTwoRepos();
        Answer(true);
        var set = await Call("teams.setRepoOrigin", new JsonObject { ["teamId"] = teamId, ["url"] = url });
        Assert.Equal(url, Git(_work, "config", "--get", "remote.origin.url"));
        Assert.True(set["reached"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not an address")]
    [InlineData("--upload-pack=x")]
    [InlineData("-oProxyCommand=x")]
    [InlineData("C:\\folders\\repo")]
    [InlineData("../repo")]
    [InlineData("https://git.example.test/o/a b.git")]
    public async Task SetRepoOrigin_NotAnAddress_IsRefusedInvalid(string url)
    {
        var teamId = await TeamWithTwoRepos();
        Answer(true);
        Assert.Equal("invalid", (await Refused(new JsonObject { ["teamId"] = teamId, ["url"] = url })).Code);
        Assert.Null((await Call("teams.repos", new JsonObject { ["teamId"] = teamId }))["main"]!["origin"]);
    }

    [Fact]
    public async Task SetRepoOrigin_NoUrl_OrAnUnknownRepository_IsRefusedInvalid()
    {
        var teamId = await TeamWithTwoRepos();
        Answer(true);
        Assert.Equal("invalid", (await Refused(new JsonObject { ["teamId"] = teamId })).Code);
        var unknown = await Refused(new JsonObject { ["teamId"] = teamId, ["name"] = "nope", ["url"] = "https://git.example.test/o/r.git" });
        Assert.Equal("invalid", unknown.Code);
        Assert.DoesNotContain("git.example.test", unknown.Message);
    }

    [Fact]
    public async Task SetRepoOrigin_GitFailing_IsRefusedGitFailed_WithoutTheAddress()
    {
        var teamId = await TeamWithTwoRepos();
        Answer(true);
        // A remote that is already called origin without a url makes "remote add origin" fail while origin's url reads as none.
        Git(_work, "config", "remote.origin.pushurl", "x");

        var refused = await Refused(new JsonObject { ["teamId"] = teamId, ["url"] = "https://git.example.test/o/main.git" });

        Assert.Equal("git_failed", refused.Code);
        Assert.DoesNotContain("git.example.test", refused.Message);
    }

    [Fact]
    public async Task SetRepoOrigin_IsAChange_RegisteredLikeItsSiblings()
    {
        Assert.False(AuditLog.IsReadOnly("teams.setRepoOrigin"));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["teams.setRepoOrigin"]);
        Assert.Equal(RemoteAccess.Kinds["teams.setRepoPullRequests"], RemoteAccess.Kinds["teams.setRepoOrigin"]);
        await Task.CompletedTask;
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = dir };
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var a in new[] { "-c", "user.name=T", "-c", "user.email=t@example.test", "-c", "commit.gpgsign=false" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        var e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {e}");
        return o.Trim();
    }
}
