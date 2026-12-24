using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Policy;

/// <summary>A policy document or save was refused; every reason is listed.</summary>
public class PolicyException(IReadOnlyList<string> errors)
    : Exception("policy refused: " + string.Join("; ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>
/// <see cref="PolicyStore.AddTeamHost"/> or <see cref="PolicyStore.AddTeamFolder"/> wrote nothing because the team's members are not the ones it was given (one hired
/// or removed since the list was built): the caller builds the list again, with each member's run layout, and calls again.
/// </summary>
public sealed class TeamMembersChangedException(long teamId, IReadOnlyList<long> given, IReadOnlyList<long> current)
    : PolicyException([$"the team's members changed while it was checked (checked {Ids(given)}, now {Ids(current)}); nothing was written"])
{
    public long TeamId { get; } = teamId;
    public IReadOnlyList<long> Given { get; } = given;
    public IReadOnlyList<long> Current { get; } = current;

    private static string Ids(IReadOnlyList<long> ids) => ids.Count == 0 ? "none" : string.Join(", ", ids);
}

public sealed record FilesystemPolicy(
    IReadOnlyList<string> GrantableRoots,
    IReadOnlyList<string> Readonly,
    IReadOnlyList<string> Readwrite,
    IReadOnlyList<string> Denied);

public sealed record NetworkPolicy(IReadOnlyList<string> AllowHosts);

/// <summary>
/// A run's compute limits, the same on every OS. The core ends a run at either timeout and at the disk quota
/// (<see cref="DiskMb"/>: the member's folders, measured while the run runs and once when it ends; null is no quota).
/// A run has no memory, CPU or process cap of its own: runs start below normal priority, and the app-wide memory budget
/// (<see cref="AppPolicy.RunMemoryMb"/>) decides when a run may start.
/// </summary>
public sealed record ComputePolicy(int IdleTimeoutSec, int WallTimeoutSec, int? DiskMb = null);

public sealed record UiPolicy(string Clipboard);

/// <summary>
/// app.*: the global run limit, the backend, how many runs may hold the heavy-work lease at once (1-16, default 1), and
/// the memory for agent runs (<see cref="RunMemoryMb"/>, MB; null is the default, <see cref="RunMemoryBudget.DefaultMb"/>),
/// and the kernel paged pool thresholds as a percent of physical memory (<see cref="KernelPoolWarnPercent"/>, default 25;
/// <see cref="KernelPoolHoldPercent"/>, default 40; null is the default; 5..95 with warn below hold).
/// </summary>
public sealed record AppPolicy(int MaxConcurrentAgents, string Backend, int HeavyWorkAtOnce = 1, int? RunMemoryMb = null,
    int? KernelPoolWarnPercent = null, int? KernelPoolHoldPercent = null)
{
    public const int DefaultKernelPoolWarnPercent = 25;
    public const int DefaultKernelPoolHoldPercent = 40;
    public const int MinKernelPoolPercent = 5;
    public const int MaxKernelPoolPercent = 95;

    /// <summary>The warn threshold in force: the saved value, else <see cref="DefaultKernelPoolWarnPercent"/>.</summary>
    public int KernelPoolWarn => KernelPoolWarnPercent ?? DefaultKernelPoolWarnPercent;

    /// <summary>The hold threshold in force: the saved value, else <see cref="DefaultKernelPoolHoldPercent"/>.</summary>
    public int KernelPoolHold => KernelPoolHoldPercent ?? DefaultKernelPoolHoldPercent;
}

/// <summary>Keys a policy document may carry that are read without error and never kept (gone after the next save).</summary>
internal static class IgnoredKeys
{
    /// <summary>The per-run memory, CPU and process caps, retired from compute.*.</summary>
    public static readonly string[] Compute = ["memoryMb", "cpuPercent", "maxProcesses"];

    /// <summary>What policy.getGlobal adds to app.* (computed, never stored): ignored when a window sends it back.</summary>
    public static readonly string[] App = ["runMemoryDefaultMb", "machineMemoryMb"];
}

/// <summary>policy_global: one row.</summary>
public sealed record GlobalPolicy(FilesystemPolicy Filesystem, NetworkPolicy Network, ComputePolicy Compute, UiPolicy Ui, AppPolicy App)
{
    public static GlobalPolicy Default { get; } = new(
        // The personal folders are denied too: on Windows the drive root is
        // enumerable (microsoft/mxc#1676), so their names would otherwise be listable; a deny keeps them closed.
        new FilesystemPolicy(["~/src"], [], [],
            ["~/.ssh", "~/.aws", "~/.config/gh", "~/Desktop", "~/Documents", "~/Downloads", "~/Music", "~/OneDrive", "~/Pictures", "~/Videos"]),
        new NetworkPolicy([]),
        new ComputePolicy(IdleTimeoutSec: 1800, WallTimeoutSec: 7200),
        new UiPolicy("none"),
        new AppPolicy(MaxConcurrentAgents: 8, Backend: "default"));

    public static GlobalPolicy Parse(string json)
    {
        var r = new DocReader("global");
        var root = r.Root(json);
        if (root is null) throw new PolicyException(r.Errors);
        r.Only(root, "", "filesystem", "network", "compute", "ui", "app");
        var fs = r.Obj(root, "filesystem");
        var net = r.Obj(root, "network");
        var compute = r.Obj(root, "compute");
        var ui = r.Obj(root, "ui");
        var app = r.Obj(root, "app");
        r.Only(fs, "filesystem.", "grantableRoots", "readonly", "readwrite", "denied");
        r.Only(net, "network.", "allowHosts");
        r.Only(compute, "compute.", ["idleTimeoutSec", "wallTimeoutSec", "diskMb", .. IgnoredKeys.Compute]);
        r.Only(ui, "ui.", "clipboard");
        r.Only(app, "app.", ["maxConcurrentAgents", "backend", "heavyWorkAtOnce", "runMemoryMb", "kernelPoolWarnPercent", "kernelPoolHoldPercent", .. IgnoredKeys.App]);
        var d = Default;
        var policy = new GlobalPolicy(
            new FilesystemPolicy(
                r.Strings(fs, "filesystem.grantableRoots") ?? d.Filesystem.GrantableRoots,
                r.Strings(fs, "filesystem.readonly") ?? d.Filesystem.Readonly,
                r.Strings(fs, "filesystem.readwrite") ?? d.Filesystem.Readwrite,
                r.Strings(fs, "filesystem.denied") ?? d.Filesystem.Denied),
            new NetworkPolicy(r.Strings(net, "network.allowHosts") ?? d.Network.AllowHosts),
            new ComputePolicy(
                r.Int(compute, "compute.idleTimeoutSec") ?? d.Compute.IdleTimeoutSec,
                r.Int(compute, "compute.wallTimeoutSec") ?? d.Compute.WallTimeoutSec,
                r.Int(compute, "compute.diskMb")),
            new UiPolicy(r.String(ui, "ui.clipboard") ?? d.Ui.Clipboard),
            new AppPolicy(r.Int(app, "app.maxConcurrentAgents") ?? d.App.MaxConcurrentAgents, r.String(app, "app.backend") ?? d.App.Backend,
                r.Int(app, "app.heavyWorkAtOnce") ?? d.App.HeavyWorkAtOnce, r.Int(app, "app.runMemoryMb"),
                r.Int(app, "app.kernelPoolWarnPercent"), r.Int(app, "app.kernelPoolHoldPercent")));
        if (r.Errors.Count > 0) throw new PolicyException(r.Errors);
        return policy;
    }

    public JsonObject ToJson()
    {
        var compute = new JsonObject
        {
            ["idleTimeoutSec"] = Compute.IdleTimeoutSec,
            ["wallTimeoutSec"] = Compute.WallTimeoutSec,
        };
        if (Compute.DiskMb is { } dm) compute["diskMb"] = dm;
        var app = new JsonObject { ["maxConcurrentAgents"] = App.MaxConcurrentAgents, ["backend"] = App.Backend, ["heavyWorkAtOnce"] = App.HeavyWorkAtOnce };
        if (App.RunMemoryMb is { } rm) app["runMemoryMb"] = rm;
        if (App.KernelPoolWarnPercent is { } kw) app["kernelPoolWarnPercent"] = kw;
        if (App.KernelPoolHoldPercent is { } kh) app["kernelPoolHoldPercent"] = kh;
        return new JsonObject
        {
            ["filesystem"] = new JsonObject
            {
                ["grantableRoots"] = DocReader.Array(Filesystem.GrantableRoots),
                ["readonly"] = DocReader.Array(Filesystem.Readonly),
                ["readwrite"] = DocReader.Array(Filesystem.Readwrite),
                ["denied"] = DocReader.Array(Filesystem.Denied),
            },
            ["network"] = new JsonObject { ["allowHosts"] = DocReader.Array(Network.AllowHosts) },
            ["compute"] = compute,
            ["ui"] = new JsonObject { ["clipboard"] = Ui.Clipboard },
            ["app"] = app,
        };
    }
}

public enum PatchKind
{
    /// <summary>member_policy.override_json: may only tighten.</summary>
    Override,

    /// <summary>member_policy.loosen_json: saved only by the person, after a confirmation.</summary>
    Loosen,
}

public sealed record FilesystemPatch(IReadOnlyList<string>? Readonly = null, IReadOnlyList<string>? Readwrite = null, IReadOnlyList<string>? Denied = null);

public sealed record NetworkPatch(IReadOnlyList<string>? AllowHosts = null);

public sealed record ComputePatch(int? IdleTimeoutSec = null, int? WallTimeoutSec = null, int? DiskMb = null);

public sealed record UiPatch(string? Clipboard = null);

/// <summary>A per-agent override or loosen block: the global shape, every field optional.</summary>
public sealed record PolicyPatch(FilesystemPatch? Filesystem = null, NetworkPatch? Network = null, ComputePatch? Compute = null, UiPatch? Ui = null)
{
    public static PolicyPatch Empty { get; } = new();

    public bool IsEmpty =>
        (Filesystem is null || (Filesystem.Readonly is null && Filesystem.Readwrite is null && Filesystem.Denied is null))
        && (Network?.AllowHosts is null)
        && (Compute is null || Compute == new ComputePatch())
        && (Ui?.Clipboard is null);

    public static PolicyPatch Parse(string? json, PatchKind kind)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        var name = kind == PatchKind.Override ? "override" : "loosen";
        var r = new DocReader(name);
        var root = r.Root(json);
        if (root is null) throw new PolicyException(r.Errors);
        if (root.ContainsKey("app"))
            r.Errors.Add($"{name}: app.* is set only in the global policy and is never overridable");
        if (kind == PatchKind.Loosen && root.ContainsKey("ui"))
            r.Errors.Add("loosen: ui cannot be loosened");
        r.Only(root, "", "filesystem", "network", "compute", "ui", "app");
        var fs = r.Obj(root, "filesystem");
        if (fs is not null && fs.ContainsKey("grantableRoots"))
            r.Errors.Add($"{name}: filesystem.grantableRoots is set only in the global policy");
        if (kind == PatchKind.Loosen && fs is not null && fs.ContainsKey("denied"))
            r.Errors.Add("loosen: filesystem.denied cannot be changed by a loosen block (no deny can be removed)");
        r.Only(fs, "filesystem.", "readonly", "readwrite", "denied", "grantableRoots");
        var net = r.Obj(root, "network");
        r.Only(net, "network.", "allowHosts");
        var compute = r.Obj(root, "compute");
        r.Only(compute, "compute.", ["idleTimeoutSec", "wallTimeoutSec", "diskMb", .. IgnoredKeys.Compute]);
        var ui = kind == PatchKind.Override ? r.Obj(root, "ui") : null;
        r.Only(ui, "ui.", "clipboard");

        var patch = new PolicyPatch(
            fs is null ? null : new FilesystemPatch(
                r.Strings(fs, "filesystem.readonly"),
                r.Strings(fs, "filesystem.readwrite"),
                kind == PatchKind.Override ? r.Strings(fs, "filesystem.denied") : null),
            net is null ? null : new NetworkPatch(r.Strings(net, "network.allowHosts")),
            compute is null ? null : new ComputePatch(
                r.Int(compute, "compute.idleTimeoutSec"),
                r.Int(compute, "compute.wallTimeoutSec"),
                r.Int(compute, "compute.diskMb")),
            ui is null ? null : new UiPatch(r.String(ui, "ui.clipboard")));
        if (r.Errors.Count > 0) throw new PolicyException(r.Errors);
        return patch;
    }

    public JsonObject ToJson()
    {
        var root = new JsonObject();
        if (Filesystem is { } fs)
        {
            var o = new JsonObject();
            if (fs.Readonly is not null) o["readonly"] = DocReader.Array(fs.Readonly);
            if (fs.Readwrite is not null) o["readwrite"] = DocReader.Array(fs.Readwrite);
            if (fs.Denied is not null) o["denied"] = DocReader.Array(fs.Denied);
            if (o.Count > 0) root["filesystem"] = o;
        }
        if (Network?.AllowHosts is { } hosts) root["network"] = new JsonObject { ["allowHosts"] = DocReader.Array(hosts) };
        if (Compute is { } c)
        {
            var o = new JsonObject();
            if (c.IdleTimeoutSec is { } i) o["idleTimeoutSec"] = i;
            if (c.WallTimeoutSec is { } w) o["wallTimeoutSec"] = w;
            if (c.DiskMb is { } dm) o["diskMb"] = dm;
            if (o.Count > 0) root["compute"] = o;
        }
        if (Ui?.Clipboard is { } clip) root["ui"] = new JsonObject { ["clipboard"] = clip };
        return root;
    }
}

/// <summary>Strict reader: unknown fields and wrong types are errors, with a dotted path in each message.</summary>
internal sealed class DocReader(string document)
{
    public List<string> Errors { get; } = [];

    public JsonObject? Root(string json)
    {
        try
        {
            var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            if (node is JsonObject o) return o;
            Errors.Add($"{document}: must be a JSON object");
        }
        catch (JsonException e)
        {
            Errors.Add($"{document}: not valid JSON ({e.Message})");
        }
        return null;
    }

    public void Only(JsonObject? o, string prefix, params string[] allowed)
    {
        if (o is null) return;
        foreach (var key in o.Select(p => p.Key))
            if (!allowed.Contains(key, StringComparer.Ordinal))
                Errors.Add($"{document}: unknown field {prefix}{key}");
    }

    public JsonObject? Obj(JsonObject? parent, string key)
    {
        if (parent is null || !parent.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonObject o) return o;
        Errors.Add($"{document}: {key} must be an object");
        return null;
    }

    public IReadOnlyList<string>? Strings(JsonObject? parent, string path)
    {
        var key = path[(path.LastIndexOf('.') + 1)..];
        if (parent is null || !parent.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is not JsonArray a)
        {
            Errors.Add($"{document}: {path} must be an array of strings");
            return null;
        }
        var list = new List<string>();
        foreach (var item in a)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s)) list.Add(s);
            else Errors.Add($"{document}: {path} must contain only strings");
        }
        return list;
    }

    public int? Int(JsonObject? parent, string path)
    {
        var key = path[(path.LastIndexOf('.') + 1)..];
        if (parent is null || !parent.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v && v.TryGetValue<int>(out var i)) return i;
        if (node is JsonValue d && d.TryGetValue<double>(out var dbl) && dbl == Math.Floor(dbl) && dbl is >= int.MinValue and <= int.MaxValue) return (int)dbl;
        Errors.Add($"{document}: {path} must be an integer");
        return null;
    }

    public string? String(JsonObject? parent, string path)
    {
        var key = path[(path.LastIndexOf('.') + 1)..];
        if (parent is null || !parent.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        Errors.Add($"{document}: {path} must be a string");
        return null;
    }

    public static JsonArray Array(IEnumerable<string> items) => new(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
}
