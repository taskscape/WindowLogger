using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WindowLogger.Shared.Activity;
using WindowLogger.Shared.Configuration;
using WindowLogger.Shared.IO;
using WindowLogger.Shared.Settings;

namespace WindowLoggerConfigGui;

public partial class MainWindow : Window
{
    private const string DefaultRelativePath = @"..\..\..\..\WindowAnalyser\appsettings.json";

    private readonly string? _initialPath;
    private AppSettings _settings = new();
    private string? _currentPath;
    private bool _isDirty;
    private bool _suppressEditorEvents;
    private int _loadedApplicationIndex = -1;
    private int _loadedExclusionIndex = -1;
    private int _loadedCategoryIndex = -1;
    private readonly DispatcherTimer _dashboardTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _pauseStatusTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly CancellationTokenSource _windowClosing = new();
    private UserSettings _userSettings = new();
    private Process? _loggerProcess;
    private EventWaitHandle? _loggerStopEvent;
    private CollectorPauseControl? _loggerPauseControl;
    private bool _startingLogger;
    private bool _loggerReady;
    private bool _settingsLoadFailed;
    private bool _stoppingLogger;
    private bool _savingUserSettings;
    private bool _closing;
    private DashboardPeriod _dashboardPeriod = DashboardPeriod.Day;
    private DateTime _dashboardAnchor = DateTime.Today;
    private DateTime _dashboardRangeStart;
    private DateTime _dashboardRangeEnd;
    private readonly DashboardDataSource _dashboardDataSource = new();
    private readonly DispatcherTimer _analyticsDebounce = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private CancellationTokenSource? _analyticsJob;
    private int _analyticsRevision;
    private int _analyticsRequest;
    private DashboardSnapshot? _dashboardSnapshot;
    private DashboardSnapshot? _analyticsView;
    private TimelineSelection? _timelineSelection;
    private TimelineSelection? _selectionBeforeDrag;
    private Canvas? _timelineDragCanvas;
    private double _timelineDragAnchor;
    private bool _controlCenterLoaded;
    private bool _updatingAnalyticsUi;
    private DateTime _previousRangeStart;
    private DateTime _previousRangeEnd;
    private DateTime _dashboardPeriodEnd;
    private int _dashboardTimerTicks;
    private readonly RuleEvaluationEngine _ruleEvaluationEngine = new();
    private RuleEvaluationResult? _lastRuleEvaluation;
    private bool _suppressRuleTesterEvents;

    private string LoggerExe => FindComponentPath("WindowLogger", "WindowLogger.exe");
    private string AnalyserExe => FindComponentPath("WindowAnalyser", "WindowAnalyser.exe");
    private string DatabaseFile => Path.Combine(Path.GetDirectoryName(LoggerExe) ?? AppContext.BaseDirectory, "WindowLogger.db");
    private string UserSettingsFile => Path.Combine(Path.GetDirectoryName(LoggerExe) ?? AppContext.BaseDirectory, "WindowLogger.settings.json");

