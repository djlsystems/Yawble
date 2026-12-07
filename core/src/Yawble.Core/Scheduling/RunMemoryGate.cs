using System.Globalization;

namespace Yawble.Core.Scheduling;

/// <summary>The memory budget for agent runs, in MB, read at every admission.</summary>
public interface IRunMemoryBudget
{
    long BudgetMb();
}

/// <summary>A budget no measured figure reaches: the gate never holds a run back.</summary>
public sealed class UnlimitedRunMemoryBudget : IRunMemoryBudget
{
    public static readonly UnlimitedRunMemoryBudget Instance = new();

    public long BudgetMb() => long.MaxValue;
}

/// <summary>The live sandboxed runs now and their measured memory together.</summary>
public readonly record struct RunMemoryUse(int Runs, double InUseMb)
{
    public static readonly RunMemoryUse None = new(0, 0);

    /// <summary>The one sum over the live sandboxed runs' measured memory (each run's processes together, as the Monitor shows them).</summary>
    public static RunMemoryUse Sum(IEnumerable<double> runsMb)
    {
        var runs = 0;
        var mb = 0.0;
        foreach (var r in runsMb)
        {
            runs++;
            mb += Math.Max(0, r);
        }
        return new RunMemoryUse(runs, mb);
    }
}

/// <summary>
/// Why queued runs do not start although a run slot is free: the live runs' memory has reached the budget.
/// On the wire as <c>memoryWait: { inUseMb, budgetMb }</c>.
/// </summary>
public sealed record MemoryWait(long InUseMb, long BudgetMb)
{
    /// <summary>"waiting for memory (X GB of Y GB in use)", GB to one decimal.</summary>
    public string Text => $"waiting for memory ({Gb(InUseMb)} GB of {Gb(BudgetMb)} GB in use)";

    public static string Gb(long mb) => (mb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture);
}

/// <summary>
/// The memory budget as a start gate: a queued run starts only while the live sandboxed runs' measured memory together
/// is below the budget. One run can always start when no run is going. It never stops a running run. Host runs are not
/// sandboxed runs: they are neither counted nor gated.
/// </summary>
public sealed class RunMemoryGate(IRunMemoryBudget budget, Func<RunMemoryUse> use)
{
    /// <summary>A gate that never holds a run back (no budget, nothing measured).</summary>
    public static readonly RunMemoryGate Open = new(UnlimitedRunMemoryBudget.Instance, () => RunMemoryUse.None);

    /// <summary>Null when a run may start now; else what it waits for.</summary>
    public MemoryWait? Check() => Check(use(), budget.BudgetMb());

    public static MemoryWait? Check(RunMemoryUse now, long budgetMb)
    {
        if (now.Runs == 0 || now.InUseMb < budgetMb) return null;
        return new MemoryWait((long)Math.Round(now.InUseMb, MidpointRounding.AwayFromZero), budgetMb);
    }
}
