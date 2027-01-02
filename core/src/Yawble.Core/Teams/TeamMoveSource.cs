using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Bus;

namespace Yawble.Core.Teams;

/// <summary>
/// The source computer of a cloud team move: pause and drain the team, export it (the same package as Export team), seal it
/// in 4 MiB parts and upload what the cloud misses. Every step is safe to repeat, and each is keyed by the move id. Anything
/// that fails or is cancelled before the commit puts the team back as it was (the drain's prior state) and tells the cloud
/// with a move.progress "failed", so it drops the move. The package never outlives the move on this computer.
/// </summary>
public sealed partial class TeamMoveSource(BusEngine engine, ITeamMoveCloud cloud, string stateDir, TeamMoveIdentity? identity = null)
{
    /// <summary>This computer's move key and compared computers; null: this computer makes no signed move.</summary>
    public TeamMoveIdentity? Identity => identity;

    public const string Draining = "moving:draining";
    public const string Frozen = "moving:frozen";
    public const string Exporting = "exporting";
    public const string Uploading = "uploading";
    public const string Uploaded = "uploaded";
    public const string Restored = "restored";
    public const string Moved = "moved";
    public const string Failed = "failed";

    /// <summary>The new computer's app has an older database than this one, so it could not read the package.</summary>
    public const string TargetOlderSchema = "target_older_schema";

    private static string OlderSchemaText(string target, string source) =>
        $"{target} has an older Yawble than {source} and cannot take the team. Update Yawble on {target} first. Nothing was paused and nothing was changed.";

    /// <summary>This computer's name as the link tells it to the cloud; tests set it.</summary>
    public string ComputerName { get; set; } = Environment.MachineName;

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex MoveIdShape();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Running> _running = [];

    // The moves a cancel is putting back: their recorded state is still an open one, and no export starts from it.
    private readonly List<string> _cancelling = [];

    // What the cloud was told of each finished upload, the package's key included, until the move ends: a message sent while the link was down is
    // lost, so it is sent again at the next connect. In memory only, never on disk and never logged.
    private readonly Dictionary<string, MoveUploaded> _uploaded = [];

