using System.Runtime.Versioning;

namespace WindowLogger.Shared.Activity;

[SupportedOSPlatform("windows")]
public static class CollectorInstance
{
    private const string Name = @"Local\WindowLogger-Collector-D78EF332-EED0-4B29-B475-6D74299D71E5";

    public static IDisposable? TryAcquire()
    {
        // The lifetime of the named object excludes other collectors across processes and async operations.
        var marker = new Mutex(initiallyOwned: false, Name, out bool created);
        if (created)
        {
            return marker;
        }

        marker.Dispose();
        return null;
    }
}
