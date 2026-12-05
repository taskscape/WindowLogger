using System;

namespace WindowLoggerConfigGui;

public sealed record TimelineSelection(DateTime Start, DateTime End)
{
    public static TimelineSelection? FromPositions(
        double anchor, double position, double width, DateTime rangeStart, DateTime rangeEnd)
    {
        DateTime startUtc = rangeStart.ToUniversalTime();
        long ticks = (rangeEnd.ToUniversalTime() - startUtc).Ticks;
        if (width <= 0 || ticks <= 0)
        {
            return null;
        }
        double left = Math.Clamp(Math.Min(anchor, position), 0, width);
        double right = Math.Clamp(Math.Max(anchor, position), 0, width);
        if (right - left < 3)
        {
            return null;
        }
        return new TimelineSelection(
            startUtc.AddTicks((long)Math.Round(ticks * (left / width))).ToLocalTime(),
            startUtc.AddTicks((long)Math.Round(ticks * (right / width))).ToLocalTime());
    }
}
