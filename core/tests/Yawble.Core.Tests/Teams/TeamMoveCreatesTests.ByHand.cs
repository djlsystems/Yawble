using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The person imports the same team by hand while its move is not over: whatever the move's record holds then, that team is never deleted by the move.</summary>
public partial class TeamMoveCreatesTests
{
    /// <summary>A computer that has everything, and tells when it is asked (outside the engine's gate).</summary>
    private sealed class FullProbe(Action asked) : IDependencyProbe
    {
        private bool Yes() { asked(); return true; }
        public string? ResolveProgram(string program) => Yes() ? program : null;
        public string? Toolchain(string name) => Yes() ? "999.0" : null;
        public bool CliInstalled(string cli) => Yes();
        public bool CliSignedIn(string cli) => Yes();
        public bool ConnectionExists(long teamId, string name) => Yes();
        public bool FolderMappable(long teamId, string binding) => Yes();
        public bool ModelKnown(string cli, string model) => Yes();
    }

    private async Task<string> FileOfTheSource(Move m)
    {
        var file = Path.Combine(_dir, "by-hand-" + Guid.NewGuid().ToString("N")[..8] + ".yawble-team");
        await m.Source.Engine.ExportTeamAsync(m.TeamId, file, Ct, ExportOptions.Essentials);
        return file;
    }

