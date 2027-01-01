using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>One thing the import preview found. A blocking one disables Import until it is settled.</summary>
/// <param name="Code">name_taken, branch_part_taken, bad_name, already_here, newer_schema, bad_file, key_taken, bad_key, copy, secrets, bindings, repos.</param>
/// <param name="Message">One plain sentence for the person.</param>
/// <param name="Blocking">Whether the import cannot go on until it is settled.</param>
public sealed record PackageIssue(string Code, string Message, bool Blocking);

/// <summary>The team a package holds.</summary>
public sealed record PackageTeam(string Uid, string Key, string Name);

/// <summary>A repository in a package.</summary>
public sealed record PackageRepoInfo(string Name, string Role, string? RemoteUrl);

/// <summary>
/// What a package holds and what stands in the way of importing it, read without changing anything.
/// <see cref="Issues"/> is the list of blocking issues and notes; the name-clash step of the Import window works from it
/// and from <see cref="SuggestedName"/>.
/// </summary>
public sealed record ImportPreview(
    bool CanImport,
    PackageTeam? Team,
    string? FinalName,
    string? SuggestedName,
    IReadOnlyList<PackageIssue> Issues,
    IReadOnlyDictionary<string, long> Counts,
    IReadOnlyList<PackageRepoInfo> Repos,
    IReadOnlyList<string> Secrets,
    IReadOnlyList<NotCarriedGroup> NotCarried,
    string? ExportedAt,
    long Bytes,
    IReadOnlyList<LeftOutRule> LeftOut)
{
    /// <summary>Whether the file's team is already here and the file is otherwise readable: it can be imported as a copy.</summary>
    public bool CopyAvailable { get; init; }

    /// <summary>The import was asked as a copy (echoed).</summary>
    public bool AsCopy { get; init; }

    /// <summary>The key the team would get; null while the typed key is refused or the file is not readable.</summary>
    public string? FinalKey { get; init; }

    /// <summary>A free key: set when the file's key is taken, when the typed key is refused, and always for a copy.</summary>
    public string? SuggestedKey { get; init; }

    /// <summary>The manifest's profile: "essentials", or "everything" for a package from before profiles.</summary>
    public string Profile { get; init; } = TeamPackageImport.ProfileEverything;

    /// <summary>The optional parts the export chose (none for an "everything" package).</summary>
    public IReadOnlyList<PackagePart> Parts { get; init; } = [];

    /// <summary>How many secrets the package carries sealed (secrets.sealed); 0 when it has none. They need the passphrase, or <c>withoutSecrets</c>.</summary>
    public int SecretsSealed { get; init; }

    /// <summary>Every secret the manifest lists with its kind, name and field (<c>Secrets</c> has the same ones as labels).</summary>
    public IReadOnlyList<SecretToSet> SecretList { get; init; } = [];

    /// <summary>What the team needs on this computer (the manifest's <c>needs</c>; empty for a package from before needs).</summary>
    public TeamNeeds Needs { get; init; } = new();

    /// <summary>The approvals the package carries (the manifest's <c>approvals</c>); null for a package from before approvals were carried.</summary>
    public CarriedApprovals? Approvals { get; init; }

    /// <summary>The Connections and integrations the file describes (its <c>links</c>, cleaned; for an older file its Connections by name).</summary>
    public IReadOnlyList<LinkEntryData> Links { get; init; } = [];

    /// <summary>The file has no <c>links</c>: it is from before they were written.</summary>
    public bool LinksOld { get; init; }

    /// <summary>What the file's <c>setup.json</c> holds, read and checked; null for a package without one (an older file, or one not made for a move that creates). Nothing is created from it by the preview.</summary>
    public SetupData? Setup { get; init; }
}

/// <summary>One secret the manifest lists, by name only.</summary>
internal sealed record SecretEntry(string Kind, string Name, string Ref, bool Carried)
{
    public string Label => Ref.Length == 0 ? Name : Name + "/" + Ref;
}

/// <summary>An optional part of an essentials package.</summary>
/// <param name="Key">closedDeliverables, transcripts, scriptRuns, hostRuns, logs or homeFiles.</param>
/// <param name="Days">The "last N days" the part was cut to, or null: all of it.</param>
/// <param name="Files">For homeFiles: the files carried, relative to the team folder (members/&lt;member&gt;/home/...); else empty.</param>
public sealed record PackagePart(string Key, int? Days, IReadOnlyList<string> Files);

/// <summary>A member's clone an essentials import makes from a restored repository.</summary>
/// <param name="Member">The member's name.</param>
/// <param name="Team">The team's name after the import.</param>
/// <param name="Repo">The repository's name in the package ("repo" for the team's own).</param>
/// <param name="SourcePath">The restored repository.</param>
/// <param name="BaseBranch">Its base branch, used when the source has no branch of the member.</param>
/// <param name="ClonePath">Where the clone goes.</param>
/// <param name="Branch">The member's branch, with the team's new branch part when the team was renamed.</param>
public sealed record MemberClonePlan(string Member, string Team, string Repo, string SourcePath, string BaseBranch, string ClonePath, string Branch);

/// <summary>Makes a member's clone on import. Tests give a fake; the app's makes the clone a member's first run makes.</summary>
public interface IMemberCloneMaker
{
    /// <summary>Makes the clone the plan names.</summary>
    void CloneMember(MemberClonePlan plan, CancellationToken ct);
}

/// <summary>The member clone of a first run (<see cref="TeamRepos.CloneMemberAsync"/>): a local clone with no remote and no credential helper.</summary>
public sealed class GitMemberCloneMaker(string appRoot) : IMemberCloneMaker
{
    private readonly HostGit _git = new(Path.Combine(appRoot, "data", "git", "empty.gitconfig"));

    /// <inheritdoc />
    public void CloneMember(MemberClonePlan plan, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(plan.ClonePath)!);
        TeamRepos.CloneMemberAsync(_git, plan.Member, plan.Team, plan.SourcePath, plan.BaseBranch, plan.ClonePath, plan.Branch, ct).GetAwaiter().GetResult();
    }
}

/// <summary>Makes a script's folder on import: a git repository of its files, as the app makes one. Tests give a fake.</summary>
public interface IScriptFolderMaker
{
    /// <summary>
    /// Makes <paramref name="folder"/> (already holding the script's files) a script folder. With <paramref name="save"/> the files
    /// are saved as its first version and its commit is returned; without, nothing is saved and null is returned.
    /// </summary>
    string? Make(string folder, bool save, CancellationToken ct);
}

/// <summary>The script folder of the app: a local git repository with no remote, saved as <c>import</c>.</summary>
public sealed class GitScriptFolderMaker(string appRoot) : IScriptFolderMaker
{
    private readonly HostGit _git = new(Path.Combine(appRoot, "data", "git", "empty.gitconfig"));

    /// <inheritdoc />
    public string? Make(string folder, bool save, CancellationToken ct)
    {
        void Run(params string[] args)
        {
            var r = _git.TryRunAsync(folder, args, ct).GetAwaiter().GetResult();
            if (r.ExitCode != 0) throw new InvalidOperationException($"git {args[0]} failed in the script's folder: {(r.Stderr.Trim() is { Length: > 0 } e ? e : r.Stdout.Trim())}");
        }
        Run("init", "-q");
        Run("config", "core.autocrlf", "false");
        if (!save) return null;
        Run("add", "-A");
        Run("-c", "user.name=import: a team file", "-c", "user.email=saved@yawble.invalid", "commit", "-q", "--allow-empty", "-m", "Created");
        var head = _git.TryRunAsync(folder, ["rev-parse", "--verify", "-q", "HEAD"], ct).GetAwaiter().GetResult();
        return head.ExitCode == 0 && head.Stdout.Trim() is { Length: > 0 } sha ? sha : throw new InvalidOperationException("the save made no version");
    }
}

/// <summary>What a package's manifest says about the computer it lands on (<see cref="TeamPackageImport.NeedsOfFile"/>).</summary>
/// <param name="Needs">The manifest's <c>needs</c> (empty for a package from before needs).</param>
/// <param name="Repos">The repositories the package carries.</param>
/// <param name="Secrets">The name of every secret the manifest lists (team variables, Connections and tokens alike), whether or not it was carried. Not what is left to set again: that is <see cref="ImportedSecrets.SetAgainItems"/>.</param>
public sealed record PackageNeeds(TeamNeeds Needs, IReadOnlyList<PackageRepoInfo> Repos, IReadOnlyList<string> Secrets)
{
    /// <summary>The uid of the team the file was made from (the manifest's team uid); null when it names none.</summary>
    public Guid? TeamUid { get; init; }
}

/// <summary>A repository of an import whose origin was set from the package: its label for the person and the cleaned address.</summary>
public sealed record ImportedOrigin(string Label, string Url);

/// <summary>What an import made.</summary>
public sealed record ImportResult(long TeamId, string Name, string Key, string Folder, string TeamRoot, string? BranchPart, IReadOnlyList<string> Needs)
{
    /// <summary>The repositories whose origin the import set, to be asked once after the import is written (<see cref="RepoOriginAsk"/>).</summary>
    public IReadOnlyList<ImportedOrigin> Origins { get; init; } = [];

    /// <summary>What happened to the package's secrets, by name: restored, to set again, to sign in again.</summary>
    public ImportedSecrets Secrets { get; init; } = ImportedSecrets.None;
}

/// <summary>What the import needs from the computer it runs on.</summary>
public sealed class ImportContext
{
    /// <summary>The folder that holds <c>teams/</c>.</summary>
    public required string AppRoot { get; init; }

    /// <summary>The data folder, whose <c>transcripts/</c> folder gets the team's transcripts.</summary>
    public required string DataDir { get; init; }

    /// <summary>The refusal text when another team on this computer has the branch part of a name, else null.</summary>
    public required Func<string, string?> BranchPartRefusal { get; init; }

    /// <summary>Whether a team key is held by a team here.</summary>
    public required Func<string, bool> KeyTaken { get; init; }

    /// <summary>Whether a team folder name is held by a team here or on disk.</summary>
    public required Func<string, bool> FolderTaken { get; init; }

    /// <summary>The part of git.</summary>
    public required ITeamRepoBundler Bundler { get; init; }

    /// <summary>Makes the members' clones of an essentials package; null: the bundler when it makes them too, else git.</summary>
    public IMemberCloneMaker? CloneMaker { get; init; }

    /// <summary>Makes the folders of the package's scripts under <c>data/scripts</c>; null: the app's own (git).</summary>
    public IScriptFolderMaker? ScriptFolderMaker { get; init; }

    /// <summary>Where the database is copied to before the merge; null: no copy.</summary>
    public string? BackupDir { get; init; }

    /// <summary>The clock.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Told each step with its percent (0 to 100). A callback that throws fails the import at that step, and the import cleans up.</summary>
    public Action<string, int>? Progress { get; init; }

    /// <summary>Told the name of each repository just before it is restored.</summary>
    public Action<string>? RepoStarted { get; init; }

    /// <summary>Told how many more bytes were written to this computer (files extracted, repositories restored).</summary>
    public Action<long>? Bytes { get; init; }

    /// <summary>
    /// The folder on this computer a folder binding of the package maps to (the person's mapping), or null when it is not
    /// mapped. Null: a binding maps to the same path when that folder exists here.
    /// </summary>
    public Func<string, string?>? FolderFor { get; init; }

    /// <summary>Who the restored folder and action allows are recorded as added by.</summary>
    public string CarriedBy { get; init; } = "import";

    /// <summary>
    /// True for a move that creates the team's Connections and integrations (set by the move's wiring): a host program arrives with no carried approval
    /// and no pin, so it asks before it runs until the person allows it again, and its bindings keep the key of the Connection they read in the package
    /// (<see cref="TeamProgramBindings.BindThroughIds"/> binds them through the id map of the creation, never by name). False: a file and a move as today.
    /// </summary>
    public bool Creating { get; init; }

    /// <summary>
    /// True for the import of a move: a name or key that is taken here refuses it (<c>name_taken</c>, <c>key_taken</c>), asked once more in the
    /// transaction that writes the team, so the team never gets a new key. False: a file, whose taken key gives the team a new one.
    /// </summary>
    public bool Moving { get; init; }

    /// <summary>Cancels the import between steps; what it made is removed.</summary>
    public CancellationToken Cancel { get; init; }

    /// <summary>Where the staging folder is made; null: the system's temp folder.</summary>
    public string? TempDir { get; init; }

    /// <summary>What to do with the secrets the package carries sealed (the passphrase, or without them, or a move's key); null: none given.</summary>
    public ImportSecrets? Secrets { get; init; }

    /// <summary>
    /// Writes the opened secrets into this computer's own stores once the team is here (<see cref="TeamSecrets.Restore"/>), by the
    /// new team's id. Null: this computer cannot keep secrets, so they are all set again.
    /// </summary>
    public Func<long, IReadOnlyList<SecretItem>, SecretRestore>? RestoreSecrets { get; init; }
}

/// <summary>A package that cannot be imported, with the code of the first blocking issue.</summary>
public sealed class PackageRefusal(string code, string message) : Exception(message)
{
    /// <summary>The code of the issue.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Import team: <see cref="Preview"/> reads a package and changes nothing; <see cref="Apply"/> loads it into a staging
/// database (migrated with the app's own scripts), applies the new name there when the person chose one, then merges the
/// team into the real database in one transaction, so the team never exists under a name that clashes, not even for a
/// moment. A team is found by its uid, never by its name: nothing is merged into a team because the names match.
/// </summary>
public static class TeamPackageImport
{
    /// <summary>The note the preview gives for a name suggestion: "name (2)".</summary>
    public static string NumberedName(string name, int n) => $"{name} ({n.ToString(CultureInfo.InvariantCulture)})";

