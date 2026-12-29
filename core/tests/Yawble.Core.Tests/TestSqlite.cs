using System.Runtime.CompilerServices;
using SQLitePCL;

namespace Yawble.Core.Tests;

/// <summary>
/// Turns off SQLite's memory statistics for the whole test process, before any test runs. With them on, SQLite takes
/// one process-wide lock on each allocation to count it, so test classes that run side by side, each with databases of
/// its own, wait for each other.
/// This differs from the app, which keeps SQLite's default (on). It only stops the counting of memory: what SQLite
/// stores and answers is the same. A test that needs SQLite's memory counters or heap limits cannot get them here.
/// </summary>
internal static class TestSqlite
{
#pragma warning disable CA2255 // A module initializer in a test assembly, on purpose: it must run before every test.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        Batteries_V2.Init();
        // SQLite takes the setting only while it is shut down, and a shutdown must never run with a connection open.
        // The order of module initializers is not fixed, so no other one in this assembly may open a connection.
        Check(raw.sqlite3_shutdown(), "sqlite3_shutdown");
        Check(raw.sqlite3_config(raw.SQLITE_CONFIG_MEMSTATUS, 0), "sqlite3_config(SQLITE_CONFIG_MEMSTATUS, 0)");
        Check(raw.sqlite3_initialize(), "sqlite3_initialize");
    }

    private static void Check(int result, string call)
    {
        if (result != raw.SQLITE_OK)
            throw new InvalidOperationException(
                $"The tests could not turn off SQLite's memory statistics: {call} returned {result} instead of SQLITE_OK (0).");
    }
}
