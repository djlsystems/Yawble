using System.Text.Json.Nodes;

namespace Yawble.Core.Ops;

/// <summary>
/// ops.kernelMemory: the watchdog's status { state, pagedPoolMb, fmfnMb, percentOfRam, uptimeSeconds, warnPercent,
/// holdPercent, override } (state exactly "ok", "warn", "hold" or "not-applicable"; fmfnMb null when unknown).
/// ops.kernelMemoryOverride: Run anyway, then the same object.
/// </summary>
public sealed class KernelMemoryRpc(KernelMemoryWatchdog watchdog)
{
    public static bool Handles(string method) => method is "ops.kernelMemory" or "ops.kernelMemoryOverride";

    public Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct) =>
        Task.FromResult<JsonNode?>(method switch
        {
            "ops.kernelMemory" => ToJson(watchdog.Current),
            "ops.kernelMemoryOverride" => ToJson(watchdog.Override()),
            _ => throw new Ipc.RpcException("unknown_method", $"no method named '{method}'"),
        });

    public static JsonObject ToJson(KernelMemoryStatus s) => new()
    {
        ["state"] = s.State,
        ["pagedPoolMb"] = s.PagedPoolMb,
        ["fmfnMb"] = s.FmfnMb,
        ["percentOfRam"] = s.PercentOfRam,
        ["uptimeSeconds"] = s.UptimeSeconds,
        ["warnPercent"] = s.WarnPercent,
        ["holdPercent"] = s.HoldPercent,
        ["override"] = s.OverrideActive,
    };

    /// <summary>The hold reason as it goes on the wire: { pagedPoolMb, percentOfRam, holdPercent }, under kernelMemoryHold.</summary>
    public static JsonObject HoldJson(KernelMemoryHold h) => new()
    {
        ["pagedPoolMb"] = h.PagedPoolMb,
        ["percentOfRam"] = h.PercentOfRam,
        ["holdPercent"] = h.HoldPercent,
    };
}
