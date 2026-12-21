using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ops;

/// <summary>
/// ops.doctor: runs the checks and answers {checks, checkedAt}. ops.doctorLast: the latest finished run's {checks, checkedAt}
/// without running anything (both null before the first run). ops.doctorFix {fix, confirm?, expect?}: runs one fix; the
/// ones that remove or archive answer needsConfirm (with the targets) until called again with confirm true. With expect
/// (the targets the person saw), a run whose targets moved does nothing and answers changed. ops.doctorFix needs
/// full access over the Cloud Link.
/// </summary>
public sealed class DoctorRpc(DoctorService doctor)
{
    public static bool Handles(string method) => method is "ops.doctor" or "ops.doctorLast" or "ops.doctorFix";

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        if (method == "ops.doctor")
        {
            return Result(await doctor.RunWithTimeAsync(ct).ConfigureAwait(false));
        }
        if (method == "ops.doctorLast") return Result(doctor.Last);
        var fix = p?["fix"]?.GetValue<string>() is { Length: > 0 } f ? f : throw new RpcException("bad_params", "fix is required");
        var confirm = p?["confirm"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        var expect = p?["expect"] is JsonArray e ? e.Select(n => n?.GetValue<string>() ?? "").ToList() : null;
        var result = await doctor.RunFixAsync(fix, confirm, ct, expect).ConfigureAwait(false);
        var o = new JsonObject { ["done"] = result.Done, ["needsConfirm"] = result.NeedsConfirm, ["message"] = result.Message };
        if (result.Targets is { } t) o["targets"] = new JsonArray(t.Select(x => (JsonNode?)x).ToArray());
        if (result.Changed) o["changed"] = true;
        return o;
    }

    private static JsonObject Result(DoctorResult? r) => new()
    {
        ["checks"] = r is null ? null : new JsonArray(r.Checks.Select(c => (JsonNode?)Check(c)).ToArray()),
        ["checkedAt"] = r?.CheckedAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// One check. The leftover-run-processes check also carries its processes, one object per line of its detail:
    /// { name, pid, memoryMb, runningForSec, team, member } (empty when there are none). The usage-limits check also
    /// carries limitWaits, one per wait in the detail's order: { who, what, until (ISO UTC, null when it waits on a person),
    /// resetKnown }; its detail names no clock time, so a screen shows until in the viewer's zone.
    /// </summary>
    internal static JsonObject Check(DoctorCheck c)
    {
        var o = new JsonObject
        {
            ["id"] = c.Id,
            ["title"] = c.Title,
            ["status"] = c.Status,
            ["detail"] = c.Detail,
            ["fix"] = Fix(c.Fix),
            ["fixes"] = new JsonArray((c.Fixes ?? []).Select(Fix).ToArray()),
        };
        if (c.Processes is { } processes)
            o["processes"] = new JsonArray([.. processes.Select(p => (JsonNode?)new JsonObject
            {
                ["name"] = p.Name,
                ["pid"] = p.Pid,
                ["memoryMb"] = p.MemoryMb,
                ["runningForSec"] = p.RunningForSec,
                ["team"] = p.Team,
                ["member"] = p.Member,
            })]);
        if (c.LimitWaits is { } waits)
            o["limitWaits"] = new JsonArray([.. waits.Select(w => (JsonNode?)new JsonObject
            {
                ["who"] = w.Who,
                ["what"] = w.What,
                ["until"] = w.Until?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                ["resetKnown"] = w.ResetKnown,
            })]);
        return o;
    }

    private static JsonNode? Fix(DoctorFix? f) => f is null ? null : new JsonObject
    {
        ["id"] = f.Id, ["label"] = f.Label, ["kind"] = f.Kind, ["confirm"] = f.Confirm,
    };
}
