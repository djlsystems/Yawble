using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

/// <summary>
/// A run's prompt too long for a command line. The prompt is one argument of the CLI's command line, which Windows caps
/// at 32,767 characters with the CLI's path, its other arguments and the quoting (CreateProcessW error 206 past it). A
/// prompt whose quoted form passes <see cref="MaxQuotedChars"/> is written to <see cref="FilePath"/> in the member's
/// own home, and the CLI is given a short prompt that names the file and says to read it whole first. The file is
/// replaced by the member's next long prompt.
/// </summary>
public static class LongPrompt
{
    /// <summary>The most a prompt may take on the command line, quoted: what the CLI's path and other arguments leave of 32,767.</summary>
    public const int MaxQuotedChars = 30_500;

    public const string FileName = "prompt.md";

    /// <summary>Where a long prompt goes: the member's home (the run's workspace), which the run can read.</summary>
    public static string FilePath(RunLayout l) => Path.Combine(l.Workspace, ".yawble", FileName);

    /// <summary>Whether <paramref name="prompt"/> is too long to pass on a command line.</summary>
    public static bool TooLong(string? prompt) =>
        prompt is not null && (prompt.Length > MaxQuotedChars || CommandLine.QuoteWindows(prompt).Length > MaxQuotedChars);

    /// <summary>The short prompt that stands for one written to <paramref name="path"/>.</summary>
    public static string Pointer(string path, int chars) =>
        $"Your instructions for this run are too long for a command line, so the app wrote them to the file {path} " +
        $"({chars:N0} characters). Read that whole file now, before anything else, and follow it exactly as if it were this prompt.";

    /// <summary>
    /// The prompt to run with: <paramref name="prompt"/> itself when it fits, else <see cref="Pointer"/> after writing it
    /// to <see cref="FilePath"/>. Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when it cannot be written.
    /// </summary>
    public static string? Place(RunLayout l, string? prompt)
    {
        if (prompt is null || !TooLong(prompt)) return prompt;
        var path = FilePath(l);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, prompt);
        return Pointer(path, prompt.Length);
    }
}
