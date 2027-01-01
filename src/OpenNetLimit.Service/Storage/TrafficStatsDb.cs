using System.Globalization;
using Microsoft.Data.Sqlite;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Storage;

public sealed class TrafficStatsDb : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _dbLock = new();

    /// <summary>
    /// History reads have a connection and a lock of their own. A write can wait 5 seconds for
    /// another program that holds the file, and a read waiting behind it hung the History tab and
    /// <c>onl history</c>. In WAL mode a read doesn't wait for a write.
    /// </summary>
    private readonly SqliteConnection _reader;
    private readonly object _readLock = new();

    /// <summary>What a history read says when another program has the file locked even for reading.</summary>
    internal const string LockedMessage =
        "Another program has the traffic history locked, so it can't be read right now. Try again in a moment.";

    private readonly Func<DateTime> _utcNow;
    private bool _disposed;
    private const string NameCollation = "APP_NAME";

    private static string HourKey(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture);
    private static string DayKey(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public TrafficStatsDb(string dbPath, Func<DateTime>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        var dir = Path.GetDirectoryName(dbPath);
        if (dir is not null)
            Directory.CreateDirectory(dir);

        _connection = new SqliteConnection($"Data Source={dbPath}");
        try
        {
            _connection.Open();
            // Windows names apps case-insensitively, so "Steam" and "steam" are one app. The
            // collation lives on the connection only; the file stays readable by any sqlite tool.
            _connection.CreateCollation(NameCollation, (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            InitializeSchema();
            RewriteLocalCalendarDates();
            _reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
            _reader.Open();
            _reader.CreateCollation(NameCollation, (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            using var wait = _reader.CreateCommand();
            // Short, so a read answers within a second either way.
            wait.CommandText = "PRAGMA busy_timeout=750;";
            wait.ExecuteNonQuery();
        }
        catch
        {
            // Or the file stays open, and nobody can replace it before the next try.
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Versions up to 1.2.0 wrote dates in the PC's own calendar, so on a Thai Windows 2026 was
    /// saved as 2569, which no chart could place and no purge would ever reach. Puts those rows
    /// under their real date. Does nothing where every row has one.
    /// </summary>
    private void RewriteLocalCalendarDates()
    {
        using var transaction = _connection.BeginTransaction();
        foreach (var (table, column) in new[] { ("traffic_hourly", "hour_utc"), ("traffic_daily", "date_utc") })
        {
            var keys = new List<string>();
            using (var find = _connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = $"SELECT DISTINCT {column} FROM {table} WHERE {column} < '2000' OR {column} >= '2200';";
                using var reader = find.ExecuteReader();
                while (reader.Read())
                    keys.Add(reader.GetString(0));
            }

            foreach (var key in keys)
            {
                if (FromLocalCalendar(key) is not { } time)
                    continue;
                using var move = _connection.CreateCommand();
                move.Transaction = transaction;
                move.CommandText = $"""
                    INSERT INTO {table} (process_name, process_path, {column}, bytes_received, bytes_sent,
                        local_received, local_sent, repeated_received, repeated_sent)
                    SELECT process_name, process_path, @new, bytes_received, bytes_sent,
                        local_received, local_sent, repeated_received, repeated_sent FROM {table} WHERE {column} = @old
                    ON CONFLICT({column}, process_name, process_path) DO UPDATE SET
                        bytes_received = bytes_received + excluded.bytes_received,
                        bytes_sent = bytes_sent + excluded.bytes_sent,
                        local_received = local_received + excluded.local_received,
                        local_sent = local_sent + excluded.local_sent,
                        repeated_received = repeated_received + excluded.repeated_received,
                        repeated_sent = repeated_sent + excluded.repeated_sent;
                    DELETE FROM {table} WHERE {column} = @old;
                    """;
                move.Parameters.AddWithValue("@new", key.Contains('T') ? HourKey(time) : DayKey(time));
                move.Parameters.AddWithValue("@old", key);
                move.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    /// <summary>
    /// The calendars Windows formats dates in by default somewhere, besides the Gregorian one. A
    /// date read in the wrong one lands decades off, so only one reading falls in this app's lifetime.
    /// </summary>
    private static DateTime? FromLocalCalendar(string key)
    {
        var parts = key.Split('-', 'T');
        if (parts.Length < 3 || !parts.All(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            return null;
        var numbers = parts.Select(part => int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
        foreach (var calendar in new Calendar[] { new ThaiBuddhistCalendar(), new PersianCalendar(), new UmAlQuraCalendar(), new HijriCalendar() })
        {
            try
            {
                var time = calendar.ToDateTime(numbers[0], numbers[1], numbers[2], numbers.Length > 3 ? numbers[3] : 0, 0, 0, 0);
                if (time.Year >= 2025 && time <= DateTime.UtcNow.AddDays(2))
                    return time;
            }
            catch (ArgumentOutOfRangeException)
            {
                // Not a date in this calendar.
            }
        }
        return null;
    }

    private void InitializeSchema()
    {
        using (var transaction = _connection.BeginTransaction())
        using (var cmd = _connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            EnsureTrafficTable(cmd, "traffic_hourly", "hour_utc");
            EnsureTrafficTable(cmd, "traffic_daily", "date_utc");
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS line_speed_daily (
                    date_utc TEXT NOT NULL PRIMARY KEY,
                    highest_received INTEGER NOT NULL DEFAULT 0,
                    highest_sent INTEGER NOT NULL DEFAULT 0
                );
                """;
            cmd.ExecuteNonQuery();
            transaction.Commit();
        }

        using var walCmd = _connection.CreateCommand();
        walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        walCmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Older keys were just name and period. Rebuild both tables in the same transaction; an
    /// unknown path must not be attributed to a later executable of the same name. Put the period
    /// first so a date range uses the primary key without storing a second copy of every path.
    /// </summary>
    private static void EnsureTrafficTable(SqliteCommand cmd, string table, string period)
    {
        cmd.CommandText = $"SELECT name FROM pragma_table_info('{table}');";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                columns.Add(reader.GetString(0));

        if (columns.Contains("process_path"))
            return;

        if (columns.Count > 0)
        {
            cmd.CommandText = $"ALTER TABLE {table} RENAME TO {table}_legacy;";
            cmd.ExecuteNonQuery();
        }

        cmd.CommandText = $"""
            CREATE TABLE {table} (
                process_name TEXT NOT NULL,
                process_path TEXT NOT NULL DEFAULT '',
                {period} TEXT NOT NULL,
                bytes_received INTEGER NOT NULL DEFAULT 0,
                bytes_sent INTEGER NOT NULL DEFAULT 0,
                local_received INTEGER,
                local_sent INTEGER,
                repeated_received INTEGER NOT NULL DEFAULT 0,
                repeated_sent INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY ({period}, process_name, process_path)
            ) WITHOUT ROWID;
            """;
        cmd.ExecuteNonQuery();

        if (columns.Count == 0)
            return;

        // Before the local/internet split there was no way to tell (NULL), and before VPN
        // accounting all traffic counted towards the PC total (zero repeated bytes).
        string Legacy(string column, string missing) => columns.Contains(column) ? column : missing;
        cmd.CommandText = $"""
            INSERT INTO {table} (process_name, {period}, bytes_received, bytes_sent,
                local_received, local_sent, repeated_received, repeated_sent)
            SELECT process_name, {period}, bytes_received, bytes_sent,
                {Legacy("local_received", "NULL")}, {Legacy("local_sent", "NULL")},
                {Legacy("repeated_received", "0")}, {Legacy("repeated_sent", "0")}
            FROM {table}_legacy;
            DROP TABLE {table}_legacy;
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// What a period moved, and how much of it was internet and local traffic. SUM leaves out the
    /// rows that aren't split, and is NULL when none of them is.
    /// </summary>
    private const string SumColumns = """
        SUM(bytes_received),
        SUM(bytes_sent),
        SUM(bytes_received - local_received),
        SUM(bytes_sent - local_sent),
        SUM(local_received),
        SUM(local_sent)
        """;

    /// <summary><see cref="SumColumns"/> for all apps together, where what went through a VPN counts once.</summary>
    private const string PcSumColumns = """
        SUM(bytes_received - repeated_received),
        SUM(bytes_sent - repeated_sent),
        SUM(bytes_received - repeated_received - local_received),
        SUM(bytes_sent - repeated_sent - local_sent),
        SUM(local_received),
        SUM(local_sent)
        """;

    private static long? NullableInt64(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetInt64(column);

    public void RecordUsage(TrafficUsageDelta usage) => RecordUsage([usage]);

    /// <summary>
    /// Writes intervals in one transaction, so either all of them are in the history or none is,
    /// and one that failed can be sent again whole. Each counts in the UTC hour and day of its own
    /// <see cref="TrafficUsageDelta.Timestamp"/>, however late it's written.
    /// </summary>
    public void RecordUsage(IReadOnlyList<TrafficUsageDelta> intervals)
    {
        lock (_dbLock)
        {
            if (_disposed)
                return;
            using var transaction = _connection.BeginTransaction();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = AddUsageSql;
                var name = cmd.Parameters.Add("@name", SqliteType.Text);
                var path = cmd.Parameters.Add("@path", SqliteType.Text);
                var hour = cmd.Parameters.Add("@hour_utc", SqliteType.Text);
                var date = cmd.Parameters.Add("@date_utc", SqliteType.Text);
                var recv = cmd.Parameters.Add("@recv", SqliteType.Integer);
                var sent = cmd.Parameters.Add("@sent", SqliteType.Integer);
                var localRecv = cmd.Parameters.Add("@localRecv", SqliteType.Integer);
                var localSent = cmd.Parameters.Add("@localSent", SqliteType.Integer);
                var repeatRecv = cmd.Parameters.Add("@repeatRecv", SqliteType.Integer);
                var repeatSent = cmd.Parameters.Add("@repeatSent", SqliteType.Integer);

                foreach (var usage in intervals)
                {
                    RecordLineSpeed(usage, transaction);
                    hour.Value = HourKey(usage.Timestamp);
                    date.Value = DayKey(usage.Timestamp);
                    foreach (var proc in usage.Processes)
                    {
                        if (proc.BytesReceived == 0 && proc.BytesSent == 0)
                            continue;

                        name.Value = proc.ProcessName;
                        path.Value = proc.ProcessPath ?? string.Empty;
                        recv.Value = proc.BytesReceived;
                        sent.Value = proc.BytesSent;
                        localRecv.Value = proc.LocalBytesReceived;
                        localSent.Value = proc.LocalBytesSent;
                        repeatRecv.Value = proc.RepeatedBytesReceived;
                        repeatSent.Value = proc.RepeatedBytesSent;
                        cmd.ExecuteNonQuery();
                    }
                }
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    private static readonly string AddUsageSql = AddUsage("traffic_hourly", "hour_utc") + AddUsage("traffic_daily", "date_utc");

    private static string AddUsage(string table, string period) => $"""
        INSERT INTO {table} (process_name, process_path, {period}, bytes_received, bytes_sent,
            local_received, local_sent, repeated_received, repeated_sent)
        VALUES (@name, @path, @{period}, @recv, @sent, @localRecv, @localSent, @repeatRecv, @repeatSent)
        ON CONFLICT({period}, process_name, process_path) DO UPDATE SET
            bytes_received = bytes_received + @recv,
            bytes_sent = bytes_sent + @sent,
            local_received = local_received + @localRecv,
            local_sent = local_sent + @localSent,
            repeated_received = repeated_received + @repeatRecv,
            repeated_sent = repeated_sent + @repeatSent;
        """;

    /// <summary>Keeps each day's highest line speed. It says nothing about which program ran.</summary>
    private void RecordLineSpeed(TrafficUsageDelta usage, SqliteTransaction transaction)
    {
        if (usage.LineDownloadBytesPerSecond <= 0 && usage.LineUploadBytesPerSecond <= 0)
            return;
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO line_speed_daily (date_utc, highest_received, highest_sent)
            VALUES (@date, @recv, @sent)
            ON CONFLICT(date_utc) DO UPDATE SET
                highest_received = MAX(highest_received, @recv),
                highest_sent = MAX(highest_sent, @sent);
            """;
        cmd.Parameters.AddWithValue("@date", DayKey(usage.Timestamp));
        cmd.Parameters.AddWithValue("@recv", usage.LineDownloadBytesPerSecond);
        cmd.Parameters.AddWithValue("@sent", usage.LineUploadBytesPerSecond);
        cmd.ExecuteNonQuery();
    }

    /// <summary>A whole-PC limit from the highest speeds in the history.</summary>
    public PcLimitSuggestion SuggestPcLimit() => Read(new PcLimitSuggestion(), cmd =>
    {
        cmd.CommandText = "SELECT COALESCE(MAX(highest_received), 0), COALESCE(MAX(highest_sent), 0) FROM line_speed_daily";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new PcLimitSuggestion
        {
            HighestDownloadBytesPerSecond = reader.GetInt64(0),
            HighestUploadBytesPerSecond = reader.GetInt64(1)
        };
    });

    /// <summary>
    /// Runs a history read on the read connection. <paramref name="closed"/> is the answer once
    /// the history is closed. A file another program has locked even for reading throws
    /// <see cref="InvalidOperationException"/> with <see cref="LockedMessage"/> within a second.
    /// </summary>
    private T Read<T>(T closed, Func<SqliteCommand, T> read)
    {
        lock (_readLock)
        {
            if (_disposed)
                return closed;
            using var cmd = _reader.CreateCommand();
            try
            {
                return read(cmd);
            }
            // SQLITE_BUSY and SQLITE_LOCKED.
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
                throw new InvalidOperationException(LockedMessage, ex);
            }
        }
    }

    private readonly record struct Buckets(string Table, string Period, string First, string Last);

    private Buckets LastHours(int count)
    {
        var now = _utcNow();
        return new("traffic_hourly", "hour_utc", HourKey(now.AddHours(1 - count)), HourKey(now));
    }

    private Buckets LastDays(int count)
    {
        var today = DateOnly.FromDateTime(_utcNow());
        return Days(today.AddDays(1 - count), today);
    }

    private static Buckets Days(DateOnly from, DateOnly to) => new("traffic_daily", "date_utc",
        from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    public List<TrafficStatEntry> GetHourlyStats(string? processName, int hours = 24, string? processPath = null) =>
        GetStats(LastHours(hours), processName, processPath);

    public List<TrafficStatEntry> GetDailyStats(string? processName, int days = 30, string? processPath = null) =>
        GetStats(LastDays(days), processName, processPath);

    public List<TrafficStatEntry> GetDailyStats(string? processName, DateOnly from, DateOnly to, string? processPath = null) =>
        GetStats(Days(from, to), processName, processPath);

    private List<TrafficStatEntry> GetStats(Buckets buckets, string? processName, string? processPath)
    {
        return Read<List<TrafficStatEntry>>([], cmd =>
        {
            var all = processName is null && processPath is null;
            cmd.CommandText = $"""
                SELECT {(all ? "'ALL'" : "MIN(process_name)")}, {buckets.Period}, {(all ? PcSumColumns : SumColumns)}
                FROM {buckets.Table}
                WHERE {buckets.Period} BETWEEN @first AND @last
                    {(processName is null ? "" : "AND process_name = @name COLLATE APP_NAME")}
                    {(processPath is null ? "" : "AND process_path = @path COLLATE APP_NAME")}
                GROUP BY {buckets.Period}
                ORDER BY {buckets.Period};
                """;
            cmd.Parameters.AddWithValue("@first", buckets.First);
            cmd.Parameters.AddWithValue("@last", buckets.Last);
            if (processName is not null)
                cmd.Parameters.AddWithValue("@name", processName);
            if (processPath is not null)
                cmd.Parameters.AddWithValue("@path", processPath);
            return ExecuteStatQuery(cmd);
        });
    }

    /// <summary>
    /// Bytes both ways since <paramref name="sinceUtc"/> for the programs <paramref name="counts"/>
    /// takes by name, from the start of that hour, and only in the hours <paramref name="countsHour"/>
    /// takes by their start in UTC when it's given. Null when the history doesn't go back that far,
    /// or when only <paramref name="scope"/>'s side of the network counts and some of it isn't split.
    /// </summary>
    public long? GetUsageSince(DateTime sinceUtc, Func<string, bool> counts, TrafficScope scope = TrafficScope.All,
        Func<DateTime, bool>? countsHour = null)
    {
        return Read<long?>(null, cmd =>
        {
            var since = HourKey(sinceUtc);
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM traffic_hourly WHERE hour_utc <= @since);";
            cmd.Parameters.AddWithValue("@since", since);
            if (cmd.ExecuteScalar() is not 1L)
                return null;

            var bytes = scope switch
            {
                TrafficScope.Internet => "bytes_received + bytes_sent - local_received - local_sent",
                TrafficScope.Local => "local_received + local_sent",
                _ => "bytes_received + bytes_sent"
            };
            // Quota rules still select by name, across all executable paths for that name.
            cmd.CommandText = $"""
                SELECT process_name, hour_utc, {bytes}
                FROM traffic_hourly
                WHERE hour_utc >= @since;
                """;
            using var reader = cmd.ExecuteReader();
            long total = 0;
            while (reader.Read())
            {
                if (!counts(reader.GetString(0)) || countsHour?.Invoke(DateTime.ParseExact(reader.GetString(1),
                        "yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)) == false)
                    continue;
                if (reader.IsDBNull(2))
                    return null;
                total += reader.GetInt64(2);
            }
            return total;
        });
    }

    /// <summary>The 24-hour preset uses the same hours as the hourly chart; longer presets use UTC days.</summary>
    public List<ProcessTotalEntry> GetTopProcesses(int days = 7, int? limit = null) =>
        GetTopProcesses(days == 1 ? LastHours(24) : LastDays(days), limit);

    public List<ProcessTotalEntry> GetTopProcesses(DateOnly from, DateOnly to, int? limit = null) =>
        GetTopProcesses(Days(from, to), limit);

    private List<ProcessTotalEntry> GetTopProcesses(Buckets buckets, int? limit)
    {
        return Read<List<ProcessTotalEntry>>([], cmd =>
        {
            // A known path identifies the executable. Only rows without a path fall back to name.
            cmd.CommandText = $"""
                SELECT MIN(process_name), {SumColumns}, MIN(process_path)
                FROM {buckets.Table}
                WHERE {buckets.Period} BETWEEN @first AND @last
                GROUP BY process_path COLLATE APP_NAME,
                    CASE WHEN process_path = '' THEN process_name END COLLATE APP_NAME
                ORDER BY SUM(bytes_received) + SUM(bytes_sent) DESC,
                    MIN(process_name) COLLATE APP_NAME, MIN(process_path) COLLATE APP_NAME
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@first", buckets.First);
            cmd.Parameters.AddWithValue("@last", buckets.Last);
            cmd.Parameters.AddWithValue("@limit", limit ?? -1);

            var results = new List<ProcessTotalEntry>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(new ProcessTotalEntry
                {
                    ProcessName = reader.GetString(0),
                    TotalBytesReceived = reader.GetInt64(1),
                    TotalBytesSent = reader.GetInt64(2),
                    InternetBytesReceived = NullableInt64(reader, 3),
                    InternetBytesSent = NullableInt64(reader, 4),
                    LocalBytesReceived = NullableInt64(reader, 5),
                    LocalBytesSent = NullableInt64(reader, 6),
                    ProcessPath = reader.GetString(7)
                });
            }
            return results;
        });
    }

    /// <summary>
    /// Removes the hours and the days that started longer ago than <paramref name="keep"/> says.
    /// The hour and the day the limit falls in stay whole.
    /// </summary>
    public void PurgeOlderThan(HistoryRetention keep)
    {
        lock (_dbLock)
        {
            if (_disposed)
                return;
            var now = _utcNow();
            var hourCutoff = HourKey(now.AddDays(-keep.HourlyDays));

            using var transaction = _connection.BeginTransaction();
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM traffic_hourly WHERE hour_utc < @hourCutoff";
                cmd.Parameters.AddWithValue("@hourCutoff", hourCutoff);
                cmd.ExecuteNonQuery();

                if (keep.DailyDays != HistoryRetention.Keep)
                {
                    using var cmd2 = _connection.CreateCommand();
                    cmd2.Transaction = transaction;
                    cmd2.CommandText = """
                        DELETE FROM traffic_daily WHERE date_utc < @dateCutoff;
                        DELETE FROM line_speed_daily WHERE date_utc < @dateCutoff;
                        """;
                    cmd2.Parameters.AddWithValue("@dateCutoff", DayKey(now.AddDays(-keep.DailyDays)));
                    cmd2.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }

            using var checkpoint = _connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }
    }

    private static List<TrafficStatEntry> ExecuteStatQuery(SqliteCommand cmd)
    {
        var results = new List<TrafficStatEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new TrafficStatEntry
            {
                ProcessName = reader.GetString(0),
                Period = reader.GetString(1),
                BytesReceived = reader.GetInt64(2),
                BytesSent = reader.GetInt64(3),
                InternetBytesReceived = NullableInt64(reader, 4),
                InternetBytesSent = NullableInt64(reader, 5),
                LocalBytesReceived = NullableInt64(reader, 6),
                LocalBytesSent = NullableInt64(reader, 7)
            });
        }
        return results;
    }

    public void Dispose()
    {
        // Under both locks, so a write or a history read still running finishes before the connections go.
        lock (_dbLock)
        lock (_readLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _reader?.Dispose();
            // Out of the pool, so closing it closes traffic.db for real, which checkpoints the WAL.
            SqliteConnection.ClearPool(_connection);
            _connection.Dispose();
        }
    }
}

/// <summary>
/// How a total splits. All four are null when none of it is split, because an older version
/// counted it. When some of it is, they cover that part, and the rest of the total is in none.
/// </summary>
public abstract class TrafficSplit
{
    public long? InternetBytesReceived { get; set; }
    public long? InternetBytesSent { get; set; }
    public long? LocalBytesReceived { get; set; }
    public long? LocalBytesSent { get; set; }
}

public class TrafficStatEntry : TrafficSplit
{
    public string ProcessName { get; set; } = string.Empty;
    public string Period { get; set; } = string.Empty;
    public long BytesReceived { get; set; }
    public long BytesSent { get; set; }
}

public class ProcessTotalEntry : TrafficSplit
{
    public string ProcessName { get; set; } = string.Empty;
    /// <summary>Empty for legacy rows and programs whose path could not be read.</summary>
    public string ProcessPath { get; set; } = string.Empty;
    public long TotalBytesReceived { get; set; }
    public long TotalBytesSent { get; set; }
}
