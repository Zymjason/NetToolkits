using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Size = System.Windows.Size;
using Rect = System.Windows.Rect;
using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Border = System.Windows.Controls.Border;
using Grid = System.Windows.Controls.Grid;
using NetToolkits.Data;
using NetToolkits.Reports;
using NetToolkits.Services;

namespace NetToolkitsPreview;

/// <summary>
/// Offscreen verification renderer. Draws the actual NetToolkits drawing code (live rate chart and the
/// statistics bar chart) plus the report export, and writes PNGs that are embedded in the README.
/// </summary>
internal static class Startup
{
    // Same palette as App.xaml (the real XAML resources are only loaded by the packaged app).
    private static readonly Color Bg = Color.FromRgb(0x0B, 0x11, 0x20);
    private static readonly Color Panel = Color.FromRgb(0x11, 0x1A, 0x2E);
    private static readonly Color Line = Color.FromRgb(0x1F, 0x2C, 0x49);
    private static readonly Color TextColor = Color.FromRgb(0xE6, 0xED, 0xF7);
    private static readonly Color Muted = Color.FromRgb(0x84, 0x94, 0xAD);
    private static readonly Color Rx = Color.FromRgb(0x22, 0xD3, 0xEE);
    private static readonly Color Tx = Color.FromRgb(0x3D, 0xDC, 0x97);
    private static readonly Color Accent = Color.FromRgb(0xFF, 0xB0, 0x2E);

    [STAThread]
    public static int Main(string[] args)
    {
        string outDir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "netpulse-uirender");
        Directory.CreateDirectory(outDir);
        var log = new System.Text.StringBuilder();
        void L(string s)
        {
            log.AppendLine($"[{DateTime.Now:HH:mm:ss.fff}] {s}");
            try { File.WriteAllText(Path.Combine(outDir, "render.log"), log.ToString()); } catch { }
        }

        try
        {
            L("start");
            var db = new Database(Path.Combine(outDir, "sample.db"));
            var store = new TrafficStore(db);
            Seed(store);
            L("seeded totals=" + store.GetTotals());

            // ---------------- Live rate chart (real ChartControl) ----------------
            var history = new RateHistory(600);
            var random = new Random(42);
            DateTime now = DateTime.Now.AddMinutes(-5);
            for (int i = 0; i < 300; i++)
            {
                now = now.AddSeconds(1);
                double wave = 0.55 + 0.45 * Math.Sin(i / 18.0);
                double burst = i is > 120 and < 150 ? 2.6 : 1.0;
                history.Add(now, (1.4e6 + 2.2e6 * random.NextDouble()) * wave * burst, (0.22e6 + 0.5e6 * random.NextDouble()) * wave);
            }

            var chart = new NetToolkits.Controls.ChartControl { TimeWindowSeconds = 300 };
            chart.Points = history.Points.Select(p => (p.Time, p.Rx, p.Tx)).ToList();
            var chartPanel = new Border
            {
                Background = new SolidColorBrush(Panel),
                BorderBrush = new SolidColorBrush(Line),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18, 16, 12, 10),
                Width = 1280,
                Height = 300,
                Child = new System.Windows.Controls.Grid(),
            };
            ((System.Windows.Controls.Grid)chartPanel.Child).Children.Add(chart);
            Render(chartPanel, Path.Combine(outDir, "chart-live.png"), 1280, 300);
            L("chart-live.png written; peak=" + ByteFormat.Speed(history.Peak()));

