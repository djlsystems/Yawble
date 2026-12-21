using System.Text.Json.Nodes;

namespace Yawble.Core.Tasks;

/// <summary>
/// An approval as it moves with its team to another computer: the command as approved (without what only made sense
/// on the source: the team's number, the program's full path, the folder and the Connections' ids), the program's
/// binary by its bytes, and the pinned files. On the destination it covers a run only once what would run there matches
/// it (<see cref="ApprovalPin.Check"/>); otherwise the person is asked again, with the reason.
/// </summary>
public sealed record CarriedPin
{
    /// <summary>The definition and files hash a carried approval is stored with: it matches no evaluation, so only the pin check can make it cover a run.</summary>
    public const string Unmatched = "carried";

    /// <summary>The computer it was approved on, as the person knows it (shown in the reason). Null: not known.</summary>
    public string? From { get; init; }

    /// <summary>The portable command (<see cref="ApprovalPin.Portable"/>).</summary>
    public string Command { get; init; } = "{}";

    /// <summary>The program as written in the entry (a name on the PATH, or a path).</summary>
    public string Program { get; init; } = "";

    /// <summary>The full path the program resolved to on the source computer.</summary>
    public string? ProgramPath { get; init; }

    /// <summary>The program's bytes there ("sha256:..."); null when it is a script of the repository (pinned among the files) or could not be read.</summary>
    public string? ProgramId { get; init; }

    public string PinMode { get; init; } = PinModes.Files;

    /// <summary>The commit it was approved at (a program in a repository), else null.</summary>
    public string? Commit { get; init; }

    /// <summary>The pinned files: a repository's by their path in it and git blob, a file outside by its full path and "sha256:..." of its bytes.</summary>
    public IReadOnlyList<(string Path, string Blob)> Files { get; init; } = [];

    public string ToJson() => new JsonObject
    {
        ["from"] = From,
        ["command"] = JsonNode.Parse(Command),
        ["program"] = Program,
        ["programPath"] = ProgramPath,
        ["programId"] = ProgramId,
        ["pinMode"] = PinMode,
        ["commit"] = Commit,
        ["files"] = new JsonArray(Files.Select(f => (JsonNode?)new JsonObject { ["path"] = f.Path, ["blob"] = f.Blob }).ToArray()),
    }.ToJsonString();

    public static CarriedPin Parse(string json)
    {
        var o = JsonNode.Parse(json)!.AsObject();
        return new CarriedPin
        {
            From = o["from"]?.GetValue<string>(),
            Command = o["command"]?.ToJsonString() ?? "{}",
            Program = o["program"]?.GetValue<string>() ?? "",
            ProgramPath = o["programPath"]?.GetValue<string>(),
            ProgramId = o["programId"]?.GetValue<string>(),
            PinMode = o["pinMode"]?.GetValue<string>() ?? PinModes.Files,
            Commit = o["commit"]?.GetValue<string>(),
            Files = [.. (o["files"] as JsonArray ?? []).Select(n => (n!["path"]!.GetValue<string>(), n["blob"]!.GetValue<string>()))],
        };
    }
}

/// <summary>The approval pin check: whether what would run on this computer is what was approved on another.</summary>
public static class ApprovalPin
{
    /// <summary>
    /// The command as it moves: <see cref="TaskPinning.Definition"/> with the program as written instead of its full path,
    /// no team number and no folder (folders are mapped through the team's bindings), and each secret's place by its
    /// Connection's name only (a Connection made or carried on the destination gets a new id).
    /// </summary>
    public static string Portable(HostTaskDef d)
    {
        var portable = d with
        {
            Folder = null,
            EnvFromConnections = [.. d.EnvFromConnections.Select(b => b with { ConnectionId = "" })],
        };
        var node = JsonNode.Parse(TaskPinning.Definition(0, portable, d.Program.Trim()).Json)!.AsObject();
        node.Remove("team");
        return node.ToJsonString();
    }

