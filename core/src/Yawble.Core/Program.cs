using Yawble.Core;
using Yawble.Core.Guardrail;
using Yawble.Core.Hosting;
using Yawble.Core.Ipc;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;

// The guardrail check from the command line (also the test harness):
//   yawble-core guardrail-check --data-dir <app root>/data [--install-dir <install>] [--team T --member M] [--json]
if (args.Length > 0 && args[0] == "guardrail-check")
    return await GuardrailCli.RunAsync(args[1..], Environment.GetEnvironmentVariable, Console.Out, Console.Error,
        Yawble.Core.Agents.CliDetectorRegistry.ForThisHost());

// What the Agents dialog sees, as JSON (troubleshooting on a person's machine; the same detection as agents.detect):
//   yawble-core detect-agents
if (args.Length > 0 && args[0] == "detect-agents")
{
    var detected = await Yawble.Core.Agents.CliDetectorRegistry.ForThisHost().DetectAllAsync(CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(detected, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    return detected.Any(d => d.Found) ? 0 : 1;
}

// The core sidecar. Electron main starts it with:
//   yawble-core --ipc <socket path | pipe name> --data-dir <dir> [--install-dir <dir>]
// and the IPC token in YAWBLE_IPC_TOKEN. The core exits when its stdin closes, so it never outlives the shell.
// The token's variable is removed from this process as it is read: the programs the core starts do not inherit it.
var options = CoreOptions.Parse(args, Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable);
if (options.PrintVersion)
{
    Console.WriteLine(CoreInfo.Version);
    return 0;
}
if (options.Error is not null)
{
    Console.Error.WriteLine(options.Error);
    Console.Error.WriteLine(CoreOptions.Usage);
    return 2;
}

// The data folder is user-only on Linux and macOS (0700 folders, 0600 files): made so when missing, tightened below when not.
Yawble.Core.Companion.UserOnlyFile.CreatePrivateDirectory(options.DataDir!);
// One core per data folder (Lifetime/DataFolderLock): <data>/core.lock is held until this process ends, and a second core
// on the same folder stops here with exit code 5 and a "fatal:" line the shell shows in a dialog. The shell's per-launch
// IPC folder (POSIX: yawble-XXXXXX holding the socket) is ours to remove when we leave, refused or not.
var launchFolder = OperatingSystem.IsWindows() ? null : Yawble.Core.Lifetime.RuntimeFolders.LaunchFolderOf(options.IpcAddress!);
var lockAttempt = Yawble.Core.Lifetime.DataFolderLock.TryAcquire(options.DataDir!, Environment.ProcessId);
if (lockAttempt.Lock is not { } heldLock)
{
    Console.Error.WriteLine("fatal: " + Yawble.Core.Lifetime.DataFolderLock.InUseMessage(lockAttempt.HeldByPid));
    if (launchFolder is not null) Yawble.Core.Lifetime.RuntimeFolders.RemoveOwn(launchFolder);
    return Yawble.Core.Lifetime.DataFolderLock.InUseExitCode;
}
using var dataLock = heldLock;
// The shell opens its window on this line (before it, a refused core may still exit with the dialog's message).
Console.WriteLine("YAWBLE-STARTING");
// Everything the core reports on standard error is also kept in <data>/logs/core-<day>.log (the Diagnostics log).
var diagnostics = new Yawble.Core.Logs.DiagnosticLog(options.DataDir!, "core");
// Nobody may be reading standard error (Electron without a display): lines wait in a queue and never block the core.
// Disposed after everything declared below it, so each return waits, about a second at most, for the last lines to go out.
using var rawStderr = new Yawble.Core.Logs.NonBlockingWriter(Console.Error);
// Structured lines (Logs.Diag) go to the log once, with their level and fields, and echo to the stderr under the tee.
Yawble.Core.Logs.Diag.Attach(diagnostics, rawStderr);
Console.SetError(diagnostics.Tee(rawStderr));
Console.Error.WriteLine(CoreInfo.StartupLine());
Yawble.Core.Storage.DataFolderAccess.Secure(options.DataDir!, Yawble.Core.Bus.BusHost.AppRootFor(options.DataDir!), line => Console.Error.WriteLine(line));
// The person's programs the core runs for integrations (CLI calls, MCP servers) end with the core; on Linux the ones a
// killed core left running are ended here, matched by process group and start time (Integrations/IntegrationProcesses).
Yawble.Core.Integrations.IntegrationProcesses.Configure(options.DataDir!, line => Console.Error.WriteLine(line));
// After Configure, whose own handler ends those programs first: a crash is kept in the log and cannot hang on a full pipe.
AppDomain.CurrentDomain.UnhandledException += (_, e) => rawStderr.Crashing(diagnostics, e.ExceptionObject);
// The IPC folders crashed launches left behind (no socket in them answers); never ours, never one that is still in use.
if (launchFolder is not null && Path.GetDirectoryName(launchFolder) is { } runtimeBase)
    new Yawble.Core.Lifetime.RuntimeFolders(Yawble.Core.Lifetime.RuntimeFolders.UnixSocketAnswers, log: line => Console.Error.WriteLine(line))
        .SweepStale(runtimeBase, launchFolder);
var dbPath = CoreHost.DatabasePath(options.DataDir!);
// Backups: one before the first pending migration (the update is refused if it fails), a daily one while running.
// The backups copy the Connections through their service once the composition has made it, and from the database before.
var connectionsForBackup = new Late<Yawble.Core.Connections.ConnectionService>("BackupService's Connections", "BindConnectionsToBackups");
var backupService = new BackupService(options.DataDir!,
    connections: () => connectionsForBackup.OrNull is { } cs
        ? BackupConnections.FromService(cs)
        : BackupConnections.FromDatabase($"Data Source={dbPath};Pooling=False"),
    log: line => Console.Error.WriteLine(line));
// A restore staged by the last run is swapped in here, before the first connection to the database is opened.
// A restore that left no database in place (and could not put the old one back) stops the start here: the migrator
// below would otherwise make a new, empty database. The shell shows "fatal:" lines to the person.
try
{
    backupService.ApplyPendingRestore();
}
catch (RestoreFatalException e)
{
    Console.Error.WriteLine("fatal: " + e.Message);
    return 4;
}
// A new database is made 0600 (POSIX) just before SQLite first opens it, which would make it 0644: SQLite gives the -wal
// and -shm files the database file's own mode.
Yawble.Core.Companion.UserOnlyFile.CreateEmptyIfMissing(dbPath);
IReadOnlyList<string> applied;
try
{
    applied = SchemaMigrator.Migrate($"Data Source={dbPath}", backupService.BeforeMigration, line => Console.Error.WriteLine(line));
}
catch (MigrationBackupException e)
{
    Console.Error.WriteLine("fatal: " + e.Message);
    return 3;
}
catch (DatabaseNewerException e)
{
    // The data was written by a newer version of the app: this one leaves it alone and says so.
    Console.Error.WriteLine("fatal: " + e.Message);
    return 6;
}
// The space of rows that pruning deleted is given back here, while nothing else has the database open and no run is
// active: only when much of a large file is free, and only with a recent backup (made first when none is).
DbCompaction.CompactIfDue(dbPath, backupService.EnsureRecent, line => Console.Error.WriteLine(line));
// A folder in the data folder that this version does not use is moved, as it is, into the backups folder (never deleted).
LeftoverDataFolder.MoveAside(options.DataDir!, log: line => Console.Error.WriteLine(line));
// The agent CLIs are the person's own, found where they are installed, at every launch (no pinned version).
Yawble.Core.Agents.ICliDetector clis = Yawble.Core.Agents.CliDetectorRegistry.ForThisHost();
// The startup probe: say clearly, on stderr and in core.getInfo, what this host lacks (Linux: the AppArmor profile).
var hostChecks = HostChecks.ForThisHost().Run();
foreach (var failed in hostChecks.Where(c => !c.Ok))
    Console.Error.WriteLine($"host check failed: {failed.Id}: {failed.Message} Fix: {failed.Fix}");
// Every service of the core, made and wired (Hosting/CoreServices.cs). When this returns the bus runs and the Cloud Link
// is started. Disposed after the endpoints below, and before the data folder's lock is given back.
await using var core = await CoreServices.ComposeAsync(new CoreHost
{
    DataDir = options.DataDir!,
    InstallDir = options.InstallDir,
    AppliedMigrations = applied,
    Backups = backupService,
    ConnectionsForBackups = connectionsForBackup,
    Diagnostics = diagnostics,
    Clis = clis,
    HostChecks = hostChecks,
    Log = line => Console.Error.WriteLine(line),
});

// Not disposed: ProcessExit can still fire after Main returns. The first way out writes "core stopping: <reason>" to the core log.
var stop = new Yawble.Core.Logs.CoreStop(line => Console.Error.WriteLine(line));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Request("Ctrl+C"); };
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    stop.Request("the process was asked to end (SIGTERM or the system shutting down)");
    rawStderr.Drain(); // the process ends when this returns, whatever Main is still doing
};
// After a restore the database file is replaced: answer the call, then leave so the shell starts the core again.
backupService.RestartRequested = () => _ = Task.Run(async () => { await Task.Delay(750); stop.Request("restarting after a backup was restored"); });
_ = backupService.RunDailyAsync(stop.Token);
if (options.ExitOnStdinClose)
{
    _ = Task.Run(async () =>
    {
        // Parent death detection: Electron holds our stdin; EOF means the shell is gone.
        var buffer = new byte[256];
        using var stdin = Console.OpenStandardInput();
        while (await stdin.ReadAsync(buffer).ConfigureAwait(false) > 0) { }
        stop.Request("the window closed its connection (the app is quitting)");
    });
}

