namespace Yawble.Core.Teams;

/// <summary>
/// After an import is written: each address the import set as an origin is asked once with the person's own git (<c>ls-remote</c>, no
/// prompt), all at the same time, for at most <see cref="Limit"/> in total. Nothing is fetched or pushed. An address that does not
/// answer gives a line for the import's needs; the import stays done and the address stays set. A cancel or an error here ends the
/// question and never undoes the import. The address is never quoted in a line.
/// </summary>
public static class RepoOriginAsk
{
    /// <summary>How long all the questions together may take.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>Tests only: another limit, flowing with the async context.</summary>
    internal static readonly AsyncLocal<TimeSpan?> LimitSeam = new();

    /// <summary>The lines for the repositories that did not answer; empty when all did, or when there was nothing to ask.</summary>
    public static async Task<IReadOnlyList<string>> LinesAsync(IReadOnlyList<ImportedOrigin> origins, CancellationToken ct)
    {
        if (origins.Count == 0) return [];
        var lines = new List<string>();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(LimitSeam.Value ?? Limit);
            var asks = origins.Select(async o =>
            {
                try
                {
                    var r = await Task.Run(() => NewTeamRepos.ReachAsync(o.Url, null, cts.Token), cts.Token).WaitAsync(cts.Token);
                    return r.Ok;
                }
                catch (Exception e) when (e is not OutOfMemoryException) { return false; }
            }).ToList();
            var answers = new List<bool>();
            try { answers.AddRange(await Task.WhenAll(asks)); }
            catch (Exception e) when (e is not OutOfMemoryException) { answers.AddRange(asks.Select(a => a.IsCompletedSuccessfully && a.Result)); }
            if (ct.IsCancellationRequested) return [];
            for (var i = 0; i < origins.Count; i++)
                if (i >= answers.Count || !answers[i])
                    lines.Add($"The address of {origins[i].Label} did not answer: sign in to it with git on this computer, or check the address under Settings > Repositories");
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return []; }
        return lines;
    }
}
