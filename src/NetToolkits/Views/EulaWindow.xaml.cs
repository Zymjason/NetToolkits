using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace NetToolkits.Views;

/// <summary>Blocking licence gate shown on first start and whenever the EULA version changes.</summary>
public partial class EulaWindow : Window
{
    public bool Accepted { get; private set; }

    public EulaWindow()
    {
        InitializeComponent();
        VersionLabel.Text = "EULA v" + Eula.Version + " · 2026-12";
        Content.Text = Eula.Body;
        Loaded += (_, _) => { UpdateAcceptState(); Scroll.Focus(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { AcceptButton.IsEnabled = false; e.Handled = true; }
        };
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
    }

    private void OnScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e) => UpdateAcceptState();

    private void UpdateAcceptState()
    {
        // The button unlocks only when the last line of the agreement is visible.
        bool atEnd = Scroll.VerticalOffset + Scroll.ViewportHeight >= Scroll.ExtentHeight - 6;
        AcceptButton.IsEnabled = atEnd || Scroll.ExtentHeight <= Scroll.ViewportHeight;
        HintText.Text = AcceptButton.IsEnabled ? "已阅读完毕，可以同意并继续" : "请向下滚动阅读全部条款";
        HintText.Foreground = (Brush)FindResource(AcceptButton.IsEnabled ? "TxBrush" : "MutedBrush");
    }

    private void OnAcceptClick(object sender, RoutedEventArgs e)
    {
        Accepted = true;
        DialogResult = true;
        Close();
    }

    private void OnDeclineClick(object sender, RoutedEventArgs e)
    {
        Accepted = false;
        DialogResult = false;
        Close();
    }
}
