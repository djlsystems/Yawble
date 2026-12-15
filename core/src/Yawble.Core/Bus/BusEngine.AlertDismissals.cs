namespace Yawble.Core.Bus;

/// <summary>The bell's dismissed notifications kept on this computer (<see cref="BusStore.AlertDismissals"/>).</summary>
public sealed partial class BusEngine
{
    /// <summary>The kept dismissals, read without the gate so a screen that polls never waits behind a long call.</summary>
    public Task<IReadOnlyList<AlertDismissal>> AlertDismissalsAsync(CancellationToken ct = default) => Screens.AlertDismissalsForScreenAsync(ct);

    /// <summary>
    /// Keeps a dismissal of a bell notification (refused unless the kind is one the bell shows and the id is not empty).
    /// It only hides the notification until its fingerprint changes: nothing is approved, denied or answered.
    /// </summary>
    public async Task<AlertDismissal> DismissAlertAsync(string kind, string id, string fingerprint, CancellationToken ct = default)
    {
        // A question (open, or an old one of an ended deliverable) is closed as obsolete: nobody is woken, nothing is
        // answered and its deliverable stays as it is. The question then leaves the bell by being settled, so no
        // dismissal is kept for it.
        if (kind == "question")
        {
            if (!long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq))
                throw new BusRefusal("bad_id", "a question's id is its number");
            var question = await WithGate(() => _store.Find(seq), ct);
            if (question is null || question.Type != MessageTypes.NeedsDecision || question.Source.IndexOf('/') <= 0)
                throw new BusRefusal("no_such_decision", AnsweredAlready);
            await CloseDecisionObsoleteAsync(question.Source[..question.Source.IndexOf('/')], seq, ct);
            return new AlertDismissal(kind, id, fingerprint);
        }
        return await DismissKeptAsync(kind, id, fingerprint, ct);
    }

    private Task<AlertDismissal> DismissKeptAsync(string kind, string id, string fingerprint, CancellationToken ct) =>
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