// Disposed after the endpoints below (declared before them): on a clean exit the emptied launch folder goes too.
using var launchFolderCleanup = new RunOnDispose(() => { if (launchFolder is not null) Yawble.Core.Lifetime.RuntimeFolders.RemoveOwn(launchFolder); });
await using var server = IpcServer.Start(IpcEndpoint.Create(options.IpcAddress!), options.Token!, core.Dispatcher, core.Events, core.HostEvents, core.WebsiteHost,
    websiteSignedIn: id => _ = core.Integrations.WebsiteSignedIn(id)); // starts the check and returns: it never throws
// yawble-companion's control endpoint (its own pipe or socket, never the window's, never handed to the Cloud Link) and
// the user-only control.json naming it. Never fatal: a home that cannot be secured leaves the core running without it, and
// companion.status says why. On POSIX the socket sits beside the window's, in a folder only this user can open.
await using var companionHostScope = core.BindCompanionHost(options.Control
    ? Yawble.Core.Companion.CompanionHost.Start(Environment.GetEnvironmentVariable,
        OperatingSystem.IsWindows() ? options.DataDir! : Path.GetDirectoryName(Path.GetFullPath(options.IpcAddress!))!,
        core.Companion, core.CompanionBinary, line => Console.Error.WriteLine(line))
    : Yawble.Core.Companion.CompanionHost.Off(Environment.GetEnvironmentVariable, core.CompanionBinary, "yawble-companion is off for this launch (--no-control)"));
