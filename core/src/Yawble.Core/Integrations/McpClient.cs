using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Yawble.Core.Integrations;

/// <summary>
/// A client of one local MCP server over stdio (newline-delimited JSON-RPC): started on this computer when first needed,
/// initialized, then asked for its tools and to call them. Kept running between calls; started again if it exits.
/// The server is the person's own program; its env entries (plain values, and secrets the person gave) are set on its process only.
/// </summary>
public sealed class McpClient(string command, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env = null, Action<string>? log = null) : IMcpClient
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim _start = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _waiting = new();
    private IntegrationChild? _process;
    /// <summary>The file (or, when the lookup found none, the bare name) the process was started from.</summary>
    private string? _startedFrom;
    private long _nextId;
    private readonly StringBuilder _stderr = new();

    /// <summary>The server's tools as it lists them (name, description, inputSchema).</summary>
    public Task<JsonArray> ListToolsAsync(CancellationToken ct) => ListToolsAsync(null, ct);

    /// <summary>
    /// As <see cref="ListToolsAsync(CancellationToken)"/>, from the program the person approved only: <paramref name="approved"/> (a file) is what is
    /// started, without looking it up again; a server already running from another file is refused (<c>program_changed</c>), never asked. Null: any.
    /// </summary>
    internal async Task<JsonArray> ListToolsAsync(string? approved, CancellationToken ct)
    {
        var process = await EnsureStartedAsync(approved, ct);
        var result = await SendAsync(process, "tools/list", new JsonObject(), ct);
        return result["tools"] as JsonArray ?? [];
    }

    /// <summary>Whether this client is for that command with exactly those arguments, and what it runs now, if anything, was started from that file.</summary>
    internal bool IsFor(string file, string forCommand, IReadOnlyList<string> forArgs) =>
        command == forCommand && args.SequenceEqual(forArgs, StringComparer.Ordinal) && (_process is not { HasExited: false } || _startedFrom == file);

    /// <summary>Calls a tool: its content as text, and whether the server said it failed.</summary>
    public async Task<(string Text, bool IsError)> CallToolAsync(string tool, JsonObject arguments, CancellationToken ct)
    {
        var result = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments.DeepClone() }, ct);
        var text = string.Join("\n", (result["content"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(c => c["type"]?.GetValue<string>() == "text" ? c["text"]?.GetValue<string>() ?? "" : $"[{c["type"]?.GetValue<string>() ?? "content"}]"));
        return (text, result["isError"]?.GetValue<bool>() == true);
    }

    private async Task<JsonObject> RequestAsync(string method, JsonObject p, CancellationToken ct)
    {
        var process = await EnsureStartedAsync(null, ct);
        return await SendAsync(process, method, p, ct);
    }

    private async Task<JsonObject> SendAsync(IntegrationChild process, string method, JsonObject p, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var waiting = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = waiting;
        var line = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p }.ToJsonString();
        lock (process) { process.StandardInput.WriteLine(line); process.StandardInput.Flush(); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CallTimeout);
        try
        {
            var reply = await waiting.Task.WaitAsync(limit.Token);
            if (reply["error"] is JsonObject err) throw new McpException(CliRunner.Redact(err["message"]?.GetValue<string>() ?? "the server refused the call"));
            return reply["result"] as JsonObject ?? [];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpException($"the server did not answer {method} within {CallTimeout.TotalMinutes:0} minutes");
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    /// <summary>The server's environment: the configured variables; PATH is extended only when none of them is PATH.</summary>
    internal static void PrepareEnvironment(IDictionary<string, string?> environment, string program, IReadOnlyDictionary<string, string>? env, CliLookupHost host)
    {
        if (env is not null) foreach (var (k, v) in env) environment[k] = v;
        if (env is null || !env.Keys.Any(k => string.Equals(k, "PATH", StringComparison.Ordinal))) CliLookup.ExtendChildPath(environment, program, host);
    }

    /// <summary>The running server, started first when it is not. With <paramref name="approved"/>: that file, or a refusal when another one runs.</summary>
    private async Task<IntegrationChild> EnsureStartedAsync(string? approved, CancellationToken ct)
    {
        if (approved is null && _process is { HasExited: false } running) return running;
        await _start.WaitAsync(ct);
        try
        {
            if (_process is { HasExited: false } now) return approved is null || _startedFrom == approved ? now : throw IntegrationService.ProgramChanged();
            var psi = new ProcessStartInfo(approved ?? CliRunner.Find(command) ?? command)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            PrepareEnvironment(psi.Environment, psi.FileName, env, CliLookupHost.ForThisComputer);
            IntegrationChild process;
            // A child the core owns: it ends with the core, even when the core crashes.
            try { process = IntegrationProcesses.Shared.Start(psi); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new McpException($"could not start {command}: {e.Message}");
            }
            _ = process.Ended.ContinueWith(_ =>
            {
                foreach (var w in _waiting.Values) w.TrySetException(new McpException("the MCP server exited: " + LastError()));
            }, TaskScheduler.Default);
            process.BeginReading(OnLine, l => { if (l is not null) lock (_stderr) { if (_stderr.Length < 8000) _stderr.AppendLine(l); } });
            _process?.Dispose();
            _startedFrom = psi.FileName;
            _process = process;
            var init = await SendAsync(process, "initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "yawble", ["version"] = CoreInfo.Version },
            }, ct);
            lock (process)
            {
                process.StandardInput.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }.ToJsonString());
                process.StandardInput.Flush();
            }
            log?.Invoke($"MCP server {command}: started ({init["serverInfo"]?["name"]?.GetValue<string>() ?? "?"})");
            return process;
        }
        finally
        {
            _start.Release();
        }
    }

    private void OnLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        JsonObject? message;
        try { message = JsonNode.Parse(line) as JsonObject; }
        catch (System.Text.Json.JsonException) { return; } // a server writing logs to stdout: not ours
        if (message?["id"] is JsonValue idv && idv.TryGetValue<long>(out var id) && message["method"] is null && _waiting.TryGetValue(id, out var w))
            w.TrySetResult(message);
    }

    public string LastError()
    {
        lock (_stderr) return CliRunner.Redact(_stderr.ToString()).Trim() is { Length: > 0 } s ? (s.Length > 600 ? s[^600..] : s) : "no message";
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false } p)
        {
            try { p.StandardInput.Close(); } catch (IOException) { }
            try { await p.Ended.WaitAsync(TimeSpan.FromSeconds(3)); } catch (TimeoutException) { }
            if (!p.HasExited) p.Kill();
        }
        _process?.Dispose();
    }
}

public class McpException(string message) : Exception(message);
