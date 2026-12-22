using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Input;
using NetToolkits.Modules.NetMoniter.Native;

namespace NetToolkits.Views;

public sealed record ModuleInfo(string Name, string Description);
public sealed record UsageStep(string Index, string Text);
public sealed record DependencyInfo(string Name, string Version, string License, string Note);

/// <summary>Version, module list, dependency licences, project links and reusable diagnostics.</summary>
public partial class AboutWindow : Window
{
    private const string Repo = "https://github.com/Zymjason/NetToolkits";
    private const string DataRepo = "https://github.com/Zymjason/NetToolkits-data";

    public AboutWindow()
    {
        InitializeComponent();
        VersionLine.Text = "v" + App.Version + (App.IsBeta ? " · 预发布版本，功能与判定规则仍在调整" : string.Empty);
        BetaBadge.Visibility = App.IsBeta ? Visibility.Visible : Visibility.Collapsed;

        ModuleList.ItemsSource = new List<ModuleInfo>
        {
            new("NetMoniter", "按进程统计上传/下载流量，实时曲线、日/月统计、报告导出、阈值与 PCDN 风险告警。"),
            new("NetNoder", "从本机观测节点验证白名单站点与网络服务 API 的可达性，生成可贡献的本地观测报告。"),
            new("NetCapture", "抓取本机网络会话元数据；显式开启后可通过本地代理查看 HTTPS 请求头。"),
        };

        UsageList.ItemsSource = new List<UsageStep>
        {
            new("1", "实时监控：查看总速率与进程排行，按需切换标准/增强采集模式（增强模式需管理员权限）。"),
            new("2", "设置 → 采集模式：点「以管理员身份重启」后自动启用 ETW，字节数精确到进程。"),
            new("3", "告警中心：为全部或指定进程设置下载/上传速率与统计周期阈值，PCDN 行为规则默认只提示不打扰。"),
            new("4", "NetNoder：选择白名单站点开始检测，结果只保存在本机；贡献后经审核才会合并入公开数据集。"),
            new("5", "NetCapture：默认只显示会话元数据；开启 HTTPS 解密需要安装本地证书，用完后请及时卸载。"),
            new("6", "外观：标题栏 ◐ 可在深色/浅色之间切换，设置页可改为跟随系统。"),
        };

        DependencyGrid.ItemsSource = BuildDependencies();
        DiagnosticsBox.Text = BuildDiagnostics();
    }

    private static List<DependencyInfo> BuildDependencies()
    {
        var list = new List<DependencyInfo>();
        string runtime = Environment.Version.ToString();
        list.Add(new DependencyInfo(".NET 桌面运行时（WPF）", runtime, "MIT", "界面框架与运行时"));
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()
                     .Where(a => !a.IsDynamic)
                     .Select(a => a.GetName())
                     .Where(n => n.Name is "Microsoft.Data.Sqlite" or "SQLitePCLRaw.core" or "SQLitePCLRaw.batteries_v2" or "SQLitePCLRaw.provider.e_sqlite3" or "System.Text.Json")
                     .OrderBy(n => n.Name))
        {
            list.Add(assembly.Name switch
            {
                "Microsoft.Data.Sqlite" => new DependencyInfo(assembly.Name, assembly.Version?.ToString() ?? "-", "MIT", "本地 SQLite 数据访问"),
                "SQLitePCLRaw.core" => new DependencyInfo(assembly.Name, assembly.Version?.ToString() ?? "-", "Apache-2.0", "SQLite 原生绑定"),
                "SQLitePCLRaw.batteries_v2" => new DependencyInfo(assembly.Name, assembly.Version?.ToString() ?? "-", "Apache-2.0", "SQLite 初始化包（内含 SQLite，公共领域）"),
                "SQLitePCLRaw.provider.e_sqlite3" => new DependencyInfo(assembly.Name, assembly.Version?.ToString() ?? "-", "Apache-2.0", "e_sqlite3 提供程序"),
                "System.Text.Json" => new DependencyInfo(assembly.Name, assembly.Version?.ToString() ?? "-", "MIT", "设置与报告序列化"),
                _ => new DependencyInfo(assembly.Name, assembly.Version?.ToString() ?? "-", "-", ""),
            });
        }
        list.Add(new DependencyInfo("Inno Setup（仅安装包）", "6.x", "Inno Setup License", "安装程序生成器，不进入运行时"));
        return list;
    }

    private static string BuildDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine("NetToolkits " + App.Version);
        sb.AppendLine("OS: " + Environment.OSVersion.VersionString + " (" + (Environment.Is64BitOperatingSystem ? "x64" : "x86") + ")");
        sb.AppendLine("Runtime: " + Environment.Version);
        sb.AppendLine("Mode: " + App.Instance.Traffic.Mode + " / " + App.Instance.Traffic.EtwState);
        sb.AppendLine("Elevated: " + Elevation.IsAdministrator());
        sb.AppendLine("Theme: " + Services.ThemeManager.Mode);
        sb.AppendLine("Data dir: " + App.Instance.Settings.Root);
        sb.AppendLine("DPI: " + (System.Windows.Media.VisualTreeHelper.GetDpi(Application.Current.MainWindow).PixelsPerInchX));
        return sb.ToString().TrimEnd();
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnCopyDiagnostics(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(DiagnosticsBox.Text); FooterLine.Text = "已复制诊断信息到剪贴板"; }
        catch { FooterLine.Text = "复制失败，请手动选择文本"; }
    }

    private static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void OnOpenRepo(object sender, RoutedEventArgs e) => Open(Repo);
    private void OnOpenData(object sender, RoutedEventArgs e) => Open(DataRepo);
    private void OnOpenContributing(object sender, RoutedEventArgs e) => Open(Repo + "/blob/main/docs/CONTRIBUTING.md");
    private void OnOpenIssues(object sender, RoutedEventArgs e) => Open(Repo + "/issues/new/choose");
    private void OnOpenLicense(object sender, RoutedEventArgs e) => Open(Repo + "/blob/main/LICENSE");
}
