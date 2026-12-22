using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NetToolkits.Services.NetNoder;

namespace NetToolkits.Services;

public sealed class NodeHistoryEntry
{
    public DateTime Time { get; set; }
    public string SiteId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public NodeVerdict Verdict { get; set; }
    public int Confidence { get; set; }
    public int DnsMs { get; set; }
    public int TcpMs { get; set; }
    public int HttpMs { get; set; }
    public string FailureStage { get; set; } = "";
    public string RunId { get; set; } = "";
}

/// <summary>
/// Persists every NetNoder result locally (append-only JSON) so the 观测记录 page survives restarts
/// without duplicating rows for the same run.
/// </summary>
public sealed class NodeHistoryStore
{
    private const int MaxEntries = 20000;
    private readonly string _path;
    private readonly object _gate = new();
    private List<NodeHistoryEntry> _entries;

    public NodeHistoryStore(string root)
    {
        string dir = Path.Combine(root, "noder");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "history.json");
        _entries = Load();
    }

    public IReadOnlyList<NodeHistoryEntry> Entries
    {
        get { lock (_gate) return _entries.ToList(); }
    }

    private List<NodeHistoryEntry> Load()
    {
        try
        {
            if (!File.Exists(_path)) return new List<NodeHistoryEntry>();
            var list = JsonSerializer.Deserialize<List<NodeHistoryEntry>>(File.ReadAllText(_path));
            return list ?? new List<NodeHistoryEntry>();
        }
        catch
        {
            return new List<NodeHistoryEntry>();
        }
    }

    /// <summary>Appends one completed run; entries of the same run id are replaced, not duplicated.</summary>
    public void AppendRun(string runId, IEnumerable<NodeResult> results)
    {
        var items = results.ToList();
        if (items.Count == 0) return;
        lock (_gate)
        {
            _entries.RemoveAll(e => e.RunId == runId);
            foreach (var r in items)
            {
                _entries.Add(new NodeHistoryEntry
                {
                    Time = r.StartedAt,
                    SiteId = r.Id,
                    Name = r.Name,
                    Host = r.Host,
                    Verdict = r.Verdict,
                    Confidence = r.Confidence,
                    DnsMs = r.DnsMs,
                    TcpMs = r.TcpMs,
                    HttpMs = r.HttpMs,
                    FailureStage = r.FailureStage,
                    RunId = runId,
                });
            }
            if (_entries.Count > MaxEntries)
            {
                _entries = _entries.OrderByDescending(e => e.Time).Take(MaxEntries).OrderBy(e => e.Time).ToList();
            }
            SaveLocked();
        }
    }

    /// <summary>Results of the most recent run, oldest-run removal first (deduplicated by run id).</summary>
    public List<NodeResult> LastRunResults()
    {
        lock (_gate)
        {
            if (_entries.Count == 0) return new List<NodeResult>();
            string lastRun = _entries.OrderByDescending(e => e.Time).First().RunId;
            return _entries.Where(e => e.RunId == lastRun)
                .OrderBy(e => e.Name, StringComparer.Ordinal)
                .Select(e => new NodeResult(
                    e.SiteId, e.Name, e.Host, 443, e.Verdict, e.Verdict.ToString(), e.Confidence,
                    e.Time, e.DnsMs, e.TcpMs, e.HttpMs, 0, e.FailureStage, false, false,
                    Array.Empty<ProbeStep>()))
                .ToList();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        try
        {
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // History is a convenience; a failed write must never break probing.
        }
    }
}
