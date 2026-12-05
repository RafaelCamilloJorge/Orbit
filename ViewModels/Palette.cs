using System.Collections.Generic;
using System.Windows.Media;

namespace TokenGauge.ViewModels;

/// <summary>
/// Shades of white for text, a soft identity hue per item (Claude coral, Codex mint, iPhone blue...)
/// on its orbit, and two warning colors that override the hue: Accent (amber) for attention and
/// agents waiting for you, Danger (red) for critical or errors. Same values as the brushes in App.xaml.
/// </summary>
public static class Palette
{
    public static readonly Brush Fg = Make(0xFF, 0xF2, 0xF2, 0xF6);
    public static readonly Brush FgDim = Make(0xCC, 0xFF, 0xFF, 0xFF);
    public static readonly Brush FgFaint = Make(0x99, 0xFF, 0xFF, 0xFF);
    public static readonly Brush Track = Make(0x2A, 0xFF, 0xFF, 0xFF);
    public static readonly Brush Accent = Make(0xFF, 0xF2, 0xC1, 0x4E);
    public static readonly Brush Danger = Make(0xFF, 0xFF, 0x6B, 0x6B);

    // identity hues: pastel enough to sit on the glass, apart from the amber/red warnings
    public static readonly Brush Claude = Hex("#E8906E");
    public static readonly Brush Codex = Hex("#7DD3C0");
    public static readonly Brush ElevenLabs = Hex("#B39DFF");
    public static readonly Brush Custom = Hex("#9DB4FF");
    public static readonly Brush Phone = Hex("#7FB8FF");
    public static readonly Brush Watch = Hex("#FF9FC6");
    public static readonly Brush Tablet = Hex("#9FE3A0");
    public static readonly Brush Air = Hex("#6FD0F2");
    public static readonly Brush Light = Hex("#E9E38A");
    public static readonly Brush Fan = Hex("#8FE3C8");
    public static readonly Brush Plug = Hex("#A9C1FF");
    public static readonly Brush Sensor = Hex("#C7B8FF");

    public static readonly Brush Headphones = Hex("#B8E986");
    public static readonly Brush Peripheral = Hex("#E0C9A6");

    /// <summary>The default hue of a battery, by what the device is.</summary>
    public static Brush ForDevice(Batteries.DeviceClass c) => c switch
    {
        Batteries.DeviceClass.Phone => Phone,
        Batteries.DeviceClass.Watch => Watch,
        Batteries.DeviceClass.Tablet => Tablet,
        Batteries.DeviceClass.Headphones => Headphones,
        Batteries.DeviceClass.Peripheral => Peripheral,
        _ => Custom,
    };

    /// <summary>The default hue of a smart home device, by what it is.</summary>
    public static Brush ForHome(SmartHome.HomeDeviceType t) => t switch
    {
        SmartHome.HomeDeviceType.Air => Air,
        SmartHome.HomeDeviceType.Light => Light,
        SmartHome.HomeDeviceType.Fan => Fan,
        SmartHome.HomeDeviceType.Sensor => Sensor,
        _ => Plug,
    };

    /// <summary>Pastel hues for items with no color of their own, apart from the amber/red warnings.</summary>
    static readonly string[] AutoHues =
    {
        "#9DB4FF", "#F4A6C6", "#A6E3B8", "#F7C59F", "#B9A6F7", "#8FD3E8", "#E8D58F", "#C6E38F", "#F2A7A0", "#A0C4F2",
    };

    /// <summary>A pastel hue picked by the item's id: stable across runs and reordering (FNV-1a of the key).</summary>
    public static string AutoHex(string key)
    {
        uint h = 2166136261;
        foreach (char ch in key) { h ^= ch; h *= 16777619; }
        return AutoHues[h % (uint)AutoHues.Length];
    }

    static Dictionary<string, Brush>? _cache;

    /// <summary>"#RRGGBB" or "#AARRGGBB" to a frozen brush; white if it can't be read.</summary>
    public static Brush Hex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Fg;
        var cache = _cache ??= new Dictionary<string, Brush>();
        lock (cache)
        {
            if (cache.TryGetValue(hex, out var b)) return b;
            try { b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); }
            catch { b = Fg; }
            return cache[hex] = b;
        }
    }

    /// <summary>The traveled part of an orbit in the item's hue: a little softer than the dot.</summary>
    public static Brush Soft(Brush hue)
    {
        if (hue is not SolidColorBrush s) return FgDim;
        var c = s.Color;
        return Make((byte)(c.A * 0.7), c.R, c.G, c.B);
    }

    public enum Level { Normal, Attention, Critical }

    /// <summary>"mono" style: no identity hues, only white (and the amber/red warnings).</summary>
    public static bool Monochrome { get; set; }

    /// <summary>The item's own color, or white in the monochrome style.</summary>
    public static Brush Identity(Brush hue) => Monochrome ? Fg : hue;

    /// <summary>Percentages here are always what is LEFT (0..100): the limit, credits or battery you still have.</summary>
    public static Level ForLimit(double remainingPercent) =>
        remainingPercent <= 5 ? Level.Critical : remainingPercent <= 20 ? Level.Attention : Level.Normal;

    public static Level ForBattery(double remainingPercent, bool charging) =>
        charging ? Level.Normal : remainingPercent <= 15 ? Level.Critical : remainingPercent <= 30 ? Level.Attention : Level.Normal;

    /// <summary>The dot color: the item's hue, unless the state asks for attention.</summary>
    public static Brush Dot(Level l, Brush? hue = null) => l switch { Level.Critical => Danger, Level.Attention => Accent, _ => Monochrome ? Fg : hue ?? Fg };

    /// <summary>The traveled part of the orbit line.</summary>
    public static Brush Arc(Level l, Brush? hue = null) => l switch { Level.Critical => Danger, Level.Attention => Accent, _ => hue is null || Monochrome ? FgDim : Soft(hue) };

    static Brush Make(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
