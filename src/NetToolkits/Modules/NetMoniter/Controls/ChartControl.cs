using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using NetToolkits.Modules.NetMoniter.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Pen = System.Windows.Media.Pen;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using LinearGradientBrush = System.Windows.Media.LinearGradientBrush;
using Rect = System.Windows.Rect;

namespace NetToolkits.Modules.NetMoniter.Controls;

/// <summary>Lightweight WPF chart drawn on a DrawingVisual (no third-party dependencies).</summary>
public sealed class ChartControl : FrameworkElement
{
    private readonly DrawingVisual _visual = new();

    public ChartControl()
    {
        AddVisualChild(_visual);
        AddLogicalChild(_visual);
        UseLayoutRounding = true;
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _visual;

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<(DateTime time, double rx, double tx)>), typeof(ChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public IReadOnlyList<(DateTime time, double rx, double tx)>? Points
    {
        get => (IReadOnlyList<(DateTime time, double rx, double tx)>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public static readonly DependencyProperty RxBrushProperty = DependencyProperty.Register(
        nameof(RxBrush), typeof(Brush), typeof(ChartControl),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x22, 0xD3, 0xEE)), FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush RxBrush
    {
        get => (Brush)GetValue(RxBrushProperty);
        set => SetValue(RxBrushProperty, value);
    }

    public static readonly DependencyProperty TxBrushProperty = DependencyProperty.Register(
        nameof(TxBrush), typeof(Brush), typeof(ChartControl),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x97)), FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush TxBrush
    {
        get => (Brush)GetValue(TxBrushProperty);
        set => SetValue(TxBrushProperty, value);
    }

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(ShowArea), typeof(bool), typeof(ChartControl),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool ShowArea
    {
        get => (bool)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public static readonly DependencyProperty AutoScaleProperty = DependencyProperty.Register(
        nameof(AutoScale), typeof(bool), typeof(ChartControl),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool AutoScale
    {
        get => (bool)GetValue(AutoScaleProperty);
        set => SetValue(AutoScaleProperty, value);
    }

    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(
        nameof(MaxValue), typeof(double), typeof(ChartControl),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        set => SetValue(MaxValueProperty, value);
    }

    public static readonly DependencyProperty ShowGridProperty = DependencyProperty.Register(
        nameof(ShowGrid), typeof(bool), typeof(ChartControl),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool ShowGrid
    {
        get => (bool)GetValue(ShowGridProperty);
        set => SetValue(ShowGridProperty, value);
    }

    public static readonly DependencyProperty TimeWindowSecondsProperty = DependencyProperty.Register(
        nameof(TimeWindowSeconds), typeof(double), typeof(ChartControl),
        new FrameworkPropertyMetadata(300.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Total seconds represented by the horizontal axis (points are placed right-aligned).</summary>
    public double TimeWindowSeconds
    {
        get => (double)GetValue(TimeWindowSecondsProperty);
        set => SetValue(TimeWindowSecondsProperty, value);
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((ChartControl)d).InvalidateVisual();

    private static readonly Color GridColor = Color.FromArgb(0x2A, 0x5B, 0x7B, 0xA6);
    private static readonly Color LabelColor = Color.FromRgb(0x7D, 0x8C, 0xA8);

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        var bounds = new Rect(0, 0, w, h);
        // Surface is drawn by the host panel; charts only draw contents.

        const double leftPad = 52;
        const double rightPad = 12;
        const double topPad = 10;
        const double bottomPad = 22;
        double plotW = Math.Max(1, w - leftPad - rightPad);
        double plotH = Math.Max(1, h - topPad - bottomPad);

        var points = Points;
        double max = Math.Max(1, !AutoScale && MaxValue > 0 ? MaxValue : Peak(points));

        var gridPen = new Pen(NetToolkits.Services.ThemeManager.Brush("LineBrush", GridColor), 1) { DashStyle = DashStyles.Dash };
        var labelBrush = NetToolkits.Services.ThemeManager.Brush("MutedBrush", LabelColor);

        if (ShowGrid)
        {
            for (int i = 0; i <= 4; i++)
            {
                double y = topPad + plotH * i / 4.0;
                dc.DrawLine(gridPen, new Point(leftPad, y), new Point(leftPad + plotW, y));
                double value = max * (4 - i) / 4.0;
                var ft = new FormattedText(ByteFormat.Axis(value), CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 10.5, labelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
                { TextAlignment = TextAlignment.Right, MaxTextWidth = leftPad - 8 };
                dc.DrawText(ft, new Point(0, y - ft.Height / 2));
            }
        }

        double window = Math.Max(1, TimeWindowSeconds);
        DateTime now = DateTime.Now;
        // ---- x axis: six evenly spaced labels, widened so they never collide ----
        var axisFormats = new System.Collections.Generic.List<(double centre, FormattedText text)>();
        if (ShowGrid)
        {
            var axisTexts = new FormattedText[6];
            double axisLabelWidth = 0;
            for (int i = 0; i <= 5; i++)
            {
                DateTime t = now.AddSeconds(-window + window * i / 5.0);
                string text = window >= 3600 ? t.ToString("HH:mm") : t.ToString("HH:mm:ss");
                axisTexts[i] = new FormattedText(text, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 10, labelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                axisLabelWidth = Math.Max(axisLabelWidth, axisTexts[i].Width);
            }

            for (int i = 0; i <= 5; i++)
            {
                double x = leftPad + plotW * i / 5.0;
                dc.DrawLine(gridPen, new Point(x, topPad), new Point(x, topPad + plotH));
                var ft = axisTexts[i];
                double tx = Math.Min(Math.Max(x - ft.Width / 2, 0), w - ft.Width);
                axisFormats.Add((x, ft));
            }

            // Skip labels when the spacing cannot fit them (narrow windows) instead of overlapping.
            bool tooTight = plotW / 5.0 < axisLabelWidth + 8;
            for (int i = 0; i < axisFormats.Count; i++)
            {
                if (tooTight && i % 2 == 1) continue;
                var (centre, ft) = axisFormats[i];
                double tx = Math.Min(Math.Max(centre - ft.Width / 2, 0), w - ft.Width);
                dc.DrawText(ft, new Point(tx, topPad + plotH + 4));
            }
        }

        if (points == null || points.Count == 0)
        {
            var empty = new FormattedText("等待数据…", CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 12, labelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(empty, new Point(leftPad + plotW / 2 - empty.Width / 2, topPad + plotH / 2 - empty.Height / 2));
            return;
        }

        // Prepend a baseline so the area starts at the left edge.
        var rxPts = new List<Point>(points.Count + 1);
        var txPts = new List<Point>(points.Count + 1);
        double startX = leftPad;
        double endX = leftPad + plotW;
        double span = Math.Max(1, (points[^1].time - points[0].time).TotalSeconds);
        bool rightAligned = span < window;
        if (rightAligned) startX = Math.Max(leftPad, endX - plotW * (span / window));

        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            double t = (p.time - points[0].time).TotalSeconds;
            double x = rightAligned ? startX + (endX - startX) * (span == 0 ? 1 : t / span) : leftPad + plotW * (t / span);
            // When the history is exactly at capacity we stretch to the full width.
            if (!rightAligned && points.Count > 2) x = leftPad + plotW * (i / (double)(points.Count - 1));
            double yMax = topPad + plotH;
            double yrx = yMax - Math.Min(1.0, Math.Max(0, p.rx / max)) * plotH;
            double ytx = yMax - Math.Min(1.0, Math.Max(0, p.tx / max)) * plotH;
            rxPts.Add(new Point(x, yrx));
            txPts.Add(new Point(x, ytx));
        }

        DrawSeries(dc, rxPts, RxBrush, topPad + plotH, true);
        DrawSeries(dc, txPts, TxBrush, topPad + plotH, true);

        // Latest value marker
        if (rxPts.Count > 0)
        {
            dc.DrawEllipse(RxBrush, null, rxPts[^1], 3.2, 3.2);
            dc.DrawEllipse(TxBrush, null, txPts[^1], 3.2, 3.2);
        }
    }

    private void DrawSeries(DrawingContext dc, List<Point> pts, Brush brush, double baseline, bool area)
    {
        if (pts.Count == 0) return;
        var pen = new Pen(brush, 1.8) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

        if (area && ShowArea && pts.Count > 1)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(pts[0].X, baseline), true, true);
                foreach (var p in pts) ctx.LineTo(p, false, false);
                ctx.LineTo(new Point(pts[^1].X, baseline), false, false);
            }
            geo.Freeze();
            if (brush is SolidColorBrush sb)
            {
                Color c = sb.Color;
                var gb = new LinearGradientBrush(Color.FromArgb(0x55, c.R, c.G, c.B), Color.FromArgb(0x00, c.R, c.G, c.B), 90);
                gb.Freeze();
                dc.DrawGeometry(gb, null, geo);
            }
        }

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(pts[0], false, false);
            for (int i = 1; i < pts.Count; i++) ctx.LineTo(pts[i], true, false);
        }
        line.Freeze();
        dc.DrawGeometry(null, pen, line);
    }

    private static double Peak(IReadOnlyList<(DateTime time, double rx, double tx)>? points)
    {
        double peak = 1;
        if (points == null) return peak;
        foreach (var p in points) peak = Math.Max(peak, Math.Max(p.rx, p.tx));
        return peak * 1.15;
    }
}
