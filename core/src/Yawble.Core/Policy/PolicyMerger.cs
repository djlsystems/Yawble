namespace Yawble.Core.Policy;

/// <summary>The policy one run gets: merge(global, override) with the loosen block applied last.</summary>
public sealed record EffectivePolicy(
    IReadOnlyList<string> Readonly,
    IReadOnlyList<string> Readwrite,
    IReadOnlyList<string> Denied,
    IReadOnlyList<string> AllowHosts,
    ComputePolicy Compute,
    string Clipboard,
    int MaxConcurrentAgents,
    IReadOnlyList<string> Loosened,
    IReadOnlyList<string> Notes)
{
    /// <summary>True when the loosen block changed anything: the card shows the "loosened" chip.</summary>
    public bool IsLoosened => Loosened.Count > 0;
}

/// <summary>
/// The outcome of a merge. <see cref="Violations"/> break a floor rule and refuse the policy everywhere.
/// <see cref="Widening"/> lists the parts of an override that tried to loosen: they are dropped (clamped) at
/// launch, and refused when the override is saved (a global change can turn a saved override into a widening
/// one; the launch then still only tightens).
/// </summary>
public sealed record MergeResult(EffectivePolicy Policy, IReadOnlyList<string> Violations, IReadOnlyList<string> Widening);

/// <summary>One folder of a team's folder list as the merger applies it: read-only, or read and write.</summary>
public sealed record TeamFolderGrant(string Path, bool Write);

/// <summary>
/// The merge/tighten rule, the loosen block, the team's network allow list and the team's folder list. A pure function
/// of its inputs.
/// </summary>
public static class PolicyMerger
{
    private static readonly string[] ClipboardOrder = ["none", "read", "write", "all"];

