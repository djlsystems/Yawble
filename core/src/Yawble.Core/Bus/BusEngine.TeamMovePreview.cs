using System.Text.Json.Nodes;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>What a move's preview says for the person who decides about the move, beyond what the move itself needs.</summary>
public sealed partial class BusEngine
{
    /// <summary>
    /// What comes along (<see cref="TeamMoveContents"/>): members, repositories, scripts and open work. A part that cannot be read is left out and
    /// logged by its kind only; the others stay. Nothing is changed.
    /// </summary>
    internal async Task<JsonObject> MoveContentsAsync(long teamId, string name, int running, CancellationToken ct = default)
    {
        var contents = new JsonObject();
        await Part("members", () => Read(c => TeamMoveContents.Members(c, teamId)));
        await Part("repositories", () => Read(c => TeamMoveContents.Repositories(c, teamId, _store.AppDataRoot)));
        await Part("scripts", async () =>
        {
            var triggers = await WithGate(() => _store.Triggers(teamId), ct);
            return await Read(c => TeamMoveContents.Scripts(c, teamId, triggers));
        });
        await Part("open work", async () =>
        {
            var open = await WithGate(() => _store.OpenDeliverablesOf(name).Count, ct);
            return await Read(c => TeamMoveContents.Work(c, teamId, open, running));
        });
        return contents;

        Task<JsonObject> Read(Func<Microsoft.Data.Sqlite.SqliteConnection, JsonObject> read) => Task.Run(() =>
        {
            using var c = Db.OpenReadOnly(_store.ConnectionString);
            return read(c);
        }, ct);

        async Task Part(string what, Func<Task<JsonObject>> read)
        {
            try
            {
                foreach (var (field, value) in await read()) contents[field] = value?.DeepClone();
            }
            catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { MovePartFailed(name, what, e); }
        }
    }

    /// <summary>
    /// The team's rows and the estimate of its package, with the numbers of <see cref="DataDiagnosticsAsync"/> but without the rest of its work: no
    /// optional part, and not the whole folder (<see cref="MeasureMoveFiles"/>). Reads the disk, so never under the gate; <paramref name="ct"/> stops it.
    /// </summary>
    internal MoveSize MeasureMoveSize(long teamId, string name, CancellationToken ct)
    {
        var source = ExportSourceOf(teamId, name, _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to measure"));
        long rows;
        using (var c = Db.OpenReadOnly(_store.ConnectionString)) rows = TeamDataDiagnostics.MeasureDatabase(c, teamId, name, ct).Sum(g => g.Bytes);
        return new MoveSize(rows, TeamPackage.Estimate(source, ct, ExportOptions.Essentials, _store.Clock).Bytes);
    }

    /// <summary>The bytes of the team's whole folder, as <see cref="DataDiagnosticsAsync"/> counts them. Never under the gate; <paramref name="ct"/> stops it.</summary>
    internal MoveFiles MeasureMoveFiles(long teamId, CancellationToken ct)
    {
        string teamRoot;
        using (var c = Db.OpenReadOnly(_store.ConnectionString))
            teamRoot = StoredPaths.TeamRoot(c, _store.AppDataRoot ?? throw new BusRefusal("no_app_root", "this computer has no app folder to measure"), teamId)
                ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}");
        return new MoveFiles(TeamDataDiagnostics.FolderBytes(teamRoot, ct));
    }

    /// <summary>Whether this computer has the agent programs a moving team needs and is signed in to them. Unknown when no probe is set: nothing was looked at. May start a program.</summary>
    internal ArrivalAgents ArrivalAgents(TeamNeeds needs) =>
        DependencyProbe is { } probe ? Teams.ArrivalAgents.Check(needs, probe) : Teams.ArrivalAgents.Unknown;

    /// <summary>A part of a move's preview could not be worked out: only its kind is logged, since the message of an exception may hold a path.</summary>
    internal void MovePartFailed(string team, string what, Exception e) => Log($"team {team}: {what} left out of a move's preview ({e.GetType().Name})");
}
