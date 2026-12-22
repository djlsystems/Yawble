namespace Yawble.Core.Bus;

/// <summary>One background export or import as the screens see it (a copy: it does not change after it is read).</summary>
public sealed record PackageOpInfo(
    string OpId, string Op, long? TeamId, string TeamName, string State, string Step, string? StepDetail,
    long BytesWritten, long? TotalBytes, bool TotalIsEstimate, int? Percent, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
    string Path, long? SizeBytes, string? Error, bool TeamPaused, int? StepPercent = null, IReadOnlyList<string>? Needs = null);

/// <summary>
/// The background exports and imports of this process: the running ones and the finished ones the person has not dismissed
/// (a finished one is dropped after <see cref="KeepFinished"/>). One op per team runs at a time, and one import at a time.
/// Every change raises <see cref="Changed"/>; a byte-count change at most once per <see cref="BytesEventInterval"/>.
/// </summary>
public sealed class PackageOps(TimeProvider clock)
{
    /// <summary>How long a finished op stays in the list.</summary>
    public static readonly TimeSpan KeepFinished = TimeSpan.FromMinutes(30);

    /// <summary>The shortest time between two events caused by byte counts alone (tests set it to zero).</summary>
    public TimeSpan BytesEventInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Raised on every change of an op.</summary>
    public event Action? Changed;

    private readonly Lock _lock = new();
    private readonly List<Entry> _ops = [];
    private long _next;

    /// <summary>The mutable side of one op. Read and written only under the registry's lock.</summary>
    public sealed class Entry
    {
        internal Entry(string opId, string op, long? teamId, string teamName, string path, DateTimeOffset at, CancellationTokenSource cts)
        {
            Step = op == "import" ? "checking" : "pausing";
            OpId = opId; Op = op; TeamId = teamId; TeamName = teamName; Path = path; StartedAt = at; Cts = cts;
        }

        internal string OpId { get; }
        internal string Op { get; }
        internal long? TeamId { get; set; }
        internal string TeamName { get; set; }
        internal string Path { get; }
        internal string State { get; set; } = "running";
        internal string Step { get; set; } = "";
        internal string? StepDetail { get; set; }
        internal int? StepPercent { get; set; }
        internal long Bytes { get; set; }
        internal long? Total { get; set; }
        internal DateTimeOffset StartedAt { get; }
        internal DateTimeOffset? EndedAt { get; set; }
        internal long? SizeBytes { get; set; }
        internal string? Error { get; set; }
        internal bool TeamPaused { get; set; }
        internal IReadOnlyList<string> Needs { get; set; } = [];
        internal CancellationTokenSource Cts { get; }
        internal DateTimeOffset LastBytesEvent { get; set; }
        internal bool Running => State is "running" or "cancelling";

        /// <summary>The id the screens use.</summary>
        public string Id => OpId;

        /// <summary>The token the work watches; the person's cancel fires it.</summary>
        public CancellationToken Token => Cts.Token;
    }

