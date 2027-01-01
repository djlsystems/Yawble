using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Ops;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>A repository of a team that goes in the package as a git bundle.</summary>
/// <param name="Name">Its name in the package ("repo" for the team's own).</param>
/// <param name="Role">"team" (the team's repository) or "extra".</param>
/// <param name="Path">Where it is on this computer.</param>
public sealed record PackageRepo(string Name, string Role, string Path);

/// <summary>What bundling a repository found.</summary>
/// <param name="Heads">Each branch and the commit it is at.</param>
/// <param name="RemoteUrl">The address of its remote, or null.</param>
public sealed record RepoBundleInfo(IReadOnlyDictionary<string, string> Heads, string? RemoteUrl);

/// <summary>The part of a team package that runs git. Tests give it a fake.</summary>
public interface ITeamRepoBundler
{
    /// <summary>Writes every branch of the repository at <paramref name="repoPath"/> to <paramref name="bundleFile"/>.</summary>
    RepoBundleInfo Bundle(string repoPath, string bundleFile);

    /// <summary>
    /// Makes the repository at <paramref name="destPath"/> from the bundle. When the team's branch part changed
    /// (<paramref name="fromPart"/> to <paramref name="toPart"/>), its team and member branches are renamed to the new part.
    /// </summary>
    void Restore(string bundleFile, string destPath, string? fromPart, string? toPart);

    /// <summary>
    /// <see cref="Bundle(string, string)"/> for the repository called <paramref name="repoName"/>: it stops at once when
    /// <paramref name="ct"/> is cancelled, and a step that stalls fails naming the repository. A bundler that does not know
    /// either ignores them.
    /// </summary>
    RepoBundleInfo Bundle(string repoPath, string bundleFile, string repoName, CancellationToken ct) => Bundle(repoPath, bundleFile);

    /// <summary><see cref="Restore(string, string, string?, string?)"/> for the repository called <paramref name="repoName"/>, with the same cancel and stall rules as the bundle.</summary>
    void Restore(string bundleFile, string destPath, string? fromPart, string? toPart, string repoName, CancellationToken ct) => Restore(bundleFile, destPath, fromPart, toPart);

    /// <summary>
    /// <see cref="Bundle(string, string, string, CancellationToken)"/> that also tells <paramref name="percent"/> git's own percent of
    /// writing the bundle (0 to 100) as it prints it. A bundler that has no such percent never calls it.
    /// </summary>
    RepoBundleInfo Bundle(string repoPath, string bundleFile, string repoName, CancellationToken ct, Action<int>? percent) => Bundle(repoPath, bundleFile, repoName, ct);

    /// <summary>
    /// Sets the restored repository's <c>origin</c> to <paramref name="url"/> (already cleaned by <see cref="RepoAddress.Clean"/>); nothing is
    /// fetched or sent. A bundler that makes no real repository does nothing.
    /// </summary>
    void SetOrigin(string repoPath, string url, string repoName, CancellationToken ct) { }
}

/// <summary>What the package carries from this computer: the folders to read and the repositories to bundle.</summary>
/// <param name="TeamRoot">The team's folder (its documents and its members' homes).</param>
/// <param name="TranscriptsRoot">The team's folder of run transcripts, or null.</param>
/// <param name="Repos">The repositories to bundle.</param>
/// <param name="ScriptsRoot">The folder that holds a folder per script (its key), or null.</param>
/// <param name="ScriptVersions">Reads a script's saved version; null: no saved version can be read, so every script is carried as never saved.</param>
/// <param name="BacklogRoot">The folder that holds a folder per backlog item (its label) with the item's files, or null.</param>
public sealed record ExportSource(string TeamRoot, string? TranscriptsRoot, IReadOnlyList<PackageRepo> Repos, string? ScriptsRoot = null,
    IScriptVersionReader? ScriptVersions = null, string? BacklogRoot = null);

/// <summary>Reads the files of a script's saved version for an export. Tests give a fake.</summary>
public interface IScriptVersionReader
{
    /// <summary>
    /// Writes the files of the saved version <paramref name="commit"/> of the script in <paramref name="folder"/> (relative to
    /// <paramref name="scriptsRoot"/>) into <paramref name="to"/>. False when that version cannot be read; then nothing is relied on.
    /// </summary>
    bool TryExport(string scriptsRoot, string key, string folder, string commit, string to, CancellationToken ct);
}

/// <summary>Reads a saved version with git (the script folder's own repository), as the app exports a version.</summary>
public sealed class GitScriptVersionReader(string appRoot) : IScriptVersionReader
{
    private readonly HostGit _git = new(System.IO.Path.Combine(appRoot, "data", "git", "empty.gitconfig"));

