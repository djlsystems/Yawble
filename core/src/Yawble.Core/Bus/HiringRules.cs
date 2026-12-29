using System.Text.Json;
using System.Text.RegularExpressions;
using Yawble.Core.Teams;
using static Yawble.Core.Bus.BusEngine;

namespace Yawble.Core.Bus;

/// <summary>The names of a new team's agents while it is planned, compared as the ids they become (ignoring case); it starts with the Manager's.</summary>
internal sealed class NewTeamNames
{
    private readonly HashSet<string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _firstNames = new(StringComparer.OrdinalIgnoreCase);

    internal NewTeamNames(string manager) => TryAdd(manager);

    internal bool Has(string name) => _ids.Contains(Id(name));

    /// <summary>Whether an agent of the team has this first name: the words after its job word, or its whole one-word name.</summary>
    internal bool HasFirstName(string name) => _firstNames.Contains(name);

    /// <summary>Adds a name; false, and nothing added, when an agent of the team has it.</summary>
    internal bool TryAdd(string name)
    {
        if (!_ids.Add(Id(name))) return false;
        _firstNames.Add(MemberNameList.GivenNameOf(name) ?? name.Trim());
        return true;
    }

    // A Manager's name that makes no id is refused when the team is made; until then it stands as it is.
    private static string Id(string name)
    {
        try { return MemberNames.IdFor(name); }
        catch (ArgumentException) { return name.Trim(); }
    }
}

/// <summary>
/// The person's saved defaults for new teams (the Manager, the optional members, the member-name list and its country,
/// the default hire list) as they are read, and the rules of a hire: a free first name, a role's name, a hire list as
/// it is saved, and what a hire takes from its team's hire list. It keeps no state: everything is read from, and
/// written through, the bus store.
///
/// Called with the bus gate held: the store is the engine's one connection, which only the gate's holder uses. The
/// static checks read nothing and may be called anywhere.
/// </summary>
/// <param name="store">The bus store.</param>
/// <param name="checkCli">The stored form of an agent's name, or a refusal that names what is accepted.</param>
/// <param name="random">The picker's random numbers.</param>
internal sealed class HiringRules(BusStore store, Func<string, string> checkCli, Func<Random> random)
{
    private readonly BusStore _store = store;

    private Random NameRandom => random();

    private string CheckCli(string cli) => checkCli(cli);

    internal static readonly JsonSerializerOptions DefaultsJson = new(JsonSerializerDefaults.Web);

    internal T? Read<T>(string key)
    {
        if (_store.AppDefault(key) is not { } json) return default;
        try { return JsonSerializer.Deserialize<T>(json, DefaultsJson); }
        catch (JsonException) { return default; }
    }

    /// <summary>
    /// The agent the organization's computer policy names as the default (null: none, or not one this computer accepts). It is the
    /// start of a Manager nobody saved a choice for; a saved choice is never replaced by it.
    /// </summary>
    internal Func<string?>? PolicyDefaultAgent { get; set; }

    private string UnsavedManagerCli()
    {
        try { return PolicyDefaultAgent?.Invoke() is { Length: > 0 } agent ? CheckCli(agent) : "claude"; }
        catch (BusRefusal) { return "claude"; }
    }

    internal TeamDefaults ReadTeamDefaults()
    {
        var manager = Read<ManagerDefault>(ManagerKey) is { Name.Length: > 0, Cli.Length: > 0 } m ? m : new ManagerDefault("Manager", UnsavedManagerCli());
        var members = Read<List<MemberDefault>>(MembersKey)?.Where(r => r is { Name.Length: > 0, Cli.Length: > 0 }).ToList() ?? [];
        var names = NameList();
        var used = _store.GivenNames();
        return new TeamDefaults(manager, members, names, SavedCountry().Code, MemberNameList.Countries, names.Count(n => IsGivenNameUsed(n, used)))
        {
            HireList = DefaultHireList(),
        };
    }

    /// <summary>The saved member-name list (a malformed value reads as empty: a hire never fails on it).</summary>
    private IReadOnlyList<string> NameList() =>
        Read<List<string?>>(MemberNamesKey) is { } saved ? MemberNameList.Clean(saved).Names : [];

    private NameCountry SavedCountry() => MemberNameList.Country(Read<string>(CountryKey)) ?? MemberNameList.Country(MemberNameList.DefaultCountry)!;

