using System.Text.RegularExpressions;

namespace Yawble.Core.Integrations;

public static class Decisions
{
    public const string Allow = "allow", Ask = "ask", Deny = "deny";
    public static readonly IReadOnlyList<string> All = [Allow, Ask, Deny];
}

/// <summary>A rule: an argument pattern and what happens. Layer: floor, team, global, preset or default.</summary>
public sealed record CliRule(string Pattern, string Decision, string Layer, long? Id = null)
{
    /// <summary>An ask or deny a team move wrote for the team, and nobody changed since.</summary>
    public bool Moved { get; init; }
}

/// <summary>A known CLI: how to find and check it, what is never allowed, and its preset.</summary>
/// <param name="Floors">Never run, whatever any rule says: commands that reveal or change the sign-in.</param>
/// <param name="Preset">The default rules the person starts from (read-only commands allowed, changes asking).</param>
/// <param name="LoginArgs">The arguments of the CLI's own sign-in, run in a terminal window the person opens (never by an agent); null: none known.</param>
/// <param name="HelpFlag">How the CLI prints its help (never one that opens a browser: git --help does, on Windows).</param>
/// <param name="ArgsFloor">A floor a pattern cannot say: given the arguments, what in them is never run (shown as the rule), or null. It wins over every rule, as <paramref name="Floors"/> do.</param>
/// <param name="DashDashEndsOptions">Whether a lone "--" among the leading options ends them for the floors (what follows are paths, never the command).
/// True only for a CLI that itself refuses a "--" before its command (git); see <see cref="CliRules.FloorLines"/>.</param>
public sealed record CliEntry(string Name, string Label, string Description, string[] StatusArgs, string[] Floors, (string Pattern, string Decision)[] Preset,
    IReadOnlyDictionary<string, string>? Env = null, string HelpFlag = "--help", string[]? LoginArgs = null, Func<IReadOnlyList<string>, string?>? ArgsFloor = null,
    bool DashDashEndsOptions = false);

/// <summary>
/// The rules of a call: floors first (deny, never loosened), then the team's
/// rules, then the global ones, then the CLI's preset, else ask. Within a layer the most specific pattern wins (the
/// most literal characters); on a tie, deny over ask over allow. A pattern is matched against the arguments joined
/// by spaces, case-insensitively; * matches anything (also nothing). "pr merge*" matches "pr merge 12 --squash".
/// </summary>
public static class CliRules
{
    /// <param name="readings">The other ways to write a read-only lookup (<see cref="ReadOnlyLookups.Readings"/>), or null: an ask or deny that matches
    /// one of them is about the call too; an allow is only ever matched against the call as typed.</param>
    public static (string Decision, CliRule? Rule) Decide(IReadOnlyList<string> args, CliEntry? entry, IReadOnlyList<CliRule> team, IReadOnlyList<CliRule> global,
        IReadOnlyList<IReadOnlyList<string>>? readings = null)
    {
        var line = Join(args);
        // The universal credential floor: every CLI, before anything else; no rule, tick or model answer loosens it.
        if (CredentialFloor.Check(args) is { } word) return (Decisions.Deny, new CliRule(CredentialFloor.Reason(word), Decisions.Deny, "floor"));
        if (entry is not null)
        {
            var lines = FloorLines(args, entry.DashDashEndsOptions).ToList();
            // a lookup's path also as GitHub reads it, decoded; {owner}/{repo} stay as typed: the name the app fills in is not the agent's word
            if (string.Equals(entry.Name, "gh", StringComparison.OrdinalIgnoreCase) && ReadOnlyLookups.Read(args, out _) is { } lookup)
                lines.AddRange(FloorLines(ReadOnlyLookups.Decoded(args, lookup), entry.DashDashEndsOptions));
            foreach (var floor in entry.Floors)
                if (lines.Any(l => Matches(floor, l))) return (Decisions.Deny, new CliRule(floor, Decisions.Deny, "floor"));
            if (entry.ArgsFloor?.Invoke(args) is { } never) return (Decisions.Deny, new CliRule(never, Decisions.Deny, "floor"));
        }
        foreach (var layer in new[] { team, global, (IReadOnlyList<CliRule>)(entry?.Preset.Select(p => new CliRule(p.Pattern, p.Decision, "preset")).ToList() ?? []) })
        {
            var best = layer.Where(r => MatchesCall(r.Pattern, args, line) || (r.Decision != Decisions.Allow && MatchesReading(r.Pattern, readings)))
                .OrderByDescending(r => r.Pattern.Count(c => c != '*'))
                .ThenBy(r => r.Decision switch { Decisions.Deny => 0, Decisions.Ask => 1, _ => 2 })
                .FirstOrDefault();
            if (best is not null) return (best.Decision, best);
        }
        return (Decisions.Ask, null);
    }

