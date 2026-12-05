using WindowLogger.Shared.Activity;

namespace WindowLogger.Tests;

public sealed class ActivityDatabaseTests
{
    [Test]
    public void Records_are_ordered_and_filtered_by_indexed_timestamp_range()
    {
        string path = CreateDatabasePath();
        try
        {
            DateTime day = new(2026, 7, 10);
            using var database = new ActivityDatabase(path);
            database.Append(ActivityRecord.Create(day.AddHours(11), "Later [two.exe]", "Active"));
            database.Append(ActivityRecord.Create(day.AddHours(9), string.Empty, "SessionStart"));
            database.Append(ActivityRecord.Create(day.AddHours(10), "In range [one.exe]", "Active"));

            List<ActivityRecord> records = database.Read(day.AddHours(9.5), day.AddHours(10.5)).ToList();

            Assert.That(records.Select(record => record.WindowTitle), Is.EqualTo(new[] { "In range [one.exe]" }));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Test]
    public void Reader_uses_a_stable_snapshot_while_another_connection_writes()
    {
        string path = CreateDatabasePath();
        try
        {
            DateTime start = new(2026, 7, 10, 9, 0, 0);
            using var writer = new ActivityDatabase(path);
            writer.Append(ActivityRecord.Create(start, string.Empty, "SessionStart"));
            writer.Append(ActivityRecord.Create(start.AddMinutes(1), "Initial [one.exe]", "Active"));

            using var reader = new ActivityDatabase(path, readOnly: true);
            using IEnumerator<ActivityRecord> snapshot = reader.Read().GetEnumerator();
            Assert.That(snapshot.MoveNext(), Is.True);

            writer.Append(ActivityRecord.Create(start.AddMinutes(2), "Concurrent [two.exe]", "Active"));
            var remainingSnapshot = new List<ActivityRecord>();
            while (snapshot.MoveNext())
            {
                remainingSnapshot.Add(snapshot.Current);
            }

            Assert.Multiple(() =>
            {
                Assert.That(remainingSnapshot.Any(record => record.WindowTitle.StartsWith("Concurrent")), Is.False);
                Assert.That(reader.Read().Any(record => record.WindowTitle.StartsWith("Concurrent")), Is.True);
            });
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Test]
    public void Failed_bulk_import_is_rolled_back_atomically()
    {
        string path = CreateDatabasePath();
        try
        {
            using var database = new ActivityDatabase(path);
            Assert.Throws<InvalidOperationException>(() => database.Import(FailingRecords()));
            Assert.That(database.Count, Is.Zero);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Test]
    public void Empty_replacement_import_does_not_erase_existing_activity()
    {
        string path = CreateDatabasePath();
        try
        {
            using var database = new ActivityDatabase(path);
            database.Append(ActivityRecord.Create(new DateTime(2026, 7, 10, 9, 0, 0), string.Empty, "SessionStart"));

            Assert.Throws<InvalidDataException>(() => database.Import([], replace: true));
            Assert.That(database.Count, Is.EqualTo(1));
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [TestCase("invalid,Missing,Inactive")]
    [TestCase("2026-07-10 09:02:00,Missing,Unknown")]
    [TestCase("2026-07-10 09:02:00,Missing")]
    [TestCase("2026-07-10 09:02:00,\"Unclosed,Inactive")]
    public void Invalid_csv_replacement_rolls_back_even_after_valid_rows(string invalidRow)
    {
        string path = CreateDatabasePath();
        string csvPath = Path.ChangeExtension(path, ".csv");
        try
        {
            using var database = new ActivityDatabase(path);
            ActivityRecord original = ActivityRecord.Create(new DateTime(2026, 7, 10, 9, 0, 0), "Original", "Active");
            database.Append(original);
            File.WriteAllLines(csvPath,
            [
                "Timestamp,WindowTitle,Status",
                "2026-07-10 09:01:00,Replacement,Active",
                invalidRow
            ]);

            var error = Assert.Throws<InvalidDataException>(() => database.Import(ActivityCsv.ReadStrict(csvPath), replace: true));
            Assert.That(error!.Message, Does.Contain("line 3"));
            Assert.That(database.Read().ToArray(), Is.EqualTo(new[] { original }));
            Assert.That(ActivityCsv.Read(csvPath).Single().WindowTitle, Is.EqualTo("Replacement"));
        }
        finally
        {
            File.Delete(csvPath);
            DeleteDatabase(path);
        }
    }

    [Test]
    public void Incomplete_session_is_closed_with_a_conservative_recovery_cap()
    {
        string path = CreateDatabasePath();
        try
        {
            DateTime start = new(2026, 7, 10, 9, 0, 0);
            using var database = new ActivityDatabase(path);
            database.Append(ActivityRecord.Create(start, string.Empty, "SessionStart"));
            database.Append(ActivityRecord.Create(start.AddMinutes(2), "Work [test.exe]", "Active"));

            ActivityRecord? recovered = database.RecoverIncompleteSession(
                start.AddHours(8), TimeSpan.FromMinutes(5));
            ActivityRecord? secondRecovery = database.RecoverIncompleteSession(
                start.AddHours(9), TimeSpan.FromMinutes(5));

            Assert.Multiple(() =>
            {
                Assert.That(recovered, Is.Not.Null);
                Assert.That(recovered!.Timestamp, Is.EqualTo(start.AddMinutes(7)));
                Assert.That(recovered.Kind, Is.EqualTo(ActivityRecordKind.SessionEnd));
                Assert.That(secondRecovery, Is.Null);
            });
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Test]
    public void Csv_export_and_import_preserve_quoted_titles_and_statuses()
    {
        string csvPath = Path.Combine(Path.GetTempPath(), $"WindowLogger-{Guid.NewGuid():N}.csv");
        try
        {
            ActivityRecord[] source =
            [
                ActivityRecord.Create(new DateTime(2026, 7, 10, 9, 0, 0), string.Empty, "SessionStart"),
                ActivityRecord.Create(new DateTime(2026, 7, 10, 9, 1, 0), "Document, Part 1 [test.exe]", "Active"),
                ActivityRecord.Create(new DateTime(2026, 7, 10, 9, 2, 0), string.Empty, "SessionEnd")
            ];

            ActivityCsv.Write(csvPath, source);
            List<ActivityRecord> restored = ActivityCsv.ReadStrict(csvPath).ToList();

            Assert.That(restored, Is.EqualTo(source));
        }
        finally
        {
            File.Delete(csvPath);
        }
    }

    private static IEnumerable<ActivityRecord> FailingRecords()
    {
        yield return ActivityRecord.Create(new DateTime(2026, 7, 10, 9, 0, 0), string.Empty, "SessionStart");
        throw new InvalidOperationException("Simulated import failure.");
    }

    private static string CreateDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"WindowLogger-{Guid.NewGuid():N}.db");

    private static void DeleteDatabase(string path)
    {
        foreach (string candidate in new[] { path, $"{path}-wal", $"{path}-shm" })
        {
            File.Delete(candidate);
        }
    }
}
