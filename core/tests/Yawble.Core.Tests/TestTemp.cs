using System.Runtime.CompilerServices;

namespace Yawble.Core.Tests;

/// <summary>
/// The one temp root every test that makes folders, files or git repositories uses. It is set for the whole test
/// process before any test runs, by pointing the temp variables (TMP and TEMP on Windows, TMPDIR elsewhere) at it, so
/// <see cref="Path.GetTempPath"/>, <see cref="Directory.CreateTempSubdirectory(string?)"/> and every child process
/// (git above all) use it without each test knowing.
/// The root is the folder in <see cref="Variable"/> when it is set; otherwise, when the process's temp folder is longer
/// than <see cref="DeepTemp"/> characters (inside an agent's sandbox it is close to 190, and a test repository below
/// it passes Windows' 260-character path limit), a short folder in the user's home; otherwise the process's temp folder.
/// Every git the tests start that inherits the environment also gets <c>core.longpaths=true</c>.
/// </summary>
internal static class TestTemp
{
    /// <summary>The environment variable naming the test temp root.</summary>
    public const string Variable = "YAWBLE_TEST_TEMP";

    /// <summary>Above this many characters the process's temp folder counts as deep.</summary>
    public const int DeepTemp = 100;

    /// <summary>The short folder made in the user's home when the temp folder is deep.</summary>
    public const string HomeFolderName = "yt";

    /// <summary>The temp root in use (with no trailing separator).</summary>
    public static string Root { get; private set; } = Path.TrimEndingDirectorySeparator(Path.GetTempPath());

    /// <summary>The git configuration given to child gits: core.longpaths=true (Windows only; elsewhere it means nothing).</summary>
    public static IReadOnlyList<string> GitOptions { get; } = OperatingSystem.IsWindows() ? ["-c", "core.longpaths=true"] : [];

#pragma warning disable CA2255 // A module initializer in a test assembly, on purpose: it must run before every test.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        var chosen = Choose(
            Environment.GetEnvironmentVariable(Variable),
            Path.GetTempPath(),
            // macOS: the temp folder is the per-user temp folder, where the sandbox request grants only a run's own
            // folder; a test's member folders there would make every launch fail to start.
            leaveTemp: OperatingSystem.IsMacOS(),
            home:
            // The variables first: a sandbox sets them to the member's home, while the known folder (from the
            // account) is the person's own profile, which the sandbox cannot write.
            Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME") is { Length: > 0 } home
                ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (chosen is not null)
        {
            try
            {
                Directory.CreateDirectory(chosen);
                Use(chosen);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT") is null)
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1");
            Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "core.longpaths");
            Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "true");
        }
    }

    /// <summary>
    /// The root to use instead of the current temp folder, or null to keep it: the variable when set, else a short
    /// folder in <paramref name="home"/> when <paramref name="currentTemp"/> is deep or <paramref name="leaveTemp"/>
    /// says the temp folder cannot hold the tests' folders (macOS).
    /// </summary>
    public static string? Choose(string? variable, string currentTemp, string? home, bool leaveTemp = false)
    {
        if (!string.IsNullOrWhiteSpace(variable)) return Path.GetFullPath(variable.Trim());
        var temp = Path.TrimEndingDirectorySeparator(currentTemp);
        if (leaveTemp && !string.IsNullOrEmpty(home)) return Path.Combine(home, HomeFolderName);
        if (temp.Length <= DeepTemp || string.IsNullOrEmpty(home)) return null;
        var shortRoot = Path.Combine(home, HomeFolderName);
        return shortRoot.Length < temp.Length ? shortRoot : null;
    }

    private static void Use(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (OperatingSystem.IsWindows())
        {
            Environment.SetEnvironmentVariable("TMP", Root);
            Environment.SetEnvironmentVariable("TEMP", Root);
        }
        else
        {
            Environment.SetEnvironmentVariable("TMPDIR", Root);
        }
    }
}
