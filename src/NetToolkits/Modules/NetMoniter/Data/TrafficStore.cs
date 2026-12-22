using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace NetToolkits.Modules.NetMoniter.Data;

public sealed record ProcessFlowRow(string ExeName, string ExePath, long Rx, long Tx, int Pid, DateTime StartTime);

public sealed record SessionRow(int Pid, string ExeName, string ExePath, DateTime StartTime, DateTime LastSeen, long Rx, long Tx);

public sealed record DayPoint(DateTime Day, long Rx, long Tx);

/// <summary>Persistence for per-session traffic, aggregates and retention.</summary>
public sealed class TrafficStore
{
    private readonly Database _db;

    public TrafficStore(Database db) => _db = db;

    public static string MonthKey(DateTime t) => t.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public void Add(int pid, string exeName, string exePath, DateTime startTime, long rx, long tx, DateTime now)
    {
        if (rx == 0 && tx == 0) return;
        string key = pid.ToString(CultureInfo.InvariantCulture) + "@" + startTime.ToString("o", CultureInfo.InvariantCulture);
        _db.Execute(@"
INSERT INTO sessions(key, pid, exe_name, exe_path, start_time, last_seen, rx, tx)
VALUES($key, $pid, $exe, $path, $start, $seen, $rx, $tx)
ON CONFLICT(key) DO UPDATE SET rx = rx + excluded.rx, tx = tx + excluded.tx, last_seen = excluded.last_seen;",
            ("$key", key), ("$pid", pid), ("$exe", exeName), ("$path", exePath),
            ("$start", startTime.ToString("o", CultureInfo.InvariantCulture)),
            ("$seen", now.ToString("o", CultureInfo.InvariantCulture)), ("$rx", rx), ("$tx", tx));

        _db.Execute(@"INSERT INTO proc(exe_name, exe_path) VALUES($exe, $path) ON CONFLICT(exe_name, exe_path) DO NOTHING;",
            ("$exe", exeName), ("$path", exePath));

        string month = MonthKey(now);
        _db.Execute(@"INSERT INTO monthly(key, rx, tx) VALUES($k, $rx, $tx)
ON CONFLICT(key) DO UPDATE SET rx = rx + excluded.rx, tx = tx + excluded.tx;",
            ("$k", month), ("$rx", rx), ("$tx", tx));
    }

    public void FlushBatch(IEnumerable<(int pid, string name, string path, DateTime start, long rx, long tx)> rows, DateTime now)
    {
        var list = rows.Where(r => r.rx != 0 || r.tx != 0).ToList();
        if (list.Count == 0) return;
        var (sessions, procs, months) = (0, new Dictionary<(string, string), bool>(), new Dictionary<string, (long rx, long tx)>());
        foreach (var r in list)
        {
            Add(r.pid, r.name, r.path, r.start, r.rx, r.tx, now);
            sessions++;
        }
        _ = procs;
        _ = months;
    }

    public (long rx, long tx) GetTotals()
    {
        long rx = _db.ScalarLong("SELECT COALESCE(SUM(rx),0) FROM sessions");
        long tx = _db.ScalarLong("SELECT COALESCE(SUM(tx),0) FROM sessions");
        return (rx, tx);
    }

    public (long rx, long tx) GetMonthTotals(DateTime month)
    {
        long rx = _db.ScalarLong("SELECT COALESCE(rx,0) FROM monthly WHERE key=$k", ("$k", MonthKey(month)));
        long tx = _db.ScalarLong("SELECT COALESCE(tx,0) FROM monthly WHERE key=$k", ("$k", MonthKey(month)));
        return (rx, tx);
    }

