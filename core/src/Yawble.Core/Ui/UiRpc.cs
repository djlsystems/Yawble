using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Ui.Routes;

namespace Yawble.Core.Ui;

/// <summary>
/// The IPC methods of the screens. Every method name starts with one of <see cref="Prefixes"/>;
/// <see cref="RpcDispatcher"/> hands those here. Each area of the screens registers its routes (Ui/Routes): a method's
/// name, whether it reads or changes, and what answers it; a call is answered by the route of its name. Refusals come
/// back as RPC errors with the reason as the person reads it: policy refusals list every reason, one per line (code
/// "policy_refused").
/// </summary>
public sealed class UiRpc
{
    public static readonly string[] Prefixes = ["app.", "monitor.", "teams.", "members.", "bus.", "policy.", "credentials.", "hostTerminal.", "terminal.", "skills.", "triggers.", "git.", "docs.", "timeline.", "deliverables.", "goals.", "scripts.", "roles.", "stats.", "alerts.", "computer."];

    private readonly BusEngine _bus;
    private readonly RouteTable _routes = new();
    private readonly OverviewRoutes _overview;
    private readonly TeamRoutes _teams;
    private readonly DocRoutes _docs;
    private readonly ConversationRoutes _conversation;

    public UiRpc(
        BusEngine bus,
        PolicyStore policies,
        MemberLayouts layouts,
        IModelCredentials credentials,
        IHostTerminals hostTerminals,
        IInteractiveSessions interactive,
        TerminalHub terminals,
        long? machineMemoryMb = null,
        Func<string, string, bool>? stopSandbox = null,
        Skills.SkillCatalog? skills = null,
        Monitor.StepFeed? steps = null,
        Monitor.CodeEvents? codeEvents = null)
    {
        _bus = bus;
        _overview = new OverviewRoutes(bus);
        _teams = new TeamRoutes(bus, policies, layouts) { Scripts = () => Scripts };
        _docs = new DocRoutes(bus);
        _conversation = new ConversationRoutes(bus, (method, p, ct) => DispatchAsync(method, p, ct));

        _overview.Register(_routes);
        new MonitorRoutes(bus, steps, codeEvents).Register(_routes);
        _teams.Register(_routes);
        new RepoRoutes(bus).Register(_routes);
        new GitRoutes(bus, terminals).Register(_routes);
        _docs.Register(_routes);
        new MemberRoutes(bus, terminals).Register(_routes);
        _conversation.Register(_routes);
        new DeliverableRoutes(bus).Register(_routes);
        new StatsRoutes(bus).Register(_routes);
        new GoalRoutes(bus).Register(_routes);
        new PolicyRoutes(bus, policies, layouts, machineMemoryMb, () => ComputerPolicy).Register(_routes);
        new CredentialRoutes(credentials).Register(_routes);
        new TerminalRoutes(bus, policies, layouts, credentials, hostTerminals, interactive, terminals, stopSandbox).Register(_routes);
        new SkillRoutes(skills).Register(_routes);
        new TriggerRoutes(bus).Register(_routes);
        new ReleaseRoutes(bus).Register(_routes);
        new RunRoutes(bus, () => RunProcesses, () => CloudPacer).Register(_routes);
    }

    /// <summary>The organization's computer policy as an overlay (policy.view); null: none in this core.</summary>
    public Link.PolicyView? ComputerPolicy { get; set; }

    /// <summary>The Yawble Cloud call pacer (runs.cloudPace); null: not in this core.</summary>
    public Gateway.CloudPacer? CloudPacer { get; set; }

    /// <summary>The going runs' processes and memory (runs.processes); null: not followed in this core.</summary>
    public Launch.RunProcessKeeper? RunProcesses { get; set; }

    /// <summary>Every route of the screens' areas (the "scripts." methods are <see cref="ScriptsRpc"/>'s).</summary>
    internal IReadOnlyCollection<Route> Routes => _routes.All;

    /// <inheritdoc cref="OverviewRoutes.ExtraNeedsYou"/>
    public Func<int>? ExtraNeedsYou { get => _overview.ExtraNeedsYou; set => _overview.ExtraNeedsYou = value; }