// The shell waits for this exact line before it connects.
Console.WriteLine($"YAWBLE-READY {server.Address}");
// The Concierge keeps tabs on what it promised to follow up (its watches), with no agent running.
_ = core.Concierge.WatchAsync(stop.Token);
_ = core.Board.RunAsync(stop.Token);
_ = new Yawble.Core.Agents.CatalogRefresher(new Yawble.Core.Agents.CatalogStore(Path.Combine(options.DataDir!, "catalog")),
    new Yawble.Core.Agents.CatalogClient(log: line => Console.Error.WriteLine(line)), log: line => Console.Error.WriteLine(line)).RunAsync(stop.Token); // the public model catalog: at start when the copy is over a day old, then daily
_ = core.Uploads.RunAsync(stop.Token); // a file somebody stopped sending is removed after ten minutes
_ = core.Logs.RunDailyAsync(stop.Token); // each log kept to its retention: on start, then daily
_ = core.Updates.RunAsync(stop.Token); // updates to the app: a minute after start, then every 6 hours (when on)
_ = core.AutoRestart.RunAsync(stop.Token); // Update automatically: a quiet moment is looked for every minute while an update is ready
_ = core.Integrations.RunWatchesAsync(stop.Token); // integrations' watches: their new items become events
// About once a minute: was our executable deleted, or the data folder removed or replaced? The shell then offers Quit.
_ = new Yawble.Core.Lifetime.RemovalWatch(new Yawble.Core.Lifetime.SystemInstallProbe(dataLock.StillOurs), core.Events.Publish,
    line => Console.Error.WriteLine(line)).RunAsync(stop.Token);
try
{
    await Task.Delay(Timeout.Infinite, stop.Token);
}
catch (OperationCanceledException)
{
}
// A clean stop: the query planner's statistics are refreshed for the next start.
Db.Optimize($"Data Source={dbPath}", line => Console.Error.WriteLine(line));
return 0;

/// <summary>Runs an action when disposed (the launch folder's removal, in the order of the using declarations).</summary>
file sealed class RunOnDispose(Action action) : IDisposable
{
    public void Dispose() => action();
}
