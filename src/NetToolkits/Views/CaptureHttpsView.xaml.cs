using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NetToolkits.Services.NetCapture;
using UserControl = System.Windows.Controls.UserControl;

namespace NetToolkits.Views;

/// <summary>
/// Dedicated HTTPS unpacking page: local CA, inspection proxy, host-grouped exchanges and a record /
/// replay pipeline. Requests are grouped by host so a busy session stays readable; a collapsed group
/// lights up when new traffic arrives inside it.
/// </summary>
public partial class CaptureHttpsView : UserControl
{
    private readonly ObservableCollection<CaptureGroup> _groups = new();
    private readonly List<HttpExchange> _exchanges = new();
    private readonly Dictionary<string, CaptureGroup> _groupByHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _expandedHosts = new(StringComparer.OrdinalIgnoreCase);

    private DispatcherTimer? _replayTimer;
    private Queue<HttpExchange>? _replayQueue;
    private int _replayTotal;
    private int _replayShown;
    private bool _suppressSelection;

    public CaptureHttpsView()
    {
        InitializeComponent();
        GroupTree.ItemsSource = _groups;

        Loaded += (_, _) =>
        {
            TakeProxyBox.IsChecked = App.Instance.Settings.TakeSystemProxy;
            PortBox.Text = App.Instance.Settings.CaptureProxyPort.ToString();
            RefreshProxyState();
            RefreshCertificateState();
            RefreshSystemProxyState();
            if (App.Instance.Proxy != null) App.Instance.Proxy.ExchangeCaptured -= OnExchangeCaptured;
            if (App.Instance.Proxy != null) App.Instance.Proxy.ExchangeCaptured += OnExchangeCaptured;
        };
        Unloaded += (_, _) =>
        {
            if (App.Instance.Proxy != null) App.Instance.Proxy.ExchangeCaptured -= OnExchangeCaptured;
            StopReplay("已离开抓包页，回放停止。");
        };
    }

    // ------------------------------------------------------------------ live capture

