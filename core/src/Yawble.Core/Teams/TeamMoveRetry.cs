using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Yawble.Core.Teams;

/// <summary>An answer the cloud gives while it restarts or is busy (408, 429, 502, 503, 504): the call is tried again.</summary>
internal sealed class MoveTransient(string why, TimeSpan? retryAfter) : Exception(why)
{
    public TimeSpan? RetryAfter => retryAfter;
}

/// <summary>
/// The one rule for the four calls of a move to the cloud (begin, put part, seal, get part): a connection that fails or is cut off, a timeout that
/// is not a cancel, and the answers 408, 429, 502, 503 and 504 wait and try again; every other answer is final. The wait grows from about a second
/// to 30 seconds, with some randomness, or is the cloud's Retry-After (at most a minute). The time without a success is added up per round
/// (one attempt and its pause, each round at most <see cref="LongestRound"/>), not read as elapsed time, because the clock runs on while the
/// computer sleeps. A call whose rounds add up to <see cref="GiveUpAfter"/> fails with <see cref="GaveUp"/>; the next call starts the sum again.
/// A cancel ends a wait at once.
/// </summary>
public sealed class MoveRetry
{
    public const string GaveUpCode = "cloud_unreachable";

    public static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LongestRetryAfter = TimeSpan.FromSeconds(60);

    /// <summary>The most one round (an attempt and the pause after it) counts toward the give-up time: the 100 s of the HTTP client's timeout and the longest Retry-After fit in it.</summary>
    public static readonly TimeSpan LongestRound = TimeSpan.FromMinutes(3);

    /// <summary>
    /// How long a call may go without a success before the move gives up. It is the sum of the rounds since the last success, each counted
    /// as at most <see cref="LongestRound"/>, so a computer that sleeps during a round does not use the time up.
    /// </summary>
    public TimeSpan GiveUpAfter { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The clock the give-up time is read from; tests set it.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>The wait itself; tests set one that moves their clock instead of waiting.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (span, ct) => Task.Delay(span, ct);

    /// <summary>A number from 0 up to 1 for the randomness of a pause; tests set it.</summary>
    public Func<double> Random { get; set; } = () => System.Random.Shared.NextDouble();

    /// <summary>One line when a wait starts and one when it ends: names and numbers only, never a bearer, key or address.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>The pause before the <paramref name="count"/>th repeat (from 1) when the cloud named none.</summary>
    public TimeSpan Pause(int count)
    {
        var seconds = Math.Min(LongestWait.TotalSeconds, FirstWait.TotalSeconds * Math.Pow(2, Math.Min(count - 1, 10)));
        return TimeSpan.FromSeconds(seconds * (0.75 + 0.25 * Math.Clamp(Random(), 0, 1)));
    }

    public static MoveRefusal GaveUp(bool busy) => new(GaveUpCode, busy
        ? "The Yawble site was too busy for 30 minutes, so the move stopped."
        : "The Yawble site could not be reached for 30 minutes, so the move stopped.");

    /// <summary>Retry-After as the cloud sends it (seconds or a date), cut to a minute; null when there is none or it cannot be read.</summary>
    public TimeSpan? RetryAfterOf(HttpResponseMessage r)
    {
        RetryConditionHeaderValue? header;
        try { header = r.Headers.RetryAfter; } catch (FormatException) { return null; }
        if (header is null) return null;
        var wait = header.Delta ?? (header.Date is { } date ? date - Clock.GetUtcNow() : (TimeSpan?)null);
        return wait is { } w ? TimeSpan.FromTicks(Math.Clamp(w.Ticks, 0, LongestRetryAfter.Ticks)) : null;
    }

    /// <summary>The transient answer for a status, or null when the status is not one to wait for.</summary>
    internal MoveTransient? TransientOf(HttpResponseMessage r) => (int)r.StatusCode is 408 or 429 or 502 or 503 or 504
        ? new MoveTransient(r.StatusCode == HttpStatusCode.ServiceUnavailable ? "busy" : "not answering", RetryAfterOf(r)) : null;

    private static string? Why(Exception e, CancellationToken ct) => e switch
    {
        MoveTransient t => t.Message,
        // A timeout of the HTTP client is a cancel exception too, but not this move's: only the move's own token ends it.
        OperationCanceledException when !ct.IsCancellationRequested => "too slow to answer",
        TimeoutException => "too slow to answer",
        HttpRequestException or IOException or SocketException => "not reachable",
        _ => null,
    };

    private TimeSpan RoundTime(long began) => TimeSpan.FromTicks(Math.Min(Clock.GetElapsedTime(began).Ticks, LongestRound.Ticks));

    public async Task<T> RunAsync<T>(string moveId, string what, Func<CancellationToken, Task<T>> attempt, CancellationToken ct)
    {
        var counted = TimeSpan.Zero;
        var roundBegan = Clock.GetTimestamp();
        var waits = 0;
        var busy = false;
        var ended = "stopped";
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                roundBegan = Clock.GetTimestamp();
                string? why = null;
                TimeSpan? after = null;
                try
                {
                    var result = await attempt(ct).ConfigureAwait(false);
                    ended = "the cloud answered again";
                    return result;
                }
                catch (Exception e) when (Why(e, ct) is not null)
                {
                    why = Why(e, ct);
                    after = (e as MoveTransient)?.RetryAfter;
                }
                busy = why == "busy";
                if (counted + RoundTime(roundBegan) >= GiveUpAfter)
                {
                    ended = "gave up";
                    throw GaveUp(busy);
                }
                var pause = after is { } named ? named : Pause(++waits);
                if (after is not null) waits++;
                if (waits == 1) Log?.Invoke($"move {moveId}: {what}: the cloud is {why}; waiting {(int)Math.Ceiling(pause.TotalSeconds)} s to try again");
                await Delay(pause, ct).ConfigureAwait(false);
                counted += RoundTime(roundBegan);
            }
        }
        finally
        {
            if (waits > 0) Log?.Invoke($"move {moveId}: {what}: the wait is over ({ended}) after {waits} repeats");
        }
    }
}