    /// <summary>
    /// Reads the package at <paramref name="file"/> and says what it holds and what blocks it. <paramref name="chosenName"/>
    /// is the name the person typed in the name step (null: the team's own name). With <paramref name="moving"/> (<see cref="ImportContext.Moving"/>) a
    /// taken name, branch part or key blocks, in the move's own words, and nothing is suggested.
    /// </summary>
    public static ImportPreview Preview(string file, string connectionString, string? chosenName, Func<string, string?> branchPartRefusal,
        string? chosenKey = null, bool asCopy = false, bool moving = false)
    {
        PackageFile package;
        try { package = PackageFile.Open(file); }
        catch (PackageRefusal e)
        {
            return Empty([new PackageIssue(e.Code, e.Message, true)], asCopy);
        }
        using (package)
        {
            try { package.Verify(); }
            catch (PackageRefusal e) { return Empty([new PackageIssue(e.Code, e.Message, true)], asCopy); }

            var m = package.Manifest;
            var team = new PackageTeam(Str(m, "team", "uid") ?? "", Str(m, "team", "key") ?? "", Str(m, "team", "name") ?? "");
            var issues = new List<PackageIssue>();

            var unknown = (m["schema"]?["migrations"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "")
                .Where(n => !SchemaMigrator.Available.Contains(n)).ToList();
            if (unknown.Count > 0)
                issues.Add(new PackageIssue("newer_schema", "This file was made by a newer Yawble. Update Yawble on this computer first.", true));

            using var c = Db.OpenReadOnly(connectionString);
            var names = new List<string>();
            using (var cmd = c.Command("SELECT name FROM teams;"))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) names.Add(r.GetString(0));
            var uidValid = Guid.TryParse(team.Uid, out var uid);
            if (!uidValid)
                issues.Add(new PackageIssue("bad_file", "This team file does not name its team's id; it cannot be imported.", true));
            var uidHere = uidValid
                && c.ScalarLong("SELECT count(*) FROM teams WHERE uid = $u;", ("$u", TeamKeys.UidBytes(uid))) > 0;
            // A copy is offered when the team is here and nothing else is wrong with the file.
            var copyAvailable = uidHere && !issues.Any(i => i.Blocking);
            if (uidHere && !asCopy)
                issues.Add(new PackageIssue("already_here", "This team is already on this computer.", true));
            if (asCopy)
                issues.Add(new PackageIssue("copy", "The copy gets its own key, folder, repositories and branches.", false));

            var finalName = TeamNames.Normalize(string.IsNullOrWhiteSpace(chosenName) ? team.Name : chosenName);
            var nameIssue = NameIssue(finalName, names, branchPartRefusal);
            string? suggestion = null;
            if (moving && nameIssue is not null) issues.Add(InMove(nameIssue));
            else if (nameIssue is not null)
            {
                issues.Add(nameIssue);
                suggestion = Suggest(string.IsNullOrWhiteSpace(chosenName) ? team.Name : TeamNames.Normalize(chosenName), names, branchPartRefusal);
            }

            // Taken as a team's key or as a team's old key, in any letter case.
            bool KeyHere(string k) => c.ScalarLong("""
                SELECT (SELECT count(*) FROM teams WHERE key = $k COLLATE NOCASE) + (SELECT count(*) FROM team_key_aliases WHERE key = $k COLLATE NOCASE);
                """, ("$k", k)) > 0;
            string? finalKey = null, suggestedKey = null;
            if (!string.IsNullOrWhiteSpace(chosenKey))
            {
                var typed = TeamKeys.Normalize(chosenKey, out var problem);
                if (typed is null)
                {
                    issues.Add(new PackageIssue("bad_key", problem!, true));
                    suggestedKey = TeamKeys.Suggest(finalName, KeyHere);
                }
                else if (KeyHere(typed))
                {
                    issues.Add(new PackageIssue("key_taken", $"The key {typed} is used by a team here, as its key or as an old key. Choose another key.", true));
                    suggestedKey = TeamKeys.Suggest(finalName, KeyHere);
                }
                else
                {
                    finalKey = typed;
                    if (asCopy) suggestedKey = TeamKeys.Suggest(finalName, KeyHere);
                }
            }
            else if (team.Key.Length > 0 && !KeyHere(team.Key))
            {
                finalKey = team.Key;
                if (asCopy) suggestedKey = TeamKeys.Suggest(finalName, KeyHere);
            }
            else if (moving && team.Key.Length > 0)
                issues.Add(new PackageIssue(TeamMoveName.KeyTaken, TeamMoveName.KeyTakenText, true));
            else
            {
                if (team.Key.Length > 0)
                    issues.Add(new PackageIssue("key_taken", $"The key {team.Key} is used by another team here; the imported team gets a new key.", false));
                finalKey = suggestedKey = TeamKeys.Suggest(finalName, KeyHere);
            }

            var secretEntries = SecretEntriesOf(m);
            var secrets = secretEntries.Select(s => s.Label).ToList();
            var sealedCount = secretEntries.Count(s => s.Carried);
            if (sealedCount > 0 && package.Zip.GetEntry(TeamPackage.SecretsEntry) is null)
                issues.Add(new PackageIssue("bad_file", $"The file is damaged: it lacks {TeamPackage.SecretsEntry}.", true));
            var notCarried = secretEntries.Where(s => !s.Carried).Select(s => s.Label).ToList();
            if (notCarried.Count > 0)
                issues.Add(new PackageIssue("secrets", $"{notCarried.Count} secret value(s) are not in the file and are set again here: {string.Join(", ", notCarried)}.", false));
            if ((m["bindings"] as JsonArray)?.Count > 0)
                issues.Add(new PackageIssue("bindings", "Folders on the source computer must be chosen again here.", false));
            // A file from before scripts, backlog and goals were carried has no list of scripts, even for a team with none.
            if (m["scripts"] is not JsonArray)
                issues.Add(new PackageIssue("older_file", "This file was made before scripts, backlog and goals were carried. Export the team again to carry them.", false));

            var counts = new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["cards"] = Rows(m, "board_cards"), ["deliverables"] = Rows(m, "deliverable_heads"), ["runs"] = Rows(m, "runs"),
                ["messages"] = Rows(m, "messages"), ["members"] = Rows(m, "members"),
                ["documents"] = (m["files"] as JsonArray ?? []).Count(f => f?["path"]?.GetValue<string>() is { } p && p.StartsWith("team/documents/", StringComparison.Ordinal)),
            };
            var repos = (m["repos"] as JsonArray ?? []).Select(r => new PackageRepoInfo(r?["name"]?.GetValue<string>() ?? "", r?["role"]?.GetValue<string>() ?? "", RepoAddress.Clean(r?["remoteUrl"]?.GetValue<string>()))).ToList();
            var links = TeamLinkMatch.Parse(m["links"], out var linksOld);
            var needsOf = NeedsOf(m);
            if (linksOld) links = TeamLinkMatch.FromNeeds(needsOf);
            SetupData? setup = null;
            try { setup = ReadSetup(package); }
            catch (PackageRefusal e) { issues.Add(new PackageIssue(e.Code, e.Message, true)); }
            return new ImportPreview(!issues.Any(i => i.Blocking), team, finalName, suggestion, issues, counts, repos, secrets, NotCarriedOf(m),
                m["exportedAt"]?.GetValue<string>(), new FileInfo(file).Length, LeftOutOf(m))
            { CopyAvailable = copyAvailable, AsCopy = asCopy, FinalKey = finalKey, SuggestedKey = suggestedKey, Profile = ProfileOf(m), Parts = PartsOf(m), SecretsSealed = sealedCount, SecretList = [.. secretEntries.Select(s => new SecretToSet(s.Kind, s.Name, s.Ref))], Needs = needsOf, Approvals = CarriedApprovals.Parse(m["approvals"]), Links = links, LinksOld = linksOld, Setup = setup };
        }
    }

    /// <summary>The profile of a package that carries no member clones and only the home files it lists.</summary>
    public const string ProfileEssentials = "essentials";

    /// <summary>The profile of a package from before profiles: everything, member clones and homes too.</summary>
    public const string ProfileEverything = "everything";

    /// <summary>The optional part that lists the member home files carried.</summary>
    public const string HomeFilesPart = "homeFiles";

    private static List<SecretEntry> SecretEntriesOf(JsonObject m) =>
        [.. (m["secrets"] as JsonArray ?? []).OfType<JsonObject>().Select(s => new SecretEntry(
            s["kind"] is JsonValue k && k.TryGetValue<string>(out var kind) ? kind : SecretItem.TeamEnvKind,
            s["name"] is JsonValue n && n.TryGetValue<string>(out var name) ? name : "",
            s["ref"] is JsonValue r && r.TryGetValue<string>(out var field) ? field : "",
            s["carried"] is JsonValue c && c.TryGetValue<bool>(out var carried) && carried)).Where(s => s.Name.Length > 0)];

    private static string ProfileOf(JsonObject m) =>
        m["profile"] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : ProfileEverything;

    private static bool IsEssentials(JsonObject m) => ProfileOf(m) == ProfileEssentials;

    /// <summary>The parts the manifest lists; a package from before profiles has none.</summary>
    private static IReadOnlyList<PackagePart> PartsOf(JsonObject m) =>
        [.. (m["parts"] as JsonArray ?? []).OfType<JsonObject>().Select(o => o["key"] is JsonValue k && k.TryGetValue<string>(out var key) && key.Length > 0
            ? new PackagePart(key, o["days"] is JsonValue d && d.TryGetValue<int>(out var days) ? days : null,
                [.. (o["files"] as JsonArray ?? []).Select(f => f is JsonValue fv && fv.TryGetValue<string>(out var p) ? p : null).OfType<string>()])
            : null).OfType<PackagePart>()];

    /// <summary>
    /// What the package's manifest says the team needs here, the repositories it carries and the names of the secrets
    /// it lists (every one, restored or not), read without checking the file's hashes (the import checks them). Refuses a file that is not
    /// a team package (<see cref="PackageRefusal"/>).
    /// </summary>
    public static PackageNeeds NeedsOfFile(string file)
    {
        using var package = PackageFile.Open(file);
        var m = package.Manifest;
        return new PackageNeeds(NeedsOf(m),
            [.. (m["repos"] as JsonArray ?? []).Select(r => new PackageRepoInfo(r?["name"]?.GetValue<string>() ?? "", r?["role"]?.GetValue<string>() ?? "", RepoAddress.Clean(r?["remoteUrl"]?.GetValue<string>())))],
            [.. (m["secrets"] as JsonArray ?? []).Select(s => s?["name"]?.GetValue<string>() ?? "").Where(s => s.Length > 0)])
        {
            TeamUid = Guid.TryParse(Str(m, "team", "uid"), out var uid) ? uid : null,
        };
    }

    /// <summary>
    /// The entries of the package's <c>links</c> (an older file: its Connections by name) and whether the file is an older one, as the preview
    /// reads them. A file that is not a package has none (<c>Old</c> true).
    /// </summary>
    public static (IReadOnlyList<LinkEntryData> Entries, bool Old) LinksOfFile(string file)
    {
        try
        {
            using var package = PackageFile.Open(file);
            var links = TeamLinkMatch.Parse(package.Manifest["links"], out var old);
            return (old ? TeamLinkMatch.FromNeeds(NeedsOf(package.Manifest)) : links, old);
        }
        catch (PackageRefusal) { return ([], true); }
    }

    /// <summary>
    /// The settings of the package's <c>setup.json</c>, read and checked (limits, hidden characters, the entry count and size the manifest lists).
    /// Null for a package without one. Refuses a listed entry that is missing, that is larger than 8 MiB or that cannot be read
    /// (<see cref="PackageRefusal"/> <c>bad_file</c>). Creates nothing.
    /// </summary>
    public static SetupData? SetupOfFile(string file)
    {
        using var package = PackageFile.Open(file);
        return ReadSetup(package);
    }

    private static SetupData? ReadSetup(PackageFile package)
    {
        if (package.Manifest["setup"] is not JsonObject listed) return null;
        var bytes = package.EntryBytes(TeamLinkSetup.EntryName, TeamLinkSetup.MaxFileBytes)
            ?? throw new PackageRefusal("bad_file", $"The file is damaged: it lacks {TeamLinkSetup.EntryName}.");
        SetupData data;
        try { data = TeamLinkSetup.Read(bytes); }
        catch (SetupRefusal e) { throw new PackageRefusal("bad_file", $"The file is damaged: {TeamLinkSetup.EntryName}: {e.Message}"); }
        var entries = listed["entries"] is JsonValue ev && ev.TryGetValue<int>(out var n) ? n : -1;
        var size = listed["bytes"] is JsonValue bv && bv.TryGetValue<long>(out var b) ? b : -1;
        if (entries != data.Entries.Count || size != bytes.Length)
            throw new PackageRefusal("bad_file", $"The file is damaged: {TeamLinkSetup.EntryName} does not match what the manifest says about it.");
        return data;
    }

