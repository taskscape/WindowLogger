using System.Diagnostics;
using System.Text;
using ClosedXML.Excel;
using WindowLogger.Shared.Activity;
using WindowLogger.Shared.Configuration;
using WindowLogger.Shared.IO;

namespace WindowLogger.Tests;

public sealed class AnalyserCliTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Report_uses_the_explicit_configuration_from_a_file_or_from_the_control_center(bool standardInput)
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-report-").FullName;
        try
        {
            string input = Path.Combine(directory, "activity.csv");
            string workbook = Path.Combine(directory, "report.xlsx");
            string config = Path.Combine(directory, "custom settings.json");
            DateTime timestamp = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            ActivityCsv.Write(input,
            [
                ActivityRecord.Create(timestamp, "Editor [custom.exe]", "Active"),
                ActivityRecord.Create(timestamp.AddMinutes(15), "", "SessionEnd")
            ]);
            var settings = new AppSettings
            {
                Applications = [new ApplicationDefinition { Name = "Tłumaczenia", Include = ["custom.exe"] }]
            };
            string json = AppSettingsJson.Serialize(settings);
            File.WriteAllText(config, json);

            var result = await RunAnalyserAsync([input, workbook, "--config", standardInput ? "-" : config],
                standardInput ? json : null);
            Assert.That(result.ExitCode, Is.Zero, result.Errors);

            using var report = new XLWorkbook(workbook);
            Assert.That(report.Worksheet("Applications").Cell(2, 1).GetString(), Is.EqualTo("Tłumaczenia"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase("activity.db")]
    [TestCase("activity.db-wal")]
    [TestCase("activity.db-shm")]
    public async Task Export_rejects_the_source_database_and_its_sidecars(string destinationName)
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-export-").FullName;
        try
        {
            string input = Path.Combine(directory, "activity.db");
            using (var database = new ActivityDatabase(input))
            {
                database.Append(ActivityRecord.Create(DateTime.UtcNow, "Editor", "Active"));
            }
            byte[] original = File.ReadAllBytes(input);
            string destination = Path.Combine(directory, ".", destinationName);

            var result = await RunAnalyserAsync(["export", input, destination]);

            Assert.Multiple(() =>
            {
                Assert.That(result.ExitCode, Is.EqualTo(2), result.Errors);
                Assert.That(result.Errors, Does.Contain("must be separate"));
                Assert.That(File.ReadAllBytes(input), Is.EqualTo(original));
                Assert.That(Directory.GetFiles(directory), Is.EqualTo(new[] { input }));
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Export_read_failure_preserves_the_previous_backup()
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-export-").FullName;
        try
        {
            string input = Path.Combine(directory, "empty.db");
            string backup = Path.Combine(directory, "backup.csv");
            File.WriteAllBytes(input, []);
            File.WriteAllText(backup, "previous backup");

            var result = await RunAnalyserAsync(["export", input, backup]);

            Assert.Multiple(() =>
            {
                Assert.That(result.ExitCode, Is.EqualTo(2), result.Errors);
                Assert.That(result.Errors, Does.Contain("activity_events"));
                Assert.That(File.ReadAllText(backup), Is.EqualTo("previous backup"));
                Assert.That(Directory.GetFiles(directory), Is.EquivalentTo(new[] { input, backup }));
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Export_replaces_the_backup_with_a_complete_snapshot_while_the_database_is_open()
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-export-").FullName;
        try
        {
            string input = Path.Combine(directory, "activity.db");
            string backup = Path.Combine(directory, "backup.csv");
            DateTime timestamp = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            using var database = new ActivityDatabase(input);
            database.Append(ActivityRecord.Create(timestamp, "Editor", "Active"));
            database.Append(ActivityRecord.Create(timestamp.AddMinutes(10), "", "SessionEnd"));
            File.WriteAllText(backup, "previous backup");

            var result = await RunAnalyserAsync(["export", input, backup]);

            Assert.That(result.ExitCode, Is.Zero, result.Errors);
            Assert.That(ActivityCsv.ReadStrict(backup).ToArray(), Is.EqualTo(database.Read().ToArray()));
            Assert.That(Directory.GetFiles(directory, "*.csv"), Is.EqualTo(new[] { backup }));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Overlapping_report_requests_write_separate_workbooks_with_exact_window_titles()
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-report-").FullName;
        try
        {
            string input = Path.Combine(directory, "activity.csv");
            DateTime timestamp = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            const string firstTitle = "First - Common [editor.exe]";
            const string secondTitle = "Second — Common [editor.exe]";
            ActivityCsv.Write(input,
            [
                ActivityRecord.Create(timestamp, firstTitle, "Active"),
                ActivityRecord.Create(timestamp.AddMinutes(10), secondTitle, "Active"),
                ActivityRecord.Create(timestamp.AddMinutes(20), "", "SessionEnd")
            ]);
            string first = ReportFile.CreatePath(directory, timestamp);
            string second = ReportFile.CreatePath(directory, timestamp);
            Assert.That(first, Is.Not.EqualTo(second));

            var results = await Task.WhenAll(
                RunAnalyserAsync([input, first, "--config", "-"], "{}"),
                RunAnalyserAsync([input, second, "--config", "-"], "{}"));
            foreach (var result in results)
            {
                Assert.That(result.ExitCode, Is.Zero, result.Errors);
            }
            foreach (string path in new[] { first, second })
            {
                using var workbook = new XLWorkbook(path);
                IXLWorksheet windows = workbook.Worksheet("Windows");
                var totals = windows.RowsUsed().Skip(1).ToDictionary(
                    row => row.Cell(2).GetString(), row => row.Cell(4).GetDouble());
                Assert.That(totals, Is.EquivalentTo(new Dictionary<string, double>
                {
                    [firstTitle] = 10,
                    [secondTitle] = 10
                }));
            }
            Assert.That(Directory.GetFiles(directory, "*.xlsx"), Is.EquivalentTo(new[] { first, second }));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Replacement_refuses_to_change_history_while_the_collector_is_reserved(bool databaseLeaseOnly)
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-import-").FullName;
        try
        {
            string destination = Path.Combine(directory, "history.db");
            string source = Path.Combine(directory, "backup.csv");
            var start = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            ActivityRecord[] original = Session(start, "Live")[..2];
            ActivityRecord[] replacement = Session(start.AddDays(-1), "Backup");
            using var database = new ActivityDatabase(destination);
            long sessionId = database.Append(original[0]);
            database.Append(original[1]);
            database.UpdateSessionCheckpoint(sessionId, start.AddMinutes(10));
            ActivityCsv.Write(source, replacement);

            using (IDisposable reservation = databaseLeaseOnly
                       ? CollectorInstance.AcquireDatabaseLease(destination)
                       : CollectorInstance.TryAcquire()
                         ?? throw new InvalidOperationException("The test requires the collector reservation."))
            {
                var blocked = await RunAnalyserAsync(["import", source, destination, "--replace"]);
                Assert.That(blocked.ExitCode, Is.EqualTo(2), blocked.Errors);
                Assert.That(blocked.Errors, Does.Contain(databaseLeaseOnly ? "this database open" : "Stop the WindowLogger collector"));
                Assert.That(database.Read().ToArray(), Is.EqualTo(original));
                database.UpdateSessionCheckpoint(sessionId, start.AddMinutes(20));
                Assert.That(database.ReadSnapshot().Last().UtcTimestamp, Is.EqualTo(start.AddMinutes(20)));
            }

            var restored = await RunAnalyserAsync(["import", source, destination, "--replace"]);
            Assert.That(restored.ExitCode, Is.Zero, restored.Errors);
            Assert.That(database.Read().ToArray(), Is.EqualTo(replacement));
            Assert.That(File.Exists($"{destination}.collector-lock"), Is.False);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(30, false)]
    [TestCase(-60, false)]
    [TestCase(120, true)]
    [TestCase(-120, true)]
    public async Task Append_rejects_conflicting_history_and_accepts_a_disjoint_session(int startOffset, bool accepted)
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-append-").FullName;
        try
        {
            string destination = Path.Combine(directory, "history.db");
            string source = Path.Combine(directory, "backup.csv");
            var start = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            ActivityRecord[] original = Session(start, "App A");
            ActivityRecord[] incoming = Session(start.AddMinutes(startOffset), "App B");
            using var database = new ActivityDatabase(destination);
            database.Import(original);
            ActivityCsv.Write(source, incoming);

            var result = await RunAnalyserAsync(["import", source, destination]);

            Assert.That(result.ExitCode, Is.EqualTo(accepted ? 0 : 2), result.Errors);
            if (!accepted)
            {
                Assert.That(result.Errors, Does.Contain("overlaps existing activity"));
            }
            Assert.That(database.Read().ToArray(),
                Is.EqualTo(accepted ? original.Concat(incoming).OrderBy(record => record.UtcTimestamp) : original));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task A_new_report_is_published_while_the_first_workbook_remains_open()
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-open-report-").FullName;
        try
        {
            string source = Path.Combine(directory, "activity.csv");
            DateTime timestamp = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            ActivityCsv.Write(source, Session(timestamp, "Editor"));
            string first = ReportFile.CreatePath(directory, timestamp);
            var firstResult = await RunAnalyserAsync([source, first, "--config", "-"], "{}");
            Assert.That(firstResult.ExitCode, Is.Zero, firstResult.Errors);
            using var open = File.Open(first, FileMode.Open, FileAccess.Read, FileShare.Read);

            string second = ReportFile.CreatePath(directory, timestamp);
            var secondResult = await RunAnalyserAsync([source, second, "--config", "-"], "{}");

            Assert.That(secondResult.ExitCode, Is.Zero, secondResult.Errors);
            using var workbook = new XLWorkbook(second);
            Assert.That(workbook.Worksheet("Windows").Cell(2, 4).GetDouble(), Is.EqualTo(60));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ActivityRecord[] Session(DateTime start, string title) =>
    [
        ActivityRecord.Create(start.ToLocalTime(), "", "SessionStart"),
        ActivityRecord.Create(start.ToLocalTime(), title, "Active"),
        ActivityRecord.Create(start.AddHours(1).ToLocalTime(), "", "SessionEnd")
    ];

    private static async Task<(int ExitCode, string Errors)> RunAnalyserAsync(string[] arguments, string? standardInput = null)
    {
        string testOutput = TestContext.CurrentContext.TestDirectory;
        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            StandardInputEncoding = standardInput is not null ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) : null
        };
        string[] invocation =
        [
            "exec", "--runtimeconfig", Path.Combine(testOutput, "WindowLogger.Tests.runtimeconfig.json"),
            "--depsfile", Path.Combine(testOutput, "WindowLogger.Tests.deps.json"),
            Path.Combine(testOutput, "WindowAnalyser.dll"), .. arguments
        ];
        foreach (string argument in invocation)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo)!;
        try
        {
            Task<string> errors = process.StandardError.ReadToEndAsync();
            if (standardInput is not null)
            {
                await using StreamWriter writer = process.StandardInput;
                await writer.WriteAsync(standardInput);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await errors);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }
}
