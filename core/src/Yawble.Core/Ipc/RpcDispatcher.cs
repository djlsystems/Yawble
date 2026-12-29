using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Yawble.Core.Guardrail;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Ipc;

/// <summary>The methods the shell may call: the core's identity, the sandbox's backend probe, and every screen's methods.</summary>
public sealed class RpcDispatcher(
    ISandboxPlatformInfo sandbox,
    Func<IReadOnlyList<string>> appliedMigrations,
    RunRegistry? runs = null,
    GuardrailService? guardrail = null,
    Ui.UiRpc? ui = null,
    IReadOnlyList<HostCheck>? hostChecks = null,
    Func<CancellationToken, Task<Scheduling.SchedulerSnapshot>>? scheduler = null,
    Func<string, string, CancellationToken, Task<bool>>? stopQueued = null,
    Agents.ICliDetector? agents = null,
    Agents.AgentTestSessions? agentTests = null,
    Link.CloudLink? link = null,
    Concierge.ConciergeService? concierge = null,
    Board.BoardService? board = null,
    Provenance.AuditLog? audit = null,
    Integrations.IntegrationService? integrations = null,
    Storage.BackupRpc? backups = null,
    Ops.DoctorRpc? doctor = null,
    Agents.Profiles.AgentProfileRpc? agentProfiles = null,
    Agents.AgentInfoRpc? agentInfo = null,
    Companion.CompanionRpc? companion = null,
    Code.CodeBrowserRpc? code = null,
    Teams.GitRpc? git = null,
    Logs.LogRpc? logs = null,
    Updates.UpdateRpc? updates = null,
    Integrations.NetworkAskService? networkAsks = null,
    Integrations.ToolAskService? toolAsks = null,
    Yawble.Core.Link.OrgSummaryService? orgSummary = null,
    Integrations.FolderAskService? folderAsks = null,
    Uploads.UploadRpc? uploads = null,
    Ops.KernelMemoryRpc? kernelMemory = null)
{
    /// <summary>
    /// A call as the person (or a cloud viewer) made it: run as <paramref name="actor"/>, so whatever it records carries
    /// who and how, and written to the audit log when it changes something.
    /// </summary>
    public async Task<JsonNode?> DispatchAsAsync(Provenance.Actor actor, string method, JsonObject? parameters, CancellationToken ct)
    {
        using var acting = Provenance.Actor.Use(actor);
        try
        {
            return await RunAsync(actor, method, parameters, ct).ConfigureAwait(false);
        }
        finally
        {
            // Whatever the call's end: one that fails half way may have changed something too.
            if (Changed is not null && !Provenance.AuditLog.IsReadOnly(method, parameters)) Changed();
        }
    }

    /// <summary>
    /// Called when a call that changes something ends (one the audit log records; never a read, so never a screen's
    /// poll): the core tells the screens to read again. It answers at once.
    /// </summary>
    public Action? Changed { get; set; }

    /// <summary>The machine's name; a test replaces it so it never runs the real hostname lookup.</summary>
    public Func<string> MachineName { get; set; } = () => Environment.MachineName;

    private async Task<JsonNode?> RunAsync(Provenance.Actor actor, string method, JsonObject? parameters, CancellationToken ct)
    {
        string? names = null;
        try
        {
            // A file or long text sent in pieces is put into the call here, so the call runs and is recorded as if
            // it had carried the content itself.
            uploads?.Resolve(actor, method, parameters);
            // A team named by its uid in teamId, or a deliverable by its identifier, becomes the number every route reads,
            // for every area's methods alike.
            if (ui is not null && parameters is not null) await ui.ResolveNamesAsync(parameters, ct).ConfigureAwait(false);
            // The names the call's ids stand for, read after the ids are numbers and before it runs: a delete removes what it names.
            names = audit?.Names(method, parameters);
            var result = await DispatchAsync(method, parameters, ct).ConfigureAwait(false);
            audit?.Record(actor, method, parameters, Provenance.AuditLog.Done(method, result), names);
            return result;
        }
        catch (RpcException e)
        {
            audit?.Record(actor, method, parameters, $"refused: {e.Code}: {e.Message}", names);
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            audit?.Record(actor, method, parameters, $"failed: {e.GetType().Name}", names);
            throw;
        }
    }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>
    /// Runs a call. What the areas of integrations, host tasks, triggers, scripts, the board and the backlog answer names a team
    /// by its uid and a deliverable, card, message or run by its identifier, never by the integer the database keeps.
    /// </summary>
    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        var result = await RouteAsync(method, parameters, ct).ConfigureAwait(false);
        if (ui is not null && result is not null) await ui.NameAnswerAsync(method, result, ct).ConfigureAwait(false);
        return result;
    }

    private Task<JsonNode?> RouteAsync(string method, JsonObject? parameters, CancellationToken ct) =>
        method switch
        {
            "core.getInfo" => Task.FromResult(GetInfo()),
            // Settings > System > About: this build's version, and the cloud's when the Cloud Link is connected.
            "app.version" => Task.FromResult(AppVersion()),
            "sandbox.getAvailableBackends" => Task.FromResult(Serialize(sandbox.GetAvailableBackends())),
            "sandbox.getPlatformSupport" => Task.FromResult(Serialize(sandbox.GetPlatformSupport())),
            // Global running / limit, the queue with "Queued · position N of M", per-team counts.
            "scheduler.getState" when scheduler is not null => SchedulerState(ct),
            // The in-app guardrail check (GuardrailService documents the shape). Starts, then the window polls.
            "guardrail.start" => Task.FromResult<JsonNode?>(Guardrail().Start(parameters)),
            "guardrail.get" => Task.FromResult<JsonNode?>(Guardrail().Get(parameters)),
            "guardrail.stop" => StopGuardrailAsync(parameters),
            // The Agents dialog: every supported CLI as installed on this host right now (no cache), and its Test.
            "agents.detect" => DetectAgentsAsync(ct),
            "agents.notOffered" => NotOfferedAgentsAsync(parameters, ct),
            "agents.test" => TestAgentAsync(parameters, ct),
            "agents.stopTest" => StopAgentTestAsync(parameters),
            "agents.testSessions" => AgentTestSessionsList(),
            "runs.list" => Task.FromResult(ListRuns()),
            // The Cloud Link (optional, generic): attach this instance to an organization by request (a code, then an Org
            // Admin's approval on the site). link. is refused remotely.
            "link.status" => Task.FromResult<JsonNode?>(Link().Status()),
            "link.pair" => PairAsync(parameters, ct),
            // Cancels a request that is starting or awaiting approval.
            "link.cancel" => CancelPairingAsync(ct),
            "link.forget" => ForgetAsync(ct),
            // Clears how the last request ended, once the person read it: the app's own window only.
            "link.dismissEnded" => Task.FromResult<JsonNode?>(WindowOnly(() => Then(() => Link().DismissEnded()))),
            // Settings > Cloud Link: the allowances ({ yawbleAgent, teamMoves, teamMovesLinks: true | false }). The app's own window only:
            // teamMovesLinks confirms words, which only the person who reads them there can do.
            "link.setAllows" => Task.FromResult<JsonNode?>(WindowOnly(() => Then(() => Link().SetAllows(parameters)))),
            // Signed calls (Link/DeviceKeys.cs): the enrolled devices, the requests waiting, and the mode. The window's
            // alone: link. is refused remotely, and the Concierge, a companion or an agent is refused here.
            "link.devices" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Devices.ToJson())),
            "link.approveDevice" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Devices.Approve(parameters))),
            "link.denyDevice" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Devices.Deny(parameters))),
            // Allowing a browser after all, within 10 minutes of denying it.
            "link.allowDeniedDevice" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Devices.AllowDenied(parameters))),
            "link.answerYuriRequest" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Devices.AnswerYuri(parameters))),
            "link.removeDevice" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Devices.Remove(parameters))),
            "link.setDeviceAccess" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Devices.SetAccess(parameters))),
            "link.setSigning" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Devices.SetSigning(parameters))),
            // Org Admin browser keys: the window's alone. This core keeps no admin keys yet, so each answers unavailable.
            "link.trustAttachedAdminKey" or "link.dismissAttachedAdminKey" or "link.trustAdminKey" or "link.removeAdminKey"
                or "link.trustAdminKeyAgain" or "link.setCloudApprovals" or "link.dismissAdminNotice"
                => Task.FromResult<JsonNode?>(WindowOnly(() => throw new RpcException("unavailable", "this computer does not keep Org Admin browser keys yet"))),
            // Org actions (Link/ActionDeliveryClient.cs): the org key this computer trusts, a re-pin's answer, the notice's
            // OK, "Actions from my organization" and an Ask me first's answer. The window's alone, as the devices.
            "link.orgActions" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().Actions.ToJson())),
            "link.trustActionKey" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().TrustActionKey(parameters))),
            "link.dismissActionKey" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().DismissActionKey())),
            "link.setOrgActions" => Task.FromResult<JsonNode?>(WindowOnly(() => Link().SetOrgActions(parameters))),
            "link.answerOrgAction" => AnswerOrgActionAsync(parameters),
            "runs.stop" => StopRunAsync(parameters, ct),
            // Settings > Network: the built-in certificate-check (OCSP/CRL) hosts every run reaches over plain http, read-only
            // (Gateway/CertCheckHosts.cs). Before the network asks, which take every other network. method.
            "network.certCheckHosts" => Task.FromResult<JsonNode?>(Yawble.Core.Gateway.CertCheckHosts.ToJson()),
            // A file on its way in, in pieces (Uploads/UploadRpc.cs).
            _ when uploads is not null && Uploads.UploadRpc.Handles(method) => uploads.DispatchAsync(method, parameters, ct),
            // The cloud org dashboard's summary of this computer, and its live changes (Link/OrgSummaryService.cs).
            _ when orgSummary is not null && Yawble.Core.Link.OrgSummaryService.Handles(method) => orgSummary.DispatchAsync(method, parameters, ct),
            // The git on this computer: the check, and installing or updating it (Teams/GitRpc.cs).
            _ when git is not null && Teams.GitRpc.Handles(method) => git.DispatchAsync(method, parameters, ct),
            // The Logs dialog: every log, its entries, pruning and retention (Logs/LogRpc.cs).
            _ when logs is not null && Logs.LogRpc.Handles(method) => logs.DispatchAsync(method, parameters, ct),
            // Updates to the app itself (Updates/UpdateRpc.cs).
            _ when updates is not null && Updates.UpdateRpc.Handles(method) => updates.DispatchAsync(method, parameters, ct),
            // The read-only code browser of members' clones (Code/CodeBrowserRpc.cs).
            _ when code is not null && Yawble.CodeBrowser.CodeBrowserService.Handles(method) => code.DispatchAsync(method, parameters, ct),
            // The screens' methods (teams, members, policy, credentials, terminals).
            // Backups: list, back up now, restore (the person's window only).
            _ when backups is not null && Storage.BackupRpc.Handles(method) => backups.DispatchAsync(method, parameters, ct),
            // yawble-companion (Companion/CompanionRpc.cs): pairings, approvals and revocations, the window on this computer only.
            _ when companion is not null && Companion.CompanionRpc.Handles(method) => companion.DispatchAsync(method, parameters, ct),
            // The Board: cards in four lanes and the backlog (Board/BoardService.cs). Before the screens: timeline.get is
            // the Board's, though timeline. is a screen prefix (UiRpc.Prefixes).
            _ when board is not null && Board.BoardService.Handles(method) => board.DispatchAsync(method, parameters, ct),
            _ when ui is not null && Ui.UiRpc.Handles(method) => ui.DispatchAsync(method, parameters, ct),
            // The Concierge: the person's chats with an agent that knows every team (Concierge/ConciergeService.cs).
            _ when concierge is not null && Concierge.ConciergeService.Handles(method) => concierge.DispatchAsync(method, parameters, ct),
        // Custom agents and the agent/model change history (local only: not in RemoteAccess).
        _ when agentProfiles is not null && Agents.Profiles.AgentProfileRpc.Handles(method) => agentProfiles.DispatchAsync(method, parameters, ct),
            // Host tasks: the person's definitions, approvals and runs; refused for any actor but the window or a cloud viewer.
            _ when integrations?.HostTasks is not null && Tasks.HostTaskRpc.Handles(method) => integrations.HostTasks.DispatchAsync(method, parameters, ct),
            // Network asks: hosts agents were refused, and the person's four answers (Integrations/NetworkAsks.cs).
            _ when networkAsks is not null && Integrations.NetworkAskService.Handles(method) => networkAsks.DispatchAsync(method, parameters, ct),
            // Host tool asks: tools from the app's catalog agents asked for; Install runs winget for the person at the window (Integrations/ToolAsks.cs).
            _ when toolAsks is not null && Integrations.ToolAskService.Handles(method) => toolAsks.DispatchAsync(method, parameters, ct),
            // Folder asks: folders agents asked to read or write; the person's answer writes the loosen block (Integrations/FolderAsks.cs).
            _ when folderAsks is not null && Integrations.FolderAskService.Handles(method) => folderAsks.DispatchAsync(method, parameters, ct),
            // Integrations: the person's CLIs, their rules, and the calls waiting for approval.
            _ when integrations is not null && Integrations.IntegrationService.Handles(method) => integrations.DispatchAsync(method, parameters, ct),
            // The doctor: health checks and their fixes (Ops/DoctorRpc.cs). Not offered over the Cloud Link.
            // Command line, default model, run records, versions and updates (Agents/AgentInfoRpc.cs).
            _ when agentInfo is not null && Agents.AgentInfoRpc.Handles(method) => agentInfo.DispatchAsync(method, parameters, ct),
            _ when doctor is not null && Ops.DoctorRpc.Handles(method) => doctor.DispatchAsync(method, parameters, ct),
            // The kernel memory watchdog: its status, and Run anyway through a hold (Ops/KernelMemoryRpc.cs).
            _ when kernelMemory is not null && Ops.KernelMemoryRpc.Handles(method) => kernelMemory.DispatchAsync(method, parameters, ct),
            _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
        };

    private Link.CloudLink Link() =>
        link ?? throw new RpcException("unavailable", "the Cloud Link is not wired in this core");

    private async Task<JsonNode?> PairAsync(JsonObject? p, CancellationToken ct) =>
        await Link().StartPairingAsync(p?["url"]?.GetValue<string>(), ct);

    private async Task<JsonNode?> CancelPairingAsync(CancellationToken ct)
    {
        await Link().CancelPairingAsync(ct);
        return Link().Status();
    }

    /// <summary>A device-key call (and the like): the app's own window only (approving a device is the person's at the computer).</summary>
    private static JsonNode? WindowOnly(Func<JsonNode?> call)
    {
        if (Provenance.Actor.Current is { } actor && actor.Via != Provenance.Actor.App)
            throw new RpcException("person_only", "this is done in the app's own window on this computer");
        return call();
    }

    private async Task<JsonNode?> AnswerOrgActionAsync(JsonObject? p)
    {
        WindowOnly(() => null);
        return await Link().AnswerOrgActionAsync(p);
    }

    private async Task<JsonNode?> ForgetAsync(CancellationToken ct)
    {
        await Link().ForgetAsync(ct);
        return Link().Status();
    }

    private JsonNode? Then(Action action)
    {
        action();
        return Link().Status();
    }

    private GuardrailService Guardrail() =>
        guardrail ?? throw new RpcException("unavailable", "the guardrail check is not wired in this core");

    private async Task<JsonNode?> StopGuardrailAsync(JsonObject? parameters) => await Guardrail().StopAsync(parameters);

    /// <summary>app.version: { version, commit, dirty, released, cloudVersion } (cloudVersion null when not known).</summary>
    private JsonNode? AppVersion() => new JsonObject
    {
        ["version"] = CoreInfo.Version,
        ["commit"] = CoreInfo.Commit,
        ["dirty"] = CoreInfo.Dirty,
        ["released"] = CoreInfo.Released,
        ["cloudVersion"] = link?.CloudVersion,
    };

    private JsonNode? GetInfo() => new JsonObject
    {
        ["product"] = CoreInfo.ProductName,
        ["version"] = CoreInfo.Version,
        ["platform"] = CoreInfo.Platform,
        ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        ["dotnet"] = Environment.Version.ToString(),
        ["pid"] = Environment.ProcessId,
        // This computer's name: always its machine name, which is also what the cloud shows after each connect.
        ["computerName"] = MachineName(),
        ["sandbox"] = new JsonObject
        {
            ["sdkVersion"] = sandbox.SdkVersion,
            ["nativeVersion"] = sandbox.NativeVersion,
            ["requestContract"] = SandboxPin.RequestContract,
            ["telemetryEnabled"] = SandboxPin.TelemetryEnabled,
            // What the sandbox sends whatever telemetryEnabled says (its four Required Windows events), in words.
            ["sends"] = SandboxTelemetry.Summary,
            ["requiredTelemetryEvents"] = new JsonArray(SandboxTelemetry.RequiredEvents.Select(e => (JsonNode?)e).ToArray()),
            // Windows only: the bundled executor the core runs under ConPTY.
            ["wxcExec"] = OperatingSystem.IsWindows() ? WxcExec() : null,
        },
        ["schema"] = new JsonArray(appliedMigrations().Select(m => (JsonNode?)m).ToArray()),
        // The startup probe: what this host still needs before an agent can start (Linux: AppArmor, bwrap).
        ["hostChecks"] = Serialize(hostChecks ?? []),
    };

    // The launcher: the live sandboxes, and the card's Stop (ends the member's whole sandbox tree).
    /// <summary>runs.list. A cloud viewer is not shown an agent's Terminal / Test session (team _agent-test): it stays in the window.</summary>
    private JsonNode? ListRuns() => new JsonArray((runs?.All() ?? [])
        .Where(r => Provenance.Actor.Current?.Via != Provenance.Actor.Cloud || r.Team != Agents.AgentTestSessions.Team)
        .Select(r => (JsonNode?)new JsonObject
    {
        ["runKey"] = r.RunKey,
        ["busRunId"] = r.BusRunId,
        ["team"] = r.Team,
        ["member"] = r.Member,
        ["kind"] = r.Kind == RunKind.Headless ? "headless" : "interactive",
        ["sandboxPid"] = r.SandboxPid,
    }).ToArray());

    /// <summary>
    /// The card's Stop. A live sandbox (headless or interactive) is ended through the launcher, whose run ends
    /// "stopped" and gives its slot back; with none live, the bus withdraws the member's interactive session that is
    /// still waiting for a slot. Queued instructions stay queued: Stop ends a sandbox, it does not drop work.
    /// </summary>
    private async Task<JsonNode?> StopRunAsync(RpcArgs p, CancellationToken ct)
    {
        var team = p.Str("team");
        var member = p.Str("member");
        var stopped = runs?.Stop(team, member) ?? false;
        if (!stopped && stopQueued is not null) stopped = await stopQueued(team, member, ct);
        return new JsonObject { ["stopped"] = stopped };
    }

    private static JsonNode WxcExec()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "wxc-exec.exe");
        return new JsonObject { ["path"] = path, ["present"] = File.Exists(path) };
    }

    /// <summary>What the Agents dialog shows: every agent that is offered. A not-offered one that still runs where it is set is found by the core's own detection.</summary>
    private async Task<JsonNode?> DetectAgentsAsync(CancellationToken ct) =>
        Serialize((await (agents ?? throw new RpcException("unavailable", "CLI detection is not wired in this core")).DetectAllAsync(ct))
            .Where(d => AgentClis.IsOffered(d.CliId)).ToList());

    /// <summary>
    /// agents.notOffered {detect?} -> [{cli, name, notice, switchTo: {cli, name}, chooseAgent, detected?}]: the built-ins Yawble does not
    /// offer, each with the words to show and the agent to switch to. chooseAgent true: the person chooses any other agent, and
    /// switchTo is not to be shown. detected (the detection of that CLI here) only with detect: true, and never for an agent that
    /// does not run where it is set either: that one is not looked for.
    /// </summary>
    private async Task<JsonNode?> NotOfferedAgentsAsync(JsonObject? p, CancellationToken ct)
    {
        var detect = p?["detect"] switch
        {
            null => false,
            JsonValue v when v.TryGetValue<bool>(out var b) => b,
            _ => throw new RpcException("bad_params", "detect must be true or false"),
        };
        var found = detect ? await (agents ?? throw new RpcException("unavailable", "CLI detection is not wired in this core")).DetectAllAsync(ct) : [];
        var rows = new JsonArray();
        foreach (var agent in AgentClis.NotOfferedAgents)
        {
            var row = new JsonObject
            {
                ["cli"] = agent.Cli,
                ["name"] = AgentClis.Parse(agent.Cli).DisplayName(),
                ["notice"] = agent.Notice,
                ["switchTo"] = new JsonObject { ["cli"] = agent.SwitchTo, ["name"] = AgentClis.Parse(agent.SwitchTo).DisplayName() },
                ["chooseAgent"] = agent.ChooseAgent,
            };
            if (detect && agent.StillRuns && found.FirstOrDefault(d => string.Equals(d.CliId, agent.Cli, StringComparison.OrdinalIgnoreCase)) is { } d) row["detected"] = Serialize(d);
            rows.Add(row);
        }
        return rows;
    }

    private Agents.AgentTestSessions AgentTests() =>
        agentTests ?? throw new RpcException("unavailable", "the agent test is not wired in this core");

    private static string Cli(RpcArgs p) => p.Filled("cli");

    /// <summary>
    /// agents.test {cli, agent?, model?, diagnostic}: the CLI's (or the custom agent's) interactive session, from the person's
    /// window only. model: the session's model (empty or left out: the agent's default).
    /// </summary>
    private async Task<JsonNode?> TestAgentAsync(JsonObject? p, CancellationToken ct)
    {
        WindowOnly();
        var agent = p?["agent"] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => throw new RpcException("bad_params", "agent must be a custom agent's name"),
        };
        var diagnostic = p?["diagnostic"] switch
        {
            null => false,
            JsonValue v when v.TryGetValue<bool>(out var b) => b,
            _ => throw new RpcException("bad_params", "diagnostic must be true or false"),
        };
        var model = p?["model"] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => throw new RpcException("bad_params", "model must be a model name"),
        };
        return await AgentTests().StartAsync(Cli(p), agent, model, diagnostic, ct);
    }

    private async Task<JsonNode?> StopAgentTestAsync(JsonObject? p)
    {
        WindowOnly();
        var runId = p?["runId"] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) && s.Length > 0 => s,
            _ => throw new RpcException("bad_params", "runId must be the run agents.test answered"),
        };
        // Through AgentTestSessions.StopAsync: it waits for the run to finish (the CLI is free again when this answers).
        return new JsonObject { ["stopped"] = await AgentTests().StopAsync(Cli(p), runId) };
    }

    /// <summary>agents.testSessions: the live Terminal / Test sessions [{cli, agent, kind, startedAt}], for the window only.</summary>
    private Task<JsonNode?> AgentTestSessionsList()
    {
        WindowOnly();
        return Task.FromResult<JsonNode?>(AgentTests().Sessions());
    }

    /// <summary>
    /// An agent's terminal is a session on this computer the person watches and types into: the window, or a Cloud Link viewer
    /// with full access.
    /// </summary>
    private static void WindowOnly()
    {
        if (!Yawble.Core.Link.RemoteAccess.Permits(Provenance.Actor.Current))
            throw new RpcException("forbidden", Provenance.Actor.Current is { Via: Provenance.Actor.Cloud }
                ? Yawble.Core.Link.RemoteAccess.ReadOnlyRefusal : "an agent's terminal is opened in the app's window on this computer");
    }

    private async Task<JsonNode?> SchedulerState(CancellationToken ct) => Serialize(await scheduler!(ct));

    private static JsonNode? Serialize<T>(T value) => JsonSerializer.SerializeToNode(value, Json);
}
