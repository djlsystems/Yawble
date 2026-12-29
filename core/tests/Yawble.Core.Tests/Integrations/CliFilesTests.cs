using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Concierge;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// The file kept for a CLI (integrations.path) is the one pull requests and the Concierge start while it is there, else the
/// lookup's. The programs are small scripts this test writes in its own folders; no gh, glab or az of the computer is needed.
/// </summary>
public sealed class CliFilesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Made = "yawble-made-up-cli";

    private readonly TempDb _db = new();

    public void Dispose() => _db.Dispose();

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_db.Dir, name)).FullName;

    /// <summary>A script that says its word, its arguments and the no-prompt variable of gh. Its folder has a space.</summary>
    internal static string Script(string folder, string name, string word, string? windows = null, string? unix = null)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".cmd" : name);
        if (OperatingSystem.IsWindows()) File.WriteAllText(path, "@echo off\r\n" + (windows ?? $"echo {word} %* [%GH_PROMPT_DISABLED%]") + "\r\n");
        else
        {
            File.WriteAllText(path, "#!/bin/sh\n" + (unix ?? $"echo \"{word} $* [$GH_PROMPT_DISABLED]\"") + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private void Exec(string sql, string name, string path) => Exec(_db.ConnectionString, sql, name, path);

    private static void Exec(string connectionString, string sql, string name, string path)
    {
        using var c = new SqliteConnection(connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$p", path);
        cmd.ExecuteNonQuery();
    }

    internal static void Store(string connectionString, string name, string path) =>
        Exec(connectionString, "INSERT INTO integrations (kind, name, path, created_at, updated_at) VALUES ('cli', $n, $p, '2026-01-01', '2026-01-01');", name, path);

    private void Store(string name, string path) => Store(_db.ConnectionString, name, path);

    /// <summary>The files over this test's database, with a lookup that has only <paramref name="folder"/> on PATH.</summary>
    private CliFiles Files(string folder, string? connectionString = null) =>
        new(connectionString ?? _db.ConnectionString, CliLookupHost.ForThisComputer with { PathVariable = () => folder });

    // ------------------------------------------------------------------ which file

    [Fact]
    public void TheStoredFileComesFirst_InAnyLetterCase_AndADeletedOneLeavesTheLookup()
    {
        var onPath = Script(Folder("on path"), Made, "path");
        var files = Files(Folder("on path"));
        Assert.Equal(onPath, files.Find(Made), ignoreCase: true); // nothing stored
        var stored = Script(Folder("odd place"), Made, "stored");
        Store(Made, stored);                                     // chosen after the start: the same object sees it
        Assert.Equal(stored, files.Find(Made));
        Assert.Equal(stored, files.Find(Made.ToUpperInvariant()));
        File.Delete(stored);
        Assert.Null(files.Stored(Made));
        Assert.Equal(onPath, files.Find(Made), ignoreCase: true);
    }

    [Fact]
    public void IsInstalled_CountsTheStoredFile_AndTheLookupsWhenItIsGone()
    {
        var files = Files(Folder("empty"));
        Assert.False(PullRequestProviders.IsInstalled(Made, files));
        var stored = Script(Folder("odd place"), Made, "stored");
        Store(Made.ToUpperInvariant(), stored);
        Assert.True(PullRequestProviders.IsInstalled(Made, files));
        File.Delete(stored);
        Assert.False(PullRequestProviders.IsInstalled(Made, files));
        Script(Folder("empty"), Made, "path");
        Assert.True(PullRequestProviders.IsInstalled(Made, files));
    }

    [Fact]
    public void AnMcpServerOfTheSameName_IsNotTheClisFile()
    {
        var server = Script(Folder("server"), Made, "server");
        Exec("INSERT INTO mcp_servers (name, command, created_at, updated_at) VALUES ($n, $p, '2026-01-01', '2026-01-01');", Made, server);
        var files = Files(Folder("empty"));
        Assert.Null(files.Find(Made));
        var stored = Script(Folder("odd place"), Made, "stored");
        Store(Made, stored);
        Assert.Equal(stored, files.Find(Made));
    }

    [Fact]
    public void ADatabaseThatCannotBeRead_LeavesTheLookup()
    {
        var onPath = Script(Folder("on path"), Made, "path");
        var garbage = Path.Combine(_db.Dir, "garbage.db");
        File.WriteAllText(garbage, new string('x', 5000));
        var empty = Path.Combine(_db.Dir, "empty.db");
        File.WriteAllBytes(empty, []);
        var missing = Path.Combine(_db.Dir, "missing.db");
        foreach (var connection in new[] { $"Data Source={garbage};Pooling=False", $"Data Source={empty};Pooling=False", $"Data Source={missing};Pooling=False", "no such = setting" })
        {
            Assert.Equal(onPath, Files(Folder("on path"), connection).Find(Made), ignoreCase: true);
        }
        Assert.False(File.Exists(missing)); // reading makes no database
    }

    // ------------------------------------------------------------------ the runners

    [Fact]
    public async Task BothRunnersStartTheStoredScript_WithItsArgumentsAndNoPrompt_AsSoonAsItIsChosen()
    {
        var files = Files(Folder("empty"));
        var run = PullRequestProviders.HostRunner(files);
        Assert.Equal((-1, CliLookup.NotFoundSentence(Made, files.Host)), ((await run(Made, _db.Dir, ["x"], Ct)) is var none ? (none.ExitCode, none.Stderr) : default));
        Store(Made, Script(Folder("odd place"), Made, "made"));
        Store("GH", Script(Folder("odd place"), "gh", "hub"));

        var made = await run(Made, _db.Dir, ["pr", "list"], Ct);
        Assert.Equal((0, "made pr list []"), (made.ExitCode, made.Stdout));
        var gh = await run("gh", _db.Dir, ["pr", "list"], Ct);
        Assert.Equal((0, "hub pr list [1]"), (gh.ExitCode, gh.Stdout));
        var concierge = await HostGh.RunAsync(files, _db.Dir, ["pr", "view", "7"], Ct);
        Assert.Equal((0, "hub pr view 7 [1]"), (concierge.ExitCode, concierge.Stdout));
    }

    [Fact]
    public async Task ADeletedStoredFile_LeavesTheLookupToBothRunners()
    {
        // az: the CLI whose script the lookup's file is started from on every OS.
        Script(Folder("on path"), "az", "path");
        var files = Files(Folder("on path"));
        var az = Script(Folder("odd place"), "az", "stored");
        var gh = Script(Folder("odd place"), "gh", "stored");
        Store("az", az);
        Store("gh", gh);
        var run = PullRequestProviders.HostRunner(files);
        Assert.StartsWith("stored x", (await run("az", _db.Dir, ["x"], Ct)).Stdout);
        File.Delete(az);
        File.Delete(gh);
        Assert.StartsWith("path x", (await run("az", _db.Dir, ["x"], Ct)).Stdout);

        // gh, whether this computer has one or not: the same answer as with nothing stored.
        var nothing = new CliFiles(null, files.Host);
        var expected = await HostGh.RunAsync(nothing, _db.Dir, ["--version"], Ct);
        var r = await HostGh.RunAsync(files, _db.Dir, ["--version"], Ct);
        Assert.Equal((expected.ExitCode, expected.Stdout, expected.Stderr), (r.ExitCode, r.Stdout, r.Stderr));
        Assert.DoesNotContain("stored", r.Stdout);
    }

    [Fact]
    public async Task TheOutputIsReadAsUtf8()
    {
        var folder = Folder("odd place");
        File.WriteAllText(Path.Combine(folder, "answer.txt"), "Añadir ✓");
        Store(Made, Script(folder, Made, "", "type \"%~dp0answer.txt\"", "cat \"$(dirname \"$0\")/answer.txt\""));
        Assert.Equal("Añadir ✓", (await PullRequestProviders.HostRunner(Files(Folder("empty")))(Made, _db.Dir, [], Ct)).Stdout);
    }

    [Fact]
    public async Task AStoredFileThatCannotStart_SaysSo_WithoutItsPath()
    {
        var path = Path.Combine(Folder("odd place"), OperatingSystem.IsWindows() ? Made + ".exe" : Made);
        File.WriteAllText(path, "not a program");
        Store(Made, path);
        var r = await PullRequestProviders.HostRunner(Files(Folder("empty")))(Made, _db.Dir, [], Ct);
        Assert.Equal(-1, r.ExitCode);
        Assert.StartsWith($"{Made} could not be started from the file kept for it: ", r.Stderr);
        Assert.DoesNotContain("odd place", r.Stderr);
        Assert.False(CliLookup.IsNotFoundSentence(r.Stderr));
    }

    // ------------------------------------------------------------------ Windows: .cmd files

    [Fact]
    public async Task Windows_AStoredCmd_RefusesTextTheCommandShellReads_WithTheReason_AndStartsNothing()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("a .cmd is only on Windows");
        var ran = Path.Combine(_db.Dir, "ran.txt");
        Store("gh", Script(Folder("odd place"), "gh", "", $"echo ran>> \"{ran}\""));
        var files = Files(Folder("empty"));
        foreach (var body in new[] { "one & echo two", "one\ntwo", "one\r\ntwo", "100%", "say \"x\"", "a | b", "a > b" })
        {
            string[] args = ["pr", "create", "--title", "T", "--body", body];
            foreach (var r in new[] { await PullRequestProviders.HostRunner(files)("gh", _db.Dir, args, Ct), await HostGh.RunAsync(files, _db.Dir, args, Ct) })
            {
                Assert.Equal(-1, r.ExitCode);
                Assert.StartsWith("gh was not started: an argument holds a character the command shell would read as syntax", r.Stderr);
            }
            var prs = PullRequestProviders.For(RepoProviderKind.GitHub, PullRequestProviders.HostRunner(files))!;
            var e = await Assert.ThrowsAsync<ArgumentException>(() => prs.OpenAsync(_db.Dir, "h", "main", "T", body, Ct));
            Assert.Contains("an argument holds a character the command shell would read as syntax", e.Message);
        }
        Assert.False(File.Exists(ran));
        await HostGh.RunAsync(files, _db.Dir, ["pr", "create", "--body", "plain words"], Ct);
        Assert.True(File.Exists(ran));
    }

    [Fact]
    public async Task Windows_ACmdOnPath_IsFoundButDoesNotStartByItsName_SoAzStartsFromTheFileTheLookupFound()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("a .cmd is only on Windows");
        const string name = "yawblefakecmdonly";
        var folder = Folder("on path");
        Script(folder, name, "ran");
        var old = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", old + Path.PathSeparator + folder);
            Assert.True(PullRequestProviders.IsInstalled(name, CliFiles.LookupOnly));
            // By its name Windows looks for an .exe only.
            var byName = await PullRequestProviders.HostRunner(CliFiles.LookupOnly)(name, _db.Dir, ["x"], Ct);
            Assert.Equal((-1, true), (byName.ExitCode, CliLookup.IsNotFoundSentence(byName.Stderr)));
        }
        finally { Environment.SetEnvironmentVariable("PATH", old); }

        Script(folder, "az", "azure");
        var az = await PullRequestProviders.HostRunner(Files(folder))("az", _db.Dir, ["repos", "pr", "list"], Ct);
        Assert.Equal((0, "azure repos pr list []"), (az.ExitCode, az.Stdout));
        var refused = await PullRequestProviders.HostRunner(Files(folder))("az", _db.Dir, ["--description", "a & b"], Ct);
        Assert.StartsWith("az was not started: an argument holds a character", refused.Stderr);
    }

    [Fact]
    public void StartName_OnWindows_IsTheFoundCmdForAzOnly_AndTheNameForAnExe()
    {
        CliLookupHost Host(params string[] there) => new(CliLookupOs.Windows, () => @"C:\t", () => ".EXE;.CMD", _ => [], _ => [], f => there.Contains(f), _ => true);
        Assert.Equal(@"C:\t\az.cmd", CliLookup.StartName("az", Host(@"C:\t\az.cmd")));
        Assert.Equal("az", CliLookup.StartName("az", Host(@"C:\t\az.exe", @"C:\t\az.cmd")));
        Assert.Equal("az", CliLookup.StartName("az", Host()));
        Assert.Equal("gh", CliLookup.StartName("gh", Host(@"C:\t\gh.cmd")));
        Assert.Equal("glab", CliLookup.StartName("glab", Host(@"C:\t\glab.cmd")));
    }
}
