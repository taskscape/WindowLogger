namespace WindowLogger;

internal sealed class CollectorClock(TimeProvider timeProvider)
{
    private DateTime _anchorUtc = timeProvider.GetUtcNow().UtcDateTime;
    private readonly long _anchorTimestamp = timeProvider.GetTimestamp();

    public DateTime UtcNow => _anchorUtc + timeProvider.GetElapsedTime(_anchorTimestamp);

    public void AlignWithHistory(DateTime? latestUtc)
    {
        DateTime now = UtcNow;
        if (latestUtc > now)
        {
            // Preserve event order across process starts after a backward UTC correction.
            _anchorUtc += latestUtc.Value - now;
        }
    }
}
