using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowLogger.Shared.Activity;
using WindowLogger.Shared.Settings;
using Wpf = System.Windows;

namespace WindowLoggerTray;

public sealed class TrayController : IDisposable
{
    private readonly TrayIcon _trayIcon;
    private readonly MenuItem _startLoggingItem;
    private readonly MenuItem _pauseLoggingItem;
    private readonly MenuItem _resumeLoggingItem;
    private readonly MenuItem _stopLoggingItem;
    private readonly MenuItem _generateReportItem;
    private readonly MenuItem _exportDataItem;
    private readonly MenuItem _importDataItem;
    private readonly MenuItem _clearDataItem;
    private Process? _loggerProcess;
    private EventWaitHandle? _loggerStopEvent;
    private CollectorPauseControl? _loggerPauseControl;
    private bool _ownsLoggerProcess;
    private readonly DispatcherTimer _pauseStatusTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _analysisInProgress;
    private bool _changingHistory;
    private bool _stoppingLogger;
    private bool _disposed;

    private string LoggerExe => FindComponentPath("WindowLogger", "WindowLogger.exe");
    private string AnalyserExe => FindComponentPath("WindowAnalyser", "WindowAnalyser.exe");
    private string ConfigGuiExe => FindComponentPath("WindowLoggerConfigGui", "WindowLoggerConfigGui.exe");
    private string DatabaseFile => Path.Combine(Path.GetDirectoryName(LoggerExe) ?? string.Empty, "WindowLogger.db");
    private string UserSettingsFile => Path.Combine(Path.GetDirectoryName(LoggerExe) ?? string.Empty, "WindowLogger.settings.json");
    private string ConfigFile => Path.Combine(Path.GetDirectoryName(AnalyserExe) ?? string.Empty, "appsettings.json");
    private string ReportFile
    {
        get
        {
            UserSettings settings = UserSettingsStore.Load(UserSettingsFile);
            string folder = string.IsNullOrWhiteSpace(settings.ReportFolder) ? AppContext.BaseDirectory : settings.ReportFolder;
            return Path.Combine(folder, "Report.xlsx");
        }
    }

    public TrayController()
    {
        _startLoggingItem = CreateMenuItem("Start Logging", (_, _) => StartLogger());
        _pauseLoggingItem = CreateMenuItem("Pause Logging", (_, _) => RequestPause(paused: true));
        _resumeLoggingItem = CreateMenuItem("Resume Logging", (_, _) => RequestPause(paused: false));
        _stopLoggingItem = CreateMenuItem("Stop Logging", async (_, _) => await StopLoggerAsync());
        _generateReportItem = CreateMenuItem("Generate Report & Open", async (_, _) => await RunAnalysisAsync());
        _exportDataItem = CreateMenuItem("Export Activity to CSV...", async (_, _) => await ExportDataAsync());
        _importDataItem = CreateMenuItem("Import Activity from CSV...", async (_, _) => await ImportDataAsync());
        _clearDataItem = CreateMenuItem("Clear Collected Data", async (_, _) => await ClearDataAsync());

        ContextMenu contextMenu = CreateContextMenu();
        contextMenu.Opened += (_, _) => UpdateMenuState();
        _trayIcon = new TrayIcon("Window Logger Controller", contextMenu);
        _pauseStatusTimer.Tick += (_, _) => UpdateMenuState();
        CheckExistingProcess();
    }

    private ContextMenu CreateContextMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(_startLoggingItem);
        menu.Items.Add(_pauseLoggingItem);
        menu.Items.Add(_resumeLoggingItem);
        menu.Items.Add(_stopLoggingItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(_generateReportItem);
        menu.Items.Add(_exportDataItem);
        menu.Items.Add(_importDataItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("Edit Configuration (GUI)", (_, _) => OpenConfigGui()));
        menu.Items.Add(CreateMenuItem("Edit Configuration (JSON)", (_, _) => OpenConfigJson()));
        menu.Items.Add(_clearDataItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("Exit", (_, _) => Wpf.Application.Current.Shutdown()));
        return menu;
    }

    private static MenuItem CreateMenuItem(string header, Wpf.RoutedEventHandler clickHandler)
    {
        var item = new MenuItem { Header = header };
        item.Click += clickHandler;
        return item;
    }

