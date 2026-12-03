using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Tasks;
using static Yawble.Core.Ipc.ToolDefinition;

namespace Yawble.Core.Concierge;

/// <summary>
/// release_computer_setup, for the Concierge and a paired companion client: "set up this computer as a release computer".
/// The platform comes from this computer's OS. One plan (<see cref="ReleaseComputerSetup.PlanAsync"/>) waits for one
/// approval (the actions' confirmation flow: a click in the window, or the person's yes in chat); then every step runs.
/// </summary>
public static class ConciergeReleaseSetup
{
    public const string Tool = "release_computer_setup";

    public static JsonObject Definition() => ToolDefinition.Tool(Tool,
        "Set up this computer as a release computer for a team, when the person asks: a Mac makes a release's mac files, a Linux computer its linux files (the platform comes from this computer's OS; Windows is refused). " +
        "The first call shows ONE plan with exactly what it creates or changes (the programs release-<platform> and release-<platform>-check with their full paths, arguments, folder and time limit, " +
        "the release-watcher script and the commit it comes from, its settings and Every 5 minutes trigger, api.github.com on the team's network list, and the Connection the programs take their secrets from) and waits for the person's approval. " +
        "Once approved it does each step in order, keeps what is already in place, stops at a failed step and says what is done and what is not, then runs the check and posts its checklist in Needs you. " +
        "It never makes a secret or a Connection, never answers a prompt of the OS and never runs sudo. Running it again changes nothing that is in place.",
        ("team", "string", "The team this computer makes releases for.", true),
        ("repo", "string", "The team's repository holding scripts/release-platform.mjs (default main).", false),
        ("confirm", "string", "The token, after the person's yes.", false));

    /// <summary>
    /// What the setup reads and changes in the app: the host tasks (<see cref="HostTaskService"/>), the team's network list,
    /// the scripts and triggers (through the window's own calls, as the person approved them), and the Connections by name.
    /// </summary>
    public sealed class Host(
        BusEngine bus,
        Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui,
        HostTaskService tasks,
        Func<TeamSummary, CancellationToken, Task<IReadOnlyList<ActionRepo>>> repos) : IReleaseSetupHost
    {
        private Scripts.ScriptServices Scripts => bus.ScriptServices ?? throw new ArgumentException("scripts are not available on this computer");

        public async Task<ReleaseSetupLook> LookAsync(long teamId, string? repo, string platform, CancellationToken ct)
        {
            var team = (await bus.TeamsAsync(ct)).FirstOrDefault(t => t.Id == teamId) ?? throw new ArgumentException($"there is no team {teamId}");
            var r = ConciergeReadTools.RepoNamed(await repos(team, ct), repo, x => x.Name, team.Name);
            // The checkout's commit and the full path of the node a program of this repository runs.
            var preview = await tasks.PreviewAsync(teamId, ReleaseComputer.ReleaseDef(platform, "node", r.Name, []), ct);
            var programs = new[] { ReleaseComputer.ReleaseTask(platform), ReleaseComputer.CheckTask(platform) }
                .Select(n => tasks.Store.Task(teamId, n)?.Def).OfType<HostTaskDef>().ToList();
            var hosts = await ui("policy.teamHosts", new JsonObject { ["teamId"] = teamId }, ct) as JsonObject;
            var allowed = (hosts?["hosts"] as JsonArray ?? []).Any(h => string.Equals(h?["host"]?.GetValue<string>(), ReleaseComputer.GitHubHost, StringComparison.OrdinalIgnoreCase));
            var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            var scriptNode = new Scripts.NodeProgram().Find(Policy.TargetOsExtensions.Host, path)?.Path;
            return new ReleaseSetupLook(teamId, team.Name, r.Name, r.Path, preview.Commit, preview.ProgramResolved, scriptNode, programs, allowed,
                await ScriptAsync(teamId, ct), Connection(platform));
        }

        private async Task<ReleaseScriptLook?> ScriptAsync(long teamId, CancellationToken ct)
        {
            if (bus.ScriptServices is not { } s) return null;
            var script = s.Store.Find(ReleaseComputer.ScriptName)
                         ?? s.Store.List().FirstOrDefault(x => string.Equals(x.Name, ReleaseComputer.ScriptName, StringComparison.OrdinalIgnoreCase));
            if (script is null) return null;
            if (s.Store.UseOf(script.Id, teamId) is not { } use) return new ReleaseScriptLook(script.Id, script.SavedCommit, false, [], false, null);
            var on = (await bus.TriggersAsync(teamId, ct)).Any(t => t.MemberId == use.MemberId && t.Enabled
                && t.Schedule.Kind == Triggers.TriggerKinds.Every && t.Schedule.IntervalSec == ReleaseComputer.TriggerEverySeconds);
            return new ReleaseScriptLook(script.Id, script.SavedCommit, true, s.Store.Settings(use.MemberId), on, use.TimeoutMin);
        }

        /// <summary>The Connection of the platform's name, with its secret fields that hold a value; null when there is none.</summary>
        private ReleaseConnectionLook? Connection(string platform)
        {
            var name = ReleaseComputer.ConnectionName(platform);
            var view = tasks.Connections?.List().FirstOrDefault(c => string.Equals(c.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));
            return view is null ? null : new ReleaseConnectionLook(view.Id, view.Name, [.. view.Fields.Where(f => f.Secret && f.Set).Select(f => f.Key)]);
        }

        public Task SaveProgramAsync(long teamId, HostTaskDef def, CancellationToken ct) => tasks.SaveAsync(teamId, def, ct);

        public Task AllowHostAsync(long teamId, string host, CancellationToken ct) =>
            ui("policy.addTeamHost", new JsonObject { ["teamId"] = teamId, ["host"] = host }, ct);

        public async Task<long> AddScriptAsync(string repoPath, string folder, CancellationToken ct)
        {
            var from = Path.Combine(repoPath, folder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(from))
                throw new ArgumentException($"the repository has no {folder}: merge it to the base branch of the checkout ({repoPath}) first");
            var made = await ui("scripts.create", new JsonObject { ["name"] = ReleaseComputer.ScriptName, ["description"] = "" }, ct) as JsonObject
                       ?? throw new ArgumentException("the script was not made");
            var id = made["id"]!.GetValue<long>();
            var key = Scripts.Store.Get(id)!.Key;
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue; // a link is never followed out of the folder
                Scripts.Folders.Write(key, Path.GetRelativePath(from, file).Replace('\\', '/'), await File.ReadAllTextAsync(file, ct));
            }
            await SaveScriptAsync(id, ct);
            return id;
        }

