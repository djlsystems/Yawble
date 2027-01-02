using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Provenance;

/// <summary>
/// Every call that changes something, from the window or a cloud viewer (0015_provenance.sql audit_log): who, how,
/// which call, what it was about, and whether it worked. Calls that only read are left out (the screens poll several
/// every second). Only identifying parameters are kept: never a key, a token, a message or keystrokes.
/// </summary>
public sealed class AuditLog(string connectionString, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The parameters that say what a call was about; every other parameter is left out.</summary>
    private static readonly string[] TargetKeys =
        ["team", "teamId", "member", "memberId", "name", "id", "card", "item", "lane", "deliverable", "conversationId", "trigger", "cli", "mode", "country",
         "planId", "planStep", "planTool", "planTarget", "agreedAt"];

    private static readonly HashSet<string> ReadVerbs = new(StringComparer.Ordinal)
    {
        "list", "get", "status", "card", "messages", "decisions", "overview", "agents", "detect", "read", "preview", "attach",
        "banner", "input", "resize", "previewLoosen", "getInfo", "getAvailableBackends", "getPlatformSupport", "getState",
        "getGlobal", "getMember", "version",
        // The screens' polls and lookups: what is waiting, the Monitor's steps, deliverables, settings shown, catalogs.
        "asks", "steps", "deliverables", "item", "connectionAttention", "connections", "versionStatus", "models", "repos",
        "mcpList", "apiList", "apiPeek", "emailList", "checklist", "discoverStatus", "watches", "approvals", "env", "quiet", "runs", "runRecords",
        "history", "check", "commandLine", "testSessions", "actionStatus", "backups", "doctor", "keepDaily", "restoreStatus",
        "defaultModels", "sources", "query", "values", "retention", "prunePreview", "who", "catalog",
        // The team's network allow list as shown (its Remove, policy.removeTeamHost, is audited).
        "teamHosts",
        // The team's folder list as shown (policy.addTeamFolder and policy.removeTeamFolder are audited).
        "teamFolders",
        // The policy editors' host check (FloorRules.HostProblem for each entry typed).
        "checkHosts",
        // The organization's computer policy as applied (policy.view).
        "view",
        // Settings > Teams and Settings > Concierge as saved (teams.defaults, concierge.defaults); setDefaults and generateNames are audited.
        "defaults",
        // A team skill's kept versions (skills.versions) and Team settings' "Lessons" line (teams.lessons); skills.restore is audited.
        "versions", "lessons", "conciergeLessons",
        // The Concierge's kept notes versions and one version's text (Settings > Concierge); concierge.notesRestore is audited.
        "notesVersions", "notesVersion",
    };

    /// <summary>Calls that read a setting, or set it when they carry its value: by method, the field that sets it.</summary>
    private static readonly Dictionary<string, string> GetOrSet = new(StringComparer.Ordinal)
    {
        ["teams.push"] = "on", ["teams.syncToBase"] = "on",
        // { teamId } reads the team's deliverableExpiryDays, { teamId, days } sets it.
        ["teams.deliverableExpiry"] = "days",
        // { teamId } reads "Allow localhost (macOS)", { teamId, on } sets it.
        ["teams.localhost"] = "on",
        // { teamId } reads "Allow new hiring", { teamId, on } sets it.
        ["teams.allowHiring"] = "on",
        // { teamId } reads "Read the web", { teamId, on, confirm? } sets it.
        ["teams.readWeb"] = "on",
        // { teamId, name } shows what an entry's Always allow would cover, { teamId, name, on, key? } turns it on or off.
        ["tasks.alwaysAllow"] = "on",
    };

    /// <summary>A call that only reads: not audited. A get-or-set call reads when it carries no value to set.</summary>
    public static bool IsReadOnly(string method, JsonObject? parameters) =>
        GetOrSet.TryGetValue(method, out var key) ? parameters?[key] is null : IsReadOnly(method);

    /// <summary>
    /// Calls that only read although their last word is not a read verb. Every call the core answers is either a read
    /// (here or by <see cref="ReadVerbs"/>) or a change listed in AuditClassificationTests: a new call must be put in
    /// one or the other, so a screen's poll can never fill the audit again.
    /// </summary>
    private static readonly HashSet<string> ReadMethods = new(StringComparer.Ordinal)
    {
        // Settings > Health's last run as kept (running the checks, ops.doctor, is a read too).
        "ops.doctorLast",
        // Update automatically's status as polled, and the window's input report (kept in memory, sent while the person works).
        "updates.autoStatus", "updates.windowInput",
        // Needs you's old questions (closing one as obsolete, bus.closeObsolete, is audited).
        "bus.oldDecisions",
        // The bell notifications the person dismissed (dismissing one, alerts.dismiss, is audited).
        "alerts.dismissed",
        // Rate and usage holds as shown (Resume, bus.usageHoldResume, is audited).
        "bus.usageHolds",
        // The kernel memory watchdog's status, polled (Run anyway, ops.kernelMemoryOverride, is audited).
        "ops.kernelMemory",
        // The Monitor's wall and its code map, each polled about once a second.
        "monitor.snapshot", "monitor.codeEvents",
        // The Monitor's Read the web lines (polled) and the sites a team read (adding and removing a passthrough host are audited).
        "monitor.readWeb", "teams.readWebSites",
        // A team's drain as polled (starting, cancelling and stopping its work are audited).
        "teams.drainStatus", "teams.packageProgress", "teams.backgroundOps",
        // The size an export of a team would have, read from the disk (the export dialog asks when it opens).
        "teams.exportEstimate",
        // Team Settings > Data's measure of a team's rows and files (the clean-up, teams.dataCleanup, is audited).
        "teams.dataDiagnostics", "teams.dataCleanupStatus",
        // The Teams list's tile size as kept (app.setTeamTiles is audited).
        "app.teamTiles",
        // The Teams page's view (tiles or details) as kept (app.setTeamsView is audited).
        "app.teamsView",
        // The Teams page's table sort as kept (app.setTeamsSort is audited).
        "app.teamsSort",
        // The member list's view (tiles or details) as kept (app.setMembersView is audited).
        "app.membersView",
        // The member list's table sort as kept (app.setMembersSort is audited).
        "app.membersSort",
        "app.needsYou",
        // What the open deliverables need from the person, polled beside app.needsYou.
        "needs.outlook",
        // Needs you's release setup checklists, polled (Check again and the checkout update are audited).
        "teams.releaseChecklists",
        // The Team page's bottleneck banner, polled beside teams.agents.
        "teams.bottleneck",
        // Each going run's processes and memory, polled (stopping a run, runs.stop, is audited).
        "runs.processes",
        // The Yawble Cloud rate-limit wait, polled.
        "runs.cloudPace",
        // The Logs dialog's live tail, started and stopped as the dialog opens and closes (locally or from the cloud).
        "logs.tail", "logs.untail",
        // The cloud's org summary: one snapshot, and the push started and stopped with a viewer's page.
        "org.summary", "org.summary.watch", "org.summary.unwatch",
        // Integrations read-outs: recent calls and task runs, a pasted MCP config parsed, the configs found on this
        // computer, and a server's tools listed (a check that saves nothing).
        "integrations.calls", "integrations.taskRuns", "integrations.mcpParse", "integrations.mcpImportScan", "integrations.mcpCheck",
        // A host run's live view, polled while it is open (stopping a run, tasks.stop, is audited).
        "tasks.run", "hostTasks.runReport",
        // The Test runs list: the records of runs that ended, read only.
        "tasks.testRuns",
        // A mailbox's send policy for a team as shown (integrations.emailPolicySet is audited).
        "integrations.emailPolicy",
        // The names a team move changed (integrations.aliasRemove is audited).
        "integrations.aliases",
        // The guided setup's look at which file a name would start, and at one entry here: nothing starts, nothing is written.
        "integrations.setupLook", "integrations.linkTarget",
        // Which model a member's run would use, and whether an agent CLI has a newer version (installing one is audited).
        "agents.resolveModel", "agents.checkForUpdates",
        // The built-in agents that are not offered, with the words to show (agentProfiles.changeBase is audited).
        "agents.notOffered",
        // The tidy plan (what Tidy would do; doing it is audited).
        "git.tidyPlan",
        // The backups of restarted branches as listed (starting again, putting back and deleting are audited).
        "git.branchBackups",
        // A web link only reads the repository's refs. The commit view reads a commit and a file's diff.
        "git.webLink", "git.commitShow", "git.commitDiff",
        // Resolving a batch of hex words to commits only reads.
        "git.commitsResolve",
        // The commits behind a count and the Merge / Delete previews change nothing.
        "git.commitRange", "git.mergePreview", "git.mergeDiff", "git.deletePreview",
        // The Deliverables page's list of every team's deliverables, and one deliverable in full.
        "deliverables.list", "deliverables.get",
        // Work statistics over the same filter (counts and times per period).
        "stats.workSeries",
        // A team's hire list as Team settings > Hiring shows it (teams.setHireList is audited).
        "teams.hireList",
        // The names a team needs re-entered on another computer (Team settings > Secrets this team uses): never a value.
        "teams.secretsManifest",
        // The "Ready on this computer" checklist, checked again on each read; the person changes nothing with it.
        "teams.readyChecklist",
        // The key codes of team moves that wait to be compared, polled (the person's answer, teams.moveKeyAnswer, is audited, without the code).
        "teams.moveKeyPending",
        // This computer's move ID and the computers it compared codes with, as Cloud Link shows them (teams.movePeerForget is audited).
        "teams.movePeers",
        // What removing the entries a team move made would do, for its confirmation (teams.moveRemoveCreated is audited).
        "teams.moveRemovePreview",
        // The Connections and integrations an export of a team would describe (names, addresses and notes with every secret left out); nothing is written.
        "teams.exportLinks",
        // What Make main would change (teams.makeMain is audited).
        "teams.makeMainPreview",
        // Team keys as shown, the suggestion for a new team's name and the one-time notice (teams.setKey and
        // teams.dismissKeyNotice are audited).
        "teams.keys", "teams.suggestKey", "teams.checkBranchName", "teams.keyNotice", "teams.keyClashes",
        // Opening and closing the read-only Code view change nothing (a download is recorded).
        "code.open", "code.close",
        // Settings > Scripts read-out (tellOtherTeams, runLimit); scripts.setAppSettings is audited.
        "scripts.appSettings",
        // One script run in full, the starters a new script is made from, and a script's saved version read out as one file.
        "scripts.runGet", "scripts.starters", "scripts.integrations", "scripts.export",
        // The Managers' proposals of scripts that wait for the person (answering one is recorded).
        "scripts.proposals",
        // A script's working files as the editor writes them while the person types: nothing runs them until scripts.save,
        // which is recorded (as are a run from the editor, a restore and a delete).
        "scripts.write", "scripts.renameFile", "scripts.deleteFile", "scripts.newFolder",
        // The pieces of a file on its way in: the call the file is for (docs.upload, a message with images) is recorded.
        "uploads.begin", "uploads.chunk", "uploads.cancel",
        // One of a backlog item's attached files, read to show or save it (attaching and removing one are recorded).
        "backlog.attachment",
        // A script's chat with its code concierge (a message to it, a stop, an undo and its agent are recorded).
        "scripts.codeChat",
        // A script's Explain words as they are kept (asking for them to be written again, scripts.explainRefresh, is recorded).
        "scripts.explain",
        // A script's breakpoints as the person clicks them, where a Debug run is paused, and what the person does in a
        // paused run (a step, an expression, a value opened): the Debug run's start and its stop are recorded.
        // The built-in certificate-check hosts (a fixed list, Settings > Network).
        "network.certCheckHosts",
        // The Cloud Link's enrolled devices and the requests waiting, as Settings shows them (approving, denying,
        // removing and the access and mode settings are recorded).
        "link.devices",
        // The org key this computer trusts, the setting and the actions asking, as Settings shows them (trusting a key,
        // the notice's OK, the setting and an answer are recorded).
        "link.orgActions",
        "scripts.breakpoints", "scripts.breakpointsSet", "scripts.debugState", "scripts.debugCommand", "scripts.debugEvaluate", "scripts.debugProperties",
    };

    /// <summary>Calls that change something although their last word is a read verb (terminal.attach reads, backlog.attach adds a file).</summary>
    private static readonly HashSet<string> ChangeMethods = new(StringComparer.Ordinal) { "backlog.attach" };

    /// <summary>A call that only reads, by its name alone.</summary>
    public static bool IsReadOnly(string method)
    {
        var dot = method.LastIndexOf('.');
        var verb = dot < 0 ? method : method[(dot + 1)..];
        if (ChangeMethods.Contains(method)) return false;
        return ReadVerbs.Contains(verb) || ReadMethods.Contains(method) || method.StartsWith("git.status", StringComparison.Ordinal);
    }

    /// <summary>What a call was about, from its identifying parameters only ("team=web member=DeveloperPriya").</summary>
    public static string? Target(JsonObject? parameters)
    {
        if (parameters is null) return null;
        var parts = new List<string>();
        foreach (var key in TargetKeys)
        {
            if (parameters[key] is JsonValue v && v.ToString() is { Length: > 0 } s)
                parts.Add($"{key}={(s.Length > 80 ? s[..80] + "\u2026" : s)}");
        }
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    /// <summary>
    /// The names a call's ids stand for, appended to its target so the row stays readable after a delete:
    /// teamId= gets " team=&lt;Team&gt;", memberId= gets " member=&lt;Team&gt;/&lt;Name&gt;", and a per-member action
    /// addressed by its own id (a trigger, an asked tool call, a network or host tool ask) gets " memberId=… member=…".
    /// Read before the call runs (a delete removes what it names); null when there is nothing to add or nothing found.
    /// </summary>
    public string? Names(string method, JsonObject? parameters)
    {
        if (parameters is null || IsReadOnly(method, parameters)) return null;
        var hasTeam = Text(parameters, "team") is not null;
        var hasMember = Text(parameters, "member") is not null;
        var teamId = Id(parameters, "teamId");
        var memberId = Id(parameters, "memberId");
        var ownerSql = memberId is null && !hasMember && Id(parameters, "id") is not null ? OwnerSql(method) : null;
        if ((teamId is null || hasTeam) && (memberId is null || hasMember) && ownerSql is null) return null;
        try
        {
            using var c = Storage.Db.OpenLog(connectionString);
            var parts = new List<string>();
            if (teamId is not null && !hasTeam && Scalar(c, "SELECT name FROM teams WHERE id = $id;", teamId.Value) is { } team)
                parts.Add("team=" + team);
            if (memberId is not null && !hasMember
                && Scalar(c, "SELECT tm.name || '/' || m.name FROM members m JOIN teams tm ON tm.id = m.team_id WHERE m.id = $id;", memberId.Value) is { } key)
                parts.Add("member=" + key);
            if (ownerSql is not null && Scalar(c, ownerSql, Id(parameters, "id")!.Value) is { } owner)
            {
                var id = Scalar(c, "SELECT m.id FROM members m JOIN teams tm ON tm.id = m.team_id WHERE tm.name || '/' || m.name = $id COLLATE NOCASE;", owner);
                parts.Add((id is null ? "" : $"memberId={id} ") + "member=" + owner);
            }
            return parts.Count == 0 ? null : string.Join(' ', parts);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    /// <summary>The member ("Team/Name") a per-member action's own id belongs to, by method; null: the id is not a member's thing.</summary>
    private static string? OwnerSql(string method) => method switch
    {
        _ when method.StartsWith("triggers.", StringComparison.Ordinal) =>
            "SELECT tm.name || '/' || m.name FROM triggers g JOIN members m ON m.id = g.member_id JOIN teams tm ON tm.id = m.team_id WHERE g.id = $id;",
        "integrations.approve" or "integrations.decline" => "SELECT member FROM integration_asks WHERE id = $id;",
        "network.answer" => "SELECT member FROM network_asks WHERE id = $id;",
        "folder.answer" => "SELECT member FROM folder_asks WHERE id = $id;",
        _ when method.StartsWith("tools.", StringComparison.Ordinal) => "SELECT member FROM tool_asks WHERE id = $id;",
        _ => null,
    };

    private static string? Scalar(SqliteConnection c, string sql, object id) => c.ScalarString(sql, ("$id", id));

    private static string? Text(JsonObject p, string key) => p[key] is JsonValue v && v.ToString() is { Length: > 0 } s ? s : null;

    private static long? Id(JsonObject p, string key) =>
        p[key] is JsonValue v && long.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>
    /// A target's key=value pairs (the keys of <see cref="TargetKeys"/>, the names appended at write time among them). A
    /// value runs to the next " key=", so a team name may hold spaces; the first of a key repeated wins.
    /// </summary>
    public static Dictionary<string, string> ParseTarget(string? target)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(target)) return found;
        var starts = new List<(int At, string Key)>();
        foreach (var key in TargetKeys)
        {
            var probe = key + "=";
            for (var i = target.IndexOf(probe, StringComparison.Ordinal); i >= 0; i = target.IndexOf(probe, i + 1, StringComparison.Ordinal))
                if (i == 0 || target[i - 1] == ' ') starts.Add((i, key));
        }
        starts.Sort((a, b) => a.At.CompareTo(b.At));
        for (var n = 0; n < starts.Count; n++)
        {
            var (at, key) = starts[n];
            var end = n + 1 < starts.Count ? starts[n + 1].At - 1 : target.Length;
            if (end < at + key.Length + 1) continue;
            found.TryAdd(key, target[(at + key.Length + 1)..end]);
        }
        return found;
    }

    /// <summary>The activity log's key of an audit row about no team and no member: team empty, member "app".</summary>
    public const string AppKey = "/app";

    /// <summary>
    /// Who an audit row is about, as the activity log keys it: "Team/Name" for a member; "Team/&lt;Team&gt;" for a
    /// team; "/app" for neither. <paramref name="joinedMember"/> and <paramref name="joinedTeam"/>: what the target's
    /// memberId= and teamId= name today (null when gone); else the names written into the target. An id whose name is
    /// lost (a row written before names were kept, about something deleted since): null.
    /// </summary>
    public static string? WhoOf(string? target, string? method, string? joinedMember, string? joinedTeam)
    {
        if (joinedMember is not null) return joinedMember;
        var t = ParseTarget(target);
        var team = joinedTeam
            ?? (t.TryGetValue("team", out var named) && named.Length > 0 ? named : null)
            ?? (method == "teams.create" && t.TryGetValue("name", out var created) && created.Length > 0 ? created : null);
        if (t.TryGetValue("member", out var member) && member.Length > 0)
        {
            if (member.Contains('/')) return member;
            if (team is not null) return team + "/" + member;
        }
        if (t.ContainsKey("memberId")) return null;
        if (team is not null) return $"{team}/<{team}>";
        return t.ContainsKey("teamId") ? null : AppKey;
    }

    /// <summary>
    /// The outcome of a call that worked: "done", and for a team delete that deleted scripts too, how many and which (what
    /// the call asked for is not enough: a script another team uses stays).
    /// </summary>
    public static string Done(string method, JsonNode? answer) =>
        method == "teams.delete" && answer?["scriptsDeleted"] is JsonArray { Count: > 0 } scripts
            ? $"done; {scripts.Count} {(scripts.Count == 1 ? "script" : "scripts")} deleted: {string.Join(", ", scripts.Select(s => s?.ToString()))}"
            : "done";

    public void Record(Actor actor, string method, JsonObject? parameters, string outcome, string? names = null)
    {
        if (IsReadOnly(method, parameters)) return;
        names ??= Names(method, parameters);
        var target = Target(parameters);
        if (names is not null) target = target is null ? names : target + " " + names;
        try
        {
            using var c = Storage.Db.OpenLog(connectionString);
            c.Exec("INSERT INTO audit_log (at, via, user_name, client, method, target, outcome) VALUES ($at, $via, $user, $client, $method, $target, $outcome);",
                ("$at", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)),
                ("$via", actor.Via),
                ("$user", actor.User),
                ("$client", actor.Client),
                ("$method", method),
                ("$target", target),
                ("$outcome", outcome.Length > 300 ? outcome[..300] : outcome));
        }
        catch (SqliteException)
        {
            // The audit is a record, not a gate: a write that fails never fails the call it describes.
        }
    }

    public sealed record Row(string At, string Via, string? User, string Method, string? Target, string Outcome, string? Client = null);

    public IReadOnlyList<Row> Recent(int limit = 100)
    {
        using var c = Storage.Db.OpenLog(connectionString);
        using var cmd = c.Command("SELECT at, via, user_name, method, target, outcome, client FROM audit_log ORDER BY id DESC LIMIT $n;", ("$n", limit));
        using var r = cmd.ExecuteReader();
        var rows = new List<Row>();
        while (r.Read())
            rows.Add(new Row(r.GetString(0), r.GetString(1), r.StringOrNull(2), r.GetString(3), r.StringOrNull(4), r.GetString(5), r.StringOrNull(6)));
        return rows;
    }
}
