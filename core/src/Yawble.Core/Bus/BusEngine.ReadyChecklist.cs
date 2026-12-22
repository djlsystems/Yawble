using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>
/// A team's "Ready on this computer" checklist (<see cref="TeamReadyChecklist"/>), as the Team page reads it, and the
/// dependency check of a team arriving here (<see cref="TeamDependencyCheck"/>) for the import and move previews and starts.
/// </summary>
public sealed partial class BusEngine
{
    private TeamReadyChecklist? _readyChecklist;
    private IDependencyProbe? _dependencyProbe;

    /// <summary>The checklist store; the host sets its <see cref="TeamReadyChecklist.Probe"/> and <see cref="TeamReadyChecklist.WaitingOf"/>.</summary>
    public TeamReadyChecklist ReadyChecklist => _readyChecklist ??= new TeamReadyChecklist(_store.ConnectionString);

    /// <summary>
    /// What is on this computer, for the dependency check of an import or a move and for the checklist written after it
    /// (setting it gives the checklist the same probe). Null: nothing is checked (every arrival reads as ready) and no
    /// checklist is written.
    /// </summary>
    public IDependencyProbe? DependencyProbe
    {
        get => _dependencyProbe;
        set
        {
            _dependencyProbe = value;
            if (value is not null) ReadyChecklist.Probe = value;
        }
    }

    /// <summary>
    /// The team's open checklist items, each checked again now; empty when there is nothing to do. A team variable counts as
    /// set when this computer can read a value for it. No value leaves this method.
    /// </summary>
    public async Task<IReadOnlyList<ReadyItem>> ReadyChecklistAsync(long teamId, CancellationToken ct = default)
    {
        var env = await WithGate(() => TeamEnvVault.Read(_options.EnvVault, _store.TeamEnvJson(teamId)).Shown, ct);
        bool Set(string name) => env.TryGetValue(name, out var value) && value.Length > 0 && value != TeamEnv.UnreadableValue;
        // The probe may start a CLI to see whether it is signed in: off the caller's thread.
        return await Task.Run(() => ReadyChecklist.Read(teamId, Set, env.ContainsKey), ct);
    }

    /// <summary>
    /// The dependency check of a team arriving here with <paramref name="needs"/> and the repositories its package carries.
    /// Run each time a preview is asked for, so "Check again" is the preview asked again. Ready when no probe is set.
    /// </summary>
    public Task<DependencyResult> ArrivalDependenciesAsync(TeamNeeds needs, IEnumerable<PackageRepoInfo> repos, CancellationToken ct = default) =>
        DependencyProbe is { } probe
            ? Task.Run(() => TeamDependencyCheck.ForArrival(needs, probe, repos), ct)
            : Task.FromResult(new DependencyResult([]));

    /// <summary>The dependency check of the team an import preview found.</summary>
    public Task<DependencyResult> ImportDependenciesAsync(ImportPreview preview, CancellationToken ct = default) =>
        ArrivalDependenciesAsync(preview.Needs, preview.Repos, ct);

    /// <summary>
    /// The manifest's needs of the package at <paramref name="file"/> when this computer checks dependencies, else null.
    /// Unless <paramref name="goAheadAnyway"/>, refuses with <see cref="TeamDependencyCheck.MissingCode"/> while anything
    /// is missing. A file that is not a package passes here: the import itself says what is wrong with it.
    /// </summary>
    private PackageNeeds? CheckArrival(string file, bool goAheadAnyway)
    {
        if (DependencyProbe is not { } probe) return null;
        PackageNeeds needs;
        try { needs = TeamPackageImport.NeedsOfFile(file); }
        catch (PackageRefusal) { return null; }
        if (goAheadAnyway) return needs;
        var result = TeamDependencyCheck.ForArrival(needs.Needs, probe, needs.Repos);
        if (!result.Ready) throw new BusRefusal(TeamDependencyCheck.MissingCode, TeamDependencyCheck.MissingText(result));
        return needs;
    }

    /// <summary>
    /// Writes the "Ready on this computer" checklist of a team that just arrived here: from the package's needs, and the
    /// secrets the import reports to set again (with their kind), and only while they are not working here. A failure is logged; the import stands.
    /// </summary>
    private void WriteArrivalChecklist(ImportResult result, PackageNeeds? needs, bool asCopy = false)
    {
        if (needs is null || DependencyProbe is not { } probe) return;
        try
        {
            var items = TeamReadyChecklist.Items(needs.Needs, probe, result.TeamId, result.Secrets.SetAgainItems).ToList();
            // A copy does not share the original's links: each integration the original is offered to and the copy is not is listed.
            if (asCopy && needs.TeamUid is { } original)
                items.AddRange(TeamReadyChecklist.NotLinkedItems(_store.ConnectionString, original, result.TeamId));
            ReadyChecklist.Write(result.TeamId, items);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log($"team {result.Name}: the Ready on this computer checklist was not written: {e.Message}");
        }
    }
}
