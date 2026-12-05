using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WindowLogger.Shared.Activity;
using WindowLogger.Shared.Configuration;
using WindowLogger.Shared.Settings;

namespace WindowLogger;

internal static class Program
{
    private const string DatabaseFileName = "WindowLogger.db";
    private static TimeSpan _pollInterval = TimeSpan.FromMilliseconds(500);
    private static TimeSpan _inactivityThreshold = TimeSpan.FromMinutes(1);
    private static bool _storeWindowTitles = true;

    private static readonly CollectorClock Clock = new(TimeProvider.System);
    private static WindowCaptureState _captureState = new();
    private static long? _sessionStartId;
    private static DateTime _nextCheckpointUtc;
    private static ActivityDatabase? _database;
    private static readonly object LogLock = new();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private static void Main(string[] args)
    {
        using IDisposable? collectorInstance = CollectorInstance.TryAcquire();
        if (collectorInstance is null)
        {
            Console.Error.WriteLine("Another WindowLogger collector or history change is already running.");
            return;
        }

        Console.WriteLine("Active window logger started.");

        string logPath = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal)
            ? args[0]
            : Path.Combine(AppContext.BaseDirectory, DatabaseFileName);

        string? logDirectory = Path.GetDirectoryName(Path.GetFullPath(logPath));
        if (!string.IsNullOrEmpty(logDirectory))
        {
            Directory.CreateDirectory(logDirectory);
        }

        _database = new ActivityDatabase(logPath);
        MigrateLegacyCsv(logPath);
        UserSettings settings = LoadUserSettings(args);
        _pollInterval = TimeSpan.FromMilliseconds(settings.PollingIntervalMilliseconds);
        _inactivityThreshold = TimeSpan.FromSeconds(settings.InactivityThresholdSeconds);
        _storeWindowTitles = settings.StoreWindowTitles;
        ActivityRecord? recovered = _database.RecoverIncompleteSession(
            UtcNow(),
            TimeSpan.FromMinutes(settings.CrashRecoveryMaxMinutes));
        if (recovered is not null)
        {
            Console.WriteLine($"Recovered incomplete session at {recovered.Timestamp:yyyy-MM-dd HH:mm:ss}.");
        }
        Clock.AlignWithHistory(_database.ReadRecent(1).FirstOrDefault()?.UtcTimestamp);
        ActivityRetention? retention = settings.RetentionDays > 0
            ? new ActivityRetention(settings.RetentionDays, cutoff => _database.DeleteBefore(cutoff), TimeProvider.System)
            : null;
        retention?.RunIfDue();

        using CollectorPauseControl? pauseControl = OpenPauseControl(args);
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        Task pollingTask = Task.Run(() => Poll(
            pauseControl, settings.StartTrackingPaused, _pollInterval, CaptureWindow, EndSession, cancellation.Token,
            retention is null ? null : retention.RunIfDue));

        try
        {
            WaitForShutdown(args, cancellation.Token);
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                pollingTask.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                // Expected during normal shutdown.
            }

