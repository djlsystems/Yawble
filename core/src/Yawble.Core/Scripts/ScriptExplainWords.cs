using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Scripts;

/// <summary>
/// The words of a script's Explain dialog, as an agent's reply gives them, checked strictly before anything is kept:
/// <code>
/// { description: string,
///   summary: { what: string, how: string[], wrong: string[], testRun: string },
///   steps: [{ file, line, title?, text, reads?, writes?, sends? }],
///   walks: [{ name, steps: [{ file, line, note? }] }] }
/// </code>
/// The answer is built afresh from these fields alone: nothing else the agent wrote is kept. A step or a walk's step
/// whose file and line is not a real line of the saved files is dropped; texts and lists are cut to their limits; a
/// reply that is not that JSON, or lacks one of its fields, is refused with the reason.
/// </summary>
public static class ScriptExplainWords
{
    /// <summary>The longest reply read at all; a longer one is refused, not cut.</summary>
    public const int MaxReplyChars = 400_000;

    public const int MaxDescription = 200;
    public const int MaxText = 2_000;
    public const int MaxListItem = 500;
    public const int MaxListItems = 12;
    public const int MaxTitle = 120;
    public const int MaxFlow = 300;
    public const int MaxSteps = 400;
    public const int MaxWalks = 4;
    public const int MaxWalkName = 80;
    public const int MaxWalkSteps = 200;
    public const int MaxNote = 200;

    /// <summary>The checked words, or the reason the reply was refused (and nothing of it is kept).</summary>
    public sealed record Result(JsonObject? Words, string? Error);

    /// <param name="reply">The agent's reply: the JSON object, alone or with text or a code fence around it.</param>
    /// <param name="lines">Each saved file the words may point at, by its path ("lib/a.js"), with its number of lines.</param>
    public static Result Check(string? reply, IReadOnlyDictionary<string, int> lines)
    {
        if (string.IsNullOrWhiteSpace(reply)) return Refused("the agent gave no answer");
        if (reply.Length > MaxReplyChars) return Refused("the agent's answer was too long to be the words of one script");
        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        if (start < 0 || end < start) return Refused("the agent's answer was not JSON");
        JsonObject o;
        try
        {
            o = JsonNode.Parse(reply[start..(end + 1)], documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) as JsonObject
                ?? throw new JsonException("not an object");
        }
        catch (JsonException) { return Refused("the agent's answer was not JSON"); }

        if (Str(o["description"], MaxDescription) is not { Length: > 0 } description) return Refused("the agent's answer has no description");
        if (o["summary"] is not JsonObject s) return Refused("the agent's answer has no summary");
        if (Str(s["what"], MaxText) is not { Length: > 0 } what) return Refused("the agent's summary has no what");
        if (List(s["how"]) is not { } how) return Refused("the agent's summary has no how (a list of steps)");
        if (List(s["wrong"]) is not { } wrong) return Refused("the agent's summary has no wrong (a list)");
        if (Str(s["testRun"], MaxText) is not { Length: > 0 } testRun) return Refused("the agent's summary has no testRun");
        if (o["steps"] is not JsonArray rawSteps) return Refused("the agent's answer has no steps (a list)");
        if (o["walks"] is not JsonArray rawWalks) return Refused("the agent's answer has no walks (a list)");

        var steps = new JsonArray();
        var seen = new HashSet<(string, int)>();
        foreach (var item in rawSteps)
        {
            if (steps.Count >= MaxSteps) break;
            if (item is not JsonObject step || Place(step, lines) is not { } place || !seen.Add(place)) continue;
            if (Str(step["text"], MaxText) is not { Length: > 0 } text) continue;
            var kept = new JsonObject { ["file"] = place.File, ["line"] = place.Line };
            if (Str(step["title"], MaxTitle) is { Length: > 0 } title) kept["title"] = title;
            kept["text"] = text;
            foreach (var flow in new[] { "reads", "writes", "sends" })
                if (Str(step[flow], MaxFlow) is { Length: > 0 } said) kept[flow] = said;
            steps.Add(kept);
        }
        steps = new JsonArray([.. steps.OrderBy(x => x!["file"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(x => x!["line"]!.GetValue<int>()).Select(x => x!.DeepClone())]);

        var walks = new JsonArray();
        foreach (var item in rawWalks)
        {
            if (walks.Count >= MaxWalks) break;
            if (item is not JsonObject walk || Str(walk["name"], MaxWalkName) is not { Length: > 0 } name || walk["steps"] is not JsonArray rawWalk) continue;
            var walkSteps = new JsonArray();
            foreach (var w in rawWalk)
            {
                if (walkSteps.Count >= MaxWalkSteps) break;
                if (w is not JsonObject ws || Place(ws, lines) is not { } place) continue;
                var kept = new JsonObject { ["file"] = place.File, ["line"] = place.Line };
                if (Str(ws["note"], MaxNote) is { Length: > 0 } note) kept["note"] = note;
                walkSteps.Add(kept);
            }
            if (walkSteps.Count > 0) walks.Add(new JsonObject { ["name"] = name, ["steps"] = walkSteps });
        }

        return new Result(new JsonObject
        {
            ["description"] = description,
            ["summary"] = new JsonObject { ["what"] = what, ["how"] = how, ["wrong"] = wrong, ["testRun"] = testRun },
            ["steps"] = steps,
            ["walks"] = walks,
        }, null);
    }

    private static Result Refused(string why) => new(null, why);

    /// <summary>A step's file and line when that is a real line of a saved file (the path as the files give it, '\' read as '/').</summary>
    private static (string File, int Line)? Place(JsonObject step, IReadOnlyDictionary<string, int> lines)
    {
        if (step["file"] is not JsonValue f || !f.TryGetValue<string>(out var file)) return null;
        file = file.Trim().Replace('\\', '/');
        if (file.StartsWith("./", StringComparison.Ordinal)) file = file[2..];
        if (!lines.TryGetValue(file, out var count)) return null;
        if (step["line"] is not JsonValue l) return null;
        int line;
        if (l.TryGetValue<int>(out var i)) line = i;
        else if (l.TryGetValue<double>(out var d) && d == Math.Floor(d) && d is >= 1 and <= int.MaxValue) line = (int)d;
        else return null;
        return line >= 1 && line <= count ? (file, line) : null;
    }

    /// <summary>A list of short texts (empty items left out, cut to the limits); null when it is not a list.</summary>
    private static JsonArray? List(JsonNode? node)
    {
        if (node is not JsonArray list) return null;
        var kept = new JsonArray();
        foreach (var item in list)
        {
            if (kept.Count >= MaxListItems) break;
            if (Str(item, MaxListItem) is { Length: > 0 } text) kept.Add(text);
        }
        return kept;
    }

    /// <summary>A text: trimmed, control characters other than a line break left out, cut at <paramref name="max"/> characters (with "…"); null when it is not a string.</summary>
    private static string? Str(JsonNode? node, int max)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var raw)) return null;
        var b = new StringBuilder(Math.Min(raw.Length, max + 1));
        foreach (var c in raw.Replace("\r\n", "\n", StringComparison.Ordinal))
        {
            if (c == '\n' || !char.IsControl(c)) b.Append(c);
            if (b.Length > max + 1) break;
        }
        var text = b.ToString().Trim();
        if (text.Length <= max) return text;
        var cut = max - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }
}
