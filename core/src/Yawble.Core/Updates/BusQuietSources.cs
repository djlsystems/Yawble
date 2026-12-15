using Yawble.Core.Bus;

namespace Yawble.Core.Updates;

/// <summary>The quiet-moment questions answered by the running app: the bus (as restart_check reads it), the Cloud Link and the chats.</summary>
public static class BusQuietSources
{
    public static QuietSources Make(BusEngine bus, Func<int> cloudViewers, Func<bool> conciergeTurn, Func<bool> scriptChatTurn) => new(
        async ct =>
        {
            // restart_check's agent runs (running, or an interactive session), and also a run waiting for its turn.
            foreach (var t in await bus.TeamsAsync(ct).ConfigureAwait(false))
                if ((await bus.AgentCardsAsync(t.Id, ct).ConfigureAwait(false)).Any(c => c.State == "running" || c.QueuePosition is not null))
                    return true;
            return false;
        },
        async ct => (await bus.HostRunsNowAsync(null, ct).ConfigureAwait(false)).Count > 0,
        () => cloudViewers() > 0,
        conciergeTurn,
        scriptChatTurn);
}
