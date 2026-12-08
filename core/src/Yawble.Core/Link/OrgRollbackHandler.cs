using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Link;

/// <summary>
/// Undoes a <c>rollback</c> bundle's steps on this computer, in the bundle's order (the original steps in reverse), and
/// stops at the first that cannot be undone; the steps after it are not attempted. For each step:
/// <list type="number">
/// <item>its journal entry for (<c>rollbackOf.bundleId</c>, <c>n</c>): missing, past its 30-day window, already undone
///   or not undoable: <c>undo_unavailable</c>;</item>
/// <item>a yawble-agent task: <c>yawble-agent undo --action &lt;bundleId&gt;.&lt;n&gt;</c>, exit 0 undone, 3
///   <c>changed_since</c>, 4 (or any other failure) <c>undo_unavailable</c>;</item>
/// <item>otherwise, for a method journalled here, the state now against the after-state hash: different,
///   <c>changed_since</c>; then the bundle's declared undo (a call as any step), or else the journalled before-state put
///   back, or else the undo the step declared when it ran. None of these: <c>undo_unavailable</c>.</item>
/// </list>
/// A step undone is marked so in the journal and never undone again. All undone: <c>undone</c>; else <c>undo_failed</c>
/// with the first stop's code, <c>stepReached</c> the last step tried and <c>steps[]</c> what was undone.
/// </summary>
public sealed class OrgRollbackHandler(
    ActionDeliveryClient client, IOrgStepCalls calls, OrgUndoJournal journal, IOrgAgentSteps agent,
    IReadOnlyDictionary<string, IJournalledMethod>? journalled = null) : IOrgActionHandler
{
    /// <summary>yawble-agent undo's exit codes.</summary>
    public const int AgentUndone = 0, AgentChangedSince = 3, AgentUnavailable = 4;

    private readonly IReadOnlyDictionary<string, IJournalledMethod> _journalled = journalled ?? new Dictionary<string, IJournalledMethod>();

    private OrgActionsStore Store => client.Store;

    public async Task<OrgActionOutcome> RunAsync(OrgAction action, IOrgActionRun run, CancellationToken ct)
    {
        if (action.RollbackOfBundle is not { } of)
            return Stop(0, [], OrgActionCode.UndoUnavailable, "The undo names no action to undo", null);
        if (OrgStepRules.RollbackStepsProblem(action.Steps) is { } problem)
            return Stop(0, [], OrgActionCode.UndoUnavailable, $"Nothing was undone: {problem}", null);
        var steps = new List<OrgActionStepOutcome>();
        var reached = 0;
        for (var i = 0; i < action.Steps.Count; i++)
        {
            var step = action.Steps[i];
            var n = OrgStepRules.Int(step["n"])!.Value;
            if (!run.StepStarting(i + 1)) return new OrgActionOutcome(OrgActionStatus.UndoFailed, OrgActionCode.UndoUnavailable, 0, [], "Cancelled before it started");
            reached = i + 1;
            var (code, message) = await UndoAsync(action, of, n, step["undo"] as JsonObject, ct).ConfigureAwait(false);
            if (code is not null)
            {
                steps.Add(new OrgActionStepOutcome(n, false, code, message));
                return Stop(reached, steps, code, message!, steps.Count > 1 ? steps.Take(steps.Count - 1).Select(s => s.N).ToList() : null);
            }
            journal.MarkUndone(of, n);
            steps.Add(new OrgActionStepOutcome(n, true));
            Note($"Step {n} undone", dim: true);
        }
        return new OrgActionOutcome(OrgActionStatus.Undone, null, reached, steps, "Undone");
    }

    private OrgActionOutcome Stop(int reached, List<OrgActionStepOutcome> steps, string code, string message, List<int>? undone)
    {
        var n = steps.LastOrDefault()?.N;
        var why = code == OrgActionCode.ChangedSince ? "changed since the action ran: not undone" : $"not undone: {message}";
        var summary = n is null ? message : $"Step {n} {why}";
        if (undone is { Count: > 0 }) summary += $". {Steps(undone)} {(undone.Count == 1 ? "was" : "were")} undone";
        if (n is not null) Note($"Undo stopped at step {n}: {(code == OrgActionCode.ChangedSince ? "changed since" : message)}", dim: false);
        return new OrgActionOutcome(OrgActionStatus.UndoFailed, code, reached, steps, summary);
    }

    private static string Steps(List<int> ns) =>
        ns.Count == 1 ? $"Step {ns[0]}" : $"Steps {string.Join(", ", ns.Take(ns.Count - 1))} and {ns[^1]}";

    /// <summary>Undoes one step; (null, null) when it was undone, else the code and why.</summary>
    private async Task<(string? Code, string? Message)> UndoAsync(OrgAction action, string of, int n, JsonObject? undo, CancellationToken ct)
    {
        if (journal.Get(of, n) is not { Undoable: true } entry)
            return (OrgActionCode.UndoUnavailable, "this computer no longer has the undo data for it");
        if (entry.Agent)
        {
            var outcome = await agent.UndoAsync(OrgUndoJournal.Key(of, n), ct).ConfigureAwait(false);
            return outcome.ExitCode switch
            {
                AgentUndone => (null, null),
                AgentChangedSince => (OrgActionCode.ChangedSince, outcome.Summary),
                _ => (OrgActionCode.UndoUnavailable, outcome.Summary),
            };
        }
        var probe = _journalled.GetValueOrDefault(entry.Method);
        try
        {
            if (probe is not null && entry.AfterHash is { } after)
            {
                var now = await probe.ReadStateAsync((JsonObject)entry.Params.DeepClone(), ct).ConfigureAwait(false);
                if (OrgUndoJournal.Hash(now) != after) return (OrgActionCode.ChangedSince, "it changed after the action ran");
            }
            var declared = undo ?? (probe is not null && entry.HasBefore ? null : entry.Undo);
            if (declared is not null)
            {
                await calls.CallAsync(OrgStepRules.Text(declared["method"])!, declared["params"] as JsonObject ?? new JsonObject(),
                    action.Requester.User, OrgUndoJournal.Key(action.BundleId, n), ct).ConfigureAwait(false);
                return (null, null);
            }
            if (probe is not null && entry.HasBefore)
            {
                await probe.RestoreAsync((JsonObject)entry.Params.DeepClone(), entry.Before?.DeepClone(), ct).ConfigureAwait(false);
                return (null, null);
            }
            return (OrgActionCode.UndoUnavailable, "this computer has no way to undo it");
        }
        catch (RpcException e)
        {
            return (OrgActionCode.UndoUnavailable, $"the undo was refused ({e.Code}: {e.Message})");
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (OrgActionCode.UndoUnavailable, $"the undo failed ({e.GetType().Name})");
        }
    }

    private void Note(string text, bool dim)
    {
        lock (Store.Gate)
        {
            Store.Note(text, dim);
            Store.Save();
        }
        client.Changed?.Invoke();
    }
}
