using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;

namespace Yawble.Core.Hosting;

/// <summary>
/// What <see cref="CoreServices"/> is composed from: the data folder with its migrated database, the pieces the
/// process makes before any service exists (the backups, the diagnostics log), and what the composition takes from
/// this computer. The members with a default are the computer's own; a test gives a stand-in.
/// </summary>
public sealed record CoreHost
{
    /// <summary>The data folder (--data-dir). Its database is migrated before the services are composed.</summary>
    public required string DataDir { get; init; }

    /// <summary>The install folder (--install-dir), or null: <see cref="Launch.LaunchWiring.ResolveInstallDir"/> looks further.</summary>
    public string? InstallDir { get; init; }

    /// <summary>The migrations this start applied (core.getInfo, the doctor).</summary>
    public required IReadOnlyList<string> AppliedMigrations { get; init; }

    /// <summary>The backup service, made before the migrations ran.</summary>
    public required BackupService Backups { get; init; }

    /// <summary>
    /// The Connection service the backup service reads from once there is one: the backup service is made with a
    /// function that reads this, and the composition binds it.
    /// </summary>
    public required Late<Connections.ConnectionService> ConnectionsForBackups { get; init; }

    /// <summary>The Diagnostics log, which gets its tail from the composition.</summary>
    public required Logs.DiagnosticLog Diagnostics { get; init; }

    /// <summary>Finds the agent CLIs the person installed.</summary>
    public required Agents.ICliDetector Clis { get; init; }

    /// <summary>What the startup probe found about this host (core.getInfo).</summary>
    public required IReadOnlyList<HostCheck> HostChecks { get; init; }

    /// <summary>Where the services write their lines (the core's standard error).</summary>
    public required Action<string> Log { get; init; }

    /// <summary>Reads an environment variable.</summary>
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>Puts git's folder first on this process's PATH.</summary>
    public Action EnsureGitOnPath { get; init; } = () => Teams.GitProgram.EnsureOnPath();

    /// <summary>The credential service of a core whose launcher is off (credentials folder, connection string, log).</summary>
    public Func<string, string, Action<string>?, Credentials.CredentialService> CredentialsWithoutLauncher { get; init; } =
        Credentials.CredentialService.ForThisMachine;

    /// <summary>
    /// Whether the health checks run at the start and then every 15 minutes, and the kernel memory watchdog samples at the
    /// start and then every minute.
    /// </summary>
    public bool PeriodicDoctor { get; init; } = true;

    /// <summary>Where the kernel memory watchdog reads the paged pool (this OS's source).</summary>
    public Ops.IKernelPoolSource KernelPool { get; init; } = Ops.KernelPoolSources.ForThisOs();

    /// <summary>The app database's file in a data folder.</summary>
    public static string DatabasePath(string dataDir) => Path.Combine(dataDir, "yawble.db");
}
