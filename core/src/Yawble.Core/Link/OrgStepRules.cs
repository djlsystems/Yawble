using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Yawble.Core.Link;

/// <summary>
/// The rules an org action's step must keep before this computer runs it, as the cloud keeps them when it saves a script
/// (its ScriptRules and Yuri limits): the method name's form and length, the params' length as compact JSON, the
/// summary's length, the undo step's own method and params, and the steps' order. The cloud checks them before it signs;
/// the handlers check again what they rely on, so a bundle that breaks one runs nothing for that step.
/// Every length counts UTF-16 code units.
/// </summary>
public static partial class OrgStepRules
{
    public const int MaxMethod = 80, MaxParams = 64_000, MaxSummary = 500;

    /// <summary>A method name: a letter, then letters, digits or _, in one to four dot-separated parts.</summary>
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*){0,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex MethodForm();

    /// <summary>Why <paramref name="method"/> is not a step method; null when it is one.</summary>
    public static string? MethodProblem(string? method) =>
        method is null or "" ? "it names no method"
        : method.Length > MaxMethod ? $"its method name is longer than {MaxMethod} characters"
        : !MethodForm().IsMatch(method) ? "its method name is not a valid method name"
        : null;

    /// <summary>
    /// Why a run step cannot run; null when it may. <paramref name="position"/> is its place in the bundle (1-based): a
    /// run's steps are numbered in order.
    /// </summary>
    public static string? RunStepProblem(JsonObject step, int position)
    {
        if (Int(step["n"]) != position) return $"it is numbered {Int(step["n"])?.ToString() ?? "?"} in place {position}";
        if (MethodProblem(Text(step["method"])) is { } m) return m;
        if (step["params"] is not JsonObject p) return "its params are not an object";
        if (JsonLength(p) > MaxParams) return $"its params are longer than {MaxParams} characters";
        if (Text(step["summary"]) is not { } summary || summary.Trim().Length == 0) return "it has no summary";
        if (summary.Length > MaxSummary) return $"its summary is longer than {MaxSummary} characters";
        return UndoProblem(step["undo"]);
    }

    /// <summary>Why a step's declared undo (<c>{method, params}</c> or null) is not one; null when it is.</summary>
    public static string? UndoProblem(JsonNode? undo)
    {
        if (undo is null) return null;
        if (undo is not JsonObject u) return "its undo is not an object";
        if (MethodProblem(Text(u["method"])) is { } m) return "its undo: " + m.Replace("its ", "the ", StringComparison.Ordinal);
        if (u["params"] is not JsonObject p) return "its undo's params are not an object";
        if (JsonLength(p) > MaxParams) return $"its undo's params are longer than {MaxParams} characters";
        return null;
    }

    /// <summary>
    /// Why a rollback's steps cannot be undone as sent; null when they can: each <c>n</c> from 1 to 100, in strictly
    /// falling order (the original steps in reverse), each undo valid or null.
    /// </summary>
    public static string? RollbackStepsProblem(IReadOnlyList<JsonObject> steps)
    {
        int? before = null;
        foreach (var step in steps)
        {
            if (Int(step["n"]) is not { } n || n is < 1 or > ActionBundleVerifier.MaxSteps) return "a step to undo has no valid number";
            if (before is { } b && n >= b) return "the steps to undo are not in reverse order";
            before = n;
            if (UndoProblem(step["undo"]) is { } u) return $"step {n}: {u}";
        }
        return null;
    }

    /// <summary>
    /// The length of <paramref name="node"/> written as compact JSON, as the cloud counts it (ScriptRules.JsonLength): no
    /// spaces, a quote or backslash 2, <c>\b \f \n \r \t</c> 2, any other control character below U+0020 6, everything
    /// else itself.
    /// </summary>
    public static long JsonLength(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return 4;
            case JsonObject o:
                long total = 2 + Math.Max(0, o.Count - 1);
                foreach (var (key, value) in o) total += StringLength(key) + 1 + JsonLength(value);
                return total;
            case JsonArray a:
                long sum = 2 + Math.Max(0, a.Count - 1);
                foreach (var item in a) sum += JsonLength(item);
                return sum;
            case JsonValue v when v.TryGetValue<string>(out var s):
                return StringLength(s);
            default:
                return node.ToJsonString().Length;
        }
    }

    private static long StringLength(string s)
    {
        long n = 2;
        foreach (var c in s)
            n += c is '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' ? 2 : c < ' ' ? 6 : 1;
        return n;
    }

    internal static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
}

/// <summary>
/// The methods whose steps can be rolled back, as the cloud predicts it (its UndoMethods): a step is undoable when its
/// method is not <c>terminal.run</c> and it declares an undo, or it is a yawble-agent task (<see cref="AgentTask"/>), the
/// only method the cloud predicts this computer journals by itself and the only step kind it offers besides a plain
/// call. This computer reports what it actually kept: <see cref="AgentTask"/> (yawble-agent journals its own file
/// edits) and the methods it has an <see cref="IJournalledMethod"/> for.
/// </summary>
public static class OrgUndoMethods
{
    /// <summary>A step that launches yawble-agent headless (a "yawble-agent task").</summary>
    public const string AgentTask = "agent.run";

    /// <summary>The one method never undoable, not even with a declared undo: a command's effects are not known.</summary>
    public const string Terminal = "terminal.run";

    /// <summary>The cloud's list of methods it expects a desktop to journal by itself: only the yawble-agent task.</summary>
    public static readonly IReadOnlySet<string> Predicted = new HashSet<string>([AgentTask], StringComparer.Ordinal);

    /// <summary>Whether a step can be undone: not a terminal command, and a declared undo or a method journalled here.</summary>
    public static bool Undoable(string method, bool declaredUndo, bool journalledHere) =>
        method != Terminal && (declaredUndo || journalledHere);

    /// <summary>The prompt's prediction for a step (a declared undo, or a method in the cloud's list).</summary>
    public static bool Predict(JsonObject step) =>
        OrgStepRules.Text(step["method"]) is { } m && Undoable(m, step["undo"] is JsonObject, Predicted.Contains(m));
}
