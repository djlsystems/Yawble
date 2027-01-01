namespace Yawble.Core;

/// <summary>
/// A wait that began when this was made and is over once <paramref name="length"/> has passed. It is measured in elapsed
/// time (<see cref="TimeProvider.GetTimestamp"/>), not between two times of day: setting the computer's clock neither ends
/// it early nor makes it longer. For waits kept in memory only; a due time kept in the database is a clock time.
/// </summary>
internal readonly struct ElapsedWait(TimeProvider clock, TimeSpan length)
{
    private readonly TimeProvider _clock = clock;
    private readonly TimeSpan _length = length;
    private readonly long _from = clock.GetTimestamp();

    public bool Over => _clock.GetElapsedTime(_from) >= _length;
}
