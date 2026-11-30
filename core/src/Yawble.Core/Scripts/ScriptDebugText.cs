using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Yawble.Core.Scripts;

/// <summary>
/// A paused Debug run in words, for a reader that is not the window: the Concierge's and a paired program's
/// script_paused tool, and the code concierge's turn. It reads only: the place, the call stack, a frame's variables
/// one level (or one object's properties). It gives the run no move, and reading does not count as the person doing
/// something (a run left paused is still stopped after its limit).
/// </summary>
public static class ScriptDebugText
{
    /// <summary>The most variables shown of one group, and the most groups of one frame.</summary>
    public const int MaxVariables = 60, MaxGroups = 4;

    /// <summary>Where the run is paused and why, on one line.</summary>
    public static string Place(ScriptDebugSession session, ScriptPause paused)
    {
        var at = paused.File is null ? "" : string.Create(CultureInfo.InvariantCulture, $" at {paused.File}:{paused.Line}");
        var why = paused.Reason switch
        {
            "error" => $" on an uncaught error ({FirstLine(paused.Error ?? "an error")}); the values are as they were at the throw",
            "step" => " after a step",
            "debugger" => " on a debugger statement",
            _ => " on a breakpoint",
        };
        return string.Create(CultureInfo.InvariantCulture, $"Debug run {session.RunId} is paused{at}{why}.");
    }

    /// <summary>
    /// The paused run in full: the place, what it holds, the call stack and the variables of one frame (the script's own
    /// top frame unless <paramref name="frame"/> names another), or with <paramref name="open"/> the properties of one
    /// object. Throws <see cref="ScriptProblem"/> for a frame that is not there or when the run does not answer.
    /// </summary>
    public static async Task<string> PausedAsync(ScriptDebugSession session, ScriptPause paused, int? frame, string? open, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append(Place(session, paused)).Append('\n');
        if (session.Holding?.Invoke() is { Count: > 0 } holding) sb.Append("While paused it holds: ").Append(string.Join("; ", holding)).Append(".\n");

        if (open is { Length: > 0 })
        {
            sb.Append("properties of that object:\n");
            await AppendPropertiesAsync(sb, session, open, ct);
            return sb.ToString().TrimEnd();
        }

        var selected = frame ?? paused.Frames.ToList().FindIndex(f => f.Own);
        if (selected < 0 || selected >= paused.Frames.Count)
            throw new ScriptProblem(paused.Frames.Count == 0 ? "the paused run shows no frames" : $"there is no frame {frame}; the frames are 0 to {paused.Frames.Count - 1}");
        sb.Append("call stack (innermost first; the number is the frame):\n");
        var folded = 0;
        void Fold()
        {
            if (folded > 0) sb.Append(CultureInfo.InvariantCulture, $"  ({folded} frame(s) inside Node.js or the Yawble module)\n");
            folded = 0;
        }
        for (var i = 0; i < paused.Frames.Count; i++)
        {
            var f = paused.Frames[i];
            if (!f.Own && i != selected) { folded++; continue; }
            Fold();
            sb.Append(CultureInfo.InvariantCulture, $"  {i} {f.Function} {f.File ?? "(not the script's code)"}:{f.Line}{(i == selected ? "   <- the variables below are this frame's" : "")}\n");
        }
        Fold();

        var shown = paused.Frames[selected];
        if (shown.Scopes.Count == 0) sb.Append("this frame shows no variables\n");
        foreach (var scope in shown.Scopes.Take(MaxGroups))
        {
            sb.Append(scope.Type).Append(scope.Name is { Length: > 0 } name && scope.Type != "module" ? $" ({name})" : "").Append(" variables:\n");
            await AppendPropertiesAsync(sb, session, scope.Ref, ct);
        }
        return sb.ToString().TrimEnd();
    }

    private static async Task AppendPropertiesAsync(StringBuilder sb, ScriptDebugSession session, string reference, CancellationToken ct)
    {
        var answer = await session.PropertiesAsync(reference, ct, byPerson: false);
        var properties = answer["properties"] as JsonArray ?? [];
        if (properties.Count == 0) sb.Append("  (none)\n");
        foreach (var p in properties.Take(MaxVariables))
        {
            var value = p!["value"]!;
            sb.Append("  ").Append(p["name"]!.GetValue<string>()).Append(" = ").Append(FirstLine(value["text"]!.GetValue<string>()));
            if (value["ref"] is JsonValue r && r.TryGetValue<string>(out var opens)) sb.Append("   (an object: open it with open \"").Append(opens).Append("\")");
            sb.Append('\n');
        }
        var more = Math.Max(0, properties.Count - MaxVariables) + (answer["more"]?.GetValue<int>() ?? 0);
        if (more > 0) sb.Append(CultureInfo.InvariantCulture, $"  and {more} more\n");
    }

    /// <summary>A script's breakpoints on one line.</summary>
    public static string Breakpoints(IReadOnlyList<ScriptBreakpoint> breakpoints) => breakpoints.Count == 0
        ? "breakpoints: none"
        : "breakpoints: " + string.Join(", ", breakpoints.Select(b => string.Create(CultureInfo.InvariantCulture, $"{b.Path}:{b.Line}")));

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].TrimEnd('\r');
        return line.Length <= 300 ? line : line[..300] + "…";
    }
}
