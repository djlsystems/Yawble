namespace Yawble.Core.Bus;

/// <summary>The bell's dismissed notifications kept on this computer (<see cref="BusStore.AlertDismissals"/>).</summary>
public sealed partial class BusEngine
{
    /// <summary>The kept dismissals.</summary>
    public Task<IReadOnlyList<AlertDismissal>> AlertDismissalsAsync(CancellationToken ct = default) => WithGate(() => _store.AlertDismissals(), ct);

    /// <summary>
    /// Keeps a dismissal of a bell notification (refused unless the kind is one the bell shows and the id is not empty).
    /// It only hides the notification until its fingerprint changes: nothing is approved, denied or answered.
    /// </summary>
    public Task<AlertDismissal> DismissAlertAsync(string kind, string id, string fingerprint, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (!BusStore.DismissableKinds.Contains(kind))
                throw new BusRefusal("bad_kind", $"a notification's kind is one of: {string.Join(", ", BusStore.DismissableKinds)}");
            if (string.IsNullOrWhiteSpace(id)) throw new BusRefusal("bad_id", "the notification's id is required");
            var d = new AlertDismissal(kind, id, fingerprint);
            _store.SetAlertDismissal(d);
            return d;
        }, ct);
}