    public static MergeResult Merge(
        GlobalPolicy global, PolicyPatch? overridePatch, PolicyPatch? loosen, RunLayout layout,
        Func<string, string>? canonicalize = null, long? machineMemoryMb = null, IReadOnlyList<string>? teamHosts = null,
        IReadOnlyList<TeamFolderGrant>? teamFolders = null, Func<string, PathEntry>? deniedLstat = null, bool atLaunch = false)
    {
        overridePatch ??= PolicyPatch.Empty;
        loosen ??= PolicyPatch.Empty;
        var paths = new PolicyPaths(layout.Os, layout.Home, canonicalize);
        var violations = new List<string>();
        var widening = new List<string>();
        var loosened = new List<string>();
        var notes = new List<string>();

        // A host the floor refuses in a stored list (global always; override and loosen at launch) is dropped with a note,
        // never a violation: each list is checked when it is written, and a later floor change (a vendor host joining the
        // floor) must not stop every run from launching. Writes still refuse one: SaveGlobal through CheckGlobal, and the
        // override and loosen writes through this merge's violations (atLaunch false).
        violations.AddRange(CheckGlobal(global, machineMemoryMb, hosts: false));
        foreach (var h in global.Network.AllowHosts)
            if (FloorRules.HostProblem(h) is { } problem) notes.Add($"network.allowHosts: the global host is dropped: {problem}");

        // ---- network.allowHosts: intersection with global; loosen may add; vendor hosts never.
        // "*.domain" needs no check of its own here: every host path (global, override, loosen, team) goes through
        // FloorRules.HostProblem, which validates domain allows, and the final filter below drops any it refuses.
        var hosts = new List<string>(global.Network.AllowHosts);
        if (overridePatch.Network?.AllowHosts is { } oHosts)
        {
            foreach (var h in oHosts.Where(h => !global.Network.AllowHosts.Contains(h, StringComparer.Ordinal)))
                widening.Add($"override network.allowHosts: '{h}' is not in the global list (only the loosen block can add a host)");
            hosts = hosts.Where(h => oHosts.Contains(h, StringComparer.Ordinal)).ToList();
        }
        foreach (var h in (overridePatch.Network?.AllowHosts ?? []).Concat(loosen.Network?.AllowHosts ?? []))
            if (FloorRules.HostProblem(h) is { } problem)
                (atLaunch ? notes : violations).Add(atLaunch ? $"network.allowHosts: the member's host is dropped: {problem}" : $"network.allowHosts: {problem}");
        foreach (var h in loosen.Network?.AllowHosts ?? [])
        {
            if (FloorRules.HostProblem(h) is not null || hosts.Contains(h, StringComparer.Ordinal)) continue;
            hosts.Add(h);
            loosened.Add($"network.allowHosts + {h}");
        }
        // The team's network allow list (team_network_allows, 0041): added as the loosen block adds, after the override's
        // narrowing, under the same floor rules. A host the floor refuses is dropped with a note, never a violation: the list
        // is checked when it is written, and a later floor change must not stop the whole team from launching.
        foreach (var h in teamHosts ?? [])
        {
            if (FloorRules.HostProblem(h) is { } problem) { notes.Add($"network.allowHosts: the team's host is dropped: {problem}"); continue; }
            if (hosts.Contains(h, StringComparer.Ordinal)) continue;
            hosts.Add(h);
            loosened.Add($"network.allowHosts + {h} (team)");
        }
        hosts = hosts.Where(h => FloorRules.HostProblem(h) is null).Distinct(StringComparer.Ordinal).ToList();

        // ---- compute: min(global, override); loosen may raise up to the ceiling.
        var memCeiling = KnownMachineMemory(machineMemoryMb) is { } mm ? (int)Math.Min(int.MaxValue, MemoryCeilingMb(mm)) : (int?)null;
        var oc = overridePatch.Compute ?? new ComputePatch();
        var lc = loosen.Compute ?? new ComputePatch();
        int idle = Tighten("idleTimeoutSec", global.Compute.IdleTimeoutSec, oc.IdleTimeoutSec, widening, violations, FloorRules.TimeoutCeilingSec);
        int wall = Tighten("wallTimeoutSec", global.Compute.WallTimeoutSec, oc.WallTimeoutSec, widening, violations, FloorRules.TimeoutCeilingSec);
        idle = Raise("idleTimeoutSec", idle, lc.IdleTimeoutSec, FloorRules.TimeoutCeilingSec, loosened, violations);
        wall = Raise("wallTimeoutSec", wall, lc.WallTimeoutSec, FloorRules.TimeoutCeilingSec, loosened, violations);
        int? mem = TightenCap("memoryMb", global.Compute.MemoryMb, oc.MemoryMb, widening, violations);
        int? cpu = TightenCap("cpuPercent", global.Compute.CpuPercent, oc.CpuPercent, widening, violations);
        int? procs = TightenCap("maxProcesses", global.Compute.MaxProcesses, oc.MaxProcesses, widening, violations);
        int? disk = TightenCap("diskMb", global.Compute.DiskMb, oc.DiskMb, widening, violations);
        mem = RaiseCap("memoryMb", mem, lc.MemoryMb, memCeiling, loosened, violations);
        cpu = RaiseCap("cpuPercent", cpu, lc.CpuPercent, FloorRules.CpuPercentCeiling, loosened, violations);
        procs = RaiseCap("maxProcesses", procs, lc.MaxProcesses, FloorRules.MaxProcessesCeiling, loosened, violations);
        disk = RaiseCap("diskMb", disk, lc.DiskMb, FloorRules.DiskMbCeiling, loosened, violations);

        // ---- ui.clipboard: most restrictive.
        var clipboard = global.Ui.Clipboard;
        if (overridePatch.Ui?.Clipboard is { } oClip)
        {
            if (!ClipboardOrder.Contains(oClip)) violations.Add($"override ui.clipboard: unknown value '{oClip}'");
            else
            {
                var meet = Meet(clipboard, oClip);
                if (meet != oClip) widening.Add($"override ui.clipboard: '{oClip}' is wider than the global '{clipboard}'");
                clipboard = meet;
            }
        }

        // ---- filesystem.
        var implicitDenied = layout.ImplicitDenied.Select(p => Must(paths, p)).ToList();
        var implicitGrants = layout.ImplicitReadwrite.Concat(layout.ImplicitReadonly).Select(p => Must(paths, p)).ToList();
        var appRoot = Must(paths, layout.AppDataRoot);

        var grantable = Resolve(paths, global.Filesystem.GrantableRoots, "global filesystem.grantableRoots", violations);
        var denied = Resolve(paths, global.Filesystem.Denied, "global filesystem.denied", violations)
            .Concat(Resolve(paths, overridePatch.Filesystem?.Denied ?? [], "override filesystem.denied", violations))
            .ToList();
        var ro = Resolve(paths, global.Filesystem.Readonly, "global filesystem.readonly", violations);
        var rw = Resolve(paths, global.Filesystem.Readwrite, "global filesystem.readwrite", violations);

        foreach (var p in Resolve(paths, overridePatch.Filesystem?.Readwrite ?? [], "override filesystem.readwrite", violations))
        {
            if (grantable.Any(g => paths.IsWithin(p, g))) rw.Add(p);
            else widening.Add($"override filesystem.readwrite: '{p}' is outside the grantable roots (only the loosen block can grant it)");
        }
        foreach (var p in Resolve(paths, overridePatch.Filesystem?.Readonly ?? [], "override filesystem.readonly", violations))
        {
            var narrows = rw.Any(g => paths.IsWithin(p, g));
            if (narrows || grantable.Any(g => paths.IsWithin(p, g)))
            {
                ro.Add(p);
                if (rw.RemoveAll(g => paths.Same(g, p)) > 0) notes.Add($"filesystem: '{p}' narrowed from read/write to read-only");
            }
            else
            {
                widening.Add($"override filesystem.readonly: '{p}' is outside the grantable roots (only the loosen block can grant it)");
            }
        }
        var loosenReadonly = new List<string>();
        foreach (var p in Resolve(paths, loosen.Filesystem?.Readonly ?? [], "loosen filesystem.readonly", violations))
        {
            if (ro.Concat(rw).Concat(implicitGrants).Any(g => paths.IsWithin(p, g))) continue;
            ro.Add(p);
            loosenReadonly.Add(p);
            loosened.Add($"filesystem.readonly + {p}");
        }
        var implicitReadwrite = layout.ImplicitReadwrite.Select(i => Must(paths, i)).ToList();
        foreach (var p in Resolve(paths, loosen.Filesystem?.Readwrite ?? [], "loosen filesystem.readwrite", violations))
        {
            if (rw.Concat(implicitReadwrite).Any(g => paths.IsWithin(p, g))) continue;
            rw.Add(p);
            loosened.Add($"filesystem.readwrite + {p}");
        }
        // The team's folder list (team_folders, 0064): added as the loosen block adds, so a folder may lie outside the
        // grantable roots. A folder the floor or a deny refuses is dropped with a note, never a violation: the list is
        // checked when it is written, and a later change (a deny added, a team created beside it) must not stop the whole
        // team from launching. A read-write team folder replaces the same folder granted read-only by the member's own
        // loosen block (the wider of two grants); a read-only entry of the global policy or an override still narrows it.
        foreach (var f in teamFolders ?? [])
        {
            if (paths.Resolve(f.Path) is not { } p) { notes.Add($"filesystem: the team's folder '{f.Path}' is dropped: it is not an absolute {paths.Os} path"); continue; }
            if (implicitDenied.FirstOrDefault(d => paths.Overlaps(p, d)) is { } never) { notes.Add($"filesystem: the team's folder '{p}' is dropped: it overlaps the implicitly denied '{never}'"); continue; }
            if (paths.Overlaps(p, appRoot)) { notes.Add($"filesystem: the team's folder '{p}' is dropped: it overlaps the app data root '{appRoot}'"); continue; }
            if (denied.FirstOrDefault(d => paths.IsWithin(p, d)) is { } no) { notes.Add($"filesystem: the team's folder '{p}' is dropped: '{no}' is denied"); continue; }
            if (f.Write)
            {
                if (rw.Concat(implicitReadwrite).Any(g => paths.IsWithin(p, g))) continue;
                if (loosenReadonly.RemoveAll(r => paths.Same(r, p)) > 0)
                {
                    ro.RemoveAll(r => paths.Same(r, p));
                    loosened.Remove($"filesystem.readonly + {p}");
                }
                rw.Add(p);
                loosened.Add($"filesystem.readwrite + {p} (team)");
            }
            else
            {
                if (ro.Concat(rw).Concat(implicitGrants).Any(g => paths.IsWithin(p, g))) continue;
                ro.Add(p);
                loosened.Add($"filesystem.readonly + {p} (team)");
            }
        }

        // A denial that a link (resolved by the canonicaliser, valid or dangling) turns into /, the home, the app root or a
        // grant refuses the run: denying that place would shut the run out of it, dropping the denial would leave the
        // linked path open. A denial given as that place itself (no link on the way) is not this rule's. With an lstat
        // (Linux and macOS), a denial through a dangling link then ".." whose text reads as such a place refuses it too.
        violations.AddRange(LinkedDenialProblems(paths, layout, global, overridePatch, loosen, teamFolders,
            ro.Concat(rw).Concat(implicitGrants).Concat(layout.SignInReadwrite.Select(p => Must(paths, p))), deniedLstat));

        // Floor: no grant may touch an implicit denial or contain the app data root.
        foreach (var g in ro.Concat(rw))
        {
            if (implicitDenied.FirstOrDefault(d => paths.Overlaps(g, d)) is { } hit)
                violations.Add($"filesystem: '{g}' overlaps the implicitly denied '{hit}' and can never be granted");
            else if (paths.Overlaps(g, appRoot))
                violations.Add($"filesystem: '{g}' overlaps the app data root '{appRoot}'; only the member's own folders there are ever granted");
        }

        // A path that is both denied and granted is denied (the sandbox: deny > read-only > read/write).
        int Drop(List<string> list, string reason)
        {
            var dropped = list.Where(g => denied.Any(d => paths.Same(d, g))).ToList();
            foreach (var g in dropped) notes.Add($"filesystem: '{g}' is denied; the {reason} grant is dropped");
            return list.RemoveAll(g => denied.Any(d => paths.Same(d, g)));
        }
        Drop(ro, "read-only");
        Drop(rw, "read/write");
        rw.RemoveAll(g => ro.Any(r => paths.Same(r, g)));

        var effective = new EffectivePolicy(
            Distinct(paths, ro), Distinct(paths, rw), Distinct(paths, denied), hosts,
            new ComputePolicy(idle, wall, mem, cpu, procs, disk), clipboard, global.App.MaxConcurrentAgents,
            loosened, notes);
        return new MergeResult(effective, violations.Distinct().ToList(), widening);
    }

