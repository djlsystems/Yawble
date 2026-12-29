using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Yawble.Core.Agents;
using Yawble.Core.Integrations;

namespace Yawble.Core.Teams;

/// <summary>
/// What is on this computer, for a team's <see cref="TeamNeeds"/>: the dependency check before a move, the readiness
/// checklist after it, and a "waiting" program checked again when it is asked to run. Tests use a fake; only the real
/// one (<see cref="DependencyProbe"/>) looks at the computer.
/// </summary>
public interface IDependencyProbe
{
    /// <summary>The full path a program resolves to here (a name on the PATH, or a full path that exists), or null.</summary>
    string? ResolveProgram(string program);

    /// <summary>The version of a toolchain (<see cref="Toolchains"/>) installed here, or null when it is not.</summary>
    string? Toolchain(string name);

    /// <summary>
    /// This computer's agents: what a member's agent name (a built-in's id or a custom agent's name) runs. Null: only the
    /// built-ins are known, by their id. The questions about a CLI below take a CLI's id, never a custom agent's name.
    /// </summary>
    Agents.Profiles.IAgentResolver? Agents => null;

    /// <summary>Whether an agent CLI (its preset id, e.g. "claude") is installed here.</summary>
    bool CliInstalled(string cli);

    /// <summary>Whether an agent CLI is signed in here.</summary>
    bool CliSignedIn(string cli);

    /// <summary>
    /// Why the sign-in of an agent CLI installed here cannot be used, when signing in would not help (this system is not
    /// supported, the person must first let Yawble read it, or its keyring is locked, missing or silent): one plain text. Null otherwise.
    /// </summary>
    string? CliSignInUnusable(string cli) => null;

    /// <summary>Whether a Connection of that name exists here for the team.</summary>
    bool ConnectionExists(long teamId, string name);

    /// <summary>
    /// Where the Connection stands here, for the "Ready on this computer" checklist: it exists, its status is not
    /// needs_reconnect and its secret is stored. <paramref name="fields"/> are the secret fields the import named (none: any one).
    /// A probe that cannot look at secrets reads existing as ready.
    /// </summary>
    ConnectionState ConnectionStateOf(long teamId, string name, IReadOnlyCollection<string> fields) =>
        ConnectionExists(teamId, name) ? ConnectionState.Ready : ConnectionState.Missing;

    /// <summary>Whether the Connection of that name was confirmed at this computer's window (a move writes its secrets only into such a Connection). A probe that cannot tell reads it as confirmed.</summary>
    bool ConnectionConfirmed(long teamId, string name) => true;

    /// <summary>Whether the team's folder binding can be mapped to a folder that exists here.</summary>
    bool FolderMappable(long teamId, string binding);

    /// <summary>Whether an agent CLI here offers a model; true when this computer cannot tell.</summary>
    bool ModelKnown(string cli, string model);
}

/// <summary>Where a Connection stands on this computer: not here, here but not usable (no stored secret, or needs_reconnect), or ready. SignedOut: here as oauth or website and not working, so the person signs in again.</summary>
public enum ConnectionState { Missing, NotWorking, SignedOut, Ready }

/// <summary>The rule for <see cref="ConnectionState"/>. It reads names and existence only, never a secret value.</summary>
public static class ConnectionReadiness
{
    /// <summary>
    /// <paramref name="status"/> null (no such Connection): Missing. needs_reconnect: NotWorking. No secret field (a website): Ready by existing.
    /// Otherwise every named field that is a secret field of the Connection must be stored (a named field it does not have as
    /// a secret field is ignored); with none left to name, at least one secret must be stored. A secret that a store without an
    /// existence check cannot answer for (<paramref name="unknown"/>) counts as stored, so its item does not stay for good. A secret whose
    /// check failed (a locked store) may be stored or not: when the answer is the same either way it is given, and when it hangs on that secret
    /// the call throws <see cref="Credentials.CredentialStoreException"/>, so the caller says that it could not be checked.
    /// </summary>
    public static ConnectionState Of(Connections.ConnectionService connections, string name, IReadOnlyCollection<string> named)
    {
        // Names, status and whether each secret is stored (the store's existence check): no secret value is read.
        var entry = connections.Index().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return ConnectionState.Missing;
        var keys = connections.SecretKeys().FirstOrDefault(k => k.Id == entry.Id);
        var failed = keys?.Failed ?? [];
        var unknown = keys?.Unknown ?? [];
        var secretFields = keys?.SecretFields ?? [];
        var set = keys?.Set ?? [];
        // The answer if every failed key were stored, and if none were.
        var ifStored = Evaluate(entry.Status, secretFields, set, unknown, named, entry.Kind);
        if (failed.Count == 0) return ifStored;
        var ifNot = Evaluate(entry.Status, secretFields, set, [.. unknown.Except(failed)], named, entry.Kind);
        return ifStored == ifNot ? ifStored : throw new Credentials.CredentialStoreException("the credential store could not say whether the secret is stored");
    }

