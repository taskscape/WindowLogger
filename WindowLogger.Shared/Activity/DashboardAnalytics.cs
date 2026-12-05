using WindowLogger.Shared.Configuration;

namespace WindowLogger.Shared.Activity;

public sealed record TimelineBlock(
    DateTime Start,
    DateTime End,
    string Status,
    string Application,
    string WindowTitle,
    IReadOnlyList<string> Categories)
{
    public DateTime StartUtc => Start.ToUniversalTime();
    public DateTime EndUtc => End.ToUniversalTime();
    public double Minutes => (EndUtc - StartUtc).TotalMinutes;
}

public sealed record DashboardBreakdown(
    string Name,
    double ActiveMinutes,
    double IdleMinutes,
    double PreviousMinutes)
{
    public double TotalMinutes => ActiveMinutes + IdleMinutes;
    public double? ChangePercent => PreviousMinutes <= 0
        ? TotalMinutes <= 0 ? 0 : null
        : (TotalMinutes - PreviousMinutes) / PreviousMinutes * 100;
}

public sealed class DashboardSnapshot
{
    public required IReadOnlyList<TimelineBlock> Timeline { get; init; }
    public required IReadOnlyList<TimelineBlock> PreviousTimeline { get; init; }
    public required IReadOnlyList<DashboardBreakdown> Categories { get; init; }
    public required IReadOnlyList<DashboardBreakdown> Applications { get; init; }
    public double ActiveMinutes => Timeline.Where(block => block.Status == "Active").Sum(block => block.Minutes);
    public double IdleMinutes => Timeline.Where(block => block.Status == "Inactive").Sum(block => block.Minutes);
    public double PreviousMinutes => PreviousTimeline.Sum(block => block.Minutes);
}

public static class DashboardAnalytics
{
    public static DashboardSnapshot Build(
        IEnumerable<ActivityRecord> currentRecords,
        IEnumerable<ActivityRecord> previousRecords,
        AppSettings settings,
        DateTime rangeStart,
        DateTime rangeEnd,
        DateTime previousStart,
        DateTime previousEnd,
        string? search = null,
        string? status = null)
    {
        var classifier = new Classifier(settings);
        return CreateSnapshot(
            ApplyFilters(BuildTimeline(currentRecords, classifier, rangeStart, rangeEnd, default), search, status),
            ApplyFilters(BuildTimeline(previousRecords, classifier, previousStart, previousEnd, default), search, status));
    }

    public static DashboardSnapshot Filter(DashboardSnapshot snapshot, string? search, string? status) =>
        string.IsNullOrWhiteSpace(search) && (string.IsNullOrWhiteSpace(status) || status == "All")
            ? snapshot
            : CreateSnapshot(ApplyFilters(snapshot.Timeline, search, status), ApplyFilters(snapshot.PreviousTimeline, search, status));

    public sealed class Classifier
    {
        private readonly AppSettings _settings;
        private readonly RuleEvaluationEngine _evaluator = new();
        private readonly Dictionary<string, Classification> _classifications = new(StringComparer.Ordinal);

        public Classifier(AppSettings settings)
        {
            settings.Normalize();
            _settings = settings;
        }

        public DashboardSnapshot BuildSnapshot(
            IEnumerable<ActivityRecord> currentRecords, IEnumerable<ActivityRecord> previousRecords,
            DateTime start, DateTime end, DateTime previousStart, DateTime previousEnd, CancellationToken cancellationToken) =>
            CreateSnapshot(
                BuildTimeline(currentRecords, this, start, end, cancellationToken),
                BuildTimeline(previousRecords, this, previousStart, previousEnd, cancellationToken));

        internal Classification Classify(string title)
        {
            if (!_classifications.TryGetValue(title, out Classification result))
            {
                var evaluation = _evaluator.EvaluateCapturedValue(title, _settings);
                result = new Classification(evaluation.IsExcluded, evaluation.MatchedApplication ?? "Unmatched",
                    evaluation.Categories.DefaultIfEmpty("Uncategorized").ToArray());
                if (_classifications.Count >= 100_000)
                {
                    _classifications.Clear();
                }
                _classifications.Add(title, result);
            }
            return result;
        }
    }

    internal readonly record struct Classification(bool Excluded, string Application, IReadOnlyList<string> Categories);