    public MainWindow(string? initialPath = null)
    {
        _initialPath = initialPath;
        InitializeComponent();
        foreach (TextBox editor in new[]
                 {
                     AppNameText, AppIncludeText, AppExcludeText, ExclusionIncludeText,
                     CategoryNameText, CategoryIncludeText, CategoryExcludeText
                 })
        {
            editor.TextChanged += EditorField_TextChanged;
        }
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        _pauseStatusTimer.Tick += (_, _) => RefreshTrackingControls();
        _analyticsDebounce.Tick += RefreshAnalyticsAsync;
        _dashboardTimer.Tick += (_, _) =>
        {
            RefreshDashboard();
            if (++_dashboardTimerTicks % 15 == 0 && _analyticsJob is null && !_analyticsDebounce.IsEnabled)
            {
                LoadAnalyticsData();
            }
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        TryLoadDefaultConfig();
        LoadUserSettings();
        RefreshDashboard();
        _controlCenterLoaded = true;
        LoadAnalyticsData();
        RefreshRuleTester();
        _dashboardTimer.Start();
        if (_userSettings.StartTrackingOnLaunch)
        {
            await StartTrackingAsync();
        }
    }

    private void TryLoadDefaultConfig()
    {
        if (!string.IsNullOrWhiteSpace(_initialPath) && File.Exists(_initialPath))
        {
            LoadConfig(_initialPath);
            return;
        }

        string baseDirectory = AppContext.BaseDirectory;
        string localPath = Path.Combine(baseDirectory, "appsettings.json");
        if (File.Exists(localPath))
        {
            LoadConfig(localPath);
            return;
        }

        string developmentPath = Path.GetFullPath(Path.Combine(baseDirectory, DefaultRelativePath));
        if (File.Exists(developmentPath))
        {
            LoadConfig(developmentPath);
            return;
        }

        _settings = new AppSettings();
        _currentPath = null;
        RefreshAllLists();
        UpdatePathText();
        SetStatus("New configuration (no file loaded).");
    }

    private static string FindComponentPath(string projectName, string fileName)
    {
        string localPath = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(localPath))
        {
            return localPath;
        }

        string configuration = AppContext.BaseDirectory.Contains("Release", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string solutionDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        string buildDirectory = Path.Combine(solutionDirectory, projectName, "bin", configuration);
        return Directory.Exists(buildDirectory)
            ? Directory.EnumerateFiles(buildDirectory, fileName, SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault() ?? localPath
            : localPath;
    }

    private void LoadUserSettings()
    {
        try
        {
            bool settingsFileExists = File.Exists(UserSettingsFile);
            _userSettings = UserSettingsStore.Load(UserSettingsFile);
            if (!settingsFileExists)
            {
                _userSettings.LaunchAtWindowsStartup = IsWindowsStartupEnabled();
                UserSettingsStore.Save(UserSettingsFile, _userSettings);
            }
        }
        catch (Exception ex)
        {
            _settingsLoadFailed = true;
            MessageBox.Show(this, $"Tracking settings could not be loaded. Review the defaults under Privacy & Settings and save them before starting tracking.\n{ex.Message}",
                "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            _userSettings = new UserSettings();
        }

        InactivitySecondsText.Text = _userSettings.InactivityThresholdSeconds.ToString();
        PollingMillisecondsText.Text = _userSettings.PollingIntervalMilliseconds.ToString();
        RetentionDaysText.Text = _userSettings.RetentionDays.ToString();
        CrashRecoveryMinutesText.Text = _userSettings.CrashRecoveryMaxMinutes.ToString();
        ReportFolderText.Text = string.IsNullOrWhiteSpace(_userSettings.ReportFolder)
            ? AppContext.BaseDirectory
            : _userSettings.ReportFolder;
        StoreWindowTitlesCheck.IsChecked = _userSettings.StoreWindowTitles;
        StartPausedCheck.IsChecked = _userSettings.StartTrackingPaused;
        StartTrackingOnLaunchCheck.IsChecked = _userSettings.StartTrackingOnLaunch;
        LaunchAtStartupCheck.IsChecked = _userSettings.LaunchAtWindowsStartup;
    }

    private async void SaveUserSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_savingUserSettings || _stoppingLogger || _startingLogger)
        {
            return;
        }

        if (!int.TryParse(InactivitySecondsText.Text, out int inactivitySeconds) ||
            !int.TryParse(PollingMillisecondsText.Text, out int pollingMilliseconds) ||
            !int.TryParse(RetentionDaysText.Text, out int retentionDays) ||
            !int.TryParse(CrashRecoveryMinutesText.Text, out int recoveryMinutes))
        {
            ShowWarning("Timing and retention settings must be whole numbers.");
            return;
        }

        bool wasRunning = IsOwnedLoggerRunning();
        bool wasPaused = _loggerPauseControl?.IsPauseRequested == true;
        var settings = new UserSettings
        {
            InactivityThresholdSeconds = inactivitySeconds,
            PollingIntervalMilliseconds = pollingMilliseconds,
            RetentionDays = retentionDays,
            CrashRecoveryMaxMinutes = recoveryMinutes,
            ReportFolder = ReportFolderText.Text.Trim(),
            StoreWindowTitles = StoreWindowTitlesCheck.IsChecked == true,
            StartTrackingPaused = StartPausedCheck.IsChecked == true,
            StartTrackingOnLaunch = StartTrackingOnLaunchCheck.IsChecked == true,
            LaunchAtWindowsStartup = LaunchAtStartupCheck.IsChecked == true
        };
        bool titleStorageChanged = _userSettings.StoreWindowTitles != settings.StoreWindowTitles;

        _savingUserSettings = true;
        RefreshTrackingControls();
        bool settingsSaved = false;
        try
        {
            UserSettingsStore.Save(UserSettingsFile, settings);
            settingsSaved = true;
            _userSettings = settings;
            _settingsLoadFailed = false;

            bool restarted = false;
            if (wasRunning)
            {
                if (!await StopTrackingAsync())
                {
                    return;
                }
                restarted = await StartTrackingAsync(startPaused: wasPaused);
                if (_closing)
                {
                    return;
                }
            }
            else
            {
                SetStatus("Settings saved. Collector settings take effect when tracking next starts.");
                if (titleStorageChanged)
                {
                    MessageBox.Show(this,
                        "The title storage preference was saved. Any collector already running outside this Control Center "
                        + "will keep its previous setting. Stop it and start tracking here to apply the new preference.",
                        "Title Storage", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }

            ApplyWindowsStartupPreference(_userSettings.LaunchAtWindowsStartup);
            if (File.Exists(DatabaseFile) && _userSettings.RetentionDays > 0)
            {
                using var database = new ActivityDatabase(DatabaseFile);
                database.DeleteBefore(DateTime.Now.AddDays(-_userSettings.RetentionDays));
            }

            if (restarted)
            {
                SetStatus($"Settings saved to {UserSettingsFile}");
            }
        }
        catch (Exception ex)
        {
            string message = settingsSaved
                ? $"The settings file was saved. Check tracking status and restart any collector still using the previous settings.\n{ex.Message}"
                : ex.Message;
            MessageBox.Show(this, message, "Settings Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _savingUserSettings = false;
            RefreshTrackingControls();
        }
    }

    private static void ApplyWindowsStartupPreference(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled)
        {
            key.SetValue("WindowLogger", $"\"{Environment.ProcessPath}\"");
        }
        else
        {
            key.DeleteValue("WindowLogger", throwOnMissingValue: false);
        }
    }

    private static bool IsWindowsStartupEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        return key?.GetValue("WindowLogger") is string value && !string.IsNullOrWhiteSpace(value);
    }

    private async void StartTracking_Click(object sender, RoutedEventArgs e)
    {
        if (!_stoppingLogger && !_savingUserSettings)
        {
            await StartTrackingAsync();
        }
    }

    private async Task<bool> StartTrackingAsync(bool? startPaused = null)
    {
        if (_closing || _startingLogger || _settingsLoadFailed || IsOwnedLoggerRunning() ||
            CollectorInstance.IsDatabaseRegistered(DatabaseFile))
        {
            return false;
        }
        if (!File.Exists(LoggerExe))
        {
            MessageBox.Show(this, $"Logger not found: {LoggerExe}", "Tracking", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        _startingLogger = true;
        try
        {
            DisposeLoggerHandles();
            string stopEventName = $"Local\\WindowLogger-Control-{Guid.NewGuid():N}";
            bool paused = startPaused ?? _userSettings.StartTrackingPaused;
            _loggerStopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, stopEventName);
            _loggerPauseControl = CollectorPauseControl.Create(paused);
            using var startup = new CollectorStartup();
            var startInfo = startup.CreateStartInfo(LoggerExe, DatabaseFile, UserSettingsFile, stopEventName,
                _loggerPauseControl.Name);
            _loggerProcess = Process.Start(startInfo)
                ?? throw new InvalidOperationException("The logger process could not be started.");
            RefreshTrackingControls();
            await startup.WaitAsync(_loggerProcess, _windowClosing.Token);
            _loggerReady = true;
            return true;
        }
        catch (OperationCanceledException) when (_closing)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (!_closing)
            {
                if (IsOwnedLoggerRunning())
                {
                    _loggerStopEvent?.Set();
                }
                else
                {
                    DisposeLoggerHandles();
                }
                MessageBox.Show(this, ex.Message, "Tracking Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return false;
        }
        finally
        {
            _startingLogger = false;
            if (!_closing)
            {
                RefreshDashboard();
            }
        }
    }

    private void PauseTracking_Click(object sender, RoutedEventArgs e)
    {
        if (_stoppingLogger || _savingUserSettings || !_loggerReady || !IsOwnedLoggerRunning() || _loggerPauseControl is null)
        {
            return;
        }

        _loggerPauseControl.TryRequestPause(!_loggerPauseControl.IsPauseRequested);
        RefreshTrackingControls();
    }

    private async void StopTracking_Click(object sender, RoutedEventArgs e)
    {
        if (_savingUserSettings)
        {
            return;
        }
        try
        {
            await StopTrackingAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Tracking Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task<bool> StopTrackingAsync()
    {
        if (_startingLogger || _stoppingLogger || _loggerProcess is not { } process)
        {
            return false;
        }
        _stoppingLogger = true;
        RefreshTrackingControls();
        bool stopped = false;
        try
        {
            _loggerStopEvent?.Set();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                await process.WaitForExitAsync();
            }
            stopped = !_closing && ReferenceEquals(_loggerProcess, process);
            return stopped;
        }
        finally
        {
            if (stopped)
            {
                DisposeLoggerHandles();
            }
            _stoppingLogger = false;
            if (!_closing)
            {
                RefreshDashboard();
            }
        }
    }

    private bool IsOwnedLoggerRunning()
    {
        try
        {
            return _loggerProcess is { HasExited: false };
        }
        catch (InvalidOperationException)
        {
            return false;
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
        _loggerReady = false;
    }

    private void RefreshDashboard_Click(object sender, RoutedEventArgs e) => RefreshDashboard();

    private void RefreshTrackingControls()
    {
        bool owned = IsOwnedLoggerRunning();
        bool external = !owned && CollectorInstance.IsDatabaseRegistered(DatabaseFile);
        bool busy = _startingLogger || _stoppingLogger || _savingUserSettings;
        CollectorPauseState pauseState = _loggerPauseControl?.State ?? CollectorPauseState.Tracking;
        bool pending = owned && pauseState is CollectorPauseState.Pausing or CollectorPauseState.Resuming;
        TrackingStatusText.Text = _startingLogger ? "Starting…" : external ? "Running (external)" :
            !owned ? "Stopped" : !_loggerReady ? "Stopping…" : pauseState switch
        {
            CollectorPauseState.Pausing => "Pausing…",
            CollectorPauseState.Paused => "Paused",
            CollectorPauseState.Resuming => "Resuming…",
            _ => "Tracking"
        };
        StartTrackingButton.IsEnabled = !owned && !external && !busy && !_settingsLoadFailed;
        PauseTrackingButton.IsEnabled = owned && _loggerReady && !pending && !busy;
        PauseTrackingButton.Content = pauseState is CollectorPauseState.Paused or CollectorPauseState.Resuming
            ? "Resume"
            : "Pause";
        StopTrackingButton.IsEnabled = owned && !busy;
        SaveUserSettingsButton.IsEnabled = !busy;

        if (pending)
        {
            _pauseStatusTimer.Start();
        }
        else
        {
            _pauseStatusTimer.Stop();
        }
    }

    private void RefreshDashboard()
    {
        RefreshTrackingControls();
        try
        {
            if (!File.Exists(DatabaseFile))
            {
                RecentActivityList.ItemsSource = Array.Empty<string>();
            }
            else
            {
                using var database = new ActivityDatabase(DatabaseFile, readOnly: true);
                RecentActivityList.ItemsSource = database.ReadRecent(30)
                    .Select(record => $"{record.Timestamp:yyyy-MM-dd HH:mm:ss}  {record.Status,-12} {record.WindowTitle}")
                    .ToList();
            }
        }
        catch (Exception ex)
        {
            RecentActivityList.ItemsSource = new[] { $"Activity unavailable: {ex.Message}" };
        }
    }

    private void DayPeriod_Click(object sender, RoutedEventArgs e) => SetDashboardPeriod(DashboardPeriod.Day);
    private void WeekPeriod_Click(object sender, RoutedEventArgs e) => SetDashboardPeriod(DashboardPeriod.Week);
    private void MonthPeriod_Click(object sender, RoutedEventArgs e) => SetDashboardPeriod(DashboardPeriod.Month);

    private void SetDashboardPeriod(DashboardPeriod period)
    {
        _dashboardPeriod = period;
        _dashboardAnchor = DateTime.Today;
        LoadAnalyticsData();
    }

    private void PreviousPeriod_Click(object sender, RoutedEventArgs e)
    {
        _dashboardAnchor = ShiftPeriod(_dashboardAnchor, -1);
        LoadAnalyticsData();
    }

    private void NextPeriod_Click(object sender, RoutedEventArgs e)
    {
        _dashboardAnchor = ShiftPeriod(_dashboardAnchor, 1);
        LoadAnalyticsData();
    }

    private void CurrentPeriod_Click(object sender, RoutedEventArgs e)
    {
        _dashboardAnchor = DateTime.Today;
        LoadAnalyticsData();
    }

    private DateTime ShiftPeriod(DateTime value, int direction) => _dashboardPeriod switch
    {
        DashboardPeriod.Day => value.AddDays(direction),
        DashboardPeriod.Week => value.AddDays(7 * direction),
        DashboardPeriod.Month => value.AddMonths(direction),
        _ => value
    };

    private void LoadAnalyticsData()
    {
        if (!_controlCenterLoaded)
        {
            return;
        }

        (DateTime rangeStart, DateTime periodEnd) = GetPeriodRange(_dashboardAnchor, _dashboardPeriod);
        bool periodChanged = rangeStart != _dashboardRangeStart || periodEnd != _dashboardPeriodEnd;
        if (periodChanged)
        {
            ClearTimelineSelection(render: false);
            _dashboardSnapshot = new DashboardSnapshot { Timeline = [], PreviousTimeline = [], Categories = [], Applications = [] };
        }
        (_dashboardRangeStart, _dashboardPeriodEnd) = (rangeStart, periodEnd);
        (_previousRangeStart, DateTime previousPeriodEnd) = GetPeriodRange(
            ShiftPeriod(_dashboardRangeStart, -1), _dashboardPeriod);

        DateTime now = DateTime.Now;
        _dashboardRangeEnd = _dashboardRangeStart <= now && now < _dashboardPeriodEnd ? now : _dashboardPeriodEnd;
        if (_dashboardRangeStart > now)
        {
            _dashboardRangeEnd = _dashboardRangeStart;
        }

        TimeSpan elapsed = _dashboardRangeEnd.ToUniversalTime() - _dashboardRangeStart.ToUniversalTime();
        _previousRangeEnd = _dashboardRangeEnd < _dashboardPeriodEnd
            ? Min((_previousRangeStart.ToUniversalTime() + elapsed).ToLocalTime(), previousPeriodEnd)
            : previousPeriodEnd;

        if (periodChanged)
        {
            RenderAnalytics();
        }
        _analyticsRevision++;
        ApplyAnalyticsFilters();
    }

    private static DateTime Min(DateTime first, DateTime second) => first <= second ? first : second;

    private static (DateTime Start, DateTime End) GetPeriodRange(DateTime anchor, DashboardPeriod period)
    {
        DateTime day = anchor.Date;
        return period switch
        {
            DashboardPeriod.Day => (day, day.AddDays(1)),
            DashboardPeriod.Week => GetWeekRange(day),
            DashboardPeriod.Month => (new DateTime(day.Year, day.Month, 1), new DateTime(day.Year, day.Month, 1).AddMonths(1)),
            _ => (day, day.AddDays(1))
        };
    }

    private static (DateTime Start, DateTime End) GetWeekRange(DateTime day)
    {
        int offset = ((int)day.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        DateTime start = day.AddDays(-offset);
        return (start, start.AddDays(7));
    }

    private void AnalyticsFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_controlCenterLoaded && !_updatingAnalyticsUi)
        {
            ApplyAnalyticsFilters();
        }
    }

    private void ApplyAnalyticsFilters()
    {
        if (!_controlCenterLoaded || _closing)
        {
            return;
        }
        _analyticsRequest++;
        _analyticsJob?.Cancel();
        _analyticsDebounce.Stop();
        _analyticsDebounce.Start();
    }

    private async void RefreshAnalyticsAsync(object? sender, EventArgs e)
    {
        _analyticsDebounce.Stop();
        if (_closing || _analyticsJob is not null)
        {
            return;
        }

        int request = _analyticsRequest;
        using var job = new CancellationTokenSource();
        _analyticsJob = job;
        try
        {
            int revision = _analyticsRevision;
            string path = DatabaseFile;
            string configuration = AppSettingsJson.Serialize(_settings);
            string status = (AnalyticsStatusFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All";
            string search = AnalyticsSearchText.Text;
            DateTime start = _dashboardRangeStart;
            DateTime end = _dashboardRangeEnd;
            DateTime previousStart = _previousRangeStart;
            DateTime previousEnd = _previousRangeEnd;
            DashboardSnapshot snapshot = await Task.Run(() => _dashboardDataSource.Read(
                revision, path, configuration, start, end, previousStart, previousEnd, search, status, job.Token), job.Token);
            if (!job.IsCancellationRequested)
            {
                _dashboardSnapshot = snapshot;
                RenderAnalytics();
            }
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!job.IsCancellationRequested)
            {
                SetStatus($"Timeline unavailable: {ex.Message}");
            }
        }
        finally
        {
            _analyticsJob = null;
            if (!_closing && request != _analyticsRequest && !_analyticsDebounce.IsEnabled)
            {
                _analyticsDebounce.Start();
            }
        }
    }

    private void RenderAnalytics()
    {
        RenderAnalyticsDetails();
        RenderTimeline();
    }

    private void RenderAnalyticsDetails()
    {
        if (_dashboardSnapshot is null)
        {
            return;
        }

        _analyticsView = _timelineSelection is null ? _dashboardSnapshot : DashboardAnalytics.SelectTimeRange(
            _dashboardSnapshot, _timelineSelection.Start, _timelineSelection.End,
            _previousRangeStart.ToUniversalTime() + (_timelineSelection.Start.ToUniversalTime() - _dashboardRangeStart.ToUniversalTime()),
            _previousRangeStart.ToUniversalTime() + (_timelineSelection.End.ToUniversalTime() - _dashboardRangeStart.ToUniversalTime()));
        double total = _analyticsView.ActiveMinutes + _analyticsView.IdleMinutes;
        double previous = _analyticsView.PreviousMinutes;
        AnalyticsActiveText.Text = DashboardBarItem.FormatDuration(_analyticsView.ActiveMinutes);
        AnalyticsIdleText.Text = DashboardBarItem.FormatDuration(_analyticsView.IdleMinutes);
        AnalyticsPreviousText.Text = DashboardBarItem.FormatDuration(previous);
        AnalyticsChangeText.Text = previous <= 0
            ? total <= 0 ? "0%" : "New"
            : $"{(total - previous) / previous * 100:+0.#;-0.#;0}%";
        AnalyticsPeriodText.Text = FormatPeriodLabel(_dashboardRangeStart, _dashboardPeriodEnd);
        TimelineSelectionText.Text = _timelineSelection is null
            ? "Drag on any timeline to select a time range."
            : $"Selected: {_timelineSelection.Start:d MMM HH:mm:ss} – {_timelineSelection.End:d MMM HH:mm:ss}";
        ClearTimelineSelectionButton.IsEnabled = _timelineSelection is not null || _timelineDragCanvas is not null;
        DayPeriodButton.FontWeight = _dashboardPeriod == DashboardPeriod.Day ? FontWeights.Bold : FontWeights.Normal;
        WeekPeriodButton.FontWeight = _dashboardPeriod == DashboardPeriod.Week ? FontWeights.Bold : FontWeights.Normal;
        MonthPeriodButton.FontWeight = _dashboardPeriod == DashboardPeriod.Month ? FontWeights.Bold : FontWeights.Normal;

        _updatingAnalyticsUi = true;
        try
        {
            string? selectedCategory = (CategoryChartList.SelectedItem as DashboardBarItem)?.Name;
            CategoryChartList.ItemsSource = CreateBarItems(_analyticsView.Categories
                .Where(item => _timelineSelection is null || item.TotalMinutes > 0));
            CategoryChartList.SelectedItem = CategoryChartList.Items.Cast<DashboardBarItem>()
                .FirstOrDefault(item => item.Name.Equals(selectedCategory, StringComparison.OrdinalIgnoreCase));
            UpdateApplicationsForCategory();
        }
        finally
        {
            _updatingAnalyticsUi = false;
        }
    }

    private static string FormatPeriodLabel(DateTime start, DateTime end) => end - start <= TimeSpan.FromDays(1)
        ? start.ToString("dddd, d MMMM yyyy")
        : start.Year == end.AddTicks(-1).Year
            ? $"{start:d MMM} – {end.AddDays(-1):d MMM yyyy}"
            : $"{start:d MMM yyyy} – {end.AddDays(-1):d MMM yyyy}";

    private static IReadOnlyList<DashboardBarItem> CreateBarItems(IEnumerable<DashboardBreakdown> breakdowns)
    {
        DashboardBreakdown[] data = breakdowns.ToArray();
        double maximum = data.Select(item => Math.Max(item.TotalMinutes, item.PreviousMinutes)).DefaultIfEmpty(0).Max();
        return data.Select(item => new DashboardBarItem
            {
                Data = item,
                BarWidth = maximum <= 0 ? 0 : Math.Max(2, item.TotalMinutes / maximum * 230)
            })
            .ToList();
    }

    private void CategoryChartList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingAnalyticsUi)
        {
            UpdateApplicationsForCategory();
        }
    }

    private void UpdateApplicationsForCategory()
    {
        if (_analyticsView is null)
        {
            return;
        }
        string? category = (CategoryChartList.SelectedItem as DashboardBarItem)?.Name;
        IEnumerable<TimelineBlock> current = _analyticsView.Timeline;
        IEnumerable<TimelineBlock> previous = _analyticsView.PreviousTimeline;
        if (!string.IsNullOrWhiteSpace(category))
        {
            current = current.Where(block => block.Categories.Contains(category, StringComparer.OrdinalIgnoreCase));
            previous = previous.Where(block => block.Categories.Contains(category, StringComparer.OrdinalIgnoreCase));
        }

        string? selectedApplication = (ApplicationChartList.SelectedItem as DashboardBarItem)?.Name;
        ApplicationChartList.ItemsSource = CreateBarItems(Summarize(current, previous, block => block.Application)
            .Where(item => _timelineSelection is null || item.TotalMinutes > 0));
        ApplicationChartList.SelectedItem = ApplicationChartList.Items.Cast<DashboardBarItem>()
            .FirstOrDefault(item => item.Name.Equals(selectedApplication, StringComparison.OrdinalIgnoreCase));
        UpdateWindowDrillDown();
    }

    private void ApplicationChartList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingAnalyticsUi)
        {
            UpdateWindowDrillDown();
        }
    }

    private void UpdateWindowDrillDown()
    {
        if (_analyticsView is null)
        {
            return;
        }
        string? category = (CategoryChartList.SelectedItem as DashboardBarItem)?.Name;
        string? application = (ApplicationChartList.SelectedItem as DashboardBarItem)?.Name;
        IEnumerable<TimelineBlock> blocks = _analyticsView.Timeline;
        if (!string.IsNullOrWhiteSpace(category))
        {
            blocks = blocks.Where(block => block.Categories.Contains(category, StringComparer.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(application))
        {
            blocks = blocks.Where(block => block.Application.Equals(application, StringComparison.OrdinalIgnoreCase));
        }
        WindowTitleList.ItemsSource = blocks
            .GroupBy(block => new { block.WindowTitle, block.Status })
            .Select(group => new
            {
                group.Key.WindowTitle,
                group.Key.Status,
                Minutes = group.Sum(block => block.Minutes)
            })
            .OrderByDescending(item => item.Minutes)
            .Select(item => $"{DashboardBarItem.FormatDuration(item.Minutes),8}  {item.Status,-8}  {item.WindowTitle}")
            .ToList();
    }

    private void CopyWindowTitleText_Click(object sender, RoutedEventArgs e)
    {
        // Copy the row's complete formatted string, preserving duration, status, and any title text outside the visible area.
        if (sender is MenuItem { CommandParameter: string line })
        {
            Clipboard.SetText(line);
            SetStatus("Window title line copied to the clipboard.");
        }
    }

    private static IReadOnlyList<DashboardBreakdown> Summarize(
        IEnumerable<TimelineBlock> current,
        IEnumerable<TimelineBlock> previous,
        Func<TimelineBlock, string> keySelector)
    {
        Dictionary<string, TimelineBlock[]> currentGroups = current.GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, double> previousGroups = previous.GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(block => block.Minutes), StringComparer.OrdinalIgnoreCase);
        return currentGroups.Keys.Union(previousGroups.Keys, StringComparer.OrdinalIgnoreCase)
            .Select(name =>
            {
                TimelineBlock[] blocks = currentGroups.GetValueOrDefault(name) ?? [];
                return new DashboardBreakdown(
                    name,
                    blocks.Where(block => block.Status == "Active").Sum(block => block.Minutes),
                    blocks.Where(block => block.Status == "Inactive").Sum(block => block.Minutes),
                    previousGroups.GetValueOrDefault(name));
            })
            .OrderByDescending(item => item.TotalMinutes)
            .ToList();
    }

    private void TimelineCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderTimeline();

    private void TimelineCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Canvas canvas || canvas.ActualWidth <= 0 || _dashboardPeriodEnd <= _dashboardRangeStart)
        {
            return;
        }
        canvas.Focus();
        if (!canvas.CaptureMouse())
        {
            return;
        }
        _timelineDragCanvas = canvas;
        _timelineDragAnchor = e.GetPosition(canvas).X;
        _selectionBeforeDrag = _timelineSelection;
        ClearTimelineSelectionButton.IsEnabled = true;
        e.Handled = true;
    }

