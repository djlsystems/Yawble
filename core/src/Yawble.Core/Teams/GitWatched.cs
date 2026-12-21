using System.Diagnostics;
using System.Text;

namespace Yawble.Core.Teams;

/// <summary>A git step that made no progress for the no-progress time and was stopped. The message is the plain reason shown to the person.</summary>
public sealed class GitStalledException(string message) : InvalidOperationException(message);

/// <summary>One running git program as the watchdog sees it. Tests give a fake that never starts a real program.</summary>
public interface IGitChild : IDisposable
{
    /// <summary>Whether the program has ended.</summary>
    bool HasExited { get; }

    /// <summary>Its exit code once it ended.</summary>
    int ExitCode { get; }

    /// <summary>The processor time it has used so far.</summary>
    TimeSpan CpuTime { get; }

    /// <summary>How many characters it has printed so far (standard output and error together).</summary>
    long OutputChars { get; }

    /// <summary>All it printed on standard output (read after it ended).</summary>
    string Stdout { get; }

    /// <summary>The tail of what it printed on standard error (read after it ended).</summary>
    string StderrTail { get; }

    /// <summary>Waits up to <paramref name="limit"/>; true when it ended. Throws OperationCanceledException when <paramref name="ct"/> is cancelled.</summary>
    bool WaitForExit(TimeSpan limit, CancellationToken ct);

    /// <summary>Stops it and everything it started.</summary>
    void KillTree();
}

/// <summary>Starts a git program for <see cref="GitRepoBundler"/>.</summary>
public interface IGitChildStarter
{
    /// <summary>Starts git with <paramref name="args"/> in <paramref name="cwd"/> (or the current folder).</summary>
    IGitChild Start(string? cwd, IReadOnlyList<string> args);
}

/// <summary>
/// The real git: a process whose output is read as it comes, so growth of it counts as progress. Its standard input is a
/// pipe of its own, closed at once: git never inherits the core's own input (the pipe from the window, with a read
/// pending on it), and never waits for a prompt.
/// </summary>
public sealed class ProcessGitChildStarter : IGitChildStarter
{
    /// <inheritdoc />
    public IGitChild Start(string? cwd, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GCM_INTERACTIVE"] = "never";
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        var process = GitProgram.Start(psi);
        // A git that already ended has a closed pipe: closing ours then is not a failure of the step.
        try { process.StandardInput.Close(); }
        catch (IOException) { }
        return new ProcessGitChild(process);
    }

    private sealed class ProcessGitChild : IGitChild
    {
        private const int TailChars = 8000;
        private readonly Process _p;
        private readonly Task _exited;
        private readonly Task[] _pumps;
        private readonly StringBuilder _stdout = new();
        private readonly StringBuilder _stderr = new();
        private long _chars;

        public ProcessGitChild(Process p)
        {
            _p = p;
            _exited = p.WaitForExitAsync();
            _pumps = [Pump(p.StandardOutput, _stdout, keepAll: true), Pump(p.StandardError, _stderr, keepAll: false)];
        }

        private Task Pump(StreamReader reader, StringBuilder into, bool keepAll) => Task.Run(() =>
        {
            var buffer = new char[4096];
            int n;
            while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                Interlocked.Add(ref _chars, n);
                lock (into)
                {
                    into.Append(buffer, 0, n);
                    if (!keepAll && into.Length > TailChars) into.Remove(0, into.Length - TailChars);
                }
            }
        });

        public bool HasExited => _p.HasExited;
        public int ExitCode => _p.ExitCode;
        public long OutputChars => Interlocked.Read(ref _chars);

        public TimeSpan CpuTime
        {
            get { try { return _p.TotalProcessorTime; } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return TimeSpan.Zero; } }
        }

        public string Stdout { get { lock (_stdout) return _stdout.ToString(); } }
        public string StderrTail { get { lock (_stderr) return _stderr.ToString(); } }

        public bool WaitForExit(TimeSpan limit, CancellationToken ct)
        {
            if (!_exited.Wait(limit, ct)) return false;
            Task.WaitAll(_pumps);
            return true;
        }

        public void KillTree()
        {
            try { _p.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        public void Dispose() => _p.Dispose();
    }
}
