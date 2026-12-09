using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

/// <summary>
/// What a person viewing this instance through the Cloud Link may call. The same screens as the desktop window. What
/// only the person at this computer may do unless they allow its group for cloud viewers (<see cref="CloudAllows"/>,
/// Settings > Cloud Link): host terminals and programs, Concierge actions, installs and updates, credentials,
/// connections and sign-ins, backups and restore, logs clean-up, agent terminals and Debug runs. Always on the computer
/// only: the Cloud Link's own settings (link.*) and pairing, approving and revoking yawble-companion clients. A Visitor
/// only reads, whatever is allowed.
/// </summary>
public static class RemoteAccess
{
    private static readonly string[] Allowed =
    [
        .. Ui.UiRpc.Prefixes,
        "core.getInfo", "sandbox.getAvailableBackends", "sandbox.getPlatformSupport", "scheduler.getState",
        "guardrail.", "agents.", "runs.", "concierge.", "board.", "backlog.", "integrations.", "tasks.",
        // A card's or a deliverable's timeline (the cloud's detail dialog).
        "timeline.get",
        "ops.backups",
        // Network asks: listed and answered like the other policy changes (policy. is a screen prefix above).
        "network.",
        // Host tool asks: listed and answered Not now like the network asks; Install under "Installs and updates" (GroupOf).
        // Check again only looks for the program again (it runs no installer): a remote viewer may use it after installing by hand.
        "tools.catalog", "tools.asks", "tools.notNow", "tools.checkAgain", "tools.install",
        // Backups: the list and their settings; making and restoring one under "Backups and restore" (GroupOf).
        "ops.backupNow", "ops.restore", "ops.restoreStatus", "ops.keepDaily", "ops.setKeepDaily",
        // Health, and its fixes under "Installs and updates" (one installs git).
        "ops.doctor", "ops.doctorLast", "ops.doctorFix",
        // The kernel memory watchdog's status, and Run anyway through its hold (a full viewer's, as Needs you offers it).
        "ops.kernelMemory", "ops.kernelMemoryOverride",
        // The Concierge's requests for approval, as the bell lists them; answering them under "Concierge actions" (GroupOf).
        "companion.list", "companion.actionStatus", "companion.decideAction",
        // Folder asks: exactly as the network asks, listed by any viewer and answered by a full one.
        "folder.",
        // Whether git is installed (the banner's text); installing it (git.install) under "Installs and updates".
        "git.check",
        // The Logs dialog (pruning and retention under "Logs clean-up").
        "logs.",
        // Whether an update is available, and checking, downloading and installing it under "Installs and updates".
        "updates.",
        // The read-only code browser (members' clones), unless the person turned it off (Settings > Cloud Link).
        "code.",
        // The agents one can choose (built-in and custom), their change history and an argument check: reads for every viewer.
        // Changing a custom agent under "Host terminals and programs".
        "agentProfiles.",
        // The cloud org dashboard: this computer's summary, and its live changes while a viewer watches.
        "org.",
        // A file sent in pieces, for the calls that take one (docs.upload, a message's images): a full viewer only.
        Uploads.UploadRpc.Prefix,
        // A browser enrolling its device key, and asking where it stands: any viewer, any access (approval is the window's).
        DeviceKeys.EnrollMethod, DeviceKeys.StatusMethod,
    ];

    /// <summary>A viewer who may change things: an Owner or a workgroup Member (the site's "full").</summary>
    public const string Full = "full";

    /// <summary>A viewer who may only look: a workgroup Visitor (the site's "read").</summary>
    public const string Read = "read";

    /// <summary>What a read-only viewer reads when a call would change something.</summary>
    public const string ReadOnlyRefusal = "You have read-only access to this computer (Workgroup Visitor). Ask a Workgroup Member, a Workgroup Owner or an Org Admin for more.";

    /// <summary>What a caller reads when its call does not say "full" or "read".</summary>
    public const string NoAccessRefusal = "This call does not say what access its viewer has (full or read), so the computer refuses it. The cloud site sends it with every call.";

