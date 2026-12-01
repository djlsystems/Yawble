using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Uploads;

/// <summary>
/// The calls that send a file in pieces (<see cref="UploadStore"/>), and the step that puts a finished upload into
/// the call it is for.
/// <list type="bullet">
/// <item>uploads.begin { size } -> { id, chunkBytes }: a new upload of exactly size bytes; chunkBytes is the most one piece may hold.</item>
/// <item>uploads.chunk { id, index, base64 } -> { received }: the next piece (index counts from 0).</item>
/// <item>uploads.cancel { id } -> { cancelled }: the upload is dropped.</item>
/// </list>
/// A call that carries a file or a long text takes "uploadId" in place of it (<see cref="Resolve"/>): the upload's
/// content is put where the call's own field is, before the call runs, so the call is checked, run and recorded as
/// if it had carried the content itself. The calls and their fields: <see cref="FileFields"/> (the file as base64),
/// <see cref="TextFields"/> (text) and <see cref="ImageCalls"/> (each image of "images": { name, uploadId }).
/// <para>
/// An upload belongs to the caller that began it (<see cref="Owner"/>): only that caller's pieces are added, and only
/// that caller's call can use it.
/// </para>
/// </summary>
public sealed class UploadRpc(UploadStore store)
{
    public const string Prefix = "uploads.";

    /// <summary>The field of a call that names an upload in place of the content.</summary>
    public const string IdField = "uploadId";

    /// <summary>Calls whose field holds a file as base64.</summary>
    public static readonly IReadOnlyDictionary<string, string> FileFields = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["docs.upload"] = "base64",
        ["backlog.attach"] = "base64",
    };

    /// <summary>Calls whose field holds text that can be long: a document, a script's file, a script as one file, a backlog item's body.</summary>
    public static readonly IReadOnlyDictionary<string, string> TextFields = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["docs.write"] = "text",
        ["scripts.write"] = "text",
        ["scripts.import"] = "file",
        ["backlog.add"] = "body",
        ["backlog.edit"] = "body",
    };

    /// <summary>Calls that carry images attached to a message ("images": [{ name, base64 }]).</summary>
    public static readonly IReadOnlySet<string> ImageCalls = new HashSet<string>(StringComparer.Ordinal) { "concierge.send", "bus.tellManager", "bus.answer" };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool Handles(string method) => method.StartsWith(Prefix, StringComparison.Ordinal);

    public Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        var owner = Owner(Provenance.Actor.Current);
        JsonNode? result = method switch
        {
            "uploads.begin" => new JsonObject { ["id"] = store.Begin(owner, Whole(p, "size")), ["chunkBytes"] = store.Limits.MaxChunkBytes },
            "uploads.chunk" => new JsonObject { ["received"] = store.Chunk(owner, Text(p, "id"), Whole(p, "index"), Text(p, "base64")) },
            "uploads.cancel" => new JsonObject { ["cancelled"] = store.Cancel(owner, Text(p, "id")) },
            _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
        };
        return Task.FromResult<JsonNode?>(result);
    }

    /// <summary>
    /// Who an upload belongs to: how the caller came in, who it is and, for a viewer through the cloud site, which of
    /// its connections (the site gives every open view its own session). A cloud call that names no session is refused.
    /// </summary>
    public static string Owner(Provenance.Actor? actor)
    {
        actor ??= Provenance.Actor.Window;
        if (actor.Via == Provenance.Actor.Cloud && string.IsNullOrEmpty(actor.Session))
            throw new RpcException("bad_params", "a file is sent in pieces only by a view with a session");
        return string.Join('\n', actor.Via, actor.User ?? "", actor.Session ?? "", actor.Client ?? "");
    }

    /// <summary>
    /// Puts the content of the uploads a call names into the call's own fields, as <paramref name="actor"/>; the
    /// uploads end here. A call that names none, or is not one of the calls above, is left as it is. A call that
    /// carries both the content and an upload is refused, as is an upload that is not this caller's or is not whole.
    /// </summary>
    public void Resolve(Provenance.Actor? actor, string method, JsonObject? p)
    {
        if (p is null) return;
        if (ImageCalls.Contains(method))
        {
            if (p["images"] is not JsonArray images) return;
            foreach (var image in images.OfType<JsonObject>().Where(i => i.ContainsKey(IdField)).ToList())
                Put(actor, image, "base64", bytes => Convert.ToBase64String(bytes));
        }
        else if (FileFields.TryGetValue(method, out var file))
        {
            if (p.ContainsKey(IdField)) Put(actor, p, file, bytes => Convert.ToBase64String(bytes));
        }
        else if (TextFields.TryGetValue(method, out var text) && p.ContainsKey(IdField))
        {
            Put(actor, p, text, bytes =>
            {
                try { return StrictUtf8.GetString(bytes); }
                catch (DecoderFallbackException) { throw new RpcException("bad_params", "the text did not arrive whole"); }
            });
        }
    }

    private void Put(Provenance.Actor? actor, JsonObject holder, string field, Func<byte[], string> content)
    {
        var id = holder[IdField] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new RpcException("bad_params", $"{IdField} is the id uploads.begin answered");
        var owner = Owner(actor);
        if (holder.ContainsKey(field))
        {
            store.Cancel(owner, id);
            throw new RpcException("bad_params", $"send {field} or {IdField}, not both");
        }
        holder[field] = content(store.Take(owner, id));
        holder.Remove(IdField);
    }

    private static string Text(JsonObject? p, string key) =>
        p?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new RpcException("bad_params", $"{key} is required");

    private static long Whole(JsonObject? p, string key) =>
        p?[key] is JsonValue v && (v.TryGetValue<long>(out var n) || v.TryGetValue<int>(out var i) && (n = i) == i)
            ? n
            : throw new RpcException("bad_params", $"{key} is a whole number");
}
