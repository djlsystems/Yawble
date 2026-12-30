using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>Import as a copy and a typed key: the preview's new fields, its issues and the key check against keys and old keys. Fakes only.</summary>
public class TeamImportCopyPreviewTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-copy-preview-").FullName;
    private readonly List<IDisposable> _dbs = [];

    public void Dispose()
    {
        foreach (var d in _dbs) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle of " + repoPath);
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, "https://example.test/alpha.git");
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart)
        {
            Directory.CreateDirectory(destPath);
            File.WriteAllText(Path.Combine(destPath, "restored.txt"), File.ReadAllText(bundleFile));
        }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class Computer(string root, TempDb db, BusEngine engine)
    {
        public string Root => root;
        public BusEngine Engine => engine;
        public string ConnectionString => db.ConnectionString;

        public long Scalar(string sql, params (string, object?)[] args)
        {
            using var c = Db.Open(db.ConnectionString);
            return c.ScalarLong(sql, args);
        }

        public string? Text(string sql, params (string, object?)[] args)
        {
            using var c = Db.Open(db.ConnectionString);
            return c.ScalarString(sql, args);
        }

        public void Exec(string sql, params (string, object?)[] args)
        {
            using var c = Db.Open(db.ConnectionString);
            c.Exec(sql, args);
        }
    }

    private Task<Computer> NewComputer(string name)
    {
        NoNetworkReach.Answer();
        return NewComputerCore(name);
    }

    private async Task<Computer> NewComputerCore(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
        await engine.StartAsync(Ct);
        _dbs.Add(db);
        _dbs.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Computer(root, db, engine);
    }

    /// <summary>A computer with the team Alpha, and its exported file.</summary>
    private async Task<(Computer Pc, string File, string Key)> AlphaWithFile()
    {
        var pc = await NewComputer("source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await pc.Engine.ExportTeamAsync(id, file, Ct, ExportOptions.Everything);
        return (pc, file, pc.Text("SELECT key FROM teams WHERE id = $id;", ("$id", id))!);
    }

    [Fact]
    public async Task WithoutAsCopy_TheTeamAlreadyHere_StillBlocks_AndACopyIsOffered()
    {
        var (pc, file, _) = await AlphaWithFile();

        var preview = await pc.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct);

        Assert.False(preview.CanImport);
        Assert.Contains(preview.Issues, i => i.Code == "already_here" && i.Blocking);
        Assert.DoesNotContain(preview.Issues, i => i.Code == "copy");
        Assert.True(preview.CopyAvailable);
        Assert.False(preview.AsCopy);
    }

    [Fact]
    public async Task AsCopy_DropsAlreadyHere_AddsANonBlockingCopyNote_AndSuggestsAFreeKey()
    {
        var (pc, file, key) = await AlphaWithFile();

        var preview = await pc.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct, asCopy: true);

        Assert.True(preview.CanImport);
        Assert.DoesNotContain(preview.Issues, i => i.Code == "already_here");
        var copy = Assert.Single(preview.Issues, i => i.Code == "copy");
        Assert.False(copy.Blocking);
        Assert.True(preview.AsCopy);
        Assert.True(preview.CopyAvailable);
        Assert.NotNull(preview.SuggestedKey);
        Assert.NotEqual(key, preview.SuggestedKey, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(preview.SuggestedKey, preview.FinalKey);
        // The key of the file is taken by the original: a note, not a block.
        Assert.Contains(preview.Issues, i => i.Code == "key_taken" && !i.Blocking);
    }

    [Fact]
    public async Task AsCopy_KeepsTheNameChecks_TheSameNameStillBlocksWithASuggestion()
    {
        var (pc, file, _) = await AlphaWithFile();

        var preview = await pc.Engine.ImportPreviewAsync(file, null, Ct, asCopy: true);

        Assert.False(preview.CanImport);
        Assert.Contains(preview.Issues, i => i.Code == "name_taken" && i.Blocking);
        Assert.Equal("Alpha (2)", preview.SuggestedName);

        var bad = await pc.Engine.ImportPreviewAsync(file, "a/b", Ct, asCopy: true);
        Assert.Contains(bad.Issues, i => i.Code == "bad_name" && i.Blocking);
    }

    [Fact]
    public async Task CopyAvailable_IsFalseWhereTheTeamIsNotHere_AndForAFileThatCannotBeRead()
    {
        var (_, file, _) = await AlphaWithFile();
        var other = await NewComputer("other");
        Assert.False((await other.Engine.ImportPreviewAsync(file, null, Ct)).CopyAvailable);

        var notZip = Path.Combine(_dir, "bad.yawble-team");
        File.WriteAllText(notZip, "not a zip");
        var bad = await other.Engine.ImportPreviewAsync(notZip, null, Ct, asCopy: true);
        Assert.False(bad.CopyAvailable);
        Assert.True(bad.AsCopy);
        Assert.False(bad.CanImport);
    }

    [Fact]
    public async Task ATypedKey_ThatBreaksTheRule_IsRefused_WithTheRuleText_AndAFreeSuggestion()
    {
        var (pc, file, _) = await AlphaWithFile();
        var other = await NewComputer("other");
        _ = pc;

        foreach (var typed in new[] { "1AB", "A", "TEAM", "B12", "has space" })
        {
            var preview = await other.Engine.ImportPreviewAsync(file, null, Ct, typed);
            var issue = Assert.Single(preview.Issues, i => i.Code == "bad_key");
            Assert.True(issue.Blocking);
            Assert.False(preview.CanImport);
            Assert.Null(preview.FinalKey);
            Assert.NotNull(preview.SuggestedKey);
            Assert.True(TeamKeys.IsValid(preview.SuggestedKey));
            TeamKeys.Normalize(typed, out var problem);
            Assert.Equal(problem, issue.Message);
        }
    }

    [Fact]
    public async Task ATypedKey_AnotherTeamHasAsItsKey_OrAsAnOldKey_IsRefused_ForACopyAndANormalImport()
    {
        var (pc, file, key) = await AlphaWithFile();
        var other = await NewComputer("other");
        var otherId = await other.Engine.CreateTeamAsync("Beta", ct: Ct);
        var betaKey = other.Text("SELECT key FROM teams WHERE id = $id;", ("$id", otherId))!;
        other.Exec("INSERT INTO team_key_aliases (key, team_id, retired_at) VALUES ('OLDK', $id, 't');", ("$id", otherId));

        foreach (var typed in new[] { betaKey, betaKey.ToLowerInvariant(), "OLDK", "oldk" })
        {
            var normal = await other.Engine.ImportPreviewAsync(file, null, Ct, typed);
            Assert.Contains(normal.Issues, i => i.Code == "key_taken" && i.Blocking);
            Assert.Null(normal.FinalKey);
            Assert.NotNull(normal.SuggestedKey);
            Assert.False(normal.CanImport);
        }

        // On the computer that has the original: a copy typed with the original's key is refused too.
        var asCopy = await pc.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct, key.ToLowerInvariant(), asCopy: true);
        Assert.Contains(asCopy.Issues, i => i.Code == "key_taken" && i.Blocking);
        Assert.False(asCopy.CanImport);
    }

    [Fact]
    public async Task AFreeTypedKey_IsTheFinalKey_InUpperCase_WithNoKeyIssue()
    {
        var (_, file, _) = await AlphaWithFile();
        var other = await NewComputer("other");

        var preview = await other.Engine.ImportPreviewAsync(file, null, Ct, " zz9 ");

        Assert.True(preview.CanImport);
        Assert.Equal("ZZ9", preview.FinalKey);
        Assert.DoesNotContain(preview.Issues, i => i.Code is "key_taken" or "bad_key");
        Assert.Null(preview.SuggestedKey);
    }

    [Fact]
    public async Task TheFilesKey_HeldByAnotherTeamAsAnOldKey_IsNoLongerFree_AndTheTeamGetsANewOne()
    {
        var (_, file, key) = await AlphaWithFile();
        var other = await NewComputer("other");
        var otherId = await other.Engine.CreateTeamAsync("Beta", ct: Ct);
        // Beta kept the file's key as an old key: the old preview, which looked only at keys, called it free.
        other.Exec("DELETE FROM team_key_aliases WHERE key = $k COLLATE NOCASE;", ("$k", key));
        other.Exec("INSERT INTO team_key_aliases (key, team_id, retired_at) VALUES ($k, $id, 't');", ("$k", key.ToUpperInvariant()), ("$id", otherId));

        var preview = await other.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.True(preview.CanImport);
        Assert.Contains(preview.Issues, i => i.Code == "key_taken" && !i.Blocking);
        Assert.NotEqual(key, preview.FinalKey, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(preview.FinalKey, preview.SuggestedKey);
    }

    [Fact]
    public async Task AFreeFileKey_IsTheFinalKey_AndNeedsNoSuggestionUnlessACopy()
    {
        var (_, file, key) = await AlphaWithFile();
        var other = await NewComputer("other");

        var preview = await other.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.Equal(key, preview.FinalKey);
        Assert.Null(preview.SuggestedKey);
        Assert.DoesNotContain(preview.Issues, i => i.Code == "key_taken");

        var copy = await other.Engine.ImportPreviewAsync(file, null, Ct, asCopy: true);
        Assert.Equal(key, copy.FinalKey);
        Assert.NotNull(copy.SuggestedKey);
    }

    [Fact]
    public async Task ThePreviewJson_CarriesTheFourNewFields_ForTheScreen()
    {
        var (pc, file, _) = await AlphaWithFile();

        var json = TeamRoutes.PreviewJson(await pc.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct, asCopy: true));

        Assert.True(json["copyAvailable"]!.GetValue<bool>());
        Assert.True(json["asCopy"]!.GetValue<bool>());
        Assert.False(string.IsNullOrEmpty(json["finalKey"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(json["suggestedKey"]!.GetValue<string>()));

        var refused = TeamRoutes.PreviewJson(await pc.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct, "1", asCopy: true));
        Assert.Null(refused["finalKey"]);
        Assert.False(string.IsNullOrEmpty(refused["suggestedKey"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ACopy_GivenTheCoresOwnSuggestedKey_ImportsWithThatKey_ViaApplyAndViaStart()
    {
        var (pc, file, key) = await AlphaWithFile();
        var suggested = (await pc.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct, asCopy: true)).SuggestedKey!;

        var checkedAgain = await pc.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct, suggested, asCopy: true);
        Assert.True(checkedAgain.CanImport);
        Assert.Equal(suggested, checkedAgain.FinalKey);
        Assert.DoesNotContain(checkedAgain.Issues, i => i.Code is "key_taken" or "bad_key");

        var applied = await pc.Engine.ImportTeamAsync(file, "Alpha (2)", Ct, newKey: suggested, asCopy: true);
        Assert.Equal(suggested, applied.Key);
        Assert.NotEqual(key, applied.Key, StringComparer.OrdinalIgnoreCase);

        var next = (await pc.Engine.ImportPreviewAsync(file, "Alpha (3)", Ct, asCopy: true)).SuggestedKey!;
        var opId = pc.Engine.StartImport(file, "Alpha (3)", newKey: next, asCopy: true);
        for (var i = 0; i < 200 && pc.Engine.BackgroundOps.List().Any(o => o.OpId == opId && o.State == "running"); i++) await Task.Delay(50, Ct);
        Assert.Equal("done", pc.Engine.BackgroundOps.List().Single(o => o.OpId == opId).State);
        Assert.Equal(next, pc.Text("SELECT key FROM teams WHERE name = 'Alpha (3)';"));
    }

    [Fact]
    public async Task ANormalImport_WhoseFileKeyIsTaken_AcceptsTheCoresOwnSuggestedKey()
    {
        var (_, file, key) = await AlphaWithFile();
        var other = await NewComputer("other");
        var beta = await other.Engine.CreateTeamAsync("Beta", ct: Ct);
        other.Exec("UPDATE teams SET key = $k WHERE id = $id;", ("$k", key), ("$id", beta));
        var preview = await other.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.True(preview.CanImport);
        var suggested = preview.SuggestedKey!;
        Assert.NotEqual(key, suggested, StringComparer.OrdinalIgnoreCase);

        var again = await other.Engine.ImportPreviewAsync(file, null, Ct, suggested);
        Assert.True(again.CanImport);
        Assert.Equal(suggested, again.FinalKey);
        var applied = await other.Engine.ImportTeamAsync(file, null, Ct, newKey: suggested);
        Assert.Equal(suggested, applied.Key);

        var opId = other.Engine.StartImport(file, "Alpha again", newKey: preview.SuggestedKey, asCopy: true);
        for (var i = 0; i < 200 && other.Engine.BackgroundOps.List().Any(o => o.OpId == opId && o.State == "running"); i++) await Task.Delay(50, Ct);
        // The key was taken by the first import: refused, nothing half-made.
        Assert.Equal("failed", other.Engine.BackgroundOps.List().Single(o => o.OpId == opId).State);
        Assert.Equal(2, other.Scalar("SELECT count(*) FROM teams;"));
    }

    [Fact]
    public async Task APreview_AskedWithTheCoresOwnSuggestedName_HasNoBlockingNameIssue()
    {
        var (pc, file, _) = await AlphaWithFile();
        var taken = await pc.Engine.ImportPreviewAsync(file, null, Ct, asCopy: true);
        Assert.Contains(taken.Issues, i => i.Code == "name_taken" && i.Blocking);

        var preview = await pc.Engine.ImportPreviewAsync(file, taken.SuggestedName, Ct, asCopy: true);

        Assert.True(preview.CanImport);
        Assert.DoesNotContain(preview.Issues, i => i.Blocking);
        Assert.DoesNotContain(preview.Issues, i => i.Code is "name_taken" or "branch_part_taken" or "bad_name");
    }

    [Fact]
    public async Task TheCopyNote_SaysOnlyWhatTheDialogDoesNot()
    {
        var (pc, file, _) = await AlphaWithFile();

        var preview = await pc.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct, asCopy: true);

        var note = Assert.Single(preview.Issues, i => i.Code == "copy");
        Assert.Equal("The copy gets its own key, folder, repositories and branches.", note.Message);
        Assert.DoesNotContain("paused", note.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Import_RefusesATypedKey_ThatIsTaken_OrBadKey_BeforeAnythingIsWritten()
    {
        var (_, file, _) = await AlphaWithFile();
        var other = await NewComputer("other");
        var otherId = await other.Engine.CreateTeamAsync("Beta", ct: Ct);
        var betaKey = other.Text("SELECT key FROM teams WHERE id = $id;", ("$id", otherId))!;

        var taken = await Assert.ThrowsAsync<BusRefusal>(() => other.Engine.ImportTeamAsync(file, null, Ct, newKey: betaKey.ToLowerInvariant()));
        Assert.Equal("key_taken", taken.Code);
        var bad = await Assert.ThrowsAsync<BusRefusal>(() => other.Engine.ImportTeamAsync(file, null, Ct, newKey: "9"));
        Assert.Equal("bad_key", bad.Code);
        Assert.Equal(1, other.Scalar("SELECT count(*) FROM teams;"));
    }

    [Fact]
    public async Task Import_WithATypedFreeKey_GivesTheTeamThatKey()
    {
        var (_, file, _) = await AlphaWithFile();
        var other = await NewComputer("other");

        var result = await other.Engine.ImportTeamAsync(file, null, Ct, newKey: "qq7");

        Assert.Equal("QQ7", result.Key);
        Assert.Equal("QQ7", other.Text("SELECT key FROM teams WHERE id = $id;", ("$id", result.TeamId)));
    }
}
