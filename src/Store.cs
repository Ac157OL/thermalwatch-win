using System.Text.Json;
using Microsoft.Data.Sqlite;

record HistoryPoint(long Time, double? Min, double? Max, double? Avg, long Count, string Quality);
record HistorySummary(double? Min, double? Max, double? Avg, long Count);
record DailySummary(DateOnly Date, HistorySummary Summary);
sealed class Store
{
    readonly string connection;
    readonly string settings;
    readonly string folder;
    readonly object schemaLock = new();
    volatile bool schemaReady;
    readonly HashSet<string> unavailable = new();
    readonly Dictionary<string, long> storedSourceSamples = new();
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public Store(string folder)
    {
        this.folder = folder;
        settings = Path.Combine(folder, "settings.json");
        connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "history.db"), DefaultTimeout = 8 }.ToString();
    }
    static void Initialize(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS sensors(id TEXT PRIMARY KEY, metadata TEXT NOT NULL, last_ok INTEGER);
            CREATE TABLE IF NOT EXISTS samples(id TEXT, t INTEGER, v REAL, PRIMARY KEY(id,t)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS samples_time ON samples(t);
            CREATE TABLE IF NOT EXISTS minutes(id TEXT, t INTEGER, lo REAL, hi REAL, total REAL, n INTEGER,
                PRIMARY KEY(id,t)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS minutes_time ON minutes(t);
            CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY, t INTEGER, ended INTEGER, payload TEXT);
            CREATE INDEX IF NOT EXISTS events_time ON events(t);
            """;
        command.ExecuteNonQuery();
    }
    SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        try
        {
            if (schemaReady)
            {
                db.Open();
                return db;
            }
            lock (schemaLock)
            {
                if (!schemaReady) Directory.CreateDirectory(folder);
                db.Open();
                if (!schemaReady)
                {
                    Initialize(db);
                    schemaReady = true;
                }
            }
            return db;
        }
        catch
        {
            if (!schemaReady) SqliteConnection.ClearPool(db);
            db.Dispose();
            throw;
        }
    }
    public Options Load()
    {
        if (!File.Exists(settings)) return new();
        var result = JsonSerializer.Deserialize<Options>(File.ReadAllText(settings), Json) ?? new();
        if (result.Validate() is string error) throw new InvalidDataException(error);
        return result;
    }
    public void Save(Options options)
    {
        Directory.CreateDirectory(folder);
        var temporary = settings + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(options, Json));
        File.Move(temporary, settings, true);
    }
    public void Write(Capture capture)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var sample = db.CreateCommand();
        using var sensor = db.CreateCommand();
        sample.Transaction = sensor.Transaction = transaction;
        sample.CommandText = "INSERT OR IGNORE INTO samples VALUES($id,$t,$v)";
        sensor.CommandText = """
            INSERT INTO sensors VALUES($id,$json,$ok) ON CONFLICT(id) DO UPDATE SET
            metadata=excluded.metadata,last_ok=COALESCE(excluded.last_ok,sensors.last_ok)
            """;
        var sampleId = sample.Parameters.Add("$id", SqliteType.Text);
        var sampleValue = sample.Parameters.Add("$v", SqliteType.Real);
        var sensorId = sensor.Parameters.Add("$id", SqliteType.Text);
        var sensorJson = sensor.Parameters.Add("$json", SqliteType.Text);
        var sensorOk = sensor.Parameters.Add("$ok", SqliteType.Integer);
        var epoch = capture.Time.ToUnixTimeMilliseconds();
        var sampleTime = sample.Parameters.Add("$t", SqliteType.Integer);
        var validityChanges = new List<(string Id, bool Available, long? SourceTime)>();
        foreach (var entry in capture.Sensors.Where(x => !x.Id.StartsWith("coverage/")))
        {
            // A single empty sample marks an interruption in the graph.
            if (!entry.Value.HasValue && unavailable.Contains(entry.Id)) continue;
            var sourceTime = entry.ObservedAt?.ToUnixTimeMilliseconds();
            if (entry.Value.HasValue && sourceTime.HasValue &&
                storedSourceSamples.TryGetValue(entry.Id, out var previous) && previous == sourceTime) continue;
            sampleId.Value = sensorId.Value = entry.Id;
            sampleTime.Value = sourceTime ?? epoch;
            sampleValue.Value = (object?)entry.Value ?? DBNull.Value;
            sensorJson.Value = JsonSerializer.Serialize(entry with { Value = null, ObservedAt = null }, Json);
            sensorOk.Value = entry.Value.HasValue ? sourceTime ?? epoch : DBNull.Value;
            sample.ExecuteNonQuery();
            sensor.ExecuteNonQuery();
            validityChanges.Add((entry.Id, entry.Value.HasValue, sourceTime));
        }
        transaction.Commit();
        foreach (var (id, available, sourceTime) in validityChanges)
        {
            if (available) unavailable.Remove(id); else unavailable.Add(id);
            if (available && sourceTime.HasValue) storedSourceSamples[id] = sourceTime.Value;
            else storedSourceSamples.Remove(id);
        }
    }
    public Dictionary<string,long> LastSuccess()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,last_ok FROM sensors WHERE last_ok IS NOT NULL";
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string,long>();
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetInt64(1));
        return result;
    }
    public Reading[] RecordedSensors()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT metadata FROM sensors
            WHERE EXISTS(SELECT 1 FROM samples WHERE samples.id=sensors.id)
               OR EXISTS(SELECT 1 FROM minutes WHERE minutes.id=sensors.id)
            ORDER BY id
            """;
        using var reader = cmd.ExecuteReader();
        var result = new List<Reading>();
        while (reader.Read())
            if (JsonSerializer.Deserialize<Reading>(reader.GetString(0), Json) is { } sensor) result.Add(sensor);
        return result.ToArray();
    }
    public void Alert(Alert alert)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO events VALUES($id,$t,$end,$data) ON CONFLICT(id) DO UPDATE SET ended=excluded.ended,payload=excluded.payload";
        cmd.Parameters.AddWithValue("$id", alert.Key);
        cmd.Parameters.AddWithValue("$t", alert.Started);
        cmd.Parameters.AddWithValue("$end", (object?)alert.Ended ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(alert, Json));
        cmd.ExecuteNonQuery();
    }
    public Alert[] Alerts(int limit = 250, bool unfinished = false)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = unfinished ? "SELECT payload FROM events WHERE ended IS NULL" :
            "SELECT payload FROM events ORDER BY t DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var results = new List<Alert>();
        while (reader.Read()) results.Add(JsonSerializer.Deserialize<Alert>(reader.GetString(0), Json)!);
        return results.ToArray();
    }
    public bool Maintain(Options options)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        var now = DateTimeOffset.UtcNow;
        var rawCutoff = now.AddDays(-options.RawDays).ToUnixTimeMilliseconds() / 60000 * 60000;
        cmd.CommandText = "SELECT MIN(t) FROM samples WHERE t<$cutoff";
        cmd.Parameters.AddWithValue("$cutoff", rawCutoff);
        var oldest = cmd.ExecuteScalar() as long?;
        var boundary = oldest.HasValue ? Math.Min(rawCutoff, oldest.Value / 60000 * 60000 + 6 * 3600000L) : rawCutoff;
        cmd.Parameters.Clear();
        cmd.CommandText = """
            INSERT INTO minutes
                SELECT id,t/60000*60000,MIN(v),MAX(v),SUM(v),COUNT(v) FROM samples
                WHERE t >= $old AND t < $raw GROUP BY id,t/60000
                ON CONFLICT(id,t) DO UPDATE SET
                    lo=CASE WHEN minutes.n=0 THEN excluded.lo WHEN excluded.n=0 THEN minutes.lo ELSE MIN(minutes.lo,excluded.lo) END,
                    hi=CASE WHEN minutes.n=0 THEN excluded.hi WHEN excluded.n=0 THEN minutes.hi ELSE MAX(minutes.hi,excluded.hi) END,
                    total=CASE WHEN minutes.n+excluded.n=0 THEN NULL ELSE COALESCE(minutes.total,0)+COALESCE(excluded.total,0) END,
                    n=minutes.n+excluded.n;
            DELETE FROM samples WHERE t<$raw;
            DELETE FROM minutes WHERE t<$old;
            DELETE FROM events WHERE ended IS NOT NULL AND ended<$events;
            """;
        cmd.Parameters.AddWithValue("$raw", boundary);
        cmd.Parameters.AddWithValue("$old", now.AddDays(-options.AggregateDays).ToUnixTimeMilliseconds() / 60000 * 60000);
        cmd.Parameters.AddWithValue("$events", now.AddDays(-options.AlertDays).ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
        tx.Commit();
        return boundary == rawCutoff;
    }
    public IEnumerable<HistoryPoint> History(string id, long from, long to, bool export)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        var step = Math.Max(1, (to - from) / 950);
        const string points = """
            SELECT t,t AS slot,v AS lo,v AS hi,v AS total,CASE WHEN v IS NULL THEN 0 ELSE 1 END AS n
                FROM samples WHERE id=$id AND t BETWEEN $from AND $to
            UNION ALL
            SELECT t,t,lo,hi,total,n FROM minutes WHERE id=$id AND t BETWEEN $from AND $to
            """;
        cmd.CommandText = export ? $"SELECT t,lo,hi,total,n FROM ({points}) ORDER BY t" : $"""
            SELECT MIN(t),MIN(lo),MAX(hi),SUM(total),SUM(n) FROM ({points}) GROUP BY (slot-$from)/$step ORDER BY MIN(t)
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$from", from);
        cmd.Parameters.AddWithValue("$to", to);
        cmd.Parameters.AddWithValue("$step", step);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var count = reader.GetInt64(4);
            yield return new(reader.GetInt64(0), count > 0 ? reader.GetDouble(1) : null,
                count > 0 ? reader.GetDouble(2) : null, count > 0 ? reader.GetDouble(3) / count : null,
                count, count > 0 ? "available" : "unavailable");
        }
    }

    public HistorySummary Summary(string id, long from, long to)
    {
        using var db = Open();
        using var cmd = SummaryCommand(db, id);
        return ReadSummary(cmd, from, to);
    }

    public DailySummary[] ByDay(string id, long from, long to, TimeZoneInfo zone)
    {
        DateTime Start(long timestamp) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(timestamp), zone).Date;
        var first = Start(from);
        var last = Start(to);
        if ((last - first).Days >= 31) throw new ArgumentOutOfRangeException(nameof(to), "每日统计最多查询 31 个日历日");

        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var cmd = SummaryCommand(db, id);
        cmd.Transaction = transaction;
        var result = new List<DailySummary>();
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            long Boundary(DateTime midnight)
            {
                while (zone.IsInvalidTime(midnight)) midnight = midnight.AddMinutes(1);
                var offset = zone.IsAmbiguousTime(midnight) ? zone.GetAmbiguousTimeOffsets(midnight).Max() : zone.GetUtcOffset(midnight);
                return new DateTimeOffset(midnight, offset).ToUnixTimeMilliseconds();
            }
            var begin = Math.Max(from, Boundary(day));
            var end = Math.Min(to, Boundary(day.AddDays(1)) - 1);
            result.Add(new(DateOnly.FromDateTime(day), ReadSummary(cmd, begin, end)));
        }
        return result.ToArray();
    }

    static SqliteCommand SummaryCommand(SqliteConnection db, string id)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT MIN(lo),MAX(hi),SUM(total),SUM(n) FROM (
            SELECT MIN(v) lo,MAX(v) hi,SUM(v) total,COUNT(v) n FROM samples WHERE id=$id AND t BETWEEN $from AND $to
            UNION ALL
            SELECT MIN(lo),MAX(hi),SUM(total),SUM(n) FROM minutes WHERE id=$id AND t BETWEEN $from AND $to)
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.Add("$from", SqliteType.Integer);
        cmd.Parameters.Add("$to", SqliteType.Integer);
        return cmd;
    }
    static HistorySummary ReadSummary(SqliteCommand cmd, long from, long to)
    {
        cmd.Parameters["$from"].Value = from;
        cmd.Parameters["$to"].Value = to;
        using var reader = cmd.ExecuteReader();
        reader.Read();
        var n = reader.GetInt64(3);
        return n > 0 ? new(reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2) / n, n) : new(null, null, null, n);
    }
}

