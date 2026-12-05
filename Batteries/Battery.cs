using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Apple;

namespace TokenGauge.Batteries;

/// <summary>What kind of device a battery belongs to: decides its icon, color and place in the list.</summary>
public enum DeviceClass { Phone, Watch, Tablet, Computer, Headphones, Peripheral, Other }

/// <summary>One device's battery, from any source. <see cref="Level"/> is 0..100, null when the source doesn't know.</summary>
public sealed record BatteryReading(
    string Id, string Name, DeviceClass Class, double? Level,
    bool Charging = false, bool Full = false, bool Online = true,
    DateTimeOffset? ReadAt = null, string? Model = null);

/// <summary>Anything that can tell battery levels: iCloud, the PC's Bluetooth, Home Assistant, a phone that sends its own.</summary>
public interface IBatterySource
{
    /// <summary>Short name for "Bateria via …".</summary>
    string Via { get; }
    Task<IReadOnlyList<BatteryReading>> ReadAsync(CancellationToken ct);
    TimeSpan PollInterval => TimeSpan.FromMinutes(5);
}

public static class DeviceClasses
{
    public static DeviceClass Parse(string? s) => Enum.TryParse<DeviceClass>(s, true, out var c) ? c : DeviceClass.Other;

    public static int Order(DeviceClass c) => (int)c;

    /// <summary>A short label for the collapsed ring.</summary>
    public static string Short(DeviceClass c, string name) => c switch
    {
        DeviceClass.Watch => "Watch",
        DeviceClass.Tablet when name.Contains("iPad", StringComparison.OrdinalIgnoreCase) => "iPad",
        _ => FirstWord(name),
    };

    static string FirstWord(string name)
    {
        var w = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;
        return w.Length <= 10 ? w : w[..9] + "…";
    }

    public static string Describe(DeviceClass c) => c switch
    {
        DeviceClass.Phone => "celular",
        DeviceClass.Watch => "relógio",
        DeviceClass.Tablet => "tablet",
        DeviceClass.Computer => "computador",
        DeviceClass.Headphones => "fone",
        DeviceClass.Peripheral => "mouse, teclado ou controle",
        _ => "aparelho",
    };

    /// <summary>A best guess from a name, for sources that don't say what the device is.</summary>
    public static DeviceClass Guess(string name)
    {
        var n = name.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(n.Contains);
        if (Has("watch", "relógio", "relogio", "band", "fitbit", "amazfit")) return DeviceClass.Watch;
        if (Has("ipad", "tablet", "tab ")) return DeviceClass.Tablet;
        if (Has("airpods", "buds", "fone", "headphone", "headset", "earbud", "jbl", "h510", "h848", "wh-", "wf-")) return DeviceClass.Headphones;
        if (Has("mouse", "keyboard", "teclado", "controller", "controle", "gamepad", "pencil", "trackpad")) return DeviceClass.Peripheral;
        if (Has("macbook", "laptop", "notebook")) return DeviceClass.Computer;
        if (Has("iphone", "phone", "pixel", "galaxy", "redmi", "xiaomi", "moto", "celular", "android")) return DeviceClass.Phone;
        return DeviceClass.Other;
    }

    public static DeviceClass FromApple(string appleClass) => appleClass switch
    {
        "iPhone" => DeviceClass.Phone,
        "Watch" => DeviceClass.Watch,
        "iPad" => DeviceClass.Tablet,
        "Mac" => DeviceClass.Computer,
        "Accessory" => DeviceClass.Headphones,
        _ => DeviceClass.Other,
    };
}

/// <summary>iCloud Find My as a battery source. Saves the refreshed session after each read.</summary>
public sealed class ICloudBatteries(ICloudClient client, Action<ICloudState>? sessionChanged) : IBatterySource, IDisposable
{
    public string Via => "iCloud";

    public async Task<IReadOnlyList<BatteryReading>> ReadAsync(CancellationToken ct)
    {
        var devices = await Task.Run(() => client.GetDevicesAsync(ct), ct).ConfigureAwait(false);
        sessionChanged?.Invoke(client.State);
        var now = DateTimeOffset.Now;
        return devices.Select(d => new BatteryReading(
            d.Id, d.Name, DeviceClasses.FromApple(d.DeviceClass), d.Battery is double b ? b * 100 : null,
            Charging: d.IsCharging, Full: d.IsCharged, Online: d.Online, ReadAt: now, Model: d.Model)).ToList();
    }

    public void Dispose() => client.Dispose();
}
