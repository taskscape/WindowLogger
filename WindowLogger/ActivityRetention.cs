namespace WindowLogger;

internal sealed class ActivityRetention(int retentionDays, Action<DateTime> prune, TimeProvider timeProvider)
{
    private long? _lastAttempt;
    private TimeSpan _interval = TimeSpan.FromHours(1);

    public TimeSpan RunIfDue()
    {
        if (_lastAttempt is long lastAttempt)
        {
            TimeSpan remaining = _interval - timeProvider.GetElapsedTime(lastAttempt);
            if (remaining > TimeSpan.Zero)
            {
                return remaining;
            }
        }

        try
        {
            prune(timeProvider.GetLocalNow().DateTime.AddDays(-retentionDays));
            _interval = TimeSpan.FromHours(1);
        }
        catch (Exception ex)
        {
            _interval = TimeSpan.FromMinutes(1);
            Console.Error.WriteLine($"Activity retention failed: {ex.Message}");
        }

        _lastAttempt = timeProvider.GetTimestamp();
        return _interval;
    }
}
