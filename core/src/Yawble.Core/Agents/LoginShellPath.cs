namespace Yawble.Core.Agents;

/// <summary>
/// The PATH of the person's login shell (<c>$SHELL -ilc 'printf %s "$PATH"'</c>), on macOS and Linux. One answer, good or
/// failed, is reused for <see cref="Reuse"/>: detection also runs at every launch. After a failed read the last good PATH
/// is used, so one slow shell does not make an installed agent disappear. Calls at the same time share one shell, and a
/// caller that gives up does not stop it for the others.
/// </summary>
public sealed class LoginShellPath(ICliProcessRunner runner, TimeProvider? clock = null)
{
    /// <summary>How long one answer is used before the shell is asked again.</summary>
    public static readonly TimeSpan Reuse = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The runner stops the shell at <see cref="DetectionHost.LoginShellTimeout"/>; this much later the read is given up. A
    /// program the profile left running can hold the shell's output open after the shell itself has ended.
    /// </summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private Task<IReadOnlyList<string>?>? _running;
    private IReadOnlyList<string>? _lastGood;
    private DateTimeOffset? _readAt;

    /// <summary>The PATH's entries, or null when it cannot be read and never was.</summary>
    public Task<IReadOnlyList<string>?> GetAsync(string shell, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_running is null)
            {
                // A clock set back counts as too old.
                if (_readAt is { } at && _clock.GetUtcNow() - at is var age && age >= TimeSpan.Zero && age < Reuse)
                    return Task.FromResult(_lastGood);
                _running = Task.Run(() => RefreshAsync(shell), CancellationToken.None);
            }
            return _running.WaitAsync(ct);
        }
    }

    private async Task<IReadOnlyList<string>?> RefreshAsync(string shell)
    {
        IReadOnlyList<string>? read = null;
        try
        {
            read = await ReadAsync(shell);
        }
        catch (Exception)
        {
            // Not read: the last good answer stands.
        }
        lock (_gate)
        {
            _lastGood = read ?? _lastGood;
            _readAt = _clock.GetUtcNow();
            _running = null;
            return _lastGood;
        }
    }

    private async Task<IReadOnlyList<string>?> ReadAsync(string shell)
    {
        const string marker = DetectionHost.LoginShellMarker;
        // fish keeps PATH as a list ("$PATH" joins it with spaces): join it with ':' itself.
        var value = shell[(shell.LastIndexOf('/') + 1)..] == "fish" ? "(string join : $PATH)" : "\"$PATH\"";
        var script = $"printf '{marker}%s{marker}' {value}";
        using var stop = new CancellationTokenSource();
        CliProbeResult r;
        try
        {
            r = await runner.RunAsync(new CliProbeCommand(shell, ["-ilc", script], new Dictionary<string, string>(), DetectionHost.LoginShellTimeout), stop.Token)
                .WaitAsync(DetectionHost.LoginShellTimeout + Grace, _clock);
        }
        catch (TimeoutException)
        {
            await stop.CancelAsync();
            return null;
        }
        if (r.StartError is not null || r.TimedOut || r.ExitCode != 0) return null;
        var start = r.Stdout.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += marker.Length;
        var end = r.Stdout.IndexOf(marker, start, StringComparison.Ordinal);
        if (end < 0) return null;
        var dirs = r.Stdout[start..end].Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return dirs.Length == 0 ? null : dirs;
    }
}
