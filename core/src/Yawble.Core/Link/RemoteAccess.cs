using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

/// <summary>
/// What a person viewing this instance through the Cloud Link may call. The same screens as the desktop window. Who
/// may view follows the organization's roles, which the site enforces: a viewer with full access (an Org Admin, a
/// workgroup Owner or Member) may do everything listed here; a Visitor only reads. Always on the computer only: the
/// Cloud Link's own settings (link.*) and pairing, approving and revoking yawble-companion clients.
/// </summary>
public static class RemoteAccess
{
    private static readonly string[] Allowed =
    [
        .. Ui.UiRpc.Prefixes,
        "core.getInfo", "sandbox.getAvailableBackends", "sandbox.getPlatformSupport", "scheduler.getState",
        // The guided setup's two reads, by their exact names (the prefix below covers them too).
        "integrations.setupLook", "integrations.linkTarget",
        "guardrail.", "agents.", "runs.", "concierge.", "board.", "backlog.", "integrations.", "tasks.",
        // A card's or a deliverable's timeline (the cloud's detail dialog).
        "timeline.get",
        // A host task run's report (its events and results), read by any viewer; the other hostTasks methods stay on the computer.
        "hostTasks.runReport",
        "ops.backups",
        // What the open deliverables need from the person: a read, as app.needsYou.
        "needs.outlook",
        // Network asks: listed and answered like the other policy changes (policy. is a screen prefix above).
        "network.",
        // Host tool asks: listed and answered Not now like the network asks; installed by a full viewer.
        // Check again only looks for the program again (it runs no installer): a remote viewer may use it after installing by hand.
        "tools.catalog", "tools.asks", "tools.notNow", "tools.checkAgain", "tools.install",
        // Backups: the list and their settings; making and restoring one (a full viewer).
        "ops.backupNow", "ops.restore", "ops.restoreStatus", "ops.keepDaily", "ops.setKeepDaily",
        // Health, and its fixes (one installs git).
        "ops.doctor", "ops.doctorLast", "ops.doctorFix",
        // The kernel memory watchdog's status, and Run anyway through its hold (a full viewer's, as Needs you offers it).
        "ops.kernelMemory", "ops.kernelMemoryOverride",
        // The Concierge's requests for approval, as the bell lists them, and answering them (a full viewer).
        "companion.list", "companion.actionStatus", "companion.decideAction",
        // Folder asks: exactly as the network asks, listed by any viewer and answered by a full one.
        "folder.",
        // Whether git is installed (the banner's text); installing it (git.install).
        "git.check",
        // The Logs dialog (pruning and retention by a full viewer).
        "logs.",
        // Whether an update is available, and checking, downloading and installing it.
        "updates.",
        // The read-only code browser (members' clones).
        "code.",
        // The agents one can choose (built-in and custom), their change history and an argument check: reads for every viewer.
        // Changing a custom agent: a full viewer.
        "agentProfiles.",
        // The cloud org dashboard: this computer's summary, and its live changes while a viewer watches.
        "org.",
        // A file sent in pieces, for the calls that take one (docs.upload, a message's images): a full viewer only.
        Uploads.UploadRpc.Prefix,
        // A browser enrolling its device key, and asking where it stands: any viewer, any access (approval is the window's).
        DeviceKeys.EnrollMethod, DeviceKeys.StatusMethod, DeviceKeys.RemoveMethod,
    ];

    /// <summary>A viewer who may change things: an Owner or a workgroup Member (the site's "full").</summary>
    public const string Full = "full";

    /// <summary>A viewer who may only look: a workgroup Visitor (the site's "read").</summary>
    public const string Read = "read";

