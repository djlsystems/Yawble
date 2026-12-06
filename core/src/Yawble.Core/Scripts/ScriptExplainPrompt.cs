using System.Globalization;
using System.Text;

namespace Yawble.Core.Scripts;

/// <summary>
/// The prompt of an Explain pass: the script's saved files with line numbers and the exact JSON shape of the words
/// (<see cref="ScriptExplainWords"/>), asking for words a newcomer to scripts can read. One reply, no tools.
/// </summary>
public static class ScriptExplainPrompt
{
    /// <summary>The most source text put in the prompt; files past it are named but not shown.</summary>
    public const int MaxSourceChars = 200_000;

    /// <param name="files">The saved files to explain: path and text (line endings already "\n"), in the order shown.</param>
    public static string Build(string name, string description, IReadOnlyList<(string Path, string Text)> files)
    {
        var b = new StringBuilder();
        b.Append($$"""
            You explain a small automation script to a person who has never written or read code. The script is "{{Oneline(name)}}"
            {{(description.Length > 0 ? $"(its own description: \"{Oneline(description)}\")" : "")}}. It runs in the Yawble app: a trigger starts it, it uses
            the Yawble module ('yawble': log, report, tell, integration(name) for a web API or mailbox, hostTask(name), settings, saved values).

            Reply with ONLY one JSON object, nothing before or after it, in exactly this shape:
            {
              "description": "one short line saying what the script is for",
              "summary": {
                "what": "two or three plain sentences: what it does and when",
                "how": ["step 1 in plain words", "step 2", "..."],
                "wrong": ["what happens if something goes wrong, one case each"],
                "testRun": "what a Test run of it does (a Test run sends nothing real out)"
              },
              "steps": [
                { "file": "main.js", "line": 12, "title": "optional short heading", "text": "what this statement does, in plain words",
                  "reads": "optional: what it reads", "writes": "optional: what it writes or keeps", "sends": "optional: what it sends, and to whom" }
              ],
              "walks": [
                { "name": "a likely path, e.g. \"2 new emails\" or \"No new mail\"", "steps": [{ "file": "main.js", "line": 12, "note": "optional, e.g. \"email 2 of 2\"" }] }
              ]
            }

            Rules:
            - "line" is the number shown before the line in the files below, where a statement STARTS; "file" is the file's path as shown.
              Explain the statements that matter (not every bracket); never invent a file or a line.
            - "walks": 2 to 4 likely paths through the script, each the lines it passes in order (a loop's lines again for each pass).
            - Plain everyday words, short sentences, no jargon; say "the script" and name the real things it touches.
            - Never copy a secret, a token or a password into the words, even if one is in the code.
            - Do not use any tools. Do not change any file.

            The script's saved files:

            """);
        var used = 0;
        foreach (var (path, text) in files)
        {
            if (used + text.Length > MaxSourceChars)
            {
                b.Append(CultureInfo.InvariantCulture, $"--- {path} (not shown: the script is too large to show every file)\n\n");
                continue;
            }
            used += text.Length;
            b.Append(CultureInfo.InvariantCulture, $"--- {path}\n");
            var lines = ScriptExplain.Lines(text);
            for (var i = 0; i < lines.Length; i++) b.Append(CultureInfo.InvariantCulture, $"{i + 1,5}| {lines[i]}\n");
            b.Append('\n');
        }
        return b.ToString();
    }

    private static string Oneline(string s) => s.ReplaceLineEndings(" ").Replace("\"", "'", StringComparison.Ordinal).Trim();
}
