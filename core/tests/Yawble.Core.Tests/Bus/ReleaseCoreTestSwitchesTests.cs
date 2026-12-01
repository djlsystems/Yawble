using System.Diagnostics;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A Release core has no test runners: it is built here with -c Release, started as a real process with
/// YAWBLE_RUNNER=fake-complete and YAWBLE_FAKE_RUN_TICKS, says each is ignored, and runs a member's instruction
/// with its real runner. The member's CLI is no agent CLI, so the real runner (the launcher, or the core's
/// "no launcher" runner where it is off) fails the run at once and no agent ever starts; the fake one would have
/// completed it with a "fake run N done" handback.
/// </summary>
[Trait("Speed", "Slow")]
public class ReleaseCoreTestSwitchesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheIgnoredLine_IsTheOneTheShellAndTheTesterRelyOn()
    {
        Assert.Equal("YAWBLE_RUNNER=fake-complete is ignored: this build has no test runners",
            TestRunnerSwitches.IgnoredLine(BusHost.RunnerVariable, "fake-complete"));
        // The tests' own core is a Debug build: it has the test runners and logs nothing about them.
        Assert.True(TestRunnerSwitches.Available);
        var said = new List<string>();
        TestRunnerSwitches.LogIgnored(name => name == BusHost.RunnerVariable ? "fake-complete" : null, said.Add);
        Assert.Empty(said);
    }

    [Fact]
    public async Task AReleaseCore_IgnoresYawbleRunnerFake_AndRunsTheRealRunner()
    {
        var output = Directory.CreateTempSubdirectory("yawble-release-core-").FullName;
        try
        {
            await BuildReleaseCoreAsync(output);
            using var db = new TempDb();

            var seeding = new BusEngine(db.OpenStore(), new UnavailableRunner());
            await seeding.CreateTeamAsync("Rel", ct: Ct);
            await seeding.AddMemberAsync("Rel", "m1", cli: "not-an-agent-cli", ct: Ct);
            var root = (await seeding.PersonTellAsync("Rel", "m1", "a job", ct: Ct)).Seq;
            await seeding.DisposeAsync(); // never started: nothing pumped or admitted

            using var probe = db.OpenStore();
            var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var core = StartCore(Path.Combine(output, "yawble-core.dll"), db, log);
            try
            {
                await Wait.UntilAsync(() => probe.Runs().Any(r => r.CausationSeq == root && r.EndedAt is not null),
                    "m1's run to end", TimeSpan.FromSeconds(60));
                await Wait.UntilAsync(() => log.Any(l => l.Contains("YAWBLE_FAKE_RUN_TICKS=0 is ignored")),
                    "the core's start lines", TimeSpan.FromSeconds(30));
            }
            finally
            {
                core.StandardInput.Close();
                if (!core.WaitForExit(15_000)) core.Kill(entireProcessTree: true);
                core.Dispose();
            }

            Assert.Contains("YAWBLE_RUNNER=fake-complete is ignored: this build has no test runners", log);
            Assert.Contains("YAWBLE_FAKE_RUN_TICKS=0 is ignored: this build has no test runners", log);
            var run = Assert.Single(probe.Runs(), r => r.CausationSeq == root);
            TestContext.Current.SendDiagnosticMessage($"run {run.Id}: {run.State} {run.FailureClass} {run.Reason}");
            Assert.NotEqual("completed", run.State);
            Assert.DoesNotContain(probe.AllMessages(), m => m.Type == MessageTypes.Handback);
            Assert.DoesNotContain(probe.AllMessages(), m => m.Payload.Contains("fake run"));
        }
        finally
        {
            try { Directory.Delete(output, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The core as a release ships it: <c>-c Release</c>, into a folder of this test.</summary>
    private static async Task BuildReleaseCoreAsync(string output)
    {
        var project = Path.Combine(Yawble.Core.Tests.Gateway.Binaries.RepoRoot, "core", "src", "Yawble.Core", "Yawble.Core.csproj");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "build", project, "-c", "Release", "-o", output, "-nologo", "-v", "q",
                "-p:EnableSourceControlManagerQueries=false", "-p:EnableSourceLink=false",
            },
            Environment = { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" },
        };
        using var build = Process.Start(start)!;
        var stdout = build.StandardOutput.ReadToEndAsync(Ct);
        var stderr = build.StandardError.ReadToEndAsync(Ct);
        await build.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromMinutes(5), Ct);
        Assert.True(build.ExitCode == 0, $"the Release build of the core failed:\n{await stdout}\n{await stderr}");
    }

    private static Process StartCore(string dll, TempDb db, System.Collections.Concurrent.ConcurrentQueue<string> log)
    {
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { dll, "--ipc", IpcEndpoint.NewAddress(db.Dir), "--data-dir", db.Dir },
            Environment =
            {
                ["YAWBLE_IPC_TOKEN"] = token,
                [BusHost.RunnerVariable] = "fake-complete",
                [TestRunnerSwitches.TicksVariable] = "0",
                // Nothing of the person's own credential store is read or written.
                ["YAWBLE_CREDENTIAL_STORE"] = "file",
            },
        };
        CoreLaunch.IsolateCompanionHome(start); // never the real %APPDATA%\yawble-companion
        var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            log.Enqueue(e.Data);
            TestContext.Current.SendDiagnosticMessage("core: " + e.Data);
        };
        process.BeginErrorReadLine();
        process.OutputDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        return process;
    }
}