    /// <summary>What a read-only viewer reads when a call would change something.</summary>
    public const string ReadOnlyRefusal = "You have read-only access to this computer (Workgroup Visitor). Ask a Workgroup Member or a Workgroup Owner for more.";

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
            // app.membersView: the member list's view (tiles or details) as kept (keeping one, app.setMembersView, is a change).
            // app.membersSort: the member list's table sort as kept (keeping one, app.setMembersSort, is a change).
            "app.overview", "app.needsYou", "needs.outlook", "app.version", "app.teamTiles", "app.teamsView", "app.teamsSort", "app.membersView", "app.membersSort", "monitor.snapshot", "monitor.messages", "monitor.message.get", "monitor.steps", "monitor.codeEvents",
            // The Monitor's Read the web lines (one per run and host) and the sites a team read (Team settings > Network).
            "monitor.readWeb", "teams.readWebSites",
            // Needs you's release setup checklists (Check again and the checkout update are changes).
            "teams.releaseChecklists",
            "teams.list", "teams.agents", "teams.bottleneck", "teams.quiet", "teams.drainStatus", "teams.packageProgress", "teams.backgroundOps", "teams.exportEstimate", "teams.dataDiagnostics", "teams.dataCleanupStatus", "teams.env", "teams.approvals", "teams.repos",
            // Team keys as shown, the suggestion for a new team's name and the one-time notice (changing a key and
            // dismissing the notice are a full viewer's).
            "teams.keys", "teams.suggestKey", "teams.checkBranchName", "teams.keyNotice", "teams.keyClashes",
            // Make main's preview: what it would change (the switch, teams.makeMain, is a change).
            "teams.makeMainPreview",
            // Settings > Teams and Settings > Concierge as saved (saving them and Generate are changes).
            "teams.defaults", "concierge.defaults",
            // The role catalog and a team's hire list as shown (saving and removing them are changes).
            "roles.list", "teams.hireList",
            // The names (never values) a team needs re-entered on another computer: a Visitor may read them.
            "teams.secretsManifest",
            // The "Ready on this computer" checklist after an import or move: what is still to do, never a value.
            "teams.readyChecklist",
            // What an export of a team would say about the Connections and integrations it uses: no secret, no value.
            "teams.exportLinks",
            "docs.list", "docs.read", "docs.folder",
            "members.get",
            // Needs you's open questions, and its old questions (unanswered in deliverables that have ended).
            "bus.decisions", "bus.oldDecisions", "bus.deliverables",
            // The bell notifications the person dismissed (dismissing one, alerts.dismiss, is a change).
            "alerts.dismissed",
            // Rate and usage holds as shown (Resume, bus.usageHoldResume, is a change).
            "bus.usageHolds",
            // The Deliverables page: every team's deliverables, and one in full (its spec only when the viewer may read the backlog; ShapeResult).
            "deliverables.list", "deliverables.get",
            // Work statistics over deliverables.list's filter: a Visitor reads them as the Deliverables page.
            "stats.workSeries",
            // The Goals page (saving, deleting and assigning goals are changes).
            "goals.list",
            "policy.getGlobal", "policy.getMember", "policy.previewLoosen", "policy.teamHosts", "policy.checkHosts", "policy.teamFolders", "policy.view",
            "credentials.status",
            "terminal.banner",
            "skills.list",
            // A team skill's versions and Team settings' "Lessons" line (Restore, skills.restore, is a change).
            "skills.versions", "teams.lessons", "skills.conciergeLessons",
            "triggers.list", "triggers.preview",
            "git.status", "git.check", "git.tidyPlan", "git.branchBackups",
            // The web address of a commit, branch, file, compare or pull request (reads only).
            "git.webLink",
            // The commit view: a commit, its file list and a file's diff.
            "git.commitShow", "git.commitDiff",
            // Which hex words in text are commits (IDs, titles, pushed; no code).
            "git.commitsResolve",
            // The commits behind a count and the Merge / Delete previews, with a preview's file diff.
            "git.commitRange", "git.mergePreview", "git.deletePreview", "git.mergeDiff",
            "core.getInfo", "sandbox.getAvailableBackends", "sandbox.getPlatformSupport", "scheduler.getState",
            "guardrail.get",
            "agents.detect", "agents.notOffered", "agents.testSessions", "agents.commandLine", "agents.defaultModels", "agents.models", "agents.resolveModel",
            "agents.runRecords", "agents.versionStatus",
            "runs.list",
            // Each going run's processes and memory now (ending a run, runs.stop, is a change).
            "runs.processes",
            // The Yawble Cloud rate-limit wait of this computer's one pacer.
            "runs.cloudPace",
            // concierge.read only clears the chat's unread marker: opening a chat is a read.
            "concierge.list", "concierge.get", "concierge.read", "concierge.notesVersions", "concierge.notesVersion",
            "board.list", "board.card", "backlog.list", "backlog.item", "backlog.attachment",
            // A card's or a deliverable's timeline (the detail dialog); a Visitor may view it.
            "timeline.get",
            "integrations.list", "integrations.asks", "integrations.calls", "integrations.checklist", "integrations.connectionAttention",
            "integrations.connections", "integrations.discoverStatus", "integrations.mcpList", "integrations.apiList", "integrations.watches",
            "integrations.taskRuns", "integrations.mcpParse", "integrations.emailList", "integrations.emailPolicy",
            // The names a team move changed (names only; integrations.aliasRemove is the computer's own window's).
            "integrations.aliases",
            // One entry here in the words teams.readyChecklist already shows a Visitor; and which file a program's name would start
            // (starts nothing, but says where things are on the computer: a full viewer's, FullViewerReads).
            "integrations.linkTarget", "integrations.setupLook",
            "tasks.list", "tasks.asks", "tasks.runs", "tasks.testRuns",
            // One host run's live view: its state, the end of its log and the failures it shows (a phone opens it too).
            "tasks.run",
            // The same run's report (steps, progress, result, failures, log tail): a read.
            "hostTasks.runReport",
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
            "updates.status", "updates.autoStatus",
            "code.list", "code.open", "code.read", "code.close", "code.download",
            // Custom agents in every agent picker, their change history, and a check of arguments that saves nothing.
            "agentProfiles.list", "agentProfiles.history", "agentProfiles.check",
            // Scripts: the list, a script's files and versions, runs and their output (changing, saving and running are changes).
            .. Ui.ScriptsRpc.Reads,
            // Enrolling a device key only asks: the key does nothing until the person approves it in the window, so a
            // Visitor's browser may ask too. Listed as reads so every viewer reaches them.
            DeviceKeys.EnrollMethod, DeviceKeys.StatusMethod, DeviceKeys.RemoveMethod,
        ],
        // Team settings in this list are read by any viewer and set only by a full one.
        readsUnlessOn: ["teams.push", "teams.syncToBase", "teams.deliverableExpiry", "teams.localhost", "teams.allowHiring", "teams.readWeb"],
        changes:
        [
            // Keeping the Teams list's tile size on this computer (the same for the window and every viewer).
            "app.setTeamTiles",
            // Keeping the Teams page's view (tiles or details) on this computer, likewise.
            "app.setTeamsView",
            // Keeping the Teams page's table sort on this computer, likewise.
            "app.setTeamsSort",
            // Keeping the member list's view (tiles or details) on this computer, likewise.
            "app.setMembersView",
            // Keeping the member list's table sort on this computer, likewise.
            "app.setMembersSort",
            // The New team dialog's repository checks and suggestions use the person's own git and gh sign-in: a full viewer's.
            "teams.checkRepos",
            "teams.githubRepos",
            // Export team and Import team read and write a file the caller names: a full viewer's.
            "teams.exportTeam", "teams.importPreview", "teams.importCheckPassphrase", "teams.importApply",
            // Linking an item of the Ready box to what this computer has: the same link as integrations.enable, a full viewer's.
            "teams.readyLink",
            // Dismissing the things to know about a move that brought the team here: for everyone, so a full viewer's.
            "teams.moveNotesDismiss",
            // The background import, and cancelling and dismissing an op, work on the computer's own files (refused to every viewer, see PackageWindowOnly).
            "teams.importStart", "teams.backgroundOp.cancel", "teams.backgroundOp.dismiss",
            // Team Settings > Data's clean-up of an idle member's temp folders, sandbox profiles and worktrees: a full viewer's.
            "teams.dataCleanup", "teams.dataRemoveMemberFolder", "teams.dataRemoveHomeEntry",
            // Starting a background export (with no path it goes to the app's exports folder): a full viewer's, like the window's dialog.
            "teams.exportStart",
            // The Kill Switch: pauses every team and stops every run. A change, so never a Visitor's; the cloud lets only an Org Admin send it.
            "computer.killSwitch", "computer.killSwitchOn",
            "teams.create", "teams.pause", "teams.resume", "teams.drain", "teams.cancelDrain", "teams.stopDrainWork", "teams.archive", "teams.unarchive", "teams.delete", "teams.reset", "teams.setEnv",
            "teams.addApproval", "teams.removeApproval", "teams.addRepo", "teams.removeRepo", "teams.setRepo", "teams.setRepoOrigin", "teams.setRepoPullRequests",
            "teams.makeMain",
            // A team's key, and the one-time notice of the keys the update gave.
            "teams.setKey", "teams.releaseKey", "teams.dismissKeyNotice", "teams.keyClashes.recheck",
            // A team's new name (its key, folder and branches stay).
            "teams.rename",
            // The release setup checklist: Check again asks for the check task as any program is asked for (the person's
            // approval, its rules over the Cloud Link); the script-changed line's action is a fast-forward of the checkout.
            "teams.releaseCheckAgain", "teams.releaseUpdateCheckout",
            // A Read the web passthrough host (a plain tunnel for a client that pins its certificates): added and removed by a full viewer only.
            "teams.addReadWebPassthrough", "teams.removeReadWebPassthrough",
            "teams.setDefaults", "teams.generateNames", "concierge.setDefaults",
            "roles.save", "roles.remove", "teams.setHireList",
            "docs.write", "docs.upload", "docs.mkdir", "docs.rename", "docs.delete", "docs.moveToBacklog",
            "members.add", "members.remove", "members.update", "members.handOver",
            "alerts.dismiss",
            "bus.tellManager", "bus.answer", "bus.closeObsolete", "bus.closeDeliverable", "bus.stopDeliverable", "bus.nudgeDeliverable", "bus.replyBlocked", "bus.openPath",
            "bus.deliverableExtend", "bus.usageHoldResume",
            "goals.save", "goals.delete", "goals.assign",
            "policy.saveGlobal", "policy.saveOverride", "policy.saveLoosen", "policy.removeTeamHost", "policy.addTeamHost", "policy.addTeamFolder", "policy.removeTeamFolder",
            "credentials.setClaudeSetupToken", "credentials.setAnthropicApiKey", "credentials.setXaiApiKey", "credentials.setYawbleAgentKey", "credentials.remove", "credentials.setMode",
            "hostTerminal.start",
            "terminal.attach", "terminal.input", "terminal.resize", "terminal.openInteractive", "terminal.stop",
            "skills.save", "skills.delete", "skills.restore",
            "triggers.save", "triggers.delete", "triggers.runNow",
            "git.fetch", "git.bringCurrent", "git.merge", "git.sync", "git.askTeam", "git.deleteBranches", "git.branchRealign", "git.branchRestart", "git.branchRestore", "git.branchBackupDelete", "git.install",
            "guardrail.start", "guardrail.stop",
            "agents.test", "agents.stopTest", "agents.setDefaultModel", "agents.checkForUpdates", "agents.install", "agents.update", "agents.signIn",
            // macOS asks on the computer's own screen: refused to every viewer (AllowSignInRead).
            "agents.allowSignInRead",
            "runs.stop",
            "concierge.send", "concierge.stop", "concierge.rename", "concierge.delete", "concierge.setTeam", "concierge.unwatch", "concierge.planStop", "concierge.setWatch",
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
            "integrations.saveChecklist", "integrations.saveRule", "integrations.saveWatch", "integrations.setupNote", "integrations.websiteSignIn",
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
            // Update automatically is a setting of this computer's window: the call is refused to any viewer even at full access.
            "updates.setAutoRestart", "updates.windowInput", "updates.autoNotNow", "updates.autoRestartNow", "updates.autoBegin", "updates.autoDismiss",
            "agentProfiles.duplicate", "agentProfiles.update", "agentProfiles.changeBase", "agentProfiles.setDefaultModel", "agentProfiles.delete",
            "logs.prune", "logs.setRetention",
            // The pieces of a file for a call that changes something: as that call, never for a read-only viewer.
            "uploads.begin", "uploads.chunk", "uploads.cancel",
            .. Ui.ScriptsRpc.Changes,
            // Breakpoints and a Debug run's controls: a full viewer.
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
        !MoveWindowOnly.Contains(method) && method != ChoosePath && Allowed.Any(p => p.EndsWith('.') ? method.StartsWith(p, StringComparison.Ordinal) : method == p);

    /// <summary>Whether a call only reads, by the table: a method missing from it changes something.</summary>
    public static bool Reads(string method, JsonObject? parameters) =>
        Kinds.TryGetValue(method, out var kind) && (kind == Kind.Reads || kind == Kind.ReadsUnlessOn && parameters?[SetKey(method)] is null);

    /// <summary>The field a get-or-set call carries when it sets its setting (teams.deliverableExpiry: "days"; the rest "on").</summary>
    public static string SetKey(string method) => method == "teams.deliverableExpiry" ? "days" : "on";

    /// <summary>
    /// Whether <paramref name="actor"/> may do what the app's window does on this computer: the person at the window, or a
    /// Cloud Link viewer with full access (an Org Admin, a workgroup Owner or Member). A Visitor, and every other caller
    /// (the Concierge, a companion client, a trigger), may not: each handler says what they read instead.
    /// </summary>
    public static bool Permits(Provenance.Actor? actor) =>
        actor is { Via: Provenance.Actor.App } || actor is { Via: Provenance.Actor.Cloud, ReadOnly: false };

    /// <summary>
    /// A relayed call's answer as a cloud viewer may see it.
    /// </summary>
    /// <remarks>deliverables.list and deliverables.get say whether this viewer may read the backlog (<c>backlog</c>; the shell
    /// links item labels only then), and deliverables.get drops the item's spec when it may not. ops.doctor and ops.doctorLast leave out the
    /// Cloud Link's own check, and the Connections check for a Visitor.</remarks>
    public static void ShapeResult(string method, JsonNode? result, string access = Full)
    {
        if (method is "deliverables.list" or "deliverables.get" && result is JsonObject page)
        {
            var backlog = Refusal("backlog.item", null, access) is null;
            page["backlog"] = backlog;
            if (!backlog && method == "deliverables.get") page["spec"] = null;
        }
        if (method is "ops.doctor" or "ops.doctorLast" && result is JsonObject health && health["checks"] is JsonArray checks)
        {
            var connections = access == Full;
            foreach (var c in checks.OfType<JsonObject>().ToList())
                if ((c["id"] as JsonValue)?.TryGetValue<string>(out var id) == true && (id == "cloudLink" || id == "connections" && !connections))
                    checks.Remove(c);
        }
    }

    /// <summary>Null when the call is allowed for a viewer with this access; otherwise the reason, as the remote person reads it.</summary>
    /// <param name="access"><see cref="Full"/> or <see cref="Read"/> (<see cref="AccessOf"/>): a read-only viewer's change call gets
    /// <see cref="ReadOnlyRefusal"/>, whatever else would refuse it; a read goes on to the checks every viewer has. A few
    /// reads are a full viewer's only (<see cref="FullViewerReads"/>: an agent's terminal sessions, the logs' prune preview).</param>
    public static string? Refusal(string method, JsonObject? parameters, string access = Full)
    {
        if (access != Read) return Refusal(method);
        if (!Reads(method, parameters)) return ReadOnlyRefusal;
        var refusal = Refusal(method);
        return refusal is null && FullViewerReads.Contains(method) ? ReadOnlyRefusal : refusal;
    }

    /// <summary>
    /// Reads a Visitor may not make: an agent's Terminal / Test sessions (what the person types there), the logs' prune
    /// preview (part of pruning them) and which file a program's name would start (part of setting an integration up).
    /// </summary>
    public static readonly IReadOnlySet<string> FullViewerReads = new HashSet<string>(StringComparer.Ordinal) { "agents.testSessions", "logs.prunePreview", "integrations.setupLook" };

    /// <summary>Null when the call is on the Cloud Link at all; otherwise the reason, as the remote person reads it.</summary>
    private static string? Refusal(string method)
    {
        // yawble-companion is local only: never paired, approved or revoked from the Cloud Link. The Concierge's own
        // requests for approval are listed (companion.list shows a cloud viewer only those) and answered.
        if (method.StartsWith("companion.", StringComparison.Ordinal) && method is not ("companion.list" or "companion.actionStatus" or "companion.decideAction"))
            return CompanionLocalOnly;
        if (method.StartsWith("link.", StringComparison.Ordinal))
            return LinkLocalOnly;
        if (PackageWindowOnly.Contains(method))
            return PackageWindowOnlyRefusal;
        if (MoveWindowOnly.Contains(method))
            return MoveWindowOnlyRefusal;
        if (method == AllowSignInRead)
            return AllowSignInReadRefusal;
        if (method == ChoosePath)
            return ChoosePathRefusal;
        if (!OnAllowList(method))
            return $"'{method}' is not available through the Cloud Link";
        return null;
    }

    /// <summary>The background import calls that work on this computer's own files: refused over the Cloud Link at any access.
    /// Starting an export is not one: a full viewer may (teams.exportStart).</summary>
    public static readonly IReadOnlySet<string> PackageWindowOnly = new HashSet<string>(StringComparer.Ordinal)
    {
        "teams.importStart", "teams.backgroundOp.cancel", "teams.backgroundOp.dismiss",
    };

    /// <summary>What a cloud viewer reads for a background export or import call: the files are on the computer itself.</summary>
    public const string PackageWindowOnlyRefusal = "Exporting and importing a team works with files on the computer itself: do it in the Yawble window there";

    /// <summary>
    /// The calls of a team move that are the person's at the computer itself: refused over the Cloud Link at any access, a read among
    /// them, and so not on the allow list. The cloud says who a viewer is, so a cloud that was taken over could otherwise
    /// confirm its own key; and a code seen through the cloud proves nothing. It could also take away the name a moved team's scripts
    /// use for a renamed integration, so that they no longer find it, or find another; or remove what the move made here.
    /// </summary>
    public static readonly IReadOnlySet<string> MoveWindowOnly = new HashSet<string>(StringComparer.Ordinal)
    {
        "teams.moveKeyPending", "teams.moveKeyAnswer", "integrations.aliasRemove", "teams.moveRemovePreview", "teams.moveRemoveCreated",
        "teams.readyKeepValue", "teams.moveSecretsAnswer", "teams.movePeers", "teams.movePeerForget",
        "teams.moveUncheckedAnswer", "teams.moveFailureDismiss",
    };

    /// <summary>What a cloud viewer reads for one of those calls.</summary>
    public const string MoveWindowOnlyRefusal = "This part of a team move is done on the computer itself: use the Yawble window there";

    /// <summary>Choosing the file of a CLI (a program Yawble then runs): refused over the Cloud Link at any access, and not on its allow list.</summary>
    public const string ChoosePath = "integrations.choosePath";

    /// <summary>What a cloud viewer reads for it.</summary>
    public const string ChoosePathRefusal = "Choosing a program's file is done on the computer itself: use the Yawble window there";

    /// <summary>What any other caller that is not the window reads for it (the Concierge, a trigger, a companion client, a script).</summary>
    public const string ChoosePathNotTheWindowRefusal = "Only the person at the Yawble window on this computer can choose a program's file";

    /// <summary>The permission to read GitHub Copilot's sign-in: refused over the Cloud Link at any access.</summary>
    public const string AllowSignInRead = "agents.allowSignInRead";

    /// <summary>What a cloud viewer reads for it: macOS shows its question on the computer itself.</summary>
    public const string AllowSignInReadRefusal = "The permission question opens on the computer itself: press Allow access in the Yawble window there";

    /// <summary>What a cloud viewer reads for a companion call other than the Concierge's approvals: those stay on the computer.</summary>
    public const string CompanionLocalOnly = "yawble-companion is paired, approved and revoked on the computer itself";

    /// <summary>What a cloud viewer reads for a link. call: the Cloud Link's own settings stay on the computer.</summary>
    public const string LinkLocalOnly = "the Cloud Link's settings can only be changed on the computer itself";

    /// <summary>A terminal channel that is an agent's Terminal / Test session (agent-test:&lt;cli&gt;).</summary>
    public static bool IsWindowOnlyChannel(string channel) => channel.StartsWith(Agents.AgentTestSessions.ChannelPrefix, StringComparison.Ordinal);
}
