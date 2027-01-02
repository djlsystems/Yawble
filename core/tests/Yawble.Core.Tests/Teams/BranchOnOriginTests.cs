using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The <c>repo</c> tool's <c>branch</c>: which commit the branch is at on origin right now, for every repository of the
/// team. <c>ls-remote</c> is a stand-in (git's local transport cannot run in a sandbox).
/// </summary>
public class BranchOnOriginTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string MainSha = "1111111111111111111111111111111111111111";
    private const string CloudSha = "2222222222222222222222222222222222222222";

    private static GitResult Found(string sha, string reference = "refs/heads/main") => new(0, $"{sha}\t{reference}", "");

    private static async Task<string> AddAsync(TeamsFixture f, long teamId, string name, string? origin, bool writable = true)
    {
        var path = Path.Combine(f.Db.Dir, name);
        Directory.CreateDirectory(path);
        AgentGit.Host(path, "init", "-q", "-b", "main");
        AgentGit.Host(path, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "--allow-empty", "-m", "first");
        await f.Repos.AddExtraAsync(teamId, "Alpha", name, path, null, writable, Ct);
        if (origin is not null) AgentGit.Host(path, "config", "remote.origin.url", origin);
        return path;
    }

    private static async Task<(long TeamId, string Main)> TeamAsync(TeamsFixture f, string? origin = "https://example.invalid/app.git")
    {
        var teamId = f.Team().Manager.TeamId;
        var main = await f.Repos.EnsureTeamRepoAsync(teamId, "Alpha", Ct);
        if (origin is not null) AgentGit.Host(main.Path, "config", "remote.origin.url", origin);
        return (teamId, main.Path);
    }

    /// <summary>Each repository's answer by its folder's name; every command asked is kept.</summary>
    private static ConcurrentQueue<string> Answer(TeamsFixture f, Func<string, CancellationToken, Task<GitResult>> answer)
    {
        var asked = new ConcurrentQueue<string>();
        f.Repos.BranchAskSeam = (path, args, ct) =>
        {
            asked.Enqueue(string.Join(' ', args));
            return answer(Path.GetFileName(path), ct);
        };
        return asked;
    }

    [Fact]
    public async Task EveryRepositoryAnswers_MainFirst_ReadOnlyToo()
    {
        using var f = new TeamsFixture();
        var (teamId, _) = await TeamAsync(f);
        await AddAsync(f, teamId, "cloud", "https://example.invalid/cloud.git");
        await AddAsync(f, teamId, "docs", "https://example.invalid/docs.git", writable: false);
        await AddAsync(f, teamId, "local", origin: null);
        var asked = Answer(f, (name, _) => Task.FromResult(name switch
        {
            "cloud" => Found(CloudSha),
            "docs" => new GitResult(0, "", ""),
            _ => Found(MainSha),
        }));

        var lines = await f.Repos.BranchOnOriginAsync(teamId, "Alpha", "main", Ct);

        Assert.Equal(
        [
            $"main repository: main is at {MainSha} on origin",
            $"cloud: main is at {CloudSha} on origin",
            "docs: main: no such branch on origin",
            "local: main: no origin",
        ], lines);
        Assert.Equal(Enumerable.Repeat("ls-remote origin refs/heads/main", 3), asked);
    }

    [Fact]
    public async Task ABranchThatOnlyEndsTheSameWayIsNotTheOneAsked()
    {
        using var f = new TeamsFixture();
        var (teamId, _) = await TeamAsync(f);
        Answer(f, (_, _) => Task.FromResult(new GitResult(0,
            $"{CloudSha}\trefs/heads/x/refs/heads/main\n{CloudSha}\trefs/remotes/up/refs/heads/main\n{CloudSha}\trefs/heads/main2", "")));

        Assert.Equal("main repository: main: no such branch on origin", Assert.Single(await f.Repos.BranchOnOriginAsync(teamId, "Alpha", "main", Ct)));
    }

    [Fact]
    public async Task AFailureAndAHangDoNotHoldUpTheOthers()
    {
        using var f = new TeamsFixture();
        var (teamId, _) = await TeamAsync(f);
        await AddAsync(f, teamId, "broken", "https://example.invalid/broken.git");
        await AddAsync(f, teamId, "slow", "https://example.invalid/slow.git");
        var gone = await AddAsync(f, teamId, "gone", "https://example.invalid/gone.git");
        Directory.Move(gone, gone + "-moved");
        f.Repos.BranchAskLimit = TimeSpan.FromSeconds(2);
        Answer(f, async (name, ct) =>
        {
            if (name == "slow") await Task.Delay(Timeout.Infinite, ct);
            return name == "broken" ? new GitResult(128, "", "fatal: repository not found\nfatal: could not read") : Found(MainSha);
        });

        var lines = await f.Repos.BranchOnOriginAsync(teamId, "Alpha", "main", Ct);

        Assert.Equal(
        [
            $"main repository: main is at {MainSha} on origin",
            "broken: main: origin did not answer (fatal: repository not found fatal: could not read)",
            "slow: main: origin did not answer (no answer within 2 seconds)",
            "gone: main: origin did not answer (the repository's folder is not there on this computer)",
        ], lines);
    }

    [Theory]
    [InlineData("https://bob:hunter2secret@example.invalid/app.git", "hunter2secret")]
    [InlineData("https://bob:pa@ss/word9@example.invalid/app.git", "pa@ss/word9")]
    [InlineData("https://tokenvalue12345@example.invalid/app.git", "tokenvalue12345")]
    public async Task AReasonNeverShowsTheSignInOfTheAddress(string url, string secret)
    {
        using var f = new TeamsFixture();
        var (teamId, _) = await TeamAsync(f, url);
        Answer(f, (_, _) => Task.FromResult(new GitResult(128, "",
            $"fatal: unable to access '{url}/': refused for {secret}; also ssh://carol:other9pass@elsewhere.invalid/x")));

        var line = Assert.Single(await f.Repos.BranchOnOriginAsync(teamId, "Alpha", "main", Ct));

        Assert.StartsWith("main repository: main: origin did not answer (", line);
        Assert.Contains("***", line);
        Assert.DoesNotContain(secret, line);
        Assert.DoesNotContain("other9pass", line);
        Assert.Contains("example.invalid", line);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-x")]
    [InlineData("--upload-pack=calc")]
    [InlineData("ma*in")]
    [InlineData("two words")]
    [InlineData("a..b")]
    [InlineData("line\nbreak")]
    [InlineData("tab\there")]
    [InlineData("c1\u0085control")]
    public void TheseAreNotAskedAbout(string branch) => Assert.False(TeamRepos.IsAskableBranch(branch));

    [Theory]
    [InlineData("main")]
    [InlineData("members/alpha/ada")]
    [InlineData("release-1.2")]
    public void TheseAre(string branch) => Assert.True(TeamRepos.IsAskableBranch(branch));

    [Fact]
    public async Task TheRepoTool_AsksOnlyWithABranch_AndRefusesABadOne()
    {
        using var f = new TeamsFixture();
        var done = new TaskCompletionSource();
        var runner = new ScriptedRunner();
        var asked = Answer(f, (_, _) => Task.FromResult(Found(MainSha)));
        runner.On("Alpha/Manager", async (run, _) =>
        {
            try
            {
                var main = await f.Repos.EnsureTeamRepoAsync(run.Member.TeamId, "Alpha", Ct);
                AgentGit.Host(main.Path, "config", "remote.origin.url", "https://example.invalid/app.git");

                var (plain, plainError) = await CallAsync(run, new JsonObject());
                Assert.False(plainError, plain);
                Assert.DoesNotContain("on origin", plain);
                Assert.Empty(asked);

                var (answer, error) = await CallAsync(run, new JsonObject { ["branch"] = "main" });
                Assert.False(error, answer);
                Assert.StartsWith(plain, answer);
                Assert.Equal(["Branch main on origin, asked just now:", $"  main repository: main is at {MainSha} on origin"],
                    answer[plain.Length..].Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
                Assert.Single(asked);

                foreach (JsonNode bad in new JsonNode[] { "", "-x", "a b", 5, new JsonArray("main") })
                {
                    var (refused, isError) = await CallAsync(run, new JsonObject { ["branch"] = bad });
                    Assert.True(isError, refused);
                    Assert.StartsWith("refused (bad_branch): ", refused);
                }
                Assert.Single(asked);
                done.TrySetResult();
            }
            catch (Exception e) { done.TrySetException(e); }
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(f.Db.OpenStore(), runner, new BusOptions { Repos = f.Repos, IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "Manager", "where is main?", ct: Ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    private static async Task<(string Text, bool Error)> CallAsync(RunContext run, JsonObject arguments)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "repo", ["arguments"] = arguments },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    [Fact]
    public void TheToolAndTheSkillsSayItAnswersThis()
    {
        var tool = McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "repo");
        Assert.Contains("on origin right now", tool["description"]!.GetValue<string>());
        Assert.Equal("string", tool["inputSchema"]!["properties"]!["branch"]!["type"]!.GetValue<string>());
        Assert.Empty(tool["inputSchema"]!["required"]!.AsArray());

        var asm = typeof(McpBusServer).Assembly;
        foreach (var skill in new[] { "integrations", "team-git" })
        {
            using var reader = new StreamReader(asm.GetManifestResourceStream($"Yawble.Core.Skills.{skill}.md")!);
            Assert.Contains("`repo`", reader.ReadToEnd());
        }
    }
}