    private void OnExchangeCaptured(object? sender, HttpExchange exchange)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnExchangeCaptured(sender, exchange));
            return;
        }

        _exchanges.Add(exchange);
        while (_exchanges.Count > 3000) _exchanges.RemoveAt(0);
        AddToView(exchange);
        UpdateFooter();
        AutoRecord(exchange);
    }

    private void AutoRecord(HttpExchange exchange)
    {
        if (!App.Instance.Settings.CaptureAutoRecord) return;
        string root = App.Instance.Settings.Root;
        _ = Task.Run(() =>
        {
            try
            {
                CaptureStore.AppendSessionLine(root, exchange);
            }
            catch (Exception ex)
            {
                App.Log("capture: auto record failed: " + ex.Message);
            }
        });
    }

    /// <summary>Adds one exchange to its host group, creating the group on first sight.</summary>
    private void AddToView(HttpExchange exchange)
    {
        var row = new CaptureRow(exchange);
        if (!Matches(row)) return;
        string host = string.IsNullOrWhiteSpace(exchange.Host) ? "(未知)" : exchange.Host;
        if (!_groupByHost.TryGetValue(host, out var group))
        {
            group = new CaptureGroup(host);
            _groupByHost[host] = group;
            _groups.Add(group);
        }
        group.Add(row);
    }

    private bool Matches(CaptureRow row)
    {
        if (string.IsNullOrWhiteSpace(SearchBox.Text)) return true;
        string needle = SearchBox.Text.Trim();
        return row.Exchange.Host.Contains(needle, StringComparison.OrdinalIgnoreCase)
               || row.Exchange.Path.Contains(needle, StringComparison.OrdinalIgnoreCase)
               || row.Exchange.Method.Contains(needle, StringComparison.OrdinalIgnoreCase)
               || row.StatusText.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Rebuilds the grouped tree from the in-memory list (search filter, replay restart).</summary>
    private void RebuildView()
    {
        foreach (var pair in _groupByHost) _expandedHosts[pair.Key] = pair.Value.IsExpanded;
        _suppressSelection = true;
        _groups.Clear();
        _groupByHost.Clear();
        foreach (var exchange in _exchanges) AddToView(exchange);
        foreach (var pair in _groupByHost)
        {
            if (_expandedHosts.TryGetValue(pair.Key, out bool expanded)) pair.Value.IsExpanded = expanded;
        }
        _suppressSelection = false;
        UpdateFooter();
    }

    private void UpdateFooter()
    {
        int groups = _groups.Count;
        string text = _exchanges.Count == 0
            ? "还没有解包结果。启动代理后，经代理的请求会按域名分组出现在这里。"
            : $"已解包 {_exchanges.Count} 个请求 · {groups} 个域名" +
              (App.Instance.Settings.CaptureAutoRecord ? " · 自动记录已开启" : "");
        if (_replayQueue != null) text = $"回放中 {_replayShown}/{_replayTotal} · " + text;
        FooterLine.Text = text;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RebuildView();

    // ------------------------------------------------------------------ proxy / certificate state

    private void RefreshProxyState()
    {
        bool running = App.Instance.Proxy != null;
        ProxyButton.Content = running ? "停止本地代理" : "启动本地代理";
        ProxyStatus.Text = running ? "本地代理已启动：127.0.0.1:" + (App.Instance.Proxy?.Port ?? 0) : "本地代理未启动";
    }

    private void RefreshCertificateState() => _ = CheckCertificateAsync(offerInstall: false);

    private void OnToggleProxy(object sender, RoutedEventArgs e)
    {
        bool enable = App.Instance.Proxy == null;
        int port = int.TryParse(PortBox.Text, out int parsed) && parsed > 1024 && parsed < 65535
            ? parsed
            : App.Instance.Settings.CaptureProxyPort;
        bool ok = App.Instance.ToggleProxy(enable, port, out string message);
        RefreshProxyState();
        RefreshSystemProxyState();
        if (!string.IsNullOrEmpty(message)) ProxyStatus.Text = message;
        if (ok && App.Instance.Proxy != null)
        {
            App.Instance.Settings.CaptureProxyPort = App.Instance.Proxy.Port;
            App.Instance.Proxy.ExchangeCaptured -= OnExchangeCaptured;
            App.Instance.Proxy.ExchangeCaptured += OnExchangeCaptured;
            // Same behaviour as ProxyPin: check the root once the proxy starts, and offer the
            // one-click install instead of sending the user into the certificate manager.
            _ = CheckCertificateAsync(offerInstall: enable);
        }
        else if (!enable)
        {
            _ = CheckCertificateAsync(offerInstall: false);
        }
    }

    private async Task CheckCertificateAsync(bool offerInstall)
    {
        var ca = App.Instance.CertificateAuthority;
        bool installed;
        DateTime notAfter;
        try
        {
            (installed, notAfter) = await Task.Run(() =>
            {
                ca.EnsureCreated();
                return (ca.IsInstalledTrusted(), ca.NotAfter);
            });
        }
        catch (Exception ex)
        {
            CertStatusLine.Text = "证书状态未知：" + ex.Message;
            return;
        }

        if (installed)
        {
            CertStatusLine.Text = $"根证书已安装且受信任（有效期至 {notAfter:yyyy-MM-dd}）。分析结束后请到设置里卸下。";
            return;
        }

        CertStatusLine.Text = "根证书尚未安装：经过代理的 HTTPS 会因证书告警而无法解密。可在「设置 → 证书与 HTTPS 解密」一键安装。";
        if (!offerInstall || App.Instance.Settings?.CertPromptEnabled != true) return;

        var answer = MessageBox.Show(
            "要让经过本地代理的 HTTPS 流量可以被解密，需要把本机自动生成的根证书安装到「当前用户的受信任根证书」。\n\n" +
            "一次点击即可完成，不需要管理员权限，也不会打开证书管理器。安装后本机 HTTPS 对本程序不再保密。\n\n" +
            "现在安装吗？",
            "安装根证书以解密 HTTPS", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel)
        {
            App.Instance.Settings!.CertPromptEnabled = false;
            CertStatusLine.Text += "（已关闭启动代理时的自动提醒，可在设置里重新开启。）";
            return;
        }
        if (answer != MessageBoxResult.Yes) return;

        CertStatusLine.Text = "正在安装根证书…";
        try
        {
            var result = await Task.Run(() => ca.InstallTrusted());
            CertStatusLine.Text = result.Success
                ? $"根证书安装成功（{result.Method}）：{result.Detail}"
                : $"根证书安装失败（{result.Method}）：{result.Detail}。可到设置里点「打开证书文件夹」手动导入。";
        }
        catch (Exception ex)
        {
            CertStatusLine.Text = "安装证书时出错：" + ex.Message;
        }
    }

    private void OnTakeSystemProxyChanged(object sender, RoutedEventArgs e)
    {
        if (App.Instance.Settings == null) return;
        App.Instance.Settings.TakeSystemProxy = TakeProxyBox.IsChecked == true;
        App.Instance.SyncSystemProxyRouting();
        RefreshSystemProxyState();
    }

    /// <summary>
    /// Shows what the machine's proxy setting currently is plus the last problem the proxy hit: a
    /// running proxy that records nothing is almost always a routing or trust problem, not silence.
    /// </summary>
    private void RefreshSystemProxyState()
    {
        string? current = Services.NetCapture.SystemProxyManager.CurrentEndpoint();
        string text = current == null ? "系统代理：未启用" : "系统代理：" + current;
        if (!string.IsNullOrEmpty(App.Instance.SystemProxyMessage)) text += "　·　" + App.Instance.SystemProxyMessage;
        var proxy = App.Instance.Proxy;
        if (proxy != null && !string.IsNullOrEmpty(proxy.LastProblem)) text += "\n最近问题：" + proxy.LastProblem;
        SystemProxyLine.Text = text;
    }

    private void OnOpenCertificateSettings(object sender, RoutedEventArgs e)
    {
        (App.Instance.MainWindow as MainWindow)?.ShowSettingsCertificates();
    }

    // ------------------------------------------------------------------ details pane

    private void OnTreeSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressSelection) return;
        if (e.NewValue is CaptureRow row)
        {
            ShowDetails(row.Exchange);
        }
    }

    private void ShowDetails(HttpExchange exchange)
    {
        DetailMethod.Text = exchange.Method;
        DetailUrl.Text = $"{(exchange.TlsInfo == "HTTP 明文" ? "http" : "https")}://{exchange.Host}{exchange.Path}";
        DetailStatus.Text = exchange.Status > 0
            ? exchange.Status + (string.IsNullOrEmpty(exchange.TlsInfo) ? "" : " · " + exchange.TlsInfo)
            : exchange.TlsInfo;
        DetailStatus.Foreground = StatusBrush(exchange.Status);

        RequestHeaders.Text = exchange.RequestHeaders;
        ResponseHeaders.Text = exchange.ResponseHeaders;
        RequestBody.Text = string.IsNullOrEmpty(exchange.RequestBody) ? "（无请求体）" : exchange.RequestBody;
        ResponseBody.Text = string.IsNullOrEmpty(exchange.ResponseBody) ? "（无响应体）" : exchange.ResponseBody;
    }

    private Brush StatusBrush(int status)
    {
        string key = status switch
        {
            >= 200 and < 300 => "TxBrush",
            >= 300 and < 400 => "PrimaryBrush",
            >= 400 and < 500 => "AccentBrush",
            >= 500 => "DangerBrush",
            _ => "MutedBrush",
        };
        return TryFindResource(key) as Brush ?? System.Windows.Media.Brushes.Gray;
    }

    private void OnClearExchange(object sender, RoutedEventArgs e)
    {
        StopReplay(null);
        _exchanges.Clear();
        _groupByHost.Clear();
        _groups.Clear();
        ClearDetails();
        UpdateFooter();
    }

    private void ClearDetails()
    {
        DetailMethod.Text = "—";
        DetailStatus.Text = string.Empty;
        DetailUrl.Text = "选择左侧的一条请求查看详情";
        RequestHeaders.Text = ResponseHeaders.Text = RequestBody.Text = ResponseBody.Text = string.Empty;
    }

    // ------------------------------------------------------------------ record / replay / export

    private void OnSaveRecord(object sender, RoutedEventArgs e)
    {
        if (_exchanges.Count == 0)
        {
            MessageBox.Show("当前没有可保存的解包结果。请先启动代理并产生请求。", "NetCapture",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            FileName = $"nettoolkits-{DateTime.Now:yyyyMMdd-HHmm}.ntkcap",
            Filter = CaptureStore.FileFilter,
            Title = "保存抓包记录（可再次载入回放）",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            CaptureStore.Save(dialog.FileName, _exchanges, App.Version);
            FooterLine.Text = $"已保存 {_exchanges.Count} 条记录：{dialog.FileName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show("保存记录失败：" + ex.Message, "NetCapture", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnLoadRecord(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = CaptureStore.FileFilter + "|会话日志 (*.jsonl)|*.jsonl",
            Title = "载入抓包记录并回放",
            Multiselect = false,
        };
        if (dialog.ShowDialog() != true) return;

        List<HttpExchange> loaded;
        string summary;
        try
        {
            loaded = CaptureStore.Load(dialog.FileName, out summary);
        }
        catch (Exception ex)
        {
            MessageBox.Show("载入失败：" + ex.Message, "NetCapture", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (loaded.Count == 0)
        {
            MessageBox.Show("文件里没有可回放的记录。", "NetCapture", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        StopReplay(null);
        _exchanges.Clear();
        _groupByHost.Clear();
        _groups.Clear();
        ClearDetails();

        _replayQueue = new Queue<HttpExchange>(loaded);
        _replayTotal = loaded.Count;
        _replayShown = 0;
        _replayTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _replayTimer.Tick -= OnReplayTick;
        _replayTimer.Tick += OnReplayTick;
        _replayTimer.Start();
        FooterLine.Text = $"回放中 0/{_replayTotal}（{summary}）";
    }

    private void OnReplayTick(object? sender, EventArgs e)
    {
        if (_replayQueue == null)
        {
            StopReplay(null);
            return;
        }
        int budget = 4; // a few per tick keeps long recordings quick but still visibly "replayed"
        while (budget-- > 0 && _replayQueue.Count > 0)
        {
            var exchange = _replayQueue.Dequeue();
            _exchanges.Add(exchange);
            AddToView(exchange);
            _replayShown++;
        }
        UpdateFooter();
        if (_replayQueue.Count == 0) StopReplay($"回放完成：{_replayShown} 条记录。");
    }

    private void StopReplay(string? message)
    {
        _replayTimer?.Stop();
        if (_replayTimer != null)
        {
            _replayTimer.Tick -= OnReplayTick;
        }
        _replayQueue = null;
        _replayShown = 0;
        _replayTotal = 0;
        if (!string.IsNullOrEmpty(message)) FooterLine.Text = message;
    }

    private void OnExportHar(object sender, RoutedEventArgs e)
    {
        if (_exchanges.Count == 0)
        {
            MessageBox.Show("暂无可导出的解密记录。请先启动本地代理，并把应用指向 127.0.0.1 端口。", "NetCapture",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            FileName = $"nettoolkits-{DateTime.Now:yyyyMMdd-HHmm}.har",
            Filter = "HAR 文件 (*.har)|*.har|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var har = new
            {
                log = new
                {
                    version = "1.2",
                    creator = new { name = "NetToolkits", version = App.Version },
                    entries = _exchanges.Select(exchange => new
                    {
                        startedDateTime = exchange.Time.ToUniversalTime().ToString("o"),
                        time = 0,
                        request = new
                        {
                            method = exchange.Method,
                            url = $"{(exchange.TlsInfo == "HTTP 明文" ? "http" : "https")}://{exchange.Host}{exchange.Path}",
                            headersText = exchange.RequestHeaders,
                            bodySize = exchange.RequestLength,
                            postData = new { mimeType = exchange.ContentType, text = exchange.RequestBody },
                        },
                        response = new
                        {
                            status = exchange.Status,
                            headersText = exchange.ResponseHeaders,
                            bodySize = exchange.ResponseLength,
                            content = new { mimeType = exchange.ContentType, size = exchange.ResponseLength, text = exchange.ResponseBody },
                        },
                        _tls = exchange.TlsInfo,
                    }).ToList(),
                },
            };
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(har, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(true));
            FooterLine.Text = "已导出：" + dialog.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "NetCapture", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
