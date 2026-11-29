using System.Text.Json.Nodes;
using Yawble.Core.Ops;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script on disk: its files, Save as a version with who saved it, history, restore, export, and what a Save
/// refuses. A temporary folder and a local git only.
/// </summary>
public sealed class ScriptFoldersTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-scripts-").FullName;
    private readonly ScriptFolders _folders;
    private const long Team = 3;

    public ScriptFoldersTests() => _folders = new ScriptFolders(Path.Combine(_dir, "scripts"), new HostGit(Path.Combine(_dir, "gitconfig-empty")));

    public void Dispose()
    {
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Task New(string key = "logger") =>
        _folders.CreateAsync(Team, key, ScriptManifest.New("Logger", "Logs."), "import { log } from 'yawble';\nlog('hi');\n", Ct);

    [Fact]
    public async Task ANewScript_HasItsManifestAndMainAsUnsavedFiles()
    {
        await New();
        Assert.True(_folders.Exists(Team, "logger"));
        Assert.Equal(["main.js", "script.json"], _folders.Files(Team, "logger").Select(f => f.Path));
        Assert.Equal("Logger", ScriptManifest.Parse(_folders.Read(Team, "logger", "script.json")).Name);
        Assert.True(await _folders.HasUnsavedAsync(Team, "logger", Ct));
        Assert.Empty(await _folders.HistoryAsync(Team, "logger", 10, Ct));
        await Assert.ThrowsAsync<ScriptProblem>(() => New());
        Assert.Throws<ScriptProblem>(() => _folders.FolderOf(Team, "Bad Key"));
    }

    [Fact]
    public async Task Save_RecordsTheSaver_AndHistoryListsNewestFirst()
    {
        await New();
        var first = await _folders.SaveAsync(Team, "logger", new ScriptSaver("person", "at this computer"), Ct);
        Assert.False(await _folders.HasUnsavedAsync(Team, "logger", Ct));
        Assert.Equal(first, await _folders.SaveAsync(Team, "logger", new ScriptSaver("person", "at this computer"), Ct)); // nothing changed

        _folders.Write(Team, "logger", "main.js", "// changed\n");
        _folders.Write(Team, "logger", "lib/pipes.js", "export const pipes = [];\n");
        Assert.True(await _folders.HasUnsavedAsync(Team, "logger", Ct));
        var second = await _folders.SaveAsync(Team, "logger", new ScriptSaver("cloud", "dana@example.test"), Ct);
        Assert.NotEqual(first, second);

        var history = await _folders.HistoryAsync(Team, "logger", 10, Ct);
        Assert.Equal([second, first], history.Select(v => v.Commit));
        Assert.Equal(("cloud", "dana@example.test", "lib/pipes.js, main.js changed"), (history[0].SaverKind, history[0].Who, history[0].Summary));
        Assert.Equal(("person", "at this computer", "Created"), (history[1].SaverKind, history[1].Who, history[1].Summary));
        await Assert.ThrowsAsync<ArgumentException>(() => _folders.SaveAsync(Team, "logger", new ScriptSaver("agent", "x"), Ct));
    }

    [Fact]
    public async Task Restore_PutsTheWorkingFilesBack_AndSavesNothing()
    {
        await New();
        var first = await _folders.SaveAsync(Team, "logger", new ScriptSaver("person", "p"), Ct);
        _folders.Write(Team, "logger", "main.js", "// second\n");
        _folders.Write(Team, "logger", "extra.js", "export {};\n");
        var second = await _folders.SaveAsync(Team, "logger", new ScriptSaver("person", "p"), Ct);

        await _folders.RestoreAsync(Team, "logger", first, Ct);
        Assert.Contains("log('hi')", _folders.Read(Team, "logger", "main.js"));
        Assert.DoesNotContain(_folders.Files(Team, "logger"), f => f.Path == "extra.js");
        Assert.True(await _folders.HasUnsavedAsync(Team, "logger", Ct));
        Assert.Equal(second, (await _folders.HistoryAsync(Team, "logger", 1, Ct))[0].Commit);
        await Assert.ThrowsAsync<ScriptProblem>(() => _folders.RestoreAsync(Team, "logger", "not-a-commit", Ct));
        await Assert.ThrowsAsync<ScriptProblem>(() => _folders.RestoreAsync(Team, "logger", "deadbeefdeadbeef", Ct));
    }

    [Fact]
    public async Task Export_OfASavedVersionLeavesOutUnsavedEdits_AndOfTheWorkingFilesHasThem()
    {
        await New();
        var saved = await _folders.SaveAsync(Team, "logger", new ScriptSaver("person", "p"), Ct);
        _folders.Write(Team, "logger", "main.js", "// unsaved\n");
        _folders.Write(Team, "logger", "lib/new.js", "export {};\n");

        var a = Path.Combine(_dir, "export-saved");
        await _folders.ExportAsync(Team, "logger", saved, a, Ct);
        Assert.Contains("log('hi')", File.ReadAllText(Path.Combine(a, "main.js")));
        Assert.False(File.Exists(Path.Combine(a, "lib", "new.js")));
        Assert.False(Directory.Exists(Path.Combine(a, ".git")));
        Assert.Equal(["main.js", "script.json"], Directory.GetFiles(a).Select(Path.GetFileName).Order());

        var b = Path.Combine(_dir, "export-working");
        await _folders.ExportAsync(Team, "logger", null, b, Ct);
        Assert.Equal("// unsaved\n", File.ReadAllText(Path.Combine(b, "main.js")));
        Assert.True(File.Exists(Path.Combine(b, "lib", "new.js")));
        Assert.False(Directory.Exists(Path.Combine(b, ".git")));
    }

    /// <summary>A script of nested folders: <paramref name="folders"/> folders two deep, and a file in every <paramref name="fileEvery"/>th one.</summary>
    private List<string> Nested(int folders, int fileEvery, string key = "logger")
    {
        var root = _folders.FolderOf(Team, key);
        var files = new List<string>();
        for (var i = 0; i < folders; i++)
        {
            var path = $"data/g{i / 50:000}/d{i:0000}";
            Directory.CreateDirectory(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
            if (i % fileEvery != 0) continue;
            File.WriteAllText(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar), "item.js"), $"export const n = {i};\n");
            files.Add(path + "/item.js");
        }
        return files;
    }

    [Fact]
    public async Task AFolderOfMoreThanAThousandEntries_IsListedAndCopiedWhole_ForARunAndForAWorkingCopy()
    {
        await New();
        // 1,300 folders and 260 files in them: every file sits deeper than the first thousand entries reach.
        var files = Nested(folders: 1300, fileEvery: 5);

        var listed = _folders.Files(Team, "logger");
        Assert.Equal(1300 + 26 + 1, listed.Count(f => f.Folder));
        Assert.Equal([.. files.Append("main.js").Append("script.json").Order(StringComparer.Ordinal)], listed.Where(f => !f.Folder).Select(f => f.Path).Order(StringComparer.Ordinal));

        var run = Path.Combine(_dir, "export-working");
        await _folders.ExportAsync(Team, "logger", null, run, Ct);
        var copy = Path.Combine(_dir, "copy");
        _folders.CopyWorkingFiles(Team, "logger", copy);
        foreach (var to in new[] { run, copy })
        {
            Assert.Equal(files.Count + 2, Directory.GetFiles(to, "*", SearchOption.AllDirectories).Length);
            Assert.Equal(1300 + 26 + 1, Directory.GetDirectories(to, "*", SearchOption.AllDirectories).Length);
            Assert.Equal("export const n = 1295;\n", File.ReadAllText(Path.Combine(to, "data", "g025", "d1295", "item.js")));
            Assert.False(Directory.Exists(Path.Combine(to, ".git")));
        }

        // The saved version holds every file too, and the 500-file limit counts the files past the first thousand entries.
        var saved = await _folders.SaveAsync(Team, "logger", new ScriptSaver("person", "p"), Ct);
        var version = Path.Combine(_dir, "export-saved");
        await _folders.ExportAsync(Team, "logger", saved, version, Ct);
        Assert.Equal(files.Count + 2, Directory.GetFiles(version, "*", SearchOption.AllDirectories).Length);
        Directory.CreateDirectory(Path.Combine(_folders.FolderOf(Team, "logger"), "more"));
        for (var i = files.Count + 2; i < ScriptFolders.MaxFiles; i++) File.WriteAllText(Path.Combine(_folders.FolderOf(Team, "logger"), "more", $"f{i}.js"), "");
        Assert.Contains("at most 500 files", Assert.Throws<ScriptProblem>(() => _folders.Write(Team, "logger", "one-too-many.js", "")).Message);
    }

    [Fact]
    public async Task AFolderPastTheHardLimit_IsRefusedWithTheLimit_AndNothingIsCopied()
    {
        Assert.Equal(20_000, ScriptFolders.MaxEntries);
        Assert.Equal(ScriptFolders.MaxEntries, _folders.EntryLimit);
        // The limit set to 1,200 for the test: 1,172 folders, the 25 folders above them and three files are 1,200 entries.
        var limited = new ScriptFolders(Path.Combine(_dir, "scripts"), new HostGit(Path.Combine(_dir, "gitconfig-empty"))) { EntryLimit = 1200 };
        await New();
        Nested(folders: 1172, fileEvery: 5000);
        Assert.Equal(1200, limited.Files(Team, "logger").Count); // at the limit: listed whole
        Nested(folders: 1173, fileEvery: 5000);

        var listing = Assert.Throws<ScriptProblem>(() => limited.Files(Team, "logger"));
        Assert.Contains("holds more than 1,200 files and folders", listing.Message);

        var run = Path.Combine(_dir, "export-working");
        Assert.Equal(listing.Message, (await Assert.ThrowsAsync<ScriptProblem>(() => limited.ExportAsync(Team, "logger", null, run, Ct))).Message);
        Assert.False(Directory.Exists(run));
        var copy = Path.Combine(_dir, "copy");
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, "kept.txt"), "kept");
        Assert.Throws<ScriptProblem>(() => limited.CopyWorkingFiles(Team, "logger", copy));
        Assert.Equal(["kept.txt"], Directory.GetFileSystemEntries(copy).Select(Path.GetFileName));
    }

    [Fact]
    public async Task APathOutsideTheFolder_IntoGit_OrThroughALink_IsRefused()
    {
        await New();
        foreach (var bad in new[] { "", " ", "../x.js", "a/../../x.js", "/etc/x", "C:/x.js", @"a\b.js", ".git/config", "lib/.GIT/x", "a/./b.js", "name.", "a\0b" })
            Assert.Throws<ScriptProblem>(() => _folders.Write(Team, "logger", bad, "x"));
        Assert.Throws<ScriptProblem>(() => _folders.Read(Team, "logger", "../../gitconfig-empty"));
        Assert.Throws<ScriptProblem>(() => _folders.Read(Team, "logger", "missing.js"));

        var linked = Path.Combine(_folders.FolderOf(Team, "logger"), "linked");
        Directory.CreateDirectory(linked);
        PathLinks.SeenAsLink.Value = p => string.Equals(p, linked, StringComparison.OrdinalIgnoreCase);
        try
        {
            Assert.Throws<ScriptProblem>(() => _folders.Write(Team, "logger", "linked/x.js", "x"));
            Assert.DoesNotContain(_folders.Files(Team, "logger"), f => f.Path.StartsWith("linked"));
        }
        finally { PathLinks.SeenAsLink.Value = null; }
    }

    [Fact]
    public async Task FilesCanBeRenamedAndDeleted_AndAFileOver1MbIsRefused()
    {
        await New();
        _folders.Write(Team, "logger", "a.js", "1");
        _folders.Rename(Team, "logger", "a.js", "lib/b.js");
        Assert.Equal("1", _folders.Read(Team, "logger", "lib/b.js"));
        Assert.Throws<ScriptProblem>(() => _folders.Rename(Team, "logger", "main.js", "lib/b.js"));
        _folders.DeleteFile(Team, "logger", "lib");
        Assert.Equal(["main.js", "script.json"], _folders.Files(Team, "logger").Select(f => f.Path));
        Assert.Throws<ScriptProblem>(() => _folders.Write(Team, "logger", "big.js", new string('x', ScriptFolders.MaxFileBytes + 1)));
        _folders.Delete(Team, "logger");
        Assert.False(_folders.Exists(Team, "logger"));
    }

    [Fact]
    public void AKeyComesFromAName() =>
        Assert.Equal(["build-check", "smoke-session-logger", "script"], new[] { "Build & check", "  Smoke session logger ", "!!!" }.Select(ScriptFolders.KeyFrom));

    // ------------------------------------------------------------------ what a Save refuses

    [Fact]
    public async Task Check_NamesTheFileAndLineOfASyntaxError_AMissingMain_AndAnIntegrationTheTeamLacks()
    {
        await New();
        var folder = _folders.FolderOf(Team, "logger");
        Assert.Empty(ScriptChecks.Check(folder, "ops", _ => true));

        _folders.Write(Team, "logger", "lib/pipes.js", "export const a = 1;\nconst = 2;\n");
        var syntax = Assert.Single(ScriptChecks.Check(folder, "ops", _ => true));
        Assert.Equal(("lib/pipes.js", 2), (syntax.File, syntax.Line));
        Assert.StartsWith("lib/pipes.js:2 ", syntax.Message);
        _folders.DeleteFile(Team, "logger", "lib");

        var manifest = ScriptManifest.New("Logger", "") with { Main = "start.js", Integrations = ["Texting", "Support Inbox"] };
        _folders.Write(Team, "logger", "script.json", manifest.ToJson());
        var problems = ScriptChecks.Check(folder, "ops", name => name == "Support Inbox");
        Assert.Equal(["the main file start.js is not there", "ops has no integration 'Texting'"], problems.Select(p => p.Message));

        _folders.Write(Team, "logger", "script.json", "{ not json");
        Assert.Contains("not valid JSON", Assert.Single(ScriptChecks.Check(folder, "ops", _ => true)).Message);
        File.Delete(Path.Combine(folder, "script.json"));
        Assert.Equal("the script has no script.json", Assert.Single(ScriptChecks.Check(folder, "ops", _ => true)).Message);
    }

    [Fact]
    public void ModuleSyntaxIsAccepted_TopLevelAwaitAndImportsToo()
    {
        Assert.Null(ScriptChecks.SyntaxError("import { tell, saved } from 'yawble';\nconst r = await tell('Dev', 'hi', { wait: true });\nexport default r;\n"));
        Assert.Equal(1, ScriptChecks.SyntaxError("function (")!.Value.Line);
    }

    // ------------------------------------------------------------------ script.json

    [Fact]
    public void AManifest_HasDefaults_RoundTrips_AndGivesARunItsSettings()
    {
        var m = ScriptManifest.Parse("""{ "name": "Logger" }""");
        Assert.Equal(("Logger", "", "main.js"), (m.Name, m.Description, m.Main));
        Assert.Equal(ScriptManifest.TriggerKinds, m.Triggers);
        Assert.Empty(m.Settings);

        var full = ScriptManifest.Parse("""
            { "name": "Logger", "description": "Logs.", "main": "start.js", "triggers": ["folder", "tell"], "input": "a file name",
              "settings": [ { "name": "threshold", "type": "float", "label": "Confidence", "default": 0.6 }, { "name": "folder", "type": "string" },
                            { "name": "perRun", "type": "int", "default": 5 } ],
              "integrations": ["Support Inbox"] }
            """);
        Assert.Equal(full, ScriptManifest.Parse(full.ToJson()), ManifestComparer.Instance);
        Assert.Equal(["folder", "tell"], full.Triggers);
        Assert.Equal("folder", full.Settings[1].Label);

        var values = full.Effective(new JsonObject { ["threshold"] = 0.8, ["perRun"] = "many", ["unknown"] = 1 });
        Assert.Equal(0.8, values["threshold"]!.GetValue<double>());
        Assert.Equal(5, values["perRun"]!.GetValue<int>()); // a stored value of the wrong type gives way to the default
        Assert.Null(values["folder"]);
        Assert.False(values.ContainsKey("unknown"));
    }

    [Theory]
    [InlineData("[]", "must be an object")]
    [InlineData("""{ "description": "x" }""", "needs a name")]
    [InlineData("""{ "name": "x", "main": "start.py" }""", "must be a .js file")]
    [InlineData("""{ "name": "x", "triggers": ["hourly"] }""", "is not a trigger kind")]
    [InlineData("""{ "name": "x", "settings": [ { "name": "a b" } ] }""", "letters, digits and _")]
    [InlineData("""{ "name": "x", "settings": [ { "name": "a" }, { "name": "a" } ] }""", "declared twice")]
    [InlineData("""{ "name": "x", "settings": [ { "name": "a", "type": "date" } ] }""", "use string, int, float or bool")]
    [InlineData("""{ "name": "x", "settings": [ { "name": "a", "type": "int", "default": 0.5 } ] }""", "is not a int")]
    [InlineData("""{ "name": "x", "integrations": "Mail" }""", "must be a list of names")]
    public void AManifestThatIsWrong_SaysWhat(string json, string expected) =>
        Assert.Contains(expected, Assert.Throws<ScriptProblem>(() => ScriptManifest.Parse(json)).Message);

    private sealed class ManifestComparer : IEqualityComparer<ScriptManifest>
    {
        public static readonly ManifestComparer Instance = new();
        public bool Equals(ScriptManifest? a, ScriptManifest? b) => a!.ToJson() == b!.ToJson();
        public int GetHashCode(ScriptManifest m) => m.ToJson().GetHashCode();
    }
}
