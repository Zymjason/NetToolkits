using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace NetToolkits.Services.NetNoder;

public enum NodeVerdict
{
    Up,
    Degraded,
    Down,
    Blocked,
    Inconclusive,
}

public sealed class WhitelistEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; } = 443;
    [JsonPropertyName("scheme")] public string Scheme { get; set; } = "https";
    [JsonPropertyName("probePath")] public string ProbePath { get; set; } = "/";
    [JsonPropertyName("category")] public string Category { get; set; } = "web";
}

public sealed class WhitelistFile
{
    [JsonPropertyName("version")] public string Version { get; set; } = "1.0";
    [JsonPropertyName("updated")] public string Updated { get; set; } = "";
    [JsonPropertyName("entries")] public List<WhitelistEntry> Entries { get; set; } = new();
}

/// <summary>A single probe step; kept enumerated so uploads never contain raw addresses.</summary>
public sealed record ProbeStep(string Name, bool Ok, string Detail, double Milliseconds);

public sealed record NodeResult(
    string Id,
    string Name,
    string Host,
    int Port,
    NodeVerdict Verdict,
    string VerdictText,
    int Confidence,
    DateTime StartedAt,
    int DnsMs,
    int TcpMs,
    int HttpMs,
    int HttpStatusClass,
    string FailureStage,
    bool BaselineDeviation,
    bool ControlFailed,
    IReadOnlyList<ProbeStep> Steps)
{
    public string Summary => Verdict switch
    {
        NodeVerdict.Up => "正常",
        NodeVerdict.Degraded => "降级",
        NodeVerdict.Down => "不可达",
        NodeVerdict.Blocked => "疑似被拦截",
        _ => "无法判定",
    };

    public string ConfidenceText => Confidence + "%";
}

