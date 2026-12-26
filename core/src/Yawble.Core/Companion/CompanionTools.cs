using System.Text.Json.Nodes;
using Yawble.Core.Concierge;
using Yawble.Core.Goals;
using Yawble.Core.Scripts;
using Yawble.Core.Ipc;
using static Yawble.Core.Ipc.ToolDefinition;

namespace Yawble.Core.Companion;

/// <summary>
/// Which of the Concierge's tools a paired external client may call, by level (cumulative: read &lt; act &lt; destructive),
/// the definitions it is offered, and the plan text shown in the window for a destructive call. One rule: whatever the
/// Concierge refuses over the Cloud Link needs the person's click in the window here. The Concierge's own memory and
/// conversation tools (notes, watches, team_current) are never offered.
/// </summary>
public static class CompanionTools
{
    public static readonly IReadOnlyList<string> Read =
    [
        "team_list", "team_status", "team_activity", "team_deliverables", "documents_list", "documents_read", "team_repos",
        "backlog_list", "backlog_item", "board_list", "board_card", "system_status", ConciergeReadTools.NeedsYou, "team_git", "git_tidy_plan", ConciergeReadTools.BranchBackups, "integrations_status", "usage", "doctor",
        "backups_list", "request_status", "request_cancel", "host_task_list", "host_task_status", ConciergeHostTasks.TestRunsTool, ConciergeHostTasks.PassedRunsTool, NetworkList, ConciergeReadTools.RestartCheck,
        GoalTools.GoalsList,
        .. ScriptChatTools.Reads,
    ];

    public static readonly IReadOnlyList<string> Act =
    [
        "tell", "answer", ConciergeTools.CloseObsoleteTool, "team_pause", "team_resume", "deliverable_nudge", "backlog_add", "backlog_edit", "backlog_ready", "backlog_dispatch",
        "backlog_archive", "backlog_restore", "board_move", "board_comment", ConciergeActions.BlockedReplyTool, ConciergeActions.AlertDismissTool, "team_unarchive", "team_agent_change",
        GoalTools.GoalSave, GoalTools.DeliverableGoalSet,
        // Asking for a program on a team's list: it only raises a request the person answers under the bell (Allow once /
        // Always allow / Don't allow), so it needs no approval of its own. Taking a host off a team's list only narrows.
        ConciergeHostTasks.RequestTool, NetworkRemove,
        // A script's working files and a Test run of them: nothing runs working files unattended.
        .. ScriptChatTools.Changes,
    ];

    public static readonly IReadOnlyList<string> Destructive =
    [
        "git_branches_delete", "git_branch_realign", ConciergeActions.RestartTool, ConciergeActions.RestoreTool, ConciergeActions.BackupDeleteTool, "git_prune", "git_push_branch", "git_sync_branch", "git_pr_open", "git_pr_merge", "git_checkout_update",
        "team_archive", "team_delete", "team_env_set", "doctor_fix", "team_create", "team_repo_add", "team_repo_remove", "deliverable_close",
        "backup_now", "git_merge_team", "backup_restore", "host_task_run",
        // A host on a team's network allow list: every agent of the team may reach it.
        NetworkAllow,
        // Deleting a goal: its own first call shows what it does (SelfConfirming); the window approves.
        GoalTools.GoalDelete,
        // Setting this computer up as a release computer: its own first call shows the one plan (SelfConfirming); the window approves.
        ConciergeReleaseSetup.Tool,
        // Creating a script, saving one, a live run, turning its trigger on, its settings and allowing an API action: a request the window approves
        // (CompanionService.ScriptCallAsync).
        .. ScriptChatTools.NeedYes,
    ];

    /// <summary>The destructive tools whose own first call shows the exact list and issues a token (ConciergeActions' confirm flow).</summary>
    public static readonly IReadOnlyList<string> SelfConfirming = ["git_branches_delete", "git_branch_realign", ConciergeActions.RestartTool, ConciergeActions.RestoreTool, ConciergeActions.BackupDeleteTool, "git_prune", "git_pr_merge", "team_archive", "team_delete", GoalTools.GoalDelete, ConciergeReleaseSetup.Tool];

    /// <summary>The tools the companion serves itself (not the Concierge's).</summary>
    public static readonly IReadOnlyList<string> Own = ["backups_list", "request_status", "request_cancel", "git_merge_team", "backup_restore", NetworkList, NetworkAllow, NetworkRemove];

    /// <summary>A team's network allow list: read it, add a host (approved in the window), take one off.</summary>
    public const string NetworkList = "team_network_list", NetworkAllow = "team_network_allow", NetworkRemove = "team_network_remove";

