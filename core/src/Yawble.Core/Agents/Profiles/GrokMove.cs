using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;

namespace Yawble.Core.Agents.Profiles;

/// <summary>Which of the two former Grok agents a stored value meant: the 1.0.x one ("grok") or the 2.x one ("grok-unified").</summary>
public enum GrokOrigin { Old, Unified }

/// <summary>What <see cref="GrokMove.Rule"/> answers: the origin (null: not a Grok, nothing changes) and the agent and model to store.</summary>
public sealed record GrokRuling(GrokOrigin? Origin, string? Agent, string? Model);

/// <summary>
/// The move of stored settings to the one Grok agent (id "grok", Grok 2.x). It must run once on data from before the move
/// and never again: afterwards "grok" means the new agent. It compares the stored text itself, because
/// <see cref="AgentClis.Parse"/> reads both former ids as the one agent. History, saved keys and their modes are not touched.
/// </summary>
public static class GrokMove
{
    /// <summary>The schema step that ran the move: a database or package that lists it has only the one Grok agent.</summary>
    public const string Migration = "0122_one_grok_agent";

    // Written here on purpose: what an old database or package becomes must not change when the offered list does.
    private const string DefaultModel = "grok-4.7", RetiredModel = "grok-4-fast";
    private static readonly string[] KeptModels = ["grok-4.7", "grok-4.6", "grok-4.5"];

    /// <summary>Grok options known to take no value: one that is refused is taken out alone, whatever follows it.</summary>
    private static readonly HashSet<string> NoValue = new(StringComparer.Ordinal)
        { "--yolo", "--always-approve", "--continue", "-c", "--fork-session", "--no-leader" };

    private const string DefaultCredential = "default";
    private const string LogPrefix = "move to one Grok agent: ";

    // ---------------------------------------------------------------- the rule

    /// <summary>Which former Grok the stored text names (trimmed, any letter case, the older enum names too); null for anything else.</summary>
    public static GrokOrigin? OriginOf(string? stored) => (stored ?? "").Trim().ToLowerInvariant() switch
    {
        AgentClis.Grok => GrokOrigin.Old,
        AgentClis.GrokUnified or "grokunified" => GrokOrigin.Unified,
        _ => null,
    };

    /// <summary>
    /// The rule for one stored agent and its model; no side effects. A Grok becomes "grok". For any other name
    /// <paramref name="customBase"/> says which Grok that custom agent was based on (null: none): the name stays and the model
    /// follows the rule of the old base. An empty model stays as it is.
    /// </summary>
    public static GrokRuling Rule(string? agent, string? model, Func<string, GrokOrigin?>? customBase = null)
    {
        if (OriginOf(agent) is { } own) return new(own, AgentClis.Grok, ModelAfter(own, model));
        if (string.IsNullOrWhiteSpace(agent) || customBase?.Invoke(agent.Trim()) is not { } based) return new(null, agent, model);
        return new(based, agent, ModelAfter(based, model));
    }

