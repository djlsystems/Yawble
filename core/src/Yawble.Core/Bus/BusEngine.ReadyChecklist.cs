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
    /// The Connections and integrations an export of the team would describe (<see cref="TeamLinks"/>), read from the database only: no
    /// credential store, no command, no address.
    /// </summary>
    public Task<IReadOnlyList<LinkEntryData>> ExportLinksAsync(long teamId, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            using var c = Storage.Db.OpenReadOnly(_store.ConnectionString);
            return TeamLinks.Collect(c, teamId);
        }, ct);

    /// <summary>
    /// What the file's entries are against what this computer has (<see cref="TeamLinkMatch"/>). Read from the database only: no command is
    /// started, no address is called and no credential store is read.
    /// </summary>
    public Task<IReadOnlyList<LinkMatchResult>> ImportLinkMatchesAsync(ImportPreview preview, CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<LinkMatchResult>>(() =>
        {
            if (preview.Links.Count == 0) return [];
            using var c = Storage.Db.OpenReadOnly(_store.ConnectionString);
            return TeamLinkMatch.Match(preview.Links, TeamLinks.Candidates(c), preview.LinksOld);
        }, ct);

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
    /// <c>teams.readyKeepValue</c>: the person says the value that is here for the Connection <paramref name="name"/> is right, so the item a move left
    /// for it is taken off the list. Refused with <c>no_such_item</c> (nothing is listed for it) or <c>no_value</c> (no value is here to keep). It does not
    /// confirm the Connection: a later move still leaves its secret to the person.
    /// </summary>
    public Task ReadyKeepValueAsync(long teamId, string name, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var item = ReadyChecklist.StoredConfirm(teamId, name) ?? throw new BusRefusal("no_such_item", "the Ready box has nothing to keep for this Connection");
            ConnectionState state;
            try { state = ReadyChecklist.Probe.ConnectionStateOf(teamId, item.Name, item.NamedFields); }
            catch (Exception e) when (TeamReadyChecklist.StoreFailed(e)) { throw new BusRefusal("no_value", "this computer cannot say whether a value is here: try again"); }
            if (state != ConnectionState.Ready) throw new BusRefusal("no_value", $"there is no value here for {item.Name}: enter it first");
            ReadyChecklist.RemoveConfirm(teamId, item.Name);
        }, ct);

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
    private PackageNeeds? CheckArrival(string file, bool goAheadAnyway, ImportLinking? linking = null)
    {
        ValidateLinks(file, linking);
        if (DependencyProbe is not { } probe) return null;
        PackageNeeds needs;
        try { needs = TeamPackageImport.NeedsOfFile(file); }
        catch (PackageRefusal) { return null; }
        if (goAheadAnyway) return needs;
        var result = WithoutLinkedConnections(TeamDependencyCheck.ForArrival(needs.Needs, probe, needs.Repos), file, linking);
        if (!result.Ready) throw new BusRefusal(TeamDependencyCheck.MissingCode, TeamDependencyCheck.MissingText(result));
        return needs;
    }

    /// <summary>
    /// Writes the "Ready on this computer" checklist of a team that just arrived here: from the package's needs, and the
    /// secrets the import reports to set again (with their kind), and only while they are not working here. A failure is logged; the import stands.
    /// </summary>
    private IReadOnlyList<string> WriteArrivalChecklist(ImportResult result, PackageNeeds? needs, bool asCopy = false, string? file = null, ImportLinking? linking = null, bool creating = false)
    {
        var probe = DependencyProbe;
        var checks = needs is not null && probe is not null;
        var notes = new List<string>();
        if (!checks && linking is null && file is null) return notes;
        try
        {
            var items = new List<ReadyItem>();
            IReadOnlyList<LinkEntryData> entries = [];
            var old = true;
            (IReadOnlyList<LinkEntryData> Entries, bool Old) fileLinks = file is null ? ([], true) : TeamPackageImport.LinksOfFile(file);
            if (linking is not null && file is not null) (entries, old) = fileLinks;
            var states = new Dictionary<string, string>(StringComparer.Ordinal);
            List<string> replaced = [];
            if (checks)
            {
                items.AddRange(TeamReadyChecklist.Items(needs!.Needs, probe!, result.TeamId, result.Secrets.SetAgainItems));
                // A copy does not share the original's links: each integration the original is offered to and the copy is not is listed. A file
                // with links lists each entry once (below), so this comparison is for an older file.
                if (asCopy && (linking is null || old) && needs.TeamUid is { } original)
                    items.AddRange(TeamReadyChecklist.NotLinkedItems(_store.ConnectionString, original, result.TeamId));
            }
            // The choices are linked now that the team is committed; what is left for later or fails is listed with its entry.
            if (linking is not null)
            {
                var outcome = LinkAfterImport(result, entries, old, linking);
                items.AddRange(outcome.Items);
                notes.AddRange(outcome.Notes);
                states = outcome.States;
                replaced = outcome.Replaced;
            }
            // The import restored no allowed action: each one that no open item holds and no link took is said to be not restored.
            // A move that creates writes the rules of the entries it made or reused itself, and says what happened to them: nothing is "not restored" here.
            if (file is not null && !creating) notes.AddRange(RulesNotRestored(TeamPackageImport.ApprovalsOfFile(file), fileLinks.Entries, states));
            if (checks || items.Count > 0) ReadyChecklist.Write(result.TeamId, items);
            // The links were made before the list was written, so what they replaced is taken off it now.
            foreach (var name in replaced) ReadyChecklist.ForgetReplacedConnection(result.TeamId, name);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log($"team {result.Name}: the Ready on this computer checklist was not written: {e.Message}");
        }
        return notes;
    }
}
