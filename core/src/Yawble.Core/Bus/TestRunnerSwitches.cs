namespace Yawble.Core.Bus;

/// <summary>
/// The test switches YAWBLE_RUNNER (fake-hang, fake-complete, fake-pty) and YAWBLE_FAKE_RUN_TICKS. Only a Debug or test
/// build has the test runners they choose (TestRunners/, compiled with YAWBLE_TEST_RUNNERS). A Release core has none: it
/// runs the real runner whatever they say, and says once at start that each one set is ignored.
/// </summary>
public static class TestRunnerSwitches
{
#if YAWBLE_TEST_RUNNERS
    /// <summary>Whether this build has the test runners (Debug and test builds).</summary>
    public const bool Available = true;
#else
    /// <summary>Whether this build has the test runners (Debug and test builds).</summary>
    public const bool Available = false;
#endif

    /// <summary>The fake-pty runner's lines per run (0: members run until stopped).</summary>
    public const string TicksVariable = "YAWBLE_FAKE_RUN_TICKS";

    /// <summary>The line a build with no test runners logs for a switch it ignores.</summary>
    public static string IgnoredLine(string variable, string value) => $"{variable}={value} is ignored: this build has no test runners";

    /// <summary>A build with no test runners logs <see cref="IgnoredLine"/> for each switch set; a build with them logs nothing.</summary>
    public static void LogIgnored(Func<string, string?> env, Action<string> log)
    {
#if !YAWBLE_TEST_RUNNERS
        foreach (var variable in new[] { BusHost.RunnerVariable, TicksVariable })
        {
            if (env(variable) is { Length: > 0 } value) log(IgnoredLine(variable, value));
        }
#endif
    }
}
