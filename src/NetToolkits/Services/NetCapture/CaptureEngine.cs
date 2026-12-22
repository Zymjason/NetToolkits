using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NetToolkits.Modules.NetMoniter.Native;

namespace NetToolkits.Services.NetCapture;

/// <summary>
/// Collects network session metadata (five-tuple → process) without capturing payloads.
/// Uses the TCP/UDP owner tables, which work for the current user without administrator rights;
/// a full raw-socket capture is intentionally not implemented because it would need driver-level
/// access and would store packet contents on disk.
/// </summary>
public sealed class CaptureEngine : IDisposable
{
    private readonly ConcurrentDictionary<string, CaptureSession> _sessions = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;

    public bool Running => _worker != null;
    public event EventHandler<IReadOnlyList<CaptureSession>>? Updated;

    public IReadOnlyList<CaptureSession> Sessions =>
        _sessions.Values.OrderByDescending(s => s.Time).Take(800).ToList();

    public void Start()
    {
        if (_worker != null) return;
        _cts = new CancellationTokenSource();
        _worker = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var endpoints = IpHelper.GetTcpConnections(); // (pid, state, localPort, remotePort, remoteAddress)
                var seen = new HashSet<string>();
                foreach (var (pid, state, localPort, remotePort, remoteAddress) in endpoints)
                {
                    if (remotePort <= 0) continue; // listeners are noise here
                    if (state.Equals("LISTEN", StringComparison.OrdinalIgnoreCase)) continue;
                    string key = pid + "|" + localPort + "|" + remoteAddress + "|" + remotePort;
                    seen.Add(key);
                    if (_sessions.ContainsKey(key)) continue;

                    var identity = AppIdentityResolver.Instance.Resolve(pid);
                    if (!System.Net.IPAddress.TryParse(remoteAddress, out var remote)) continue;
                    if (System.Net.IPAddress.IsLoopback(remote)) continue;
                    _sessions[key] = new CaptureSession
                    {
                        Pid = pid,
                        Process = identity.DisplayName,
                        Protocol = "TCP",
                        RemoteHost = remote.ToString(),
                        RemotePort = remotePort,
                        LocalPort = localPort,
                        State = state,
                    };
                    if (_sessions.Count > 2000)
                    {
                        foreach (var stale in _sessions.Values.OrderBy(s => s.Time).Take(400).ToList())
                        {
                            _sessions.TryRemove(stale.Pid + "|" + stale.LocalPort + "|" + stale.RemoteHost + "|" + stale.RemotePort, out _);
                        }
                    }
                }
                Updated?.Invoke(this, Sessions);
            }
            catch
            {
                // The owner tables can fail transiently while sockets churn.
            }
            await Task.Delay(1500, token);
        }
    }

    public void Clear() => _sessions.Clear();

    public void Dispose()
    {
        _cts?.Cancel();
        _worker = null;
        _cts?.Dispose();
        _cts = null;
    }
}