    private static string FindComponentPath(string projectName, string fileName)
    {
        string baseDirectory = AppContext.BaseDirectory;
        string localPath = Path.Combine(baseDirectory, fileName);
        if (File.Exists(localPath))
        {
            return localPath;
        }

        string configuration = baseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string solutionDirectory = Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", ".."));
        string buildDirectory = Path.Combine(solutionDirectory, projectName, "bin", configuration);
        if (Directory.Exists(buildDirectory))
        {
            string? projectPath = Directory
                .EnumerateFiles(buildDirectory, fileName, SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (projectPath is not null)
            {
                return projectPath;
            }
        }

        return localPath;
    }

    private void StartLogger(bool? startPaused = null)
    {
        if (_disposed || _changingHistory || _stoppingLogger || IsLoggerRunning())
        {
            return;
        }

        if (!File.Exists(LoggerExe))
        {
            ShowError($"Could not find {LoggerExe}.");
            return;
        }

        try
        {
            DisposeLoggerHandles();

            UserSettings settings = UserSettingsStore.Load(UserSettingsFile);
            bool paused = startPaused ?? settings.StartTrackingPaused;
            string stopEventName = $"Local\\WindowLogger-{Guid.NewGuid():N}";
            _loggerStopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, stopEventName);
            _loggerPauseControl = CollectorPauseControl.Create(paused);

            var startInfo = new ProcessStartInfo
            {
                FileName = LoggerExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(LoggerExe)
            };
            startInfo.ArgumentList.Add(DatabaseFile);
            startInfo.ArgumentList.Add("--stop-event");
            startInfo.ArgumentList.Add(stopEventName);
            startInfo.ArgumentList.Add("--pause-event");
            startInfo.ArgumentList.Add(_loggerPauseControl.Name);
            startInfo.ArgumentList.Add("--settings");
            startInfo.ArgumentList.Add(UserSettingsFile);

            _loggerProcess = Process.Start(startInfo)
                ?? throw new InvalidOperationException("The logger process could not be created.");
            _ownsLoggerProcess = true;
            if (paused)
            {
                _pauseStatusTimer.Start();
            }
            else
            {
                _trayIcon.ShowBalloon("Window Logger", "Logging started.");
            }
        }
        catch (Exception ex)
        {
            DisposeLoggerHandles();
            ShowError($"Failed to start logger: {ex.Message}");
        }

        UpdateMenuState();
    }

    private void RequestPause(bool paused)
    {
        if (!_changingHistory && !_stoppingLogger && _ownsLoggerProcess && IsLoggerRunning() &&
            _loggerPauseControl?.TryRequestPause(paused) == true)
        {
            _pauseStatusTimer.Start();
            UpdateMenuState();
        }
    }