    /// <summary>
    /// Whether a rule's pattern matches a call as text (<paramref name="line"/>: its words joined). A shape with &lt;commit&gt; never does (a line
    /// holding "&lt;commit&gt;" itself must not hit it): see <see cref="CommitRules"/>; nor does a rule for read-only lookups (<see cref="ReadOnlyLookups"/>). A read-only passthrough line ("Always allow this exact line")
    /// matches only the very same words, never a longer or reworded line.
    /// </summary>
    private static bool MatchesCall(string pattern, IReadOnlyList<string> args, string line) =>
        !CommitRules.IsCommitPattern(pattern) && ReadOnlyLookups.KindOf(pattern) is null && Matches(pattern, line) && (!CommitRules.IsReadOnlyPattern(pattern) || CommitRules.SameWords(pattern, args));

    /// <summary>
    /// Whether an ask's or deny's pattern matches, as text, one of the other ways to write a lookup; a pattern that is itself written with %XX is read
    /// decoded too. Never for the patterns that are no text (any commit, read-only lookups).
    /// </summary>
    private static bool MatchesReading(string pattern, IReadOnlyList<IReadOnlyList<string>>? readings)
    {
        if (readings is null || CommitRules.IsCommitPattern(pattern) || ReadOnlyLookups.KindOf(pattern) is not null) return false;
        var decoded = Uri.UnescapeDataString(pattern);
        return readings.Select(Join).Any(l => Matches(pattern, l) || (decoded != pattern && Matches(decoded, l)));
    }

    /// <summary>
    /// Whether an ask or deny that a team move wrote for the team is about this call, whichever rule decided it: then no commit rule for all teams
    /// may let it run. A shape with &lt;commit&gt; counts when its words match, whatever the commit.
    /// </summary>
    public static bool HeldByMove(IReadOnlyList<CliRule> team, IReadOnlyList<string> args)
    {
        var line = Join(args);
        return team.Any(r => r.Moved && r.Decision != Decisions.Allow
            && (CommitRules.IsCommitPattern(r.Pattern) ? CommitRules.Match(r.Pattern, args) is not null : MatchesCall(r.Pattern, args, line)));
    }

    /// <summary>
    /// Whether an ask or deny is about a read-only lookup. Read as widely as it can be: as text, also against the line as an exact rule is saved
    /// (without its *) and whatever way the words are split, since a rule that only asks or refuses can be taken too widely but not too narrowly.
    /// </summary>
    /// <param name="teamRepo">Whether the lookup's repository is one of the calling team's.</param>
    /// <param name="readings">The other ways to write the lookup, each as good as the typed one.</param>
    private static bool HoldOnLookup(CliRule r, IReadOnlyList<string> args, string line, bool teamRepo, IReadOnlyList<IReadOnlyList<string>>? readings) =>
        ReadOnlyLookups.KindOf(r.Pattern) is { } kind ? kind == ReadOnlyLookups.Any || teamRepo
        : CommitRules.IsCommitPattern(r.Pattern) ? CommitRules.Match(r.Pattern, args) is not null || readings?.Any(a => CommitRules.Match(r.Pattern, a) is not null) == true
        : Matches(r.Pattern, line) || Matches(r.Pattern, line.Replace("*", "")) || MatchesReading(r.Pattern, readings)
            || readings?.Any(a => Matches(r.Pattern, Join(a).Replace("*", ""))) == true;