            try
            {
                EndSession();
            }
            finally
            {
                lock (LogLock)
                {
                    _database?.Dispose();
                    _database = null;
                }
            }
        }
    }

    private static UserSettings LoadUserSettings(string[] args)
    {
        int optionIndex = Array.FindIndex(args, arg =>
            string.Equals(arg, "--settings", StringComparison.OrdinalIgnoreCase));
        string path = optionIndex >= 0 && optionIndex + 1 < args.Length
            ? args[optionIndex + 1]
            : Path.Combine(AppContext.BaseDirectory, "WindowLogger.settings.json");
        return UserSettingsStore.Load(path);
    }

    private static CollectorPauseControl? OpenPauseControl(string[] args)
    {
        int eventOptionIndex = Array.FindIndex(args, arg =>
            string.Equals(arg, "--pause-event", StringComparison.OrdinalIgnoreCase));

        return eventOptionIndex >= 0 && eventOptionIndex + 1 < args.Length
            ? CollectorPauseControl.Open(args[eventOptionIndex + 1])
            : null;
    }

    private static void WaitForShutdown(string[] args, CancellationToken cancellationToken)
    {
        int eventOptionIndex = Array.FindIndex(args, arg =>
            string.Equals(arg, "--stop-event", StringComparison.OrdinalIgnoreCase));

        if (eventOptionIndex >= 0 && eventOptionIndex + 1 < args.Length)
        {
            using EventWaitHandle stopEvent = EventWaitHandle.OpenExisting(args[eventOptionIndex + 1]);
            WaitHandle.WaitAny([stopEvent, cancellationToken.WaitHandle]);
            return;
        }

        Console.WriteLine("Press Enter to exit...");
        Task inputTask = Task.Run(Console.ReadLine);
        Task cancellationTask = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        Task.WhenAny(inputTask, cancellationTask).GetAwaiter().GetResult();
    }

    internal static void Poll(
        CollectorPauseControl? pauseControl,
        bool startPaused,
        TimeSpan pollInterval,
        Action<bool> captureWindow,
        Action endSession,
        CancellationToken cancellationToken,
        Func<TimeSpan>? runMaintenance = null)
    {
        WaitHandle? changeSignal = pauseControl?.ChangeSignal;
        WaitHandle[] handles = changeSignal is not null
            ? [cancellationToken.WaitHandle, changeSignal]
            : [cancellationToken.WaitHandle];
        bool wasPaused = pauseControl?.IsPauseRequested ?? startPaused;

        while (!cancellationToken.IsCancellationRequested)
        {
            bool isPaused = pauseControl?.IsPauseRequested ?? startPaused;
            TimeSpan delay = pollInterval;
            try
            {
                if (isPaused)
                {
                    endSession();
                    pauseControl?.AcknowledgePause();
                    wasPaused = true;
                    if (pauseControl is null || changeSignal is not null)
                    {
                        delay = Timeout.InfiniteTimeSpan;
                    }
                }
                else
                {
                    captureWindow(wasPaused);
                    if (wasPaused)
                    {
                        pauseControl?.AcknowledgeResume();
                        wasPaused = false;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Window polling failed: {ex.Message}");
                if (isPaused || wasPaused)
                {
                    delay = TimeSpan.FromMilliseconds(250);
                }
            }

            if (runMaintenance is not null && !cancellationToken.IsCancellationRequested)
            {
                TimeSpan maintenanceDelay = runMaintenance();
                if (delay == Timeout.InfiniteTimeSpan || maintenanceDelay < delay)
                {
                    delay = maintenanceDelay;
                }
            }
            WaitHandle.WaitAny(handles, delay);
        }
    }

    private static void CaptureWindow(bool afterPause)
    {
        DateTime observedAt = UtcNow();
        StartSession(observedAt);
        bool inactive = UserActivityDetector.IsUserInactive(_inactivityThreshold);
        WindowInfo? window = !inactive || afterPause
            ? ReadWindow(GetForegroundWindow(), _storeWindowTitles, GetWindowProcessId, ReadWindowTitle)
            : null;
        _captureState.Observe(observedAt, inactive, window, GetExecutableName, WriteLog);
        if (observedAt >= _nextCheckpointUtc)
        {
            _database!.UpdateSessionCheckpoint(_sessionStartId!.Value, observedAt);
            _nextCheckpointUtc = observedAt.AddSeconds(30);
        }
    }

    private static DateTime UtcNow() => Clock.UtcNow;

    private static void WriteLog(DateTime timestamp, string windowTitle, string executableName, string status)
    {
        string displayName = _storeWindowTitles
            ? ActivityCapturedValue.Format(windowTitle, executableName)
            : ActivityCapturedValue.Format(string.Empty, executableName);
        WriteRecord(timestamp, displayName, status);
    }

    private static void StartSession(DateTime timestamp)
    {
        if (_sessionStartId.HasValue)
        {
            return;
        }

        _sessionStartId = WriteRecord(timestamp, string.Empty, "SessionStart");
        _captureState = new WindowCaptureState();
        _nextCheckpointUtc = timestamp;
    }

    private static void EndSession()
    {
        if (!_sessionStartId.HasValue)
        {
            return;
        }

        _captureState.Flush(WriteLog);
        WriteRecord(UtcNow(), string.Empty, "SessionEnd");
        _sessionStartId = null;
    }

    private static long WriteRecord(DateTime timestamp, string windowTitle, string status)
    {
        ActivityRecord record = ActivityRecord.Create(timestamp.ToLocalTime(), windowTitle, status);
        Console.WriteLine($"{record.Timestamp:yyyy-MM-dd HH:mm:ss},{record.WindowTitle},{record.Status}");
        lock (LogLock)
        {
            return _database!.Append(record);
        }
    }

    private static void MigrateLegacyCsv(string databasePath)
    {
        if (_database is null || _database.Count != 0)
        {
            return;
        }

        string legacyCsvPath = Path.ChangeExtension(databasePath, ".csv");
        if (!File.Exists(legacyCsvPath))
        {
            return;
        }

        int imported = _database.Import(ActivityCsv.Read(legacyCsvPath, Console.Error.WriteLine));
        if (imported == 0)
        {
            return;
        }

        string archivePath = Path.Combine(
            Path.GetDirectoryName(legacyCsvPath) ?? string.Empty,
            $"{Path.GetFileNameWithoutExtension(legacyCsvPath)}.migrated-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        File.Move(legacyCsvPath, archivePath);
        Console.WriteLine($"Imported {imported} legacy CSV records and archived the source as {archivePath}.");
    }

    internal static WindowInfo? ReadWindow(
        IntPtr handle, bool storeWindowTitles, Func<IntPtr, uint> readProcessId, Func<IntPtr, string> readTitle)
    {
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        uint processId = readProcessId(handle);
        return processId == 0 ? null : new WindowInfo(storeWindowTitles ? readTitle(handle) : string.Empty, processId);
    }

    private static uint GetWindowProcessId(IntPtr handle) =>
        GetWindowThreadProcessId(handle, out uint processId) == 0 ? 0 : processId;

    private static string ReadWindowTitle(IntPtr handle)
    {
        int titleLength = GetWindowTextLengthW(handle);
        if (titleLength <= 0)
        {
            return string.Empty;
        }

        var buffer = new StringBuilder(titleLength + 1);
        return GetWindowTextW(handle, buffer, buffer.Capacity) > 0 ? buffer.ToString() : string.Empty;
    }

    private static string GetExecutableName(uint processId)
    {
        try
        {
            using Process process = Process.GetProcessById(checked((int)processId));
            return Path.GetFileName(process.MainModule?.FileName) ?? "unknown";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "unknown";
        }
    }
}