    private async Task StopLoggerAsync(bool showNotification = true)
    {
        if (_stoppingLogger || (_changingHistory && showNotification) || _loggerProcess is not { } process)
        {
            return;
        }

        _stoppingLogger = true;
        UpdateMenuState();
        try
        {
            if (!process.HasExited)
            {
                _loggerStopEvent?.Set();
                if (!await WaitForExitAsync(process, TimeSpan.FromSeconds(3)))
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    if (!await WaitForExitAsync(process, TimeSpan.FromSeconds(1)))
                    {
                        throw new TimeoutException("The logger is still running after the stop request.");
                    }
                }
            }

            if (ReferenceEquals(_loggerProcess, process))
            {
                DisposeLoggerHandles();
            }
            if (showNotification && !_disposed)
            {
                _trayIcon.ShowBalloon("Window Logger", "Logging stopped.");
            }
        }
        catch (Exception ex) when (showNotification)
        {
            if (!_disposed)
            {
                ShowError($"Failed to stop logger: {ex.Message}");
            }
        }
        finally
        {
            _stoppingLogger = false;
            UpdateMenuState();
        }
    }

    private async Task RunAnalysisAsync()
    {
        if (_analysisInProgress || _changingHistory)
        {
            return;
        }

        _analysisInProgress = true;
        UpdateMenuState();

        try
        {
            if (!File.Exists(AnalyserExe))
            {
                ShowError($"{AnalyserExe} not found.");
                return;
            }

            if (!File.Exists(DatabaseFile))
            {
                ShowError($"No activity database found at:\n{DatabaseFile}\n\nPlease run the logger first to generate data.");
                return;
            }

            string reportPath = ReportFile;
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath) ?? AppContext.BaseDirectory);

            var startInfo = new ProcessStartInfo
            {
                FileName = AnalyserExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(AnalyserExe)
            };
            startInfo.ArgumentList.Add(DatabaseFile);
            startInfo.ArgumentList.Add(reportPath);

            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("The analyser process could not be created.");
            Task<string> errorOutputTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string errorOutput = (await errorOutputTask).Trim();

            if (process.ExitCode != 0 || !File.Exists(reportPath))
            {
                string details = string.IsNullOrWhiteSpace(errorOutput) ? string.Empty : $"\n\n{errorOutput}";
                ShowError($"Report generation failed with exit code {process.ExitCode}.{details}");
                return;
            }

            Process.Start(new ProcessStartInfo(reportPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError($"Analysis failed: {ex.Message}");
        }
        finally
        {
            _analysisInProgress = false;
            UpdateMenuState();
        }
    }

    private async Task ExportDataAsync()
    {
        if (_analysisInProgress || _changingHistory || !File.Exists(DatabaseFile))
        {
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export WindowLogger activity",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"WindowLogger-{DateTime.Now:yyyy-MM-dd}.csv"
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _analysisInProgress = true;
        UpdateMenuState();
        try
        {
            await RunAnalyserCommandAsync(["export", DatabaseFile, dialog.FileName]);
            _trayIcon.ShowBalloon("Window Logger", "Activity exported to CSV.");
        }
        catch (Exception ex)
        {
            ShowError($"CSV export failed: {ex.Message}");
        }
        finally
        {
            _analysisInProgress = false;
            UpdateMenuState();
        }
    }

    private async Task ImportDataAsync()
    {
        if (!CanChangeHistory())
        {
            return;
        }

        if (IsLoggerRunning() && !_ownsLoggerProcess)
        {
            ShowError("Activity cannot be replaced because this tray instance does not own the running logger. Stop that logger first.");
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import WindowLogger activity",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            DefaultExt = ".csv",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        Wpf.MessageBoxResult confirmation = Wpf.MessageBox.Show(
            "Importing replaces all activity currently stored in WindowLogger. Continue?",
            "Import Activity",
            Wpf.MessageBoxButton.YesNo,
            Wpf.MessageBoxImage.Warning);
        if (confirmation != Wpf.MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            if (await ChangeHistoryAsync(() => RunAnalyserCommandAsync(["import", dialog.FileName, DatabaseFile, "--replace"])))
            {
                _trayIcon.ShowBalloon("Window Logger", "CSV activity imported successfully.");
            }
        }
        catch (Exception ex)
        {
            ShowError($"CSV import failed: {ex.Message}");
        }
    }

    private async Task RunAnalyserCommandAsync(IReadOnlyList<string> arguments)
    {
        if (!File.Exists(AnalyserExe))
        {
            throw new FileNotFoundException("The analyser executable was not found.", AnalyserExe);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = AnalyserExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(AnalyserExe)
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The analyser process could not be created.");
        Task<string> errorOutputTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string errorOutput = (await errorOutputTask).Trim();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(errorOutput)
                    ? $"The analyser exited with code {process.ExitCode}."
                    : errorOutput);
        }
    }

    private void OpenConfigGui()
    {
        if (!File.Exists(ConfigGuiExe))
        {
            ShowError($"{ConfigGuiExe} not found.");
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo(ConfigGuiExe) { UseShellExecute = true };
            startInfo.ArgumentList.Add(ConfigFile);
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            ShowError($"Failed to open the configuration editor: {ex.Message}");
        }
    }

    private void OpenConfigJson()
    {
        if (!File.Exists(ConfigFile))
        {
            ShowError($"{ConfigFile} not found.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(ConfigFile) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError($"Failed to open the configuration file: {ex.Message}");
        }
    }

    private async Task ClearDataAsync()
    {
        if (!CanChangeHistory())
        {
            return;
        }
        if (IsLoggerRunning() && !_ownsLoggerProcess)
        {
            ShowError("Activity cannot be cleared because this tray instance does not own the running logger. Stop that logger first.");
            return;
        }

        Wpf.MessageBoxResult result = Wpf.MessageBox.Show(
            $"Are you sure you want to delete the activity database?\nTarget: {DatabaseFile}",
            "Clear Data",
            Wpf.MessageBoxButton.YesNo,
            Wpf.MessageBoxImage.Warning);
        if (result != Wpf.MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            if (await ChangeHistoryAsync(() =>
            {
                DeleteDatabaseFiles(DatabaseFile);
                return Task.CompletedTask;
            }))
            {
                _trayIcon.ShowBalloon("Data Cleared", "The activity database has been deleted.");
            }
        }
        catch (Exception ex)
        {
            ShowError($"Failed to clear data: {ex.Message}");
        }
    }

    private bool CanChangeHistory() => !_disposed && !_analysisInProgress && !_changingHistory && !_stoppingLogger;

    private async Task<bool> ChangeHistoryAsync(Func<Task> changeHistory)
    {
        if (!CanChangeHistory())
        {
            return false;
        }

        bool wasRunning = IsLoggerRunning();
        if (wasRunning && !_ownsLoggerProcess)
        {
            throw new InvalidOperationException("Stop the external logger before changing activity history.");
        }
        bool wasPaused = _loggerPauseControl?.IsPauseRequested == true;
        bool stopped = false;
        _changingHistory = true;
        UpdateMenuState();
        try
        {
            await RunWithCollectorStoppedAsync(async () =>
            {
                if (wasRunning)
                {
                    await StopLoggerAsync(showNotification: false);
                    stopped = true;
                }
            }, CollectorInstance.TryAcquire, changeHistory);
            return !_disposed;
        }
        finally
        {
            _changingHistory = false;
            if (stopped)
            {
                StartLogger(startPaused: wasPaused);
            }
            UpdateMenuState();
        }
    }

    internal static async Task RunWithCollectorStoppedAsync(
        Func<Task> stopLogger, Func<IDisposable?> acquireCollectorInstance, Func<Task> changeHistory)
    {
        await stopLogger();
        using IDisposable collectorInstance = acquireCollectorInstance()
            ?? throw new InvalidOperationException("A collector is already running. Stop it before changing activity history.");
        await changeHistory();
    }

    private void CheckExistingProcess()
    {
        Process[] existing = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(LoggerExe));
        if (existing.Length > 0)
        {
            _loggerProcess = existing[0];
            _ownsLoggerProcess = false;
        }

        foreach (Process process in existing.Skip(1))
        {
            process.Dispose();
        }

        UpdateMenuState();
    }

    private bool IsLoggerRunning()
    {
        if (_loggerProcess is null)
        {
            return false;
        }

        try
        {
            return !_loggerProcess.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void UpdateMenuState()
    {
        if (_disposed)
        {
            return;
        }
        bool isRunning = IsLoggerRunning();
        bool owned = isRunning && _ownsLoggerProcess;
        bool trackingBusy = _stoppingLogger || _changingHistory;
        CollectorPauseState pauseState = _loggerPauseControl?.State ?? CollectorPauseState.Tracking;
        bool pending = owned && pauseState is CollectorPauseState.Pausing or CollectorPauseState.Resuming;
        _startLoggingItem.IsEnabled = !isRunning && !trackingBusy;
        _stopLoggingItem.IsEnabled = isRunning && !trackingBusy;
        _pauseLoggingItem.IsEnabled = owned && !trackingBusy && pauseState == CollectorPauseState.Tracking;
        _resumeLoggingItem.IsEnabled = owned && !trackingBusy && pauseState == CollectorPauseState.Paused;
        _pauseLoggingItem.Header = owned && pauseState == CollectorPauseState.Pausing ? "Pausing…" : "Pause Logging";
        _resumeLoggingItem.Header = owned && pauseState == CollectorPauseState.Resuming ? "Resuming…" : "Resume Logging";
        _generateReportItem.IsEnabled = !_analysisInProgress && !_changingHistory;
        _exportDataItem.IsEnabled = _generateReportItem.IsEnabled && File.Exists(DatabaseFile);
        _importDataItem.IsEnabled = CanChangeHistory() && (!isRunning || owned);
        _clearDataItem.IsEnabled = _importDataItem.IsEnabled;

        if (!pending && _pauseStatusTimer.IsEnabled)
        {
            _pauseStatusTimer.Stop();
            if (owned)
            {
                _trayIcon.ShowBalloon("Window Logger",
                    pauseState == CollectorPauseState.Paused ? "Tracking paused." : "Tracking resumed.");
            }
        }
    }

    private static void ShowError(string message) =>
        Wpf.MessageBox.Show(message, "Window Logger Error", Wpf.MessageBoxButton.OK, Wpf.MessageBoxImage.Error);

    private static void DeleteDatabaseFiles(string databasePath)
    {
        foreach (string path in new[] { databasePath, $"{databasePath}-wal", $"{databasePath}-shm" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private void DisposeLoggerHandles()
    {
        _loggerProcess?.Dispose();
        _loggerProcess = null;
        _loggerStopEvent?.Dispose();
        _loggerStopEvent = null;
        _pauseStatusTimer.Stop();
        _loggerPauseControl?.Dispose();
        _loggerPauseControl = null;
        _ownsLoggerProcess = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsLoggerProcess && IsLoggerRunning())
        {
            _loggerStopEvent?.Set();
        }
        DisposeLoggerHandles();

        _trayIcon.Dispose();
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