    /// <summary>
    /// The memory ceiling on a machine of <paramref name="machineMemoryMb"/> MB: exactly floor(m * 75 / 100), with no
    /// overflow for any long (split as m / 100 * pct + m % 100 * pct / 100, each part within long). A machine size of 0
    /// or below gives 0 and never throws; the callers treat such a size as unknown (no ceiling).
    /// </summary>
    public static long MemoryCeilingMb(long machineMemoryMb)
    {
        if (machineMemoryMb <= 0) return 0;
        const long pct = FloorRules.MemoryCeilingPercentOfMachine;
        return machineMemoryMb / 100 * pct + machineMemoryMb % 100 * pct / 100;
    }

    /// <summary>The machine's memory when it is known and usable: null for unknown, 0 or negative.</summary>
    private static long? KnownMachineMemory(long? machineMemoryMb) => machineMemoryMb is > 0 ? machineMemoryMb : null;

    /// <summary>
    /// Validation of the global document on its own (not layout-dependent). With the machine's memory known, a global
    /// memoryMb above the ceiling (75% of it) is refused; unknown (null), only its sign is checked.
    /// </summary>
    public static IReadOnlyList<string> CheckGlobal(GlobalPolicy g, long? machineMemoryMb = null, bool hosts = true)
    {
        var errors = new List<string>();
        if (hosts)
            foreach (var h in g.Network.AllowHosts)
                if (FloorRules.HostProblem(h) is { } p) errors.Add($"global network.allowHosts: {p}");
        if (g.Compute.IdleTimeoutSec is < 60 or > FloorRules.TimeoutCeilingSec)
            errors.Add($"global compute.idleTimeoutSec must be 60..{FloorRules.TimeoutCeilingSec}");
        if (g.Compute.WallTimeoutSec is < 60 or > FloorRules.TimeoutCeilingSec)
            errors.Add($"global compute.wallTimeoutSec must be 60..{FloorRules.TimeoutCeilingSec}");
        if (g.Compute.MemoryMb is <= 0) errors.Add("global compute.memoryMb must be positive");
        else if (g.Compute.MemoryMb is { } gm && KnownMachineMemory(machineMemoryMb) is { } mm && gm > MemoryCeilingMb(mm))
            errors.Add($"global compute.memoryMb: {gm} is above the hard ceiling {MemoryCeilingMb(mm)} ({FloorRules.MemoryCeilingPercentOfMachine}% of the machine's {mm} MB)");
        if (g.Compute.CpuPercent is <= 0 or > FloorRules.CpuPercentCeiling) errors.Add("global compute.cpuPercent must be 1..100");
        if (g.Compute.MaxProcesses is <= 0 or > FloorRules.MaxProcessesCeiling) errors.Add($"global compute.maxProcesses must be 1..{FloorRules.MaxProcessesCeiling}");
        if (g.Compute.DiskMb is <= 0 or > FloorRules.DiskMbCeiling) errors.Add($"global compute.diskMb must be 1..{FloorRules.DiskMbCeiling}");
        if (g.Ui.Clipboard != "none") errors.Add("global ui.clipboard: only 'none' is offered (GUI and clipboard stay disabled)");
        if (g.App.MaxConcurrentAgents is < 1 or > FloorRules.MaxConcurrentAgentsCeiling)
            errors.Add($"global app.maxConcurrentAgents must be 1..{FloorRules.MaxConcurrentAgentsCeiling}");
        if (g.App.HeavyWorkAtOnce is < 1 or > Bus.HeavyLease.MaxHeavyAtOnce)
            errors.Add($"global app.heavyWorkAtOnce must be 1..{Bus.HeavyLease.MaxHeavyAtOnce}");
        if (g.App.Backend != "default") errors.Add("global app.backend: only 'default' is supported (the OS's default sandbox backend)");
        return errors;
    }

