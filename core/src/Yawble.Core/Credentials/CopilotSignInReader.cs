using System.Text.RegularExpressions;
using Yawble.Core.Agents;
using Yawble.Core.Policy;

namespace Yawble.Core.Credentials;

/// <summary>What <see cref="ICopilotSignInReader.Find"/> learnt, without reading the secret.</summary>
/// <param name="Found">Copilot CLI has a sign-in for github.com here.</param>
/// <param name="Where">The entry's name in its store (what <see cref="ICopilotSignInReader.Read"/> takes), or the name it would have.</param>
/// <param name="What">Plain words for the Agents dialog.</param>
/// <param name="Problem">Why it could not be looked for or used, as one plain sentence; null when it was found or is simply missing.</param>
public sealed record CopilotSignInEntry(bool Found, string Where, string What, string? Problem = null);

/// <summary>One read of Copilot CLI's token. Not a record: its text form never holds the token.</summary>
public sealed class CopilotTokenRead
{
    private CopilotTokenRead(string? token, string? problem, bool needsPermission = false)
    {
        Token = token;
        Problem = problem;
        NeedsPermission = needsPermission;
    }

    /// <summary>The token, never empty; null when there is none.</summary>
    public string? Token { get; }

    /// <summary>Why there is no token, as one plain sentence; null when there is one or when Copilot is simply not signed in.</summary>
    public string? Problem { get; }

    /// <summary>The system would have to ask the person first (macOS). <see cref="Problem"/> then says where to allow it.</summary>
    public bool NeedsPermission { get; }

    public const string PermissionText = "Yawble needs your permission to read GitHub Copilot's sign-in from the Keychain. "
        + "Press \"Allow access\" in Settings, then Agents, and choose Always Allow.";

    public static CopilotTokenRead None { get; } = new(null, null);

    public static CopilotTokenRead PermissionNeeded { get; } = new(null, PermissionText, needsPermission: true);

    public static CopilotTokenRead Of(string? token) => token is { Length: > 0 } ? new(token, null) : None;

    public static CopilotTokenRead Failed(string problem) => new(null, problem);

    public override string ToString() => Token is not null ? "a Copilot token (not shown)" : Problem ?? "no Copilot sign-in";
}

/// <summary>
/// The one place GitHub Copilot CLI's own sign-in is found and read, with one implementation per system. Only Copilot
/// CLI's entries for github.com count, and the first one listed is used; the GitHub CLI's (gh) token never is. Read only:
/// nothing here writes, deletes or unlocks anything.
/// </summary>
public interface ICopilotSignInReader
{
    /// <summary>Whether there is a sign-in, and which: names and attributes only, never the secret.</summary>
    CopilotSignInEntry Find();

    /// <summary>
    /// Reads the token without ever asking the person anything. <paramref name="where"/>: the entry to read
    /// (<see cref="CopilotSignInEntry.Where"/>); null: the first one found.
    /// </summary>
    CopilotTokenRead Read(string? where = null);

    /// <summary>Whether the person must permit the read first (macOS), told without asking them.</summary>
    bool NeedsPermission(string? where = null) => false;

    /// <summary>Drops a token kept in memory: GitHub refused it, so the next read goes to the store again.</summary>
    void Forget();
}

/// <summary>The account names Copilot CLI gives its entries on Linux and macOS.</summary>
internal static partial class CopilotAccounts
{
    /// <summary>Whether <paramref name="name"/> is an account of Copilot CLI for github.com; no other host or form is.</summary>
    public static bool IsGitHub(string name) => AccountName().IsMatch(name);

    // https://github.com:<login>, with or without the ":github" that newer versions are reported to add.
    [GeneratedRegex(@"\Ahttps://github\.com:[A-Za-z0-9][A-Za-z0-9_-]*(?::github)?\z")]
    private static partial Regex AccountName();
}

/// <summary>The systems on which people can use Copilot's sign-in: the one switch for each.</summary>
public static class CopilotSignInSystems
{
    public static bool IsOn(TargetOs os) => os switch
    {
        TargetOs.Windows => true,
        TargetOs.MacOS => false,
        TargetOs.Linux => false,
        _ => false,
    };
}

public static class CopilotSignInReaders
{
    /// <summary>This computer's reader; one that finds nothing where the system is switched off.</summary>
    public static ICopilotSignInReader ForThisHost() =>
        !CopilotSignInSystems.IsOn(TargetOsExtensions.Host) ? new NoCopilotSignInReader()
        : OperatingSystem.IsWindows() ? new WindowsCopilotSignInReader(HostCredentials.ForThisHost())
        : OperatingSystem.IsLinux() ? LinuxCopilotSignInReader.ForThisHost()
        : OperatingSystem.IsMacOS() ? new MacCopilotSignInReader(new MacKeychainItems())
        : new NoCopilotSignInReader();
}

/// <summary>
/// Windows: Credential Manager, target https://github.com:&lt;login&gt;.copilot-cli, one per GitHub account. A read is quick and
/// never asks, so nothing is kept in memory.
/// </summary>
public sealed class WindowsCopilotSignInReader(IHostCredentialReader store) : ICopilotSignInReader
{
    public CopilotSignInEntry Find()
    {
        var target = First();
        return new CopilotSignInEntry(target is not null, target ?? "https://github.com:<account>" + SignInCatalog.CopilotTargetSuffix,
            "GitHub Copilot's sign-in (Windows Credential Manager)");
    }

    public CopilotTokenRead Read(string? where = null) =>
        (where ?? First()) is { } target ? CopilotTokenRead.Of(store.Read(target)) : CopilotTokenRead.None;

    public void Forget() { }

    // CredEnumerate takes a wildcard only at the end: list github.com's entries, keep Copilot CLI's own.
    private string? First() => store.Targets(SignInCatalog.CopilotTargetFilter)
        .FirstOrDefault(t => t.EndsWith(SignInCatalog.CopilotTargetSuffix, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A system on which Copilot's sign-in is not used: nothing is looked for or read.</summary>
public sealed class NoCopilotSignInReader : ICopilotSignInReader
{
    public CopilotSignInEntry Find() => new(false, "copilot-cli", "GitHub Copilot's sign-in (the system keychain)");

    public CopilotTokenRead Read(string? where = null) => CopilotTokenRead.None;

    public void Forget() { }
}
