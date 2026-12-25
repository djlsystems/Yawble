using Yawble.Core.Integrations;

namespace Yawble.Core.Teams;

/// <summary>The Test of the Connections a move made, once their secrets are written and before the cloud is told that the team is ready.</summary>
public sealed partial class TeamMoveTarget
{
    /// <summary>The longest all Tests of one move take together; what is not reached by then stays untested. Tests set it.</summary>
    public TimeSpan TestsAtMost { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Tests each Connection the move made and gave all its secrets (<see cref="LinkCreateResult.Filled"/>), one after the other, and answers a line for each
    /// that did not work, by name. A Test never fails the move, and nothing of the other side's answer is kept or logged. A cancel stops it at once.
    /// </summary>
    private async Task<IReadOnlyList<string>> TestMadeAsync(string moveId, LinkCreateResult made, CancellationToken ct)
    {
        var lines = new List<string>();
        if (made.Filled.Count == 0 || engine.Integrations is not { } integrations) return lines;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TestsAtMost);
        foreach (var c in made.Filled)
        {
            string said;
            if (limit.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                said = "not tested, the time for it was over";
            }
            else
                try
                {
                    var outcome = await integrations.TestMovedConnectionAsync(c.Id, limit.Token).ConfigureAwait(false);
                    said = outcome.ToString();
                    if (TeamMoveNotes.TestLine(c.Name, outcome) is { } line) lines.Add(line);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (OperationCanceledException)
                {
                    said = "no answer in time";
                    lines.Add(TeamMoveNotes.NoAnswerLine(c.Name));
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    said = e.GetType().Name;
                    if (TeamMoveNotes.TestLine(c.Name, MovedTest.Failed) is { } line) lines.Add(line);
                }
            log?.Invoke($"move {moveId}: test of the Connection {c.Name}: {said}");
        }
        return lines;
    }
}
