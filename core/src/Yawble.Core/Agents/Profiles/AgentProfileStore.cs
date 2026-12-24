using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;

using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;

namespace Yawble.Core.Agents.Profiles;

/// <summary>A custom agent (a duplicate of a built-in) or a built-in's own settings row (Custom = false: only DefaultModel counts).</summary>
public sealed record AgentProfile(
    long Id, string Name, AgentCli BaseCli, bool Custom, string DefaultModel,
    IReadOnlyList<string> ArgsBefore, IReadOnlyList<string> ArgsAfter, IReadOnlyList<string> RemovedArgs, string CreatedAt, string UpdatedAt);

/// <summary>Something that runs on an agent: a member, a Manager or the Concierge, with the model it has set ("" = follows the agent's default).</summary>
public sealed record AgentUser(string Kind, string Subject, string Label, string Model);

/// <summary>Who runs on which agent; the members/Manager/Concierge stores implement it. Move rewrites them to another agent.</summary>
public interface IAgentUsage
{
    IReadOnlyList<AgentUser> UsersOf(string agent);
    void Move(AgentUser user, string toAgent);
}

public sealed class AgentProfileException(string message, IReadOnlyList<ArgProblem>? problems = null) : Exception(message)
{
    public IReadOnlyList<ArgProblem> Problems { get; } = problems ?? [];
}

/// <summary>
/// A CLI change the launch would refuse: a loosen grant overlaps a folder the new CLI's install denies.
/// The message is the merger's overlap sentences, one per line.
/// </summary>
public sealed class CliSwitchRefusal(string message) : Exception(message);

