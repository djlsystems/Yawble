using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The New team dialog's Repositories list: teams.create with a list (the first the main one, the rest added), each
/// repository checked first (teams.checkRepos) so a refusal makes nothing, "No repository", and teams.githubRepos's
/// suggestions from the person's gh. Local bare repositories stand in for a git host; a fake gh, no network.
/// </summary>
public sealed class NewTeamReposTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Bus { get; private set; } = null!;
        public TeamRepos Repos { get; private set; } = null!;
        public UiRpc Ui { get; private set; } = null!;
        private RpcDispatcher _rpc = null!;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Repos = new TeamRepos(rig.Db.Dir, rig.Db.ConnectionString);
            rig.Bus = new BusEngine(rig.Db.OpenStore(), new UnavailableRunner(), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Repos = rig.Repos });
            await rig.Bus.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            rig.Ui = new UiRpc(rig.Bus, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Bus), terminals, 16_384);
            rig._rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: rig.Ui);
            return rig;
        }

        public async Task<JsonNode?> Call(string method, object? args = null) =>
            await WireId.WithTeamNumberAsync(Bus, method, _rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct));

        public async Task<RpcException> Refused(string method, object? args = null) =>
            await Assert.ThrowsAsync<RpcException>(() => Call(method, args));

        public async Task<IReadOnlyList<TeamSummary>> Teams() => await Bus.TeamsAsync(Ct);

        /// <summary>A local bare repository with one commit on main, as a git host's repository (its file:// address).</summary>
        public string Origin(string name)
        {
            var work = Path.Combine(Db.Dir, "work-" + name);
            var bare = Path.Combine(Db.Dir, "host", name + ".git");
            Directory.CreateDirectory(work);
            AgentGit.Host(Db.Dir, "init", "-q", "--bare", "-b", "main", bare);
            AgentGit.Host(work, "init", "-q", "-b", "main");
            File.WriteAllText(Path.Combine(work, "README.md"), "# " + name + "\n");
            AgentGit.Host(work, "add", "README.md");
            AgentGit.Host(work, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
            AgentGit.Host(work, "push", "-q", bare, "main");
            return new Uri(bare).AbsoluteUri;
        }

        /// <summary>A git repository folder on this computer.</summary>
        public string Folder(string name)
        {
            var dir = Path.Combine(Db.Dir, "src", name);
            Directory.CreateDirectory(dir);
            AgentGit.Host(dir, "init", "-q", "-b", "main");
            return dir;
        }

        public string EmptyFolder(string name) => Directory.CreateDirectory(Path.Combine(Db.Dir, "src", name)).FullName;

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task AListOfFolders_TheFirstIsMain_TheOthersAreAdded_AnEmptyFolderBecomingARepository()
    {
        await using var rig = await Rig.StartAsync();
        var web = rig.Folder("web");
        var tools = rig.Folder("tools");
        var notes = rig.EmptyFolder("notes");

        var r = (await rig.Call("teams.create", new { name = "alpha", members = Array.Empty<object>(), repos = new object[] { new { path = web }, new { path = tools }, new { path = notes } } }))!;

        var teamId = r["teamId"]!.GetValue<long>();
        Assert.Equal(web, r["main"]!.GetValue<string>());
        Assert.Equal(["tools", "notes"], r["added"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Equal(web, (await rig.Teams()).Single().RepoPath);
        var extras = rig.Repos.ExtrasOf(teamId);
        Assert.Equal([("tools", tools, true), ("notes", notes, true)], extras.Select(e => (e.Name, e.Path, e.Writable)));
        Assert.True(Directory.Exists(Path.Combine(notes, ".git"))); // the empty folder is a repository now, on main
        Assert.Equal("main", extras[1].BaseBranch);
    }

    [Fact]
    public async Task AnAddressIsClonedAsTheMain_AndAnotherAddressIsAddedAsAClone()
    {
        SandboxGit.RequireLocalTransport();
        await using var rig = await Rig.StartAsync();
        var web = rig.Origin("web");
        var api = rig.Origin("api");

        var r = (await rig.Call("teams.create", new { name = "alpha", members = Array.Empty<object>(), repos = new object[] { new { url = web }, new { url = api } } }))!;

        var main = rig.Repos.ClonePathFor("alpha");
        Assert.True(File.Exists(Path.Combine(main, "README.md")));
        Assert.Equal(main, (await rig.Teams()).Single().RepoPath);
        var extra = Assert.Single(rig.Repos.ExtrasOf(r["teamId"]!.GetValue<long>()));
        Assert.Equal(("api", rig.Repos.ExtraClonePathFor("alpha", "api"), api), (extra.Name, extra.Path, extra.Source));
        Assert.True(File.Exists(Path.Combine(extra.Path, "README.md")));

        // The addresses teams use are suggested again.
        rig.Ui.HostCli = (cli, _, _, _) => Task.FromResult(new GitResult(-1, "", Yawble.Core.Integrations.CliLookup.NotFoundSentence(cli)));
        var recent = (await rig.Call("teams.githubRepos"))!["recent"]!.AsArray().Select(a => a!.GetValue<string>().TrimEnd('/')).ToList();
        Assert.Contains(web.TrimEnd('/'), recent);
        Assert.Contains(api.TrimEnd('/'), recent);
    }

    [Fact]
    public async Task TheOlderRepoUrl_IsAOneItemList()
    {
        SandboxGit.RequireLocalTransport();
        await using var rig = await Rig.StartAsync();
        var web = rig.Origin("web");
        await rig.Call("teams.create", new { name = "alpha", members = Array.Empty<object>(), repoUrl = web });
        Assert.True(File.Exists(Path.Combine(rig.Repos.ClonePathFor("alpha"), "README.md")));
    }

    [Fact]
    public async Task AMistypedAddressOrAMissingFolder_IsRefusedWithTheReason_AndNothingIsMade()
    {
        await using var rig = await Rig.StartAsync();
        var typo = new Uri(Path.Combine(rig.Db.Dir, "host", "wbe.git")).AbsoluteUri;
        var missing = Path.Combine(rig.Db.Dir, "src", "nowhere");
        var notes = rig.EmptyFolder("notes");

        var e = await rig.Refused("teams.create", new { name = "alpha", members = Array.Empty<object>(), repos = new object[] { new { url = typo }, new { path = notes }, new { path = missing } } });

        Assert.Equal("repo_refused", e.Code);
        Assert.Contains("git could not reach", e.Message);
        Assert.Contains("there is no folder " + missing, e.Message);
        Assert.Empty(await rig.Teams());
        Assert.False(Directory.Exists(rig.Repos.ClonePathFor("alpha")));
        Assert.False(Directory.Exists(rig.Repos.TeamRoot("alpha")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(notes));             // the good empty folder was not made a repository either

        // Not an address at all, and a folder that is neither a repository nor empty: refused the same way.
        var full = rig.EmptyFolder("full");
        File.WriteAllText(Path.Combine(full, "notes.txt"), "x");
        var again = await rig.Refused("teams.create", new { name = "alpha", members = Array.Empty<object>(), repos = new object[] { new { url = "github.com/owner/repo" }, new { path = full } } });
        Assert.Contains("repository's address", again.Message);
        Assert.Contains("is not a git repository", again.Message);
        Assert.Empty(await rig.Teams());
    }

    [Fact]
    public async Task ABlankList_IsRefused_AndNoRepositoryIsAnExplicitChoice()
    {
        await using var rig = await Rig.StartAsync();
        var e = await rig.Refused("teams.create", new { name = "alpha", members = Array.Empty<object>() });
        Assert.Equal(("no_repo", "Add a repository or choose No repository."), (e.Code, e.Message));
        var blank = await rig.Refused("teams.create", new { name = "alpha", members = Array.Empty<object>(), repos = new object[] { new { url = "  " } } });
        Assert.Equal("no_repo", blank.Code);
        Assert.Empty(await rig.Teams());

        var both = await rig.Refused("teams.create", new { name = "alpha", noRepo = true, members = Array.Empty<object>(), repos = new object[] { new { path = rig.Folder("x") } } });
        Assert.Equal("bad_params", both.Code);

        var r = (await rig.Call("teams.create", new { name = "alpha", noRepo = true, members = Array.Empty<object>() }))!;
        Assert.Null(r["main"]);
        Assert.Empty(r["added"]!.AsArray());
        Assert.Null(Assert.Single(await rig.Teams()).RepoPath); // the app makes its own at the first run
    }

    [Fact]
    public async Task CheckRepos_AnswersEachItem_AndMakesNothing()
    {
        await using var rig = await Rig.StartAsync();
        var tools = rig.Folder("tools");
        var typo = new Uri(Path.Combine(rig.Db.Dir, "host", "wbe.git")).AbsoluteUri;

        var results = (await rig.Call("teams.checkRepos", new { name = "alpha", repos = new object[] { new { path = tools }, new { url = typo }, new { path = tools + Path.DirectorySeparatorChar }, new { url = "owner/repo" } } }))!["results"]!.AsArray();

        Assert.Equal([true, false, false, false], results.Select(x => x!["ok"]!.GetValue<bool>()));
        Assert.Null(results[0]!["reason"]);
        Assert.Contains("git could not reach", results[1]!["reason"]!.GetValue<string>());
        Assert.Contains("in the list twice", results[2]!["reason"]!.GetValue<string>());
        Assert.Contains("repository's address", results[3]!["reason"]!.GetValue<string>());
        Assert.False(Directory.Exists(rig.Repos.ClonePathFor("alpha")));
        Assert.Empty(await rig.Teams());
    }

    [Fact]
    public async Task GitHubRepos_ListsThePersonsRepositoriesFromGh_AndTheAddressesTeamsUse()
    {
        await using var rig = await Rig.StartAsync();
        var asked = new List<string>();
        rig.Ui.HostCli = (cli, _, args, _) =>
        {
            asked.Add(cli + " " + string.Join(' ', args));
            return Task.FromResult(new GitResult(0, """[{"nameWithOwner":"pat/web","url":"https://github.com/pat/web"},{"nameWithOwner":"pat/api","url":"https://github.com/pat/api"}]""", ""));
        };
        // A team on a folder whose origin is on a git host (a credential in the address is never shown).
        var web = rig.Folder("web");
        AgentGit.Host(web, "remote", "add", "origin", "https://pat:secret@git.example.com/pat/web.git");
        await rig.Call("teams.create", new { name = "alpha", members = Array.Empty<object>(), repos = new object[] { new { path = web } } });
        await rig.Call("teams.create", new { name = "beta", noRepo = true, members = Array.Empty<object>() });

        var r = (await rig.Call("teams.githubRepos"))!;

        Assert.Equal("gh repo list --json nameWithOwner,url --limit 200", Assert.Single(asked));
        Assert.Equal(["pat/web", "pat/api"], r["github"]!.AsArray().Select(g => g!["nameWithOwner"]!.GetValue<string>()));
        Assert.Equal("https://github.com/pat/web", r["github"]![0]!["url"]!.GetValue<string>());
        Assert.Equal(["https://***@git.example.com/pat/web.git"], r["recent"]!.AsArray().Select(a => a!.GetValue<string>()));
    }

    [Fact]
    public async Task GitHubRepos_IsEmpty_WhenGhIsMissingOrSignedOut()
    {
        await using var rig = await Rig.StartAsync();
        rig.Ui.HostCli = (cli, _, _, _) => Task.FromResult(new GitResult(-1, "", Yawble.Core.Integrations.CliLookup.NotFoundSentence(cli)));
        var missing = (await rig.Call("teams.githubRepos"))!;
        Assert.Empty(missing["github"]!.AsArray());
        Assert.Empty(missing["recent"]!.AsArray());

        rig.Ui.HostCli = (_, _, _, _) => Task.FromResult(new GitResult(4, "", "To get started with GitHub CLI, please run:  gh auth login"));
        Assert.Empty((await rig.Call("teams.githubRepos"))!["github"]!.AsArray());
    }

    /// <summary>Every caller that starts gh, glab or az itself, as the app wires it, starts the file kept for that CLI.</summary>
    [Fact]
    public async Task ThePersonsChosenFiles_AreStartedByTheSuggestions_TheAppsPullRequests_AndTheConcierge()
    {
        await using var rig = await Rig.StartAsync();
        var web = rig.Folder("web");
        AgentGit.Host(web, "remote", "add", "origin", "https://github.com/pat/web.git");
        var made = (await rig.Call("teams.create", new { name = "alpha", members = Array.Empty<object>(), repos = new object[] { new { path = web } } }))!;
        var teamId = made["teamId"]!.GetValue<long>();
        Task<JsonNode?> Route(string method, JsonObject? p, CancellationToken ct) => rig.Call(method, p);
        var concierge = ConciergeActions.ForApp(rig.Bus, rig.Repos, Route, Route);

        // Chosen after all of them were made. Each script answers with the file beside it.
        foreach (var (cli, answer) in new[]
        {
            ("gh", """[{"nameWithOwner":"pat/odd","url":"https://github.com/pat/odd","number":3,"title":"Hub","headRefName":"h"}]"""),
            ("glab", """[{"iid":4,"title":"Lab","source_branch":"h","state":"opened"}]"""),
            ("az", """[{"pullRequestId":5,"title":"Azure","sourceRefName":"refs/heads/h"}]"""),
        })
        {
            var folder = rig.EmptyFolder("odd place " + cli);
            File.WriteAllText(Path.Combine(folder, "answer.json"), answer);
            var script = Integrations.CliFilesTests.Script(folder, cli, "", "type \"%~dp0answer.json\"", "cat \"$(dirname \"$0\")/answer.json\"");
            Integrations.CliFilesTests.Store(rig.Db.ConnectionString, cli, script);
        }

        Assert.Equal("pat/odd", (await rig.Call("teams.githubRepos"))!["github"]!.AsArray().Single()!["nameWithOwner"]!.GetValue<string>());
        foreach (var (kind, origin, expected) in new[]
        {
            (RepoProviderKind.GitHub, "https://github.com/pat/web.git", "#3 Hub"),
            (RepoProviderKind.GitLab, "https://gitlab.com/pat/web.git", "#4 Lab"),
            (RepoProviderKind.AzureDevOps, "https://dev.azure.com/pat/P/_git/web", "#5 Azure"),
        })
        {
            AgentGit.Host(web, "remote", "set-url", "origin", origin);
            Assert.Equal(expected, (await rig.Repos.PullRequestsFor(kind)!.OpenListAsync(web, Ct))?["h"]);
            Assert.Equal(expected, (await concierge.OpenPullRequestsAsync(new GitRepoTarget("alpha", "main", web, "main", []), Ct))?["h"]);
            var view = await rig.Repos.HostViewAsync(teamId, "main", Ct);
            Assert.Equal((kind, true, (string?)null), (view.Provider, view.PrSupported, view.PrUnavailable));
        }
    }

    [Fact]
    public async Task TheConciergesTeamCreate_SendsTheList_AndSaysWhatItMade()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        var sent = new List<JsonObject>();
        var tools = new ConciergeTools(bus, new ConciergeStore(db.ConnectionString), (_, p, _) =>
        {
            sent.Add(p ?? []);
            return Task.FromResult<JsonNode?>(p?["noRepo"] is not null
                ? new JsonObject { ["teamId"] = 2L, ["main"] = null, ["added"] = new JsonArray() }
                : new JsonObject { ["teamId"] = 1L, ["main"] = "https://git.example.com/o/web.git", ["added"] = new JsonArray("tools") });
        }, () => null, "c1", actions: null, remote: false);
        async Task<string> Create(JsonObject args)
        {
            var reply = await tools.HandleAsync(System.Text.Encoding.UTF8.GetBytes(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "team_create", ["arguments"] = args },
            }.ToJsonString()), Ct);
            return JsonNode.Parse(reply.Json!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        }

        var made = await Create(new JsonObject { ["name"] = "web", ["repos"] = "https://git.example.com/o/web.git,\n C:\\src\\tools " });
        Assert.Equal("""[{"url":"https://git.example.com/o/web.git"},{"path":"C:\\src\\tools"}]""", sent[0]["repos"]!.ToJsonString());
        Assert.Contains("main repository https://git.example.com/o/web.git, and added tools", made);

        var none = await Create(new JsonObject { ["name"] = "notes", ["no_repo"] = true });
        Assert.True(sent[1]["noRepo"]!.GetValue<bool>());
        Assert.Contains("no repository (the app makes an empty one at the first run)", none);

        await Create(new JsonObject { ["name"] = "old", ["repo_url"] = "https://git.example.com/o/old.git" }); // the older form: a one-item list
        Assert.Equal("""[{"url":"https://git.example.com/o/old.git"}]""", sent[2]["repos"]!.ToJsonString());
    }

    [Fact]
    public void TheCompanionsPlan_NamesTheMainRepositoryAndTheAddedOnes()
    {
        var plan = CompanionTools.Describe("team_create", new JsonObject
        {
            ["name"] = "alpha",
            ["repos"] = "https://git.example.com/owner/web.git, C:\\src\\tools",
        });
        Assert.Contains("main repository cloning", plan);
        Assert.Contains("adding the folder C:\\src\\tools", plan);
        Assert.Contains("no repository (the app makes an empty one)",
            CompanionTools.Describe("team_create", new JsonObject { ["name"] = "alpha", ["no_repo"] = true }));
    }
}
