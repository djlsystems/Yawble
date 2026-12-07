using System.Diagnostics;
using Xunit;
using Yawble.Core.Launch;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The run scope on a real Linux host with a systemd user manager: a small test program (a shell script this test writes
/// into its own temp folder) is put in a real run scope the way a sandbox is, is listed in it, and the scope goes when
/// the session ends. Elsewhere (Windows, macOS, a Linux host without a user manager) the test says why it is skipped.
/// </summary>
public class RunScopesRealHostTests
{
    private static RunScopes Host()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("the systemd run scope is Linux only");
        var scopes = RunScopes.ForThisHost;
        if (!scopes.HasScopes) Assert.Skip("this host has no systemd user manager the core can use");
        return scopes;
    }

    private static Process StartScript(string body)
    {
        var folder = Directory.CreateTempSubdirectory("scopes-").FullName;
        var script = Path.Combine(folder, "run.sh");
        File.WriteAllText(script, body);
        var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(script);
        return Process.Start(info)!;
    }

    [Fact]
    public void AProgramInItsScope_IsListedThere_AndTheScopeGoesWithTheSession()
    {
        var scopes = Host();
        var session = scopes.Begin();
        using var run = StartScript("sleep 2\necho fine\n");
        session.Attach(run.Id);
        var scope = Assert.IsType<ScopeSession>(session);
        Assert.Contains(run.Id, scope.ProcessIds() ?? []);
        Assert.True(run.WaitForExit(TimeSpan.FromSeconds(30)));
        session.Dispose();
        var state = new SystemRunScopeHost().Run(["systemctl", "--user", "show", "--property=LoadState", "--value", scope.Unit]).Stdout.Trim();
        Assert.Equal("not-found", state);
    }
}
