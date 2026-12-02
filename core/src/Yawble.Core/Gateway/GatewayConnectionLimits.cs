namespace Yawble.Core.Gateway;

/// <summary>
/// How many connections the gateways hold open: in total across every run (one per <see cref="GatewayHost"/>) and per
/// run (<see cref="RunSlots"/>, one per <see cref="RunGateway"/>). A connection takes a slot when it is accepted and gives
/// it back when it closes, however it ends (a clean close, a timeout, an error or an exception in the gateway).
/// The per-run cap is below the total, so one run filling its own cap leaves room for the other runs.
/// </summary>
public sealed class GatewayConnectionLimits
{
    private int _open;

    public GatewayConnectionLimits(int maxPerRun, int maxTotal)
    {
        MaxPerRun = Math.Max(1, maxPerRun);
        MaxTotal = Math.Max(1, maxTotal);
    }

    public int MaxPerRun { get; }

    public int MaxTotal { get; }

    /// <summary>Connections open now across every run.</summary>
    public int Open => Volatile.Read(ref _open);

    /// <summary>A run's own count, under this host's total.</summary>
    public RunSlots ForRun() => new(this);

    /// <summary>Why a connection was refused: the run's cap or the total was reached.</summary>
    public enum Full
    {
        Run,
        Total,
    }

    /// <summary>One run's open connections.</summary>
    public sealed class RunSlots(GatewayConnectionLimits limits)
    {
        private int _open;

        /// <summary>Connections this run has open now.</summary>
        public int Open => Volatile.Read(ref _open);

        /// <summary>A slot for a new connection, or null and which cap was reached. Dispose the slot when the connection ends.</summary>
        public Slot? TryTake(out Full full)
        {
            full = Full.Run;
            if (Interlocked.Increment(ref _open) > limits.MaxPerRun)
            {
                Interlocked.Decrement(ref _open);
                return null;
            }
            if (Interlocked.Increment(ref limits._open) > limits.MaxTotal)
            {
                Interlocked.Decrement(ref limits._open);
                Interlocked.Decrement(ref _open);
                full = Full.Total;
                return null;
            }
            return new Slot(this);
        }

        internal void Release()
        {
            Interlocked.Decrement(ref limits._open);
            Interlocked.Decrement(ref _open);
        }
    }

    /// <summary>A held slot. Disposing it gives the slot back, once however often it is disposed.</summary>
    public sealed class Slot(RunSlots run) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) run.Release();
        }
    }
}
