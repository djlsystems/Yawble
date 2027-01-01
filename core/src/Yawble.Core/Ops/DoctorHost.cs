using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Guardrail;
using Yawble.Core.Policy;
using Yawble.Core.Storage;

namespace Yawble.Core.Ops;

/// <summary>The doctor's view of this computer: the real database, disk, launcher and Cloud Link.</summary>
public sealed class DoctorHostSystem(
    string dataDir, Func<IReadOnlyList<string>> applied, string? launcherProblem, GuardrailService? guardrail,
    Func<JsonObject> linkStatus, IEnumerable<string> logFolders,
    Func<CancellationToken, Task<string?>>? gatewayProbe = null) : IDoctorSystem
{
    public string QuickCheck()
    {
        using var c = Storage.Db.Open($"Data Source={Path.Combine(dataDir, "yawble.db")}");
        return c.Scalar("PRAGMA quick_check;")?.ToString() ?? "no answer";
    }

    public IReadOnlyList<string> AppliedMigrations() => applied();

    public IReadOnlyList<string> ShippedMigrations() => Storage.SchemaMigrator.Available;

    public long FreeBytesOnDataDrive() => new DriveInfo(Path.GetFullPath(dataDir)).AvailableFreeSpace;

    public IReadOnlyDictionary<string, long> TeamFolderSizes()
    {
        if (BusHost.AppRootFor(dataDir) is not { } root) return new Dictionary<string, long>();
        var teams = Path.Combine(root, "teams");
        if (!Directory.Exists(teams)) return new Dictionary<string, long>();
        return Directory.GetDirectories(teams).ToDictionary(d => Path.GetFileName(d),
            d => FolderWalk.Size(d));
    }

    public long LogBytes() => logFolders.Where(Directory.Exists)
        .Sum(f => FolderWalk.Size(f, "*.log"));

    public SandboxState Sandbox()
    {
        var problem = launcherProblem ?? guardrail?.Problem;
        var g = guardrail?.Get(null);
        var state = g?["state"]?.GetValue<string>() ?? "none";
        var detail = g?["error"]?.GetValue<string>();
        // Gateways are per run, so none is up when idle: start a throwaway one and send it a request (GatewaySelfTest).
        string? gatewayProblem = null;
        if (launcherProblem is null)
        {
            if (gatewayProbe is null) gatewayProblem = "this core has no gateway to test";
            else
            {
                try { gatewayProblem = gatewayProbe(CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception e) when (e is not OperationCanceledException) { gatewayProblem = $"the test failed to run ({e.GetType().Name})"; }
            }
        }
        return new SandboxState(launcherProblem, state, detail ?? (state == "done" ? null : problem is null ? null : problem), gatewayProblem);
    }

    public Sandboxing.WindowsBuild? WindowsBuild() => Sandboxing.WindowsBuildCheck.ReadThisPc();

    public LinkState Link()
    {
        var s = linkStatus();
        return new LinkState(s["state"]?.GetValue<string>() ?? "off", s["error"]?.GetValue<string>());
    }
}

/// <summary>The doctor's view of the teams, over the bus and its database.</summary>
public sealed class DoctorHostTeams(BusEngine bus, string connectionString, TimeProvider? clock = null, TimeSpan? watchdog = null,
    Func<int>? globalWallSec = null) : IDoctorTeams
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<IReadOnlyList<DoctorTeam>> ListAsync(CancellationToken ct)
    {
        var stuck = await StuckAsync(ct).ConfigureAwait(false);
        var result = new List<DoctorTeam>();
        var uids = (await bus.TeamKeysForScreenAsync(ct).ConfigureAwait(false)).ToDictionary(k => k.TeamId, k => k.Uid);
        var members = await bus.AllMemberRowsAsync(ct).ConfigureAwait(false);
        static string Capital(string fix) => char.ToUpperInvariant(fix[0]) + fix[1..];
        foreach (var t in await bus.TeamsAsync(ct).ConfigureAwait(false))
        {
            var last = (await bus.RecentTeamMessagesAsync(t.Name, 1, ct).ConfigureAwait(false)).FirstOrDefault()?.OccurredAt;
            var created = Created(t.Id);
            var deliverables = await bus.DeliverablesAsync(t.Name, 200, ct, time: false).ConfigureAwait(false);
            Teams.TeamBehind? behind = null;
            if (!t.Archived && bus.Repos is { } repos)
            {
                try { behind = await repos.BehindBaseAsync(t.Id, t.Name, _clock.GetUtcNow(), ct).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException) { } // a repository git cannot read is not this check's to report
            }
            result.Add(new DoctorTeam(t.Name, t.Paused, t.Archived, last ?? created,
                deliverables.Count(w => w.Undeclared), stuck.TryGetValue(t.Id, out var s) ? s : [],
                behind?.Behind ?? 0, behind?.Age, behind?.TeamBranch ?? "", behind?.BaseBranch ?? "", t.Id, uids.GetValueOrDefault(t.Id) ?? "")
            {
                AgentsThatDoNotRun = [.. members.Where(m => m.TeamId == t.Id && bus.AgentResolver.RunRefusal(m.Cli) is not null)
                    .GroupBy(m => m.Cli, StringComparer.OrdinalIgnoreCase)
                    .Select(g => $"{bus.AgentResolver.NotOfferedUse(g.Key, [.. g.Select(m => m.Name)])!.Value.Text} {Capital(AgentClis.NotOfferedWords(bus.AgentResolver.CliIdOf(g.Key)).Fix)}.")],
            });
        }
        return result;
    }

    public Task ArchiveAsync(string team, CancellationToken ct) => bus.ArchiveTeamAsync(team, ct);

    public async Task<(bool Done, string Message)> SyncAsync(string team, CancellationToken ct)
    {
        if (bus.Repos is not { } repos) return (false, "this core has no team repositories");
        var all = await bus.TeamsAsync(ct).ConfigureAwait(false);
        var t = TeamNames.Find(all, x => x.Name, team)
            ?? throw new Ipc.RpcException("bad_params", TeamNames.NotFound(team, all.Select(x => x.Name)));
        var r = await repos.SyncNowAsync(t.Id, t.Name, ct).ConfigureAwait(false);
        return r.Outcome switch
        {
            "conflict" => (false, r.Note ?? "could not be synced automatically"),
            "synced" => (true, $"brought {string.Join(", ", r.Moved)} up to {r.BaseBranch}"),
            "in-step" => (true, $"{t.Name} is already up to {r.BaseBranch}"),
            _ => (false, $"nothing synced ({r.Outcome})"),
        };
    }

    private DateTimeOffset Created(long teamId)
    {
        using var c = Storage.Db.Open(connectionString);
        var created = c.ScalarString("SELECT created_at FROM teams WHERE id = $id;", ("$id", teamId));
        return created is null ? _clock.GetUtcNow() : DateTimeOffset.Parse(created, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>How long past its allowance a run may still be "running" before it is reported.</summary>
    internal static readonly TimeSpan StuckSlack = TimeSpan.FromHours(1);

    private const int DefaultWallTimeoutSec = 7200;

    /// <summary>
    /// Runs still "running" after longer than their allowance plus <see cref="StuckSlack"/>. The allowance is the run's own bound
    /// (<see cref="RunTimeRules.Bound(TimeSpan)"/> of its limit, a member's override included) while the core runs it, else the bound of the
    /// global wall-clock limit (<paramref name="globalWallSec"/>, default 2 h). A <c>watchdog</c> given to the constructor replaces both.
    /// How long a run has gone is the elapsed time its own limits go by, so a clock change reports no healthy run and hides no
    /// stuck one; a run the core does not hold (or is still preparing) has only its start time, a clock time.
    /// </summary>
    private async Task<Dictionary<long, IReadOnlyList<StuckMember>>> StuckAsync(CancellationToken ct)
    {
        var bounds = await bus.ActiveRunBoundsAsync(ct).ConfigureAwait(false);
        var fallback = RunTimeRules.Bound(globalWallSec?.Invoke() ?? DefaultWallTimeoutSec) + StuckSlack;
        var now = _clock.GetUtcNow();
        var rows = new Dictionary<long, List<StuckMember>>();
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT m.team_id, m.name, r.started_at, r.id FROM runs r JOIN members m ON m.id = r.member_id WHERE r.state = 'running';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var held = bounds.TryGetValue(reader.GetInt64(3), out var own);
            var running = (held ? own.Gone : null) ?? now - DateTimeOffset.Parse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture);
            var limit = watchdog ?? (held ? own.Bound + StuckSlack : fallback);
            if (running <= limit) continue;
            if (!rows.TryGetValue(reader.GetInt64(0), out var list)) rows[reader.GetInt64(0)] = list = [];
            list.Add(new StuckMember(reader.GetString(1), running));
        }
        return rows.ToDictionary(r => r.Key, r => (IReadOnlyList<StuckMember>)r.Value);
    }
}

