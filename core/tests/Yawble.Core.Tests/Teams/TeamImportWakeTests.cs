using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// An imported team wakes on its next instruction and its waiting work comes with it: each through the real import and a real
/// engine, with a fake runner and a fake git.
/// </summary>
public class TeamImportWakeTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-wake-").FullName;
    private readonly List<IDisposable> _later = [];

    public void Dispose()
    {
        for (var i = _later.Count - 1; i >= 0; i--) _later[i].Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle");
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => Directory.CreateDirectory(destPath);
    }

    private sealed record Pc(string Root, TempDb Db, BusEngine Engine, ScriptedRunner Runner)
    {
        public long Scalar(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.ScalarLong(sql, args);
        }

        public void Exec(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            c.Exec(sql, args);
        }

        public Task Quiet() => Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "the engine to be quiet");

        public int Runs(string member) => Runner.AdmittedNames().Count(n => n == member);
    }

    private Task<Pc> NewPc(string name)
    {
        NoNetworkReach.Answer();
        return NewPcCore(name);
    }

    private async Task<Pc> NewPcCore(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var runner = new ScriptedRunner();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Pc(root, db, engine, runner);
    }

    /// <summary>Alpha with its Manager and Ada, each told once and done.</summary>
    private async Task<(Pc Source, long TeamId)> SourceWithAlpha()
    {
        var pc = await NewPc("source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await pc.Engine.PersonTellAsync("Alpha", "Ada", "please start", ct: Ct);
        await pc.Quiet();
        return (pc, id);
    }

    /// <summary>Messages of another team, so that the log's end moves past the last message of Alpha.</summary>
    private static async Task OtherTeamWorks(Pc pc, string team, int times)
    {
        await pc.Engine.CreateTeamAsync(team, ct: Ct);
        await pc.Engine.AddMemberAsync(team, "Bob", ct: Ct);
        for (var i = 0; i < times; i++) await pc.Engine.PersonTellAsync(team, "Bob", "work " + i, ct: Ct);
        await pc.Quiet();
    }

    private async Task<string> Export(Pc source, long teamId)
    {
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await source.Engine.ExportTeamAsync(teamId, file, Ct, ExportOptions.Everything);
        return file;
    }

    /// <summary>Resumes the imported team, sees that its history woke nobody, then tells the member and waits for its run.</summary>
    private static async Task ResumesAndWakes(Pc pc, string team, string member = "Manager")
    {
        var name = team + "/" + member;
        await pc.Engine.ResumeTeamAsync(team, Ct);
        await pc.Quiet();
        var before = pc.Runs(name);
        await pc.Engine.PersonTellAsync(team, member, "are you there", ct: Ct);
        await Wait.UntilAsync(() => pc.Runs(name) == before + 1, $"a run of {name} for its instruction", TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AShortLogHere_OtherTeamsWroteLaterThere_TheManagerStartsOnItsNextInstruction()
    {
        var (source, id) = await SourceWithAlpha();
        await OtherTeamWorks(source, "Busy", 30);
        var file = await Export(source, id);
        var target = await NewPc("target");

        await target.Engine.ImportTeamAsync(file, null, Ct);

        await ResumesAndWakes(target, "Alpha");
        Assert.Equal(1, target.Runs("Alpha/Manager"));
        Assert.Equal(0, target.Runs("Alpha/Ada"));
    }
}