    /// <summary>
    /// The rule for read-only lookups that decides a call already known to be one, which the other rules made ask: an allow (the team's first, then every
    /// team's), a deny of this kind the person wrote, or null (it asks). An ask or deny the person wrote about the line, in either layer, keeps it
    /// asking; one that a team move wrote only stops the allows for every team, as for a commit rule (<see cref="HeldByMove"/>), so the person's
    /// own allow for this team counts again. A plain deny that matches always wins.
    /// </summary>
    /// <param name="readings">The other ways to write the lookup (<see cref="ReadOnlyLookups.Readings"/>), for the asks and denies.</param>
    public static CliRule? DecideLookup(IReadOnlyList<string> args, bool teamRepo, IReadOnlyList<CliRule> team, IReadOnlyList<CliRule> global,
        IReadOnlyList<IReadOnlyList<string>>? readings = null)
    {
        var line = Join(args);
        var holds = team.Concat(global).Where(r => r.Decision != Decisions.Allow && HoldOnLookup(r, args, line, teamRepo, readings)).ToList();
        var own = holds.Where(r => !r.Moved || (r.Decision == Decisions.Deny && ReadOnlyLookups.KindOf(r.Pattern) is null && !CommitRules.IsCommitPattern(r.Pattern))).ToList();
        if (own.Count > 0) return own.FirstOrDefault(r => r.Decision == Decisions.Deny && ReadOnlyLookups.KindOf(r.Pattern) is not null);
        return (holds.Count > 0 ? team : team.Concat(global)).FirstOrDefault(r => r.Decision == Decisions.Allow
            && ReadOnlyLookups.KindOf(r.Pattern) is { } kind && (kind == ReadOnlyLookups.Any || teamRepo));
    }

    /// <summary>
    /// The decision for an API action: the team's rules, then the global ones, else ask. A pattern is the exact action id ("GET /pets/{petId}"),
    /// compared whole and case-sensitively: no wildcards, no word matching, so "GET /pets" never covers "GET /pets/{petId}". The credential
    /// floor is not applied here (an action id holds spaces and so reads as free text); a credential row is locked by its class instead.
    /// </summary>
    public static (string Decision, CliRule? Rule) DecideExact(string actionId, IReadOnlyList<CliRule> team, IReadOnlyList<CliRule> global)
    {
        foreach (var layer in new[] { team, global })
        {
            var hits = layer.Where(r => string.Equals(r.Pattern, actionId, StringComparison.Ordinal))
                .OrderBy(r => r.Decision switch { Decisions.Deny => 0, Decisions.Ask => 1, _ => 2 }).FirstOrDefault();
            if (hits is not null) return (hits.Decision, hits);
        }
        return (Decisions.Ask, null);
    }

    public static string Join(IReadOnlyList<string> args) => string.Join(' ', args.Select(a => a.Trim()).Where(a => a.Length > 0));

    /// <summary>
    /// The lines a floor is matched against: the whole line, and the line without each run of leading options, so a global
    /// option before the command ("az --only-show-errors containerapp show", "az -o json deployment group show") cannot slip
    /// past an anchored floor. An option may or may not take a value ("--output json", "--debug"): both readings are tried, so
    /// a floor errs on the safe side. It stops at a second word that is not an option (an option takes one value at most).
    /// A lone "--" depends on the CLI (<paramref name="dashDashEndsOptions"/>). git refuses a "--" before its command
    /// ("unknown option", exit 129), so for git a "--" only comes after the command and what follows are paths: reading
    /// stops there ("git --no-pager log -- config" is a log, not git config). Every other CLI (az, gh, the default) reads the
    /// "--" as one more leading option and skips it: az's argparse runs "az -- containerapp show", which must meet the floors.
    /// </summary>
    public static IEnumerable<string> FloorLines(IReadOnlyList<string> args, bool dashDashEndsOptions = false)
    {
        var words = args.Select(a => (a ?? "").Trim()).Where(a => a.Length > 0).ToList();
        yield return string.Join(' ', words);
        for (var i = 0; i < words.Count; i++)
        {
            if (dashDashEndsOptions && words[i] == "--") yield break;
            // a leading option, or the one word right after one (which may be its value)
            var option = words[i].StartsWith('-');
            var value = !option && i > 0 && words[i - 1].StartsWith('-') && !words[i - 1].Contains('=');
            if (!option && !value) yield break;
            yield return string.Join(' ', words.Skip(i + 1));
        }
    }

