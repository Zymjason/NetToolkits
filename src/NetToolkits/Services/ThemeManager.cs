using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace NetToolkits.Services;

public enum ThemeMode
{
    Dark,
    Light,
    System,
}

/// <summary>Swaps the theme dictionary at runtime and notifies custom-drawn controls.</summary>
public static class ThemeManager
{
    private static readonly Uri DarkUri = new("pack://application:,,,/NetToolkits;component/Themes/Dark.xaml", UriKind.Absolute);
    private static readonly Uri LightUri = new("pack://application:,,,/NetToolkits;component/Themes/Light.xaml", UriKind.Absolute);

    private static ResourceDictionary? _palette;

    public static ThemeMode Mode { get; private set; } = ThemeMode.Dark;
    public static bool IsDark { get; private set; } = true;

    /// <summary>Raised after the palette changed so charts and tray icons can redraw.</summary>
    public static event EventHandler? ThemeChanged;

    public static bool SystemPrefersLight => ReadSystemLightPreference();

    public static bool Resolve(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => false,
        ThemeMode.Dark => true,
        _ => !SystemPrefersLight,
    };

    public static void Apply(ThemeMode mode)
    {
        Mode = mode;
        bool dark = Resolve(mode);
        IsDark = dark;
        var app = Application.Current;
        if (app == null) return;

        var uri = dark ? DarkUri : LightUri;
        var next = new ResourceDictionary { Source = uri };

        var dictionaries = app.Resources.MergedDictionaries;
        if (_palette != null) dictionaries.Remove(_palette);
        dictionaries.Insert(0, next);
        _palette = next;

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Re-applies the current mode (used when the OS theme or DPI changes).</summary>
    public static void Refresh()
    {
        if (Mode == ThemeMode.System) Apply(ThemeMode.System);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Colour lookup with a fallback so a control never throws when a key is missing.</summary>
    public static Color Color(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is SolidColorBrush brush) return brush.Color;
        return fallback;
    }

    public static Brush Brush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush)
        {
            if (brush.CanFreeze) brush.Freeze();
            return brush;
        }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }

    private static bool ReadSystemLightPreference()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int i && i != 0;
        }
        catch
        {
            return false;
        }
    }

    public static IEnumerable<string> PaletteKeys() => new[]
    {
        "BgBrush", "PanelBrush", "PanelAltBrush", "LineBrush", "TextBrush", "MutedBrush",
        "RxBrush", "TxBrush", "AccentBrush", "DangerBrush", "HoverBrush",
    };
}
