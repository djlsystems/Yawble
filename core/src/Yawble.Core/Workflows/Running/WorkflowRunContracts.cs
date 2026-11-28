using System.Text.Json.Nodes;
using Yawble.Core.Workflows.Engine;
using Yawble.Core.Workflows.Language;
using Yawble.Core.Scripts;

namespace Yawble.Core.Workflows.Running;

/// <summary>
/// Who a workflow run's integration calls are for: the team, the member (null for a Test run), the run, and the bindings the
/// calls go through: each requires name to the integration that runs (itself for a real name with no override).
/// </summary>
public sealed record ScriptCaller(long TeamId, string Team, long? MemberId, string? Member, long RunId, IReadOnlyDictionary<string, string> Bindings, bool DryRun);

/// <summary>The workflow engine's integration actions: the catalog a workflow is checked against, and the calls for one run (SC-2 fills it).</summary>
public interface IWorkflowActionsProvider
{
    IWorkflowActionCatalog Catalog { get; }
    IWorkflowActions For(ScriptCaller caller);
}

/// <summary>Until SC-2: no integration action exists, so a workflow that requires one is a draft and an integration step fails.</summary>
public sealed class NoWorkflowActions : IWorkflowActionsProvider, IWorkflowActionCatalog, IWorkflowActions
{
    public static readonly NoWorkflowActions Instance = new();

    public IWorkflowActionCatalog Catalog => this;
    public IWorkflowActions For(ScriptCaller caller) => this;
    public bool HasAction(string kind, string action) => false;
    public bool IsChanging(string kind, string action) => true;

    public Task<JsonNode?> InvokeAsync(WorkflowActionCall call, CancellationToken ct) =>
        throw new InvalidOperationException($"no {call.Kind} action '{call.Action}' is available to workflows yet");
}

/// <summary>The engine a run goes through: <see cref="SeamWorkflowEngine"/> (WorkflowEngine) in the app; a fake in tests.</summary>
public interface IWorkflowRunEngine
{
    Task<WorkflowRunResult> RunAsync(WorkflowRunRequest request, IWorkflowRunJournal journal, CancellationToken ct);
}

public sealed class SeamWorkflowEngine : IWorkflowRunEngine
{
    public static readonly SeamWorkflowEngine Instance = new();

    public Task<WorkflowRunResult> RunAsync(WorkflowRunRequest request, IWorkflowRunJournal journal, CancellationToken ct) =>
        WorkflowEngine.RunAsync(request, journal, ct);
}

/// <summary>The tell steps of a member's runs (the bus, in the app: <see cref="BusWorkflowTells"/>; tests fake it).</summary>
public interface IWorkflowTellers
{
    /// <summary>The teller for one run of <paramref name="workflow"/> (its key) by <paramref name="caller"/>.</summary>
    IWorkflowTeller For(ScriptCaller caller, string workflow);
}

/// <summary>
/// Tells when a run's wait of one <see cref="Kind"/> has ended (a tell's deliverable: <see cref="WorkflowWait.DeliverableKind"/>; a later
/// step that waits, such as askPerson, adds its own source). The runner asks each waiting run's source on its sweep.
/// </summary>
public interface IWorkflowWaitSource
{
    string Kind { get; }

    /// <summary>How the wait ended, or null while it goes on (the runner handles the wait's timeout itself).</summary>
    Task<WorkflowWaitResult?> CheckAsync(WorkflowWait wait, CancellationToken ct);
}

/// <summary>What starting a member's run did: started (RunId), or skipped because a run was going (Reason).</summary>
public sealed record WorkflowFireOutcome(bool Started, long? RunId, string? Reason);

/// <summary>A run that ended (or was skipped): its row, steps and log.</summary>
public sealed record WorkflowRunOutcome(WorkflowRunRow Run, IReadOnlyList<WorkflowStepRow> Steps, IReadOnlyList<WorkflowLogLine> Log)
{
    public bool Succeeded => Run.Status == WorkflowRunStatus.Succeeded;
}

/// <summary>
/// workflows.testRun: a version of a workflow (null: the latest, a draft too) on a sample input, dry run by default. A Test run never
/// sends a tell; <paramref name="TellReplies"/> gives its waiting tells made-up replies by step id (text or JSON).
/// </summary>
public sealed record WorkflowTestRun(long WorkflowId, int? Version, JsonNode? Input, JsonObject? Settings, JsonObject? Bindings, long TeamId, bool DryRun = true,
    JsonObject? TellReplies = null);

/// <summary>A run that could not start: the workflow has no runnable version, the member is gone, ...</summary>
public sealed class WorkflowRunRefused(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
