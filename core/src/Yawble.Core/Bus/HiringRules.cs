using System.Text.Json;
using System.Text.RegularExpressions;
using Yawble.Core.Teams;
using static Yawble.Core.Bus.BusEngine;

namespace Yawble.Core.Bus;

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

    internal TeamDefaults ReadTeamDefaults()
    {
        var manager = Read<ManagerDefault>(ManagerKey) is { Name.Length: > 0, Cli.Length: > 0 } m ? m : new ManagerDefault("Manager", "claude");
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
        if (!rows.Any(r => string.Equals(r.Role, original, StringComparison.OrdinalIgnoreCase))) return;
        _store.SetAppDefault(HireListKey, JsonSerializer.Serialize(
            rows.Select(r => string.Equals(r.Role, original, StringComparison.OrdinalIgnoreCase) ? r with { Role = name } : r).ToList(), DefaultsJson));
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
            saved.Add(new HireListRow(role.Name, CheckCli((r.Agent ?? "").Trim()), string.IsNullOrWhiteSpace(r.Model) ? null : r.Model.Trim()));
        }
        return saved;
    }

    /// <summary>
    /// What a hire takes from the team's hire list: with a list, the role is required and must be on it,
    /// and the agent, model and job are the row's (a <paramref name="cli"/> or <paramref name="job"/> that differs is
    /// refused). Without a list a role is optional (a catalog role; its job when none is given) and the rest is as given.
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

        var roleJob = catalog?.Job ?? "";
        if (!string.IsNullOrWhiteSpace(cli) && !string.Equals(CheckCli(cli.Trim()), row.Agent, StringComparison.OrdinalIgnoreCase))
            throw new BusRefusal("bad_cli", $"a {row.Role} on this team runs on {row.Agent} (the team's hire list); leave cli out");
        if (!string.IsNullOrWhiteSpace(job) && !string.Equals(job.Trim(), roleJob, StringComparison.OrdinalIgnoreCase))
            throw new BusRefusal("bad_job", $"a {row.Role}'s job is the role's own: \"{roleJob}\"; leave job out and put the work in the card you tell it");
        return (label, row.Agent, roleJob, row.Model ?? "", row.Role);
    }
}
