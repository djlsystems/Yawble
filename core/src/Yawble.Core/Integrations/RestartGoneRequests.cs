using System.Text.Json;

namespace Yawble.Core.Integrations;

/// <summary>A request waiting for the person (a network, tool or host-task request), as the ledger remembers it.</summary>
/// <param name="Kind">What it is: "network request", "tool request" or "task request".</param>
/// <param name="Team">The asking member's team, by name.</param>
/// <param name="Member">The asking member, by name.</param>
/// <param name="Deliverable">The deliverable the ask came from; 0: none (nobody to tell).</param>
/// <param name="Label">What it asks for, for the message ("docker.io").</param>
public sealed record PendingRequest(string Kind, long Id, string Team, string Member, long Deliverable, string Label)
{
    public string Key => $"{Kind}:{Id}";
}

/// <summary>
/// Remembers which requests were waiting for the person when the app last looked, in a small file. When the app starts and one of them
/// is no longer waiting (its row is gone: nobody can answer it), the asking agent's deliverable is told so it can ask again instead of
/// waiting for an answer that cannot come. A request the person answered is not gone: it was decided, and its asker was woken then.
/// </summary>
public sealed class RestartGoneRequests(string path, Func<IReadOnlyList<PendingRequest>> waiting, Func<IReadOnlyList<PendingRequest>> existing,
    Func<string, string, string, long, CancellationToken, Task> tell)
{
    /// <summary>
    /// Compares the file's list with the requests that still wait (<c>waiting</c>) or exist decided (<c>existing</c> (every request row still held, answered or not)); tells each asker of the
    /// rest, once per deliverable; then writes the current list. Returns how many were told about. Never throws for a tell that fails.
    /// </summary>
    public async Task<int> CheckAsync(CancellationToken ct = default)
    {
        var told = 0;
        var now = waiting();
        var stillThere = existing().Select(r => r.Key).Concat(now.Select(r => r.Key)).ToHashSet(StringComparer.Ordinal);
        var gone = Load().Where(r => !stillThere.Contains(r.Key) && r.Deliverable > 0).ToList();
        foreach (var group in gone.GroupBy(r => (r.Team, r.Member, r.Deliverable)))
        {
            var names = string.Join(", ", group.Select(r => $"{r.Kind} {r.Id} ({r.Label})"));
            var text = $"The app restarted and your request(s) to the person are gone, so nothing can answer them: {names}. " +
                "Ask again if you still need them.";
            try { await tell(group.Key.Team, group.Key.Member, text, group.Key.Deliverable, ct); told += group.Count(); }
            catch (Exception e) when (e is not OperationCanceledException) { /* the next start has no memory of it; the asker still sees the bell */ }
        }
        Save(now);
        return told;
    }

    /// <summary>Writes the list of requests waiting now (called at start, at close and now and then in between).</summary>
    public void Save() => Save(waiting());

    private void Save(IReadOnlyList<PendingRequest> now)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(now));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private List<PendingRequest> Load()
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<List<PendingRequest>>(File.ReadAllText(path)) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }
}