    /// <summary>
    /// Whether a pattern matches a line. A trailing " *" means "these words, alone or followed by more": "pr lock *" matches "pr lock" and
    /// "pr lock 4", never "pr locker" (a checklist row's rule, so it covers only its own command).
    /// </summary>
    public static bool Matches(string pattern, string line)
    {
        var p = pattern.Trim();
        var words = p.Length > 2 && p.EndsWith(" *", StringComparison.Ordinal);
        var body = words ? p[..^2] : p;
        var regex = "^" + string.Join(".*", body.Split('*').Select(Regex.Escape)) + (words ? "( .*)?" : "") + "$";
        return Regex.IsMatch(line, regex, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromMilliseconds(200));
    }

    /// <summary>The most words a command path has when its help is read.</summary>
    public const int HelpPathMax = 6;

    private static readonly Regex CommandWord = new("^[a-z][a-z0-9-]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Why these words cannot be a command path to read the help of, or null. A path is command words only: an option
    /// ("-c", "--"), a value ("alias.x=!cmd") or a long list could make the program run something instead of printing help.
    /// </summary>
    public static string? HelpPathProblem(IReadOnlyList<string> words) =>
        words.Count > HelpPathMax ? $"cli_help takes a command of at most {HelpPathMax} words, e.g. [\"pr\", \"create\"]"
        : words.FirstOrDefault(w => !CommandWord.IsMatch(w)) is { } bad
            ? $"cli_help takes a command's words only (letters, digits and dashes, starting with a letter), e.g. [\"pr\", \"create\"]: \"{(bad.Length > 40 ? bad[..40] + "..." : bad)}\" is not one. Options and values are not accepted; the help flag is added for you."
        : null;

    /// <summary>A rule the person may save: the pattern as below; an allow rule may not name a credential word (the floor would refuse the call anyway).</summary>
    public static string? Problem(string pattern, string decision) =>
        Problem(pattern) ?? (decision == Decisions.Allow && CredentialFloor.CheckPattern(pattern) is { } word
            ? $"the word \"{word}\" reveals or changes a sign-in: such a command is never allowed" : null);

    /// <summary>A pattern the person may save: not empty, no line breaks, at most 200 characters.</summary>
    public static string? Problem(string pattern) =>
        string.IsNullOrWhiteSpace(pattern) ? "a rule needs a pattern, e.g. pr merge*"
        : pattern.Length > 200 ? "a pattern is at most 200 characters"
        : pattern.IndexOfAny(['\r', '\n']) >= 0 ? "a pattern is one line" : null;
}

/// <summary>
/// git options that are never run for an agent, whatever the command and whatever any rule says: each one makes git start
/// a program of the caller's choice, or read or write a file outside the repository. Options are read up to a lone "--"
/// (what follows are paths). An option's value that looks like one of these is refused too: a floor errs on the safe side.
/// </summary>
public static class GitFloor
{
    /// <summary>
    /// Long options, matched whole or as "--name=value", and by any shortened spelling (git accepts an unambiguous prefix of
    /// a long option): --output writes a file anywhere; --open-files-in-pager, --extcmd, --exec, --upload-pack and
    /// --receive-pack name a program to start; --ext-diff and --textconv run configured helper programs; --no-index and
    /// --contents read files outside the repository.
    /// </summary>
    private static readonly string[] Long =
    [
        "--output", "--open-files-in-pager", "--no-index", "--contents", "--ext-diff", "--textconv", "--extcmd", "--exec", "--upload-pack", "--receive-pack",
    ];

    /// <summary>Real, harmless options that are also the start of a name above ("--text" of "--textconv").</summary>
    private static readonly string[] HarmlessPrefixes = ["--text"];

    /// <summary>branch's long options that delete, rename, copy or move a branch, or change what it tracks or its description.</summary>
    private static readonly string[] BranchChanges = ["--delete", "--move", "--copy", "--force", "--set-upstream-to", "--unset-upstream", "--edit-description"];

