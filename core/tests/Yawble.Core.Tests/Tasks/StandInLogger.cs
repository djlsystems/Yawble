using System.Diagnostics;
using Yawble.Core.Logs;

namespace Yawble.Core.Tests.Tasks;

/// <summary>A stand-in for the core as a program that logs to a standard error nobody reads, wired as Program.cs does it.</summary>
internal static partial class StandInTask
{
    /// <summary>Followed by a mode (<see cref="LogMode"/> or <see cref="CrashMode"/>) and the data folder for its log.</summary>
    public const string LoggerArgument = "--stand-in-logger";

    /// <summary>Logs <see cref="LoggerLines"/> lines and exits with 0.</summary>
    public const string LogMode = "log";

    /// <summary>Logs the same lines, then ends on an exception nobody catches.</summary>
    public const string CrashMode = "crash";

    /// <summary>With <see cref="LoggerLine"/>, over 300 KB: far more than a pipe holds.</summary>
    public const int LoggerLines = 3000;

    public static string LoggerLine(int number) => $"line {number} " + new string('x', 100);

    /// <summary>What to start for a logger stand-in; its standard error is a pipe.</summary>
    public static ProcessStartInfo Logger(string mode, string dataDir)
    {
        var start = Self(LoggerArgument, mode, dataDir);
        start.RedirectStandardError = true;
        return start;
    }

    private static int RunLogger(string mode, string dataDir)
    {
        var log = new DiagnosticLog(dataDir, "core");
        using var stderr = new NonBlockingWriter(Console.Error);
        Console.SetError(log.Tee(stderr));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => stderr.Drain();
        for (var i = 1; i <= LoggerLines; i++) Console.Error.WriteLine(LoggerLine(i));
        if (mode == CrashMode)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) => stderr.Crashing(log, e.ExceptionObject, TimeSpan.FromSeconds(3));
            throw new InvalidOperationException("the stand-in crashed");
        }
        return 0;
    }
}