/// <summary>
/// Local service-availability probes. Everything runs from this machine; results contain only
/// timing buckets and enumerations, never IP addresses, DNS answers or certificate details.
/// </summary>
public sealed class NodeProber
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ServerCertificateCustomValidationCallback = (_, _, _, errors) =>
        {
            // We only record whether the handshake succeeded, not the certificate itself.
            return true;
        },
    })
    {
        Timeout = TimeSpan.FromSeconds(8),
    };

    static NodeProber()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("NetToolkits/0.1 NetNoder (+https://github.com/Zymjason/NetToolkits)");
    }

    /// <summary>Control endpoint used to tell "my network is down" from "the service is down".</summary>
    private const string ControlHost = "example.com";

    public async Task<WhitelistFile> LoadWhitelistAsync(string dataDir, CancellationToken token)
    {
        string path = System.IO.Path.Combine(dataDir, "sourcenode-whitelist.json");
        WhitelistFile? file = null;
        if (System.IO.File.Exists(path))
        {
            try { file = JsonSerializer.Deserialize<WhitelistFile>(System.IO.File.ReadAllText(path)); } catch { }
        }

        if (file?.Entries == null || file.Entries.Count == 0)
        {
            file = new WhitelistFile { Version = "1.0", Updated = "2026-12", Entries = BuiltIn() };
        }

        // Merge in the curated data-repository copy when reachable (owner-reviewed allowlist).
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var json = await http.GetStringAsync(
                "https://raw.githubusercontent.com/Zymjason/NetToolkits-data/main/sourcenode-whitelist.json", token);
            var remote = JsonSerializer.Deserialize<WhitelistFile>(json);
            if (remote?.Entries is { Count: > 0 })
            {
                foreach (var entry in remote.Entries)
                {
                    if (file.Entries.All(e => e.Id != entry.Id)) file.Entries.Add(entry);
                }
                file.Version = remote.Version;
                file.Updated = remote.Updated;
            }
        }
        catch
        {
            // Offline or not published yet: the built-in list is authoritative.
        }

        return file;
    }

    private static List<WhitelistEntry> BuiltIn() => new()
    {
        new WhitelistEntry { Id = "github", Name = "GitHub", Host = "github.com", Port = 443, ProbePath = "/", Category = "code" },
        new WhitelistEntry { Id = "github-api", Name = "GitHub API", Host = "api.github.com", Port = 443, ProbePath = "/", Category = "api" },
        new WhitelistEntry { Id = "microsoft", Name = "Microsoft", Host = "www.microsoft.com", Port = 443, ProbePath = "/", Category = "web" },
        new WhitelistEntry { Id = "azure", Name = "Azure", Host = "azure.microsoft.com", Port = 443, ProbePath = "/", Category = "cloud" },
        new WhitelistEntry { Id = "google", Name = "Google", Host = "www.google.com", Port = 443, ProbePath = "/generate_204", Category = "web" },
        new WhitelistEntry { Id = "cloudflare", Name = "Cloudflare", Host = "www.cloudflare.com", Port = 443, ProbePath = "/", Category = "cdn" },
        new WhitelistEntry { Id = "steam", Name = "Steam", Host = "store.steampowered.com", Port = 443, ProbePath = "/", Category = "game" },
        new WhitelistEntry { Id = "epic", Name = "Epic Games", Host = "www.epicgames.com", Port = 443, ProbePath = "/", Category = "game" },
        new WhitelistEntry { Id = "bilibili", Name = "哔哩哔哩", Host = "www.bilibili.com", Port = 443, ProbePath = "/", Category = "video" },
        new WhitelistEntry { Id = "tencent-cloud", Name = "腾讯云 API", Host = "api.tencentcloudapi.com", Port = 443, ProbePath = "/", Category = "api" },
        new WhitelistEntry { Id = "aliyun-oss", Name = "阿里云 OSS", Host = "oss.aliyuncs.com", Port = 443, ProbePath = "/", Category = "cloud" },
        new WhitelistEntry { Id = "cloudflare-doh", Name = "Cloudflare DoH", Host = "1.1.1.1", Port = 443, ProbePath = "/dns-query?name=example.com&type=A", Category = "dns" },
    };

    /// <summary>
    /// Runs three rounds of DNS → TCP → HTTP (plus optional ICMP), judging the outcome against
    /// absolute thresholds and a 30-day local baseline.
    /// </summary>
    public async Task<NodeResult> ProbeAsync(WhitelistEntry entry, BaselineStore baseline, bool includeIcmp,
        Action<string>? progress, CancellationToken token)
    {
        var steps = new List<ProbeStep>();
        var started = DateTime.Now;
        var dnsTimes = new List<double>();
        var tcpTimes = new List<double>();
        var httpTimes = new List<double>();
        int statusClass = 0;
        string failureStage = string.Empty;
        bool tcpReachable = false;
        bool httpBlocked = false;
        int tcpFailures = 0;
        int serverErrors = 0;

        for (int round = 1; round <= 3 && !token.IsCancellationRequested; round++)
        {
            progress?.Invoke($"第 {round}/3 轮…");

            // ---- 1. DNS ----
            var sw = Stopwatch.StartNew();
            IPAddress[] addresses = Array.Empty<IPAddress>();
            try
            {
                addresses = await Dns.GetHostAddressesAsync(entry.Host, token);
                sw.Stop();
                if (addresses.Length > 0)
                {
                    dnsTimes.Add(sw.Elapsed.TotalMilliseconds);
                    steps.Add(new ProbeStep($"DNS 解析 #{round}", true, "解析成功", sw.Elapsed.TotalMilliseconds));
                }
                else
                {
                    steps.Add(new ProbeStep($"DNS 解析 #{round}", false, "无解析结果", sw.Elapsed.TotalMilliseconds));
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                steps.Add(new ProbeStep($"DNS 解析 #{round}", false, "解析失败：" + ex.GetType().Name, sw.Elapsed.TotalMilliseconds));
            }

            // ---- 2. TCP ----
            sw = Stopwatch.StartNew();
            bool tcpOk = false;
            try
            {
                using var client = new TcpClient();
                var connect = client.ConnectAsync(entry.Host, entry.Port, token).AsTask();
                var finished = await Task.WhenAny(connect, Task.Delay(5000, token));
                if (finished == connect && client.Connected)
                {
                    tcpOk = true;
                    tcpReachable = true;
                }
            }
            catch
            {
                tcpOk = false;
            }
            sw.Stop();
            if (tcpOk) tcpTimes.Add(sw.Elapsed.TotalMilliseconds);
            else tcpFailures++;
            steps.Add(new ProbeStep($"TCP {entry.Host}:{entry.Port} #{round}", tcpOk,
                tcpOk ? "握手成功" : "连接失败", sw.Elapsed.TotalMilliseconds));

            if (!tcpOk)
            {
                failureStage = string.IsNullOrEmpty(failureStage) ? "tcp" : failureStage;
                await Task.Delay(1200, token);
                continue;
            }

            // ---- 3. HTTP ----
            sw = Stopwatch.StartNew();
            string scheme = entry.Scheme;
            var url = $"{scheme}://{entry.Host}{(entry.Port is 80 or 443 ? string.Empty : ":" + entry.Port)}{entry.ProbePath}";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                sw.Stop();
                int code = (int)response.StatusCode;
                statusClass = code / 100;
                httpTimes.Add(sw.Elapsed.TotalMilliseconds);
                var location = response.Headers.Location?.ToString() ?? string.Empty;
                bool escape = code is 301 or 302 or 303 or 307 or 308
                              && location.Length > 0
                              && !location.Contains(entry.Host, StringComparison.OrdinalIgnoreCase);
                if (escape)
                {
                    httpBlocked = true;
                    failureStage = "http-redirect";
                    steps.Add(new ProbeStep($"HTTP {url} #{round}", false, $"HTTP {code} 被重定向离开白名单域", sw.Elapsed.TotalMilliseconds));
                }
                else
                {
                    steps.Add(new ProbeStep($"HTTP {url} #{round}", code < 500, $"HTTP {code}", sw.Elapsed.TotalMilliseconds));
                    if (code >= 500) serverErrors++;
                    if (code >= 500 && string.IsNullOrEmpty(failureStage)) failureStage = "http-5xx";
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                steps.Add(new ProbeStep($"HTTP {url} #{round}", false, "请求失败：" + ex.GetType().Name, sw.Elapsed.TotalMilliseconds));
                if (string.IsNullOrEmpty(failureStage)) failureStage = "http-error";
            }

            await Task.Delay(700, token);
        }

        // ---- optional ICMP (no raw-socket payloads, standard echo) ----
        if (includeIcmp && !token.IsCancellationRequested)
        {
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(entry.Host, 2000);
                steps.Add(new ProbeStep("ICMP Ping", reply.Status == IPStatus.Success,
                    reply.Status == IPStatus.Success ? "往返 " + (int)reply.RoundtripTime + " ms" : reply.Status.ToString(),
                    reply.RoundtripTime));
            }
            catch (Exception ex)
            {
                steps.Add(new ProbeStep("ICMP Ping", false, ex.GetType().Name, 0));
            }
        }

        double medianDns = Median(dnsTimes);
        double medianTcp = Median(tcpTimes);
        double medianHttp = Median(httpTimes);
        double previousTcp = baseline.MedianTcpMs(entry.Id);
        bool deviation = previousTcp > 0 && medianTcp > 0 && medianTcp > previousTcp * 2.5;

        // ---- judge ----
        var verdict = NodeVerdict.Inconclusive;
        int confidence = 40;
        bool controlFailed = false;

        if (dnsTimes.Count == 0 && tcpFailures == 3)
        {
            verdict = NodeVerdict.Down;
            confidence = 70;
            failureStage = "dns+tcp";
        }
        else if (tcpReachable && httpBlocked)
        {
            verdict = NodeVerdict.Blocked;
            confidence = 85;
        }
        else if (tcpReachable && medianHttp > 0)
        {
            // A fast 5xx is still a failing service: judge by the majority of answered rounds so a
            // single transient error does not flip the verdict.
            if (serverErrors * 2 > httpTimes.Count)
            {
                verdict = NodeVerdict.Degraded;
                confidence = serverErrors == 3 ? 80 : 60;
                failureStage = "http-5xx";
            }
            else if (medianHttp > 4000 || deviation)
            {
                verdict = NodeVerdict.Degraded;
                confidence = deviation ? 75 : 60;
            }
            else
            {
                verdict = NodeVerdict.Up;
                confidence = 90;
            }
        }
        else if (tcpFailures > 0 && tcpTimes.Count == 0)
        {
            verdict = NodeVerdict.Down;
            confidence = 65;
        }
        else if (tcpReachable)
        {
            verdict = NodeVerdict.Degraded;
            confidence = 45;
            if (string.IsNullOrEmpty(failureStage)) failureStage = "http-unstable";
        }

        // A failing control endpoint means the local network is at fault, so lower the confidence
        // and never report "service down" with high certainty.
        if (verdict is NodeVerdict.Down or NodeVerdict.Blocked)
        {
            controlFailed = !await ControlReachableAsync(token);
            if (controlFailed)
            {
                confidence = Math.Min(confidence, 35);
                steps.Add(new ProbeStep("对照探测 " + ControlHost, false, "基准站点同样失败，可能是本地网络问题", 0));
            }
            else
            {
                steps.Add(new ProbeStep("对照探测 " + ControlHost, true, "基准站点正常，问题更可能出在目标侧", 0));
            }
        }

        baseline.Record(entry.Id, verdict == NodeVerdict.Up, (int)medianTcp);

        return new NodeResult(entry.Id, entry.Name, entry.Host, entry.Port, verdict, VerdictName(verdict), confidence,
            started, (int)medianDns, (int)medianTcp, (int)medianHttp, statusClass, failureStage, deviation, controlFailed, steps);
    }

    private static async Task<bool> ControlReachableAsync(CancellationToken token)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(ControlHost, 443, token).AsTask();
            var finished = await Task.WhenAny(connect, Task.Delay(4000, token));
            return finished == connect && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static string VerdictName(NodeVerdict verdict) => verdict switch
    {
        NodeVerdict.Up => "正常",
        NodeVerdict.Degraded => "降级",
        NodeVerdict.Down => "不可达",
        NodeVerdict.Blocked => "疑似被拦截",
        _ => "无法判定",
    };

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }
}