    /// <summary>What in these arguments is never run (the option, as the rule shown), or null.</summary>
    public static string? Check(IReadOnlyList<string> args)
    {
        var verb = args.Select(a => (a ?? "").Trim()).FirstOrDefault(a => a.Length > 0 && !a.StartsWith('-')) ?? "";
        foreach (var raw in args)
        {
            var arg = (raw ?? "").Trim();
            if (arg == "--") break;
            if (!arg.StartsWith('-') || arg.Length < 2) continue;
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var name = arg.Split('=', 2)[0];
                if (Shortens(name, Long) is { } option) return option;
                if (verb == "branch" && Shortens(name, BranchChanges) is { } change) return $"branch {change}";
                continue;
            }
            // Short options, alone or bundled ("-nO", "-vD"): the letters after the dash.
            // -O: grep's pager program, diff's order file (a file read from anywhere).
            if (arg.StartsWith("-O", StringComparison.Ordinal) || (verb == "grep" && arg.Contains('O'))) return "-O";
            // -x: difftool's program.
            if (verb == "difftool" && arg.Contains('x')) return "difftool -x";
            // -d -D -m -M -c -C -f -u: branch's delete, rename, copy, force and set-upstream.
            if (verb == "branch" && arg.IndexOfAny(['d', 'D', 'm', 'M', 'c', 'C', 'f', 'u']) is >= 0 and var at) return $"branch -{arg[at]}";
        }
        return null;
    }

    /// <summary>The option of the list this name is, or shortens (at least one letter after the dashes), or null.</summary>
    private static string? Shortens(string name, string[] options) =>
        name.Length < 3 || HarmlessPrefixes.Contains(name, StringComparer.Ordinal) ? null
        : options.FirstOrDefault(o => o.StartsWith(name, StringComparison.Ordinal));
}

/// <summary>The app's own install instructions for a CLI: the maker's page, and the one command when there is one.</summary>
public sealed record CliInstallText(string Page, string? Command);

