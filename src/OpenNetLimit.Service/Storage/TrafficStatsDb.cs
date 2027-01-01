using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Storage;

public sealed class TrafficStatsDb : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _dbLock = new();
    private readonly SqliteCommand _addUsage;
    private readonly SqliteCommand _recordSpeed;
    private readonly Dictionary<(string Name, string Path), Counters> _byApp = [];
    private const string WriteTimeout = "PRAGMA busy_timeout=5000;";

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

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        try
        {
            _connection.Open();
            // Windows names apps case-insensitively, so "Steam" and "steam" are one app. The
            // collation lives on the connection only; the file stays readable by any sqlite tool.
            _connection.CreateCollation(NameCollation, (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            InitializeSchema();
            RewriteLocalCalendarDates();
            // Microsoft.Data.Sqlite keeps the prepared statements until the command is disposed.
            _addUsage = _connection.CreateCommand();
            _addUsage.CommandText = AddUsageSql;
            var parameters = _addUsage.Parameters;
            parameters.Add("@name", SqliteType.Text);
            parameters.Add("@path", SqliteType.Text);
            parameters.Add("@hour_utc", SqliteType.Text);
            parameters.Add("@date_utc", SqliteType.Text);
            parameters.Add("@recv", SqliteType.Integer);
            parameters.Add("@sent", SqliteType.Integer);
            parameters.Add("@localRecv", SqliteType.Integer);
            parameters.Add("@localSent", SqliteType.Integer);
            parameters.Add("@repeatRecv", SqliteType.Integer);
            parameters.Add("@repeatSent", SqliteType.Integer);
            parameters.Add("@proxyRecv", SqliteType.Integer);
            parameters.Add("@proxySent", SqliteType.Integer);
            parameters.Add("@isProxy", SqliteType.Integer);

            _recordSpeed = _connection.CreateCommand();
            _recordSpeed.CommandText = """
                INSERT INTO line_speed_daily (date_utc, highest_received, highest_sent)
                VALUES (@date, @recv, @sent)
                ON CONFLICT(date_utc) DO UPDATE SET
                    highest_received = MAX(highest_received, @recv),
                    highest_sent = MAX(highest_sent, @sent)
                WHERE @recv > highest_received OR @sent > highest_sent;
                """;
            _recordSpeed.Parameters.Add("@date", SqliteType.Text);
            _recordSpeed.Parameters.Add("@recv", SqliteType.Integer);
            _recordSpeed.Parameters.Add("@sent", SqliteType.Integer);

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
                // Two primary-key ranges, not a scan of every saved hour on every start.
                find.CommandText = $"""
                    SELECT {column} FROM {table} WHERE {column} < '2000'
                    UNION
                    SELECT {column} FROM {table} WHERE {column} >= '2200';
                    """;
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
                    INSERT INTO {table} (process_name, process_path, {column}, {CounterColumns})
                    SELECT process_name, process_path, @new, {CounterColumns} FROM {table} WHERE {column} = @old
                    ON CONFLICT({column}, process_name, process_path) DO UPDATE SET {MergeCounters};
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
        // Pointer maps must be enabled before the first table. Retrofitting them into a
        // populated file requires a full VACUUM; leave those files to reuse their free pages.
        using (var setup = _connection.CreateCommand())
        {
            setup.CommandText = "PRAGMA page_count;";
            if (setup.ExecuteScalar() is 0L)
            {
                setup.CommandText = "PRAGMA auto_vacuum=INCREMENTAL;";
                setup.ExecuteNonQuery();
            }
        }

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
        // On both old and new databases, trim an oversized WAL when SQLite can reuse it.
        walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA journal_size_limit=4194304;" + WriteTimeout;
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
        {
            // The key hasn't changed. SQLite can supply the defaults for old rows in place.
            foreach (var column in new[] { "proxy_received", "proxy_sent", "is_proxy" })
            {
                if (columns.Contains(column))
                    continue;
                cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0;";
                cmd.ExecuteNonQuery();
            }
            return;
        }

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
                proxy_received INTEGER NOT NULL DEFAULT 0,
                proxy_sent INTEGER NOT NULL DEFAULT 0,
                is_proxy INTEGER NOT NULL DEFAULT 0,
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
            INSERT INTO {table} (process_name, {period}, {CounterColumns})
            SELECT process_name, {period}, bytes_received, bytes_sent,
                {Legacy("local_received", "NULL")}, {Legacy("local_sent", "NULL")},
                {Legacy("repeated_received", "0")}, {Legacy("repeated_sent", "0")},
                {Legacy("proxy_received", "0")}, {Legacy("proxy_sent", "0")}, {Legacy("is_proxy", "0")}
            FROM {table}_legacy;
            DROP TABLE {table}_legacy;
            """;
        cmd.ExecuteNonQuery();
    }

    // Subtract before summing: rows without a local split contribute to neither side, and
    // SUM stays NULL if no row is split. A VPN's inner traffic isn't external a second time.
    private const string ExternalColumns = """
        SUM(bytes_received - repeated_received - local_received),
        SUM(bytes_sent - repeated_sent - local_sent)
        """;

    private const string SplitColumns = $"""
        SUM(local_received),
        SUM(local_sent),
        SUM(proxy_received),
        SUM(proxy_sent),
        MAX(is_proxy),
        {ExternalColumns}
        """;

    // Per-app internet usage still includes the app's own traffic through a VPN.
    private const string SumColumns = $"""
        SUM(bytes_received),
        SUM(bytes_sent),
        SUM(bytes_received - local_received),
        SUM(bytes_sent - local_sent),
        {SplitColumns}
        """;

    private const string PcSumColumns = $"""
        SUM(bytes_received - repeated_received),
        SUM(bytes_sent - repeated_sent),
        {ExternalColumns},
        {SplitColumns},
        SUM(repeated_received),
        SUM(repeated_sent)
        """;

    private static void ReadSplit(SqliteDataReader reader, TrafficSplit row)
    {
        row.InternetBytesReceived = NullableInt64(reader, 4);
        row.InternetBytesSent = NullableInt64(reader, 5);
        row.LocalBytesReceived = NullableInt64(reader, 6);
        row.LocalBytesSent = NullableInt64(reader, 7);
        row.ProxyBytesReceived = reader.GetInt64(8);
        row.ProxyBytesSent = reader.GetInt64(9);
        row.IsProxy = reader.GetBoolean(10);
        row.ExternalBytesReceived = NullableInt64(reader, 11);
        row.ExternalBytesSent = NullableInt64(reader, 12);
    }

    private static long? NullableInt64(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetInt64(column);

    internal static bool HasUsage(ProcessUsageDelta app) =>
        app.BytesReceived != 0 || app.BytesSent != 0 || app.ProxyBytesReceived != 0 || app.ProxyBytesSent != 0;

    private struct Counters
    {
        public long Received, Sent, LocalReceived, LocalSent, RepeatedReceived, RepeatedSent, ProxyReceived, ProxySent;
        public bool IsProxy;

        public void Add(ProcessUsageDelta app)
        {
            Received += app.BytesReceived;
            Sent += app.BytesSent;
            LocalReceived += app.LocalBytesReceived;
            LocalSent += app.LocalBytesSent;
            RepeatedReceived += app.RepeatedBytesReceived;
            RepeatedSent += app.RepeatedBytesSent;
            ProxyReceived += app.ProxyBytesReceived;
            ProxySent += app.ProxyBytesSent;
            IsProxy |= app.IsProxy;
        }
    }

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
            if (_disposed || intervals.Count == 0)
                return;
            SqliteTransaction? transaction = null;
            try
            {
                var next = 0;
                while (next < intervals.Count)
                {
                    // Multiple PIDs of the same executable share one row. Fold adjacent intervals
                    // in the same hour too, without sorting a retry batch or merging distinct paths.
                    var at = intervals[next].Timestamp;
                    var hour = at.Ticks / TimeSpan.TicksPerHour;
                    long download = 0, upload = 0;
                    do
                    {
                        var usage = intervals[next++];
                        download = Math.Max(download, usage.LineDownloadBytesPerSecond);
                        upload = Math.Max(upload, usage.LineUploadBytesPerSecond);
                        foreach (var app in usage.Processes)
                        {
                            if (!HasUsage(app))
                                continue;
                            var key = (app.ProcessName, app.ProcessPath ?? string.Empty);
                            CollectionsMarshal.GetValueRefOrAddDefault(_byApp, key, out _).Add(app);
                        }
                    }
                    while (next < intervals.Count && intervals[next].Timestamp.Ticks / TimeSpan.TicksPerHour == hour);

                    if (_byApp.Count == 0 && download == 0 && upload == 0)
                        continue;

                    transaction ??= _connection.BeginTransaction();
                    var day = DayKey(at);
                    if (download > 0 || upload > 0)
                    {
                        _recordSpeed.Transaction = transaction;
                        _recordSpeed.Parameters["@date"].Value = day;
                        _recordSpeed.Parameters["@recv"].Value = download;
                        _recordSpeed.Parameters["@sent"].Value = upload;
                        _recordSpeed.ExecuteNonQuery();
                    }
                    if (_byApp.Count > 0)
                    {
                        WriteHour(transaction, HourKey(at), day);
                        _byApp.Clear();
                    }
                }
                transaction?.Commit();
            }
            catch
            {
                transaction?.Rollback();
                throw;
            }
            finally
            {
                _byApp.Clear();
                _addUsage.Transaction = null;
                _recordSpeed.Transaction = null;
                transaction?.Dispose();
            }
        }
    }

    private const string CounterColumns = """
        bytes_received, bytes_sent, local_received, local_sent, repeated_received, repeated_sent,
        proxy_received, proxy_sent, is_proxy
        """;

    private const string MergeCounters = """
        bytes_received = bytes_received + excluded.bytes_received,
        bytes_sent = bytes_sent + excluded.bytes_sent,
        local_received = local_received + excluded.local_received,
        local_sent = local_sent + excluded.local_sent,
        repeated_received = repeated_received + excluded.repeated_received,
        repeated_sent = repeated_sent + excluded.repeated_sent,
        proxy_received = proxy_received + excluded.proxy_received,
        proxy_sent = proxy_sent + excluded.proxy_sent,
        is_proxy = MAX(is_proxy, excluded.is_proxy)
        """;

    private static readonly string AddUsageSql = AddUsage("traffic_hourly", "hour_utc") + AddUsage("traffic_daily", "date_utc");

    private static string AddUsage(string table, string period) => $"""
        INSERT INTO {table} (process_name, process_path, {period}, {CounterColumns})
        VALUES (@name, @path, @{period}, @recv, @sent, @localRecv, @localSent, @repeatRecv, @repeatSent,
            @proxyRecv, @proxySent, @isProxy)
        ON CONFLICT({period}, process_name, process_path) DO UPDATE SET {MergeCounters};
        """;

    private void WriteHour(SqliteTransaction transaction, string hour, string day)
    {
        _addUsage.Transaction = transaction;
        var parameters = _addUsage.Parameters;
        parameters["@hour_utc"].Value = hour;
        parameters["@date_utc"].Value = day;
        var name = parameters["@name"];
        var path = parameters["@path"];
        var recv = parameters["@recv"];
        var sent = parameters["@sent"];
        var localRecv = parameters["@localRecv"];
        var localSent = parameters["@localSent"];
        var repeatRecv = parameters["@repeatRecv"];
        var repeatSent = parameters["@repeatSent"];
        var proxyRecv = parameters["@proxyRecv"];
        var proxySent = parameters["@proxySent"];
        var isProxy = parameters["@isProxy"];
        foreach (var ((processName, processPath), bytes) in _byApp)
        {
            name.Value = processName;
            path.Value = processPath;
            recv.Value = bytes.Received;
            sent.Value = bytes.Sent;
            localRecv.Value = bytes.LocalReceived;
            localSent.Value = bytes.LocalSent;
            repeatRecv.Value = bytes.RepeatedReceived;
            repeatSent.Value = bytes.RepeatedSent;
            proxyRecv.Value = bytes.ProxyReceived;
            proxySent.Value = bytes.ProxySent;
            isProxy.Value = bytes.IsProxy;
            _addUsage.ExecuteNonQuery();
        }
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
            return ExecuteStatQuery(cmd, all);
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
                SELECT MIN(process_name), MIN(process_path), {SumColumns}
                FROM {buckets.Table}
                WHERE {buckets.Period} BETWEEN @first AND @last
                GROUP BY process_path COLLATE APP_NAME,
                    CASE WHEN process_path = '' THEN process_name END COLLATE APP_NAME
                ORDER BY SUM(bytes_received) + SUM(bytes_sent) + SUM(proxy_received) + SUM(proxy_sent) DESC,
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
                var row = new ProcessTotalEntry
                {
                    ProcessName = reader.GetString(0),
                    ProcessPath = reader.GetString(1),
                    TotalBytesReceived = reader.GetInt64(2),
                    TotalBytesSent = reader.GetInt64(3)
                };
                ReadSplit(reader, row);
                results.Add(row);
            }
            return results;
        });
    }

    internal void ClearHistory()
    {
        lock (_dbLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM traffic_hourly;
                DELETE FROM traffic_daily;
                DELETE FROM line_speed_daily;
                """;
            command.ExecuteNonQuery();
            transaction.Commit();
        }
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

                // At most 1 MiB at the default page size per cleanup, even after a large
                // retention change. SQLite does nothing here on files without pointer maps.
                cmd.CommandText = "PRAGMA incremental_vacuum(256);";
                cmd.Parameters.Clear();
                using (var pages = cmd.ExecuteReader())
                    while (pages.Read()) { } // SQLite steps once per reclaimed page.

                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }

            // A history reader can pin the WAL. Don't hold up recording while waiting for
            // it to finish; SQLite can reset the WAL after the reader releases its snapshot.
            using var checkpoint = _connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA busy_timeout=0;";
            checkpoint.ExecuteNonQuery();
            try
            {
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                checkpoint.ExecuteNonQuery();
            }
            finally
            {
                checkpoint.CommandText = WriteTimeout;
                checkpoint.ExecuteNonQuery();
            }
        }
    }

    private static List<TrafficStatEntry> ExecuteStatQuery(SqliteCommand cmd, bool all)
    {
        var results = new List<TrafficStatEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var row = new TrafficStatEntry
            {
                ProcessName = reader.GetString(0),
                Period = reader.GetString(1),
                BytesReceived = reader.GetInt64(2),
                BytesSent = reader.GetInt64(3)
            };
            ReadSplit(reader, row);
            if (all)
            {
                row.RepeatedBytesReceived = reader.GetInt64(13);
                row.RepeatedBytesSent = reader.GetInt64(14);
            }
            results.Add(row);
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
            _addUsage?.Dispose();
            _recordSpeed?.Dispose();
            // Out of the pool, so closing it closes traffic.db for real, which checkpoints the WAL.
            SqliteConnection.ClearPool(_connection);
            _connection.Dispose();
        }
    }
}

