using System.Text;

namespace Yawble.Core.Scripts;

/// <summary>
/// The prompt of one turn of the code concierge. A turn is one headless run, so the prompt carries what the agent
/// needs: its job, the script, the teams that use it and the real names of the team it runs as, where the scripts skill and the last run's output are (files
/// in its home folder), the chat so far, and the person's new message. It goes on the CLI's command line, so it stays
/// under <see cref="MaxChars"/>: older messages are dropped first.
/// </summary>
public static class ScriptCodePrompt
{
    public const int MaxChars = 24_000;
    public const int HistoryMessages = 20;
    public const int MessageChars = 2_000;
    public const int HistoryChars = 10_000;
    public const int NewMessageChars = 6_000;
    public const int NamesChars = 2_000;

    public const string Role = """
        You are the code concierge of ONE script in the Yawble app. A script is a folder of JavaScript files (ES modules)
        that stands by itself; teams enable it, and every team that enabled it runs the same saved version, each in its
        own sandbox with its own setting values, integrations and folders: on a trigger, on a tell, or when an agent of
        the team or the person runs it. script.json describes it (name, description, main, triggers, input, settings,
        integrations). The person has this script open in the designer and talks to you beside its editor.

        Your job is the files. Your working directory holds a copy of the script's working files: build, fix and improve
        the script by editing those files directly, with your file tools. When you finish, the app copies what you
        changed back into the script, and the person sees the list of changed files and can undo your turn.

        Rules:
        - First read the scripts skill (its path is below): the Yawble module's reference with examples, how a script
          and script.json are structured, restart-safe code, and when to tell an agent or call an integration.
        - You have one Yawble tool, script_test_run. It test-runs the script as it is in your working directory now, as
          the team the person runs it as, and gives you the outcome, the result and the last lines of the output. Tells,
          host tasks and changing integration calls are simulated; what the script itself writes to files is written
          for real. Check your changes that way before you end: run it, read the output, fix what failed, run it
          again. Give it a sample input when the script is started by a folder change, an event or a tell. When no
          team uses the script the tool is refused: say in your account that the person enables it on a team first.
        - You cannot save the script, or change its settings or triggers, and you cannot run it for real. The person
          runs it with Run or Debug (both are real runs: tells are sent, integration calls happen) and saves it with
          Save. Do not try to run the script with a shell here: the 'yawble' module is not in this folder, and nothing
          in this folder reaches the team.
        - Keep to this folder. Only files in it are copied back, each at most 1 MB, at most 500 files; a .git folder
          and links are not copied. Do not install packages.
        - Name only real things: the integrations, agent members and host tasks listed below (those of the team the
          person runs the script as). If the script needs one that is not there, say so in your account instead of
          inventing a name. Other teams may use this script too: what differs between teams (a folder, a member's name,
          an address) belongs in a setting, not in the code.
        - Keep script.json true to the code: its main file exists, its settings and integrations are the ones the code uses.
        - End with a short account in plain markdown, a few lines: what you changed and why, and what the person should
          do next (for example Save), and how your Test run went (or why you could not test-run). No file dumps: the
          editor shows the files.
        """;