/// <summary>The CLIs the app knows well. Others can be enabled by name; they start from "ask for everything".</summary>
public static class CliCatalog
{
    public static readonly IReadOnlyList<CliEntry> Known =
    [
        new("gh", "GitHub CLI", "Pull requests, issues, checks and releases on GitHub, with your own GitHub sign-in.",
            ["auth", "status"],
            Floors: ["auth token*", "auth status *--show-token*", "auth status *-t*", "auth login*", "auth logout*", "auth refresh*", "auth setup-git*",
                     "auth switch*", "secret *", "ssh-key *", "gpg-key *", "config set*", "extension install*", "alias set*",
                     // It runs in the team's repository on the person's disk: nothing that opens a browser on their screen or
                     // changes that checkout (the app's Git dialog does that).
                     "*--web*", "* -w", "* -w *", "browse*", "pr checkout*", "repo clone*", "repo sync*", "repo set-default*"],
            Preset:
            [
                ("pr list*", Decisions.Allow), ("pr view*", Decisions.Allow), ("pr status*", Decisions.Allow), ("pr checks*", Decisions.Allow),
                ("pr diff*", Decisions.Allow), ("issue list*", Decisions.Allow), ("issue view*", Decisions.Allow), ("issue status*", Decisions.Allow),
                ("repo view*", Decisions.Allow), ("run list*", Decisions.Allow), ("run view*", Decisions.Allow), ("release list*", Decisions.Allow),
                ("release view*", Decisions.Allow), ("search *", Decisions.Allow), ("status*", Decisions.Allow), ("deliverable list*", Decisions.Allow),
                ("deliverable view*", Decisions.Allow), ("label list*", Decisions.Allow), ("--version", Decisions.Allow),
                ("pr create*", Decisions.Ask), ("pr comment*", Decisions.Ask), ("issue create*", Decisions.Ask), ("issue comment*", Decisions.Ask),
                ("pr merge*", Decisions.Ask), ("api *", Decisions.Ask),
                ("repo delete*", Decisions.Deny), ("release delete*", Decisions.Deny), ("repo archive*", Decisions.Deny),
                // the built-in tools, decided by their own rows (BuiltinRows): reading the team branch's PRs runs, opening one asks
                ("pr_status*", Decisions.Allow), ("pr_open*", Decisions.Ask),
            ],
            Env: new Dictionary<string, string> { ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1", ["NO_COLOR"] = "1", ["GH_PAGER"] = "" },
            LoginArgs: ["auth", "login"]),
        // git on the host runs in the PERSON's checkout of a team repository (its base branch): reading it is useful (which
        // commit main is at, what changed), changing it is never the team's: the Git dialog lands work on main, and every
        // agent has git in its own clone for its own work. So reads run, every write is refused, and nothing that reaches
        // for a credential or a config can run at all. An allowed command is its whole word ("diff *" is diff, never difftool;
        // "show *" never show-branch), and GitFloor refuses the options that turn a read into running a program or reading or
        // writing a file outside the repository.
        new("git", "Git", "Read the person's own checkout of a team repository: its commit, log, status and diffs. It never changes it.",
            ["--version"],
            Floors: ["credential*", "config*", "*credential.helper*", "-c *", "* -c *", "--config-env*", "*--exec-path*", "*core.sshCommand*",
                     "*core.hooksPath*", "*-C *", "--git-dir*", "--work-tree*", "*askpass*"],
            Preset:
            [
                ("rev-parse *", Decisions.Allow), ("log *", Decisions.Allow), ("status *", Decisions.Allow), ("show *", Decisions.Allow),
                ("diff *", Decisions.Allow), ("ls-files *", Decisions.Allow), ("describe *", Decisions.Allow), ("rev-list *", Decisions.Allow),
                ("merge-base *", Decisions.Allow), ("cat-file *", Decisions.Allow), ("blame *", Decisions.Allow), ("shortlog *", Decisions.Allow),
                ("for-each-ref *", Decisions.Allow), ("grep *", Decisions.Allow), ("version *", Decisions.Allow), ("--version", Decisions.Allow),
                // Listing branches, as exact lines: a name after -v or -a would create a branch ("branch -v x"), so only --list takes more words.
                ("branch", Decisions.Allow), ("branch --list *", Decisions.Allow), ("branch -a", Decisions.Allow), ("branch -r", Decisions.Allow),
                ("branch -v", Decisions.Allow), ("branch -vv", Decisions.Allow), ("branch -av", Decisions.Allow), ("branch -avv", Decisions.Allow),
                ("branch -a -v", Decisions.Allow), ("branch -a -vv", Decisions.Allow), ("branch -r -v", Decisions.Allow), ("branch --show-current", Decisions.Allow),
                // Everything that changes the checkout, its refs or a remote: the person's (the Git dialog), never the team's.
                ("push*", Decisions.Deny), ("pull*", Decisions.Deny), ("fetch*", Decisions.Deny), ("commit*", Decisions.Deny),
                ("merge*", Decisions.Deny), ("rebase*", Decisions.Deny), ("reset*", Decisions.Deny), ("checkout*", Decisions.Deny),
                ("switch*", Decisions.Deny), ("restore*", Decisions.Deny), ("clean*", Decisions.Deny), ("stash*", Decisions.Deny),
                ("tag*", Decisions.Deny), ("remote*", Decisions.Deny), ("add*", Decisions.Deny), ("rm*", Decisions.Deny), ("mv*", Decisions.Deny),
                ("cherry-pick*", Decisions.Deny), ("revert*", Decisions.Deny), ("am*", Decisions.Deny), ("apply*", Decisions.Deny),
                ("update-ref*", Decisions.Deny), ("worktree*", Decisions.Deny), ("submodule*", Decisions.Deny), ("gc*", Decisions.Deny),
                ("branch -d*", Decisions.Deny), ("branch -D*", Decisions.Deny), ("branch -m*", Decisions.Deny), ("branch -M*", Decisions.Deny),
                ("branch -f*", Decisions.Deny), ("filter-branch*", Decisions.Deny), ("replace*", Decisions.Deny), ("notes*", Decisions.Deny),
                ("bisect*", Decisions.Deny), ("init*", Decisions.Deny), ("clone*", Decisions.Deny), ("archive*", Decisions.Deny),
            ],
            Env: new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_PAGER"] = "cat", ["PAGER"] = "cat", ["GCM_INTERACTIVE"] = "never" },
            HelpFlag: "-h", ArgsFloor: GitFloor.Check, DashDashEndsOptions: true),
        // az prints secrets in the clear from many reads (app settings, container env, deployment outputs), so only reads
        // that carry none run by themselves; every other list and show asks, and the reads that print values are floors.
        // CliRunner.RedactValues also blanks those values in any JSON az prints.
        new("az", "Azure CLI", "Azure resources with your own Azure sign-in: resource groups, resources, registries, the account and logs; other reads ask.",
            ["account", "show", "--output", "json"],
            Floors:
            [
                "account get-access-token*", "*keys list*", "*list-keys*", "*keyvault secret show*", "*keyvault secret download*", "*credential*",
                "*show-connection-string*", "*list-publishing-*", "login*", "logout*", "account clear*", "*secret list*",
                // app settings of a web or function app, under config or not, in any form: their values are secrets
                "*appsettings*",
                // a web or function app's config shows and lists (webapp config show, functionapp config ... list): settings and connection strings
                "* config *show*",
                "* config *list*",
                // connection strings, whatever command prints them
                "*connection-string*",
                // a container app as a whole: show and list both print its template, environment variable values included
                "containerapp show*",
                "containerapp list*",
                // a deployment's show and list print properties.outputs, at every scope (group, sub, mg, tenant, and the older deployment show)
                "deployment * show*",
                "deployment * list*",
                "deployment show*",
                "deployment list*",
                // environment lists (containerapp env list and the like)
                "*env list*",
                // any command about secrets (keyvault secret, containerapp secret, ...)
                "*secret*",
                // --debug prints the HTTP response bodies to stderr as "DEBUG: ..." lines, which are not JSON, so the value
                // redaction never sees them: anywhere in the line, whatever the command
                "*--debug*",
            ],
            Preset:
            [
                // reads that print no setting values: these run
                ("group list*", Decisions.Allow), ("group show*", Decisions.Allow), ("resource list*", Decisions.Allow),
                ("acr list*", Decisions.Allow), ("acr repository list*", Decisions.Allow),
                ("account show*", Decisions.Allow), ("account list*", Decisions.Allow), ("version*", Decisions.Allow),
                ("* logs*", Decisions.Allow), ("* logs show*", Decisions.Allow),
                // every other read may print a value: it asks (a named read above is more specific, so it wins)
                ("* list*", Decisions.Ask), ("* show*", Decisions.Ask),
                ("* delete*", Decisions.Deny),
                // the built-in tools on an Azure DevOps repository (az repos): reading the team branch's PRs runs, opening one asks
                ("pr_status*", Decisions.Allow), ("pr_open*", Decisions.Ask),
            ],
            // (On Windows az runs in Python's UTF-8 mode: CliRunner.AzureCliDirect. Env vars would not reach it: az.cmd
            // starts Python isolated, -I, which ignores PYTHON* variables.)
            Env: new Dictionary<string, string> { ["AZURE_CORE_ONLY_SHOW_ERRORS"] = "1", ["AZURE_CORE_NO_COLOR"] = "1", ["AZURE_CORE_COLLECT_TELEMETRY"] = "no" },
            LoginArgs: ["login"]),
    ];

    public static CliEntry? Of(string name) => Known.FirstOrDefault(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// How the person installs a known CLI on that system: its maker's page and, where one command does it, that command (Linux: the page only, each
    /// distribution has its own steps). Shown, never run. Null for a CLI that is not in <see cref="Known"/>.
    /// </summary>
    public static CliInstallText? InstallOf(string name, CliLookupOs os) => (name.Trim().ToLowerInvariant(), os) switch
    {
        ("gh", CliLookupOs.Windows) => new("https://cli.github.com", "winget install --id GitHub.cli --exact --source winget"),
        ("gh", CliLookupOs.Mac) => new("https://cli.github.com", "brew install gh"),
        ("gh", _) => new("https://github.com/cli/cli/blob/trunk/docs/install_linux.md", null),
        ("git", CliLookupOs.Windows) => new("https://git-scm.com/downloads", "winget install --id Git.Git --exact --source winget"),
        ("git", CliLookupOs.Mac) => new("https://git-scm.com/downloads", "brew install git"),
        ("git", _) => new("https://git-scm.com/downloads", null),
        ("az", CliLookupOs.Windows) => new("https://learn.microsoft.com/cli/azure/install-azure-cli-windows", "winget install --id Microsoft.AzureCLI --exact --source winget"),
        ("az", CliLookupOs.Mac) => new("https://learn.microsoft.com/cli/azure/install-azure-cli-macos", "brew install azure-cli"),
        ("az", _) => new("https://learn.microsoft.com/cli/azure/install-azure-cli-linux", null),
        _ => null,
    };

    /// <summary>The CLIs that make the agents' pull requests (pr_open / pr_status): gh (GitHub), glab (GitLab), az (Azure DevOps, az repos).</summary>
    public static readonly IReadOnlyList<string> PullRequestClis = ["gh", "glab", "az"];

    public static bool MakesPullRequests(string cli) => PullRequestClis.Contains(cli, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The checklist rows the app ships for a CLI's built-in tools (gh, glab, az: pr_open, pr_status), shown with origin "builtin".
    /// Which CLI a call runs is the repository's provider's (IntegrationService).
    /// </summary>
    public static IReadOnlyList<(string Path, string Summary, string Class)> BuiltinRows(string cli) =>
        MakesPullRequests(cli)
            ? [("pr_open", "open a PR from the team branch", CommandClass.Change), ("pr_status", "the team branch's PRs", CommandClass.ReadOnly)]
            : [];

    /// <summary>
    /// A CLI the app does not know: help and version allowed, everything else asks. Its help is asked with --help only, never -h
    /// (Ruling 11: "shutdown -h" hibernates the computer; an unknown program's short flags mean anything). glab (not in the
    /// catalog) also gets the built-in tools' preset, as gh has it: pr_status runs, pr_open asks.
    /// </summary>
    public static CliEntry Generic(string name) => new(name, name, $"The {name} command on this computer.", ["--version"], [],
        [("--version", Decisions.Allow), ("version", Decisions.Allow), ("--help", Decisions.Allow), ("* --help", Decisions.Allow),
         .. MakesPullRequests(name) ? new[] { ("pr_status*", Decisions.Allow), ("pr_open*", Decisions.Ask) } : []], HelpFlag: "--help");

    /// <summary>System and destructive programs that can never be added as a CLI integration (Ruling 11), compared without .exe/.cmd/.bat.</summary>
    private static readonly HashSet<string> Denied = new(StringComparer.OrdinalIgnoreCase)
    {
        "shutdown", "restart", "format", "diskpart", "bcdedit", "reg", "del", "erase", "rd", "rmdir", "rm", "taskkill", "sc", "net", "vssadmin",
        "wmic", "cipher", "cmd", "powershell", "pwsh", "msiexec", "schtasks", "takeown", "icacls",
    };

    /// <summary>Why a name cannot be added as a CLI integration (a system or destructive program), or null.</summary>
    public static string? Refused(string name)
    {
        var n = (name ?? "").Trim();
        foreach (var ext in new[] { ".exe", ".cmd", ".bat" })
            if (n.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { n = n[..^ext.Length]; break; }
        return Denied.Contains(n)
            ? $"'{name}' is a system program that can shut down, erase or reconfigure this computer: it cannot be added as an integration"
            : null;
    }

    /// <summary>
    /// Commands that pass anything through to an API (gh api, az rest, any "api", "rest" or "graphql"): remembered as the exact line only,
    /// and offered "always" only for a line that can only read the team's own repository (CommitRules.ReadOnlyLine).
    /// </summary>
    private static readonly HashSet<string> PassthroughWords = new(StringComparer.OrdinalIgnoreCase) { "api", "rest", "graphql" };

    /// <summary>Whether a row path is (or is under) a passthrough command, for any CLI (gh's api and az's rest included).</summary>
    public static bool IsPassthrough(string path) => path.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(PassthroughWords.Contains);
}