    /// <summary>
    /// <paramref name="kind"/> is the kind of the Connection here. An oauth Connection works only with a stored
    /// <c>access_token</c> (a secret field of it), whatever else is named or stored; one that does not work, and a website that
    /// is needs_reconnect, is SignedOut: the person signs in again rather than entering a secret.
    /// </summary>
    public static ConnectionState Evaluate(string? status, IReadOnlyCollection<string> secretFields,
        IReadOnlyCollection<string> set, IReadOnlyCollection<string> unknown, IReadOnlyCollection<string> named, string kind = "")
    {
        if (status is null) return ConnectionState.Missing;
        var signIn = string.Equals(kind, "oauth", StringComparison.OrdinalIgnoreCase);
        var notWorking = signIn || string.Equals(kind, "website", StringComparison.OrdinalIgnoreCase) ? ConnectionState.SignedOut : ConnectionState.NotWorking;
        if (status == "needs_reconnect") return notWorking;
        bool Stored(string key) => set.Contains(key) || unknown.Contains(key);
        if (signIn && !(secretFields.Contains("access_token") && Stored("access_token"))) return notWorking;
        if (secretFields.Count == 0) return ConnectionState.Ready;
        var wanted = named.Where(secretFields.Contains).Distinct(StringComparer.Ordinal).ToList();
        return (wanted.Count > 0 ? wanted.All(Stored) : secretFields.Any(Stored)) ? ConnectionState.Ready : notWorking;
    }
}

/// <summary>The toolchains a team's programs can name, how a version is compared, and the plain fix for a missing one.</summary>
public static class Toolchains
{
    public const string Dotnet = "dotnet", Node = "node", Python = "python", Git = "git", SqlServer = "sqlserver", Browser = "browser";

    public static IReadOnlyList<string> Names { get; } = [Dotnet, Node, Python, Git, SqlServer, Browser];

    /// <summary>A version found when the toolchain is present but its version cannot be read; it meets every minimum.</summary>
    public const string Present = "present";

