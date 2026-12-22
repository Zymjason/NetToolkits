using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NetToolkits.Services;

public enum PayloadKind
{
    RiskReport,
    NodeObservation,
}

/// <summary>GitHub OAuth device flow: the user authorises in the browser, no secret is stored here.</summary>
public sealed class GitHubDeviceFlow
{
    // Public client IDs are safe to ship; users can override with their own app.
    private const string DefaultClientId = "Iv1.nettoolkits0000000";
    private const string Scope = "public_repo";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly string _clientId;

    public GitHubDeviceFlow(string? clientId = null) => _clientId = string.IsNullOrWhiteSpace(clientId) ? DefaultClientId : clientId;

    public sealed record DeviceCodeInfo(string DeviceCode, string UserCode, string VerificationUri, int Interval, int ExpiresIn);

    public async Task<DeviceCodeInfo> StartAsync(CancellationToken token)
    {
        var body = new Dictionary<string, string> { ["client_id"] = _clientId, ["scope"] = Scope };
        using var content = new FormUrlEncodedContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        using var response = await _http.PostAsync("https://github.com/login/device/code", content, token);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(token);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return new DeviceCodeInfo(
            root.GetProperty("device_code").GetString() ?? string.Empty,
            root.GetProperty("user_code").GetString() ?? string.Empty,
            root.GetProperty("verification_uri").GetString() ?? "https://github.com/login/device",
            root.TryGetProperty("interval", out var interval) ? interval.GetInt32() : 5,
            root.TryGetProperty("expires_in", out var expires) ? expires.GetInt32() : 900);
    }

    /// <summary>Polls until the user authorises; returns the access token.</summary>
    public async Task<string> PollAsync(DeviceCodeInfo code, CancellationToken token)
    {
        int interval = Math.Max(5, code.Interval);
        var deadline = DateTime.UtcNow.AddSeconds(code.ExpiresIn);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), token);
            var body = new Dictionary<string, string>
            {
                ["client_id"] = _clientId,
                ["device_code"] = code.DeviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            };
            using var content = new FormUrlEncodedContent(body);
            using var response = await _http.PostAsync("https://github.com/login/oauth/access_token", content, token);
            var json = await response.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("access_token", out var accessToken))
            {
                return accessToken.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("error", out var error))
            {
                string value = error.GetString() ?? string.Empty;
                if (value == "authorization_pending") continue;
                if (value == "slow_down") { interval += 5; continue; }
                throw new InvalidOperationException("授权失败：" + value);
            }
        }
        throw new TimeoutException("授权超时，请重新开始。");
    }
}

/// <summary>
/// Creates review-gated pull-style submissions in the data repository: every report becomes an
/// Issue tagged "pending-review". Only an owner-applied "approved" label lets CI merge it.
/// </summary>
public sealed class ReportSubmitter
{
    public const string DataOwner = "Zymjason";
    public const string DataRepo = "NetToolkits-data";
    private const string TokenEntry = "nettoolkits-github-token";

    private readonly string _storePath;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public ReportSubmitter(string dataDir)
    {
        _storePath = System.IO.Path.Combine(dataDir, "github-token.bin");
    }

    public bool HasToken => System.IO.File.Exists(_storePath);
    public string? Nickname { get; set; }

    public void SaveToken(string token)
    {
        try
        {
            byte[] raw = Encoding.UTF8.GetBytes(token);
            byte[] protectedBytes = ProtectedData.Protect(raw, Encoding.UTF8.GetBytes(TokenEntry), DataProtectionScope.CurrentUser);
            CryptographicOperations.ZeroMemory(raw);
            System.IO.File.WriteAllBytes(_storePath, protectedBytes);
        }
        catch
        {
            // Failure to persist only means the user has to authorise again.
        }
    }

    public string LoadToken()
    {
        try
        {
            byte[] protectedBytes = System.IO.File.ReadAllBytes(_storePath);
            byte[] raw = ProtectedData.Unprotect(protectedBytes, Encoding.UTF8.GetBytes(TokenEntry), DataProtectionScope.CurrentUser);
            string token = Encoding.UTF8.GetString(raw);
            CryptographicOperations.ZeroMemory(raw);
            return token;
        }
        catch
        {
            return string.Empty;
        }
    }

    public void SignOut()
    {
        try { System.IO.File.Delete(_storePath); } catch { }
    }

    public async Task<(bool ok, string message, string? url)> SubmitAsync(string token, string title, string body,
        IEnumerable<string> labels, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.github.com/repos/{DataOwner}/{DataRepo}/issues");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("NetToolkits/0.1");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        var payload = JsonSerializer.Serialize(new
        {
            title,
            body,
            labels = labels.ToArray(),
        });
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, cancellationToken);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return (false, $"提交失败（HTTP {(int)response.StatusCode}）：{Truncate(text)}", null);
        }
        using var doc = JsonDocument.Parse(text);
        string? url = doc.RootElement.TryGetProperty("html_url", out var html) ? html.GetString() : null;
        return (true, "已提交，等待仓库所有者审核。", url);
    }

    /// <summary>Renders the issue body: human summary + machine-readable JSON block.</summary>
    public static string BuildIssueBody(PayloadKind kind, object payload, string nickname, string? city)
    {
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        var sb = new StringBuilder();
        sb.AppendLine("<!-- nettoolkits-report -->");
        sb.AppendLine($"- 类型：{(kind == PayloadKind.NodeObservation ? "NetNoder 可用性观测" : "NetMoniter 风险报告")}");
        sb.AppendLine($"- 提交者：{nickname}");
        if (!string.IsNullOrWhiteSpace(city)) sb.AppendLine($"- 城市（可选）：{city}");
        sb.AppendLine($"- 提交时间：{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine("- 声明：本人确认以下内容不含个人隐私信息，可用于公开数据集统计。");
        sb.AppendLine();
        sb.AppendLine("```json");
        sb.AppendLine(json);
        sb.AppendLine("```");
        return sb.ToString();
    }

    private static string Truncate(string value) => value.Length > 300 ? value[..300] + "…" : value;
}
