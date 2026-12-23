using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Bus;

/// <summary>The notice of the move to the one Grok agent (<see cref="AgentMoveNotice"/>), as the bell reads and closes it.</summary>
public sealed partial class BusEngine
{
    /// <summary>The last problem logged, so a screen that polls does not write the same line again and again.</summary>
    private string? _moveNoticeProblem;

    /// <summary>
    /// The notice waiting in the bell, or null: none is stored, it was closed, or what is stored cannot be read (logged,
    /// once for the same problem). It never throws, so the overview stands whatever is stored. Read without the gate.
    /// </summary>
    public AgentMoveNotice? MoveNoticeNow()
    {
        string? problem;
        try
        {
            using var c = Db.OpenReadOnly(_store.ConnectionString);
            if (c.ScalarString("SELECT value FROM app_defaults WHERE key = $k;", ("$k", AgentMoveNotice.Key)) is not { } json) return null;
            if (AgentMoveNotice.Read(json, out problem) is { } notice) return notice;
        }
        catch (SqliteException e) { problem = e.Message; }
        if (Interlocked.Exchange(ref _moveNoticeProblem, problem) != problem)
            Log($"warning: the notice of the move to one Grok agent ({AgentMoveNotice.Key}) is not shown: {problem}");
        return null;
    }

    /// <summary>Closes the notice named <paramref name="id"/> for good; one already closed, or another id, changes nothing.</summary>
    private Task CloseAgentMoveNoticeAsync(string id, CancellationToken ct) =>
        WithGate(() =>
        {
            if (_store.AppDefault(AgentMoveNotice.Key) is { } json && AgentMoveNotice.Read(json, out _)?.Id == id)
                _store.SetAppDefault(AgentMoveNotice.Key, null);
            return true;
        }, ct);
}
