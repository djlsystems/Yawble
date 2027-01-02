namespace Yawble.Core.Teams;

/// <summary>How a table belongs to a team (or to nobody).</summary>
public enum TeamDataGroup
{
    /// <summary>The team itself (<c>teams</c>).</summary>
    Team,
    /// <summary>Rows with a <c>team_id</c> column.</summary>
    TeamId,
    /// <summary>Rows linked through <c>member_id</c>.</summary>
    Member,
    /// <summary>Rows that hold the team's display name in a text column.</summary>
    TeamName,
    /// <summary>Rows linked through a parent row.</summary>
    Parent,
    /// <summary>The bus: one log for every team; rows link by a <c>"team/member"</c> text.</summary>
    Bus,
    /// <summary>Rows shared by the whole computer; a team's rows point at them.</summary>
    Shared,
    /// <summary>The computer and the app only; never moved.</summary>
    Computer,
}

/// <summary>A row's identity when a team moves.</summary>
public enum TeamRowKey
{
    /// <summary>The team key itself: <c>uid</c> and <c>key</c>.</summary>
    TeamKey,
    /// <summary>A number from the team's counter for that kind, shown to the person (see <see cref="TeamTable.Shown"/>).</summary>
    OwnShown,
    /// <summary>A number from the team's counter in a <c>number</c> column; never shown.</summary>
    Own,
    /// <summary>As <see cref="Own"/>, for the team's rows only; a row with no team applies to every team and has no key.</summary>
    OwnTeamRows,
    /// <summary>No column: the parent's key and the row's position under the parent.</summary>
    ParentPlusN,
    /// <summary>One row per parent, identified by the parent's key.</summary>
    ParentOneToOne,
    /// <summary>A link between a team row and a shared row, which is referred to by its own <c>uid</c>.</summary>
    ParentPlusSharedUid,
    /// <summary>The row's id is already a GUID.</summary>
    ExistingGuid,
    /// <summary>The row's own text key (a primary key that is already unique).</summary>
    OwnKey,
    /// <summary>A shared row: it gets a <c>uid</c> of its own and travels as a reference.</summary>
    SharedUid,
    /// <summary>No team row key: the table is not a team's.</summary>
    None,
}

/// <summary>What a declared column is. A column can be several things at once.</summary>
[Flags]
public enum TeamColumnRole
{
    /// <summary>A link to a team (by id or by name).</summary>
    Team = 1,
    /// <summary>A link to a member (by id or by name).</summary>
    Member = 2,
    /// <summary>A reference to a deliverable number.</summary>
    Deliverable = 4,
    /// <summary>A value that only makes sense on this computer: an absolute path, or a value sealed with this computer's key.</summary>
    Machine = 8,
    /// <summary>A secret value, or a reference to a secret.</summary>
    Secret = 16,
    /// <summary>A path-like value that is not a path on this computer (a command path, a relative path).</summary>
    Path = 32,
    /// <summary>A column whose name is declared on purpose and that links to nothing (a setting, an option).</summary>
    Other = 64,
}

/// <summary>One database table in the registry.</summary>
/// <param name="Name">The table name.</param>
/// <param name="Group">How the table belongs to a team.</param>
/// <param name="Link">The column that links a row to its team, member or parent; empty for the team itself and for shared and computer tables.</param>
/// <param name="RowKey">The row's identity.</param>
/// <param name="Parent">For <see cref="TeamDataGroup.Parent"/>: the table the <paramref name="Link"/> column points to (empty when the parent is not a table, such as a run or a deliverable).</param>
/// <param name="Shown">For <see cref="TeamRowKey.OwnShown"/>: the letter in the run identifier (empty for cards, which show only the number).</param>
/// <param name="Columns">Every other declared column that names a team, member, deliverable or path, with what it is.</param>
public sealed record TeamTable(
    string Name,
    TeamDataGroup Group,
    string Link,
    TeamRowKey RowKey,
    string Parent,
    string? Shown,
    IReadOnlyDictionary<string, TeamColumnRole> Columns)
{
    /// <summary>The columns that hold a value of this computer only.</summary>
    public IEnumerable<string> MachineColumns => Columns.Where(c => c.Value.HasFlag(TeamColumnRole.Machine)).Select(c => c.Key);

    /// <summary>The columns that hold a secret or refer to one.</summary>
    public IEnumerable<string> SecretColumns => Columns.Where(c => c.Value.HasFlag(TeamColumnRole.Secret)).Select(c => c.Key);

    /// <summary>The table's row key is a number from the team's counter in a <c>number</c> column or a shown number.</summary>
    public bool HasOwnNumber => RowKey is TeamRowKey.Own or TeamRowKey.OwnShown or TeamRowKey.OwnTeamRows;

    /// <summary>Every column the registry names for the table: the link and the other declared columns.</summary>
    public IEnumerable<string> DeclaredColumns => (Link.Length > 0 ? new[] { Link } : []).Concat(Columns.Keys).Distinct(StringComparer.Ordinal);
}