    /// <summary>Aggregates per executable over a half-open time range [from, to).</summary>
    public List<ProcessFlowRow> AggregateProcesses(DateTime from, DateTime to, long limit = 10000)
    {
        return _db.Query(@"SELECT exe_name, exe_path, SUM(rx) AS rx, SUM(tx) AS tx, MAX(pid), MAX(start_time)
FROM sessions WHERE last_seen >= $from AND start_time < $to
GROUP BY exe_name, exe_path ORDER BY (SUM(rx) + SUM(tx)) DESC LIMIT $lim",
            r => new ProcessFlowRow(
                r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3),
                r.IsDBNull(4) ? 0 : r.GetInt32(4),
                DateTime.TryParse(r.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt.ToLocalTime() : DateTime.MinValue),
            ("$from", from.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
            ("$to", to.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
            ("$lim", limit));
    }

    /// <summary>Totals for a local time range, used by the floating window and tray tooltip.</summary>
    public (long Total, long Rx, long Tx, int ProcessCount) QuerySummary(DateTime from, DateTime to)
    {
        var rows = AggregateProcesses(from, to, 100000);
        long rx = 0, tx = 0;
        foreach (var row in rows)
        {
            rx += row.Rx;
            tx += row.Tx;
        }
        return (rx + tx, rx, tx, rows.Count);
    }

    public List<SessionRow> GetSessions(DateTime from, DateTime to, long limit = 5000)
    {
        return _db.Query(@"SELECT pid, exe_name, exe_path, start_time, last_seen, rx, tx FROM sessions
WHERE last_seen >= $from AND start_time < $to ORDER BY (rx + tx) DESC LIMIT $lim",
            r => new SessionRow(
                r.GetInt32(0), r.GetString(1), r.GetString(2),
                ParseTime(r.GetString(3)), ParseTime(r.GetString(4)), r.GetInt64(5), r.GetInt64(6)),
            ("$from", from.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
            ("$to", to.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
            ("$lim", limit));
    }

    /// <summary>Daily totals for the given local day range (exclusive end).</summary>
    public List<DayPoint> GetDaily(DateTime fromDay, DateTime toDayExclusive)
    {
        var rows = _db.Query(@"SELECT start_time, rx, tx FROM sessions WHERE start_time < $to AND last_seen >= $from",
            r => (r.GetString(0), r.GetInt64(1), r.GetInt64(2)),
            ("$from", fromDay.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
            ("$to", toDayExclusive.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)));
        var map = new Dictionary<DateTime, (long rx, long tx)>();
        foreach (var (start, rx, tx) in rows)
        {
            DateTime local = ParseTime(start);
            DateTime day = local.Date;
            if (day < fromDay.Date || day >= toDayExclusive.Date) continue;
            var cur = map.GetValueOrDefault(day);
            map[day] = (cur.rx + rx, cur.tx + tx);
        }
        var result = new List<DayPoint>();
        for (DateTime d = fromDay.Date; d < toDayExclusive.Date; d = d.AddDays(1))
        {
            var v = map.GetValueOrDefault(d);
            result.Add(new DayPoint(d, v.rx, v.tx));
        }
        return result;
    }

    /// <summary>Timeline of (hour bucket) totals used by reports.</summary>
    public List<(DateTime hour, long rx, long tx)> GetHourly(DateTime from, DateTime to)
    {
        var rows = _db.Query(@"SELECT start_time, rx, tx FROM sessions WHERE last_seen >= $from AND start_time < $to",
            r => (r.GetString(0), r.GetInt64(1), r.GetInt64(2)),
            ("$from", from.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
            ("$to", to.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)));
        var map = new Dictionary<DateTime, (long rx, long tx)>();
        foreach (var (start, rx, tx) in rows)
        {
            DateTime local = ParseTime(start);
            DateTime hour = new(local.Year, local.Month, local.Day, local.Hour, 0, 0);
            if (hour < from || hour >= to) hour = from;
            var cur = map.GetValueOrDefault(hour);
            map[hour] = (cur.rx + rx, cur.tx + tx);
        }
        return map.Select(kv => (kv.Key, kv.Value.rx, kv.Value.tx)).OrderBy(x => x.Key).ToList();
    }

    public int PurgeOlderThan(DateTime cutoff)
    {
        long before = _db.ScalarLong("SELECT COUNT(*) FROM sessions");
        _db.Execute("DELETE FROM sessions WHERE last_seen < $c", ("$c", cutoff.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)));
        long after = _db.ScalarLong("SELECT COUNT(*) FROM sessions");
        return (int)(before - after);
    }

    public void ClearAll()
    {
        _db.Execute("DELETE FROM sessions; DELETE FROM monthly; VACUUM;");
    }

    private static DateTime ParseTime(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt.ToLocalTime() : DateTime.Now;
}