    private void TimelineCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender == _timelineDragCanvas && _timelineDragCanvas is not null && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateTimelineSelection(e.GetPosition(_timelineDragCanvas).X);
            e.Handled = true;
        }
    }

    private void TimelineCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender == _timelineDragCanvas && _timelineDragCanvas is not null)
        {
            UpdateTimelineSelection(e.GetPosition(_timelineDragCanvas).X);
            EndTimelineDrag();
            ClearTimelineSelectionButton.IsEnabled = _timelineSelection is not null;
            e.Handled = true;
        }
    }

    private void UpdateTimelineSelection(double position)
    {
        if (_timelineDragCanvas is null)
        {
            return;
        }
        TimelineSelection? selection = TimelineSelection.FromPositions(
            _timelineDragAnchor, position, _timelineDragCanvas.ActualWidth, _dashboardRangeStart, _dashboardPeriodEnd)
            ?? _selectionBeforeDrag;
        if (selection == _timelineSelection)
        {
            return;
        }
        _timelineSelection = selection;
        RenderAnalyticsDetails();
        RenderTimelineSelection();
    }

    private void EndTimelineDrag()
    {
        Canvas? canvas = _timelineDragCanvas;
        _timelineDragCanvas = null;
        _selectionBeforeDrag = null;
        canvas?.ReleaseMouseCapture();
    }

    private void TimelineCanvas_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (sender == _timelineDragCanvas)
        {
            _timelineSelection = _selectionBeforeDrag;
            EndTimelineDrag();
            RenderAnalyticsDetails();
            RenderTimelineSelection();
        }
    }

    private void TimelineCanvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        ClearTimelineSelection();
        e.Handled = true;
    }

    private void ClearTimelineSelection_Click(object sender, RoutedEventArgs e) => ClearTimelineSelection();

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (_timelineSelection is not null || _timelineDragCanvas is not null))
        {
            ClearTimelineSelection();
            e.Handled = true;
        }
    }

    private void ClearTimelineSelection(bool render = true)
    {
        EndTimelineDrag();
        _timelineSelection = null;
        if (render)
        {
            RenderAnalyticsDetails();
            RenderTimelineSelection();
        }
    }

    private void RenderTimelineSelection()
    {
        foreach (Canvas canvas in new[] { TimelineCanvas, CategoryTimelineCanvas, ApplicationTimelineCanvas })
        {
            TimelineRenderer.RenderSelection(canvas, _dashboardRangeStart, _dashboardPeriodEnd, _timelineSelection);
        }
    }

    private void RenderTimeline()
    {
        // SizeChanged can run while InitializeComponent is still creating the other rows.
        if (TimelineCanvas is null || CategoryTimelineCanvas is null || ApplicationTimelineCanvas is null)
        {
            return;
        }

        TimelineBlock[] blocks = _dashboardSnapshot?.Timeline.ToArray() ?? [];
        KeyValuePair<DateTime, string>[] ticks = _dashboardPeriodEnd > _dashboardRangeStart
            ? GetTimelineTicks().Select(tick => new KeyValuePair<DateTime, string>(tick, FormatTimelineTick(tick))).ToArray()
            : [];
        TimelineRenderer.Render(TimelineCanvas, blocks, _dashboardRangeStart, _dashboardPeriodEnd, ticks, TimelineGrouping.Activity, _timelineSelection);
        TimelineRenderer.Render(CategoryTimelineCanvas, blocks, _dashboardRangeStart, _dashboardPeriodEnd, ticks, TimelineGrouping.Category, _timelineSelection);
        TimelineRenderer.Render(ApplicationTimelineCanvas, blocks, _dashboardRangeStart, _dashboardPeriodEnd, ticks, TimelineGrouping.Application, _timelineSelection);
    }

    private IEnumerable<DateTime> GetTimelineTicks()
    {
        TimeSpan step = _dashboardPeriod switch
        {
            DashboardPeriod.Day => TimeSpan.FromHours(6),
            DashboardPeriod.Week => TimeSpan.FromDays(1),
            DashboardPeriod.Month => TimeSpan.FromDays(Math.Max(1, DateTime.DaysInMonth(_dashboardRangeStart.Year, _dashboardRangeStart.Month) / 6)),
            _ => TimeSpan.FromHours(6)
        };
        for (DateTime tick = _dashboardRangeStart; tick < _dashboardPeriodEnd; tick += step)
        {
            yield return tick;
        }
    }

    private string FormatTimelineTick(DateTime value) => _dashboardPeriod == DashboardPeriod.Day
        ? value.ToString("HH:mm")
        : value.ToString("ddd d");

    private async void GenerateReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(DatabaseFile) || !File.Exists(AnalyserExe))
            {
                ShowWarning("Activity data or analyser executable is not available yet.");
                return;
            }
            string reportFolder = string.IsNullOrWhiteSpace(_userSettings.ReportFolder)
                ? AppContext.BaseDirectory
                : _userSettings.ReportFolder;
            Directory.CreateDirectory(reportFolder);
            string reportPath = ReportFile.CreatePath(reportFolder, DateTime.Now);
            string configuration = AppSettingsJson.Serialize(_settings);
            var startInfo = new ProcessStartInfo(AnalyserExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                WorkingDirectory = Path.GetDirectoryName(AnalyserExe)
            };
            startInfo.ArgumentList.Add(DatabaseFile);
            startInfo.ArgumentList.Add(reportPath);
            startInfo.ArgumentList.Add("--config");
            startInfo.ArgumentList.Add("-");
            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("The analyser could not be started.");
            Task<string> errorTask = process.StandardError.ReadToEndAsync();
            using (StreamWriter input = process.StandardInput)
            {
                await input.WriteAsync(configuration);
            }
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(await errorTask);
            }
            Process.Start(new ProcessStartInfo(reportPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Report Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RunDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingEdits();
        IEnumerable<string>? titles = null;
        try
        {
            if (File.Exists(DatabaseFile))
            {
                using var database = new ActivityDatabase(DatabaseFile, readOnly: true);
                titles = database.Read()
                    .Where(record => record.Kind == ActivityRecordKind.Usage)
                    .Select(record => record.WindowTitle)
                    .Distinct()
                    .ToArray();
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Diagnostics could not read history: {ex.Message}");
        }

        IReadOnlyList<RuleDiagnostic> diagnostics = ConfigurationDiagnostics.Analyze(_settings, titles);
        DiagnosticsList.ItemsSource = diagnostics.Count == 0
            ? new[] { "No rule problems detected." }
            : diagnostics.Select(item => $"[{item.Severity}] {item.Code}: {item.Message}").ToList();
    }

    private void RefreshRuleTester()
    {
        if (!_controlCenterLoaded)
        {
            return;
        }

        try
        {
            _suppressRuleTesterEvents = true;
            if (File.Exists(DatabaseFile))
            {
                using var database = new ActivityDatabase(DatabaseFile, readOnly: true);
                RecentRuleSamples.ItemsSource = database.ReadRecent(100)
                    .Where(record => record.Kind == ActivityRecordKind.Usage)
                    .Select(record => record.WindowTitle)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(50)
                    .ToList();
            }
            else
            {
                RecentRuleSamples.ItemsSource = Array.Empty<string>();
            }
            RefreshRuleTestsGrid();
        }
        catch (Exception ex)
        {
            SetStatus($"Rule tester could not load recent activity: {ex.Message}");
        }
        finally
        {
            _suppressRuleTesterEvents = false;
        }
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_controlCenterLoaded && ReferenceEquals(e.OriginalSource, MainTabs) && ReferenceEquals(MainTabs.SelectedItem, RuleTesterTab))
        {
            RefreshRuleTester();
            EvaluateRulePreview();
        }
    }

    private void RuleTesterInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_suppressRuleTesterEvents && _controlCenterLoaded && LiveRulePreviewCheck.IsChecked == true)
        {
            EvaluateRulePreview();
        }
    }

    private void LiveRulePreview_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressRuleTesterEvents && _controlCenterLoaded && LiveRulePreviewCheck.IsChecked == true)
        {
            EvaluateRulePreview();
        }
    }

    private void TestRules_Click(object sender, RoutedEventArgs e) => EvaluateRulePreview();

    private void RecentRuleSamples_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRuleTesterEvents || RecentRuleSamples.SelectedItem is not string captured)
        {
            return;
        }
        (string title, string executable) = SplitCapturedValue(captured);
        _suppressRuleTesterEvents = true;
        RuleWindowTitleText.Text = title;
        RuleExecutableText.Text = executable;
        _suppressRuleTesterEvents = false;
        EvaluateRulePreview();
    }

    private static (string WindowTitle, string Executable) SplitCapturedValue(string captured)
    {
        int separator = captured.LastIndexOf(" [", StringComparison.Ordinal);
        return separator >= 0 && captured.EndsWith(']')
            ? (captured[..separator], captured[(separator + 2)..^1])
            : (captured, string.Empty);
    }

    private void EvaluateRulePreview()
    {
        string title = RuleWindowTitleText.Text;
        string executable = RuleExecutableText.Text;
        string captured = ActivityCapturedValue.Format(title, executable);
        CapturedPreviewText.Text = string.IsNullOrWhiteSpace(captured)
            ? "Enter a window title or executable to test."
            : captured;
        if (string.IsNullOrWhiteSpace(captured))
        {
            _lastRuleEvaluation = null;
            RuleOutcomeText.Text = "No sample entered";
            RuleCategoriesText.Text = string.Empty;
            RuleTraceList.ItemsSource = null;
            RuleWarningsList.ItemsSource = null;
            OpenMatchedApplicationButton.IsEnabled = false;
            OpenMatchedCategoryButton.IsEnabled = false;
            return;
        }

        AppSettings previewSettings = CreatePreviewSettings();
        _lastRuleEvaluation = _ruleEvaluationEngine.Evaluate(title, executable, previewSettings);
        RuleOutcomeText.Text = _lastRuleEvaluation.IsExcluded
            ? $"Excluded by rule #{_lastRuleEvaluation.MatchedExclusionIndex + 1}"
            : _lastRuleEvaluation.MatchedApplication is null
                ? "No application matched"
                : $"Application: {_lastRuleEvaluation.MatchedApplication}";
        RuleCategoriesText.Text = _lastRuleEvaluation.Categories.Count == 0
            ? "Categories: none"
            : $"Categories: {string.Join(", ", _lastRuleEvaluation.Categories)}";
        RuleTraceList.ItemsSource = _lastRuleEvaluation.Trace
            .Select(item => new RuleTraceViewModel { Trace = item })
            .ToList();
        RuleWarningsList.ItemsSource = _lastRuleEvaluation.Warnings.Count == 0
            ? new[] { "No warnings for this sample." }
            : _lastRuleEvaluation.Warnings;
        OpenMatchedApplicationButton.IsEnabled = _lastRuleEvaluation.MatchedApplicationIndex is not null;
        OpenMatchedCategoryButton.IsEnabled = _lastRuleEvaluation.MatchedCategoryIndices.Count > 0;
    }

    private AppSettings CreatePreviewSettings()
    {
        AppSettings preview = AppSettingsJson.Deserialize(AppSettingsJson.Serialize(_settings));
        if (_loadedApplicationIndex >= 0 && _loadedApplicationIndex < preview.Applications.Count)
        {
            ApplicationDefinition application = preview.Applications[_loadedApplicationIndex];
            application.Name = AppNameText.Text.Trim();
            application.Include = ParseLines(AppIncludeText);
            application.Exclude = ParseLines(AppExcludeText);
        }
        if (_loadedExclusionIndex >= 0 && _loadedExclusionIndex < preview.Exclusions.Count)
        {
            preview.Exclusions[_loadedExclusionIndex].Include = ParseLines(ExclusionIncludeText);
        }
        if (_loadedCategoryIndex >= 0 && _loadedCategoryIndex < preview.Categories.Count)
        {
            CategoryDefinition category = preview.Categories[_loadedCategoryIndex];
            category.Name = CategoryNameText.Text.Trim();
            category.IncludeApplications = ParseLines(CategoryIncludeText);
            category.ExcludeApplications = ParseLines(CategoryExcludeText);
        }
        return preview;
    }

    private void OpenMatchedApplication_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRuleEvaluation?.MatchedApplicationIndex is not int index)
        {
            return;
        }
        MainTabs.SelectedItem = ApplicationsTab;
        ApplicationsList.SelectedIndex = index;
        ApplicationsList.ScrollIntoView(ApplicationsList.SelectedItem);
    }

    private void OpenMatchedCategory_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRuleEvaluation?.MatchedCategoryIndices.FirstOrDefault(-1) is not int index || index < 0)
        {
            return;
        }
        MainTabs.SelectedItem = CategoriesTab;
        CategoriesList.SelectedIndex = index;
        CategoriesList.ScrollIntoView(CategoriesList.SelectedItem);
    }

    private void CreateRuleFromSample_Click(object sender, RoutedEventArgs e)
    {
        string pattern = !string.IsNullOrWhiteSpace(RuleExecutableText.Text)
            ? RuleExecutableText.Text.Trim()
            : RuleWindowTitleText.Text.Trim();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            ShowWarning("Enter or select a sample before creating a rule.");
            return;
        }
        string name = !string.IsNullOrWhiteSpace(RuleExecutableText.Text)
            ? Path.GetFileNameWithoutExtension(RuleExecutableText.Text.Trim())
            : "New Application";
        _settings.Applications.Add(new ApplicationDefinition { Name = name, Include = [pattern] });
        MarkDirty();
        _loadedApplicationIndex = -1;
        RefreshApplicationsList(_settings.Applications.Count - 1);
        MainTabs.SelectedItem = ApplicationsTab;
    }

    private void CopyCapturedValue_Click(object sender, RoutedEventArgs e)
    {
        string captured = ActivityCapturedValue.Format(RuleWindowTitleText.Text, RuleExecutableText.Text);
        if (!string.IsNullOrWhiteSpace(captured))
        {
            Clipboard.SetText(captured);
            SetStatus("Captured value copied to the clipboard.");
        }
    }

    private void AddRuleTest_Click(object sender, RoutedEventArgs e)
    {
        EvaluateRulePreview();
        if (_lastRuleEvaluation is null)
        {
            return;
        }
        _settings.RuleTests.Add(new RuleTestCase
        {
            Name = $"Test {_settings.RuleTests.Count + 1}",
            WindowTitle = RuleWindowTitleText.Text,
            ExecutableName = RuleExecutableText.Text,
            ExpectedApplication = _lastRuleEvaluation.MatchedApplication ?? string.Empty,
            ExpectedCategories = string.Join(", ", _lastRuleEvaluation.Categories),
            ExpectedExcluded = _lastRuleEvaluation.IsExcluded,
            LastResult = "Not run"
        });
        MarkDirty();
        RefreshRuleTestsGrid();
        RuleTestsGrid.SelectedIndex = _settings.RuleTests.Count - 1;
    }

    private void RemoveRuleTest_Click(object sender, RoutedEventArgs e)
    {
        int index = RuleTestsGrid.SelectedIndex;
        if (index < 0 || index >= _settings.RuleTests.Count)
        {
            return;
        }
        _settings.RuleTests.RemoveAt(index);
        MarkDirty();
        RefreshRuleTestsGrid();
    }

    private void RunRuleTests_Click(object sender, RoutedEventArgs e)
    {
        RuleTestsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RuleTestsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        int failures = EvaluateRuleTests(CreatePreviewSettings());
        RefreshRuleTestsGrid();
        SetStatus(failures == 0
            ? $"All {_settings.RuleTests.Count} rule tests passed."
            : $"{failures} of {_settings.RuleTests.Count} rule tests failed.");
    }

    private int EvaluateRuleTests(AppSettings settings)
    {
        int failures = 0;
        foreach (RuleTestCase test in _settings.RuleTests)
        {
            RuleEvaluationResult actual = _ruleEvaluationEngine.Evaluate(
                test.WindowTitle, test.ExecutableName, settings);
            string[] expectedCategories = test.ExpectedCategories
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool categoriesMatch = new HashSet<string>(expectedCategories, StringComparer.OrdinalIgnoreCase)
                .SetEquals(actual.Categories);
            bool passed = test.ExpectedExcluded == actual.IsExcluded &&
                string.Equals(test.ExpectedApplication, actual.MatchedApplication ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase) && categoriesMatch;
            test.LastResult = passed
                ? "Passed"
                : $"Failed: {(actual.IsExcluded ? "excluded" : actual.MatchedApplication ?? "unmatched")} / {string.Join(", ", actual.Categories)}";
            if (!passed)
            {
                failures++;
            }
        }
        return failures;
    }

    private void RefreshRuleTestsGrid()
    {
        RuleTestsGrid.ItemsSource = null;
        RuleTestsGrid.ItemsSource = _settings.RuleTests;
    }

    private void RuleTestsGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e) => MarkDirty();

    private void OpenConfig_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardChanges())
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            Title = "Open appsettings.json"
        };

        if (!string.IsNullOrWhiteSpace(_currentPath))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(_currentPath);
        }

        if (dialog.ShowDialog(this) == true)
        {
            LoadConfig(dialog.FileName);
        }
    }

    private void SaveConfig_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentPath))
        {
            SaveConfigAs();
            return;
        }

        SaveConfigToPath(_currentPath);
    }

    private void SaveConfigAs_Click(object sender, RoutedEventArgs e) => SaveConfigAs();

    private void ReloadConfig_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentPath) || !ConfirmDiscardChanges())
        {
            return;
        }

        LoadConfig(_currentPath);
    }

    private void SaveConfigAs()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            Title = "Save appsettings.json",
            FileName = "appsettings.json"
        };

        if (!string.IsNullOrWhiteSpace(_currentPath))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(_currentPath);
        }

        if (dialog.ShowDialog(this) == true)
        {
            SaveConfigToPath(dialog.FileName);
        }
    }

    private void LoadConfig(string path)
    {
        try
        {
            string json = File.ReadAllText(path);
            AppSettings settings = AppSettingsJson.Deserialize(json);

            _settings = settings;
            _currentPath = path;
            _isDirty = false;

            RefreshAllLists();
            UpdatePathText();
            SetStatus($"Loaded {path}");
            LoadAnalyticsData();
            RefreshRuleTester();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to load configuration:\n{ex.Message}", "Load Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveConfigToPath(string path)
    {
        try
        {
            CommitPendingEdits();
            if (!ValidateSettingsForSave())
            {
                return;
            }
            AppSettingsJson.Save(path, _settings);

            _currentPath = path;
            _isDirty = false;
            UpdatePathText();
            SetStatus($"Saved {path}");
            ApplyAnalyticsFilters();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save configuration:\n{ex.Message}", "Save Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RefreshAllLists()
    {
        RefreshApplicationsList(-1);
        RefreshExclusionsList(-1);
        RefreshCategoriesList(-1);
    }

    private void RefreshApplicationsList(int selectedIndex)
    {
        _loadedApplicationIndex = -1;
        ApplicationsList.ItemsSource = null;
        ApplicationsList.ItemsSource = _settings.Applications
            .Select(application => string.IsNullOrWhiteSpace(application.Name) ? "(unnamed)" : application.Name)
            .ToList();

        if (_settings.Applications.Count == 0)
        {
            ApplicationsList.SelectedIndex = -1;
            ClearApplicationFields();
            return;
        }

        ApplicationsList.SelectedIndex = NormalizeSelection(selectedIndex, _settings.Applications.Count);
    }

    private void ApplicationsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitApplicationEditor();
        int index = ApplicationsList.SelectedIndex;
        _loadedApplicationIndex = index;
        if (index < 0 || index >= _settings.Applications.Count)
        {
            ClearApplicationFields();
            return;
        }

        ApplicationDefinition application = _settings.Applications[index];
        SetEditorText(() =>
        {
            AppNameText.Text = application.Name ?? string.Empty;
            AppIncludeText.Text = JoinLines(application.Include);
            AppExcludeText.Text = JoinLines(application.Exclude);
        });
    }

    private void AddApplication_Click(object sender, RoutedEventArgs e)
    {
        string name = AppNameText.Text.Trim();
        List<string> include = ParseLines(AppIncludeText);
        if (!ValidateNamedRule(name, include, "Application name is required.", "Include keywords are required."))
        {
            return;
        }

        _settings.Applications.Add(new ApplicationDefinition
        {
            Name = name,
            Include = include,
            Exclude = ParseLines(AppExcludeText)
        });
        MarkDirty();
        _loadedApplicationIndex = -1;
        RefreshApplicationsList(_settings.Applications.Count - 1);
    }

    private void UpdateApplication_Click(object sender, RoutedEventArgs e)
    {
        int index = ApplicationsList.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        string name = AppNameText.Text.Trim();
        List<string> include = ParseLines(AppIncludeText);
        if (!ValidateNamedRule(name, include, "Application name is required.", "Include keywords are required."))
        {
            return;
        }

        if (ConfigurationDraftUpdater.ApplyApplication(
                _settings, index, name, include, ParseLines(AppExcludeText)))
        {
            MarkDirty();
        }
        _loadedApplicationIndex = -1;
        RefreshApplicationsList(index);
    }

    private void RemoveApplication_Click(object sender, RoutedEventArgs e)
    {
        int index = ApplicationsList.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        _settings.Applications.RemoveAt(index);
        MarkDirty();
        _loadedApplicationIndex = -1;
        RefreshApplicationsList(Math.Max(0, index - 1));
    }

    private void MoveApplicationUp_Click(object sender, RoutedEventArgs e) => MoveApplication(-1);

    private void MoveApplicationDown_Click(object sender, RoutedEventArgs e) => MoveApplication(1);

    private void SortApplicationNames_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.Applications.Count < 2)
        {
            return;
        }

        // Apply pending edits before sorting so renamed rules use their current names and retain their patterns.
        CommitApplicationEditor();
        int selectedIndex = ApplicationsList.SelectedIndex;
        ApplicationDefinition? selectedApplication = selectedIndex >= 0
            ? _settings.Applications[selectedIndex]
            : null;

        // Sort the saved rule order, preserving precedence between names that compare equal regardless of case.
        List<ApplicationDefinition> sortedApplications = _settings.Applications
            .OrderBy(application => application.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (!_settings.Applications.SequenceEqual(sortedApplications))
        {
            _settings.Applications = sortedApplications;
            MarkDirty();
        }

        // Refresh renamed labels even if order was unchanged, following the same application object after reordering.
        RefreshApplicationsList(selectedApplication is null ? -1 : sortedApplications.IndexOf(selectedApplication));
    }

    private void MoveApplication(int direction)
    {
        int index = ApplicationsList.SelectedIndex;
        int newIndex = index + direction;
        if (index < 0 || newIndex < 0 || newIndex >= _settings.Applications.Count)
        {
            return;
        }

        CommitApplicationEditor();
        ApplicationDefinition application = _settings.Applications[index];
        _settings.Applications.RemoveAt(index);
        _settings.Applications.Insert(newIndex, application);
        MarkDirty();
        _loadedApplicationIndex = -1;
        RefreshApplicationsList(newIndex);
    }

    private void ClearApplicationFields()
    {
        SetEditorText(() =>
        {
            AppNameText.Clear();
            AppIncludeText.Clear();
            AppExcludeText.Clear();
        });
    }

    private void RefreshExclusionsList(int selectedIndex)
    {
        _loadedExclusionIndex = -1;
        ExclusionsList.ItemsSource = null;
        ExclusionsList.ItemsSource = _settings.Exclusions
            .Select(exclusion => exclusion.Include.Count > 0 ? string.Join(" & ", exclusion.Include) : "(empty)")
            .ToList();

        if (_settings.Exclusions.Count == 0)
        {
            ExclusionsList.SelectedIndex = -1;
            SetEditorText(ExclusionIncludeText.Clear);
            return;
        }

        ExclusionsList.SelectedIndex = NormalizeSelection(selectedIndex, _settings.Exclusions.Count);
    }

    private void ExclusionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitExclusionEditor();
        int index = ExclusionsList.SelectedIndex;
        _loadedExclusionIndex = index;
        SetEditorText(() =>
        {
            ExclusionIncludeText.Text = index >= 0 && index < _settings.Exclusions.Count
                ? JoinLines(_settings.Exclusions[index].Include)
                : string.Empty;
        });
    }

    private void AddExclusion_Click(object sender, RoutedEventArgs e)
    {
        List<string> include = ParseLines(ExclusionIncludeText);
        if (include.Count == 0)
        {
            ShowWarning("Include keywords are required.");
            return;
        }

        _settings.Exclusions.Add(new ExclusionDefinition { Include = include });
        MarkDirty();
        _loadedExclusionIndex = -1;
        RefreshExclusionsList(_settings.Exclusions.Count - 1);
    }

    private void UpdateExclusion_Click(object sender, RoutedEventArgs e)
    {
        int index = ExclusionsList.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        List<string> include = ParseLines(ExclusionIncludeText);
        if (include.Count == 0)
        {
            ShowWarning("Include keywords are required.");
            return;
        }

        if (ConfigurationDraftUpdater.ApplyExclusion(_settings, index, include))
        {
            MarkDirty();
        }
        _loadedExclusionIndex = -1;
        RefreshExclusionsList(index);
    }

    private void RemoveExclusion_Click(object sender, RoutedEventArgs e)
    {
        int index = ExclusionsList.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        _settings.Exclusions.RemoveAt(index);
        MarkDirty();
        _loadedExclusionIndex = -1;
        RefreshExclusionsList(Math.Max(0, index - 1));
    }

    private void RefreshCategoriesList(int selectedIndex)
    {
        _loadedCategoryIndex = -1;
        CategoriesList.ItemsSource = null;
        CategoriesList.ItemsSource = _settings.Categories
            .Select(category => string.IsNullOrWhiteSpace(category.Name) ? "(unnamed)" : category.Name)
            .ToList();

        if (_settings.Categories.Count == 0)
        {
            CategoriesList.SelectedIndex = -1;
            ClearCategoryFields();
            return;
        }

        CategoriesList.SelectedIndex = NormalizeSelection(selectedIndex, _settings.Categories.Count);
    }

    private void CategoriesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitCategoryEditor();
        int index = CategoriesList.SelectedIndex;
        _loadedCategoryIndex = index;
        if (index < 0 || index >= _settings.Categories.Count)
        {
            ClearCategoryFields();
            return;
        }

        CategoryDefinition category = _settings.Categories[index];
        SetEditorText(() =>
        {
            CategoryNameText.Text = category.Name ?? string.Empty;
            CategoryIncludeText.Text = JoinLines(category.IncludeApplications);
            CategoryExcludeText.Text = JoinLines(category.ExcludeApplications);
        });
    }

    private void AddCategory_Click(object sender, RoutedEventArgs e)
    {
        string name = CategoryNameText.Text.Trim();
        List<string> include = ParseLines(CategoryIncludeText);
        if (!ValidateNamedRule(name, include, "Category name is required.", "Include applications are required."))
        {
            return;
        }

        _settings.Categories.Add(new CategoryDefinition
        {
            Name = name,
            IncludeApplications = include,
            ExcludeApplications = ParseLines(CategoryExcludeText)
        });
        MarkDirty();
        _loadedCategoryIndex = -1;
        RefreshCategoriesList(_settings.Categories.Count - 1);
    }

    private void UpdateCategory_Click(object sender, RoutedEventArgs e)
    {
        int index = CategoriesList.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        string name = CategoryNameText.Text.Trim();
        List<string> include = ParseLines(CategoryIncludeText);
        if (!ValidateNamedRule(name, include, "Category name is required.", "Include applications are required."))
        {
            return;
        }

        if (ConfigurationDraftUpdater.ApplyCategory(
                _settings, index, name, include, ParseLines(CategoryExcludeText)))
        {
            MarkDirty();
        }
        _loadedCategoryIndex = -1;
        RefreshCategoriesList(index);
    }

    private void RemoveCategory_Click(object sender, RoutedEventArgs e)
    {
        int index = CategoriesList.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        _settings.Categories.RemoveAt(index);
        MarkDirty();
        _loadedCategoryIndex = -1;
        RefreshCategoriesList(Math.Max(0, index - 1));
    }

    private void ClearCategoryFields()
    {
        SetEditorText(() =>
        {
            CategoryNameText.Clear();
            CategoryIncludeText.Clear();
            CategoryExcludeText.Clear();
        });
    }

    private static int NormalizeSelection(int selectedIndex, int count) =>
        selectedIndex < 0 || selectedIndex >= count ? 0 : selectedIndex;

    private static List<string> ParseLines(TextBox textBox) =>
        textBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();

    private static string JoinLines(IEnumerable<string> values) => string.Join(Environment.NewLine, values);

    private void EditorField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressEditorEvents)
        {
            MarkDirty();
            if (_controlCenterLoaded && LiveRulePreviewCheck.IsChecked == true)
            {
                EvaluateRulePreview();
            }
        }
    }

    private void SetEditorText(Action update)
    {
        _suppressEditorEvents = true;
        try
        {
            update();
        }
        finally
        {
            _suppressEditorEvents = false;
        }
    }

    private void CommitPendingEdits()
    {
        CommitApplicationEditor();
        CommitExclusionEditor();
        CommitCategoryEditor();
    }

    private void CommitApplicationEditor()
    {
        if (ConfigurationDraftUpdater.ApplyApplication(
                _settings,
                _loadedApplicationIndex,
                AppNameText.Text.Trim(),
                ParseLines(AppIncludeText),
                ParseLines(AppExcludeText)))
        {
            MarkDirty();
        }
    }

    private void CommitExclusionEditor()
    {
        if (ConfigurationDraftUpdater.ApplyExclusion(
                _settings,
                _loadedExclusionIndex,
                ParseLines(ExclusionIncludeText)))
        {
            MarkDirty();
        }
    }

    private void CommitCategoryEditor()
    {
        if (ConfigurationDraftUpdater.ApplyCategory(
                _settings,
                _loadedCategoryIndex,
                CategoryNameText.Text.Trim(),
                ParseLines(CategoryIncludeText),
                ParseLines(CategoryExcludeText)))
        {
            MarkDirty();
        }
    }

    private bool ValidateSettingsForSave()
    {
        if (_loadedApplicationIndex < 0 &&
            (!string.IsNullOrWhiteSpace(AppNameText.Text) ||
             ParseLines(AppIncludeText).Count > 0 ||
             ParseLines(AppExcludeText).Count > 0))
        {
            ShowWarning("The application draft has not been added. Use Add New before saving.");
            return false;
        }

        if (_loadedExclusionIndex < 0 && ParseLines(ExclusionIncludeText).Count > 0)
        {
            ShowWarning("The exclusion draft has not been added. Use Add New before saving.");
            return false;
        }

        if (_loadedCategoryIndex < 0 &&
            (!string.IsNullOrWhiteSpace(CategoryNameText.Text) ||
             ParseLines(CategoryIncludeText).Count > 0 ||
             ParseLines(CategoryExcludeText).Count > 0))
        {
            ShowWarning("The category draft has not been added. Use Add New before saving.");
            return false;
        }

        if (_settings.Applications.Any(application =>
                string.IsNullOrWhiteSpace(application.Name) || application.Include.Count == 0))
        {
            ShowWarning("Every application requires a name and at least one include keyword.");
            return false;
        }

        if (_settings.Exclusions.Any(exclusion => exclusion.Include.Count == 0))
        {
            ShowWarning("Every exclusion requires at least one include keyword.");
            return false;
        }

        if (_settings.Categories.Any(category =>
                string.IsNullOrWhiteSpace(category.Name) || category.IncludeApplications.Count == 0))
        {
            ShowWarning("Every category requires a name and at least one included application.");
            return false;
        }

        RuleTestsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RuleTestsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        int failedTests = EvaluateRuleTests(_settings);
        RefreshRuleTestsGrid();
        if (failedTests > 0)
        {
            MessageBoxResult result = MessageBox.Show(this,
                $"{failedTests} of {_settings.RuleTests.Count} saved rule tests failed. Save anyway?",
                "Rule Test Failures", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            return result == MessageBoxResult.Yes;
        }

        return true;
    }

    private bool ValidateNamedRule(string name, List<string> include, string missingNameMessage, string missingIncludeMessage)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowWarning(missingNameMessage);
            return false;
        }

        if (include.Count == 0)
        {
            ShowWarning(missingIncludeMessage);
            return false;
        }

        return true;
    }

    private void MarkDirty()
    {
        _isDirty = true;
        SetStatus("Unsaved changes");
    }

    private void SetStatus(string message) => StatusText.Text = message;

    private void UpdatePathText() => ConfigPathTextBox.Text = _currentPath ?? "(not saved yet)";

    private void ShowWarning(string message) =>
        MessageBox.Show(this, message, "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);

    private bool ConfirmDiscardChanges()
    {
        CommitPendingEdits();
        if (!_isDirty)
        {
            return true;
        }

        MessageBoxResult result = MessageBox.Show(this, "You have unsaved changes. Discard them?",
            "Unsaved Changes", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        return result == MessageBoxResult.Yes;
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!ConfirmDiscardChanges())
        {
            e.Cancel = true;
            return;
        }

        _closing = true;
        _windowClosing.Cancel();
        _dashboardTimer.Stop();
        _analyticsDebounce.Stop();
        _analyticsJob?.Cancel();
        if (IsOwnedLoggerRunning())
        {
            _loggerStopEvent?.Set();
        }
        DisposeLoggerHandles();
    }
}