/// <summary>
/// Every database table, with its group, its link to the team, its row key and its machine and secret columns. A test
/// compares it with the migrated schema, so a new table or a new column that names a team, member, deliverable or path
/// fails until it is registered here.
/// </summary>
public static class TeamDataRegistry
{
    private const TeamColumnRole T = TeamColumnRole.Team;
    private const TeamColumnRole M = TeamColumnRole.Member;
    private const TeamColumnRole D = TeamColumnRole.Deliverable;
    private const TeamColumnRole Mc = TeamColumnRole.Machine;
    private const TeamColumnRole S = TeamColumnRole.Secret;
    private const TeamColumnRole P = TeamColumnRole.Path;
    private const TeamColumnRole O = TeamColumnRole.Other;

    private const TeamDataGroup A = TeamDataGroup.Team;
    private const TeamDataGroup B = TeamDataGroup.TeamId;
    private const TeamDataGroup C = TeamDataGroup.Member;
    private const TeamDataGroup Dn = TeamDataGroup.TeamName;
    private const TeamDataGroup E = TeamDataGroup.Parent;
    private const TeamDataGroup F = TeamDataGroup.Bus;
    private const TeamDataGroup G = TeamDataGroup.Shared;
    private const TeamDataGroup H = TeamDataGroup.Computer;

    /// <summary>The columns every <see cref="TeamDataGroup.TeamId"/> table must link through.</summary>
    public const string TeamIdColumn = "team_id";

    /// <summary>Every table, in the order of its group.</summary>
    public static IReadOnlyList<TeamTable> Tables { get; } = Build();

    private static readonly Dictionary<string, TeamTable> ByName = Tables.ToDictionary(t => t.Name, StringComparer.Ordinal);

    /// <summary>The table named <paramref name="name"/>, or null when it is not registered.</summary>
    public static TeamTable? Find(string name) => ByName.GetValueOrDefault(name);

    /// <summary>Every table of one group.</summary>
    public static IEnumerable<TeamTable> InGroup(TeamDataGroup group) => Tables.Where(t => t.Group == group);

    /// <summary>
    /// Whether a column name must be declared in the registry for the table it is in: <c>team_id</c>, <c>team</c>,
    /// <c>dispatched_team</c>, <c>dispatched_team_id</c> and <c>dispatched_deliverable</c>, any name that starts with <c>member</c> or
    /// <c>deliverable</c>, and any name that is or ends with <c>path</c>.
    /// </summary>
    public static bool MustBeDeclared(string column) =>
        column is "team_id" or "team" or "dispatched_team" or "dispatched_team_id" or "dispatched_deliverable"
        || column.StartsWith("member", StringComparison.Ordinal)
        || column.StartsWith("deliverable", StringComparison.Ordinal)
        || column.EndsWith("path", StringComparison.Ordinal);

    private static TeamTable R(string name, TeamDataGroup group, string link, TeamRowKey key, string parent = "", string? shown = null,
        params (string Column, TeamColumnRole Role)[] columns) =>
        new(name, group, link, key, parent, shown, columns.ToDictionary(c => c.Column, c => c.Role, StringComparer.Ordinal));