    /// <param name="skillPath">Where the scripts skill's text is for this run; null when it could not be written.</param>
    /// <param name="lastRun">One line on the last run from the designer, or null when there is none.</param>
    /// <param name="lastRunPath">Where that run's output is for this run.</param>
    /// <param name="paused">One line on the script's paused Debug run, or null when none is paused.</param>
    /// <param name="pausedPath">Where that pause's call stack and values are for this run.</param>
    /// <param name="runAs">The team the person runs the script as in the designer; null when no team uses it.</param>
    /// <param name="teams">Every team that uses the script.</param>
    /// <param name="names">What the <paramref name="runAs"/> team has.</param>
    public static string Build(ScriptRow script, string? runAs, IReadOnlyList<string> teams, ScriptTeamNames names, string? skillPath, string? lastRun, string? lastRunPath,
        IReadOnlyList<ScriptCodeMessage> history, string? paused = null, string? pausedPath = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Role.Trim());
        sb.AppendLine();
        sb.AppendLine("## The script");
        sb.AppendLine($"Name: {script.Name}");
        sb.AppendLine(teams.Count == 0 ? "Used by: no team yet (it is not enabled on any team, so nothing runs it)." : $"Used by: {string.Join(", ", teams)}");
        if (runAs is not null && teams.Count > 1) sb.AppendLine($"The person runs it as: {runAs}");
        if (script.Description.Length > 0) sb.AppendLine($"What it does: {Clip(script.Description, 600)}");
        sb.AppendLine(script.SavedCommit is null ? "It has never been saved: nothing runs it yet." : "It has a saved version, which is what triggers, tells and agents run, on every team that uses it.");
        sb.AppendLine();
        sb.AppendLine("## The scripts skill");
        sb.AppendLine(skillPath is null ? "(not available in this run)" : $"Read this file first: {skillPath}");
        sb.AppendLine();
        if (runAs is null) sb.AppendLine("## What the team has").AppendLine("No team uses this script yet, so there are no integrations, members or host tasks to name.");
        else
        {
            sb.AppendLine($"## What the team {runAs} has");
            sb.AppendLine(Clip($"Integrations: {List(names.Integrations)}\nAgent members: {List(names.Members)}\nHost tasks: {List(names.HostTasks)}", NamesChars));
        }
        sb.AppendLine();
        sb.AppendLine("## The last run from the designer");
        sb.AppendLine(lastRun is null ? "None yet." : lastRun + (lastRunPath is null ? "" : $"\nIts output is in this file: {lastRunPath}"));
        sb.AppendLine();
        if (paused is not null)
        {
            // The person is at a breakpoint: what they see there is what they are asking about.
            sb.AppendLine("## The paused Debug run");
            sb.AppendLine(paused + (pausedPath is null ? "" : $"\nIts call stack and the values of its variables, as they were when this turn began, are in this file: {pausedPath}"));
            sb.AppendLine("You can read them; only the person continues, steps or stops the run.");
            sb.AppendLine();
        }

        // The last message is the person's new one; everything before it is the chat so far.
        var turns = history.ToList();
        var latest = turns.LastOrDefault(m => m.Role == "user");
        if (latest is not null) turns.Remove(latest);
        var kept = new List<string>();
        var total = 0;
        foreach (var m in Enumerable.Reverse(turns).Take(HistoryMessages))
        {
            var text = Clip(m.Text, MessageChars);
            if (m.Role == "assistant")
            {
                if (m.State is "failed" or "stopped") text = $"(this turn {(m.State == "failed" ? "failed" : "was stopped")}{(m.Error is { } e ? ": " + e : "")}) {text}";
                if (m.Changes is { Any: true } c) text += $"\n(files changed: {string.Join(", ", c.Added.Concat(c.Changed).Concat(c.Deleted.Select(d => d + " deleted")).Take(20))})";
                if (m.Undo == ScriptCodeMessage.UndoDone) text += "\n(the person undid this turn: the files are as they were before it)";
            }
            var entry = m.Role == "user" ? $"**Person:** {text}" : $"**You:** {text}";
            if (total + entry.Length > HistoryChars) break;
            total += entry.Length;
            kept.Add(entry);
        }
        if (kept.Count > 0)
        {
            sb.AppendLine("## The chat so far");
            if (kept.Count < turns.Count) sb.AppendLine("(earlier messages omitted)");
            foreach (var entry in Enumerable.Reverse(kept)) sb.AppendLine(entry).AppendLine();
        }
        sb.AppendLine("## The person now says");
        sb.AppendLine(Clip(latest?.Text.Trim() ?? "", NewMessageChars));
        var prompt = sb.ToString();
        return prompt.Length <= MaxChars ? prompt : prompt[..MaxChars];
    }

    private static string List(IReadOnlyList<string> names) => names.Count == 0 ? "none" : string.Join(", ", names);

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + " …(clipped)";
}