    /// <summary>"sha256:..." of a file's bytes, or null when it cannot be read.</summary>
    public static string? ProgramId(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try { return TaskPinning.ContentId(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The pin of what an evaluation would run, to carry it to another computer (the program read by its bytes now).</summary>
    public static CarriedPin Of(TaskEvaluation eval, string? from) => new()
    {
        From = from,
        Command = Portable(eval.Task.Def),
        Program = eval.Task.Def.Program.Trim(),
        ProgramPath = eval.ProgramResolved,
        ProgramId = eval.ProgramRelative is null ? ProgramId(eval.ProgramResolved) : null,
        PinMode = eval.Task.Def.PinMode,
        Commit = eval.InRepo ? eval.Commit : null,
        Files = eval.Pins.Files,
    };

    /// <summary>
    /// Empty when what <paramref name="eval"/> would run here is what <paramref name="pin"/> approved; otherwise each reason
    /// it differs, in the person's words: the command, the program's binary, the commit, or a pinned file.
    /// </summary>
    /// <param name="programId">Reads a program's bytes ("sha256:..."); tests pass their own. Null: <see cref="ProgramId"/>.</param>
    public static IReadOnlyList<string> Check(CarriedPin pin, TaskEvaluation eval, Func<string, string?>? programId = null)
    {
        var reasons = new List<string>();

        var was = JsonNode.Parse(pin.Command) as JsonObject ?? [];
        var now = JsonNode.Parse(Portable(eval.Task.Def))!.AsObject();
        var fields = was.Select(kv => kv.Key).Union(now.Select(kv => kv.Key))
            .Where(k => was[k]?.ToJsonString() != now[k]?.ToJsonString()).Order(StringComparer.Ordinal).ToList();
        if (fields.Count > 0) reasons.Add($"the command differs from the one approved ({string.Join(", ", fields)})");

        var from = pin.From is { Length: > 0 } f ? $" on {f}" : " on the other computer";
        // A script of the repository is pinned among the files by its blob; any other program by its bytes.
        if (eval.ProgramRelative is null)
        {
            var here = (programId ?? ProgramId)(eval.ProgramResolved);
            var differs = pin.ProgramId is not null
                ? !string.Equals(here, pin.ProgramId, StringComparison.Ordinal)
                : !string.Equals(Path.GetFileName(eval.ProgramResolved), Path.GetFileName(pin.ProgramPath ?? pin.Program), StringComparison.OrdinalIgnoreCase);
            if (differs)
                reasons.Add($"the program '{pin.Program}' resolves to a different binary on this computer ({eval.ProgramResolved}{Id(here)}) "
                    + $"than the one approved{from} ({pin.ProgramPath ?? pin.Program}{Id(pin.ProgramId)})");
        }

        if (pin.PinMode == PinModes.Commit || eval.Task.Def.PinMode == PinModes.Commit)
        {
            if (!string.Equals(pin.Commit, eval.Commit, StringComparison.Ordinal))
                reasons.Add($"the repository is at commit {TaskPinning.Short(eval.Commit)}, and the approval was for commit {TaskPinning.Short(pin.Commit ?? "")}");
        }
        else
        {
            reasons.AddRange(FileReasons(pin, eval));
        }
        return reasons;
    }

    private static string Id(string? id) => id is { Length: > 7 } ? $", {id[..Math.Min(id.Length, 15)]}" : "";

    /// <summary>
    /// A repository's pinned files compare by their path in it and blob; a file outside every repository by its name and
    /// bytes (its folder is another on this computer). The program itself is compared above, not here.
    /// </summary>
    private static IEnumerable<string> FileReasons(CarriedPin pin, TaskEvaluation eval)
    {
        bool IsProgram(string path, string? program) => program is not null && string.Equals(path, program, TrackedTree.PathComparison);
        var wasRepo = pin.Files.Where(x => !Path.IsPathFullyQualified(x.Path)).ToDictionary(x => x.Path, x => x.Blob, TrackedTree.PathComparer);
        var nowRepo = eval.Pins.Files.Where(x => !Path.IsPathFullyQualified(x.Path)).ToDictionary(x => x.Path, x => x.Blob, TrackedTree.PathComparer);
        foreach (var path in wasRepo.Keys.Union(nowRepo.Keys, TrackedTree.PathComparer).Order(StringComparer.Ordinal))
        {
            var had = wasRepo.TryGetValue(path, out var a);
            var has = nowRepo.TryGetValue(path, out var b);
            if (had && has && a == b) continue;
            yield return !had ? $"the file {path} is pinned here but was not approved"
                : !has ? $"the approved file {path} is not pinned here"
                : $"the file {path} differs from the one approved";
        }

        static string Name(string p) => Path.GetFileName(p.Replace('\\', '/').TrimEnd('/'));
        var wasOutside = pin.Files.Where(x => Path.IsPathFullyQualified(x.Path) && !IsProgram(x.Path, pin.ProgramPath)).Select(x => (Name: Name(x.Path), x.Blob, x.Path)).ToList();
        var nowOutside = eval.Pins.Files.Where(x => Path.IsPathFullyQualified(x.Path) && !IsProgram(x.Path, eval.ProgramResolved)).Select(x => (Name: Name(x.Path), x.Blob, x.Path)).ToList();
        foreach (var w in wasOutside)
        {
            var match = nowOutside.FirstOrDefault(n => string.Equals(n.Name, w.Name, TrackedTree.PathComparison));
            if (match.Path is null) yield return $"the approved file {w.Path} is not named here";
            else if (match.Blob != w.Blob) yield return $"the file {match.Path} differs from the approved {w.Path}";
        }
        foreach (var n in nowOutside.Where(n => !wasOutside.Any(w => string.Equals(w.Name, n.Name, TrackedTree.PathComparison))))
            yield return $"the file {n.Path} is pinned here but was not approved";
    }
}
