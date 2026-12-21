using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Link;

/// <summary>
/// How an org action's step reaches this computer's methods: as a call from the cloud by the bundle's requester with
/// full access, checked by the same rules as the remote view's calls (<see cref="RemoteAccess"/>, the groups the person
/// allows), recorded in the Cloud Link audit log, and run through the window's dispatcher. A refusal or a failed call
/// throws <see cref="RpcException"/>.
/// </summary>
public interface IOrgStepCalls
{
    Task<JsonNode?> CallAsync(string method, JsonObject parameters, string user, string actionId, CancellationToken ct);
}

/// <summary>
/// Runs a <c>run</c> bundle's steps in order, one at a time, and stops at the first that fails. Before each step: the
/// rules the step must keep (<see cref="OrgStepRules"/>; a step that breaks one runs nothing and fails the bundle as
/// <c>step_failed</c>), then <see cref="IOrgActionRun.StepStarting"/>. A step is a call through
/// <see cref="IOrgStepCalls"/>, or for <c>agent.run</c> a yawble-agent task (<see cref="IOrgAgentSteps"/>). For a method
/// journalled here (<see cref="IJournalledMethod"/>) the state before is kept and the state after hashed. Every step that
/// ran goes into the <see cref="OrgUndoJournal"/> for 30 days; the result says which can be undone (a declared undo, a
/// method journalled here, or a yawble-agent task; never <c>terminal.run</c>) and <c>undoUntil</c>, the earliest end of
/// their windows. Each step adds an Activity line with its output (kept on this computer); there is no local Undo for
/// org actions: undo is the organization's rollback.
/// </summary>
public sealed class OrgRunHandler(
    ActionDeliveryClient client, IOrgStepCalls calls, OrgUndoJournal journal, IOrgAgentSteps agent,
    IReadOnlyDictionary<string, IJournalledMethod>? journalled = null) : IOrgActionHandler
{
    /// <summary>The longest output an Activity line keeps for a step.</summary>
    public const int MaxDetail = 16_000;

    public const string BadStepCode = "bad_step", AgentFailedCode = "agent_failed";

    private readonly IReadOnlyDictionary<string, IJournalledMethod> _journalled = journalled ?? new Dictionary<string, IJournalledMethod>();

    private OrgActionsStore Store => client.Store;

    public async Task<OrgActionOutcome> RunAsync(OrgAction action, IOrgActionRun run, CancellationToken ct)
    {
        // A step still in flight at a detach is not journalled after it.
        var epoch = journal.Epoch;
        var steps = new List<OrgActionStepOutcome>();
        DateTimeOffset? until = null;
        var reached = 0;
        for (var i = 0; i < action.Steps.Count; i++)
        {
            var step = action.Steps[i];
            var n = OrgStepRules.Int(step["n"]) ?? i + 1;
            if (OrgStepRules.RunStepProblem(step, i + 1) is { } problem)
            {
                var why = $"This step was not run: {problem}";
                steps.Add(new OrgActionStepOutcome(n, false, BadStepCode, why));
                Note($"Step {n} was not run: {problem}", dim: false);
                return Failed(reached, steps, $"Step {n} failed: {why}", until);
            }
            if (!run.StepStarting(n)) return OrgActionOutcome.Failed(0, [], "Cancelled before it started");
            reached = n;
            var method = OrgStepRules.Text(step["method"])!;
            var parameters = (JsonObject)step["params"]!;
            var summary = OrgStepRules.Text(step["summary"])!.Trim();
            var undo = step["undo"] as JsonObject;
            var (ok, code, message, output, entry) = method == OrgUndoMethods.AgentTask
                ? await AgentStepAsync(action, n, parameters, ct).ConfigureAwait(false)
                : await CallStepAsync(action, n, method, parameters, ct).ConfigureAwait(false);
            if (!ok)
            {
                steps.Add(new OrgActionStepOutcome(n, false, code, message));
                Note($"Step {n} ({Short(summary)}) failed: {message}", dim: false, Detail(output));
                return Failed(reached, steps, $"Step {n} failed: {message}", until);
            }
            entry!.Undo = undo is null ? null : (JsonObject)undo.DeepClone();
            entry.Undoable = OrgUndoMethods.Undoable(method, undo is not null, entry.Agent || entry.HasBefore);
            journal.Add(entry, epoch);
            if (entry.Undoable && (until is null || entry.Until < until)) until = entry.Until;
            steps.Add(new OrgActionStepOutcome(n, true, Undoable: entry.Undoable));
            Note($"Step {n} ({Short(summary)}): done{(entry.Undoable ? "" : " (cannot be undone)")}", dim: true, Detail(output));
        }
        // No date in the words: the line's undoUntil is the instant, shown in the viewer's zone.
        Note(until is not null ? UndoAvailable : "Cannot be undone", dim: true, undoUntil: until);
        return OrgActionOutcome.Done(reached, steps, $"{steps.Count} step{(steps.Count == 1 ? "" : "s")} done", until);
    }

    private OrgActionOutcome Failed(int reached, List<OrgActionStepOutcome> steps, string summary, DateTimeOffset? until)
    {
        Note(until is not null ? UndoOfWhatRanAvailable : "Nothing that ran can be undone", dim: true, undoUntil: until);
        return OrgActionOutcome.Failed(reached, steps, summary) with { UndoUntil = until };
    }

    private OrgUndoEntry Entry(OrgAction action, int n, string method, JsonObject parameters) => new()
    {
        BundleId = action.BundleId, N = n, Method = method, Params = (JsonObject)parameters.DeepClone(), Ran = Store.Clock.GetUtcNow(),
    };

    private async Task<(bool Ok, string? Code, string? Message, string Output, OrgUndoEntry? Entry)> CallStepAsync(
        OrgAction action, int n, string method, JsonObject parameters, CancellationToken ct)
    {
        var entry = Entry(action, n, method, parameters);
        var probe = _journalled.GetValueOrDefault(method);
        try
        {
            if (probe is not null)
            {
                entry.Before = await probe.ReadStateAsync((JsonObject)parameters.DeepClone(), ct).ConfigureAwait(false);
                entry.HasBefore = true;
            }
            var result = await calls.CallAsync(method, (JsonObject)parameters.DeepClone(), action.Requester.User, OrgUndoJournal.Key(action.BundleId, n), ct)
                .ConfigureAwait(false);
            if (probe is not null) entry.AfterHash = OrgUndoJournal.Hash(await probe.ReadStateAsync((JsonObject)parameters.DeepClone(), ct).ConfigureAwait(false));
            return (true, null, null, result?.ToJsonString() ?? "", entry);
        }
        catch (RpcException e)
        {
            return (false, e.Code, e.Message, "", null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, "failed", $"Yawble failed ({e.GetType().Name})", "", null);
        }
    }

    private async Task<(bool Ok, string? Code, string? Message, string Output, OrgUndoEntry? Entry)> AgentStepAsync(
        OrgAction action, int n, JsonObject parameters, CancellationToken ct)
    {
        var (task, problem) = OrgAgentTask.Read(parameters);
        if (task is null) return (false, BadStepCode, problem, "", null);
        var outcome = await agent.RunAsync(OrgUndoJournal.Key(action.BundleId, n), task, ct).ConfigureAwait(false);
        if (outcome.ExitCode != 0) return (false, AgentFailedCode, outcome.Summary, outcome.Output, null);
        var entry = Entry(action, n, OrgUndoMethods.AgentTask, parameters);
        entry.Agent = true;
        return (true, null, null, outcome.Output, entry);
    }

    /// <summary>The Activity line after a bundle that left something to undo; the line's undoUntil says until when.</summary>
    internal const string UndoAvailable = "Undo available to your organization";

    /// <summary>The same after a failed bundle: only the steps that ran can be undone.</summary>
    internal const string UndoOfWhatRanAvailable = "Undo of the steps that ran available to your organization";

    private void Note(string text, bool dim, string? detail = null, DateTimeOffset? undoUntil = null)
    {
        lock (Store.Gate)
        {
            Store.Note(text, dim, detail, undoUntil);
            Store.Save();
        }
        client.Changed?.Invoke();
    }

    internal static string? Detail(string output) => output.Length == 0 ? null : ActionDeliveryClient.Cut(output, MaxDetail);

    internal static string Short(string s) => s.Length <= 80 ? s : ActionDeliveryClient.Cut(s, 79) + "…";
}
