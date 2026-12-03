using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Policy;

namespace Yawble.Core.Tasks;

/// <summary>
/// What a release computer is: the platform it builds (from its OS), the two programs, the watcher script with its
/// settings and trigger, the network host and the Connection the programs take their secrets from.
/// </summary>
public static class ReleaseComputer
{
    public const string Mac = "mac", Linux = "linux";

    public const string ScriptName = "release-watcher", ScriptFolder = "scripts/release-watcher", GitHubHost = "api.github.com", GitHubRepo = "djlsystems/Yawble";
    public const string ReleaseScript = "scripts/release-platform.mjs";

    /// <summary>How often the watcher looks at the releases, the tries per release, and the programs' time limits.</summary>
    public const int TriggerEverySeconds = 300, MaxAttempts = 3, ReleaseTimeoutSeconds = 5400, CheckTimeoutSeconds = 600;

    /// <summary>The trigger's name on the watcher's member.</summary>
    public const string TriggerName = "release-watcher every 5 minutes";

    /// <summary>
    /// The platform this computer builds: macOS gives mac, Linux gives linux. Any other OS is refused with why.
    /// </summary>
    public static string PlatformOf(TargetOs os) => os switch
    {
        TargetOs.MacOS => Mac,
        TargetOs.Linux => Linux,
        _ => throw new ArgumentException(
            $"refused: this computer runs {os}, and a release computer is a Mac (it builds the mac files) or a Linux computer (the linux files). " +
            "The Windows installer is made by scripts/release.ps1 (ask for a release). Nothing was changed."),
    };

    public static string ReleaseTask(string platform) => $"release-{platform}";

    public static string CheckTask(string platform) => $"release-{platform}-check";

    /// <summary>The Connection the programs take their secrets from; never made by the app.</summary>
    public static string ConnectionName(string platform) => platform == Mac ? "Release keys (Mac)" : "Release keys (Linux)";

    /// <summary>
    /// The Connection's fields and the variable each arrives in. The Mac signs SHA256SUMS-mac with the release key too,
    /// so its Connection also has signingKey (LINUX_RELEASE_SIGNING_KEY, the same name the Linux one uses).
    /// </summary>
    public static IReadOnlyList<(string Field, string Variable)> Secrets(string platform) => platform == Mac
        ? [("key", "APPLE_NOTARY_KEY"), ("keyId", "APPLE_NOTARY_KEY_ID"), ("issuer", "APPLE_NOTARY_ISSUER"), ("signingKey", "LINUX_RELEASE_SIGNING_KEY"), ("githubToken", "GH_TOKEN")]
        : [("signingKey", "LINUX_RELEASE_SIGNING_KEY"), ("githubToken", "GH_TOKEN")];

    /// <summary>The bindings for a Connection that has every field; empty when it is missing or lacks one.</summary>
    public static IReadOnlyList<EnvBinding> Bindings(string platform, ReleaseConnectionLook? connection)
    {
        if (connection is null || Secrets(platform).Any(s => !connection.FieldsSet.Contains(s.Field, StringComparer.Ordinal))) return [];
        var id = connection.Id.ToString(CultureInfo.InvariantCulture);
        return [.. Secrets(platform).Select(s => new EnvBinding(s.Variable, id, s.Field, connection.Name))];
    }

    public static HostTaskDef ReleaseDef(string platform, string node, string repo, IReadOnlyList<EnvBinding> bindings) =>
        HostTaskDef.Make(ReleaseTask(platform), node, [ReleaseScript, "--platform", platform], repo, ".", ReleaseTimeoutSeconds,
            envFromConnections: bindings,
            description: $"Builds, signs and uploads the {platform} files of the newest Yawble release (started by the release-watcher script).",
            checkAfter: platform == Mac
                ? "the release page lists its -mac-arm64.dmg, .zip, SHA256SUMS-mac and SHA256SUMS-mac.sig"
                : "the release page lists its -linux-x64.tar.gz, SHA256SUMS-linux and SHA256SUMS-linux.sig");

    public static HostTaskDef CheckDef(string platform, string node, string repo, IReadOnlyList<EnvBinding> bindings) =>
        HostTaskDef.Make(CheckTask(platform), node, [ReleaseScript, "--platform", platform, "--check-setup"], repo, ".", CheckTimeoutSeconds,
            envFromConnections: bindings,
            description: $"Checks this computer can make the {platform} files of a release; builds and uploads nothing.",
            checkAfter: "every line of the release setup checklist in Needs you is ok");

