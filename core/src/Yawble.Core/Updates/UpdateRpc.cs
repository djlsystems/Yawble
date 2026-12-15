using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;

namespace Yawble.Core.Updates;

/// <summary>
/// updates.status (also for cloud viewers), and what changes or installs: updates.check, updates.download,
/// updates.setAuto and updates.installer (the verified installer the window quits and runs), for the person in the app's
/// window on this computer, or a Cloud Link viewer with full access.
/// </summary>
public sealed class UpdateRpc(UpdateService updates, AutoRestart? auto = null)
{
    public static bool Handles(string method) => method.StartsWith("updates.", StringComparison.Ordinal);

    public const string LocalOnly = "the app is updated by the person, in its window on this computer";

    /// <summary>
    /// The automatic restart's calls (updates.autoStatus, a read for every viewer, is not among them): only the app's own
    /// window sets or drives it; a cloud viewer sees the setting read-only.
    /// </summary>
    private static readonly HashSet<string> AutoWindowOnly = new(StringComparer.Ordinal)
    {
        "updates.setAutoRestart", "updates.windowInput", "updates.autoNotNow", "updates.autoRestartNow", "updates.autoBegin", "updates.autoDismiss",
    };

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        if (method is not ("updates.status" or "updates.autoStatus") && Actor.Current is { Via: not Actor.App } who && !Link.RemoteAccess.Permits(who))
            throw new RpcException("forbidden", who.Via == Actor.Cloud ? Link.RemoteAccess.ReadOnlyRefusal : LocalOnly);
        if (AutoWindowOnly.Contains(method) && Actor.Current is { Via: not Actor.App })
            throw new RpcException("forbidden", AutoRestart.LocalOnly);
        try
        {
            if (method.StartsWith("updates.auto", StringComparison.Ordinal) || method is "updates.setAutoRestart" or "updates.windowInput")
            {
                var a = auto ?? throw new RpcException("unknown_method", $"no method named '{method}'");
                if (method == "updates.autoStatus" && a.NeedsLook()) await a.TickAsync(ct).ConfigureAwait(false);
                return method switch
                {
                    "updates.autoStatus" => a.Status(),
                    "updates.setAutoRestart" => a.Set(p?["on"]?.GetValue<bool>() ?? throw new RpcException("bad_params", "on is required")),
                    "updates.windowInput" => a.WindowInput(p?["otherSessions"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null),
                    "updates.autoNotNow" => a.NotNow(),
                    "updates.autoRestartNow" => a.RestartNow(),
                    "updates.autoBegin" => a.Begin(),
                    "updates.autoDismiss" => a.DismissUpdatedItself(),
                    _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
                };
            }
            return method switch
            {
                "updates.status" => updates.Status(),
                "updates.check" => await updates.CheckAsync(download: updates.Auto(), ct).ConfigureAwait(false),
                "updates.download" => await updates.DownloadAsync(ct).ConfigureAwait(false),
                "updates.setAuto" => SetAuto(p),
                "updates.installer" => updates.Installer(),
                _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
            };
        }
        catch (InvalidOperationException e)
        {
            throw new RpcException("unavailable", e.Message);
        }
    }

    private JsonNode SetAuto(JsonObject? p)
    {
        updates.SetAuto(p?["on"]?.GetValue<bool>() ?? throw new RpcException("bad_params", "on is required"));
        return updates.Status();
    }
}