    /// <inheritdoc />
    public bool TryExport(string scriptsRoot, string key, string folder, string commit, string to, CancellationToken ct)
    {
        try
        {
            var folders = new Scripts.ScriptFolders(scriptsRoot, _git) { Elsewhere = _ => folder };
            if (!folders.Exists(key)) return false;
            folders.ExportAsync(key, commit, to, ct).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>Where an export or an import is: <paramref name="Op"/> export or import, <paramref name="Step"/> a short step name, 0 to 100 percent; Step done, failed or cancelled ends it.</summary>
public sealed record PackageProgress(string Op, string Step, int Percent);

/// <summary>What one rule left out of a package: how many files and how many bytes.</summary>
public sealed record LeftOutRule(string Rule, long Count, long Bytes);

/// <summary>What an export would hold: its size, its files and what each rule leaves out.</summary>
public sealed record ExportEstimate(long Bytes, long Files, IReadOnlyList<LeftOutRule> LeftOut);
/// <summary>
/// What a running export tells the caller beyond its percent: the step in the contract's words (database, documents, homes,
/// transcripts, repository, zipping), the repository being bundled, and the bytes added to the package (counted as they are written).
/// </summary>
public sealed class PackageHooks
{
    /// <summary>A new step began; the detail is the repository's name for "repository", else null.</summary>
    public Action<string, string?>? Step { get; init; }

    /// <summary>This many more bytes went into the package.</summary>
    public Action<long>? Bytes { get; init; }

    /// <summary>Git's own percent (0 to 100) of writing the current repository's bundle.</summary>
    public Action<int>? StepPercent { get; init; }
}

/// <summary>What an export wrote.</summary>
public sealed record ExportResult(string Path, long Bytes, string TeamKey, string TeamName, int Tables, int Files, int Repos)
{
    /// <summary>The names of the Connections and integrations whose settings the package holds (<see cref="ExportOptions.WithSetup"/>); empty for every other export.</summary>
    public IReadOnlyList<string> Settings { get; init; } = [];

    /// <summary>The number of the last message of the log when the package's messages were read: a later one is not in the package.</summary>
    public long PackedSeq { get; init; }
}

/// <summary>
/// Export team: one file (a zip) holding a team's rows, its documents and homes, its transcripts and one git bundle per
/// repository, with a manifest written last that names the team by its uid and holds the hash of every other entry.
/// Nothing in it is a secret value: the team's variables are listed by name only, and a file that looks like a sign-in
/// is left out.
/// </summary>
public static class TeamPackage
{
    /// <summary>The extension of a package.</summary>
    public const string Extension = ".yawble-team";

    /// <summary>The manifest's "format".</summary>
    public const string Format = "yawble-team-export";

    /// <summary>The version of the zip's layout (the schema is the migration list).</summary>
    public const int FormatVersion = 1;

    internal const string ManifestEntry = "manifest.json";

    /// <summary>The bytes of the random <c>nonce</c> each manifest carries.</summary>
    internal const int NonceBytes = 16;

    /// <summary>The zip entry that holds the sealed secrets (<see cref="SecretSeal"/>, passphrase form); the manifest lists them by name.</summary>
    public const string SecretsEntry = "secrets.sealed";

    /// <summary>The name a package is suggested to be saved as: <c>KEY-name-date.yawble-team</c>.</summary>
    public static string SuggestedFileName(string key, string teamName, DateTimeOffset now, TimeProvider? clock = null)
    {
        var bad = Path.GetInvalidFileNameChars();
        var name = new string(teamName.Select(ch => bad.Contains(ch) ? '-' : ch).ToArray()).Trim();
        var local = TimeZoneInfo.ConvertTime(now, (clock ?? TimeProvider.System).LocalTimeZone);
        return $"{key}-{name}-{local:yyyy-MM-dd}{Extension}";
    }

    /// <summary>
    /// Writes the team <paramref name="teamId"/> to <paramref name="destFile"/>: to a temporary name first, renamed when
    /// the whole file is written, so nothing half-written is ever left under the final name. The team must be paused and
    /// drained by the caller. <paramref name="pins"/> is the pin of each host program's standing approval (by the entry's
    /// name) that goes with the team; a program without one arrives with no approval.
    /// </summary>
    public static ExportResult Export(string connectionString, long teamId, string destFile, ExportSource source, ITeamRepoBundler bundler, TimeProvider? clock = null, Action<string, int>? progress = null, CancellationToken ct = default, PackageHooks? hooks = null,
        IReadOnlyDictionary<string, Tasks.CarriedPin>? pins = null, ExportOptions? options = null, PackagedSecrets? packagedSecrets = null)
    {
        options ??= ExportOptions.Essentials;
        var partial = destFile + ".partial";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destFile))!);
        var bundleDir = Path.Combine(Path.GetTempPath(), "yawble-export-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var c = Db.OpenReadOnly(connectionString);
            var team = ReadTeam(c, teamId);
            var (tables, skipped) = TeamPackageSchema.Plan(c);
            var tableList = new JsonArray();
            var fileList = new JsonArray();
            var excluded = new JsonArray();
            var leftOut = new JsonArray();
            var repoList = new JsonArray();
            SetupFile? setup = null;
            var packedSeq = 0L;

            using (var stream = new FileStream(partial, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
            {
                progress?.Invoke("rows", 0);
                hooks?.Step?.Invoke("database", null);
                var done = 0;
                var carriedItems = new List<long>();
                var startedAt = (clock ?? TimeProvider.System).GetUtcNow();
                var left = TeamExportProfile.LeftOutDeliverables(options, startedAt) is { } deliverables ? TeamPackageSchema.LeftOut(tables, deliverables) : PackageLeftOut.None;
                long LogEnd() => c.Query("SELECT coalesce(max(seq), 0) FROM messages;", r => r.GetInt64(0))[0];
                packedSeq = LogEnd();
                foreach (var t in tables)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Invoke("rows", 30 * done++ / Math.Max(1, tables.Count));
                    if (TeamExportProfile.RowsWhere(t.Name, t.Where, options, startedAt) is not { } where) continue;
                    if (left.Rows.TryGetValue(t.Name, out var leftOutRows)) where = $"({where}) AND NOT ({leftOutRows})";
                    // A goal comes with a deliverable the package holds: one whose deliverables are all left out stays behind.
                    if (t.Name == "goals" && left.Rows.TryGetValue("deliverable_goals", out var leftOutGoals)) where = TeamPackageSchema.GoalsWhere(leftOutGoals);
                    using (var count = c.Command($"SELECT 1 FROM \"{t.Name}\" WHERE {where} LIMIT 1;", ("$t", team.Id), ("$name", team.Name), ("$prefix", TeamPackageSchema.AddressPrefix(team.Name))))
                        if (count.ExecuteScalar() is null) continue;
                    // The end of the log and the rows of the messages are read in one view of the database.
                    // The connection is pooled: the transaction ends with the block, also when the writing fails. Deferred,
                    // as the connection is read-only.
                    using var view = t.Name == TeamPackageSchema.Messages ? c.BeginTransaction(deferred: true) : null;
                    if (view is not null) packedSeq = LogEnd();
                    var (sha, rows) = WriteEntry(zip, "db/" + t.Name + ".jsonl", w => WriteRows(c, t, where, team, w, left), hooks?.Bytes);
                    view?.Commit();
                    tableList.Add(new JsonObject { ["name"] = t.Name, ["rows"] = rows, ["sha256"] = sha });
                    if (t.Name == "backlog_items")
                        carriedItems = c.Query($"SELECT id FROM \"backlog_items\" WHERE {where} ORDER BY id;", r => r.GetInt64(0),
                            ("$t", team.Id), ("$name", team.Name), ("$prefix", TeamPackageSchema.AddressPrefix(team.Name)));
                }

                progress?.Invoke("files", 30);
                var walk = WalkFiles(source, options, clock, ct);
                var files = walk.Files;
                // A run left out takes its transcript file with it.
                if (left.Runs is { } leftRuns && files.Any(f => f.Relative.StartsWith("transcripts/", StringComparison.Ordinal)) && TableExists(c, "transcripts"))
                {
                    var gone = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    using (var cmd = c.Command($"SELECT path FROM transcripts WHERE run_id IN ({leftRuns});"))
                    using (var r = cmd.ExecuteReader())
                        while (r.Read()) if (!r.IsDBNull(0)) gone.Add(Path.GetFullPath(r.GetString(0)));
                    files.RemoveAll(f => f.Relative.StartsWith("transcripts/", StringComparison.Ordinal) && gone.Contains(Path.GetFullPath(f.Absolute)));
                }
                foreach (var path in walk.Credentials) excluded.Add(new JsonObject { ["path"] = path, ["why"] = "sign-in or secret" });
                foreach (var rule in walk.LeftOut) leftOut.Add(new JsonObject { ["rule"] = rule.Rule, ["count"] = rule.Count, ["bytes"] = rule.Bytes });
                var fileNo = 0;
                string? lastKind = null;
                foreach (var (relative, absolute) in files)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Invoke("files", 30 + 40 * fileNo++ / Math.Max(1, files.Count));
                    var kind = relative.StartsWith("transcripts/", StringComparison.Ordinal) ? "transcripts" : relative.StartsWith("team/documents/", StringComparison.Ordinal) ? "documents" : "homes";
                    if (kind != lastKind) { lastKind = kind; hooks?.Step?.Invoke(kind, null); }
                    var (sha, size) = CopyEntry(zip, "files/" + relative, absolute, hooks?.Bytes);
                    fileList.Add(new JsonObject { ["path"] = relative, ["size"] = size, ["sha256"] = sha });
                }

                var scriptList = new JsonArray();
                foreach (var script in ScriptRows(c, teamId))
                {
                    ct.ThrowIfCancellationRequested();
                    var working = ScriptFolderFiles(source.ScriptsRoot, script.Folder ?? script.Key);
                    var versionDir = script.Commit is null ? null : Path.Combine(Path.GetTempPath(), "yawble-script-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        // The saved version is what runs, so it is what travels; the working files come along only when they differ from it.
                        var main = working;
                        List<(string Relative, string Absolute)>? unsaved = null;
                        var saved = false;
                        if (script.Commit is not null && source.ScriptsRoot is { } scriptsRoot
                            && source.ScriptVersions?.TryExport(scriptsRoot, script.Key, script.Folder ?? script.Key, script.Commit, versionDir!, ct) == true)
                        {
                            saved = true;
                            main = ScriptFolderFiles(null, "", versionDir);
                            if (!SameScriptFiles(main, working)) unsaved = working;
                        }
                        else if (script.Commit is not null)
                            excluded.Add(new JsonObject { ["path"] = "scripts/" + script.Key, ["why"] = "its saved version could not be read; its working files are carried as never saved" });
                        var noted = new HashSet<string>(StringComparer.Ordinal);
                        JsonArray Carry(string prefix, List<(string Relative, string Absolute)> list)
                        {
                            var entries = new JsonArray();
                            foreach (var (relative, absolute) in list)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (LooksLikeCredential(relative))
                                {
                                    if (noted.Add(relative)) excluded.Add(new JsonObject { ["path"] = "scripts/" + script.Key + "/" + relative, ["why"] = "sign-in or secret" });
                                    continue;
                                }
                                var (sha, size) = CopyEntry(zip, prefix + script.Key + "/" + relative, absolute, hooks?.Bytes);
                                entries.Add(new JsonObject { ["path"] = relative, ["size"] = size, ["sha256"] = sha });
                            }
                            return entries;
                        }
                        var item = new JsonObject { ["key"] = script.Key, ["saved"] = saved, ["files"] = Carry("scripts/", main) };
                        if (unsaved is not null) item["working"] = Carry(ScriptWorkingPrefix, unsaved);
                        scriptList.Add(item);
                    }
                    finally
                    {
                        if (versionDir is not null) TryDeleteTree(versionDir);
                    }
                }

                // The files attached to each carried item, with the order they were added in (.order), under the item's label.
                var backlogFiles = new JsonArray();
                if (source.BacklogRoot is { } backlogRoot && Directory.Exists(backlogRoot) && !PathLinks.IsLink(backlogRoot))
                    foreach (var id in carriedItems)
                    {
                        ct.ThrowIfCancellationRequested();
                        var label = Board.BoardStore.Label(id);
                        var dir = System.IO.Path.Combine(backlogRoot, label);
                        if (!Directory.Exists(dir) || PathLinks.IsLink(dir)) continue;
                        var entries = new JsonArray();
                        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        string? orderFile = null;
                        foreach (var file in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal).Where(f => !PathLinks.IsLink(f)))
                        {
                            var name = System.IO.Path.GetFileName(file);
                            if (name == ".order") { orderFile = file; continue; }
                            if (LooksLikeCredential(name))
                            {
                                excluded.Add(new JsonObject { ["path"] = "backlog/" + label + "/" + name, ["why"] = "sign-in or secret" });
                                continue;
                            }
                            var (sha, size) = CopyEntry(zip, BacklogFilesPrefix + label + "/" + name, file, hooks?.Bytes);
                            entries.Add(new JsonObject { ["path"] = name, ["size"] = size, ["sha256"] = sha });
                            kept.Add(name);
                        }
                        // The order file goes only with files that go, and without the names of those left out.
                        if (orderFile is not null && entries.Count > 0)
                        {
                            var lines = File.ReadAllLines(orderFile).Where(kept.Contains).ToArray();
                            var (osha, osize) = WriteEntry(zip, BacklogFilesPrefix + label + "/.order", s =>
                            {
                                var bytes = Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + Environment.NewLine)));
                                s.Write(bytes);
                                return bytes.Length;
                            }, hooks?.Bytes);
                            entries.Add(new JsonObject { ["path"] = ".order", ["size"] = osize, ["sha256"] = osha });
                        }
                        if (entries.Count > 0) backlogFiles.Add(new JsonObject { ["label"] = label, ["files"] = entries });
                    }

                progress?.Invoke("repositories", 70);
                Directory.CreateDirectory(bundleDir);
                var repoNo = 0;
                foreach (var repo in source.Repos)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Invoke("repositories", 70 + 20 * repoNo++ / Math.Max(1, source.Repos.Count));
                    hooks?.Step?.Invoke("repository", repo.Name);
                    var temp = Path.Combine(bundleDir, repo.Name + ".bundle");
                    var info = bundler.Bundle(repo.Path, temp, repo.Name, ct, hooks?.StepPercent);
                    var (sha, _) = CopyEntry(zip, "git/" + repo.Name + ".bundle", temp, hooks?.Bytes);
                    var heads = new JsonObject();
                    foreach (var (branch, commit) in info.Heads) heads[branch] = commit;
                    repoList.Add(new JsonObject
                    {
                        ["name"] = repo.Name, ["role"] = repo.Role, ["bundle"] = "git/" + repo.Name + ".bundle", ["sha256"] = sha,
                        ["heads"] = heads, ["remoteUrl"] = RepoAddress.Clean(info.RemoteUrl),
                    });
                }

                progress?.Invoke("manifest", 92);
                hooks?.Step?.Invoke("zipping", null);
                var secrets = new JsonArray();
                // Names only; carried is true for each one sealed into secrets.sealed (the sealed entry holds the values, the manifest never).
                var sealedNames = (packagedSecrets?.Names ?? []).ToHashSet();
                foreach (var name in EnvNames(c, teamId))
                    secrets.Add(new JsonObject { ["name"] = name, ["kind"] = SecretItem.TeamEnvKind, ["carried"] = sealedNames.Contains((SecretItem.TeamEnvKind, name, "")) });
                foreach (var (kind, name, field) in sealedNames.Where(n => n.Kind != SecretItem.TeamEnvKind).OrderBy(n => n.Name, StringComparer.Ordinal).ThenBy(n => n.Ref, StringComparer.Ordinal))
                    secrets.Add(new JsonObject { ["name"] = name, ["kind"] = kind, ["ref"] = field, ["carried"] = true });
                // The settings a move that creates needs: written when the caller asks, listed in the manifest, hashed into the sealed payload.
                setup = options.WithSetup ? TeamLinkSetup.Collect(c, teamId) : null;
                if (setup is not null)
                {
                    var setupEntry = zip.CreateEntry(TeamLinkSetup.EntryName, CompressionLevel.Optimal);
                    using var ws = setupEntry.Open();
                    ws.Write(setup.Bytes);
                }
                if (packagedSecrets is not null && packagedSecrets.SealWith is null)
                {
                    var sealedEntry = zip.CreateEntry(SecretsEntry, CompressionLevel.Optimal);
                    using var ss = sealedEntry.Open();
                    ss.Write(Encoding.UTF8.GetBytes(packagedSecrets.Entry));
                }

                var bindings = new JsonArray();
                if (TableExists(c, "team_bindings"))
                    foreach (var row in ReadObjects(c, "SELECT * FROM team_bindings WHERE team_id = $t;", ("$t", teamId))) bindings.Add(row);

                // What is not carried, in groups of plain words with the team's rows each holds; no table name goes in.
                var skippedList = new JsonArray();
                foreach (var group in TeamNotCarried.Count(c, teamId, team.Name, skipped.Select(s => s.Table)))
                    skippedList.Add(new JsonObject { ["key"] = group.Key, ["label"] = group.Label, ["why"] = group.Why, ["count"] = group.Count });

                var now = (clock ?? TimeProvider.System).GetUtcNow();
                var manifest = new JsonObject
                {
                    ["format"] = Format,
                    ["formatVersion"] = FormatVersion,
                    ["exportedAt"] = now.ToString("O", CultureInfo.InvariantCulture),
                    // Random at each export, so that the code a person compares after a move cannot be worked out before the package exists.
                    ["nonce"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(NonceBytes)),
                    ["app"] = new JsonObject { ["version"] = typeof(TeamPackage).Assembly.GetName().Version?.ToString() },
                    ["source"] = new JsonObject { ["os"] = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux" },
                    ["team"] = new JsonObject
                    {
                        ["uid"] = team.Uid.ToString("D"), ["key"] = team.Key, ["name"] = team.Name, ["id"] = teamId,
                        ["branchName"] = team.BranchName, ["folder"] = team.Folder,
                    },
                    ["profile"] = options.Profile,
                    ["parts"] = options.ManifestParts(),
                    ["schema"] = new JsonObject { ["migrations"] = new JsonArray(AppliedMigrations(c).Select(m => (JsonNode?)m).ToArray()) },
                    ["tables"] = tableList,
                    ["files"] = fileList,
                    ["scripts"] = scriptList,
                    ["backlogFiles"] = backlogFiles,
                    ["repos"] = repoList,
                    ["secrets"] = secrets,
                    ["bindings"] = bindings,
                    ["approvals"] = TeamCarry.Collect(c, teamId, pins).ToJson(),
                    ["needs"] = JsonNode.Parse(TeamCarry.Needs(c, teamId).ToJson()),
                    ["links"] = TeamLinks.ToFileJson(TeamLinks.Collect(c, teamId)),
                    ["excluded"] = excluded,
                    ["leftOut"] = leftOut,
                    ["notCarried"] = skippedList,
                };
                if (setup is not null) manifest["setup"] = new JsonObject { ["entries"] = setup.Entries, ["bytes"] = setup.Bytes.Length };
                if (TeamAlertDismissals.Collect(c, teamId, team.Name) is { Count: > 0 } dismissed) manifest[TeamAlertDismissals.ManifestField] = dismissed;
                var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                var entry = zip.CreateEntry(ManifestEntry, CompressionLevel.Optimal);
                using (var es = entry.Open()) es.Write(manifestBytes);
                // Sealed last: the manifest holds no hash of the sealed entry, so the hashes of the two entries before it can go inside.
                if (packagedSecrets?.SealWith is { } sealWith)
                {
                    // The values the cleaning dropped from the setup go in with the secrets (a move that creates only). A package without setup binds the word that stands for it.
                    var sealedText = sealWith(SealHashes.Of(setup?.Bytes, manifestBytes), setup is null ? [] : TeamLinkSetup.DroppedItems(c, setup.Dropped));
                    if (sealedText is not null)
                    {
                        var sealedEntry = zip.CreateEntry(SecretsEntry, CompressionLevel.Optimal);
                        using var ss = sealedEntry.Open();
                        ss.Write(Encoding.UTF8.GetBytes(sealedText));
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            File.Move(partial, destFile, overwrite: true);
            return new ExportResult(destFile, new FileInfo(destFile).Length, team.Key, team.Name, tableList.Count, fileList.Count, source.Repos.Count) { Settings = setup?.Names ?? [], PackedSeq = packedSeq };
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
        finally
        {
            try { if (Directory.Exists(bundleDir)) Directory.Delete(bundleDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The zip folder of a script's working files that differ from its saved version.</summary>
    internal const string ScriptWorkingPrefix = "scripts-working/";

    /// <summary>The zip folder of a backlog item's files.</summary>
    internal const string BacklogFilesPrefix = "backlog/";

    /// <summary>A script the team uses: its key, its folder when that is not its key, and its saved version (null: never saved).</summary>
    private sealed record ScriptRow(string Key, string? Folder, string? Commit);

    private static List<ScriptRow> ScriptRows(SqliteConnection c, long teamId)
    {
        if (!TableExists(c, "scripts") || !TableExists(c, "script_uses")) return [];
        return c.Query("""
            SELECT s.key, s.folder, s.saved_commit FROM scripts s
            WHERE s.id IN (SELECT script_id FROM script_uses WHERE team_id = $t) ORDER BY s.key;
            """, r => new ScriptRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)), ("$t", teamId));
    }

    /// <summary>
    /// The files under a script's folder (no .git, no link), sorted. <paramref name="directory"/>, when given, is the folder itself
    /// (a saved version written out); else the folder <paramref name="folder"/> under <paramref name="scriptsRoot"/>. A folder that is not there has no files.
    /// </summary>
    private static List<(string Relative, string Absolute)> ScriptFolderFiles(string? scriptsRoot, string folder, string? directory = null)
    {
        var files = new List<(string, string)>();
        var root = directory ?? (scriptsRoot is null ? null : System.IO.Path.Combine(scriptsRoot, folder.Replace('/', System.IO.Path.DirectorySeparatorChar)));
        if (root is null || !Directory.Exists(root) || PathLinks.IsLink(root)) return files;
        void Visit(string dir, string prefix)
        {
            foreach (var file in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal))
                if (!PathLinks.IsLink(file)) files.Add((prefix + System.IO.Path.GetFileName(file), file));
            foreach (var sub in Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal))
            {
                var name = System.IO.Path.GetFileName(sub);
                if ((prefix.Length == 0 && name.Equals(".git", StringComparison.OrdinalIgnoreCase)) || PathLinks.IsLink(sub)) continue;
                Visit(sub, prefix + name + "/");
            }
        }
        Visit(root, "");
        return files;
    }

    /// <summary>Whether two lists hold the same files with the same content (a file that is carried never counts a sign-in file).</summary>
    private static bool SameScriptFiles(List<(string Relative, string Absolute)> a, List<(string Relative, string Absolute)> b)
    {
        static Dictionary<string, string> Hashes(List<(string Relative, string Absolute)> list)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (relative, absolute) in list)
            {
                if (LooksLikeCredential(relative)) continue;
                using var s = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                map[relative] = Convert.ToHexString(SHA256.HashData(s));
            }
            return map;
        }
        var left = Hashes(a);
        var right = Hashes(b);
        return left.Count == right.Count && left.All(kv => right.TryGetValue(kv.Key, out var other) && other == kv.Value);
    }

    private static void TryDeleteTree(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// About how many bytes an export will put in the package, from the sizes on disk before it starts: the files it carries plus
    /// each repository's git folder (its bundle is about that size). An estimate: files change and a bundle packs differently.
    /// </summary>
    public static long EstimateBytes(ExportSource source, string teamName, ExportOptions? options = null)
    {
        long total = 0;
        foreach (var (_, absolute) in WalkFiles(source, options, null).Files)
            total += SizeOf(absolute);
        foreach (var repo in source.Repos)
        {
            var git = System.IO.Path.Combine(repo.Path, ".git");
            total += Directory.Exists(git) ? FolderSize(git) : SizeOf(git);
        }
        return total;
    }

    private static long SizeOf(string file)
    {
        try { return new FileInfo(file).Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static long FolderSize(string folder)
    {
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) total += SizeOf(f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return total;
    }
    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal sealed record SourceTeam(long Id, string Name, string Key, Guid Uid, string? Folder, string? BranchName);

    private static SourceTeam ReadTeam(SqliteConnection c, long teamId)
    {
        using var cmd = c.Command("SELECT name, key, uid, folder, branch_name FROM teams WHERE id = $t;", ("$t", teamId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException($"there is no team {teamId}");
        var uid = r.IsDBNull(2) ? throw new InvalidOperationException("the team has no uid yet") : TeamKeys.UidOf((byte[])r.GetValue(2));
        return new SourceTeam(teamId, r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1), uid, r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4));
    }

    private static IReadOnlyList<string> AppliedMigrations(SqliteConnection c)
    {
        var list = new List<string>();
        using var cmd = c.Command("SELECT name FROM schema_migrations ORDER BY name;");
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static bool TableExists(SqliteConnection c, string name) =>
        c.ScalarLong("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $n;", ("$n", name)) > 0;

    /// <summary>The names of the team's variables; the values are never read.</summary>
    private static IEnumerable<string> EnvNames(SqliteConnection c, long teamId)
    {
        try
        {
            return JsonNode.Parse(c.ScalarString("SELECT env FROM teams WHERE id = $t;", ("$t", teamId)) ?? "{}") is JsonObject o
                ? o.Select(p => p.Key).OrderBy(n => n, StringComparer.Ordinal).ToList() : [];
        }
        catch (JsonException) { return []; }
    }

    private static IEnumerable<JsonObject> ReadObjects(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = c.Command(sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<JsonObject>();
        while (r.Read())
        {
            var o = new JsonObject();
            for (var i = 0; i < r.FieldCount; i++) o[r.GetName(i)] = ToNode(r.GetValue(i));
            list.Add(o);
        }
        return list;
    }

    /// <summary>One value as JSON: a blob is {"$b64": "..."}.</summary>
    internal static JsonNode? ToNode(object value) => value switch
    {
        DBNull => null,
        long l => JsonValue.Create(l),
        int i => JsonValue.Create((long)i),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        byte[] b => new JsonObject { ["$b64"] = Convert.ToBase64String(b) },
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    private static long WriteRows(SqliteConnection c, PackageTable t, string where, SourceTeam team, Stream output, PackageLeftOut left)
    {
        var columns = string.Join(", ", t.Columns.Select(n => left.Cleared.TryGetValue((t.Name, n), out var gone)
            ? $"CASE WHEN {gone} THEN NULL ELSE \"{n}\" END" : "\"" + n + "\""));
        using var cmd = c.Command($"SELECT {columns} FROM \"{t.Name}\" WHERE {where};",
            ("$t", team.Id), ("$name", team.Name), ("$prefix", TeamPackageSchema.AddressPrefix(team.Name)));
        using var r = cmd.ExecuteReader();
        long rows = 0;
        while (r.Read())
        {
            var o = new JsonObject();
            for (var i = 0; i < t.Columns.Count; i++)
                // The team's variables are listed by name in the manifest; their sealed values never leave this computer.
                o[t.Columns[i]] = t.Name == "teams" && t.Columns[i] == "env" ? JsonValue.Create("{}") : ToNode(r.GetValue(i));
            var line = Encoding.UTF8.GetBytes(o.ToJsonString() + "\n");
            output.Write(line);
            rows++;
        }
        return rows;
    }

    private static (string Sha, long Count) WriteEntry(ZipArchive zip, string name, Func<Stream, long> write, Action<long>? onBytes = null)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var es = entry.Open();
        using var hasher = new HashingStream(es, onBytes);
        var count = write(hasher);
        return (hasher.Finish(), count);
    }

    private static (string Sha, long Size) CopyEntry(ZipArchive zip, string name, string file, Action<long>? onBytes = null)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var es = entry.Open();
        using var hasher = new HashingStream(es, onBytes);
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        input.CopyTo(hasher);
        return (hasher.Finish(), hasher.Length);
    }

    /// <summary>A file that looks like a sign-in, a key or a token: never put in a package.</summary>
    internal static bool LooksLikeCredential(string relative)
    {
        var parts = relative.Split('/');
        var name = parts[^1];
        if (parts.Any(p => p is ".ssh" or ".gnupg" or ".aws" or ".azure" or ".kube" or ".docker")) return true;
        if (parts.Contains("gh") && parts.Contains(".config")) return true;
        return name.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || name.Contains("token", StringComparison.OrdinalIgnoreCase)
            || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || name.Equals("auth.json", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".netrc", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The rule name for tool caches (package stores and the like) under a member's home.</summary>
    public const string RuleToolCaches = "tool caches";

    /// <summary>The rule name for build output (node_modules, __pycache__, bin and obj of a project) under a member's home.</summary>
    public const string RuleBuildOutput = "build output";

    private static readonly string[] HomeCacheFolders =
        [".nuget/packages", ".npm", ".cache", ".pnpm-store", ".gradle", ".m2", "go/pkg/mod", ".cargo/registry", "appdata/local/npm-cache", "appdata/local/temp"];

    private static readonly string[] AgentFolders = [".claude", ".codex", ".grok"];

    private static readonly string[] ProjectFiles = ["*.csproj", "*.fsproj", "*.vbproj", "*.sln"];

    /// <summary>
    /// The rule that leaves a folder of a member's home out, or null to keep it. <paramref name="home"/> is the folder's path
    /// below the home as segments; <paramref name="path"/> is where the folder is, to look beside it for a project file.
    /// </summary>
    internal static string? FolderRule(IReadOnlyList<string> home, string path)
    {
        if (home.Count == 0) return null;
        var name = home[^1];
        if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)) return RuleBuildOutput;
        if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is not null && ProjectFiles.Any(pattern => Directory.EnumerateFiles(parent, pattern).Any())) return RuleBuildOutput;
        }
        var joined = string.Join('/', home).ToLowerInvariant();
        if (HomeCacheFolders.Contains(joined)) return RuleToolCaches;
        if (home.Count >= 2 && home[0].Equals("AppData", StringComparison.OrdinalIgnoreCase) && name.StartsWith("Cache", StringComparison.OrdinalIgnoreCase)) return RuleToolCaches;
        if (home.Count == 2 && AgentFolders.Contains(home[0].ToLowerInvariant())
            && (name.Equals("cache", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Cache", StringComparison.OrdinalIgnoreCase) || name.Equals("statsig", StringComparison.OrdinalIgnoreCase))) return RuleToolCaches;
        return null;
    }

    /// <summary>What a walk of the files found: the files to carry, those left out for a credential, and what each rule left out.</summary>
    internal sealed class PackageWalk
    {
        public List<(string Relative, string Absolute)> Files { get; } = [];
        public List<string> Credentials { get; } = [];
        private readonly Dictionary<string, (long Count, long Bytes)> _left = new(StringComparer.Ordinal);

        public IReadOnlyList<LeftOutRule> LeftOut =>
            [.. new[] { RuleToolCaches, RuleBuildOutput }.Where(_left.ContainsKey).Select(r => new LeftOutRule(r, _left[r].Count, _left[r].Bytes))];

        internal void Add(string rule, long bytes)
        {
            _left.TryGetValue(rule, out var t);
            _left[rule] = (t.Count + 1, t.Bytes + bytes);
        }
    }

    /// <summary>
    /// Walks the files a package carries. Everything: the team's documents, its members' homes, its transcripts; a folder a
    /// rule leaves out is not entered for the package, it is only measured, so its files are counted for the rule.
    /// Essentials (the default): the documents, the home files chosen (checked by <see cref="TeamExportProfile.CheckHomeFiles"/>),
    /// and the transcripts only when that part is chosen, those last written inside its day limit.
    /// </summary>
    internal static PackageWalk WalkFiles(ExportSource source, ExportOptions? options = null, TimeProvider? clock = null, CancellationToken ct = default)
    {
        options ??= ExportOptions.Essentials;
        if (!options.IsEverything) return WalkEssentials(source, options, clock, ct);
        var walk = new PackageWalk();
        // keep: the folder's files are carried. home: the folder's path below the member's home, for the rules.
        void Visit(string dir, string rel, bool keep, List<string>? home)
        {
            ct.ThrowIfCancellationRequested();
            if (keep)
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var fileRel = rel + Path.GetFileName(file);
                    if (LooksLikeCredential(fileRel)) walk.Credentials.Add(fileRel);
                    else walk.Files.Add((fileRel, file));
                }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                var subRel = rel + name + "/";
                if (home is not null)
                {
                    var below = new List<string>(home) { name };
                    if (FolderRule(below, sub) is { } rule) Measure(sub, rule);
                    else Visit(sub, subRel, true, below);
                }
                else if (keep) Visit(sub, subRel, true, null);
                else
                {
                    // Only team/documents and team/members/<m>/home of the team's folder are carried.
                    var parts = subRel.TrimEnd('/').Split('/');
                    if (parts.Length == 2 && parts[1] == "documents") Visit(sub, subRel, true, null);
                    else if (parts.Length is 2 or 3 && parts[1] == "members") Visit(sub, subRel, false, null);
                    else if (parts.Length == 4 && parts[3] == "home") Visit(sub, subRel, true, []);
                }
            }
        }
        void Measure(string dir, string rule)
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                long size = 0;
                try { size = new FileInfo(file).Length; } catch (IOException) { }
                walk.Add(rule, size);
            }
            foreach (var sub in Directory.EnumerateDirectories(dir)) Measure(sub, rule);
        }
        if (Directory.Exists(source.TeamRoot)) Visit(source.TeamRoot, "team/", false, null);
        if (source.TranscriptsRoot is { } transcripts && Directory.Exists(transcripts)) Visit(transcripts, "transcripts/", true, null);
        walk.Files.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));
        walk.Credentials.Sort(StringComparer.Ordinal);
        return walk;
    }

    private static PackageWalk WalkEssentials(ExportSource source, ExportOptions options, TimeProvider? clock, CancellationToken ct)
    {
        var walk = new PackageWalk();
        void Carry(string dir, string rel, Func<string, bool> keep)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var fileRel = rel + Path.GetFileName(file);
                if (LooksLikeCredential(fileRel)) walk.Credentials.Add(fileRel);
                else if (keep(file)) walk.Files.Add((fileRel, file));
            }
            foreach (var sub in Directory.EnumerateDirectories(dir)) Carry(sub, rel + Path.GetFileName(sub) + "/", keep);
        }
        var documents = Path.Combine(source.TeamRoot, "documents");
        if (Directory.Exists(documents)) Carry(documents, "team/documents/", _ => true);
        if (options.HomeFiles.Count > 0)
        {
            TeamExportProfile.CheckHomeFiles(source.TeamRoot, options.HomeFiles);
            foreach (var path in options.HomeFiles) walk.Files.Add(("team/" + path, Path.Combine([source.TeamRoot, .. path.Split('/')])));
        }
        if (options.Carries(TeamExportProfile.Transcripts) && source.TranscriptsRoot is { } transcripts && Directory.Exists(transcripts))
        {
            var since = options.Since(TeamExportProfile.Transcripts, (clock ?? TimeProvider.System).GetUtcNow());
            Carry(transcripts, "transcripts/", file => since is null || File.GetLastWriteTimeUtc(file) >= since.Value.UtcDateTime);
        }
        walk.Files.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));
        walk.Credentials.Sort(StringComparer.Ordinal);
        return walk;
    }

    /// <summary>What an export would hold, worked out by the walk the export uses, without writing anything.</summary>
    public static ExportEstimate Estimate(ExportSource source, CancellationToken ct = default, ExportOptions? options = null, TimeProvider? clock = null) =>
        EstimateByPiece(source, ct, options, clock).Estimate;

    /// <summary>How many of the documents' largest top-level entries an estimate piece lists.</summary>
    public const int PieceDetailCount = 5;

    private const string DocumentsPrefix = "team/documents/";

    /// <summary>
    /// <see cref="Estimate"/> and what it is made of, largest first, adding up to its bytes exactly: the documents (with the
    /// largest of their top-level entries), one piece for each repository, and the other files an export carries (home files,
    /// transcripts) when it has any. The database rows are not part of the estimate and not of any piece.
    /// </summary>
    public static (ExportEstimate Estimate, IReadOnlyList<EstimatePiece> Pieces) EstimateByPiece(ExportSource source, CancellationToken ct = default,
        ExportOptions? options = null, TimeProvider? clock = null)
    {
        var walk = WalkFiles(source, options, clock, ct);
        long documents = 0, others = 0;
        var top = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, absolute) in walk.Files)
        {
            ct.ThrowIfCancellationRequested();
            long size = 0;
            try { size = new FileInfo(absolute).Length; } catch (IOException) { }
            if (!relative.StartsWith(DocumentsPrefix, StringComparison.Ordinal)) { others += size; continue; }
            documents += size;
            var name = relative[DocumentsPrefix.Length..].Split('/')[0];
            top[name] = top.GetValueOrDefault(name) + size;
        }
        var pieces = new List<EstimatePiece>
        {
            new("documents", "Documents", documents,
                [.. top.Where(t => t.Value > 0).OrderByDescending(t => t.Value).ThenBy(t => t.Key, StringComparer.Ordinal).Take(PieceDetailCount).Select(t => new EstimateDetail(t.Key, t.Value))]),
        };
        if (others > 0) pieces.Add(new EstimatePiece("files", "Other files", others, []));
        foreach (var repo in source.Repos) pieces.Add(new EstimatePiece("repo:" + repo.Name, "Repository " + repo.Name, FolderBytes(repo.Path, ct), []));
        var ordered = pieces.OrderByDescending(p => p.Bytes).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();
        return (new ExportEstimate(ordered.Sum(p => p.Bytes), walk.Files.Count, walk.LeftOut), ordered);
    }

    private static long FolderBytes(string dir, CancellationToken ct)
    {
        long total = 0;
        if (!Directory.Exists(dir)) return 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                try { total += new FileInfo(file).Length; } catch (IOException) { }
            }
        }
        catch (UnauthorizedAccessException) { }
        return total;
    }

    /// <summary>A write-only stream that hashes and counts what passes through it.</summary>
    private sealed class HashingStream(Stream inner, Action<long>? onBytes = null) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _length;

        public string Finish() => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
        public override void Write(byte[] buffer, int offset, int count) { _hash.AppendData(buffer, offset, count); inner.Write(buffer, offset, count); _length += count; onBytes?.Invoke(count); }
        public override void Write(ReadOnlySpan<byte> buffer) { _hash.AppendData(buffer); inner.Write(buffer); _length += buffer.Length; onBytes?.Invoke(buffer.Length); }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
    }
}
