using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Integrations;

/// <summary>The words for a CLI the lookup does not find, and choosing the file: the checks run on a faked OS and files, so every case runs on any OS.</summary>
public sealed class CliNotFoundAndChoosePathTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Fake
    {
        public CliLookupOs Os = CliLookupOs.Mac;
        public string? Path = "/usr/bin:/bin";
        public string? PathExt;
        public HashSet<string> Files = [];
        public HashSet<string> Folders = [];
        public HashSet<string> Runnable = [];

        public CliLookupHost Host => new(Os, () => Path, () => PathExt, _ => [], _ => [], f => Files.Contains(f), d => Folders.Contains(d), f => Runnable.Contains(f));
    }

    // ------------------------------------------------------------------ the words

    [Fact]
    public void MacSaysWhereItLookedByNameAndDoesNotPrintThePathsFolders()
    {
        var f = new Fake { Path = "/secret/one:/secret/two" };
        var said = CliLookup.NotFoundSentence("gh", f.Host);
        Assert.Equal("Yawble did not find gh. It looked in the PATH Yawble started with, in /etc/paths and /etc/paths.d, and in /opt/homebrew/bin and /usr/local/bin. "
            + "You can choose its file in the Yawble window on this computer.", said);
        Assert.DoesNotContain("/secret", said);
        Assert.DoesNotContain("not installed", said);
    }

    [Fact]
    public void LinuxNamesItsOwnKnownFolders()
    {
        var said = CliLookup.NotFoundSentence("az", new Fake { Os = CliLookupOs.Linux }.Host);
        Assert.Equal("Yawble did not find az. It looked in the PATH Yawble started with, in /etc/paths and /etc/paths.d, and in /home/linuxbrew/.linuxbrew/bin and /usr/local/bin. "
            + "You can choose its file in the Yawble window on this computer.", said);
    }

    [Fact]
    public void WindowsSaysItLookedInTheFoldersOnPath_AndPrintsNoFolder()
    {
        var said = CliLookup.NotFoundSentence("gh", new Fake { Os = CliLookupOs.Windows, Path = @"C:\Users\someone\tools;;C:\Program Files\x\bin" }.Host);
        Assert.Equal("Yawble did not find gh. It looked in the folders on PATH. You can choose its file in the Yawble window on this computer.", said);
        Assert.DoesNotContain("someone", said);
        Assert.DoesNotContain(@"C:\", said);
        Assert.Contains("PATH, which lists no folders", CliLookup.NotFoundSentence("gh", new Fake { Os = CliLookupOs.Windows, Path = null }.Host));
    }

    [Fact]
    public void WithoutTheOffer_TheSentenceKeepsTheRest_OnWindowsAndMac()
    {
        Assert.Equal("Yawble did not find gh. It looked in the folders on PATH.", CliLookup.NotFoundSentence("gh", new Fake { Os = CliLookupOs.Windows, Path = @"C:\a" }.Host, offerChoosing: false));
        Assert.Equal("Yawble did not find gh. It looked in the PATH Yawble started with, in /etc/paths and /etc/paths.d, and in /opt/homebrew/bin and /usr/local/bin.",
            CliLookup.NotFoundSentence("gh", new Fake().Host, offerChoosing: false));
    }

    [Fact]
    public void BothFormsAreRecognisedAsNotFound_AndOtherTextIsNot()
    {
        var host = new Fake().Host;
        Assert.True(CliLookup.IsNotFoundSentence(CliLookup.NotFoundSentence("gh", host)));
        Assert.True(CliLookup.IsNotFoundSentence(CliLookup.NotFoundSentence("gh", host, offerChoosing: false)));
        Assert.False(CliLookup.IsNotFoundSentence("gh is not installed on this computer"));
        Assert.False(CliLookup.IsNotFoundSentence(null));
    }

    [Fact]
    public async Task TheRealHostRunnerAnswersAMissingCliWithTheSentenceTheProviderRecognises_AndNoOfferToChoose()
    {
        var r = await Yawble.Core.Teams.PullRequestProviders.RunOnHostAsync("yawble-nosuch-cli", Path.GetTempPath(), ["--version"], Ct);
        Assert.Equal(-1, r.ExitCode);
        Assert.True(CliLookup.IsNotFoundSentence(r.Stderr));
        Assert.Contains("yawble-nosuch-cli", r.Stderr);
        Assert.DoesNotContain("choose its file", r.Stderr);
    }

    [Fact]
    public void TheWordsAndTheSearchUseTheSameKnownFolders()
    {
        foreach (var os in new[] { CliLookupOs.Mac, CliLookupOs.Linux })
        {
            var host = new Fake { Os = os, Path = "" }.Host;
            var said = CliLookup.NotFoundSentence("gh", host);
            foreach (var folder in CliLookup.KnownFolders(os)) { Assert.Contains(folder, said); Assert.Contains(folder, CliLookup.Folders(host)); }
        }
    }

    // ------------------------------------------------------------------ the file checks

    [Theory]
    [InlineData(CliLookupOs.Mac, "gh", "/opt/homebrew/bin/gh")]
    [InlineData(CliLookupOs.Linux, "gh", "/home/me/bin/GH")]
    [InlineData(CliLookupOs.Mac, "az", "/usr/local/bin/Az")]
    public void AnExecutableFileOfTheCLIsNameIsAccepted_AnyLetterCase_OnMacAndLinux(CliLookupOs os, string name, string path)
    {
        var f = new Fake { Os = os, Files = [path], Runnable = [path] };
        Assert.Null(CliLookup.ChosenProblem(name, path, f.Host));
    }

    [Fact]
    public void MacAndLinuxRefuse_ARelativePath_AFolder_AMissingFile_ANotExecutableFile_AndAnotherName()
    {
        var f = new Fake { Files = ["/a/gh", "/a/other"], Folders = ["/a", "/a/gh-dir"], Runnable = ["/a/other"] };
        Assert.Contains("not a full path", CliLookup.ChosenProblem("gh", "bin/gh", f.Host));
        Assert.Contains("not a full path", CliLookup.ChosenProblem("gh", @"C:\a\gh", f.Host));
        Assert.Contains("is a folder", CliLookup.ChosenProblem("gh", "/a", f.Host));
        Assert.Contains("There is no file at /a/missing", CliLookup.ChosenProblem("gh", "/a/missing", f.Host));
        Assert.Equal("/a/gh is not an executable file", CliLookup.ChosenProblem("gh", "/a/gh", f.Host));
        Assert.Contains("is named other, which is not gh", CliLookup.ChosenProblem("gh", "/a/other", f.Host));
        Assert.Contains("is named gh, which is not gh-extra", CliLookup.ChosenProblem("gh-extra", "/a/gh", f.Host));
    }

    [Fact]
    public void WindowsNeedsTheNameWithAPathExtEnding_AnyLetterCase_AndDoesNotCheckAnExecuteBit()
    {
        var f = new Fake { Os = CliLookupOs.Windows, PathExt = ".EXE;.CMD", Files = [@"C:\t\GH.EXE", @"C:\t\gh.cmd", @"C:\t\gh", @"C:\t\gh.ps1", @"C:\t\x.exe"] };
        Assert.Null(CliLookup.ChosenProblem("gh", @"C:\t\GH.EXE", f.Host));
        Assert.Null(CliLookup.ChosenProblem("gh", @"C:\t\gh.cmd", f.Host));
        Assert.Contains("is named gh,", CliLookup.ChosenProblem("gh", @"C:\t\gh", f.Host));
        Assert.Contains("is named gh.ps1,", CliLookup.ChosenProblem("gh", @"C:\t\gh.ps1", f.Host));
        Assert.Contains("is named x.exe,", CliLookup.ChosenProblem("gh", @"C:\t\x.exe", f.Host));
        Assert.Contains("not a full path", CliLookup.ChosenProblem("gh", "/t/gh.exe", f.Host));
        Assert.Contains("not a full path", CliLookup.ChosenProblem("gh", @"t\gh.exe", f.Host));
        Assert.Contains("There is no file", CliLookup.ChosenProblem("gh", @"C:\t\none\gh.exe", f.Host));
    }

    // ------------------------------------------------------------------ the call

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public IntegrationService Service;

        public Rig()
        {
            var engine = new BusEngine(Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
            Service = new IntegrationService(Db.ConnectionString, engine);
        }

        public Task<JsonNode?> Rpc(string method, JsonObject p) => Service.DispatchAsync(method, p, Ct);

        public async Task<JsonNode?> AsWindow(string method, JsonObject p)
        {
            using (Actor.Use(Actor.Window)) return await Rpc(method, p);
        }

        public long Rows(string name) => Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM integrations WHERE name = '{name}' AND path IS NOT NULL"));

        private object? Scalar(string sql)
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        public string? StoredPath(string name) => Scalar($"SELECT path FROM integrations WHERE name = '{name}'") as string;

        public ValueTask DisposeAsync() { Db.Dispose(); return ValueTask.CompletedTask; }
    }

    private const string Nosuch = "yawble-nosuch-cli";

    [Fact]
    public async Task DetectAndEnable_RefuseWithCliNotFound_AndTheSentence()
    {
        await using var rig = new Rig();
        foreach (var method in new[] { "integrations.detect", "integrations.enable" })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc(method, new JsonObject { ["name"] = Nosuch, ["all"] = true }));
            Assert.Equal(("cli_not_found", CliLookup.NotFoundSentence(Nosuch)), (e.Code, e.Message));
        }
        // other bad parameters stay bad_params
        var bad = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc("integrations.detect", new JsonObject { ["name"] = "bad name!" }));
        Assert.Equal("bad_params", bad.Code);
    }

    [Fact]
    public async Task Discover_SaysTheSameSentence()
    {
        await using var rig = new Rig();
        var e = await Assert.ThrowsAsync<ArgumentException>(() => rig.Service.Discover.DiscoverAsync(Nosuch, null, null, Ct));
        Assert.Equal(CliLookup.NotFoundSentence(Nosuch), e.Message);
    }

    private static string RealFile(Rig rig, string name)
    {
        string path;
        if (OperatingSystem.IsWindows())
        {
            path = Path.Combine(rig.Db.Dir, name + ".cmd");
            File.WriteAllText(path, "@echo off\r\necho ran %*\r\n");
        }
        else
        {
            path = Path.Combine(rig.Db.Dir, name);
            File.WriteAllText(path, "#!/bin/sh\necho ran \"$@\"\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    [Fact]
    public async Task ChoosePath_FromTheWindow_StoresThePath_AnswersAsDetectDoes_AndOffersItToNoTeam()
    {
        await using var rig = new Rig();
        var path = RealFile(rig, "fkchoose");
        var answer = (await rig.AsWindow("integrations.choosePath", new JsonObject { ["name"] = "fkchoose", ["path"] = path }))!.AsObject();
        Assert.Equal(["name", "path", "version", "status"], answer.Select(kv => kv.Key));
        Assert.Equal(("fkchoose", path), (answer["name"]!.GetValue<string>(), answer["path"]!.GetValue<string>()));
        Assert.Equal(path, rig.StoredPath("fkchoose"));
        var row = (await rig.AsWindow("integrations.list", new JsonObject()))!["integrations"]!.AsArray().Single(r => r!["name"]!.GetValue<string>() == "fkchoose")!;
        Assert.False(row["enabled"]!.GetValue<bool>());
        Assert.Empty(row["teams"]!.AsArray());
    }

    [Fact]
    public async Task ChoosePath_RefusesWithNothingStored()
    {
        await using var rig = new Rig();
        var real = RealFile(rig, "fkbad");
        string[] paths = ["fkbad", Path.Combine(rig.Db.Dir, "missing.cmd"), rig.Db.Dir, Path.Combine(rig.Db.Dir, "other.cmd")];
        File.WriteAllText(paths[3], "@echo off\r\n");
        foreach (var path in paths)
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.AsWindow("integrations.choosePath", new JsonObject { ["name"] = "fkbad", ["path"] = path }));
            Assert.Equal("bad_params", e.Code);
        }
        // a name CheckAddable refuses
        var named = await Assert.ThrowsAsync<RpcException>(() => rig.AsWindow("integrations.choosePath", new JsonObject { ["name"] = "bad name!", ["path"] = real }));
        Assert.Equal("bad_params", named.Code);
        Assert.Equal(0, rig.Rows("fkbad"));
    }

    [Fact]
    public async Task ChoosePath_ARefusedFileOnAFakedMac_IsRefusedBeforeAnythingStarts_AndAProgramThatCannotStartStoresNothing()
    {
        await using var rig = new Rig();
        var f = new Fake { Files = ["/x/fkmac", "/x/fknoexec"], Runnable = ["/x/fkmac"] };
        rig.Service.ChooseHost = f.Host;
        var noExec = await Assert.ThrowsAsync<RpcException>(() => rig.AsWindow("integrations.choosePath", new JsonObject { ["name"] = "fknoexec", ["path"] = "/x/fknoexec" }));
        Assert.Equal(("bad_params", "/x/fknoexec is not an executable file"), (noExec.Code, noExec.Message));
        // the file passes the faked checks but there is no such file on this computer: it cannot start
        var gone = await Assert.ThrowsAsync<RpcException>(() => rig.AsWindow("integrations.choosePath", new JsonObject { ["name"] = "fkmac", ["path"] = "/x/fkmac" }));
        Assert.Equal("bad_params", gone.Code);
        Assert.Contains("could not be started", gone.Message);
        Assert.Equal(0, rig.Rows("fkmac") + rig.Rows("fknoexec"));
    }

    [Fact]
    public async Task ChoosePath_IsRefusedToEveryCallerButTheWindow()
    {
        await using var rig = new Rig();
        var path = RealFile(rig, "fkwho");
        var p = () => new JsonObject { ["name"] = "fkwho", ["path"] = path };
        Actor?[] others = [null, Actor.CloudViewer("v", "full"), Actor.CloudViewer("v", "read"), Actor.ExternalClient("c"), new Actor(Actor.Concierge, "u"), new Actor(Actor.Trigger, "u")];
        foreach (var actor in others)
        {
            using var _ = actor is null ? null : Actor.Use(actor);
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc("integrations.choosePath", p()));
            Assert.Equal(("forbidden", actor is { Via: Actor.Cloud } ? RemoteAccess.ChoosePathRefusal : RemoteAccess.ChoosePathNotTheWindowRefusal), (e.Code, e.Message));
        }
        Assert.Equal(0, rig.Rows("fkwho"));
    }

    // ------------------------------------------------------------------ the Cloud Link

    [Fact]
    public void ChoosePath_IsRefusedToACloudViewerAtEveryAccess_AndIsNotOnTheAllowList()
    {
        var p = new JsonObject { ["name"] = "gh", ["path"] = "/opt/homebrew/bin/gh" };
        Assert.False(RemoteAccess.OnAllowList("integrations.choosePath"));
        Assert.Equal(RemoteAccess.ChoosePathRefusal, RemoteAccess.Refusal("integrations.choosePath", p, RemoteAccess.Full));
        Assert.Equal(RemoteAccess.ChoosePathRefusal, RemoteAccess.Refusal("integrations.choosePath", null, RemoteAccess.Full));
        // a read-only viewer's change call is refused first, as every change is
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("integrations.choosePath", p, RemoteAccess.Read));
        // the neighbours are not touched
        Assert.Null(RemoteAccess.Refusal("integrations.detect", new JsonObject { ["name"] = "gh" }, RemoteAccess.Full));
        Assert.NotEqual(RemoteAccess.ChoosePathRefusal, RemoteAccess.ChoosePathNotTheWindowRefusal);
    }
}
