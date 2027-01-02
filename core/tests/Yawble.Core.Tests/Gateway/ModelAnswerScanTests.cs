using System.IO.Compression;
using System.Text;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>What counts as a model's answer in each of the three formats.</summary>
public class ModelAnswerScanTests
{
    private static string Read(byte[] body, string? encoding = null, int cap = 4 * 1024 * 1024)
    {
        var scan = new ModelAnswerScan(encoding, cap);
        // In small pieces, as a stream arrives: lines are split anywhere.
        for (var i = 0; i < body.Length; i += 7) scan.Add(body.AsSpan(i, Math.Min(7, body.Length - i)));
        return scan.End().ToString();
    }

    private static string Read(string body) => Read(Encoding.UTF8.GetBytes(body));

    [Theory]
    // Anthropic messages
    [InlineData("""{"type":"message","content":[{"type":"tool_use","name":"Bash"}],"stop_reason":"tool_use"}""", "Answer")]
    [InlineData("""{"type":"message","content":[]}""", "Incomplete")]
    [InlineData("""{"type":"error","error":{"type":"overloaded_error"}}""", "Error")]
    [InlineData("data: {\"type\":\"content_block_start\"}\r\n\r\ndata: {\"type\":\"message_stop\"}\r\n\r\n", "Answer")]
    [InlineData("data: {\"type\":\"message_start\"}\n\ndata: {\"type\":\"message_stop\"}\n\n", "Incomplete")]
    [InlineData("data: {\"type\":\"content_block_start\"}\n\nevent: error\ndata: {}\n\ndata: {\"type\":\"message_stop\"}\n\n", "Error")]
    // OpenAI responses
    [InlineData("""{"status":"completed","error":null,"output":[{"type":"function_call"}]}""", "Answer")]
    [InlineData("""{"status":"failed","error":{"code":"server_error"},"output":[]}""", "Error")]
    [InlineData("data: {\"type\":\"response.output_item.done\"}\n\ndata: {\"type\":\"response.completed\",\"response\":{\"error\":null,\"output\":[]}}\n\n", "Answer")]
    [InlineData("data: {\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"function_call\"}]}}\n\n", "Answer")]
    [InlineData("data: {\"type\":\"response.output_text.delta\",\"delta\":\"a\"}\n\n", "Incomplete")]
    [InlineData("data: {\"type\":\"response.failed\",\"response\":{}}\n\n", "Error")]
    // chat completions
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"1"}]},"finish_reason":"tool_calls"}]}""", "Answer")]
    [InlineData("""{"choices":[]}""", "Incomplete")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0}]}}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n", "Answer")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\ndata: [DONE]", "Answer")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n", "Incomplete")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"\"}}]}\n\ndata: [DONE]\n\n", "Incomplete")]
    [InlineData("data: {\"error\":{\"message\":\"upstream\"}}\n\ndata: [DONE]\n\n", "Error")]
    [InlineData("", "Incomplete")]
    public void TheBody_IsAnAnswerAnErrorOrNeither(string body, string expected) => Assert.Equal(expected, Read(body));

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    [InlineData("deflate")]
    public void ACompressedBody_IsReadUnpacked(string encoding)
    {
        var packed = new MemoryStream();
        using (Stream z = encoding switch
        {
            "gzip" => new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true),
            "br" => new BrotliStream(packed, CompressionLevel.Fastest, leaveOpen: true),
            _ => new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true),
        })
            z.Write("data: {\"type\":\"content_block_start\"}\n\ndata: {\"type\":\"message_stop\"}\n\n"u8);
        Assert.Equal("Answer", Read(packed.ToArray(), encoding));
    }

    [Fact]
    public void WhatIsTooLargeToReadThrough_CountsAsAnAnswer()
    {
        var text = new string('a', 500);
        var json = Encoding.UTF8.GetBytes($$"""{"type":"message","content":[{"type":"text","text":"{{text}}"}]}""");
        Assert.Equal("Answer", Read(json, cap: 100));
        Assert.Equal("Answer", Read(Encoding.UTF8.GetBytes($"data: {{\"type\":\"response.completed\",\"x\":\"{text}\"}}\n\n"), cap: 100));
        Assert.Equal("Answer", Read(json, "zstd")); // an encoding the gateway does not read

        // An uncompressed stream has no size limit: its end and an error are still seen.
        var delta = $"data: {{\"type\":\"content_block_start\",\"x\":\"{text[..50]}\"}}\n\n";
        var many = string.Concat(Enumerable.Repeat(delta, 20));
        Assert.Equal("Incomplete", Read(Encoding.UTF8.GetBytes(many), cap: 100));
        Assert.Equal("Error", Read(Encoding.UTF8.GetBytes(many + "event: error\n\n"), cap: 100));
    }

    [Theory]
    [InlineData("POST", "/v1/messages", true)]
    [InlineData("POST", "/v1/responses", true)]
    [InlineData("POST", "/v1/chat/completions", true)]
    [InlineData("POST", "/responses", true)]
    [InlineData("POST", "/chat/completions", true)]
    [InlineData("POST", "/backend-api/codex/responses", true)]
    [InlineData("POST", "/v1/messages/count_tokens", false)]
    [InlineData("POST", "/auto", false)]
    [InlineData("POST", "/mcp/readonly", false)]
    [InlineData("GET", "/v1/models", false)]
    public void OnlyAModelCall_IsWatched(string method, string path, bool watched) => Assert.Equal(watched, RunGateway.IsModelCall(method, path));

    [Fact]
    public void EveryPostOnAModelHost_IsAModelCallOrOneOfTheKnownOthers()
    {
        var others = Vhosts.PathAllowlists.Values.SelectMany(v => v).Where(p => p.Method == "POST" && !RunGateway.IsModelCall(p.Method, p.Path))
            .Select(p => p.Path).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(["/auto", "/mcp/readonly", "/v1/messages/count_tokens"], others);
    }
}
