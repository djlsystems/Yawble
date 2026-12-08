using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

/// <summary>The bundle kinds.</summary>
public static class OrgActionKind
{
    public const string Run = "run", Rollback = "rollback", Policy = "policy";

    public static readonly string[] All = [Run, Rollback, Policy];
}

/// <summary>The statuses of an <c>action.result</c>.</summary>
public static class OrgActionStatus
{
    public const string Done = "done", Failed = "failed", Refused = "refused", Cancelled = "cancelled", Undone = "undone", UndoFailed = "undo_failed";

    public static readonly string[] All = [Done, Failed, Refused, Cancelled, Undone, UndoFailed];
}

/// <summary>The codes of an <c>action.result</c> (null when it worked).</summary>
public static class OrgActionCode
{
    public const string Declined = "declined", Disabled = "disabled", BadSignature = "bad_signature", Expired = "expired", Replayed = "replayed",
        WrongTarget = "wrong_target", BadBundle = "bad_bundle", TooLarge = "too_large", ChangedSince = "changed_since",
        UndoUnavailable = "undo_unavailable", StepFailed = "step_failed";

    public static readonly string[] All =
        [Declined, Disabled, BadSignature, Expired, Replayed, WrongTarget, BadBundle, TooLarge, ChangedSince, UndoUnavailable, StepFailed];
}

/// <summary>Who asked for a bundle: the account id, the email, and <c>user</c> as the remote calls carry it.</summary>
public sealed record OrgActionRequester(string Id, string Email, string User);

/// <summary>The script version a bundle runs (or, for a rollback, undoes).</summary>
public sealed record OrgActionScript(string Id, int Version, string Name, string ContentHash);

/// <summary>A verified bundle's payload, read: everything a handler may use. <see cref="Steps"/> are the payload's step
/// objects as they came (run: <c>{ n, method, params, summary, undo }</c>; rollback: <c>{ n, undo }</c>; policy: none).</summary>
public sealed record OrgAction(
    string BundleId, string Kind, string Org, string Instance, string? Run, string? Approval, OrgActionRequester Requester,
    IReadOnlyList<string> Approvers, DateTimeOffset Issued, DateTimeOffset Expires, OrgActionScript? Script,
    IReadOnlyList<JsonObject> Steps, string? RollbackOfRun, string? RollbackOfBundle, int? PolicyVersion, JsonObject? PolicySettings,
    JsonObject Payload);

/// <summary>One step's outcome. <see cref="ErrorCode"/> at most 64 units and <see cref="ErrorMessage"/> 400 (cut when sent).</summary>
public sealed record OrgActionStepOutcome(int N, bool Ok, string? ErrorCode = null, string? ErrorMessage = null, bool Undoable = false);

/// <summary>
/// What a handler answers when its bundle ends. <see cref="Status"/>: done, failed, undone or undo_failed (refused and
/// cancelled are the delivery's own). <see cref="Code"/>: null, or step_failed (failed), changed_since /
/// undo_unavailable (undo_failed). <see cref="StepReached"/>: the last step started (rollback: the last undo tried).
/// <see cref="Summary"/>: at most 400 units, never full output. <see cref="PolicyVersion"/>: a policy bundle's version
/// now applied. The delivery sets <c>ok</c>, <c>run</c>, <c>bundleId</c> and <c>finished</c>, cuts the texts and caps
/// the steps at the bundle's count.
/// </summary>
public sealed record OrgActionOutcome(
    string Status, string? Code, int StepReached, IReadOnlyList<OrgActionStepOutcome> Steps, string Summary,
    DateTimeOffset? UndoUntil = null, int? PolicyVersion = null)
{
    public static OrgActionOutcome Done(int stepReached, IReadOnlyList<OrgActionStepOutcome> steps, string summary, DateTimeOffset? undoUntil = null) =>
        new(OrgActionStatus.Done, null, stepReached, steps, summary, undoUntil);

    public static OrgActionOutcome Failed(int stepReached, IReadOnlyList<OrgActionStepOutcome> steps, string summary) =>
        new(OrgActionStatus.Failed, OrgActionCode.StepFailed, stepReached, steps, summary);
}

/// <summary>
/// What a handler is given beside its bundle. Before each step it calls <see cref="StepStarting"/>: false means the
/// bundle was cancelled before any step started, and the handler returns at once (its answer is not sent; the cancel
/// already was). From the first true on, <c>action.cancel</c> is ignored and the bundle runs to its end.
/// </summary>
public interface IOrgActionRun
{
    bool StepStarting(int n);
}

/// <summary>
/// Runs one kind of bundle (run, rollback or policy) once it passed every check and the person's setting. Called once
/// per bundle, one bundle at a time, off the link's receive loop. Throwing is answered as failed / step_failed with the
/// exception's type in the summary. <paramref name="ct"/> ends when the app stops.
/// </summary>
public interface IOrgActionHandler
{
    Task<OrgActionOutcome> RunAsync(OrgAction action, IOrgActionRun run, CancellationToken ct);
}

/// <summary>The handler of a kind this build does not run yet. It runs no step: a run answers failed / step_failed, a
/// rollback undo_failed / undo_unavailable, a policy failed with no code.</summary>
public sealed class NotBuiltOrgActionHandler(string kind) : IOrgActionHandler
{
    public const string Summary = "This version of Yawble cannot run this kind of organization action yet";

    public string Kind => kind;

    public Task<OrgActionOutcome> RunAsync(OrgAction action, IOrgActionRun run, CancellationToken ct) => Task.FromResult(kind switch
    {
        OrgActionKind.Rollback => new OrgActionOutcome(OrgActionStatus.UndoFailed, OrgActionCode.UndoUnavailable, 0, [], Summary),
        OrgActionKind.Policy => new OrgActionOutcome(OrgActionStatus.Failed, null, 0, [], Summary),
        _ => new OrgActionOutcome(OrgActionStatus.Failed, OrgActionCode.StepFailed, 0, [], Summary),
    });
}
