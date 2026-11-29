using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;

namespace Yawble.Core.Ui;

/// <summary>
/// The IPC methods of the screens. Every method name starts with one of <see cref="Prefixes"/>;
/// <see cref="RpcDispatcher"/> hands those here. Refusals come back as RPC errors with the reason as the person
/// reads it: policy refusals list every reason, one per line (code "policy_refused").
/// </summary>
public sealed class UiRpc(
    BusEngine bus,
    PolicyStore policies,
    MemberLayouts layouts,
    IModelCredentials credentials,
    IHostTerminals hostTerminals,
    IInteractiveSessions interactive,
    TerminalHub terminals,
    long? machineMemoryMb = null,
    Func<string, string, bool>? stopSandbox = null,
    Skills.SkillCatalog? skills = null,
    Monitor.StepFeed? steps = null,
    Monitor.CodeEvents? codeEvents = null)
{
    public static readonly string[] Prefixes = ["app.", "monitor.", "teams.", "members.", "bus.", "policy.", "credentials.", "hostTerminal.", "terminal.", "skills.", "triggers.", "git.", "docs.", "timeline.", "deliverables.", "goals.", "scripts.", "roles."];

    /// <summary>Other things that need the person, counted in app.overview's needsYou (the doctor's failing checks).</summary>
    public Func<int>? ExtraNeedsYou { get; set; }

    /// <summary>
    /// Whether this core publishes <see cref="Ui.ChangeEvents"/>. app.overview then says changeEvents: true, and a
    /// screen that hears it reads on those events and polls slowly; without it a screen polls as fast as it does for a
    /// core that sends none.
    /// </summary>
    public bool ChangeEvents { get; set; }

    /// <summary>teams.agents' agentModel per card: the model the member's pill names and where the name comes from.</summary>
    public Agents.MemberModels? Models { get; set; }

    /// <summary>
    /// The app's dispatcher as the current caller (RpcDispatcher.DispatchAsAsync), through which a decision option's
    /// action is applied, so it is the same call Team settings makes and is audited as that call. Unset: this class's own
    /// methods, unaudited (cores without an audit log).
    /// </summary>
    public Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>? Dispatch { get; set; }

    /// <summary>Whether this computer is a Mac: "Allow localhost (macOS)" applies only there. Tests set it.</summary>
    public Func<bool> IsMacOS { get; set; } = OperatingSystem.IsMacOS;

    /// <summary>The methods here, by prefix, and deliverableExtend under its contract name (also bus.deliverableExtend).</summary>
    public static bool Handles(string method) => Prefixes.Any(p => method.StartsWith(p, StringComparison.Ordinal)) || method is "deliverableExtend";

    /// <summary>{ teamId, team (id or name), repo? (an extra's name; absent: main), kind, commit?, branch?, file?, from?, to?, pr? } -> { url: string|null }.</summary>
    public const string WebLinkMethod = "git.webLink";

    /// <summary>Scripts, their files, versions and runs ("scripts."); null: not in this core.</summary>
    public ScriptsRpc? Scripts { get; set; }

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        if (ScriptsRpc.Handles(method))
            return await (Scripts ?? throw new RpcException("unavailable", "scripts are not available in this core")).DispatchAsync(method, p, ct);
        try
        {
            return method switch
            {
                "app.overview" => await OverviewAsync(ct),

                "monitor.snapshot" => await MonitorSnapshotAsync(ct),
                "monitor.messages" => await MonitorMessagesAsync(OptLong(p, "after") ?? 0, (int)(OptLong(p, "limit") ?? 200), ct),
                "monitor.steps" => MonitorSteps(OptLong(p, "after") ?? 0, (int)(OptLong(p, "sinceMinutes") ?? 30), (int)(OptLong(p, "limit") ?? 2000)),
                "monitor.codeEvents" => MonitorCodeEvents(p),

                "teams.list" => S(await bus.TeamsAsync(ct)),
                "teams.create" => await CreateTeamAsync(p, ct),
                // Settings > Teams: the default agents for new teams, the member-name list and its country.
                "teams.defaults" => S(await bus.TeamDefaultsAsync(ct)),
                "teams.setDefaults" => S(await SetTeamDefaultsAsync(p, ct)),
                "teams.generateNames" => await GenerateNamesAsync(p, ct),
                "teams.agents" => await AgentsAsync(Long(p, "teamId"), ct),
                // Settings > Teams > Roles: the role catalog; Team settings > Hiring: who the team's Manager may hire.
                "roles.list" => S(await bus.RolesAsync(ct)),
                "roles.save" => S(await bus.SaveRoleAsync(new RoleRow(OptStr(p, "name") ?? "", OptStr(p, "job") ?? "", OptStr(p, "agent") ?? "", OptStr(p, "model")),
                    OptStr(p, "originalName"), ct)),
                "roles.remove" => await Then(bus.RemoveRoleAsync(Str(p, "name"), ct)),
                "teams.hireList" => S(await bus.HireListAsync(await HireListTeamAsync(p, ct), ct)),
                "teams.setHireList" => S(await bus.SetHireListAsync(await HireListTeamAsync(p, ct), HireRows(p?["rows"]) ?? [], ct)),
                "docs.list" => Docs().List(await TeamNameOf(Long(p, "teamId"), ct), OptStr(p, "path")),
                "docs.read" => Docs().Read(await TeamNameOf(Long(p, "teamId"), ct), Str(p, "path")),
                "docs.write" => Docs().Write(await TeamNameOf(Long(p, "teamId"), ct), Str(p, "path"), Str(p, "text")),
                "docs.upload" => Docs().Upload(await TeamNameOf(Long(p, "teamId"), ct), OptStr(p, "path"), Str(p, "name"), Str(p, "base64"), p?["replace"]?.GetValue<bool>() == true),
                "docs.mkdir" => Docs().MakeFolder(await TeamNameOf(Long(p, "teamId"), ct), OptStr(p, "path"), Str(p, "name")),
                "docs.rename" => Docs().Rename(await TeamNameOf(Long(p, "teamId"), ct), Str(p, "path"), Str(p, "name")),
                "docs.delete" => await DeleteDocAsync(Long(p, "teamId"), Str(p, "path"), ct),
                // { teamId, path }: a text document becomes a pending backlog item (backlog.add's answer) and is removed, all or nothing.
                "docs.moveToBacklog" => await MoveDocToBacklogAsync(Long(p, "teamId"), Str(p, "path"), ct),
                "docs.folder" => new JsonObject { ["path"] = Docs().Root(await TeamNameOf(Long(p, "teamId"), ct)) },
                "teams.pause" => await Then(bus.PauseTeamAsync(await TeamNameOf(Long(p, "teamId"), ct), ct)),
                "teams.resume" => await Then(bus.ResumeTeamAsync(await TeamNameOf(Long(p, "teamId"), ct), ct)),
                "teams.quiet" => S(await bus.TeamQuietAsync(await TeamNameOf(Long(p, "teamId"), ct), ct)),
                "teams.archive" => await Then(bus.ArchiveTeamAsync(await TeamNameOf(Long(p, "teamId"), ct), ct)),
                "teams.unarchive" => await Then(bus.UnarchiveTeamAsync(await TeamNameOf(Long(p, "teamId"), ct), ct)),
                "teams.delete" => await DeleteTeamAsync(Long(p, "teamId"), Str(p, "confirm"), ct),
                "teams.reset" => S(await bus.ResetTeamAsync(await TeamNameOf(Long(p, "teamId"), ct),
                    (p?["members"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList(),
                    new TeamResetOptions(Flag(p, "dropWaiting"), Flag(p, "clearHome"), Flag(p, "removeClone"), Flag(p, "clearDocuments")), ct)),
                "teams.syncToBase" => await SyncSettingAsync(Long(p, "teamId"), p?["on"] is JsonValue sv && sv.TryGetValue<bool>(out var son) ? son : null, ct),
                "teams.push" => PushSetting(Long(p, "teamId"), p?["on"] is JsonValue pv && pv.TryGetValue<bool>(out var pon) ? pon : null),
                // { teamId } reads the team's deliverableExpiryDays (default 3), { teamId, days: 1-365 } sets it; both return { days }.
                "teams.deliverableExpiry" => await DeliverableExpiryAsync(p, ct),
                // { teamId } reads "Allow localhost (macOS)" (off by default), { teamId, on } sets it; both return { on }.
                "teams.localhost" => await LocalhostSettingAsync(p, ct),
                // Over the Cloud Link the names are shown and every value is TeamEnv.HiddenValue, on the read and on a save's
                // answer; a save that sends that text back for a variable keeps the variable's stored value.
                "teams.env" => S(EnvFor(await bus.TeamEnvAsync(await TeamNameOf(Long(p, "teamId"), ct), ct))),
                "teams.setEnv" => S(EnvFor(await bus.SetTeamEnvAsync(await TeamNameOf(Long(p, "teamId"), ct), EnvEntries(p), ct, hiddenValues: ViaCloud))),
                "teams.approvals" => S(await bus.TeamApprovalsAsync(await TeamNameOf(Long(p, "teamId"), ct), ct)),
                "teams.addApproval" => S(await bus.AddTeamApprovalAsync(await TeamNameOf(Long(p, "teamId"), ct), Str(p, "text"),
                    Provenance.Actor.Current?.User ?? Provenance.Actor.LocalUser, ct)),
                "teams.removeApproval" => await Then(bus.RemoveTeamApprovalAsync(await TeamNameOf(Long(p, "teamId"), ct), Long(p, "id"), ct)),
                "teams.repos" => await TeamReposListAsync(Long(p, "teamId"), ct),
                "teams.addRepo" => await AddRepoAsync(Long(p, "teamId"), p, ct),
                "teams.removeRepo" => await RemoveRepoAsync(Long(p, "teamId"), Str(p, "name"), ct),
                // A repository's provider override and link pattern (Team settings > Repositories).
                "teams.setRepo" => await SetRepoAsync(Long(p, "teamId"), p, ct),
                "git.webLink" => await WebLinkAsync(p, ct),

                "members.get" => S(await MemberAsync(Long(p, "memberId"), ct)),
                "members.add" => S(await bus.AddMemberAsync(Long(p, "teamId"), Str(p, "name"), Str(p, "cli"), ct)),
                "members.remove" => await RemoveMemberAsync(Long(p, "memberId"), ct),
                "members.update" => S(await bus.UpdateMemberAsync(Long(p, "memberId"), Str(p, "cli"), OptStr(p, "instructions") ?? "",
                    OptStr(p, "model") ?? "", OptStr(p, "credential") ?? "default", ct)),

                "bus.tellManager" => await TellManagerAsync(Long(p, "teamId"), OptStr(p, "text") ?? "", ct, Attachments.Read(p)),
                "bus.decisions" => await DecisionsAsync(Long(p, "teamId"), ct),
                // optionIndex (0-based, optional) picks one of the decision's options: its reply is the answer (text, when
                // also given, follows it), and its action, if any, is applied first as Team settings would (teams.localhost).
                "bus.answer" => await AnswerAsync(Long(p, "teamId"), Long(p, "seq"), OptionIndex(p) is not null ? OptStr(p, "text") ?? "" : Str(p, "text"),
                    ct, Attachments.Read(p), OptionIndex(p)),
                "bus.deliverables" => S(await bus.DeliverablesForScreenAsync(await ScreenTeamNameOf(Long(p, "teamId"), ct), (int)(OptLong(p, "limit") ?? 30), ct)),
                "bus.closeDeliverable" => S(await bus.CloseDeliverableAsync(await TeamNameOf(Long(p, "teamId"), ct), Long(p, "deliverable"), OptStr(p, "reason"), ct)),
                "bus.stopDeliverable" => new JsonObject { ["stopped"] = await bus.StopDeliverableAsync(await TeamNameOf(Long(p, "teamId"), ct), Long(p, "deliverable"), ct) },
                "bus.nudgeDeliverable" => S(await bus.NudgeDeliverableAsync(await TeamNameOf(Long(p, "teamId"), ct), Long(p, "deliverable"), OptStr(p, "note"), ct)),
                // Extend: resets an open deliverable's idle clock. teamId is optional (the deliverable names its team).
                "deliverableExtend" or "bus.deliverableExtend" => S(await ExtendAsync(p, ct)),
                // The Deliverables page: every team's deliverables, and one in full (reads only).
                "deliverables.list" => await DeliverablesListAsync(p, ct),
                "deliverables.get" => await DeliverableGetAsync(Long(p, "deliverable"), ct),
                // Goals: the person's names for what deliverables are for (the Goals page, a deliverable's goal picker).
                "goals.list" => GoalsJson(await bus.GoalsOverviewAsync(ct)),
                "goals.save" => GoalJson(await bus.SaveGoalAsync(OptLong(p, "id"), OptStr(p, "name"), OptStr(p, "description"), ct)),
                "goals.delete" => await DeleteGoalAsync(Long(p, "id"), ct),
                "goals.assign" => await AssignGoalAsync(p, ct),

                "policy.getGlobal" => policies.GetGlobal().ToJson(),
                "policy.saveGlobal" => await SaveGlobalAsync(p, ct),
                "policy.getMember" => await MemberPolicyAsync(Long(p, "memberId"), ct),
                "policy.saveOverride" => await SaveOverrideAsync(p, ct),
                "policy.previewLoosen" => await PreviewLoosenAsync(p, ct),
                "policy.saveLoosen" => await SaveLoosenAsync(p, ct),
                // The team's network allow list (0041): "Allow for this team" adds to it; the team's settings list it with Remove.
                "policy.teamHosts" => await TeamHostsAsync(Long(p, "teamId"), ct),
                "policy.removeTeamHost" => await RemoveTeamHostAsync(Long(p, "teamId"), Str(p, "host"), ct),
                // The team's folder list (0064): Team settings > Folders lists it, adds to it and removes from it; a folder
                // ask answered for the whole team adds to it too. Only the person adds or removes.
                "policy.teamFolders" => await TeamFoldersAsync(Long(p, "teamId"), ct),
                "policy.addTeamFolder" => await AddTeamFolderAsync(Long(p, "teamId"), Str(p, "path"), Str(p, "access"), ct),
                "policy.removeTeamFolder" => await RemoveTeamFolderAsync(Long(p, "teamId"), Str(p, "path"), ct),
                // The policy editors' check of each host typed: the floor's own rule, so the window never validates a second way.
                "policy.checkHosts" => CheckHosts(p),

                "credentials.status" => S(credentials.Status()),
                "credentials.setClaudeSetupToken" => Then(() => credentials.SetClaudeSetupToken(Str(p, "token"))),
                "credentials.setAnthropicApiKey" => Then(() => credentials.SetAnthropicApiKey(Str(p, "key"))),
                "credentials.setXaiApiKey" => Then(() => credentials.SetXaiApiKey(Str(p, "key"))),
                "credentials.remove" => Then(() => credentials.Remove(Str(p, "which"))),
                "credentials.setMode" => Then(() => credentials.SetMode(Str(p, "cli"), Str(p, "mode"))),

                "hostTerminal.start" => await StartHostTerminalAsync(Str(p, "kind"), ct),

                "terminal.attach" => terminals.Attach(Channel(p)),
                "terminal.input" => new JsonObject { ["accepted"] = terminals.Input(Channel(p), Encoding.UTF8.GetBytes(Str(p, "data"))) },
                "terminal.resize" => Done(() => terminals.Resize(Channel(p), (int)Long(p, "cols"), (int)Long(p, "rows"))),
                "terminal.banner" => await BannerAsync(Long(p, "memberId"), ct),
                "terminal.openInteractive" => await OpenInteractiveAsync(Long(p, "memberId"), SizeOf(p), ct),
                "terminal.stop" => await StopAsync(Long(p, "memberId"), ct),

                "skills.list" => S(Catalog().All()),
                "skills.save" => S(Catalog().Save(Str(p, "name"), Str(p, "description"),
                    (p?["roles"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? ""), Str(p, "body"),
                    p?["teamId"] is JsonValue t && t.TryGetValue<long>(out var team) ? team : null)),
                "skills.delete" => new JsonObject { ["deleted"] = Catalog().Delete(Long(p, "id")) },
                // A team skill's kept versions (team_retros: the Manager's retros and the person's edits), newest first; Restore.
                "skills.versions" => S(Catalog().Versions(Long(p, "teamId"), Str(p, "name"))),
                "skills.restore" => S(Catalog().Restore(Long(p, "id"))),
                "teams.lessons" => S(Catalog().Lessons(Long(p, "teamId"))),

                "triggers.list" => S(await bus.TriggersAsync(Long(p, "teamId"), ct)),
                "triggers.save" => S(await bus.SaveTriggerAsync(TriggerDraftOf(p), ct)),
                "triggers.delete" => new JsonObject { ["deleted"] = await bus.DeleteTriggerAsync(Long(p, "id"), ct) },
                "triggers.runNow" => S(await bus.RunTriggerNowAsync(Long(p, "id"), ct)),
                "triggers.preview" => TriggerPreview(TriggerDraftOf(p, preview: true).Schedule),

                // "repo": one of the team's writable extra repositories by name (0022); absent, the main one.
                "git.status" => await GitAsync(p, (r, id, name) => r.GitStatusAsync(id, name, ct, OptStr(p, "repo")), ct),
                "git.fetch" => await GitAsync(p, (r, id, name) => r.GitFetchAsync(id, name, ct, OptStr(p, "repo")), ct),
                "git.bringCurrent" => await GitAsync(p, (r, id, name) => r.GitBringBaseCurrentAsync(id, name, ct, OptStr(p, "repo")), ct),
                "git.merge" => await GitAsync(p, (r, id, name) => r.GitMergeTeamToBaseAsync(id, name, ct, OptStr(p, "repo")), ct),
                "git.sync" => await GitAsync(p, (r, id, name) => r.SyncNowAsync(id, name, ct), ct),
                "git.askTeam" => await AskTeamAsync(Long(p, "teamId"), ct, OptStr(p, "repo")),
                "git.deleteBranches" => await DeleteBranchesAsync(p, ct),
                "git.tidyPlan" => await TidyPlanAsync(p, ct),
                "git.branchRealign" => await BranchRealignAsync(p, ct),
                // The commit view: reads only.
                "git.commitShow" => await CommitShowAsync(p, ct),
                "git.commitDiff" => await CommitDiffAsync(p, ct),
            "git.commitsResolve" => await CommitsResolveAsync(p, ct),
                // The commits behind a count, and the previews of Merge to main and Delete: reads only.
                "git.commitRange" => await CommitRangeAsync(p, ct),
                "git.mergePreview" => await MergePreviewAsync(p, ct),
                "git.mergeDiff" => await MergeDiffAsync(p, ct),
                "git.deletePreview" => await DeletePreviewAsync(p, ct),
                _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
            };
        }
        catch (ArgumentException e) when (method.StartsWith("skills.", StringComparison.Ordinal))
        {
            throw new RpcException("bad_skill", e.Message);
        }
        catch (ArgumentException e) when (method.StartsWith("triggers.", StringComparison.Ordinal))
        {
            throw new RpcException("bad_trigger", e.Message);
        }
        catch (BusRefusal e)
        {
            throw new RpcException(e.Code, e.Message);
        }
        catch (Teams.DocumentsException e)
        {
            throw new RpcException(e.Code, e.Message);
        }
        catch (IOException e) when (method.StartsWith("docs.", StringComparison.Ordinal))
        {
            throw new RpcException("io", e.Message);
        }
        catch (UnauthorizedAccessException e) when (method.StartsWith("docs.", StringComparison.Ordinal))
        {
            throw new RpcException("io", e.Message);
        }
        catch (PolicyException e)
        {
            throw new RpcException("policy_refused", string.Join("\n", e.Errors));
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19)
        {
            throw new RpcException("exists", "that name is already taken");
        }
    }

    // ---------------------------------------------------------------- triggers

    /// <summary>triggers.save's parameters as a draft (also read by the script_trigger_set tool, so both read one shape).</summary>
    internal static TriggerDraft TriggerDraftOf(JsonObject? p, bool preview = false)
    {
        long? OptLong(string name) => p?[name] is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;
        bool Flag(string name, bool fallback) => p?[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        var fireAt = OptStr(p, "fireAt") is { Length: > 0 } at
            ? DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal)
            : (DateTimeOffset?)null;
        var schedule = new Triggers.TriggerSchedule(Str(p, "kind"), (int?)OptLong("intervalSec"), OptStr(p, "cron"), OptStr(p, "timezone"), fireAt);
        return new TriggerDraft(OptLong("id"), preview ? 0 : Long(p, "memberId"), preview ? "" : Str(p, "name"), schedule,
            preview ? "" : Str(p, "instruction"), Flag("onlyWhenIdle", true), Flag("enabled", true),
            OptStr(p, "wakeManager") ?? Triggers.WakeManagerPolicy.OnHandbackOrFailure,
            OptStr(p, "watchRoot") is { } root ? new Triggers.FolderWatch(root, OptStr(p, "watchPath") ?? "", OptStr(p, "watchGlob"),
                (int)(OptLong("quietSec") ?? Triggers.FolderWatch.DefaultQuietSec),
                // "Fire on": absent on a new trigger means added files; absent on an edit keeps the trigger's own.
                OptStr(p, "fireOn") ?? (OptLong("id") is null ? Triggers.FolderWatch.Added : "")) : null,
            OptStr(p, "eventName"));
    }

    private static JsonNode TriggerPreview(Triggers.TriggerSchedule s)
    {
        var now = DateTimeOffset.UtcNow;
        var error = Triggers.TriggerScheduling.Validate(s, s.Kind == Triggers.TriggerKinds.Once ? now : null);
        return new JsonObject
        {
            ["error"] = error,
            ["next"] = error is null ? S(Triggers.TriggerScheduling.Preview(s, now, 5)) : new JsonArray(),
        };
    }

    // ---------------------------------------------------------------- teams and agents

    private async Task<JsonNode?> OverviewAsync(CancellationToken ct)
    {
        // The team list's waiting counts and the questions counted here come from the same read of the open questions.
        var (teams, openByTeam) = await bus.TeamsOverviewAsync(ct);
        var needsYou = 0;
        var newest = new List<NeedsYouItem>(); // the OS notification names the newest thing waiting and its team
        foreach (var t in teams)
        {
            if (!openByTeam.TryGetValue(t.Name, out var open)) continue;
            needsYou += open.Count;
            foreach (var d in open)
                newest.Add(new(d.OccurredAt, "question", Bus.DecisionAsk.Read(d.Payload).Headline, t.Name));
        }
        needsYou += bus.Integrations?.PendingCount() ?? 0; // calls waiting for the person's approval
        NewestAsks(newest, teams);
        var networkAsks = bus.NetworkAsks?.PendingCount() ?? 0; // hosts agents were refused, waiting for the person (network.asks)
        needsYou += networkAsks;
        var toolAsks = bus.ToolAsks?.PendingCount() ?? 0; // tools agents asked the person to install (tools.asks)
        needsYou += toolAsks;
        var folderAsks = bus.FolderAsks?.PendingCount() ?? 0; // folders agents asked to read or write (folder.asks)
        needsYou += folderAsks;
        // Connections a service refused (needs reconnect): only the count here; names and reasons come from
        // integrations.connectionAttention, which the Cloud Link refuses like every integrations.connection* method.
        var reconnect = bus.Integrations?.ConnectionsNeedingReconnect().Count ?? 0;
        needsYou += reconnect;
        needsYou += bus.Repos?.SyncNotes().Count ?? 0; // a team branch that could not be brought up to its base
        // Failing health checks (Settings > Health). The doctor's Connections check reports needs_reconnect as a WARN,
        // so it is not counted twice with the line above.
        needsYou += ExtraNeedsYou?.Invoke() ?? 0;
        var overview = new JsonObject
        {
            ["slots"] = S(await bus.RunSlotsForScreenAsync(ct)),
            // The heavy-work lease: who holds it for what since when, and who waits (the Monitor's "Heavy work" line).
            ["heavy"] = S(await bus.LeaseSnapshotAsync(ct)),
            ["teams"] = S(teams),
            // Open questions waiting on the person, across every team (the tray and the window's badge).
            ["needsYou"] = needsYou,
            ["needsReconnect"] = reconnect,
            ["networkAsks"] = networkAsks,
            ["toolAsks"] = toolAsks,
            ["folderAsks"] = folderAsks,
            // Each question and request waiting for the person, newest first (at most 50): { kind, title, team, teamId, at }.
            // The window's bell lists them and marks their teams.
            ["alerts"] = new JsonArray([.. newest.OrderByDescending(n => n.At).Take(50).Select(n => (JsonNode)new JsonObject
            {
                ["kind"] = n.Kind,
                ["title"] = n.Title.Length <= 120 ? n.Title : n.Title[..120] + "…",
                ["team"] = n.Team,
                ["teamId"] = n.Team is null ? null : teams.FirstOrDefault(t => string.Equals(t.Name, n.Team, StringComparison.OrdinalIgnoreCase))?.Id,
                ["at"] = n.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            })]),
            // The newest question or request waiting for the person: { kind, title, team, at }; null when none has a time (or none waits).
            ["newest"] = newest.OrderByDescending(n => n.At).FirstOrDefault() is { } top
                ? new JsonObject { ["kind"] = top.Kind, ["title"] = top.Title.Length <= 120 ? top.Title : top.Title[..120] + "…", ["team"] = top.Team, ["at"] = top.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture) }
                : null,
        };
        // This core tells the screens when to read again (teams.changed, overview.changed).
        if (ChangeEvents) overview["changeEvents"] = true;
        return overview;
    }

    private sealed record NeedsYouItem(DateTimeOffset At, string Kind, string Title, string? Team);

    /// <summary>The approvals, network, tool and folder requests waiting for the person, each with its time, kind, short title and team.</summary>
    private void NewestAsks(List<NeedsYouItem> into, IReadOnlyList<TeamSummary> teams)
    {
        string? TeamName(long id) => teams.FirstOrDefault(t => t.Id == id)?.Name;
        void Add(string at, string kind, string title, string? team)
        {
            if (DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when)) into.Add(new(when, kind, title, team));
        }
        try
        {
            // A program an agent asks to run on this computer is its own kind, named by its command line.
            foreach (var a in bus.Integrations?.HostTasks?.Service.Store.PendingAsks() ?? [])
                Add(a.At, "program", Tasks.HostTaskRpc.AskTitle(a), TeamName(a.TeamId));
            foreach (var a in (bus.Integrations?.Asks(null, pendingOnly: true) ?? []).Where(a => !a.Integration.StartsWith("task:", StringComparison.Ordinal)))
                Add(a.At, "approval", $"{a.Integration} {a.Action ?? (a.Args.Count > 0 ? a.Args[0] : "")}".Trim(), TeamName(a.TeamId));
            foreach (var a in bus.NetworkAsks?.Asks() ?? []) Add(a.At, "host", a.Host, a.Team);
            foreach (var a in bus.ToolAsks?.Asks() ?? []) Add(a.At, "tool", a.Tool, a.Team);
            foreach (var a in bus.FolderAsks?.Asks() ?? []) Add(a.At, "folder", a.Path, a.Team);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { /* the counts stand; the notification just names nothing */ }
    }

    /// <summary>teams.hireList / teams.setHireList name the team as team (its id or name) or teamId.</summary>
    private async Task<long> HireListTeamAsync(JsonObject? p, CancellationToken ct)
    {
        if (OptLong(p, "teamId") is { } id) return id;
        if (OptLong(p, "team") is { } byId) return byId;
        var name = OptStr(p, "team") ?? throw new RpcException("bad_params", "team is required");
        return (await bus.TeamsAsync(ct)).FirstOrDefault(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))?.Id
            ?? throw new RpcException("no_such_team", $"there is no team {name}");
    }

    /// <summary>Hire list rows [{role, agent, model|null}] (null when the field is absent).</summary>
    private static List<HireListRow>? HireRows(JsonNode? rows) =>
        rows is JsonArray a
            ? a.Select(r => new HireListRow(OptStr(r as JsonObject, "role") ?? "", OptStr(r as JsonObject, "agent") ?? "", OptStr(r as JsonObject, "model"))).ToList()
            : null;

    /// <summary>
    /// teams.create {name, managerName?, managerCli?, members?: [{name, cli, model?, role?}], hireList?: [{role, agent, model}],
    /// repoPath? | repoUrl?}. What is not given comes from Settings > Teams (the saved Manager, the member rows ticked "On new
    /// teams", the default hire list); a member name that is a job word alone gets a first name from the member-name list,
    /// or the team is refused before anything is made. A member row's role names it (when it has no name), gives its agent
    /// (when it has none) and its standing job.
    /// </summary>
    private async Task<JsonNode?> CreateTeamAsync(JsonObject? p, CancellationToken ct)
    {
        var name = Str(p, "name");
        var members = p?["members"] is JsonArray given
            ? given.Select(n => (Name: n?["name"]?.GetValue<string>() ?? "", Cli: n?["cli"]?.GetValue<string>())).ToList()
            : null;
        var roles = p?["members"] is JsonArray withRoles ? withRoles.Select(n => OptStr(n as JsonObject, "role")).ToList() : null;
        var plan = await bus.PlanNewTeamAsync(OptStr(p, "managerName"), OptStr(p, "managerCli"), members, ct, roles, HireRows(p?["hireList"]));
        var repoPath = OptStr(p, "repoPath");
        if (OptStr(p, "repoUrl") is { Length: > 0 } url)
        {
            // A repository from a URL: cloned first (with the person's git), then used like a folder they picked.
            if ((await bus.TeamsAsync(ct)).Any(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)))
                throw new RpcException("exists", $"a team named {name.Trim()} already exists");
            var repos = bus.Repos ?? throw new RpcException("unavailable", "cloning needs the app's data folder");
            try { repoPath = await repos.CloneForTeamAsync(name.Trim(), url, ct); }
            catch (ArgumentException e) { throw new RpcException("clone_failed", e.Message); }
        }
        var teamId = await bus.CreatePlannedTeamAsync(name, plan, repoPath, ct);
        await SetNewTeamModelsAsync(teamId, plan, p, ct);
        return new JsonObject { ["teamId"] = teamId };
    }

    /// <summary>
    /// The models chosen in the New team dialog: managerModel, and members[i].model for the i-th member row (the plan keeps
    /// the rows' order; a job word alone got a first name added, so the row is found by its planned name). A blank model
    /// leaves the agent's default. Set like Member settings does (members.update), so the change log records it.
    /// </summary>
    private async Task SetNewTeamModelsAsync(long teamId, NewTeamPlan plan, JsonObject? p, CancellationToken ct)
    {
        static string Key(string n) { try { return Teams.MemberNames.IdFor(n); } catch (ArgumentException) { return n.Trim(); } }
        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (p?["members"] is JsonArray given)
            for (var i = 0; i < given.Count && i < plan.Members.Count; i++)
                if (OptStr(given[i] as JsonObject, "model")?.Trim() is { Length: > 0 } model) wanted[Key(plan.Members[i].Name)] = model;
        var managerModel = OptStr(p, "managerModel")?.Trim();
        if (wanted.Count == 0 && string.IsNullOrEmpty(managerModel)) return;
        foreach (var row in (await bus.AllMemberRowsAsync(ct)).Where(r => r.TeamId == teamId))
        {
            var model = row.Role == "manager" ? managerModel : wanted.GetValueOrDefault(Key(row.Name));
            if (!string.IsNullOrEmpty(model) && model != row.Model)
                await bus.UpdateMemberAsync(row.Id, row.Cli, row.Instructions, model, row.Credential, ct);
        }
    }

    /// <summary>teams.setDefaults {manager?: {name, cli}, members?: [{name, cli, onNewTeams}], memberNamesText?, country?, hireList?: [{role, agent, model}]} -> {saved, rejected}.</summary>
    private Task<TeamDefaultsSaved> SetTeamDefaultsAsync(JsonObject? p, CancellationToken ct)
    {
        var manager = p?["manager"] is JsonObject m
            ? new ManagerDefault(OptStr(m, "name") ?? "", OptStr(m, "cli") ?? "")
            : null;
        var members = p?["members"] is JsonArray rows
            ? rows.Select(r => new MemberDefault(OptStr(r as JsonObject, "name") ?? "", OptStr(r as JsonObject, "cli") ?? "claude",
                r?["onNewTeams"] is JsonValue v && v.TryGetValue<bool>(out var on) && on)).ToList()
            : null;
        var text = p?["memberNamesText"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : null;
        return bus.SetTeamDefaultsAsync(manager, members, text, OptStr(p, "country"), ct, HireRows(p?["hireList"]));
    }

    /// <summary>teams.generateNames {country} -> {names}: popular first names of the country from the Concierge's default agent, not saved.</summary>
    private async Task<JsonNode?> GenerateNamesAsync(JsonObject? p, CancellationToken ct)
    {
        var country = Teams.MemberNameList.Country(Str(p, "country")) ?? throw new RpcException("bad_country", $"'{Str(p, "country")}' is not a country of the list");
        var generate = bus.NameGenerator ?? throw new RpcException("unavailable", "generating names needs the app's agents");
        var names = await generate(country.Code, ct);
        return new JsonObject { ["names"] = new JsonArray(names.Select(n => (JsonNode?)n).ToArray()) };
    }

    private async Task<JsonNode?> AgentsAsync(long teamId, CancellationToken ct)
    {
        var cards = await bus.AgentCardsForScreenAsync(teamId, ct);
        var everyone = await bus.AllMemberRowsForScreenAsync(ct);
        var team = cards.FirstOrDefault()?.Member.Team;
        // A card carries its member's open question (DecisionId): who is asking needs no second read of the questions.
        var asking = cards.Where(c => c.DecisionId is not null).Select(c => c.Member.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The global policy and the team's network allow list are the same for every card: read once, not once per card.
        var shared = cards.Count == 0 ? null : policies.SharedOf(teamId);
        var reports = team is null ? new Dictionary<string, Message>() : await bus.LatestReportsAsync(team, ct);
        var list = new JsonArray();
        foreach (var card in cards)
        {
            var node = S(card)!.AsObject();
            node["attention"] = Attention(card, asking, reports);
            node["hasClone"] = Code.CodeHost.HasClone(bus.Repos, card.Member);
            // A script's member's tile is the script's (scripts.get), not an agent's.
            node["kind"] = bus.ScriptMembers?.IsScriptMember(card.Member.Id) == true ? "script" : "agent";
            if (Models is { } models) node["agentModel"] = Agents.MemberModels.Json(models.For(card.Member));
            try
            {
                var effective = policies.Effective(card.Member.Id, layouts.For(card.Member, everyone), machineMemoryMb, shared!);
                node["net"] = PolicyBanner.Net(effective.Policy);
                node["wallTimeout"] = PolicyBanner.Duration(effective.Policy.Compute.WallTimeoutSec);
                node["loosened"] = S(effective.Policy.Loosened);
                node["policyProblems"] = S(effective.Violations);
            }
            catch (Exception e) when (e is PolicyException or ArgumentException)
            {
                node["policyProblems"] = new JsonArray(JsonValue.Create(e.Message));
            }
            list.Add(node);
        }
        return list;
    }

    /// <summary>
    /// What the member needs from a person, loudest first: "decision" (a question of its is open), "blocked" (its last
    /// report said it is blocked), "failed" (its last run failed), "stopped" (the person stopped its last run: shown
    /// quietly, not as a failure); null when nothing. The faces' rings show it.
    /// </summary>
    /// <summary>
    /// monitor.snapshot: every team as the Monitor draws it, [{ id, name, members }], in the order app.overview lists
    /// the teams. A member is its card as teams.agents sends it with its attention, without what only the team page
    /// shows (policy, model, clone): the Monitor asks once for all the teams and nothing is worked out that it does not draw.
    /// </summary>
    private async Task<JsonNode?> MonitorSnapshotAsync(CancellationToken ct)
    {
        var list = new JsonArray();
        foreach (var team in await bus.MonitorSnapshotAsync(ct))
        {
            var asking = team.Cards.Where(c => c.DecisionId is not null).Select(c => c.Member.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var members = new JsonArray();
            foreach (var card in team.Cards)
            {
                var node = S(card)!.AsObject();
                node["attention"] = Attention(card, asking, team.Reports);
                members.Add(node);
            }
            list.Add(new JsonObject { ["id"] = team.Id, ["name"] = team.Name, ["members"] = members });
        }
        return list;
    }

    internal static string? Attention(AgentCard card, IReadOnlySet<string> asking, IReadOnlyDictionary<string, Message> reports)
    {
        if (asking.Contains(card.Member.Name)) return "decision";
        if (card.State == "running") return null;
        if (reports.TryGetValue(card.Member.Name, out var last) && last.Type == MessageTypes.Blocked) return "blocked";
        if (card.LastRunStopped) return "stopped";
        return card.LastRunFailed ? "failed" : null;
    }

    /// <summary>
    /// The Monitor's feed: bus messages in plain words. Each says its kind (instruction, completed, failed, handback,
    /// progress, blocked, decision, done), the team and member it is about (an instruction's addressee, a report's
    /// sender), who sent it (person, host or a member), a short text, and its deliverable.
    /// </summary>
    private async Task<JsonNode?> MonitorMessagesAsync(long after, int limit, CancellationToken ct)
    {
        var (end, messages) = await bus.MessagesPageAsync(after, limit, ct);
        var list = new JsonArray();
        foreach (var m in messages)
            if (MonitorRow(m) is { } row) list.Add(row);
        return new JsonObject { ["end"] = end, ["messages"] = list };
    }

    /// <summary>
    /// monitor.steps {after?, sinceMinutes?, limit?}: the members' steps read from their runs' transcripts
    /// (Monitor/StepFeed), {end, pending, steps: [{id, at, team, member, run, kind, tool, target}]}. Without a feed
    /// (no data folder) there are none.
    /// </summary>
    private JsonObject MonitorSteps(long after, int sinceMinutes, int limit)
    {
        if (steps is null) return new JsonObject { ["end"] = after, ["pending"] = false, ["steps"] = new JsonArray() };
        var (end, list, pending) = steps.Read(after, sinceMinutes, limit);
        var array = new JsonArray();
        foreach (var s in list) array.Add(s.ToJson());
        return new JsonObject { ["end"] = end, ["pending"] = pending, ["steps"] = array };
    }

    /// <summary>
    /// monitor.codeEvents {team?, since?, until?, after?, limit?}: what really reached the team repository (see
    /// Monitor/CodeEvents), oldest first: [{id, kind: commit|merge-team|landed|push, team, member?, branch, sha, message,
    /// files: [{path, status, oldPath?}], at, recordedAt, deliverableId?, into?, branches?}]. since/until are ISO times
    /// filtering <c>at</c>; after is an id cursor. Without a store there are none.
    /// </summary>
    private JsonArray MonitorCodeEvents(JsonObject? p)
    {
        var array = new JsonArray();
        if (codeEvents is null) return array;
        static DateTimeOffset? Time(JsonObject? p, string key)
        {
            if (OptStr(p, key) is not { } text) return null;
            return DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
                ? t : throw new RpcException("bad_params", $"{key} must be an ISO time");
        }
        foreach (var e in codeEvents.Read(OptStr(p, "team"), Time(p, "since"), Time(p, "until"), OptLong(p, "after") ?? 0, (int)(OptLong(p, "limit") ?? 2000)))
            array.Add(e.ToJson());
        return array;
    }

    internal static JsonObject? MonitorRow(Message m)
    {
        static (string? Team, string? Member) Split(string qualified) =>
            qualified.IndexOf('/') is > 0 and var i ? (qualified[..i], qualified[(i + 1)..]) : (null, null);
        JsonObject? payload = null;
        try { payload = JsonNode.Parse(m.Payload) as JsonObject; } catch (JsonException) { }
        string? Field(string name) => payload?[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

        string kind;
        string? text;
        (string? team, string? member) about;
        if (m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal))
        {
            kind = "instruction";
            about = Split(m.Type[MessageTypes.InstructionPrefix.Length..]);
            text = Field("text");
        }
        else
        {
            (kind, text) = m.Type switch
            {
                MessageTypes.Completed => ("completed", Field("reason")),
                // A run the person stopped is recorded failed with class "stopped": the feed says "stopped".
                MessageTypes.Failed => (Field("failureClass") == FailureClasses.Stopped ? "stopped" : "failed", Field("reason")),
                MessageTypes.Handback => ("handback", Field("delivered")),
                MessageTypes.Progress => ("progress", Field("status")),
                MessageTypes.Blocked => ("blocked", Field("reason")),
                MessageTypes.NeedsDecision => ("decision", Field("question")),
                MessageTypes.DeliverableCompleted => ("done", Field("delivered")),
                _ => ("other", null),
            };
            if (kind == "other") return null;
            about = Split(m.Source);
        }
        if (about.team is null) return null;
        var from = m.Source is MessageTypes.PersonSource or MessageTypes.HostSource ? m.Source : Split(m.Source).Member ?? m.Source;
        if (text is { Length: > 240 }) text = text[..240] + "…";
        var row = new JsonObject
        {
            ["seq"] = m.Seq, ["kind"] = kind, ["team"] = about.team, ["member"] = about.member, ["from"] = from,
            ["text"] = text, ["deliverable"] = m.CorrelationId, ["at"] = m.OccurredAt.ToString("O"),
        };
        // A run's end row says how it ended: failureClass is null for a completed run.
        if (m.Type is MessageTypes.Failed or MessageTypes.Completed)
            row["failureClass"] = m.Type == MessageTypes.Failed ? Field("failureClass") ?? FailureClasses.Failed : null;
        return row;
    }

    private async Task<MemberRow> MemberAsync(long memberId, CancellationToken ct) =>
        await bus.MemberAsync(memberId, ct) ?? throw new RpcException("no_such_member", $"there is no member {memberId}");

    private async Task<JsonNode?> RemoveMemberAsync(long memberId, CancellationToken ct)
    {
        if (terminals.IsLive(TerminalHub.MemberChannel(memberId)))
            throw new RpcException("running", "close the agent's interactive session first");
        await bus.RemoveMemberAsync(memberId, ct);
        return new JsonObject { ["removed"] = memberId };
    }

    private async Task<JsonNode?> TellManagerAsync(long teamId, string text, CancellationToken ct,
        IReadOnlyList<(string Name, byte[] Bytes)>? images = null)
    {
        images ??= [];
        if (string.IsNullOrWhiteSpace(text) && images.Count > 0) text = images.Count == 1 ? "Look at this image." : "Look at these images.";
        if (string.IsNullOrWhiteSpace(text)) throw new RpcException("empty", "write the instruction");
        var manager = (await bus.AgentCardsAsync(teamId, ct)).Select(c => c.Member).SingleOrDefault(m => m.Role == "manager")
            ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        if (images.Count > 0)
        {
            // The team's documents: every member of the team can read them (YAWBLE_TEAM_DOCS), and the person sees them there.
            var repos = bus.Repos ?? throw new RpcException("unavailable", "images need the app's data folder");
            text = Attachments.WithImages(text, Attachments.Save(Path.Combine(repos.TeamRoot(manager.Team), Teams.TeamDocuments.Folder), images));
        }
        var message = await bus.PersonTellAsync(manager.Team, manager.Name, text.Trim(), null, ct);
        return new JsonObject { ["seq"] = message.Seq, ["deliverable"] = message.CorrelationId };
    }

    // ---------------------------------------------------------------- the Git dialog (the person's buttons only)

    private async Task<(Teams.TeamRepos Repos, TeamSummary Team)> GitTeamAsync(long teamId, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("no_repositories", "this core has no team repositories (no app data folder)");
        var team = (await bus.TeamsAsync(ct)).SingleOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        return (repos, team);
    }

    private async Task<JsonNode?> GitAsync<T>(JsonObject? p, Func<Teams.TeamRepos, long, string, Task<T>> action, CancellationToken ct)
    {
        var (repos, team) = await GitTeamAsync(Long(p, "teamId"), ct);
        try
        {
            return S(await action(repos, team.Id, team.Name));
        }
        catch (Exception e) when (e is Teams.GitException or ArgumentException or InvalidOperationException)
        {
            throw new RpcException("git_failed", e.Message);
        }
    }

    /// <summary>
    /// git.deleteBranches {teamId, repo?, branches, remote, unmergedOk?, confirm?}, two-step like the Concierge's
    /// git_branches_delete. Without confirm: {plan, token, empty}, nothing changed. With confirm: the plan is made again and
    /// run only when its key is the token shown, {result}; otherwise error "stale" (show the plan again).
    /// </summary>
    private async Task<JsonNode?> DeleteBranchesAsync(JsonObject? p, CancellationToken ct)
    {
        static List<string> Names(JsonObject? p, string key) =>
            (p?[key] as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0).Distinct().ToList();
        var branches = Names(p, "branches");
        // An empty list would mean "every merged branch" to the planner: the dialog always names them.
        if (branches.Count == 0) throw new RpcException("bad_params", "name the branches to delete");
        var (repos, team) = await GitTeamAsync(Long(p, "teamId"), ct);
        var members = (await bus.AgentCardsAsync(team.Id, ct)).Select(c => c.Member.Name).ToList();
        Teams.TeamGitDelete done;
        try
        {
            done = await repos.GitDeleteBranchesAsync(team.Id, team.Name, members, OptStr(p, "repo"), branches, Flag(p, "remote"), Names(p, "unmergedOk"), OptStr(p, "confirm"), ct);
        }
        catch (Exception e) when (e is Teams.GitException or ArgumentException or InvalidOperationException)
        {
            throw new RpcException("git_failed", e.Message);
        }
        if (done.Stale) throw new RpcException("stale", "The branches changed since the list was shown; nothing was deleted. Look at the new list and confirm again.");
        return done.Result is { } result
            ? new JsonObject { ["result"] = result }
            : new JsonObject { ["plan"] = done.Plan, ["token"] = done.Token, ["empty"] = done.Empty };
    }

    /// <summary>The team of a tidy call, by teamId (as every git RPC) or by its name (team).</summary>
    private async Task<(Teams.TeamRepos Repos, TeamSummary Team)> TidyTeamAsync(JsonObject? p, CancellationToken ct)
    {
        if (OptLong(p, "teamId") is { } id) return await GitTeamAsync(id, ct);
        var name = OptStr(p, "team") ?? throw new RpcException("bad_params", "teamId (or team) is required");
        var team = (await bus.TeamsAsync(ct)).FirstOrDefault(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                   ?? throw new RpcException("no_such_team", $"there is no team '{name}'");
        return await GitTeamAsync(team.Id, ct);
    }

    /// <summary>
    /// git.tidyPlan {teamId | team} -> {repos:[{repo, branches:[{name, where:[local|origin|clone:&lt;member&gt;], class, proof?,
    /// commits?[{sha,subject}], teamSha?, cloneSha?, member?}], notes?}]}. Reads only.
    /// </summary>
    private async Task<JsonNode?> TidyPlanAsync(JsonObject? p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        Teams.TeamGitTidyPlan plan;
        try
        {
            plan = await repos.GitTidyPlanAsync(team.Id, team.Name, ct);
        }
        catch (Exception e) when (e is Teams.GitException or ArgumentException or InvalidOperationException or IOException)
        {
            throw new RpcException("git_failed", e.Message);
        }
        return TidyPlanJson(plan);
    }

    /// <summary>The tidy plan in the window's contract (git.tidyPlan): absent optional fields are left out.</summary>
    public static JsonObject TidyPlanJson(Teams.TeamGitTidyPlan plan)
    {
        var list = new JsonArray();
        foreach (var r in plan.Repos)
        {
            var branches = new JsonArray();
            foreach (var b in r.Branches)
            {
                var o = new JsonObject { ["name"] = b.Name, ["where"] = new JsonArray(b.Where.Select(w => (JsonNode?)w).ToArray()), ["class"] = b.Class };
                if (b.Proof is not null) o["proof"] = b.Proof;
                if (b.Commits is not null) o["commits"] = new JsonArray(b.Commits.Select(c => (JsonNode?)new JsonObject { ["sha"] = c.Sha, ["subject"] = c.Subject }).ToArray());
                if (b.TeamSha is not null) o["teamSha"] = b.TeamSha;
                if (b.CloneSha is not null) o["cloneSha"] = b.CloneSha;
                if (b.Member is not null) o["member"] = b.Member;
                branches.Add(o);
            }
            var repo = new JsonObject { ["repo"] = r.Repo, ["baseBranch"] = r.BaseBranch, ["branches"] = branches };
            if (r.Notes.Count > 0) repo["notes"] = new JsonArray(r.Notes.Select(n => (JsonNode?)n).ToArray());
            list.Add(repo);
        }
        return new JsonObject { ["repos"] = list };
    }

    /// <summary>
    /// git.branchRealign {teamId | team, repo, member, expectOld?, expectNew?} -> {oldSha, newSha, ...}: the window asked
    /// the person's yes. Refused with code <c>running</c> while the member runs (or has its interactive session open),
    /// <c>stale</c> when the commits are not the ones shown, and the other refusals' own codes.
    /// </summary>
    private async Task<JsonNode?> BranchRealignAsync(JsonObject? p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var memberName = OptStr(p, "member") is { Length: > 0 } m ? m : throw new RpcException("bad_params", "member is required");
        var member = (await bus.AgentCardsAsync(team.Id, ct)).Select(c => c.Member).FirstOrDefault(x => string.Equals(x.Name, memberName.Trim(), StringComparison.OrdinalIgnoreCase))
                     ?? throw new RpcException("no_such_member", $"{team.Name} has no member '{memberName}'");
        Teams.TeamGitRealign done;
        try
        {
            done = await repos.GitBranchRealignAsync(team.Id, team.Name, OptStr(p, "repo"), member.Name, async token =>
                await bus.ActiveRunOfAsync(member.Id, token) is { } run ? $"run {run}"
                : terminals.IsLive(TerminalHub.MemberChannel(member.Id)) ? "its interactive session is open" : null,
                expectOld: OptStr(p, "expectOld"), expectNew: OptStr(p, "expectNew"), ct: ct);
        }
        catch (Teams.TeamGitRefusal e)
        {
            throw new RpcException(e.Code, e.Message);
        }
        catch (Exception e) when (e is Teams.GitException or ArgumentException or InvalidOperationException or IOException)
        {
            throw new RpcException("git_failed", e.Message);
        }
        return new JsonObject
        {
            ["oldSha"] = done.OldSha, ["newSha"] = done.NewSha, ["branch"] = done.Branch, ["repo"] = done.Repo, ["member"] = done.Member,
            ["originOldSha"] = done.OriginOldSha, ["originUpdated"] = done.OriginUpdated, ["changed"] = done.Changed, ["message"] = done.Message,
        };
    }

    /// <summary>
    /// git.commitShow {team | teamId, sha, repo?}: a commit of the team's repository, read with plain git: what it
    /// is, where it is, its files. {found: false, goneReason, sha} when git does not have it. codeShown is true here; the
    /// Cloud Link sets it false when members' code is not shown to cloud viewers (and refuses git.commitDiff).
    /// </summary>
    private async Task<JsonNode?> CommitShowAsync(JsonObject? p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var sha = OptStr(p, "sha") ?? throw new RpcException("bad_params", "sha is required");
        return await CommitCallAsync(async () => (await repos.GitCommitShowAsync(team.Id, team.Name, sha, ct, OptStr(p, "repo"))).ToJson());
    }

    /// <summary>
    /// git.commitDiff {team | teamId, sha, path, repo?}: one file's diff in the commit (a merge: against its first
    /// parent), as hunks of lines for side-by-side and inline views; binary or too large: a summary and no hunks.
    /// Errors: gone (git no longer has the commit), no_such_file (the commit does not change that path).
    /// </summary>
    private async Task<JsonNode?> CommitDiffAsync(JsonObject? p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var sha = OptStr(p, "sha") ?? throw new RpcException("bad_params", "sha is required");
        var path = OptStr(p, "path") ?? throw new RpcException("bad_params", "path is required");
        return await CommitCallAsync(async () => (await repos.GitCommitDiffAsync(team.Id, team.Name, sha, path, ct, OptStr(p, "repo"))).ToJson());
    }

    /// <summary>
    /// git.commitsResolve {team? | teamId?, ids:[...]}: which of a batch of 7-40 digit hex IDs are commits of the
    /// team's repositories (no team: every team's), {max, results:[{id, valid, matches:[{team, teamId, repo, fullId,
    /// shortId, title, pushed}]}], errors?}. At most <see cref="Teams.TeamRepos.MaxResolveIds"/> distinct IDs. Reads only.
    /// </summary>
    private async Task<JsonNode?> CommitsResolveAsync(JsonObject? p, CancellationToken ct)
    {
        if (p?["ids"] is not JsonArray array) throw new RpcException("bad_params", "ids is required: an array of commit IDs");
        var ids = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var s)) throw new RpcException("bad_params", "ids holds strings only");
            ids.Add(s);
        }
        Teams.TeamRepos repos;
        List<(long, string)> teams;
        if (OptLong(p, "teamId") is not null || OptStr(p, "team") is not null)
        {
            var (r, team) = await TidyTeamAsync(p, ct);
            repos = r;
            teams = [(team.Id, team.Name)];
        }
        else
        {
            repos = bus.Repos ?? throw new RpcException("no_repositories", "this core has no team repositories (no app data folder)");
            teams = [.. (await bus.TeamsAsync(ct)).Select(t => (t.Id, t.Name))];
        }
        return await CommitCallAsync(async () => (await repos.ResolveCommitIdsAsync(teams, ids, ct)).ToJson());
    }

    /// <summary>git.commitRange {team | teamId, repo?, from, to, limit?}: the commits on to that from lacks (the pair a count gives), newest first.</summary>
    private async Task<JsonNode?> CommitRangeAsync(JsonObject? p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var from = OptStr(p, "from") ?? throw new RpcException("bad_params", "from is required");
        var to = OptStr(p, "to") ?? throw new RpcException("bad_params", "to is required");
        var limit = OptLong(p, "limit") is { } l ? (int)Math.Clamp(l, 1, Teams.GitPreviews.MaxLimit) : (int?)null;
        return await CommitCallAsync(async () => S(await repos.GitCommitRangeAsync(team.Id, team.Name, from, to, limit, ct, OptStr(p, "repo")))!.AsObject());
    }

    /// <summary>git.mergePreview {team | teamId, repo?}: what Merge to main would do, its commits and combined diff; nothing moves.</summary>
    private async Task<JsonNode?> MergePreviewAsync(JsonObject? p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        return await CommitCallAsync(async () =>
        {
            var preview = await repos.GitMergePreviewAsync(team.Id, team.Name, ct, OptStr(p, "repo"));
            var o = S(preview)!.AsObject();
            o["files"] = new JsonArray([.. preview.Files.Select(f => (JsonNode)f.ToJson())]);
            return o;
        });
    }

    /// <summary>git.mergeDiff {team | teamId, repo?, from, to, path}: one file of a merge preview's combined diff, shaped as git.commitDiff.</summary>
    private async Task<JsonNode?> MergeDiffAsync(JsonObject? p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var from = OptStr(p, "from") ?? throw new RpcException("bad_params", "from is required");
        var to = OptStr(p, "to") ?? throw new RpcException("bad_params", "to is required");
        var path = OptStr(p, "path") ?? throw new RpcException("bad_params", "path is required");
        return await CommitCallAsync(async () => (await repos.GitMergeDiffAsync(team.Id, team.Name, from, to, path, ct, OptStr(p, "repo"))).ToJson());
    }

    /// <summary>git.deletePreview {team | teamId, repo?, branch}: what deleting the local branch loses.</summary>
    private async Task<JsonNode?> DeletePreviewAsync(JsonObject? p, CancellationToken ct)
    {
        var (repos, team) = await TidyTeamAsync(p, ct);
        var branch = OptStr(p, "branch") ?? throw new RpcException("bad_params", "branch is required");
        return await CommitCallAsync(async () => S(await repos.GitDeletePreviewAsync(team.Id, team.Name, branch, ct, OptStr(p, "repo")))!.AsObject());
    }

    private static async Task<JsonNode?> CommitCallAsync(Func<Task<JsonObject>> read)
    {
        try
        {
            return await read();
        }
        catch (Teams.TeamGitRefusal e)
        {
            throw new RpcException(e.Code, e.Message);
        }
        catch (ArgumentException e)
        {
            throw new RpcException("bad_params", e.Message);
        }
        catch (Exception e) when (e is Teams.GitException or InvalidOperationException or IOException)
        {
            throw new RpcException("git_failed", e.Message);
        }
    }

    /// <summary>Tells the Manager to bring the team branch current with the base (Yawble ask-team), as a new deliverable.</summary>
    private async Task<JsonNode?> AskTeamAsync(long teamId, CancellationToken ct, string? repo = null)
    {
        var (repos, team) = await GitTeamAsync(teamId, ct);
        string text;
        try
        {
            text = await repos.GitAskTeamTextAsync(team.Id, team.Name, ct, repo);
        }
        catch (Exception e) when (e is Teams.GitException or InvalidOperationException)
        {
            throw new RpcException("git_failed", e.Message);
        }
        return await TellManagerAsync(teamId, text, ct);
    }

    private static bool Flag(JsonObject? p, string name) => p?[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>Reads, or sets, whether the team's branches are pushed to its repository's origin after runs.</summary>
    private JsonNode PushSetting(long teamId, bool? on)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        if (on is { } v) repos.SetPushesToOrigin(teamId, v);
        return new JsonObject { ["on"] = repos.PushesToOrigin(teamId), ["origin"] = repos.RepoOf(teamId)?.Path };
    }

    /// <summary>
    /// teams.localhost: reads, or sets with "on" (true or false; anything else is refused), the team's "Allow localhost
    /// (macOS)". A set is audited and is a full-access change (RemoteAccess: refused for a Visitor).
    /// </summary>
    private async Task<JsonNode> LocalhostSettingAsync(JsonObject? p, CancellationToken ct)
    {
        bool? on = null;
        if (p?["on"] is { } raw)
        {
            if (raw is not JsonValue v || !v.TryGetValue<bool>(out var b)) throw new RpcException("bad_request", "on must be true or false");
            on = b;
        }
        return new JsonObject { ["on"] = await bus.TeamLocalhostAsync(await TeamNameOf(Long(p, "teamId"), ct), on, ct) };
    }

    /// <summary>
    /// Reads, or sets, "Bring branches up to the base before new work" (on by default), with what the team page shows:
    /// the note of a sync that could not be done (with its files) and how far the team branch is behind its base (read-only
    /// git in the team repository: no fetch).
    /// </summary>
    private async Task<JsonNode> SyncSettingAsync(long teamId, bool? on, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        if (on is { } v) repos.SetSyncsToBase(teamId, v);
        Teams.TeamBehind? behind = null;
        if ((await bus.TeamsForScreenAsync(ct)).FirstOrDefault(t => t.Id == teamId) is { } team)
        {
            try { behind = await repos.BehindBaseAsync(teamId, team.Name, DateTimeOffset.UtcNow, ct); }
            catch (Exception e) when (e is Teams.GitException or IOException or InvalidOperationException) { }
        }
        return new JsonObject
        {
            ["on"] = repos.SyncsToBase(teamId), ["note"] = repos.SyncNote(teamId),
            ["baseBranch"] = repos.RepoOf(teamId)?.BaseBranch,
            ["behind"] = behind is { Behind: > 0 } b ? new JsonObject { ["teamBranch"] = b.TeamBranch, ["count"] = b.Behind, ["text"] = b.Text, ["from"] = b.Range?.From, ["to"] = b.Range?.To } : null,
        };
    }

    /// <summary>The team's repositories: its main one (the run's cwd) and the others by name (0022).</summary>
    private async Task<JsonNode> TeamReposListAsync(long teamId, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        var extras = new JsonArray();
        foreach (var e in repos.ExtrasOf(teamId)) extras.Add(await ExtraRepoJsonAsync(repos, teamId, e, ct));
        return new JsonObject { ["main"] = await MainRepoJsonAsync(repos, teamId, ct), ["extras"] = extras };
    }

    /// <summary>teams.repos' main entry, or null before the team's repository is made. Its origin (redacted) shows which repository it is.</summary>
    private static async Task<JsonObject?> MainRepoJsonAsync(Teams.TeamRepos repos, long teamId, CancellationToken ct)
    {
        if (repos.RepoOf(teamId) is not { } main) return null;
        var host = await repos.HostViewAsync(teamId, Teams.TeamRepos.MainRepoName, ct);
        var origin = host.Origin is null ? null : Teams.PersonGitPush.Redact(host.Origin);
        var o = new JsonObject
        {
            ["path"] = main.Path, ["baseBranch"] = main.BaseBranch, ["managed"] = main.Managed, ["origin"] = origin,
            ["name"] = origin is null ? null : Teams.TeamRepos.SuggestRepoName(origin),
        };
        AddHost(o, host);
        return o;
    }

    /// <summary>One entry of teams.repos' extras.</summary>
    private static async Task<JsonObject> ExtraRepoJsonAsync(Teams.TeamRepos repos, long teamId, Teams.ExtraRepo e, CancellationToken ct)
    {
        var o = new JsonObject { ["name"] = e.Name, ["path"] = e.Path, ["writable"] = e.Writable, ["baseBranch"] = e.BaseBranch, ["source"] = e.Source };
        AddHost(o, await repos.HostViewAsync(teamId, e.Name, ct));
        return o;
    }

    /// <summary>
    /// A repository's provider fields: provider = the person's OVERRIDE (null: detected),
    /// providerDetected = what the origin says, linkPattern, prSupported and prUnavailable (why not, or null).
    /// </summary>
    private static void AddHost(JsonObject o, Teams.RepoHostView h)
    {
        o["provider"] = h.Override is { } k ? Teams.RepoProviders.WireName(k) : null;
        o["providerDetected"] = Teams.RepoProviders.WireName(h.Detected);
        o["linkPattern"] = h.LinkPattern;
        o["prSupported"] = h.PrSupported;
        o["prUnavailable"] = h.PrUnavailable;
    }

    /// <summary>
    /// teams.setRepo { teamId, name (an extra's name; absent, null or "main": the main repository), provider (github,
    /// gitlab, bitbucket, azuredevops, gitea, none; null, "" or "auto": no override, detect), linkPattern (null or "":
    /// none) } -> the repository's entry as in teams.repos, or {} when the main repository is not made yet.
    /// </summary>
    private async Task<JsonNode?> SetRepoAsync(long teamId, JsonObject? p, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        await TeamNameOf(teamId, ct);
        var wire = OptStr(p, "provider");
        Teams.RepoProviderKind? provider = null;
        if (!string.IsNullOrWhiteSpace(wire) && !string.Equals(wire.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            provider = Teams.RepoProviders.FromWire(wire) ?? throw new RpcException("invalid", $"unknown provider '{wire}': use github, gitlab, bitbucket, azuredevops, gitea or none");
        var name = OptStr(p, "name");
        try { repos.SetHostSetting(teamId, name, provider, OptStr(p, "linkPattern")); }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        if (!string.IsNullOrWhiteSpace(name) && repos.ExtrasOf(teamId).FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)) is { } extra)
            return await ExtraRepoJsonAsync(repos, teamId, extra, ct);
        return await MainRepoJsonAsync(repos, teamId, ct) ?? new JsonObject();
    }

    /// <summary>git.webLink: the web address of a commit, branch, file, compare or pull request, or { url: null }.</summary>
    private async Task<JsonNode?> WebLinkAsync(JsonObject? p, CancellationToken ct)
    {
        // team: the team's id or its name (teamId also taken).
        long? id = OptLong(p, "teamId") ?? OptLong(p, "team");
        if (id is null && OptStr(p, "team") is { } t && long.TryParse(t, out var parsed)) id = parsed;
        var (repos, team) = id is { } teamId ? await GitTeamAsync(teamId, ct) : await TidyTeamAsync(p, ct);
        var kind = OptStr(p, "kind")?.Trim().ToLowerInvariant() switch
        {
            "commit" => Teams.WebLinkKind.Commit,
            "branch" => Teams.WebLinkKind.Branch,
            "file" => Teams.WebLinkKind.File,
            "compare" => Teams.WebLinkKind.Compare,
            "pr" => Teams.WebLinkKind.Pr,
            var k => throw new RpcException("bad_params", $"kind must be commit, branch, file, compare or pr (not '{k}')"),
        };
        var req = new Teams.WebLinkRequest(kind, OptStr(p, "commit")?.Trim(), OptStr(p, "branch")?.Trim(), OptStr(p, "file")?.Trim(),
            OptStr(p, "from")?.Trim(), OptStr(p, "to")?.Trim(), OptLong(p, "pr") ?? (long.TryParse(OptStr(p, "pr"), out var n) ? n : null));
        try
        {
            return new JsonObject { ["url"] = await repos.GitWebLinkAsync(team.Id, OptStr(p, "repo"), req, ct) };
        }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        catch (Exception e) when (e is Teams.GitException or IOException) { throw new RpcException("git_failed", e.Message); }
    }

    private async Task<JsonNode?> AddRepoAsync(long teamId, JsonObject? p, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        var team = await TeamNameOf(teamId, ct);
        var writable = p?["writable"] is not JsonValue w || !w.TryGetValue<bool>(out var wb) || wb; // writable unless said otherwise
        try
        {
            var added = await repos.AddExtraAsync(teamId, team, OptStr(p, "name"), OptStr(p, "path"), OptStr(p, "url"), writable, ct);
            return new JsonObject { ["name"] = added.Name, ["path"] = added.Path, ["writable"] = added.Writable, ["baseBranch"] = added.BaseBranch };
        }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
        catch (Teams.GitException e) { throw new RpcException("git_failed", e.Message); }
    }

    private async Task<JsonNode?> RemoveRepoAsync(long teamId, string name, CancellationToken ct)
    {
        var repos = bus.Repos ?? throw new RpcException("unavailable", "team repositories need the app's data folder");
        var team = await TeamNameOf(teamId, ct);
        var quiet = await bus.TeamQuietAsync(team, ct);
        if (quiet.Working.Count > 0)
            throw new RpcException("not_quiet", $"{string.Join(", ", quiet.Working)} {(quiet.Working.Count == 1 ? "is" : "are")} working; remove the repository when they have finished");
        var members = (await bus.AllMemberRowsAsync(ct)).Where(m => m.TeamId == teamId).Select(m => m.Name).ToList();
        try
        {
            var left = repos.RemoveExtra(teamId, team, members, name);
            return new JsonObject { ["left"] = new JsonArray([.. left.Select(l => (JsonNode?)JsonValue.Create(l))]) };
        }
        catch (ArgumentException e) { throw new RpcException("invalid", e.Message); }
    }

    private Teams.TeamDocuments? _docs;

    private Teams.TeamDocuments Docs() =>
        _docs ??= bus.Repos is { } repos ? new Teams.TeamDocuments(repos) : throw new RpcException("unavailable", "team documents need the app's data folder");

    private async Task<JsonNode?> DeleteDocAsync(long teamId, string path, CancellationToken ct)
    {
        DeleteDoc(await TeamNameOf(teamId, ct), path);
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>How docs.delete (and docs.moveToBacklog after its add) removes a document. Tests set a failing one.</summary>
    internal Action<string, string>? DeleteDocument { get; set; }

    private void DeleteDoc(string team, string path) => (DeleteDocument ?? Docs().Delete)(team, path);

    /// <summary>
    /// docs.moveToBacklog: reads the text document, adds it as a pending backlog item of the document's team through
    /// backlog.add (title: its first Markdown heading, else the file name without extension; body: the whole text), then
    /// removes the document as docs.delete does. A folder, a non-text or missing file is refused before anything changes;
    /// when the removal fails the item is taken back and the call fails with the reason.
    /// </summary>
    private async Task<JsonNode?> MoveDocToBacklogAsync(long teamId, string path, CancellationToken ct)
    {
        var board = bus.Board ?? throw new RpcException("unavailable", "the backlog is not available in this core");
        var team = await TeamNameOf(teamId, ct);
        var doc = Docs().Read(team, path);
        var kind = doc["kind"]?.GetValue<string>();
        if (kind == "large")
            throw new RpcException("not_text", $"'{path}' is too large to become a backlog item (over {Teams.TeamDocuments.MaxInlineBytes / (1024 * 1024)} MB)");
        if (kind is not ("markdown" or "text") || doc["text"]?.GetValue<string>() is not { } text)
            throw new RpcException("not_text", $"'{path}' is not a text document; only a text document can become a backlog item");
        var name = doc["name"]?.GetValue<string>() ?? Path.GetFileName(path);
        var item = await board.DispatchAsync("backlog.add", new JsonObject { ["title"] = BacklogTitle(name, text), ["body"] = text, ["team"] = team }, ct) as JsonObject
            ?? throw new RpcException("failed", "the backlog item was not added");
        try
        {
            DeleteDoc(team, path);
        }
        catch (Exception e) when (e is Teams.DocumentsException or IOException or UnauthorizedAccessException)
        {
            if (item["id"] is JsonValue id && id.TryGetValue<long>(out var itemId)) board.TakeBackItem(itemId);
            throw new RpcException("io", $"'{path}' could not be removed, so it was not moved to the backlog: {e.Message}");
        }
        return item;
    }

    /// <summary>A moved document's backlog title: its first Markdown heading's text (any level, outside code fences), else its file name without extension.</summary>
    internal static string BacklogTitle(string fileName, string text)
    {
        var fenced = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (fenced || line.Length - trimmed.Length > 3) continue;
            var m = System.Text.RegularExpressions.Regex.Match(trimmed, @"^#{1,6}(?:\s+(.*?))?(?:\s+#+)?\s*$");
            if (m.Success && m.Groups[1].Value.Trim() is { Length: > 0 } heading) return heading;
        }
        var stem = Path.GetFileNameWithoutExtension(fileName).Trim();
        return stem.Length > 0 ? stem : fileName.Trim();
    }

    private static async Task<JsonNode?> Then(Task work)
    {
        await work;
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>A team is deleted only when the person typed its name (the confirmation, checked here too).</summary>
    private async Task<JsonNode?> DeleteTeamAsync(long teamId, string confirm, CancellationToken ct)
    {
        var team = await TeamNameOf(teamId, ct);
        if (!string.Equals(confirm.Trim(), team, StringComparison.Ordinal))
            throw new RpcException("not_confirmed", $"type the team's name, {team}, to delete it");
        var left = await bus.DeleteTeamAsync(team, ct);
        return new JsonObject { ["deleted"] = team, ["left"] = new JsonArray(left.Select(l => (JsonNode?)l).ToArray()) };
    }

    /// <summary>The env editor's rows, in order: [{name, value}].</summary>
    /// <summary>Whether the call in progress is a Cloud Link viewer's.</summary>
    private static bool ViaCloud => Provenance.Actor.Current?.Via == Provenance.Actor.Cloud;

    /// <summary>A team's variables as the caller may see them: whole in the window, names only (values hidden) over the Cloud Link.</summary>
    private static IReadOnlyDictionary<string, string> EnvFor(IReadOnlyDictionary<string, string> env) => ViaCloud ? Teams.TeamEnv.Hidden(env) : env;

    private static List<KeyValuePair<string, string>> EnvEntries(JsonObject? p) =>
        (p?["entries"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(e => new KeyValuePair<string, string>((e["name"]?.GetValue<string>() ?? "").Trim(), e["value"]?.GetValue<string>() ?? ""))
            .Where(e => e.Key.Length > 0).ToList();

    // ---------------------------------------------------------------- the Deliverables page

    /// <summary>How many of a deliverable's messages deliverables.get gives (newest first).</summary>
    public const int DeliverableMessages = 30;

    /// <summary>deliverables.list {teamId?, q?, state?, goal? (a goal's id, or "none"), limit?}: {deliverables, counts, truncated, backlog, now}.</summary>
    private async Task<JsonNode> DeliverablesListAsync(JsonObject? p, CancellationToken ct)
    {
        if (p?["limit"] is JsonValue lv && !WholeNumber(lv, out _)) throw new RpcException("bad_params", "limit must be a number");
        long? teamId = p?["teamId"] is null ? null : Long(p, "teamId");
        if (bus.Board is { } board) await board.ProjectAsync(ct); // the cards and times include everything said so far
        var (assigned, goals) = await bus.DeliverableGoalsAsync(ct);
        var include = GoalFilter(p, assigned, goals);
        var page = await bus.DeliverablesPageAsync(teamId, OptStr(p, "q"), OptStr(p, "state"), (int)(OptLong(p, "limit") ?? BusEngine.DefaultPageLimit), include, ct);
        return new JsonObject
        {
            ["deliverables"] = new JsonArray([.. page.Rows.Select(r => (JsonNode)WithGoal(DeliverableRowJson(r), r.Summary.Id, assigned, goals))]),
            ["counts"] = new JsonObject([.. page.Counts.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))]),
            ["truncated"] = page.Truncated,
            // The window may always read the backlog; the Cloud Link sets this per viewer (RemoteAccess.ShapeResult).
            ["backlog"] = true,
            ["now"] = page.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>deliverables.get {deliverable}: {deliverable, cards, messages, spec, backlog}.</summary>
    private async Task<JsonNode> DeliverableGetAsync(long deliverable, CancellationToken ct)
    {
        var board = bus.Board;
        if (board is not null) await board.ProjectAsync(ct);
        var row = await bus.DeliverableRowAsync(deliverable, ct) ?? throw new RpcException("no_such_deliverable", $"there is no deliverable {deliverable}");
        var cards = new JsonArray();
        if (board is not null)
        {
            var live = await bus.LiveActivityAsync(ct);
            var now = board.Store.UtcNow();
            var lanes = Board.Lanes.All.Select(l => l.Id).ToList();
            foreach (var c in board.Store.CardsOfDeliverable(deliverable).OrderBy(c => lanes.IndexOf(c.Lane) is var i && i < 0 ? lanes.Count : i).ThenBy(c => c.Id))
                cards.Add(new JsonObject
                {
                    ["id"] = c.Id, ["title"] = c.Title, ["lane"] = c.Lane, ["member"] = c.Member, ["status"] = c.Status,
                    ["time"] = board.Timeline.OfCard(c, live, now).Time.ToJson(),
                });
        }
        var thread = await bus.DeliverableThreadAsync(deliverable, ct);
        var messages = new JsonArray();
        foreach (var m in thread.Reverse())
        {
            if (messages.Count >= DeliverableMessages) break;
            if (DeliverableMessageRow(m) is { } node) messages.Add(node);
        }
        var (assigned, goals) = await bus.DeliverableGoalsAsync(ct);
        return new JsonObject
        {
            ["deliverable"] = WithGoal(DeliverableRowJson(row), deliverable, assigned, goals),
            ["cards"] = cards,
            ["messages"] = messages,
            ["spec"] = row.Item?.Spec,
            ["backlog"] = true,
        };
    }

    /// <summary>A deliverable row with its goal: {id, name}, or null when it is Unassigned.</summary>
    private static JsonObject WithGoal(JsonObject row, long deliverable, IReadOnlyDictionary<long, long> assigned, IReadOnlyDictionary<long, Goals.Goal> goals)
    {
        row["goal"] = assigned.TryGetValue(deliverable, out var g) && goals.TryGetValue(g, out var goal) ? new JsonObject { ["id"] = goal.Id, ["name"] = goal.Name } : null;
        return row;
    }

    /// <summary>deliverables.list's goal filter: a goal's id (its deliverables), "none" (the Unassigned ones), or absent (all).</summary>
    private static Func<long, bool>? GoalFilter(JsonObject? p, IReadOnlyDictionary<long, long> assigned, IReadOnlyDictionary<long, Goals.Goal> goals)
    {
        if (p?["goal"] is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s))
        {
            if (string.Equals(s.Trim(), "none", StringComparison.OrdinalIgnoreCase)) return d => !assigned.ContainsKey(d);
            if (!long.TryParse(s.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                throw new RpcException("bad_params", "goal must be a goal's id or \"none\"");
            return ById(parsed);
        }
        return WholeNumber(v, out var id) ? ById(id) : throw new RpcException("bad_params", "goal must be a goal's id or \"none\"");

        // A goal deleted since the page asked (another window, the Concierge): its deliverables are none, not an error.
        Func<long, bool> ById(long id) => d => goals.ContainsKey(id) && assigned.TryGetValue(d, out var g) && g == id;
    }

    // ---------------------------------------------------------------- goals

    /// <summary>goals.list: {goals: [Goal], unassigned: {deliverables, open, total, time}, now}.</summary>
    internal static JsonObject GoalsJson(GoalsOverview o) => new()
    {
        ["goals"] = new JsonArray([.. o.Goals.Select(g => (JsonNode)GoalJson(g))]),
        ["unassigned"] = new JsonObject
        {
            ["deliverables"] = new JsonArray([.. o.Unassigned.Deliverables.Select(d => (JsonNode)d)]),
            ["open"] = (long)o.Unassigned.Open,
            ["total"] = (long)o.Unassigned.Total,
            ["time"] = o.Unassigned.Time.ToJson(),
        },
        ["now"] = o.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>A goal on the wire: {id, name, description, createdAt, updatedAt, deliverables, open, total, time}.</summary>
    internal static JsonObject GoalJson(GoalEntry e) => new()
    {
        ["id"] = e.Goal.Id,
        ["name"] = e.Goal.Name,
        ["description"] = e.Goal.Description,
        ["createdAt"] = e.Goal.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["updatedAt"] = e.Goal.UpdatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["deliverables"] = new JsonArray([.. e.Deliverables.Select(d => (JsonNode)d)]),
        ["open"] = (long)e.Open,
        ["total"] = (long)e.Total,
        ["time"] = e.Time.ToJson(),
    };

    /// <summary>goals.delete {id}: {deleted, unassigned} (how many of its deliverables are Unassigned now).</summary>
    private async Task<JsonNode> DeleteGoalAsync(long id, CancellationToken ct) =>
        new JsonObject { ["deleted"] = id, ["unassigned"] = (long)await bus.DeleteGoalAsync(id, ct) };

    /// <summary>goals.assign {deliverable, goal: id|null}: {deliverable, goal: {id, name}|null}.</summary>
    private async Task<JsonNode> AssignGoalAsync(JsonObject? p, CancellationToken ct)
    {
        var deliverable = Long(p, "deliverable");
        if (p is null || !p.ContainsKey("goal")) throw new RpcException("bad_params", "goal is required (a goal's id, or null for Unassigned)");
        long? goal = p["goal"] is null ? null : Long(p, "goal");
        var g = await bus.AssignGoalAsync(deliverable, goal, ct);
        return new JsonObject { ["deliverable"] = deliverable, ["goal"] = g is null ? null : new JsonObject { ["id"] = g.Id, ["name"] = g.Name } };
    }

    /// <summary>A DeliverableRow on the wire: bus.deliverables' summary fields, then the Deliverables page's own.</summary>
    internal static JsonObject DeliverableRowJson(DeliverableRow r)
    {
        var node = S(r.Summary)!.AsObject();
        node["ownerId"] = r.OwnerId;
        node["team"] = r.Team;
        node["teamId"] = r.TeamId;
        node["status"] = r.Status;
        node["waitingFor"] = r.WaitingFor;
        node["working"] = r.Working;
        node["item"] = r.Item is { } i ? new JsonObject { ["label"] = i.Label, ["title"] = i.Title, ["archived"] = i.Archived } : null;
        // State is running | lease | queued | waits-for-run | held | pending; waitsFor names the sender with waits-for-run.
        node["members"] = new JsonArray([.. r.Members.Select(m => (JsonNode)new JsonObject { ["id"] = m.Id, ["name"] = m.Name, ["state"] = m.State, ["waitsFor"] = m.WaitsFor })]);
        return node;
    }

    /// <summary>One message of deliverables.get in plain words (the Monitor's wording, plus a deliverable's close and expiry); null for the rest.</summary>
    internal static JsonObject? DeliverableMessageRow(Message m)
    {
        if (MonitorRow(m) is { } row)
        {
            row.Remove("team");
            row.Remove("deliverable");
            row.Remove("failureClass");
            return Ordered(row["seq"]!.GetValue<long>(), row["at"]!.GetValue<string>(), row["kind"]!.GetValue<string>(),
                row["from"]?.GetValue<string>(), row["member"]?.GetValue<string>(), row["text"]?.GetValue<string>());
        }
        if (m.Type is not (MessageTypes.DeliverableClosed or MessageTypes.DeliverableExpired)) return null;
        string? text = null;
        try
        {
            if (JsonNode.Parse(m.Payload) is JsonObject p)
                text = (m.Type == MessageTypes.DeliverableClosed ? p["reason"] : p["detail"] ?? p["reason"]) is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        }
        catch (JsonException) { }
        if (text is { Length: > 240 }) text = text[..240] + "…";
        return Ordered(m.Seq, m.OccurredAt.ToString("O"), m.Type == MessageTypes.DeliverableClosed ? "closed" : "expired", m.Source, null, text);

        static JsonObject Ordered(long seq, string at, string kind, string? from, string? member, string? text) => new()
        {
            ["seq"] = seq, ["at"] = at, ["kind"] = kind, ["from"] = from, ["member"] = member, ["text"] = text,
        };
    }

    private async Task<string> TeamNameOf(long teamId, CancellationToken ct) =>
        (await bus.TeamsAsync(ct)).SingleOrDefault(t => t.Id == teamId)?.Name ?? throw new RpcException("no_such_team", $"there is no team {teamId}");

    /// <summary>The same name for a call a screen polls: read without the bus gate.</summary>
    private async Task<string> ScreenTeamNameOf(long teamId, CancellationToken ct) =>
        (await bus.TeamsForScreenAsync(ct)).SingleOrDefault(t => t.Id == teamId)?.Name ?? throw new RpcException("no_such_team", $"there is no team {teamId}");

    /// <summary>deliverableExtend({ deliverable, teamId? }): the deliverable as the list shows it after the Extend.</summary>
    private async Task<DeliverableSummary> ExtendAsync(JsonObject? p, CancellationToken ct)
    {
        var deliverable = Long(p, "deliverable");
        var team = OptLong(p, "teamId") is { } teamId ? await TeamNameOf(teamId, ct)
            : await bus.DeliverableTeamAsync(deliverable, ct) ?? throw new RpcException("no_such_deliverable", $"there is no deliverable {deliverable}");
        return await bus.ExtendDeliverableAsync(team, deliverable, ct);
    }

    /// <summary>teams.deliverableExpiry: a get-or-set like teams.push; "days" (a whole number 1-365) sets it.</summary>
    private async Task<JsonObject> DeliverableExpiryAsync(JsonObject? p, CancellationToken ct)
    {
        var team = await TeamNameOf(Long(p, "teamId"), ct);
        var days = p?["days"] switch
        {
            null => (int?)null,
            JsonValue v when v.TryGetValue<int>(out var d) => d,
            JsonValue v when v.TryGetValue<double>(out var x) && x == Math.Floor(x) && x is >= int.MinValue and <= int.MaxValue => (int)x,
            _ => throw new RpcException("bad_request", "days must be a whole number of days from 1 to 365"),
        };
        if (days is < BusEngine.MinDeliverableExpiryDays or > BusEngine.MaxDeliverableExpiryDays)
            throw new RpcException("bad_request", $"days must be {BusEngine.MinDeliverableExpiryDays} to {BusEngine.MaxDeliverableExpiryDays}");
        return new JsonObject
        {
            ["days"] = days is { } set ? await bus.SetDeliverableExpiryDaysAsync(team, set, ct) : await bus.DeliverableExpiryDaysAsync(team, ct),
        };
    }

    private async Task<JsonNode?> DecisionsAsync(long teamId, CancellationToken ct)
    {
        // A screen's read (a team's page polls it): nothing of it runs under the bus gate. An answer is checked under it.
        var team = (await bus.TeamsForScreenAsync(ct)).SingleOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        // The question a deliverable about to expire waits on carries the warning (its Needs-you line) and when it expires.
        var warnings = await bus.ExpiryWarningsForScreenAsync(team.Name, ct);
        var list = new JsonArray();
        foreach (var m in await bus.OpenDecisionsForScreenAsync(team.Name, ct))
        {
            var ask = DecisionAsk.Read(m.Payload);
            var row = new JsonObject
            {
                ["seq"] = m.Seq,
                ["from"] = m.Source[(m.Source.IndexOf('/') + 1)..],
                ["question"] = ask.Question,
                // The decision in one plain sentence, the answers as buttons, the findings (Markdown). Null / absent
                // for a question-only ask.
                ["summary"] = ask.Summary,
                ["details"] = ask.Details,
                ["deliverable"] = m.CorrelationId,
                ["at"] = m.OccurredAt.ToString("O"),
                ["expiresAt"] = warnings.TryGetValue(m.CorrelationId, out var warning) && warning.Question == m.Seq ? warning.ExpiresAt.ToString("O") : null,
                ["expiryWarning"] = warning is not null && warning.Question == m.Seq ? warning.Text : null,
            };
            if (ask.Options is { } options) row["options"] = OptionsJson(options);
            list.Add(row);
        }
        return list;
    }

    /// <summary>
    /// bus.decisions' options: [{ label, reply, action?, actionAvailable?, actionUnavailableReason? }]. An option with an
    /// action says whether this caller may apply it and, when not, why in plain words (the shell disables its button).
    /// </summary>
    private JsonArray OptionsJson(IReadOnlyList<DecisionOption> options) => new(options.Select(o =>
    {
        var node = new JsonObject { ["label"] = o.Label, ["reply"] = o.Reply };
        if (o.Action is { } action)
        {
            var reason = ActionUnavailable(action);
            node["action"] = action;
            node["actionAvailable"] = reason is null;
            node["actionUnavailableReason"] = reason;
        }
        return (JsonNode?)node;
    }).ToArray());

    /// <summary>What a Visitor reads on an option whose action they cannot apply.</summary>
    public const string VisitorActionReason = "Only a workgroup Member or an Owner can change this; you are a Visitor";

    /// <summary>What a caller that is not the person (the Concierge, a companion, an agent, a trigger) reads.</summary>
    public const string NotThePersonActionReason = "Only the person can pick this, in the app";

    public const string MacOnlyActionReason = "Only on macOS: Allow localhost applies to runs on a Mac";

    /// <summary>
    /// Null when the current caller may apply a decision action here; otherwise why not. The rights are those of the call the
    /// action makes (teams.localhost with on: a full-access change, RemoteAccess refuses it for a Visitor), and only the person
    /// answers: the window (Via App) or a full cloud viewer. "Allow localhost (macOS)" applies only on a Mac.
    /// </summary>
    internal string? ActionUnavailable(string action)
    {
        var actor = Provenance.Actor.Current;
        if (actor is { Via: Provenance.Actor.Cloud, ReadOnly: true }) return VisitorActionReason;
        if (actor is not { Via: Provenance.Actor.App or Provenance.Actor.Cloud }) return NotThePersonActionReason;
        return action switch
        {
            DecisionActions.AllowLocalhostMac => IsMacOS() ? null : MacOnlyActionReason,
            DecisionActions.CloseOverFail => null, // The person's yes; the bus records it on the answer
            _ => "The app does not know this action",
        };
    }

    /// <summary>bus.answer's optionIndex: absent, or a whole number (anything else is refused).</summary>
    private static int? OptionIndex(JsonObject? p) => p?["optionIndex"] switch
    {
        null => null,
        JsonValue v when WholeNumber(v, out var l) && l is >= 0 and <= int.MaxValue => (int)l,
        _ => throw new RpcException("bad_params", "optionIndex must be the option's number, from 0"),
    };

    /// <summary>
    /// The person's answer joins the asker's deliverable: an instruction to the asker, caused by the question. With
    /// <paramref name="optionIndex"/>, the answer is that option's reply (then <paramref name="text"/>, when given and
    /// different); an option with an action applies it through the app's dispatcher, the same call as Team settings
    /// (teams.localhost on, audited as that call), only after every check that can refuse the answer has passed and the
    /// decision is claimed (BusEngine.PersonAnswerAsync), so a refused or second answer changes nothing. A caller who may
    /// not apply it is refused and nothing is sent; an action that fails sends nothing either.
    /// </summary>
    private async Task<JsonNode?> AnswerAsync(long teamId, long seq, string text, CancellationToken ct, IReadOnlyList<(string Name, byte[] Bytes)>? images = null,
        int? optionIndex = null)
    {
        var team = (await bus.TeamsAsync(ct)).SingleOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        var question = (await bus.OpenDecisionsAsync(team.Name, ct)).SingleOrDefault(m => m.Seq == seq)
            ?? throw new RpcException("no_such_decision", BusEngine.AnsweredAlready);
        var asker = question.Source[(question.Source.IndexOf('/') + 1)..];
        string? action = null;
        if (optionIndex is { } index)
        {
            var options = DecisionAsk.Read(question.Payload).Options;
            if (options is null || index >= options.Count)
                throw new RpcException("bad_params", options is null ? "this question has no options" : $"optionIndex must be 0 to {options.Count - 1}");
            var option = options[index];
            // The text is what the person typed besides the option (the shell sends only that); the reply comes first, once.
            text = text.Trim().Length == 0 || text.Trim() == option.Reply ? option.Reply : option.Reply + "\n\n" + text.Trim();
            action = option.Action;
            if (action is not null && ActionUnavailable(action) is { } reason) throw new RpcException("forbidden", reason);
        }
        var repos = images is { Count: > 0 } ? bus.Repos ?? throw new RpcException("unavailable", "images need the app's data folder") : null;
        // The bus checks the answer (archived team, depth, still open, not being answered by another call) and
        // claims the decision before anything changes; the images are saved and the action applied only then, and the
        // reply is published right after. A refusal anywhere before leaves the setting as it was.
        var message = await bus.PersonAnswerAsync(team.Name, asker, text, seq, async (body, c) =>
        {
            if (repos is not null) body = Attachments.WithImages(body, Attachments.Save(Path.Combine(repos.TeamRoot(team.Name), Teams.TeamDocuments.Folder), images!));
            if (action is not null) await ApplyActionAsync(action, teamId, c);
            return body;
        }, ct, action);
        var result = new JsonObject { ["seq"] = message.Seq };
        if (action is not null) result["applied"] = action;
        return result;
    }

    /// <summary>A decision action, as the setting's own call (so its rights check and audit are the setting's).</summary>
    private async Task ApplyActionAsync(string action, long teamId, CancellationToken ct)
    {
        var dispatch = Dispatch ?? ((m, p, c) => DispatchAsync(m, p, c));
        switch (action)
        {
            case DecisionActions.AllowLocalhostMac:
                await dispatch("teams.localhost", new JsonObject { ["teamId"] = teamId, ["on"] = true }, ct);
                break;
            case DecisionActions.CloseOverFail:
                break; // No setting changes; BusEngine.PersonAnswerAsync records the yes on the answer
            default:
                throw new RpcException("bad_params", $"the app does not know the action '{action}'");
        }
    }

    // ---------------------------------------------------------------- policy

    private MergeResult Effective(MemberRow m, IReadOnlyList<MemberRow> everyone) =>
        policies.Effective(m.Id, layouts.For(m, everyone), machineMemoryMb);

    private async Task<JsonNode?> SaveGlobalAsync(JsonObject? p, CancellationToken ct)
    {
        var doc = p?["policy"] as JsonObject ?? throw new RpcException("bad_params", "policy is required");
        var policy = GlobalPolicy.Parse(doc.ToJsonString());
        policies.SaveGlobal(policy, layouts.Sample(await bus.AllMemberRowsAsync(ct)));
        // A raised app.maxConcurrentAgents admits the next queued entries now, not at the next admission.
        bus.Reschedule();
        return policies.GetGlobal().ToJson();
    }

    private async Task<JsonNode?> MemberPolicyAsync(long memberId, CancellationToken ct)
    {
        var member = await MemberAsync(memberId, ct);
        var everyone = await bus.AllMemberRowsAsync(ct);
        var layout = layouts.For(member, everyone);
        var stored = policies.GetMember(memberId);
        var merged = policies.Effective(memberId, layout, machineMemoryMb);
        var e = merged.Policy;
        return new JsonObject
        {
            ["memberId"] = memberId,
            ["global"] = policies.GetGlobal().ToJson(),
            ["override"] = stored.Override.ToJson(),
            ["loosen"] = stored.Loosen.ToJson(),
            ["loosenSummary"] = S(stored.LoosenSummary),
            ["loosenApprovedAt"] = stored.LoosenApprovedAt?.ToString("O"),
            // The member's team's network allow list (policy.teamHosts has who added each and when).
            ["teamHosts"] = S(policies.TeamHostsOfMember(memberId)),
            // The member's team's folder list (policy.teamFolders has who added each and when).
            ["teamFolders"] = new JsonArray(policies.TeamFoldersOfMember(memberId).Select(f => (JsonNode?)new JsonObject
            {
                ["path"] = f.Path, ["access"] = f.Write ? Integrations.FolderAccess.ReadWrite : Integrations.FolderAccess.Read,
            }).ToArray()),
            ["effective"] = new JsonObject
            {
                ["readonly"] = S(e.Readonly),
                ["readwrite"] = S(e.Readwrite),
                ["denied"] = S(e.Denied),
                ["allowHosts"] = S(e.AllowHosts),
                ["compute"] = S(e.Compute),
                ["clipboard"] = e.Clipboard,
                ["loosened"] = S(e.Loosened),
                ["notes"] = S(e.Notes),
            },
            ["implicit"] = new JsonObject
            {
                ["readwrite"] = S(layout.ImplicitReadwrite),
                ["readonly"] = S(layout.ImplicitReadonly),
                ["denied"] = S(layout.ImplicitDenied),
            },
            ["widening"] = S(merged.Widening),
            ["violations"] = S(merged.Violations),
            // The one-line network summary ("model + bus + 2 hosts").
            ["net"] = PolicyBanner.Net(e),
            ["backend"] = PolicyBanner.Backend(layouts.Os),
            ["machineMemoryMb"] = machineMemoryMb,
        };
    }

    private async Task<(MemberRow Member, RunLayout Layout, PolicyPatch Patch)> PatchArgs(JsonObject? p, string key, PatchKind kind, CancellationToken ct)
    {
        var member = await MemberAsync(Long(p, "memberId"), ct);
        var layout = layouts.For(member, await bus.AllMemberRowsAsync(ct));
        var json = p?[key] is JsonObject o ? o.ToJsonString() : null;
        return (member, layout, PolicyPatch.Parse(json, kind));
    }

    private async Task<JsonNode?> SaveOverrideAsync(JsonObject? p, CancellationToken ct)
    {
        var (member, layout, patch) = await PatchArgs(p, "override", PatchKind.Override, ct);
        policies.SaveOverride(member.Id, patch, layout);
        return await MemberPolicyAsync(member.Id, ct);
    }

    private async Task<JsonNode?> PreviewLoosenAsync(JsonObject? p, CancellationToken ct)
    {
        var (member, layout, patch) = await PatchArgs(p, "loosen", PatchKind.Loosen, ct);
        return new JsonObject { ["loosened"] = S(policies.PreviewLoosen(member.Id, patch, layout)) };
    }

    /// <summary>policy.teamHosts {teamId}: { teamId, hosts: [{ host, addedBy, addedVia, addedAt }] }, oldest first.</summary>
    private async Task<JsonNode?> TeamHostsAsync(long teamId, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        return new JsonObject
        {
            ["teamId"] = teamId,
            ["hosts"] = new JsonArray(policies.TeamHosts(teamId).Select(h => (JsonNode?)new JsonObject
            {
                ["host"] = h.Host, ["addedBy"] = h.AddedBy, ["addedVia"] = h.AddedVia, ["addedAt"] = h.AddedAt,
            }).ToArray()),
        };
    }

    /// <summary>
    /// policy.checkHosts {hosts: [..]}: [{ host, problem }] in the order given, problem null when the entry may be on an
    /// allowHosts list (an exact host, or "*.example.com" over a registrable domain): <see cref="FloorRules.HostProblem"/>.
    /// </summary>
    internal static JsonArray CheckHosts(JsonObject? p)
    {
        var hosts = (p?["hosts"] as JsonArray ?? throw new RpcException("bad_params", "hosts is required (a list of host names)"))
            .Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Take(500).ToList();
        return new JsonArray(hosts.Select(h => (JsonNode?)new JsonObject { ["host"] = h, ["problem"] = FloorRules.HostProblem(h) }).ToArray());
    }

    /// <summary>policy.removeTeamHost {teamId, host}: takes it off the team's list (the dispatcher audits the call); answers as policy.teamHosts.</summary>
    private async Task<JsonNode?> RemoveTeamHostAsync(long teamId, string host, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        if (!policies.RemoveTeamHost(teamId, host))
            throw new RpcException("not_found", $"'{host.Trim()}' is not on this team's network allow list");
        return await TeamHostsAsync(teamId, ct);
    }

    private Integrations.FolderAskService TeamFolderService =>
        bus.FolderAsks ?? throw new RpcException("unavailable", "team folders are not available in this core");

    /// <summary>policy.teamFolders {teamId}: { teamId, folders: [{ path, access: read | readwrite, addedBy, addedVia, addedAt }] }, oldest first.</summary>
    private async Task<JsonNode?> TeamFoldersAsync(long teamId, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        return TeamFolderService.TeamFoldersJson(teamId);
    }

    /// <summary>
    /// policy.addTeamFolder {teamId, path, access: read | readwrite}: adds the folder to the team's list, or changes the
    /// access of one on it, for the person only; every member of the team has it from its next run. A refusal (code
    /// "policy_refused") lists every reason and writes nothing. Answers as policy.teamFolders.
    /// </summary>
    private async Task<JsonNode?> AddTeamFolderAsync(long teamId, string path, string access, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        try
        {
            return await TeamFolderService.AddTeamFolderAsync(teamId, path, access, ct);
        }
        catch (ArgumentException e)
        {
            throw new RpcException("bad_params", e.Message);
        }
    }

    /// <summary>policy.removeTeamFolder {teamId, path}: takes it off the team's list, for the person only (the dispatcher audits the call); answers as policy.teamFolders.</summary>
    private async Task<JsonNode?> RemoveTeamFolderAsync(long teamId, string path, CancellationToken ct)
    {
        await TeamNameOf(teamId, ct);
        try
        {
            return TeamFolderService.RemoveTeamFolder(teamId, path)
                ?? throw new RpcException("not_found", $"'{path.Trim()}' is not on this team's folder list");
        }
        catch (ArgumentException e)
        {
            throw new RpcException("bad_params", e.Message);
        }
    }

    private async Task<JsonNode?> SaveLoosenAsync(JsonObject? p, CancellationToken ct)
    {
        var (member, layout, patch) = await PatchArgs(p, "loosen", PatchKind.Loosen, ct);
        var confirmed = (p?["confirmed"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "").ToList();
        policies.SaveLoosen(member.Id, patch, layout, confirmed);
        return await MemberPolicyAsync(member.Id, ct);
    }

    // ---------------------------------------------------------------- terminals

    private async Task<JsonNode?> BannerAsync(long memberId, CancellationToken ct)
    {
        // A screen's read (a member's terminal window polls it): the member, its team and its card are read without the bus gate.
        var everyone = await bus.AllMemberRowsForScreenAsync(ct);
        var member = everyone.SingleOrDefault(m => m.Id == memberId) ?? throw new RpcException("no_such_member", $"there is no member {memberId}");
        var merged = Effective(member, everyone);
        var card = (await bus.AgentCardsForScreenAsync(member.TeamId, ct)).Single(c => c.Member.Id == memberId);
        return new JsonObject
        {
            ["memberId"] = memberId,
            ["channel"] = TerminalHub.MemberChannel(memberId),
            ["title"] = PolicyBanner.Title(member, layouts.Os, merged.Policy),
            ["details"] = S(PolicyBanner.Details(member, merged.Policy)),
            ["loosened"] = S(merged.Policy.Loosened),
            ["state"] = card.State,
            ["queuePosition"] = card.QueuePosition,
            ["queueLength"] = card.QueueLength,
            ["runId"] = card.RunId,
            ["interactive"] = card.Interactive,
            ["lastRunState"] = card.LastRunState,
            ["lastRunReason"] = card.LastRunReason,
            ["lastRunFailureClass"] = card.LastRunFailureClass,
        };
    }

    /// <summary>The optional cols/rows of a session start, clamped like terminal.resize; null when absent.</summary>
    private static Launch.PtySize? SizeOf(JsonObject? p) =>
        p?["cols"] is null || p["rows"] is null ? null
            : new Launch.PtySize((ushort)Math.Clamp(Long(p, "rows"), 2, 500), (ushort)Math.Clamp(Long(p, "cols"), 2, 1000));

    private async Task<JsonNode?> OpenInteractiveAsync(long memberId, Launch.PtySize? size, CancellationToken ct)
    {
        var member = await MemberAsync(memberId, ct);
        if (await bus.ActiveRunOfAsync(memberId, ct) is not null)
            throw new RpcException("running", $"{member.Name} is running a batch; the window shows it live");
        await interactive.StartAsync(member, TerminalHub.MemberChannel(memberId), ct, size);
        return terminals.Attach(TerminalHub.MemberChannel(memberId));
    }

    private async Task<JsonNode?> StopAsync(long memberId, CancellationToken ct)
    {
        // A real sandbox stops through the launcher, so the run ends "stopped" rather than interrupted.
        var member = await MemberAsync(memberId, ct);
        var stopped = stopSandbox?.Invoke(member.Team, member.Name) ?? false;
        if (!stopped) stopped = await bus.StopMemberRunAsync(memberId, ct);
        if (!stopped) stopped = await terminals.StopAsync(TerminalHub.MemberChannel(memberId));
        return new JsonObject { ["stopped"] = stopped };
    }

    private async Task<JsonNode?> StartHostTerminalAsync(string kind, CancellationToken ct)
    {
        if (kind is not (IHostTerminals.ClaudeSetupToken or IHostTerminals.GrokLogin))
            throw new RpcException("bad_kind", $"no host pane named '{kind}'");
        var channel = TerminalHub.HostChannel(kind);
        if (terminals.IsLive(channel)) throw new RpcException("busy", "that pane is already running");
        await hostTerminals.StartAsync(kind, channel, code =>
        {
            if (kind == IHostTerminals.GrokLogin) credentials.GrokLoginFinished(code);
        }, ct);
        return new JsonObject { ["channel"] = channel };
    }

    // ---------------------------------------------------------------- plumbing

    private static string Channel(JsonObject? p)
    {
        var channel = Str(p, "channel");
        if (!channel.StartsWith("member:", StringComparison.Ordinal) && !channel.StartsWith("host:", StringComparison.Ordinal)
            && !channel.StartsWith(Agents.AgentTestSessions.ChannelPrefix, StringComparison.Ordinal))
            throw new RpcException("bad_params", $"no terminal channel '{channel}'");
        return channel;
    }

    private JsonNode? Then(Action action)
    {
        action();
        return S(credentials.Status());
    }

    private static JsonNode? Done(Action action)
    {
        action();
        return new JsonObject { ["ok"] = true };
    }

    private Skills.SkillCatalog Catalog() => skills ?? throw new RpcException("unavailable", "skills are not available in this core");

    private static JsonNode? S<T>(T value) => JsonSerializer.SerializeToNode(value, RpcDispatcher.Json);

    private static string Str(JsonObject? p, string key) =>
        OptStr(p, key) ?? throw new RpcException("bad_params", $"{key} is required");

    private static string? OptStr(JsonObject? p, string key) =>
        p?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long? OptLong(JsonObject? p, string name) => p?[name] is JsonValue v && WholeNumber(v, out var l) ? l : null;

    private static long Long(JsonObject? p, string key) =>
        p?[key] is JsonValue v && WholeNumber(v, out var l) ? l : throw new RpcException("bad_params", $"{key} must be a number");

    /// <summary>
    /// A whole number, however the value was made: parsed from JSON (the window, the cloud) or built in memory by the
    /// core itself (the Concierge's tools pass an int, which a JsonValue does not convert to long on its own).
    /// </summary>
    internal static bool WholeNumber(JsonValue v, out long l)
    {
        if (v.TryGetValue(out l)) return true;
        if (v.TryGetValue<int>(out var i)) { l = i; return true; }
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < 9e15) { l = (long)d; return true; }
        l = 0;
        return false;
    }
}