    /// <summary>
    /// Adds a running op. Refused as "busy" while an export of the same team runs, or while another import runs (an import has
    /// no team yet, so one at a time).
    /// </summary>
    public Entry Start(string op, long? teamId, string teamName, string path)
    {
        Entry e;
        lock (_lock)
        {
            Prune();
            if (_ops.Any(o => o.Running && o.Op == op && (op == "import" || o.TeamId == teamId)))
                throw new BusRefusal("busy", op == "import"
                    ? "an import is already running; wait for it to end or cancel it"
                    : $"'{teamName}' is already being exported; wait for it to end or cancel it");
            e = new Entry("op" + (++_next).ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8],
                op, teamId, teamName, path, clock.GetUtcNow(), new CancellationTokenSource());
            _ops.Add(e);
        }
        Changed?.Invoke();
        return e;
    }

    /// <summary>Changes an op and raises the event.</summary>
    public void Update(Entry e, Action<Entry> change)
    {
        lock (_lock)
        {
            var step = e.Step;
            var detail = e.StepDetail;
            change(e);
            // A new step or repository starts without a percent of its own.
            if (e.Step != step || e.StepDetail != detail) e.StepPercent = null;
        }
        Changed?.Invoke();
    }

    /// <summary>Sets git's own percent of the current step (null: none yet); the event goes out at most once per <see cref="BytesEventInterval"/>.</summary>
    public void SetStepPercent(Entry e, int? percent)
    {
        var raise = false;
        lock (_lock)
        {
            var value = percent is { } p ? Math.Clamp(p, 0, 100) : (int?)null;
            if (e.StepPercent == value || e.Step != "repository") return;
            e.StepPercent = value;
            var now = clock.GetUtcNow();
            if (now - e.LastBytesEvent >= BytesEventInterval) { e.LastBytesEvent = now; raise = true; }
        }
        if (raise) Changed?.Invoke();
    }

    /// <summary>Adds written bytes; the event goes out at most once per <see cref="BytesEventInterval"/>.</summary>
    public void AddBytes(Entry e, long delta)
    {
        var raise = false;
        lock (_lock)
        {
            e.Bytes += delta;
            var now = clock.GetUtcNow();
            if (now - e.LastBytesEvent >= BytesEventInterval) { e.LastBytesEvent = now; raise = true; }
        }
        if (raise) Changed?.Invoke();
    }

    /// <summary>Sets the byte count to a value read from disk (at most once per interval as well).</summary>
    public void SetBytes(Entry e, long value)
    {
        var raise = false;
        lock (_lock)
        {
            if (value == e.Bytes) return;
            e.Bytes = value;
            var now = clock.GetUtcNow();
            if (now - e.LastBytesEvent >= BytesEventInterval) { e.LastBytesEvent = now; raise = true; }
        }
        if (raise) Changed?.Invoke();
    }

    /// <summary>Ends an op in <paramref name="state"/> (done, failed or cancelled).</summary>
    public void End(Entry e, string state, string? error, long? size, bool teamPaused, IReadOnlyList<string>? needs = null)
    {
        lock (_lock)
        {
            e.StepPercent = null;
            e.State = state; e.Error = error; e.SizeBytes = size; e.TeamPaused = teamPaused; e.EndedAt = clock.GetUtcNow();
            e.Needs = state == "done" && needs is not null ? LimitNeeds(needs) : [];
            if (state == "done") { e.Step = "done"; if (size is { } s) e.Bytes = s; }
        }
        Changed?.Invoke();
    }

    /// <summary>The most lines an op shows as needs, and the most characters of one line.</summary>
    public const int MaxNeedsLines = 100, MaxNeedsLine = 300;

    /// <summary>At most <see cref="MaxNeedsLines"/> lines of at most <see cref="MaxNeedsLine"/> characters; past that the last line is "and n more".</summary>
    public static IReadOnlyList<string> LimitNeeds(IReadOnlyList<string> lines)
    {
        static string Cut(string s)
        {
            if (s.Length <= MaxNeedsLine) return s;
            var n = MaxNeedsLine - 3;
            if (char.IsHighSurrogate(s[n - 1]) && char.IsLowSurrogate(s[n])) n--;
            return s[..n] + "...";
        }
        if (lines.Count <= MaxNeedsLines) return [.. lines.Select(Cut)];
        return [.. lines.Take(MaxNeedsLines - 1).Select(Cut), $"and {lines.Count - (MaxNeedsLines - 1)} more"];
    }

    /// <summary>The running ops and the finished ones still kept, oldest first.</summary>
    public IReadOnlyList<PackageOpInfo> List()
    {
        lock (_lock)
        {
            Prune();
            return [.. _ops.Select(Info)];
        }
    }

    /// <summary>The op with this id, or null.</summary>
    public PackageOpInfo? Get(string opId)
    {
        lock (_lock) return _ops.FirstOrDefault(o => o.OpId == opId) is { } e ? Info(e) : null;
    }

    /// <summary>Cancels a running op: its work stops and cleans up. False when it already ended (or there is no such op).</summary>
    public bool Cancel(string opId)
    {
        Entry? e;
        lock (_lock)
        {
            e = _ops.FirstOrDefault(o => o.OpId == opId);
            if (e is null || !e.Running) return false;
            if (e.State == "cancelling") return true;
            e.State = "cancelling";
        }
        Changed?.Invoke();
        try { e.Cts.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    /// <summary>Takes a finished op off the list; a running one stays (false).</summary>
    public bool Dismiss(string opId)
    {
        lock (_lock)
        {
            var e = _ops.FirstOrDefault(o => o.OpId == opId);
            if (e is null) return true;
            if (e.Running) return false;
            _ops.Remove(e);
            e.Cts.Dispose();
        }
        Changed?.Invoke();
        return true;
    }

    private void Prune()
    {
        var now = clock.GetUtcNow();
        foreach (var e in _ops.Where(o => !o.Running && o.EndedAt is { } at && now - at >= KeepFinished).ToList())
        {
            _ops.Remove(e);
            e.Cts.Dispose();
        }
    }

    private static PackageOpInfo Info(Entry e)
    {
        int? percent = e.State == "done" ? 100
            : e.Total is > 0 ? (int)Math.Clamp(e.Bytes * 100 / e.Total.Value, 0, 99) : null;
        return new PackageOpInfo(e.OpId, e.Op, e.TeamId, e.TeamName, e.State, e.Step, e.StepDetail, e.Bytes, e.Total, true, percent,
            e.StartedAt, e.EndedAt, e.Path, e.SizeBytes, e.Error, e.TeamPaused, e.Step == "repository" ? e.StepPercent : null, e.Needs);
    }
}