    /// <summary>The watcher's setting values for this platform.</summary>
    public static JsonObject Settings(string platform) => new()
    {
        ["platform"] = platform, ["task"] = ReleaseTask(platform), ["repo"] = GitHubRepo, ["maxAttempts"] = MaxAttempts,
    };
}

/// <summary>A Connection as found by its name: which of its secret fields hold a value (never the values).</summary>
public sealed record ReleaseConnectionLook(long Id, string Name, IReadOnlyList<string> FieldsSet);

/// <summary>The watcher script as found: its saved version, whether the team uses it, its setting values, whether its trigger is on.</summary>
public sealed record ReleaseScriptLook(long Id, string? SavedCommit, bool Enabled, JsonObject Settings, bool TriggerOn, int? TimeoutMin);

/// <summary>What is on this computer for a team now, read before the plan is made.</summary>
/// <param name="Node">The full path of the Node.js a program runs; null when none is found.</param>
/// <param name="ScriptNode">The full path of the Node.js a script run gets; null when none is found.</param>
/// <param name="Programs">The team's entries named release-&lt;platform&gt; and release-&lt;platform&gt;-check that exist.</param>
public sealed record ReleaseSetupLook(
    long TeamId, string Team, string Repo, string RepoPath, string? Commit, string? Node, string? ScriptNode,
    IReadOnlyList<HostTaskDef> Programs, bool HostAllowed, ReleaseScriptLook? Script, ReleaseConnectionLook? Connection);

/// <summary>
/// What the setup reads and changes. <c>ConciergeReleaseSetup.Host</c> in the app (the host tasks, the team's network
/// list, the scripts and triggers); tests fake it. Nothing here answers an OS prompt, runs sudo or makes a secret.
/// </summary>
public interface IReleaseSetupHost
{
    Task<ReleaseSetupLook> LookAsync(long teamId, string? repo, string platform, CancellationToken ct);

    Task SaveProgramAsync(long teamId, HostTaskDef def, CancellationToken ct);

    Task AllowHostAsync(long teamId, string host, CancellationToken ct);

    /// <summary>Makes the script from the repository folder's files and saves them as its version; its id.</summary>
    Task<long> AddScriptAsync(string repoPath, string folder, CancellationToken ct);

    /// <summary>Saves the script's working files as a version.</summary>
    Task SaveScriptAsync(long scriptId, CancellationToken ct);

    Task EnableScriptAsync(long scriptId, long teamId, CancellationToken ct);

    Task SetScriptSettingsAsync(long scriptId, long teamId, JsonObject values, CancellationToken ct);

    /// <summary>Turns on the script's Every trigger (made, or the one named <see cref="ReleaseComputer.TriggerName"/> changed).</summary>
    Task SetTriggerAsync(long scriptId, long teamId, int everySeconds, CancellationToken ct);
}

/// <summary>Where the steps keep what an earlier step made (the script's id).</summary>
public sealed class ReleaseSetupState
{
    public long? ScriptId { get; set; }
}

/// <summary>One step of the plan: what it is, what the plan shows, whether it is in place already, and what it does.</summary>
public sealed record ReleaseSetupStep(string Title, string Shown, bool InPlace, Func<ReleaseSetupState, CancellationToken, Task>? Apply);

/// <summary>The one plan shown for approval: its text (exactly what is shown, and what the approval is bound to) and its steps.</summary>
public sealed record ReleaseSetupPlan(long TeamId, string Team, string Platform, string Text, IReadOnlyList<ReleaseSetupStep> Steps, ReleaseSetupState State)
{
    public bool NothingToChange => Steps.All(s => s.InPlace);
}

public static class ReleaseStepStates
{
    public const string Kept = "kept", Done = "done", Failed = "failed", NotDone = "not done";
}

public sealed record ReleaseSetupOutcome(string Step, string State, string? Note = null);

public sealed record ReleaseSetupResult(IReadOnlyList<ReleaseSetupOutcome> Steps, string Text)
{
    public bool Ok => Steps.All(s => s.State is ReleaseStepStates.Kept or ReleaseStepStates.Done);
}

