using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>A team's own repository on the host. Never granted to a sandbox; the app pushes its branches to origin unless the person turned that off for the team.</summary>
public sealed record TeamRepo(long TeamId, string Path, bool Managed, string BaseBranch);

/// <summary>
/// One member's working copy: its clone (the run's cwd), workspace (HOME) and temp folder, which are exactly the
/// run's implicit read/write grants (<see cref="Policy.RunLayout.ImplicitReadwrite"/>), and its one branch.
/// </summary>
public sealed record MemberCheckout(string ClonePath, string Workspace, string Tmp, string Branch, string BaseBranch, string TeamRepoPath)
{
    /// <summary>The team's other repositories as this run sees them (<see cref="ExtraCheckout"/>), by name.</summary>
    public IReadOnlyList<ExtraCheckout> Extras { get; init; } = [];

    /// <summary>The commit of the person's own checkout of the main repository on its base branch (where the person's
    /// CLIs run by default), or null.</summary>
    public string? BaseCommit { get; init; }

    /// <summary>The base-branch commit this member's own branch was built on (the newest base commit it contains): what the
    /// run's record stores, and what a hand-back reports.</summary>
    public string? CloneBaseCommit { get; init; }
}

public sealed record FetchResult(bool Fetched, string? Sha, string? Error)
{
    public static FetchResult Nothing { get; } = new(false, null, null);
}

/// <summary>Something the post-run git check found in a member's clone or workspace, and removed.</summary>
public sealed record GitFinding(string Where, string What);

/// <summary>
/// Team repositories and per-member clones.
///
/// <para>Each team has one local repository: by default one the app makes at <c>&lt;appdata&gt;/teams/&lt;team&gt;/repo</c>,
/// or a folder the person picked. Before a member's first run the host makes the member's own
/// <c>git clone --local --no-hardlinks</c> at <c>&lt;appdata&gt;/teams/&lt;team&gt;/members/&lt;member&gt;/repo</c> (the same path
/// <see cref="Policy.RunLayout"/> grants read/write and uses as cwd), checks out the member's branch
/// <c>members/&lt;team&gt;/&lt;name&gt;</c> and REMOVES the remote: a sandbox never holds a remote or a git credential.
/// <c>--no-hardlinks</c> because a hard-linked object file is the same inode as the team repository's, and the
/// sandbox may write its clone. Shared-.git worktrees are not used: they need write access to the main .git.</para>
///
/// <para>After every run the host checks the clone and workspace (remotes, credential helpers, url rewrites,
/// credential files and object alternates are removed and recorded), then fetches the member's branch INTO the
/// team repository. Merging is the person's action. After each run the host pushes branches that are new or ahead to the team
/// repository's origin, if it has one (<see cref="PublishAsync"/>); a sandbox never pushes.</para>
///
/// <para>Once an agent has run in a clone its config and hooks are untrusted, so the host never again runs a git
/// command inside it: it only edits the config file with <c>git config --file</c>, and reads the branch with
/// <c>ls-remote</c>/<c>fetch</c> from the team repository (upload-pack ignores hooks and the repository's
/// packObjectsHook). A clone whose <c>.git</c> is not a plain folder is refused.</para>
/// </summary>
public sealed partial class TeamRepos
{
    public const string BranchPrefix = "members/";
    private const string ManagedIdentityName = "Yawble";
    private const string ManagedIdentityEmail = "yawble@localhost";

    private readonly string _connectionString;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _teamLocks = new();

    public TeamRepos(string appDataRoot, string connectionString, TimeProvider? clock = null, Action<string>? log = null)
    {
        AppDataRoot = Path.GetFullPath(appDataRoot);
        _connectionString = connectionString;
        _clock = clock ?? TimeProvider.System;
        _log = log;
        Git = new HostGit(Path.Combine(AppDataRoot, "data", "git", "empty.gitconfig")) { Log = log };
        LoadBranchParts(connectionString);
        RelativizeClonePaths();
        RelativizeRepoPaths();
        RelativizeSettingsAndRunPaths();
    }

    /// <summary>Rewrites team_settings.repo_path and the host task runs' repo_path and log_path to their relative form (<see cref="StoredPaths"/>).</summary>
    private void RelativizeSettingsAndRunPaths()
    {
        try
        {
            using var c = Open();
            StoredPaths.RelativizeAll(c, AppDataRoot);
        }
        catch (SqliteException) { /* a database that cannot be opened yet: the readers take either form */ }
    }

    /// <summary>The folder of the team a member belongs to, or null for a member no team has.</summary>
    private string? TeamRootOfMember(SqliteConnection c, long memberId) =>
        c.ScalarString("SELECT COALESCE(NULLIF(t.folder, ''), t.name) FROM members m JOIN teams t ON t.id = m.team_id WHERE m.id = $m;", ("$m", memberId))
            is { } folder ? Path.Combine(AppDataRoot, "teams", Segment(folder)) : null;

    /// <summary>A clone's path as stored: relative to its team's folder with '/', or as given when it is not inside it.</summary>
    private string StoredClonePath(SqliteConnection c, long memberId, string absolute) =>
        TeamRootOfMember(c, memberId) is { } root ? RelativePaths.Relativize(root, absolute, PathComparison) ?? absolute : absolute;

    /// <summary>A stored clone path made whole: a relative one is joined to its team's folder; an absolute one (older data) is as it is.</summary>
    private static string WholeClonePath(string teamRoot, string stored) =>
        TeamBindings.IsAbsolute(stored) || !RelativePaths.IsWellFormed(stored) ? stored : RelativePaths.Resolve(teamRoot, stored);

    private string WholeClonePath(SqliteConnection c, long memberId, string stored) =>
        TeamRootOfMember(c, memberId) is { } root ? WholeClonePath(root, stored) : stored;

    private string? TeamRootOfTeam(SqliteConnection c, long teamId) =>
        c.ScalarString("SELECT COALESCE(NULLIF(folder, ''), name) FROM teams WHERE id = $t;", ("$t", teamId))
            is { } folder ? Path.Combine(AppDataRoot, "teams", Segment(folder)) : null;

    /// <summary>A team repository's path as stored: relative to the team's folder with '/', or as given when it is not inside it.</summary>
    private string StoredRepoPath(SqliteConnection c, long teamId, string absolute) =>
        TeamRootOfTeam(c, teamId) is { } root ? RelativePaths.Relativize(root, absolute, PathComparison) ?? absolute : absolute;

    private string WholeRepoPath(SqliteConnection c, long teamId, string stored) =>
        TeamRootOfTeam(c, teamId) is { } root ? WholeClonePath(root, stored) : stored;