    private sealed class Running(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    /// <param name="Options">What the export carries (the move's profile and parts); essentials for a move recorded without them.</param>
    private sealed record Record(string MoveId, long TeamId, string TeamName, string Uid, string Target, string State, ExportOptions Options)
    {
        /// <summary>The package's code (<see cref="TeamMoveCheck.PackageCode"/>) once the package is made; null before, and in a record of an older version.</summary>
        public string? CheckCode { get; init; }

        /// <summary>The last message the package holds (<see cref="ExportResult.PackedSeq"/>); null before it is made, and in a record of an older version.</summary>
        public long? PackedSeq { get; init; }

        /// <summary>When the team was recorded as moved away; null before, and in a record of an older version.</summary>
        public DateTimeOffset? MovedAt { get; init; }
    }

    /// <summary>How often progress goes to the cloud: at most once a second; tests set it to zero.</summary>
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How many times a failing part is sent before the move fails.</summary>
    public int PartAttempts { get; set; } = 3;

    /// <summary>
    /// The team sizes the dialog's previews answer, by uid. The Move dialog asks again at every pause in typing a name, so a size is given again for a
    /// minute; one that took too long is tried again sooner, because the second walk of a folder is often much faster.
    /// </summary>
    internal LimitedWork<MoveSize> Sizes { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(15));

    /// <summary>The bytes of the teams' whole folders, kept in the same way but by themselves: a slow folder does not hold up the rest of the size.</summary>
    internal LimitedWork<MoveFiles> FileSizes { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(15));

    /// <summary>
    /// The walks for a running move's bytesEstimate, by uid. Waited for as long as they take and never kept, but the cloud asks again every few seconds
    /// until it has the answer: those asks share the walk that is going on.
    /// </summary>
    private readonly LimitedWork<MoveFiles> _walks = new(TimeSpan.Zero, TimeSpan.Zero) { Limit = Timeout.InfiniteTimeSpan };

    /// <summary>Measures a team (id, name) instead of the engine; tests set it.</summary>
    internal Func<long, string, CancellationToken, MoveSize>? MeasureWith { get; set; }

    /// <summary>Measures a team's whole folder (id) instead of the engine; tests set it.</summary>
    internal Func<long, CancellationToken, MoveFiles>? MeasureFilesWith { get; set; }

    /// <summary>Counts the folders for bytesEstimate instead of the engine; tests set it.</summary>
    internal Func<IReadOnlyList<string>, long>? WalkWith { get; set; }

    private string FileOf(string moveId) => Path.Combine(stateDir, moveId + ".json");
    private string PackageOf(string moveId) => Path.Combine(stateDir, moveId + ".package");

    private static void CheckId(string moveId)
    {
        if (!MoveIdShape().IsMatch(moveId)) throw new MoveRefusal("bad_request", "the move id is not valid");
    }

    private Record? Load(string moveId)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(FileOf(moveId))) is not JsonObject o) return null;
            ExportOptions options;
            try { options = TeamExportProfile.Parse(o["profile"], o["parts"]); }
            catch (PackageRefusal) { options = ExportOptions.Essentials; }
            return new Record(moveId, o["teamId"]!.GetValue<long>(), o["team"]!.GetValue<string>(), o["uid"]!.GetValue<string>(),
                o["target"]!.GetValue<string>(), o["state"]!.GetValue<string>(), options)
            {
                CheckCode = TeamMoveCheck.CodeOf(o["checkCode"]),
                PackedSeq = o["packedSeq"] is JsonValue p && p.TryGetValue<long>(out var seq) ? seq : null,
                MovedAt = o["movedAt"] is JsonValue m && m.TryGetValue<string>(out var text)
                    && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null,
            };
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or NullReferenceException or InvalidOperationException) { return null; }
    }

    /// <summary>The move's export options as a caller sent them (<c>profile</c>, <c>parts</c>); refused as <c>bad_profile</c> or <c>bad_parts</c>.</summary>
    public static ExportOptions OptionsOf(JsonNode? profile, JsonNode? parts)
    {
        try { return TeamExportProfile.Parse(profile, parts); }
        catch (PackageRefusal e) { throw new MoveRefusal(e.Code, e.Message); }
    }

    /// <summary>The export options the move recorded (tests and the move's state).</summary>
    public ExportOptions? OptionsOfMove(string moveId)
    {
        CheckId(moveId);
        return Load(moveId)?.Options;
    }

    private void Save(Record r)
    {
        Directory.CreateDirectory(stateDir);
        var tmp = FileOf(r.MoveId) + ".tmp";
        File.WriteAllText(tmp, new JsonObject
        {
            ["teamId"] = r.TeamId, ["team"] = r.TeamName, ["uid"] = r.Uid, ["target"] = r.Target, ["state"] = r.State,
            ["profile"] = r.Options.Profile, ["parts"] = r.Options.ManifestParts(), ["checkCode"] = r.CheckCode,
            ["packedSeq"] = r.PackedSeq,
            ["movedAt"] = r.MovedAt?.ToString("O", CultureInfo.InvariantCulture),
        }.ToJsonString());
        File.Move(tmp, FileOf(r.MoveId), true);
    }

    private Record SetState(Record r, string state)
    {
        var next = r with { State = state };
        Save(next);
        return next;
    }

    private static bool Open(string state) => state is Draining or Frozen or Exporting or Uploading or Uploaded;

    /// <summary>The ids of the moves this computer still holds open (what move.ask lists to the cloud).</summary>
    public IReadOnlyList<string> OpenMoveIds()
    {
        if (!Directory.Exists(stateDir)) return [];
        return Directory.EnumerateFiles(stateDir, "*.json").Select(Path.GetFileNameWithoutExtension)
            .Where(id => id is not null && MoveIdShape().IsMatch(id) && Load(id) is { } rec && Open(rec.State)).Select(id => id!).ToList();
    }

    /// <summary>
    /// The teams this computer moved away: team uid to the computer it moved to (the "Moved to" mark of an archived team) and the package's
    /// code. Of a team that moved away more than once, the last move: its code is the one the other computer shows.
    /// </summary>
    public IReadOnlyDictionary<string, MovedTo> MovedAway()
    {
        var moved = new Dictionary<string, MovedTo>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(stateDir)) return moved;
        var records = new List<(Record Rec, DateTimeOffset Written)>();
        foreach (var f in Directory.GetFiles(stateDir, "*.json"))
            if (Path.GetFileNameWithoutExtension(f) is { } id && MoveIdShape().IsMatch(id) && Load(id) is { State: Moved } rec)
                records.Add((rec, File.GetLastWriteTimeUtc(f)));
        // The time the record keeps decides; a file's own time changes when the folder is copied or restored. A record of an older version has only
        // that, and is older than any record that keeps its time.
        foreach (var (rec, _) in records.OrderBy(r => r.Rec.MovedAt is not null).ThenBy(r => r.Rec.MovedAt ?? r.Written).ThenBy(r => r.Written))
            moved[rec.Uid] = new MovedTo(rec.Target, rec.CheckCode);
        return moved;
    }

    /// <summary>The state this computer recorded for the move, or "none".</summary>
    public string StateOf(string moveId)
    {
        CheckId(moveId);
        return Load(moveId)?.State ?? "none";
    }

    /// <summary>
    /// teams.movePreview as the source: found, and when found app (<see cref="TeamMoveContents.App"/>), teamName (the present name, uncut), runsNow,
    /// repos, tables, and for the target's dependency check needs (the manifest's <c>needs</c>) and repoNames (the repositories the package will
    /// carry). Changes nothing: nothing is paused before the target has checked. With <paramref name="links"/> (the move creates Connections) also
    /// <c>linkEntries</c>, for the page, and <c>linkPlan</c>, for the target; a plan over its limits is left out.
    /// Without a <paramref name="moveId"/> a person is still deciding: also size (<see cref="MoveSize"/>; what takes too long is left out of it) and what
    /// comes along (<see cref="TeamMoveContents"/>). With one a running move asks: instead of these bytesEstimate, waited for as long as it takes.
    /// </summary>
    public async Task<JsonObject> PreviewAsync(string teamUid, CancellationToken ct = default, bool links = false, string? moveId = null)
    {
        if (!Guid.TryParse(teamUid, out var uid)) throw new MoveRefusal("bad_request", "the team uid is not valid");
        if (await engine.MovePreviewAsync(uid, ct).ConfigureAwait(false) is not { } p) return new JsonObject { ["found"] = false };
        var answer = new JsonObject
        {
            ["found"] = true, ["app"] = TeamMoveContents.App(), ["teamName"] = p.TeamName, ["runsNow"] = p.RunsNow, ["repos"] = p.Repos, ["tables"] = p.Tables,
            ["needs"] = JsonNode.Parse(p.Needs.ToJson()), ["repoNames"] = new JsonArray([.. p.RepoNames.Select(n => (JsonNode?)n)]),
        };
        var key = uid.ToString("D");
        // The dialog and the check at the start also say this computer's key, for the cloud to ask the target whether it knows it.
        if (string.IsNullOrEmpty(moveId) && identity is not null)
        {
            try { answer["moveKey"] = Convert.ToBase64String(identity.Key().PublicKey); }
            catch (TeamMoveIdentityException) { }
        }
        if (!string.IsNullOrEmpty(moveId))
        {
            var walked = await _walks.AskAsync(key, _ => new MoveFiles((WalkWith ?? BusEngine.MoveBytes)(p.Folders)),
                e => engine.MovePartFailed(p.TeamName, "the bytes to carry", e), ct).ConfigureAwait(false);
            if (walked is not null) answer["bytesEstimate"] = walked.Bytes;
        }
        else
        {
            // The size is measured beside the rest, its two halves beside each other: all are waited for together.
            var size = Sizes.AskAsync(key, stop => (MeasureWith ?? engine.MeasureMoveSize)(p.TeamId, p.TeamName, stop),
                e => engine.MovePartFailed(p.TeamName, "its size", e), ct);
            var files = FileSizes.AskAsync(key, stop => (MeasureFilesWith ?? engine.MeasureMoveFiles)(p.TeamId, stop),
                e => engine.MovePartFailed(p.TeamName, "the size of its folder", e), ct);
            foreach (var (field, value) in await engine.MoveContentsAsync(p.TeamId, p.TeamName, p.RunsNow, ct).ConfigureAwait(false)) answer[field] = value?.DeepClone();
            if (await size.ConfigureAwait(false) is { } measured) answer["size"] = measured.ToJson(await files.ConfigureAwait(false));
        }
        if (links && await engine.MoveLinksAsync(uid, ct).ConfigureAwait(false) is { } half)
        {
            answer["linkEntries"] = half.EntriesJson();
            if (half.Plan is not null) answer["linkPlan"] = half.Plan;
        }
        return answer;
    }

    /// <summary>
    /// teams.moveBegin: starts the drain and answers "draining" or "frozen" (the cloud asks again until frozen). A repeat
    /// answers the recorded state. One open move per team. <paramref name="options"/> is what the export carries, as exportStart
    /// takes it (null: essentials); its home files are checked before the team is paused (<c>bad_parts</c>). A repeat keeps
    /// the options the first begin recorded. With <paramref name="secrets"/> (the cloud's word that secrets come along) it is
    /// refused before anything is paused, unless the person confirmed the new computer's key (<c>key_not_confirmed</c>); so is
    /// another team than the one of the move's key check (<c>key_changed</c>). With a <paramref name="targetSchema"/> lower than this app's own
    /// (<see cref="Storage.SchemaMigrator.Newest"/>) it is refused too (<see cref="TargetOlderSchema"/>), because the new computer would refuse the
    /// package once the team is paused and sent; 0: the new computer did not say. Null: the cloud is an older one and says nothing, so nothing is
    /// checked. A move that has begun is not checked again.
    /// </summary>
    public async Task<(string State, int RunsNow)> BeginAsync(string moveId, string teamUid, string targetName, CancellationToken ct = default, ExportOptions? options = null,
        bool secrets = false, long? targetSchema = null)
    {
        CheckId(moveId);
        var existing = Load(moveId);
        if (existing is not null && !Open(existing.State))
            throw new MoveRefusal("not_legal", $"this move is {existing.State} on this computer");
        if (!Guid.TryParse(teamUid, out var uid) && (existing is null || !Guid.TryParse(existing.Uid, out uid)))
            throw new MoveRefusal("bad_request", "the team uid is not valid");
        RequirePair(moveId, uid);
        RequireConfirmedKey(moveId, uid, secrets);
        if (existing is null)
        {
            var found = await engine.FindTeamByUidAsync(uid, ct).ConfigureAwait(false)
                ?? throw new MoveRefusal("not_found", "this computer holds no team with that uid");
            if (OpenMoveOf(found.Id) is { } other)
                throw new MoveRefusal("move_open", $"the team is already in move {other.MoveId}");
            if (targetSchema < Storage.SchemaMigrator.Newest)
                throw new MoveRefusal(TargetOlderSchema, OlderSchemaText(string.IsNullOrWhiteSpace(targetName) ? "The new computer" : targetName, ComputerName));
            options ??= ExportOptions.Essentials;
            Directory.CreateDirectory(stateDir);
            try
            {
                await engine.CheckExportOptionsAsync(found.Id, options, ct).ConfigureAwait(false);
                await engine.DrainTeamAsync(found.Name, ct).ConfigureAwait(false);
            }
            catch (BusRefusal e) { throw new MoveRefusal(e.Code, e.Message); }
            existing = new Record(moveId, found.Id, found.Name, uid.ToString("D"), targetName, Draining, options);
            Save(existing);
            MarkPairUsed(moveId);
        }
        var status = await engine.DrainStatusAsync(existing.TeamName, ct).ConfigureAwait(false);
        if (existing.State == Draining && status.State == BusEngine.Drained) existing = SetState(existing, Frozen);
        return (existing.State is Draining or Frozen ? existing.State.Replace("moving:", "") : "frozen", status.Waiting.Count);
    }

    private Record? OpenMoveOf(long teamId)
    {
        if (!Directory.Exists(stateDir)) return null;
        foreach (var f in Directory.EnumerateFiles(stateDir, "*.json"))
            if (Load(Path.GetFileNameWithoutExtension(f)) is { } r && r.TeamId == teamId && Open(r.State)) return r;
        return null;
    }

    /// <summary>
    /// teams.moveExport: accepts at once and exports and uploads in the background; its end is the sealed package (state
    /// "uploaded", and <see cref="ITeamMoveCloud.Uploaded"/>), or a failure that restores the team. A repeat while it runs, or
    /// after it ended uploaded, is accepted again and starts nothing. A <paramref name="secretsKey"/> that is not the one the
    /// person confirmed for this move is refused (<c>key_not_confirmed</c>) before the state changes and before anything is sealed;
    /// in a repeat too, and the running or uploaded export goes on as it was. With <paramref name="links"/> (the move creates Connections)
    /// the package also carries their settings, the secrets are sealed tied to these, and no sign-in goes along; without it the package is the
    /// one a move always made. The key rule is the same for both.
    /// </summary>
    public Task<bool> ExportAsync(string moveId, CancellationToken ct = default, string? secretsKey = null, bool links = false)
    {
        CheckId(moveId);
        // With the target's key the team's secrets are sealed to it into the package; with none, no secret leaves this computer.
        ExportSecrets? secrets = null;
        byte[]? key = null;
        if (secretsKey is not null)
        {
            key = TeamMoveCheck.KeyOf(secretsKey) ?? throw new MoveRefusal("no_secrets_key", "The destination's key for the secrets is not valid.");
            secrets = new ExportSecrets(null, secretsKey, moveId) { BindsHashes = true, LeaveOutSignIns = links };
        }
        lock (_lock)
        {
            // Read under the lock that starts the export: a state read before it may be from before a cancel or a finished upload.
            var rec = Load(moveId) ?? throw new MoveRefusal("not_legal", "this computer has no such move");
            if (_cancelling.Contains(moveId)) throw new MoveRefusal("not_legal", "the move is being cancelled");
            var again = _running.ContainsKey(moveId) || rec.State is Uploaded;
            if (!again && rec.State != Frozen) throw new MoveRefusal("not_legal", $"the team is {rec.State}, not frozen");
            try
            {
                RequirePair(moveId, Guid.Parse(rec.Uid));
                RequireConfirmedKey(moveId, Guid.Parse(rec.Uid), key is not null, key, links);
            }
            catch (MoveRefusal e) when (again)
            {
                // The package is on its way or there already, and this refusal changes nothing about it: no failed move, and not "nothing was sent".
                var refused = e.Code == KeyNotConfirmed ? new MoveRefusal(KeyNotConfirmed, AnotherKeyText(moveId)) : e;
                MoveAudit.Record(engine, rec.TeamName, "teams.moveKeyRefused", "move to " + rec.Target + ": " + refused.Message);
                throw refused;
            }
            catch (MoveRefusal e)
            {
                MoveAudit.Record(engine, rec.TeamName, "teams.moveFailed", "move to " + rec.Target + " refused: " + e.Message);
                throw;
            }
            if (again) return Task.FromResult(true);
            var run = new Running(new CancellationTokenSource());
            _running[moveId] = run;
            rec = SetState(rec, Exporting);
            var r = rec;
            run.Task = Task.Run(() => RunAsync(r, run, secrets, key, links), CancellationToken.None);
        }
        return Task.FromResult(true);
    }

    /// <summary>Waits for a running export and upload to end (tests, and shutdown).</summary>
    public Task WaitAsync(string moveId)
    {
        Task t;
        lock (_lock) t = _running.TryGetValue(moveId, out var r) ? r.Task : Task.CompletedTask;
        return t;
    }

    /// <param name="secretsKey">The bytes of the key this computer was given for the secrets, for the package's code; null: no secrets come along.</param>
    /// <param name="links">The package carries the settings of the team's Connections and integrations too. The recorded options do not say so: they are the person's choices.</param>
    private async Task RunAsync(Record rec, Running run, ExportSecrets? secrets, byte[]? secretsKey, bool links)
    {
        var ct = run.Cts.Token;
        var gauge = new Throttle(ProgressInterval);
        try
        {
            var package = PackageOf(rec.MoveId);
            cloud.Progress(rec.MoveId, "exporting", 0, 100, null);
            var exported = await engine.ExportTeamAsync(rec.TeamId, package, ct, rec.Options with { WithSetup = links }, secrets).ConfigureAwait(false);
            if (exported.Settings.Count > 0) MoveAudit.Record(engine, rec.TeamName, "teams.moveSettingsPacked", TeamMoveNotes.PackedText(rec.Target, exported.Settings));
            // The export reports through the engine's own progress; this move reports only its start and end of the export.
            cloud.Progress(rec.MoveId, "exporting", 100, 100, null);
            ct.ThrowIfCancellationRequested();

            var plain = new FileInfo(package).Length;
            var parts = TeamMoveParts.PartCount(plain);
            var stored = TeamMoveParts.StoredBytes(plain);
            var hash = await HashAsync(package, ct).ConfigureAwait(false);
            var key = TeamMoveParts.NewKey();
            var signature = SignPackage(rec.MoveId, Guid.Parse(rec.Uid), links, Convert.FromHexString(hash));
            // Kept with the move, so it is still there once the team is archived and after a restart. No message to the cloud carries it.
            rec = SetState(rec with { PackedSeq = exported.PackedSeq, CheckCode = TeamMoveCheck.PackageCode(rec.MoveId, secretsKey, Convert.FromHexString(hash)) }, Uploading);

            var missing = await cloud.BeginTransferAsync(rec.MoveId, stored, parts, ct).ConfigureAwait(false);
            long sent = Enumerable.Range(1, parts).Except(missing).Sum(n => (long)TeamMoveParts.StoredSize(plain, n));
            cloud.Progress(rec.MoveId, "uploading", sent, stored, $"part 0 of {parts}");
            for (var round = 0; ; round++)
            {
                foreach (var n in missing)
                {
                    var data = await SealPartAsync(package, plain, key, rec.MoveId, n, parts, ct).ConfigureAwait(false);
                    await PutWithRetryAsync(rec.MoveId, n, data, ct).ConfigureAwait(false);
                    sent += data.Length;
                    if (gauge.Due()) cloud.Progress(rec.MoveId, "uploading", sent, stored, $"part {n} of {parts}");
                }
                missing = await cloud.SealAsync(rec.MoveId, ct).ConfigureAwait(false);
                if (missing.Count == 0) break;
                if (round >= 2) throw new MoveRefusal("incomplete", "the cloud still misses parts after sending them again");
            }
            cloud.Progress(rec.MoveId, "uploading", stored, stored, $"part {parts} of {parts}");
            // Kept before the state says uploaded, so a connect that reads that state finds it. It may then be sent twice, which changes nothing.
            var told = new MoveUploaded(rec.MoveId, Convert.ToBase64String(key), stored, parts, hash) { Signature = signature };
            lock (_lock) _uploaded[rec.MoveId] = told;
            SetState(rec, Uploaded);
            cloud.Uploaded(told);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancel put the team back and recorded it; nothing is told: the cloud asked for it.
        }
        catch (Exception e)
        {
            var why = e is MoveRefusal or BusRefusal ? e.Message : "the move stopped on this computer: " + e.Message;
            DropUploaded(rec.MoveId);
            await RestoreAsync(rec).ConfigureAwait(false);
            SetState(rec, Failed);
            DropKeyCheck(rec.MoveId);
            MoveAudit.Record(engine, rec.TeamName, "teams.moveFailed", "move to " + rec.Target + " failed: " + why);
            cloud.Progress(rec.MoveId, "failed", 0, 0, why);
        }
        finally
        {
            DeletePackage(rec.MoveId);
            lock (_lock) _running.Remove(rec.MoveId);
        }
    }

    private async Task PutWithRetryAsync(string moveId, int n, byte[] data, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { await cloud.PutPartAsync(moveId, n, data, ct).ConfigureAwait(false); return; }
            // A timeout of the HTTP client is a cancel exception too, but only this move's own token is a cancel.
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested) && e is not MoveRefusal && attempt < PartAttempts) { }
        }
    }

    private static async Task<byte[]> SealPartAsync(string package, long plain, byte[] key, string moveId, int n, int parts, CancellationToken ct)
    {
        var len = TeamMoveParts.StoredSize(plain, n) - TeamMoveParts.Overhead;
        var buf = new byte[len];
        await using var f = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        f.Seek((long)(n - 1) * TeamMoveParts.PartSize, SeekOrigin.Begin);
        await f.ReadExactlyAsync(buf, ct).ConfigureAwait(false);
        return TeamMoveParts.Seal(key, moveId, n, parts, buf);
    }

    private static async Task<string> HashAsync(string file, CancellationToken ct)
    {
        await using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(f, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    private async Task RestoreAsync(Record rec)
    {
        try { await engine.RestoreDrainAsync(rec.TeamName).ConfigureAwait(false); }
        catch (BusRefusal) { /* the team is gone or already back */ }
    }

    /// <summary>The move ended: its package's key leaves this computer's memory.</summary>
    private void DropUploaded(string moveId)
    {
        lock (_lock) _uploaded.Remove(moveId);
    }

    private void DeletePackage(string moveId)
    {
        try { File.Delete(PackageOf(moveId)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// teams.moveCancel: stops a running export or upload, deletes the package and puts the team back as it was before the
    /// move. Safe to repeat; a move this computer never saw answers restored.
    /// </summary>
    public async Task<string> CancelAsync(string moveId, string reason, CancellationToken ct = default)
    {
        CheckId(moveId);
        Running? run;
        lock (_lock)
        {
            _cancelling.Add(moveId);
            _running.TryGetValue(moveId, out run);
        }
        try
        {
            if (run is not null)
            {
                await run.Cts.CancelAsync().ConfigureAwait(false);
                try { await run.Task.WaitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            // Only now: an upload that was just ending may have kept its key after the cancel came.
            DropUploaded(moveId);
            if (Load(moveId) is { } rec && Open(rec.State))
            {
                await RestoreAsync(rec).ConfigureAwait(false);
                SetState(rec, Restored);
            }
        }
        finally { lock (_lock) _cancelling.Remove(moveId); }
        EndPair(moveId, reason);
        DropKeyCheck(moveId);
        DeletePackage(moveId);
        return Restored;
    }

    /// <summary>
    /// teams.moveFinish: the target confirmed (it activated the team), so the source archives its team and records the move as
    /// moved (the tombstone: moved to the target). Only a move that ended uploaded may finish; a repeat answers moved.
    /// </summary>
    public async Task<string> FinishAsync(string moveId, CancellationToken ct = default)
    {
        CheckId(moveId);
        var rec = Load(moveId) ?? throw new MoveRefusal("not_legal", "this computer has no such move");
        if (rec.State == Moved) return Moved;
        if (rec.State != Uploaded) throw new MoveRefusal("not_legal", $"the move is {rec.State}, not uploaded");
        (int Removed, int After) waiting;
        try { waiting = await engine.ArchiveMovedTeamAsync(rec.TeamName, rec.PackedSeq, ct).ConfigureAwait(false); }
        catch (BusRefusal e) { throw new MoveRefusal(e.Code, e.Message); }
        SetState(rec with { MovedAt = Clock.GetUtcNow() }, Moved);
        DropUploaded(moveId);
        DropKeyCheck(moveId);
        var line = "moved out to " + rec.Target;
        if (waiting.Removed > 0) line += $"; removed {waiting.Removed} waiting instruction{(waiting.Removed == 1 ? "" : "s")}";
        if (waiting.After > 0) line += $", {waiting.After} of them told after the team was packed, which the new team does not have";
        MoveAudit.Record(engine, rec.TeamName, "teams.movedOut", line);
        DeletePackage(moveId);
        return Moved;
    }

    /// <summary>
    /// Called on a link connect: a move left open by a stopped process goes back to its team's prior state. Of a move that ended uploaded the cloud
    /// is told again, because the message may have been lost with the link or with a restart of the cloud; the cloud ignores one it no longer needs.
    /// After a restart of this app the key is gone, and nothing is sent.
    /// </summary>
    public async Task RecoverAsync(Func<string, Task<bool>> cloudKnowsIt, CancellationToken ct = default)
    {
        if (!Directory.Exists(stateDir)) return;
        // Drops the key checks a restart or their time ended, and the comparisons that ran out.
        lock (_lock)
        {
            KeyChecks();
            Pairs();
            // A "Don't send" past its two days: nothing else reads the file of a move that does not come again.
            foreach (var file in TeamMovePairs.Files(stateDir, NoSendFiles)) NotSent(Path.GetFileNameWithoutExtension(file));
        }
        foreach (var f in Directory.EnumerateFiles(stateDir, "*.json").ToList())
        {
            var id = Path.GetFileNameWithoutExtension(f);
            if (!MoveIdShape().IsMatch(id) || Load(id) is not { } rec || !Open(rec.State)) continue;
            bool running;
            lock (_lock) running = _running.ContainsKey(id);
            if (!running && rec.State is Exporting or Uploading && !await cloudKnowsIt(id).ConfigureAwait(false))
                await CancelAsync(id, "gone", ct).ConfigureAwait(false);
            if (rec.State == Uploaded && ToldOf(id) is not null && await cloudKnowsIt(id).ConfigureAwait(false) && ToldOf(id) is { } told)
                cloud.Uploaded(told); // looked up again after the wait: the move may have ended meanwhile
        }
    }

    /// <summary>What the cloud was told of the move's upload; null when this app no longer has it, or the move is being cancelled.</summary>
    private MoveUploaded? ToldOf(string moveId)
    {
        lock (_lock) return _cancelling.Contains(moveId) ? null : _uploaded.GetValueOrDefault(moveId);
    }

    private sealed class Throttle(TimeSpan every)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TimeSpan _last = TimeSpan.MinValue;

        public bool Due()
        {
            if (_last != TimeSpan.MinValue && _clock.Elapsed - _last < every) return false;
            _last = _clock.Elapsed;
            return true;
        }
    }
}