    private static IReadOnlyList<TeamTable> Build() =>
    [
        // A. The team itself.
        R("teams", A, "", TeamRowKey.TeamKey, columns: [("env", Mc | S)]),

        // B. Tables with team_id.
        R("members", B, "team_id", TeamRowKey.Own),
        R("team_settings", B, "team_id", TeamRowKey.ParentOneToOne, columns: [("repo_path", Mc), ("deliverable_expiry_days", O)]),
        R("team_repos", B, "team_id", TeamRowKey.Own, columns: [("path", Mc)]),
        R("team_extra_repos", B, "team_id", TeamRowKey.Own, columns: [("path", Mc), ("source", Mc)]),
        R("team_folders", B, "team_id", TeamRowKey.Own, columns: [("path", Mc)]),
        R("team_network_allows", B, "team_id", TeamRowKey.Own),
        R("team_approvals", B, "team_id", TeamRowKey.Own),
        R("team_hire_list", B, "team_id", TeamRowKey.ParentPlusSharedUid),
        R("team_repo_hosts", B, "team_id", TeamRowKey.Own),
        R("team_repo_pull_requests", B, "team_id", TeamRowKey.Own),
        R("team_sync_conflicts", B, "team_id", TeamRowKey.Own, columns: [("member", M)]),
        R("team_key_aliases", B, "team_id", TeamRowKey.OwnKey),
        R("team_counters", B, "team_id", TeamRowKey.OwnKey),
        R("number_aliases", B, "team_id", TeamRowKey.OwnKey),
        R("team_bindings", B, "team_id", TeamRowKey.OwnKey, columns: [("host_path", Mc)]),
        R("team_ready_items", B, "team_id", TeamRowKey.OwnKey),
        R("deliverable_pull_requests", B, "team_id", TeamRowKey.ParentPlusN, columns: [("deliverable", D)]),
        R("skills", B, "team_id", TeamRowKey.OwnTeamRows),
        R("skill_versions", B, "team_id", TeamRowKey.ParentPlusN, columns: [("deliverable_id", D)]),
        R("triggers", B, "team_id", TeamRowKey.Own, columns: [("member_id", M), ("watch_path", Mc)]),
        R("watches", B, "team_id", TeamRowKey.Own),
        R("host_tasks", B, "team_id", TeamRowKey.Own, columns: [("program", Mc), ("env_from_connections", S)]),
        R("host_task_runs", B, "team_id", TeamRowKey.OwnShown, shown: "T", columns: [("repo_path", Mc), ("log_path", Mc), ("deliverable", D)]),
        R("integration_teams", B, "team_id", TeamRowKey.ParentPlusSharedUid),
        R("integration_rules", B, "team_id", TeamRowKey.OwnTeamRows),
        R("integration_asks", B, "team_id", TeamRowKey.Own, columns: [("member", M), ("deliverable", D)]),
        R("integration_choices", B, "team_id", TeamRowKey.OwnTeamRows, columns: [("path", P)]),
        R("mcp_server_teams", B, "team_id", TeamRowKey.ParentPlusSharedUid),
        R("mcp_rules", B, "team_id", TeamRowKey.OwnTeamRows),
        R("mcp_choices", B, "team_id", TeamRowKey.OwnTeamRows, columns: [("path", P)]),
        R("api_teams", B, "team_id", TeamRowKey.ParentPlusSharedUid),
        R("api_rules", B, "team_id", TeamRowKey.OwnTeamRows),
        R("api_choices", B, "team_id", TeamRowKey.OwnTeamRows, columns: [("path", P)]),
        R("email_integration_teams", B, "team_id", TeamRowKey.ParentPlusSharedUid),
        R("email_send_policies", B, "team_id", TeamRowKey.Own),
        R("email_sends", B, "team_id", TeamRowKey.Own),
        R("network_asks", B, "team_id", TeamRowKey.Own, columns: [("member", M), ("member_id", M), ("deliverable", D)]),
        R("tool_asks", B, "team_id", TeamRowKey.Own, columns: [("member", M), ("deliverable", D)]),
        R("folder_asks", B, "team_id", TeamRowKey.Own, columns: [("member", M), ("member_id", M), ("path", Mc), ("deliverable", D)]),
        R("script_uses", B, "team_id", TeamRowKey.Own, columns: [("member_id", M)]),
        R("script_proposals", B, "team_id", TeamRowKey.Own),
        R("concierge_conversations", B, "team_id", TeamRowKey.ExistingGuid),
        R("backlog_item_origins", B, "team_id", TeamRowKey.ParentPlusN),
        R("backlog_text_numbers", B, "team_id", TeamRowKey.ParentPlusN),

        // C. Linked through member_id.
        R("member_clones", C, "member_id", TeamRowKey.ParentOneToOne, columns: [("path", Mc)]),
        R("member_extra_clones", C, "member_id", TeamRowKey.ParentPlusN, columns: [("path", Mc)]),
        R("member_policy", C, "member_id", TeamRowKey.ParentOneToOne, columns: [("loosen_json", Mc)]),
        R("member_settings", C, "member_id", TeamRowKey.ParentOneToOne),
        R("run_queue", C, "member_id", TeamRowKey.ParentPlusN),
        R("runs", C, "member_id", TeamRowKey.OwnShown, shown: "R", columns: [("team_id", T)]),
        R("sessions", C, "member_id", TeamRowKey.ParentPlusN),
        R("wakes", C, "member_id", TeamRowKey.ParentPlusN),

        // D. Linked by team name in a text column.
        R("board_cards", Dn, "team", TeamRowKey.OwnShown, shown: "", columns: [("team_id", T), ("member", M), ("deliverable", D)]),
        R("backlog_items", Dn, "team", TeamRowKey.None, columns: [("team_id", T), ("dispatched_team", T), ("dispatched_team_id", T), ("dispatched_deliverable", D)]),
        R("backlog_dispatches", Dn, "team", TeamRowKey.ParentPlusN, columns: [("team_id", T), ("deliverable", D)]),
        R("code_events", Dn, "team", TeamRowKey.Own, columns: [("team_id", T), ("member", M), ("deliverable_id", D)]),
        R("deliverable_teams", Dn, "team", TeamRowKey.ParentOneToOne, columns: [("team_id", T), ("deliverable", D)]),
        R("integration_calls", Dn, "team", TeamRowKey.Own, columns: [("team_id", T), ("member", M), ("deliverable", D)]),
        R("concierge_messages", Dn, "team", TeamRowKey.ParentPlusN, columns: [("team_id", T)]),
        R("concierge_watches", Dn, "team", TeamRowKey.Own, columns: [("team_id", T), ("deliverable", D)]),
        R("concierge_plans", Dn, "team", TeamRowKey.ParentPlusN, columns: [("team_id", T), ("deliverable", D)]),
        R("concierge_plan_steps", Dn, "team", TeamRowKey.ParentPlusN, columns: [("team_id", T), ("deliverable", D)]),
        R("run_records", Dn, "team", TeamRowKey.ParentOneToOne, columns: [("team_id", T), ("member", M)]),
        R("script_tells", Dn, "team", TeamRowKey.ParentPlusN, columns: [("team_id", T), ("member", M), ("deliverable", D)]),

        // E. Linked through a parent row.
        R("board_trail", E, "card_id", TeamRowKey.ParentPlusN, "board_cards"),
        R("board_card_hosts", E, "card_id", TeamRowKey.ParentPlusN, "board_cards"),
        R("board_card_retries", E, "card_id", TeamRowKey.ParentPlusN, "board_cards", columns: [("deliverable", D)]),
        R("board_timeline", E, "card_id", TeamRowKey.ParentPlusN, "board_cards", columns: [("deliverable", D), ("member", M)]),
        R("deliverable_heads", E, "id", TeamRowKey.OwnShown, shown: "D", columns: [("team_id", T)]),
        R("deliverable_expiry", E, "deliverable", TeamRowKey.ParentOneToOne, "deliverable_heads", columns: [("deliverable", D)]),
        R("deliverable_goals", E, "deliverable", TeamRowKey.ParentPlusSharedUid, "deliverable_heads", columns: [("deliverable", D)]),
        R("transcripts", E, "run_id", TeamRowKey.ParentOneToOne, "runs", columns: [("member", M), ("path", Mc)]),
        R("gateway_events", E, "run_id", TeamRowKey.ParentPlusN, "runs", columns: [("member", M)]),
        R("usage_events", E, "run_number", TeamRowKey.ParentPlusN, "runs", columns: [("member", M), ("path", P)]),
        R("run_items", E, "run_id", TeamRowKey.ParentPlusN, "runs"),
        R("folder_ask_events", E, "ask_id", TeamRowKey.ParentPlusN, "folder_asks"),
        R("tool_ask_events", E, "ask_id", TeamRowKey.ParentPlusN, "tool_asks"),
        R("integration_ask_joins", E, "ask_id", TeamRowKey.ParentPlusN, "integration_asks", columns: [("member", M), ("deliverable", D)]),
        R("host_task_approvals", E, "task_id", TeamRowKey.ParentPlusN, "host_tasks"),
        R("host_task_needs", E, "task_id", TeamRowKey.ParentOneToOne, "host_tasks"),
        R("script_runs", E, "use_id", TeamRowKey.OwnShown, "script_uses", "S", columns: [("team_id", T)]),
        R("script_saved", E, "use_id", TeamRowKey.ParentPlusN, "script_uses"),
        R("script_reports", E, "use_id", TeamRowKey.ParentPlusN, "script_uses"),

        // F. The bus.
        R("messages", F, "source", TeamRowKey.OwnShown, shown: "M", columns: [("team_id", T)]),
        R("subscriptions", F, "subscriber", TeamRowKey.ParentOneToOne),
        R("cursors", F, "subscriber", TeamRowKey.ParentOneToOne),
        R("pending_deliveries", F, "subscriber", TeamRowKey.ParentPlusN),

        // G. Shared by the whole computer.
        R("integrations", G, "", TeamRowKey.SharedUid, columns: [("path", Mc)]),
        R("integration_commands", G, "", TeamRowKey.SharedUid, columns: [("path", P), ("parent_path", P)]),
        R("integration_discovery", G, "", TeamRowKey.SharedUid),
        R("mcp_servers", G, "", TeamRowKey.SharedUid),
        R("mcp_commands", G, "", TeamRowKey.SharedUid, columns: [("path", P)]),
        R("apis", G, "", TeamRowKey.SharedUid),
        R("api_commands", G, "", TeamRowKey.SharedUid, columns: [("path", P)]),
        R("connections", G, "", TeamRowKey.SharedUid, columns: [("store_key", S)]),
        R("email_integrations", G, "", TeamRowKey.SharedUid),
        R("scripts", G, "", TeamRowKey.SharedUid),
        R("script_breakpoints", G, "", TeamRowKey.SharedUid, columns: [("path", P)]),
        R("script_code_messages", G, "", TeamRowKey.SharedUid),
        R("script_explanations", G, "", TeamRowKey.SharedUid),
        R("roles", G, "", TeamRowKey.SharedUid),
        R("goals", G, "", TeamRowKey.SharedUid),

        // H. The computer and the app only.
        R("app_meta", H, "", TeamRowKey.None),
        R("app_defaults", H, "", TeamRowKey.None),
        R("agent_defaults", H, "", TeamRowKey.None),
        R("agent_profiles", H, "", TeamRowKey.None),
        R("agent_changes", H, "", TeamRowKey.None),
        R("audit_log", H, "", TeamRowKey.None),
        R("companion_clients", H, "", TeamRowKey.None),
        R("concierge_notes", H, "", TeamRowKey.None),
        R("concierge_notes_versions", H, "", TeamRowKey.None),
        R("credential_settings", H, "", TeamRowKey.None),
        R("policy_global", H, "", TeamRowKey.None),
        R("board_cursor", H, "", TeamRowKey.None),
        R("kill_switch_hold", H, "", TeamRowKey.None),
        // What a team move made on this computer, by move; it outlives the team row and is never carried.
        R("move_created", H, "", TeamRowKey.None),
        // The name a team's scripts use for a renamed API or mailbox; not carried (an entry is exported under its alias).
        R("integration_aliases", H, "", TeamRowKey.None, columns: [("team_id", T)]),
        // What a deliverable will need from the person; not carried (its request ids and cards are this computer's).
        R("person_needs", H, "", TeamRowKey.None, columns: [("team_id", T), ("deliverable", D)]),
        R("schema_migrations", H, "", TeamRowKey.None),
    ];
}