    private static string? ModelAfter(GrokOrigin origin, string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return model;
        var name = model.Trim();
        if (origin == GrokOrigin.Unified) return name.Equals(RetiredModel, StringComparison.OrdinalIgnoreCase) ? DefaultModel : model;
        return KeptModels.FirstOrDefault(m => m.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? DefaultModel;
    }

    /// <summary>
    /// A custom agent's added arguments without what Grok 2.x refuses, and everything taken out, in the order it was found.
    /// An option goes with the next item, its value, unless it has '=' or takes none. A refused item that is no option goes with
    /// an option right before it, which would otherwise take the next argument as its value. Checked again until nothing is refused.
    /// </summary>
    public static (IReadOnlyList<string> Kept, IReadOnlyList<string> Removed) CleanArguments(IReadOnlyList<string> arguments)
    {
        var kept = arguments.ToList();
        var removed = new List<string>();
        while (FirstRefused(kept) is >= 0 and var i)
        {
            var (from, count) = (i, 1);
            if (IsOption(kept[i]))
            {
                if (OpenOption(kept[i]) && !NoValue.Contains(kept[i].Trim()) && i + 1 < kept.Count && !IsOption(kept[i + 1])) count = 2;
            }
            else if (i > 0 && OpenOption(kept[i - 1])) (from, count) = (i - 1, 2);
            removed.AddRange(kept.GetRange(from, count).Select(Named));
            kept.RemoveRange(from, count);
        }
        return (kept, removed);
    }

    /// <summary>A custom agent's list of built-in arguments to leave out, without what Grok 2.x does not let anyone leave out.</summary>
    public static (IReadOnlyList<string> Kept, IReadOnlyList<string> Removed) CleanRemovals(IReadOnlyList<string> removals)
    {
        var refused = removals.ToLookup(r => AgentPresets.CustomizationProblems(AgentCli.Grok, new ArgvCustomization([], [], [r])).Count > 0);
        return ([.. refused[false]], [.. refused[true].Select(Named)]);
    }

    /// <summary>
    /// The first item the live check refuses, or -1. Each item is asked about on its own, because the check names the text and
    /// not the place; one that is not the last gets an item after it, since a bare option is refused only at the end.
    /// </summary>
    private static int FirstRefused(List<string> list)
    {
        for (var i = 0; i < list.Count; i++)
            if (AgentPresets.CustomizationProblems(AgentCli.Grok, new ArgvCustomization(i == list.Count - 1 ? [list[i]] : [list[i], "x"], [], [])).Count > 0) return i;
        return -1;
    }

    private static bool IsOption(string? a) => a is not null && a.TrimStart().StartsWith('-');

    /// <summary>An option with no '=': the item after it may be its value.</summary>
    private static bool OpenOption(string? a) => IsOption(a) && a!.Trim().Length > 1 && !a.Contains('=');

    private static string Named(string? a) => string.IsNullOrWhiteSpace(a) ? "(blank)" : a;

    // ---------------------------------------------------------------- the move

    /// <summary>The step of migration 0122: the move with its record, in the migration's transaction.</summary>
    public static void Migrate(SqliteConnection c, SqliteTransaction tx, Action<string>? log) => Run(c, tx, record: true, log);

    /// <summary>
    /// Moves every stored setting of the database, inside <paramref name="tx"/> only, and returns what moved: each changed
    /// setting, and each member of the old Grok even when nothing stored about it changed.
    /// <paramref name="record"/>: also write the agent_changes rows (changed values only) and the notice (<see cref="AgentMoveNotice"/>,
    /// only when something moved). A value that cannot be read, or a name that is no agent, is left alone and goes to <paramref name="log"/>.
    /// <paramref name="customHere"/>: custom agents the database itself does not hold (an imported team's rows can name one of this
    /// computer), each with the Grok its users are judged by, or null when it is based on another agent.
    /// </summary>
    public static IReadOnlyList<AgentMoveItem> Run(SqliteConnection c, SqliteTransaction tx, bool record, Action<string>? log = null, TimeProvider? clock = null,
        IReadOnlyDictionary<string, GrokOrigin?>? customHere = null) =>
        new Mover(c, tx, record, log, (clock ?? TimeProvider.System).GetUtcNow(), customHere).Run();

    private sealed class Mover(SqliteConnection c, SqliteTransaction tx, bool record, Action<string>? log, DateTimeOffset now, IReadOnlyDictionary<string, GrokOrigin?>? customHere)
    {
        private readonly string _at = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        private readonly List<AgentMoveItem> _items = [];
        /// <summary>Every custom agent by name: the Grok it was based on before the move (null: another agent), and its default model after it.</summary>
        private readonly Dictionary<string, (GrokOrigin? Origin, string Default)> _custom = new(StringComparer.OrdinalIgnoreCase);
        private string _grokDefault = "";
        /// <summary>The Concierge's default agent as stored before the move: a script with no agent of its own follows it.</summary>
        private string? _conciergeAgent;

        public IReadOnlyList<AgentMoveItem> Run()
        {
            // The agents first: who uses a custom agent is judged by its old base, kept in memory here.
            foreach (var (name, origin) in customHere ?? new Dictionary<string, GrokOrigin?>()) _custom[name.Trim()] = (origin, "");
            AgentDefaults();
            CustomAgents();
            Members();
            HireLists();
            Chats();
            ConciergeDefault();
            Scripts();
            Roles();
            TeamDefaults();
            ReadyItems();
            if (_items.Count == 0) return _items;
            Log($"{_items.Count} members and settings moved");
            if (record)
                c.Exec(tx, """
                    INSERT INTO app_defaults (key, value, updated_at) VALUES ($k, $v, $t)
                    ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                    """, ("$k", AgentMoveNotice.Key), ("$v", new AgentMoveNotice(Guid.NewGuid().ToString("N"), now, _items).ToJson()), ("$t", _at));
            return _items;
        }

        private void Log(string line) => log?.Invoke(LogPrefix + line);

        /// <summary>The rule for a stored agent, with this database's custom agents; a name that is no agent is logged.</summary>
        private GrokRuling Ruling(string where, string? agent, string? model)
        {
            if (!string.IsNullOrWhiteSpace(agent) && AgentProfileStore.BuiltIn(agent) is null && !_custom.ContainsKey(agent.Trim()))
                Log($"{where}: '{agent}' is no agent here; left as it is");
            return Rule(agent, model, name => _custom.TryGetValue(name, out var p) ? p.Origin : null);
        }

        private void Item(string kind, string? team, string? name, string? fromAgent, string? toAgent, string? fromModel, string? toModel,
            IReadOnlyList<string>? removedArgs = null, bool credentialReset = false) =>
            _items.Add(new AgentMoveItem(kind, team, name, fromAgent, toAgent, fromModel, toModel, removedArgs ?? [], credentialReset));

        private void Change(string kind, string subject, string? fromAgent, string? toAgent, string? fromModel, string? toModel, string? detail = null, string? inEffect = null)
        {
            if (!record) return;
            var effective = inEffect ?? (!string.IsNullOrWhiteSpace(toModel) ? toModel
                : OriginOf(toAgent) is not null ? _grokDefault
                : toAgent is not null && _custom.TryGetValue(toAgent.Trim(), out var p) ? p.Default : "");
            AgentChangeLog.Insert(c, tx, _at, kind, subject, fromAgent, toAgent, fromModel, toModel,
                string.IsNullOrWhiteSpace(effective) ? AgentChangeLog.CliDefault : effective, new Actor(Actor.Host, null), AgentChangeLog.HowMigration, detail);
        }

        // ------------------------------------------------------------ the agents

        private void AgentDefaults()
        {
            var rows = c.Query(tx, "SELECT cli, default_model FROM agent_defaults ORDER BY cli;", r => (Cli: r.GetString(0), Model: r.GetString(1)))
                .Where(r => OriginOf(r.Cli) is not null).ToList();
            if (rows.Count == 0) return;
            // One agent can have several rows, its id spelled differently: the exact id's row wins, else the first that names a model.
            string? Set(GrokOrigin origin)
            {
                var named = rows.Where(r => OriginOf(r.Cli) == origin && !string.IsNullOrWhiteSpace(r.Model)).ToList();
                var exact = named.FirstOrDefault(r => r.Cli is AgentClis.Grok or AgentClis.GrokUnified);
                return ModelAfter(origin, exact.Model ?? named.FirstOrDefault().Model);
            }
            _grokDefault = Set(GrokOrigin.Unified) ?? Set(GrokOrigin.Old) ?? "";
            if (rows is [{ Cli: AgentClis.Grok } only] && only.Model == _grokDefault) return;
            foreach (var r in rows) c.Exec(tx, "DELETE FROM agent_defaults WHERE cli = $c;", ("$c", r.Cli));
            c.Exec(tx, "INSERT INTO agent_defaults (cli, default_model, updated_at) VALUES ($c, $m, $t);", ("$c", AgentClis.Grok), ("$m", _grokDefault), ("$t", _at));
            foreach (var r in rows)
            {
                // Two rows that both named no model say nothing new to anyone.
                if (_grokDefault.Length == 0 || (r.Model == _grokDefault && r.Cli == AgentClis.Grok)) continue;
                Item("agentDefault", null, null, r.Cli, AgentClis.Grok, r.Model, _grokDefault);
                Change(AgentChangeLog.KindAgentDefaultModel, AgentChangeLog.AgentSubject(AgentClis.Grok), r.Cli, AgentClis.Grok, r.Model, _grokDefault);
            }
        }

        private void CustomAgents()
        {
            foreach (var p in c.Query(tx, "SELECT id, name, base_cli, default_model, args_before, args_after, removed_args FROM agent_profiles WHERE custom = 1 ORDER BY name;",
                         r => (Id: r.GetInt64(0), Name: r.GetString(1), Base: r.GetString(2), Model: r.GetString(3), Before: r.GetString(4), After: r.GetString(5), Removed: r.GetString(6))))
            {
                var origin = OriginOf(p.Base);
                var model = origin is { } o ? ModelAfter(o, p.Model) ?? "" : p.Model;
                _custom[p.Name.Trim()] = (origin, model);
                if (OriginOf(p.Name) is not null) Log($"the custom agent '{p.Name}' has the name of the built-in Grok, which is the one that name runs");
                if (origin is null)
                {
                    if (AgentProfileStore.BuiltIn(p.Base) is null && !Enum.TryParse<AgentCli>(p.Base, ignoreCase: true, out _))
                        Log($"the custom agent '{p.Name}': its base '{p.Base}' is no built-in agent; left as it is");
                    continue;
                }
                var removed = new List<string>();
                var before = Arguments(p.Name, "args_before", p.Before, CleanArguments, removed);
                var after = Arguments(p.Name, "args_after", p.After, CleanArguments, removed);
                var removals = Arguments(p.Name, "removed_args", p.Removed, CleanRemovals, removed);
                var baseChanged = p.Base != AgentClis.Grok;
                if (!baseChanged && model == p.Model && removed.Count == 0) continue;
                c.Exec(tx, "UPDATE agent_profiles SET base_cli = $c, default_model = $m, args_before = $b, args_after = $a, removed_args = $r, updated_at = $t WHERE id = $i;",
                    ("$c", AgentClis.Grok), ("$m", model), ("$b", before), ("$a", after), ("$r", removals), ("$t", _at), ("$i", p.Id));
                Item("customAgent", null, p.Name, p.Base, AgentClis.Grok, p.Model, model, removed);
                var subject = AgentChangeLog.AgentSubject(p.Name);
                if (baseChanged) Change(AgentChangeLog.KindCustomAgentBase, subject, p.Base, AgentClis.Grok, null, null, inEffect: model);
                if (model != p.Model) Change(AgentChangeLog.KindAgentDefaultModel, subject, p.Name, p.Name, p.Model, model);
                if (removed.Count > 0) Change(AgentChangeLog.KindCustomAgentArgs, subject, p.Name, p.Name, model, model, "taken out: " + string.Join(" ", removed));
            }
        }

        /// <summary>A stored argument list cleaned, as JSON; the text itself when nothing goes or it is not a list.</summary>
        private string Arguments(string agent, string column, string json, Func<IReadOnlyList<string>, (IReadOnlyList<string> Kept, IReadOnlyList<string> Removed)> clean,
            List<string> removed)
        {
            try
            {
                var (kept, gone) = clean(JsonSerializer.Deserialize<string[]>(json) ?? []);
                removed.AddRange(gone);
                return gone.Count == 0 ? json : JsonSerializer.Serialize(kept);
            }
            catch (JsonException e)
            {
                Log($"the custom agent '{agent}': {column} cannot be read and is left as it is: {e.Message}");
                return json;
            }
        }

        // ------------------------------------------------------------ who uses them

        private void Members()
        {
            foreach (var m in c.Query(tx, """
                         SELECT m.id, t.name, m.name, m.role, m.kind, m.cli, s.model, s.credential
                         FROM members m LEFT JOIN teams t ON t.id = m.team_id LEFT JOIN member_settings s ON s.member_id = m.id ORDER BY m.id;
                         """,
                         r => (Id: r.GetInt64(0), Team: r.StringOrNull(1), Name: r.GetString(2), Manager: r.GetString(3) == "manager", Script: r.GetString(4) == "script",
                             Cli: r.GetString(5), Model: r.StringOrNull(6), Credential: r.StringOrNull(7))))
            {
                var to = Ruling($"member {m.Team}/{m.Name}", m.Cli, m.Model);
                if (to.Origin is null) continue;
                var (agent, model) = (to.Agent != m.Cli, to.Model != m.Model);
                var credential = m.Credential is not null && m.Credential != DefaultCredential;
                if (agent) c.Exec(tx, "UPDATE members SET cli = $c WHERE id = $i;", ("$c", to.Agent), ("$i", m.Id));
                if (model || credential)
                    c.Exec(tx, "UPDATE member_settings SET model = $m, credential = $d, updated_at = $t WHERE member_id = $i;",
                        ("$m", to.Model), ("$d", DefaultCredential), ("$t", _at), ("$i", m.Id));
                var changed = agent || model || credential;
                // A member of the old Grok runs another program from now on, so it is named even when nothing stored changed.
                if (changed || (to.Origin == GrokOrigin.Old && !m.Script))
                    Item("member", m.Team, m.Name, m.Cli, to.Agent, m.Model, to.Model, credentialReset: credential);
                if (changed)
                    Change(m.Manager ? AgentChangeLog.KindManagerAgent : AgentChangeLog.KindMemberAgent,
                        m.Manager ? AgentChangeLog.ManagerSubject(m.Team ?? "") : AgentChangeLog.MemberSubject(m.Team ?? "", m.Name),
                        m.Cli, to.Agent, m.Model, to.Model, credential ? $"sign-in choice {m.Credential} -> {DefaultCredential}" : null);
            }
        }

        private void HireLists()
        {
            foreach (var h in c.Query(tx, "SELECT h.team_id, t.name, h.role, h.agent, h.model FROM team_hire_list h LEFT JOIN teams t ON t.id = h.team_id ORDER BY h.team_id, h.position;",
                         r => (Team: r.GetInt64(0), TeamName: r.StringOrNull(1), Role: r.GetString(2), Agent: r.GetString(3), Model: r.StringOrNull(4))))
                if (Moved("hire", $"hire list {h.TeamName}/{h.Role}", h.TeamName, h.Role, AgentChangeLog.KindHireAgent, $"hire:{h.TeamName}/{h.Role}", h.Agent, h.Model) is { } to)
                    c.Exec(tx, "UPDATE team_hire_list SET agent = $a, model = $m WHERE team_id = $t AND role = $r;",
                        ("$a", to.Agent), ("$m", to.Model), ("$t", h.Team), ("$r", h.Role));
        }

        private void Roles()
        {
            foreach (var r in c.Query(tx, "SELECT id, name, agent, model FROM roles ORDER BY id;",
                         r => (Id: r.GetInt64(0), Name: r.GetString(1), Agent: r.GetString(2), Model: r.StringOrNull(3))))
                if (Moved("role", $"role {r.Name}", null, r.Name, AgentChangeLog.KindRoleAgent, $"role:{r.Name}", r.Agent, r.Model) is { } to)
                    c.Exec(tx, "UPDATE roles SET agent = $a, model = $m, updated_at = $t WHERE id = $i;", ("$a", to.Agent), ("$m", to.Model), ("$t", _at), ("$i", r.Id));
        }

        private void Chats()
        {
            // updated_at stays: it orders the chats by their last message.
            foreach (var v in c.Query(tx, "SELECT v.id, v.title, v.cli, t.name FROM concierge_conversations v LEFT JOIN teams t ON t.id = v.team_id ORDER BY v.created_at, v.id;",
                         r => (Id: r.GetString(0), Title: r.GetString(1), Cli: r.GetString(2), Team: r.StringOrNull(3))))
                if (Moved("chat", $"Concierge chat {v.Id}", v.Team, v.Title, AgentChangeLog.KindConciergeAgent, AgentChangeLog.ConciergeSubject(v.Id), v.Cli, null) is { } to)
                    c.Exec(tx, "UPDATE concierge_conversations SET cli = $c WHERE id = $i;", ("$c", to.Agent), ("$i", v.Id));
        }

        private void Scripts()
        {
            foreach (var s in c.Query(tx, "SELECT id, key, name, code_agent, code_model FROM scripts WHERE code_agent IS NOT NULL OR code_model IS NOT NULL ORDER BY id;",
                         r => (Id: r.GetInt64(0), Key: r.GetString(1), Name: r.GetString(2), Agent: r.StringOrNull(3), Model: r.StringOrNull(4))))
            {
                // No agent of its own: the model was chosen for the Concierge's default agent, and the script keeps following it.
                var follows = string.IsNullOrWhiteSpace(s.Agent);
                var to = Ruling($"script {s.Key}", follows ? _conciergeAgent : s.Agent, s.Model);
                var agent = follows ? s.Agent : to.Agent;
                if (to.Origin is null || (agent == s.Agent && to.Model == s.Model)) continue;
                c.Exec(tx, "UPDATE scripts SET code_agent = $a, code_model = $m WHERE id = $i;", ("$a", agent), ("$m", to.Model), ("$i", s.Id));
                Item("script", null, s.Name, s.Agent, agent, s.Model, to.Model);
                Change(AgentChangeLog.KindScriptAgent, $"script:{s.Key}", s.Agent, agent, s.Model, to.Model);
            }
        }

        /// <summary>The rule for one setting, noted and recorded when it changes something; null when it does not.</summary>
        private GrokRuling? Moved(string kind, string where, string? team, string? name, string changeKind, string subject, string? agent, string? model)
        {
            var to = Ruling(where, agent, model);
            if (to.Origin is null || (to.Agent == agent && to.Model == model)) return null;
            Item(kind, team, name, agent, to.Agent, model, to.Model);
            Change(changeKind, subject, agent, to.Agent, model, to.Model);
            return to;
        }

        // ------------------------------------------------------------ the saved defaults (JSON)

        private void ConciergeDefault()
        {
            if (Read(BusEngine.DefaultAgentKey, Text) is not { } agent) return; // no agent stored: whose model it is cannot be told
            _conciergeAgent = agent;
            var model = Read(BusEngine.ConciergeModelKey, Text);
            if (Moved("appDefault", BusEngine.DefaultAgentKey, null, "Concierge", AgentChangeLog.KindAppDefaultAgent, "default:concierge", agent, model) is not { } to) return;
            if (to.Agent != agent) Save(BusEngine.DefaultAgentKey, JsonValue.Create(to.Agent)!);
            if (to.Model != model) Save(BusEngine.ConciergeModelKey, JsonValue.Create(to.Model)!);
        }

        private void TeamDefaults()
        {
            if (Read(BusEngine.ManagerKey, n => n as JsonObject) is { } manager
                && MoveRow(manager, BusEngine.ManagerKey, "cli", null, _ => "New team's Manager", _ => "default:manager"))
                Save(BusEngine.ManagerKey, manager);
            Rows(BusEngine.MembersKey, "cli", null, r => $"New team's member {Value(r, "name")}", r => $"default:member/{Value(r, "name")}");
            Rows(BusEngine.HireListKey, "agent", "model", r => $"New team's hire list, {Value(r, "role")}", r => $"default:hire/{Value(r, "role")}");
        }

        private void Rows(string key, string agentField, string? modelField, Func<JsonObject, string> name, Func<JsonObject, string> subject)
        {
            if (Read(key, n => n as JsonArray) is not { } rows) return;
            var changed = false;
            foreach (var row in rows.OfType<JsonObject>()) changed |= MoveRow(row, key, agentField, modelField, name, subject);
            if (changed) Save(key, rows);
        }

        private bool MoveRow(JsonObject row, string where, string agentField, string? modelField, Func<JsonObject, string> name, Func<JsonObject, string> subject)
        {
            var (agent, model) = (Value(row, agentField), modelField is null ? null : Value(row, modelField));
            if (Moved("appDefault", where, null, name(row), AgentChangeLog.KindAppDefaultAgent, subject(row), agent, model) is not { } to) return false;
            if (to.Agent != agent) row[Field(row, agentField)] = to.Agent;
            if (to.Model != model) row[Field(row, modelField!)] = to.Model;
            return true;
        }

        /// <summary>The key's value when it is there and of the expected shape; anything else is logged and left as it is.</summary>
        private T? Read<T>(string key, Func<JsonNode, T?> shape) where T : class
        {
            if (c.ScalarString(tx, "SELECT value FROM app_defaults WHERE key = $k;", ("$k", key)) is not { } json) return null;
            try
            {
                // Duplicates are refused here: otherwise a field given twice would throw only later, when it is reached.
                if (JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) is not { } node) return null;
                if (shape(node) is { } value) return value;
                Log($"the saved default {key} is not what the app writes there; left as it is");
            }
            catch (JsonException e)
            {
                Log($"the saved default {key} cannot be read and is left as it is: {e.Message}");
            }
            return null;
        }

        private void Save(string key, JsonNode value) =>
            c.Exec(tx, "UPDATE app_defaults SET value = $v, updated_at = $t WHERE key = $k;", ("$v", value.ToJsonString()), ("$t", _at), ("$k", key));

        private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        /// <summary>The field as the row spells it: the app reads these in any letter case.</summary>
        private static string Field(JsonObject row, string name) => row.Select(p => p.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;

        private static string? Value(JsonObject row, string name) => Text(row[Field(row, name)]);

        // ------------------------------------------------------------ the checklist of an imported team

        /// <summary>
        /// The checklist looks its agent up by the item's name, so the name moves with it. It is no setting: it is neither named in
        /// the notice nor recorded.
        /// </summary>
        private void ReadyItems()
        {
            foreach (var i in c.Query(tx, "SELECT team_id, kind, name, subject, fails, fix FROM team_ready_items WHERE kind IN ('cliMissing', 'signIn');",
                         r => (Team: r.GetInt64(0), Kind: r.GetString(1), Name: r.GetString(2), Subject: r.GetString(3), Fails: r.GetString(4), Fix: r.GetString(5))))
            {
                if (OriginOf(i.Name) is null || i.Name == AgentClis.Grok) continue;
                // Only the agent's own mention: a member can have the same name.
                string Renamed(string text) => text.Replace($"the {i.Name} CLI", $"the {AgentClis.Grok} CLI", StringComparison.OrdinalIgnoreCase);
                c.Exec(tx, """
                    INSERT OR IGNORE INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at, link_entry)
                    SELECT team_id, kind, $g, subject, $f, $x, created_at, link_entry FROM team_ready_items WHERE team_id = $t AND kind = $k AND name = $n AND subject = $s;
                    DELETE FROM team_ready_items WHERE team_id = $t AND kind = $k AND name = $n AND subject = $s;
                    """, ("$g", AgentClis.Grok), ("$f", Renamed(i.Fails)), ("$x", Renamed(i.Fix)), ("$t", i.Team), ("$k", i.Kind), ("$n", i.Name), ("$s", i.Subject));
            }
        }
    }
}
