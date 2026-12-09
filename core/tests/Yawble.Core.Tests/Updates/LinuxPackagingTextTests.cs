using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Updates;

/// <summary>
/// The files in packaging/linux go into the Linux release tarball as they are, and install.sh's --help and the
/// AppArmor profile header show their text to the person. They describe a release, so they never call it a
/// "dev build" or "unsigned". The AppArmor profile keeps its `profile yawble "$here/yawble"` line: uninstall.sh and
/// yawble-launch.sh find an install's profile by that quoted path, never by the header. These tests read the files
/// as text; no shell runs.
/// </summary>
public sealed class LinuxPackagingTextTests
{
    private static string LinuxDir => Path.Combine(Binaries.RepoRoot, "packaging", "linux");

    [Fact]
    public void NoLinuxPackagingFile_SaysDevBuildOrUnsigned()
    {
        var files = Directory.EnumerateFiles(LinuxDir, "*", SearchOption.AllDirectories).ToList();
        Assert.Contains(files, f => Path.GetFileName(f) == "install.sh");
        Assert.Contains(files, f => Path.GetFileName(f) == "install-apparmor.sh");
        var problems = files
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, line, i)))
            .Where(x => x.line.Contains("dev build", StringComparison.OrdinalIgnoreCase)
                        || x.line.Contains("unsigned", StringComparison.OrdinalIgnoreCase))
            .Select(x => $"{Path.GetRelativePath(Binaries.RepoRoot, x.f)}:{x.i + 1}: {x.line.Trim()}")
            .ToList();
        Assert.True(problems.Count == 0,
            "the Linux release files must not say \"dev build\" or \"unsigned\":\n" + string.Join("\n", problems));
    }

    [Fact]
    public void TheAppArmorProfile_KeepsTheQuotedPathLine_ThatUninstallAndTheLauncherMatchOn()
    {
        var install = File.ReadAllText(Path.Combine(LinuxDir, "install-apparmor.sh"));
        var start = install.IndexOf("<<EOF", StringComparison.Ordinal);
        Assert.True(start >= 0, "install-apparmor.sh has no <<EOF heredoc");
        var end = install.IndexOf("\nEOF", start, StringComparison.Ordinal);
        Assert.True(end > start, "install-apparmor.sh's heredoc has no closing EOF");
        var heredoc = install[start..end];
        Assert.Contains("profile yawble \"$here/yawble\"", heredoc);

        foreach (var script in new[] { "uninstall.sh", "yawble-launch.sh" })
        {
            var text = File.ReadAllText(Path.Combine(LinuxDir, script));
            Assert.Contains("grep -qF \"\\\"$here/yawble\\\"\"", text);
        }
    }
}
