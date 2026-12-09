using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// Terminals: a member's banner, its interactive session and its Stop; a terminal channel's output, typing and size;
/// and the host panes (a sign-in that runs on this computer outside any sandbox).
/// </summary>
internal sealed class TerminalRoutes(
    BusEngine engine,
    PolicyStore policies,
    MemberLayouts layouts,
    IModelCredentials credentials,
    IHostTerminals hostTerminals,
    IInteractiveSessions interactive,
    TerminalHub terminals,
    Func<string, string, bool>? stopSandbox) : BusRoutes(engine)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Change("hostTerminal.start", async (p, ct) => await StartHostTerminalAsync(p.Str("kind"), ct));
        routes.Read("terminal.attach", (p, ct) => terminals.Attach(Channel(p)));
        routes.Change("terminal.input", (p, ct) => new JsonObject { ["accepted"] = terminals.Input(Channel(p), Encoding.UTF8.GetBytes(p.Str("data"))) });
        routes.Change("terminal.resize", (p, ct) => Done(() => terminals.Resize(Channel(p), (int)p.Long("cols"), (int)p.Long("rows"))));
        routes.Read("terminal.banner", async (p, ct) => await BannerAsync(p.Long("memberId"), ct));
        routes.Change("terminal.openInteractive", async (p, ct) => await OpenInteractiveAsync(p.Long("memberId"), SizeOf(p), ct));
        routes.Change("terminal.stop", async (p, ct) => await StopAsync(p.Long("memberId"), ct));
    }

    private MergeResult Effective(MemberRow m, IReadOnlyList<MemberRow> everyone) =>
        policies.Effective(m.Id, layouts.For(m, everyone));

    private async Task<JsonNode?> BannerAsync(long memberId, CancellationToken ct)
    {
        // A screen's read (a member's terminal window polls it): the member, its team and its card are read without the bus gate.
        var everyone = await bus.AllMemberRowsForScreenAsync(ct);
        var member = everyone.SingleOrDefault(m => m.Id == memberId) ?? throw new RpcException("no_such_member", $"there is no member {memberId}");
        var merged = Effective(member, everyone);
        var card = (await bus.AgentCardsForScreenAsync(member.TeamId, ct)).Single(c => c.Member.Id == memberId);
        return new JsonObject
        {
            ["memberId"] = memberId,
            ["channel"] = TerminalHub.MemberChannel(memberId),
            ["title"] = PolicyBanner.Title(member, layouts.Os, merged.Policy),
            ["details"] = S(PolicyBanner.Details(member, merged.Policy)),
            ["loosened"] = S(merged.Policy.Loosened),
            ["state"] = card.State,
            ["queuePosition"] = card.QueuePosition,
            ["queueLength"] = card.QueueLength,
            // Queued only: {inUseMb, budgetMb, text} when the queue waits for memory rather than a run slot.
            ["memoryWait"] = S(card.MemoryWait),
            // Queued only: {pagedPoolMb, percentOfRam, holdPercent, text} while the kernel memory watchdog holds every start.
            ["kernelMemoryHold"] = S(card.KernelMemoryHold),
            ["runId"] = card.RunId,
            ["interactive"] = card.Interactive,
            ["lastRunState"] = card.LastRunState,
            ["lastRunReason"] = card.LastRunReason,
            ["lastRunFailureClass"] = card.LastRunFailureClass,
        };
    }

    /// <summary>The optional cols/rows of a session start, clamped like terminal.resize; null when absent.</summary>
    private static Launch.PtySize? SizeOf(RpcArgs p) =>
        p["cols"] is null || p["rows"] is null ? null
            : new Launch.PtySize((ushort)Math.Clamp(p.Long("rows"), 2, 500), (ushort)Math.Clamp(p.Long("cols"), 2, 1000));

    private async Task<JsonNode?> OpenInteractiveAsync(long memberId, Launch.PtySize? size, CancellationToken ct)
    {
        var member = await MemberAsync(memberId, ct);
        if (await bus.ActiveRunOfAsync(memberId, ct) is not null)
            throw new RpcException("running", $"{member.Name} is running a batch; the window shows it live");
        await interactive.StartAsync(member, TerminalHub.MemberChannel(memberId), ct, size);
        return terminals.Attach(TerminalHub.MemberChannel(memberId));
    }

    private async Task<JsonNode?> StopAsync(long memberId, CancellationToken ct)
    {
        // A real sandbox stops through the launcher, so the run ends "stopped" rather than interrupted.
        var member = await MemberAsync(memberId, ct);
        var stopped = stopSandbox?.Invoke(member.Team, member.Name) ?? false;
        if (!stopped) stopped = await bus.StopMemberRunAsync(memberId, ct);
        if (!stopped) stopped = await terminals.StopAsync(TerminalHub.MemberChannel(memberId));
        return new JsonObject { ["stopped"] = stopped };
    }

    private async Task<JsonNode?> StartHostTerminalAsync(string kind, CancellationToken ct)
    {
        if (kind is not (IHostTerminals.ClaudeSetupToken or IHostTerminals.GrokLogin))
            throw new RpcException("bad_kind", $"no host pane named '{kind}'");
        var channel = TerminalHub.HostChannel(kind);
        if (terminals.IsLive(channel)) throw new RpcException("busy", "that pane is already running");
        await hostTerminals.StartAsync(kind, channel, code =>
        {
            if (kind == IHostTerminals.GrokLogin) credentials.GrokLoginFinished(code);
        }, ct);
        return new JsonObject { ["channel"] = channel };
    }

    private static string Channel(RpcArgs p)
    {
        var channel = p.Str("channel");
        if (!channel.StartsWith("member:", StringComparison.Ordinal) && !channel.StartsWith("host:", StringComparison.Ordinal)
            && !channel.StartsWith(Agents.AgentTestSessions.ChannelPrefix, StringComparison.Ordinal))
            throw new RpcException("bad_params", $"no terminal channel '{channel}'");
        return channel;
    }
}