    private static readonly Regex VersionText = new(@"\d+(\.\d+)*", RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether <paramref name="have"/> meets <paramref name="min"/>, comparing the dotted numbers in each ("v20.11.0" and
    /// "1.2.3.windows.1" read as numbers). No minimum, or a version that has no number (<see cref="Present"/>), meets it.
    /// </summary>
    public static bool AtLeast(string have, string? min)
    {
        if (string.IsNullOrWhiteSpace(min)) return true;
        var h = Numbers(have);
        var m = Numbers(min);
        if (h is null || m is null) return true;
        for (var i = 0; i < Math.Max(h.Length, m.Length); i++)
        {
            var a = i < h.Length ? h[i] : 0;
            var b = i < m.Length ? m[i] : 0;
            if (a != b) return a > b;
        }
        return true;
    }

    private static long[]? Numbers(string text)
    {
        var match = VersionText.Match(text);
        if (!match.Success) return null;
        return [.. match.Value.Split('.').Select(p => long.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)];
    }

    /// <summary>The fix in the person's words: "install the .NET SDK 10 or newer".</summary>
    public static string Fix(string name, string? min)
    {
        var what = name.ToLowerInvariant() switch
        {
            Dotnet => "the .NET SDK",
            Node => "Node.js",
            Python => "Python",
            Git => "Git",
            SqlServer => "SQL Server",
            Browser => "a web browser (Edge, Chrome or Firefox)",
            _ => name,
        };
        return $"install {what}{(string.IsNullOrWhiteSpace(min) ? "" : $" {min} or newer")}";
    }

    /// <summary>The version a toolchain's own "--version" output gives, or null when the output is not that toolchain's.</summary>
    public static string? ParseVersion(string name, string output)
    {
        var text = output.Trim();
        if (text.Length == 0) return null;
        var first = text.Split('\n')[0].Trim();
        switch (name.ToLowerInvariant())
        {
            case Python:
                // The Windows store alias answers "Python was not found; ..." without a version.
                if (!first.StartsWith("Python ", StringComparison.Ordinal)) return null;
                first = first["Python ".Length..];
                break;
            case Git:
                if (!first.StartsWith("git version ", StringComparison.Ordinal)) return null;
                first = first["git version ".Length..];
                break;
            case Node:
                first = first.TrimStart('v');
                break;
        }
        var match = VersionText.Match(first);
        return match.Success && match.Index == 0 ? first.Split(' ')[0] : null;
    }
}

/// <summary>
/// The real probe: the PATH, each toolchain's own "--version", the agent CLIs' detection, the person's Connections, the
/// team's bindings and, when given, the CLIs' model lists. A toolchain's answer is kept for a minute, so a program checked often does not start a process each time.
/// </summary>
public sealed class DependencyProbe(
    Func<string, DetectedCli?>? detectedCli = null,
    Func<long, string, bool>? connectionExists = null,
    Func<long, string, string?>? bindingPath = null,
    TimeProvider? clock = null,
    Func<string, string, bool>? modelKnown = null,
    Func<long, string, IReadOnlyCollection<string>, ConnectionState>? connectionState = null,
    Agents.Profiles.IAgentResolver? agents = null,
    Func<long, string, bool>? connectionConfirmed = null) : IDependencyProbe
{
    public Agents.Profiles.IAgentResolver? Agents => agents;

    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, (string? Version, DateTimeOffset At)> _versions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public string? ResolveProgram(string program)
    {
        var p = program.Trim();
        if (p.Length == 0) return null;
        if (Path.IsPathFullyQualified(p)) return File.Exists(p) ? Path.GetFullPath(p) : null;
        // A path relative to a repository or folder is resolved there, by the program's own checks, not here.
        if (p.Contains('/') || p.Contains('\\')) return null;
        return CliRunner.Find(p) is { } found ? Path.GetFullPath(found) : null;
    }

    public string? Toolchain(string name)
    {
        var key = name.Trim().ToLowerInvariant();
        lock (_gate)
            if (_versions.TryGetValue(key, out var kept) && _clock.GetUtcNow() - kept.At < Keep) return kept.Version;
        var version = Look(key);
        lock (_gate) _versions[key] = (version, _clock.GetUtcNow());
        return version;
    }

    private string? Look(string name) => name switch
    {
        Toolchains.Dotnet or Toolchains.Node or Toolchains.Git => VersionOf(name, name),
        Toolchains.Python => VersionOf(Toolchains.Python, "python") ?? VersionOf(Toolchains.Python, "python3"),
        Toolchains.SqlServer => SqlServer(),
        Toolchains.Browser => Browser(),
        _ => null,
    };

    private string? VersionOf(string toolchain, string program)
    {
        if (ResolveProgram(program) is not { } path) return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path, "--version")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (process is null) return null;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(VersionTimeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            if (process.ExitCode != 0) return null;
            // Python 2 wrote its version to stderr.
            return Toolchains.ParseVersion(toolchain, output.Result) ?? Toolchains.ParseVersion(toolchain, error.Result);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? SqlServer()
    {
        if (OperatingSystem.IsWindows())
        {
            using var names = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL");
            if (names is null || names.GetValueNames().Length == 0) return null;
            foreach (var instance in names.GetValueNames())
                if (names.GetValue(instance) is string id)
                {
                    using var server = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Microsoft SQL Server\{id}\MSSQLServer\CurrentVersion");
                    if (server?.GetValue("CurrentVersion") is string version && version.Length > 0) return version;
                }
            return Toolchains.Present;
        }
        return File.Exists("/opt/mssql/bin/sqlservr") || CliRunner.Find("sqlservr") is not null ? Toolchains.Present : null;
    }

    private static string? Browser()
    {
        string[] places = OperatingSystem.IsWindows()
            ?
            [
                .. new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData }
                    .Select(Environment.GetFolderPath).Where(d => d.Length > 0)
                    .SelectMany(d => new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe", @"Mozilla Firefox\firefox.exe" }.Select(e => Path.Combine(d, e))),
            ]
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Google Chrome.app", "/Applications/Microsoft Edge.app", "/Applications/Firefox.app", "/Applications/Safari.app"]
                : [];
        if (places.Any(p => File.Exists(p) || Directory.Exists(p))) return Toolchains.Present;
        foreach (var name in new[] { "google-chrome", "chromium", "chromium-browser", "microsoft-edge", "firefox" })
            if (CliRunner.Find(name) is not null) return Toolchains.Present;
        return null;
    }

    public bool CliInstalled(string cli) => detectedCli?.Invoke(cli) is { Found: true };

    public bool CliSignedIn(string cli) => detectedCli?.Invoke(cli) is { Found: true, SignIn.Status: SignInStatus.SignedIn };

    public string? CliSignInUnusable(string cli) =>
        detectedCli?.Invoke(cli) is { Found: true, SignIn: { } s } && (s.Status == SignInStatus.Pending || s.NeedsPermission || s.StoreProblem) ? s.Detail : null;

    public bool ConnectionExists(long teamId, string name) => connectionExists?.Invoke(teamId, name) ?? false;

    public ConnectionState ConnectionStateOf(long teamId, string name, IReadOnlyCollection<string> fields) =>
        connectionState is not null ? connectionState(teamId, name, fields) : ConnectionExists(teamId, name) ? ConnectionState.Ready : ConnectionState.Missing;

    public bool ConnectionConfirmed(long teamId, string name) => connectionConfirmed?.Invoke(teamId, name) ?? true;

    /// <summary>The team's binding maps to a folder that exists here; with no binding lookup, the binding is read as the path.</summary>
    public bool FolderMappable(long teamId, string binding)
    {
        var path = bindingPath is null ? binding : bindingPath(teamId, binding);
        return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && Directory.Exists(path);
    }

    public bool ModelKnown(string cli, string model) => modelKnown?.Invoke(cli, model) ?? true;
}
