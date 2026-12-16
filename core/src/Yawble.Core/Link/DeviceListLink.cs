using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

/// <summary>
/// The browser list over the Cloud Link: the hello lists the <c>deviceList</c> capability, the computer sends
/// <c>devices.report</c> when the link comes up and after every change to the enrolled set (never twice the same), and
/// takes <c>device.remove {user, kid}</c> from the site (a removal that waited for the computer to come online), answering
/// each with <c>device.remove.result {kid, status, code}</c>. Only the named person's own browser is removed.
/// </summary>
public sealed class DeviceListLink
{
    public const string Cap = "deviceList";

    private readonly DeviceKeys _devices;
    private readonly Lock _gate = new();
    private Func<JsonObject, Task>? _send;
    private string? _lastSent;

    public DeviceListLink(DeviceKeys devices) => _devices = devices;

    /// <summary>Whether a site message is one this class takes.</summary>
    public static bool IsSiteMessage(string? type) => type == DeviceKeys.RemoveMethod;

    /// <summary>The link is up: the whole list goes once.</summary>
    public async Task ConnectedAsync(Func<JsonObject, Task> send)
    {
        lock (_gate)
        {
            _send = send;
            _lastSent = null;
        }
        await ChangedAsync().ConfigureAwait(false);
    }

    public void Disconnected()
    {
        lock (_gate) _send = null;
    }

    /// <summary>The enrolled set changed: send the report when it differs from the last one sent.</summary>
    public async Task ChangedAsync()
    {
        Func<JsonObject, Task>? send;
        lock (_gate) send = _send;
        if (send is null) return;
        var report = _devices.BuildReport();
        var key = report.ToJsonString();
        lock (_gate)
        {
            if (key == _lastSent) return;
            _lastSent = key;
        }
        try { await send(report).ConfigureAwait(false); }
        catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>A site message <c>device.remove {user, kid, id?}</c>: removes the person's own key and answers.</summary>
    public async Task HandleAsync(JsonObject message)
    {
        Func<JsonObject, Task>? send;
        lock (_gate) send = _send;
        var kid = Text(message["kid"]);
        var user = Text(message["user"]);
        var result = user is null
            ? new JsonObject { ["kid"] = kid, ["status"] = "refused", ["code"] = "no_user" }
            : _devices.RemoveOwn(user, kid);
        var answer = new JsonObject { ["type"] = DeviceKeys.RemoveResultType };
        if (message["id"] is JsonValue id) answer["id"] = id.DeepClone();
        foreach (var (k, v) in result) answer[k] = v?.DeepClone();
        if (send is null) return;
        try { await send(answer).ConfigureAwait(false); }
        catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
}