/// <summary>
/// "Set up this computer as a release computer for &lt;platform&gt;": one plan listing exactly what it creates or changes,
/// one approval, then every step in order. A step already in place is kept and said so; a failed step stops the rest and
/// the result says what is done and what is not; a second run changes nothing. The last step runs the check and posts its
/// checklist (<paramref name="runCheck"/>: the team's id, the platform). A missing Connection is a line of the plan,
/// never something made here.
/// </summary>
public sealed class ReleaseComputerSetup(IReleaseSetupHost host, Func<string, string, CancellationToken, Task> runCheck)
{
    /// <summary>The approval the plan waits for: shown <c>plan</c>, bound to <c>key</c>; runs <c>run</c> once approved, and answers what to tell.</summary>
    public delegate Task<string> Approval(string plan, string key, Func<CancellationToken, Task<string>> run, CancellationToken ct);

    public const string CheckTitle = "Run the check and post the checklist";

    /// <summary>The plan for a team's computer, from what is there now. Refuses (nothing changed) when no Node.js or no commit is found.</summary>
    public async Task<ReleaseSetupPlan> PlanAsync(long teamId, string? repo, string platform, CancellationToken ct)
    {
        if (platform is not (ReleaseComputer.Mac or ReleaseComputer.Linux)) throw new ArgumentException($"the platform is mac or linux, not '{platform}'");
        var look = await host.LookAsync(teamId, repo, platform, ct);
        if (look.Node is null)
            throw new ArgumentException($"refused: no Node.js is found on this computer for the programs. Install Node.js 22 or later, then ask again. Nothing was changed.");
        var state = new ReleaseSetupState { ScriptId = look.Script?.Id };
        var steps = new List<ReleaseSetupStep>();
        var bindings = ReleaseComputer.Bindings(platform, look.Connection);

        foreach (var want in new[] { ReleaseComputer.ReleaseDef(platform, look.Node, look.Repo, bindings), ReleaseComputer.CheckDef(platform, look.Node, look.Repo, bindings) })
        {
            var have = look.Programs.FirstOrDefault(p => p.Name == want.Name);
            // Without the Connection, an entry's own secrets stay as they are: nothing here takes one away.
            var def = look.Connection is null || bindings.Count == 0 ? want with { EnvFromConnections = have?.EnvFromConnections ?? [] } : want;
            var differs = have is null ? null : Differences(have, def);
            var verb = have is null ? "add it" : differs!.Count == 0 ? "already in place: kept" : $"change it ({string.Join(", ", differs)}); saving it asks Always allow again";
            var shown = $"Program {def.Name} on {look.Team}'s list: {verb}\n" +
                        $"   program {def.Program}; arguments {string.Join(", ", def.Args)}; folder {def.Workdir} of the repository {def.Repo}; time limit {def.TimeoutSeconds} s\n" +
                        $"   secrets: {(def.EnvFromConnections.Count == 0 ? "none from a Connection" : string.Join("; ", def.EnvFromConnections.Select(b => b.Shown)))}";
            steps.Add(new ReleaseSetupStep($"Program {def.Name}", shown, differs is { Count: 0 }, (_, t) => host.SaveProgramAsync(teamId, def, t)));
        }

        steps.Add(new ReleaseSetupStep($"Network host {ReleaseComputer.GitHubHost}",
            $"Network: {ReleaseComputer.GitHubHost} on {look.Team}'s network allow list (the watcher reads the releases from GitHub's API): {(look.HostAllowed ? "already in place: kept" : "add it")}",
            look.HostAllowed, (_, t) => host.AllowHostAsync(teamId, ReleaseComputer.GitHubHost, t)));

        var script = look.Script;
        var pinned = look.Commit is { } c ? $"at commit {c}" : "at the checkout's commit";
        steps.Add(script switch
        {
            null => new ReleaseSetupStep($"Script {ReleaseComputer.ScriptName}",
                $"Script {ReleaseComputer.ScriptName}: add it from {ReleaseComputer.ScriptFolder} of the repository {look.Repo} {pinned}, saved as its version",
                false, async (s, t) => s.ScriptId = await host.AddScriptAsync(look.RepoPath, ReleaseComputer.ScriptFolder, t)),
            { SavedCommit: null } => new ReleaseSetupStep($"Script {ReleaseComputer.ScriptName}",
                $"Script {ReleaseComputer.ScriptName}: it exists with no saved version; save its working files as its version",
                false, (s, t) => host.SaveScriptAsync(s.ScriptId!.Value, t)),
            { SavedCommit: { } saved } => new ReleaseSetupStep($"Script {ReleaseComputer.ScriptName}",
                $"Script {ReleaseComputer.ScriptName}: already in place: kept (saved version {Short(saved)})", true, null),
        });

        steps.Add(new ReleaseSetupStep($"Use {ReleaseComputer.ScriptName} on {look.Team}",
            $"Enable {ReleaseComputer.ScriptName} on {look.Team}: {(script?.Enabled == true ? "already in place: kept" : "enable it")}\n" +
            $"   the watcher's program: {look.ScriptNode ?? "Node.js 22 or later (not found yet: install it)"}, running main.js of {ReleaseComputer.ScriptName} inside {look.Team}'s sandbox; " +
            $"folder: the script's own; time limit: {(script?.TimeoutMin is { } min ? $"{min} min" : "none set for the script (a run that waits for a program does not count its wait)")}",
            script?.Enabled == true, (s, t) => host.EnableScriptAsync(s.ScriptId!.Value, teamId, t)));

        var wanted = ReleaseComputer.Settings(platform);
        var settingsInPlace = script?.Enabled == true && wanted.All(kv => Same(script.Settings[kv.Key], kv.Value));
        steps.Add(new ReleaseSetupStep("Watcher settings",
            $"Its settings on {look.Team}: platform {platform}, task {ReleaseComputer.ReleaseTask(platform)}, repo {ReleaseComputer.GitHubRepo}, maxAttempts {ReleaseComputer.MaxAttempts}: " +
            (settingsInPlace ? "already in place: kept" : "set them (other settings are kept)"),
            settingsInPlace, (s, t) =>
            {
                var values = script?.Settings.DeepClone().AsObject() ?? [];
                foreach (var (k, v) in wanted) values[k] = v?.DeepClone();
                return host.SetScriptSettingsAsync(s.ScriptId!.Value, teamId, values, t);
            }));

        var triggerOn = script?.Enabled == true && script.TriggerOn;
        steps.Add(new ReleaseSetupStep("Watcher trigger",
            $"Trigger \"{ReleaseComputer.TriggerName}\": Every {ReleaseComputer.TriggerEverySeconds / 60} minutes, on; each fire runs the script's saved version: " +
            (triggerOn ? "already in place: kept" : "turn it on"),
            triggerOn, (s, t) => host.SetTriggerAsync(s.ScriptId!.Value, teamId, ReleaseComputer.TriggerEverySeconds, t)));

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Set up this computer as a release computer for {platform}, for team {look.Team}, repository {look.Repo} ({look.RepoPath}) {pinned}.\n");
        for (var i = 0; i < steps.Count; i++) text.Append(CultureInfo.InvariantCulture, $"{i + 1}. {steps[i].Shown}\n");
        text.Append(CultureInfo.InvariantCulture, $"{steps.Count + 1}. Then run {ReleaseComputer.CheckTask(platform)} once and post its checklist in Needs you (the run asks your Allow once / Always allow like any other).\n");
        var name = ReleaseComputer.ConnectionName(platform);
        var fields = string.Join(", ", ReleaseComputer.Secrets(platform).Select(s => s.Field));
        var variables = string.Join(", ", ReleaseComputer.Secrets(platform).Select(s => $"{s.Variable} from {s.Field}"));
        text.Append(look.Connection is null
            ? $"Connection \"{name}\" (fields {fields}): missing. It is not made here: add it in Settings > Integrations > Connections, then ask again. Until then the programs read the key files.\n"
            : bindings.Count == 0
                ? $"Connection \"{name}\": found, but not every field holds a value (needs {fields}; has {string.Join(", ", look.Connection.FieldsSet)}). It is not changed here: fill it in Settings > Integrations > Connections, then ask again.\n"
                : $"Connection \"{name}\": found; the programs get {variables}.\n");
        text.Append("Nothing here answers a prompt of the OS, runs sudo or makes a secret. A program saved here asks on its first run; the watcher needs " +
                    $"{ReleaseComputer.ReleaseTask(platform)} set to Always allow.");
        return new ReleaseSetupPlan(teamId, look.Team, platform, text.ToString(), steps, state);
    }

