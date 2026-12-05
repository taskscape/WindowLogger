using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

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

    public static IDisposable AcquireDatabaseLease(string databasePath)
    {
        string fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        try
        {
            // File sharing protects the database across Windows sessions as well.
            return new FileStream($"{fullPath}.collector-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            throw new InvalidOperationException("A collector or history change already has this database open.", ex);
        }
    }

    public static IDisposable RegisterDatabase(string databasePath) =>
        new EventWaitHandle(true, EventResetMode.ManualReset, GetDatabaseName(databasePath));

    public static bool IsDatabaseRegistered(string databasePath)
    {
        if (!EventWaitHandle.TryOpenExisting(GetDatabaseName(databasePath), out EventWaitHandle? registration))
        {
            return false;
        }
        using (registration)
        {
            return registration.WaitOne(0);
        }
    }

    private static string GetDatabaseName(string databasePath)
    {
        string normalized = Path.GetFullPath(databasePath).ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $@"Local\WindowLogger-Database-{Convert.ToHexString(hash)}";
    }
}
