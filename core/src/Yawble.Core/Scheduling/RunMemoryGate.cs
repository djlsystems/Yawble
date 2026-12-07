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
/// The memory budget for agent runs from the saved global policy: app.runMemoryMb when set, else 60% of this computer's
/// memory (Policy.RunMemoryBudget). Read at every check, so a saved setting applies at the next admission. An unreadable
/// policy counts as no setting. <see cref="long.MaxValue"/> (no setting and the machine's memory unknown): no gate.
/// </summary>
public sealed class PolicyRunMemoryBudget(Func<Policy.AppPolicy> app, Func<long> machineMb, Action<string>? log = null) : IRunMemoryBudget
{
    private int _warned;

    public static PolicyRunMemoryBudget From(string connectionString, Action<string>? log = null)
    {
        var store = new Policy.PolicyStore(connectionString);
        return new PolicyRunMemoryBudget(() => store.GetGlobal().App, Policy.RunMemoryBudget.MachineMemoryMb, log);
    }

    public long BudgetMb()
    {
        var machine = machineMb();
        try
        {
            return Policy.RunMemoryBudget.EffectiveMb(app(), machine);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _warned, 1) == 0)
                log?.Invoke($"the global policy could not be read ({ex.Message}); the memory for agent runs is the default");
            return machine > 0 ? Policy.RunMemoryBudget.DefaultMb(machine) : long.MaxValue;
        }
    }
}

/// <summary>
/// The memory budget as a start gate: a queued run starts only while the live sandboxed runs' measured memory together
/// is below the budget. One run can always start when no run is going. It never stops a running run. Host runs are not
/// sandboxed runs: they are neither counted nor gated.
/// While a budget is set, runs start gently: after a start no further run starts on memory grounds until the runs'
/// memory has been measured again (<see cref="Measured"/>), so the new run is counted before the next one starts.
/// The bus and the script runner share one gate, so this holds across both.
/// </summary>
public sealed class RunMemoryGate(IRunMemoryBudget budget, Func<RunMemoryUse> use)
{
    /// <summary>A gate that never holds a run back (no budget, nothing measured).</summary>
    public static readonly RunMemoryGate Open = new(UnlimitedRunMemoryBudget.Instance, () => RunMemoryUse.None);

    private readonly Lock _lock = new();
    private bool _startedSinceMeasure;

    /// <summary>Null when a run may start now; else what it waits for. Reserves nothing (for answers that only report).</summary>
    public MemoryWait? Check() => Check(reserve: false);

    /// <summary>
    /// Null when a run may start now, and the start is counted: while a budget is set, the next start waits for the next
    /// measure. Else what the run waits for, and nothing is counted.
    /// </summary>
    public MemoryWait? TryStart() => Check(reserve: true);

    /// <summary>
    /// A run starts although the gate answered a wait (the one run that may always start when none is going): counted
    /// like any start, so the next one waits for the next measure.
    /// </summary>
    public void Started()
    {
        if (budget.BudgetMb() == long.MaxValue) return;
        lock (_lock) _startedSinceMeasure = true;
    }

    /// <summary>The going runs' memory was measured again: a run started since is counted now, the next may start.</summary>
    public void Measured()
    {
        lock (_lock) _startedSinceMeasure = false;
    }

    private MemoryWait? Check(bool reserve)
    {
        var now = use();
        var budgetMb = budget.BudgetMb();
        if (Check(now, budgetMb) is { } over) return over;
        if (budgetMb == long.MaxValue) return null;
        lock (_lock)
        {
            if (_startedSinceMeasure) return Wait(now, budgetMb);
            if (reserve) _startedSinceMeasure = true;
            return null;
        }
    }

    public static MemoryWait? Check(RunMemoryUse now, long budgetMb)
    {
        if (now.Runs == 0 || now.InUseMb < budgetMb) return null;
        return Wait(now, budgetMb);
    }

    private static MemoryWait Wait(RunMemoryUse now, long budgetMb) =>
        new((long)Math.Round(now.InUseMb, MidpointRounding.AwayFromZero), budgetMb);
}
