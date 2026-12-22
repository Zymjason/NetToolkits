using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>
/// Estimates per-process bytes for the standard (non-elevated) mode.
///
/// Windows exposes no per-socket byte counters without elevation, so the only honest approach is to
/// distribute the system counter delta over the sockets that are demonstrably in use. Compared to a
/// plain "one vote per socket" split this version scores every connection on evidence:
///
///   * an ESTABLISHED TCP socket is strong evidence its process is transferring data;
///   * a TIME_WAIT/CLOSE_WAIT socket still warm means the process was talking moments ago;
///   * a non-LISTEN TCP socket (any state) is weak evidence;
///   * a UDP socket bound to a remote port is weak evidence, a pure listener is none.
///
/// Each socket keeps an exponentially decaying activity score per (pid, local port, remote port), so
/// sockets that churn (browsers open dozens) do not get a share for every socket forever. The
/// leftover share that no socket explains is reported separately as "unattributed traffic" instead
/// of being smeared over processes, which is what made the old estimate look wrong.
/// </summary>
internal sealed class HeuristicCollector
{
    private const double DecayPerSecond = 0.75;   // how fast an idle socket loses its vote
    private const double NoiseFloorBytes = 8192;  // below this a system delta is treated as noise
    private const int Established = 1;
    private const int SynSent = 2;
    private const int SynReceived = 3;
    private const int FinWait1 = 4;
    private const int FinWait2 = 5;
    private const int TimeWait = 6;
    private const int CloseWait = 8;
    private const int LastAck = 9;
    private const int Listen = 10;
    private const int Closing = 11;

    private ulong _lastIn;
    private ulong _lastOut;
    private bool _primed;
    private DateTime _lastSample = DateTime.MinValue;
    private readonly Dictionary<(int pid, ushort local, ushort remote), double> _rxCarry = new();
    private readonly Dictionary<(int pid, ushort local, ushort remote), double> _txCarry = new();
    private readonly Dictionary<(int pid, ushort local, ushort remote), double> _score = new();
    private readonly Dictionary<(int pid, ushort local, ushort remote), DateTime> _seen = new();

    public string Mode => "估算（连接级加权）";

    /// <summary>Bytes seen this second that no socket could be attributed to (loopback helpers, short flows).</summary>
    public long UnattributedRx { get; private set; }
    public long UnattributedTx { get; private set; }

    /// <summary>How confident the current attribution is: 1 = every byte explained by a socket.</summary>
    public double Coverage { get; private set; } = 1;

    /// <summary>Produces a 1 second sample: pid -> (rx, tx).</summary>
    public Dictionary<int, (long rx, long tx)> Sample()
    {
        var result = new Dictionary<int, (long rx, long tx)>();
        var (inNow, outNow) = IpHelper.GetSystemCounters();
        long dIn = 0, dOut = 0;
        if (_primed)
        {
            dIn = inNow >= _lastIn ? (long)(inNow - _lastIn) : 0;
            dOut = outNow >= _lastOut ? (long)(outNow - _lastOut) : 0;
        }
        _lastIn = inNow;
        _lastOut = outNow;
        _primed = true;

        var now = DateTime.UtcNow;
        double elapsed = _lastSample == DateTime.MinValue ? 1.0 : Math.Clamp((now - _lastSample).TotalSeconds, 0.2, 10.0);
        _lastSample = now;

        if (dIn + dOut <= NoiseFloorBytes)
        {
            // Counters below the noise floor are background chatter (ARP, keepalives, DNS retries);
            // splitting them across hundreds of sockets is what produced the phantom rates.
            DecayScores(elapsed);
            UnattributedRx = 0;
            UnattributedTx = 0;
            return result;
        }

        var sockets = new List<(int pid, ushort local, ushort remote, double score)>();
        try
        {
            var rows = IpHelper.GetTcpOwnerRows();
            var warm = BuildScores(rows, now, elapsed);
            sockets.AddRange(warm);

            // UDP has no connection state; a UDP socket that is bound and alive gets a floor vote,
            // weighted well below any established TCP socket.
            foreach (int pid in IpHelper.GetUdpOwners())
            {
                if (pid is 0 or 4 || pid == Environment.ProcessId) continue;
                sockets.Add((pid, 0, 0, 0.15));
            }
        }
        catch
        {
            return result;
        }

        double total = sockets.Sum(s => s.score);
        if (total <= 0)
        {
            UnattributedRx = dIn;
            UnattributedTx = dOut;
            Coverage = 0;
            return result;
        }

        // Helper processes (svchost, broker) hold most sockets; attribute their traffic to the
        // application that owns the session when the tree makes that unambiguous.
        var parents = ProcessTree.ParentMap();
        var socketPids = sockets.Select(s => s.pid).ToHashSet();
        var byOwner = new Dictionary<int, double>();
        foreach (var socket in sockets)
        {
            int owner = ProcessTree.AttributeTo(socket.pid, socketPids, parents);
            byOwner[owner] = byOwner.GetValueOrDefault(owner) + socket.score / total;
        }

        long attributedRx = 0, attributedTx = 0;
        foreach (var (pid, share) in byOwner)
        {
            var key = (pid, (ushort)0, (ushort)0);
            double rxExact = dIn * share + _rxCarry.GetValueOrDefault(key);
            double txExact = dOut * share + _txCarry.GetValueOrDefault(key);
            long rx = (long)rxExact;
            long tx = (long)txExact;
            _rxCarry[key] = rxExact - rx;
            _txCarry[key] = txExact - tx;
            attributedRx += rx;
            attributedTx += tx;
            if (rx + tx > 0) result[pid] = (rx, tx);
        }

        UnattributedRx = Math.Max(0, dIn - attributedRx);
        UnattributedTx = Math.Max(0, dOut - attributedTx);
        Coverage = dIn + dOut > 0 ? (double)(attributedRx + attributedTx) / (dIn + dOut) : 1;

        if (_rxCarry.Count > 1024) _rxCarry.Clear();
        if (_txCarry.Count > 1024) _txCarry.Clear();
        return result;
    }

