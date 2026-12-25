using Yawble.Core.Email;

namespace Yawble.Core.Integrations;

/// <summary>What the Test of a Connection a team move made said.</summary>
public enum MovedTest
{
    /// <summary>There was nothing to call: its status stays as it was.</summary>
    NotTested,
    Works,
    /// <summary>The sign-in was refused, or a mailbox could not be opened.</summary>
    Failed,
    /// <summary>The other side gave no answer that proves anything: its status stays as it was.</summary>
    Unclear,
}

/// <summary>The Test of a Connection a team move made and gave all its secrets.</summary>
public sealed partial class IntegrationService
{
    /// <summary>The status reasons it keeps: this computer's own words, never the other side's answer.</summary>
    internal const string MovedWorks = "it worked when it was tested after the team was moved here", MovedFailed = "it did not work when it was tested after the team was moved here";

    /// <summary>
    /// The calls of the Test button for the kinds where they start nothing on this computer: a mailbox signs in to IMAP and SMTP (nothing is sent), an API
    /// key is tried with the first allowed read of each API that uses it. A sign-in and a website login (which needs the app's window) are not tested, and
    /// an MCP server that uses the Connection is never called. Ends at once when <paramref name="ct"/> does, also while a server does not answer, and
    /// then sets no status.
    /// </summary>
    public async Task<MovedTest> TestMovedConnectionAsync(long id, CancellationToken ct)
    {
        if (Conns.Get(id) is not { } view || view.Kind is not ("secret" or EmailConnection.Kind)) return MovedTest.NotTested;
        var tries = Task.Run(async () => view.Kind == EmailConnection.Kind ? [await TryMailboxAsync(view, ct)] : await TryApisAsync(view, ct), ct);
        // A try that is left behind may still fail: nobody waits for it any more.
        _ = tries.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        var outcomes = await tries.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (Decided(outcomes) is not { } decided) return outcomes.Count > 0 ? MovedTest.Unclear : MovedTest.NotTested;
        var works = decided.Status == "works";
        Conns.MarkStatus(id, decided.Status, works ? MovedWorks : MovedFailed);
        return works ? MovedTest.Works : MovedTest.Failed;
    }
}
