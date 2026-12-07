using System.Globalization;

namespace Yawble.Core.Policy;

/// <summary>
/// The memory for agent runs (app.runMemoryMb): how much memory all live sandboxed runs together may use before the
/// next run waits to start. A start gate, never a kill. The same on every OS. This is the only place the machine's
/// memory is read.
/// </summary>
public static class RunMemoryBudget
{
    /// <summary>The smallest budget the person may set: 1 GB.</summary>
    public const int MinMb = 1024;

    /// <summary>The default budget, in percent of the machine's memory.</summary>
    public const int DefaultPercent = 60;

    public const string TooSmall = "Memory for agent runs must be at least 1 GB.";

    /// <summary>This computer's physical memory in MB, as the runtime reads it; 0 when it cannot be read.</summary>
    public static long MachineMemoryMb()
    {
        var bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return bytes > 0 ? bytes / (1024 * 1024) : 0;
    }

    /// <summary>
    /// The default budget on a machine of <paramref name="machineMb"/> MB: 60% of it, rounded down, exact for any
    /// long (no overflow). 0 when the machine's memory is not known (0 or below).
    /// </summary>
    public static long DefaultMb(long machineMb)
    {
        if (machineMb <= 0) return 0;
        return machineMb / 100 * DefaultPercent + machineMb % 100 * DefaultPercent / 100;
    }

    /// <summary>
    /// The budget in force: the person's <see cref="AppPolicy.RunMemoryMb"/> when set, else <see cref="DefaultMb"/>.
    /// With neither (no setting and the machine's memory not known) there is no budget: <see cref="long.MaxValue"/>.
    /// </summary>
    public static long EffectiveMb(AppPolicy app, long machineMb)
    {
        if (app.RunMemoryMb is { } mb) return mb;
        return machineMb > 0 ? DefaultMb(machineMb) : long.MaxValue;
    }

    /// <summary>
    /// Why <paramref name="runMemoryMb"/> cannot be saved, or null when it can: null (the default) always can; under
    /// <see cref="MinMb"/> is <see cref="TooSmall"/>; above the machine's memory (when known) is refused with its size.
    /// </summary>
    public static string? Problem(int? runMemoryMb, long machineMb)
    {
        if (runMemoryMb is not { } mb) return null;
        if (mb < MinMb) return TooSmall;
        if (machineMb > 0 && mb > machineMb) return TooLarge(machineMb);
        return null;
    }

    /// <summary>"Memory for agent runs can't be more than this computer's memory (N GB)." N: the machine's GB, at most one decimal.</summary>
    public static string TooLarge(long machineMb) =>
        $"Memory for agent runs can't be more than this computer's memory ({Gb(machineMb)} GB).";

    /// <summary>MB as GB with at most one decimal (16384 is "16", 16200 is "15.8").</summary>
    public static string Gb(long mb) => (Math.Floor(mb / 1024.0 * 10) / 10).ToString("0.#", CultureInfo.InvariantCulture);
}
