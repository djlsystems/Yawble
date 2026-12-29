using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team file whose hire list names a role the computer it lands on does not have: what the import says, and what the Manager's hiring and hire
/// tools then do. Two real engines and databases; no agent CLI runs.
/// </summary>
public sealed class TeamImportMissingRoleTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string PainterLine = "The hire list role 'Painter' is not on this computer: add it under Settings > Teams > Roles";

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-missing-role-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly List<(BusEngine Engine, TempDb Db)> _pcs = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var (engine, db) in _pcs)
        {
            await engine.DisposeAsync();
            db.Dispose();
        }
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<(BusEngine Engine, TempDb Db)> NewPc(string name, ScriptedRunner? runner = null)
    {
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName }, runner ?? new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10) };
        await engine.StartAsync(Ct);
        _pcs.Add((engine, db));
        return (engine, db);
    }

    /// <summary>The file of a team Alpha whose hire list has these roles, each on codex with the model gpt-5.</summary>
    private async Task<string> FileWith(params string[] roles)
    {
        var (engine, db) = await NewPc("source");
        var team = await engine.CreateTeamAsync("Alpha", ct: Ct);
        for (var i = 0; i < roles.Length; i++)
            MoveRig.Sql(db, "INSERT INTO team_hire_list (team_id, role, agent, model, position) VALUES ($t, $r, 'codex', 'gpt-5', $p)", ("$t", team), ("$r", roles[i]), ("$p", i));
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await engine.ExportTeamAsync(team, file, Ct);
        return file;
    }

    private static async Task<(string Text, bool Error)> Tool(RunContext run, string tool, object args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = JsonSerializer.SerializeToNode(args) },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    /// <summary>Imports the file on a new computer and lets the team's Manager run <paramref name="script"/> there once.</summary>
    private async Task<(BusEngine Engine, ImportResult Imported)> ImportThenRun(string file, Func<RunContext, Task> script)
    {
        var done = new TaskCompletionSource();
        var (engine, _) = await NewPc("target", new ScriptedRunner().On("Alpha/Manager", async (run, _) =>
        {
            try { await script(run); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
            return RunResult.Ok;
        }));
        await engine.SetTeamDefaultsAsync(null, null, "Priya\nTomas\nWren\nAmara\nZed", null, Ct);   // the first names a hire takes
        var imported = await engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true);
        await engine.ResumeTeamAsync("Alpha", Ct);
        await engine.PersonTellAsync("Alpha", "Manager", "build it", ct: Ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        return (engine, imported);
    }

    [Fact]
    public async Task AHireFromARowWhoseRoleIsNotHere_TakesTheManagersJob_AndNeverMakesAMemberWithNone()
    {
        var file = await FileWith("Painter", "Developer");
        var r = new Dictionary<string, (string Text, bool Error)>();
        var (engine, _) = await ImportThenRun(file, async run =>
        {
            r["hiring"] = await Tool(run, "hiring", new { });
            r["none"] = await Tool(run, "hire", new { role = "Painter" });
            r["blank"] = await Tool(run, "hire", new { role = "Painter", job = "  " });
            r["cli"] = await Tool(run, "hire", new { role = "Painter", cli = "claude", job = "Paints." });
            r["job"] = await Tool(run, "hire", new { role = "painter", job = " Paints the walls. " });
            r["developer"] = await Tool(run, "hire", new { role = "Developer" });
            r["developerJob"] = await Tool(run, "hire", new { role = "Developer", job = "Paints." });
        });
        var members = (await engine.AllMemberRowsAsync(Ct)).Where(m => m.Role == "member").ToList();
        var seen = string.Join("\n", r.Select(x => $"{x.Key}: {x.Value.Error} {x.Value.Text}")) + "\n" + string.Join("\n", members.Select(m => $"{m.Name} job '{m.Instructions}'"));

        foreach (var refused in new[] { "none", "blank" })
        {
            Assert.True(r[refused].Error, seen);
            Assert.Contains("role_missing", r[refused].Text);
            Assert.Contains("the role Painter is not on this computer", r[refused].Text);
            Assert.Contains("give job", r[refused].Text);
            Assert.Contains("Settings > Teams > Roles", r[refused].Text);
        }
        Assert.Contains("bad_cli", r["cli"].Text);
        Assert.False(r["job"].Error, seen);

        var painter = Assert.Single(members, m => m.HireRole == "Painter");
        Assert.Equal(("codex", "gpt-5", "Paints the walls."), (painter.Cli, painter.Model, painter.Instructions));

        // A row whose role is here is as before: the role's own job, and another one refused.
        Assert.False(r["developer"].Error, seen);
        Assert.Contains("bad_job", r["developerJob"].Text);
        Assert.Equal("Writes the code and its unit tests on its own branch.", Assert.Single(members, m => m.HireRole == "Developer").Instructions);

        var hiring = JsonNode.Parse(r["hiring"].Text)!;
        var rows = hiring["hireList"]!.AsArray();
        Assert.Equal(["Painter", "Developer"], rows.Select(x => x!["role"]!.GetValue<string>()));
        Assert.Contains("is not on this computer", rows[0]!["description"]!.GetValue<string>());
        Assert.Contains("give job", rows[0]!["description"]!.GetValue<string>());
        Assert.Contains("Settings > Teams > Roles", rows[0]!["description"]!.GetValue<string>());
        Assert.Equal("Writes the code and its unit tests on its own branch.", rows[1]!["description"]!.GetValue<string>());
        Assert.Equal(["role", "description", "agent", "model", "ready", "detail"], rows[0]!.AsObject().Select(p => p.Key));
        Assert.Contains("needs job", hiring["rule"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheRule_SaysNothingOfAMissingRole_WhenEveryRoleIsHere()
    {
        var file = await FileWith("Developer");
        var hiring = "";
        await ImportThenRun(file, async run => hiring = (await Tool(run, "hiring", new { })).Text);
        Assert.DoesNotContain("needs job", JsonNode.Parse(hiring)!["rule"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheImport_NamesEachHireListRoleThatIsNotHere_AndNoneThatIsHereInAnyLetterCase()
    {
        var file = await FileWith("Painter", "dEVELOPER", "Juggler", "Tester");
        var (engine, _) = await NewPc("target");
        var before = await engine.RolesAsync(Ct);
        var imported = await engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true);

        Assert.Equal([PainterLine, PainterLine.Replace("Painter", "Juggler")], imported.Needs.Where(n => n.Contains("hire list role", StringComparison.Ordinal)));
        Assert.Equal(before, await engine.RolesAsync(Ct));   // no role is added or changed
        Assert.Equal(["Painter", "dEVELOPER", "Juggler", "Tester"], (await engine.HireListAsync(imported.TeamId, Ct)).Select(x => x.Role));
    }

    [Fact]
    public async Task ARoleNameThatHoldsASecret_IsCleanedInTheLine()
    {
        var secret = "hunter" + "2";
        var file = await FileWith("Painter https://user:" + secret + "@example.test/x");
        var (engine, _) = await NewPc("target");
        var line = Assert.Single((await engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true)).Needs, n => n.Contains("hire list role", StringComparison.Ordinal));
        Assert.DoesNotContain(secret, line);
        Assert.Contains("'Painter https://example.test/x'", line);
    }

    [Fact]
    public async Task AVeryLongRoleName_IsCut_SoTheLineStillSaysWhatToDo()
    {
        var file = await FileWith(string.Concat(Enumerable.Repeat("Paint er ", 60)));
        var (engine, _) = await NewPc("target");
        var line = Assert.Single(PackageOps.LimitNeeds((await engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true)).Needs), n => n.Contains("hire list role", StringComparison.Ordinal));
        Assert.EndsWith("Settings > Teams > Roles", line);
    }
}