    /// <summary>
    /// Whether the settings the sealed secrets were bound to are the ones in the file: opens the secrets with <paramref name="secrets"/> and compares the
    /// hashes in them with the exact bytes of the file's <c>setup.json</c> and <c>manifest.json</c>. <see cref="HashCheck.HashMissing"/> for a
    /// package whose payload is the bare list (or that has no sealed secrets): nothing was bound. A wrong key or a changed entry is the same
    /// refusal as for any open (<c>secrets_wrong_key</c>).
    /// </summary>
    public static HashCheck CheckBinding(string file, ImportSecrets secrets)
    {
        using var package = PackageFile.Open(file);
        if (package.Zip.GetEntry(TeamPackage.SecretsEntry) is null) return HashCheck.HashMissing;
        var entry = package.Zip.GetEntry(TeamPackage.SecretsEntry)!;
        string text;
        using (var reader = new StreamReader(entry.Open(), System.Text.Encoding.UTF8)) text = reader.ReadToEnd();
        var payload = secrets.OpenPayload(text);
        return SecretSeal.CompareHashes(payload, package.EntryBytes(TeamLinkSetup.EntryName, TeamLinkSetup.MaxFileBytes),
            package.EntryBytes(TeamPackage.ManifestEntry, 256L * 1024 * 1024));
    }

    /// <summary>Whether the file holds a sealed secrets entry (a package made without secrets, or with none to carry, has none).</summary>
    public static bool HasSealedSecrets(string file)
    {
        using var package = PackageFile.Open(file);
        return package.Zip.GetEntry(TeamPackage.SecretsEntry) is not null;
    }

    /// <summary>The approvals the package carries (its manifest's <c>approvals</c>); null for an older file or one that is not a package.</summary>
    public static CarriedApprovals? ApprovalsOfFile(string file)
    {
        try
        {
            using var package = PackageFile.Open(file);
            return CarriedApprovals.Parse(package.Manifest["approvals"]);
        }
        catch (PackageRefusal) { return null; }
    }

    private static TeamNeeds NeedsOf(JsonObject m)
    {
        if (m["needs"] is not JsonObject needs) return new TeamNeeds();
        try { return TeamNeeds.Parse(needs.ToJsonString()); }
        catch (JsonException) { return new TeamNeeds(); }
    }

    private static ImportPreview Empty(IReadOnlyList<PackageIssue> issues, bool asCopy) =>
        new(false, null, null, null, issues, new Dictionary<string, long>(), [], [], [], null, 0, []) { AsCopy = asCopy };

