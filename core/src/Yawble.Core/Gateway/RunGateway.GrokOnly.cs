using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Yawble.Core.Gateway;

/// <summary>
/// grok.yawble.internal offers and allows only Grok models: a Grok account also lists other vendors' models, billed
/// from the person's credits. The <c>/v1/models</c> reply keeps only Grok ids, and a model request (POST) naming any
/// other model is refused with a 403 before anything goes upstream.
/// </summary>
public sealed partial class RunGateway
{
    /// <summary>The model list path on grok.yawble.internal whose reply is filtered.</summary>
    internal const string GrokModelsPath = "/v1/models";

    /// <summary>The largest model list reply read from upstream (as sent, compressed or not).</summary>
    internal const int MaxGrokModelsReply = ModelListsSeen.MaxReplyBytes;

    /// <summary>The largest decompressed body checked: a request or a model list that inflates beyond it is not checked, so not passed.</summary>
    internal const int MaxDecodedBytes = 16 * 1024 * 1024;

    /// <summary>
    /// A Grok model id: starts with "grok-" (any case) and names something after it, with no whitespace or control
    /// characters ("grok-4.7", "GROK-4.7", "grok-4.7-build-fast", "grok-4.7[fast=true]"). Not "grok4.7", "xgrok-4.7",
    /// " grok-4.7" or "grok-".
    /// </summary>
    internal static bool IsGrokModel(string? id) =>
        id is { Length: > 5 } && id.StartsWith("grok-", StringComparison.OrdinalIgnoreCase)
        && !id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private string? _grokModelUsed;

    /// <summary>
    /// The model of this run's first successful Grok model request: the one its response reported, else the one the request
    /// named, whichever is a plain Grok model id (grok-..., 1-128 of [A-Za-z0-9._:/@-]); null until such a request went through.
    /// </summary>
    public string? GrokModelUsed => Volatile.Read(ref _grokModelUsed);

