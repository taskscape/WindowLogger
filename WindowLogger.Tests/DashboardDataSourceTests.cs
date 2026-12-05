using WindowLogger.Shared.Activity;
using WindowLoggerConfigGui;

namespace WindowLogger.Tests;

public sealed class DashboardDataSourceTests
{
    [Test]
    public void Filter_requests_reuse_the_snapshot_and_new_data_or_rules_rebuild_it()
    {
        string directory = Directory.CreateTempSubdirectory("WindowLogger-dashboard-").FullName;
        try
        {
            string path = Path.Combine(directory, "history.db");
            DateTime day = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            using var database = new ActivityDatabase(path);
            AddSession(day.AddHours(8), "Draft [editor.exe]");
            var source = new DashboardDataSource();
            const string firstRules = """
                {"Applications":[{"Name":"Editor","Include":["[editor.exe]"]}]}
                """;
            const string changedRules = """
                {"Applications":[{"Name":"Writing","Include":["[editor.exe]"]}]}
                """;

            var original = Read(1, firstRules, "", "All");
            AddSession(day.AddHours(9), "Research [browser.exe]");
            var filtered = Read(1, firstRules, "draft", "Active");
            var refreshed = Read(2, firstRules, "", "All");
            var changed = Read(2, changedRules, "", "All");

            Assert.Multiple(() =>
            {
                Assert.That(original.ActiveMinutes, Is.EqualTo(15));
                Assert.That(filtered.Timeline.Single(), Is.SameAs(original.Timeline.Single()));
                Assert.That(Read(2, changedRules, "", "Inactive").Timeline, Is.Empty);
                Assert.That(refreshed.ActiveMinutes, Is.EqualTo(30));
                Assert.That(changed.Timeline[0].Application, Is.EqualTo("Writing"));
            });

            DashboardSnapshot Read(int revision, string rules, string search, string status) =>
                source.Read(revision, path, rules, day, day.AddDays(1), day.AddDays(-1), day, search, status, default);

            void AddSession(DateTime start, string title)
            {
                database.Append(ActivityRecord.Create(start, "", "SessionStart"));
                database.Append(ActivityRecord.Create(start, title, "Active"));
                database.Append(ActivityRecord.Create(start.AddMinutes(15), "", "SessionEnd"));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void A_cancelled_analytics_request_does_not_read_the_database()
    {
        var source = new DashboardDataSource();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            source.Read(1, "", "{", DateTime.Today, DateTime.Today.AddDays(1),
                DateTime.Today.AddDays(-1), DateTime.Today, "", "All", cancelled.Token));
    }
}