    private static int Tighten(string field, int global, int? value, List<string> widening, List<string> violations, int ceiling)
    {
        if (value is not { } v) return global;
        if (v < 1) { violations.Add($"override compute.{field} must be positive"); return global; }
        if (v > global) widening.Add($"override compute.{field}: {v} is above the global {global} (only the loosen block can raise it)");
        return Math.Min(global, Math.Min(v, ceiling));
    }

    private static int Raise(string field, int current, int? value, int ceiling, List<string> loosened, List<string> violations)
    {
        if (value is not { } v) return current;
        if (v < 1) { violations.Add($"loosen compute.{field} must be positive"); return current; }
        if (v > ceiling) violations.Add($"loosen compute.{field}: {v} is above the hard ceiling {ceiling}");
        var raised = Math.Min(v, ceiling);
        if (raised <= current) return current;
        loosened.Add($"compute.{field} {current} -> {raised}");
        return raised;
    }

    private static int? TightenCap(string field, int? global, int? value, List<string> widening, List<string> violations)
    {
        if (value is not { } v) return global;
        if (v < 1) { violations.Add($"override compute.{field} must be positive"); return global; }
        if (global is { } g && v > g)
        {
            widening.Add($"override compute.{field}: {v} is above the global {g} (only the loosen block can raise it)");
            return g;
        }
        return v;
    }