    /// <summary>Every step in order: kept when in place, done, or failed (the rest not done); then the check, when nothing failed.</summary>
    public async Task<ReleaseSetupResult> ApplyAsync(ReleaseSetupPlan plan, CancellationToken ct)
    {
        var outcomes = new List<ReleaseSetupOutcome>();
        var failed = false;
        foreach (var step in plan.Steps)
        {
            if (failed) { outcomes.Add(new ReleaseSetupOutcome(step.Title, ReleaseStepStates.NotDone)); continue; }
            if (step.InPlace) { outcomes.Add(new ReleaseSetupOutcome(step.Title, ReleaseStepStates.Kept, "already in place")); continue; }
            try
            {
                await step.Apply!(plan.State, ct);
                outcomes.Add(new ReleaseSetupOutcome(step.Title, ReleaseStepStates.Done));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed = true;
                outcomes.Add(new ReleaseSetupOutcome(step.Title, ReleaseStepStates.Failed, e.Message));
            }
        }
        if (failed) outcomes.Add(new ReleaseSetupOutcome(CheckTitle, ReleaseStepStates.NotDone));
        else
        {
            try
            {
                await runCheck(plan.TeamId.ToString(CultureInfo.InvariantCulture), plan.Platform, ct);
                outcomes.Add(new ReleaseSetupOutcome(CheckTitle, ReleaseStepStates.Done, "the checklist is in Needs you"));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                outcomes.Add(new ReleaseSetupOutcome(CheckTitle, ReleaseStepStates.Failed, e.Message));
            }
        }
        return new ReleaseSetupResult(outcomes, Describe(plan, outcomes));
    }

