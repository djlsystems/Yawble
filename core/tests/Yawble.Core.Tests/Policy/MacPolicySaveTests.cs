using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// Saving a policy on macOS: every save's dry run compiles a sample macOS run, and a macOS run's own temp folder lives
/// under the per-user temp folder, so the policy screens' layouts must carry one (as a launch's do). Before, every
/// global policy save on a Mac was refused ("a macOS run needs the per-user temp folder"). A database only; no run starts.
/// </summary>
public sealed class MacPolicySaveTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly PolicyStore _policies;
    private readonly long _member;

    public MacPolicySaveTests()
    {
        // The app's store: every save compiles a sample run through the sandbox (CoreServices).
        _policies = new PolicyStore(_db.ConnectionString, PolicyStore.ThroughSandbox);
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var t = c.CreateCommand();
        t.CommandText = "INSERT INTO teams (name, created_at) VALUES ('MacOS Deploy', '2026-12-01T00:00:00Z') RETURNING id;";
        var team = (long)t.ExecuteScalar()!;
        using var m = c.CreateCommand();
        m.CommandText = $"INSERT INTO members (team_id, name, role, created_at) VALUES ({team}, 'Manager', 'manager', '2026-12-01T00:00:00Z') RETURNING id;";
        _member = (long)m.ExecuteScalar()!;
    }

    public void Dispose() => _db.Dispose();

    private static readonly MemberRow Manager = new(1, 1, "MacOS Deploy", "Manager", "manager", "claude", "", "", "");

    [Fact]
    public void AMacOSSaveCompiles_WithTheUserTempFolder_AndIsRefusedWithoutIt()
    {
        // The sandbox's dry run checks a macOS run's paths with this host's rules: it runs on a POSIX host (Linux, macOS).
        if (OperatingSystem.IsWindows()) return;
        var mac = PolicyFixtures.Layout(TargetOs.MacOS, AgentCli.Claude);
        Assert.NotNull(mac.UserTempDir);
        _policies.SaveGlobal(_policies.GetGlobal() with { Network = new NetworkPolicy(["api.github.com"]) }, mac);
        Assert.Contains("api.github.com", _policies.GetGlobal().Network.AllowHosts);
        _policies.SaveOverride(_member, new PolicyPatch(Network: new NetworkPatch(["api.github.com"])), mac);

        // What the policy screens gave before: a macOS layout without it, which every save's dry run refused.
        var e = Assert.ThrowsAny<Exception>(() => _policies.SaveGlobal(_policies.GetGlobal() with { Network = new NetworkPolicy(["api.github.com", "example.com"]) }, mac with { UserTempDir = null }));
        Assert.Contains("DARWIN_USER_TEMP_DIR", e.Message);
    }

    [Fact]
    public void ThePolicyScreensLayouts_CarryThePerUserTempFolder_OnMacOSOnly()
    {
        // MemberLayouts resolves its folders with this host's path rules, so its macOS layouts are built on a POSIX host.
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(new MemberLayouts(@"C:\Users\pat\AppData\Local\Yawble\data", @"C:\Program Files\Yawble", @"C:\Users\pat", TargetOs.Windows).Sample([Manager]).UserTempDir);
            return;
        }
        var mac = new MemberLayouts("/Users/pat/Library/Application Support/Yawble/data", "/Applications/Yawble.app/Contents/Resources", "/Users/pat",
            TargetOs.MacOS, userTempDir: "/private/var/folders/ab/cdef/T");
        Assert.Equal("/private/var/folders/ab/cdef/T", mac.Sample([Manager]).UserTempDir);
        Assert.Equal("/private/var/folders/ab/cdef/T", mac.For(Manager, [Manager]).UserTempDir);
        _policies.SaveGlobal(_policies.GetGlobal() with { Network = new NetworkPolicy(["api.github.com"]) }, mac.Sample([Manager]));
        // Where the per-user temp folder cannot be read (not a Mac), the dry run uses the stand-in.
        if (!OperatingSystem.IsMacOS())
            Assert.Equal(MemberLayouts.MacTempStandIn, new MemberLayouts("/Users/pat/Library/Application Support/Yawble/data", "/Applications/Yawble.app/Contents/Resources", "/Users/pat", TargetOs.MacOS).Sample([Manager]).UserTempDir);
        Assert.Null(new MemberLayouts("/home/pat/.local/share/yawble/data", "/opt/yawble", "/home/pat", TargetOs.Linux).Sample([Manager]).UserTempDir);
    }
}
