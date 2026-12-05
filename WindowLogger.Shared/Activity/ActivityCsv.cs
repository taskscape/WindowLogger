using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace WindowLogger.Shared.Activity;

public static class ActivityCsv
{
    private static readonly string[] LegacyTimestampFormats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF"];

    public static IEnumerable<ActivityRecord> Read(string path, Action<string>? warningSink = null) =>
        ReadRecords(path, message => warningSink?.Invoke($"Warning: {message}"));

    public static IEnumerable<ActivityRecord> ReadStrict(string path) =>
        ReadRecords(path, message => throw new InvalidDataException(message));

    private static IEnumerable<ActivityRecord> ReadRecords(string path, Action<string> reportInvalidRecord)
    {
        using var parser = new TextFieldParser(path, Encoding.UTF8, detectEncoding: true)
        {
            TextFieldType = FieldType.Delimited,
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");

        bool firstRecord = true;
        while (!parser.EndOfData)
        {
            long lineNumber = parser.LineNumber;
            string[]? fields;
            try
            {
                fields = parser.ReadFields();
            }
            catch (MalformedLineException ex)
            {
                reportInvalidRecord($"Malformed CSV record near line {ex.LineNumber}: {ex.Message}");
                continue;
            }

            if (fields is null || fields.Length == 0)
            {
                continue;
            }

            if (firstRecord)
            {
                firstRecord = false;
                if (fields.Length == 3 &&
                    string.Equals(fields[0].TrimStart('\uFEFF'), "Timestamp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (fields.Length != 3)
            {
                reportInvalidRecord($"Invalid CSV record near line {lineNumber}: expected 3 columns, found {fields.Length}.");
                continue;
            }

            if (!TryParseTimestamp(fields[0].Trim(), out DateTime timestamp))
            {
                reportInvalidRecord($"Invalid CSV record near line {lineNumber}: invalid timestamp.");
                continue;
            }

            ActivityRecord record;
            try
            {
                record = ActivityRecord.Create(timestamp, fields[1].Trim(), fields[2]);
            }
            catch (ArgumentException ex)
            {
                reportInvalidRecord($"Invalid CSV record near line {lineNumber}: {ex.Message}");
                continue;
            }

            yield return record;
        }
    }

    public static void Write(string path, IEnumerable<ActivityRecord> records)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.WriteLine("Timestamp,WindowTitle,Status");
        foreach (ActivityRecord record in records)
        {
            writer.WriteLine(string.Join(",",
                Escape(new DateTimeOffset(record.UtcTimestamp).ToString("O", CultureInfo.InvariantCulture)),
                Escape(record.WindowTitle),
                Escape(record.Status)));
        }
    }

    private static bool TryParseTimestamp(string value, out DateTime timestamp)
    {
        if (DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out DateTimeOffset instant))
        {
            timestamp = instant.LocalDateTime;
            return true;
        }

        return DateTime.TryParseExact(value, LegacyTimestampFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out timestamp);
    }

    private static string Escape(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) < 0
            ? value
            : $"\"{value.Replace("\"", "\"\"")}\"";
}