    /// <summary>
    /// Rewrites the repository paths older versions stored whole (team_repos.path of the app-made repository,
    /// team_extra_repos.path) to paths relative to the team's folder. A path outside it stays as it is.
    /// </summary>
    private void RelativizeRepoPaths()
    {
        try
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var (team, path) in c.Query(tx, "SELECT team_id, path FROM team_repos WHERE managed = 1;", r => (r.GetInt64(0), r.GetString(1))))
            {
                if (!TeamBindings.IsAbsolute(path)) continue;
                var stored = StoredRepoPath(c, team, path);
                if (stored != path) c.Exec(tx, "UPDATE team_repos SET path = $p WHERE team_id = $t;", ("$p", stored), ("$t", team));
            }
            foreach (var (team, name, path) in c.Query(tx, "SELECT team_id, name, path FROM team_extra_repos;",
                         r => (r.GetInt64(0), r.GetString(1), r.GetString(2))))
            {
                if (!TeamBindings.IsAbsolute(path)) continue;
                var stored = StoredRepoPath(c, team, path);
                if (stored != path) c.Exec(tx, "UPDATE team_extra_repos SET path = $p WHERE team_id = $t AND name = $n;", ("$p", stored), ("$t", team), ("$n", name));
            }
            tx.Commit();
        }
        catch (SqliteException) { /* a database without the tables yet: nothing to rewrite */ }
    }

    /// <summary>
    /// Rewrites the clone paths older versions stored whole (member_clones.path, member_extra_clones.path) to paths relative
    /// to the team's folder. A path outside it stays as it is; the readers take either form, so a failure here changes nothing.
    /// </summary>
    private void RelativizeClonePaths()
    {
        try
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var (table, key) in new[] { ("member_clones", "member_id"), ("member_extra_clones", "member_id") })
            {
                var rows = c.Query(tx, $"SELECT {key}, path{(table == "member_extra_clones" ? ", repo_name" : ", ''")} FROM {table};",
                    r => (r.GetInt64(0), r.GetString(1), r.GetString(2)));
                foreach (var (id, path, repo) in rows)
                {
                    if (!TeamBindings.IsAbsolute(path)) continue;
                    var stored = StoredClonePath(c, id, path);
                    if (stored == path) continue;
                    if (table == "member_clones") c.Exec(tx, "UPDATE member_clones SET path = $p WHERE member_id = $m;", ("$p", stored), ("$m", id));
                    else c.Exec(tx, "UPDATE member_extra_clones SET path = $p WHERE member_id = $m AND repo_name = $n;", ("$p", stored), ("$m", id), ("$n", repo));
                }
            }
            tx.Commit();
        }
        catch (SqliteException) { /* a database without the tables yet: nothing to rewrite */ }
    }

    public string AppDataRoot { get; }
    public HostGit Git { get; }

    // ------------------------------------------------------------------ layout (matches Policy.RunLayout.Standard)

    /// <summary>The team's folder: &lt;app data&gt;/teams/&lt;its stored folder name&gt; (<see cref="FolderOf"/>).</summary>
    public string TeamRoot(string team) => Path.Combine(AppDataRoot, "teams", Segment(FolderOf(team)));
    public string DefaultRepoPath(string team) => Path.Combine(TeamRoot(team), "repo");

    /// <summary>
    /// The name of the team's folder as teams.folder stores it (<see cref="TeamFolderNames"/>), found by the team's name in
    /// any letter case; the name itself for a name no team has yet (a team being made) or a database that cannot say.
    /// Read on its own connection, so a team row not yet committed is not seen.
    /// </summary>
    public string FolderOf(string team)
    {
        try
        {
            using var c = Open();
            using var cmd = c.Command("SELECT folder FROM teams WHERE name = $n;", ("$n", team));
            return cmd.ExecuteScalar() is string folder && folder.Length > 0 ? folder : team;
        }
        catch (SqliteException) { return team; }
    }

    /// <summary>Whether a folder of this name is already on disk where a team's folder or its clone would go.</summary>
    public bool FolderOnDisk(string folder) =>
        Directory.Exists(Path.Combine(AppDataRoot, "teams", folder)) || Directory.Exists(Path.Combine(AppDataRoot, "repos", folder));

    /// <summary>
    /// The team's shared view: a bare repository the host keeps in step with the team repository's branches, granted
    /// READ-ONLY to the team's members (<see cref="Policy.RunLayout.SharedRepo"/>), so a member can fetch a teammate's
    /// branch (a tester, the developer's work) without any sandbox reaching the team repository or another clone.
    /// Only the host ever writes it, and only by fetching from the team repository; it has no remote and no config of
    /// the person's.
    /// </summary>
    public string SharedRepoPath(string team) => Path.Combine(TeamRoot(team), SharedRepoFolder);

    public const string SharedRepoFolder = "shared.git";
    public string MemberRoot(string team, string member) => Path.Combine(TeamRoot(team), "members", Segment(member));

    /// <summary>
    /// The member's one branch: members/&lt;team&gt;/&lt;name&gt;, both parts as <see cref="SlugOf"/> makes them, the
    /// team's the same as in <see cref="TeamBranchFor"/>. Two teams sharing a repository or an origin never share a member branch.
    /// </summary>
    public static string BranchFor(string team, string memberName) => MemberBranchPrefix(team) + SlugOf(memberName);

    /// <summary>members/&lt;team&gt;/: where every branch of the team's members is.</summary>
    public static string MemberBranchPrefix(string team) => BranchPrefix + BranchPartOf(team) + "/";

    /// <summary>
    /// The team's part of its branch names: <see cref="SlugOf"/> its name, or, for a renamed team, the part its branches
    /// had before (teams.branch_name, 0100): a rename keeps every branch where it is.
    /// </summary>
    public static string BranchPartOf(string team) =>
        KeptBranchParts.TryGetValue(team.Trim(), out var kept) ? kept : SlugOf(team);

    /// <summary>The renamed teams' kept branch parts, by their names now (ignoring case). Loaded with each
    /// <see cref="TeamRepos"/> from teams.branch_name and kept up to date by a rename and a delete.</summary>
    private static readonly ConcurrentDictionary<string, string> KeptBranchParts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The team <paramref name="team"/>'s branches keep <paramref name="part"/> (a rename); null forgets it (a delete,
    /// or a name whose own part is that).
    /// </summary>
    public static void KeepBranchPart(string team, string? part)
    {
        if (part is null || string.Equals(part, SlugOf(team), StringComparison.Ordinal)) KeptBranchParts.TryRemove(team.Trim(), out _);
        else KeptBranchParts[team.Trim()] = part;
    }

    /// <summary>
    /// The other team whose branch part <paramref name="name"/> would take: a team (any state, archived and paused
    /// included) whose <see cref="BranchPartOf"/> is <see cref="SlugOf"/> of the name. <paramref name="except"/> is the
    /// team being renamed (its own name now); null when a team is being created. Null when the part is free.
    /// </summary>
    public static string? BranchPartHolder(string name, IEnumerable<string> teamNames, string? except = null)
    {
        var part = SlugOf(name);
        foreach (var other in teamNames)
        {
            if (except is not null && string.Equals(other.Trim(), except.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(BranchPartOf(other), part, StringComparison.Ordinal)) return other;
        }
        return null;
    }

    /// <summary>The first of "name-2", "name-3"... that no other team's name or branch part takes.</summary>
    public static string FreeNameFor(string name, IReadOnlyCollection<string> teamNames, string? except = null)
    {
        for (var n = 2; ; n++)
        {
            var candidate = $"{name.Trim()}-{n}";
            if (BranchPartHolder(candidate, teamNames, except) is null
                && !teamNames.Any(t => string.Equals(t.Trim(), candidate, StringComparison.OrdinalIgnoreCase))) return candidate;
        }
    }

    /// <summary>The refusal text for a taken branch part: names the other team and a free name.</summary>
    public static string BranchPartTakenMessage(string name, string holder, IReadOnlyCollection<string> teamNames, string? except = null) =>
        $"'{name.Trim()}' would use the branch name '{SlugOf(name)}', which the team '{holder}' already uses. " +
        $"Choose another name, for example '{FreeNameFor(name, teamNames, except)}'.";

    /// <summary>Reads every renamed team's kept branch part (teams.branch_name). Never throws.</summary>
    public static void LoadBranchParts(string connectionString)
    {
        try
        {
            using var c = Storage.Db.Open(connectionString);
            foreach (var (name, part) in c.Query("SELECT name, branch_name FROM teams WHERE branch_name IS NOT NULL;", r => (r.GetString(0), r.GetString(1))))
                KeepBranchPart(name, part);
        }
        catch (SqliteException) { /* a database without the column: no team was renamed */ }
    }

    /// <summary>The old-style member branch: members/&lt;name&gt;, without the team. Moved at the member's next start.</summary>
    public static string LegacyBranchFor(string memberName) => BranchPrefix + SlugOf(memberName);

    /// <summary>Whether a branch is an old-style member branch (members/&lt;name&gt;, one level, no team).</summary>
    public static bool IsLegacyMemberBranch(string branch) =>
        branch.StartsWith(BranchPrefix, StringComparison.Ordinal) && branch.Length > BranchPrefix.Length && branch.IndexOf('/', BranchPrefix.Length) < 0;

    /// <summary>A name as one branch-name part: lower-case, with anything git dislikes replaced ("member" when nothing is left).</summary>
    public static string SlugOf(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-');
        var slug = sb.ToString().Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        return slug.Length == 0 ? "member" : slug;
    }

    /// <summary>
    /// The team's delivery branch, team/&lt;team&gt;: the Manager's own branch, into which it
    /// merges accepted work. Landing it on the base branch is the person's.
    /// </summary>
    public static string TeamBranchFor(string team) => TeamBranchPrefix + BranchPartOf(team);

    public const string TeamBranchPrefix = "team/";

    /// <summary>
    /// A team or member name as one folder name. The rule is the same on every OS, and is Windows' (the strictest),
    /// so a name that works on Linux cannot fail on Windows: no separators, no &lt;&gt;:"|?* or control characters, no
    /// trailing dot or space (Windows drops them, so "Ada." and "Ada" would be one folder), no device name (CON, NUL…).
    /// </summary>
    internal static string Segment(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(ForbiddenNameChars) >= 0
            || name.EndsWith('.') || name.EndsWith(' ') || IsWindowsDeviceName(name))
            throw new ArgumentException($"'{name}' cannot be a folder name in the app's layout");
        return name;
    }

    private static readonly char[] ForbiddenNameChars =
        ['/', '\\', ':', '<', '>', '"', '|', '?', '*', .. Enumerable.Range(0, 32).Select(i => (char)i)];

    /// <summary>A Windows device name (CON, PRN, AUX, NUL, CONIN$, CONOUT$, COM0-9, LPT0-9, ¹²³ forms), by the stem before the first dot, any case.</summary>
    internal static bool IsWindowsDeviceName(string name)
    {
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && stem[3] is (>= '0' and <= '9') or '\u00b9' or '\u00b2' or '\u00b3');
    }

    /// <summary>The member's folders and branch, without touching the disk.</summary>
    public MemberCheckout CheckoutOf(MemberRef member, TeamRepo repo)
    {
        var root = MemberRoot(member.Team, member.Name);
        var branch = Row(member.Id)?.Branch ?? (member.Role == MemberRole.Manager ? TeamBranchFor(member.Team) : BranchFor(member.Team, member.Name));
        return new MemberCheckout(Path.Combine(root, "repo"), Path.Combine(root, "home"), Path.Combine(root, "tmp"), branch, repo.BaseBranch, repo.Path);
    }

    // ------------------------------------------------------------------ team repositories

    public TeamRepo? RepoOf(long teamId)
    {
        using var c = Open();
        using var cmd = c.Command("SELECT path, managed, base_branch FROM team_repos WHERE team_id = $t;", ("$t", teamId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new TeamRepo(teamId, WholeRepoPath(c, teamId, r.GetString(0)), r.GetInt64(1) == 1, r.GetString(2)) : null;
    }

    /// <summary>
    /// The team's repository. The first call uses the folder the person picked when creating the team
    /// (team_settings.repo_path), or else makes the managed one in the app data folder. A picked folder that is not a
    /// git repository fails the run with the reason; the app never runs git init in a person's folder.
    /// </summary>
    public async Task<TeamRepo> EnsureTeamRepoAsync(long teamId, string team, CancellationToken ct = default)
    {
        var gate = _teamLocks.GetOrAdd(teamId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (RepoOf(teamId) is { } known) return known;
            if (PickedRepoPath(teamId) is { } picked) return await UsePickedAsync(teamId, team, picked, ct);
            return await CreateManagedAsync(teamId, team, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// At team creation, when the team was given a folder (picked, or the clone of an address): records it as the team's
    /// main repository right away, the same row <see cref="EnsureTeamRepoAsync"/> writes at the first run (it IS that call,
    /// under the team's lock), so a team that never runs an agent (a script-only team) has its main repository too, and the
    /// first run finds the row and goes on as before. A team with no folder gets no row: the managed repository is still
    /// made at its first run. Never throws for the folder: one that is not a git repository (or a failed record) is logged
    /// and left to the first run, which fails with the reason as it always did. Returns the row, or null.
    /// </summary>
    public async Task<TeamRepo?> RecordAtCreationAsync(long teamId, string team, CancellationToken ct = default)
    {
        if (PickedRepoPath(teamId) is null) return null;
        try
        {
            return await EnsureTeamRepoAsync(teamId, team, ct);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or GitException or IOException or UnauthorizedAccessException or SqliteException)
        {
            _log?.Invoke($"team {team}: its folder is not recorded as its repository yet ({e.Message}); the first run tries again");
            return null;
        }
    }

    private async Task<TeamRepo> CreateManagedAsync(long teamId, string team, CancellationToken ct)
    {
        var path = DefaultRepoPath(team);
        if (!Directory.Exists(Path.Combine(path, ".git")))
        {
            Directory.CreateDirectory(path);
            await Git.RunAsync(null, ct, "init", "-q", "-b", "main", path);
            await Git.RunAsync(path, ct, "-c", "user.name=" + ManagedIdentityName, "-c", "user.email=" + ManagedIdentityEmail,
                "commit", "-q", "--allow-empty", "-m", $"Team repository for {team}");
        }
        var baseBranch = await CurrentBranchAsync(path, ct) ?? "main";
        Insert(teamId, path, managed: true, baseBranch);
        _log?.Invoke($"team {team}: made its repository at {path}");
        return new TeamRepo(teamId, path, true, baseBranch);
    }

    /// <summary>
    /// Uses a repository folder the person picked instead of the managed one. Its remotes stay as the
    /// person set them; the app pushes branches to origin as for a managed repository (unless the person turned
    /// that off for the team), and the remotes never reach a member's clone.
    /// </summary>
    public async Task<TeamRepo> UseExistingRepoAsync(long teamId, string team, string path, CancellationToken ct = default)
    {
        var full = await CheckPickedAsync(team, path, ct);
        var gate = _teamLocks.GetOrAdd(teamId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (RepoOf(teamId) is { } existing) throw new InvalidOperationException($"team {team} already uses {existing.Path}");
            return await RecordPickedAsync(teamId, team, full, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Where a repository cloned from a URL for a team lives: outside the teams folder, so deleting the team
    /// never takes work that was not pushed. Named by the team's stored folder name (<see cref="FolderOf"/>).</summary>
    public string ClonePathFor(string team) => ClonePathForFolder(FolderOf(team));

    /// <summary>Where the main clone of a team whose folder name is <paramref name="folder"/> lives (a new team's
    /// folder is chosen before its row exists: <see cref="Bus.BusEngine.PickNewTeamFolderAsync"/>).</summary>
    public string ClonePathForFolder(string folder) => Path.Combine(AppDataRoot, "repos", Segment(folder));

    /// <summary>
    /// Clones a repository from a URL (https or ssh) for a new team, with the person's own git and sign-in (no prompt:
    /// a missing credential fails with git's reason). Its origin stays the URL, so the team's branches are pushed back
    /// there after runs, as for a folder the person picked. Returns the clone's folder. <paramref name="folder"/>: the
    /// new team's folder name as chosen before anything is made; null: the team's stored folder (<see cref="FolderOf"/>).
    /// </summary>
    public Task<string> CloneForTeamAsync(string team, string url, CancellationToken ct = default, string? folder = null) =>
        CloneFromAddressAsync(team, url, folder is null ? ClonePathFor(team) : ClonePathForFolder(folder), ct);

    /// <summary>What a clone of something that is not a repository's address is refused with.</summary>
    public const string NotAnAddress = "give the repository's address, e.g. https://git.example.com/owner/repo.git or git@git.example.com:owner/repo.git";

    /// <summary>Whether <paramref name="url"/> is an address git may clone: https, http, ssh or file, or git@host:owner/repo (never an option).</summary>
    public static bool IsAddress(string? url)
    {
        var u = (url ?? "").Trim();
        var ok = Uri.TryCreate(u, UriKind.Absolute, out var parsed) && (parsed.Scheme is "https" or "http" or "ssh" || parsed.Scheme == "file" && u.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            || System.Text.RegularExpressions.Regex.IsMatch(u, @"^[A-Za-z0-9._-]+@[A-Za-z0-9.-]+:[^\s]+$"); // git@git.example.com:owner/repo.git
        return ok && !u.StartsWith('-');
    }

    /// <summary>Tests only: stands in for <c>git clone -- url target</c> (git's local transport cannot run in a sandbox).</summary>
    internal Func<string, string, CancellationToken, Task<GitResult>>? CloneSeam { get; init; }

    /// <summary>
    /// Clones an address to a folder with the person's own git (no prompt). Returns the folder. A clone that fails or is
    /// cancelled leaves nothing: what it wrote goes, and the folder too unless it was there (empty) before.
    /// </summary>
    private async Task<string> CloneFromAddressAsync(string team, string url, string target, CancellationToken ct)
    {
        var u = (url ?? "").Trim();
        if (!IsAddress(u)) throw new ArgumentException(NotAnAddress);
        // A link or junction at the target would take the clone, and its removal after a failure, to wherever it points.
        if (Ops.PathLinks.IsLink(target))
            throw new ArgumentException($"{target} is a link, which is not followed: remove it first");
        var wasThere = Directory.Exists(target);
        if (wasThere && Directory.EnumerateFileSystemEntries(target).Any())
            throw new ArgumentException($"{target} is already there; pick it as the team's folder instead, or remove it first");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        GitResult r;
        try
        {
            r = CloneSeam is { } seam
                ? await seam(u, target, ct)
                : await new PersonGitPush(TimeSpan.FromMinutes(10)).RunAsync(Path.GetDirectoryName(target)!, ["clone", "--", u, target], ct);
        }
        catch (Exception)
        {
            RemoveCloneQuietly(target, wasThere);
            throw;
        }
        if (r.ExitCode != 0)
        {
            RemoveCloneQuietly(target, wasThere);
            throw new ArgumentException("git could not clone it: " + PersonGitPush.Redact(string.Join(' ', r.Stderr, r.Stdout).Trim()) +
                " (if it needs a sign-in, clone it once in your own terminal so git remembers it, then try again)");
        }
        _log?.Invoke($"team {team}: cloned {PersonGitPush.Redact(u)} to {target}");
        return target;
    }

    /// <summary>
    /// Removes a clone this app made at <paramref name="target"/>, quietly (a failure is logged). With
    /// <paramref name="keepFolder"/> (the folder was there, empty, before the clone) only what is inside it goes. A link in
    /// the clone is removed itself, never followed; the clone's folder itself a link is left as it is (<see cref="Ops.TreeRemoval"/>).
    /// </summary>
    private void RemoveCloneQuietly(string target, bool keepFolder)
    {
        var left = new List<string>();
        if (keepFolder) Ops.TreeRemoval.Empty(target, left);
        else Ops.TreeRemoval.Remove(target, left);
        foreach (var l in left) _log?.Invoke($"could not remove a clone that was not finished: {l}");
    }

    /// <summary>Records a picked folder as the team's repository (the caller holds the team's lock).</summary>
    private async Task<TeamRepo> UsePickedAsync(long teamId, string team, string path, CancellationToken ct) =>
        await RecordPickedAsync(teamId, team, await CheckPickedAsync(team, path, ct), ct);

    /// <summary>The picked folder's full path, refused when it is inside the app's own folders or not a git repository.</summary>
    private async Task<string> CheckPickedAsync(string team, string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var teams = Path.Combine(AppDataRoot, "teams") + Path.DirectorySeparatorChar;
        var data = Path.Combine(AppDataRoot, "data") + Path.DirectorySeparatorChar;
        if ((full + Path.DirectorySeparatorChar).StartsWith(teams, PathComparison) || (full + Path.DirectorySeparatorChar).StartsWith(data, PathComparison))
            throw new ArgumentException("a team repository cannot be inside the app's own teams or data folders");
        var top = await Git.TryRunAsync(full, ["rev-parse", "--path-format=absolute", "--git-dir"], ct);
        if (top.ExitCode != 0) throw new ArgumentException($"the folder picked for team {team}, {full}, is not a git repository: {top.Stderr}");
        return full;
    }

    private async Task<TeamRepo> RecordPickedAsync(long teamId, string team, string full, CancellationToken ct)
    {
        var baseBranch = await CurrentBranchAsync(full, ct) ?? "main";
        Insert(teamId, full, managed: false, baseBranch);
        _log?.Invoke($"team {team}: uses the repository the person picked at {full}");
        return new TeamRepo(teamId, full, false, baseBranch);
    }

    /// <summary>Whether the app pushes this team's branches to its repository's origin after runs (0019; on by default).</summary>
    public bool PushesToOrigin(long teamId)
    {
        using var c = Open();
        return c.Scalar("SELECT push_to_origin FROM teams WHERE id = $t;", ("$t", teamId)) is not long v || v != 0;
    }

    public void SetPushesToOrigin(long teamId, bool on)
    {
        using var c = Open();
        c.Exec("UPDATE teams SET push_to_origin = $v WHERE id = $t;", ("$v", on ? 1 : 0), ("$t", teamId));
    }

    /// <summary>The folder the person picked when creating the team (migration 0006), if any.</summary>
    private string? PickedRepoPath(long teamId)
    {
        using var c = Open();
        return c.Scalar("SELECT repo_path FROM team_settings WHERE team_id = $t;", ("$t", teamId)) is string p && !string.IsNullOrWhiteSpace(p) ? StoredPaths.Whole(AppDataRoot, p.Trim()) : null;
    }

    private async Task<string?> CurrentBranchAsync(string repo, CancellationToken ct)
    {
        var head = await Git.TryRunAsync(repo, ["symbolic-ref", "--short", "-q", "HEAD"], ct);
        return head.ExitCode == 0 && head.Stdout.Length > 0 ? head.Stdout : null;
    }

    // ------------------------------------------------------------------ member clones

    /// <summary>
    /// Makes the member's clone, workspace and temp folder before its first run. A clone that already exists is
    /// left alone: no git command runs inside a clone an agent has used.
    /// </summary>
    public async Task<MemberCheckout> PrepareAsync(MemberRef member, CancellationToken ct = default)
    {
        var repo = await EnsureTeamRepoAsync(member.TeamId, member.Team, ct);
        var gate = _teamLocks.GetOrAdd(member.TeamId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // A restart of this member's branch that is not finished is finished first, from the commits its manifest
            // recorded; when it cannot be (origin is out of reach), only this member does not start.
            if (await FinishRestartsOfMemberLockedAsync(member.TeamId, member.Name, ct) is { } unfinished)
                throw new InvalidOperationException(unfinished);
            if (AppCloned(repo.Path)) await RefreshFromOriginAsync(repo.Path, repo.BaseBranch, ct);
            // A member still on members/<name> moves to members/<team>/<name> (the old branch is kept).
            // Before the shared view is updated, so its bundle already has the new branch.
            var moves = new List<string>();
            if (await MoveLegacyBranchLockedAsync(member, repo, ct) is { } movedFrom)
                moves.Add(MoveLine(member.Name, "the team's repository", movedFrom, BranchFor(member.Team, member.Name)));
            // A members/<team> ref (here, on origin or in the clone) blocks the member's branch: a plain refusal
            // before anything is made, never git's "cannot lock ref" later. Every repository is checked here, and a
            // refusal after the move above says what moved.
            var planned = CheckoutOf(member, repo);
            try
            {
                await CheckMemberBranchFreeAsync(member, planned.Branch, "the team's repository", repo.Path, planned.ClonePath, ct);
                await CheckExtrasFreeLockedAsync(member, planned.Branch, ct);
            }
            catch (MemberBranchBlockedException e) when (moves.Count > 0)
            {
                throw WithMoves(e, moves);
            }
            await UpdateSharedLockedAsync(member.Team, repo, ct);
            var checkout = CheckoutOf(member, repo);
            checkout = checkout with
            {
                Extras = await PrepareExtrasLockedAsync(member, checkout.Branch, moves, ct),
                BaseCommit = await BaseCommitAsync(repo.Path, repo.BaseBranch, ct),
            };
            var root = Path.GetDirectoryName(checkout.ClonePath)!;
            CreatePrivate(root);
            Directory.CreateDirectory(checkout.Workspace);
            Directory.CreateDirectory(checkout.Tmp);
            if (Directory.Exists(checkout.ClonePath) && Directory.EnumerateFileSystemEntries(checkout.ClonePath).Any())
            {
                if (Row(member.Id) is null) InsertClone(member.Id, checkout.ClonePath, checkout.Branch);
                // The clone may not have pulled what the host synced since: the base commit is the clone's own.
                return checkout with { CloneBaseCommit = await CloneBaseCommitAsync(repo.Path, repo.BaseBranch, checkout.Branch, checkout.ClonePath, ct) };
            }
            await CloneAsync(member, repo, checkout, ct);
            if (Row(member.Id) is null) InsertClone(member.Id, checkout.ClonePath, checkout.Branch);
            else UpdateClone(member.Id, "last_error = NULL");
            _log?.Invoke($"{member.Qualified}: cloned {repo.Path} to {checkout.ClonePath} on {checkout.Branch}");
            return checkout with { CloneBaseCommit = await CloneBaseCommitAsync(repo.Path, repo.BaseBranch, checkout.Branch, checkout.ClonePath, ct) };
        }
        finally
        {
            gate.Release();
        }
    }

    private Task CloneAsync(MemberRef member, TeamRepo repo, MemberCheckout checkout, CancellationToken ct) =>
        CloneIntoAsync(member, repo.Path, repo.BaseBranch, checkout.ClonePath, checkout.Branch, ct);

    /// <summary>A member's clone of a host repository (the team's, or one of its writable extras), on its branch, with
    /// no remote and no credential helper.</summary>
    private Task CloneIntoAsync(MemberRef member, string sourcePath, string baseBranch, string clone, string branch, CancellationToken ct) =>
        CloneMemberAsync(Git, member.Name, member.Team, sourcePath, baseBranch, clone, branch, ct);

    /// <summary>
    /// A member's clone of <paramref name="sourcePath"/> at <paramref name="clone"/>, on <paramref name="branch"/> (made from
    /// the base branch when the source has no such branch), with no remote and no credential helper. The same clone a
    /// member's first run makes; an import that carries no clones makes them with it.
    /// </summary>
    internal static async Task CloneMemberAsync(HostGit git, string memberName, string teamName, string sourcePath, string baseBranch, string clone, string branch, CancellationToken ct)
    {
        const string origin = "team";
        await git.CloneLocalOrThrowAsync(clone, ["clone", "-q", "--local", "--no-hardlinks", "--origin", origin, sourcePath, clone], ct);
        // The clone is ours until the first run: these are the only git commands ever run inside it.
        var hasOwnBranch = (await git.TryRunAsync(clone, ["rev-parse", "--verify", "-q", $"refs/remotes/{origin}/{branch}"], ct)).ExitCode == 0;
        var hasBase = (await git.TryRunAsync(clone, ["rev-parse", "--verify", "-q", $"refs/remotes/{origin}/{baseBranch}"], ct)).ExitCode == 0;
        if (hasOwnBranch) await git.RunAsync(clone, ct, "checkout", "-q", "-B", branch, $"{origin}/{branch}");
        else if (hasBase) await git.RunAsync(clone, ct, "checkout", "-q", "-B", branch, $"{origin}/{baseBranch}");
        else await git.RunAsync(clone, ct, "symbolic-ref", "HEAD", "refs/heads/" + branch); // empty team repo
        await git.RunAsync(clone, ct, "remote", "remove", origin);
        foreach (var other in (await git.RunAsync(clone, ct, "for-each-ref", "--format=%(refname)", "refs/heads/")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (other != "refs/heads/" + branch) await git.RunAsync(clone, ct, "update-ref", "-d", other);
        }
        var config = Path.Combine(clone, ".git", "config");
        Task Set(string key, string value) => git.RunAsync(null, ct, "config", "--file", config, key, value);
        await Set("user.name", $"{memberName} ({teamName})");
        await Set("user.email", $"{SlugOf(memberName)}@{SlugOf(teamName)}.yawble.local");
        // An empty helper resets the list, so no system or global helper (Git Credential Manager on Windows) applies.
        await Set("credential.helper", "");
        await Set("commit.gpgSign", "false");
        await Set("push.default", "nothing");
    }

    private Task SetAsync(string configFile, string key, string value, CancellationToken ct) =>
        Git.RunAsync(null, ct, "config", "--file", configFile, key, value);

    // ------------------------------------------------------------------ after a run

    /// <summary>
    /// The post-run git check (no git credential anywhere). Removes from the clone's config every remote,
    /// credential section, url rewrite, http section and include; deletes credential files from the workspace and
    /// object alternates from the clone; and re-asserts the empty credential helper. Returns what it found.
    /// </summary>
    public async Task<IReadOnlyList<GitFinding>> CheckAndScrubAsync(MemberRef member, CancellationToken ct = default)
    {
        var repo = RepoOf(member.TeamId);
        if (repo is null) return [];
        var checkout = CheckoutOf(member, repo);
        var findings = new List<GitFinding>();
        findings.AddRange(await ScrubCloneAsync(checkout.ClonePath, "clone", ct));
        foreach (var extra in WritableExtraClones(member)) findings.AddRange(await ScrubCloneAsync(extra.Path, $"clone of {extra.Name}", ct));
        foreach (var rel in new[] { ".git-credentials", ".netrc", "_netrc", Path.Combine(".config", "git", "credentials") })
        {
            var file = Path.Combine(checkout.Workspace, rel);
            if (File.Exists(file))
            {
                DeleteFile(file);
                findings.Add(new GitFinding("workspace " + rel.Replace('\\', '/'), "credential file (deleted)"));
            }
        }
        foreach (var rel in new[] { ".gitconfig", Path.Combine(".config", "git", "config") })
        {
            var file = Path.Combine(checkout.Workspace, rel);
            if (File.Exists(file)) findings.AddRange(await ScrubConfigAsync(file, "workspace " + rel.Replace('\\', '/'), ownClone: false, ct));
        }
        UpdateClone(member.Id, "last_check = $v", ("$v", JsonSerializer.Serialize(findings.Select(f => new { where = f.Where, what = f.What }))));
        foreach (var f in findings) _log?.Invoke($"{member.Qualified}: git check: {f.Where}: {f.What}");
        return findings;
    }

    /// <summary>The clone half of the post-run check: its .git/config and object alternates.</summary>
    private async Task<IReadOnlyList<GitFinding>> ScrubCloneAsync(string clonePath, string label, CancellationToken ct)
    {
        var findings = new List<GitFinding>();
        if (GitDirToScrub(clonePath) is not { } gitDir) return findings;
        var config = Path.Combine(gitDir, "config");
        if (File.Exists(config)) findings.AddRange(await ScrubConfigAsync(config, label + " .git/config", ownClone: true, ct));
        foreach (var name in new[] { "alternates", "http-alternates" })
        {
            var file = Path.Combine(gitDir, "objects", "info", name);
            if (File.Exists(file))
            {
                DeleteFile(file);
                findings.Add(new GitFinding(label + " .git/objects/info/" + name, "object alternates (removed)"));
            }
        }
        return findings;
    }

    /// <summary>
    /// The clone's .git folder the post-run check scrubs; null when there is none or it is a link (never followed). A
    /// .git whose kind or reparse tag cannot be read counts as a link; a cloud or deduplicated folder is a plain one.
    /// </summary>
    internal static string? GitDirToScrub(string clonePath)
    {
        var gitDir = Path.Combine(clonePath, ".git");
        return Directory.Exists(gitDir) && !Ops.PathLinks.IsLink(gitDir) ? gitDir : null;
    }

    private static readonly string[] ForbiddenSections = ["remote", "credential", "url", "http", "include", "includeif"];

    private async Task<IReadOnlyList<GitFinding>> ScrubConfigAsync(string file, string where, bool ownClone, CancellationToken ct)
    {
        var findings = new List<GitFinding>();
        // An agent may have made the file read-only. git rewrites config through config.lock and a rename, which
        // Windows refuses over a read-only file; on Linux/macOS the rename would succeed anyway. Clear it everywhere.
        ClearReadOnly(file);
        foreach (var section in GitConfigText.Sections(await File.ReadAllTextAsync(file, ct)))
        {
            if (!ForbiddenSections.Contains(section.Name, StringComparer.OrdinalIgnoreCase)) continue;
            var ours = ownClone && section.Name.Equals("credential", StringComparison.OrdinalIgnoreCase) && section.Subsection is null
                && section.Keys.All(k => k.Key.Equals("helper", StringComparison.OrdinalIgnoreCase) && k.Value.Length == 0);
            var full = section.Subsection is null ? section.Name : $"{section.Name}.{section.Subsection}";
            if (!ours) findings.Add(new GitFinding(where, $"[{full}] {string.Join(", ", section.Keys.Select(k => k.Key))} (removed)"));
            var removed = await Git.TryRunAsync(null, ["config", "--file", file, "--remove-section", full], ct);
            if (removed.ExitCode != 0)
            {
                // Odd syntax git cannot address: drop the whole file rather than leave it.
                DeleteFile(file);
                findings.Add(new GitFinding(where, "config git could not edit (file deleted)"));
                return findings;
            }
        }
        if (ownClone && File.Exists(file)) await SetAsync(file, "credential.helper", "", ct);
        return findings;
    }

    /// <summary>
    /// Fetches the member's branch into the team repository (merging is the person's). Never pushes. What lands is
    /// recorded as the Monitor's code events, with <paramref name="deliverableId"/> (the run's deliverable) when known.
    /// The Manager's run also brings the base branch of each repository set to never open pull requests, the main one and
    /// each writable extra by its own setting.
    /// </summary>
    public async Task<FetchResult> FetchBackAsync(MemberRef member, CancellationToken ct = default, long? deliverableId = null)
    {
        var repo = RepoOf(member.TeamId);
        if (repo is null || Row(member.Id) is not { } cloneRow) return FetchResult.Nothing;
        var checkout = CheckoutOf(member, repo);
        var result = await FetchBranchAsync(member, repo.Path, repo.BaseBranch, checkout.ClonePath, checkout.Branch, SharedRepoPath(member.Team),
            (cloneRow.FetchedSha, cloneRow.LastError),
            error => UpdateClone(member.Id, "last_error = $e", ("$e", error)),
            sha => UpdateClone(member.Id, "fetched_at = $t, fetched_sha = $s, last_error = NULL", ("$t", Now()), ("$s", sha)), ct,
            recordEvents: true, deliverableId);
        // The Manager's clone of a repository set to never open pull requests is where the base branch moves (the
        // Manager merges there); that branch comes back too. With pull requests on auto the base is never fetched back.
        // Each repository goes by its own setting.
        if (member.Role == MemberRole.Manager && NoPullRequests(member.TeamId, null))
        {
            var baseError = await FetchBaseAsync(member, repo.Path, repo.BaseBranch, checkout.ClonePath, SharedRepoPath(member.Team), ct);
            if (baseError is not null && result.Error is null) result = result with { Error = baseError };
        }
        // Every note line about parked work is looked at again: one whose branch now has its parked tip goes.
        await ReconcileSyncNoteAsync(member.TeamId, repo.Path, ct);
        if (result.Error is not null) return result;
        // The team's other writable repositories: their branches come back the same way. A failure is reported with
        // the repository's name; it never hides the primary's result.
        var extraErrors = new List<string>();
        foreach (var extra in ExtrasOf(member.TeamId).Where(e => e.Writable))
        {
            if (ExtraRow(member.Id, extra.Name) is not { } row) continue;
            var r = await FetchBranchAsync(member, extra.Path, extra.BaseBranch, row.Path, row.Branch, ExtraSharedPath(member.Team, extra.Name),
                (row.FetchedSha, row.LastError),
                error => UpdateExtraClone(member.Id, extra.Name, "last_error = $e", ("$e", error)),
                sha => UpdateExtraClone(member.Id, extra.Name, "fetched_at = $t, fetched_sha = $s, last_error = NULL", ("$t", Now()), ("$s", sha)), ct,
                repoName: extra.Name);
            if (r.Error is not null) extraErrors.Add($"{extra.Name}: {r.Error}");
            if (member.Role == MemberRole.Manager && NoPullRequests(member.TeamId, extra.Name)
                && await FetchBaseAsync(member, extra.Path, extra.BaseBranch, row.Path, ExtraSharedPath(member.Team, extra.Name), ct, extra.Name) is { } baseError)
                extraErrors.Add($"{extra.Name}: {baseError}");
        }
        return extraErrors.Count == 0 ? result : result with { Error = string.Join("; ", extraErrors) };
    }

    /// <summary>
    /// Why a member clone's .git must not be read by the host (null when it is a plain folder the host may fetch from).
    /// The clone is the agent's; the host never runs git in it, it only fetches from its .git folder (with
    /// <see cref="StrictUploadPack"/>) into a repository of its own. Refused: a clone folder or .git that is a link or
    /// another reparse point (junction); a .git/.git entry (upload-pack, given &lt;clone&gt;/.git, would try it first, and a
    /// gitfile there points anywhere); commondir; object alternates (they make the clone's objects another repository's);
    /// objects/refs missing or links.
    /// </summary>
    public static string? CloneGitDirProblem(string clonePath)
    {
        if (IsLink(new DirectoryInfo(clonePath))) return "the clone folder is a link (or junction)";
        var gitDir = Path.Combine(clonePath, ".git");
        if (IsLink(new FileInfo(gitDir)) || IsLink(new DirectoryInfo(gitDir))) return "the clone's .git is a link (or junction)";
        if (!Directory.Exists(gitDir)) return "the clone has no .git folder";
        if (Path.Exists(Path.Combine(gitDir, ".git"))) return "the clone's .git/.git exists (it could point git at another repository)";
        if (File.Exists(Path.Combine(gitDir, "commondir"))) return "the clone's .git points at another repository (commondir)";
        if (new[] { "objects", "refs" }.Any(d => new DirectoryInfo(Path.Combine(gitDir, d)) is var info && (!info.Exists || IsLink(info))))
            return "the clone's .git/objects or .git/refs is missing or a link";
        if (IsLink(new DirectoryInfo(Path.Combine(gitDir, "objects", "info")))) return "the clone's .git/objects/info is a link";
        foreach (var name in new[] { "alternates", "http-alternates" })
            if (Path.Exists(Path.Combine(gitDir, "objects", "info", name)))
                return $"the clone's .git/objects/info/{name} exists (object alternates point at another repository)";
        return null;
    }

    /// <summary>
    /// A symbolic link, a junction, or any other reparse point that is not a plain cloud, deduplicated or compressed file
    /// or folder (<see cref="Ops.PathLinks.IsLink(string)"/>); one whose kind or reparse tag cannot be read counts as a link.
    /// </summary>
    private static bool IsLink(FileSystemInfo info) => Ops.PathLinks.IsLink(info.FullName);

    /// <summary>
    /// For every fetch or ls-remote from a member clone: upload-pack takes the given path as the repository exactly, and
    /// does not try &lt;path&gt;/.git or &lt;path&gt;.git first (a gitfile there could redirect it to any repository on the computer).
    /// </summary>
    public const string StrictUploadPack = "--upload-pack=git upload-pack --strict";

    /// <summary>
    /// Fetches a member's branch from its clone into a host repository (the team's, or a writable extra), then brings
    /// that repository's shared view up to date. Never pushes; never runs git inside the clone. A clone whose branch is
    /// still at the commit the last fetch-back brought in (<paramref name="last"/>, with no error left from it), when
    /// that commit is still on the branch and the shared view is up to date, costs only the read of its tip: nothing is
    /// fetched, landed, recorded or rewritten.
    /// </summary>
    private async Task<FetchResult> FetchBranchAsync(MemberRef member, string repoPath, string baseBranch, string clonePath, string branch,
        string sharedPath, (string? FetchedSha, string? LastError) last, Action<string> recordError, Action<string> recordFetched, CancellationToken ct, bool recordEvents = false, long? deliverableId = null,
        string? repoName = null)
    {
        var gitDir = Path.Combine(clonePath, ".git");
        // Before the clone is looked at: a restart that is not finished has moved it, and "no .git folder" is no error to record.
        if (UnfinishedRestartOfBranch(member.TeamId, branch) is not null) return FetchResult.Nothing;
        var error = CloneGitDirProblem(clonePath);
        if (error is not null)
        {
            recordError(error);
            return new FetchResult(false, null, error);
        }

        var gate = _teamLocks.GetOrAdd(member.TeamId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // A branch whose restart is not finished: the clone may be moved or new, and what is in it is not fetched.
            if (UnfinishedRestartOfBranch(member.TeamId, branch) is { } unfinished)
            {
                _log?.Invoke($"{member.Qualified}: not fetched back: {unfinished}");
                return FetchResult.Nothing;
            }
            FetchResult Fail(string e, string status = "failed")
            {
                recordError(e);
                // A warning with its ids (a merge conflict among them: it said nothing to the level regex).
                Logs.Diag.Warning("teams", $"{member.Qualified}: {e}", ("team", member.Team), ("member", member.Qualified), ("branch", branch),
                    ("repo", repoPath), ("status", status));
                return new FetchResult(false, null, e);
            }
            var refName = "refs/heads/" + branch;
            var listed = await Git.FetchLocalAsync(repoPath, ["ls-remote", StrictUploadPack, "--", gitDir, refName], ct);
            if (listed.ExitCode != 0) return Fail("could not read the member's branch: " + listed.Stderr);
            var sha = listed.Stdout.Split('\t', 2)[0].Trim();
            if (sha.Length == 0) return FetchResult.Nothing; // no commit on the branch yet
            // Unchanged since the last fetch-back, and the branch still has that commit (one reset since is fetched again).
            if (AtFetchedSha(sha, last.FetchedSha, last.LastError) && !_staleShared.ContainsKey(SharedKey(sharedPath))
                && (await Git.TryRunAsync(repoPath, ["merge-base", "--is-ancestor", sha, refName], ct)).ExitCode == 0)
            {
                if (repoName is null && Volatile.Read(ref _startTally) is { } tally) Interlocked.Increment(ref tally.Unchanged);
                Logs.Diag.Debug("teams", $"{member.Qualified}: {branch} is still at {Short(sha)}, as last fetched back; nothing to do",
                    ("team", member.Team), ("member", member.Qualified), ("branch", branch), ("sha", Short(sha)));
                return FetchResult.Nothing;
            }
            // A member that never committed (a Manager, usually) leaves no branch behind: nothing new to show.
            var baseSha = await Git.TryRunAsync(repoPath, ["rev-parse", "--verify", "-q", "refs/heads/" + baseBranch], ct);
            var known = await Git.TryRunAsync(repoPath, ["rev-parse", "--verify", "-q", refName], ct);
            if (known.ExitCode != 0 && baseSha.ExitCode == 0 && baseSha.Stdout == sha) return FetchResult.Nothing;
            // Nor does one whose branch is only an older point of the base branch (its clone was made before the base
            // moved on): nothing of its own. An unknown commit (exit 128) is the member's own work and is fetched.
            if (known.ExitCode != 0 && baseSha.ExitCode == 0
                && (await Git.TryRunAsync(repoPath, ["merge-base", "--is-ancestor", sha, "refs/heads/" + baseBranch], ct)).ExitCode == 0)
                return FetchResult.Nothing;
            // Into a staging ref first, never straight onto the branch: the host may have moved the branch since the
            // clone was made (a sync before new work), and a clone that has not pulled that must not put it back.
            var staging = FetchStagingPrefix + branch;
            var fetched = await Git.FetchLocalAsync(repoPath,
                ["fetch", "-q", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules", StrictUploadPack, "--", gitDir, $"+{refName}:{staging}"], ct);
            if (fetched.ExitCode != 0) return Fail("could not fetch the member's branch: " + fetched.Stderr);
            var before = await RevAsync(repoPath, refName, ct);
            var (landed, landedBehind, conflicts) = await LandFetchedAsync(member, repoPath, branch, sha, ct);
            if (landed is not null)
            {
                // A conflict is the member's to resolve (the team is told, the person only when it is escalated); any
                // other failure is the person's at once.
                if (conflicts is not null) NoteMemberConflict(member.TeamId, repoName, new ParkedConflict(branch, member.Name, conflicts, landed));
                else AddSyncNote(member.TeamId, landed);
                return Fail(landed, conflicts is not null ? "conflict" : "failed");
            }
            ClearMemberConflict(member.TeamId, repoName, branch); // the branch now has the clone's work
            // Recorded only when the clone's commit is on the branch (or the branch is ahead of it): the start-up
            // fetch-back takes fetched_sha to mean that this commit needs nothing more (NothingNewInClones).
            recordFetched(sha);
            // What the branch gained is the Monitor's truth about the member's files.
            if (recordEvents && await RevAsync(repoPath, refName, ct) is { } after && after != before)
                await RecordFetchedAsync(member, repoPath, baseBranch, branch, before, after, deliverableId, ct);
            Logs.Diag.Debug("teams", $"{member.Qualified}: fetched {branch} at {sha[..Math.Min(12, sha.Length)]} into {repoPath}",
                ("team", member.Team), ("member", member.Qualified), ("branch", branch), ("sha", Short(sha)));
            NoteCloneState(member, repoPath, branch, landedBehind ? CloneBehind : CloneCurrent, sha, null);
            try
            {
                await UpdateSharedAtAsync(sharedPath, repoPath, baseBranch, ct);
            }
            catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
            {
                // The branch is in the team repository; only the members' copy of it is stale, until the next update.
                _log?.Invoke($"team {member.Team}: the shared view of {repoPath} was not updated: {e.Message}");
            }
            return new FetchResult(true, sha, null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Brings the Manager clone's base branch into the team repository when it is a fast-forward of the team
    /// repository's own (or the team has none yet): the fetched tip waits at the staging ref, then <see cref="LandBaseAsync"/>
    /// moves the branch. A clone that is behind or level changes nothing. A base that is not a fast-forward stays parked at
    /// the staging ref and the team's sync note says so, after "&lt;repository&gt;: " for an extra one
    /// (<paramref name="repoName"/>). A base that moved is written to the shared view. Returns an error text or null.
    /// </summary>
    private async Task<string?> FetchBaseAsync(MemberRef member, string repoPath, string baseBranch, string clonePath, string sharedPath,
        CancellationToken ct, string repoName = "")
    {
        var gitDir = Path.Combine(clonePath, ".git");
        if (CloneGitDirProblem(clonePath) is not null) return null; // the branch fetch-back reports it
        var gate = _teamLocks.GetOrAdd(member.TeamId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var refName = "refs/heads/" + baseBranch;
            var listed = await Git.FetchLocalAsync(repoPath, ["ls-remote", StrictUploadPack, "--", gitDir, refName], ct);
            if (listed.ExitCode != 0) return "could not read the clone's " + baseBranch + ": " + listed.Stderr;
            var sha = listed.Stdout.Split('\t', 2)[0].Trim();
            if (sha.Length == 0) return null;
            var current = await RevAsync(repoPath, refName, ct);
            if (current == sha)
            {
                // Level with the Manager's: no line about the base's parked tip holds any more.
                DropParkedLines(member.TeamId, repoName, baseBranch);
                return null;
            }
            var staging = FetchStagingPrefix + baseBranch;
            var fetched = await Git.FetchLocalAsync(repoPath,
                ["fetch", "-q", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules", StrictUploadPack, "--", gitDir, $"+{refName}:{staging}"], ct);
            if (fetched.ExitCode != 0) return "could not fetch the clone's " + baseBranch + ": " + fetched.Stderr;
            var (error, parked) = await LandBaseAsync(member, repoPath, baseBranch, sha, ct);
            if (error is null)
            {
                DropParkedLines(member.TeamId, repoName, baseBranch);
                // The branch fetch-back writes the shared view before the base moves, and not at all for an unchanged branch.
                if (await RevAsync(repoPath, refName, ct) != current)
                {
                    try
                    {
                        await UpdateSharedAtAsync(sharedPath, repoPath, baseBranch, ct);
                    }
                    catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
                    {
                        _log?.Invoke($"team {member.Team}: the shared view of {repoPath} was not updated: {e.Message}");
                    }
                }
                return null;
            }
            if (parked)
            {
                // The diverged base replaces any earlier line for the same base (its sha may differ); other parked texts are added once.
                var line = InRepo(repoName, error);
                if (IsBaseNotLandedLine(line, repoName, baseBranch)) SetBaseNotLanded(member.TeamId, repoName, baseBranch, line);
                else AddSyncNote(member.TeamId, line);
            }
            Logs.Diag.Warning("teams", $"{member.Qualified}: {InRepo(repoName, error)}", ("team", member.Team), ("member", member.Qualified), ("branch", baseBranch), ("repo", repoPath));
            return parked ? null : error;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Lands a fetched base tip (at the staging ref) on the base branch only as a fast-forward, a compare-and-swap
    /// update-ref. A clone that is behind leaves the branch alone. Not a fast-forward: nothing moves, and the work is
    /// parked at the staging ref (Parked true). Returns null, or why it did not land. The caller holds the team lock.
    /// </summary>
    private async Task<(string? Error, bool Parked)> LandBaseAsync(MemberRef member, string repoPath, string baseBranch, string sha, CancellationToken ct)
    {
        var refName = "refs/heads/" + baseBranch;
        var current = await RevAsync(repoPath, refName, ct);
        if (current == sha) return (null, false);
        if (current is not null && await IsAncestorAsync(repoPath, sha, current, ct)) return (null, false);
        if (current is not null && !await IsAncestorAsync(repoPath, current, sha, ct))
            return (BaseNotLandedText(baseBranch, current), true);
        var newCommits = await Git.RunAsync(repoPath, ct, "log", CommitAttribution.LogFormat, sha, "--not", "--branches", "--");
        if (CommitAttribution.ParseLog(newCommits) is { Count: > 0 } attributed)
            return (CommitAttribution.RefusalText(member.Name, baseBranch, attributed), false);
        if (current is not null && await CheckedOutAnywhereAsync(repoPath, baseBranch, ct) is { } where)
        {
            // Here the move is already known to be a fast-forward.
            var why = await FastForwardCheckedOutAsync(baseBranch, where, sha, $"the Manager's {baseBranch} is at {FetchStagingPrefix}{baseBranch}", ct);
            return (why, why is not null);
        }
        var update = await Git.TryRunAsync(repoPath, ["update-ref", "-m", "fetch back " + member.Qualified, refName, sha, current ?? ""], ct);
        return update.ExitCode == 0 ? (null, false)
            : ($"{baseBranch} moved while the Manager's was being brought in; it is at {FetchStagingPrefix}{baseBranch}", true);
    }

    /// <summary>Where a member's fetched branch lands first (refs/sandbox/fetch/&lt;branch&gt;): the host's, never in the bundle.</summary>
    public const string FetchStagingPrefix = "refs/sandbox/fetch/";

    /// <summary>
    /// Brings a fetched clone tip (<paramref name="sha"/>, at the staging ref) onto <paramref name="branch"/> in the host
    /// repository without ever moving the branch backwards: a new branch is created; a branch the tip contains is
    /// fast-forwarded; a branch that already contains the tip (the clone is behind, e.g. after a sync) is left alone;
    /// diverged ones are merged in the object database (merge-tree, commit-tree) when clean. Every move is a
    /// compare-and-swap update-ref. Returns null, or why the work could not be brought in (the branch is then unchanged
    /// and the work stays at the staging ref). Runs git only in the host repository; the caller holds the team lock.
    /// </summary>
    private async Task<(string? Error, bool Behind, IReadOnlyList<string>? Conflicts)> LandFetchedAsync(MemberRef member, string repoPath, string branch, string sha, CancellationToken ct)
    {
        var refName = "refs/heads/" + branch;
        var current = await RevAsync(repoPath, refName, ct);
        if (current == sha) return (null, false, null);
        var checkedOutIn = current is null ? null : await CheckedOutAnywhereAsync(repoPath, branch, ct);
        // No AI attribution in the work's new commits (those no branch of the host repository has yet): refused, never
        // stripped. The work stays at the staging ref, which is the host's only, so the commits are still the member's
        // unpushed own and it amends them itself.
        var newCommits = await Git.RunAsync(repoPath, ct, "log", CommitAttribution.LogFormat, sha, "--not", "--branches", "--");
        if (CommitAttribution.ParseLog(newCommits) is { Count: > 0 } attributed)
            return (CommitAttribution.RefusalText(member.Name, branch, attributed), false, null);
        string next;
        if (current is null || await IsAncestorAsync(repoPath, current, sha, ct)) next = sha;
        else if (await IsAncestorAsync(repoPath, sha, current, ct))
        {
            // At debug; the start-up summary counts it, and a line is written only when the clone's state changes.
            Logs.Diag.Debug("teams", $"{member.Qualified}: the clone's {branch} ({Short(sha)}) is behind the team repository's ({Short(current)}); left as it is",
                ("team", member.Team), ("member", member.Qualified), ("branch", branch), ("sha", Short(sha)), ("current", Short(current)));
            return (null, true, null);
        }
        else if (checkedOutIn is not null)
        {
            // A merge commit is never made under a checked-out branch: the work waits at the staging ref.
            return ($"{branch} is checked out in {checkedOutIn} and the move is not a fast-forward, so the app did not update it; the clone's work is at {FetchStagingPrefix}{branch}", false, null);
        }
        else
        {
            var (tree, files) = await MergeTreeAsync(repoPath, current, sha, ct);
            if (tree is null)
            {
                // A merge conflict is a warning (Fail writes it, status conflict); the work waits at the staging ref.
                return (ParkedNote(member.Name, branch, files), false, files);
            }
            next = await Git.RunAsync(repoPath, ct, "-c", "user.name=" + ManagedIdentityName, "-c", "user.email=" + ManagedIdentityEmail,
                "commit-tree", tree, "-p", current, "-p", sha, "-m", $"Merge {member.Name}'s {branch} into the synced {branch}");
        }
        if (checkedOutIn is not null)
            return (await FastForwardCheckedOutAsync(branch, checkedOutIn, next, $"the clone's work is at {FetchStagingPrefix}{branch}", ct), false, null);
        var update = await Git.TryRunAsync(repoPath, ["update-ref", "-m", "fetch back " + member.Qualified, refName, next, current ?? ""], ct);
        return (update.ExitCode == 0 ? null : $"{branch} moved while its work was being brought in; the clone's work is at {FetchStagingPrefix}{branch}", false, null);
    }

    private static string ParkedNote(string memberName, string branch, IReadOnlyList<string> files) =>
        $"{memberName}'s new work on {branch} does not merge cleanly with the synced {branch} (conflicts in: {string.Join(", ", files)}), "
        + $"so {branch} was left as it was. {memberName} must merge {branch} from the team bundle into its branch and resolve the conflicts.";

    /// <summary>
    /// The fetched clone work that is still parked because it conflicts with its branch (a staging ref its branch does
    /// not contain): one note each. Read-only, in the host repository.
    /// </summary>
    private async Task<IReadOnlyList<ParkedConflict>> ParkedNotesAsync(long teamId, string repoPath, CancellationToken ct)
    {
        var notes = new List<ParkedConflict>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT mc.branch, m.name FROM member_clones mc JOIN members m ON m.id = mc.member_id WHERE m.team_id = $t "
                + "UNION ALL SELECT x.branch, m.name FROM member_extra_clones x JOIN members m ON m.id = x.member_id WHERE m.team_id = $t;";
            cmd.Parameters.AddWithValue("$t", teamId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) names.TryAdd(r.GetString(0), r.GetString(1));
        }
        foreach (var line in (await Git.RunAsync(repoPath, ct, "for-each-ref", "--format=%(refname) %(objectname)", FetchStagingPrefix))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', 2);
            var branch = parts[0][FetchStagingPrefix.Length..];
            if (await RevAsync(repoPath, "refs/heads/" + branch, ct) is not { } tip || await IsAncestorAsync(repoPath, parts[1], tip, ct)) continue;
            if (await IsAncestorAsync(repoPath, tip, parts[1], ct)) continue; // a fast-forward the next fetch-back makes
            var (tree, files) = await MergeTreeAsync(repoPath, tip, parts[1], ct);
            if (tree is null)
            {
                var member = names.GetValueOrDefault(branch, branch);
                notes.Add(new ParkedConflict(branch, member, files, ParkedNote(member, branch, files)));
            }
        }
        return notes;
    }

    /// <summary>
    /// Moves a branch that is checked out in <paramref name="dir"/> to <paramref name="sha"/> with <c>merge --ff-only</c> in
    /// that worktree, only when it is clean (<c>git status --porcelain</c> shows nothing: staged, unstaged and untracked
    /// files count, ignored files do not) and the move is a fast-forward. Never resets, stashes or discards. Returns null
    /// when the branch moved (or already has the commit), else the note: it starts "&lt;branch&gt; is checked out in" and
    /// names the one action that clears it. Core cannot tell whether a run is going in that worktree.
    /// </summary>
    private async Task<string?> FastForwardCheckedOutAsync(string branch, string dir, string sha, string whereTheWorkIs, CancellationToken ct)
    {
        var head = await RevAsync(dir, "HEAD", ct);
        if (head == sha || (head is not null && await IsAncestorAsync(dir, sha, head, ct))) return null;
        if (head is null || !await IsAncestorAsync(dir, head, sha, ct))
            return $"{branch} is checked out in {dir} and the move is not a fast-forward, so the app did not update it; {whereTheWorkIs}. Merge it there by hand";
        var status = await Git.TryRunAsync(dir, ["status", "--porcelain"], ct);
        if (status.ExitCode != 0)
            return $"{branch} is checked out in {dir} and its state could not be read, so the app did not update it; {whereTheWorkIs}";
        var dirty = status.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.Length > 3).Select(l => l[3..]).ToList();
        if (dirty.Count > 0)
        {
            var shown = string.Join(", ", dirty.Take(5)) + (dirty.Count > 5 ? $", and {dirty.Count - 5} more" : "");
            return $"{branch} is checked out in {dir} with uncommitted changes ({shown}), so the app did not update it; commit or remove them there, then it moves on the next fetch-back; {whereTheWorkIs}";
        }
        var merged = await Git.TryRunAsync(dir, ["merge", "--ff-only", "--quiet", sha], ct);
        return merged.ExitCode == 0 ? null
            : $"{branch} is checked out in {dir} and the fast-forward failed ({merged.Stderr.Trim()}), so the app did not update it; {whereTheWorkIs}";
    }

    /// <summary>Where <paramref name="branch"/> is checked out in the host repository (its main or a linked worktree), or null.</summary>
    private async Task<string?> CheckedOutAnywhereAsync(string repoPath, string branch, CancellationToken ct)
    {
        var list = await Git.TryRunAsync(repoPath, ["worktree", "list", "--porcelain"], ct);
        string? dir = null;
        foreach (var line in list.Stdout.Split('\n'))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal)) dir = line[9..].Trim();
            else if (line.Trim() == "branch refs/heads/" + branch) return dir ?? repoPath;
        }
        return list.ExitCode == 0 ? null : (await CurrentBranchAsync(repoPath, ct) == branch ? repoPath : null);
    }

    /// <summary>
    /// Brings the team's shared view up to date with the team repository's branches (the caller holds the team lock).
    /// Both repositories are the host's own (the team repository was made or picked by the person; the shared view is
    /// never writable by a sandbox), so running git in them is safe.
    /// </summary>
    private Task UpdateSharedLockedAsync(string team, TeamRepo repo, CancellationToken ct) =>
        UpdateSharedAtAsync(SharedRepoPath(team), repo.Path, repo.BaseBranch, ct);

    /// <summary>
    /// Fetches the team repository's branches into the shared view, and rewrites its bundle only when a branch head
    /// moved, appeared or went, when the bundle's own heads are not the shared view's (behind, missing, or unreadable),
    /// or when the last update in this process did not finish: a bundle that matches is left as it is, so members
    /// reading it are not disturbed for nothing.
    /// </summary>
    internal async Task UpdateSharedAtAsync(string shared, string repoPath, string baseBranch, CancellationToken ct)
    {
        var key = SharedKey(shared);
        try
        {
            if (!Directory.Exists(Path.Combine(shared, "objects")))
            {
                Directory.CreateDirectory(shared);
                await Git.RunAsync(null, ct, "init", "-q", "--bare", "-b", baseBranch, shared);
            }
            var before = await SharedHeadsAsync(shared, ct);
            if (SharedFetchSeam is { } seam) await seam(shared, repoPath, ct);
            else await Git.FetchLocalOrThrowAsync(shared, ["fetch", "-q", "--no-tags", "--prune", "--no-write-fetch-head", "--no-recurse-submodules", "--",
                repoPath, "+refs/heads/*:refs/heads/*"], ct);
            var after = await SharedHeadsAsync(shared, ct);
            // The bundle on disk is compared too: that is what still tells, after a restart, that an update was cut off
            // between the fetch above and the bundle write (the stale flag lives only as long as this process).
            if (before != after || _staleShared.ContainsKey(key) || !await BundleMatchesAsync(shared, after, ct))
                await WriteSharedBundleAsync(shared, ct);
            _staleShared.TryRemove(key, out _);
        }
        catch
        {
            // Not finished: the next update rewrites the bundle, and no fetch-back is skipped until then.
            _staleShared[key] = 0;
            throw;
        }
    }

    /// <summary>
    /// Stands in for the fetch of the host repository's branches into a shared view (shared, host repository). For
    /// tests only: git's transport between two folders cannot start inside an agent's sandbox, a bundle can.
    /// </summary>
    internal Func<string, string, CancellationToken, Task>? SharedFetchSeam { get; set; }

    /// <summary>The shared view's branch heads, "ref sha" lines (empty when it has none).</summary>
    private async Task<string> SharedHeadsAsync(string shared, CancellationToken ct) =>
        await Git.RunAsync(shared, ct, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads/");

    /// <summary>
    /// Whether the shared view's bundle holds exactly <paramref name="heads"/> (its "ref sha" lines): no bundle when
    /// there are no heads, else one whose branch heads are the same and whose pack is whole. A bundle git cannot read,
    /// or one cut short or damaged after its header, counts as different.
    /// </summary>
    private async Task<bool> BundleMatchesAsync(string shared, string heads, CancellationToken ct)
    {
        var bundle = Path.Combine(shared, SharedBundleFile);
        if (!File.Exists(bundle)) return heads.Length == 0;
        if (heads.Length == 0) return false;
        var listed = await Git.TryRunAsync(shared, ["bundle", "list-heads", bundle], ct);
        return listed.ExitCode == 0 && BundleHeads(listed.Stdout) == SortedLines(heads) && await BundlePackIntactAsync(bundle, ct);
    }

    /// <summary>
    /// Whether a bundle's pack (after its header's empty line) starts with "PACK" and ends with the checksum of its own
    /// bytes, as every pack git writes does. git's list-heads and verify read only the header, so a file cut short
    /// inside its pack passes both. Reads the whole file; false when it cannot be read.
    /// </summary>
    internal static async Task<bool> BundlePackIntactAsync(string bundle, CancellationToken ct)
    {
        try
        {
            await using var s = new FileStream(bundle, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
            // The header: text lines up to an empty one (a capability line names a SHA-256 repository's format).
            var header = new StringBuilder();
            int b, previous = -1;
            while (true)
            {
                if (header.Length > MaxBundleHeader || (b = s.ReadByte()) < 0) return false;
                if (b == '\n' && previous == '\n') break;
                header.Append((char)b);
                previous = b;
            }
            var sha256 = header.ToString().Contains("@object-format=sha256", StringComparison.Ordinal);
            var hashLength = sha256 ? 32 : 20;
            var packLength = s.Length - s.Position;
            if (packLength < 12 + hashLength) return false;
            using var hash = IncrementalHash.CreateHash(sha256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
            var buffer = new byte[1 << 16];
            var left = packLength - hashLength;
            var first = true;
            while (left > 0)
            {
                var read = await s.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
                if (read <= 0) return false;
                if (first && (read < 4 || buffer[0] != 'P' || buffer[1] != 'A' || buffer[2] != 'C' || buffer[3] != 'K')) return false;
                first = false;
                hash.AppendData(buffer, 0, read);
                left -= read;
            }
            var trailer = new byte[hashLength];
            await s.ReadExactlyAsync(trailer, ct);
            return hash.GetHashAndReset().AsSpan().SequenceEqual(trailer);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The longest bundle header read before the file is taken as damaged (one line per branch).</summary>
    private const int MaxBundleHeader = 64 << 20;

    /// <summary>The branch heads of <c>git bundle list-heads</c> output ("sha ref" lines), as sorted "ref sha" lines.</summary>
    internal static string BundleHeads(string listHeads) =>
        SortedLines(string.Join('\n', listHeads.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2))
            .Where(parts => parts.Length == 2 && parts[1].StartsWith("refs/heads/", StringComparison.Ordinal))
            .Select(parts => parts[1] + " " + parts[0])));

    private static string SortedLines(string text) =>
        string.Join('\n', text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal));

    /// <summary>
    /// Shared views whose last update failed part way (the bundle may be behind their branches): the fast path within
    /// one process. Only the comparison of the bundle on disk with the shared view's heads survives a restart.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _staleShared = new(PathComparison == StringComparison.OrdinalIgnoreCase
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static string SharedKey(string shared) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(shared));

    /// <summary>
    /// The file members fetch from (&lt;shared view&gt;/team.bundle, every branch). Fetching from a repository path
    /// starts git-upload-pack through a shell, and on Windows Git's sh.exe cannot start in a ProcessContainer (microsoft/mxc
    /// #1061:"Could not read from remote repository"); reading a bundle needs no other process, on every OS.
    /// Written to a temporary file and moved into place, so a member never reads a half-written bundle.
    /// </summary>
    private async Task WriteSharedBundleAsync(string shared, CancellationToken ct)
    {
        var bundle = Path.Combine(shared, SharedBundleFile);
        var heads = await Git.RunAsync(shared, ct, "for-each-ref", "--format=%(refname)", "refs/heads/");
        if (string.IsNullOrWhiteSpace(heads))
        {
            // git refuses to write an empty bundle; no branch means nothing to fetch.
            File.Delete(bundle);
            return;
        }
        var temp = bundle + ".tmp";
        File.Delete(temp);
        await Git.RunAsync(shared, ct, "bundle", "create", "-q", temp, "--branches");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, bundle, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < BundleSwapAttempts)
            {
                // A member may be reading the old bundle right now. Windows will not replace an open file, and says so
                // with either a sharing violation (IOException) or "Access to the path is denied"
                // (UnauthorizedAccessException), depending on how the reader opened it.
                await Task.Delay(BundleSwapDelay, ct);
            }
        }
    }

    /// <summary>How often, and how far apart, the new bundle is moved over one a member is still reading.</summary>
    internal int BundleSwapAttempts = 20;
    internal TimeSpan BundleSwapDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>The bundle of every branch in the shared view, in the shared view's folder (so it is granted with it).</summary>
    public const string SharedBundleFile = "team.bundle";

    private FetchResult Failed(MemberRef member, string error)
    {
        UpdateClone(member.Id, "last_error = $e", ("$e", error));
        _log?.Invoke($"{member.Qualified}: {error}");
        return new FetchResult(false, null, error);
    }

    /// <summary>A clone's branch is level with (or ahead of) the host repository's, or behind it (left as it is).</summary>
    public const string CloneCurrent = "current", CloneBehind = "behind";

    /// <summary>The state each clone branch was last seen in (member id, host repository, branch), this process.</summary>
    private readonly ConcurrentDictionary<string, string> _cloneStates = new(StringComparer.Ordinal);

    /// <summary>The start-up fetch-back's counts while it runs (one summary line at its end), else null.</summary>
    private StartTally? _startTally;

    private sealed class StartTally
    {
        public int Fetched, Behind, Unchanged;
    }

    /// <summary>
    /// Records the state of a clone's branch after a fetch. During the start-up fetch-back it is only counted (the summary
    /// line says it); later a line is written when the state changes (behind, or level again), never for the same state.
    /// </summary>
    private void NoteCloneState(MemberRef member, string repoPath, string branch, string state, string sha, string? detail)
    {
        var key = $"{member.Id.ToString(CultureInfo.InvariantCulture)}|{repoPath}|{branch}";
        var before = _cloneStates.TryGetValue(key, out var b) ? b : null;
        _cloneStates[key] = state;
        if (Volatile.Read(ref _startTally) is { } tally)
        {
            Interlocked.Increment(ref tally.Fetched);
            if (state == CloneBehind) Interlocked.Increment(ref tally.Behind);
            return;
        }
        if (before == state || (before is null && state == CloneCurrent)) return;
        Logs.Diag.Info("teams", state == CloneBehind
                ? $"{member.Qualified}: the clone's {branch} is now behind the team repository's; left as it is"
                : $"{member.Qualified}: the clone's {branch} is level with the team repository's again",
            ("team", member.Team), ("member", member.Qualified), ("branch", branch), ("sha", Short(sha)), ("status", state), ("detail", detail));
    }

    /// <summary>How many groups of teams the start-up fetch-back works on at once.</summary>
    internal const int StartUpTeamsAtOnce = 4;

    /// <summary>
    /// Members the start-up fetch-back left out because their team is archived (it runs nothing). Each is checked and
    /// fetched back before its next run (<see cref="FetchBackHeldAsync"/>).
    /// </summary>
    private readonly ConcurrentDictionary<long, byte> _heldAtStart = new();

    /// <summary>
    /// At start-up: checks every clone and fetches back the ones with something new, so work of runs the last process
    /// left open is visible. Writes one summary line ("fetched 23 clones, 7 behind"); each clone's own lines are at debug.
    ///
    /// <para>Members of archived teams are left out and held for <see cref="FetchBackHeldAsync"/>. Every other clone
    /// gets the git check; its branch is fetched only when the clone's ref files show a commit other than the one
    /// last brought in (<see cref="NothingNewInClones"/>). Teams are worked on <see cref="StartUpTeamsAtOnce"/> at a
    /// time, a team's members one after the other; teams that share a host repository are never worked on at once.</para>
    /// </summary>
    public async Task FetchBackAllAsync(IEnumerable<MemberRef> members, CancellationToken ct = default)
    {
        var tally = new StartTally();
        Volatile.Write(ref _startTally, tally);
        // A restart the last process left open is finished in the background, from the commits its manifest recorded; the
        // start never waits for it (it may need origin), and a member it concerns is skipped below until it is done.
        RetryRestartsInBackground(null);
        try
        {
            var archived = ArchivedTeams();
            var active = new List<MemberRef>();
            foreach (var member in members)
            {
                if (archived.Contains(member.TeamId)) _heldAtStart[member.Id] = 0;
                else active.Add(member);
            }
            await Parallel.ForEachAsync(StartUpGroups(active), new ParallelOptions { MaxDegreeOfParallelism = StartUpTeamsAtOnce, CancellationToken = ct },
                async (group, groupCt) =>
                {
                    await FetchBackEachAsync(group, tally, groupCt);
                    await RefreshSharedViewsAtStartAsync(group, groupCt);
                });
        }
        finally
        {
            Volatile.Write(ref _startTally, null);
            var text = $"start-up fetch-back: fetched {tally.Fetched} clone{(tally.Fetched == 1 ? "" : "s")}, {tally.Behind} behind";
            if (tally.Unchanged > 0) text += $", {tally.Unchanged} unchanged";
            Logs.Diag.Info("teams", text, ("fetched", tally.Fetched), ("behind", tally.Behind), ("unchanged", tally.Unchanged));
        }
    }

    private async Task FetchBackEachAsync(IEnumerable<MemberRef> members, StartTally? tally, CancellationToken ct)
    {
        foreach (var member in members)
        {
            if (Row(member.Id) is null) continue;
            // A member whose restart is not finished is left to the recovery: its clone is moved, or about to be made.
            if (UnfinishedRestartReason(member.TeamId, member.Name) is { } open)
            {
                _log?.Invoke($"{member.Qualified}: start-up fetch-back skipped: {open}");
                continue;
            }
            try
            {
                await CheckAndScrubAsync(member, ct);
                // After the check (it removes what would make the clone unreadable), and only at start-up: a run's
                // own fetch-back always asks git.
                if (tally is not null && NothingNewInClones(member))
                {
                    Interlocked.Increment(ref tally.Unchanged);
                    Logs.Diag.Debug("teams", $"{member.Qualified}: nothing new in the clone since its last fetch-back",
                        ("team", member.Team), ("member", member.Qualified));
                    continue;
                }
                await FetchBackAsync(member, ct);
            }
            catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
            {
                _log?.Invoke($"{member.Qualified}: start-up fetch-back failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// The start-up fetch-back's last step for a group of teams: each team's shared views (the main repository's, and
    /// each writable extra's) are brought level with their host repositories once, even when every clone was left
    /// alone as unchanged. A previous process may have died after a fetch-back recorded its commit and before the
    /// shared view or its bundle was written; nothing in memory remembers that, so the views and bundles on disk are
    /// compared. A view whose heads are its host repository's and whose bundle holds them costs only those reads; any
    /// other is updated. Under each team's lock; a failure is logged, never thrown. A view never made is left alone.
    /// </summary>
    private async Task RefreshSharedViewsAtStartAsync(IEnumerable<MemberRef> members, CancellationToken ct)
    {
        foreach (var (teamId, team) in members.Select(m => (m.TeamId, m.Team)).Distinct())
        {
            if (RepoOf(teamId) is not { } repo) continue;
            var views = new List<(string Shared, string RepoPath, string BaseBranch)> { (SharedRepoPath(team), repo.Path, repo.BaseBranch) };
            views.AddRange(ExtrasOf(teamId).Where(e => e.Writable).Select(e => (ExtraSharedPath(team, e.Name), e.Path, e.BaseBranch)));
            var gate = _teamLocks.GetOrAdd(teamId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                foreach (var (shared, repoPath, baseBranch) in views)
                {
                    if (!Directory.Exists(Path.Combine(shared, "objects")) || !Directory.Exists(repoPath)) continue;
                    try
                    {
                        var heads = await SharedHeadsAsync(repoPath, ct);
                        if (heads == await SharedHeadsAsync(shared, ct) && await BundleMatchesAsync(shared, heads, ct)) continue;
                        await UpdateSharedAtAsync(shared, repoPath, baseBranch, ct);
                        Logs.Diag.Info("teams", $"team {team}: the shared view of {repoPath} was behind it at start-up and is brought up to date",
                            ("team", team), ("repo", repoPath));
                    }
                    catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
                    {
                        Logs.Diag.Warning("teams", $"team {team}: the shared view of {repoPath} was not updated at start-up: {e.Message}",
                            ("team", team), ("repo", repoPath));
                        _log?.Invoke($"team {team}: the shared view of {repoPath} was not updated at start-up: {e.Message}");
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// Before a run of a member the start-up fetch-back left out (its team is archived at start-up): the git check and the
    /// fetch-back it did not get, so no run starts in a clone that is unchecked or holds work the team repository lacks.
    /// Does nothing for any other member. A failure is logged, as at start-up, and the member stays held when the
    /// call is cancelled.
    /// </summary>
    public async Task FetchBackHeldAsync(MemberRef member, CancellationToken ct = default)
    {
        if (!_heldAtStart.ContainsKey(member.Id)) return;
        await FetchBackEachAsync([member], null, ct);
        _heldAtStart.TryRemove(member.Id, out _);
    }

    private HashSet<long> ArchivedTeams()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM teams WHERE archived_at IS NOT NULL;";
        using var r = cmd.ExecuteReader();
        var set = new HashSet<long>();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }

    /// <summary>
    /// The members in groups that may be worked on at once: one group per team, and teams whose host repositories
    /// (the team's own, or a writable extra) are the same folder are in one group, so no two groups run git in the
    /// same host repository. Members keep their order within a group.
    /// </summary>
    internal List<List<MemberRef>> StartUpGroups(IReadOnlyList<MemberRef> members)
    {
        var comparer = PathComparison == StringComparison.OrdinalIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var groups = new List<(HashSet<string> Paths, HashSet<long> Teams)>();
        foreach (var teamId in members.Select(m => m.TeamId).Distinct())
        {
            var paths = new HashSet<string>(comparer);
            if (RepoOf(teamId) is { } repo) paths.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo.Path)));
            foreach (var extra in ExtrasOf(teamId).Where(e => e.Writable)) paths.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(extra.Path)));
            var teams = new HashSet<long> { teamId };
            foreach (var other in groups.Where(g => g.Paths.Overlaps(paths)).ToList())
            {
                groups.Remove(other);
                paths.UnionWith(other.Paths);
                teams.UnionWith(other.Teams);
            }
            groups.Add((paths, teams));
        }
        return [.. groups.Select(g => members.Where(m => g.Teams.Contains(m.TeamId)).ToList())];
    }

    /// <summary>
    /// Whether every clone of the member (its own, and its clones of the team's writable extras) has its branch at the
    /// commit the last fetch-back brought in, with no error left from it. Reads the clones' ref files; runs no git.
    /// False whenever that cannot be told for certain, and the caller then asks git.
    /// </summary>
    private bool NothingNewInClones(MemberRef member)
    {
        if (RepoOf(member.TeamId) is not { } repo || Row(member.Id) is not { } row) return false;
        var checkout = CheckoutOf(member, repo);
        if (!AtFetched(checkout.ClonePath, checkout.Branch, row.FetchedSha, row.LastError)) return false;
        foreach (var extra in ExtrasOf(member.TeamId).Where(e => e.Writable))
        {
            if (ExtraRow(member.Id, extra.Name) is not { } x) continue;
            if (!AtFetched(x.Path, x.Branch, x.FetchedSha, x.LastError)) return false;
        }
        return true;

        static bool AtFetched(string clonePath, string branch, string? fetchedSha, string? lastError) =>
            AtFetchedSha(CloneBranchTip(clonePath, branch), fetchedSha, lastError);
    }

    /// <summary>
    /// Whether a clone's branch tip is the commit the last fetch-back brought in, with no error left from it: the rule
    /// both the start-up check and every fetch-back use to leave an unchanged clone alone.
    /// </summary>
    private static bool AtFetchedSha(string? tip, string? fetchedSha, string? lastError) =>
        fetchedSha is not null && lastError is null && string.Equals(tip, fetchedSha, StringComparison.Ordinal);

    /// <summary>
    /// The commit a clone's branch is at, read from the clone's own ref files (the loose ref, else packed-refs), or
    /// null when it cannot be read with certainty: a .git the host must not read (<see cref="CloneGitDirProblem"/>),
    /// the reftable format, a link anywhere on the way to the ref, a symbolic ref, or anything that is not one full
    /// commit id. The host only reads these files; it never runs git in the clone.
    /// </summary>
    internal static string? CloneBranchTip(string clonePath, string branch)
    {
        try
        {
            if (CloneGitDirProblem(clonePath) is not null) return null;
            var gitDir = Path.Combine(clonePath, ".git");
            if (Path.Exists(Path.Combine(gitDir, "reftable"))) return null;
            var path = Path.Combine(gitDir, "refs");
            foreach (var part in ("heads/" + branch).Split('/'))
            {
                if (part.Length == 0 || part is "." or "..") return null;
                path = Path.Combine(path, part);
                if (IsLink(new FileInfo(path)) || IsLink(new DirectoryInfo(path))) return null;
            }
            if (Directory.Exists(path)) return null;
            if (File.Exists(path))
            {
                if (new FileInfo(path).Length > 100) return null;
                var loose = File.ReadAllText(path).Trim();
                return IsCommitId(loose) ? loose : null;
            }
            var packed = Path.Combine(gitDir, "packed-refs");
            if (IsLink(new FileInfo(packed)) || !File.Exists(packed)) return null;
            var wanted = " refs/heads/" + branch;
            foreach (var line in File.ReadLines(packed))
            {
                if (!line.EndsWith(wanted, StringComparison.Ordinal)) continue;
                var id = line[..^wanted.Length];
                return IsCommitId(id) ? id : null;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>A full object id as git writes it: 40 (SHA-1) or 64 (SHA-256) lower-case hex digits.</summary>
    private static bool IsCommitId(string text) =>
        text.Length is 40 or 64 && text.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    // ------------------------------------------------------------------ publishing

    /// <summary>The branches the app never pushes: a push is not a merge.</summary>
    public static readonly IReadOnlySet<string> NeverPublished = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "main", "master", "HEAD" };

    public PersonGitPush Pusher { get; init; } = new();

    /// <summary>
    /// Pushes every branch of the member's team repository that origin does not have yet: members' branches and the
    /// team branch, never main/master, and the base branch only of a repository set to never open pull requests (the main
    /// one and each writable extra by its own setting). A member branch origin has behind the team's copy (its commits
    /// reached origin through another branch, a merge into main) is fast-forwarded too. Called after each run's fetch-back (and so after the
    /// Manager's run in which it declared the deliverable complete). The team's own branches that add nothing to origin's
    /// base branch any more (their work is merged) are not pushed, and are deleted on origin
    /// (<see cref="DeleteMergedOnOriginLockedAsync"/>). Never forced; a refused branch does not stop the
    /// others; the first transport failure stops the push and names what did not go. Never throws for git: a failed
    /// push is reported, never the run's failure (a transport problem, not an agent fault).
    /// </summary>
    public async Task<TeamPublishReport> PublishAsync(MemberRef member, CancellationToken ct = default, long? deliverableId = null)
    {
        var repo = RepoOf(member.TeamId);
        if (repo is null || !Directory.Exists(repo.Path)) return TeamPublishReport.None;
        if (!PushesToOrigin(member.TeamId)) return TeamPublishReport.None; // the person turned pushing off for this team
        var report = await PublishRepoAsync(member, repo.Path, repo.BaseBranch, ct, publishBase: NoPullRequests(member.TeamId, null));
        // What reached origin is a Monitor code event (the primary repository's branches).
        if (report.Result is TeamPublishResult.Published or TeamPublishResult.Rejected or TeamPublishResult.PushFailed)
            await RecordPushedAsync(member, repo.Path, report.Result == TeamPublishResult.Published ? report.Branches : report.Published ?? [], deliverableId, ct);
        // The team's other writable repositories are pushed the same way, each by its own setting; their outcome is
        // folded into the report.
        foreach (var extra in ExtrasOf(member.TeamId).Where(e => e.Writable && Directory.Exists(e.Path)))
            report = TeamPublishReport.Combine(report, extra.Name,
                await PublishRepoAsync(member, extra.Path, extra.BaseBranch, ct, publishBase: NoPullRequests(member.TeamId, extra.Name)));
        return report;
    }

    /// <param name="publishBase">
    /// True only for a repository set to never open pull requests: its base branch is then pushed too, when origin's copy
    /// is an ancestor of it (a fast-forward; never forced), since nothing else would carry the merged work to origin.
    /// </param>
    private async Task<TeamPublishReport> PublishRepoAsync(MemberRef member, string repoPath, string baseBranch, CancellationToken ct, bool publishBase = false)
    {
        var repo = (Path: repoPath, BaseBranch: baseBranch);
        var gate = _teamLocks.GetOrAdd(member.TeamId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var origin = await Git.TryRunAsync(repo.Path, ["config", "--get", "remote.origin.url"], ct);
            if (origin.ExitCode != 0 || origin.Stdout.Length == 0) return TeamPublishReport.None;

            var branches = (await Git.RunAsync(repo.Path, ct, "for-each-ref", "--format=%(refname:short)", "refs/heads/"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(b => (!NeverPublished.Contains(b) && !string.Equals(b, repo.BaseBranch, StringComparison.Ordinal))
                    || (publishBase && string.Equals(b, repo.BaseBranch, StringComparison.Ordinal)))
                // A branch whose restart is not finished is not pushed: origin may still be at the old commits, and a push
                // of the team's copy (still the old commits) is a plain fast-forward that would put them back.
                .Where(b => UnfinishedRestartOfBranch(member.TeamId, b) is null)
                .ToList();
            var unpublished = new List<string>();
            foreach (var branch in branches)
            {
                if (publishBase && string.Equals(branch, repo.BaseBranch, StringComparison.Ordinal))
                {
                    // Only a fast-forward of origin's copy (or a base origin lacks); anything else is the person's.
                    // While the Manager clone's base waits at the staging ref, diverged from this one, nothing is pushed for it.
                    if (await BaseNotLandedLineAsync(repo.Path, branch, ct) is not null) continue;
                    var local = await RevAsync(repo.Path, "refs/heads/" + branch, ct);
                    var remote = await RevAsync(repo.Path, "refs/remotes/origin/" + branch, ct);
                    if (local is not null && local != remote && (remote is null || await IsAncestorAsync(repo.Path, remote, local, ct)))
                        unpublished.Add(branch);
                    continue;
                }
                // A local question first: commits on the branch that no remote-tracking ref has.
                var ahead = await Git.TryRunAsync(repo.Path, ["rev-list", "--count", "refs/heads/" + branch, "--not", "--remotes=origin"], ct);
                var isAhead = ahead.ExitCode != 0 || ahead.Stdout != "0";
                // The team branch is also compared with origin's copy: a fast-forward to a member's tip adds no commit,
                // yet origin's team branch has not moved. So is a member branch: one moved to members/<team>/<name>
                // holds only commits origin has on the old name, yet origin does not have the new one.
                if (!isAhead && (branch.StartsWith(TeamBranchPrefix, StringComparison.Ordinal) || branch.StartsWith(BranchPrefix, StringComparison.Ordinal)))
                {
                    var local = await Git.TryRunAsync(repo.Path, ["rev-parse", "refs/heads/" + branch], ct);
                    var remote = await Git.TryRunAsync(repo.Path, ["rev-parse", "--verify", "-q", "refs/remotes/origin/" + branch], ct);
                    // A member branch when origin lacks it, or when origin's copy is behind the team's: a fast-forward,
                    // never forced. One origin has at a commit the team's copy does not contain is not ours to move (Realign).
                    isAhead = remote.ExitCode != 0 || (remote.Stdout != local.Stdout && (branch.StartsWith(TeamBranchPrefix, StringComparison.Ordinal)
                        || (await Git.TryRunAsync(repo.Path, ["merge-base", "--is-ancestor", remote.Stdout, local.Stdout], ct)).ExitCode == 0));
                    // ...unless the branch is only a point of origin's base branch (no work of the team on it):
                    // a branch on origin that says nothing.
                    if (isAhead && remote.ExitCode != 0
                        && (await Git.TryRunAsync(repo.Path, ["merge-base", "--is-ancestor", "refs/heads/" + branch, "refs/remotes/origin/" + repo.BaseBranch], ct)).ExitCode == 0)
                        isAhead = false;
                }
                // The team's own branch whose work is all in origin's base (merged, or only the app's sync merges on top)
                // says nothing on origin: it is not pushed, and its copy there is deleted below.
                if (isAhead && IsTeamsOwnBranch(member.Team, branch)
                    && await RevAsync(repo.Path, "refs/remotes/origin/" + repo.BaseBranch, ct) is { } originBase
                    && await RevAsync(repo.Path, "refs/heads/" + branch, ct) is { } tip
                    && await AddsNothingToAsync(repo.Path, tip, originBase, ct))
                    isAhead = false;
                if (isAhead) unpublished.Add(branch);
            }
            await DeleteMergedOnOriginLockedAsync(member.TeamId, member.Team, repo.Path, repo.BaseBranch, ct);
            if (unpublished.Count == 0) return TeamPublishReport.Nothing;

            var published = new List<string>();
            var rejected = new List<string>();
            var refusals = new List<(string? Branch, string Why)>(); // one per refused branch
            for (var i = 0; i < unpublished.Count; i++)
            {
                // Origin has a branch at one of this one's parent paths (members/<team> for members/<team>/<name>):
                // not pushed, said plainly, never git's "cannot lock ref".
                var blockers = (await BlockersOnOriginAsync(repo.Path, unpublished[i], ct)).ToList();
                // A branch on origin is never deleted here, not even a member's own old branch that its new one is under
                // (members/docs for members/docs/docs): a name alone does not prove whose it is. The push waits, and the
                // person deletes it in the Git dialog (plan, then confirm).
                if (blockers.FirstOrDefault() is { } blocker)
                {
                    rejected.Add(unpublished[i]);
                    var held = OldBranchUser(RepoUsers(repo.Path), blocker);
                    refusals.Add((null, $"{unpublished[i]} was not pushed: origin has a branch {blocker}, and git cannot keep a branch and branches under its name at once. "
                        + (held is null
                            ? $"Delete {blocker} on origin in the Git dialog (Fetch first so it is listed); {unpublished[i]} is pushed at the next run's end."
                            : $"It is the old branch of {Holder(held, member.TeamId)}, who is still on it: it moves to {BranchFor(held.Team, held.Member)} "
                              + "at that member's next start, and can be deleted on origin in the Git dialog after that.")));
                    continue;
                }
                var run = await Pusher.PushAsync(repo.Path, unpublished[i], ct);
                var output = PersonGitPush.Redact(string.Join('\n', run.Stderr, run.Stdout).Trim());
                if (run.ExitCode == 0)
                {
                    published.Add(unpublished[i]);
                    continue;
                }
                if (PersonGitPush.IsRefused(output))
                {
                    rejected.Add(unpublished[i]);
                    refusals.Add((unpublished[i], PushRefusal.WhyOf(output)));
                    continue;
                }
                // which branch, git's exit code and the remote (its URL redacted).
                Logs.Diag.Warning("teams", $"team {member.Team}: push of {unpublished[i]} to origin failed (exit {run.ExitCode}): {output}",
                    ("team", member.Team), ("branch", unpublished[i]), ("status", run.ExitCode), ("remote", PersonGitPush.Redact(origin.Stdout)),
                    ("repo", repo.Path));
                var failure = PushRefusal.OneLine(output, 600);
                return new TeamPublishReport(TeamPublishResult.PushFailed, [.. rejected, .. unpublished.Skip(i)],
                    refusals.Count == 0 ? failure : $"{failure}; {PushRefusal.ReasonOf(refusals)}", published);
            }
            // One line per publish (every branch it pushed), at debug: the Monitor and the Manager's notice say it too.
            if (published.Count > 0)
                Logs.Diag.Debug("teams", $"team {member.Team}: pushed {string.Join(", ", published)} to origin",
                    ("team", member.Team), ("member", member.Qualified), ("repo", repo.Path));
            return rejected.Count > 0
                ? new TeamPublishReport(TeamPublishResult.Rejected, rejected, PushRefusal.ReasonOf(refusals), published)
                : new TeamPublishReport(TeamPublishResult.Published, published);
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            return new TeamPublishReport(TeamPublishResult.PushFailed, [], PersonGitPush.Redact(ex.Message));
        }
        finally
        {
            gate.Release();
        }
    }

    // ------------------------------------------------------------------ store

    public sealed record CloneRow(string Path, string Branch, string? FetchedSha, string? LastError, string? LastCheck);

    public CloneRow? Row(long memberId)
    {
        using var c = Open();
        using var cmd = c.Command("SELECT path, branch, fetched_sha, last_error, last_check FROM member_clones WHERE member_id = $m;", ("$m", memberId));
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new CloneRow(WholeClonePath(c, memberId, r.GetString(0)), r.GetString(1), r.StringOrNull(2), r.StringOrNull(3), r.StringOrNull(4))
            : null;
    }

    private void Insert(long teamId, string path, bool managed, string baseBranch)
    {
        using var c = Open();
        c.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, $p, $m, $b, $c);",
            ("$t", teamId), ("$p", managed ? StoredRepoPath(c, teamId, path) : path), ("$m", managed ? 1 : 0), ("$b", baseBranch), ("$c", Now()));
    }

    private void InsertClone(long memberId, string path, string branch)
    {
        using var c = Open();
        c.Exec("INSERT OR REPLACE INTO member_clones (member_id, path, branch, created_at) VALUES ($m, $p, $b, $c);",
            ("$m", memberId), ("$p", StoredClonePath(c, memberId, path)), ("$b", branch), ("$c", Now()));
    }

    private void UpdateClone(long memberId, string set, params (string, object?)[] args) =>
        Exec($"UPDATE member_clones SET {set} WHERE member_id = $member;", [.. args, ("$member", memberId)]);

    private void Exec(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open();
        c.Exec(sql, args);
    }

    private SqliteConnection Open()
    {
        var c = Storage.Db.Open(_connectionString);
        return c;
    }

    private string Now() => _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Deletes a file an agent may have marked read-only: Windows refuses to delete a read-only file
    /// (UnauthorizedAccessException), which would leave a credential file in place and fail the run's fetch-back.
    /// </summary>
    private static void DeleteFile(string file)
    {
        ClearReadOnly(file);
        File.Delete(file);
    }

    /// <summary>
    /// Takes ReadOnly off <paramref name="file"/> when it is set; a link (one whose kind or reparse tag cannot be read
    /// included) is left as it is, so its target is never changed. A cloud or deduplicated file is a plain file.
    /// </summary>
    internal static void ClearReadOnly(string file)
    {
        var info = new FileInfo(file);
        if (info.Exists && !Ops.PathLinks.IsLink(file) && info.Attributes.HasFlag(FileAttributes.ReadOnly))
            info.Attributes &= ~FileAttributes.ReadOnly;
    }

    private static void CreatePrivate(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return;
        }
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}

/// <summary>Just enough of git's config syntax to list sections and their keys (for the post-run check).</summary>
public static class GitConfigText
{
    public sealed record Section(string Name, string? Subsection, IReadOnlyList<KeyValuePair<string, string>> Keys);

    public static IReadOnlyList<Section> Sections(string text)
    {
        var result = new List<Section>();
        string? name = null, sub = null;
        List<KeyValuePair<string, string>> keys = [];
        void Flush()
        {
            if (name is not null) result.Add(new Section(name, sub, keys));
        }
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[')
            {
                Flush();
                keys = [];
                var end = line.IndexOf(']');
                var header = (end < 0 ? line[1..] : line[1..end]).Trim();
                var quote = header.IndexOf('"');
                if (quote >= 0)
                {
                    name = header[..quote].Trim();
                    sub = header[(quote + 1)..].TrimEnd('"').Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
                }
                else
                {
                    var dot = header.IndexOf('.');
                    (name, sub) = dot < 0 ? (header, null) : (header[..dot], header[(dot + 1)..]);
                }
                // A key may follow the header on the same line: "[remote "x"] url = ...".
                if (end >= 0 && end + 1 < line.Length) AddKey(line[(end + 1)..]);
                continue;
            }
            AddKey(line);
        }
        Flush();
        return result;

        void AddKey(string line)
        {
            line = line.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') return;
            var eq = line.IndexOf('=');
            keys.Add(eq < 0 ? new(line, "true") : new(line[..eq].Trim(), line[(eq + 1)..].Trim().Trim('"')));
        }
    }
}