/// <summary>
/// Internet, local and external counts cover only rows with a known split, or are null if
/// none have one. Client traffic to a local proxy is separate from all three and the total.
/// </summary>
public abstract class TrafficSplit
{
    public long? InternetBytesReceived { get; set; }
    public long? InternetBytesSent { get; set; }
    public long? LocalBytesReceived { get; set; }
    public long? LocalBytesSent { get; set; }
    public long ProxyBytesReceived { get; set; }
    public long ProxyBytesSent { get; set; }
    public bool IsProxy { get; set; }
    public long? ExternalBytesReceived { get; set; }
    public long? ExternalBytesSent { get; set; }
}

public class TrafficStatEntry : TrafficSplit
{
    public string ProcessName { get; set; } = string.Empty;
    public string Period { get; set; } = string.Empty;
    public long BytesReceived { get; set; }
    public long BytesSent { get; set; }

    /// <summary>VPN repeats removed from the all-apps total. Per-app rows already include them.</summary>
    public long RepeatedBytesReceived { get; set; }
    public long RepeatedBytesSent { get; set; }
}

public class ProcessTotalEntry : TrafficSplit
{
    public string ProcessName { get; set; } = string.Empty;
    /// <summary>Empty for legacy rows and programs whose path could not be read.</summary>
    public string ProcessPath { get; set; } = string.Empty;
    public long TotalBytesReceived { get; set; }
    public long TotalBytesSent { get; set; }
}
