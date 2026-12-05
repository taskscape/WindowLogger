using Microsoft.Data.Sqlite;
using WindowAnalyser;
using WindowLogger.Shared.Activity;
using WindowLogger.Shared.Configuration;

namespace WindowLogger.Tests;

public sealed class ActivitySnapshotTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private string _path = null!;

    [SetUp]
    public void SetUp() => _path = Path.Combine(Path.GetTempPath(), $"WindowLogger-{Guid.NewGuid():N}.db");

    [TearDown]
    public void TearDown()
    {
        foreach (string path in new[] { _path, $"{_path}-wal", $"{_path}-shm", Path.ChangeExtension(_path, ".csv") })
        {
            File.Delete(path);
        }
    }

    [Test]
    public void Clock_fallback_keeps_the_session_in_absolute_order_and_counts_elapsed_time()
    {
        DateTimeOffset beforeRollback = new(2026, 10, 25, 2, 50, 0, TimeSpan.FromHours(2));
        DateTimeOffset afterRollback = new(2026, 10, 25, 2, 10, 0, TimeSpan.FromHours(1));
        var editor = ActivityRecord.Create(beforeRollback, "Editor", "Active");
        var browser = ActivityRecord.Create(afterRollback, "Browser", "Active");
        DateTime first = beforeRollback.UtcDateTime;
        DateTime end = afterRollback.UtcDateTime.AddMinutes(20);
        using var database = new ActivityDatabase(_path);
        database.Import([Marker(first.AddMinutes(-5), "SessionStart"), editor, browser, Marker(end, "SessionEnd")]);

        Assert.That(database.Read().Where(record => record.Kind == ActivityRecordKind.Usage).ToArray(),
            Is.EqualTo(new[] { editor, browser }));
        Assert.That(TimelineMinutes(database.ReadSnapshot(), first, end), Is.EqualTo(40));
        Assert.That(WorkbookMinutes(_path), Is.EqualTo(40));
    }

    [Test]
    public void Restart_after_a_backward_utc_change_preserves_both_sessions()
    {
        using var database = new ActivityDatabase(_path);
        DateTime firstEnd = Start.AddMinutes(10);
        database.Import([Marker(Start, "SessionStart"), Usage(Start), Marker(firstEnd, "SessionEnd")]);

        var time = new ManualTimeProvider(firstEnd.AddMinutes(-15));
        var clock = new CollectorClock(time);
        clock.AlignWithHistory(database.ReadRecent(1).Single().UtcTimestamp);
        DateTime restart = clock.UtcNow;
        database.Append(Marker(restart, "SessionStart"));
        database.Append(ActivityRecord.Create(restart, "Browser", "Active"));
        time.Advance(TimeSpan.FromMinutes(10));
        DateTime end = clock.UtcNow;
        database.Append(Marker(end, "SessionEnd"));

        var windows = new AnalysisEngine(new AppSettings()).Analyze(new SqliteLogReader().Read(_path)).Windows;
        Assert.Multiple(() =>
        {
            Assert.That(restart, Is.EqualTo(firstEnd));
            Assert.That(windows.Single(row => row.Window == "Editor").Minutes, Is.EqualTo(10));
            Assert.That(windows.Single(row => row.Window == "Browser").Minutes, Is.EqualTo(10));
            Assert.That(TimelineMinutes(database.ReadSnapshot(), Start, end), Is.EqualTo(20));
        });
    }

    [Test]
    public void Legacy_database_can_be_read_before_migration_and_keeps_its_local_times_afterward()
    {
        DateTime localStart = new(2026, 1, 10, 10, 0, 0);
        using (var connection = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE activity_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_ticks INTEGER NOT NULL,
                    window_title TEXT NOT NULL, status TEXT NOT NULL);
                INSERT INTO activity_events (timestamp_ticks, window_title, status) VALUES ($time, 'Editor', 'Active');
                """;
            command.Parameters.AddWithValue("$time", localStart.Ticks);
            command.ExecuteNonQuery();
        }

        using (var legacy = new ActivityDatabase(_path, readOnly: true))
        {
            Assert.That(legacy.Read().Single().Timestamp, Is.EqualTo(localStart));
        }
        using (var writable = new ActivityDatabase(_path))
        {
            writable.Append(Marker(localStart.AddMinutes(15), "SessionEnd"));
        }
        using var migrated = new ActivityDatabase(_path, readOnly: true);
        Assert.That(migrated.ReadSnapshot().First().Timestamp, Is.EqualTo(localStart));
        Assert.That(WorkbookMinutes(_path), Is.EqualTo(15));
    }

    [Test]
    public void Dashboard_workbook_and_recovery_use_the_same_durable_checkpoint()
    {
        using var database = new ActivityDatabase(_path);
        long session = database.Append(Marker(Start, "SessionStart"));
        database.Append(Usage(Start));
        DateTime check = Start.AddHours(2);
        database.UpdateSessionCheckpoint(session, check);
        DateTime now = Start.AddHours(8);

        Assert.That(TimelineMinutes(database.ReadSnapshot(Start, now), Start, now), Is.EqualTo(120));
        Assert.That(WorkbookMinutes(_path), Is.EqualTo(120));
        Assert.That(database.Read().Last().Kind, Is.EqualTo(ActivityRecordKind.Usage));
        Assert.That(database.RecoverIncompleteSession(now, TimeSpan.FromMinutes(5))?.UtcTimestamp, Is.EqualTo(check));
        Assert.That(WorkbookMinutes(_path), Is.EqualTo(120));
    }

    [Test]
    public void Recovery_preserves_the_checkpoint_even_when_it_is_ahead_of_the_restart_clock()
    {
        using var database = new ActivityDatabase(_path);
        long session = database.Append(Marker(Start, "SessionStart"));
        database.Append(Usage(Start));
        DateTime checkpoint = Start.AddMinutes(30);
        database.UpdateSessionCheckpoint(session, checkpoint);

        Assert.That(WorkbookMinutes(_path), Is.EqualTo(30));
        var recovered = database.RecoverIncompleteSession(Start.AddMinutes(10), TimeSpan.FromMinutes(5));

        Assert.Multiple(() =>
        {
            Assert.That(recovered?.UtcTimestamp, Is.EqualTo(checkpoint));
            Assert.That(WorkbookMinutes(_path), Is.EqualTo(30));
            Assert.That(TimelineMinutes(database.ReadSnapshot(), Start, checkpoint), Is.EqualTo(30));
        });
    }

    [Test]
    public void Open_usage_without_a_checkpoint_has_no_inferred_tail_in_either_view()
    {
        using var database = new ActivityDatabase(_path);
        database.Import([Marker(Start, "SessionStart"), Usage(Start)]);
        DateTime end = Start.AddHours(8);

        Assert.That(TimelineMinutes(database.ReadSnapshot(Start, end), Start, end), Is.Zero);
        Assert.That(WorkbookMinutes(_path), Is.Zero);
        ActivityRecord[] snapshot = database.ReadSnapshot().ToArray();
        Assert.That(snapshot.Last().Kind, Is.EqualTo(ActivityRecordKind.SessionEnd));
        Assert.That(snapshot.Last().UtcTimestamp, Is.EqualTo(Start));
        database.Import(snapshot, replace: true);
        Assert.That(database.RecoverIncompleteSession(end, TimeSpan.FromMinutes(5)), Is.Null);
    }

    [Test]
    public void Pruning_an_open_session_with_an_old_checkpoint_preserves_a_future_confirmed_interval()
    {
        using var database = new ActivityDatabase(_path);
        long session = database.Append(Marker(Start, "SessionStart"));
        database.Append(Usage(Start));
        database.UpdateSessionCheckpoint(session, Start.AddMinutes(1));
        DateTime cutoff = Start.AddHours(1);
        DateTime end = cutoff.AddMinutes(10);

        database.DeleteBefore(cutoff);
        Assert.That(TimelineMinutes(database.ReadSnapshot(cutoff, end), cutoff, end), Is.Zero);
        database.UpdateSessionCheckpoint(session, end);
        Assert.That(TimelineMinutes(database.ReadSnapshot(cutoff, end), cutoff, end), Is.EqualTo(10));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Retention_keeps_the_part_of_an_interval_after_the_cutoff(bool open)
    {
        using var database = new ActivityDatabase(_path);
        long session = database.Append(Marker(Start, "SessionStart"));
        database.Append(Usage(Start));
        DateTime cutoff = Start.AddHours(1);
        DateTime end = cutoff.AddMinutes(30);
        if (open)
        {
            database.UpdateSessionCheckpoint(session, end);
        }
        else
        {
            database.Append(Marker(end, "SessionEnd"));
        }

        database.DeleteBefore(cutoff);
        database.DeleteBefore(cutoff);

        Assert.That(database.Read().All(record => record.UtcTimestamp >= cutoff), Is.True);
        Assert.That(TimelineMinutes(database.ReadSnapshot(cutoff, end), cutoff, end), Is.EqualTo(30));
        Assert.That(WorkbookMinutes(_path), Is.EqualTo(30));
        if (open)
        {
            Assert.That(database.RecoverIncompleteSession(end.AddHours(1), TimeSpan.FromMinutes(5))?.UtcTimestamp,
                Is.EqualTo(end));
        }
    }

    [Test]
    public void Scheduled_retention_prunes_newly_expired_history_without_reopening_the_database()
    {
        using var database = new ActivityDatabase(_path);
        database.Import([Marker(Start, "SessionStart"), Usage(Start), Marker(Start.AddMinutes(30), "SessionEnd")]);
        var time = new ManualTimeProvider(Start.AddDays(1).AddMinutes(-15));
        var retention = new ActivityRetention(1, cutoff => database.DeleteBefore(cutoff), time);

        retention.RunIfDue();
        Assert.That(database.Count, Is.EqualTo(3));
        time.Advance(TimeSpan.FromMinutes(59));
        Assert.That(retention.RunIfDue(), Is.EqualTo(TimeSpan.FromMinutes(1)));
        Assert.That(database.Count, Is.EqualTo(3));
        time.Advance(TimeSpan.FromMinutes(1));
        retention.RunIfDue();
        Assert.That(database.Count, Is.Zero);
    }

    [Test]
    public void Scheduled_retention_retries_after_a_temporary_failure()
    {
        var time = new ManualTimeProvider(Start);
        int attempts = 0;
        var retention = new ActivityRetention(1, _ =>
        {
            if (++attempts == 1)
            {
                throw new IOException("Database busy.");
            }
        }, time);

        Assert.That(retention.RunIfDue(), Is.EqualTo(TimeSpan.FromMinutes(1)));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(retention.RunIfDue(), Is.EqualTo(TimeSpan.FromHours(1)));
        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public void Range_export_clips_a_spanning_interval_even_if_no_record_falls_inside_the_range()
    {
        using var database = new ActivityDatabase(_path);
        database.Import([Marker(Start, "SessionStart"), Usage(Start), Marker(Start.AddHours(2), "SessionEnd")]);
        DateTime from = Start.AddMinutes(30);
        DateTime to = Start.AddMinutes(90);
        string csv = Path.ChangeExtension(_path, ".csv");

        ActivityCsv.Write(csv, database.ReadSnapshot(from, to));
        ActivityRecord[] restored = ActivityCsv.ReadStrict(csv).ToArray();

        Assert.That(restored.Select(record => record.UtcTimestamp), Is.EqualTo(new[] { from, to }));
        Assert.That(restored.Last().Kind, Is.EqualTo(ActivityRecordKind.SessionEnd));
        Assert.That(TimelineMinutes(restored, from, to), Is.EqualTo(60));
    }

    [Test]
    public void Range_export_does_not_infer_work_between_an_unclosed_usage_and_the_next_session_start()
    {
        using var database = new ActivityDatabase(_path);
        database.Import([Usage(Start), Marker(Start.AddHours(2), "SessionStart")]);

        Assert.That(database.ReadSnapshot(Start.AddMinutes(30), Start.AddMinutes(90)).ToArray(), Is.Empty);
    }

    [Test]
    public void Csv_round_trip_keeps_subsecond_ticks_and_absolute_instants()
    {
        string csv = Path.ChangeExtension(_path, ".csv");
        ActivityRecord[] records =
        [
            Usage(Start.AddTicks(1_000_001)),
            ActivityRecord.Create(Start.AddTicks(9_000_002), "Browser", "Active"),
            Marker(Start.AddSeconds(1), "SessionEnd")
        ];

        ActivityCsv.Write(csv, records);
        ActivityRecord[] restored = ActivityCsv.ReadStrict(csv).ToArray();

        Assert.That(restored.Select(record => record.UtcTimestamp), Is.EqualTo(records.Select(record => record.UtcTimestamp)));
        Assert.That(TimelineMinutes(restored, Start, Start.AddSeconds(1)), Is.EqualTo(0.9 / 60).Within(0.00000001));
    }

    private static ActivityRecord Marker(DateTime when, string status) => ActivityRecord.Create(when, "", status);
    private static ActivityRecord Usage(DateTime when) => ActivityRecord.Create(when, "Editor", "Active");

    private static double TimelineMinutes(IEnumerable<ActivityRecord> records, DateTime rangeStart, DateTime rangeEnd) =>
        DashboardAnalytics.Build(records, [], new AppSettings(), rangeStart, rangeEnd,
            rangeStart.AddDays(-1), rangeEnd.AddDays(-1)).ActiveMinutes;

    private static double WorkbookMinutes(string path) => new AnalysisEngine(new AppSettings())
        .Analyze(new SqliteLogReader().Read(path)).Windows.Sum(row => row.Minutes);

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private TimeSpan _elapsed;

        public override DateTimeOffset GetUtcNow() => utcNow + _elapsed;
        public override long GetTimestamp() => _elapsed.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by) => _elapsed += by;
    }
}