    /// <summary>The plan, then the approval, then every step: the approval's answer (what to tell the person).</summary>
    public async Task<string> RequestAsync(long teamId, string? repo, string platform, Approval approve, CancellationToken ct)
    {
        var plan = await PlanAsync(teamId, repo, platform, ct);
        return await approve(plan.Text, plan.Text, async t => (await ApplyAsync(plan, t)).Text, ct);
    }

    private static string Describe(ReleaseSetupPlan plan, IReadOnlyList<ReleaseSetupOutcome> outcomes)
    {
        var ok = outcomes.All(o => o.State is ReleaseStepStates.Kept or ReleaseStepStates.Done);
        var changed = outcomes.Any(o => o.State == ReleaseStepStates.Done && o.Step != CheckTitle);
        var sb = new StringBuilder(ok
            ? $"{plan.Team} is set up as a release computer for {plan.Platform}{(changed ? "" : "; nothing needed changing")}.\n"
            : $"The release computer setup of {plan.Team} for {plan.Platform} stopped: a step failed, and the steps after it were not done.\n");
        foreach (var o in outcomes) sb.Append(CultureInfo.InvariantCulture, $"- {o.Step}: {o.State}{(o.Note is { Length: > 0 } n ? $" ({n})" : "")}\n");
        return sb.ToString().TrimEnd();
    }

    /// <summary>What differs between an entry and the one wanted, in words; empty when they are the same.</summary>
    public static IReadOnlyList<string> Differences(HostTaskDef have, HostTaskDef want)
    {
        var d = new List<string>();
        if (!string.Equals(have.Program, want.Program, StringComparison.Ordinal)) d.Add("its program");
        if (!have.Args.SequenceEqual(want.Args, StringComparer.Ordinal)) d.Add("its arguments");
        if (have.Folder is not null || !string.Equals(have.Repo, want.Repo, StringComparison.OrdinalIgnoreCase) || have.Workdir != want.Workdir) d.Add("where it runs");
        if (have.TimeoutSeconds != want.TimeoutSeconds) d.Add("its time limit");
        static string Key(EnvBinding b) => $"{b.Name}\n{b.ConnectionId}\n{b.Field}";
        if (!have.EnvFromConnections.Select(Key).Order(StringComparer.Ordinal).SequenceEqual(want.EnvFromConnections.Select(Key).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            d.Add("its secrets");
        return d;
    }

    private static bool Same(JsonNode? a, JsonNode? b) => (a?.ToString() ?? "") == (b?.ToString() ?? "");

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;

    /// <summary>
    /// Stands in for the checklist's check (ReleaseSetupChecklist.RunCheckAsync) until it is wired: the app's one wiring
    /// line (CoreServices.BindActionsToConcierge) names it. It refuses with why, so the result says the check was not run.
    /// </summary>
    public static Task CheckNotWiredYet(string teamId, string platform, CancellationToken ct) =>
        throw new InvalidOperationException($"the release setup checklist is not in this build yet: run {ReleaseComputer.CheckTask(platform)} with Run now in Settings > Integrations > Programs agents may run");
}
