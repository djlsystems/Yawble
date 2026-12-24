using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Policy;

namespace Yawble.Core.Ops;

public static class DoctorStatus
{
    public const string Ok = "ok", Warn = "warn", Fail = "fail";

    public static string Worst(string a, string b) => Rank(a) >= Rank(b) ? a : b;

    private static int Rank(string s) => s switch { Fail => 2, Warn => 1, _ => 0 };
}

/// <summary>
/// A fix the person can run with one click (or the Concierge when asked). Kind "open" is the app's own screen (the
/// shell navigates, nothing runs in the core); "run" is ops.doctorFix. Confirm: the person must say yes first.
/// </summary>
public sealed record DoctorFix(string Id, string Label, string Kind, bool Confirm);

/// <summary>
/// One line of the health list. Detail never contains a secret value. <paramref name="Processes"/>: the leftover-run-processes
/// check's processes, one per line of its detail (null for every other check).
/// </summary>
public sealed record DoctorCheck(string Id, string Title, string Status, string Detail, IReadOnlyList<DoctorFix>? Fixes = null,
    IReadOnlyList<Launch.LeftoverRunProcess>? Processes = null)
{
    /// <summary>The first fix (the "fix?" the check offers); <see cref="Fixes"/> has all of them.</summary>
    public DoctorFix? Fix => Fixes is { Count: > 0 } f ? f[0] : null;

    /// <summary>The usage-limits check's waits, one per active hold in the detail's order; null on every other check.</summary>
    public IReadOnlyList<DoctorLimitWait>? LimitWaits { get; init; }
}

/// <summary>
/// One wait of the usage-limits check: who waits (as the detail names it), for what, and the instant it ends (null: it waits
/// on a person or the service). The detail names no clock time; a screen shows <paramref name="Until"/> in the viewer's zone.
/// </summary>
public sealed record DoctorLimitWait(string Who, string What, DateTimeOffset? Until, bool ResetKnown);

/// <summary>
/// <paramref name="Targets"/>: what the fix acts on (the credential keys, the team), canonical order, never a value; a confirmed
/// run is bound to it. <paramref name="Changed"/>: a confirmed run whose expected targets differ from now; nothing was done.
/// </summary>
/// <summary>A run of the whole list and when it finished.</summary>
public sealed record DoctorResult(IReadOnlyList<DoctorCheck> Checks, DateTimeOffset CheckedAt);

public sealed record DoctorFixResult(bool Done, bool NeedsConfirm, string Message, IReadOnlyList<string>? Targets = null, bool Changed = false);

/// <summary>The processes member runs left behind, as the run marker knows them (Launch/RunProcesses.cs), and ending them.</summary>
public interface ILeftoverRunProcesses
{
    /// <summary>Marked processes whose run is no longer going that still run as the same process (pid and creation time).</summary>
    IReadOnlyList<Launch.LeftoverRunProcess> Leftovers();

    /// <summary>Ends these, each only while it is still such a leftover; returns how many were ended.</summary>
    int EndLeftovers(IReadOnlyCollection<Launch.LeftoverRunProcess> which);
}

public sealed class DoctorOptions
{
    public TimeSpan BackupWarnAge { get; init; } = TimeSpan.FromHours(48);
    public long DiskWarnBytes { get; init; } = 5L * 1024 * 1024 * 1024;
    public long DiskFailBytes { get; init; } = 1L * 1024 * 1024 * 1024;
    public long LogWarnBytes { get; init; } = 1L * 1024 * 1024 * 1024;
    public TimeSpan QuietAfter { get; init; } = TimeSpan.FromDays(30);
    /// <summary>A team branch more than this many commits, or this long, behind its base is a warn.</summary>
    public int BehindWarnCommits { get; init; } = 20;
    public TimeSpan BehindWarnAge { get; init; } = TimeSpan.FromDays(3);
}

