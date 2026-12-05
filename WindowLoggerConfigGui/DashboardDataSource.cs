using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using WindowLogger.Shared.Activity;
using WindowLogger.Shared.Configuration;

namespace WindowLoggerConfigGui;

internal sealed class DashboardDataSource
{
    private string? _configuration;
    private DashboardAnalytics.Classifier? _classifier;
    private DashboardSnapshot? _snapshot;
    private int _revision;

    public DashboardSnapshot Read(
        int revision, string databasePath, string configuration,
        DateTime start, DateTime end, DateTime previousStart, DateTime previousEnd,
        string search, string status, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_configuration != configuration)
        {
            _classifier = new DashboardAnalytics.Classifier(AppSettingsJson.Deserialize(configuration));
            _configuration = configuration;
            _snapshot = null;
        }

        if (_snapshot is null || _revision != revision)
        {
            using ActivityDatabase? database = File.Exists(databasePath) ? new ActivityDatabase(databasePath, readOnly: true) : null;
            IEnumerable<ActivityRecord> ReadPeriod(DateTime from, DateTime to) =>
                database is not null && from.ToUniversalTime() < to.ToUniversalTime() ? database.ReadSnapshot(from, to) : [];

            _snapshot = _classifier!.BuildSnapshot(ReadPeriod(start, end), ReadPeriod(previousStart, previousEnd),
                start, end, previousStart, previousEnd, cancellationToken);
            _revision = revision;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return DashboardAnalytics.Filter(_snapshot, search, status);
    }
}
