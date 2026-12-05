namespace WindowLogger.Shared.IO;

public static class ReportFile
{
    public static string CreatePath(string folder, DateTime timestamp) =>
        Path.Combine(folder, $"WindowLogger-Report-{timestamp:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.xlsx");
}