/// <summary>ops.doctor and the fixes it offers.</summary>
public sealed class DoctorService(
    IDoctorSystem system, IBackupLister? backups, ICliDetector? agents, IConnectionSource? connections,
    ICredentialIndex? credentials, IDoctorTeams? teams, TimeProvider? clock = null, DoctorOptions? options = null,
    IIssuedKeyLedger? ledger = null, Teams.GitService? git = null, ILeftoverRunProcesses? runLeftovers = null,
    KernelMemoryWatchdog? kernelMemory = null, YawbleAgentModel? yawbleAgent = null,
    Func<CancellationToken, Task<IReadOnlyList<Bus.UsageHold>>>? usageHolds = null)
{
    public const string KernelMemoryCheck = "kernelMemory";
    public const string UsageLimitsCheck = "usageLimits";
    public const string ConnectionPrefix = "connection/";
    public const string RemoveOrphansFix = "remove-orphan-credentials";
    public const string LeftoverRunProcessesCheck = "leftover-run-processes";
    public const string EndLeftoverRunProcessesFix = "end-leftover-run-processes";
    public const string ArchiveFixPrefix = "archive-team:";
    public const string SyncFixPrefix = "sync-team:";
    public const string OpenConnectionFixPrefix = "open-connection:";
    public const string InstallGitFix = "install-git";
    /// <summary>"open" fix: the Deliverables page, filtered to the team whose id follows (0: every team).</summary>
    public const string OpenDeliverablesFixPrefix = "open-deliverables:";
    /// <summary>"open" fix: the Logs page with its Retention panel open.</summary>
    public const string OpenLogsRetentionFix = "open-logs-retention";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly DoctorOptions _o = options ?? new DoctorOptions();

    public async Task<IReadOnlyList<DoctorCheck>> RunAsync(CancellationToken ct) => (await RunWithTimeAsync(ct).ConfigureAwait(false)).Checks;

    /// <summary>Runs the list and answers it with the time it finished; it becomes <see cref="Last"/>.</summary>
    public async Task<DoctorResult> RunWithTimeAsync(CancellationToken ct)
    {
        var list = new List<DoctorCheck>
        {
            Guard("database", "Database", Database),
            Guard("disk", "Disk space", Disk),
            Guard("sandbox", "Sandbox", Sandbox),
            await GuardAsync("git", "Git", Git, ct),
            await GuardAsync("agents", "Agent CLIs", CheckAgentsAsync, ct),
            Guard("cloudLink", "Cloud Link", Link),
            Guard("connections", "Connections", Connections),
            await GuardAsync("teams", "Teams", Teams, ct),
            Guard("logs", "Logs", Logs),
        };
        if (runLeftovers is not null) list.Add(Guard(LeftoverRunProcessesCheck, "Leftover run processes", LeftoverRunProcesses));
        if (kernelMemory is { } watchdog) list.Add(Guard(KernelMemoryCheck, "Kernel memory", () => KernelMemory(watchdog.Current)));
        if (usageHolds is { } holds)
            list.Add(await GuardAsync(UsageLimitsCheck, "Usage limits", async c => UsageLimits(await holds(c).ConfigureAwait(false), _clock.GetUtcNow()), ct));
        var fails = list.Count(c => c.Status == DoctorStatus.Fail);
        var result = new DoctorResult(list, _clock.GetUtcNow());
        Volatile.Write(ref _last, result);
        if (Interlocked.Exchange(ref _lastFails, fails) != fails) FailCountChanged?.Invoke();
        Volatile.Write(ref _running, null);
        return result;
    }

    private int _lastFails;
    private DoctorResult? _last;

    /// <summary>
    /// The list from the latest run that finished and when it finished, or null before the first one. Kept in memory only:
    /// a restart forgets it (the app's own run at start-up makes a new one).
    /// </summary>
    public DoctorResult? Last => Volatile.Read(ref _last);

    /// <summary>Called when a run of the list ends with another number of failing checks than the run before it. It answers at once.</summary>
    public Action? FailCountChanged { get; set; }

    /// <summary>How many checks failed the last time the list was run (0 before the first run): the app's "Needs You" count.</summary>
    public int LastFailCount => Volatile.Read(ref _lastFails);

    private string? _running;

    /// <summary>The id of the check running now ("database", "git"...), or null between runs: what a failed run names.</summary>
    public string? RunningCheck => Volatile.Read(ref _running);

    private DoctorCheck Guard(string id, string title, Func<DoctorCheck> check)
    {
        Volatile.Write(ref _running, id);
        try { return check(); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new DoctorCheck(id, title, DoctorStatus.Fail, $"the check itself failed: {e.GetType().Name}");
        }
    }

    private async Task<DoctorCheck> GuardAsync(string id, string title, Func<CancellationToken, Task<DoctorCheck>> check, CancellationToken ct)
    {
        Volatile.Write(ref _running, id);
        try { return await check(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new DoctorCheck(id, title, DoctorStatus.Fail, $"the check itself failed: {e.GetType().Name}");
        }
    }

    // ------------------------------------------------------------------ usage limits

    /// <summary>
    /// The rate and usage holds as one check: ok with none; warn while any holds work, each named with whom it holds and
    /// how long is left (or that a person must act, for an untimed one). Never fail: a limit is the provider's, not a fault here.
    /// The detail names no clock time: each wait's instant is in <see cref="DoctorCheck.LimitWaits"/>.
    /// </summary>
    public static DoctorCheck UsageLimits(IReadOnlyList<Bus.UsageHold> holds, DateTimeOffset now)
    {
        const string id = UsageLimitsCheck, title = "Usage limits";
        var active = holds.Where(h => h.Active).ToList();
        if (active.Count == 0) return new DoctorCheck(id, title, DoctorStatus.Ok, "no work is waiting for a rate or usage limit") { LimitWaits = [] };
        var waits = active.Select(h => new DoctorLimitWait(
            h.Scope == Bus.UsageLimitPolicy.AgentScope ? $"every member on {h.Agent} ({h.Credential})" : h.Member,
            h.Kind switch
            {
                Launch.UsageLimitKinds.Monthly => "Yawble Cloud's monthly usage limit",
                Launch.UsageLimitKinds.Usage => "a usage limit",
                _ => "a rate limit",
            },
            h.Until, h.ResetKnown)).ToList();
        var parts = waits.Select(w =>
        {
            var until = w.Until is { } u
                ? (u > now ? $"for about {Age(u - now)} more" : "until its reset, which is due now")
                  + (w.ResetKnown ? "" : " (the reset was not stated; the app's wait)")
                : "until a person resumes it or the service accepts calls again";
            return $"{w.Who} waits for {w.What} {until}";
        });
        return new DoctorCheck(id, title, DoctorStatus.Warn, string.Join("; ", parts)) { LimitWaits = waits };
    }

    // ------------------------------------------------------------------ kernel memory

    /// <summary>
    /// The kernel memory watchdog's state as one check. Warn and hold are WARN (a hold has its own Needs You item with Run
    /// anyway, so it is not counted again as a failing check); ok and not applicable are ok.
    /// </summary>
    public static DoctorCheck KernelMemory(KernelMemoryStatus s)
    {
        const string id = KernelMemoryCheck, title = "Kernel memory";
        var up = $"up {KernelMemoryWatchdog.Uptime(s.UptimeSeconds)}";
        return s.State switch
        {
            KernelMemoryState.NotApplicable => new DoctorCheck(id, title, DoctorStatus.Ok, "not applicable on this computer"),
            KernelMemoryState.Ok => new DoctorCheck(id, title, DoctorStatus.Ok, $"{KernelMemoryWatchdog.Describe(s)}; {up}"),
            KernelMemoryState.Warn => new DoctorCheck(id, title, DoctorStatus.Warn,
                $"{KernelMemoryWatchdog.Describe(s)}; {up}; a reboot clears it"),
            _ => new DoctorCheck(id, title, DoctorStatus.Warn, s.OverrideActive
                ? $"hold, Run anyway is on until it falls below {s.HoldPercent}%: {KernelMemoryWatchdog.Describe(s)}; {up}; a reboot clears it"
                : $"hold, new runs wait: {KernelMemoryWatchdog.Describe(s)}; {up}; a reboot clears it, or Run anyway in Needs You"),
        };
    }

    // ------------------------------------------------------------------ database

    private DoctorCheck Database()
    {
        var status = DoctorStatus.Ok;
        var parts = new List<string>();
        var quick = system.QuickCheck();
        if (quick == "ok") parts.Add("integrity ok");
        else { status = DoctorStatus.Fail; parts.Add($"integrity check found: {quick}"); }

        var applied = system.AppliedMigrations();
        var pending = system.ShippedMigrations().Where(m => !applied.Contains(m)).ToList();
        if (pending.Count == 0) parts.Add($"{applied.Count} migrations applied");
        else { status = DoctorStatus.Warn; parts.Add($"{pending.Count} migration(s) not applied: {string.Join(", ", pending)}"); }

        if (backups is not null)
        {
            var newest = backups.List().OrderByDescending(b => b.Time).FirstOrDefault();
            if (newest is null) { status = DoctorStatus.Worst(status, DoctorStatus.Warn); parts.Add("no backup yet"); }
            else
            {
                var age = _clock.GetUtcNow() - newest.Time;
                if (age > _o.BackupWarnAge) status = DoctorStatus.Worst(status, DoctorStatus.Warn);
                parts.Add($"last backup {Age(age)} ago" + (age > _o.BackupWarnAge ? " (over 48 h)" : ""));
            }
        }
        return new DoctorCheck("database", "Database", status, string.Join("; ", parts));
    }

    // ------------------------------------------------------------------ disk

    private DoctorCheck Disk()
    {
        var free = system.FreeBytesOnDataDrive();
        var status = free < _o.DiskFailBytes ? DoctorStatus.Fail : free < _o.DiskWarnBytes ? DoctorStatus.Warn : DoctorStatus.Ok;
        var sizes = system.TeamFolderSizes();
        var detail = $"{Size(free)} free on the data drive";
        if (sizes.Count > 0)
            detail += "; teams/: " + string.Join(", ", sizes.OrderByDescending(s => s.Value).Select(s => $"{s.Key} {Size(s.Value)}"));
        return new DoctorCheck("disk", "Disk space", status, detail);
    }

    // ------------------------------------------------------------------ sandbox

    private DoctorCheck Sandbox()
    {
        // Windows: the build against windows-builds.json, first; too old fails the check whatever else is in order (the
        // sandbox refuses to start every run on it). The app's first Doctor run, at start-up, shows it in "Needs You".
        var windows = system.WindowsBuild() is { } build ? Sandboxing.WindowsBuildCheck.Check(build) : null;
        var windowsPart = windows switch
        {
            null => null,
            { Supported: false } v => v.Message!,
            { Needed: { } line } v => $"Windows build {v.Current} (the sandbox needs {line.Needs} or later)",
            { } v => $"Windows build {v.Current} (a release newer than the sandbox's list)",
        };
        var s = system.Sandbox();
        if (s.LauncherProblem is not null)
            return new DoctorCheck("sandbox", "Sandbox", DoctorStatus.Fail,
                (windows is { Supported: false } ? windowsPart + "; " : "") + $"the sandbox launcher is not available: {s.LauncherProblem}");
        var status = windows is { Supported: false } ? DoctorStatus.Fail : DoctorStatus.Ok;
        var parts = new List<string>();
        if (windowsPart is not null) parts.Add(windowsPart);
        parts.Add("sandbox launcher available");
        switch (s.GuardrailState)
        {
            case "done": parts.Add("last guardrail check passed" + (s.GuardrailDetail is null ? "" : $" ({s.GuardrailDetail})")); break;
            case "failed": status = DoctorStatus.Worst(status, DoctorStatus.Warn); parts.Add($"last guardrail check failed: {s.GuardrailDetail}"); break;
            default: parts.Add("guardrail check not run yet"); break;
        }
        if (s.GatewayProblem is null) parts.Add("gateway answered a test request");
        else { status = DoctorStatus.Fail; parts.Add($"the gateway did not answer: {s.GatewayProblem}"); }
        return new DoctorCheck("sandbox", "Sandbox", status, string.Join("; ", parts));
    }

    // ------------------------------------------------------------------ git

    private async Task<DoctorCheck> Git(CancellationToken ct)
    {
        if (git is null) return new DoctorCheck("git", "Git", DoctorStatus.Warn, "the git check is not wired in this core");
        var s = await git.CheckAsync(ct).ConfigureAwait(false);
        IReadOnlyList<DoctorFix>? fix = s.CanInstall && !s.Ok
            ? [new DoctorFix(InstallGitFix, s.State == "missing" ? "Install Git" : "Update Git", "run", Confirm: true)]
            : null;
        return s.State switch
        {
            "ok" => new DoctorCheck("git", "Git", DoctorStatus.Ok, $"git {s.Version} ({s.Path})"),
            "old" => new DoctorCheck("git", "Git", DoctorStatus.Fail,
                $"git {s.Version} is older than {s.Minimum}: teams cannot merge or sync their branches with it ({s.Path})", fix),
            "broken" => new DoctorCheck("git", "Git", DoctorStatus.Fail, $"git at {s.Path} does not work: {s.Detail}", fix),
            _ => new DoctorCheck("git", "Git", DoctorStatus.Fail,
                $"git is not installed (or not on PATH): teams cannot run without it. Get git {s.Minimum} or later from {Yawble.Core.Teams.GitProgram.DownloadUrl}", fix),
        };
    }

    // ------------------------------------------------------------------ agents

    /// <summary>Checks agent availability using live CLI detection and this computer's Cloud Link access.</summary>
    public async Task<DoctorCheck> CheckAgentsAsync(CancellationToken ct)
    {
        if (agents is null) return new DoctorCheck("agents", "Agent CLIs", DoctorStatus.Warn, "agent detection is not wired in this core");
        var found = (await agents.DetectAllAsync(ct).ConfigureAwait(false)).Where(c => AgentClis.IsOffered(c.CliId)).ToList();
        var cloudDetails = new List<string>();
        if (yawbleAgent is not null)
        {
            found = found.Select(cli =>
            {
                if (!cli.Found || !string.Equals(cli.CliId, AgentClis.YawbleAgent, StringComparison.OrdinalIgnoreCase)) return cli;
                var (state, message, _, _) = yawbleAgent.CloudStatus();
                var gatewayReady = state != "ready" || system.Sandbox() is { LauncherProblem: null, GatewayProblem: null };
                var problem = state switch
                {
                    "ready" => gatewayReady ? null : "the gateway is unavailable; restart the app and run Doctor again",
                    "orgOff" => "yawble-agent is turned off by your organization; ask an organization administrator to enable it in Yawble Cloud",
                    "refused" => $"Yawble Cloud gateway refused yawble-agent: {message}; review your organization's plan, credit and limits in Yawble Cloud, then retry",
                    "waiting" or "ended" => $"{message} Sign in to Yawble Cloud and reconnect this computer in Settings > Cloud Link",
                    _ => message ?? YawbleAgentModel.NotLinked,
                };
                if (problem is not null) cloudDetails.Add(problem);
                return cli with { SignIn = new CliSignIn(problem is null ? SignInStatus.SignedIn : SignInStatus.NotSignedIn,
                    problem ?? "Ready via Cloud Link", [], new Dictionary<string, string>()) };
            }).ToList();
        }
        // An agent that cannot run on this system, its CLI installed or not: named apart, never ready and never a warning.
        var notHere = found.Where(c => c.NotOnThisSystem).Select(c => c.CliId).ToList();
        found = found.Where(c => !c.NotOnThisSystem).ToList();
        // The same for one whose sign-in cannot be used on this system yet: signing in would not help.
        var unusable = found.Where(c => c is { Found: true, SignIn.Status: SignInStatus.Pending }).Select(c => c.CliId).ToList();
        found = found.Where(c => !unusable.Contains(c.CliId)).ToList();
        var ready = found.Where(c => c.Found && c.SignIn?.Status == SignInStatus.SignedIn).Select(c => c.CliId).ToList();
        var needsPermission = found.Where(c => c is { Found: true, SignIn.NeedsPermission: true }).Select(c => c.CliId).ToList();
        // Whether the person is signed in is not known: the reader's own sentence says why, and what to do.
        var storeProblem = found.Where(c => c is { Found: true, SignIn.StoreProblem: true }).ToList();
        var notSignedIn = found.Where(c => c.Found && c.SignIn?.Status != SignInStatus.SignedIn).Except(storeProblem).Select(c => c.CliId).Except(needsPermission).ToList();
        var missing = found.Where(c => !c.Found).Select(c => c.CliId).ToList();
        var parts = new List<string>();
        if (ready.Count > 0) parts.Add($"ready: {string.Join(", ", ready)}");
        if (notSignedIn.Count > 0) parts.Add($"installed, not signed in: {string.Join(", ", notSignedIn)}");
        if (needsPermission.Count > 0) parts.Add($"needs your permission in Settings, then Agents: {string.Join(", ", needsPermission)}");
        parts.AddRange(storeProblem.Select(c => $"{c.CliId}: {c.SignIn!.Detail.TrimEnd('.')}"));
        if (missing.Count > 0) parts.Add($"not installed: {string.Join(", ", missing)}");
        if (notHere.Count > 0) parts.Add($"not on Windows yet: {string.Join(", ", notHere)}"); // Windows is the only system an agent is refused on
        if (unusable.Count > 0) parts.Add($"cannot be used on this system yet: {string.Join(", ", unusable)}");
        parts.AddRange(cloudDetails);
        var status = ready.Count == 0 ? DoctorStatus.Fail : notSignedIn.Count + needsPermission.Count + storeProblem.Count > 0 ? DoctorStatus.Warn : DoctorStatus.Ok;
        return new DoctorCheck("agents", "Agent CLIs", status, parts.Count == 0 ? "no agent CLIs known" : string.Join("; ", parts));
    }

    // ------------------------------------------------------------------ Cloud Link

    private DoctorCheck Link()
    {
        var l = system.Link();
        return l.State switch
        {
            "off" => new DoctorCheck("cloudLink", "Cloud Link", DoctorStatus.Ok, "off"),
            "offline" when l.Error is not null => new DoctorCheck("cloudLink", "Cloud Link", DoctorStatus.Fail, $"failing: {l.Error}"),
            "offline" => new DoctorCheck("cloudLink", "Cloud Link", DoctorStatus.Warn, "offline"),
            _ => new DoctorCheck("cloudLink", "Cloud Link", DoctorStatus.Ok, l.State),
        };
    }

    // ------------------------------------------------------------------ Connections

    /// <summary>
    /// The credential keys this data folder issued (the ledger), that still exist in the store, and that no Connection row owns.
    /// Key names only, never values. The OS stores are shared by every data folder on the computer, so a key the ledger never
    /// recorded is never listed here, whatever the store holds. Without a ledger nothing is ever an orphan.
    /// </summary>
    public IReadOnlyList<string> OrphanCredentialKeys()
    {
        if (connections is null || credentials is null || ledger is null) return [];
        // Order matters: look at the ledger and the store first and the Connections after. ConnectionService.Index waits for a
        // save in progress, so a Connection being created now is either not in the ledger snapshot or already in the index.
        var issued = ledger.Keys().Where(k => k.StartsWith(ConnectionPrefix, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        if (issued.Count == 0) return [];
        IEnumerable<string> present;
        try { present = credentials.KeysWithPrefix(ConnectionPrefix).Where(issued.Contains).ToList(); }
        catch (NotSupportedException) { present = issued.Where(credentials.Has).ToList(); } // a store that cannot list: ask for each issued key
        var owners = connections.List().Select(c => ConnectionPrefix + c.StoreKey + "/").ToList();
        return present.Where(k => !owners.Any(o => k.StartsWith(o, StringComparison.Ordinal))).Order(StringComparer.Ordinal).ToList();
    }

    private DoctorCheck Connections()
    {
        if (connections is null) return new DoctorCheck("connections", "Connections", DoctorStatus.Ok, "no Connections");
        var list = connections.List();
        var reconnect = list.Where(c => c.NeedsReconnect).ToList();
        var orphans = OrphanCredentialKeys();
        var fixes = new List<DoctorFix>();
        var parts = new List<string>();
        foreach (var c in reconnect)
        {
            parts.Add($"{c.Name} needs signing in again");
            fixes.Add(new DoctorFix(OpenConnectionFixPrefix + c.Id, $"Open {c.Name} in Settings", "open", false));
        }
        if (orphans.Count > 0)
        {
            parts.Add($"{orphans.Count} saved credential(s) belong to no Connection");
            fixes.Add(new DoctorFix(RemoveOrphansFix, $"Remove {orphans.Count} unused credential(s)", "run", true));
        }
        if (parts.Count == 0) parts.Add($"{list.Count} Connection(s), all signed in");
        return new DoctorCheck("connections", "Connections", fixes.Count > 0 ? DoctorStatus.Warn : DoctorStatus.Ok, string.Join("; ", parts), fixes);
    }

    // ------------------------------------------------------------------ teams

    private async Task<DoctorCheck> Teams(CancellationToken ct)
    {
        if (teams is null) return new DoctorCheck("teams", "Teams", DoctorStatus.Ok, "no teams");
        var all = await teams.ListAsync(ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        var status = DoctorStatus.Ok;
        var parts = new List<string>();
        var fixes = new List<DoctorFix>();
        foreach (var t in all.Where(t => !t.Archived))
        {
            foreach (var m in t.Stuck)
            {
                status = DoctorStatus.Fail;
                parts.Add($"{t.Name}/{m.Name} has been in one run for {Age(m.Running)}, longer than the watchdog allows");
            }
            foreach (var use in t.AgentsThatDoNotRun)
            {
                status = DoctorStatus.Worst(status, DoctorStatus.Warn);
                parts.Add($"{t.Name}: {use}");
            }
            if (t.UnattendedDeliverables > 0)
            {
                status = DoctorStatus.Worst(status, DoctorStatus.Warn);
                var n = t.UnattendedDeliverables;
                parts.Add($"{t.Name}: {n} open {(n == 1 ? "deliverable" : "deliverables")} nobody is working");
                fixes.Add(new DoctorFix(OpenDeliverablesFixPrefix + (t.Uid.Length > 0 ? t.Uid : t.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    $"Open {t.Name}'s deliverables", "open", false));
            }
            if (t.BehindBase > 0 && (t.BehindBase > _o.BehindWarnCommits || t.BehindAge > _o.BehindWarnAge))
            {
                status = DoctorStatus.Worst(status, DoctorStatus.Warn);
                var branch = t.TeamBranch.Length > 0 ? t.TeamBranch : "the team branch";
                var of = t.BaseBranch.Length > 0 ? t.BaseBranch : "its base";
                parts.Add($"{t.Name}: {branch} is {t.BehindBase} commit(s) behind {of}" + (t.BehindAge is { } a ? $", the oldest {Age(a)} old" : ""));
                fixes.Add(new DoctorFix(SyncFixPrefix + t.Name, $"Sync {t.Name} now", "run", false));
            }
            if (t.Paused)
            {
                status = DoctorStatus.Worst(status, DoctorStatus.Warn);
                parts.Add($"{t.Name} is paused");
            }
            if (now - t.LastActivityAt >= _o.QuietAfter)
            {
                status = DoctorStatus.Worst(status, DoctorStatus.Warn);
                parts.Add($"{t.Name} is quiet: no messages for {(int)(now - t.LastActivityAt).TotalDays} days");
                fixes.Add(new DoctorFix(ArchiveFixPrefix + t.Name, $"Archive {t.Name}", "run", true));
            }
        }
        // Two teams (archived and paused too) with the same branch part would share member and team branch names.
        foreach (var g in all.GroupBy(t => Yawble.Core.Teams.TeamRepos.BranchPartOf(t.Name), StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            status = DoctorStatus.Worst(status, DoctorStatus.Warn);
            var names = g.Select(t => t.Archived ? $"{t.Name} (archived)" : t.Name).ToList();
            parts.Add($"{string.Join(" and ", names)} share the branch part '{g.Key}', so their branches (members/{g.Key}/..., team/{g.Key}) collide: rename one of them");
        }
        if (parts.Count == 0) parts.Add($"{all.Count(t => !t.Archived)} team(s), all in order");
        return new DoctorCheck("teams", "Teams", status, string.Join("; ", parts), fixes);
    }

    // ------------------------------------------------------------------ logs

    private DoctorCheck Logs()
    {
        var bytes = system.LogBytes();
        if (bytes <= _o.LogWarnBytes) return new DoctorCheck("logs", "Logs", DoctorStatus.Ok, $"{Size(bytes)} of logs");
        return new DoctorCheck("logs", "Logs", DoctorStatus.Warn,
            $"{Size(bytes)} of logs, more than {Size(_o.LogWarnBytes)}: keep them for fewer days in Logs > Retention",
            [new DoctorFix(OpenLogsRetentionFix, "Open log retention", "open", false)]);
    }

    // ------------------------------------------------------------------ leftover run processes

    /// <summary>
    /// Processes a member run started that outlived it (its run is over, the process still runs as the same pid and
    /// creation time): "none", or one line per process, with the fix that ends them after the person confirms.
    /// </summary>
    private DoctorCheck LeftoverRunProcesses()
    {
        var list = runLeftovers!.Leftovers();
        if (list.Count == 0) return new DoctorCheck(LeftoverRunProcessesCheck, "Leftover run processes", DoctorStatus.Ok, "none", null, []);
        var lines = list.Select(LeftoverLine);
        return new DoctorCheck(LeftoverRunProcessesCheck, "Leftover run processes", DoctorStatus.Warn, string.Join("\n", lines),
            [new DoctorFix(EndLeftoverRunProcessesFix, $"End {list.Count} leftover process(es)", "run", Confirm: true)], list);
    }

    /// <summary>One process as the check's detail says it: name, pid, memory, how long it runs, whose run it was.</summary>
    public static string LeftoverLine(Launch.LeftoverRunProcess p) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{p.Name} (pid {p.Pid}, {p.MemoryMb:0.#} MB, running {p.RunningForSec} s) left by {p.Team}/{p.Member}");

    // ------------------------------------------------------------------ fixes

    /// <summary>
    /// Runs a fix by its id. Fixes that remove or archive do nothing until <paramref name="confirmed"/>; without it the
    /// result says what would happen. What is removed is recomputed now, never taken from the caller; <paramref name="expected"/>
    /// (the targets the person said yes to) can only stop a run whose targets moved, never widen one.
    /// </summary>
    public async Task<DoctorFixResult> RunFixAsync(string fix, bool confirmed, CancellationToken ct, IReadOnlyList<string>? expected = null)
    {
        if (fix == InstallGitFix && git is not null)
        {
            var s = await git.CheckAsync(ct).ConfigureAwait(false);
            if (s.Ok) return new DoctorFixResult(true, false, $"git {s.Version} is installed; nothing to do", []);
            var what = s.State == "missing" ? "Install" : "Update";
            if (!confirmed)
                return new DoctorFixResult(false, true, $"{what} Git for Windows with winget? It downloads it from the winget catalog and installs it for everyone on this computer, so Windows asks for permission.", [s.State]);
            if (Provenance.Actor.Current is { Via: not Provenance.Actor.App } who && !Yawble.Core.Link.RemoteAccess.Permits(who))
                return new DoctorFixResult(false, false,
                    who.Via == Provenance.Actor.Cloud ? Yawble.Core.Link.RemoteAccess.ReadOnlyRefusal : Yawble.Core.Teams.GitRpc.InstallRefusal, []);
            var r = await git.InstallAsync(ct).ConfigureAwait(false);
            return new DoctorFixResult(r.Done, false, r.Message, []);
        }
        if (fix == RemoveOrphansFix)
        {
            var orphans = OrphanCredentialKeys();
            if (orphans.Count == 0) return new DoctorFixResult(true, false, "no unused credentials", []);
            var ask = $"Remove {orphans.Count} saved credential(s) that no Connection uses ({string.Join(", ", orphans)})? Their values are not shown and cannot be brought back.";
            if (!confirmed) return new DoctorFixResult(false, true, ask, orphans);
            // The yes was given to a list. If the list now differs, that yes does not cover it: remove nothing and show the new one.
            if (expected is not null && !SameTargets(expected, orphans))
                return new DoctorFixResult(false, true, "The list changed since it was confirmed. " + ask, orphans, Changed: true);
            var removed = 0;
            foreach (var k in orphans)
            {
                if (credentials!.Delete(k)) removed++;
                ledger!.Forget(k);
            }
            return new DoctorFixResult(true, false, $"removed {removed} unused credential(s)");
        }
        if (fix == EndLeftoverRunProcessesFix && runLeftovers is not null)
        {
            var list = runLeftovers.Leftovers();
            if (list.Count == 0) return new DoctorFixResult(true, false, "no leftover run processes", []);
            var targets = list.Select(p => p.Target).Order(StringComparer.Ordinal).ToList();
            var ask = $"End {list.Count} process(es) that member runs left behind ({string.Join("; ", list.Select(LeftoverLine))})? " +
                      "Their runs are over; anything they still do is lost.";
            if (!confirmed) return new DoctorFixResult(false, true, ask, targets);
            // The yes was given to a list. If the list now differs, that yes does not cover it: end nothing and show the new one.
            if (expected is not null && !SameTargets(expected, targets))
                return new DoctorFixResult(false, true, "The list changed since it was confirmed. " + ask, targets, Changed: true);
            var ended = runLeftovers.EndLeftovers(list);
            return new DoctorFixResult(true, false, $"ended {ended} leftover run process(es)" +
                (ended < list.Count ? $"; {list.Count - ended} could not be ended (the log says why)" : ""));
        }
        if (fix.StartsWith(SyncFixPrefix, StringComparison.Ordinal) && teams is not null)
        {
            var name = fix[SyncFixPrefix.Length..];
            var team = Yawble.Core.Bus.TeamNames.Find((await teams.ListAsync(ct).ConfigureAwait(false)).Where(t => !t.Archived).ToList(), t => t.Name, name)
                ?? throw new Ipc.RpcException("bad_params", $"no active team '{name}'");
            var (done, message) = await teams.SyncAsync(team.Name, ct).ConfigureAwait(false);
            return new DoctorFixResult(done, false, message, [team.Name]);
        }
        if (fix.StartsWith(ArchiveFixPrefix, StringComparison.Ordinal) && teams is not null)
        {
            var name = fix[ArchiveFixPrefix.Length..];
            var team = Yawble.Core.Bus.TeamNames.Find((await teams.ListAsync(ct).ConfigureAwait(false)).Where(t => !t.Archived).ToList(), t => t.Name, name)
                ?? throw new Ipc.RpcException("bad_params", $"no active team '{name}'");
            if (_clock.GetUtcNow() - team.LastActivityAt < _o.QuietAfter)
                return new DoctorFixResult(true, false, $"{team.Name} is no longer quiet; nothing archived", []);
            var ask = $"Archive {team.Name}? It stops taking work and leaves the lists; unarchive brings it back.";
            if (!confirmed) return new DoctorFixResult(false, true, ask, [team.Name]);
            if (expected is not null && !SameTargets(expected, [team.Name]))
                return new DoctorFixResult(false, true, "The team changed since it was confirmed. " + ask, [team.Name], Changed: true);
            await teams.ArchiveAsync(team.Name, ct).ConfigureAwait(false);
            return new DoctorFixResult(true, false, $"archived {team.Name}");
        }
        throw new Ipc.RpcException("bad_params", $"'{fix}' is not a fix the core runs");
    }

    private static bool SameTargets(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.Order(StringComparer.Ordinal).SequenceEqual(b.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private static string Age(TimeSpan t) =>
        t.TotalDays >= 2 ? $"{(int)t.TotalDays} days" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h" : $"{Math.Max(0, (int)t.TotalMinutes)} min";

    private static string Size(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.#} GB" : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.#} MB" : $"{bytes / 1024.0:0.#} KB";
}