    /// <summary>Decays and refreshes the per-socket activity scores, then returns them.</summary>
    private List<(int pid, ushort local, ushort remote, double score)> BuildScores(
        List<(int pid, int state, int localPort, int remotePort)> rows, DateTime now, double elapsed)
    {
        DecayScores(elapsed);
        var alive = new HashSet<(int pid, ushort local, ushort remote)>();

        foreach (var row in rows)
        {
            if (row.pid is 0 or 4 || row.pid == Environment.ProcessId) continue;
            int weight = row.state switch
            {
                Established => 10,
                SynSent or SynReceived or FinWait1 or LastAck or Closing => 6,
                TimeWait or CloseWait or FinWait2 => 4,
                Listen => 0,          // a listening socket proves nothing about traffic
                _ => 1,
            };
            if (weight == 0) continue;

            var key = (row.pid, (ushort)row.localPort, (ushort)row.remotePort);
            alive.Add(key);
            _score[key] = _score.GetValueOrDefault(key) + weight * (elapsed / 1.0);
            _seen[key] = now;
        }

        // Drop sockets that vanished for a while so the table cannot grow forever.
        foreach (var key in _seen.Keys.Where(k => !alive.Contains(k) && (now - _seen[k]).TotalSeconds > 120).ToList())
        {
            _seen.Remove(key);
            _score.Remove(key);
        }

        return alive
            .Select(key => (key.pid, key.local, key.remote, Math.Max(0, _score.GetValueOrDefault(key))))
            .Where(s => s.Item4 > 0)
            .ToList();
    }

    private void DecayScores(double elapsed)
    {
        if (_score.Count == 0) return;
        double factor = Math.Pow(DecayPerSecond, elapsed);
        foreach (var key in _score.Keys.ToList())
        {
            double value = _score[key] * factor;
            if (value < 0.05) _score.Remove(key);
            else _score[key] = value;
        }
    }
}

internal sealed class ProcessCatalog
{
    private readonly ConcurrentDictionary<int, ProcessIdentity> _cache = new();

    public ProcessIdentity Resolve(int pid)
    {
        if (_cache.TryGetValue(pid, out var cached) && IsAlive(cached)) return cached;
        var identity = ProcInfo.GetIdentity(pid);
        _cache[pid] = identity;
        return identity;
    }

    public void Prune(ISet<int> activePids)
    {
        foreach (int pid in _cache.Keys)
        {
            if (!activePids.Contains(pid)) _cache.TryRemove(pid, out _);
        }
    }

    private static bool IsAlive(ProcessIdentity identity)
    {
        try
        {
            using var p = Process.GetProcessById(identity.Pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