    public static DashboardSnapshot SelectTimeRange(
        DashboardSnapshot snapshot,
        DateTime start,
        DateTime end,
        DateTime previousStart,
        DateTime previousEnd) => CreateSnapshot(
            ClipTimeline(snapshot.Timeline, start, end),
            ClipTimeline(snapshot.PreviousTimeline, previousStart, previousEnd));

    private static IReadOnlyList<TimelineBlock> ClipTimeline(
        IEnumerable<TimelineBlock> blocks, DateTime start, DateTime end)
    {
        DateTime startUtc = start.ToUniversalTime();
        DateTime endUtc = end.ToUniversalTime();
        return blocks.Where(block => endUtc > startUtc && block.StartUtc < endUtc && block.EndUtc > startUtc)
            .Select(block => block with
            {
                Start = block.StartUtc < startUtc ? start : block.Start,
                End = block.EndUtc > endUtc ? end : block.End
            })
            .ToArray();
    }

    private static DashboardSnapshot CreateSnapshot(
        IReadOnlyList<TimelineBlock> current, IReadOnlyList<TimelineBlock> previous) => new()
        {
            Timeline = current,
            PreviousTimeline = previous,
            Categories = BuildBreakdown(
                current.SelectMany(block => block.Categories.Select(category => (category, block))),
                previous.SelectMany(block => block.Categories.Select(category => (category, block)))),
            Applications = BuildBreakdown(
                current.Select(block => (block.Application, block)),
                previous.Select(block => (block.Application, block)))
        };

    private static List<TimelineBlock> BuildTimeline(
        IEnumerable<ActivityRecord> records,
        Classifier classifier,
        DateTime rangeStart,
        DateTime rangeEnd,
        CancellationToken cancellationToken)
    {
        var blocks = new List<TimelineBlock>();
        DateTime rangeStartUtc = rangeStart.ToUniversalTime();
        DateTime rangeEndUtc = rangeEnd.ToUniversalTime();
        ActivityRecord? currentUsage = null;
        foreach (ActivityRecord record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (record.Kind)
            {
                case ActivityRecordKind.SessionStart:
                    currentUsage = null;
                    break;
                case ActivityRecordKind.SessionEnd:
                    AddBlock(currentUsage, record.UtcTimestamp, classifier, rangeStartUtc, rangeEndUtc, blocks);
                    currentUsage = null;
                    break;
                case ActivityRecordKind.Usage:
                    AddBlock(currentUsage, record.UtcTimestamp, classifier, rangeStartUtc, rangeEndUtc, blocks);
                    currentUsage = record;
                    break;
            }
        }
        return blocks;
    }

    private static void AddBlock(
        ActivityRecord? usage,
        DateTime eventEnd,
        Classifier classifier,
        DateTime rangeStart,
        DateTime rangeEnd,
        ICollection<TimelineBlock> blocks)
    {
        if (usage is null)
        {
            return;
        }
        DateTime start = usage.UtcTimestamp < rangeStart ? rangeStart : usage.UtcTimestamp;
        DateTime end = eventEnd > rangeEnd ? rangeEnd : eventEnd;
        if (end <= start)
        {
            return;
        }

        Classification classification = classifier.Classify(usage.WindowTitle);
        if (classification.Excluded)
        {
            return;
        }
        blocks.Add(new TimelineBlock(start.ToLocalTime(), end.ToLocalTime(), usage.Status, classification.Application,
            usage.WindowTitle, classification.Categories));
    }

    private static List<TimelineBlock> ApplyFilters(
        IEnumerable<TimelineBlock> blocks,
        string? search,
        string? status)
    {
        string query = search?.Trim() ?? string.Empty;
        return blocks.Where(block =>
                (string.IsNullOrEmpty(query) ||
                 block.WindowTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 block.Application.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 block.Categories.Any(category => category.Contains(query, StringComparison.OrdinalIgnoreCase))) &&
                (string.IsNullOrWhiteSpace(status) || status == "All" || block.Status == status))
            .ToList();
    }

    private static IReadOnlyList<DashboardBreakdown> BuildBreakdown(
        IEnumerable<(string Name, TimelineBlock Block)> current,
        IEnumerable<(string Name, TimelineBlock Block)> previous)
    {
        Dictionary<string, TimelineBlock[]> currentGroups = current
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Block).ToArray(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, double> previousGroups = previous
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Block.Minutes), StringComparer.OrdinalIgnoreCase);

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
            .ThenBy(item => item.Name)
            .ToList();
    }

}
