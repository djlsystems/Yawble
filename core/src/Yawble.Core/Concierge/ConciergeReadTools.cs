using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Ipc;
using static Yawble.Core.Ipc.ToolDefinition;

namespace Yawble.Core.Concierge;

/// <summary>One repository the Concierge may look at: where it is, its base branch, and the member clones of it.</summary>
public sealed record GitRepoTarget(string Team, string Repo, string Path, string BaseBranch, IReadOnlyList<GitCloneTarget> Clones);

/// <summary>One member's clone of a repository (it may not exist yet).</summary>
public sealed record GitCloneTarget(string Member, string Path);

/// <summary>
/// The Concierge's read tools: backlog, board, system status, git state per team, a team's committed code, connections, usage.
/// They only read, so they never need approval; every answer is scrubbed of anything that looks like a secret before it
/// leaves (a Connection's value is never read in the first place). A check that could not run is said, not skipped.
/// Served by <see cref="ConciergeTools"/>, which hands them every call whose name is in <see cref="Names"/>.
/// </summary>
public sealed class ConciergeReadTools(
    BusEngine bus,
    Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui,
    string? connectionString = null,
    Func<string?, CancellationToken, Task<IReadOnlyList<GitRepoTarget>>>? gitTargets = null,
    HostGit? git = null,
    Func<GitRepoTarget, CancellationToken, Task<IReadOnlyDictionary<string, string>?>>? openPrs = null,
    TimeProvider? clock = null,
    bool remote = true,
    bool? actsRemote = null,
    bool companion = false)
{
    // companion: the caller is a client the person paired on this computer (the companion). It stays remote in every other
    // way, but system_status shows it the Cloud Link's state in named fields. A real Cloud Link caller never sets it.
    // remote: whether this turn's message came from anywhere but the app's window on this computer. Not said means remote:
    // the reads keep to what RemoteAccess shows a Cloud Link viewer. actsRemote (else remote): whether backup_now is refused,
    // as the turn's other actions are (a Cloud Link turn from a viewer with full access acts as the window's).

    /// <summary>The read tools a turn from the Cloud Link may not use (they change something, or say what stays on the computer).</summary>
    public static readonly IReadOnlyList<string> LocalOnly = ["backup_now"];

    public static readonly IReadOnlyList<string> Names =
        ["backlog_list", "backlog_item", "board_list", "board_card", "system_status", NeedsYou, RestartCheck, "team_git", "git_tidy_plan", BranchBackups, "git_merge_preview", "integrations_status", "usage", "doctor", "backup_now",
         "skills_list", "skills_get", .. ConciergeCodeTools.Names];

    public static bool Handles(string name) => Names.Contains(name);

    /// <summary>"Is it safe to restart?": the host runs and agent runs a restart, update or quit would stop.</summary>
    public const string RestartCheck = "restart_check";

    /// <summary>"What is in the bell, and why?": every item the bell shows, with why it needs the person and what resolves it.</summary>
    public const string NeedsYou = "needs_you";

    /// <summary>The backups git_branch_restart (and git_branch_restore) made, with their size and what may be done with each.</summary>
    public const string BranchBackups = "git_branch_backups";

    private readonly HostGit? _git = git ?? bus.Repos?.Git;
    private readonly Func<string?, CancellationToken, Task<IReadOnlyList<GitRepoTarget>>> _targets = gitTargets ?? ((team, ct) => TargetsFromAsync(bus, team, ct));

    public async Task<string> CallAsync(string name, JsonObject args, CancellationToken ct)
    {
        if ((actsRemote ?? remote) && LocalOnly.Contains(name)) throw new ArgumentException(ConciergeActions.RemoteRefusal(name));
        await TeamNames.NameUidAsync(bus, args, ct); // a team named by its uid is the team by that name
        var text = name switch
        {
            "backlog_list" => await BacklogListAsync(new RpcArgs(args).Flag("archived", fromText: true), ct),
            "backlog_item" => await BacklogItemAsync(Required(args, "item"), ct),
            "board_list" => await BoardListAsync(Optional(args, "team"), ct),
            "board_card" => await BoardCardAsync(Required(args, "card"), ct),
            "system_status" => await SystemStatusAsync(ct),
            NeedsYou => await NeedsYouAsync(ct),
            RestartCheck => await RestartCheckAsync(ct),
            "team_git" => await TeamGitAsync(Optional(args, "team"), ct),
            "git_tidy_plan" => await TidyPlanAsync(Optional(args, "team"), ct),
            BranchBackups => await BranchBackupsAsync(Required(args, "team"), ct),
            "git_merge_preview" => await MergePreviewAsync(Required(args, "team"), Optional(args, "repo"), ct),
            "integrations_status" => await IntegrationsAsync(ct),
            "usage" => await UsageAsync(Optional(args, "team"), Int(args, "days") ?? 7, ct),
            "doctor" => await DoctorAsync(ct),
            "backup_now" => await BackupNowAsync(ct),
            "skills_list" => SkillsList(),
            "skills_get" => SkillGet(Required(args, "name")),
            _ when ConciergeCodeTools.Names.Contains(name) => await CodeAsync(name, args, ct),
            _ => throw new ArgumentException($"unknown tool: {name}"),
        };
        return Scrub(text);
    }

    // ------------------------------------------------------------------------------------------------ skills

    /// <summary>The skills offered to the Concierge: the built-ins that name it, and the person's global ones that do.</summary>
    private IReadOnlyList<Skills.Skill> ConciergeSkills() => connectionString is null
        ? Skills.SkillCatalog.BuiltInsForConcierge()
        : new Skills.SkillCatalog(connectionString).OfferedToConcierge();

    private string SkillsList()
    {
        var skills = ConciergeSkills();
        if (skills.Count == 0) return "No skills are offered to you.";
        var sb = new StringBuilder("Skills you can load with skills_get (load one before the work it describes):\n");
        foreach (var s in skills) sb.AppendLine($"- {s.Name}: {s.Description}{(s.Kind == Skills.SkillKinds.Custom ? " (the person's own)" : "")}");
        return sb.ToString().TrimEnd();
    }

    private string SkillGet(string name)
    {
        var wanted = name.Trim();
        var skills = ConciergeSkills();
        var skill = skills.FirstOrDefault(s => string.Equals(s.Name, wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"no skill named '{wanted}' is offered to you. Offered: {(skills.Count == 0 ? "none" : string.Join(", ", skills.Select(s => s.Name)))}");
        return skill.Body;
    }

    // ------------------------------------------------------------------------------------------------ needs_you

    /// <summary>
    /// Every item the bell shows now, from app.overview itself (one source, no second list): kind, id, fingerprint, team, title,
    /// time, the deliverable, card and request it names, whether it is dismissed, and per kind why it needs the person and what resolves it.
    /// Dismissed items (alerts.dismissed) are listed after, marked dismissed.
    /// </summary>
    private async Task<string> NeedsYouAsync(CancellationToken ct)
    {
        JsonObject? overview;
        try { overview = await ui("app.overview", null, ct) as JsonObject; }
        catch (Ipc.RpcException e) { throw new ArgumentException($"the bell is not available from here ({e.Message}); check not run."); }
        var all = (overview?["alerts"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var alerts = all.Where(a => !(a["info"] is JsonValue i && i.TryGetValue<bool>(out var isInfo) && isInfo)).ToList();
        var notices = all.Except(alerts).ToList();
        JsonArray? kept = null;
        try { kept = await ui("alerts.dismissed", null, ct) as JsonArray; }
        catch (Ipc.RpcException) { /* said below */ }
        var counted = overview?["needsYou"] is JsonValue c && c.TryGetValue<int>(out var n) ? n : alerts.Count;
        var sb = new StringBuilder($"Needs you: {counted} counted, {alerts.Count} listed in the bell (newest first, at most 50). Same list as app.overview.\n");
        // One id form: a team by its uid, a deliverable and a question by their identifiers (the bell's own whole numbers are turned).
        var keys = await bus.TeamKeysForScreenAsync(ct);
        foreach (var a in alerts)
        {
            var kind = S(a, "kind");
            var id = NeedsYouIds.Show(kind, S(a, "id"), S(a, "teamId") is { Length: > 0 } alertUid ? alertUid : null, keys);
            var guide = NeedsYouGuide.For(kind);
            sb.Append($"- [{kind}] {S(a, "title")} | team: {(S(a, "team") is { Length: > 0 } t ? t : "none")}{(S(a, "teamId") is { Length: > 0 } tid ? $" (uid {tid})" : "")} | at {ConciergeTime.Text(S(a, "at"))} | id: {(id.Length > 0 ? id : "none")} | fingerprint: {Clip(S(a, "fingerprint"), 160)} | dismissed: no");
            foreach (var (label, value) in NamedIds(kind, id, S(a, "fingerprint"))) sb.Append($" | {label}: {value}");
            sb.AppendLine();
            sb.AppendLine($"    why it needs the person: {guide.Why}");
            sb.AppendLine($"    what resolves it: {guide.Resolves}");
            // An entry that folds several requests still names each, so each can be explained and answered.
            foreach (var ask in (a["asks"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var askKind = S(ask, "kind");
                var askId = NeedsYouIds.Show(askKind, S(ask, "id"), S(a, "teamId") is { Length: > 0 } askUid ? askUid : null, keys);
                sb.AppendLine($"    - [{askKind}] {S(ask, "title")} | request: {(askId.Length > 0 ? askId : "none (reply to the blocked deliverable)")} | at {ConciergeTime.Text(S(ask, "at"))}");
                sb.AppendLine($"      what resolves it: {NeedsYouGuide.For(askKind).Resolves}");
            }
        }
        if (alerts.Count == 0) sb.AppendLine(notices.Count == 0 ? "Nothing is listed in the bell." : "No ask is listed in the bell.");
        if (counted > alerts.Count)
            sb.AppendLine($"{counted - alerts.Count} more are counted but have no bell row here (failing health checks: use doctor; connections to reconnect: {S(overview, "needsReconnect")}; or past the 50 listed).");
        // What happened and needs no answer: not counted above; alert_dismiss removes one for good.
        var noticeCount = overview?["notifications"] is JsonValue nc && nc.TryGetValue<int>(out var nn) ? nn : notices.Count;
        sb.AppendLine($"Notifications (nothing to answer): {noticeCount}");
        foreach (var a in notices)
        {
            var kind = S(a, "kind");
            sb.AppendLine($"- [{kind}] {S(a, "title")} | outcome: {S(a, "outcome")} | team: {(S(a, "team") is { Length: > 0 } t ? t : "none")} | at {ConciergeTime.Text(S(a, "at"))} | id: {S(a, "id")} | fingerprint: {Clip(S(a, "fingerprint"), 160)} | dismissed: no");
            sb.AppendLine($"    {NeedsYouGuide.For(kind).Why}");
        }
        await SecretBranchesOfEveryTeamAsync(sb, ct);
        if (kept is null) sb.AppendLine("Dismissed items: could not be read from here (check not run).");
        else
        {
            var dismissed = kept.OfType<JsonObject>().ToList();
            sb.AppendLine(dismissed.Count == 0 ? "Dismissed items: none." : "Dismissed items (hidden in the bell until their fingerprint changes; dismissing is not answering):");
            foreach (var d in dismissed)
            {
                var shown = NeedsYouIds.Show(S(d, "kind"), S(d, "id"), null, keys);
                sb.AppendLine($"- [{S(d, "kind")}] id: {shown} | fingerprint: {Clip(S(d, "fingerprint"), 160)} | dismissed: yes{string.Concat(NamedIds(S(d, "kind"), shown, S(d, "fingerprint")).Select(x => $" | {x.Label}: {x.Value}"))}");
            }
        }
        sb.AppendLine("This is the state as of this call; check the live state of what an item names before acting, and say so if it has moved on.");
        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------------------------------------ branches held by a secret

    /// <summary>A branch origin still refuses because of a secret in one of its commits. <c>Member</c>: whose working branch it is, null for the team's.</summary>
    private sealed record SecretBranch(string Repo, string Branch, string? Member, DateTimeOffset At);

    /// <summary>How many of a team's newest push reports are looked through: a branch that is still refused is in the newest one that says anything.</summary>
    private const int PushReportsRead = 50;

    /// <summary>
    /// The team's branches origin refused because of a secret in a commit, and that still hold it. The refusal is read where it
    /// is kept, in the messages of the runs that ended (their push report); the newest report that settles a branch counts, so one
    /// that was pushed, or refused for another reason, is not here. Then the repository is asked: a branch whose named commit is
    /// gone (started again), or is on origin or in the base branch, is not here either.
    /// </summary>
    private async Task<IReadOnlyList<SecretBranch>> SecretBranchesAsync(TeamSummary team, CancellationToken ct)
    {
        if (connectionString is null || _git is null || bus.Repos is not { } repos) return [];
        var refused = new List<(PushRefusal.SecretRefusal Refusal, DateTimeOffset At)>();
        var settled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (payload, at) in PushReports(connectionString, team.Id))
        {
            if (JsonNode.Parse(payload) is not JsonObject root || root["run"]?["push"] is not JsonObject push) continue;
            List<string> Names(string key) => [.. (push[key] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>()];
            var result = S(push, "result");
            var branches = Names("branches");
            settled.UnionWith(result == nameof(TeamPublishResult.Published) ? branches : Names("published"));
            foreach (var r in PushRefusal.SecretRefusals(S(push, "reason"), branches))
                if (settled.Add(r.Repo is null ? r.Branch : $"{r.Repo}: {r.Branch}")) refused.Add((r, at));
            // A failed push also lists branches it never tried: those are left to an older report.
            if (result == nameof(TeamPublishResult.Rejected)) settled.UnionWith(branches);
        }
        var held = new List<SecretBranch>();
        foreach (var (r, at) in refused)
        {
            var extra = r.Repo is null ? null : repos.ExtrasOf(team.Id).FirstOrDefault(e => string.Equals(e.Name, r.Repo, StringComparison.OrdinalIgnoreCase));
            var main = r.Repo is null ? repos.RepoOf(team.Id) : null;
            if ((extra?.Path ?? main?.Path) is not { } path || (extra?.BaseBranch ?? main?.BaseBranch) is not { } baseBranch || !Directory.Exists(path)) continue;
            // Its restart began and is not finished: nothing to start again.
            if (repos.UnfinishedRestartOfBranch(team.Id, r.Branch) is not null) continue;
            if (!await HoldsItAsync(path, "refs/heads/" + r.Branch, baseBranch, r.Commits, ct)) continue;
            var member = repos.RepoUsers(path).FirstOrDefault(u => u.TeamId == team.Id && string.Equals(u.Branch, r.Branch, StringComparison.Ordinal))?.Member;
            held.Add(new SecretBranch(r.Repo ?? TeamRepos.MainRepoName, r.Branch, member, at));
        }
        return held;
    }

    /// <summary>Whether the branch holds one of the named commits (any commit, when none was named) that neither origin nor the base branch has.</summary>
    private async Task<bool> HoldsItAsync(string path, string branch, string baseBranch, IReadOnlyList<string> commits, CancellationToken ct)
    {
        if ((await Git(path, ["rev-parse", "--verify", "-q", branch], ct)).ExitCode != 0) return false;
        string[] elsewhere = (await Git(path, ["rev-parse", "--verify", "-q", "refs/heads/" + baseBranch], ct)).ExitCode == 0
            ? ["--not", "--remotes=origin", "refs/heads/" + baseBranch] : ["--not", "--remotes=origin"];
        foreach (var tip in commits.Count == 0 ? [branch] : commits)
        {
            if (commits.Count > 0 && (await Git(path, ["merge-base", "--is-ancestor", tip, branch], ct)).ExitCode != 0) continue;
            var own = await Git(path, ["rev-list", "--count", tip, .. elsewhere], ct);
            if (own.ExitCode == 0 && own.Stdout.Trim() != "0") return true;
        }
        return false;
    }

    /// <summary>The push reports of the team's ended runs, newest first (the run's details in agent.completed and agent.failed).</summary>
    private static List<(string Payload, DateTimeOffset At)> PushReports(string connectionString, long teamId)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.Command($"SELECT payload, occurred_at FROM messages WHERE team_id = $t AND type IN ($done, $failed) AND json_valid(payload) " +
                                  $"AND instr(payload, '\"{TeamRepoRunner.PushDetail}\"') > 0 AND json_extract(payload, '$.run.{TeamRepoRunner.PushDetail}.result') IS NOT NULL " +
                                  $"ORDER BY number DESC LIMIT {PushReportsRead};",
            ("$t", teamId), ("$done", MessageTypes.Completed), ("$failed", MessageTypes.Failed));
        using var r = cmd.ExecuteReader();
        var list = new List<(string, DateTimeOffset)>();
        while (r.Read()) list.Add((r.GetString(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        return list;
    }

    /// <summary>One such branch as needs_you and git_tidy_plan name it, with the call that starts it again (a member's branch only).</summary>
    private static string SecretBranchLine(string team, SecretBranch b) =>
        $"{b.Branch} in {b.Repo}: origin refused it at {UtcText(b.At)} because a commit holds something shaped like a secret; " +
        (b.Member is null ? $"it is no member's working branch, so {ConciergeActions.RestartTool} does not apply to it: the person must sort out that commit"
            : $"{ConciergeActions.RestartTool} (team {team}, repo {b.Repo}, member {b.Member}) starts it again from the base branch and keeps a backup, when the person asks");

    private async Task SecretBranchesOfEveryTeamAsync(StringBuilder sb, CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var t in await bus.TeamsAsync(ct))
        {
            try { lines.AddRange((await SecretBranchesAsync(t, ct)).Select(b => $"- {t.Name}: {SecretBranchLine(t.Name, b)}")); }
            catch (Exception e) when (e is GitException or IOException or SqliteException or JsonException) { lines.Add($"- {t.Name}: check not run: {e.Message}"); }
        }
        if (lines.Count == 0) return;
        sb.AppendLine("Branches origin refuses because of a secret in an old commit (not in the bell, not counted above):");
        foreach (var line in lines) sb.AppendLine(line);
        sb.AppendLine($"    why it needs the person: {NeedsYouGuide.SecretInBranch.Why}");
        sb.AppendLine($"    what resolves it: {NeedsYouGuide.SecretInBranch.Resolves}");
    }

    /// <summary>The deliverable, card and request ids an alert's id and fingerprint carry, by kind.</summary>
    private static IEnumerable<(string Label, string Value)> NamedIds(string kind, string id, string fingerprint)
    {
        switch (kind)
        {
            case "question" or "program" or "approval" or "host" or "tool" or "folder" when id.Length > 0:
                yield return ("request", id);
                break;
            case "stalled" or "approval-list" when id.Split('/') is [var team, var deliverable]:
                yield return ("team uid", team);
                yield return ("deliverable", deliverable);
                break;
            case "card" when id.Split('/') is [_, var del]:
                yield return ("deliverable", del);
                // The cards left out, by identifier when the deliverable's own is (ENG-D41: its team's key is ENG).
                if (fingerprint.Length > 0)
                    yield return ("cards", Teams.Ident.Read(del) is { Key: { } cardKey }
                        ? string.Join(",", fingerprint.Split(',').Select(n => long.TryParse(n, out var cardNumber) ? Teams.Ident.Format(cardKey, Teams.IdentKind.Card, cardNumber) : n))
                        : fingerprint);
                break;
            case "release" when id.Split('/') is [var rt, var platform]:
                yield return ("team uid", rt);
                yield return ("platform", platform);
                break;
        }
    }

    // ------------------------------------------------------------------------------------------------ doctor and backups

    private async Task<string> DoctorAsync(CancellationToken ct)
    {
        JsonObject? r;
        try { r = await ui("ops.doctor", null, ct) as JsonObject; }
        catch (Ipc.RpcException e) { throw new ArgumentException($"the health check is not available from here ({e.Message}); check not run."); }
        var checks = (r?["checks"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        // Over the Cloud Link, the Connections and Cloud Link checks (names, accounts) stay on the computer, as in RemoteAccess.
        var held = remote ? checks.RemoveAll(c => S(c, "id") is "connections" or "cloudLink") : 0;
        if (checks.Count == 0) return "The health check returned nothing (check not run).";
        var sb = new StringBuilder("App health (the same list as Settings > Health):\n");
        foreach (var c in checks)
        {
            sb.Append($"- {S(c, "title")}: {S(c, "status").ToUpperInvariant()}: {S(c, "detail")}");
            var fixes = (c["fixes"] as JsonArray ?? []).OfType<JsonObject>().Where(f => S(f, "label").Length > 0).Select(f => $"{S(f, "label")} [fix id {S(f, "id")}]").ToList();
            if (fixes.Count > 0) sb.Append($" (fixes: {string.Join("; ", fixes)}; run one with doctor_fix when the person asks, or they use Settings > Health)");
            sb.AppendLine();
        }
        if (held > 0) sb.AppendLine("- Connections and Cloud Link checks: only on the computer itself (not shown over the Cloud Link).");
        var bad = checks.Count(c => S(c, "status") == "fail");
        var warn = checks.Count(c => S(c, "status") == "warn");
        sb.AppendLine(bad + warn == 0 ? "Everything is OK." : $"{bad} failing, {warn} warning. Offer the one fix that matters most (doctor_fix runs it when the person asks).");
        return sb.ToString().TrimEnd();
    }

    private async Task<string> BackupNowAsync(CancellationToken ct)
    {
        try
        {
            var b = await ui("ops.backupNow", null, ct) as JsonObject;
            return b is null ? "The backup did not report anything (check not run)." : $"Backed up: {S(b, "name")} ({S(b, "size")} bytes, {ConciergeTime.Text(S(b, "time"))}). Restoring is only for the person, in Settings > General.";
        }
        catch (Ipc.RpcException e) { throw new ArgumentException($"the backup was not made: {e.Message}"); }
    }

    // ------------------------------------------------------------------------------------------------ backlog

    // board.* and backlog.* take the one routed path (ConciergeService.Route), like the action tools.
    private async Task<JsonNode?> BoardCall(string method, JsonObject p, CancellationToken ct)
    {
        try { return await ui(method, p, ct); }
        catch (Ipc.RpcException e) when (e.Code is "not_ready" or "unknown_method")
        { throw new ArgumentException("the board is not running in this app, so there is no backlog to read"); }
    }

    private async Task<string> BacklogListAsync(bool archived, CancellationToken ct)
    {
        var items = (await BoardCall("backlog.list", new JsonObject { ["archived"] = archived }, ct) as JsonArray ?? []).OfType<JsonObject>().ToList();
        var scope = await ConciergeScope.LineAsync(ui, ct) + "\n";
        if (items.Count == 0) return scope + (archived ? "The archive is empty." : "The backlog is empty.");
        var sb = new StringBuilder(scope + (archived ? "Archived backlog items:\n" : "Backlog (live items):\n"));
        foreach (var i in items)
        {
            sb.Append($"- {S(i, "label")} [{S(i, "state")}] [{S(i, "type")}] {S(i, "title")}");
            if (S(i, "team") is { Length: > 0 } meant) sb.Append($" (meant for {meant})");
            if (S(i, "dispatchedTeam") is { Length: > 0 } sent)
                sb.Append($"; dispatched to {sent} (deliverable {S(i, "dispatchedDeliverable")}){(S(i, "dispatchedAt") is { Length: > 0 } sentAt ? $" on {ConciergeTime.Text(sentAt)}" : "")}{(i["inFlight"]?.GetValue<bool>() == true ? ", in flight" : "")}, {S(i, "dispatchCount")} time(s)");
            if (CompletionText(i) is { Length: > 0 } done) sb.Append("; " + done);
            if (archived && S(i, "archivedAt") is { Length: > 0 } at) sb.Append($"; archived {ConciergeTime.Text(at)}");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<string> BacklogItemAsync(string item, CancellationToken ct)
    {
        var id = BoardStore.ItemId(item.Trim()) ?? (long.TryParse(item.Trim(), out var n) ? n : throw new ArgumentException($"'{item}' is not a backlog item; use its label, e.g. B006"));
        JsonObject o;
        try
        {
            o = await BoardCall("backlog.item", new JsonObject { ["id"] = id }, ct) as JsonObject ?? throw new ArgumentException($"there is no item {item}");
        }
        catch (Ipc.RpcException e)
        {
            // No item has the number now, but one may have had it before an import.
            if (e.Code == "no_such_item" && await ItemsOnceNumberedAsync(id, ct) is { } had) return $"{e.Message}. {had}";
            throw new ArgumentException(e.Message);
        }
        var sb = new StringBuilder();
        if (await ItemsOnceNumberedAsync(id, ct) is { } also) sb.AppendLine($"Note: {also}").AppendLine();
        sb.AppendLine($"{S(o, "label")} [{S(o, "state")}] [{S(o, "type")}] {S(o, "title")}");
        foreach (var w in (o["was"] as JsonArray ?? []).OfType<JsonObject>())
            sb.AppendLine($"Was {S(w, "label")} before the import{(S(w, "importedAt") is { Length: > 0 } imported ? $" of {ConciergeTime.Text(imported)}" : "")}");
        if (S(o, "team") is { Length: > 0 } meant) sb.AppendLine($"Meant for: {meant}");
        if (S(o, "archivedAt") is { Length: > 0 } arch) sb.AppendLine($"Archived: {ConciergeTime.Text(arch)}");
        sb.AppendLine($"Created {ConciergeTime.Text(S(o, "createdAt"))}, updated {ConciergeTime.Text(S(o, "updatedAt"))}");
        if (S(o, "dispatchedAt") is { Length: > 0 } lastSent) sb.AppendLine($"Last dispatched {ConciergeTime.Text(lastSent)}");
        sb.AppendLine(CompletionText(o) is { Length: > 0 } completion ? completion[..1].ToUpperInvariant() + completion[1..] : "No completed deliverable is recorded for it.");
        sb.AppendLine().AppendLine(S(o, "body"));
        var notes = (o["oldNumbers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (notes.Count > 0) sb.AppendLine();
        foreach (var note in notes)
            sb.AppendLine($"{S(note, "label")} in this text, from before the import, " +
                          (note["self"]?.GetValue<bool>() == true ? $"is this item ({S(note, "now")})"
                              : S(note, "now") is { Length: > 0 } now ? $"is now {now} {S(note, "title")}"
                              : "was an item that has since been deleted"));
        var dispatches = (o["dispatches"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        sb.AppendLine().AppendLine(dispatches.Count == 0 ? "Never dispatched." : "Dispatch history (oldest first):");
        foreach (var d in dispatches)
        {
            sb.Append($"- {ConciergeTime.Text(S(d, "dispatchedAt"))} to {S(d, "team")}{(d["teamGone"]?.GetValue<bool>() == true ? " (team removed)" : "")}, deliverable {S(d, "deliverable")}");
            if (S(d, "state") is { Length: > 0 } st) sb.Append($" [{st}]");
            sb.Append($"; cards {S(d, "cardsDone")}/{S(d, "cards")} done; {S(d, "runs")} run(s), {S(d, "inputTokens")} input / {S(d, "outputTokens")} output tokens");
            if (S(d, "endedAt") is { Length: > 0 } endedAt)
                sb.Append($"; {S(d, "endedHow")} {ConciergeTime.Text(endedAt)}{(d["reopened"]?.GetValue<bool>() == true ? " (new work since: open again)" : "")}");
            else if (S(d, "ending") is { Length: > 0 } end) sb.Append($"; ended: {end}");
            if (S(d, "dispatchedBy") is { Length: > 0 } by) sb.Append($"; by {by}");
            sb.AppendLine();
        }
        var others = (o["otherDeliverables"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (others.Count > 0)
        {
            sb.AppendLine().AppendLine("Cards of this item under other deliverables:");
            foreach (var d in others)
                sb.AppendLine($"- deliverable {S(d, "deliverable")} of {S(d, "team")}, {S(d, "cards")} card(s); " +
                              (S(d, "endedAt") is { Length: > 0 } at ? $"{S(d, "endedHow")} {ConciergeTime.Text(at)}{(d["reopened"]?.GetValue<bool>() == true ? " (new work since: open again)" : "")}" : "open"));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The items, live or archived, that had this number before an import, each with its team (the same number can have been
    /// an item of two teams); null when none. An item that still has the number is not one of them, and a deleted one is not found.
    /// </summary>
    private async Task<string?> ItemsOnceNumberedAsync(long number, CancellationToken ct)
    {
        var label = BoardStore.Label(number);
        var had = new List<string>();
        foreach (var archived in new[] { false, true })
            foreach (var i in (await BoardCall("backlog.list", new JsonObject { ["archived"] = archived }, ct) as JsonArray ?? []).OfType<JsonObject>())
                if (S(i, "label") != label && (i["was"] as JsonArray ?? []).OfType<JsonObject>().Any(w => S(w, "label") == label))
                    had.Add($"{S(i, "label")} {S(i, "title")} (team {(S(i, "team") is { Length: > 0 } meant ? meant : S(i, "dispatchedTeam") is { Length: > 0 } sent ? sent : "none")}{(archived ? ", archived" : "")})");
        return had.Count == 0 ? null : $"{label} is also an old number from before an import: {string.Join("; ", had)}.";
    }

    /// <summary>When an item completed (and under which deliverable, when that is not one it was dispatched as); newer open work is said; "" for no completion.</summary>
    private static string CompletionText(JsonObject item)
    {
        if (S(item, "completedAt") is not { Length: > 0 } at) return "";
        var under = item["completedElsewhere"]?.GetValue<bool>() == true ? $" under deliverable {S(item, "completedDeliverable")} of {S(item, "completedTeam")}, not the one it was dispatched as" : $" (deliverable {S(item, "completedDeliverable")})";
        var open = S(item, "openWorkDeliverable") is { Length: > 0 } w ? $"; newer work is still open in deliverable {w} of {S(item, "openWorkTeam")}" : "";
        return $"completed {ConciergeTime.Text(at)}{under}{open}";
    }

    // ------------------------------------------------------------------------------------------------ board

    private async Task<string> BoardListAsync(string? team, CancellationToken ct)
    {
        if (team is not null) await TeamNamedAsync(team, ct); // a wrong name is refused with the list of teams
        // The board as the person sees it: the cards they have not cleared, Done capped to its newest; the cleared ones
        // are only counted (board_card reads any card by its number).
        var r = await BoardCall("board.list", new JsonObject { ["team"] = team }, ct) as JsonObject;
        var cards = (r?["cards"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var lanes = (r?["lanes"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var cleared = NumberOf(r, "clearedCount");
        var clearedLine = cleared switch
        {
            0 => null,
            1 => "1 more card was cleared from the board view (Done cards the person hid); it is not listed.",
            _ => $"{cleared} more cards were cleared from the board view (Done cards the person hid); they are not listed.",
        };
        if (cards.Count == 0)
        {
            var none = team is null ? "No team has any cards on the board." : $"{team} has no cards on the board.";
            return clearedLine is null ? none : none + "\n" + clearedLine;
        }
        var doneTotal = NumberOf(r, "doneTotal");
        var sb = new StringBuilder();
        foreach (var lane in lanes)
        {
            var inLane = cards.Where(c => S(c, "lane") == S(lane, "id")).ToList();
            sb.AppendLine(S(lane, "id") == "done" && doneTotal > inLane.Count
                ? $"{S(lane, "label")} ({doneTotal}, the newest {inLane.Count} listed):"
                : $"{S(lane, "label")} ({inLane.Count}):");
            foreach (var c in inLane.OrderBy(c => S(c, "team")).ThenBy(c => ConciergeIds.Number(c["id"]) ?? 0))
            {
                sb.Append($"- card {S(c, "id")} [{S(c, "team")}{(S(c, "member") is { Length: > 0 } m ? "/" + m : "")}] {S(c, "title")} ({StatusText(c)}");
                if (S(c, "item") is { Length: > 0 } item) sb.Append($", from {item}");
                if (c["memberState"] is JsonObject ms) sb.Append($", member {S(ms, "state")}{(S(ms, "attention") is { Length: > 0 } a ? ", " + a : "")}");
                sb.AppendLine(")");
            }
        }
        if (clearedLine is not null) sb.AppendLine(clearedLine);
        return sb.ToString().TrimEnd();
    }

    /// <summary>A card's status as said: what a finished card not in Done waits on (its waiting label), else "status X".</summary>
    private static string StatusText(JsonObject card) =>
        card["waiting"] is JsonObject w && S(w, "label") is { Length: > 0 } label ? label : $"status {S(card, "status")}";

    /// <summary>A whole number field of a core answer; 0 when absent or not a number.</summary>
    private static long NumberOf(JsonObject? o, string key) => o?[key] is JsonValue v && Ipc.RpcArgs.WholeNumber(v, out var n) ? n : 0;

    private async Task<string> BoardCardAsync(string card, CancellationToken ct)
    {
        if (!long.TryParse(card.Trim().TrimStart('#'), out var id)) throw new ArgumentException($"'{card}' is not a card number");
        JsonObject o;
        try
        {
            o = await BoardCall("board.card", new JsonObject { ["id"] = id }, ct) as JsonObject ?? throw new ArgumentException($"there is no card {id}");
        }
        catch (Ipc.RpcException e)
        {
            throw new ArgumentException(e.Message);
        }
        var sb = new StringBuilder();
        sb.AppendLine($"Card {id}: {S(o, "title")}");
        sb.AppendLine($"Team {S(o, "team")}{(S(o, "member") is { Length: > 0 } m ? $", member {m}" : "")}; lane {S(o, "lane")}, {StatusText(o)}" +
                      $"{(S(o, "item") is { Length: > 0 } item ? $"; from backlog {item}" : "")}{(S(o, "deliverable") is { Length: > 0 } w ? $"; deliverable {w}" : "")}");
        sb.AppendLine($"Created {ConciergeTime.Text(S(o, "createdAt"))}, updated {ConciergeTime.Text(S(o, "updatedAt"))}");
        // Its overall time (created to its last Done) and where that time went, as the board shows it.
        if (o["time"] is JsonObject time)
        {
            var overall = time["overallMs"] is JsonValue ms && ms.TryGetValue<long>(out var n) ? n : 0;
            var parts = (time["breakdown"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(b => $"{S(b, "category")} {Board.BoardTimeline.Duration(b["ms"] is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0)}").ToList();
            var open = time["open"] is JsonValue ov && ov.TryGetValue<bool>(out var isOpen) && isOpen;
            sb.AppendLine($"Time: {Board.BoardTimeline.Duration(overall)}{(open ? " so far, open" : $", ended {S(time, "endedHow")} {ConciergeTime.Text(S(time, "endedAt"))}")}" +
                $"; planned {ConciergeTime.Text(S(time, "createdAt"))}{(S(time, "startedAt") is { Length: > 0 } st ? $", started {ConciergeTime.Text(st)}" : ", not started")}" +
                $"{(parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "")}" +
                $"{(time["rebuilt"] is JsonValue rb && rb.TryGetValue<bool>(out var r) && r ? " [rebuilt from history]" : "")}");
        }
        sb.AppendLine().AppendLine(S(o, "body"));
        sb.AppendLine().AppendLine("Trail:");
        foreach (var t in (o["trail"] as JsonArray ?? []).OfType<JsonObject>())
            sb.AppendLine($"  {ConciergeTime.Text(S(t, "at"))} {S(t, "source")} {S(t, "kind")}: {S(t, "text")}");
        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------------------------------------ system

    /// <summary>
    /// restart_check: { safe, hostRuns, agentRuns, says }. Safe only when no host run is running or queued and no agent
    /// runs (a run or an interactive session): a restart, an update or a quit stops a running one and drops a queued one.
    /// </summary>
    internal async Task<string> RestartCheckAsync(CancellationToken ct)
    {
        var now = bus.UtcNow;
        var teams = await bus.TeamsAsync(ct);
        var hostRuns = await bus.HostRunsNowAsync(null, ct);
        var host = new JsonArray();
        foreach (var r in hostRuns)
        {
            var started = Tasks.HostTaskRunText.ParseTime(r.StartedAt);
            host.Add(new JsonObject
            {
                ["runId"] = r.RunId, ["team"] = teams.FirstOrDefault(t => t.Id == r.TeamId)?.Name, ["task"] = r.Task, ["state"] = r.State,
                ["startedAt"] = started?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? r.StartedAt,
                ["elapsed"] = started is { } s ? Tasks.HostTaskRunText.Elapsed(now - s) : null,
                ["values"] = Tasks.HostTaskRpc.ValuesNode(r.Values),
            });
        }
        var agents = new JsonArray();
        foreach (var t in teams)
            foreach (var c in (await bus.AgentCardsAsync(t.Id, ct)).Where(c => c.State == "running"))
                agents.Add(new JsonObject { ["team"] = t.Name, ["member"] = c.Member.Name, ["state"] = c.Interactive ? "session" : "running", ["since"] = c.RunStartedAt });
        var safe = host.Count == 0 && agents.Count == 0;
        var says = safe
            ? "Safe: no host run and no agent run is going; restarting now stops nothing."
            : $"Not safe: restarting now stops {(hostRuns.Count == 0 ? "no host run" : ConciergeTools.HostRunsCount(hostRuns))} and {agents.Count} agent run{(agents.Count == 1 ? "" : "s")}.";
        return new JsonObject { ["safe"] = safe, ["hostRuns"] = host, ["agentRuns"] = agents, ["says"] = says }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private async Task<string> SystemStatusAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        var slots = await bus.RunSlotsAsync(ct);
        sb.AppendLine($"Run slots: {slots.Running} in use of {slots.Limit}{(slots.Scripts > 0 ? $" ({slots.Scripts} by a script's run)" : "")}; {slots.QueuedText}");
        sb.AppendLine($"Heavy-work lease: {await bus.LeaseStatusTextAsync(ct)}");
        sb.AppendLine(await RunProcessesLineAsync(ct));
        sb.AppendLine(await KernelMemoryLineAsync(ct));
        var teams = await bus.TeamsAsync(ct);
        var needsYou = 0;
        var oldQuestions = 0;
        var decisionLines = new List<string>();
        // Programs run on this computer for a team count as its activity: a team with only a host run going is busy.
        var hostRuns = await bus.HostRunsNowAsync(null, ct);
        var now = bus.UtcNow;
        if (hostRuns.Count > 0)
            sb.AppendLine($"Host runs on this computer: {ConciergeTools.HostRunsCount(hostRuns)} (a restart or quit stops a running one; restart_check says whether it is safe).");
        sb.AppendLine(teams.Count == 0 ? "Teams: none." : "Teams:");
        foreach (var t in teams)
        {
            var cards = await bus.AgentCardsAsync(t.Id, ct);
            var running = cards.Where(c => c.State == "running").Select(c => c.Member.Name).ToList();
            var queued = cards.Where(c => c.QueuePosition is not null).Select(c => $"{c.Member.Name} ({c.QueuePosition} of {c.QueueLength}{((c.KernelMemoryHold?.Text ?? c.MemoryWait?.Text) is { } w ? ", " + w : "")})").ToList();
            var mine = hostRuns.Where(r => r.TeamId == t.Id).ToList();
            sb.AppendLine($"- {t.Name}{(t.Paused ? " [paused]" : "")}{(t.Archived ? " [archived]" : "")}: {t.MembersText}; " +
                          $"running: {(running.Count == 0 ? mine.Count > 0 ? "no agent (busy: host run)" : "none" : string.Join(", ", running))}; queued: {(queued.Count == 0 ? "none" : string.Join(", ", queued))}");
            if (mine.Count > 0) sb.AppendLine($"  host runs: {string.Join("; ", await bus.HostRunLinesAsync(mine, ct))}");
            foreach (var c in cards.Where(c => c.State == "idle" && c.WaitingOnHostRun is not null))
                sb.AppendLine($"  {c.Member.Name}: {c.WaitingOnHostRun!.Line(now)}");
            if (bus.Repos is { } repos && await repos.BehindLineAsync(t.Id, t.Name, ct) is { } behind) sb.AppendLine($"  {behind}.");
            foreach (var d in await bus.OpenDecisionsAsync(t.Name, ct))
            {
                needsYou++;
                decisionLines.Add($"- {t.Name}: question {d.Seq} from {(d.Source == MessageTypes.PersonSource ? "the person" : d.Source)}: {Clip(DecisionText(d), 300)}");
            }
            oldQuestions += (await bus.OldDecisionsAsync(t.Name, ct)).Count;
        }
        var asks = bus.Integrations?.PendingCount() ?? 0;
        sb.AppendLine(decisionLines.Count == 0 ? "Open decisions: none." : "Open decisions across teams:");
        foreach (var l in decisionLines) sb.AppendLine(l);
        // Questions left unanswered in deliverables that have ended: not open decisions and not counted as needing the person.
        if (oldQuestions > 0) sb.AppendLine($"Old questions: {oldQuestions} (unanswered in deliverables that have ended; team_status lists them; not counted below).");
        sb.AppendLine($"Tool calls waiting for the person's approval: {asks}.");
        // Hosts agents were refused: the person answers each in Needs you (allow for the agent, the team, everywhere, or deny).
        var hostLines = bus.NetworkAsks?.PendingLines() ?? [];
        sb.AppendLine(hostLines.Count == 0 ? "Network requests (hosts agents were refused): none."
            : $"Network requests waiting for the person ({hostLines.Count}; they are answered in Needs you, in the window or over the Cloud Link, not from here):");
        foreach (var l in hostLines) sb.AppendLine(l);
        // Tools agents asked the person to install (the app's catalog): Install is in Needs you, in the window on this computer only.
        var toolLines = bus.ToolAsks?.PendingLines() ?? [];
        sb.AppendLine(toolLines.Count == 0 ? "Tool requests (tools agents asked the person to install): none."
            : $"Tool requests waiting for the person ({toolLines.Count}; Install is in Needs you in the app's window on this computer, not from here or the Cloud Link):");
        foreach (var l in toolLines) sb.AppendLine(l);
        // Folders agents asked to read or write: answered in Needs you, in the window or over the Cloud Link.
        var folderLines = bus.FolderAsks?.PendingLines() ?? [];
        sb.AppendLine(folderLines.Count == 0 ? "Folder requests (folders agents asked to read or write): none."
            : $"Folder requests waiting for the person ({folderLines.Count}; they are answered in Needs you, in the window or over the Cloud Link, not from here):");
        foreach (var l in folderLines) sb.AppendLine(l);
        // A team whose branch sync needs the person (as Needs you counts it): a member conflict its team is still handling is not one.
        var syncNotes = bus.Repos is { } syncRepos ? await syncRepos.SyncNotesAsync(ct) : [];
        sb.AppendLine(syncNotes.Count == 0 ? "Branch syncs waiting for the person: none."
            : $"Branch syncs waiting for the person ({syncNotes.Count}):");
        foreach (var s in syncNotes) sb.AppendLine($"- {s.Team}: {Clip(s.Note.Replace('\n', ' '), 300)}");
        // Deliverables a Manager or member reported blocked on the person: the bell's "Blocked on you" (Needs you's blocked entries).
        var blocked = bus.BlockedOnPersonNow();
        sb.AppendLine(blocked.Count == 0 ? "Deliverables blocked on the person: none."
            : $"Deliverables blocked on the person ({blocked.Count}; the bell shows each as Blocked on you. The person answers it with Reply in Needs you, " +
              "which tells the Manager in that deliverable; when the ask no longer applies, deliverable_close ends it, when the person asks):");
        foreach (var b in blocked)
            sb.AppendLine($"- {b.Team}: deliverable {b.Deliverable} \"{Clip(b.DeliverableTitle, 120)}\", {b.Member} since {UtcText(b.At)}, " +
                          (b.Sentence is { } sentence ? $"the person must: {Clip(sentence.Replace('\n', ' '), 200)}; " : "") +
                          (b.Closes is { Count: > 0 } closes ? $"asks them to close deliverable {string.Join(", ", closes.Select(c => $"{c.Deliverable} \"{Clip(c.Title, 80)}\""))}; " : "") +
                          $"asks: {Clip(b.Ask.Replace('\n', ' '), 300)}");
        // Deliverables nobody works: the bell's "Stalled deliverable".
        var stalls = bus.StallRaises();
        sb.AppendLine(stalls.Count == 0 ? "Stalled deliverables: none."
            : $"Stalled deliverables ({stalls.Count}; the bell shows each as Stalled deliverable; deliverable_nudge, deliverable_extend or deliverable_close, when the person asks):");
        foreach (var s in stalls)
            sb.AppendLine($"- {s.Team}: deliverable {s.Deliverable} \"{Clip(s.DeliverableTitle is { Length: > 0 } t ? t : s.Title, 120)}\": {s.Why}");
        sb.AppendLine($"Needs the person: {needsYou + asks + hostLines.Count + toolLines.Count + folderLines.Count + syncNotes.Count + blocked.Count + stalls.Count} item(s) " +
                      $"({needsYou} decision(s), {asks} approval(s), {hostLines.Count} network request(s), {toolLines.Count} tool request(s), " +
                      $"{folderLines.Count} folder request(s), {syncNotes.Count} branch sync(s), {blocked.Count} blocked deliverable(s), {stalls.Count} stalled deliverable(s)).");
        sb.AppendLine(await ReleaseLineAsync(ct));
        if (remote && !companion)
        {
            sb.AppendLine("Cloud Link: only on the computer itself (its state is not shown over the Cloud Link).");
            return sb.ToString().TrimEnd();
        }
        try
        {
            var link = await ui("link.status", null, ct) as JsonObject;
            sb.AppendLine(link is null ? "Cloud Link: state not available from here (check not run)."
                : remote ? CompanionLinkLine(link)
                : "Cloud Link: " + string.Join(", ", link.Where(kv => kv.Value is JsonValue && !SecretKey(kv.Key)).Select(kv => $"{kv.Key} {kv.Value}")));
        }
        catch (Exception e) when (e is Ipc.RpcException or ArgumentException)
        {
            sb.AppendLine($"Cloud Link: state not available from here ({e.Message}); check not run.");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>What a note about a release is checked against, said when nothing can say it.</summary>
    private const string ReleaseNoteCaveat = "A \"do this before the release\" note in an old hand-back may be out of date: say so instead of repeating it.";

    /// <summary>
    /// system_status's release line (updates.status, which starts no network check): the version this computer runs, the newest
    /// release seen and when that was checked ("not checked yet" when never). It covers this app only; with no answer it says so.
    /// </summary>
    private async Task<string> ReleaseLineAsync(CancellationToken ct)
    {
        try
        {
            if (await ui("updates.status", null, ct) is not JsonObject u || u["current"] is not JsonValue cur || !cur.TryGetValue<string>(out var current) || string.IsNullOrWhiteSpace(current))
                return $"Release: not available from here (no answer from the update check). {ReleaseNoteCaveat}";
            string? Text(string key) => u[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? Scrub(s) : null;
            var latest = Text("latest");
            var at = Text("checkedAt");
            var seen = latest is null ? "no newer release seen" : $"newest release seen {latest}";
            var newer = u["available"] is JsonValue a && a.TryGetValue<bool>(out var yes) && yes ? " (newer than this computer's)" : "";
            return $"Release: this computer runs {Scrub(current)}; {seen}{newer}; {(at is null ? "not checked yet" : "last checked " + ConciergeTime.Text(at))}. " +
                   $"This is this app only; for any other release, or an older hand-back's note, say it may be out of date.";
        }
        catch (Exception e) when (e is Ipc.RpcException or ArgumentException or InvalidOperationException)
        {
            return $"Release: not available from here ({e.Message}); check not run. {ReleaseNoteCaveat}";
        }
    }

    /// <summary>
    /// The Cloud Link line for a companion client: only the fields named here (state, site, organization, workgroup, computer,
    /// version, who and when, the yawble-agent allowance, signed calls), each through the secret filter and the scrub. Not the
    /// attach code, instance id, pair address or anything else link.status carries.
    /// </summary>
    private static string CompanionLinkLine(JsonObject link)
    {
        string? Text(string key) => link[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? Scrub(s) : null;
        var parts = new List<string> { $"state {Text("state") ?? "unknown"}" };
        void Add(string label, string? value) { if (value is not null) parts.Add($"{label} {value}"); }
        Add("site", Text("url") is { } url ? OriginForDisplay(url) : null);
        Add("organization", Text("org"));
        Add("workgroup", Text("workgroup"));
        Add("computer", Text("machineName"));
        Add("version", Text("appVersion"));
        Add("attached by", Text("attachedBy"));
        Add("attached at", Text("attachedAt"));
        if (link["allows"] is JsonObject allows && allows[Link.LinkSettings.YawbleAgentKey] is JsonValue a && a.TryGetValue<bool>(out var on))
            parts.Add($"yawble-agent {(on ? "allowed" : "not allowed")}");
        Add("signed calls", Text("signing"));
        return "Cloud Link: " + string.Join(", ", parts) + ".";
    }

    /// <summary>
    /// system_status's line on what the going runs use now (runs.processes): per run its processes and committed memory,
    /// "none" when no run is going, and said, not skipped, when it cannot be read.
    /// </summary>
    private async Task<string> RunProcessesLineAsync(CancellationToken ct)
    {
        JsonObject? r;
        try { r = await ui("runs.processes", null, ct) as JsonObject; }
        catch (Exception e) when (e is Ipc.RpcException or ArgumentException or InvalidOperationException)
        {
            return $"Runs' processes and memory: not available from here ({e.Message}); check not run.";
        }
        if (r?["runs"] is not JsonArray runs) return "Runs' processes and memory: not available from here (check not run).";
        if (runs.Count == 0) return "Runs' processes and memory: no run is going.";
        var parts = runs.OfType<JsonObject>().Select(o =>
        {
            var runId = o["runId"] is JsonValue v && (v.TryGetValue<string>(out var id) ? id : v.TryGetValue<long>(out var number) ? number.ToString(CultureInfo.InvariantCulture) : null) is { Length: > 0 } shown ? $" (run {shown})" : "";
            var count = o["processes"]?.GetValue<int>() ?? 0;
            var mb = o["memoryMb"]?.GetValue<double>() ?? 0;
            return $"{S(o, "team")}/{S(o, "member")}{runId}: {count} process{(count == 1 ? "" : "es")}, {mb.ToString("0.#", CultureInfo.InvariantCulture)} MB";
        });
        return $"Runs' processes and memory now: {string.Join("; ", parts)}.";
    }

    /// <summary>
    /// system_status's line on the kernel's paged pool (ops.kernelMemory): its size, its share of RAM and the watchdog's
    /// state; said, not skipped, when it cannot be read.
    /// </summary>
    private async Task<string> KernelMemoryLineAsync(CancellationToken ct)
    {
        JsonObject? r;
        try { r = await ui("ops.kernelMemory", null, ct) as JsonObject; }
        catch (Exception e) when (e is Ipc.RpcException or ArgumentException or InvalidOperationException)
        {
            return $"Kernel memory: not available from here ({e.Message}); check not run.";
        }
        if (r?["state"] is not JsonValue sv || !sv.TryGetValue<string>(out var state)) return "Kernel memory: not available from here (check not run).";
        if (state == Yawble.Core.Ops.KernelMemoryState.NotApplicable) return "Kernel memory: not applicable on this computer.";
        var mb = r["pagedPoolMb"] is JsonValue m && m.TryGetValue<long>(out var v) ? v : 0;
        var pct = r["percentOfRam"] is JsonValue p && p.TryGetValue<int>(out var n) ? n : 0;
        var overrideOn = r["override"] is JsonValue o && o.TryGetValue<bool>(out var b) && b;
        return $"Kernel memory: paged pool {Yawble.Core.Policy.RunMemoryBudget.Gb(mb)} GB ({pct.ToString(CultureInfo.InvariantCulture)}% of RAM), state {state}" +
               (state == Yawble.Core.Ops.KernelMemoryState.Hold ? overrideOn ? " (Run anyway is on)" : " (new runs wait; Run anyway is in Needs you)" : "") + ".";
    }

    // ------------------------------------------------------------------------------------------------ integrations

    private async Task<string> IntegrationsAsync(CancellationToken ct)
    {
        var allTeams = await bus.TeamsAsync(ct);
        // The answer names a team by its uid; the whole number is read too.
        var teams = allTeams.ToDictionary(t => t.Id.ToString(CultureInfo.InvariantCulture), t => t.Name);
        foreach (var t in allTeams.Where(t => t.Uid is { Length: > 0 })) teams[t.Uid!.ToLowerInvariant()] = t.Name;
        string Teams(JsonObject o) =>
            o["all"]?.GetValue<bool>() == true ? "all teams"
            : (o["teams"] as JsonArray ?? []).Select(t => t?.ToString().ToLowerInvariant() is { } k && teams.TryGetValue(k, out var n) ? n : "team " + t).ToList() is { Count: > 0 } l ? string.Join(", ", l) : "no team";
        string Status(JsonObject o) => S(o, "status") is { Length: > 0 } s ? s : "not checked yet";
        // A Connection, an API's or a website's: its name and status only (the list RPCs never read a secret; a masked
        // value is in 'fields[].shown' of integrations.connections, which is never read here).
        string Linked(JsonNode? c) => c is JsonObject o ? $"connection {S(o, "name")} ({Status(o)})" : "no connection";
        var sb = new StringBuilder();

        sb.AppendLine("Model sign-ins (the agents' own accounts; never a value):");
        try
        {
            var c = await ui("credentials.status", null, ct) as JsonObject;
            if (c is null) sb.AppendLine("  not available from here (check not run).");
            else
            {
                sb.AppendLine($"  Claude: {Connected(c["claude"]?["subscription"], "subscription")}; {Connected(c["claude"]?["apiKey"], "API key")}; in use: {S(c["claude"] as JsonObject, "mode")}.");
                sb.AppendLine($"  Grok: {(c["grok"]?["login"]?["signedIn"]?.GetValue<bool>() == true ? "signed in" : "not signed in")}; {Connected(c["grok"]?["apiKey"], "xAI key")}; in use: {S(c["grok"] as JsonObject, "mode")}.");
                sb.AppendLine($"  Stored in: {S(c, "storage")}.");
            }
        }
        catch (Exception e) when (e is Ipc.RpcException or ArgumentException)
        {
            sb.AppendLine($"  not available from here ({e.Message}); check not run.");
        }

        if (bus.Integrations is not { } integrations)
        {
            sb.AppendLine("Connections, APIs, websites, the person's tools and MCP servers: not available from here (check not run).");
            return sb.ToString().TrimEnd();
        }

        async Task<JsonNode?> Read(string method, string what)
        {
            try { return await integrations.DispatchAsync(method, null, ct); }
            catch (Exception e) when (e is Ipc.RpcException or ArgumentException)
            {
                sb.AppendLine($"{what}: not available from here ({e.Message}); check not run.");
                return null;
            }
        }

        // Connections: the shared sign-ins the APIs, websites and MCP servers use. RemoteAccess keeps integrations.connection*
        // from Cloud Link viewers, so over the Cloud Link this section is left out (the API, website and MCP lines below
        // name each one's connection and its status, as integrations.apiList / mcpList show them remotely).
        if (remote)
            sb.AppendLine("Connections: only on the computer itself (not shown over the Cloud Link); the lines below name the connection each uses and its status.");
        else if (await Read("integrations.connections", "Connections") is JsonArray connections)
        {
            sb.AppendLine("Connections (shared sign-ins; never a value):");
            if (connections.Count == 0) sb.AppendLine("  none.");
            foreach (var c in connections.OfType<JsonObject>())
            {
                sb.Append($"  - {S(c, "name")} ({S(c, "kind")}): {Status(c)}");
                if (S(c, "statusReason") is { Length: > 0 } why) sb.Append($" ({why})");
                var used = (c["usedBy"] as JsonArray ?? []).Select(u => u?.ToString() ?? "").Where(u => u.Length > 0).ToList();
                sb.AppendLine(used.Count == 0 ? "; used by nothing" : $"; used by: {string.Join(", ", used)}");
            }
        }

        // APIs and websites share one list (kind http or website). Their addresses are not printed: one may carry a token.
        if (await Read("integrations.apiList", "APIs and websites") is JsonArray apis)
        {
            var http = apis.OfType<JsonObject>().Where(a => S(a, "kind") != "website").ToList();
            var sites = apis.OfType<JsonObject>().Where(a => S(a, "kind") == "website").ToList();
            sb.AppendLine("APIs:");
            if (http.Count == 0) sb.AppendLine("  none.");
            foreach (var a in http)
                sb.AppendLine($"  - {S(a, "name")}{(S(a, "title") is { Length: > 0 } title ? $" (\"{Clip(title, 80)}\")" : "")}: {Status(a)}; {Linked(a["connection"])}; turned on for {Teams(a)}");
            sb.AppendLine("Websites:");
            if (sites.Count == 0) sb.AppendLine("  none.");
            foreach (var w in sites)
                sb.AppendLine($"  - {S(w, "name")}: {Status(w)}; {(w["connection"] is JsonObject ? Linked(w["connection"]).Replace("connection ", "login ", StringComparison.Ordinal) : "public (no login)")}; turned on for {Teams(w)}");
        }

        if (await Read("integrations.list", "The person's tools (gh, az, git, ...)") is { } cli)
        {
            sb.AppendLine("The person's tools (gh, az, git, ...):");
            var list = (cli as JsonObject)?["integrations"] as JsonArray ?? [];
            var shown = 0;
            foreach (var i in list.OfType<JsonObject>().Where(i => i["enabled"]?.GetValue<bool>() == true || S(i, "status") is { Length: > 0 }))
            {
                shown++;
                sb.AppendLine($"  - {S(i, "name")} ({S(i, "label")}): {Status(i)}; turned on for {(i["enabled"]?.GetValue<bool>() == true ? Teams(i) : "no team")}");
            }
            if (shown == 0) sb.AppendLine("  none.");
        }

        if (await Read("integrations.mcpList", "MCP servers") is { } mcp)
        {
            sb.AppendLine("MCP servers:");
            var servers = (mcp as JsonArray ?? (mcp as JsonObject)?["servers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (servers.Count == 0) sb.AppendLine("  none.");
            // The command, its arguments and its address may hold a token, so only the name, status, connection and teams are said.
            foreach (var m in servers)
                sb.AppendLine($"  - {S(m, "name")}: {Status(m)}, {(m["tools"] as JsonArray)?.Count ?? 0} tool(s); " +
                              $"{(m["connection"] is JsonObject ? Linked(m["connection"]) + "; " : "")}turned on for {Teams(m)}");
        }
        sb.AppendLine($"Tool calls waiting for approval: {integrations.PendingCount()}.");
        return sb.ToString().TrimEnd();
    }

    private static string Connected(JsonNode? s, string what) =>
        s?["connected"]?.GetValue<bool>() == true
            ? $"{what} connected{(s["problem"]?.GetValue<string>() is { Length: > 0 } p ? $" (problem: {p})" : "")}{(s["renewSoon"]?.GetValue<bool>() == true ? " (renew soon)" : "")}"
            : $"{what} not connected";

    // ------------------------------------------------------------------------------------------------ usage

    private async Task<string> UsageAsync(string? team, int days, CancellationToken ct)
    {
        if (connectionString is null) throw new ArgumentException("the usage log is not available in this app");
        days = Math.Clamp(days, 1, 365);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var since = now.AddDays(-days).ToString("O", CultureInfo.InvariantCulture);
        var rows = new List<(string Team, string Member, string? Run, string Model, long In, long Out, long CacheRead, bool Unread)>();
        using (var c = Storage.Db.Open(connectionString))
        {
            using var cmd = c.Command("SELECT member, run_key, model, input_tokens, output_tokens, cache_read_tokens FROM usage_events WHERE at >= $since;",
                ("$since", since));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var member = r.IsDBNull(0) ? "(unknown)" : r.GetString(0);
                var slash = member.IndexOf('/');
                rows.Add((slash < 0 ? member : member[..slash], slash < 0 ? member : member[(slash + 1)..], r.StringOrNull(1),
                    r.IsDBNull(2) ? "(unknown model)" : r.GetString(2), r.IsDBNull(3) ? 0 : r.GetInt64(3), r.IsDBNull(4) ? 0 : r.GetInt64(4),
                    r.IsDBNull(5) ? 0 : r.GetInt64(5), r.IsDBNull(3) && r.IsDBNull(4)));
            }
        }
        if (team is not null)
        {
            await TeamNamedAsync(team, ct);
            rows = rows.Where(r => string.Equals(r.Team, team, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var scope = team is null ? "every team" : team;
        if (rows.Count == 0) return $"No model usage recorded for {scope} in the last {days} day(s).";
        var sb = new StringBuilder($"Model usage for {scope}, last {days} day(s) (as the providers reported it):\n");
        foreach (var g in rows.GroupBy(r => r.Team, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"- {g.Key}: {g.Select(r => r.Run).Where(k => k is not null).Distinct().Count()} run(s), {g.Count()} model request(s), " +
                          $"{g.Sum(r => r.In):N0} input, {g.Sum(r => r.Out):N0} output, {g.Sum(r => r.CacheRead):N0} cache-read tokens" +
                          (g.Any(r => r.Unread) ? $"; {g.Count(r => r.Unread)} request(s) had no readable figures" : ""));
            foreach (var m in g.GroupBy(r => r.Member).OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"    {m.Key}: {m.Sum(r => r.In):N0} in / {m.Sum(r => r.Out):N0} out ({string.Join(", ", m.Select(r => r.Model).Distinct())})");
        }
        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------------------------------------ git

    /// <summary>
    /// Put before every git command these tools run: no filesystem monitor, no hooks, no untracked cache, no optional
    /// lock. A repository's own config must not make a read run a program. (HostGit already drops the system and global
    /// config: GIT_CONFIG_NOSYSTEM, GIT_CONFIG_GLOBAL = an empty file.) Member clones are never the repository git runs
    /// in at all: see <see cref="CloneAsync"/>.
    /// </summary>
    public static readonly IReadOnlyList<string> Hardening =
        ["-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"), "-c", "core.untrackedCache=false", "--no-optional-locks"];

    private Task<GitResult> Git(string? path, IEnumerable<string> args, CancellationToken ct) => _git!.TryRunAsync(path, [.. Hardening, .. args], ct);

    private async Task<string> TeamGitAsync(string? team, CancellationToken ct)
    {
        if (team is not null) await TeamNamedAsync(team, ct);
        if (_git is null) throw new ArgumentException("git is not available to the app here, so no repository can be read");
        var targets = await _targets(team, ct);
        if (targets.Count == 0) return team is null ? "No team has a repository yet." : $"{team} has no repository yet (it is made at the team's first run).";
        var sb = new StringBuilder("All counts and remote branches are as of the last fetch: the Concierge never fetches or contacts a remote when it reads.\n");
        var failed = 0;
        foreach (var t in targets)
        {
            sb.AppendLine().AppendLine($"== {t.Team}: {t.Repo} ({t.Path}); base branch {t.BaseBranch}");
            failed += await RepoAsync(sb, t, ct);
        }
        var clones = targets.Any(t => t.Clones.Any(c => Directory.Exists(c.Path)));
        sb.AppendLine().AppendLine(failed > 0 ? $"{failed} check(s) could not run; they are named above."
            : clones ? "Every check ran, apart from uncommitted changes in member clones (never checked: the app does not run git inside an agent's clone)."
            : "Every check ran.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>The classes in the order the tidy plan lists them: what can go, what needs the person, what is kept.</summary>
    private static readonly (string Class, string Heading)[] TidyOrder =
    [
        (TidyClasses.Merged, "merged (deletable)"),
        (TidyClasses.Contained, "contained in the base (deletable, no unmerged_ok needed; the proof follows each)"),
        (TidyClasses.Moved, "moved: the member's clone was reset or rebased (git_branch_realign sets the team's and origin's copy to the clone's)"),
        (TidyClasses.OwnWork, "own work: commits not in the base (needs a look; kept unless the person names it)"),
        (TidyClasses.OriginOnly, "only on origin, not in the base (needs a look)"),
        (TidyClasses.Working, "members' working branches (in use: kept)"),
        (TidyClasses.Scratch, "scratch: only in a member's clone (the member's to delete; the app never changes a clone)"),
    ];

    /// <summary>git_merge_preview: the Git dialog's git.mergePreview text, built by the same function.</summary>
    private async Task<string> MergePreviewAsync(string team, string? repo, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new ArgumentException("this app has no team repositories, so there is nothing to merge");
        var t = await TeamNamedAsync(team, ct);
        try
        {
            return (await repos.GitMergePreviewAsync(t.Id, t.Name, ct, repo)).Text;
        }
        catch (Exception e) when (e is GitException or IOException or InvalidOperationException)
        {
            throw new ArgumentException($"{t.Name}: the merge preview could not be made: {e.Message}");
        }
    }

    /// <summary>git_branch_backups: the Git dialog's list (git.branchBackups), each with its size and whether it may be put back or deleted, and why not.</summary>
    private async Task<string> BranchBackupsAsync(string team, CancellationToken ct)
    {
        var t = await TeamNamedAsync(team, ct);
        JsonObject? answer;
        try { answer = await ui("git.branchBackups", new JsonObject { ["teamId"] = t.Id }, ct) as JsonObject; }
        catch (Ipc.RpcException e) { throw new ArgumentException($"the backups could not be listed: {e.Message}"); }
        if (answer?["backups"] is not JsonArray array) throw new ArgumentException("the backups could not be listed (check not run)");
        var backups = array.OfType<JsonObject>().ToList();
        if (backups.Count == 0) return $"{t.Name} has no backups of restarted branches.";
        static long Bytes(JsonObject b) => b["sizeBytes"] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
        static bool May(JsonObject b, string key) => b[key] is JsonValue v && v.TryGetValue<bool>(out var may) && may;
        var sb = new StringBuilder($"Backups of restarted branches of {t.Name}, newest first: {backups.Count}, {SizeText(backups.Sum(Bytes))} in all. Nothing deletes one by itself.\n");
        foreach (var b in backups)
        {
            var whose = S(b, "member").Length == 0 ? "unknown (its journal cannot be read)" : $"{S(b, "member")}'s {S(b, "branch")} in {S(b, "repo")}, made {ConciergeTime.Text(S(b, "at"))}";
            sb.AppendLine($"- {S(b, "id")}: {whose}; {SizeText(Bytes(b))} in {S(b, "path")} [{S(b, "state")}]{(May(b, "orphan") ? " (its team no longer exists)" : "")}");
            sb.AppendLine($"    put it back ({ConciergeActions.RestoreTool}): {(May(b, "canRestore") ? "yes" : "no")}; delete it ({ConciergeActions.BackupDeleteTool}): {(May(b, "canDelete") ? "yes" : "no")}");
            if (S(b, "whyNot") is { Length: > 0 } why) sb.AppendLine($"    why not: {why}");
            else if (!May(b, "canDelete")) sb.AppendLine("    why not: it is in use, or its folder is a link");
        }
        return sb.ToString().TrimEnd();
    }

    private static string SizeText(long bytes) => bytes >= 1L << 30 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.0} GB")
        : bytes >= 1L << 20 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.0} MB")
        : bytes >= 1L << 10 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.0} KB") : $"{bytes} bytes";

    /// <summary>git_tidy_plan: <see cref="TeamRepos.GitTidyPlanAsync"/> for the team (or every team), as text.</summary>
    private async Task<string> TidyPlanAsync(string? team, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new ArgumentException("this app has no team repositories, so there is nothing to tidy");
        var teams = (await bus.TeamsAsync(ct)).Where(t => team is null || TeamNames.Same(t.Name, team)).ToList();
        if (team is not null && teams.Count == 0) await TeamNamedAsync(team, ct); // the refusal naming the teams
        var sb = new StringBuilder("Tidy plan (nothing was changed; origin as of the last fetch, never contacted; member clones are read from their branches only):\n");
        foreach (var t in teams)
        {
            TeamGitTidyPlan plan;
            try { plan = await repos.GitTidyPlanAsync(t.Id, t.Name, ct); }
            catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                sb.AppendLine().AppendLine($"== {t.Name}: check not run: {e.Message}");
                continue;
            }
            if (plan.Repos.Count == 0) { if (team is not null) sb.AppendLine().AppendLine($"== {t.Name}: no repository yet."); continue; }
            IReadOnlyList<SecretBranch> secrets = [];
            string? secretsNotRead = null;
            try { secrets = await SecretBranchesAsync(t, ct); }
            catch (Exception e) when (e is GitException or IOException or SqliteException or JsonException) { secretsNotRead = e.Message; }
            foreach (var r in plan.Repos)
            {
                sb.AppendLine().AppendLine($"== {t.Name}: {r.Repo} ({r.Path}); base branch {r.BaseBranch}");
                foreach (var note in r.Notes) sb.AppendLine("  check not run: " + note);
                if (secretsNotRead is not null) sb.AppendLine("  check not run: whether origin refuses a branch because of a secret: " + secretsNotRead);
                var held = secrets.Where(s => string.Equals(s.Repo, r.Repo, StringComparison.OrdinalIgnoreCase)).ToList();
                if (held.Count > 0) sb.AppendLine($"  refused by origin because of a secret in an old commit ({held.Count}; each is also in its class below):");
                foreach (var s in held) sb.AppendLine("    - " + SecretBranchLine(t.Name, s));
                if (r.Branches.Count == 0) sb.AppendLine("  no branches besides the base.");
                foreach (var (cls, heading) in TidyOrder)
                {
                    var rows = r.Branches.Where(b => b.Class == cls).ToList();
                    if (rows.Count == 0) continue;
                    sb.AppendLine($"  {heading} ({rows.Count}):");
                    foreach (var b in rows)
                    {
                        var line = new StringBuilder($"    - {b.Name} [{string.Join(", ", b.Where)}]");
                        if (b.Class == TidyClasses.Moved) line.Append($": team {Short(b.TeamSha ?? "?")}, {b.Member}'s clone {Short(b.CloneSha ?? "?")}");
                        if (b.Proof is not null) line.Append($"{(b.Class == TidyClasses.Moved ? "; " : ": ")}{b.Proof}");
                        sb.AppendLine(line.ToString());
                        if (b.Class is TidyClasses.OwnWork or TidyClasses.OriginOnly or TidyClasses.Moved && b.Commits is { Count: > 0 } commits)
                        {
                            foreach (var c in commits.Take(5)) sb.AppendLine($"        {Short(c.Sha)} {Clip(c.Subject, 80)}");
                            if (commits.Count > 5) sb.AppendLine($"        ... and {commits.Count - 5} more");
                        }
                    }
                }
            }
        }
        sb.AppendLine().AppendLine("To delete: git_branches_delete with the merged and contained branches by name (remote=true for those on origin). " +
                                   "To fix a moved one: git_branch_realign with team, repo and member. Both show their exact plan and need the person's yes.");
        return sb.ToString().TrimEnd();
    }

    private async Task<int> RepoAsync(StringBuilder sb, GitRepoTarget t, CancellationToken ct)
    {
        var failed = 0;
        async Task<string?> Out(string path, params string[] args)
        {
            var r = await Git(path, args, ct);
            return r.ExitCode == 0 ? r.Stdout.Trim() : null;
        }
        if (await Out(t.Path, "rev-parse", "--git-dir") is null)
        {
            sb.AppendLine("  check not run: this folder is not a readable git repository.");
            return 1;
        }
        var baseSha = await Out(t.Path, "rev-parse", "--verify", "-q", "refs/heads/" + t.BaseBranch);
        var origin = await Out(t.Path, "config", "--get", "remote.origin.url");
        var originBase = origin is null ? null : await Out(t.Path, "rev-parse", "--verify", "-q", "refs/remotes/origin/" + t.BaseBranch);
        sb.AppendLine($"  {t.BaseBranch}: {(baseSha is null ? "no local branch of that name" : Short(baseSha))}; origin: {(origin is null ? "none (nothing to push to)" : OriginForDisplay(origin))}");
        if (origin is not null)
        {
            if (originBase is null) sb.AppendLine($"  origin has no {t.BaseBranch} branch as of the last fetch.");
            else if (baseSha is not null)
            {
                var ab = await Counts(t.Path, baseSha, originBase);
                sb.AppendLine(ab is null ? "  check not run: could not compare the base branch with origin's."
                    : ab == (0, 0) ? $"  Remote {t.BaseBranch} matches the team's {t.BaseBranch}."
                    : $"  Remote {t.BaseBranch} does NOT match the team's: the team's is {ab.Value.Ahead} ahead and {ab.Value.Behind} behind origin's.");
                if (ab is null) failed++;
            }
        }
        var compare = originBase ?? baseSha;
        var compareName = originBase is not null ? $"origin/{t.BaseBranch}" : t.BaseBranch;

        // Pull requests are a hosting service's, not git's: read for GitHub (gh), GitLab (glab) and Azure DevOps (az repos).
        var host = Yawble.Core.Teams.RepoHost.HostOf(origin);
        var provider = bus.Repos?.HostSettingOf(t.Team, t.Repo)?.Provider ?? Yawble.Core.Teams.RepoProviders.Detect(origin);
        var supported = Yawble.Core.Teams.PullRequestProviders.Supports(provider);
        var cli = Yawble.Core.Teams.PullRequestProviders.CliOf(provider);
        var prs = openPrs is null || !supported ? null : await SafePrs(t, ct);
        sb.AppendLine(origin is null ? "  Pull requests: none (no origin)."
            : host is null && !supported ? "  Pull requests: none (origin is a folder on this computer)."
            : !supported ? $"  Pull requests: not read for {host} (not supported for {(provider == Yawble.Core.Teams.RepoProviderKind.None ? host : Yawble.Core.Teams.RepoProviders.Label(provider))} from here; only GitHub through gh, GitLab through glab and Azure DevOps through az repos)."
            : openPrs is null ? $"  Open pull requests: check not run ({cli} is not available here)."
            : prs is null ? $"  Open pull requests: check not run ({cli} was not found, is not signed in or did not answer)." : $"  Open pull requests: {prs.Count}.");
        if (openPrs is not null && supported && prs is null) failed++;

        var refs = await Out(t.Path, "for-each-ref", "--format=%(refname)%09%(objectname)%09%(committerdate:short)%09%(subject)", "refs/heads", "refs/remotes/origin");
        if (refs is null) { sb.AppendLine("  check not run: could not list branches."); failed++; }
        else
        {
            var lines = refs.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('\t', 4)).Where(p => p.Length == 4).ToList();
            var local = lines.Where(p => p[0].StartsWith("refs/heads/", StringComparison.Ordinal)).ToList();
            var remote = lines.Where(p => p[0].StartsWith("refs/remotes/origin/", StringComparison.Ordinal) && p[0] != "refs/remotes/origin/HEAD").ToList();
            var remoteNames = remote.Select(p => p[0]["refs/remotes/origin/".Length..]).ToHashSet();
            sb.AppendLine($"  Local branches ({local.Count}):");
            foreach (var p in local)
            {
                var b = p[0]["refs/heads/".Length..];
                sb.AppendLine("    " + await BranchLine(t, b, p, compare, compareName, prs, remoteNames.Contains(b) ? null : origin is null ? "no origin" : "local only (not on origin)", ct, () => failed++));
            }
            sb.AppendLine($"  Remote branches on origin ({remote.Count}):");
            foreach (var p in remote)
            {
                var b = p[0]["refs/remotes/origin/".Length..];
                sb.AppendLine("    " + await BranchLine(t, "origin/" + b, p, compare, compareName, prs, null, ct, () => failed++, prKey: b));
            }
        }

        sb.AppendLine("  Member clones (read from their branches only; uncommitted changes are never checked, because that would run git inside the agent's clone):");
        if (t.Clones.Count == 0) sb.AppendLine("    none (no members).");
        foreach (var c in t.Clones) failed += await CloneAsync(sb, t, c, baseSha, ct);
        return failed;

        async Task<(int Ahead, int Behind)?> Counts(string path, string a, string b)
        {
            var r = await Out(path, "rev-list", "--left-right", "--count", $"{a}...{b}");
            var parts = r?.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            return parts is { Length: 2 } && int.TryParse(parts[0], out var x) && int.TryParse(parts[1], out var y) ? (x, y) : null;
        }
    }

    private async Task<string> BranchLine(GitRepoTarget t, string branch, string[] p, string? compare, string compareName, IReadOnlyDictionary<string, string>? prs,
        string? localNote, CancellationToken ct, Action fail, string? prKey = null)
    {
        var sb = new StringBuilder($"{branch}: {Short(p[1])} {p[2]} \"{Clip(p[3], 80)}\"");
        if (compare is null) sb.Append($"; check not run: no {compareName} to compare with");
        else if (p[1] == await Rev(t.Path, compare, ct) && branch != t.BaseBranch && branch != "origin/" + t.BaseBranch) sb.Append($"; same as {compareName}, merged");
        else
        {
            var lr = await Git(t.Path, ["rev-list", "--left-right", "--count", $"{compare}...{p[1]}"], ct);
            var parts = lr.Stdout.Split(['\t', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (lr.ExitCode != 0 || parts.Length != 2) { sb.Append("; check not run: could not compare with " + compareName); fail(); }
            else
            {
                var merged = (await Git(t.Path, ["merge-base", "--is-ancestor", p[1], compare], ct)).ExitCode == 0;
                sb.Append($"; {parts[1]} ahead / {parts[0]} behind {compareName}; {(merged ? "merged" : "NOT merged")}");
            }
        }
        if (localNote is not null) sb.Append("; " + localNote);
        var key = prKey ?? branch;
        if (prs is not null && prs.TryGetValue(key, out var pr)) sb.Append($"; open PR: {pr}");
        return sb.ToString();
    }

    private async Task<string?> Rev(string path, string reference, CancellationToken ct)
    {
        var r = await Git(path, ["rev-parse", "--verify", "-q", reference + "^{commit}"], ct);
        return r.ExitCode == 0 ? r.Stdout.Trim() : null;
    }

    private async Task<IReadOnlyDictionary<string, string>?> SafePrs(GitRepoTarget t, CancellationToken ct)
    {
        try { return await openPrs!(t, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    /// <summary>
    /// One member's clone. The clone (its .git/config, hooks, attributes, info/) is the AGENT's to write, so the host never
    /// runs git with it as the repository: a status, diff or log there could start a program the agent named
    /// (core.fsmonitor, a filter or diff driver, a hook) on the host, outside the sandbox. Instead its HEAD file is read,
    /// and its branches are FETCHED into a scratch bare repository of the host's own (the fetch reads the clone's objects;
    /// it runs none of its config), then counted against the team repository's objects. Uncommitted changes need the
    /// clone's working tree and index read by git, so they are not checked, and the answer says so.
    /// </summary>
    private async Task<int> CloneAsync(StringBuilder sb, GitRepoTarget t, GitCloneTarget c, string? baseSha, CancellationToken ct)
    {
        if (!Directory.Exists(c.Path)) { sb.AppendLine($"    {c.Member}: no clone yet."); return 0; }
        if (TeamRepos.CloneGitDirProblem(c.Path) is { } problem) { sb.AppendLine($"    {c.Member}: check not run: {problem}."); return 1; }
        var gitDir = System.IO.Path.Combine(c.Path, ".git");
        var head = CloneHead.Read(gitDir);
        sb.AppendLine($"    {c.Member}: on {(head is null ? "(unreadable)" : head.Branch ?? $"(detached at {Short(head.Detached!)})")}; uncommitted changes: not checked");
        var scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "yawble-concierge-read-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            async Task<string?> Out(string path, params string[] args)
            {
                var r = await Git(path, args, ct);
                return r.ExitCode == 0 ? r.Stdout.Trim('\r', '\n') : null;
            }
            if (await Out(System.IO.Path.GetTempPath(), "init", "-q", "--bare", scratch) is null)
            {
                sb.AppendLine("      check not run: could not make a scratch repository to read the clone's branches into.");
                return 1;
            }
            // The team repository's objects, read in place, so its branches can be counted against.
            if (await Out(t.Path, "rev-parse", "--path-format=absolute", "--git-common-dir") is { Length: > 0 } common)
                await File.WriteAllTextAsync(System.IO.Path.Combine(scratch, "objects", "info", "alternates"), System.IO.Path.Combine(common, "objects") + "\n", ct);
            if (await Out(scratch, "fetch", "-q", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules", TeamRepos.StrictUploadPack, "--", gitDir, "+refs/heads/*:refs/clone/*") is null)
            {
                sb.AppendLine("      check not run: could not read the clone's branches.");
                return 1;
            }
            var heads = await Out(scratch, "for-each-ref", "--format=%(refname)%09%(objectname)", "refs/clone/");
            if (heads is null) { sb.AppendLine("      check not run: could not list the clone's branches."); return 1; }
            var failed = 0;
            var all = heads.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('\t', 2)).Where(p => p.Length == 2).ToList();
            // The team repository's branches, read once; counts are cached (many branches often share a commit).
            var teamHeads = (await Out(t.Path, "for-each-ref", "--format=%(refname)%09%(objectname)", "refs/heads/") ?? "")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('\t', 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0]["refs/heads/".Length..], p => p[1], StringComparer.Ordinal);
            var counts = new Dictionary<(string, string), string?>();
            foreach (var parts in all.Take(MaxCloneBranches))
            {
                var b = parts[0]["refs/clone/".Length..];
                var teamSha = teamHeads.GetValueOrDefault(b);
                var against = teamSha ?? baseSha;
                var name = $"the team's {(teamSha is not null ? b : t.BaseBranch)}";
                string? n = null;
                if (against is not null && !counts.TryGetValue((parts[1], against), out n))
                    counts[(parts[1], against)] = n = await Out(scratch, "rev-list", "--count", parts[1], "^" + against);
                sb.AppendLine($"      {b}: " + (n is null ? $"unpushed commits: check not run{(against is null ? $" (the team has no {t.BaseBranch})" : "")}"
                    : $"{n} commit(s) not in {name}") + (teamSha is not null ? "" : "; local only (not on the team repository)"));
                if (n is null) failed++;
            }
            if (all.Count > MaxCloneBranches)
                sb.AppendLine($"      only the first {MaxCloneBranches} of {all.Count} branches are listed (the list was cut).");
            return failed;
        }
        finally
        {
            DeleteScratch(scratch);
        }
    }

    /// <summary>At most this many branches of one member clone are listed in team_git (an agent can make any number).</summary>
    public const int MaxCloneBranches = 200;

    private static void DeleteScratch(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            foreach (var f in Ops.FolderWalk.Files(dir)) f.Attributes = FileAttributes.Normal; // git's objects are read-only
            Directory.Delete(dir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a temp folder; the OS cleans it */ }
    }

    /// <summary>The repositories of the team (or every team) from the app's own records: the main repository and each writable extra.</summary>
    public static async Task<IReadOnlyList<GitRepoTarget>> TargetsFromAsync(BusEngine bus, string? team, CancellationToken ct)
    {
        var repos = bus.Repos;
        if (repos is null) return [];
        var list = new List<GitRepoTarget>();
        foreach (var t in (await bus.TeamsAsync(ct)).Where(t => team is null || TeamNames.Same(t.Name, team)))
        {
            var members = (await bus.AgentCardsAsync(t.Id, ct)).Select(c => c.Member.Name).ToList();
            if (repos.RepoOf(t.Id) is { } main)
                list.Add(new GitRepoTarget(t.Name, "main", main.Path, main.BaseBranch, [.. members.Select(m => new GitCloneTarget(m, System.IO.Path.Combine(repos.MemberRoot(t.Name, m), "repo")))]));
            foreach (var e in repos.ExtrasOf(t.Id).Where(e => e.Writable))
                list.Add(new GitRepoTarget(t.Name, e.Name, e.Path, e.BaseBranch, [.. members.Select(m => new GitCloneTarget(m, repos.ExtraClonePath(t.Name, m, e.Name)))]));
        }
        return list;
    }

    // ------------------------------------------------------------------------------------------------ code

    /// <summary>
    /// code_list, code_read and code_search: the team's committed code, read from its repository on the host
    /// (<see cref="ConciergeCodeTools"/>). The repositories are the ones team_git reads and the team's read-only
    /// reference repositories.
    /// </summary>
    private async Task<string> CodeAsync(string name, JsonObject args, CancellationToken ct)
    {
        var a = new RpcArgs(args, ArgErrors.Tool);
        var team = await TeamNamedAsync(a.Text("team"), ct);
        if (_git is null) throw new ArgumentException("git is not available to the app here, so no repository can be read");
        var repos = (await _targets(team.Name, ct)).ToList();
        if (gitTargets is null && bus.Repos is { } teamRepos)
            repos.AddRange(teamRepos.ExtrasOf(team.Id).Where(e => !e.Writable).Select(e => new GitRepoTarget(team.Name, e.Name, e.Path, e.BaseBranch, [])));
        if (repos.Count == 0) throw new ArgumentException($"{team.Name} has no repository yet (it is made at the team's first run).");
        return await new ConciergeCodeTools(_git).CallAsync(name, RepoNamed(repos, a.OptText("repo"), r => r.Repo, team.Name), a, ct);
    }

    /// <summary>
    /// The repository a call names among a team's, the main one when it names none. A name the team does not have is
    /// refused with the names it has; a team with none is refused in words.
    /// </summary>
    public static T RepoNamed<T>(IReadOnlyList<T> repos, string? named, Func<T, string> nameOf, string team)
    {
        if (repos.Count == 0) throw new ArgumentException($"{team} has no repository yet (it is made at the team's first run).");
        var want = named ?? "main";
        foreach (var r in repos)
            if (string.Equals(nameOf(r), want, StringComparison.OrdinalIgnoreCase)) return r;
        throw new ArgumentException($"{team} has no repository '{want}'. It has: {string.Join(", ", repos.Select(nameOf))}");
    }

    // ------------------------------------------------------------------------------------------------ plumbing

    private async Task<TeamSummary> TeamNamedAsync(string name, CancellationToken ct)
    {
        var teams = await bus.TeamsAsync(ct);
        return TeamNames.Find(teams, t => t.Name, name)
               ?? throw new ArgumentException(TeamNames.NotFound(name, teams.Select(t => t.Name)));
    }

    /// <summary>A decision as the Concierge reads it: the summary or question, then the options' labels and replies.
    /// An option with an action is answered by the person in the app (bus.answer optionIndex), never by the Concierge.</summary>
    private static string DecisionText(Message m)
    {
        var ask = Bus.DecisionAsk.Read(m.Payload);
        if (ask.Options is not { Count: > 0 } options) return ask.Headline;
        return ask.Headline + " Options: " + string.Join("; ", options.Select(o =>
            $"\"{o.Label}\" (replies: {o.Reply}{(o.Action is null ? "" : "; changes a setting: the person picks this in the app")})"));
    }

    private static bool SecretKey(string key) =>
        key.Contains("token", StringComparison.OrdinalIgnoreCase) || key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("key", StringComparison.OrdinalIgnoreCase) || key.Contains("password", StringComparison.OrdinalIgnoreCase) || key.Contains("url", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// An origin address as it may be shown: scheme://host[:port]/path only (no user, password, query or fragment), with any
    /// path segment that looks like a credential (it holds ':' or '@', as in /x-access-token:TOKEN@/ or /oauth2:TOKEN/)
    /// replaced by ***. An scp-style address (user@host:path) loses its user. A local path is shown as it is.
    /// </summary>
    public static string OriginForDisplay(string url)
    {
        url = url.Trim();
        static string Segments(string path) => string.Join('/', path.Split('/').Select(seg =>
            Uri.UnescapeDataString(seg) is var d && (d.Contains(':') || d.Contains('@')) ? "***" : seg));
        if (url.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Length > 0)
            return $"{u.Scheme}://{u.Host}{(u.IsDefaultPort || u.Port < 0 ? "" : ":" + u.Port)}{Segments(u.AbsolutePath)}";
        if (url.Contains("://", StringComparison.Ordinal))
            return PersonGitPush.Redact(url.Split('?', '#')[0]); // file:///path and the like
        var scp = System.Text.RegularExpressions.Regex.Match(url, @"^(?:[^@/\s]+@)?([A-Za-z0-9.-]{2,}):(?!//)(.*)$");
        if (scp.Success) return $"{scp.Groups[1].Value}:{Segments(scp.Groups[2].Value.Split('?', '#')[0])}";
        return url;
    }

    /// <summary>Whatever looks like a secret (a token, a bearer header, credentials inside a URL) is replaced before the text leaves.</summary>
    public static string Scrub(string text) => PersonGitPush.Redact(CliRunner.Redact(text));

    private static string Short(string sha) => sha[..Math.Min(12, sha.Length)];

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static string UtcText(DateTimeOffset at) => ConciergeTime.Text(at);

    private static string S(JsonObject? o, string name) =>
        o?[name] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : "";

    private static string Required(JsonObject args, string name) =>
        Optional(args, name) ?? throw new ArgumentException($"'{name}' is required");

    private static string? Optional(JsonObject args, string name) =>
        args[name] is JsonValue v && (v.TryGetValue<string>(out var s) ? s : v.ToString()) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static int? Int(JsonObject args, string name) =>
        args[name] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<string>(out var s) && int.TryParse(s, out var j) ? j : null) : null;

    // ------------------------------------------------------------------------------------------------ definitions

    /// <summary>The tools list with these tools appended.</summary>
    public static JsonArray Append(JsonArray tools)
    {
        foreach (var d in Definitions()) tools.Add(d);
        return tools;
    }

    public static IEnumerable<JsonObject> Definitions()
    {
        yield return Tool("backlog_list", "The person's backlog on this computer (not other computers of the organization): every item with its state, its type (Fix, Feature, ...), the team it is meant for and where it was dispatched. Reads only.",
            ("archived", "boolean", "true for the archive instead of the live items.", false));
        yield return Tool("backlog_item", "One backlog item in full: its spec and its dispatch history (which team, deliverable, cards done, runs and tokens). " +
            "After a team import items have new numbers and older texts keep the old ones: it says what each old number in the text is now, and asked for an old number it names the items that had it, with their teams.",
            ("item", "string", "The item's label, e.g. B006, or the number it had before an import.", true));
        yield return Tool("board_list", "Every team's board cards by lane (or one team's) as the board shows them, with each card's status and its member's state: Done lists its newest cards, and cards the person cleared from the board are only counted.",
            ("team", "string", "Only this team (optional).", false));
        yield return Tool("board_card", "One board card in full: its description and trail.", ("card", "integer", "The card's number.", true));
        yield return Tool("system_status", "The whole system at a glance: run slots (in use, queued, limit), the heavy-work lease (holders, queue), each team's running and queued members, " +
                                           "the host runs (programs run on this computer for a team, running or queued) per team, " +
                                           "open decisions across teams, approvals waiting, deliverables blocked on the person and stalled ones (the bell's Blocked on you and Stalled deliverable), " +
                                           "the Cloud Link state, and the release line (the version this computer runs, the newest release seen and when it was checked; this app only).");
        yield return Tool(NeedsYou, "Every item the bell shows now (the same list as app.overview, newest first): kind, id, fingerprint, team, title, time, the deliverable, card and request it names, whether it is dismissed, " +
                                    "and for each kind a plain sentence on why it needs the person and one on what resolves it. Only asks count as needing the person; notifications that need no answer (a finished export or import) follow in their own section. Dismissed items are listed after. Reads only. " +
                                    "Call it first when asked about a notification; it is the state as of the call, so check the live state of what an item names before acting.");
        yield return Tool(RestartCheck,"Is it safe to restart, update or quit the app now? Answers {safe, hostRuns, agentRuns, says}: the host runs (programs run on this computer for a team) " +
                                        "running or queued and the agent runs going, which a restart would stop. Safe only when both lists are empty. Reads only.");
        yield return Tool("team_git", "Git state per team and writable repository: local and origin branches with last commit, ahead/behind base, merged or not, " +
                                      "open PRs (through gh, when it is signed in on this computer); each member clone's commits not yet in the team repository and its local-only branches; " +
                                      "whether origin's base matches the team's. Uncommitted changes in member clones are NOT checked (that would run git inside an agent's clone); " +
                                      "say so when asked. Complete, and says every check it could not run. Use it to answer 'is everything pushed?'.",
            ("team", "string", "Only this team (optional).", false));
        yield return Tool("git_tidy_plan", "The tidy plan of a team's branches (or every team's): every branch of each writable repository, here, on origin (as of the last fetch) and in member clones, in exactly one class: " +
                                           "merged; contained (not merged, but every commit already has an equivalent in the base, e.g. cherry-picked: the proof is git cherry's answer; deletes like a merged one, no unmerged_ok); " +
                                           "working (a member's working branch, in use: kept); moved (the team's copy has commits the member's clone no longer has: the clone was reset or rebased; git_branch_realign fixes it); " +
                                           "own-work (commits of its own: needs a look); origin-only (only on origin, not in the base); scratch (a member clone's local-only branch). Reads only; use it for 'tidy branches', then in the same turn call git_branches_delete and git_branch_realign without confirm for the lists the person says yes to.",
            ("team", "string", "Only this team (optional).", false));
        yield return Tool(BranchBackups, "The backups of a team's restarted branches (git_branch_restart makes one), newest first: whose branch, when, its size and folder, and whether it can be put back (git_branch_restore) or deleted (git_branch_backup_delete), with the reason when not. " +
                                         "Offer only what the list allows. Reads only.",
            ("team", "string", "The team.", true));
        yield return Tool("git_merge_preview", "What the Git dialog's Merge to main would do for a team now, in the dialog's own words: fast-forward, a merge commit, or a conflict " +
                                               "(nothing changes); the commits that would land and the files they change. Reads only (origin as of the last fetch). " +
                                               "Show it before the person merges; the merge itself is the person's button in the Git dialog.",
            ("team", "string", "The team.", true), ("repo", "string", "Repository name (default main).", false));
        yield return Tool("integrations_status", "What is connected: Connections (name, kind, status, what uses each; never a secret or a masked value), APIs, websites, " +
                                                "MCP servers, the person's tools (gh, az, ...), which teams have each turned on, and the agents' model sign-ins. " +
                                                "Over the Cloud Link, Connections show only name, kind and status.");
        yield return Tool("usage", "Model usage per team and member for a period: runs, requests and tokens, from the usage log.",
            ("team", "string", "Only this team (optional).", false), ("days", "integer", "How many days back (default 7, at most 365).", false));
        yield return Tool("doctor", "The app's health check (the list in Settings > Health): database, disk, sandbox, agent CLIs, Cloud Link, Connections, teams, logs; each OK, warning or failing, with its detail and the fixes it offers. Reads only; doctor_fix runs a fix when the person asks.");
        yield return Tool("backup_now", "Makes a backup of the app's database now (not over the Cloud Link). The person restores in Settings > General; you cannot restore.");
        yield return Tool("skills_list", "The skills you can load: procedures for work you do now and then (e.g. 'scripts': writing, checking, test-running and saving a team's scripts). Reads only.");
        yield return Tool("skills_get", "Loads one skill's text (see skills_list). Load 'scripts' before you write, fix, run or propose a script.",
            ("name", "string", "The skill's name, e.g. scripts.", true));
        foreach (var d in ConciergeCodeTools.Definitions()) yield return d;
    }
}

