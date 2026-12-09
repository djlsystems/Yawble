using Yawble.Core.Ops;

namespace Yawble.Core.Scheduling;

/// <summary>
/// The kernel memory watchdog's hold as a start gate, next to the memory budget's (<see cref="RunMemoryGate"/>): while the
/// watchdog holds (<see cref="KernelMemoryWatchdog.Holds"/>), no queued agent run, interactive session or script run starts,
/// not even the one run the memory gate always lets start. Runs already going are untouched; host runs are not gated. Not
/// applicable (no source on this computer) never holds.
/// </summary>
public static class KernelHoldGate
{
    /// <summary>A gate that never holds.</summary>
    public static readonly Func<KernelMemoryHold?> Open = () => null;

    /// <summary>Why a run may not start now (the watchdog's hold reason), or null when it may.</summary>
    public static Func<KernelMemoryHold?> Of(KernelMemoryWatchdog? watchdog) =>
        watchdog is null ? Open : () => watchdog.HoldReason;

    /// <summary>
    /// When the watchdog's state changes or Run anyway turns on, admission runs again at once (the same calls a memory
    /// measure makes), so held runs start without waiting for an unrelated event.
    /// </summary>
    public static void ReadmitOnChange(KernelMemoryWatchdog watchdog, params Action[] readmit)
    {
        watchdog.StateChanged += _ =>
        {
            foreach (var again in readmit) again();
        };
    }
}
