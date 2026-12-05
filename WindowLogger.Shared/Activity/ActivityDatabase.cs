using Microsoft.Data.Sqlite;

namespace WindowLogger.Shared.Activity;

public sealed class ActivityDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string _timestampSql;
    private readonly bool _hasCheckpoints;
    private bool _disposed;

    public ActivityDatabase(string path, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (!readOnly)
        {
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = false
        };
        _connection = new SqliteConnection(connectionString.ToString());
        try
        {
            _connection.Open();
            _connection.CreateFunction<long, long>("activity_utc_ticks",
                ticks => new DateTime(ticks).ToUniversalTime().Ticks, isDeterministic: true);
            ExecuteNonQuery("PRAGMA busy_timeout = 5000;");
            if (!readOnly)
            {
                ExecuteNonQuery("PRAGMA journal_mode = WAL;");
                ExecuteNonQuery("PRAGMA synchronous = NORMAL;");
                InitializeSchema();
            }

            _hasCheckpoints = HasUtcColumn();
            _timestampSql = _hasCheckpoints ? "utc_ticks" : "activity_utc_ticks(timestamp_ticks)";
            if (readOnly && _hasCheckpoints)
            {
                using SqliteCommand command = _connection.CreateCommand();
                command.CommandText = "SELECT EXISTS(SELECT 1 FROM activity_events WHERE utc_ticks IS NULL);";
                if ((long)command.ExecuteScalar()! != 0)
                {
                    _timestampSql = "COALESCE(utc_ticks, activity_utc_ticks(timestamp_ticks))";
                }
            }
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public long Count
    {
        get
        {
            using SqliteCommand command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM activity_events;";
            return (long)(command.ExecuteScalar() ?? 0L);
        }
    }

    public long Append(ActivityRecord record)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using SqliteCommand command = CreateInsertCommand(transaction: null);
        BindRecord(command, record);
        return (long)command.ExecuteScalar()!;
    }

    public void UpdateSessionCheckpoint(long sessionStartId, DateTime observedAt)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using SqliteCommand command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO activity_checkpoint (id, session_start_id, utc_ticks)
            SELECT 1, $session, $observed
            WHERE EXISTS (SELECT 1 FROM activity_events WHERE id = $session AND status = 'SessionStart')
            ON CONFLICT(id) DO UPDATE SET session_start_id = excluded.session_start_id, utc_ticks = excluded.utc_ticks
            WHERE activity_checkpoint.session_start_id <> excluded.session_start_id
               OR activity_checkpoint.utc_ticks < excluded.utc_ticks;
            """;
        command.Parameters.AddWithValue("$session", sessionStartId);
        command.Parameters.AddWithValue("$observed", observedAt.ToUniversalTime().Ticks);
        command.ExecuteNonQuery();
    }

    public int Import(IEnumerable<ActivityRecord> records, bool replace = false) =>
        Import(records, replace, checkOverlap: false);

    internal int ImportCsv(IEnumerable<ActivityRecord> records, bool replace) =>
        Import(records, replace, checkOverlap: !replace);

    private int Import(IEnumerable<ActivityRecord> records, bool replace, bool checkOverlap)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using SqliteTransaction transaction = _connection.BeginTransaction();
        long previousId = 0;
        if (checkOverlap)
        {
            using SqliteCommand latest = _connection.CreateCommand();
            latest.Transaction = transaction;
            latest.CommandText = "SELECT IFNULL(MAX(id), 0) FROM activity_events;";
            previousId = (long)latest.ExecuteScalar()!;
        }
        if (replace)
        {
            using SqliteCommand clearCommand = _connection.CreateCommand();
            clearCommand.Transaction = transaction;
            clearCommand.CommandText = "DELETE FROM activity_events;";
            clearCommand.ExecuteNonQuery();
        }

        int count = 0;
        using SqliteCommand insertCommand = CreateInsertCommand(transaction);
        foreach (ActivityRecord record in records)
        {
            BindRecord(insertCommand, record);
            insertCommand.ExecuteNonQuery();
            count++;
        }

        if (replace && count == 0)
        {
            throw new InvalidDataException("The import contained no valid activity records; the existing database was not changed.");
        }

        if (previousId != 0 && count != 0)
        {
            EnsureNoImportOverlap(transaction, previousId);
        }
        transaction.Commit();
        return count;
    }

    public IEnumerable<ActivityRecord> Read(DateTime? from = null, DateTime? to = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using SqliteTransaction transaction = _connection.BeginTransaction();
        foreach (ActivityRecord record in ReadRows(transaction, from?.ToUniversalTime(), to?.ToUniversalTime()))
        {
            yield return record;
        }
        transaction.Commit();
    }

    public IEnumerable<ActivityRecord> ReadRangeWithContext(DateTime from, DateTime to)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DateTime fromUtc = from.ToUniversalTime();
        DateTime toUtc = to.ToUniversalTime();
        ValidateRange(fromUtc, toUtc);
        using SqliteTransaction transaction = _connection.BeginTransaction();
        if (ReadEdge(transaction, before: true, fromUtc) is { } previous)
        {
            yield return previous.Record;
        }
        foreach (ActivityRecord record in ReadRows(transaction, fromUtc, toUtc))
        {
            yield return record;
        }
        transaction.Commit();
    }

    public IEnumerable<ActivityRecord> ReadSnapshot(DateTime? from = null, DateTime? to = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DateTime? fromUtc = from?.ToUniversalTime();
        DateTime? toUtc = to?.ToUniversalTime();
        ValidateRange(fromUtc, toUtc);

        using SqliteTransaction transaction = _connection.BeginTransaction();
        ActivityRecord? carry = fromUtc.HasValue ? ReadEdge(transaction, before: true, fromUtc.Value)?.Record : null;
        ActivityRecord? next = toUtc.HasValue ? ReadEdge(transaction, before: false, toUtc.Value)?.Record : null;
        DateTime? finalEnd = next is null ? ReadOpenCheckpoint(transaction) : ClosingInstant(next);
        if (toUtc.HasValue && finalEnd > toUtc)
        {
            finalEnd = toUtc;
        }

        ActivityRecord? last = null;
        bool sessionOpen = false;
        foreach (ActivityRecord record in ReadRows(transaction, fromUtc, toUtc))
        {
            if (last is null && CarryIn(carry, fromUtc, ClosingInstant(record)) is { } initial)
            {
                yield return initial;
            }
            yield return record;
            last = record;
            sessionOpen = record.Kind switch
            {
                ActivityRecordKind.SessionStart => true,
                ActivityRecordKind.SessionEnd => false,
                _ => sessionOpen
            };
        }
        if (last is null && CarryIn(carry, fromUtc, finalEnd) is { } spanning)
        {
            yield return spanning;
            last = spanning;
        }
        if (last is { Kind: ActivityRecordKind.Usage or ActivityRecordKind.SessionStart }
            && (sessionOpen || fromUtc.HasValue || toUtc.HasValue || finalEnd.HasValue))
        {
            // Seal a portable snapshot even when the last event has no observed duration.
            DateTime end = last.Kind == ActivityRecordKind.Usage && finalEnd > last.UtcTimestamp
                ? finalEnd!.Value
                : last.UtcTimestamp;
            yield return ActivityRecord.Create(end.ToLocalTime(), string.Empty, "SessionEnd");
        }
        transaction.Commit();
    }

    private IEnumerable<ActivityRecord> ReadRows(SqliteTransaction transaction, DateTime? fromUtc, DateTime? toUtc,
        long? maximumId = null, long? afterId = null)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {_timestampSql}, window_title, status FROM activity_events WHERE 1 = 1";
        if (fromUtc.HasValue)
        {
            command.CommandText += $" AND {_timestampSql} >= $from";
            command.Parameters.AddWithValue("$from", fromUtc.Value.Ticks);
        }
        if (toUtc.HasValue)
        {
            command.CommandText += $" AND {_timestampSql} < $to";
            command.Parameters.AddWithValue("$to", toUtc.Value.Ticks);
        }
        if (maximumId.HasValue)
        {
            command.CommandText += " AND id <= $maximumId";
            command.Parameters.AddWithValue("$maximumId", maximumId.Value);
        }
        if (afterId.HasValue)
        {
            command.CommandText += " AND id > $afterId";
            command.Parameters.AddWithValue("$afterId", afterId.Value);
        }
        command.CommandText += $" ORDER BY {_timestampSql}, id;";
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            yield return ReadRecord(reader);
        }
    }

    private void EnsureNoImportOverlap(SqliteTransaction transaction, long previousId)
    {
        using var existing = GetHistorySpans(ReadRows(transaction, null, null, maximumId: previousId)).GetEnumerator();
        using var incoming = GetHistorySpans(ReadRows(transaction, null, null, afterId: previousId)).GetEnumerator();
        bool hasExisting = existing.MoveNext();
        bool hasIncoming = incoming.MoveNext();
        while (hasExisting && hasIncoming)
        {
            if (existing.Current.End < incoming.Current.Start)
            {
                hasExisting = existing.MoveNext();
            }
            else if (incoming.Current.End < existing.Current.Start)
            {
                hasIncoming = incoming.MoveNext();
            }
            else
            {
                throw new InvalidDataException(
                    "The import overlaps existing activity or shares a boundary timestamp. Import a disjoint range or use --replace.");
            }
        }
    }

    private static IEnumerable<(DateTime Start, DateTime End)> GetHistorySpans(IEnumerable<ActivityRecord> records)
    {
        DateTime? start = null;
        DateTime last = default;
        bool sessionOpen = false;
        foreach (ActivityRecord record in records)
        {
            DateTime timestamp = record.UtcTimestamp;
            switch (record.Kind)
            {
                case ActivityRecordKind.SessionStart:
                    if (start.HasValue)
                    {
                        yield return (start.Value, sessionOpen ? timestamp : last);
                    }
                    start = timestamp;
                    sessionOpen = true;
                    break;
                case ActivityRecordKind.SessionEnd:
                    yield return (start ?? timestamp, timestamp);
                    start = null;
                    sessionOpen = false;
                    break;
                default:
                    start ??= timestamp;
                    break;
            }
            last = timestamp;
        }
        if (start.HasValue)
        {
            yield return (start.Value, sessionOpen ? DateTime.MaxValue : last);
        }
    }

    private static void ValidateRange(DateTime? fromUtc, DateTime? toUtc)
    {
        if (toUtc <= fromUtc)
        {
            throw new ArgumentException("The range end must be later than its start.");
        }
    }

    private static DateTime? ClosingInstant(ActivityRecord record) =>
        record.Kind == ActivityRecordKind.SessionStart ? null : record.UtcTimestamp;

    private static ActivityRecord? CarryIn(ActivityRecord? previous, DateTime? fromUtc, DateTime? endUtc) =>
        previous?.Kind == ActivityRecordKind.Usage && endUtc > fromUtc ? previous.AtUtc(fromUtc!.Value) : null;

    public IReadOnlyList<ActivityRecord> ReadRecent(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        using SqliteCommand command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT {_timestampSql}, window_title, status
            FROM activity_events
            ORDER BY {_timestampSql} DESC, id DESC
            LIMIT $count;
            """;
        command.Parameters.AddWithValue("$count", count);
        using SqliteDataReader reader = command.ExecuteReader();
        var records = new List<ActivityRecord>();
        while (reader.Read())
        {
            records.Add(ReadRecord(reader));
        }
        return records;
    }

    public int DeleteBefore(DateTime cutoff)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DateTime cutoffUtc = cutoff.ToUniversalTime();
        using SqliteTransaction transaction = _connection.BeginTransaction();
        StoredRecord? previous = ReadEdge(transaction, before: true, cutoffUtc);
        StoredRecord? next = ReadEdge(transaction, before: false, cutoffUtc);
        StoredRecord? boundary = ReadLastBoundary(transaction);
        bool open = boundary?.Record.Kind == ActivityRecordKind.SessionStart;
        DateTime? checkpoint = next is null && open ? ReadCheckpoint(transaction, boundary!.Value.Id) : null;
        DateTime? end = next is { } successor ? ClosingInstant(successor.Record) : checkpoint;
        if (previous is { Record.Kind: ActivityRecordKind.Usage } prior && (end > cutoffUtc || checkpoint.HasValue))
        {
            // A live session may publish a new checkpoint after pruning.
            MoveToCutoff(transaction, prior.Id, cutoffUtc);
        }
        if (boundary is { Record.Kind: ActivityRecordKind.SessionStart } start && start.Record.UtcTimestamp < cutoffUtc)
        {
            MoveToCutoff(transaction, start.Id, cutoffUtc);
        }
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM activity_events WHERE utc_ticks < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", cutoffUtc.Ticks);
        int deleted = command.ExecuteNonQuery();
        transaction.Commit();
        return deleted;
    }

    public ActivityRecord? RecoverIncompleteSession(DateTime recoveryTime, TimeSpan maximumUncertainInterval)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (maximumUncertainInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumUncertainInterval));
        }
        using SqliteTransaction transaction = _connection.BeginTransaction();
        if (ReadLastBoundary(transaction) is not { } boundary || boundary.Record.Kind != ActivityRecordKind.SessionStart)
        {
            transaction.Commit();
            return null;
        }

        using SqliteCommand latestCommand = _connection.CreateCommand();
        latestCommand.Transaction = transaction;
        latestCommand.CommandText = """
            SELECT utc_ticks
            FROM activity_events
            WHERE id >= $boundaryId
            ORDER BY utc_ticks DESC, id DESC
            LIMIT 1;
            """;
        latestCommand.Parameters.AddWithValue("$boundaryId", boundary.Id);
        long latestTicks = (long)(latestCommand.ExecuteScalar() ?? boundary.Record.UtcTimestamp.Ticks);
        DateTime? checkpoint = ReadCheckpoint(transaction, boundary.Id);
        long recoveryTicks = Math.Max(latestTicks, recoveryTime.ToUniversalTime().Ticks);
        long endTicks = checkpoint.HasValue
            ? Math.Max(checkpoint.Value.Ticks, latestTicks)
            : latestTicks + Math.Min(maximumUncertainInterval.Ticks, recoveryTicks - latestTicks);
        ActivityRecord recovered = ActivityRecord.Create(new DateTime(endTicks, DateTimeKind.Utc).ToLocalTime(),
            string.Empty, "SessionEnd");
        using SqliteCommand insertCommand = CreateInsertCommand(transaction);
        BindRecord(insertCommand, recovered);
        insertCommand.ExecuteNonQuery();
        transaction.Commit();
        return recovered;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connection.Dispose();
    }

    private void InitializeSchema()
    {
        using SqliteTransaction transaction = _connection.BeginTransaction();
        ExecuteNonQuery("""
            CREATE TABLE IF NOT EXISTS activity_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_ticks INTEGER NOT NULL,
                utc_ticks INTEGER,
                window_title TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('Active', 'Inactive', 'SessionStart', 'SessionEnd'))
            );
            CREATE INDEX IF NOT EXISTS ix_activity_events_timestamp
                ON activity_events(timestamp_ticks, id);
            """, transaction);
        if (!HasUtcColumn(transaction))
        {
            ExecuteNonQuery("ALTER TABLE activity_events ADD COLUMN utc_ticks INTEGER;", transaction);
        }
        ExecuteNonQuery("""
            CREATE INDEX IF NOT EXISTS ix_activity_events_utc ON activity_events(utc_ticks, id);
            CREATE INDEX IF NOT EXISTS ix_activity_events_boundary ON activity_events(utc_ticks, id)
                WHERE status IN ('SessionStart', 'SessionEnd');
            UPDATE activity_events SET utc_ticks = activity_utc_ticks(timestamp_ticks) WHERE utc_ticks IS NULL;
            CREATE TABLE IF NOT EXISTS activity_checkpoint (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                session_start_id INTEGER NOT NULL,
                utc_ticks INTEGER NOT NULL
            );
            """, transaction);
        transaction.Commit();
    }

    private bool HasUtcColumn(SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('activity_events') WHERE name = 'utc_ticks');";
        return (long)command.ExecuteScalar()! != 0;
    }

    private StoredRecord? ReadEdge(SqliteTransaction transaction, bool before, DateTime limitUtc)
    {
        string comparison = before ? "<" : ">=";
        string order = before ? "DESC" : "ASC";
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT {_timestampSql}, window_title, status, id FROM activity_events
            WHERE {_timestampSql} {comparison} $limit
            ORDER BY {_timestampSql} {order}, id {order} LIMIT 1;
            """;
        command.Parameters.AddWithValue("$limit", limitUtc.Ticks);
        return ReadStoredRecord(command);
    }

    private StoredRecord? ReadLastBoundary(SqliteTransaction transaction)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT {_timestampSql}, window_title, status, id FROM activity_events
            WHERE status IN ('SessionStart', 'SessionEnd')
            ORDER BY {_timestampSql} DESC, id DESC LIMIT 1;
            """;
        return ReadStoredRecord(command);
    }

    private DateTime? ReadOpenCheckpoint(SqliteTransaction transaction) =>
        _hasCheckpoints && ReadLastBoundary(transaction) is { } boundary
            && boundary.Record.Kind == ActivityRecordKind.SessionStart
                ? ReadCheckpoint(transaction, boundary.Id)
                : null;

    private DateTime? ReadCheckpoint(SqliteTransaction transaction, long sessionStartId)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT utc_ticks FROM activity_checkpoint WHERE id = 1 AND session_start_id = $id;";
        command.Parameters.AddWithValue("$id", sessionStartId);
        return command.ExecuteScalar() is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
    }

    private static StoredRecord? ReadStoredRecord(SqliteCommand command)
    {
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? new StoredRecord(reader.GetInt64(3), ReadRecord(reader)) : null;
    }

    private static ActivityRecord ReadRecord(SqliteDataReader reader) =>
        ActivityRecord.Create(new DateTime(reader.GetInt64(0), DateTimeKind.Utc).ToLocalTime(),
            reader.GetString(1), reader.GetString(2));

    private void MoveToCutoff(SqliteTransaction transaction, long id, DateTime cutoffUtc)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE activity_events SET utc_ticks = $utc, timestamp_ticks = $local WHERE id = $id;";
        command.Parameters.AddWithValue("$utc", cutoffUtc.Ticks);
        command.Parameters.AddWithValue("$local", cutoffUtc.ToLocalTime().Ticks);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private SqliteCommand CreateInsertCommand(SqliteTransaction? transaction)
    {
        SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO activity_events (timestamp_ticks, utc_ticks, window_title, status)
            VALUES ($timestamp, $utc, $windowTitle, $status)
            RETURNING id;
            """;
        command.Parameters.Add("$timestamp", SqliteType.Integer);
        command.Parameters.Add("$utc", SqliteType.Integer);
        command.Parameters.Add("$windowTitle", SqliteType.Text);
        command.Parameters.Add("$status", SqliteType.Text);
        return command;
    }

    private static void BindRecord(SqliteCommand command, ActivityRecord record)
    {
        command.Parameters["$timestamp"].Value = record.UtcTimestamp.ToLocalTime().Ticks;
        command.Parameters["$utc"].Value = record.UtcTimestamp.Ticks;
        command.Parameters["$windowTitle"].Value = record.WindowTitle;
        command.Parameters["$status"].Value = record.Status;
    }

    private void ExecuteNonQuery(string commandText, SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        command.ExecuteNonQuery();
    }

    private readonly record struct StoredRecord(long Id, ActivityRecord Record);
}