    private static int? RaiseCap(string field, int? current, int? value, int? ceiling, List<string> loosened, List<string> violations)
    {
        if (value is not { } v) return current;
        if (v < 1) { violations.Add($"loosen compute.{field} must be positive"); return current; }
        if (ceiling is { } c && v > c) violations.Add($"loosen compute.{field}: {v} is above the hard ceiling {c}");
        if (current is not { } cur) return current; // no cap at all is already the loosest
        var raised = ceiling is { } c2 ? Math.Min(v, c2) : v;
        if (raised <= cur) return current;
        loosened.Add($"compute.{field} {cur} -> {raised}");
        return raised;
    }

    private static string Meet(string a, string b)
    {
        if (a == b) return a;
        if (a == "all") return b;
        if (b == "all") return a;
        return "none"; // read vs write, or either with none
    }

    /// <summary>
    /// Each denial (implicit, global, override) the canonicaliser turns into /, the home, the app root or a grant through a
    /// link: a violation naming the denial as given and where it points. The given form is the path expanded and tidied
    /// without the canonicaliser, each ".." kept (<see cref="PolicyPaths.Expand"/>); a denial whose real form is its text
    /// collapsed met no link and is not this rule's. A denial given as the place itself (the same given form as the root,
    /// the home, the app root or a grant as written) is left to the usual rules (a denied grant is dropped).
    /// With <paramref name="lstat"/>: a denial whose walk passes a DANGLING link and then a ".." as written
    /// (<see cref="DeniedLinks.DanglingThenDotDot"/>) is a violation when its text (".." collapsed by text) is /, the home,
    /// the app root or a parent of one, or a grant (real or as written, ".." collapsed by text) or a parent or child of
    /// one (card 1037): the canonicaliser denies it where the link would lead, and the place it reads as stays open.
    /// </summary>
    private static IEnumerable<string> LinkedDenialProblems(PolicyPaths paths, RunLayout layout, GlobalPolicy global,
        PolicyPatch overridePatch, PolicyPatch loosen, IReadOnlyList<TeamFolderGrant>? teamFolders, IEnumerable<string> grants,
        Func<string, PathEntry>? lstat)
    {
        // Windows is unchanged (as the deny-list walk, DeniedLinks).
        if (paths.Os == TargetOs.Windows) yield break;
        var plain = new PolicyPaths(paths.Os, layout.Home);
        // The given form is the path as written (~ expanded, //, /./, trailing slash tidied) with each ".." kept: only the
        // disk knows where a ".." after a link goes (card 1002: ~/l/../proj with l -> ~/src/x is ~/src/proj, not ~/proj).
        string? Given(string p) => plain.Expand(p);
        // The same collapsed by text: a path whose real form is this one met no link on the way (x/.. with x a real folder).
        string? Lexical(string p) => plain.Resolve(p);
        var places = new List<(string Given, string Real, string What)>
        {
            ("/", "/", "the root"),
            (plain.Home, Must(paths, layout.Home), "the home"),
        };
        if (Given(layout.AppDataRoot) is { } app) places.Add((app, Must(paths, layout.AppDataRoot), "the app root"));
        var grantsWritten = global.Filesystem.Readonly.Concat(global.Filesystem.Readwrite)
            .Concat(overridePatch.Filesystem?.Readonly ?? []).Concat(overridePatch.Filesystem?.Readwrite ?? [])
            .Concat(loosen.Filesystem?.Readonly ?? []).Concat(loosen.Filesystem?.Readwrite ?? [])
            .Concat((teamFolders ?? []).Select(f => f.Path))
            .Concat(layout.ImplicitReadwrite).Concat(layout.ImplicitReadonly).Concat(layout.SignInReadwrite)
            .ToList();
        var grantsGiven = grantsWritten.Select(Given).OfType<string>().ToList();
        var realGrants = grants.Distinct(paths.Comparer).ToList();
        // Card 1037: the grants a dangling-link denial's text is compared with - each real, and each as written with its
        // ".." collapsed by text (a grant written through the same dangling link reads as its textual place too).
        var textualGrants = realGrants.Concat(grantsWritten.Select(Lexical).OfType<string>()).Distinct(paths.Comparer).ToList();
        var denials = layout.ImplicitDenied.Concat(global.Filesystem.Denied).Concat(overridePatch.Filesystem?.Denied ?? []);
        foreach (var d in denials.Distinct(StringComparer.Ordinal))
        {
            if (lstat is not null && Given(d) is { } written && DeniedLinks.DanglingThenDotDot(written, lstat) is { } dd)
            {
                var textual = dd.Textual;
                var at = places.FirstOrDefault(p => paths.IsWithin(p.Given, textual) || paths.IsWithin(p.Real, textual));
                string? place = at.What is not null ? at.Given : null;
                var what = at.What;
                if (place is null && textualGrants.FirstOrDefault(tg => paths.Overlaps(textual, tg)) is { } grantHit)
                    (place, what) = (grantHit, "a grant");
                if (place is not null)
                {
                    yield return $"filesystem: the denied '{written}' goes through a dangling link and then '..': it would lead to '{dd.WouldLead}', " +
                        $"but by its text it is '{textual}', which is or holds or lies in '{place}' ({what}); the place meant cannot be told, so the run " +
                        $"is not started; mend or remove the link, or write the denial without '..'";
                    continue;
                }
            }
            // No link on the way (the canonicaliser left it as given): not this rule's.
            if (Given(d) is not { } given || Lexical(d) is not { } lexical || paths.Resolve(d) is not { } real || paths.Same(lexical, real)) continue;
            var hit = places.FirstOrDefault(p => paths.Same(real, p.Real));
            if (hit.What is not null)
            {
                if (paths.Same(given, hit.Given)) continue;
            }
            else if (realGrants.FirstOrDefault(g => paths.Same(real, g)) is { } grant)
            {
                if (grantsGiven.Any(g => paths.Same(given, g))) continue;
                hit = (grant, grant, "a grant");
            }
            else continue;
            yield return $"filesystem: the denied '{given}' is a link to '{real}' ({hit.What}): denying '{real}' would shut the run out of it and " +
                $"leaving '{given}' out would leave it open, so the run is not started; mend or remove the link, or take '{given}' out of the deny list";
        }
    }

    private static string Must(PolicyPaths paths, string p) =>
        paths.Resolve(p) ?? throw new ArgumentException($"layout path is not absolute for {paths.Os}: {p}");

    private static List<string> Resolve(PolicyPaths paths, IEnumerable<string> items, string field, List<string> violations)
    {
        var list = new List<string>();
        foreach (var raw in items)
        {
            var r = paths.Resolve(raw);
            if (r is null) violations.Add($"{field}: '{raw}' is not an absolute {paths.Os} path (or ~/...)");
            else list.Add(r);
        }
        return list;
    }

    private static IReadOnlyList<string> Distinct(PolicyPaths paths, IEnumerable<string> items) =>
        items.Distinct(paths.Comparer).ToList();
}
