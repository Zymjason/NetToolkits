using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetToolkits.Services;

public enum RiskCategory
{
    Pcdn,
    Mining,
    Upload,
    Proxy,
    Unknown,
}

public sealed class RiskRule
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("process")] public string[] Process { get; set; } = Array.Empty<string>();
    [JsonPropertyName("publisher")] public string[] Publisher { get; set; } = Array.Empty<string>();
    [JsonPropertyName("keywords")] public string[] Keywords { get; set; } = Array.Empty<string>();
    [JsonPropertyName("category")] public string Category { get; set; } = "pcdn";
    [JsonPropertyName("score")] public int Score { get; set; } = 50;
    [JsonPropertyName("note")] public string Note { get; set; } = "";
    [JsonPropertyName("custom")] public bool Custom { get; set; }
}

public sealed class RiskLibraryFile
{
    [JsonPropertyName("version")] public string Version { get; set; } = "1.0";
    [JsonPropertyName("updated")] public string Updated { get; set; } = "";
    [JsonPropertyName("rules")] public List<RiskRule> Rules { get; set; } = new();
}

/// <summary>Match result for one process against the risk library.</summary>
public sealed record RiskMatch(ProcessRiskLevel Level, int Score, string Category, List<string> Evidence);

public enum ProcessRiskLevel
{
    None,
    Suspected,
    High,
}

/// <summary>
/// Local risk library for PCDN / mining / abnormal-upload applications.
///
/// Two layers: (1) the built-in rule list shipped as data/risk-library.json (updatable from the
/// data repository after owner review), and (2) a behavioural analysis of the observed upload
/// pattern. Matches never leave the machine unless the user explicitly submits a report.
/// </summary>
public sealed class RiskLibrary
{
    private readonly List<RiskRule> _rules = new();
    private readonly string _path;

    public string Version { get; private set; } = "1.0";
    public string Updated { get; private set; } = "";
    public IReadOnlyList<RiskRule> Rules => _rules;
    public int Count => _rules.Count;

    public RiskLibrary(string dataDir)
    {
        _path = Path.Combine(dataDir, "risk-library.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var file = JsonSerializer.Deserialize<RiskLibraryFile>(File.ReadAllText(_path));
                if (file?.Rules != null)
                {
                    Version = file.Version;
                    Updated = file.Updated;
                    _rules.AddRange(file.Rules);
                    return;
                }
            }
        }
        catch
        {
            // A corrupt file falls back to the built-in list.
        }

        _rules.Clear();
        _rules.AddRange(BuiltInRules());
        Save();
    }

    public void Save()
    {
        try
        {
            var file = new RiskLibraryFile { Version = Version, Updated = Updated, Rules = _rules.ToList() };
            File.WriteAllText(_path, JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Writing the library is optional; matching still works in memory.
        }
    }

    public void AddCustom(RiskRule rule)
    {
        rule.Custom = true;
        if (string.IsNullOrWhiteSpace(rule.Id)) rule.Id = "custom-" + DateTime.Now.Ticks;
        _rules.Add(rule);
        Save();
    }

    public bool Remove(string id)
    {
        var rule = _rules.FirstOrDefault(r => r.Id == id && r.Custom);
        if (rule == null) return false;
        _rules.Remove(rule);
        Save();
        return true;
    }

    /// <summary>Rule lookup only (no behaviour). Returns the best matching rule score.</summary>
    public RiskMatch Match(CalibratedProcess process)
    {
        RiskRule? best = null;
        var evidence = new List<string>();

        foreach (var rule in _rules)
        {
            int hits = 0;
            var local = new List<string>();

            foreach (var processName in rule.Process)
            {
                if (process.FileName.Contains(processName, StringComparison.OrdinalIgnoreCase))
                {
                    hits += 2;
                    local.Add("进程名含 " + processName);
                    break;
                }
            }

            if (!string.IsNullOrEmpty(process.Publisher))
            {
                foreach (var publisher in rule.Publisher)
                {
                    if (process.Publisher.Contains(publisher, StringComparison.OrdinalIgnoreCase))
                    {
                        hits += 2;
                        local.Add("发布者 " + process.Publisher);
                        break;
                    }
                }
            }

            foreach (var keyword in rule.Keywords)
            {
                if (process.SearchText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    hits += 1;
                    local.Add("特征关键字 " + keyword);
                    break;
                }
            }

            if (hits >= 2 && (best == null || rule.Score > best.Score))
            {
                best = rule;
                evidence = local;
            }
        }

        if (best == null) return new RiskMatch(ProcessRiskLevel.None, 0, string.Empty, evidence);

        var level = best.Score >= 70 ? ProcessRiskLevel.High : ProcessRiskLevel.Suspected;
        evidence.Insert(0, "命中风险库规则：" + best.Name);
        return new RiskMatch(level, best.Score, best.Category, evidence);
    }

    /// <summary>Process view used by the matcher (kept dependency-free from the sampler).</summary>
    public sealed record CalibratedProcess(string FileName, string DisplayName, string Publisher, string SearchText);

    private static IEnumerable<RiskRule> BuiltInRules() => new[]
    {
        new RiskRule
        {
            Id = "pcdn-generic", Name = "PCDN 类客户端特征", Category = "pcdn", Score = 70,
            Process = new[] { "pcdn", "cdn", "nodecache", "edgecache", "cachefly" },
            Keywords = new[] { "pcdn", "边缘节点", "带宽共享", "闲置带宽" },
            Note = "进程名或路径包含 PCDN / 边缘节点缓存特征，常见于带宽共享类客户端。",
        },
        new RiskRule
        {
            Id = "bandwidth-sharing", Name = "带宽共享 / 挖矿类客户端", Category = "pcdn", Score = 75,
            Process = new[] { "bandwidth", "xunlei", "thunder", "lixian", "xbrowser" },
            Keywords = new[] { "赚钱", "共享带宽", "闲置流量", "矿池" },
            Note = "存在以共享上行带宽换取收益的客户端特征。",
        },
        new RiskRule
        {
            Id = "mining-kit", Name = "算力 / 挖矿组件", Category = "mining", Score = 85,
            Process = new[] { "xmrig", "miner", "minerd", "cpuminer", "nbminer" },
            Keywords = new[] { "pool", "stratum", "wallet" },
            Note = "挖矿程序除占用 CPU 外往往持续上行提交结果。",
        },
        new RiskRule
        {
            Id = "cloud-drive-sync", Name = "云盘同步（正常但上行明显）", Category = "upload", Score = 40,
            Process = new[] { "onedrive", "dropbox", "baidunetdisk", "weiyun", "aliyundrive" },
            Note = "云盘备份会产生持续上行，命中仅作提示，不建议直接判定风险。",
        },
        new RiskRule
        {
            Id = "proxy-node", Name = "代理 / 加速节点", Category = "proxy", Score = 55,
            Process = new[] { "clash", "v2ray", "xray", "sing-box", "frpc", "nps" },
            Note = "代理类进程流量已尽量归还给直连应用，此处仅作辅助提示。",
        },
        new RiskRule
        {
            Id = "svc-host-upload", Name = "后台服务异常上行", Category = "pcdn", Score = 45,
            Process = new[] { "svchost", "dllhost", "rundll32" },
            Note = "系统宿主进程长期高上行时需要确认是否被植入，建议结合行为规则判定。",
        },
    };
}
