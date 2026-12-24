using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetToolkits.Services.NetCapture;

/// <summary>One captured exchange in a form that survives a round-trip through disk.</summary>
public sealed class CaptureRecordEntry
{
    public DateTime Time { get; set; } = DateTime.Now;
    public string Method { get; set; } = "";
    public string Host { get; set; } = "";
    public string Path { get; set; } = "";
    public int Status { get; set; }
    public string RequestHeaders { get; set; } = "";
    public string ResponseHeaders { get; set; } = "";
    public string RequestBody { get; set; } = "";
    public string ResponseBody { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string TlsInfo { get; set; } = "";
    public int RequestLength { get; set; }
    public int ResponseLength { get; set; }

    public static CaptureRecordEntry From(HttpExchange exchange) => new()
    {
        Time = exchange.Time,
        Method = exchange.Method,
        Host = exchange.Host,
        Path = exchange.Path,
        Status = exchange.Status,
        RequestHeaders = exchange.RequestHeaders,
        ResponseHeaders = exchange.ResponseHeaders,
        RequestBody = exchange.RequestBody,
        ResponseBody = exchange.ResponseBody,
        ContentType = exchange.ContentType,
        TlsInfo = exchange.TlsInfo,
        RequestLength = exchange.RequestLength,
        ResponseLength = exchange.ResponseLength,
    };

    public HttpExchange ToExchange() => new()
    {
        Time = Time,
        Method = Method,
        Host = Host,
        Path = Path,
        Status = Status,
        RequestHeaders = RequestHeaders,
        ResponseHeaders = ResponseHeaders,
        RequestBody = RequestBody,
        ResponseBody = ResponseBody,
        ContentType = ContentType,
        TlsInfo = TlsInfo,
        RequestLength = RequestLength,
        ResponseLength = ResponseLength,
    };
}

/// <summary>The <c>.ntkcap</c> file: an ordinary JSON document so it can also be inspected by hand.</summary>
public sealed class CaptureRecordFile
{
    public string Format { get; set; } = "nettoolkits-capture";
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string AppVersion { get; set; } = "";
    public List<CaptureRecordEntry> Entries { get; set; } = new();
}

/// <summary>
/// Records decrypted exchanges to disk, so a session can be kept, reviewed later, or replayed in the
/// capture page. Two shapes are supported: a full <c>.ntkcap</c> file written on demand, and an
/// append-only JSONL session log used when "自动记录" is on (crash safe, one exchange per line).
/// </summary>
public static class CaptureStore
{
    public const string FileExtension = ".ntkcap";
    public const string FileFilter = "NetToolkits 记录 (*.ntkcap)|*.ntkcap|JSON (*.json)|*.json|所有文件 (*.*)|*.*";

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions LineOptions = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    public static string SessionsDirectory(string dataRoot)
    {
        string dir = Path.Combine(dataRoot, "capture", "sessions");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Appends one exchange to <c>sessions/yyyy-MM-dd.jsonl</c>; returns the file path.</summary>
    public static string AppendSessionLine(string dataRoot, HttpExchange exchange)
    {
        string dir = SessionsDirectory(dataRoot);
        string path = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl");
        string line = JsonSerializer.Serialize(CaptureRecordEntry.From(exchange), LineOptions);
        File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
        return path;
    }

    public static void Save(string path, IEnumerable<HttpExchange> exchanges, string appVersion)
    {
        var file = new CaptureRecordFile
        {
            CreatedAt = DateTime.Now,
            AppVersion = appVersion,
            Entries = exchanges.Select(CaptureRecordEntry.From).ToList(),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(file, FileOptions), new UTF8Encoding(false));
    }

    /// <summary>Loads a .ntkcap file (or a JSONL session log) and returns the exchanges in time order.</summary>
    public static List<HttpExchange> Load(string path, out string summary)
    {
        string text = File.ReadAllText(path);
        summary = string.Empty;
        var loaded = new List<CaptureRecordEntry>();

        if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string line in text.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<CaptureRecordEntry>(trimmed);
                    if (entry != null) loaded.Add(entry);
                }
                catch
                {
                    // A truncated last line after a crash is expected; skip it and keep the rest.
                }
            }
            summary = $"{Path.GetFileName(path)} · {loaded.Count} 条（会话日志）";
        }
        else
        {
            var file = JsonSerializer.Deserialize<CaptureRecordFile>(text, ReadOptions);
            if (file == null || file.Format != "nettoolkits-capture")
                throw new InvalidDataException("不是 NetToolkits 抓包记录文件");
            loaded = file.Entries;
            summary = $"{Path.GetFileName(path)} · {loaded.Count} 条 · 记录于 {file.CreatedAt:yyyy-MM-dd HH:mm}" +
                      (string.IsNullOrEmpty(file.AppVersion) ? "" : " · " + file.AppVersion);
        }

        return loaded.OrderBy(e => e.Time).Select(e => e.ToExchange()).ToList();
    }
}