    private static Task<ImportResult> ByHand(Move m, string file) => m.Target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true);

    /// <summary>The import message with the dependency check on, to the end of the move.</summary>
    private static async Task ReceiveChecked(Move m, bool links)
    {
        var told = m.Cloud.Told!;
        var answer = await m.ToTarget("teams.moveImport", ("contentKey", told.ContentKey), ("bytes", told.Bytes), ("parts", told.Parts),
            ("manifestHash", told.ManifestHash), ("goAheadAnyway", false), ("links", links));
        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToJsonString());
        await m.In.WaitAsync(MoveId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ByHand_AfterAStopBeforeTheTeamsIdWasSaved_IsKept_AndTheMovesOwnEntriesGo(bool sameId)
    {
        var m = await Arrived();
        ChangeRecord(m, r => { r["state"] = "importing"; r.Remove("teamId"); });
        Restart(m);
        m.Target.Engine.MovesIn = m.In;
        var file = await FileOfTheSource(m);
        await m.Target.Engine.DeleteTeamAsync("Alpha", Ct);
        TestFiles.DeleteTree(Path.Combine(m.Target.Root, "teams"));
        if (sameId) m.Target.Sql("UPDATE sqlite_sequence SET seq = 0 WHERE name = 'teams'");
        if (!sameId) await m.Target.Engine.CreateTeamAsync("Beta", ct: Ct);
        if (!sameId) await m.Target.Engine.CreateTeamAsync("Gamma", ct: Ct);
        var team = (await ByHand(m, file)).TeamId;
        m.Target.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", team));

        await Connect(m);

        Assert.Equal("restored", m.In.StateOf(MoveId));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM teams WHERE id = $id AND name = 'Alpha'", ("$id", team)));
        Assert.Equal((sameId ? 1 : 3, 1, 0, 1, 0), Here(m));
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        await Connect(m);
        Assert.Equal((sameId ? 1 : 3, 1, 0, 1, 0), Here(m));
    }

    /// <summary>
    /// The person's import takes the engine's gate after the move's preview and before the move's own import, which waits behind it.
    /// <paramref name="uidSaved"/>: it commits only once the move has its team's uid on record; else before that.
    /// </summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task ByHand_BetweenTheMovesPreviewAndItsOwnImport_IsKept(bool links, bool uidSaved, bool cancelled)
    {
        var m = await NewMove();
        await Send(m, secrets: false, links: links);
        m.Target.Engine.MovesIn = m.In;
        var file = await FileOfTheSource(m);

        Task<ImportResult>? byHand = null;
        Task<string>? cancel = null;
        using var inTheGate = new ManualResetEventSlim();
        var waited = false;
        var started = 0;
        m.Target.Engine.PackageProgressChanged += p =>
        {
            if (p.Step != "checking" || inTheGate.IsSet) return;
            // The record grows when the uid is saved. It is never opened here: a file that is being read cannot be replaced, and the move would fail for that.
            long Size() => new FileInfo(RecordFile(m)) is { Exists: true } f ? f.Length : 0;
            var before = Size();
            inTheGate.Set();
            if (!uidSaved) return;
            for (var i = 0; i < 1500 && !waited; i++)
            {
                Thread.Sleep(20);
                waited = Size() > before + 30;
            }
            if (cancelled) cancel = Task.Run(() => m.In.CancelAsync(MoveId, "test", Ct));
        };
        m.Target.Engine.DependencyProbe = new FullProbe(() =>
        {
            if (Interlocked.Exchange(ref started, 1) == 1) return;
            byHand = Task.Run(() => ByHand(m, file));
            if (uidSaved) Assert.True(inTheGate.Wait(TimeSpan.FromSeconds(30), Ct));
            else byHand.GetAwaiter().GetResult();
        });

        await ReceiveChecked(m, links);

        var team = (await byHand!).TeamId;
        if (cancelled) Assert.Equal("restored", await cancel!);
        Assert.Equal(uidSaved, waited);
        Assert.Equal(cancelled ? "restored" : "failed", m.In.StateOf(MoveId));
        if (!cancelled) Assert.False(Assert.Single(m.Cloud.Readies).Ok);
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM teams WHERE id = $id", ("$id", team)));
        Assert.Equal((1, 0, 0, 0, 0), Here(m));
        Restart(m);
        m.Target.Engine.MovesIn = m.In;
        await Connect(m);
        Assert.Equal((1, 0, 0, 0, 0), Here(m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ByHand_InPlaceOfTheTeamARunningMoveJustMade_IsKept_AndTheMoveFails(bool links)
    {
        var m = await NewMove();
        await Send(m, secrets: false, links: links);
        m.Target.Engine.MovesIn = m.In;
        var file = await FileOfTheSource(m);
        long team = 0;
        m.Cloud.OnProgress = (state, done) =>
        {
            if (state != "importing" || done != 100) return;
            Task.Run(async () =>
            {
                await m.Target.Engine.DeleteTeamAsync("Alpha", Ct);
                TestFiles.DeleteTree(Path.Combine(m.Target.Root, "teams"));
                team = (await ByHand(m, file)).TeamId;
            }).GetAwaiter().GetResult();
        };

        var ready = await Receive(m, links);

        Assert.False(ready!.Ok);
        Assert.Equal(["verify_failed"], ready.Failed);
        Assert.Equal("failed", m.In.StateOf(MoveId));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM teams WHERE id = $id", ("$id", team)));
        Assert.Equal((1, 0, 0, 0, 0), Here(m));
        await Connect(m);
        Assert.Equal((1, 0, 0, 0, 0), Here(m));
    }

    /// <summary>Without <c>links</c> the sign-ins are tried after the import has committed: a stop there finds the team by what the import recorded.</summary>
    [Fact]
    public async Task TheMovesOwnImport_CutOffAfterItCommitted_IsTakenBack_AlsoWithoutLinks()
    {
        var m = await NewMove(here =>
        {
            var calendar = here.Connection("Calendar account", "oauth", [new("access_token", "Token", true, null)], ("access_token", TokenHere));
            here.Sql($"INSERT INTO apis (name, base_url, kind, connection_id, enabled_all, created_at, updated_at) VALUES ('Calendar', 'https://calendar.example', 'http', {calendar}, 1, {MoveRig.At})");
        });
        m.Target.Engine.MovesIn = m.In;
        await Send(m, secrets: true, links: false);
        Task<string>? cancel = null;
        long teams = 0;
        long? recorded = null;
        m.Target.OnTest = async ct =>
        {
            teams = Here(m).Teams;
            recorded = RecordOf(m)["teamId"]?.GetValue<long>();
            cancel = m.In.CancelAsync(MoveId, "test", Ct);
            await Task.Delay(Timeout.Infinite, ct);
        };

        Assert.Null(await Receive(m, links: false));

        Assert.Equal("restored", await cancel!);
        Assert.Equal(1, teams);
        Assert.NotNull(recorded);
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
    }
}
