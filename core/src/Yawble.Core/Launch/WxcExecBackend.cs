using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;

namespace Yawble.Core.Launch;

/// <summary>
/// Windows: the core runs the bundled wxc-exec.exe from the same sandbox release with the request
/// in an owner-only file (<see cref="WxcExec.Arguments"/>: --config, never --config-base64). The wxc-exec route
/// never reports timedOut, so the supervisor's own wall-clock timer ends the run on Windows. Interactive runs put
/// wxc-exec on a ConPTY the core owns (<see cref="SpawnWithPty(string, PtySize, ComputeLimits?)"/>). Every run's wxc-exec is
/// in a kill-on-close job the core owns, and the run's memory, process-count and CPU limits are on that job
/// (<see cref="WithLimits"/>, <see cref="WindowsRunLimits"/>; docs/run-limits-windows.md).
/// A member's run (<paramref name="owner"/>) starts on a hidden desktop of its own from <paramref name="desktops"/>
/// (<see cref="HiddenDesktops"/>), so no window it or anything it starts opens reaches the person's desktop; with no
/// <paramref name="desktops"/>, or for a host run, the process keeps the core's desktop.
/// </summary>
public sealed class WxcExecBackend(string executable, string requestDir, HiddenDesktops? desktops = null, RunOwner owner = RunOwner.Member)
    : ISandboxBackend, IRunLimitedBackend
{
    public string Name => "wxc-exec";

    /// <summary>wxc-exec refuses a request with a structured error line on stderr and exit code 1 or -1 (sandbox 1.1.0).</summary>
    public bool ExecutorReportsOnStderr => true;

    /// <summary>
    /// The request without the denied paths that do not exist on the host. The sandbox (wxc-exec 1.0.1) cannot start a
    /// run that denies a path whose parent folder is missing too (CreateProcessSecurityEnvironment, 0x80070003: a new
    /// Windows profile has no ~/.config, so ~/.config/gh stopped every run); a path that does not exist holds nothing to
    /// deny, and every run checks again. The request is unchanged when every denied path exists.
    /// </summary>
    public static string WithoutMissingDenied(string requestJson, Func<string, bool>? exists = null)
    {
        exists ??= Path.Exists;
        if (System.Text.Json.Nodes.JsonNode.Parse(requestJson) is not System.Text.Json.Nodes.JsonObject request
            || request["filesystem"]?["deniedPaths"] is not System.Text.Json.Nodes.JsonArray denied) return requestJson;
        var missing = denied.Where(n => n?.GetValue<string>() is not { } p || !exists(p)).ToList();
        if (missing.Count == 0) return requestJson;
        foreach (var n in missing) denied.Remove(n);
        return request.ToJsonString();
    }

    public ISandboxProcess Spawn(string requestJson) => Spawn(requestJson, null);

    public ISandboxProcess SpawnWithPty(string requestJson, PtySize size) => SpawnWithPty(requestJson, size, null);

    /// <summary>
    /// This backend with <paramref name="compute"/>'s limits on each run's job: both <see cref="ISandboxBackend.Spawn"/>
    /// (headless) and <see cref="ISandboxBackend.SpawnWithPty"/> (ConPTY) of the returned backend set them.
    /// </summary>
    public ISandboxBackend WithLimits(ComputeLimits compute) => new Limited(this, compute);

    /// <summary>
    /// A headless run: wxc-exec.exe --config &lt;file&gt; with piped stdout and stderr, in a kill-on-close job that
    /// carries <paramref name="compute"/>'s limits (<see cref="WindowsRunLimits"/>).
    /// </summary>
    public ISandboxProcess Spawn(string requestJson, ComputeLimits? compute)
    {
        if (!File.Exists(executable)) throw new SandboxStartException(4, $"wxc-exec.exe is missing at {executable}");
        if (!OperatingSystem.IsWindows()) throw new SandboxStartException(2, "the wxc-exec backend runs only on Windows");
        var desktop = DesktopForRun();
        var file = WriteRequest(requestJson, desktop);
        var limits = new WindowsRunLimitsSetter(compute);
        try
        {
            var process = JobPipeProcess.Start(CommandLineFor(file), limits.Set, desktop?.Name);
            return OnDesktop(new LimitedSandboxProcess(new WxcExecProcess(process, file), limits.Applied!), desktop);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            limits.Applied?.Dispose();
            desktop?.Dispose();
            try { File.Delete(file); } catch (IOException) { }
            throw new SandboxStartException(12, "wxc-exec.exe did not start: " + e.Message);
        }
    }

    /// <summary>
    /// An interactive run: wxc-exec.exe --config &lt;file&gt; on a ConPTY the core owns, in a kill-on-close job that carries
    /// <paramref name="compute"/>'s limits. Policy errors on this route come back as terminal text and an exit code (the
    /// request was validated before).
    /// </summary>
    public ISandboxProcess SpawnWithPty(string requestJson, PtySize size, ComputeLimits? compute)
    {
        if (!OperatingSystem.IsWindows()) throw new SandboxStartException(2, "the wxc-exec backend runs only on Windows");
        if (!File.Exists(executable)) throw new SandboxStartException(4, $"wxc-exec.exe is missing at {executable}");
        var desktop = DesktopForRun();
        var file = WriteRequest(requestJson, desktop);
        var limits = new WindowsRunLimitsSetter(compute);
        try
        {
            var pty = ConPtyProcess.Start(CommandLineFor(file), size, configureJob: limits.Set, desktop: desktop?.Name);
            return OnDesktop(new LimitedSandboxProcess(new WxcExecPtyProcess(pty, file), limits.Applied!), desktop);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            limits.Applied?.Dispose();
            desktop?.Dispose();
            try { File.Delete(file); } catch (IOException) { }
            throw new SandboxStartException(12, "wxc-exec.exe did not start on a ConPTY: " + e.Message);
        }
    }

    /// <summary>The hidden desktop this backend's run starts on: one for a member's run, none for a host run or without desktops.</summary>
    internal RunDesktop? DesktopForRun() => desktops?.For(owner);

    private static ISandboxProcess OnDesktop(ISandboxProcess process, RunDesktop? desktop) =>
        desktop is null ? process : new DesktopSandboxProcess(process, desktop);

    private string WriteRequest(string requestJson, RunDesktop? desktop)
    {
        try
        {
            requestJson = WithoutMissingDenied(requestJson);
            Directory.CreateDirectory(requestDir);
            var file = Path.Combine(requestDir, $"request-{Guid.NewGuid():N}.json");
            // The request carries the run token: the file lives in the core's data folder, which no sandbox is granted.
            File.WriteAllText(file, requestJson);
            return file;
        }
        catch
        {
            desktop?.Dispose();
            throw;
        }
    }

    private string CommandLineFor(string requestFile) => CommandLine.Join(TargetOs.Windows, [executable, .. WxcExec.Arguments(requestFile)]);

    /// <summary>The backend the launcher spawns a run through (<see cref="WithLimits"/>): the same wxc-exec, with the limits.</summary>
    private sealed class Limited(WxcExecBackend backend, ComputeLimits compute) : ISandboxBackend
    {
        public string Name => backend.Name;

        public bool ExecutorReportsOnStderr => backend.ExecutorReportsOnStderr;

        public ISandboxProcess Spawn(string requestJson) => backend.Spawn(requestJson, compute);

        public ISandboxProcess SpawnWithPty(string requestJson, PtySize size) => backend.SpawnWithPty(requestJson, size, compute);
    }

    /// <summary>Sets the compute block's limits on the run's job while wxc-exec is in it and still suspended.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class WindowsRunLimitsSetter(ComputeLimits? compute)
    {
        public WindowsRunLimits? Applied { get; private set; }

        public void Set(Microsoft.Win32.SafeHandles.SafeFileHandle job) => Applied = WindowsRunLimits.Apply(new WindowsComputeLimits(job), compute);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class WxcExecPtyProcess(ConPtyProcess pty, string requestFile) : ISandboxProcess
    {
        private bool _timedOut;

        public int Id => pty.Id;
        public Stream? Output => pty.Output;
        public Stream? Error => null;
        public Stream? Input => pty.Input;

        public SandboxExit? TryWait() => pty.TryGetExitCode() is { } code ? new SandboxExit(code, _timedOut) : null;

        public void Kill() => pty.Kill();

        public void KillForTimeout()
        {
            _timedOut = true;
            pty.Kill();
        }

        public void Resize(PtySize size) => pty.Resize(size);

        public void Dispose()
        {
            pty.Dispose();
            try { File.Delete(requestFile); } catch (IOException) { }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class WxcExecProcess(JobPipeProcess process, string requestFile) : ISandboxProcess
    {
        private bool _timedOut;

        public int Id => process.Id;
        public Stream? Output => process.Output;
        public Stream? Error => process.Error;
        public Stream? Input => null;

        public SandboxExit? TryWait() => process.TryGetExitCode() is { } code ? new SandboxExit(code, _timedOut) : null;

        public void Kill() => process.Kill();

        public void KillForTimeout()
        {
            _timedOut = true;
            process.Kill();
        }

        public void Resize(PtySize size) { }

        public void Dispose()
        {
            process.Dispose();
            try { File.Delete(requestFile); } catch (IOException) { }
        }
    }
}
