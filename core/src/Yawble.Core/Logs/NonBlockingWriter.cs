using System.Diagnostics;
using System.Text;

namespace Yawble.Core.Logs;

using Monitor = System.Threading.Monitor; // here, not above: Yawble.Core.Monitor is a namespace

/// <summary>
/// Standard error for a process whose reader may stop reading: a full pipe would otherwise block every thread that logs.
/// Writing only puts whole lines in a bounded queue and returns at once; one background thread does the real writes.
/// When the queue is full the oldest line goes, so the last line (a "fatal:" one) always keeps its place; once writing
/// works again, one line says how many are missing. A real writer that throws loses that line and nothing else.
/// <para>
/// The thread may be stuck for good inside a real write: it holds no lock there, and nothing waits for it longer than
/// <see cref="Drain"/> does. It lives as long as the process, so a line written after <see cref="Dispose()"/> still gets its chance.
/// </para>
/// </summary>
public sealed class NonBlockingWriter : TextWriter
{
    /// <summary>Lines kept while nobody reads: hours of a normal core's output, about 1 MB of memory at 100 characters a line.</summary>
    public const int DefaultCapacity = 5000;

    public static readonly TimeSpan DefaultDrainLimit = TimeSpan.FromSeconds(1);

    /// <summary>How long a crash may take to print itself and end before the process is killed.</summary>
    public static readonly TimeSpan DefaultCrashLimit = TimeSpan.FromSeconds(10);

    private readonly TextWriter _inner;
    private readonly int _capacity;
    private readonly TimeSpan _drainLimit;
    private readonly object _gate = new(); // guards everything below; never held during a real write
    private readonly Queue<string> _lines = new();
    private readonly StringBuilder _unfinished = new();
    private long _dropped;
    private bool _writing;
    private long? _drainUntil;

    public NonBlockingWriter(TextWriter inner, int capacity = DefaultCapacity, TimeSpan? drainLimit = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _inner = inner;
        _capacity = capacity;
        _drainLimit = drainLimit ?? DefaultDrainLimit;
        Encoding = inner.Encoding;
        new Thread(WriteLines) { IsBackground = true, Name = "standard error" }.Start();
    }

    public override Encoding Encoding { get; }

    public static string DroppedLine(long count) =>
        $"({count} log {(count == 1 ? "line is" : "lines are")} missing here: standard error was not being read. The Diagnostics log has every line.)";

    public override void Write(char value)
    {
        lock (_gate) Add(value);
    }

    public override void Write(string? value)
    {
        if (value is null) return;
        lock (_gate)
            foreach (var c in value) Add(c);
    }

    public override void WriteLine(string? value)
    {
        lock (_gate)
        {
            foreach (var c in value ?? "") Add(c);
            EndLine();
        }
    }

    /// <summary>Does nothing: a flush in the middle of the run must not wait either. <see cref="Drain"/> waits.</summary>
    public override void Flush() { }

    /// <summary>
    /// Waits until every queued line is written; false when the time ran out first. The limit counts from the first call,
    /// so the several ways out of the process share it.
    /// </summary>
    public bool Drain()
    {
        lock (_gate)
        {
            if (_unfinished.Length > 0) EndLine();
            var until = _drainUntil ??= Environment.TickCount64 + (long)_drainLimit.TotalMilliseconds;
            while (_lines.Count > 0 || _writing)
            {
                var left = until - Environment.TickCount64;
                if (left <= 0) return false;
                Monitor.Wait(_gate, TimeSpan.FromMilliseconds(left));
            }
            return true;
        }
    }

    /// <summary>
    /// For AppDomain.UnhandledException. The runtime prints the exception to standard error itself, past this queue, and
    /// would hang there for good on a full pipe: the process would be neither working nor gone. So the exception goes to
    /// the log file first, and a process still here after <paramref name="limit"/> is killed.
    /// </summary>
    public void Crashing(DiagnosticLog log, object exception, TimeSpan? limit = null)
    {
        new Thread(() =>
        {
            Thread.Sleep(limit ?? DefaultCrashLimit);
            Process.GetCurrentProcess().Kill();
        }) { IsBackground = true, Name = "crash limit" }.Start();
        log.Write("unhandled exception: " + exception);
        Drain();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Drain();
        base.Dispose(disposing);
    }

    private void Add(char c)
    {
        if (c == '\n') EndLine();
        else _unfinished.Append(c);
    }

    private void EndLine()
    {
        if (_unfinished.Length > 0 && _unfinished[^1] == '\r') _unfinished.Length--;
        if (_lines.Count == _capacity)
        {
            _lines.Dequeue();
            _dropped++;
        }
        _lines.Enqueue(_unfinished.ToString());
        _unfinished.Clear();
        Monitor.PulseAll(_gate);
    }

    private void WriteLines()
    {
        while (true)
        {
            string line;
            long dropped;
            lock (_gate)
            {
                _writing = false;
                Monitor.PulseAll(_gate);
                while (_lines.Count == 0) Monitor.Wait(_gate);
                line = _lines.Dequeue();
                dropped = _dropped;
                _dropped = 0;
                _writing = true;
            }
            try
            {
                if (dropped > 0) _inner.WriteLine(DroppedLine(dropped));
                dropped = 0;
                _inner.WriteLine(line);
                _inner.Flush();
            }
            catch (Exception)
            {
                // A closed pipe, say. The log file has the line; this one counts as missing here.
                lock (_gate) _dropped += dropped + 1;
            }
        }
    }
}
