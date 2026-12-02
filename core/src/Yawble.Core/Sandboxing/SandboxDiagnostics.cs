using System.Text;
using System.Text.Json;

namespace Yawble.Core.Sandboxing;

/// <summary>
/// One refusal or failure the sandbox reported: its code (switch on <see cref="Code"/>), the code's wire string as
/// the sandbox sent it, and the sandbox's own message, operation, native code and remediation (diagnostic text only).
/// </summary>
public sealed record SandboxRefusal(
    SandboxRefusalCode Code,
    string WireCode,
    string Message,
    string? Operation = null,
    string? NativeCode = null,
    string? Remediation = null)
{
    /// <summary>A refusal the in-process library returned: its MXC_STATUS_* value and error detail.</summary>
    public static SandboxRefusal? FromStatus(int status, string? message, string? operation = null, string? nativeCode = null, string? remediation = null)
    {
        var code = SandboxRefusalCodes.FromStatus(status);
        return code == SandboxRefusalCode.Unknown ? null
            : new SandboxRefusal(code, code.Wire(), SandboxDiagnostics.Clean(message) ?? "", SandboxDiagnostics.Clean(operation),
                SandboxDiagnostics.Clean(nativeCode), SandboxDiagnostics.Clean(remediation));
    }

    /// <summary>One line for a run record: "the sandbox refused the run (backend_unavailable): message (remediation)".</summary>
    public string Describe()
    {
        var text = new StringBuilder(Code.RefusedBeforeLaunch() ? "the sandbox refused the run" : "the sandbox failed");
        text.Append(" (").Append(WireCode).Append(')');
        if (Message.Length > 0) text.Append(": ").Append(Message);
        if (NativeCode is { Length: > 0 }) text.Append(" [").Append(NativeCode).Append(']');
        if (Remediation is { Length: > 0 }) text.Append(" (").Append(Remediation).Append(')');
        return text.ToString();
    }
}

/// <summary>The structured diagnostics found in an executor's stderr.</summary>
public sealed record SandboxDiagnosticLines(IReadOnlyList<SandboxRefusal> Errors, IReadOnlyList<string> Warnings);

/// <summary>
/// Reads the executor's structured diagnostics (sandbox release 1.1.0, microsoft/mxc PR 1482): each error is one
/// <c>{"error":{"code":"...","message":"...",...}}</c> line on stderr, each warning one <c>{"warning":{"message":"..."}}</c>
/// line, and the exit code follows the error's code (-1 for backend_unavailable and backend_error, 1 otherwise).
/// The lines share stderr with the workload's own output, so a workload can print a line that looks like one:
/// they are diagnostics, and only an error envelope that agrees with the process's exit code is taken as the
/// executor's (<see cref="ExecutorRefusal"/>). Never matches the sandbox's prose.
/// </summary>
public static class SandboxDiagnostics
{
    /// <summary>The longest message, operation or remediation kept from one line.</summary>
    public const int MaxText = 600;

    /// <summary>How much of the output's end is searched for the executor's final error.</summary>
    public const int TailBytes = 16 * 1024;

    /// <summary>Every well-formed error and warning line in <paramref name="text"/>, in order. Other lines are ignored.</summary>
    public static SandboxDiagnosticLines Parse(string? text)
    {
        var errors = new List<SandboxRefusal>();
        var warnings = new List<string>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            // A byte-order mark (the start of a UTF-8 stream decoded as is) is not whitespace to Trim.
            var line = StripTerminalCodes(raw).Trim().TrimStart('\uFEFF').Trim();
            if (line.Length < 2 || line[0] != '{' || line[^1] != '}') continue;
            if (TryError(line) is { } error) errors.Add(error);
            else if (TryWarning(line) is { } warning) warnings.Add(warning);
        }
        return new SandboxDiagnosticLines(errors, warnings);
    }

    /// <summary>
    /// The executor's refusal at the end of a run's output: the LAST error line in the output's tail, when the process's
    /// exit code is the one that code exits with. Null when there is none, or when the exit code disagrees (the line
    /// was then the workload's, or a run that went on after it).
    /// </summary>
    public static SandboxRefusal? ExecutorRefusal(string? output, int? exitCode)
    {
        if (exitCode is null || string.IsNullOrEmpty(output)) return null;
        var errors = Parse(output).Errors;
        if (errors.Count == 0) return null;
        var last = errors[^1];
        var expected = last.Code == SandboxRefusalCode.Unknown ? exitCode is 1 or -1 : last.Code.ExitCode() == exitCode;
        return expected ? last : null;
    }

    /// <summary>The executor's refusal in the last <see cref="TailBytes"/> bytes of a run's raw output.</summary>
    public static SandboxRefusal? ExecutorRefusal(ReadOnlySpan<byte> output, int? exitCode)
    {
        var tail = output.Length > TailBytes ? output[^TailBytes..] : output;
        return ExecutorRefusal(Encoding.UTF8.GetString(tail), exitCode);
    }

    private static SandboxRefusal? TryError(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return null;
            if (CountProperties(root) != 1) return null;
            if (Str(error, "code") is not { Length: > 0 } wire || Str(error, "message") is not { } message) return null;
            return new SandboxRefusal(SandboxRefusalCodes.FromWire(wire), Clean(wire, 64) ?? "unknown", Clean(message) ?? "",
                Clean(Str(error, "operation")), Clean(Str(error, "nativeCode")), Clean(Str(error, "remediation")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryWarning(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("warning", out var warning) || warning.ValueKind != JsonValueKind.Object) return null;
            if (CountProperties(root) != 1) return null;
            return Str(warning, "message") is { } message ? Clean(message) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int CountProperties(JsonElement o)
    {
        var n = 0;
        foreach (var _ in o.EnumerateObject()) n++;
        return n;
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The text on one line, control characters removed, at most <paramref name="max"/> characters.</summary>
    internal static string? Clean(string? text, int max = MaxText)
    {
        if (text is null) return null;
        var sb = new StringBuilder(Math.Min(text.Length, max));
        foreach (var c in text)
        {
            if (sb.Length >= max) break;
            sb.Append(char.IsControl(c) ? ' ' : c);
        }
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>A terminal (ConPTY) line without its escape sequences (CSI and OSC) and carriage returns.</summary>
    private static string StripTerminalCodes(string line)
    {
        if (line.IndexOf('\u001b') < 0) return line.Replace("\r", "");
        var sb = new StringBuilder(line.Length);
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\r') continue;
            if (c != '\u001b') { sb.Append(c); continue; }
            if (i + 1 >= line.Length) break;
            var next = line[i + 1];
            if (next == '[')
            {
                // CSI: parameters and intermediates, then one final byte in @..~.
                i += 2;
                while (i < line.Length && (line[i] < '@' || line[i] > '~')) i++;
            }
            else if (next == ']')
            {
                // OSC: up to BEL or ESC \.
                i += 2;
                while (i < line.Length && line[i] != '\u0007' && !(line[i] == '\u001b' && i + 1 < line.Length && line[i + 1] == '\\')) i++;
                if (i < line.Length && line[i] == '\u001b') i++;
            }
            else
            {
                i++; // a two-byte escape
            }
        }
        return sb.ToString();
    }
}
