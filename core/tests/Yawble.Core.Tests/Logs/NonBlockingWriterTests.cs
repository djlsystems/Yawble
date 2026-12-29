using System.Diagnostics;
using System.Text;
using Yawble.Core.Logs;
using Yawble.Core.Tests.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Logs;

/// <summary>Standard error that nobody reads: logging goes on, the log file has every line, and the process can still end.</summary>
public sealed class NonBlockingWriterTests : IDisposable
{
    /// <summary>For what must happen, but may take a while on a busy computer.</summary>
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-stderr-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string[] FileTexts() => [.. FileLogs.Diagnostics.Read(_dir).Select(e => e.Fields[2])];

    private static string[] Numbered(int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(i => $"line {i}")];

    [Fact]
    public async Task AWriterStuckForGood_NeverHoldsUpLogging_AndDisposeEnds()
    {
        using var stuck = new GatedWriter();
        var writer = new NonBlockingWriter(stuck, capacity: 10, drainLimit: TimeSpan.FromMilliseconds(200));
        var tee = new DiagnosticLog(_dir, "core").Tee(writer);

        await Task.Run(() =>
        {
            foreach (var line in Numbered(1, 500)) tee.WriteLine(line);
            tee.Flush();
        }, Ct).WaitAsync(Generous, Ct);
        Assert.Equal(Numbered(1, 500), FileTexts());

        await Task.Run(writer.Dispose, Ct).WaitAsync(Generous, Ct);
        await Task.Run(() => tee.WriteLine("after dispose"), Ct).WaitAsync(Generous, Ct);
        Assert.Equal("after dispose", FileTexts()[^1]);
        Assert.Empty(stuck.Lines);
    }

    [Fact]
    public async Task TheDrainLimit_IsSharedByEveryDrain()
    {
        using var stuck = new GatedWriter();
        var writer = new NonBlockingWriter(stuck, drainLimit: TimeSpan.FromSeconds(5));
        writer.WriteLine("line 1");
        Assert.False(await Task.Run(writer.Drain, Ct).WaitAsync(Generous, Ct));

        var again = Stopwatch.StartNew();
        Assert.False(writer.Drain());
        writer.Dispose();
        Assert.True(again.Elapsed < TimeSpan.FromSeconds(4), $"the second and third drain waited {again.Elapsed}");
    }

    [Fact]
    public void AWorkingWriter_GetsEveryLineInOrder_HoweverItIsWritten()
    {
        using var inner = new GatedWriter(open: true);
        using var writer = new NonBlockingWriter(inner, drainLimit: Generous);
        foreach (var line in Numbered(1, 1000)) writer.WriteLine(line);
        writer.Write("in ");
        writer.Write("pieces\r\nand ");
        writer.Write('t');
        writer.WriteLine("wo\nlines");
        writer.WriteLine();
        writer.Write("unfinished");

        Assert.True(writer.Drain());
        Assert.Equal([.. Numbered(1, 1000), "in pieces", "and two", "lines", "", "unfinished"], inner.Lines);
    }

    [Fact]
    public async Task AFullQueue_DropsTheOldestWholeLines_SaysHowManyOnce_AndKeepsTheFatalLine()
    {
        using var inner = new GatedWriter();
        var writer = new NonBlockingWriter(inner, capacity: 5, drainLimit: Generous);
        writer.WriteLine("line 0");
        await inner.Entered.WaitAsync(Generous, Ct); // line 0 is out of the queue, stuck in the real write
        foreach (var line in Numbered(1, 11)) writer.WriteLine(line);
        writer.WriteLine("fatal: the last line");

        inner.Open();
        writer.Dispose();
        Assert.Equal(["line 0", NonBlockingWriter.DroppedLine(7), .. Numbered(8, 11), "fatal: the last line"], inner.Lines);

        writer.WriteLine("line 12"); // the next line does not repeat the count
        Assert.True(writer.Drain());
        Assert.Equal("line 12", inner.Lines[^1]);
        Assert.Single(inner.Lines, l => l.Contains("missing here", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWriterThatThrows_LosesOnlyTheEcho_AndTheGapIsCounted()
    {
        using var inner = new GatedWriter(open: true) { Broken = true };
        var writer = new NonBlockingWriter(inner, drainLimit: Generous);
        var tee = new DiagnosticLog(_dir, "core").Tee(writer);
        tee.WriteLine("line 1");
        tee.WriteLine("line 2");
        for (var i = 0; i < 2; i++) await inner.Entered.WaitAsync(Generous, Ct); // both were tried
        // The second attempt is the count of the first, which failed too; the writer is idle once a drain says so.
        Assert.True(writer.Drain());

        inner.Broken = false;
        tee.WriteLine("line 3");
        writer.Dispose();
        Assert.Equal([NonBlockingWriter.DroppedLine(2), "line 3"], inner.Lines);
        Assert.Equal(Numbered(1, 3), FileTexts());
    }

    [Fact]
    public async Task ARealProcess_WhoseStderrIsNeverRead_LogsEverythingAndEndsByItself()
    {
        using var process = Process.Start(StandInTask.Logger(StandInTask.LogMode, _dir))!;
        await EndsByItself(process);

        Assert.Equal(0, process.ExitCode);
        Assert.Equal(Enumerable.Range(1, StandInTask.LoggerLines).Select(StandInTask.LoggerLine), FileTexts());
        // The pipe really was full: it holds the first lines only.
        var read = await process.StandardError.ReadToEndAsync(Ct).WaitAsync(Generous, Ct);
        Assert.StartsWith(StandInTask.LoggerLine(1), read);
        Assert.DoesNotContain($"line {StandInTask.LoggerLines} ", read);
    }

    [Fact]
    public async Task ARealProcess_ThatCrashesWithAFullStderr_KeepsTheExceptionAndEnds()
    {
        using var process = Process.Start(StandInTask.Logger(StandInTask.CrashMode, _dir))!;
        await EndsByItself(process);

        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains(FileTexts(), t => t.StartsWith("unhandled exception: ", StringComparison.Ordinal));
        Assert.Contains(FileTexts(), t => t.Contains("the stand-in crashed", StringComparison.Ordinal));
    }

    private static async Task EndsByItself(Process process)
    {
        try
        {
            await process.WaitForExitAsync(Ct).WaitAsync(Generous, Ct);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    /// <summary>A real writer that blocks until it is opened, throws while it is broken, and keeps the lines it wrote.</summary>
    internal sealed class GatedWriter(bool open = false) : TextWriter
    {
        private readonly ManualResetEventSlim _open = new(open);
        private readonly List<string> _lines = [];

        /// <summary>Released at each attempt to write.</summary>
        public SemaphoreSlim Entered { get; } = new(0);

        public volatile bool Broken;

        public List<string> Lines { get { lock (_lines) return [.. _lines]; } }

        public override Encoding Encoding => Encoding.UTF8;

        public void Open() => _open.Set();

        public override void WriteLine(string? value)
        {
            Entered.Release();
            _open.Wait();
            if (Broken) throw new IOException("the pipe is closed");
            lock (_lines) _lines.Add(value ?? "");
        }
    }
}