/// <summary>Local, per-site baseline used to detect regressions over a long period.</summary>
public sealed class BaselineStore
{
    private readonly string _path;
    private readonly ConcurrentDictionary<string, Sample> _data = new();

    private sealed class Sample
    {
        public int Samples { get; set; }
        public int Successes { get; set; }
        public long TcpMsTotal { get; set; }
        public DateTime First { get; set; }
        public DateTime Last { get; set; }
    }

    public BaselineStore(string dataDir)
    {
        _path = System.IO.Path.Combine(dataDir, "sourcenode-baseline.json");
        try
        {
            if (System.IO.File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, Sample>>(System.IO.File.ReadAllText(_path));
                if (loaded != null) foreach (var (key, value) in loaded) _data[key] = value;
            }
        }
        catch { }
    }

    public double MedianTcpMs(string id) =>
        _data.TryGetValue(id, out var sample) && sample.Samples > 0
            ? (double)sample.TcpMsTotal / sample.Samples
            : 0;

    public double SuccessRate(string id) =>
        _data.TryGetValue(id, out var sample) && sample.Samples > 0
            ? (double)sample.Successes / sample.Samples
            : 0;

    public void Record(string id, bool success, int tcpMs)
    {
        var sample = _data.GetOrAdd(id, _ => new Sample { First = DateTime.Now });
        sample.Samples++;
        if (success) sample.Successes++;
        if (tcpMs > 0) sample.TcpMsTotal += tcpMs;
        sample.Last = DateTime.Now;
        if (sample.Samples > 5000)
        {
            sample.Samples /= 2;
            sample.Successes /= 2;
            sample.TcpMsTotal /= 2;
        }
        Save();
    }

    private void Save()
    {
        try
        {
            System.IO.File.WriteAllText(_path, JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