        public async Task SaveScriptAsync(long scriptId, CancellationToken ct)
        {
            var saved = await ui("scripts.save", new JsonObject { ["id"] = scriptId }, ct) as JsonObject ?? [];
            if (saved["saved"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok) return;
            throw new ArgumentException("the script was not saved: " + (saved["problems"]?.ToJsonString() ?? saved["breaks"]?.ToJsonString() ?? "the save was refused"));
        }

        public Task EnableScriptAsync(long scriptId, long teamId, CancellationToken ct) =>
            ui("scripts.enable", new JsonObject { ["id"] = scriptId, ["teamId"] = teamId }, ct);

        public Task SetScriptSettingsAsync(long scriptId, long teamId, JsonObject values, CancellationToken ct) =>
            ui("scripts.settings", new JsonObject { ["id"] = scriptId, ["teamId"] = teamId, ["values"] = values }, ct);

        public async Task SetTriggerAsync(long scriptId, long teamId, int everySeconds, CancellationToken ct)
        {
            var use = Scripts.Store.UseOf(scriptId, teamId) ?? throw new ArgumentException($"{ReleaseComputer.ScriptName} is not enabled on the team");
            var existing = (await bus.TriggersAsync(teamId, ct)).FirstOrDefault(t => t.MemberId == use.MemberId && t.Name == ReleaseComputer.TriggerName);
            var save = new JsonObject
            {
                ["memberId"] = use.MemberId, ["name"] = ReleaseComputer.TriggerName, ["instruction"] = "", ["kind"] = Triggers.TriggerKinds.Every,
                ["intervalSec"] = everySeconds, ["enabled"] = true, ["onlyWhenIdle"] = existing?.OnlyWhenIdle ?? true,
            };
            if (existing is not null) save["id"] = existing.Id;
            await ui("triggers.save", save, ct);
        }
    }
}
