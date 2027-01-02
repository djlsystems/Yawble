using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>A refusal with a stable code (the cloud's reason, or this computer's: not_legal, not_found, too_large, ...).</summary>
public sealed class MoveRefusal(string code, string message) : Exception(message)
{
    public string Code => code;
}

/// <summary>What the source tells the cloud once the package is sealed: the content key goes only to the cloud's relay of moveImport, never to its storage.</summary>
public sealed record MoveUploaded(string MoveId, string ContentKey, long Bytes, int Parts, string ManifestHash)
{
    /// <summary>This computer's signature over the package, in a move whose two computers compared their keys; null in every other.</summary>
    public string? Signature { get; init; }

    public override string ToString() => $"MoveUploaded({MoveId}, {Parts} parts)";
}

/// <summary>Where a team of this computer moved to, and the package's code for the person to compare with the other computer's (null: none was kept).</summary>
public sealed record MovedTo(string Computer, string? Code)
{
    public override string ToString() => $"MovedTo({Computer})";
}

/// <summary>The cloud as the source of a move sees it: the transfer endpoints and the progress it pushes. Tests give it a fake.</summary>
public interface ITeamMoveCloud
{
    /// <summary>Opens or resumes the transfer; the part numbers (from 1) the cloud does not hold.</summary>
    Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct);

    Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct);

    /// <summary>Says every part is sent; the parts the cloud still misses (empty when sealed).</summary>
    Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct);

    /// <summary>move.progress: at most once a second is the caller's job. <paramref name="state"/> is a status value of the move.</summary>
    void Progress(string moveId, string state, long done, long total, string? note);

    /// <summary>The package is sealed: the key and hash the target needs.</summary>
    void Uploaded(MoveUploaded uploaded);

    /// <summary>The person compared the new computer's key code: move.keyConfirmed ("Same") or move.keyRefused ("Not the same"). Neither has an answer.</summary>
    void KeyAnswered(string moveId, bool same);

    /// <summary>The person answered the comparison of the two computers' keys: move.pairConfirmed ("Same") or move.pairRefused. Neither has an answer.</summary>
    void PairAnswered(string moveId, bool confirmed);
}

/// <summary>The cloud's transfer endpoints over HTTPS with this computer's bearer (/api/link/moves/...).</summary>
public sealed class HttpTeamMoveCloud(HttpClient http, Func<(Uri Site, string Bearer)?> endpoint, Action<JsonObject> send, MoveRetry? retryRule = null) : ITeamMoveCloud, ITeamMoveTargetCloud
{
    private readonly MoveRetry _retry = retryRule ?? new MoveRetry();