    /// <summary>
    /// The first top-level "model" string of a Grok model request's body (decoded as its Content-Encoding says), or null
    /// when it has none or cannot be read.
    /// </summary>
    internal static string? GrokRequestModel(byte[] body, string? contentEncoding)
    {
        try
        {
            var json = DecodeBounded(body, contentEncoding, MaxDecodedBytes);
            var span = SkipBom(json);
            if (span.Trim(" \t\r\n"u8).Length == 0) return null;
            using var doc = JsonDocument.Parse(json.AsMemory(json.Length - span.Length));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.NameEquals("model") && p.Value.ValueKind == JsonValueKind.String) return p.Value.GetString();
            return null;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The refusal a 403 gives for a model that is not Grok's.</summary>
    internal static string GrokOnlyRefusal(string model) =>
        $"model '{model}' is not allowed: only Grok models (grok-*) are allowed for this team";

    /// <summary>
    /// Why a model request on grok.yawble.internal is refused, or null to forward it. The body (decoded as its
    /// Content-Encoding says) must be JSON; every top-level "model" (a repeated key included) must be a Grok id. A
    /// body with no "model", or an empty body, is forwarded as before. A body that cannot be read is refused: its model
    /// could not be checked.
    /// </summary>
    internal static string? GrokModelRefusal(byte[] body, string? contentEncoding)
    {
        byte[] json;
        try
        {
            json = DecodeBounded(body, contentEncoding, MaxDecodedBytes);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException)
        {
            return $"the request body could not be read to check its model (Content-Encoding {contentEncoding}): only Grok models (grok-*) are allowed for this team";
        }
        var span = SkipBom(json);
        if (span.Trim(" \t\r\n"u8).Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(json.AsMemory(json.Length - span.Length));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!p.NameEquals("model")) continue;
                if (p.Value.ValueKind != JsonValueKind.String) return GrokOnlyRefusal($"<{p.Value.ValueKind.ToString().ToLowerInvariant()}>");
                var model = p.Value.GetString()!;
                if (!IsGrokModel(model)) return GrokOnlyRefusal(model.Length > 128 ? model[..128] + "..." : model);
            }
            return null;
        }
        catch (JsonException)
        {
            return "the request body is not JSON, so its model could not be checked: only Grok models (grok-*) are allowed for this team";
        }
    }

    /// <summary>
    /// A model list with only its Grok entries, in their order, as UTF-8 JSON: the top-level array, or the top-level
    /// "data" / "models" array, filtered; every other field as it was. A string entry is kept if it is a Grok id; an
    /// object entry by <see cref="IsGrokEntry"/>. Null, with the problem, when the reply is not JSON or holds no model
    /// list: it is then not passed on.
    /// </summary>
    internal static byte[]? FilterGrokModels(ReadOnlyMemory<byte> json, out string? problem)
    {
        problem = null;
        JsonDocument doc;
        try
        {
            var start = json.Length - SkipBom(json.Span).Length;
            doc = JsonDocument.Parse(json[start..]);
        }
        catch (JsonException)
        {
            problem = "the model list is not JSON";
            return null;
        }
        using (doc)
        {
            var root = doc.RootElement;
            var output = new MemoryStream();
            using (var w = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                if (root.ValueKind == JsonValueKind.Array)
                {
                    WriteGrokOnly(w, root);
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    var lists = 0;
                    w.WriteStartObject();
                    foreach (var p in root.EnumerateObject())
                    {
                        w.WritePropertyName(p.Name);
                        if ((p.NameEquals("data") || p.NameEquals("models")) && p.Value.ValueKind == JsonValueKind.Array)
                        {
                            WriteGrokOnly(w, p.Value);
                            lists++;
                        }
                        else
                        {
                            p.Value.WriteTo(w);
                        }
                    }
                    w.WriteEndObject();
                    if (lists == 0)
                    {
                        problem = "the model list has no \"data\" or \"models\" array";
                        return null;
                    }
                }
                else
                {
                    problem = "the model list is neither an array nor an object";
                    return null;
                }
            }
            return output.ToArray();
        }
    }

    private static void WriteGrokOnly(Utf8JsonWriter w, JsonElement list)
    {
        w.WriteStartArray();
        foreach (var entry in list.EnumerateArray())
            if (IsGrokEntry(entry)) entry.WriteTo(w);
        w.WriteEndArray();
    }

    /// <summary>The keys of a model list entry that name the model it is (the one a request sends).</summary>
    private static bool IsIdentityKey(JsonProperty p) =>
        p.NameEquals("id") || p.NameEquals("model") || p.NameEquals("slug") || p.NameEquals("model_id");

    /// <summary>The keys of a model list entry that may hold either a model id or a display label ("Grok 4.7 Build Fast").</summary>
    private static bool IsNameKey(JsonProperty p) => p.NameEquals("name") || p.NameEquals("display_name");

    /// <summary>
    /// A string entry that is a Grok id, or an object naming at least one Grok id, where every "id", "model", "slug" and
    /// "model_id", at every occurrence (repeated and escaped keys included), is a string Grok id, and every "name" and
    /// "display_name" is a string that is either a Grok id or a display label (it holds whitespace, so it can never be
    /// sent as a model id). A "name" without whitespace that is not a Grok id ("claude-x") drops the entry.
    /// </summary>
    private static bool IsGrokEntry(JsonElement entry)
    {
        if (entry.ValueKind == JsonValueKind.String) return IsGrokModel(entry.GetString());
        if (entry.ValueKind != JsonValueKind.Object) return false;
        var named = false;
        foreach (var p in entry.EnumerateObject())
        {
            var identity = IsIdentityKey(p);
            if (!identity && !IsNameKey(p)) continue;
            if (p.Value.ValueKind != JsonValueKind.String) return false;
            var value = p.Value.GetString();
            if (IsGrokModel(value))
            {
                named = true;
                continue;
            }
            if (identity || !IsDisplayLabel(value)) return false;
        }
        return named;
    }

    /// <summary>A display label: text with a space or other whitespace and a letter or digit, no control character.</summary>
    private static bool IsDisplayLabel(string? value) =>
        value is { Length: > 0 } && value.Any(char.IsWhiteSpace) && value.Any(char.IsLetterOrDigit)
        && !value.Any(c => char.IsControl(c) && !char.IsWhiteSpace(c));

    /// <summary>
    /// The model ids a filtered Grok list offers, in order, each once: string entries, an object entry's first Grok
    /// "id", "model", "slug", "model_id" or "name". Only plain ids (<see cref="Agents.AgentModels.IsValidModel"/>).
    /// </summary>
    internal static IReadOnlyList<string> GrokListIds(ReadOnlySpan<byte> filtered)
    {
        var ids = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(filtered.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array) AddEntries(root);
            else if (root.ValueKind == JsonValueKind.Object)
                foreach (var p in root.EnumerateObject())
                    if ((p.NameEquals("data") || p.NameEquals("models")) && p.Value.ValueKind == JsonValueKind.Array) AddEntries(p.Value);
        }
        catch (JsonException)
        {
        }
        return ids;

        void AddEntries(JsonElement list)
        {
            foreach (var e in list.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.String) { Add(e.GetString()); continue; }
                if (e.ValueKind != JsonValueKind.Object) continue;
                foreach (var key in new[] { "id", "model", "slug", "model_id", "name" })
                    if (e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && IsGrokModel(v.GetString())) { Add(v.GetString()); break; }
            }
        }

        void Add(string? id)
        {
            if (id is not null && IsGrokModel(id) && Agents.AgentModels.IsValidModel(id) && !ids.Contains(id, StringComparer.Ordinal)) ids.Add(id);
        }
    }

    private static ReadOnlySpan<byte> SkipBom(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes[3..] : bytes;

    /// <summary>The body decoded as its Content-Encoding says (none, identity, gzip, br, deflate), at most <paramref name="max"/> bytes.</summary>
    internal static byte[] DecodeBounded(byte[] bytes, string? encoding, int max)
    {
        Stream? decoder = encoding?.Trim().ToLowerInvariant() switch
        {
            null or "" or "identity" => null,
            "gzip" => new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress),
            "br" => new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress),
            "deflate" => new ZLibStream(new MemoryStream(bytes), CompressionMode.Decompress),
            var other => throw new NotSupportedException($"content encoding '{other}' is not supported"),
        };
        if (decoder is null) return bytes;
        using (decoder)
        {
            var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int n;
            while ((n = decoder.Read(buffer)) > 0)
            {
                if (output.Length + n > max) throw new InvalidDataException($"decoded body over {max} bytes");
                output.Write(buffer, 0, n);
            }
            return output.ToArray();
        }
    }

    /// <summary>
    /// Every Content-Encoding the request names, joined: two headers or a list ("gzip, br") are not decoded, so such a
    /// body is refused rather than checked in a form upstream does not read.
    /// </summary>
    private static string? RequestContentEncoding(WireRequest head)
    {
        var values = head.Headers.Where(h => h.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
        return values.Count == 0 ? null : string.Join(",", values);
    }

    /// <summary>Whether this request's reply is grok.yawble.internal's model list, filtered before it is passed on.</summary>
    private static bool IsGrokModelList(string vhost, string method, string path) =>
        IsGrok(vhost) && method == "GET" && path == GrokModelsPath;

    /// <summary>
    /// The Accept-Encoding the model list request goes upstream with, in place of the CLI's: only what
    /// <see cref="DecodeBounded"/> reads, so the reply can always be checked (a CLI that also accepts zstd would
    /// otherwise get a list the gateway cannot read, answered 502).
    /// </summary>
    internal const string GrokModelsAcceptEncoding = "gzip, deflate, br";

    /// <summary>
    /// A 2xx model list from upstream: read whole (bounded), decoded, filtered to Grok ids and sent as one plain JSON
    /// body. A reply too large, not decodable, not JSON or holding no list is answered 502 instead: never passed on unchecked.
    /// The ids a filtered list offers are kept for the model pickers and the run's model check (<see cref="ModelListsSeen"/>).
    /// </summary>
    private async Task<bool> GrokModelListAsync(Stream s, WireRequest head, HttpResponseMessage response, string vhost, string pathAndQuery,
        bool keepAlive, CancellationToken ct)
    {
        var encoding = string.Join(",", response.Content.Headers.ContentEncoding);
        byte[]? filtered = null;
        string? problem;
        try
        {
            var raw = new MemoryStream();
            await using (var from = await response.Content.ReadAsStreamAsync(ct))
            {
                var buffer = new byte[16 * 1024];
                int n;
                while ((n = await from.ReadAsync(buffer, ct)) > 0)
                {
                    if (raw.Length + n > MaxGrokModelsReply) throw new InvalidDataException($"model list over {MaxGrokModelsReply} bytes");
                    raw.Write(buffer, 0, n);
                }
            }
            var json = DecodeBounded(raw.ToArray(), encoding, MaxDecodedBytes);
            filtered = FilterGrokModels(json, out problem);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException || e is IOException && !ct.IsCancellationRequested)
        {
            problem = e.Message;
        }
        _spec.ModelActivity?.Invoke();
        if (filtered is null)
        {
            Write(GatewayEventKinds.UpstreamError, false, vhost, head.Method, pathAndQuery, 502, $"Grok model list not passed on: {problem}");
            await HttpWire.RespondJsonAsync(s, 502, "Bad Gateway", Error("the Grok model list could not be checked for Grok-only models, so it is not passed on"), keepAlive, ct);
            return keepAlive;
        }
        if (GrokListIds(filtered) is { Count: > 0 } offered) _host.ModelLists.Record(vhost, offered);

        var status = (int)response.StatusCode;
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(response.ReasonPhrase ?? HttpWire.Reason(status)).Append("\r\n");
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (HttpWire.HopByHop.Contains(name) || FilteredReplyDropped.Contains(name)) continue;
            foreach (var v in values) sb.Append(name).Append(": ").Append(v).Append("\r\n");
        }
        if (response.Content.Headers.ContentType is null) sb.Append("Content-Type: application/json\r\n");
        sb.Append("Content-Length: ").Append(filtered.Length).Append("\r\n");
        sb.Append("Connection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n\r\n");
        await HttpWire.WriteAsync(s, sb.ToString(), ct);
        await s.WriteAsync(filtered, ct);
        await s.FlushAsync(ct);
        return keepAlive;
    }

    /// <summary>Headers of the upstream list that no longer describe the filtered body sent in its place.</summary>
    private static readonly HashSet<string> FilteredReplyDropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Content-Encoding", "Content-MD5", "Content-Range", "ETag", "Digest", "Transfer-Encoding",
    };
}
