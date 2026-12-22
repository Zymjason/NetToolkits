using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using NetToolkits.Modules.NetMoniter.Services;

namespace NetToolkits.Modules.NetMoniter.Controls;

/// <summary>
/// Horizontal bar chart for the daily / hourly statistics view.
///
/// Layout is measured up front instead of being anchored to x=0: the label column is sized to the
/// widest label, the value column is right-aligned at the canvas edge, and the row height is
/// computed after reserving space for the legend, so no text can overlap a bar or leave the canvas.
/// </summary>
public sealed class BarChartControl : FrameworkElement
{
    private readonly DrawingVisual _visual = new();
    private readonly Typeface _typeface = new("Microsoft YaHei UI");

    private const double LabelMaxWidth = 140;
    private const double ValueGap = 10;
    private const double LegendHeight = 18;
    private const double LabelFontSize = 11;
    private const double ValueFontSize = 10.5;
    private const double MinRowHeight = 16;
    private const double MaxRowHeight = 46;

    public BarChartControl()
    {
        AddVisualChild(_visual);
        AddLogicalChild(_visual);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _visual;

    public static readonly DependencyProperty BarsProperty = DependencyProperty.Register(
        nameof(Bars), typeof(IReadOnlyList<(string label, double rx, double tx)>), typeof(BarChartControl),
        new FrameworkPropertyMetadata(null, (d, _) => ((BarChartControl)d).InvalidateVisual()));

    public IReadOnlyList<(string label, double rx, double tx)>? Bars
    {
        get => (IReadOnlyList<(string label, double rx, double tx)>?)GetValue(BarsProperty);
        set => SetValue(BarsProperty, value);
    }

    private double DpiScale => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    private FormattedText Text(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight, _typeface, size, brush, DpiScale);

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        var bars = Bars;
        if (w < 60 || h < 24 || bars == null || bars.Count == 0) return;

        var rxBrush = NetToolkits.Services.ThemeManager.Brush("RxBrush", Color.FromRgb(0x22, 0xD3, 0xEE));
        var txBrush = NetToolkits.Services.ThemeManager.Brush("TxBrush", Color.FromRgb(0x3D, 0xDC, 0x97));
        var labelBrush = NetToolkits.Services.ThemeManager.Brush("MutedBrush", Color.FromRgb(0x84, 0x94, 0xAD));
        var valueBrush = NetToolkits.Services.ThemeManager.Brush("TextBrush", Color.FromRgb(0xE6, 0xED, 0xF7));
        var lineBrush = NetToolkits.Services.ThemeManager.Brush("LineBrush", Color.FromRgb(0x1F, 0x2C, 0x49));
        var legendBack = NetToolkits.Services.ThemeManager.Brush("PanelAltBrush", Color.FromRgb(0x15, 0x21, 0x38));

        // ---- 1. reserve the legend strip at the bottom ----
        double plotHeight = h - LegendHeight;
        if (plotHeight < 24) return;

        // ---- 2. measure labels and values so both columns have a fixed width ----
        double labelWidth = 0;
        double valueWidth = 0;
        var labels = new FormattedText[bars.Count];
        var values = new FormattedText[bars.Count];
        for (int i = 0; i < bars.Count; i++)
        {
            var (label, rx, tx) = bars[i];
            labels[i] = Text(label, LabelFontSize, labelBrush);
            labels[i].MaxTextWidth = LabelMaxWidth;
            labels[i].MaxLineCount = 1;
            labels[i].Trimming = TextTrimming.CharacterEllipsis;
            labelWidth = Math.Max(labelWidth, labels[i].Width);

            values[i] = Text(ValueText(rx, tx), ValueFontSize, valueBrush);
            values[i].MaxTextWidth = 220;
            values[i].MaxLineCount = 1;
            valueWidth = Math.Max(valueWidth, values[i].Width);
        }
        labelWidth = Math.Min(labelWidth, LabelMaxWidth);

        double barLeft = labelWidth + 12;
        double barRight = w - valueWidth - ValueGap;
        double barSpan = barRight - barLeft;

        // Narrow panel (side-by-side cards): drop the value column and keep the labels readable.
        bool showValues = barSpan > 60 && valueWidth > 0;
        if (!showValues)
        {
            barRight = w - 6;
            barSpan = barRight - barLeft;
        }
        if (barSpan < 20) return;

        // ---- 3. row height fits the remaining space; never draw a row that would be clipped ----
        double rowHeight = Math.Max(MinRowHeight, Math.Min(MaxRowHeight, plotHeight / bars.Count));
        double barThickness = Math.Max(3.5, Math.Min(9, rowHeight * 0.26));

        double maxValue = 1;
        foreach (var bar in bars) maxValue = Math.Max(maxValue, Math.Max(bar.rx, bar.tx));

        for (int i = 0; i < bars.Count; i++)
        {
            double rowTop = i * rowHeight;
            if (rowTop + rowHeight > plotHeight + 0.5) break; // no clipped trailing row
            double center = rowTop + rowHeight / 2;

            // label (vertically centred on the row)
            double labelY = center - labels[i].Height / 2;
            dc.DrawText(labels[i], new Point(0, labelY));

            // two stacked bars: download above, upload below the centre line
            double rxWidth = Math.Max(0, Math.Min(1, bars[i].rx / maxValue)) * barSpan;
            double txWidth = Math.Max(0, Math.Min(1, bars[i].tx / maxValue)) * barSpan;
            dc.DrawRoundedRectangle(rxBrush, null,
                new Rect(barLeft, center - barThickness - 1.5, rxWidth, barThickness), 2, 2);
            dc.DrawRoundedRectangle(txBrush, null,
                new Rect(barLeft, center + 1.5, txWidth, barThickness), 2, 2);

            if (showValues)
            {
                double valueY = center - values[i].Height / 2;
                dc.DrawText(values[i], new Point(w - valueWidth, valueY));
            }
        }

        // ---- 4. legend pinned to the bottom-right, outside the plot area ----
        var down = Text("↓ 下载", 10, rxBrush);
        var up = Text("↑ 上传", 10, txBrush);
        double legendWidth = down.Width + up.Width + 26;
        var legend = new Rect(w - legendWidth - 2, h - LegendHeight + 2, legendWidth, LegendHeight - 4);
        dc.DrawRoundedRectangle(legendBack, null, legend, 3, 3);
        dc.DrawText(down, new Point(legend.X + 7, legend.Y + (legend.Height - down.Height) / 2));
        dc.DrawText(up, new Point(legend.X + 13 + down.Width, legend.Y + (legend.Height - up.Height) / 2));

        // subtle baseline under the bars so an empty value is still readable
        dc.DrawLine(new Pen(lineBrush, 0.7), new Point(barLeft, 0), new Point(barLeft, plotHeight));
    }

    private static string ValueText(double rx, double tx) =>
        "↓" + ByteFormat.Format(rx) + "  ↑" + ByteFormat.Format(tx);
}
