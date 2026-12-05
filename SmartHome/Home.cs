using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TokenGauge.SmartHome;

/// <summary>What a device can do. A device may have several (an air conditioner: on/off + temperature).</summary>
[Flags]
public enum HomeCapability
{
    None = 0,
    OnOff = 1,
    /// <summary>A target temperature that can be set (air conditioner, thermostat).</summary>
    Temperature = 2,
    /// <summary>0..100 %.</summary>
    Brightness = 8,
    /// <summary>A value that is only read (temperature, humidity, power).</summary>
    Reading = 16,
    /// <summary>Commands are one-way (infrared): the shown state is just the last command sent.</summary>
    StateUnknown = 32,
}

public enum HomeDeviceType { Air, Plug, Light, Fan, Switch, Sensor, Other }

/// <summary>A device as listed by a service, for the user to pick. <see cref="Data"/> is what the service needs to find it again.</summary>
public sealed record HomeDevice(string Id, string Name, HomeDeviceType Type, HomeCapability Caps, string Description, Dictionary<string, string> Data);

/// <summary>The device the widget shows: its id plus what was saved when it was picked.</summary>
public sealed record HomeTarget(string Id, string Name, HomeDeviceType Type, HomeCapability Caps, IReadOnlyDictionary<string, string> Data)
{
    public string? Get(string key) => Data.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : null;
}

/// <summary>What a service knows about a device right now. null = it doesn't say.</summary>
public sealed class HomeState
{
    public bool? On { get; init; }
    public double? Target { get; init; }
    public double? Current { get; init; }
    /// <summary>0..100</summary>
    public double? Brightness { get; init; }
    public double? Reading { get; init; }
    public string? Unit { get; init; }
}

public abstract record HomeCommand;
public sealed record SetPower(bool On) : HomeCommand;
public sealed record SetTarget(double Value) : HomeCommand;
public sealed record SetBrightness(double Percent) : HomeCommand;

/// <summary>A friendly, user-facing failure from any smart home service.</summary>
public class HomeException(string message) : Exception(message);

/// <summary>One smart home service (Tuya, Home Assistant, Hue…). Listing and reading never change a device.</summary>
public interface IHomeSource
{
    Task<IReadOnlyList<HomeDevice>> ListAsync(CancellationToken ct);
    Task<HomeState> GetAsync(HomeTarget device, CancellationToken ct);
    /// <summary>Always an explicit value (on, off, 24°), never "toggle", so repeating it is harmless.</summary>
    Task SendAsync(HomeTarget device, HomeCommand command, CancellationToken ct);
    /// <summary>How often the state may be read without hurting a quota (the free Tuya plan has a monthly one).</summary>
    TimeSpan PollInterval => TimeSpan.FromMinutes(2);
}

public static class HomeTypes
{
    public static string Glyph(HomeDeviceType t) => t switch
    {
        HomeDeviceType.Light => "", // lightbulb
        HomeDeviceType.Fan => "",
        HomeDeviceType.Sensor => "",
        _ => "", // power
    };

    public static string Describe(HomeDeviceType t) => t switch
    {
        HomeDeviceType.Air => "ar-condicionado",
        HomeDeviceType.Plug => "tomada",
        HomeDeviceType.Light => "lâmpada",
        HomeDeviceType.Fan => "ventilador",
        HomeDeviceType.Switch => "interruptor",
        HomeDeviceType.Sensor => "sensor",
        _ => "aparelho",
    };

    public static HomeDeviceType Parse(string? s) => Enum.TryParse<HomeDeviceType>(s, true, out var t) ? t : HomeDeviceType.Other;
    public static HomeCapability ParseCaps(string? s) => Enum.TryParse<HomeCapability>(s, true, out var c) ? c : HomeCapability.OnOff;
}
