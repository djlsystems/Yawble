using System.Diagnostics;
using Xunit;

namespace Yawble.Bridge.Tests;

/// <summary>The bridge's own command line, as a process: it takes no argument but --version.</summary>
public class ProgramArgumentTests
{
    /// <summary>With a gateway to relay to and its input left open, where a relay would wait for ever.</summary>
    [Theory]
    [InlineData("--shell")]
    [InlineData("--anything")]
    public async Task AnUnknownArgument_EndsWithAnError_AndDoesNotWaitForInput(string argument)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath is { } host && Path.GetFileNameWithoutExtension(host) == "dotnet" ? host : "dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "yawble-bridge.dll"));
        start.ArgumentList.Add(argument);
        start.Environment["HTTP_PROXY"] = "http://127.0.0.1:9";
        start.Environment["YAWBLE_RUN_TOKEN"] = "FAKE-run-token";
        using var process = Process.Start(start)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);

            Assert.Equal(2, process.ExitCode);
            Assert.Contains($"unknown argument '{argument}'", await error);
            Assert.Empty(await output);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