    private (Uri Site, string Bearer) Endpoint() => endpoint() ?? throw new MoveRefusal("offline", "this computer is not connected to the cloud");

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? body, CancellationToken ct)
    {
        var (site, bearer) = Endpoint();
        using var request = new HttpRequestMessage(method, new Uri(site, "api/link/moves/" + path)) { Content = body };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        return await http.SendAsync(request, ct).ConfigureAwait(false);
    }

    private static async Task<JsonObject?> BodyAsync(HttpResponseMessage r, CancellationToken ct)
    {
        try { return JsonNode.Parse(await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static MoveRefusal Refusal(HttpResponseMessage r, JsonObject? body) =>
        new(body?["error"]?.GetValue<string>() ?? body?["reason"]?.GetValue<string>() ?? ((int)r.StatusCode).ToString(),
            body?["message"]?.GetValue<string>() ?? $"the cloud answered {(int)r.StatusCode}");

    private static IReadOnlyList<int> Missing(JsonObject? body) =>
        (body?["missing"] as JsonArray ?? []).Select(n => n!.GetValue<int>()).ToList();

    /// <summary>One try of a call, to be repeated by the rule: a status the cloud gives while it restarts or is busy is thrown as a wait, the rest is as it was.</summary>
    private void WaitOnStatus(HttpResponseMessage r)
    {
        if (_retry.TransientOf(r) is { } transient) throw transient;
    }

    public Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct) =>
        _retry.RunAsync<IReadOnlyList<int>>(moveId, "begin", async t =>
        {
            using var content = new StringContent(new JsonObject { ["bytes"] = storedBytes, ["parts"] = parts }.ToJsonString(), Encoding.UTF8, "application/json");
            using var r = await SendAsync(HttpMethod.Post, moveId + "/transfer", content, t).ConfigureAwait(false);
            WaitOnStatus(r);
            var body = await BodyAsync(r, t).ConfigureAwait(false);
            if (r.StatusCode == HttpStatusCode.RequestEntityTooLarge) throw new MoveRefusal("too_large", body?["message"]?.GetValue<string>() ?? "the team is too large to move");
            if (!r.IsSuccessStatusCode) throw Refusal(r, body);
            return Missing(body);
        }, ct);

    public Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct) =>
        _retry.RunAsync<bool>(moveId, $"part {n}", async t =>
        {
            using var content = new ByteArrayContent(stored);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var r = await SendAsync(HttpMethod.Put, $"{moveId}/parts/{n}", content, t).ConfigureAwait(false);
            WaitOnStatus(r);
            if (!r.IsSuccessStatusCode) throw Refusal(r, await BodyAsync(r, t).ConfigureAwait(false));
            return true;
        }, ct);

    public Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct) =>
        _retry.RunAsync<IReadOnlyList<int>>(moveId, "seal", async t =>
        {
            using var r = await SendAsync(HttpMethod.Post, moveId + "/seal", null, t).ConfigureAwait(false);
            WaitOnStatus(r);
            var body = await BodyAsync(r, t).ConfigureAwait(false);
            if (r.IsSuccessStatusCode) return [];
            if (r.StatusCode == HttpStatusCode.Conflict && body?["error"]?.GetValue<string>() == "incomplete") return Missing(body);
            throw Refusal(r, body);
        }, ct);
    public void Progress(string moveId, string state, long done, long total, string? note) =>
        send(new JsonObject { ["type"] = "move.progress", ["moveId"] = moveId, ["state"] = state, ["done"] = done, ["total"] = total, ["note"] = note });

    public void KeyAnswered(string moveId, bool same) =>
        send(new JsonObject { ["type"] = same ? "move.keyConfirmed" : "move.keyRefused", ["moveId"] = moveId });

    public void PairAnswered(string moveId, bool confirmed) =>
        send(new JsonObject { ["type"] = confirmed ? "move.pairConfirmed" : "move.pairRefused", ["moveId"] = moveId });

    public Task<byte[]> GetPartAsync(string moveId, int n, CancellationToken ct) =>
        _retry.RunAsync(moveId, $"part {n}", async t =>
        {
            using var r = await SendAsync(HttpMethod.Get, $"{moveId}/parts/{n}", null, t).ConfigureAwait(false);
            WaitOnStatus(r);
            if (!r.IsSuccessStatusCode) throw Refusal(r, await BodyAsync(r, t).ConfigureAwait(false));
            return await r.Content.ReadAsByteArrayAsync(t).ConfigureAwait(false);
        }, ct);
    public void Ready(MoveReady r)
    {
        var message = new JsonObject
        {
            ["type"] = "move.ready", ["moveId"] = r.MoveId, ["ok"] = r.Ok, ["checks"] = r.Checks,
            ["failed"] = new JsonArray(r.Failed.Select(f => (JsonNode?)f).ToArray()),
        };
        if (r.Reason is { } reason) message["reason"] = reason;
        // Counts only, and only for a move that carried secrets.
        if (r.SecretsCarried is { } carried) message["secretsCarried"] = carried;
        if (r.SecretsSetAgain is { } again) message["secretsSetAgain"] = again;
        r.Links?.AddTo(message);
        send(message);
    }

    public void Uploaded(MoveUploaded u)
    {
        var message = new JsonObject
        {
            ["type"] = "move.uploaded", ["moveId"] = u.MoveId, ["contentKey"] = u.ContentKey, ["bytes"] = u.Bytes,
            ["parts"] = u.Parts, ["manifestHash"] = u.ManifestHash,
        };
        if (u.Signature is { } signature) message["signature"] = signature;
        send(message);
    }
}