/// <summary>
/// The custom agents and the built-ins' default models (0035_agent_profiles.sql). Saving validates the argument lists (locked ones are
/// refused with their reason); every change of a default model or of a custom agent's arguments writes its agent_changes row.
/// </summary>
public sealed class AgentProfileStore(string connectionString, AgentChangeLog log, IAgentUsage? usage = null, TimeProvider? clock = null, AgentDefaultsStore? defaults = null) : IAgentResolver
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly AgentDefaultsStore _defaults = defaults ?? new AgentDefaultsStore(connectionString, clock);

    /// <summary>
    /// The install a launch would use for a CLI id, including its denied config folders.
    /// A test supplies a fake install. Null: the CLI is detected on this computer as it is at launch.
    /// </summary>
    public Func<string, CliInstall>? CliInstallFor { get; set; }

    internal Func<DetectionHost> DetectionHostFor { get; set; } = DetectionHost.ForThisHost;
    internal IHostFolders HostFolders { get; set; } = DiskFolders.Instance;

    /// <summary>The built-in agents' names (the CLI's name, lower case).</summary>
    public static string BuiltInName(AgentCli cli) => cli.Id();

    public static AgentCli? BuiltIn(string name) =>
        Enum.GetValues<AgentCli>().Cast<AgentCli?>().FirstOrDefault(c => string.Equals(BuiltInName(c!.Value), name, StringComparison.OrdinalIgnoreCase));

    private string Now() => _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- reading

    public IReadOnlyList<AgentProfile> Custom() => Query("custom = 1 ORDER BY name");

    public AgentProfile? Get(string name) => BuiltIn(name) is { } cli ? BuiltInRow(cli) : Query("custom = 1 AND name = $n", ("$n", name)).FirstOrDefault();

    public AgentProfile? Get(long id) => Query("id = $i", ("$i", id)).FirstOrDefault();

    /// <summary>Every agent a person can choose: the built-ins (with their default model) then the custom agents.</summary>
    public IReadOnlyList<AgentProfile> Choices() => [.. Enum.GetValues<AgentCli>().Select(BuiltInRow), .. Custom()];

    // A built-in's default model lives in agent_defaults (0033, AgentDefaultsStore): the one place the launcher reads too.
    private AgentProfile BuiltInRow(AgentCli cli) =>
        new(0, BuiltInName(cli), cli, false, _defaults.Get(cli), [], [], [], "", "");

    /// <summary>A store that only reads (the resolver of a site that has a connection string and nothing else).</summary>
    public static AgentProfileStore ForReading(string connectionString) => new(connectionString, new AgentChangeLog(connectionString));

    public ResolvedAgent? Find(string name) =>
        Get((name ?? "").Trim()) is { } p ? new ResolvedAgent(p.Custom ? p.Name : BuiltInName(p.BaseCli), p.BaseCli, p.Custom, p.DefaultModel, Customization(p)) : null;

    public IReadOnlyList<string> Names() => [.. Choices().Select(c => c.Name)];

    /// <summary>The CLI behind an agent name (built-in or custom); null when no such agent.</summary>
    public AgentCli? CliOf(string agent) => Get(agent)?.BaseCli;

    /// <summary>The model a run uses: the member's own, else the agent's default, else "" (the CLI's default).</summary>
    public string ResolveModel(string agent, string memberModel) =>
        !string.IsNullOrWhiteSpace(memberModel) ? memberModel.Trim() : Get(agent)?.DefaultModel ?? "";

    // ---------------------------------------------------------------- custom agents

    /// <summary>Duplicates a built-in into a named custom agent that inherits the CLI's detection, sign-in, credential mode, grants and hosts (all by base_cli).</summary>
    public AgentProfile Duplicate(AgentCli baseCli, string name, string? defaultModel = null)
    {
        if (!baseCli.IsOffered()) throw new AgentProfileException(AgentClis.NotOfferedWords(baseCli.Id()).Notice);
        name = CheckName(name, null);
        var model = defaultModel ?? BuiltInRow(baseCli).DefaultModel;
        var now = Now();
        Exec("INSERT INTO agent_profiles (name, base_cli, custom, default_model, created_at, updated_at) VALUES ($n, $c, 1, $m, $t, $t);",
            ("$n", name), ("$c", BuiltInName(baseCli)), ("$m", model), ("$t", now));
        return Get(name)!;
    }

    /// <summary>
    /// Saves a custom agent's name, default model and argument lists. Refuses locked arguments (<see cref="AgentProfileException.Problems"/>).
    /// A changed default model and changed arguments each write one agent_changes row.
    /// </summary>
    public AgentProfile Update(long id, string name, string defaultModel, IReadOnlyList<string> before, IReadOnlyList<string> after,
        IReadOnlyList<string> removed, string how = AgentChangeLog.HowSettings, Actor? actor = null)
    {
        var old = Get(id) is { Custom: true } p ? p : throw new AgentProfileException("no such custom agent");
        name = CheckName(name, id);
        if (name != old.Name && usage?.UsersOf(old.Name) is { Count: > 0 } users)
            throw new AgentProfileException($"{old.Name} is in use by {string.Join(", ", users.Select(u => u.Label))}; it cannot be renamed while they run on it");
        defaultModel = (defaultModel ?? "").Trim();
        var problems = AgentArgsValidator.Validate(old.BaseCli, before, after, removed);
        if (problems.Count > 0) throw new AgentProfileException(string.Join(" ", problems.Select(x => x.Reason)), problems);

        Exec("UPDATE agent_profiles SET name = $n, default_model = $m, args_before = $b, args_after = $a, removed_args = $r, updated_at = $t WHERE id = $i;",
            ("$n", name), ("$m", defaultModel), ("$b", Json(before)), ("$a", Json(after)), ("$r", Json(removed)), ("$t", Now()), ("$i", id));

        if (old.DefaultModel != defaultModel) log.RecordDefaultModelChange(name, old.DefaultModel, defaultModel, how, actor);
        var changed = new List<string>();
        if (!old.ArgsBefore.SequenceEqual(before)) changed.Add("before");
        if (!old.ArgsAfter.SequenceEqual(after)) changed.Add("after");
        if (!old.RemovedArgs.SequenceEqual(removed)) changed.Add("removed");
        if (changed.Count > 0) log.RecordArgsChange(name, defaultModel, "changed: " + string.Join(", ", changed), how, actor);
        return Get(id)!;
    }

    /// <summary>
    /// Moves a custom agent from a built-in that is not offered to one that is, keeping its name and arguments. An argument the new
    /// base refuses refuses the change, naming it, and nothing is saved. A default model not given saves "" (the CLI's default).
    /// </summary>
    public AgentProfile ChangeBase(long id, AgentCli newBase, string? defaultModel, string how = AgentChangeLog.HowSettings, Actor? actor = null,
        bool removeConflictingGrants = false)
    {
        var old = Get(id) is { Custom: true } p ? p : throw new AgentProfileException("no such custom agent");
        if (old.BaseCli.IsOffered()) throw new AgentProfileException($"{old.Name} is based on {old.BaseCli.DisplayName()}, which is offered; only an agent based on one that is not offered changes its base");
        if (!newBase.IsOffered()) throw new AgentProfileException($"{newBase.DisplayName()} is not offered; choose an offered agent");
        var problems = AgentArgsValidator.Validate(newBase, old.ArgsBefore, old.ArgsAfter, old.RemovedArgs);
        if (problems.Count > 0)
            throw new AgentProfileException(string.Join(" ", problems.Select(x => $"{x.Argument}: {x.Reason}")), problems);
        var model = (defaultModel ?? "").Trim();
        // The members on this agent are checked against the new CLI the way a launch is, before anything changes.
        GuardMoveTo(old.Name, BuiltInName(newBase), removeConflictingGrants);
        Exec("UPDATE agent_profiles SET base_cli = $c, default_model = $m, updated_at = $t WHERE id = $i;",
            ("$c", BuiltInName(newBase)), ("$m", model), ("$t", Now()), ("$i", id));
        if (old.DefaultModel != model) log.RecordDefaultModelChange(old.Name, old.DefaultModel, model, how, actor);
        log.RecordArgsChange(old.Name, model, $"base: {BuiltInName(old.BaseCli)} -> {BuiltInName(newBase)}", how, actor);
        return Get(id)!;
    }

    /// <summary>Sets a built-in agent's default model ("" = the CLI's default). One row in the log when it changed.</summary>
    public AgentProfile SetDefaultModel(AgentCli cli, string model, string how = AgentChangeLog.HowSettings, Actor? actor = null)
    {
        model = (model ?? "").Trim();
        var old = BuiltInRow(cli);
        _defaults.Set(cli, model);
        log.RecordDefaultModelChange(BuiltInName(cli), old.DefaultModel, model, how, actor);
        return BuiltInRow(cli);
    }

    /// <summary>
    /// Deletes a custom agent. While members, Managers or the Concierge run on it the delete is refused naming them, unless
    /// <paramref name="moveToBase"/>: they move to the base agent first (one log row each).
    /// Before anyone moves, each member is checked against the base CLI the way a launch is. One refusal moves nobody and
    /// deletes nothing, unless <paramref name="removeConflictingGrants"/>: those loosen paths are dropped, then everyone moves.
    /// </summary>
    public void Delete(long id, bool moveToBase = false, string how = AgentChangeLog.HowSettings, Actor? actor = null, bool removeConflictingGrants = false)
    {
        var p = Get(id) is { Custom: true } found ? found : throw new AgentProfileException("no such custom agent");
        var users = usage?.UsersOf(p.Name) ?? [];
        if (users.Count > 0)
        {
            if (!moveToBase)
                throw new AgentProfileException($"{p.Name} is in use by {string.Join(", ", users.Select(u => u.Label))}; move them to {BuiltInName(p.BaseCli)} or choose another agent for them first");
            var to = BuiltInName(p.BaseCli);
            GuardMoveTo(p.Name, to, removeConflictingGrants);
            foreach (var u in users)
            {
                usage!.Move(u, to);
                var kind = u.Kind switch { "manager" => AgentChangeLog.KindManagerAgent, "concierge" => AgentChangeLog.KindConciergeAgent, _ => AgentChangeLog.KindMemberAgent };
                log.RecordSubjectChange(kind, u.Subject, new AgentSetting(p.Name, u.Model), new AgentSetting(to, u.Model), how, actor);
            }
        }
        Exec("DELETE FROM agent_profiles WHERE id = $i AND custom = 1;", ("$i", id));
    }

    /// <summary>
    /// Refuses <paramref name="agentName"/> for this member when a launch on that CLI would refuse their loosen grants.
    /// With <paramref name="removeConflictingGrants"/>, those paths are taken out of the loosen block and the rest is kept.
    /// </summary>
    public void GuardMemberCli(long memberId, string agentName, bool removeConflictingGrants)
    {
        var sentences = OverlapsFor(memberId, agentName);
        if (sentences.Count == 0) return;
        if (!removeConflictingGrants) throw new CliSwitchRefusal(string.Join("\n", sentences));
        StripGrants(memberId, agentName, sentences);
    }

    /// <summary>The same check for every member on <paramref name="fromAgent"/>, against <paramref name="toAgent"/>, before any of them move.</summary>
    public void GuardMoveTo(string fromAgent, string toAgent, bool removeConflictingGrants)
    {
        var hits = new List<(long Id, string Label, IReadOnlyList<string> Sentences)>();
        foreach (var member in MembersOn(fromAgent))
        {
            var sentences = OverlapsFor(member.Id, toAgent);
            if (sentences.Count == 0) continue;
            hits.Add((member.Id, member.Label, sentences));
        }
        if (hits.Count == 0) return;
        if (!removeConflictingGrants)
        {
            var lines = new List<string>();
            foreach (var hit in hits)
            {
                if (lines.Count > 0) lines.Add("");
                lines.Add(hit.Label);
                lines.AddRange(hit.Sentences);
            }
            throw new CliSwitchRefusal(string.Join("\n", lines));
        }
        foreach (var hit in hits) StripGrants(hit.Id, toAgent, hit.Sentences);
    }

    // ---------------------------------------------------------------- argv

    /// <summary>
    /// The profile's argument changes for RunSpec.Custom / AgentPresets.Arguments (the one argv function): null for a built-in
    /// (or no profile) and for a custom agent with no changes. Removed items are a flag, or "flag value" for a pair.
    /// </summary>
    public static ArgvCustomization? Customization(AgentProfile? profile) =>
        profile is { Custom: true } && new ArgvCustomization(profile.ArgsBefore, profile.ArgsAfter, profile.RemovedArgs) is { IsEmpty: false } c ? c : null;

    /// <summary>The customization of the named agent (null for a built-in or an unknown name).</summary>
    public ArgvCustomization? CustomizationOf(string agent) => Customization(Get(agent));

    // ---------------------------------------------------------------- a CLI the launch would refuse

    private const string OverlapHead = "filesystem: '";
    private const string OverlapMid = "' overlaps the implicitly denied '";
    private const string OverlapTail = "' and can never be granted";

    /// <summary>The merger's overlap sentences for this member on <paramref name="agentName"/> (a custom agent's install is its base CLI's).</summary>
    private IReadOnlyList<string> OverlapsFor(long memberId, string agentName)
    {
        try
        {
            if (CliOf(agentName) is not { } cli) return [];
            if (!TryLayout(memberId, cli, InstallOf(cli), out var layout)) return [];
            var merged = new PolicyStore(connectionString, null, HostPathCanonicalizer.Canonicalize).Effective(memberId, layout);
            return merged.Violations.Where(IsOverlap).ToList();
        }
        catch (ArgumentException)
        {
            // The folders cannot be laid out (no database file, or a path this OS cannot use). That is not a refusal.
            return [];
        }
    }

    /// <summary>Drops the loosen paths named in <paramref name="sentences"/> and saves what remains. Other loosen entries stay.</summary>
    private void StripGrants(long memberId, string agentName, IReadOnlyList<string> sentences)
    {
        if (CliOf(agentName) is not { } cli || !TryLayout(memberId, cli, InstallOf(cli), out var layout)) return;
        var paths = new PolicyPaths(layout.Os, layout.Home, HostPathCanonicalizer.Canonicalize);
        var drop = new HashSet<string>(paths.Comparer);
        foreach (var sentence in sentences)
            if (OverlapGrant(sentence) is { } grant) drop.Add(grant);
        var policies = new PolicyStore(connectionString, null, HostPathCanonicalizer.Canonicalize);
        var next = WithoutGrants(policies.GetMember(memberId).Loosen, drop, paths);
        policies.SaveLoosen(memberId, next, layout, policies.PreviewLoosen(memberId, next, layout));
    }

    private CliInstall InstallOf(AgentCli cli)
    {
        var id = cli.Id();
        if (CliInstallFor is { } given) return given(id);
        var host = DetectionHostFor();
        var registry = new CliDetectorRegistry(CliDetectorRegistry.Default, () => host);
        var detected = Task.Run(() => registry.DetectOneAsync(id, CancellationToken.None)).GetAwaiter().GetResult();
        if (detected is not { Found: true, ExecutablePath: not null })
            return CliInstall.Missing(host.Os, Path.Combine(host.Home, ".yawble", "bin"), id);
        return CliInstall.FromDetected(host.Os, host.Home, detected, HostFolders, HostPathCanonicalizer.Canonicalize);
    }

    private bool TryLayout(long memberId, AgentCli cli, CliInstall install, out RunLayout layout)
    {
        layout = null!;
        var db = DatabaseFile();
        if (db is null) return false;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME") ?? "";
        if (string.IsNullOrWhiteSpace(home)) return false;
        var os = TargetOsExtensions.Host;
        var dir = Path.GetDirectoryName(db)!;
        var appData = string.Equals(Path.GetFileName(dir), "data", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(dir) ?? dir : dir;
        var people = Everyone();
        var self = people.FirstOrDefault(m => m.Id == memberId);
        if (self is null) return false;
        layout = RunLayout.Standard(os, home, appData, Path.Combine(appData, "install"), self.Place, cli, install, people.Select(m => m.Place));
        return true;
    }

    private string? DatabaseFile()
    {
        var src = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(src) || src == ":memory:") return null;
        var full = Path.GetFullPath(src);
        return File.Exists(full) ? full : null;
    }

    private sealed record PolicyMember(long Id, string Label, string Cli, MemberRef Place);

    private List<PolicyMember> Everyone()
    {
        using var c = Open();
        return c.Query("""
            SELECT m.id, t.name, m.name, m.role, m.cli, COALESCE(NULLIF(t.folder, ''), t.name)
            FROM members m JOIN teams t ON t.id = m.team_id
            ORDER BY m.id;
            """, r =>
        {
            var team = r.GetString(1);
            var name = r.GetString(2);
            var manager = r.GetString(3) == "manager";
            return new PolicyMember(r.GetInt64(0), manager ? $"{team}/{name} (Manager)" : $"{team}/{name}", r.GetString(4),
                new MemberRef(team, name) { Folder = r.GetString(5) });
        });
    }

    private IEnumerable<PolicyMember> MembersOn(string agent) =>
        Everyone().Where(m => string.Equals(m.Cli, agent, StringComparison.OrdinalIgnoreCase));

    private static bool IsOverlap(string sentence) => OverlapGrant(sentence) is not null;

    /// <summary>The grant path inside a merger overlap sentence, or null when the sentence is not one.</summary>
    private static string? OverlapGrant(string sentence)
    {
        if (!sentence.StartsWith(OverlapHead, StringComparison.Ordinal) || !sentence.EndsWith(OverlapTail, StringComparison.Ordinal)) return null;
        var body = sentence.Substring(OverlapHead.Length, sentence.Length - OverlapHead.Length - OverlapTail.Length);
        var at = body.IndexOf(OverlapMid, StringComparison.Ordinal);
        if (at <= 0 || at + OverlapMid.Length >= body.Length) return null;
        return body[..at];
    }

    private static PolicyPatch WithoutGrants(PolicyPatch loosen, IReadOnlySet<string> drop, PolicyPaths paths)
    {
        bool Keep(string raw)
        {
            var resolved = paths.Resolve(raw);
            return resolved is null || !drop.Contains(resolved);
        }
        IReadOnlyList<string>? Filter(IReadOnlyList<string>? list)
        {
            if (list is null) return null;
            var kept = list.Where(Keep).ToList();
            return kept.Count == 0 ? null : kept;
        }
        var fs = loosen.Filesystem;
        var readOnly = Filter(fs?.Readonly);
        var readWrite = Filter(fs?.Readwrite);
        FilesystemPatch? next = readOnly is null && readWrite is null && fs?.Denied is null ? null : new FilesystemPatch(readOnly, readWrite, fs?.Denied);
        return loosen with { Filesystem = next };
    }

    // ---------------------------------------------------------------- plumbing

    private string CheckName(string name, long? ownId)
    {
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 80 || name.Any(char.IsControl)) throw new AgentProfileException("an agent's name is 1 to 80 characters, without control characters");
        if (BuiltIn(name) is not null) throw new AgentProfileException($"{name} is a built-in agent's name; choose another");
        if (Query("custom = 1 AND name = $n", ("$n", name)).FirstOrDefault() is { } other && other.Id != ownId)
            throw new AgentProfileException($"an agent named {name} already exists");
        return name;
    }

    private static string Json(IReadOnlyList<string> list) => JsonSerializer.Serialize(list);

    private static IReadOnlyList<string> List(string json) => JsonSerializer.Deserialize<string[]>(json) ?? [];

    private IReadOnlyList<AgentProfile> Query(string where, params (string, object?)[] args)
    {
        using var c = Open();
        return c.Query("SELECT id, name, base_cli, custom, default_model, args_before, args_after, removed_args, created_at, updated_at FROM agent_profiles WHERE " + where + ";",
            r => new AgentProfile(r.GetInt64(0), r.GetString(1), StoredCli(r.GetString(2)), r.GetInt64(3) != 0, r.GetString(4),
                List(r.GetString(5)), List(r.GetString(6)), List(r.GetString(7)), r.GetString(8), r.GetString(9)),
            args);
    }

    /// <summary>
    /// A stored base_cli: the CLI's id ("yawble-agent", written now) or the enum name older versions wrote ("YawbleAgent").
    /// </summary>
    internal static AgentCli StoredCli(string stored) =>
        BuiltIn(stored) ?? (Enum.TryParse<AgentCli>(stored, ignoreCase: true, out var cli) && Enum.IsDefined(cli) ? cli
            : throw new InvalidOperationException($"'{stored}' is not a built-in agent"));

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        c.Exec(sql, args);
    }

    private SqliteConnection Open()
    {
        var c = Storage.Db.Open(connectionString);
        return c;
    }
}