    /// <summary>The parameters of tell and answer that only work in a Concierge chat (never offered, never passed on).</summary>
    public static readonly IReadOnlyList<string> ChatOnlyParameters = ["images", "follow_up"];

    /// <summary>The parameters of backlog_dispatch that make a new team (destructive).</summary>
    private static readonly string[] NewTeamParameters = ["new_team", "manager_cli", "repo_path", "repo_url"];

    public const string ApprovalNote =
        "needs the person's approval in the Yawble window: the call returns a request id and the exact plan, and nothing runs until " +
        "they approve it there (check with request_status). It waits until they approve or deny it; request_cancel withdraws it.";

    /// <summary>The level a call needs; null for a tool that is not offered at all.</summary>
    public static CompanionLevel? LevelOf(string tool, JsonObject args)
    {
        if (tool == "backlog_dispatch" && NewTeam(args)) return CompanionLevel.Destructive;
        if (Read.Contains(tool)) return CompanionLevel.Read;
        if (Act.Contains(tool)) return CompanionLevel.Act;
        if (Destructive.Contains(tool)) return CompanionLevel.Destructive;
        return null;
    }

    /// <summary>
    /// The first parameter the tool's schema requires that the call leaves out or blank, or null. A destructive call is checked
    /// before its plan goes to the window, so the person is never asked to approve a call that would only fail.
    /// </summary>
    public static string? MissingRequired(string tool, JsonObject args)
    {
        var def = Definitions(CompanionLevel.Destructive).OfType<JsonObject>().FirstOrDefault(d => d["name"]?.GetValue<string>() == tool);
        if (def?["inputSchema"]?["required"] is not JsonArray required) return null;
        return required.Select(r => r?.GetValue<string>()).OfType<string>().FirstOrDefault(r => Absent(args[r]));

        // Left out, null, or a blank string; any other value (a number, a flag, a list) is the tool's own to check.
        static bool Absent(JsonNode? node) =>
            node is null || node is JsonValue v && v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s);
    }

    /// <summary>As ConciergeActions reads new_team: a non-blank string.</summary>
    internal static bool NewTeam(JsonObject args) => Text(args, "new_team") is not null;

    /// <summary>The tools a client of <paramref name="level"/> is offered: no confirm parameter anywhere (the window approves).</summary>
    public static JsonArray Definitions(CompanionLevel level)
    {
        var allowed = new HashSet<string>(Read);
        if (level >= CompanionLevel.Act) allowed.UnionWith(Act);
        if (level >= CompanionLevel.Destructive) allowed.UnionWith(Destructive);
        var list = new JsonArray();
        foreach (var node in ConciergeTools.Definitions(true).Concat(OwnDefinitions()))
        {
            if (node is not JsonObject def || def["name"]?.GetValue<string>() is not { } name || !allowed.Contains(name)) continue;
            var copy = def.DeepClone().AsObject();
            var schema = copy["inputSchema"] as JsonObject;
            Drop(schema, "confirm");
            // An external client has no chat: no attachments to forward and nobody to wake for a follow-up.
            if (name is "tell" or "answer") foreach (var p in ChatOnlyParameters) Drop(schema, p);
            if (name == "backlog_dispatch")
            {
                if (level < CompanionLevel.Destructive) foreach (var p in NewTeamParameters) Drop(schema, p);
                else copy["description"] = copy["description"]!.GetValue<string>() + " With new_team, this " + ApprovalNote;
            }
            if (name is ScriptChatTools.ScriptTriggerSet)
            {
                // Only turning a trigger on is approved in the window; turning one off runs at once.
                copy["description"] = WithoutYesSentences(copy["description"]!.GetValue<string>()) +
                    " Turning a trigger on (a new enabled trigger, an off one turned on, or an enabled one whose schedule changes) " + ApprovalNote +
                    " Turning one off, or saving it with enabled false, runs at once.";
            }
            else if (Destructive.Contains(name))
            {
                // The Concierge's wording about tokens and a yes in chat does not apply here (the window approves): those sentences go.
                var description = WithoutYesSentences(copy["description"]!.GetValue<string>());
                // An external client has no chat for the Update at a host task run's end: it checks host_task_status instead.
                if (name == ConciergeHostTasks.RunTool)
                    description = string.Join(' ', System.Text.RegularExpressions.Regex.Split(description, @"(?<=\.)\s+")
                        .Where(sentence => !sentence.Contains("this chat", StringComparison.Ordinal))).Trim() + " Check its result with host_task_status.";
                copy["description"] = description + " This " + ApprovalNote;
            }
            list.Add(copy);
        }
        return list;
    }

    /// <summary>A description without its sentences about a token, confirm or a yes (the window approves here).</summary>
    private static string WithoutYesSentences(string description) =>
        string.Join(' ', System.Text.RegularExpressions.Regex.Split(description, @"(?<=\.)\s+")
            .Where(sentence => !System.Text.RegularExpressions.Regex.IsMatch(sentence, @"(?i)token|confirm|\byes\b"))).Trim();

    private static void Drop(JsonObject? schema, string parameter)
    {
        if (schema is null) return;
        (schema["properties"] as JsonObject)?.Remove(parameter);
        if (schema["required"] is JsonArray required)
            foreach (var r in required.Where(r => r?.GetValue<string>() == parameter).ToList()) required.Remove(r);
    }

    private static IEnumerable<JsonObject> OwnDefinitions()
    {
        yield return Tool("backups_list", "The app's backups on this computer: name, reason, time and size.");
        yield return Tool("request_status", "Where an approval request stands, with its result once it ran. It is pending until the person approves or denies it in the Yawble window; then running, done, failed, denied, or changed (the plan changed before approval, or a newer request of the same tool and target replaced it: the new request is named). It is also denied when you cancel it, and ends by itself only after 7 days undecided (expired) or when the app restarts.",
            ("id", "string", "The request id a destructive call returned.", true));
        yield return Tool("request_cancel", "Withdraw one of your own approval requests that is still pending: nothing runs, and the person is no longer asked. A request already decided or running is left as it is. " +
                                            "Also takes the number of a program run you asked for that is queued (allowed, waiting for the run ahead to finish): it is taken out of the queue and never runs.",
            ("id", "string", "The request id a destructive call returned, or a queued program run's number (\"run 42\").", true));
        yield return Tool("git_merge_team", "Merge a team's branch into its repository's base branch (a fast-forward or a merge commit, never a rebase; a conflict changes nothing), and push it to origin when there is one.",
            ("team", "string", "The team.", true), ("repo", "string", "Repository name (default main).", false));
        yield return Tool("backup_restore", "Restore one of the app's backups (backups_list): it is staged and replaces the app's data when the app restarts.",
            ("backup", "string", "The backup's name.", true));
        yield return Tool(NetworkList, "A team's network allow list: the hosts every agent and script of the team may reach beyond the app-wide list, with who added each and when.",
            ("team", "string", "The team.", true));
        yield return Tool(NetworkAllow, "Add a host to a team's network allow list, so every agent and script of that team may reach it: an exact host (api.github.com) or a domain with its subdomains (*.example.com). " +
                                        "Prefer the narrowest host that works. Checked against every member's sandbox before it is written.",
            ("team", "string", "The team.", true), ("host", "string", "An exact host, or *.domain over a registrable domain.", true),
            ("reason", "string", "Why the team needs it, shown to the person with the request.", false));
        yield return Tool(NetworkRemove, "Take a host off a team's network allow list; the team's next runs no longer reach it (runs already going keep what they had).",
            ("team", "string", "The team.", true), ("host", "string", "The host as the list has it.", true));
    }

    /// <summary>
    /// The plan the window shows for a destructive tool that has no list of its own (not <see cref="SelfConfirming"/>).
    /// Only identifying arguments are named: never team_env_set's value.
    /// </summary>
    public static string Describe(string tool, JsonObject args) => Describe(tool, args, noPullRequests: false);

    /// <param name="noPullRequests">git_pr_open on a repository set to Pull requests: never: the plan says so (it still opens).</param>
    public static string Describe(string tool, JsonObject args, bool noPullRequests)
    {
        var team = Text(args, "team") ?? "?";
        var repo = Text(args, "repo") ?? "main";
        var text = tool switch
        {
            "git_push_branch" => $"Push branch {Text(args, "branch")} of {team} ({repo} repository) to origin. Never forced.",
            "git_sync_branch" => $"Bring branch {Text(args, "branch")} of {team} ({repo} repository) current with the base branch: a merge commit; a conflict changes nothing.",
            "git_pr_open" => $"Open a pull request for branch {Text(args, "branch")} of {team} ({repo} repository) into the base branch, titled \"{Text(args, "title")}\"." +
                             (noPullRequests ? " This repository is set to Pull requests: never." : "") +
                             (Text(args, "body") is { } body ? $"\nIts description, in full:\n{body}" : ""),
            "git_checkout_update" => $"Bring the checkout of {team}'s {repo} repository on this computer up to date with origin's base branch: a fast-forward only; uncommitted changes or commits origin lacks leave it as it is.",
            "team_env_set" => new RpcArgs(args).Flag("remove", fromText: true)
                ? $"Remove environment variable {Text(args, "name")} from team {team}."
                : $"Set environment variable {Text(args, "name")} for team {team} (the value is not shown here).",
            "doctor_fix" => $"Run the health fix {Text(args, "fix")}. If it removes or archives something, its exact list is shown for another approval first.",
            "team_create" => $"Create team {Text(args, "name")} with " + (Text(args, "manager_cli") is { } managerCli ? $"a {managerCli} Manager" : "the default Manager and members (Settings > Teams)") +
                             RepoSummary(args) + ".",
            "team_repo_add" => $"Give team {team} the repository {(Text(args, "repo_url") is { } u ? ConciergeReadTools.OriginForDisplay(u) : Text(args, "repo_path"))}" +
                               (Text(args, "name") is { } n ? $" as {n}" : "") + (new RpcArgs(args).Flag("read_only", fromText: true) ? " (a read-only reference)." : " (writable: every member gets a clone)."),
            "team_repo_remove" => $"Take repository {Text(args, "name")} away from team {team} (its folder on this computer is kept).",
            "deliverable_close" => $"Close deliverable #{Text(args, "deliverable")} of team {team} without declaring it complete" + (Text(args, "reason") is { } r ? $": {r}" : "") + ".",
            "backup_now" => "Make a backup of the app's data now.",
            "host_task_run" => $"Ask to run the program {Text(args, "task")} of team {team} on this computer: {Text(args, "reason")}. It then waits for your Allow once / Always allow on its request like an agent's, unless you always allow it."
                + (args["runAnyway"] is System.Text.Json.Nodes.JsonValue anyway && anyway.TryGetValue<bool>(out var own) && own
                    ? " It runs on its own even when a run of the same program and values is already going."
                    : " When a run of the same program and values, or of a newer commit, is already going, it joins that run and gets its result."),
            "git_merge_team" => $"Merge team {team}'s branch into the base branch of its {repo} repository. The team's branches on origin whose work is then all in the base branch are deleted there (they stay in the team repository).",
            "backup_restore" => $"Restore the backup {Text(args, "backup")}: it is staged and replaces the app's data when the app restarts.",
            NetworkAllow => $"Let every agent and script of team {team} reach {Text(args, "host")?.ToLowerInvariant()} (the team's network allow list)" + (Text(args, "reason") is { } why ? $": {why}" : "") + ".",
            "backlog_dispatch" => $"Make a new team {Text(args, "new_team")} with " + (Text(args, "manager_cli") is { } dispatchCli ? $"a {dispatchCli} Manager" : "the default Manager and members (Settings > Teams)") +
                                  (Text(args, "repo_url") is { } du ? $" (cloning {ConciergeReadTools.OriginForDisplay(du)})" : Text(args, "repo_path") is { } dp ? $" (on the folder {dp})" : "") +
                                  $" and dispatch {Text(args, "item")} to it. It starts paid agent work.",
            _ => $"Run {tool}.",
        };
        return ConciergeReadTools.Scrub(text);
    }

    /// <summary>team_create's repositories as its plan names them: the main one (cloned or a folder) and the added ones, or none.</summary>
    private static string RepoSummary(JsonObject args)
    {
        static string Show(string item) => Teams.TeamRepos.IsAddress(item) ? "cloning " + ConciergeReadTools.OriginForDisplay(item) : "the folder " + item;
        var items = Concierge.ConciergeTools.RepoItems(new RpcArgs(args));
        if (items.Count == 0)
            return new RpcArgs(args).Flag("no_repo", fromText: true) ? ", with no repository (the app makes an empty one)" : ", with no repository given (refused: it asks for one or No repository)";
        return ", main repository " + Show(items[0]) + (items.Count > 1 ? "; adding " + string.Join(", ", items.Skip(1).Select(Show)) : "");
    }

    /// <summary>A string argument (or a number, as text), trimmed; null when absent or blank.</summary>
    internal static string? Text(JsonObject args, string name)
    {
        if (args[name] is not JsonValue v) return null;
        var s = v.TryGetValue<string>(out var str) ? str : v.TryGetValue<long>(out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        if (string.IsNullOrWhiteSpace(s)) return null;
        // Never clipped: a plan shows in full what will run (CompanionService refuses an argument over 8 KB).
        return s.Trim();
    }
}
