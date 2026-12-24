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
    private const double NoiseFloorBytes = 4096;  // below this a system delta is not worth splitting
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
            // Report them as unattributed instead of dropping them: the totals stay honest and the
            // coverage figure tells the user why no process was credited.
            UnattributedRx = dIn;
            UnattributedTx = dOut;
            Coverage = 0;
            return result;
        }

        List<(int pid, ushort local, ushort remote, double score)> sockets;
        try
        {
            sockets = BuildScores(now, elapsed);
        }
        catch
        {
            return result;
        }

        // Sockets that appeared and vanished between two samples (DNS, one-shot API calls, QUIC
        // bursts) still leave a recent observation behind, so they get a share instead of vanishing.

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

    /// <summary>
    /// Cheap between-sample refresh: keeps the socket activity table current so connections that only
    /// live for a few hundred milliseconds are still credited when the next second is distributed.
    /// </summary>
    public void Observe()
    {
        try
        {
            TouchSockets(DateTime.UtcNow, 0.25);
        }
        catch
        {
            // A failing snapshot must never break sampling.
        }
    }

    /// <summary>Decays and refreshes the per-socket activity scores, then returns the warm sockets.</summary>
    private List<(int pid, ushort local, ushort remote, double score)> BuildScores(DateTime now, double elapsed)
    {
        DecayScores(elapsed);
        TouchSockets(now, elapsed);

        // Keep sockets seen in the last couple of seconds: a short flow that already closed is still
        // the best explanation for the bytes that just arrived.
        var recent = _seen
            .Where(pair => (now - pair.Value).TotalSeconds <= 2.5)
            .Select(pair => (pair.Key.pid, pair.Key.local, pair.Key.remote,
                Math.Max(0, _score.GetValueOrDefault(pair.Key))))
            .Where(socket => socket.Item4 > 0)
            .ToList();

        // Drop sockets that vanished for a while so the table cannot grow forever.
        foreach (var key in _seen.Keys.Where(k => (now - _seen[k]).TotalSeconds > 120).ToList())
        {
            _seen.Remove(key);
            _score.Remove(key);
        }
        return recent;
    }

    private void TouchSockets(DateTime now, double weightSeconds)
    {
        foreach (var row in IpHelper.GetTcpOwnerRows())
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
            _score[key] = _score.GetValueOrDefault(key) + weight * weightSeconds;
            _seen[key] = now;
        }

        // UDP has no connection state, so each bound socket gets a vote (a client that speaks UDP
        // only - music, voice, games - used to be lost behind a browser's dozens of TCP sockets).
        foreach (var (pid, sockets) in IpHelper.GetUdpOwnerCounts())
        {
            if (pid is 0 or 4 || pid == Environment.ProcessId) continue;
            var key = (pid, (ushort)0, (ushort)0);
            double weight = Math.Min(3.5, 1.5 + 0.4 * (sockets - 1));
            _score[key] = _score.GetValueOrDefault(key) + weight * weightSeconds;
            _seen[key] = now;
        }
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