    /// <inheritdoc cref="OverviewRoutes.ExtraAlerts"/>
    public Func<IEnumerable<(DateTimeOffset At, string Kind, string Title, string? Team)>>? ExtraAlerts { get => _overview.ExtraAlerts; set => _overview.ExtraAlerts = value; }

    /// <inheritdoc cref="OverviewRoutes.ExtraNotices"/>
    internal Func<IEnumerable<OverviewRoutes.Notice>>? ExtraNotices { get => _overview.ExtraNotices; set => _overview.ExtraNotices = value; }

    /// <inheritdoc cref="OverviewRoutes.PathOpener"/>
    internal Func<string, CancellationToken, Task>? PathOpener { get => _overview.PathOpener; set => _overview.PathOpener = value; }

    /// <inheritdoc cref="OverviewRoutes.ChangeEvents"/>
    public bool ChangeEvents { get => _overview.ChangeEvents; set => _overview.ChangeEvents = value; }

    /// <inheritdoc cref="TeamRoutes.Models"/>
    public Agents.MemberModels? Models { get => _teams.Models; set => _teams.Models = value; }

    /// <inheritdoc cref="TeamRoutes.HostCli"/>
    public Teams.HostCliRunner HostCli { get => _teams.HostCli; set => _teams.HostCli = value; }

    /// <inheritdoc cref="ConversationRoutes.Dispatch"/>
    public Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>? Dispatch { get => _conversation.Dispatch; set => _conversation.Dispatch = value; }

    /// <inheritdoc cref="ConversationRoutes.IsMacOS"/>
    public Func<bool> IsMacOS { get => _conversation.IsMacOS; set => _conversation.IsMacOS = value; }

    /// <inheritdoc cref="DocRoutes.DeleteDocument"/>
    internal Action<string, string>? DeleteDocument { get => _docs.DeleteDocument; set => _docs.DeleteDocument = value; }

    /// <summary>The methods here, by prefix, deliverableExtend under its contract name (also bus.deliverableExtend), and runs.processes.</summary>
    public static bool Handles(string method) => Prefixes.Any(p => method.StartsWith(p, StringComparison.Ordinal)) || method is "deliverableExtend" or RunRoutes.Processes or RunRoutes.CloudPace;

    /// <summary>Scripts, their files, versions and runs ("scripts."); null: not in this core.</summary>
    public ScriptsRpc? Scripts { get; set; }