    internal static string CheckDefaultName(string? name, string who)
    {
        var label = string.Join(' ', (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        try { MemberNames.IdFor(label); }
        catch (ArgumentException e) { throw new BusRefusal("bad_name", $"{who}: {e.Message}"); }
        return label;
    }

    /// <summary>
    /// Whether a first name is used by a member of any team (archived too; Managers do not count), compared
    /// case-insensitively. A member whose first name is not known (from before first names were kept, and not
    /// splittable from its id) counts by its id's end, only where a first name starts there: the id ends with the
    /// name capitalized, after a lowercase letter ("DeveloperEster" uses Ester; "Tester" does not), or is the name.
    /// </summary>
    public static bool IsGivenNameUsed(string name, IReadOnlyList<GivenNameRow> members) =>
        members.Any(m => m.GivenName is { } given
            ? string.Equals(given, name, StringComparison.OrdinalIgnoreCase)
            : EndsWithFirstName(m.Name, name));

    private static bool EndsWithFirstName(string id, string name)
    {
        if (name.Length == 0 || id.Length < name.Length) return false;
        if (id.Length == name.Length) return string.Equals(id, name, StringComparison.OrdinalIgnoreCase);
        var tail = id[^name.Length..];
        return char.IsUpper(tail[0]) && string.Equals(tail, name, StringComparison.OrdinalIgnoreCase) && char.IsLower(id[^(name.Length + 1)]);
    }

    /// <summary>A free first name from the list (<see cref="MemberNameList.Pick"/>), also free of <paramref name="alsoTaken"/>; null when none.</summary>
    internal string? PickGivenName(IReadOnlyCollection<string>? alsoTaken = null)
    {
        var used = _store.GivenNames();
        return MemberNameList.Pick(NameList(), n => IsGivenNameUsed(n, used) || alsoTaken?.Contains(n, StringComparer.OrdinalIgnoreCase) == true, NameRandom);
    }

    /// <summary>
    /// A new team's member named for its job alone: the job word and a random first name from the list that no member of any
    /// team, and no agent of the new team, has. When none is free: the job word itself, then with a number from 2
    /// ("Reviewer", "Reviewer 2"). The name is added to <paramref name="names"/>. Unlike a hire it looks at the whole list,
    /// not a number of random tries, so a free name is always found.
    /// </summary>
    internal string NameForJob(string job, NewTeamNames names)
    {
        var used = _store.GivenNames();
        var free = NameList().Where(n => !IsGivenNameUsed(n, used) && !names.HasFirstName(n) && !names.Has($"{job} {n}")).ToList();
        var name = free.Count > 0 ? $"{job} {free[NameRandom.Next(free.Count)]}" : job;
        for (var n = 2; !names.TryAdd(name); n++) name = $"{job} {n}";
        return name;
    }

    /// <summary>The hire name after the list: a job word alone gets a picked first name, a full name is checked unused. The full name and first name.</summary>
    internal (string Label, string? Given) HireName(string? name)
    {
        var label = string.Join(' ', (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (label.Length > 0 && MemberNameList.IsJobWordOnly(label))
        {
            try { MemberNames.IdFor(label); }
            catch (ArgumentException e) { throw new BusRefusal("bad_name", e.Message + "; name them for the job alone, e.g. 'Developer': the app adds the first name"); }
            var given = PickGivenName() ?? throw new BusRefusal("bad_name", MemberNameList.HireNoFreeName(label, SavedCountry()));
            return ($"{label} {given}", given);
        }
        var first = MemberNameList.GivenNameOf(label);
        if (first is not null && _store.GivenNames().FirstOrDefault(m => IsGivenNameUsed(first, [m])) is { } taken)
            throw new BusRefusal("exists",
                $"the first name '{first}' is already used by a member ({taken.Name}); call hire again with another first name common in {SavedCountry().DisplayName()}, one not used by any member of any team");
        return (label, first);
    }

    private static readonly Regex RoleWord = new("^[A-Za-z][A-Za-z0-9]{0,23}$", RegexOptions.CultureInvariant);

    internal static string CheckRoleName(string? name)
    {
        var n = (name ?? "").Trim();
        if (!RoleWord.IsMatch(n)) throw new BusRefusal("bad_name", $"a role's name is one word of letters and digits, starting with a letter: '{n}' is not");
        try { Teams.MemberNames.IdFor(n); }
        catch (ArgumentException e) { throw new BusRefusal("bad_name", e.Message); }
        if (!string.Equals(Teams.MemberNames.IdFor(n), n, StringComparison.Ordinal))
            throw new BusRefusal("bad_name", $"'{n}' cannot be a member's name word on this computer");
        return n;
    }

    /// <summary>The default hire list new teams start from (Settings > Teams; a malformed value reads as empty).</summary>
    internal IReadOnlyList<HireListRow> DefaultHireList() =>
        Read<List<HireListRow>>(HireListKey)?.Where(r => r is { Role.Length: > 0, Agent.Length: > 0 }).ToList() ?? [];

    internal void RenameInDefaultHireList(string? original, string name)
    {
        if (original is null || string.Equals(original, name, StringComparison.Ordinal)) return;
        var rows = DefaultHireList();
        static bool Is(string? role, string original) => string.Equals(role, original, StringComparison.OrdinalIgnoreCase);
        if (!rows.Any(r => Is(r.Role, original) || Is(r.RatioOf, original))) return;
        _store.SetAppDefault(HireListKey, JsonSerializer.Serialize(
            rows.Select(r => r with { Role = Is(r.Role, original) ? name : r.Role, RatioOf = Is(r.RatioOf, original) ? name : r.RatioOf }).ToList(), DefaultsJson));
    }

    /// <summary>
    /// A hire list as saved: each role a catalog role (its catalog spelling), once; each agent an agent; a blank model the
    /// agent's default (null).
    /// </summary>
    internal List<HireListRow> CheckHireList(IReadOnlyList<HireListRow> rows)
    {
        var roles = _store.Roles();
        var saved = new List<HireListRow>();
        foreach (var r in rows)
        {
            var role = roles.FirstOrDefault(x => string.Equals(x.Name, (r.Role ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new BusRefusal("no_such_role", $"'{r.Role}' is not a role ({string.Join(", ", roles.Select(x => x.Name))})");
            if (saved.Any(s => string.Equals(s.Role, role.Name, StringComparison.OrdinalIgnoreCase)))
                throw new BusRefusal("exists", $"the role {role.Name} is on the hire list twice");
            saved.Add(new HireListRow(role.Name, CheckCli((r.Agent ?? "").Trim()), string.IsNullOrWhiteSpace(r.Model) ? null : r.Model.Trim(),
                r.Count, string.IsNullOrWhiteSpace(r.RatioOf) ? null : r.RatioOf.Trim(), r.RatioEvery));
        }
        return saved.Select(r => CheckBalance(r, saved)).ToList();
    }

    /// <summary>
    /// The default hire list as a new team gets it: a row whose role or agent has gone since it was saved is left out
    /// rather than refusing the team, and so is a ratio (or count) that no longer holds; the row itself stays.
    /// </summary>
    internal List<HireListRow> UsableDefaultHireList(IReadOnlyList<HireListRow> rows)
    {
        static HireListRow Plain(HireListRow r) => r with { Count = null, RatioOf = null, RatioEvery = null };
        var usable = rows.Where(r => { try { CheckHireList([Plain(r)]); return true; } catch (BusRefusal) { return false; } }).ToList();
        var plain = CheckHireList(usable.Select(Plain).ToList());
        return plain.Select((p, i) =>
        {
            try { return CheckBalance(p with { Count = usable[i].Count, RatioOf = usable[i].RatioOf, RatioEvery = usable[i].RatioEvery }, plain); }
            catch (BusRefusal) { return p; }
        }).ToList();
    }

    /// <summary>
    /// A row's count or ratio (0083): a count from 1 to 40, or one per 1-10 busy members of another role on the same list
    /// (its spelling on the list); never both, and a ratio has both its role and its number. None: no setting.
    /// </summary>
    private static HireListRow CheckBalance(HireListRow r, IReadOnlyList<HireListRow> list)
    {
        static BusRefusal Bad(string message) => new("bad_hire_list", message);
        if (r.Count is not null && (r.RatioOf is not null || r.RatioEvery is not null))
            throw Bad($"the {r.Role} row has both a count and a ratio; give one or the other");
        if (r.Count is { } n && n is < 1 or > HireListRow.MaxCount)
            throw Bad($"the {r.Role} row's count must be from 1 to {HireListRow.MaxCount}: {n} is not");
        if (r.RatioOf is null && r.RatioEvery is null) return r;
        if (r.RatioOf is null) throw Bad($"the {r.Role} row's ratio needs the role it counts (ratioOf)");
        if (r.RatioEvery is not { } every) throw Bad($"the {r.Role} row's ratio needs how many {r.RatioOf} members each one is for (ratioEvery)");
        if (every is < 1 or > HireListRow.MaxRatioEvery)
            throw Bad($"the {r.Role} row's ratio must be 1 per 1 to {HireListRow.MaxRatioEvery} {r.RatioOf}: {every} is not");
        if (string.Equals(r.RatioOf, r.Role, StringComparison.OrdinalIgnoreCase))
            throw Bad($"the {r.Role} row's ratio must count another role, not {r.Role} itself");
        var of = list.FirstOrDefault(x => string.Equals(x.Role, r.RatioOf, StringComparison.OrdinalIgnoreCase))
            ?? throw Bad($"the {r.Role} row's ratio counts {r.RatioOf}, which is not on this hire list ({string.Join(", ", list.Select(x => x.Role))})");
        return r with { RatioOf = of.Role };
    }

    /// <summary>What the Manager is told of a hire list row whose role is not in the catalog: by the hiring tool, and by a hire that gave no job.</summary>
    internal static string RoleMissingText(string role) =>
        $"the role {role} is not on this computer, so it has no job here: give job (its standing job on the team) with the hire, or ask the person to add the role under Settings > Teams > Roles";

    /// <summary>
    /// What a hire takes from the team's hire list: with a list, the role is required and must be on it,
    /// and the agent, model and job are the row's (a <paramref name="cli"/> or <paramref name="job"/> that differs is
    /// refused). A row whose role is not on this computer (it came with a team file) has no job of its own: the
    /// <paramref name="job"/> given is taken, and a hire with none is refused. Without a list a role is optional (a catalog
    /// role; its job when none is given) and the rest is as given.
    /// The name defaults to the role word, and a name given must start with it.
    /// </summary>
    internal (string Name, string? Cli, string? Job, string Model, string? Role) HireTerms(long teamId, string? name, string? cli, string? job, string? role)
    {
        var list = _store.HireList(teamId);
        var asked = string.IsNullOrWhiteSpace(role) ? null : role.Trim();
        HireListRow? row = null;
        RoleRow? catalog = null;
        if (list.Count > 0)
        {
            var allowed = string.Join(", ", list.Select(r => r.Role));
            if (asked is null)
                throw new BusRefusal("role_required", $"this team's hire list names the roles you may hire: {allowed}; call hire with role (see hiring)");
            row = list.FirstOrDefault(r => string.Equals(r.Role, asked, StringComparison.OrdinalIgnoreCase))
                ?? throw new BusRefusal("not_on_list", $"{asked} is not on this team's hire list; the roles you may hire: {allowed}");
            catalog = _store.Role(row.Role);
        }
        else if (asked is not null)
        {
            catalog = _store.Role(asked)
                ?? throw new BusRefusal("no_such_role", $"{asked} is not a role; the roles: {string.Join(", ", _store.Roles().Select(r => r.Name))}");
        }
        var word = row?.Role ?? catalog?.Name;
        var label = string.Join(' ', (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (word is null)
        {
            if (label.Length == 0) throw new ArgumentException("'name' is required");
            return (label, cli, job, "", null);
        }
        if (label.Length == 0) label = word;
        else if (!string.Equals(label.Split(' ')[0], word, StringComparison.OrdinalIgnoreCase))
            throw new BusRefusal("bad_name", $"a {word} is named '{word}' (the app adds the first name), or '{word}' and a first name; '{label}' is not");
        else label = word + label[label.Split(' ')[0].Length..];
        if (row is null)
            return (label, cli, string.IsNullOrWhiteSpace(job) ? catalog!.Job : job, "", catalog!.Name);

        if (!string.IsNullOrWhiteSpace(cli) && !string.Equals(CheckCli(cli.Trim()), row.Agent, StringComparison.OrdinalIgnoreCase))
            throw new BusRefusal("bad_cli", $"a {row.Role} on this team runs on {row.Agent} (the team's hire list); leave cli out");
        if (catalog is null)
            return (label, row.Agent, string.IsNullOrWhiteSpace(job) ? throw new BusRefusal("role_missing", RoleMissingText(row.Role)) : job.Trim(), row.Model ?? "", row.Role);
        var roleJob = catalog.Job;
        if (!string.IsNullOrWhiteSpace(job) && !string.Equals(job.Trim(), roleJob, StringComparison.OrdinalIgnoreCase))
            throw new BusRefusal("bad_job", $"a {row.Role}'s job is the role's own: \"{roleJob}\"; leave job out and put the work in the card you tell it");
        return (label, row.Agent, roleJob, row.Model ?? "", row.Role);
    }
}