    /// <summary>
    /// A call's access as the site sent it (call["access"]): exactly the text "full" or "read". Missing, or anything else
    /// (other text, another case, a number, a list), is null: the call is refused, never treated as full.
    /// </summary>
    public static string? AccessOf(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var s) ? s switch { Full => Full, Read => Read, _ => null } : null;

    public enum Kind
    {
        /// <summary>Changes nothing: a read-only viewer may call it.</summary>
        Reads,
        /// <summary>Changes something: refused for a read-only viewer.</summary>
        Changes,
        /// <summary>Reads a setting, or sets it when the call carries its value: "on" (teams.push, teams.syncToBase), "days" (teams.deliverableExpiry).</summary>
        ReadsUnlessOn,
    }

    /// <summary>
    /// Every method on the allow list above, read or change, for a read-only viewer (a Visitor). A method missing here
    /// is a change, so a new method is refused for read-only viewers until it is listed as a read. Terminals (attach,
    /// typing, resize, opening and stopping, host and agent) are changes: a read-only terminal view is not offered.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, Kind> Kinds = Table(
        reads:
        [
            // app.teamTiles: the Teams list's tile size as kept (keeping one, app.setTeamTiles, is a change).
            // app.teamsView: the Teams page's view (tiles or details) as kept (keeping one, app.setTeamsView, is a change).
            // app.teamsSort: the Teams page's table sort as kept (keeping one, app.setTeamsSort, is a change).
            "app.overview", "app.version", "app.teamTiles", "app.teamsView", "app.teamsSort", "monitor.snapshot", "monitor.messages", "monitor.message.get", "monitor.steps", "monitor.codeEvents",
            // The Monitor's Read the web lines (one per run and host) and the sites a team read (Team settings > Network).
            "monitor.readWeb", "teams.readWebSites",
            // Needs you's release setup checklists (Check again and the checkout update are changes).
            "teams.releaseChecklists",
            "teams.list", "teams.agents", "teams.bottleneck", "teams.quiet", "teams.env", "teams.approvals", "teams.repos",
            // Make main's preview: what it would change (the switch, teams.makeMain, is a change).
            "teams.makeMainPreview",
            // Settings > Teams and Settings > Concierge as saved (saving them and Generate are changes).
            "teams.defaults", "concierge.defaults",
            // The role catalog and a team's hire list as shown (saving and removing them are changes).
            "roles.list", "teams.hireList",
            "docs.list", "docs.read", "docs.folder",
            "members.get",
            // Needs you's open questions, and its old questions (unanswered in deliverables that have ended).
            "bus.decisions", "bus.oldDecisions", "bus.deliverables",
            // The Deliverables page: every team's deliverables, and one in full (its spec only when the viewer may read the backlog; ShapeResult).
            "deliverables.list", "deliverables.get",
            // Work statistics over deliverables.list's filter: under "Work statistics" (GroupOf), a read group a Visitor may read while it is on.
            "stats.workSeries",
            // The Goals page (saving, deleting and assigning goals are changes).
            "goals.list",
            "policy.getGlobal", "policy.getMember", "policy.previewLoosen", "policy.teamHosts", "policy.checkHosts", "policy.teamFolders",
            "credentials.status",
            "terminal.banner",
            "skills.list",
            // A team skill's versions and Team settings' "Lessons" line (Restore, skills.restore, is a change).
            "skills.versions", "teams.lessons", "skills.conciergeLessons",
            "triggers.list", "triggers.preview",
            "git.status", "git.check", "git.tidyPlan",
            // The web address of a commit, branch, file, compare or pull request (reads only).
            "git.webLink",
            // The commit view: a commit and its file list; a file's diff only while members' code is shown (below).
            "git.commitShow", "git.commitDiff",
            // Which hex words in text are commits (IDs, titles, pushed; no code).
            "git.commitsResolve",
            // The commits behind a count and the Merge / Delete previews; a preview's file diff only while members' code is shown.
            "git.commitRange", "git.mergePreview", "git.deletePreview", "git.mergeDiff",
            "core.getInfo", "sandbox.getAvailableBackends", "sandbox.getPlatformSupport", "scheduler.getState",
            "guardrail.get",
            "agents.detect", "agents.testSessions", "agents.commandLine", "agents.defaultModels", "agents.models", "agents.resolveModel",
            "agents.runRecords", "agents.versionStatus",
            "runs.list",
            // Each going run's processes and memory now (ending a run, runs.stop, is a change).
            "runs.processes",
            // concierge.read only clears the chat's unread marker: opening a chat is a read.
            "concierge.list", "concierge.get", "concierge.read", "concierge.notesVersions", "concierge.notesVersion",
            "board.list", "board.card", "backlog.list", "backlog.item", "backlog.attachment",
            // A card's or a deliverable's timeline (the detail dialog); a Visitor may view it.
            "timeline.get",
            "integrations.list", "integrations.asks", "integrations.calls", "integrations.checklist", "integrations.connectionAttention",
            "integrations.connections", "integrations.discoverStatus", "integrations.mcpList", "integrations.apiList", "integrations.watches",
            "integrations.taskRuns", "integrations.mcpParse", "integrations.emailList", "integrations.emailPolicy",
            "tasks.list", "tasks.asks", "tasks.runs",
            // One host run's live view: its state, the end of its log and the failures it shows (a phone opens it too).
            "tasks.run",
            "ops.backups", "ops.restoreStatus", "ops.keepDaily",
            // Health as Settings shows it, run now or the last run kept (ShapeResult leaves out what stays on the computer).
            "ops.doctor", "ops.doctorLast",
            // The kernel memory watchdog's status (Run anyway, ops.kernelMemoryOverride, is a change).
            "ops.kernelMemory",
            // The Concierge's requests for approval, and how one ended (companion.list shows a cloud viewer only those).
            "companion.list", "companion.actionStatus",
            "network.asks", "network.certCheckHosts",
            "tools.catalog", "tools.asks",
            "folder.asks",
            "logs.query", "logs.sources", "logs.values", "logs.who", "logs.prunePreview",
            // Live logs: watching new entries, and stopping, change nothing.
            "logs.tail", "logs.untail",
            // The org dashboard's summary; watching and unwatching it only start and stop its pushes.
            "org.summary", "org.summary.watch", "org.summary.unwatch",
            "updates.status",
            "code.list", "code.open", "code.read", "code.close", "code.download",
            // Custom agents in every agent picker, their change history, and a check of arguments that saves nothing.
            "agentProfiles.list", "agentProfiles.history", "agentProfiles.check",
            // Scripts: the list, a script's files and versions, runs and their output (changing, saving and running are changes).
            .. Ui.ScriptsRpc.Reads,
            // Enrolling a device key only asks: the key does nothing until the person approves it in the window, so a
            // Visitor's browser may ask too. Listed as reads so every viewer reaches them.
            DeviceKeys.EnrollMethod, DeviceKeys.StatusMethod,
        ],
        // teams.localhost ("Allow localhost (macOS)") and teams.readWeb ("Read the web") are read by any viewer and set only by a full one.
        readsUnlessOn: ["teams.push", "teams.syncToBase", "teams.deliverableExpiry", "teams.localhost", "teams.readWeb"],
        changes:
        [
            // Keeping the Teams list's tile size on this computer (the same for the window and every viewer).
            "app.setTeamTiles",
            // Keeping the Teams page's view (tiles or details) on this computer, likewise.
            "app.setTeamsView",
            // Keeping the Teams page's table sort on this computer, likewise.
            "app.setTeamsSort",
            // The New team dialog's repository checks and suggestions use the person's own git and gh sign-in: a full viewer's.
            "teams.checkRepos",
            "teams.githubRepos",
            "teams.create", "teams.pause", "teams.resume", "teams.archive", "teams.unarchive", "teams.delete", "teams.reset", "teams.setEnv",
            "teams.addApproval", "teams.removeApproval", "teams.addRepo", "teams.removeRepo", "teams.setRepo", "teams.setRepoPullRequests",
            "teams.makeMain",
            // The release setup checklist: Check again asks for the check task as any program is asked for (the person's
            // approval, its rules over the Cloud Link); the script-changed line's action is a fast-forward of the checkout.
            "teams.releaseCheckAgain", "teams.releaseUpdateCheckout",
            // A Read the web passthrough host (a plain tunnel for a client that pins its certificates): added and removed by a full viewer only.
            "teams.addReadWebPassthrough", "teams.removeReadWebPassthrough",
            "teams.setDefaults", "teams.generateNames", "concierge.setDefaults",
            "roles.save", "roles.remove", "teams.setHireList",
            "docs.write", "docs.upload", "docs.mkdir", "docs.rename", "docs.delete", "docs.moveToBacklog",
            "members.add", "members.remove", "members.update",
            "bus.tellManager", "bus.answer", "bus.closeObsolete", "bus.closeDeliverable", "bus.stopDeliverable", "bus.nudgeDeliverable",
            "bus.deliverableExtend",
            "goals.save", "goals.delete", "goals.assign",
            "policy.saveGlobal", "policy.saveOverride", "policy.saveLoosen", "policy.removeTeamHost", "policy.addTeamHost", "policy.addTeamFolder", "policy.removeTeamFolder",
            "credentials.setClaudeSetupToken", "credentials.setAnthropicApiKey", "credentials.setXaiApiKey", "credentials.setYawbleAgentKey", "credentials.remove", "credentials.setMode",
            // Yawble Agent's Yawble Cloud sign-in: under "Credentials, connections and sign-ins" (GroupOf), like the other writes.
            "credentials.startYawbleCloudSignIn", "credentials.cancelYawbleCloudSignIn",
            "hostTerminal.start",
            "terminal.attach", "terminal.input", "terminal.resize", "terminal.openInteractive", "terminal.stop",
            "skills.save", "skills.delete", "skills.restore",
            "triggers.save", "triggers.delete", "triggers.runNow",
            "git.fetch", "git.bringCurrent", "git.merge", "git.sync", "git.askTeam", "git.deleteBranches", "git.branchRealign", "git.install",
            "guardrail.start", "guardrail.stop",
            "agents.test", "agents.stopTest", "agents.setDefaultModel", "agents.checkForUpdates", "agents.install", "agents.update",
            "runs.stop",
            "concierge.send", "concierge.stop", "concierge.rename", "concierge.delete", "concierge.setTeam", "concierge.unwatch", "concierge.setWatch",
            "concierge.notesRestore",
            "board.clearDone", "board.restore", "board.move", "board.edit", "board.comment",
            "backlog.add", "backlog.archive", "backlog.delete", "backlog.dispatch", "backlog.dispatchNew", "backlog.edit", "backlog.move",
            "backlog.position", "backlog.restore", "backlog.attach", "backlog.detach",
            "integrations.apiDeleteRule", "integrations.apiEnable", "integrations.emailSave", "integrations.emailEnable", "integrations.emailRemove", "integrations.emailPolicySet", "integrations.apiRemove", "integrations.apiSave", "integrations.apiPeek", "integrations.approve",
            "integrations.decline", "integrations.connectionRemove", "integrations.connectionSave", "integrations.connectionTest",
            "integrations.deleteRule", "integrations.deleteWatch", "integrations.detect", "integrations.discover", "integrations.discoverCancel",
            "integrations.enable", "integrations.mcpCheck", "integrations.mcpDeleteRule", "integrations.mcpEnable", "integrations.mcpImport",
            "integrations.mcpImportScan", "integrations.mcpRemove", "integrations.mcpSave", "integrations.mcpSaveRule", "integrations.mcpSignIn",
            "integrations.oauthDiscover", "integrations.oauthSignIn", "integrations.openLogin", "integrations.remove", "integrations.runWatch",
            "integrations.saveChecklist", "integrations.saveRule", "integrations.saveWatch", "integrations.websiteSignIn",
            "integrations.websiteSignInDone",
            // A preview evaluates the definition against the checkout: part of editing a task, which a reader cannot save.
            "tasks.preview", "tasks.approve", "tasks.cancel", "tasks.decline", "tasks.delete", "tasks.revoke", "tasks.runNow", "tasks.save",
            // Stopping a running host run (its process tree is killed) or taking a queued one out: the person's level only.
            "tasks.stop",
            // An entry's Always allow switch, what it covers included: a full viewer only (a Visitor is not shown the switch).
            "tasks.alwaysAllow",
            "network.answer",
            "tools.notNow", "tools.checkAgain", "tools.install",
            "folder.answer",
            "ops.backupNow", "ops.restore", "ops.setKeepDaily", "ops.doctorFix",
            "ops.kernelMemoryOverride",
            "companion.decideAction",
            "updates.check", "updates.download", "updates.setAuto", "updates.installer",
            "agentProfiles.duplicate", "agentProfiles.update", "agentProfiles.setDefaultModel", "agentProfiles.delete",
            "logs.prune", "logs.setRetention",
            // The pieces of a file for a call that changes something: as that call, never for a read-only viewer.
            "uploads.begin", "uploads.chunk", "uploads.cancel",
            .. Ui.ScriptsRpc.Changes,
            // Breakpoints and a Debug run's controls: under "Agent terminals and Debug runs" (GroupOf).
            .. Ui.ScriptsRpc.WindowOnly,
        ]);

    private static Dictionary<string, Kind> Table(string[] reads, string[] readsUnlessOn, string[] changes)
    {
        var table = new Dictionary<string, Kind>(StringComparer.Ordinal);
        foreach (var m in reads) table.Add(m, Kind.Reads);
        foreach (var m in readsUnlessOn) table.Add(m, Kind.ReadsUnlessOn);
        foreach (var m in changes) table.Add(m, Kind.Changes);
        return table;
    }

    /// <summary>Whether a method's name is on the allow list (before the per-call checks of <see cref="Refusal"/>).</summary>
    internal static bool OnAllowList(string method) =>
        Allowed.Any(p => p.EndsWith('.') ? method.StartsWith(p, StringComparison.Ordinal) : method == p);

    /// <summary>Whether a call only reads, by the table: a method missing from it changes something.</summary>
    public static bool Reads(string method, JsonObject? parameters) =>
        Kinds.TryGetValue(method, out var kind) && (kind == Kind.Reads || kind == Kind.ReadsUnlessOn && parameters?[SetKey(method)] is null);

    /// <summary>The field a get-or-set call carries when it sets its setting (teams.deliverableExpiry: "days"; the rest "on").</summary>
    public static string SetKey(string method) => method == "teams.deliverableExpiry" ? "days" : "on";

    /// <summary>What a cloud viewer reads when members' code is not shown (Settings > Cloud Link) and a call would show it.</summary>
    public const string CodeHidden = "members' code is not shown to cloud viewers; the person can turn it on in the app on the computer (Settings > Cloud Link)";

    /// <summary>
    /// A relayed call's answer as a cloud viewer may see it. With members' code not shown, git.commitShow keeps the
    /// commit and its file list and says codeShown = false (its diffs, git.commitDiff, are refused above).
    /// </summary>
    /// <remarks>deliverables.list and deliverables.get say whether this viewer may read the backlog (<c>backlog</c>; the shell
    /// links item labels only then), and deliverables.get drops the item's spec when it may not. ops.doctor and ops.doctorLast leave out the
    /// Cloud Link's own check, and the Connections check unless "Credentials, connections and sign-ins" is allowed.</remarks>
    public static void ShapeResult(string method, JsonNode? result, bool showCode, string access = Full, CloudAllows? allows = null)
    {
        if (method == "git.commitShow" && !showCode && result is JsonObject commit && commit.ContainsKey("codeShown")) commit["codeShown"] = false;
        if (method is "deliverables.list" or "deliverables.get" && result is JsonObject page)
        {
            var backlog = Refusal("backlog.item", null, CloudAllows.None, access, showCode: showCode) is null;
            page["backlog"] = backlog;
            if (!backlog && method == "deliverables.get") page["spec"] = null;
        }
        if (method is "ops.doctor" or "ops.doctorLast" && result is JsonObject health && health["checks"] is JsonArray checks)
        {
            var connections = access == Full && allows?.Credentials == true;
            foreach (var c in checks.OfType<JsonObject>().ToList())
                if ((c["id"] as JsonValue)?.TryGetValue<string>(out var id) == true && (id == "cloudLink" || id == "connections" && !connections))
                    checks.Remove(c);
        }
    }

    /// <summary>Null when the call is allowed for a viewer with this access; otherwise the reason, as the remote person reads it.</summary>
    /// <param name="access"><see cref="Full"/> or <see cref="Read"/> (<see cref="AccessOf"/>): a read-only viewer's change call gets
    /// <see cref="ReadOnlyRefusal"/>, whatever else would refuse it; a read goes on to the checks every viewer has. A read
    /// that needs a group (an agent's terminal sessions, the logs' prune preview) is for a full viewer only, allowed or not,
    /// except a read group's (<see cref="CloudAllows.ReadGroups"/>: work statistics), which a Visitor reads while it is on.</param>
    public static string? Refusal(string method, JsonObject? parameters, CloudAllows allows, string access, Func<string, bool>? isIntegration = null,
        Func<string, bool>? isRemoteMcp = null, bool showCode = true)
    {
        if (access != Read) return Refusal(method, parameters, allows, isIntegration, isRemoteMcp, showCode);
        if (!Reads(method, parameters)) return ReadOnlyRefusal;
        var refusal = Refusal(method, parameters, allows, isIntegration, isRemoteMcp, showCode);
        return refusal is null && GroupOf(method, parameters, isRemoteMcp, isIntegration) is { } group && allows.Has(group) && !CloudAllows.ReadGroups.Contains(group)
            ? ReadOnlyRefusal : refusal;
    }

    /// <summary>Null when the call is allowed; otherwise the reason, as the remote person reads it.</summary>
    /// <param name="allows">The groups the person at this computer allows for cloud viewers (Settings > Cloud Link): a call that
    /// needs a group that is off gets <see cref="CloudAllows.Refusal"/>, naming the group.</param>
    /// <param name="showCode">"Show members' code to cloud viewers" (Settings > Cloud Link, on by default): off refuses every code. call.</param>
    /// <param name="isIntegration">Whether a CLI name is already an integration detected on this computer (a stored path to a program): remote detect / enable / discover / saveRule of it is allowed.</param>
    public static string? Refusal(string method, JsonObject? parameters, CloudAllows allows, Func<string, bool>? isIntegration = null, Func<string, bool>? isRemoteMcp = null,
        bool showCode = true)
    {
        if ((method.StartsWith("code.", StringComparison.Ordinal) || method is "git.commitDiff" or "git.mergeDiff") && !showCode)
            return CodeHidden;
        // yawble-companion is local only: never paired, approved or revoked from the Cloud Link. The Concierge's own
        // requests for approval are listed (companion.list shows a cloud viewer only those) and answered under "Concierge actions".
        if (method.StartsWith("companion.", StringComparison.Ordinal) && method is not ("companion.list" or "companion.actionStatus" or "companion.decideAction"))
            return CompanionLocalOnly;
        if (method.StartsWith("link.", StringComparison.Ordinal))
            return LinkLocalOnly;
        if (!OnAllowList(method))
            return $"'{method}' is not available through the Cloud Link";
        if (GroupOf(method, parameters, isRemoteMcp, isIntegration) is { } group && !allows.Has(group))
            return CloudAllows.Refusal(group);
        // Saving or importing an MCP server defines a program this computer runs, whatever else it carries (secrets, a
        // connection, a URL): it needs "Host terminals and programs" as well as the group named above.
        if (method is "integrations.mcpSave" or "integrations.mcpImport" && !allows.HostPrograms)
            return CloudAllows.Refusal(CloudGroup.HostPrograms);
        return null;
    }

    /// <summary>What a cloud viewer reads for a companion call other than the Concierge's approvals: those stay on the computer.</summary>
    public const string CompanionLocalOnly = "yawble-companion is paired, approved and revoked on the computer itself";

    /// <summary>What a cloud viewer reads for a link. call: the Cloud Link's own settings stay on the computer.</summary>
    public const string LinkLocalOnly = "the Cloud Link's settings can only be changed on the computer itself";

    /// <summary>
    /// The group a call needs over the Cloud Link (<see cref="CloudAllows"/>), or null when it needs none. Everything here
    /// is the window's alone unless the person at this computer allows its group for cloud viewers.
    /// </summary>
    public static CloudGroup? GroupOf(string method, JsonObject? parameters, Func<string, bool>? isRemoteMcp = null, Func<string, bool>? isIntegration = null)
    {
        if (method == "companion.decideAction") return CloudGroup.ConciergeActions;
        // Work statistics: on unless the person at this computer turns them off for cloud viewers.
        if (method.StartsWith("stats.", StringComparison.Ordinal)) return CloudGroup.WorkStats;
        // Model credentials are typed into the app's credential store.
        if (method.StartsWith("credentials.", StringComparison.Ordinal) && method != "credentials.status" && method != "credentials.setMode")
            return CloudGroup.Credentials;
        // An agent's Terminal / Test is a session on this computer the person watches and types into (AgentTestSessions),
        // with its own channel (agent-test:<cli>) and run (team _agent-test).
        if (method is "agents.test" or "agents.stopTest" or "agents.testSessions")
            return CloudGroup.AgentTerminals;
        if (method.StartsWith("terminal.", StringComparison.Ordinal)
            && (parameters?["channel"] as JsonValue)?.TryGetValue<string>(out var agentChannel) == true && IsWindowOnlyChannel(agentChannel))
            return CloudGroup.AgentTerminals;
        if (method == "runs.stop" && (parameters?["team"] as JsonValue)?.TryGetValue<string>(out var stopTeam) == true && stopTeam == Agents.AgentTestSessions.Team)
            return CloudGroup.AgentTerminals;
        // A Debug run: breakpoints, stepping, and reading a paused run's values.
        if (Ui.ScriptsRpc.WindowOnly.Contains(method))
            return CloudGroup.AgentTerminals;
        // Installing and updating: the app itself, git, a tool an agent asked for, an agent CLI, and Health's fixes (one installs git).
        if (method.StartsWith("updates.", StringComparison.Ordinal) && method != "updates.status")
            return CloudGroup.Installs;
        if (method is "git.install" or "tools.install" or "agents.install" or "agents.update" or "agents.checkForUpdates" or "ops.doctorFix")
            return CloudGroup.Installs;
        if (method is "ops.backupNow" or "ops.restore" or "ops.setKeepDaily")
            return CloudGroup.Backups;
        if (Logs.LogRpc.ChangesLogs(method))
            return CloudGroup.Logs;
        // Changing a custom agent defines a command line this computer runs.
        if (method is "agentProfiles.duplicate" or "agentProfiles.update" or "agentProfiles.setDefaultModel" or "agentProfiles.delete" or "agents.setDefaultModel")
            return CloudGroup.HostPrograms;
        // A sign-in opens a terminal or a browser on this computer; Connections hold sign-ins; setting up an API makes this
        // computer fetch URLs with them.
        if (method == "integrations.openLogin" || method.StartsWith("integrations.connection", StringComparison.Ordinal))
            return CloudGroup.Credentials;
        if (method is "integrations.websiteSignIn" or "integrations.websiteSignInDone" || method.StartsWith("integrations.oauth", StringComparison.Ordinal))
            return CloudGroup.Credentials;
        if (method is "integrations.apiSave" or "integrations.apiRemove" or "integrations.apiPeek"
            || method == "integrations.discover" && (parameters?["kind"] as JsonValue)?.TryGetValue<string>(out var kind) == true && kind == "api")
            return CloudGroup.Credentials;
        // Remote MCP servers: sign-ins, imports (they read config files on this computer) and secrets.
        if (method is "integrations.mcpImportScan" or "integrations.mcpImport" or "integrations.mcpSignIn")
            return CloudGroup.Credentials;
        // (a url or transport key at all, or saving over an existing remote server, could repoint a server that keeps its token)
        if (method == "integrations.mcpSave" && parameters is not null && (parameters.ContainsKey("secrets") || parameters.ContainsKey("connectionId") || parameters.ContainsKey("auth")
            || parameters.ContainsKey("transport") || parameters.ContainsKey("url")
            || (parameters["name"] as JsonValue)?.TryGetValue<string>(out var saveName) == true && isRemoteMcp?.Invoke(saveName.Trim()) == true))
            return CloudGroup.Credentials;
        if (method == "integrations.mcpRemove" && parameters is not null && parameters.ContainsKey("removeConnection"))
            return CloudGroup.Credentials;
        if (method == "integrations.mcpCheck" && (parameters?["name"] as JsonValue)?.TryGetValue<string>(out var checkName) == true && isRemoteMcp?.Invoke(checkName.Trim()) == true)
            return CloudGroup.Credentials;
        if (method == "integrations.discover" && IsMcpKind(parameters?["kind"]) && (parameters?["name"] as JsonValue)?.TryGetValue<string>(out var mcpName) == true
            && isRemoteMcp?.Invoke(mcpName.Trim()) == true)
            return CloudGroup.Credentials;
        // Defining a program the host then runs is equivalent to a host shell.
        if (method == "integrations.mcpSave")
            return CloudGroup.HostPrograms;
        // Detecting, enabling or discovering runs the named program on this computer, and saving a rule adds it as an
        // integration (which later calls run): only a CLI the app knows, or one already detected here, needs no group.
        // Detect and enable never read 'kind'; discover reads it as its handler does (only "mcp" is a server, anything
        // else a CLI). (No name at all: the handler refuses it, nothing runs.)
        if ((method is "integrations.detect" or "integrations.enable" or "integrations.saveRule"
            || method == "integrations.discover" && !IsMcpKind(parameters?["kind"])) && parameters?["name"] is not null)
        {
            var cli = (parameters?["name"] as JsonValue)?.TryGetValue<string>(out var n) == true ? n.Trim() : "";
            if (cli.Length == 0 || Integrations.CliCatalog.Of(cli) is null && isIntegration?.Invoke(cli) != true)
                return CloudGroup.HostPrograms;
        }
        if (method == "tasks.save" || method.StartsWith("hostTerminal.", StringComparison.Ordinal))
            return CloudGroup.HostPrograms;
        if (method.StartsWith("terminal.", StringComparison.Ordinal)
            && (parameters?["channel"] as JsonValue)?.TryGetValue<string>(out var channel) == true
            && channel.StartsWith("host:", StringComparison.Ordinal))
            return CloudGroup.HostPrograms;
        return null;
    }

    /// <summary>A terminal channel that is an agent's Terminal / Test session (agent-test:&lt;cli&gt;): over the Cloud Link only under "Agent terminals and Debug runs".</summary>
    public static bool IsWindowOnlyChannel(string channel) => channel.StartsWith(Agents.AgentTestSessions.ChannelPrefix, StringComparison.Ordinal);

    /// <summary>Whether a checklist call's 'kind' names an MCP server, read as IntegrationService.IsMcp reads it: only the text "mcp".</summary>
    private static bool IsMcpKind(JsonNode? kind) => kind is JsonValue v && v.TryGetValue<string>(out var s) && s == "mcp";
}