    public Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct) => HandleAsync(method, p, ct);

    /// <summary>
    /// A call names a team by its uid in teamId and a deliverable by its identifier ("ENG-D12", "12", "deliverable 12") in
    /// deliverable; both still take the old whole number. The routes read whole numbers, so a name is turned into its number
    /// here, once, and the integers stay inside the core. A uid no team has is no_such_team; text that names no deliverable
    /// is left for the route to refuse as it always did.
    /// </summary>
    public async Task ResolveNamesAsync(JsonObject? o, CancellationToken ct)
    {
        if (o is null) return;
        // A number sent as text ("12", from a query string or a form) is the number.
        if (o["teamId"] is JsonValue digits && digits.TryGetValue<string>(out var asText)
            && long.TryParse(asText.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var whole)) o["teamId"] = whole;
        var uid = o["teamId"] is JsonValue t && t.TryGetValue<string>(out var s) ? s.Trim() : null;
        // A "#"-prefixed number is the number.
        if (uid is not null && uid.StartsWith('#') && long.TryParse(uid.AsSpan(1).Trim(), out var hashed)) { o["teamId"] = hashed; uid = null; }
        var deliverable = o["deliverable"] is JsonValue d && d.TryGetValue<string>(out var text) && Teams.Ident.Read(text) is { Kind: null or Teams.IdentKind.Deliverable } read ? read.Number : (long?)null;
        if (uid is not null)
        {
            var rows = await _bus.TeamKeysForScreenAsync(ct);
            var named = uid.TrimStart('#').Trim();
            var isGuid = Guid.TryParse(named, out var guid);
            // The uid however it is written (dashes, braces, none, any case); then the team's key or an old key, then its name when only one team has it.
            var row = rows.FirstOrDefault(k => string.Equals(k.Uid, named, StringComparison.OrdinalIgnoreCase))
                ?? (isGuid ? rows.FirstOrDefault(k => Guid.TryParse(k.Uid, out var g) && g == guid) : null)
                ?? (isGuid ? null : rows.FirstOrDefault(k => k.Key.Length > 0 && string.Equals(k.Key, named, StringComparison.OrdinalIgnoreCase))
                    ?? rows.FirstOrDefault(k => k.Aliases.Any(a => string.Equals(a, named, StringComparison.OrdinalIgnoreCase)))
                    ?? (rows.Count(k => string.Equals(k.Name, named, StringComparison.OrdinalIgnoreCase)) == 1 ? rows.First(k => string.Equals(k.Name, named, StringComparison.OrdinalIgnoreCase)) : null));
            if (row is not null) o["teamId"] = row.TeamId;
            else if (isGuid) throw new RpcException("no_such_team", $"there is no team {uid}");
        }
        if (deliverable is { } n) o["deliverable"] = n;
        if (o["deliverableId"] is JsonValue di && di.TryGetValue<string>(out var dText) && Teams.Ident.Read(dText) is { Kind: null or Teams.IdentKind.Deliverable } dRead) o["deliverableId"] = dRead.Number;
        // A message named by its identifier (ENG-M18474) in seq.
        if (o["seq"] is JsonValue q && q.TryGetValue<string>(out var seqText) && Teams.Ident.Read(seqText) is { Kind: null or Teams.IdentKind.Message } msg) o["seq"] = msg.Number;
        // A card in cardId (ENG-3), and a script, host task or bus run in runId (ENG-S7, ENG-T7, ENG-R7).
        if (o["cardId"] is JsonValue c && c.TryGetValue<string>(out var cardText) && Teams.Ident.Read(cardText) is { Kind: null or Teams.IdentKind.Card } card) o["cardId"] = card.Number;
        if (o["runId"] is JsonValue r && r.TryGetValue<string>(out var runText)
            && Teams.Ident.Read(runText) is { Kind: null or Teams.IdentKind.ScriptRun or Teams.IdentKind.HostTaskRun or Teams.IdentKind.BusRun } run) o["runId"] = run.Number;
    }

    /// <summary>
    /// Puts names in an answer for the areas that still keep numbers inside (see <see cref="Routes.Wire.Applies"/>): the team
    /// by its uid, a deliverable, card, message or run by its identifier.
    /// </summary>
    public async Task NameAnswerAsync(string method, JsonNode? answer, CancellationToken ct)
    {
        if (answer is null || !Yawble.Core.Ui.Routes.Wire.Applies(method)) return;
        Yawble.Core.Ui.Routes.Wire.Of(method, await Yawble.Core.Ui.Routes.Wire.ReadAsync(_bus, ct), answer);
    }

    private async Task<JsonNode?> HandleAsync(string method, RpcArgs p, CancellationToken ct)
    {
        if (ScriptsRpc.Handles(method))
        {
            var scripts = Scripts ?? throw new RpcException("unavailable", "scripts are not available in this core");
            await ResolveNamesAsync(p.Object, ct);
            return await scripts.DispatchAsync(method, p.Object, ct);
        }
        try
        {
            await ResolveNamesAsync(p.Object, ct);
            var route = _routes.Find(method) ?? throw new RpcException("unknown_method", $"no method named '{method}'");
            return await route.Handler(p, ct);
        }
        catch (ArgumentException e) when (method.StartsWith("skills.", StringComparison.Ordinal))
        {
            throw new RpcException("bad_skill", e.Message);
        }
        catch (ArgumentException e) when (method.StartsWith("triggers.", StringComparison.Ordinal))
        {
            throw new RpcException("bad_trigger", e.Message);
        }
        catch (BusRefusal e)
        {
            throw new RpcException(e.Code, e.Message);
        }
        catch (Teams.DocumentsException e)
        {
            throw new RpcException(e.Code, e.Message);
        }
        catch (IOException e) when (method.StartsWith("docs.", StringComparison.Ordinal))
        {
            throw new RpcException("io", e.Message);
        }
        catch (UnauthorizedAccessException e) when (method.StartsWith("docs.", StringComparison.Ordinal))
        {
            throw new RpcException("io", e.Message);
        }
        catch (PolicyException e)
        {
            throw new RpcException("policy_refused", string.Join("\n", e.Errors));
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19)
        {
            throw new RpcException("exists", "that name is already taken");
        }
    }
}
