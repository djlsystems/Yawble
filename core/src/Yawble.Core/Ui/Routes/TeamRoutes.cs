using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using static Yawble.Core.Ui.Routes.RouteResults;
using static Yawble.Core.Ui.Routes.MonitorRoutes;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// Teams as the Teams pages and Team settings show and change them: making, pausing, archiving, resetting and deleting
/// a team, its agents' cards, its variables, its standing approvals, its deliverable expiry and "Allow localhost
/// (macOS)", the defaults for new teams, the role catalog and a team's hire list.
/// </summary>
internal sealed class TeamRoutes(BusEngine engine, PolicyStore policies, MemberLayouts layouts) : BusRoutes(engine)
{
    /// <summary>teams.agents' agentModel per card: the model the member's pill names and where the name comes from.</summary>
    public Agents.MemberModels? Models { get; set; }

    /// <summary>The scripts, for a team delete that takes the team's own scripts with it; gives null: not in this core.</summary>
    public Func<ScriptsRpc?> Scripts { get; init; } = () => null;

    internal static JsonObject KillSwitchJson(KillSwitchResult r) => new()
    {
        ["teamsPaused"] = r.TeamsPaused,
        ["runsStopped"] = r.RunsStopped,
        ["failed"] = new JsonArray([.. r.Failed.Select(f => (JsonNode)new JsonObject { ["kind"] = f.Kind, ["team"] = f.Team, ["id"] = f.Id, ["reason"] = f.Reason })]),
    };

    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("teams.list", async (p, ct) => await TeamListAsync(ct));
        routes.Change("teams.create", async (p, ct) => await CreateTeamAsync(p, ct));
        // The New team dialog's Repositories list: each checked as teams.create checks it, and the suggestions. Changes:
        // they use the person's own git and gh sign-in, so a Cloud Link Visitor may not (RemoteAccess).
        routes.Change("teams.checkRepos", async (p, ct) => await CheckReposAsync(p, ct));
        routes.Change("teams.githubRepos", async (p, ct) => await GitHubReposAsync(ct));
        // Team keys: every team's key and old keys (Settings > Teams), the suggestion for a new team's name (the New team
        // dialog), a key change (audited, a full viewer's), and the one-time notice of the keys the update gave.
        routes.Read("teams.keys", async (p, ct) => KeysJson(await bus.TeamKeysAsync(ct)));
        routes.Read("teams.suggestKey", async (p, ct) => new JsonObject { ["key"] = await bus.SuggestTeamKeyAsync(p.OptStr("name"), ct), ["rule"] = Teams.TeamKeys.RuleText });
        // Live check of a name's branch part, as the name is typed: {name, teamId?} -> {free, team?, suggestion?, message?}.
        routes.Read("teams.checkBranchName", async (p, ct) =>
        {
            var (free, holder, suggestion, message) = await bus.CheckBranchPartAsync(p.OptStr("name"), p.OptStr("team") is not null || p.OptLong("teamId") is not null ? await TeamIdAsync(p, ct) : 0, ct);
            return new JsonObject { ["free"] = free, ["team"] = holder, ["suggestion"] = suggestion, ["message"] = message };
        });
        // The clash window: {clashes: [{name, key, uid, reason, kind, value, heldByAs, heldByComputer}]} the values the org
        // holds for another team. Its choices are teams.setKey (a new key) and teams.rename (a new name); the window is
        // told by the teams.keyClashes event.
        routes.Read("teams.keyClashes", async (p, ct) => ClashesJson(await bus.TeamKeysAsync(ct), await bus.TeamKeyClashesAsync(ct)));
        // The clash window asks the org again when it opens: {clashes: [...]} as teams.keyClashes; offline, the clashes as they are.
        routes.Change("teams.keyClashes.recheck", async (p, ct) => ClashesJson(await bus.TeamKeysAsync(ct), await bus.RecheckAllKeyClashesAsync(ct)));
        routes.Change("teams.setKey", async (p, ct) => KeyJson(await bus.SetTeamKeyAsync(await TeamIdAsync(p, ct), p.OptStr("key"), ct)));
        // Settings > Team > Old keys > Release: the org frees the old key first (offline: refused, the key stays).
        routes.Change("teams.releaseKey", async (p, ct) => KeyJson(await bus.ReleaseTeamKeyAsync(await TeamIdAsync(p, ct), p.OptStr("key"), ct)));
        routes.Read("teams.keyNotice", async (p, ct) => KeysJson(await bus.TeamKeyNoticeAsync(ct)));
        routes.Change("teams.dismissKeyNotice", async (p, ct) => { await bus.DismissTeamKeyNoticeAsync(ct); return new JsonObject { ["ok"] = true }; });
        // Settings > Team > Rename: {teamId, name} -> {teamId, name, key, folder} (audited, a full viewer's). The key, the
        // folder and the branches stay; refused while anything of the team runs (busy), or when another team has the name.
        routes.Change("teams.rename", async (p, ct) => await RenameAsync(await TeamIdAsync(p, ct), p.OptStr("name"), ct));
        // Settings > Teams: the default agents for new teams, the member-name list and its country.
        routes.Read("teams.defaults", async (p, ct) => S(await bus.TeamDefaultsAsync(ct)));
        routes.Change("teams.setDefaults", async (p, ct) => S(await SetTeamDefaultsAsync(p, ct)));
        routes.Change("teams.generateNames", async (p, ct) => await GenerateNamesAsync(p, ct));
        routes.Read("teams.agents", async (p, ct) => await AgentsAsync(await TeamIdAsync(p, ct), ct));
        // The Team page's banner: { bottleneck } the team's bottleneck line (Teams.Bottleneck, as the status tool says it), or null.
        // Read from the cards teams.agents sends (beside the bus gate, as the page polls it).
        routes.Read("teams.bottleneck", async (p, ct) => new JsonObject { ["bottleneck"] = Teams.Bottleneck.Line(await bus.AgentCardsForScreenAsync(await TeamIdAsync(p, ct), ct)) });
        // Settings > Teams > Roles: the role catalog; Team settings > Hiring: who the team's Manager may hire.
        routes.Read("roles.list", async (p, ct) => S(await bus.RolesAsync(ct)));
        routes.Change("roles.save", async (p, ct) => S(await bus.SaveRoleAsync(new RoleRow(p.OptStr("name") ?? "", p.OptStr("job") ?? "", p.OptStr("agent") ?? "", p.OptStr("model")),
            p.OptStr("originalName"), ct)));
        routes.Change("roles.remove", async (p, ct) => await Then(bus.RemoveRoleAsync(p.Str("name"), ct)));
        routes.Read("teams.hireList", async (p, ct) => S(await bus.HireListAsync(await HireListTeamAsync(p, ct), ct)));
        routes.Change("teams.setHireList", async (p, ct) => S(await bus.SetHireListAsync(await HireListTeamAsync(p, ct), HireRows(p["rows"]) ?? [], ct)));
        routes.Change("teams.pause", async (p, ct) => await Then(bus.PauseTeamAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        routes.Change("teams.resume", async (p, ct) => await Then(bus.ResumeTeamAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        // The Kill Switch: {} -> {teamsPaused, runsStopped, failed: [{kind, team, id, reason}]}. Pauses every team and stops every agent run,
        // terminal session, host task run and script run in one step; nothing resumes by itself, and a second call stops nothing more.
        // From the cloud, params {hold: true} also sets the hold (no team can be resumed until computer.killSwitchOn); the result then adds held: true.
        // The window's own call sends none. computer.killSwitchOn: {} -> {held: false}; clears the hold, resumes nothing, and the link takes it only in the Kill Switch session.
        routes.Change("computer.killSwitch", async (p, ct) =>
        {
            var hold = Provenance.Actor.Current is { Via: Provenance.Actor.Cloud, Session: Link.CloudLink.KillSwitchSession }
                && p.Object?["hold"] is JsonValue h && h.TryGetValue<bool>(out var on) && on;
            var json = KillSwitchJson(await bus.KillSwitchAsync(ct, hold));
            if (hold) json["held"] = true;
            return json;
        });
        // Only the cloud's Kill Switch session may clear the hold; any other caller (the window, another cloud session) is refused and the hold stays.
        routes.Change("computer.killSwitchOn", async (p, ct) =>
        {
            if (Provenance.Actor.Current is not { Via: Provenance.Actor.Cloud, Session: Link.CloudLink.KillSwitchSession })
                throw new RpcException("remote_refused", Link.CloudLink.KillSwitchRefusal);
            await bus.KillSwitchOnAsync(ct);
            return new JsonObject { ["held"] = false };
        });
        // "Pause and let current work finish": { teamId } -> { team, state: none|draining|drained, prior, waiting[] }. drainStatus reads;
        // stopDrainWork stops what the drain waits for and answers { stopped }.
        routes.Change("teams.drain", async (p, ct) => DrainJson(await bus.DrainTeamAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        routes.Change("teams.cancelDrain", async (p, ct) => DrainJson(await bus.CancelDrainAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        routes.Read("teams.drainStatus", async (p, ct) => DrainJson(await bus.DrainStatusAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        routes.Change("teams.stopDrainWork", async (p, ct) => new JsonObject { ["stopped"] = await bus.StopDrainWorkAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct) });
        // Export team and Import team (files on disk, no cloud account). exportTeam: { teamId, path } pauses and drains the team, writes
        // the file and leaves the team paused -> { path, bytes, key, name }. importPreview: { path, name?, key?, asCopy? } reads the file and changes
        // nothing -> { canImport, team, finalName, suggestedName, copyAvailable, asCopy, finalKey, suggestedKey, issues: [{code, message, blocking}],
        // counts, repos, secrets }; a blocking issue (the same name, the same team already here) is settled by a new name, which the next
        // preview checks. importApply: { path, name?, key?, asCopy? } -> { teamId, name, key, needs }; the team lands paused.
        // key is a typed team key: bad_key (the key rule, blocking) or key_taken (held as a key or an old key by a team here, blocking);
        // with no typed key a taken file key stays a non-blocking key_taken and the team gets suggestedKey. asCopy imports the file as
        // a new team (own uid, key, folder, repositories) even when its team is already here: already_here is then absent and a
        // non-blocking "copy" issue says the copy gets its own key, folder, repositories and branches. copyAvailable: the file's team
        // is here and the file is otherwise readable. suggestedKey: a free key, set when the file's key is taken, when the typed key is
        // refused and always for a copy. importStart takes key? and asCopy? too. All three touch files the caller names: full viewers only.
        // Every export takes { profile?, parts? }: profile "essentials" (the default when missing), parts [{ key, days?, files? }] with
        // key closedDeliverables, transcripts, scriptRuns, hostRuns, logs or homeFiles; days a whole number of days back, or null
        // for all (not for homeFiles); files, for homeFiles only, paths relative to the team folder (members/<m>/home/...).
        // Refused with bad_profile or bad_parts.
        // Secrets: { includeSecrets: true, passphrase } on exportTeam and exportStart seals the team's variables, Connection secrets and
        // integration tokens into the file's secrets.sealed (at least 12 characters, else passphrase_too_short); without includeSecrets
        // they are left out. importPreview adds secretsSealed (0: none). importCheckPassphrase { path, passphrase } -> { ok: true }, or
        // secrets_wrong_key (also for a changed entry). importStart and importApply take passphrase? and withoutSecrets?: a package with
        // secretsSealed > 0 and neither is refused as secrets_wrong_key; withoutSecrets lists every secret as to set again.
        routes.Change("teams.exportTeam", async (p, ct) => ExportJson(await bus.ExportTeamAsync(await TeamIdAsync(p, ct), p.Str("path"), ct, OptionsOf(p), ExportSecretsOf(p))));
        routes.Change("teams.importCheckPassphrase", async (p, ct) =>
        {
            await bus.ImportCheckPassphraseAsync(p.Str("path"), p.OptStr("passphrase"), ct);
            return new JsonObject { ["ok"] = true };
        });
        // exportEstimate: { teamId, profile?, parts? } -> { bytes, files, leftOut: [{rule, count, bytes}] }: what an export would hold,
        // from the same walk, nothing written.
        routes.Read("teams.exportEstimate", async (p, ct) => EstimateJson(await bus.ExportEstimateAsync(await TeamIdAsync(p, ct), ct, OptionsOf(p))));
        // Team Settings > Data and the export dialog. dataDiagnostics: { teamId } -> { teamId, measuredAt, groups: [{key, label, rows, bytes}],
        // files: [{kind, bytes, count, largest: [{path, bytes, member, removable, kept, totalBytes}]}] (otherHome's largest: bytes leaves
        // out the profiles, tool caches and build output other kinds count; totalBytes is everything deleting the entry removes;
        // removable: dataRemoveHomeEntry takes it, running aside; kept: "sign-in" for a protected entry, else null; member: the folder
        // name or null), members: [{member, running, homeBytes, cloneBytes, worktreeBytes,
        // profileBytes, tempBytes}], profiles: [{key: essentials, label, includes, estimateBytes, pieces: [{key, label, bytes, detail:
        // [{label, bytes}]}] (largest first, adding up to estimateBytes: documents, then repo:<name> for each repository), notCounted:
        // [string] (the includes that are database rows only, not sized)}], parts: [{key, label, hasDays,
        // estimateBytes}] (no day limit), homeFiles: [{member, path, bytes}] (home files of 10 MB or more an export can carry, largest
        // first, up to 50) }, read only. dataCleanup: { teamId, member,
        // kinds: [temp|profiles|worktrees] } -> { removedBytes, removedEntries, skipped: [{path, reason}] }, refused for a running member.
        routes.Read("teams.dataDiagnostics", async (p, ct) => DataReportJson(await bus.DataDiagnosticsAsync(await TeamIdAsync(p, ct), ct)));
        routes.Change("teams.dataCleanup", async (p, ct) => CleanupJson(await bus.DataCleanupAsync(await TeamIdAsync(p, ct), p.Str("member"),
            [.. (p["kinds"] as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")], ct)));
        // Each members row also carries deleted (the folder has no members row; listed after the current members) and folderBytes (the
        // whole members folder). dataRemoveMemberFolder: { teamId, member } -> the dataCleanup answer; removes the folder of a deleted
        // member; refused: current_member, busy, bad_member, no_such_folder, no_cleanup. A clean-up or a folder removal of a member who
        // already has one running is refused: cleanup_running ("a clean-up of <member> is already running"); different members run
        // at the same time. Each skipped reason is one of: "locked or in use" (tried a second time after about a second), "access
        // denied", "a link; links are not followed", "<member> started running". removedBytes also counts what a folder lost before it stopped.
        // dataCleanupStatus: { teamId } -> { running: [{member, kinds: [temp|profiles|worktrees|folder|homeEntry], startedAt (ISO UTC),
        // removedEntries, removedBytes}] }, the clean-ups going now (kept in memory, read without the bus gate, empty when none).
        routes.Read("teams.dataCleanupStatus", async (p, ct) => CleanupStatusJson(bus.DataCleanupStatus(await TeamIdAsync(p, ct))));
        routes.Change("teams.dataRemoveMemberFolder", async (p, ct) => CleanupJson(await bus.DataRemoveMemberFolderAsync(await TeamIdAsync(p, ct), p.Str("member"), ct)));
        // dataCleanup also takes a member who was deleted while its folder is still here (kinds temp and profiles only; worktrees:
        // bad_kinds; a name with neither a members row nor a folder: no_such_member). dataRemoveHomeEntry: { teamId, member, path }
        // -> the dataCleanup answer; path is exactly the path of a files[].largest[] entry, members/<member>/home/<entry>, one entry
        // directly in the home, of a current or a deleted member. Refused, removing nothing: bad_path (another member, "..", ".",
        // empty, deeper than one entry, backslash, colon, rooted, trailing dot or space, a link, or a member folder or home that is a
        // link), protected_entry (a sign-in or a tool's state: the protected names in any letter case, names that begin with one and a
        // dot, AppData, .config, anything that looks like a credential), no_such_entry, busy, cleanup_running, bad_member, no_cleanup.
        // Links inside the entry are never followed. The status lists the member with kinds ["homeEntry"] meanwhile.
        routes.Change("teams.dataRemoveHomeEntry", async (p, ct) => CleanupJson(await bus.DataRemoveHomeEntryAsync(await TeamIdAsync(p, ct), p.Str("member"), p.Str("path"), ct)));
        // Both previews also answer dependencies: { ready, missing: [{kind, name, fix}] }, what this computer lacks for the team
        // (TeamDependencyCheck); "Check again" is the preview asked again. importApply and importStart take goAheadAnyway: true;
        // without it they are refused (dependencies_missing) while missing is not empty.
        routes.Change("teams.importPreview", async (p, ct) =>
        {
            var preview = await bus.ImportPreviewAsync(p.Str("path"), p.OptStr("name"), ct, p.OptStr("key"), p.Flag("asCopy"));
            var json = PreviewJson(preview);
            // A missing Connection names the file's entry that describes it (linkKey), so the screen can offer a choice; it is still listed as missing.
            var dependencies = await bus.ImportDependenciesAsync(preview, ct);
            dependencies = dependencies with
            {
                Missing = [.. dependencies.Missing.Select(m => m.Kind == Teams.TeamDependencyCheck.Connection ? m with { LinkKey = Teams.TeamLinkMatch.LinkKeyFor(preview.Links, m.Name) } : m)],
            };
            json["dependencies"] = dependencies.ToJson();
            var matches = await bus.ImportLinkMatchesAsync(preview, ct);
            json["links"] = new JsonArray([.. matches.Select(r => (JsonNode?)Teams.TeamLinkMatch.ToJson(r, preview.Links))]);
            json["linksOld"] = preview.LinksOld;
            return json;
        });
        // importApply and importStart also take links?: [{ key, targetId, withRules }], what the person chose for the file's entries (the preview's links).
        // They are linked after the team is committed, for a copy and a normal import alike, with the same link, checks and audit entry as by hand (a
        // CLI must already be set up here: nothing is detected or started). A key the file does not have, a repeated key and a targetId that is not
        // one of the candidates at that moment are refused (bad_link) before anything is imported; a missing Connection whose entry has such a
        // choice does not refuse the import. An entry with no choice is left for later: it is an item (kind notLinked, with link) in
        // teams.readyChecklist; so is a link that failed, with the reason in fails. withRules is passed through; the rules are applied by a later step.
        // A choice may carry confirmedService: the service line of what the person set up at another address and confirmed. That target need not be a
        // candidate, but must be of the entry's type and still have that line (else bad_link), and never takes rules (bad_link with withRules).
        routes.Change("teams.importApply", async (p, ct) => ImportJson(await bus.ImportTeamAsync(p.Str("path"), p.OptStr("name"), ct, ImportSecretsOf(p), p.Flag("goAheadAnyway"), p.OptStr("key"), p.Flag("asCopy"), LinkingOf(p))));
        // packageProgress: {} -> { op: export|import, step, percent: 0-100, running } of the latest export or import, or { op: null } when
        // none ran; step done, failed or cancelled ends it. Answers while the work runs (it does not wait on the bus gate); the shell polls it.
        routes.Read("teams.packageProgress", (p, ct) => PackageProgressJson(bus.PackageProgressNow));
        // Export and import as background operations (the shell's progress dialog and the bell). exportStart { teamId, path?, profile?, parts? }
        // answers { opId, path } at once (no path: the app's exports folder, see BusEngine.ExportsFolder); importStart { path, name? }
        // answers { opId }; both refuse "busy" while an op of that team (or an import) runs;
        // backgroundOps {} -> { ops: [Op] } (the running ones and the finished ones not yet dismissed); backgroundOp.cancel
        // { opId } -> { cancelled }; backgroundOp.dismiss { opId } -> { ok } (false for a running op). The teams.backgroundOps event
        // goes out on every change. exportStart (path optional, answers { opId, path }) may be called by a full viewer on the Cloud
        // Link; importStart, cancel and dismiss work on the person's files: desktop only.
        routes.Change("teams.exportStart", async (p, ct) =>
        {
            var (opId, path) = await bus.StartExportToAsync(await TeamIdAsync(p, ct), p.OptStr("path"), ct, OptionsOf(p), ExportSecretsOf(p));
            return new JsonObject { ["opId"] = opId, ["path"] = path };
        });
        // The dependency check may start a CLI: off the caller's thread.
        routes.Change("teams.importStart", async (p, ct) =>
        {
            var (path, name, goAhead, secrets) = (p.Str("path"), p.OptStr("name"), p.Flag("goAheadAnyway"), ImportSecretsOf(p));
            var (key, asCopy, linking) = (p.OptStr("key"), p.Flag("asCopy"), LinkingOf(p));
            return new JsonObject { ["opId"] = await Task.Run(() => bus.StartImport(path, name, goAhead, secrets, key, asCopy, linking), ct) };
        });
        routes.Read("teams.backgroundOps", (p, ct) => new JsonObject { ["ops"] = new JsonArray([.. bus.BackgroundOps.List().Select(o => (JsonNode)PackageOpJson(o))]) });
        routes.Change("teams.backgroundOp.cancel", (p, ct) => Task.FromResult<JsonNode?>(new JsonObject { ["cancelled"] = bus.BackgroundOps.Cancel(p.Str("opId")) }));
        routes.Change("teams.backgroundOp.dismiss", (p, ct) => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = bus.BackgroundOps.Dismiss(p.Str("opId")) }));
        routes.Read("teams.quiet", async (p, ct) => S(await bus.TeamQuietAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        routes.Change("teams.archive", async (p, ct) => await Then(bus.ArchiveTeamAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        routes.Change("teams.unarchive", async (p, ct) => await Then(bus.UnarchiveTeamAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        // delete: { teamId, confirm, deleteScripts?: [script id] } -> { deleted, left, scriptsDeleted: [name], scriptsKept: [{ name, why }] }.
        // deleteScripts: the scripts the person picked to go with the team; each goes only when this team used it and no other
        // team does at that moment, else it stays and scriptsKept says why. Without it every script stays.
        routes.Change("teams.delete", async (p, ct) => await DeleteTeamAsync(await TeamIdAsync(p, ct), p.Str("confirm"), ScriptIds(p["deleteScripts"]), ct));
        routes.Change("teams.reset", async (p, ct) => S(await bus.ResetTeamAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct),
            (p["members"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList(),
            new TeamResetOptions(p.Flag("dropWaiting"), p.Flag("clearHome"), p.Flag("removeClone"), p.Flag("clearDocuments")), ct)));
        // { teamId } reads the team's deliverableExpiryDays (default 3), { teamId, days: 1-365 } sets it; both return { days }.
        routes.ReadOrSet("teams.deliverableExpiry", "days", async (p, ct) => await DeliverableExpiryAsync(p, ct));
        // { teamId } reads "Allow localhost (macOS)" (off by default), { teamId, on } sets it; both return { on, system }.
        routes.ReadOrSet("teams.localhost", "on", async (p, ct) => await LocalhostSettingAsync(p, ct));
        // { teamId } reads "Allow new hiring" (on by default), { teamId, on } sets it; both return { on }.
        routes.ReadOrSet("teams.allowHiring", "on", async (p, ct) => await AllowHiringSettingAsync(p, ct));
        // Read the web (0081, off by default): { teamId } reads it, { teamId, on, confirm? } sets it; the passthrough hosts are
        // added and removed by the person only; the sites the team read, per host. Sets and passthrough changes are audited
        // and are a full viewer's (RemoteAccess).
        routes.ReadOrSet("teams.readWeb", "on", async (p, ct) => await ReadWebSettingAsync(p, ct));
        routes.Change("teams.addReadWebPassthrough", async (p, ct) =>
            ReadWebJson(await bus.AddReadWebPassthroughAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), p.Str("host"), ct)));
        routes.Change("teams.removeReadWebPassthrough", async (p, ct) =>
            ReadWebJson(await bus.RemoveReadWebPassthroughAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), p.Str("host"), ct)));
        routes.Read("teams.readWebSites", async (p, ct) => ReadWebSitesJson(await bus.ReadWebSitesAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        // Over the Cloud Link the names are shown and every value is TeamEnv.HiddenValue, on the read and on a save's
        // answer; a save that sends that text back for a variable keeps the variable's stored value.
        routes.Read("teams.env", async (p, ct) => S(EnvFor(await bus.TeamEnvAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct))));
        routes.Change("teams.setEnv", async (p, ct) => S(EnvFor(await bus.SetTeamEnvAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), EnvEntries(p), ct, hiddenValues: ViaCloud))));
        // Team settings > Secrets this team uses: { env: [name], connections: [{uid, name, kind, fields: [{key, label, secret}]}],
        // agentClis: [name] }. Names only, for every caller: no value and no credential-store read.
        routes.Read("teams.secretsManifest", async (p, ct) => ManifestJson(await bus.TeamSecretsManifestAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        // The Team page's "Ready on this computer" checklist after an import or move: { teamId } -> { items: [{kind, name, fails, fix}] },
        // kind secret, signIn, path, programWaiting, cliMissing or notLinked (an integration the original of a copy is offered to and the copy is not). Each item is checked again on every read; empty: nothing to show.
        // Beside items, moveNotes: null, or { from, lines } when a move from another computer brought this team here and its lines are not dismissed.
        // At this computer's window also code, the 20 characters of the package's code (absent when there is none); lines may then be empty. Every other
        // caller gets no code, and null when a code is all there is.
        routes.Read("teams.readyChecklist", async (p, ct) =>
        {
            var teamId = await TeamIdAsync(p, ct);
            var answer = Teams.TeamReadyChecklist.ToJson(await bus.ReadyChecklistAsync(teamId, ct));
            var notes = await bus.MoveNotesAsync(teamId, ct);
            answer["moveNotes"] = (IsTheWindow ? notes : notes?.WithoutCode())?.ToJson();
            return answer;
        });
        // { teamId } -> { ok: true }: clears those lines for good, and at this computer's window the code too: a viewer who never sees the code
        // does not take it from the person who is to compare it. Safe to repeat.
        routes.Change("teams.moveNotesDismiss", async (p, ct) =>
        {
            await bus.DismissMoveNotesAsync(await TeamIdAsync(p, ct), ct, keepCode: !IsTheWindow);
            return new JsonObject { ["ok"] = true };
        });
        // What of a move waits for the person: {} -> a list. Key codes of moves with secrets, on the old computer { moveId, team, target, code, creates }, on the new one
        // { moveId, source, team, code, creates }; comparisons of the two computers' keys, { moveId, team, target | source, cloudName?, deviceId, ownDeviceId, code,
        // pair: true, secrets (old computer), comparedBefore?, keyChanged, otherAsks, compareHint }; and, on the old computer, the send question { moveId, team, target,
        // cloudName?, deviceId, comparedBefore?, sendSecrets: true, creates }. On the new computer also a move without a package check that waits for the person
        // { moveId, team, source, cloudName?, unchecked: true, comparedBefore?, listEmpty? } and a package that did not pass its check { moveId, team, source,
        // cloudName?, failed: "package_check_failed" }. A code is 20 characters (A-Z, 2-7) without separators. At this computer's window only.
        routes.Read("teams.moveKeyPending", async (_, ct) =>
        {
            AtTheWindow();
            var rows = new JsonArray();
            if (bus.MovesOut is { } outgoing)
            {
                foreach (var row in await outgoing.PendingPairChecksAsync(ct)) rows.Add((JsonNode)row);
                foreach (var row in await outgoing.PendingKeyChecksAsync(ct)) rows.Add((JsonNode)row);
            }
            foreach (var row in bus.MovesIn?.PendingPairChecks() ?? []) rows.Add((JsonNode)row);
            foreach (var row in bus.MovesIn?.PendingKeyCodes() ?? []) rows.Add((JsonNode)row);
            foreach (var row in bus.MovesIn?.PendingUnchecked() ?? []) rows.Add((JsonNode)row);
            foreach (var row in bus.MovesIn?.CheckFailures() ?? []) rows.Add((JsonNode)row);
            return rows;
        });
        // { moveId, same, code } -> { ok: true }: the answer to a comparison on either computer, or to a key code on the old one. code is the one the window
        // showed. Refused: not_found (it has ended), pair_changed or key_changed (not the code of this move; nothing was changed), too_many_peers, same_key,
        // move_key_unavailable.
        routes.Change("teams.moveKeyAnswer", async (p, ct) =>
        {
            AtTheWindow();
            var (moveId, same, code) = (p.Str("moveId"), p.Bool("same"), p.Str("code"));
            try
            {
                if (!(bus.MovesOut is { } outgoing && await outgoing.AnswerPairAsync(moveId, same, code, ct)) && bus.MovesIn?.AnswerPair(moveId, same, code) != true)
                    (bus.MovesOut ?? throw new Teams.MoveRefusal("not_found", "No team is moving from this computer.")).AnswerKeyCheck(moveId, same, code);
            }
            catch (Teams.MoveRefusal e) { throw new RpcException(e.Code, e.Message); }
            return new JsonObject { ["ok"] = true };
        });
        // { moveId, send } -> { ok: true }, on the old computer: the send question. Refused: not_found (no such question waits), not_legal (the export has begun).
        routes.Change("teams.moveSecretsAnswer", async (p, ct) =>
        {
            AtTheWindow();
            var (moveId, send) = (p.Str("moveId"), p.Bool("send"));
            try { await (bus.MovesOut ?? throw new Teams.MoveRefusal("not_found", "No team is moving from this computer.")).AnswerSecretsAsync(moveId, send, ct); }
            catch (Teams.MoveRefusal e) { throw new RpcException(e.Code, e.Message); }
            return new JsonObject { ["ok"] = true };
        });
        // { moveId, allow } -> { ok: true }, on the new computer: a move without a package check, answered once. Refused: not_found (no such question waits).
        routes.Change("teams.moveUncheckedAnswer", (p, _) =>
        {
            AtTheWindow();
            var (moveId, allow) = (p.Str("moveId"), p.Bool("allow"));
            try
            {
                if (bus.MovesIn?.AnswerUnchecked(moveId, allow) != true) throw new Teams.MoveRefusal("not_found", "This question has ended. Start the move again.");
            }
            catch (Teams.MoveRefusal e) { throw new RpcException(e.Code, e.Message); }
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        });
        // { moveId } -> { ok: true }: removes the row of a failed package check for good. Safe to repeat.
        routes.Change("teams.moveFailureDismiss", (p, _) =>
        {
            AtTheWindow();
            bus.MovesIn?.DismissFailure(p.Str("moveId"));
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        });
        // {} -> { deviceId, peers: [{ fingerprint, deviceId, name, confirmedAt }] }: this computer's own ID and the computers it compared codes with.
        // Refused: move_key_unavailable. At this computer's window only.
        routes.Read("teams.movePeers", (_, _) =>
        {
            AtTheWindow();
            var identity = bus.MovesOut?.Identity ?? throw new RpcException(Teams.TeamMoveIdentity.Unavailable, "This computer has no move key.");
            string own;
            try { own = identity.Key().DeviceId; }
            catch (Teams.TeamMoveIdentityException e) { throw new RpcException(e.Code, e.Message); }
            var peers = new JsonArray([.. identity.Peers().Select(peer => (JsonNode)new JsonObject
            {
                ["fingerprint"] = peer.Fingerprint, ["deviceId"] = peer.DeviceId, ["name"] = peer.Name,
                ["confirmedAt"] = peer.ConfirmedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            })]);
            return Task.FromResult<JsonNode?>(new JsonObject { ["deviceId"] = own, ["peers"] = peers });
        });
        // { fingerprint } -> { ok: true }: forgets one compared computer. Safe to repeat. Refused: move_key_unavailable (the list cannot be read or written).
        routes.Change("teams.movePeerForget", (p, _) =>
        {
            AtTheWindow();
            var fingerprint = p.Str("fingerprint");
            var identity = bus.MovesOut?.Identity ?? throw new RpcException(Teams.TeamMoveIdentity.Unavailable, "This computer has no move key.");
            try { identity.Forget(fingerprint); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new RpcException(Teams.TeamMoveIdentity.Unavailable, "The list of compared computers cannot be read or written on this computer.");
            }
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        });
        // What Remove would do with the Connections and integrations a move made for this team, for its confirmation: { teamId } -> { until, items: [{ kind, name,
        // holdsSecret, scripts, watches, programs, keep }] }, names only, newest first. keep is "changed", "used" or "gone", absent for one that would be removed.
        // items is [] and until (ISO UTC) absent when nothing is left (removed or gone) or the 14 days are over; kept entries are listed with keep. At this computer's window only.
        routes.Read("teams.moveRemovePreview", async (p, ct) =>
        {
            AtTheWindow();
            return (await bus.MoveRemovePreviewAsync(await TeamIdAsync(p, ct), ct)).ToJson();
        });
        // { teamId } -> { removed: [{ kind, name }], kept: [{ kind, name, why }] }, or refused: remove_expired. Both lists are [] when nothing is left to remove or keep. What was kept stays on the list (and in the preview with keep)
        // until it can be removed, the notes are dismissed or the 14 days are over, so a second Remove answers the same kept. The package's code stays until it is dismissed. At this computer's window only.
        routes.Change("teams.moveRemoveCreated", async (p, ct) =>
        {
            AtTheWindow();
            try { return (await bus.RemoveMoveCreatedAsync(await TeamIdAsync(p, ct), ct)).ToJson(); }
            catch (Teams.MoveRemoveRefused e) { throw new RpcException(e.Code, e.Message); }
        });
        // An item with link (an entry of the file the team came from, matched against this computer now; at most one item per link.key) is linked
        // here: { teamId, key, targetId, withRules } -> { ok: true, notes: string[] }, or refused: no_such_item, bad_link (targetId is not a candidate now), link_failed
        // (the reason is the message). The same link, checks and audit entry as by hand; a CLI must already be set up here. The item goes once linked.
        // notes: a line for each allowed action that withRules asked for and was not added; [] when all were.
        // confirmedService?: as in a choice of importStart.
        routes.Change("teams.readyLink", async (p, ct) =>
        {
            var notes = await bus.ReadyLinkAsync(await TeamIdAsync(p, ct), p.Str("key"), p.Long("targetId"), p.Flag("withRules"), ct, ConfirmedServiceOf(p["confirmedService"]));
            return new JsonObject { ["ok"] = true, ["notes"] = new JsonArray([.. notes.Select(n => (JsonNode?)n)]) };
        });
        // The person says that the value this computer already has for a Connection is right: { teamId, name } -> { ok: true }, or refused: no_such_item
        // (the Ready box lists nothing for that name), no_value (no value is here to keep). Takes the entry a move left for it away and does NOT confirm
        // the Connection. At this computer's window only: refused to every viewer, over the Cloud Link too.
        routes.Change("teams.readyKeepValue", async (p, ct) =>
        {
            AtTheWindow();
            await bus.ReadyKeepValueAsync(await TeamIdAsync(p, ct), p.Str("name"), ct);
            return new JsonObject { ["ok"] = true };
        });
        // What an export of the team would say about the Connections and integrations it uses: { teamId } -> { links: LinkEntry[] }. Read from the database
        // only (no command, no address, no credential store); every secret left out and named in each entry's hidden.
        routes.Read("teams.exportLinks", async (p, ct) => Teams.TeamLinks.ToExportJson(await bus.ExportLinksAsync(await TeamIdAsync(p, ct), ct)));
        routes.Read("teams.approvals",async (p, ct) => S(await bus.TeamApprovalsAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), ct)));
        routes.Change("teams.addApproval", async (p, ct) => S(await bus.AddTeamApprovalAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), p.Str("text"),
            Provenance.Actor.Current?.User ?? Provenance.Actor.LocalUser, ct)));
        routes.Change("teams.removeApproval", async (p, ct) => await Then(bus.RemoveTeamApprovalAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), p.Long("id"), ct)));
    }

    /// <summary>Whether the call in progress is the person's at this computer's window: a viewer, the Concierge and a companion client are not at the computer.</summary>
    private static bool IsTheWindow => Provenance.Actor.Current?.Via == Provenance.Actor.App;

    /// <summary>Refuses every caller but the person at this computer's window.</summary>
    private static void AtTheWindow()
    {
        if (!IsTheWindow) throw new RpcException("forbidden", Link.RemoteAccess.MoveWindowOnlyRefusal);
    }

    /// <summary>The call's <c>links</c> as the choices of an import; none sent is an import that links nothing and lists what is left for later.</summary>
    private static Teams.ImportLinking LinkingOf(Ipc.RpcArgs p)
    {
        if (p["links"] is null) return Teams.ImportLinking.None;
        if (p["links"] is not JsonArray array) throw new Ipc.RpcException("bad_params", "links is a list of { key, targetId, withRules }");
        var choices = new List<Teams.LinkChoice>();
        foreach (var node in array)
        {
            if (node is not JsonObject o || o["key"] is not JsonValue k || !k.TryGetValue<string>(out var key) || key.Length == 0
                || o["targetId"] is not JsonValue t || !t.TryGetValue<long>(out var target)
                || (o["withRules"] is { } w && !(w is JsonValue wv && wv.TryGetValue<bool>(out _))))
                throw new Ipc.RpcException("bad_params", "links is a list of { key, targetId, withRules }");
            choices.Add(new Teams.LinkChoice(key, target, o["withRules"]?.GetValue<bool>() ?? false, ConfirmedServiceOf(o["confirmedService"])));
        }
        return new Teams.ImportLinking(choices);
    }

    /// <summary>The optional <c>confirmedService</c> of a choice: null is unset, anything but text is refused.</summary>
    private static string? ConfirmedServiceOf(JsonNode? node) => node is null ? null
        : node is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new Ipc.RpcException("bad_params", "confirmedService is a text");

    /// <summary>One background op as the contract's Op object.</summary>
    internal static JsonObject PackageOpJson(Bus.PackageOpInfo o) => new()
    {
        ["opId"] = o.OpId, ["op"] = o.Op, ["teamId"] = o.TeamId, ["teamName"] = o.TeamName, ["state"] = o.State, ["step"] = o.Step,
        ["stepDetail"] = o.StepDetail, ["bytesWritten"] = o.BytesWritten, ["totalBytes"] = o.TotalBytes, ["totalIsEstimate"] = o.TotalIsEstimate,
        ["percent"] = o.Percent, ["startedAt"] = o.StartedAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["endedAt"] = o.EndedAt?.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ["path"] = o.Path,
        ["sizeBytes"] = o.SizeBytes, ["error"] = o.Error, ["teamPaused"] = o.TeamPaused,
        ["stepPercent"] = o.StepPercent,
        ["needs"] = new JsonArray([.. (o.Needs ?? []).Select(n => (JsonNode?)n)]),
    };
    private static JsonObject PackageProgressJson(Teams.PackageProgress? v) => new()
    {
        ["op"] = v?.Op, ["step"] = v?.Step, ["percent"] = v?.Percent ?? 0,
        ["running"] = v is not null && v.Step is not ("done" or "failed" or "cancelled"),
    };

    /// <summary>The export options in a call's <c>profile</c> and <c>parts</c>.</summary>
    private static Teams.ExportOptions OptionsOf(Ipc.RpcArgs p) => BusEngine.ExportOptionsOf(p["profile"], p["parts"]);

    private static JsonObject ExportJson(Teams.ExportResult r) => new() { ["path"] = r.Path, ["bytes"] = r.Bytes, ["key"] = r.TeamKey, ["name"] = r.TeamName };

    internal static JsonObject PreviewJson(Teams.ImportPreview v) => new()
    {
        ["canImport"] = v.CanImport,
        ["team"] = v.Team is null ? null : new JsonObject { ["uid"] = v.Team.Uid, ["key"] = v.Team.Key, ["name"] = v.Team.Name },
        ["finalName"] = v.FinalName,
        ["suggestedName"] = v.SuggestedName,
        ["copyAvailable"] = v.CopyAvailable,
        ["asCopy"] = v.AsCopy,
        ["finalKey"] = v.FinalKey,
        ["suggestedKey"] = v.SuggestedKey,
        ["issues"] = new JsonArray([.. v.Issues.Select(i => (JsonNode?)new JsonObject { ["code"] = i.Code, ["message"] = i.Message, ["blocking"] = i.Blocking })]),
        ["counts"] = new JsonObject(v.Counts.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value))),
        ["repos"] = new JsonArray([.. v.Repos.Select(r => (JsonNode?)new JsonObject { ["name"] = r.Name, ["role"] = r.Role, ["remoteUrl"] = r.RemoteUrl })]),
        ["secrets"] = new JsonArray([.. v.Secrets.Select(s => (JsonNode?)s)]),
        ["notCarried"] = new JsonArray([.. v.NotCarried.Select(g => (JsonNode?)new JsonObject { ["key"] = g.Key, ["label"] = g.Label, ["why"] = g.Why, ["count"] = g.Count })]),
        ["exportedAt"] = v.ExportedAt,
        ["bytes"] = v.Bytes,
        ["leftOut"] = LeftOutJson(v.LeftOut),
        ["profile"] = v.Profile,
        ["secretsSealed"] = v.SecretsSealed,
        ["parts"] = new JsonArray([.. v.Parts.Select(p => (JsonNode?)new JsonObject
        {
            ["key"] = p.Key, ["days"] = p.Days, ["files"] = new JsonArray([.. p.Files.Select(f => (JsonNode?)f)]),
        })]),
    };

    private static JsonArray LeftOutJson(IReadOnlyList<Teams.LeftOutRule> rules) =>
        new([.. rules.Select(r => (JsonNode?)new JsonObject { ["rule"] = r.Rule, ["count"] = r.Count, ["bytes"] = r.Bytes })]);

    internal static JsonObject DataReportJson(Teams.TeamDataReport r) => new()
    {
        ["teamId"] = r.TeamId,
        ["measuredAt"] = r.MeasuredAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["groups"] = new JsonArray([.. r.Groups.Select(g => (JsonNode?)new JsonObject { ["key"] = g.Key, ["label"] = g.Label, ["rows"] = g.Rows, ["bytes"] = g.Bytes })]),
        ["files"] = new JsonArray([.. r.Files.Select(f => (JsonNode?)new JsonObject
        {
            ["kind"] = f.Kind, ["bytes"] = f.Bytes, ["count"] = f.Count,
            ["largest"] = new JsonArray([.. f.Largest.Select(l => (JsonNode?)new JsonObject
            {
                ["path"] = l.Path, ["bytes"] = l.Bytes, ["member"] = l.Member, ["removable"] = l.Removable, ["kept"] = l.Kept, ["totalBytes"] = l.TotalBytes ?? l.Bytes,
            })]),
        })]),
        ["members"] = new JsonArray([.. r.Members.Select(m => (JsonNode?)new JsonObject
        {
            ["member"] = m.Member, ["running"] = m.Running, ["homeBytes"] = m.HomeBytes, ["cloneBytes"] = m.CloneBytes,
            ["worktreeBytes"] = m.WorktreeBytes, ["profileBytes"] = m.ProfileBytes, ["tempBytes"] = m.TempBytes,
            ["deleted"] = m.Deleted, ["folderBytes"] = m.FolderBytes,
        })]),
        ["backlog"] = r.Backlog is { } b ? new JsonObject { ["items"] = b.Items, ["archived"] = b.Archived, ["noTeam"] = b.NoTeam } : null,
        ["profiles"] = new JsonArray([.. r.Profiles.Select(p => (JsonNode?)new JsonObject
        {
            ["key"] = p.Key, ["label"] = p.Label, ["includes"] = new JsonArray([.. p.Includes.Select(i => (JsonNode?)i)]), ["estimateBytes"] = p.EstimateBytes,
            ["pieces"] = new JsonArray([.. (p.Pieces ?? []).Select(x => (JsonNode?)new JsonObject
            {
                ["key"] = x.Key, ["label"] = x.Label, ["bytes"] = x.Bytes,
                ["detail"] = new JsonArray([.. x.Detail.Select(d => (JsonNode?)new JsonObject { ["label"] = d.Label, ["bytes"] = d.Bytes })]),
            })]),
            ["notCounted"] = new JsonArray([.. (p.NotCounted ?? []).Select(i => (JsonNode?)i)]),
        })]),
        ["parts"] = new JsonArray([.. r.Parts.Select(p => (JsonNode?)new JsonObject
        {
            ["key"] = p.Key, ["label"] = p.Label, ["hasDays"] = p.HasDays, ["estimateBytes"] = p.EstimateBytes,
        })]),
        ["homeFiles"] = new JsonArray([.. r.HomeFiles.Select(h => (JsonNode?)new JsonObject { ["member"] = h.Member, ["path"] = h.Path, ["bytes"] = h.Bytes })]),
    };

    internal static JsonObject CleanupJson(Sandboxing.MemberCleanup c) => new()
    {
        ["removedBytes"] = c.RemovedBytes,
        ["removedEntries"] = c.RemovedEntries,
        ["skipped"] = new JsonArray([.. c.Skipped.Select(s => (JsonNode?)new JsonObject { ["path"] = s.Path, ["reason"] = s.Reason })]),
    };

    internal static JsonObject CleanupStatusJson(IReadOnlyList<Sandboxing.CleanupProgress> running) => new()
    {
        ["running"] = new JsonArray([.. running.Select(r => (JsonNode?)new JsonObject
        {
            ["member"] = r.Member,
            ["kinds"] = new JsonArray([.. r.Kinds.Select(k => (JsonNode?)k)]),
            ["startedAt"] = r.StartedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
            ["removedEntries"] = r.RemovedEntries,
            ["removedBytes"] = r.RemovedBytes,
        })]),
    };

    private static JsonObject EstimateJson(Teams.ExportEstimate e) => new() { ["bytes"] = e.Bytes, ["files"] = e.Files, ["leftOut"] = LeftOutJson(e.LeftOut) };

    internal static JsonObject ImportJson(Teams.ImportResult r) => new()
    {
        ["teamId"] = r.TeamId, ["name"] = r.Name, ["key"] = r.Key,
        ["needs"] = new JsonArray([.. r.Needs.Select(n => (JsonNode?)n)]),
        // Counts of what the file's secrets became, and the names (never a value) to set again or sign in again.
        ["secretsRestored"] = r.Secrets.Restored.Count, ["secretsSetAgain"] = r.Secrets.SetAgain.Count,
        ["setAgain"] = new JsonArray([.. r.Secrets.SetAgain.Select(n => (JsonNode?)n)]),
        ["signInAgain"] = new JsonArray([.. r.Secrets.SignInAgain.Select(n => (JsonNode?)n)]),
    };

    /// <summary>The secrets an export seals: <c>includeSecrets</c> with its <c>passphrase</c>; null when not asked for. A short or missing passphrase is refused when the export starts.</summary>
    private static Teams.ExportSecrets? ExportSecretsOf(Ipc.RpcArgs p) =>
        p.Flag("includeSecrets") ? new Teams.ExportSecrets(p.OptStr("passphrase")) : null;

    /// <summary>What an import does with the sealed secrets: <c>passphrase</c> opens them, <c>withoutSecrets</c> leaves them out.</summary>
    private static Teams.ImportSecrets? ImportSecretsOf(Ipc.RpcArgs p) =>
        p.OptStr("passphrase") is { Length: > 0 } || p.Flag("withoutSecrets") ? new Teams.ImportSecrets(p.OptStr("passphrase"), p.Flag("withoutSecrets")) : null;

    private static JsonObject DrainJson(DrainStatus s) => new()
    {
        ["team"] = s.Team,
        ["state"] = s.State,
        ["prior"] = s.Prior,
        ["waiting"] = new JsonArray([.. s.Waiting.Select(w => (JsonNode?)w)]),
    };

    private static JsonObject ManifestJson(SecretsManifest m) => new()
    {
        ["env"] = new JsonArray(m.Env.Select(n => (JsonNode?)n).ToArray()),
        ["connections"] = new JsonArray(m.Connections.Select(c => (JsonNode?)new JsonObject
        {
            ["uid"] = c.Uid,
            ["name"] = c.Name,
            ["kind"] = c.Kind,
            ["fields"] = new JsonArray(c.Fields.Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret }).ToArray()),
        }).ToArray()),
        ["agentClis"] = new JsonArray(m.AgentClis.Select(n => (JsonNode?)n).ToArray()),
    };

    /// <summary>
    /// teams.list: each team as the bus counts it, named by its uid and key; the integer id stays inside the database.
    /// A call names a team by that uid (team), or by the old whole number in teamId.
    /// </summary>
    private async Task<JsonNode?> TeamListAsync(CancellationToken ct)
    {
        // Polled by the window: read without the bus gate, so a run-slot pass holding it does not stall the list.
        var teams = await bus.TeamsForScreenAsync(ct);
        var keys = (await bus.TeamKeysForScreenAsync(ct)).ToDictionary(k => k.TeamId);
        var rows = new JsonArray();
        var moved = bus.MovedAway?.Invoke();
        var killHeld = await bus.KillHeldForScreenAsync(ct);
        foreach (var t in teams)
        {
            var row = (JsonObject)S(t)!;
            row.Remove("id");
            row["killHeld"] = killHeld;
            var found = keys.GetValueOrDefault(t.Id);
            row["uid"] = found?.Uid;
            row["key"] = found?.Key;
            // Only an archived team carries the mark: a team that came back (imported again) is not "moved to".
            if (t.Archived && found?.Uid is { } uid && moved is not null && moved.TryGetValue(uid, out var to))
            {
                row["movedTo"] = to.Computer;
                // The package's code, for the person at this computer only: one seen through the cloud would prove nothing.
                if (IsTheWindow && to.Code is { } code) row["movedCode"] = code;
            }
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>A team's key as the window shows it: {name, uid, key, keyConfirmed, aliases}; the uid names the team in a call.</summary>
    private static JsonObject KeyJson(TeamKeyRow k) => new()
    {
        ["name"] = k.Name,
        ["uid"] = k.Uid,
        ["key"] = k.Key,
        ["keyConfirmed"] = k.KeyConfirmed,
        ["aliases"] = new JsonArray(k.Aliases.Select(a => (JsonNode?)a).ToArray()),
    };

    /// <summary>teams.rename: the team renamed, as {teamId, name, key, folder}.</summary>
    private async Task<JsonObject> RenameAsync(long teamId, string? name, CancellationToken ct)
    {
        var row = await bus.RenameTeamAsync(teamId, name, ct);
        var key = await bus.TeamKeysAsync(ct);
        return new JsonObject
        {
            ["teamId"] = row.Id,
            ["name"] = row.Name,
            ["key"] = key.FirstOrDefault(k => k.TeamId == row.Id)?.Key,
            ["folder"] = await bus.TeamFolderAsync(row.Id, ct),
        };
    }

    /// <summary>{clashes: [...]} (teams.keyClashes): each recorded clash with its team; one of a team no longer here is left out.</summary>
    private static JsonObject ClashesJson(IReadOnlyList<TeamKeyRow> teams, IReadOnlyList<BusStore.StoredKeyClash> clashes) => new()
    {
        ["clashes"] = new JsonArray(clashes.Select(c => (teams.FirstOrDefault(t => string.Equals(t.Uid, c.TeamUid, StringComparison.OrdinalIgnoreCase)), c))
            .Where(x => x.Item1 is not null)
            .Select(x => (JsonNode?)new JsonObject
            {
                ["name"] = x.Item1!.Name,
                ["key"] = x.Item1.Key,
                ["uid"] = x.c.TeamUid,
                ["reason"] = x.c.Clash.Reason,
                ["kind"] = x.c.Clash.Kind,
                ["value"] = x.c.Clash.Value,
                ["heldByAs"] = x.c.Clash.HeldByAs,
                ["heldByComputer"] = x.c.Clash.HeldByComputer,
            }).ToArray()),
    };

    /// <summary>{teams: [team key]} (teams.keys, teams.keyNotice).</summary>
    private static JsonObject KeysJson(IReadOnlyList<TeamKeyRow> rows) => new() { ["teams"] = new JsonArray(rows.Select(r => (JsonNode?)KeyJson(r)).ToArray()) };

    /// <summary>teams.hireList / teams.setHireList name the team as team (its id or name) or teamId.</summary>
    private async Task<long> HireListTeamAsync(RpcArgs p, CancellationToken ct)
    {
        if (p.OptLong("teamId") is { } id) return id;
        if (p.OptLong("team") is { } byId) return byId;
        var name = p.OptStr("team") ?? throw new RpcException("bad_params", "team is required");
        var teams = await bus.TeamsAsync(ct);
        return TeamNames.Find(teams, t => t.Name, name)?.Id
            ?? throw new RpcException("no_such_team", TeamNames.NotFound(name, teams.Select(t => t.Name)));
    }

    /// <summary>
    /// Hire list rows [{role, agent, model|null, count?, ratioOf?, ratioEvery?}] (null when the field is absent). count and
    /// ratioEvery are whole numbers or null, ratioOf is text or null (anything else is bad_params, never read as unset);
    /// their ranges and the rest are the bus's (bad_hire_list).
    /// </summary>
    private static List<HireListRow>? HireRows(JsonNode? rows) =>
        rows is JsonArray a
            ? a.Select(r => new RpcArgs(r)).Select(r => new HireListRow(r.OptStr("role") ?? "", r.OptStr("agent") ?? "", r.OptStr("model"),
                HireNumber(r, "count"), HireText(r, "ratioOf"), HireNumber(r, "ratioEvery"))).ToList()
            : null;

    private static int? HireNumber(RpcArgs r, string key) =>
        r.Object?[key] is null ? null
        : r.OptLong(key) is { } l ? (int)Math.Clamp(l, int.MinValue, int.MaxValue) // out of range: refused by the bus with the range
        : throw new RpcException("bad_params", $"{HireRowName(r)}'s {key} must be a whole number");

    /// <summary>
    /// Missing or JSON null = unset; a string = the value; an empty or white-space-only string (space, tab, NBSP, U+3000,
    /// CR/LF) = bad_params, never read as unset; a number, true/false, an object or an array = bad_params.
    /// </summary>
    private static string? HireText(RpcArgs r, string key) =>
        r.Object?[key] switch
        {
            null => null,
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>() is { } s && !string.IsNullOrWhiteSpace(s)
                ? s
                : throw new RpcException("bad_params", $"{HireRowName(r)}'s {key} must name a role"),
            _ => throw new RpcException("bad_params", $"{HireRowName(r)}'s {key} must be text (a role's name)"),
        };

    private static string HireRowName(RpcArgs r) =>
        r.OptStr("role") is { } role && !string.IsNullOrWhiteSpace(role) ? $"the {role.Trim()} hire list row" : "a hire list row";

    /// <summary>
    /// teams.create {name, managerName?, managerCli?, members?: [{name, cli, model?, role?}], hireList?: [{role, agent, model}],
    /// repos?: [{url} | {path}], noRepo?, key?} -> {teamId, key, main, added}. key: the team's key (any case; absent or
    /// blank: the suggestion for the name), refused before anything is made when the rule does not allow it (bad_key) or
    /// another team holds it (key_taken). The repositories: the first is the main one, the rest are
    /// added (writable); repoUrl or repoPath alone still work as a one-item list. Neither a repository nor noRepo is refused
    /// (<see cref="Teams.NewTeamRepos.NoneGiven"/>); noRepo makes the app's own empty repository at the first run. Every
    /// repository is checked first (teams.checkRepos) and any refusal makes nothing; a failure after that takes back what
    /// was made. What is not given comes from Settings > Teams (the saved Manager, the member rows ticked "On new
    /// teams", the default hire list). A member name that is a job word alone (a role's name, or Developer, Tester or
    /// Reviewer) gets a free first name from the member-name list, or with none free is "Reviewer", then "Reviewer 2"; any
    /// other name is used as typed. A member row's role names it (when it has no name), gives its agent (when it has none)
    /// and its standing job. A refused member row (bad_name, exists, no_such_role) makes nothing, and its message starts
    /// "Member &lt;n&gt;: ", n being its position in members from 1.
    /// </summary>
    private async Task<JsonNode?> CreateTeamAsync(RpcArgs p, CancellationToken ct)
    {
        var name = p.Str("name");
        var members = p["members"] is JsonArray given
            ? given.Select(n => (Name: n?["name"]?.GetValue<string>() ?? "", Cli: n?["cli"]?.GetValue<string>())).ToList()
            : null;
        var roles = p["members"] is JsonArray withRoles ? withRoles.Select(n => new RpcArgs(n).OptStr("role")).ToList() : null;
        var plan = await bus.PlanNewTeamAsync(p.OptStr("managerName"), p.OptStr("managerCli"), members, ct, roles, HireRows(p["hireList"]));
        var team = TeamNames.Normalize(name);
        if ((await bus.TeamsAsync(ct)).Any(t => TeamNames.Same(t.Name, team)))
            throw new RpcException("exists", $"a team named {team} already exists");
        // The key, when given, is checked before anything is made (bad_key, key_taken); absent or blank: the suggestion.
        var key = p.OptStr("key") is { } typedKey && !string.IsNullOrWhiteSpace(typedKey) ? await bus.CheckTeamKeyAsync(typedKey, null, ct) : null;
        var list = RepoList(p);
        var noRepo = p.Flag("noRepo");
        if (list.Count == 0 && !noRepo) throw new RpcException("no_repo", Teams.NewTeamRepos.NoneGiven);
        if (list.Count > 0 && noRepo) throw new RpcException("bad_params", "give repositories or choose No repository, not both");

        // The team's folder is chosen once, before anything is made: the clones go by it, are checked by it, and the
        // team's row stores it.
        var folder = await bus.PickNewTeamFolderAsync(team, key, ct);
        // Every repository is checked before anything is made: a refusal leaves no team, no folder and no clone.
        var checks = await Teams.NewTeamRepos.CheckAsync(list, team, bus.Repos, ct, folder: folder);
        var refused = list.Zip(checks).Where(x => !x.Second.Ok).Select(x => x.Second.Reason!).ToList();
        if (refused.Count > 0) throw new RpcException("repo_refused", string.Join("; ", refused));
        var repos = bus.Repos;
        if (repos is null && (list.Any(r => r.Url is not null) || list.Count > 1 || checks.Any(c => c.Empty)))
            throw new RpcException("unavailable", "cloning and adding repositories need the app's data folder");

        var made = new List<string>();   // clones this call made
        var inited = new List<string>(); // .git folders this call made in empty folders
        long? teamId = null;
        var added = new JsonArray();
        try
        {
            string? repoPath = null;
            if (list.FirstOrDefault() is { } main)
            {
                if (main.Url is { } url) made.Add(repoPath = await repos!.CloneForTeamAsync(team, url, ct, folder));
                else
                {
                    repoPath = main.Path;
                    await Teams.NewTeamRepos.InitIfEmptyAsync(team, main.Path!, checks[0], repos!, inited, ct);
                }
            }
            teamId = await bus.CreatePlannedTeamAsync(name, plan, repoPath, ct, key, folder);
            for (var i = 1; i < list.Count; i++)
            {
                var r = list[i];
                if (r.Path is { } picked) await Teams.NewTeamRepos.InitIfEmptyAsync(team, picked, checks[i], repos!, inited, ct);
                var extra = await repos!.AddExtraAsync(teamId.Value, team, Teams.NewTeamRepos.NameOf(r), r.Path, r.Url, writable: true, ct);
                if (r.Url is not null) made.Add(extra.Path);
                added.Add(extra.Name);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || teamId is not null || made.Count > 0 || inited.Count > 0)
        {
            // Not made whole: what this call made goes again, so the person can fix the list and try once more.
            if (teamId is not null) { try { await bus.DeleteTeamAsync(team, CancellationToken.None); } catch (Exception) { /* left for the person: logged by the delete */ } }
            var left = new List<string>();
            foreach (var path in made.Concat(inited)) Teams.TeamRepos.RemoveMade(path, left);
            if (e is ArgumentException or InvalidOperationException) throw new RpcException("clone_failed", e.Message);
            throw;
        }
        await SetNewTeamModelsAsync(teamId.Value, plan, p, ct);
        var created = (await bus.TeamKeysAsync(ct)).FirstOrDefault(k => k.TeamId == teamId.Value);
        return new JsonObject
        {
            ["teamId"] = created?.Uid ?? teamId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["key"] = created?.Key,
            ["main"] = list.FirstOrDefault()?.Text,
            ["added"] = added,
        };
    }

    /// <summary>teams.create's and teams.checkRepos's repository list (repos, or the older repoUrl / repoPath as one item).</summary>
    private static IReadOnlyList<Teams.NewTeamRepo> RepoList(RpcArgs p)
    {
        try { return Teams.NewTeamRepos.Parse(p["repos"], p.OptStr("repoPath"), p.OptStr("repoUrl")); }
        catch (ArgumentException e) { throw new RpcException("bad_params", e.Message); }
    }

    /// <summary>teams.checkRepos {repos, name?, key?} -> {results: [{ok, reason?}]}: each repository checked as teams.create
    /// checks it (an address's clone where the new team's folder would be: named after key, or the name's suggestion), nothing made.</summary>
    private async Task<JsonNode?> CheckReposAsync(RpcArgs p, CancellationToken ct)
    {
        var name = p.OptStr("name");
        var folder = string.IsNullOrWhiteSpace(name) ? null : await bus.PickNewTeamFolderAsync(name, p.OptStr("key"), ct);
        return Teams.NewTeamRepos.Json(await Teams.NewTeamRepos.CheckAsync(RepoList(p), name, bus.Repos, ct, folder: folder));
    }

    /// <summary>The person's CLIs on this computer (gh for teams.githubRepos), from the files kept for them, else the lookup's. Tests set a fake.</summary>
    public Teams.HostCliRunner HostCli
    {
        get => _hostCli ?? Teams.PullRequestProviders.HostRunner(bus.Repos?.CliFiles ?? Integrations.CliFiles.LookupOnly);
        set => _hostCli = value;
    }

    private Teams.HostCliRunner? _hostCli;

    /// <summary>
    /// teams.githubRepos -> {github: [{nameWithOwner, url}], recent: [address]}: the person's GitHub repositories from
    /// their own gh (<c>gh repo list</c>; [] when gh is missing or signed out), and the addresses the teams already use
    /// (their main repositories' origins and their added repositories' addresses).
    /// </summary>
    private async Task<JsonNode?> GitHubReposAsync(CancellationToken ct)
    {
        var github = new JsonArray();
        var r = await HostCli("gh", Path.GetTempPath(), ["repo", "list", "--json", "nameWithOwner,url", "--limit", "200"], ct);
        if (r.ExitCode == 0)
        {
            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(r.Stdout); } catch (System.Text.Json.JsonException) { }
            foreach (var item in parsed as JsonArray ?? [])
                if (item?["nameWithOwner"] is JsonValue n && n.TryGetValue<string>(out var nwo) && item["url"] is JsonValue u && u.TryGetValue<string>(out var url))
                    github.Add(new JsonObject { ["nameWithOwner"] = nwo, ["url"] = url });
        }
        var recent = new List<string>();
        if (bus.Repos is { } repos)
        {
            foreach (var t in await bus.TeamsAsync(ct))
            {
                // The main repository: the one in use, or (before the team's first run) the folder or clone it was made with.
                if ((repos.RepoOf(t.Id)?.Path ?? t.RepoPath) is { } main && Directory.Exists(main))
                {
                    var origin = await repos.Git.TryRunAsync(main, ["remote", "get-url", "origin"], ct);
                    if (origin.ExitCode == 0 && Teams.TeamRepos.IsAddress(origin.Stdout.Trim())) recent.Add(Teams.PersonGitPush.Redact(origin.Stdout.Trim()));
                }
                recent.AddRange(repos.ExtrasOf(t.Id).Select(e => e.Source).OfType<string>());
            }
        }
        return new JsonObject
        {
            ["github"] = github,
            ["recent"] = new JsonArray(recent.Distinct(StringComparer.OrdinalIgnoreCase).Select(a => (JsonNode?)a).ToArray()),
        };
    }

    /// <summary>
    /// The models chosen in the New team dialog: managerModel, and members[i].model for the i-th member row (the plan keeps
    /// the rows' order; a job word alone got a first name added, so the row is found by its planned name). A blank model
    /// leaves the agent's default. Set like Member settings does (members.update), so the change log records it.
    /// </summary>
    private async Task SetNewTeamModelsAsync(long teamId, NewTeamPlan plan, RpcArgs p, CancellationToken ct)
    {
        static string Key(string n) { try { return Teams.MemberNames.IdFor(n); } catch (ArgumentException) { return n.Trim(); } }
        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (p["members"] is JsonArray given)
            for (var i = 0; i < given.Count && i < plan.Members.Count; i++)
                if (new RpcArgs(given[i]).OptStr("model")?.Trim() is { Length: > 0 } model) wanted[Key(plan.Members[i].Name)] = model;
        var managerModel = p.OptStr("managerModel")?.Trim();
        if (wanted.Count == 0 && string.IsNullOrEmpty(managerModel)) return;
        foreach (var row in (await bus.AllMemberRowsAsync(ct)).Where(r => r.TeamId == teamId))
        {
            var model = row.Role == "manager" ? managerModel : wanted.GetValueOrDefault(Key(row.Name));
            if (!string.IsNullOrEmpty(model) && model != row.Model)
                await bus.UpdateMemberAsync(row.Id, row.Cli, row.Instructions, model, row.Credential, ct);
        }
    }

    /// <summary>teams.setDefaults {manager?: {name, cli}, members?: [{name, cli, onNewTeams}], memberNamesText?, country?, hireList?: [{role, agent, model}]} -> {saved, rejected}.</summary>
    private Task<TeamDefaultsSaved> SetTeamDefaultsAsync(RpcArgs p, CancellationToken ct)
    {
        var manager = p.OptObj("manager") is not null
            ? new ManagerDefault(p.Sub("manager").OptStr("name") ?? "", p.Sub("manager").OptStr("cli") ?? "")
            : null;
        var members = p["members"] is JsonArray rows
            ? rows.Select(r => new MemberDefault(new RpcArgs(r).OptStr("name") ?? "", new RpcArgs(r).OptStr("cli") ?? "claude",
                r?["onNewTeams"] is JsonValue v && v.TryGetValue<bool>(out var on) && on)).ToList()
            : null;
        return bus.SetTeamDefaultsAsync(manager, members, p.OptStr("memberNamesText"), p.OptStr("country"), ct, HireRows(p["hireList"]));
    }

    /// <summary>teams.generateNames {country} -> {names}: popular first names of the country from the Concierge's default agent, not saved.</summary>
    private async Task<JsonNode?> GenerateNamesAsync(RpcArgs p, CancellationToken ct)
    {
        var country = Teams.MemberNameList.Country(p.Str("country")) ?? throw new RpcException("bad_country", $"'{p.Str("country")}' is not a country of the list");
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
        var wire = await Wire.ReadAsync(bus, ct);
        foreach (var card in cards)
        {
            var node = S(card)!.AsObject();
            MonitorRoutes.WireCard(node, teamId, wire);
            node["attention"] = Attention(card, asking, reports);
            // Cleared by a policy save even though the last run's class and reason stay on the card.
            node["policyRefusedStart"] = policies.PolicyRefusedStart(card.Member.Id) is not null;
            node["hasClone"] = Code.CodeHost.HasClone(bus.Repos, card.Member);
            // A script's member's tile is the script's (scripts.get), not an agent's.
            node["kind"] = bus.ScriptMembers?.IsScriptMember(card.Member.Id) == true ? "script" : "agent";
            if (Models is { } models) node["agentModel"] = Agents.MemberModels.Json(models.For(card.Member));
            try
            {
                var effective = policies.Effective(card.Member.Id, layouts.For(card.Member, everyone), shared!);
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
    /// teams.localhost: reads, or sets with "on" (true or false; anything else is refused), the team's "Allow localhost
    /// (macOS)". A set is audited and is a full-access change (RemoteAccess: refused for a Visitor). The answer's system is
    /// this computer's ("macos", "windows" or "linux"), where the team runs: a viewer elsewhere cannot tell it.
    /// </summary>
    private async Task<JsonNode> LocalhostSettingAsync(RpcArgs p, CancellationToken ct)
    {
        bool? on = null;
        if (p["on"] is { } raw)
        {
            if (raw is not JsonValue v || !v.TryGetValue<bool>(out var b)) throw new RpcException("bad_request", "on must be true or false");
            on = b;
        }
        return new JsonObject
        {
            ["on"] = await bus.TeamLocalhostAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), on, ct),
            ["system"] = bus.RunsOn.Slug(),
        };
    }

    /// <summary>teams.allowHiring: reads, or sets with "on" (true or false; anything else is refused), Allow new hiring.</summary>
    private async Task<JsonNode> AllowHiringSettingAsync(RpcArgs p, CancellationToken ct)
    {
        bool? on = null;
        if (p["on"] is { } raw)
        {
            if (raw is not JsonValue v || !v.TryGetValue<bool>(out var value)) throw new RpcException("bad_request", "on must be true or false");
            on = value;
        }
        return new JsonObject { ["on"] = await bus.TeamAllowHiringAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), on, ct) };
    }

    /// <summary>
    /// teams.readWeb: reads, or sets with "on" (true or false; anything else is refused), the team's Read the web.
    /// Turning it on for a team whose runs hold a repository, a variable or a Connection needs "confirm": true (the
    /// dialog's explicit confirmation; anything but true or false is refused); without it the answer is confirm_needed
    /// and nothing changes. A set is audited and is a full-access change (RemoteAccess: refused for a Visitor).
    /// Answers { on, passthrough: [host], risks: { repository, variables: [name], connections: [name], any }, limits }.
    /// </summary>
    private async Task<JsonNode> ReadWebSettingAsync(RpcArgs p, CancellationToken ct)
    {
        bool? on = null;
        if (p["on"] is { } raw)
        {
            if (raw is not JsonValue v || !v.TryGetValue<bool>(out var b)) throw new RpcException("bad_request", "on must be true or false");
            on = b;
        }
        var confirm = false;
        if (p["confirm"] is { } rawConfirm)
        {
            if (rawConfirm is not JsonValue c || !c.TryGetValue<bool>(out confirm)) throw new RpcException("bad_request", "confirm must be true or false");
        }
        return ReadWebJson(await bus.TeamReadWebAsync(await TeamNameOf(await TeamIdAsync(p, ct), ct), on, confirm, ct));
    }

    /// <summary>A team's Read the web as Team settings > Network shows it, with the gateway's caps (GatewayHostOptions' defaults).</summary>
    internal static JsonObject ReadWebJson(ReadWebState s)
    {
        var limits = new Gateway.GatewayHostOptions();
        return new JsonObject
        {
            ["on"] = s.On,
            ["passthrough"] = new JsonArray(s.Passthrough.Select(h => (JsonNode?)h).ToArray()),
            ["risks"] = new JsonObject
            {
                ["repository"] = s.Risks.Repository,
                ["variables"] = new JsonArray(s.Risks.Variables.Select(v => (JsonNode?)v).ToArray()),
                ["connections"] = new JsonArray(s.Risks.Connections.Select(c => (JsonNode?)c).ToArray()),
                ["any"] = s.Risks.Any,
            },
            ["limits"] = new JsonObject
            {
                ["methods"] = new JsonArray("GET", "HEAD"),
                ["maxUrlBytes"] = Gateway.RunGateway.MaxUrlBytes,
                ["maxResponseBytes"] = limits.ReadWebMaxResponseBytes,
                ["maxRunBytes"] = limits.ReadWebMaxRunBytes,
            },
        };
    }

    /// <summary>teams.readWebSites: { sites: [{ host, requests, bytes }] }, the most bytes first.</summary>
    private static JsonObject ReadWebSitesJson(IReadOnlyList<Gateway.ReadWebHostTotal> sites) => new()
    {
        ["sites"] = new JsonArray(sites.Select(s => (JsonNode?)new JsonObject { ["host"] = s.Host, ["requests"] = s.Requests, ["bytes"] = s.Bytes }).ToArray()),
    };

    /// <summary>A team is deleted only when the person typed its name (the confirmation, checked here too).</summary>
    private async Task<JsonNode?> DeleteTeamAsync(long teamId, string confirm, IReadOnlyList<long> scriptIds, CancellationToken ct)
    {
        ScriptsRpc? scripts = null;
        if (scriptIds.Count > 0)
        {
            // Refused before the team is touched, so a caller who may not delete scripts never deletes half of what it asked.
            ScriptsRpc.RefuseDeleteUnlessPerson();
            scripts = Scripts() ?? throw new RpcException("unavailable", "scripts are not available in this core");
        }
        var team = await TeamNameOf(teamId, ct);
        if (!string.Equals(confirm.Trim(), team, StringComparison.Ordinal))
            throw new RpcException("not_confirmed", $"type the team's name, {team}, to delete it");
        IReadOnlyList<Yawble.Core.Scripts.ScriptUse> used = [];
        var left = scripts is null
            ? await bus.DeleteTeamAsync(team, ct)
            : await bus.DeleteTeamAfterReadingAsync(team, id => used = scripts.UsesOfTeam(id), ct);
        // The team's uses went with it: a script it alone used is used by none now.
        var gone = scripts?.DeleteWithTeam(scriptIds, used);
        return new JsonObject
        {
            ["deleted"] = team,
            ["left"] = new JsonArray([.. left.Concat(gone?.Left ?? []).Select(l => (JsonNode?)l)]),
            ["scriptsDeleted"] = new JsonArray([.. (gone?.Deleted ?? []).Select(n => (JsonNode?)n)]),
            ["scriptsKept"] = new JsonArray([.. (gone?.Kept ?? []).Select(k => (JsonNode?)new JsonObject { ["name"] = k.Name, ["why"] = k.Why })]),
        };
    }

    /// <summary>teams.delete's deleteScripts: absent or null is none; anything but a list of whole numbers is refused.</summary>
    private static IReadOnlyList<long> ScriptIds(JsonNode? given) => given switch
    {
        null => [],
        JsonArray list => [.. list.Select(n => n is JsonValue v && RpcArgs.WholeNumber(v, out var id) ? id : throw BadScriptIds())],
        _ => throw BadScriptIds(),
    };

    private static RpcException BadScriptIds() => new("invalid_params", "deleteScripts is a list of script ids. Nothing was deleted.");

    /// <summary>Whether the call in progress is a Cloud Link viewer's.</summary>
    private static bool ViaCloud => Provenance.Actor.Current?.Via == Provenance.Actor.Cloud;

    /// <summary>A team's variables as the caller may see them: whole in the window, names only (values hidden) over the Cloud Link.</summary>
    private static IReadOnlyDictionary<string, string> EnvFor(IReadOnlyDictionary<string, string> env) => ViaCloud ? Teams.TeamEnv.Hidden(env) : env;

    /// <summary>The env editor's rows, in order: [{name, value}].</summary>
    private static List<KeyValuePair<string, string>> EnvEntries(RpcArgs p) =>
        (p["entries"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(e => new KeyValuePair<string, string>((e["name"]?.GetValue<string>() ?? "").Trim(), e["value"]?.GetValue<string>() ?? ""))
            .Where(e => e.Key.Length > 0).ToList();

    /// <summary>teams.deliverableExpiry: a get-or-set like teams.push; "days" (a whole number 1-365) sets it.</summary>
    private async Task<JsonObject> DeliverableExpiryAsync(RpcArgs p, CancellationToken ct)
    {
        var team = await TeamNameOf(await TeamIdAsync(p, ct), ct);
        var days = p["days"] switch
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
}