            // ---------------- Statistics: daily bars (real BarChartControl) ----------------
            var daily = store.GetDaily(DateTime.Today.AddDays(-6), DateTime.Today.AddDays(1));
            L("daily buckets=" + daily.Count + " -> " + string.Join(", ", daily.Select(d => d.Day.ToString("MM-dd") + " " + ByteFormat.Format(d.Rx + d.Tx))));
            var bars = new NetToolkits.Controls.BarChartControl
            {
                Bars = daily.Select(d => (d.Day.ToString("MM-dd"), (double)d.Rx, (double)d.Tx)).ToList(),
            };
            var barPanel = new Border
            {
                Background = new SolidColorBrush(Panel),
                BorderBrush = new SolidColorBrush(Line),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18, 14, 12, 10),
                Width = 1280,
                Height = 360,
            };
            barPanel.Child = bars;
            Render(barPanel, Path.Combine(outDir, "chart-stats.png"), 1280, 360);
            L("chart-stats.png written");

            // ---------------- Top processes bar list ----------------
            var report = ReportBuilder.Build(store, new ReportRange(DateTime.Today.AddDays(-6), DateTime.Now, "近 7 天流量报告"));
            var topRows = report.Processes.Take(7).Select((p, index) => ($"{index + 1}. {p.Name}", (double)p.Rx, (double)p.Tx)).ToList();
            var topBars = new NetToolkits.Controls.BarChartControl { Bars = topRows };
            var topPanel = new Border
            {
                Background = new SolidColorBrush(Panel),
                BorderBrush = new SolidColorBrush(Line),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18, 14, 12, 10),
                Width = 1280,
                Height = 340,
            };
            topPanel.Child = topBars;
            Render(topPanel, Path.Combine(outDir, "chart-top.png"), 1280, 340);
            L("chart-top.png written; processes=" + report.ProcessCount + " total=" + ByteFormat.Format(report.Total));

            // ---------------- Report exports ----------------
            ReportBuilder.ExportHtml(report, Path.Combine(outDir, "report.html"), true);
            ReportBuilder.ExportCsv(report, Path.Combine(outDir, "report.csv"));
            ReportBuilder.ExportJson(report, Path.Combine(outDir, "report.json"));
            L("exports: html=" + new FileInfo(Path.Combine(outDir, "report.html")).Length
              + " csv=" + new FileInfo(Path.Combine(outDir, "report.csv")).Length
              + " json=" + new FileInfo(Path.Combine(outDir, "report.json")).Length);
            L("hourly buckets=" + store.GetHourly(DateTime.Today, DateTime.Now.AddMinutes(1)).Count);
            db.Dispose();
            L("RENDER OK");
            return 0;
        }
        catch (Exception ex)
        {
            L("RENDER FAILED: " + ex);
            return 1;
        }
    }

    private static void Render(FrameworkElement element, string path, int width, int height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var host = new Grid { Background = new SolidColorBrush(Bg), Width = width, Height = height };
        host.Children.Add(element);
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static void Seed(TrafficStore store)
    {
        var samples = new (string name, string path, long rx, long tx)[]
        {
            ("chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", 812_000_000, 96_000_000),
            ("msedge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", 402_000_000, 21_000_000),
            ("Code", @"C:\Users\demo\AppData\Local\Programs\Microsoft VS Code\Code.exe", 120_000_000, 14_500_000),
            ("WeChat", @"C:\Program Files\Tencent\WeChat\WeChat.exe", 88_000_000, 240_000_000),
            ("steam", @"C:\Program Files (x86)\Steam\steam.exe", 64_000_000, 3_200_000),
            ("OneDrive", @"C:\Program Files\Microsoft OneDrive\OneDrive.exe", 41_000_000, 12_800_000),
            ("svchost", @"C:\Windows\System32\svchost.exe", 9_400_000, 6_600_000),
        };
        var random = new Random(7);
        for (int day = 6; day >= 0; day--)
        {
            DateTime baseDay = DateTime.Now.Date.AddDays(-day);
            int hours = day == 0 ? Math.Max(1, DateTime.Now.Hour) : 24;
            for (int hour = 0; hour < hours; hour++)
            {
                DateTime at = baseDay.AddHours(hour).AddMinutes(random.Next(5, 55));
                if (at > DateTime.Now) continue;
                foreach (var s in samples)
                {
                    double factor = 0.3 + random.NextDouble();
                    store.Add(1000 + Array.IndexOf(samples, s), s.name, s.path, at, (long)(s.rx * factor / 10), (long)(s.tx * factor / 10), at.AddSeconds(30));
                }
            }
        }
    }
}