    /// <summary>
    /// What the file does not carry, by group. A file from before the groups listed table names: each maps to its group, with no count.
    /// </summary>
    private static IReadOnlyList<NotCarriedGroup> NotCarriedOf(JsonObject m)
    {
        var groups = new List<NotCarriedGroup>();
        var oldTables = new List<string>();
        foreach (var n in (m["notCarried"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (n["table"] is JsonValue t && t.TryGetValue<string>(out var table)) { oldTables.Add(table); continue; }
            if (n["key"] is JsonValue k && k.TryGetValue<string>(out var key) && n["label"] is JsonValue l && l.TryGetValue<string>(out var label))
                groups.Add(new NotCarriedGroup(key, label, n["why"] is JsonValue w && w.TryGetValue<string>(out var why) ? why : "",
                    n["count"] is JsonValue c && c.TryGetValue<long>(out var count) ? count : null));
        }
        groups.AddRange(TeamNotCarried.OfTables(oldTables).Where(g => groups.All(x => x.Key != g.Key)));
        return groups;
    }

    /// <summary>What the manifest says the export left out per rule; a package from before the rules has none.</summary>
    private static IReadOnlyList<LeftOutRule> LeftOutOf(JsonObject m) =>
        [.. (m["leftOut"] as JsonArray ?? []).Select(n => n is JsonObject o && o["rule"]?.GetValue<string>() is { } rule
            ? new LeftOutRule(rule, o["count"]?.GetValue<long>() ?? 0, o["bytes"]?.GetValue<long>() ?? 0) : null).OfType<LeftOutRule>()];

    private static long Rows(JsonObject m, string table) =>
        (m["tables"] as JsonArray ?? []).FirstOrDefault(t => t?["name"]?.GetValue<string>() == table)?["rows"]?.GetValue<long>() ?? 0;

    private static string? Str(JsonObject m, string a, string b) => m[a]?[b] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The blocking issue a name has on this computer, or null when it is free.</summary>
    internal static PackageIssue? NameIssue(string name, IReadOnlyList<string> existing, Func<string, string?> branchPartRefusal)
    {
        if (name.Length == 0 || name.Contains('/'))
            return new PackageIssue("bad_name", "A team name is not empty and has no '/'.", true);
        if (existing.Any(n => TeamNames.Same(n, name)))
            return new PackageIssue("name_taken", $"There is already a team named '{name}' on this computer (a name is the same in any letter case). Choose a new name for the imported team.", true);
        if (branchPartRefusal(name) is { } why)
            return new PackageIssue("branch_part_taken", why, true);
        return null;
    }

    /// <summary>A name's issue as a move says it: one code for a taken name and a taken branch part, and no other team's name.</summary>
    private static PackageIssue InMove(PackageIssue issue) => issue.Code switch
    {
        "name_taken" => new PackageIssue(TeamMoveName.Taken, TeamMoveName.TakenText, true),
        "branch_part_taken" => new PackageIssue(TeamMoveName.Taken, TeamMoveName.PartTakenText, true),
        _ => issue,
    };

    /// <summary>
    /// The last look before a moved team is written, in the transaction that writes it, so nothing can take its name or key after it.
    /// Refuses as <see cref="Preview"/> does for a move, the team itself first: its own copy never takes its name or key.
    /// </summary>
    private static void RefuseTaken(SqliteConnection main, SqliteTransaction tx, Guid uid, string name, string key, Func<string, string?> branchPartRefusal)
    {
        if (main.ScalarLong(tx, "SELECT count(*) FROM main.teams WHERE uid = $u;", ("$u", TeamKeys.UidBytes(uid))) > 0)
            throw new PackageRefusal("already_here", "This team is already on this computer.");
        var names = new List<string>();
        using (var cmd = main.Command(tx, "SELECT name FROM main.teams;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) names.Add(r.GetString(0));
        if (NameIssue(name, names, branchPartRefusal) is { } issue)
        {
            var told = InMove(issue);
            throw new PackageRefusal(told.Code, told.Message);
        }
        if (main.ScalarLong(tx, """
                SELECT (SELECT count(*) FROM main.teams WHERE key = $k COLLATE NOCASE) + (SELECT count(*) FROM main.team_key_aliases WHERE key = $k COLLATE NOCASE);
                """, ("$k", key)) > 0)
            throw new PackageRefusal(TeamMoveName.KeyTaken, TeamMoveName.KeyTakenText);
    }

    /// <summary>"name (2)", "name (3)" ...: the first that has no clash.</summary>
    internal static string Suggest(string name, IReadOnlyList<string> existing, Func<string, string?> branchPartRefusal)
    {
        // A '/' is never accepted in a name, so a stem that has one would never find a free candidate.
        var stem = name.Replace('/', '-').Trim();
        if (stem.Length == 0) stem = "Imported team";
        for (var n = 2; ; n++)
        {
            var candidate = NumberedName(stem, n);
            if (NameIssue(candidate, existing, branchPartRefusal) is null) return candidate;
        }
    }

    /// <summary>
    /// Imports the package. <paramref name="newName"/> is the name chosen in the name step (null: the package's own name).
    /// Refuses with a <see cref="PackageRefusal"/> while any blocking issue stands, before anything is written. A failure
    /// after that leaves no team, no row and no folder behind.
    /// </summary>
    public static ImportResult Apply(string file, string connectionString, string? newName, ImportContext ctx, string? newKey = null, bool asCopy = false)
    {
        void Step(string step, int percent)
        {
            ctx.Cancel.ThrowIfCancellationRequested();
            ctx.Progress?.Invoke(step, percent);
        }

        Step("checking", 2);
        var preview = Preview(file, connectionString, newName, ctx.BranchPartRefusal, newKey, asCopy, ctx.Moving);
        if (preview.Issues.FirstOrDefault(i => i.Blocking) is { } blocking) throw new PackageRefusal(blocking.Code, blocking.Message);
        // Asked again through the context's own check: the key may have been taken since the preview.
        if (preview.FinalKey is not { } chosenKey) throw new PackageRefusal("bad_key", "the file's team has no usable key");
        if (!string.IsNullOrWhiteSpace(newKey) && ctx.KeyTaken(chosenKey))
            throw new PackageRefusal("key_taken", $"The key {chosenKey} is used by a team here, as its key or as an old key. Choose another key.");
        var finalName = preview.FinalName!;
        // A package with sealed secrets goes on only with the passphrase (or the move's key), or by choosing to leave them out.
        if (preview.SecretsSealed > 0 && ctx.Secrets is not { WithoutSecrets: true } and not { Passphrase.Length: > 0 } and not { RecipientPrivateKey.Length: > 0 })
            throw new BusRefusal(SecretSeal.WrongKeyCode, "The file carries secrets: give its passphrase, or import without them.");

        var stagingDir = Path.Combine(ctx.TempDir ?? Path.GetTempPath(), "yawble-import-" + Guid.NewGuid().ToString("N"));
        string? teamRoot = null;
        // What this import made outside the database, so a failure puts the computer back as it was.
        var created = new Created();
        try
        {
            Step("staging", 8);
            Directory.CreateDirectory(stagingDir);
            using var package = PackageFile.Open(file);
            var manifest = package.Manifest;
            // Opened first: a wrong passphrase or a changed entry refuses before anything is written. The values stay in memory only.
            var openedSecrets = OpenSecrets(package, preview.SecretsSealed, ctx.Secrets);
            var sourceName = preview.Team!.Name;
            var sourceId = manifest["team"]?["id"]?.GetValue<long>() ?? throw new PackageRefusal("bad_file", "the file does not name the team's row");

            var stagingCs = $"Data Source={Path.Combine(stagingDir, "staging.db")};Pooling=False";
            SchemaMigrator.Migrate(stagingCs);
            // The one column no migration adds: the merge copies every column this computer's tables have, so staging has it as well.
            using (var staged = Db.OpenBare(stagingCs)) Policy.PolicyStore.EnsureRefusedStartColumn(staged);
            Step("rows", 15);
            LoadRows(package, stagingCs, ctx.Cancel);
            Step("preparing", 35);

            // Key and folder: free ones, picked now. A moved team keeps its key: one that was taken since the preview is refused before the write.
            var key = ctx.Moving || !string.IsNullOrWhiteSpace(newKey) || (chosenKey.Length > 0 && !ctx.KeyTaken(chosenKey))
                ? chosenKey
                : TeamKeys.Suggest(finalName, ctx.KeyTaken);
            var folder = TeamFolderNames.Pick(key, ctx.FolderTaken);
            teamRoot = Path.Combine(Path.GetFullPath(ctx.AppRoot), "teams", TeamRepos.Segment(folder));
            if (Directory.Exists(teamRoot) && Directory.EnumerateFileSystemEntries(teamRoot).Any())
                // The folder is named after the key, which a move never tells.
                throw new PackageRefusal("folder_taken", ctx.Moving ? "the folder of the moved team is already in use" : $"the folder {folder} is already in use");

            var renamed = !string.Equals(sourceName, finalName, StringComparison.Ordinal);
            // A folder that already holds files is never written into: a team renamed after the export leaves its old transcripts
            // under the old name, which is the name this team can have again.
            var transcriptsRoot = FreeTranscriptsRoot(ctx.DataDir, finalName);
            // A copy is a new team: its own uid, and its own value for every text key the original holds here.
            var copyUid = asCopy ? TeamKeys.NewUid(ctx.Clock.GetUtcNow()) : (Guid?)null;
            // A copy never shares a branch part with the original: the part a rename kept in the file is not the copy's.
            var sourcePart = SourceBranchPart(manifest);
            var freshPart = renamed || (asCopy && !string.Equals(sourcePart, TeamRepos.SlugOf(finalName), StringComparison.Ordinal));
            var branchPart = PrepareStaging(stagingCs, connectionString, sourceId, finalName, renamed, key, folder, ctx.Clock, transcriptsRoot, copyUid, freshPart);
            PrepareWaitingWork(stagingCs, sourceId);

            Step("files", 45);
            created.Note(teamRoot, Path.Combine(ctx.DataDir, "transcripts"), transcriptsRoot, Path.Combine(Path.GetFullPath(ctx.AppRoot), "teams"));
            var essentials = IsEssentials(manifest);
            var members = essentials ? AgentMembers(stagingCs, sourceId) : [];
            HashSet<string>? homeFiles = null;
            if (essentials)
            {
                homeFiles = HomeFilesOf(manifest);
                // Fresh homes: nothing of the source's homes comes but the files the export listed.
                foreach (var member in members) Directory.CreateDirectory(Path.Combine(teamRoot, "members", TeamRepos.Segment(member.Name), "home"));
            }
            Extract(package, teamRoot, transcriptsRoot, created, (n, total) => Step("files", 45 + 20 * n / Math.Max(1, total)), ctx.Bytes, homeFiles);
            RestoreScripts(package, stagingCs, connectionString, ctx, created);
            Step("repositories", 65);
            var origins = new List<ImportedOrigin>();
            var originNotes = new List<string>();
            RestoreRepos(package, teamRoot, ctx.Bundler, freshPart ? (sourcePart, branchPart) : (null, null),
                (n, total) => Step("repositories", 65 + 15 * n / Math.Max(1, total)), ctx.RepoStarted, ctx.Cancel, ctx.Bytes, origins, originNotes);
            if (essentials)
            {
                var maker = ctx.CloneMaker ?? ctx.Bundler as IMemberCloneMaker ?? new GitMemberCloneMaker(ctx.AppRoot);
                RebuildClones(stagingCs, sourceId, package, teamRoot, finalName, branchPart ?? TeamRepos.SlugOf(finalName), members, maker,
                    (n, total) => Step("repositories", 80 + 2 * n / Math.Max(1, total)), ctx.Cancel);
            }
            Step("finishing", 82);
            FixRepoPaths(stagingCs, sourceId, package, teamRoot, ctx.AppRoot);
            TeamFolderNames.WriteMarker(teamRoot, copyUid ?? Guid.Parse(preview.Team.Uid));

            // Read before the write: nothing after the commit may fail for it.
            var missingRoles = RolesNotHere(stagingCs, connectionString, sourceId);
            Step("merging", 88);
            var approvals = preview.Approvals ?? LegacyApprovals(stagingCs, sourceId);
            // The items' new ids are known only when the merge has moved them, so their files are put in place inside the merge,
            // before it commits: a file that cannot be written rolls the whole import back.
            var attachmentNotes = new List<string>();
            var (newId, restore, renumbered) = Merge(connectionString, Path.Combine(stagingDir, "staging.db"), sourceId, ctx, created, approvals,
                Guid.TryParse(preview.Team.Uid, out var originalUid) ? (Guid?)originalUid : null,
                offsets => PlaceBacklogFiles(package, ctx, created, offsets.GetValueOrDefault("backlog_items"), attachmentNotes),
                ctx.Moving ? (main, tx) => RefuseTaken(main, tx, Guid.Parse(preview.Team.Uid), finalName, key, ctx.BranchPartRefusal) : null,
                (main, tx, teamId, moved) => TeamAlertDismissals.Restore(main, tx, manifest[TeamAlertDismissals.ManifestField], sourceId, sourceName, finalName, teamId, moved),
                ownNumbers: (manifest["schema"]?["migrations"] as JsonArray ?? []).Any(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s == "0133_imported_card_items"));
            ctx.Progress?.Invoke("done", 100);
            var secretsDone = RestoreOpened(ctx, newId, openedSecrets, preview.SecretList);
            var needs = new List<string>();
            // First: the list is cut when it is long.
            if (renumbered is not null) needs.Add(renumbered);
            foreach (var s in secretsDone.SetAgain) needs.Add($"Enter the value of {s} again");
            if (preview.Issues.Any(i => i.Code == "bindings")) needs.Add("Choose the folders on this computer again");
            foreach (var role in missingRoles)
                needs.Add($"The hire list role '{TeamLinkClean.Cut(TeamLinkClean.Text(role, new HashSet<string>(StringComparer.Ordinal), "label"), 100)}' is not on this computer: add it under Settings > Teams > Roles");
            needs.AddRange(restore.NotRestored);
            needs.AddRange(attachmentNotes);
            needs.AddRange(originNotes);
            // What the original has with the organization, email and integrations is not carried: the copy is a new team there.
            if (asCopy) needs.Add("Connect this copy to your organization, email and integrations again: it does not share the original's links");
            needs.Add("Sign in to the agent CLIs this team uses, if they are not signed in here");
            return new ImportResult(newId, finalName, key, folder, teamRoot, branchPart, needs) { Secrets = secretsDone, Origins = origins };
        }
        catch
        {
            if (teamRoot is not null) TryDeleteDirectory(teamRoot);
            created.Undo();
            throw;
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    /// <summary>The roles of the staged team's hire list, in its order, that this computer's catalog does not have (a name is the same in any letter case). The names are as the file has them.</summary>
    private static List<string> RolesNotHere(string stagingCs, string connectionString, long sourceId)
    {
        using var staged = Db.Open(stagingCs);
        using var here = Db.OpenReadOnly(connectionString);
        var known = here.Query("SELECT name FROM roles;", r => r.GetString(0)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. staged.Query("SELECT role FROM team_hire_list WHERE team_id = $t ORDER BY position, role;", r => r.GetString(0), ("$t", sourceId)).Where(r => !known.Contains(r))];
    }

    /// <summary>
    /// Checks the passphrase against the package's sealed secrets without importing anything or keeping what it opens. A package
    /// with no sealed secrets passes. A wrong passphrase, or a changed entry, is refused with code secrets_wrong_key.
    /// </summary>
    public static void CheckPassphrase(string file, string? passphrase)
    {
        using var package = PackageFile.Open(file);
        if (SecretEntriesOf(package.Manifest).All(s => !s.Carried)) return;
        _ = OpenSecrets(package, 1, new ImportSecrets(passphrase ?? ""));
    }

    /// <summary>The secrets the package carries, opened in memory (never written anywhere); null when none are to be restored.</summary>
    private static IReadOnlyList<SecretItem>? OpenSecrets(PackageFile package, int sealedCount, ImportSecrets? choice)
    {
        if (sealedCount == 0 || choice is null || choice.WithoutSecrets) return null;
        var entry = package.Zip.GetEntry(TeamPackage.SecretsEntry) ?? throw new PackageRefusal("bad_file", $"The file is damaged: it lacks {TeamPackage.SecretsEntry}.");
        string text;
        using (var reader = new StreamReader(entry.Open(), System.Text.Encoding.UTF8)) text = reader.ReadToEnd();
        return choice.Open(text);
    }

    /// <summary>
    /// Restores the opened secrets into this computer's stores; what cannot be restored is listed to set again, and so is every
    /// secret the package listed that was not carried (or was left out by choice). Then the integration tokens are test-called later by the caller.
    /// </summary>
    private static ImportedSecrets RestoreOpened(ImportContext ctx, long teamId, IReadOnlyList<SecretItem>? opened, IReadOnlyList<SecretToSet> listed)
    {
        var restored = new List<string>();
        var again = new List<string>();
        var kept = new List<string>();
        var againItems = new List<SecretToSet>();
        var handled = new HashSet<SecretToSet>();
        if (opened is { Count: > 0 })
        {
            SecretRestore? done = null;
            try { done = ctx.RestoreSecrets?.Invoke(teamId, opened); }
            catch (Exception e) when (e is not OperationCanceledException) { /* every one is then set again; the team itself is imported */ }
            if (done is null)
            {
                foreach (var i in opened)
                {
                    var item = new SecretToSet(i.Kind, i.Name, i.Ref);
                    again.Add(i.Label);
                    againItems.Add(item);
                    handled.Add(item);
                }
            }
            else
            {
                restored.AddRange(done.Restored);
                again.AddRange(done.SetAgain);
                kept.AddRange(done.Kept);
                againItems.AddRange(done.SetAgainItems);
                foreach (var h in done.HandledItems) handled.Add(h);
            }
        }
        // What the package lists and the import did not restore or keep (not carried, or left out by choice) is set again too.
        foreach (var s in listed)
            if (handled.Add(s))
            {
                again.Add(s.Label);
                againItems.Add(s);
            }
        return new ImportedSecrets(restored, again, []) { Kept = kept, SetAgainItems = againItems };
    }

    /// <summary>The files and folders an import made outside the database, so a failed one can remove exactly those.</summary>
    private sealed class Created
    {
        private string? _transcriptsParent, _transcriptsRoot, _teamsParent;
        private bool _parentExisted, _rootExisted, _teamsExisted;
        private readonly List<string> _files = [];
        private readonly List<string> _other = [];

        /// <summary>Remembers what was there before the import wrote anything.</summary>
        public void Note(string teamRoot, string transcriptsParent, string transcriptsRoot, string teamsParent)
        {
            _transcriptsParent = transcriptsParent; _transcriptsRoot = transcriptsRoot; _teamsParent = teamsParent;
            _parentExisted = Directory.Exists(transcriptsParent);
            _rootExisted = Directory.Exists(transcriptsRoot);
            _teamsExisted = Directory.Exists(teamsParent);
        }

        public void File(string path) => _files.Add(path);

        /// <summary>A file (the pre-import backup) that goes when the import fails.</summary>
        public void Other(string path) => _other.Add(path);

        private readonly List<string> _folders = [];

        /// <summary>A folder (with git's read-only files in it) the import makes whole and removes whole when it fails.</summary>
        public void Folder(string path) => _folders.Add(path);

        private readonly List<string> _emptyFolders = [];

        /// <summary>A folder the import made that goes when it fails and holds nothing.</summary>
        public void EmptyFolder(string path) => _emptyFolders.Add(path);

        public void Undo()
        {
            foreach (var f in _files.Concat(_other))
            {
                try { System.IO.File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            foreach (var folder in _folders)
            {
                try
                {
                    if (!Directory.Exists(folder)) continue;
                    // git marks its object files read-only, which a plain recursive delete refuses on Windows.
                    foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) System.IO.File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(folder, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            foreach (var d in _emptyFolders) RemoveIfEmpty(d);
            if (_transcriptsRoot is null) return;
            // A transcripts folder of the same name that was already there keeps what it held; one the import made goes whole.
            if (!_rootExisted) TryDeleteDirectory(_transcriptsRoot);
            else RemoveEmptyFolders(_transcriptsRoot);
            if (!_parentExisted) RemoveIfEmpty(_transcriptsParent!);
            if (!_teamsExisted) RemoveIfEmpty(_teamsParent!);
        }

        private static void RemoveIfEmpty(string dir)
        {
            try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void RemoveEmptyFolders(string root)
        {
            try
            {
                foreach (var d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length)) RemoveIfEmpty(d);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Gives every script of the staging database a key that is free here and a folder of its own under <c>data/scripts</c> holding the
    /// files the package carries for it, so a script is never shared with another team's: editing or deleting it touches no other.
    /// A script that had a saved version gets it back as its saved version, and the working files that differed from it are put in place
    /// unsaved; one that never had one is only its working files. What it makes is removed again when the import fails.
    /// </summary>
    private static void RestoreScripts(PackageFile package, string stagingCs, string connectionString, ImportContext ctx, Created created)
    {
        using var staging = Db.OpenBare(stagingCs);
        var scripts = staging.Query("SELECT id, key FROM scripts ORDER BY id;", r => (Id: r.GetInt64(0), Key: r.GetString(1)));
        if (scripts.Count == 0) return;
        var listed = (package.Manifest["scripts"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(o => o["key"]?.GetValue<string>() ?? "", o => o, StringComparer.Ordinal);
        var scriptsRoot = Path.Combine(ctx.DataDir, "scripts");
        var maker = ctx.ScriptFolderMaker ?? new GitScriptFolderMaker(ctx.AppRoot);
        using var main = Db.OpenReadOnly(connectionString);
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, oldKey) in scripts)
        {
            ctx.Cancel.ThrowIfCancellationRequested();
            if (!Scripts.ScriptFolders.IsKey(oldKey)) throw new PackageRefusal("bad_file", $"the file holds a script with a key this version does not know: {oldKey}");
            var others = scripts.Where(s => s.Id != id).Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool Taken(string k) => given.Contains(k) || others.Contains(k)
                || main.ScalarLong("SELECT count(*) FROM scripts WHERE key = $k COLLATE NOCASE;", ("$k", k)) > 0 || Directory.Exists(Path.Combine(scriptsRoot, k));
            var key = oldKey;
            for (var n = 2; Taken(key); n++)
            {
                var suffix = "-" + n.ToString(CultureInfo.InvariantCulture);
                key = oldKey[..Math.Min(oldKey.Length, 63 - suffix.Length)].TrimEnd('-') + suffix;
            }
            given.Add(key);
            var folder = Path.Combine(scriptsRoot, key);
            created.Folder(folder);
            Directory.CreateDirectory(folder);
            listed.TryGetValue(oldKey, out var item);
            WriteScriptFiles(package, folder, item?["files"] as JsonArray, "scripts/", oldKey, ctx);
            // The saved version is committed as it was saved; the working files that differed from it then replace the files of the
            // folder (a file deleted since the save is gone) and stay unsaved, as on the source.
            var commit = maker.Make(folder, item?["saved"]?.GetValue<bool>() == true, ctx.Cancel);
            if (item?["working"] is JsonArray working)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    else File.Delete(entry);
                }
                WriteScriptFiles(package, folder, working, TeamPackage.ScriptWorkingPrefix, oldKey, ctx);
            }
            // The commit it had on the source is not in this folder: the new script has its own first version, or none.
            staging.Exec("UPDATE scripts SET key = $k, folder = NULL, saved_commit = $c WHERE id = $id;", ("$k", key), ("$c", commit), ("$id", id));
        }
    }

    /// <summary>
    /// Puts the files attached to the package's backlog items in <c>data/backlog/&lt;label&gt;/</c> under each item's new label (its id
    /// moved by <paramref name="offset"/>), the order file with them. A folder that already holds files, or that is a link or on one, is never
    /// written into: that item's files are left out and named in <paramref name="notes"/>. What it makes is removed again when the import fails.
    /// </summary>
    private static void PlaceBacklogFiles(PackageFile package, ImportContext ctx, Created created, long offset, List<string> notes)
    {
        var parent = Path.Combine(ctx.DataDir, Board.BacklogFiles.Folder);
        foreach (var group in (package.Manifest["backlogFiles"] as JsonArray ?? []).OfType<JsonObject>())
        {
            ctx.Cancel.ThrowIfCancellationRequested();
            var label = group["label"]?.GetValue<string>() ?? "";
            var id = Board.BacklogFiles.LabelId(label) ?? throw new PackageRefusal("bad_file", $"the file holds attachments for an item it does not name: {label}");
            var newLabel = Board.BoardStore.Label(id + offset);
            var dest = Path.Combine(parent, newLabel);
            if (Ops.PathLinks.FirstLink(ctx.DataDir, Path.Combine(Board.BacklogFiles.Folder, newLabel)) is not null
                || (Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any()) || File.Exists(dest))
            {
                notes.Add($"The files attached to item {newLabel} were not restored: a folder for it is already there");
                continue;
            }
            if (!Directory.Exists(parent)) created.EmptyFolder(parent);
            created.Folder(dest);
            Directory.CreateDirectory(dest);
            foreach (var file in (group["files"] as JsonArray ?? []).OfType<JsonObject>())
            {
                ctx.Cancel.ThrowIfCancellationRequested();
                var name = file["path"]?.GetValue<string>() ?? "";
                if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(['/', '\\']) >= 0 || Path.GetFileName(name) != name)
                    throw new PackageRefusal("bad_file", $"the file holds an attachment with a name that is not a file name: {name}");
                var entry = package.Zip.GetEntry(TeamPackage.BacklogFilesPrefix + label + "/" + name) ?? throw new PackageRefusal("bad_file", $"the file lacks {TeamPackage.BacklogFilesPrefix}{label}/{name}");
                using var input = entry.Open();
                using var output = new FileStream(Path.Combine(dest, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                ctx.Bytes?.Invoke(output.Length);
            }
        }
    }

    /// <summary>Writes the files <paramref name="list"/> names, from the zip's <paramref name="prefix"/> + key folder, into the script's folder.</summary>
    private static void WriteScriptFiles(PackageFile package, string folder, JsonArray? list, string prefix, string oldKey, ImportContext ctx)
    {
        foreach (var file in (list ?? []).OfType<JsonObject>())
        {
            ctx.Cancel.ThrowIfCancellationRequested();
            var path = file["path"]?.GetValue<string>() ?? "";
            if (path.Split('/', '\\').Any(p => p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new PackageRefusal("bad_file", $"the file holds a script file inside a .git folder: {path}");
            var dest = SafeJoin(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var entry = package.Zip.GetEntry(prefix + oldKey + "/" + path) ?? throw new PackageRefusal("bad_file", $"the file lacks {prefix}{oldKey}/{path}");
            using var input = entry.Open();
            using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            ctx.Bytes?.Invoke(output.Length);
        }
    }

    /// <summary>The team's transcripts folder under <c>transcripts/</c>: its name's own, or "name (2)", "name (3)" ... while one holds files.</summary>
    private static string FreeTranscriptsRoot(string dataDir, string teamName)
    {
        var parent = Path.Combine(dataDir, "transcripts");
        var segment = TeamRepos.Segment(teamName);
        for (var n = 1; ; n++)
        {
            var root = Path.Combine(parent, n == 1 ? segment : NumberedName(segment, n));
            if (!Directory.Exists(root) || !Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Any()) return root;
        }
    }

    private static string? SourceBranchPart(JsonObject m) => m["team"]?["branchName"]?.GetValue<string>() ?? TeamRepos.SlugOf(m["team"]?["name"]?.GetValue<string>() ?? "");

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void LoadRows(PackageFile package, string stagingCs, CancellationToken ct)
    {
        using var c = Db.OpenBare(stagingCs);
        c.Exec("PRAGMA foreign_keys=OFF;");
        // The staging database holds what the package holds, as it is: the triggers that number new rows must not touch it.
        var triggers = new List<string>();
        using (var cmd = c.Command("SELECT name FROM sqlite_master WHERE type = 'trigger';"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) triggers.Add(r.GetString(0));
        foreach (var t in triggers) c.Exec($"DROP TRIGGER \"{t}\";");

        using var tx = c.BeginTransaction();
        foreach (var table in package.Manifest["tables"] as JsonArray ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var name = table?["name"]?.GetValue<string>() ?? "";
            if (TeamPackageSchema.NeverCarried(name)) continue; // a file made before the table was left out
            var entry = package.Zip.GetEntry("db/" + name + ".jsonl") ?? throw new PackageRefusal("bad_file", $"the file lacks the rows of {name}");
            var have = new HashSet<string>(StringComparer.Ordinal);
            using (var cmd = c.Command(tx, "SELECT name FROM pragma_table_info($t);", ("$t", name)))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) have.Add(r.GetString(0));
            if (have.Count == 0) continue;
            using var reader = new StreamReader(entry.Open());
            // Waiting work is checked row by row: a row the table refuses is left out, and the import goes on.
            var waiting = name == "pending_deliveries";
            SqliteCommand? insert = null;
            List<string>? columns = null;
            try
            {
                while (reader.ReadLine() is { Length: > 0 } line)
                {
                    using var doc = JsonDocument.Parse(line);
                    if (insert is null)
                    {
                        columns = waiting ? ["subscriber", "seq", "started"] : doc.RootElement.EnumerateObject().Select(p => p.Name).Where(have.Contains).ToList();
                        insert = c.CreateCommand();
                        insert.Transaction = tx;
                        // A row of the old-to-new list that breaks the table's own rules (a duplicate, a value it refuses) is left out: the file is not trusted for it.
                        var or = name is "backlog_item_origins" or "backlog_text_numbers" ? "OR IGNORE " : "";
                        insert.CommandText = $"INSERT {or}INTO \"{name}\" ({string.Join(", ", columns.Select(n => "\"" + n + "\""))}) VALUES ({string.Join(", ", columns.Select((_, i) => "$p" + i))});";
                        for (var i = 0; i < columns.Count; i++) insert.Parameters.Add(new SqliteParameter("$p" + i, null));
                    }
                    try
                    {
                        for (var i = 0; i < columns!.Count; i++)
                            insert.Parameters[i].Value = doc.RootElement.TryGetProperty(columns[i], out var v) ? ToValue(v) : DBNull.Value;
                        insert.ExecuteNonQuery();
                    }
                    catch (Exception e) when (waiting && e is SqliteException or InvalidOperationException or FormatException) { }
                }
            }
            finally { insert?.Dispose(); }
        }
        tx.Commit();
    }

    private static object ToValue(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null => DBNull.Value,
        JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDouble(),
        JsonValueKind.String => v.GetString()!,
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        JsonValueKind.Object when v.TryGetProperty("$b64", out var b) => Convert.FromBase64String(b.GetString()!),
        _ => v.GetRawText(),
    };

    /// <summary>
    /// The staging database as the target wants it: renamed when the person chose a name (every row that names the team
    /// or one of its members follows, as a rename does, and the team's branches take the new name's part), given a free
    /// key and folder, paused, with no variable values. Returns the team's branch part after the rename.
    /// </summary>
    private static string? PrepareStaging(string stagingCs, string mainCs, long teamId, string finalName, bool renamed, string key, string folder, TimeProvider clock, string transcriptsRoot, Guid? newUid = null, bool freshPart = false)
    {
        if (renamed)
        {
            using var store = new BusStore(stagingCs);
            store.InTransaction(() => store.RenameTeam(teamId, finalName));
        }
        using var c = Db.OpenBare(stagingCs);
        c.Exec("PRAGMA foreign_keys=OFF;");
        c.Exec("""
            UPDATE teams SET key = $k, folder = $f, key_confirmed = 0, paused_at = coalesce(paused_at, $now), archived_at = NULL,
                drain_state = NULL, drain_prior = NULL, drain_started_at = NULL, env = '{}',
                branch_name = CASE WHEN $fresh = 1 THEN NULL ELSE branch_name END
            WHERE id = $id;
            """, ("$k", key), ("$f", folder), ("$now", clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)), ("$fresh", renamed || freshPart ? 1L : 0L), ("$id", teamId));
        if (newUid is { } uid)
        {
            c.Exec("UPDATE teams SET uid = $u WHERE id = $id;", ("$u", TeamKeys.UidBytes(uid)), ("$id", teamId));
            Rekey(c, null);
        }
        // A team deleted here leaves its run records behind: brought back, it would bring the same keys again.
        else Rekey(c, mainCs);
        // A backlog item stays when what it points at is not in the file; the link is cleared.
        c.Exec("UPDATE backlog_items SET dispatched_deliverable = NULL WHERE dispatched_deliverable IS NOT NULL AND dispatched_deliverable NOT IN (SELECT id FROM deliverable_heads);");
        // A message that ends a deliverable counts only for one of the team's own in the file: the file is not trusted to end another.
        c.Exec("DELETE FROM messages WHERE type IN ($done, $closed, $expired) AND (correlation_id IS NULL OR correlation_id NOT IN (SELECT id FROM deliverable_heads));",
            ("$done", MessageTypes.DeliverableCompleted), ("$closed", MessageTypes.DeliverableClosed), ("$expired", MessageTypes.DeliverableExpired));
        c.Exec("UPDATE backlog_items SET dispatched_team = NULL, dispatched_team_id = NULL WHERE dispatched_team_id IS NULL OR dispatched_team_id <> $id;", ("$id", teamId));
        c.Exec("UPDATE script_proposals SET script_id = NULL WHERE script_id IS NOT NULL AND script_id NOT IN (SELECT id FROM scripts);");
        // What a program waited for on the source is checked again here, at its first run.
        c.Exec("UPDATE host_task_needs SET waiting = NULL, checked_at = NULL;");
        // Transcripts: the files go under the team's folder of this computer; the rows name them there.
        var rows = new List<(long Id, string Path)>();
        using (var cmd = c.Command("SELECT run_id, path FROM transcripts WHERE path IS NOT NULL;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1)));
        foreach (var (id, path) in rows)
        {
            var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            c.Exec("UPDATE transcripts SET path = $p WHERE run_id = $id;", ("$p", Path.Combine(transcriptsRoot, parts[^2], parts[^1])), ("$id", id));
        }
        return c.ScalarString("SELECT branch_name FROM teams WHERE id = $id;", ("$id", teamId)) ?? TeamRepos.SlugOf(finalName);
    }

    /// <summary>
    /// What still waits for a member, in the staging database, while its cursors are the source's: a message the export read
    /// before the source gave it out (after the member's cursor) becomes a pending delivery, as the engine would have made it.
    /// Then only deliveries that have not started stay, each of a message in the file, for a member of this team, of a
    /// deliverable that has not ended: a started one belonged to a run on the source and is never run again, and the file is
    /// not trusted for the rest. A subscriber with no cursor gets nothing from the log, which would be all of its history.
    /// </summary>
    private static void PrepareWaitingWork(string stagingCs, long teamId)
    {
        using var c = Db.OpenBare(stagingCs);
        c.Exec("PRAGMA foreign_keys=OFF;");
        var read = c.Query("SELECT subscriber FROM cursors;", r => r.GetString(0)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using (var store = new BusStore(stagingCs))
        {
            var members = store.TeamMembers(teamId).Select(m => m.Qualified).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var end = store.MaxSeq();
            foreach (var behind in store.Behind(end).Where(b => members.Contains(b.Subscriber) && read.Contains(b.Subscriber)))
                foreach (var message in store.MessagesAfter(behind.Position, end, [.. behind.Types]))
                    if (BusEngine.CanDeliver(behind.Subscriber, message)) store.AddPending(behind.Subscriber, message.Seq);
        }
        c.Exec("""
            DELETE FROM pending_deliveries WHERE started <> 0
                OR seq NOT IN (SELECT seq FROM messages)
                OR subscriber NOT IN (SELECT t.name || '/' || m.name FROM members m JOIN teams t ON t.id = m.team_id WHERE t.id = $t)
                OR seq IN (SELECT m.seq FROM messages m JOIN deliverable_heads h ON h.id = m.correlation_id
                           WHERE h.last_end IS NOT NULL AND (h.last_instr IS NULL OR h.last_instr < h.last_end));
            """, ("$t", teamId));
        c.Exec("UPDATE pending_deliveries SET run_id = NULL;");
    }

    /// <summary>
    /// Gives every row of the staging database that holds a text key of its own (<see cref="TeamPackageSchema.CopyRekeys"/>) a new
    /// value, and every column that refers to it by the same name follows, so the copy can sit beside the original. With
    /// <paramref name="takenIn"/> (a team that is no copy) only the values that database already holds are changed.
    /// </summary>
    private static void Rekey(SqliteConnection c, string? takenIn)
    {
        using var here = takenIn is null ? null : Db.OpenReadOnly(takenIn);
        foreach (var rekey in TeamPackageSchema.CopyRekeys)
        {
            c.Exec("CREATE TEMP TABLE IF NOT EXISTS rekey (old TEXT PRIMARY KEY, new TEXT NOT NULL) WITHOUT ROWID;");
            c.Exec("DELETE FROM temp.rekey;");
            var olds = c.Query($"SELECT DISTINCT \"{rekey.Column}\" FROM \"{rekey.Table}\" WHERE \"{rekey.Column}\" IS NOT NULL;", r => r.GetString(0));
            if (here is not null)
                olds = [.. olds.Where(o => here.ScalarLong($"SELECT EXISTS (SELECT 1 FROM \"{rekey.Table}\" WHERE \"{rekey.Column}\" = $v);", ("$v", o)) != 0)];
            if (olds.Count == 0) continue;
            foreach (var old in olds) c.Exec("INSERT INTO temp.rekey (old, new) VALUES ($o, $n);", ("$o", old), ("$n", rekey.Make()));
            void Follow(string table, string column) =>
                c.Exec($"UPDATE \"{table}\" SET \"{column}\" = (SELECT n.new FROM temp.rekey n WHERE n.old = \"{table}\".\"{column}\") WHERE \"{column}\" IN (SELECT old FROM temp.rekey);");
            Follow(rekey.Table, rekey.Column);
            var tables = c.Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';", r => r.GetString(0));
            foreach (var table in tables.Where(t => t != rekey.Table))
                if (c.ScalarLong("SELECT count(*) FROM pragma_table_info($t) WHERE name = $c;", ("$t", table), ("$c", rekey.RefColumn)) > 0)
                    Follow(table, rekey.RefColumn);
            c.Exec("DROP TABLE temp.rekey;");
        }
    }

    private static void FixRepoPaths(string stagingCs, long teamId, PackageFile package, string teamRoot, string appRoot)
    {
        using var c = Db.OpenBare(stagingCs);
        c.Exec("PRAGMA foreign_keys=OFF;");
        var repos = package.Manifest["repos"] as JsonArray ?? [];
        if (repos.Any(r => r?["role"]?.GetValue<string>() == "team"))
        {
            c.Exec("UPDATE team_repos SET path = 'repo', managed = 1 WHERE team_id = $id;", ("$id", teamId));
            c.Exec("UPDATE team_settings SET repo_path = $p WHERE team_id = $id;", ("$p", StoredPaths.Store(Path.Combine(appRoot, "data"), Path.Combine(teamRoot, "repo"))), ("$id", teamId));
        }
        foreach (var r in repos.Where(r => r?["role"]?.GetValue<string>() == "extra"))
        {
            var name = r!["name"]!.GetValue<string>();
            c.Exec("UPDATE team_extra_repos SET path = $p WHERE team_id = $id AND name = $n;", ("$p", "repos/" + name), ("$id", teamId), ("$n", name));
        }
    }

    /// <summary>
    /// Writes the package's files. <paramref name="homeFiles"/> is null for an "everything" package (every file is written);
    /// for an essentials one it is the listed home files, and nothing else under a member's folder is written.
    /// </summary>
    private static void Extract(PackageFile package, string teamRoot, string transcriptsRoot, Created created, Action<int, int> progress, Action<long>? bytes, HashSet<string>? homeFiles = null)
    {
        Directory.CreateDirectory(teamRoot);
        var all = package.Manifest["files"] as JsonArray ?? [];
        if (homeFiles is not null)
        {
            var carried = all.Select(f => f?["path"]?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (homeFiles.FirstOrDefault(h => !carried.Contains(h)) is { } missing)
                throw new PackageRefusal("bad_file", $"the file lists a home file it does not hold: {missing[5..]}");
        }
        var n = 0;
        foreach (var f in all)
        {
            progress(n++, all.Count);
            var rel = f?["path"]?.GetValue<string>() ?? "";
            if (homeFiles is not null && rel.StartsWith("team/members/", StringComparison.Ordinal) && !homeFiles.Contains(rel)) continue;
            var (root, inner) = rel.StartsWith("team/", StringComparison.Ordinal) ? (teamRoot, rel[5..])
                : rel.StartsWith("transcripts/", StringComparison.Ordinal) ? (transcriptsRoot, rel[12..])
                : throw new PackageRefusal("bad_file", $"the file holds a path this version does not know: {rel}");
            var dest = SafeJoin(root, inner);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var entry = package.Zip.GetEntry("files/" + rel) ?? throw new PackageRefusal("bad_file", $"the file lacks {rel}");
            using var input = entry.Open();
            if (root == transcriptsRoot) created.File(dest);
            using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            bytes?.Invoke(output.Length);
        }
    }

    private sealed record StagedMember(long Id, string Name, bool Manager);

    /// <summary>The team's agent members in the staging database (a script member has no clone and no home).</summary>
    private static List<StagedMember> AgentMembers(string stagingCs, long teamId)
    {
        using var c = Db.OpenBare(stagingCs);
        return [.. c.Query("SELECT id, name, role FROM members WHERE team_id = $t AND kind = 'agent' ORDER BY id;",
            r => new StagedMember(r.GetInt64(0), r.GetString(1), r.GetString(2) == "manager"), ("$t", teamId))];
    }

    /// <summary>
    /// The home files an essentials manifest lists, as package paths (team/members/&lt;member&gt;/home/...). One that is not
    /// inside a member's home is refused.
    /// </summary>
    private static HashSet<string> HomeFilesOf(JsonObject m)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in PartsOf(m).Where(p => p.Key == HomeFilesPart))
            foreach (var file in part.Files)
            {
                var segments = file.Replace('\\', '/').Split('/');
                if (segments.Length < 4 || segments[0] != "members" || segments[2] != "home" || segments.Any(s => s is "" or "." or ".."))
                    throw new PackageRefusal("bad_file", $"the file lists a home file outside a member's home: {file}");
                set.Add("team/" + string.Join('/', segments));
            }
        return set;
    }

    /// <summary>
    /// Essentials: each agent member gets a clone of the team's repository and of each writable extra repository, made from
    /// the restored repository at the member's branch (the team branch for the Manager), with the new branch part when the
    /// team was renamed (<paramref name="branchPart"/> is the part after the import).
    /// </summary>
    private static void RebuildClones(string stagingCs, long teamId, PackageFile package, string teamRoot, string teamName, string branchPart,
        IReadOnlyList<StagedMember> members, IMemberCloneMaker maker, Action<int, int> progress, CancellationToken ct)
    {
        using var c = Db.OpenBare(stagingCs);
        var restored = (package.Manifest["repos"] as JsonArray ?? []).Select(r => (Name: r?["name"]?.GetValue<string>() ?? "", Role: r?["role"]?.GetValue<string>() ?? "")).ToList();
        // (package name, source path, base branch, extra or the team's own)
        var sources = new List<(string Name, string Path, string Base, bool Extra)>();
        if (restored.FirstOrDefault(r => r.Role == "team") is { Name.Length: > 0 } teamRepo)
            sources.Add((teamRepo.Name, Path.Combine(teamRoot, "repo"),
                c.ScalarString("SELECT base_branch FROM team_repos WHERE team_id = $t;", ("$t", teamId)) ?? "main", false));
        foreach (var (name, @base) in c.Query("SELECT name, base_branch FROM team_extra_repos WHERE team_id = $t AND writable = 1 ORDER BY name;",
                     r => (r.GetString(0), r.GetString(1)), ("$t", teamId)))
            if (restored.Any(r => r.Role == "extra" && r.Name == name))
                sources.Add((name, SafeJoin(Path.Combine(teamRoot, "repos"), name), @base, true));

        var total = members.Count * sources.Count;
        var n = 0;
        foreach (var member in members)
        {
            var memberRoot = Path.Combine(teamRoot, "members", TeamRepos.Segment(member.Name));
            // The branch a first run puts the member on; the clone rows are not carried, and the first run records these clones.
            var branch = member.Manager ? TeamRepos.TeamBranchPrefix + branchPart : TeamRepos.BranchPrefix + branchPart + "/" + TeamRepos.SlugOf(member.Name);
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                progress(n++, total);
                var clone = source.Extra ? Path.Combine(memberRoot, TeamRepos.ExtraClonesFolder, TeamRepos.RepoName(source.Name)) : Path.Combine(memberRoot, "repo");
                maker.CloneMember(new MemberClonePlan(member.Name, teamName, source.Name, source.Path, source.Base, clone, branch), ct);
            }
        }
    }

    /// <summary>A path below <paramref name="root"/>; a name that climbs out of it (zip slip) or is rooted is refused.</summary>
    internal static string SafeJoin(string root, string relative)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(p => p == ".."))
            throw new PackageRefusal("bad_file", $"the file holds an unsafe path: {relative}");
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new PackageRefusal("bad_file", $"the file holds an unsafe path: {relative}");
        return full;
    }

    private static void RestoreRepos(PackageFile package, string teamRoot, ITeamRepoBundler bundler, (string? From, string? To) rename, Action<int, int> progress, Action<string>? repoStarted, CancellationToken ct, Action<long>? bytes, List<ImportedOrigin> origins, List<string> originNotes)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var all = package.Manifest["repos"] as JsonArray ?? [];
        var n = 0;
        foreach (var r in all)
        {
            ct.ThrowIfCancellationRequested();
            progress(n++, all.Count);
            var name = r?["name"]?.GetValue<string>() ?? "";
            repoStarted?.Invoke(name);
            var role = r?["role"]?.GetValue<string>() ?? "";
            var entry = package.Zip.GetEntry("git/" + name + ".bundle") ?? throw new PackageRefusal("bad_file", $"the file lacks the bundle of {name}");
            var temp = Path.Combine(Path.GetTempPath(), "yawble-bundle-" + Guid.NewGuid().ToString("N") + ".bundle");
            try
            {
                using (var input = entry.Open())
                using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
                var dest = role == "team" ? Path.Combine(teamRoot, "repo") : SafeJoin(Path.Combine(teamRoot, "repos"), name);
                bundler.Restore(temp, dest, rename.From, rename.To, name, ct);
                bytes?.Invoke(new FileInfo(temp).Length);
                SetOrigin(r, role, name, dest, bundler, origins, originNotes, hidden, ct);
            }
            finally { try { File.Delete(temp); } catch (IOException) { } }
        }
    }

    /// <summary>
    /// Sets the restored repository's origin from the package's address, cleaned. It never fails the import: an address that is not used,
    /// or that git refused, gives a line in the import's needs (the address itself is never quoted). No address: no origin and no line.
    /// </summary>
    private static void SetOrigin(JsonNode? entry, string role, string name, string dest, ITeamRepoBundler bundler, List<ImportedOrigin> origins, List<string> notes, ISet<string> hidden, CancellationToken ct)
    {
        var raw = entry?["remoteUrl"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (!RepoAddress.Given(raw)) return;
        var label = role == "team" ? "the main repository" : "repository " + TeamLinkClean.Cut(TeamLinkClean.Text(name, hidden, "label"), 100);
        var url = RepoAddress.Clean(raw);
        if (url is not null)
        {
            try
            {
                bundler.SetOrigin(dest, url, name, ct);
                origins.Add(new ImportedOrigin(label, url));
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (e is not OutOfMemoryException) { /* told below, like an address that is not used */ }
        }
        notes.Add($"The address of {label} could not be used: the team cannot fetch, push or open pull requests there until you set it under Settings > Repositories");
    }

    /// <summary>
    /// A package from before approvals were carried: its folder list came as rows with the source computer's paths; each is
    /// mapped as a binding of that path. Its program approvals are not carried: each program is asked again.
    /// </summary>
    private static CarriedApprovals LegacyApprovals(string stagingCs, long teamId)
    {
        using var c = Db.OpenBare(stagingCs);
        var folders = c.Query("SELECT path, access FROM team_folders WHERE team_id = $t ORDER BY path;",
            r => new CarriedFolderAllow(TeamCarry.FolderBinding(r.GetString(0)), r.GetString(1)), ("$t", teamId));
        return CarriedApprovals.None with { Folders = folders };
    }

    /// <summary>A binding maps to its own path when that folder exists on this computer.</summary>
    private static string? SamePathIfThere(string binding) =>
        Path.IsPathFullyQualified(binding) && Directory.Exists(binding) ? binding : null;

    /// <summary>
    /// Moves the staged team into the real database in one transaction, with its carried approvals restored in it; returns
    /// the team's new id, what was not restored and the line that says the backlog numbers changed (<see cref="RenumberedLine"/>).
    /// </summary>
    private static (long TeamId, CarryRestore Restore, string? Renumbered) Merge(string connectionString, string stagingFile, long sourceTeamId, ImportContext ctx, Created created, CarriedApprovals approvals,
        Guid? originalUid, Action<IReadOnlyDictionary<string, long>>? beforeCommit = null, Action<SqliteConnection, SqliteTransaction>? beforeWrite = null,
        Action<SqliteConnection, SqliteTransaction, long, Func<string, long, long>>? dismissals = null, bool ownNumbers = false)
    {
        using var main = Db.Open(connectionString);
        if (ctx.BackupDir is { } dir)
        {
            var stem = "before-import-" + ctx.Clock.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            // Two imports in one second each get a file (VACUUM INTO refuses one that exists); only this import's is removed when it fails.
            var backup = Path.Combine(dir, stem + ".db");
            for (var n = 2; File.Exists(backup); n++) backup = Path.Combine(dir, $"{stem}-{n}.db");
            created.Other(backup);
            if (!Directory.Exists(dir)) created.EmptyFolder(dir);
            Directory.CreateDirectory(dir);
            main.Exec("VACUUM INTO $p;", ("$p", backup));
        }
        ctx.Cancel.ThrowIfCancellationRequested();
        main.Exec("ATTACH DATABASE $f AS stg;", ("$f", stagingFile));
        try
        {
            using var tx = main.BeginTransaction();
            beforeWrite?.Invoke(main, tx);
            // The tables to load come from the staging database's own schema, as the export planned them.
            var (tables, _) = TeamPackageSchema.Plan(main);
            var offsets = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var space in tables.SelectMany(t => t.Spaces.Values).Distinct(StringComparer.Ordinal))
            {
                var (table, column) = TeamPackageSchema.Owner(space);
                // Past every id the table has given, a deleted row's too: a deleted team's history stays under its id, and a team that
                // got the same one again would take it over (or fail on its numbers).
                offsets[space] = Math.Max(main.ScalarLong(tx, $"SELECT coalesce(max(\"{column}\"), 0) FROM main.\"{table}\";"),
                    main.ScalarLong(tx, "SELECT coalesce(max(seq), 0) FROM main.sqlite_sequence WHERE name = $t;", ("$t", table)));
            }
            var previousMax = main.ScalarLong(tx, "SELECT coalesce(max(seq), 0) FROM main.messages;");
            main.Exec(tx, "PRAGMA defer_foreign_keys=ON;");
            foreach (var t in tables)
            {
                // A goal is the person's own name for what deliverables are for: one of the same name here is linked, not added.
                if (t.Name == "goals") continue;
                // The old-to-new list is written below, row by row after a check: a file is not trusted to carry these tables as they are.
                if (t.Name is "backlog_item_origins" or "backlog_text_numbers") continue;
                if (main.ScalarLong(tx, $"SELECT count(*) FROM stg.\"{t.Name}\";") == 0) continue;
                var cols = string.Join(", ", t.Columns.Select(n => "\"" + n + "\""));
                var values = string.Join(", ", t.Columns.Select(n => t.Spaces.TryGetValue(n, out var space) ? TeamPackageSchema.Moved("s", n, offsets[space]) : $"s.\"{n}\""));
                main.Exec(tx, $"INSERT INTO main.\"{t.Name}\" ({cols}) SELECT {values} FROM stg.\"{t.Name}\" s;");
            }
            if (tables.Any(t => t.Name == "goals")) LinkGoals(main, tx, offsets["goals"]);
            var old = OldNumbering.Read(main, tx, ownNumbers);
            RenumberCardItems(main, tx, offsets.GetValueOrDefault("board_cards"), offsets.GetValueOrDefault("backlog_items"), old);
            var newTeamId = sourceTeamId + offsets["teams"];
            WriteItemNumbers(main, tx, newTeamId, offsets.GetValueOrDefault("backlog_items"), originalUid, ctx.Clock.GetUtcNow(), old);
            PlaceCursors(main, tx, newTeamId);
            ReserveNamedNumbers(main, tx, tables, offsets.GetValueOrDefault(TeamPackageSchema.Messages));
            // The imported messages are already told on the imported cards, so the board passes over them: by their numbers
            // (a board with messages of its own still to read, or none read yet), and a board at the head moves past them.
            var newest = main.ScalarLong(tx, "SELECT coalesce(max(seq), 0) FROM main.messages;");
            if (newest > previousMax)
            {
                Board.BoardStore.PassImported(main, tx, previousMax + 1, newest);
                main.Exec(tx, "UPDATE main.board_cursor SET seq = $n WHERE seq >= $p;", ("$n", newest), ("$p", previousMax));
            }
            // A Connection's row number in the file is another Connection here, or none: the programs' bindings arrive open (see TeamProgramBindings).
            var bindings = TeamProgramBindings.Open(main, tx, newTeamId, originalUid, keepKeys: ctx.Creating);
            var restore = TeamCarry.Restore(main, tx, newTeamId, approvals, ctx.FolderFor ?? SamePathIfThere, ctx.CarriedBy, ctx.Clock, bindings.Working, applyPrograms: !ctx.Creating);
            using (var check = main.Command(tx, "PRAGMA foreign_key_check;"))
            using (var r = check.ExecuteReader())
                if (r.Read()) throw new InvalidOperationException($"the import left a row of {r.GetString(0)} pointing at nothing");
            dismissals?.Invoke(main, tx, newTeamId, (table, number) => number + offsets[tables.First(t => t.Name == table).Spaces["id"]]);
            var renumbered = RenumberedLine(main, tx, newTeamId, offsets.GetValueOrDefault("backlog_items"));
            beforeCommit?.Invoke(offsets);
            tx.Commit();
            return (newTeamId, restore, renumbered);
        }
        finally
        {
            try { main.Exec("DETACH DATABASE stg;"); } catch (SqliteException) { }
        }
    }

    /// <summary>
    /// Puts every subscriber of the imported team at the end of this computer's log, as a new member starts: the file's position is the
    /// head of another computer's log, and one past the end here would pass over every message until the log got there. Only the
    /// team's own addresses: the file is not trusted to move another team's place.
    /// </summary>
    private static void PlaceCursors(SqliteConnection main, SqliteTransaction tx, long teamId)
    {
        var prefix = TeamPackageSchema.AddressPrefix(main.ScalarString(tx, "SELECT name FROM main.teams WHERE id = $t;", ("$t", teamId))!);
        main.Exec(tx, """
            INSERT INTO main.cursors (subscriber, position)
            SELECT subscriber, (SELECT coalesce(max(seq), 0) FROM main.messages)
            FROM (SELECT subscriber FROM stg.subscriptions UNION SELECT subscriber FROM stg.cursors)
            WHERE subscriber LIKE $prefix ESCAPE '\'
            ON CONFLICT(subscriber) DO UPDATE SET position = excluded.position;
            """, ("$prefix", prefix));
    }

    /// <summary>The most numbers an import holds back past its newest message, so that a made-up one cannot use up the log's numbers.</summary>
    private const long MaxReservedNumbers = 1_000_000_000;

    /// <summary>
    /// An imported row may name a message that is not in the file (a deliverable's end in a file of an earlier version, a message
    /// written while the file was). Moved, such a number can lie past the end of this computer's log, where a later message of any
    /// team would take it and be read as the one named. The log's next number is put past every one the rows name.
    /// </summary>
    private static void ReserveNamedNumbers(SqliteConnection main, SqliteTransaction tx, IReadOnlyList<PackageTable> tables, long offset)
    {
        long named = 0;
        foreach (var t in tables)
            foreach (var (column, space) in t.Spaces)
                // A cursor is a place in the log, not a message: it is set to the log's end here, whatever the file says.
                if (space == TeamPackageSchema.Messages && t.Name != "cursors")
                    named = Math.Max(named, main.ScalarLong(tx, $"SELECT coalesce(max(\"{column}\"), 0) FROM stg.\"{t.Name}\";"));
        if (named <= 0) return;
        var newest = main.ScalarLong(tx, "SELECT coalesce(max(seq), 0) FROM main.messages;");
        var last = offset + Math.Min(named, newest - offset + MaxReservedNumbers);
        if (last <= newest) return;
        main.Exec(tx, "INSERT INTO main.sqlite_sequence (name, seq) SELECT 'messages', 0 WHERE NOT EXISTS (SELECT 1 FROM main.sqlite_sequence WHERE name = 'messages');");
        main.Exec(tx, "UPDATE main.sqlite_sequence SET seq = $n WHERE name = 'messages' AND seq < $n;", ("$n", last));
    }

    /// <summary>
    /// What the import's needs say when the team's backlog items got new numbers, with the item of the lowest number as the
    /// example; null when the file has no items or no number moved. The notes under texts are named only when this import has marks.
    /// </summary>
    private static string? RenumberedLine(SqliteConnection main, SqliteTransaction tx, long teamId, long offset)
    {
        var count = main.ScalarLong(tx, "SELECT count(*) FROM stg.backlog_items;");
        if (count == 0 || offset == 0) return null;
        var first = main.ScalarLong(tx, "SELECT min(id) FROM stg.backlog_items;");
        var by = offset.ToString(CultureInfo.InvariantCulture);
        var example = $"{Board.BoardStore.Label(first)} is now {Board.BoardStore.Label(first + offset)}";
        var notes = main.ScalarLong(tx, "SELECT count(*) FROM main.backlog_text_numbers WHERE team_id = $t;", ("$t", teamId)) > 0
            ? "; the app shows the new number under imported texts" : "";
        return count == 1
            ? $"Backlog number changed: 1 item of this team has a new number. It is {by} higher: {example}. Texts, messages, documents and Git still use the old number{notes}."
            : $"Backlog numbers changed: {count.ToString(CultureInfo.InvariantCulture)} items of this team have new numbers. Every number is {by} higher: {example}. "
                + $"Texts, messages, documents and Git still use the old numbers{notes}.";
    }

    /// <summary>
    /// Writes the old-to-new list of this import: a row for each item (the number it had in the file), with one uid for the whole
    /// import, beside the item's earlier rows the file carries, and a mark for each old number of the file's list or of the file's
    /// own marks that stands in an item's title or spec. An item the file says was numbered by a proof only (derived) gets no new
    /// mark: its text may mix old and new numbers; it keeps the valid earlier ones. A number the file already marks keeps the uid
    /// of its earlier import while the text agrees with the mark; every other gets this one.
    /// </summary>
    private static void WriteItemNumbers(SqliteConnection main, SqliteTransaction tx, long teamId, long itemOffset, Guid? originalUid, DateTimeOffset now, OldNumbering? old)
    {
        var staged = main.Query(tx, "SELECT id, title, body FROM stg.backlog_items;", r => (Id: r.GetInt64(0), Title: r.GetString(1), Body: r.GetString(2))).ToList();
        if (staged.Count == 0) return;
        var uid = Guid.NewGuid().ToString("N");
        main.Exec(tx,
            "INSERT INTO main.backlog_item_origins (item_id, team_id, was_number, import_uid, source_team, imported_at, how) " +
            "SELECT s.id + $o, $t, s.id, $u, $src, $at, 'import' FROM stg.backlog_items s;",
            ("$o", itemOffset), ("$t", teamId), ("$u", uid), ("$src", originalUid is { } g ? (object)g.ToString("D") : DBNull.Value),
            ("$at", now.ToString("O", CultureInfo.InvariantCulture)));

        var list = staged.Select(s => s.Id).ToHashSet();

        // The file's own rows are untrusted: each is checked, one that fails is left out and the import goes on. Every row goes to
        // this import's team, never the file's; a row whose item is not in the file (or none) is left out.
        var carried = new HashSet<(long Item, long Number)> { };
        foreach (var s in staged) carried.Add((s.Id, s.Id));
        var seenUid = new HashSet<(long Item, string Uid)>();
        var perItem = new Dictionary<long, int>();
        var derived = new HashSet<long>();
        foreach (var row in StagedRows(main, tx, "backlog_item_origins", "SELECT item_id, was_number, import_uid, source_team, imported_at, how FROM stg.backlog_item_origins ORDER BY id;",
                     r => (Item: r.GetValue(0), Number: r.GetValue(1), Uid: r.GetValue(2), Source: r.GetValue(3), At: r.GetValue(4), How: r.GetValue(5))))
        {
            if (row.Item is not long item || !list.Contains(item) || row.Number is not long number || number <= 0
                || row.Uid is not string rowUid || !IsImportUid(rowUid) || row.How is not ("import" or "derived")) continue;
            string? source = null;
            if (row.Source is not DBNull) { if (row.Source is string sg && Guid.TryParse(sg, out var guid)) source = guid.ToString("D"); else continue; }
            string? at = null;
            if (row.At is not DBNull)
            {
                if (row.At is string text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)) at = when.ToString("O", CultureInfo.InvariantCulture);
                else continue;
            }
            if (row.How is "derived") derived.Add(item);
            if (perItem.GetValueOrDefault(item) >= MaxEarlierOrigins || !seenUid.Add((item, rowUid)) || !carried.Add((item, number))) continue;
            perItem[item] = perItem.GetValueOrDefault(item) + 1;
            main.Exec(tx, "INSERT INTO main.backlog_item_origins (item_id, team_id, was_number, import_uid, source_team, imported_at, how) VALUES ($i, $t, $n, $u, $s, $a, $h);",
                ("$i", item + itemOffset), ("$t", teamId), ("$n", number), ("$u", rowUid), ("$s", (object?)source ?? DBNull.Value), ("$a", (object?)at ?? DBNull.Value), ("$h", (string)row.How));
        }

        // A team that was itself imported before this app kept a list: its texts may name the first computer's numbers, so no item gets
        // a new mark; where a proof gives the offset, the items it covers get the first computer's number as a row worked out here.
        if (old is not null)
        {
            foreach (var s in staged) derived.Add(s.Id);
            if (old.MovedBy > 0)
            {
                var worked = Guid.NewGuid().ToString("N");
                foreach (var s in staged.Where(s => old.Shifted.Contains(s.Id) && carried.Add((s.Id, s.Id - old.MovedBy))))
                    main.Exec(tx, "INSERT INTO main.backlog_item_origins (item_id, team_id, was_number, import_uid, source_team, imported_at, how) VALUES ($i, $t, $n, $u, NULL, NULL, 'derived');",
                        ("$i", s.Id + itemOffset), ("$t", teamId), ("$n", s.Id - old.MovedBy), ("$u", worked));
            }
        }

        // A file's mark counts only while the text agrees with it (the rule of an edit): the number stands there, and not more often
        // than the file's times. How often it stands is read from the text, never from the file.
        var earlier = new Dictionary<(long Item, long Number), (string Uid, long Times)>();
        foreach (var m in StagedRows(main, tx, "backlog_text_numbers", "SELECT item_id, was_number, import_uid, times FROM stg.backlog_text_numbers ORDER BY id;",
                     r => (Item: r.GetValue(0), Number: r.GetValue(1), Uid: r.GetValue(2), Times: r.GetValue(3))))
            if (m.Item is long item && list.Contains(item) && m.Number is long number && number > 0 && m.Uid is string markUid && IsImportUid(markUid) && m.Times is long times && times > 0)
                earlier.TryAdd((item, number), (markUid, times));
        var marked = earlier.Keys.ToLookup(k => k.Item, k => k.Number);

        foreach (var s in staged)
        {
            // The numbers to look for: the file's ids (not for an item the file says was numbered by a proof only) and the numbers the file marks for this item.
            var own = marked[s.Id].ToHashSet();
            var counts = Board.BacklogNumbers.Count(n => own.Contains(n) || (!derived.Contains(s.Id) && list.Contains(n)), s.Title, s.Body);
            foreach (var (number, found) in counts.OrderBy(c => c.Key))
            {
                var keeps = earlier.TryGetValue((s.Id, number), out var was) && found <= was.Times;
                if (!keeps && !(list.Contains(number) && !derived.Contains(s.Id))) continue;
                main.Exec(tx, "INSERT INTO main.backlog_text_numbers (item_id, team_id, was_number, import_uid, times) VALUES ($i, $t, $n, $u, $c);",
                    ("$i", s.Id + itemOffset), ("$t", teamId), ("$n", number), ("$u", keeps ? was.Uid : uid), ("$c", found));
            }
        }
    }

    /// <summary>The most rows of earlier imports one item keeps from a file: a chain of imports is short, a file made to fill the table is not.</summary>
    private const int MaxEarlierOrigins = 50;

    /// <summary>An import's uid as this app writes it: 32 lower-case hex digits. Anything else in a file is not kept.</summary>
    private static bool IsImportUid(string s) => s.Length == 32 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Rows of a staged table, none when the file is from an app that had no such table.</summary>
    private static List<T> StagedRows<T>(SqliteConnection main, SqliteTransaction tx, string table, string sql, Func<SqliteDataReader, T> read) =>
        main.ScalarLong(tx, "SELECT count(*) FROM stg.sqlite_master WHERE type = 'table' AND name = $n;", ("$n", table)) == 0 ? [] : main.Query(tx, sql, read).ToList();

    /// <summary>
    /// A card names its backlog item by label, which no id offset moves: each imported card gets its item's new label. A card
    /// whose item is not in the file names none, never the item that has that number here.
    /// </summary>
    private static void RenumberCardItems(SqliteConnection main, SqliteTransaction tx, long cardOffset, long itemOffset, OldNumbering? old)
    {
        var items = main.Query(tx, "SELECT id FROM stg.backlog_items;", r => r.GetInt64(0)).ToHashSet();
        foreach (var (card, label, deliverable) in main.Query(tx, "SELECT id, CAST(item AS TEXT), deliverable FROM stg.board_cards WHERE item IS NOT NULL;",
                     r => (r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? (long?)null : r.GetInt64(2))).ToList())
        {
            var named = Board.BoardStore.ItemId(label);
            long? item = named is { } id && items.Contains(id) ? id : null;
            // A card of a deliverable that began on the file's first computer names the item by the number it had there, which is not
            // an id of the file: by the proof it is the item the proof gives, and without one it names none.
            // A card that names the proven item by its id in the file was made there after the import and keeps it.
            if (old is not null && deliverable is { } d && old.Carried.TryGetValue(d, out var carried))
                item = named == carried.Number ? carried.Item : named is { } same && same == carried.Proven ? same : null;
            object moved = item is { } i ? Board.BoardStore.Label(i + itemOffset) : DBNull.Value;
            main.Exec(tx, "UPDATE main.board_cards SET item = $i WHERE id = $id;", ("$i", moved), ("$id", card > 0 ? card + cardOffset : card));
        }
    }

    /// <summary>
    /// What the staged team says about the numbers of a team that was itself imported before this app kept a list: its deliverables
    /// that began as an item's dispatch on another computer (no history row), and so its cards name items by that computer's numbers.
    /// <see cref="MovedBy"/> is above 0 only when every item that points at such a deliverable agrees on the same offset.
    /// </summary>
    private sealed record OldNumbering(Dictionary<long, (long Number, long? Item, long? Proven)> Carried, long MovedBy, HashSet<long> Shifted)
    {
        /// <summary>
        /// Null for a file made by an app that already renumbered its cards (<paramref name="ownNumbers"/>), for a file with no proof,
        /// and for one whose proofs show the numbers are its own.
        /// </summary>
        public static OldNumbering? Read(SqliteConnection main, SqliteTransaction tx, bool ownNumbers)
        {
            if (ownNumbers) return null;
            var carried = main.Query(tx,
                "SELECT h.id, trim(json_extract(m.payload, '$.item')) FROM stg.deliverable_heads h JOIN stg.messages m ON m.seq = h.id " +
                "WHERE CASE WHEN json_valid(m.payload) THEN json_type(m.payload, '$.item') END = 'text';",
                r => (Deliverable: r.GetInt64(0), Text: r.GetString(1))).ToList();
            var numbers = new Dictionary<long, long>();
            foreach (var (deliverable, text) in carried)
            {
                var digits = text.Length > 0 && text[0] is 'B' or 'b' ? text[1..] : text;
                if (digits.Length is > 0 and <= 18 && digits.All(char.IsAsciiDigit)) numbers[deliverable] = long.Parse(digits, CultureInfo.InvariantCulture);
            }
            if (numbers.Count == 0) return null;
            var items = main.Query(tx, "SELECT id, dispatched_deliverable FROM stg.backlog_items;", r => (Id: r.GetInt64(0), Deliverable: r.IsDBNull(1) ? (long?)null : r.GetInt64(1))).ToList();
            // The distance of each proven deliverable (null when its own proofs disagree) and the item that proves it (null when several do).
            var proof = new Dictionary<long, (long? Distance, long? Item)>();
            foreach (var g in items.Where(i => i.Deliverable is { } d && numbers.ContainsKey(d)).GroupBy(i => i.Deliverable!.Value))
            {
                var distances = g.Select(i => i.Id - numbers[g.Key]).Distinct().ToList();
                proof[g.Key] = (distances.Count == 1 ? distances[0] : null, g.Count() == 1 ? g.First().Id : null);
            }
            // No file holds the dispatch history, so a deliverable that began here looks like one that began elsewhere. Only the proofs tell
            // them apart, one deliverable at a time: distance 0 says it began on the file's computer (its cards are the file's ids); the one
            // distance above 0 the others share is where the team was imported to; more than one, or a negative one, says it was but not
            // where. A deliverable with no proof of its own names no item: it may have begun here after the import, its number then an
            // id of this computer, and the file cannot say. Without any proof the file cannot be told from an ordinary one.
            if (proof.Values.All(p => p.Distance == 0) ) return null;
            var hasZero = proof.Values.Any(p => p.Distance == 0);
            var others = proof.Values.Where(p => p.Distance != 0).Select(p => p.Distance).Distinct().ToList();
            var offset = others is [> 0] ? others[0]!.Value : 0;
            var result = new Dictionary<long, (long Number, long? Item, long? Proven)>();
            foreach (var (d, number) in numbers)
            {
                if (proof.TryGetValue(d, out var p))
                {
                    if (p.Distance == 0) continue;
                    result[d] = (number, offset > 0 && p.Distance == offset ? p.Item : null, p.Item);
                }
                else
                    result[d] = (number, null, null);
            }
            var proven = proof.Values.Where(p => offset > 0 && p.Distance == offset && p.Item is not null).Select(p => p.Item!.Value).ToList();
            // With no deliverable of distance 0 every item moved by the same number; beside one only the proven ones are known to have.
            var shifted = offset == 0 || proven.Count == 0 ? [] : hasZero ? proven.ToHashSet() : items.Where(i => i.Id > offset && i.Id <= proven.Max()).Select(i => i.Id).ToHashSet();
            return new OldNumbering(result, offset, shifted);
        }
    }

    /// <summary>
    /// The goals of the imported deliverables (their rows already point at the staged goal's id moved by <paramref name="offset"/>): a goal
    /// of the same name here, in any letter case, is linked and left as it is; a missing one is made.
    /// </summary>
    private static void LinkGoals(SqliteConnection main, SqliteTransaction tx, long offset)
    {
        var staged = new List<(long Id, string Name, string Description, string CreatedAt, string UpdatedAt)>();
        using (var cmd = main.Command(tx, "SELECT id, name, description, created_at, updated_at FROM stg.goals ORDER BY id;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) staged.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        foreach (var (id, name, description, createdAt, updatedAt) in staged)
        {
            var here = main.ScalarLong(tx, "SELECT coalesce((SELECT id FROM main.goals WHERE name = $n COLLATE NOCASE), 0);", ("$n", name));
            if (here > 0)
                main.Exec(tx, "UPDATE main.deliverable_goals SET goal_id = $g WHERE goal_id = $m;", ("$g", here), ("$m", id + offset));
            else
                main.Exec(tx, "INSERT INTO main.goals (id, name, description, created_at, updated_at) VALUES ($id, $n, $d, $c, $u);",
                    ("$id", id + offset), ("$n", name), ("$d", description), ("$c", createdAt), ("$u", updatedAt));
        }
    }

    /// <summary>The package file, opened.</summary>
    private sealed class PackageFile : IDisposable
    {
        public ZipArchive Zip { get; }
        public JsonObject Manifest { get; }

        private PackageFile(ZipArchive zip, JsonObject manifest) { Zip = zip; Manifest = manifest; }

        public static PackageFile Open(string path)
        {
            if (!File.Exists(path)) throw new PackageRefusal("bad_file", "The file is not there.");
            ZipArchive zip;
            try { zip = new ZipArchive(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), ZipArchiveMode.Read); }
            catch (InvalidDataException) { throw new PackageRefusal("bad_file", "This is not a Yawble team file."); }
            try
            {
                var entry = zip.GetEntry(TeamPackage.ManifestEntry) ?? throw new PackageRefusal("bad_file", "This is not a Yawble team file: it has no manifest.");
                using var s = entry.Open();
                var manifest = JsonNode.Parse(s) as JsonObject ?? throw new PackageRefusal("bad_file", "The file's manifest cannot be read.");
                if (manifest["format"]?.GetValue<string>() != TeamPackage.Format) throw new PackageRefusal("bad_file", "This is not a Yawble team file.");
                if ((manifest["formatVersion"]?.GetValue<int>() ?? 0) > TeamPackage.FormatVersion)
                    throw new PackageRefusal("newer_schema", "This file was made by a newer Yawble. Update Yawble on this computer first.");
                return new PackageFile(zip, manifest);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                zip.Dispose();
                throw new PackageRefusal("bad_file", "The file's manifest cannot be read.");
            }
            catch { zip.Dispose(); throw; }
        }

        /// <summary>The exact (uncompressed) bytes of an entry, or null when there is none. An entry over <paramref name="max"/> bytes is refused as damaged.</summary>
        public byte[]? EntryBytes(string name, long max)
        {
            var entry = Zip.GetEntry(name);
            if (entry is null) return null;
            using var s = entry.Open();
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > max) throw new PackageRefusal("bad_file", $"The file is damaged: {name} is larger than it may be.");
            }
            return ms.ToArray();
        }

        /// <summary>Checks every entry the manifest lists against its hash.</summary>
        public void Verify()
        {
            foreach (var (array, prefix, ext) in new[] { ("tables", "db/", ".jsonl"), ("files", "files/", "") })
                foreach (var item in Manifest[array] as JsonArray ?? [])
                {
                    var name = item?[array == "tables" ? "name" : "path"]?.GetValue<string>() ?? "";
                    Check(prefix + name + ext, item?["sha256"]?.GetValue<string>());
                }
            foreach (var script in Manifest["scripts"] as JsonArray ?? [])
            {
                var key = script?["key"]?.GetValue<string>() ?? "";
                foreach (var item in script?["files"] as JsonArray ?? [])
                    Check("scripts/" + key + "/" + (item?["path"]?.GetValue<string>() ?? ""), item?["sha256"]?.GetValue<string>());
                foreach (var item in script?["working"] as JsonArray ?? [])
                    Check(TeamPackage.ScriptWorkingPrefix + key + "/" + (item?["path"]?.GetValue<string>() ?? ""), item?["sha256"]?.GetValue<string>());
            }
            foreach (var group in Manifest["backlogFiles"] as JsonArray ?? [])
            {
                var label = group?["label"]?.GetValue<string>() ?? "";
                foreach (var item in group?["files"] as JsonArray ?? [])
                    Check(TeamPackage.BacklogFilesPrefix + label + "/" + (item?["path"]?.GetValue<string>() ?? ""), item?["sha256"]?.GetValue<string>());
            }
            foreach (var item in Manifest["repos"] as JsonArray ?? [])
                Check(item?["bundle"]?.GetValue<string>() ?? "", item?["sha256"]?.GetValue<string>());
        }

        private void Check(string entryName, string? sha)
        {
            var entry = Zip.GetEntry(entryName) ?? throw new PackageRefusal("bad_file", $"The file is damaged: it lacks {entryName}.");
            using var s = entry.Open();
            var actual = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
            if (!string.Equals(actual, sha, StringComparison.OrdinalIgnoreCase))
                throw new PackageRefusal("bad_file", $"The file is damaged: {entryName} does not match its hash.");
        }

        public void Dispose() => Zip.Dispose();
    }
}
