using System.IO.Compression;
using System.Text.Json;

namespace Yawble.Core.Gateway;

/// <summary>What a model call's 2xx body turned out to be, once read to its end.</summary>
internal enum ModelAnswerVerdict
{
    Answer,
    /// <summary>It carries an error.</summary>
    Error,
    /// <summary>Empty, without content, or a stream that stopped before its end.</summary>
    Incomplete,
}

/// <summary>
/// Looks at a model call's 2xx body as the gateway relays it and says at the end whether it was an answer. It reads the
/// three formats the agent CLIs use, as one JSON document or an SSE stream:
/// <list type="bullet">
/// <item>Anthropic Messages: a "content" list; a stream has a content_block_start and ends with message_stop.</item>
/// <item>OpenAI Responses: an "output" list; a stream has response.output* or reasoning events and ends with
///   response.completed (or response.incomplete, the answer cut at its token limit).</item>
/// <item>Chat Completions: "choices" with a message; a stream has deltas and ends with a finish_reason or [DONE].</item>
/// </list>
/// A tool call alone is content. An uncompressed stream is read as it passes, whatever its size. What cannot be read
/// through (a JSON body, a compressed body or one stream line over the cap, an encoding it does not know) counts as an
/// answer: a large complete 2xx must not end a working run.
/// </summary>
internal sealed class ModelAnswerScan(string? contentEncoding, int cap = 4 * 1024 * 1024)
{
    /// <summary>The most a compressed body is unpacked to before it counts as an answer unread.</summary>
    private const long MaxDecoded = 64L * 1024 * 1024;

    private readonly string _encoding = contentEncoding?.Trim().ToLowerInvariant() is { Length: > 0 } e ? e : "identity";
    private readonly MemoryStream _held = new(); // a JSON document, or a compressed body
    private readonly MemoryStream _line = new(); // the stream line being read
    private bool? _json;
    private bool _unread, _skipLine, _error, _content, _ended;

    public void Add(ReadOnlySpan<byte> chunk)
    {
        if (_encoding == "identity") Read(chunk);
        else Hold(chunk);
    }

    public ModelAnswerVerdict End()
    {
        if (_encoding != "identity" && !_unread)
        {
            if (_encoding is not ("gzip" or "br" or "deflate")) _unread = true;
            else if (!Unpack()) return ModelAnswerVerdict.Incomplete;
        }
        if (_json == true && !_unread) Document(_held.ToArray());
        else if (_json == false && _line.Length > 0) Line();
        if (_error) return ModelAnswerVerdict.Error;
        return _unread || _content && _ended ? ModelAnswerVerdict.Answer : ModelAnswerVerdict.Incomplete;
    }

    private void Hold(ReadOnlySpan<byte> chunk)
    {
        if (_unread) return;
        if (_held.Length + chunk.Length > cap)
        {
            _unread = true;
            _held.SetLength(0);
            return;
        }
        _held.Write(chunk);
    }

    private bool Unpack()
    {
        var packed = new MemoryStream(_held.ToArray());
        _held.SetLength(0);
        try
        {
            using Stream from = _encoding switch
            {
                "gzip" => new GZipStream(packed, CompressionMode.Decompress),
                "br" => new BrotliStream(packed, CompressionMode.Decompress),
                _ => new ZLibStream(packed, CompressionMode.Decompress),
            };
            var buffer = new byte[16 * 1024];
            long total = 0;
            int n;
            while ((n = from.Read(buffer)) > 0)
            {
                if ((total += n) > MaxDecoded) { _unread = true; return true; }
                Read(buffer.AsSpan(0, n));
            }
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Unpacked bytes: the first that is not white space (or a byte order mark) says JSON or stream.</summary>
    private void Read(ReadOnlySpan<byte> bytes)
    {
        if (_json is null)
        {
            var start = 0;
            while (start < bytes.Length && bytes[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0xEF or 0xBB or 0xBF) start++;
            if (start == bytes.Length) return;
            bytes = bytes[start..];
            _json = bytes[0] == (byte)'{';
        }
        if (_json == true)
        {
            Hold(bytes);
            return;
        }
        while (!bytes.IsEmpty)
        {
            var end = bytes.IndexOf((byte)'\n');
            var part = end < 0 ? bytes : bytes[..end];
            if (!_skipLine)
            {
                if (_line.Length + part.Length > cap)
                {
                    _unread = _skipLine = true;
                    _line.SetLength(0);
                }
                else _line.Write(part);
            }
            if (end < 0) return;
            if (!_skipLine) Line();
            _skipLine = false;
            bytes = bytes[(end + 1)..];
        }
    }

    private void Line()
    {
        var line = _line.GetBuffer().AsMemory(0, (int)_line.Length);
        var span = line.Span;
        if (span.StartsWith("event:"u8))
        {
            if (span[6..].Trim(" \r"u8).SequenceEqual("error"u8)) _error = true;
        }
        else if (span.StartsWith("data:"u8))
        {
            var data = span[5..].Trim(" \t\r"u8);
            if (data.SequenceEqual("[DONE]"u8)) _ended = true;
            else if (data.Length > 0 && data[0] == (byte)'{') Event(line.Slice(line.Length - span[5..].TrimStart(" \t"u8).Length));
        }
        _line.SetLength(0);
    }

    private void Event(ReadOnlyMemory<byte> data)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(data); }
        catch (JsonException) { return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (Has(root, "error")) _error = true;
            var type = Text(root, "type") ?? "";
            if (type is "error" or "response.failed") _error = true;
            else if (type == "message_stop") _ended = true;
            else if (type == "content_block_start"
                     || type.StartsWith("response.output", StringComparison.Ordinal)
                     || type.StartsWith("response.function_call", StringComparison.Ordinal)
                     || type.StartsWith("response.reasoning", StringComparison.Ordinal)) _content = true;
            else if (type is "response.completed" or "response.incomplete")
            {
                _ended = true;
                if (root.TryGetProperty("response", out var response) && NonEmptyList(response, "output")) _content = true;
            }
            foreach (var choice in Choices(root))
            {
                if (Text(choice, "finish_reason") is { } reason)
                {
                    if (reason == "error") _error = true;
                    else _ended = true;
                }
                if (choice.TryGetProperty("delta", out var delta) && Says(delta)) _content = true;
            }
        }
    }

    private void Document(byte[] bytes)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(bytes); }
        catch (JsonException) { return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (Has(root, "error") || Text(root, "type") == "error" || Text(root, "status") is "failed" or "cancelled") _error = true;
            _content = NonEmptyList(root, "content") || NonEmptyList(root, "output")
                       || Choices(root).Any(c => c.TryGetProperty("message", out var m) && Says(m));
            _ended = true;
        }
    }

    private static bool Has(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);

    private static string? Text(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool NonEmptyList(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0;

    private static IEnumerable<JsonElement> Choices(JsonElement root) =>
        root.TryGetProperty("choices", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
            : [];

    /// <summary>A chat message or delta with more than its role: text, a tool call, a refusal or reasoning.</summary>
    private static bool Says(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object && message.EnumerateObject().Any(p => p.Name != "role" && p.Value.ValueKind switch
        {
            JsonValueKind.String => p.Value.GetString()!.Length > 0,
            JsonValueKind.Array => p.Value.GetArrayLength() > 0,
            JsonValueKind.Object => true,
            _ => false,
        });
}
