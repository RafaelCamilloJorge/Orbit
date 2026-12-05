using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace TokenGauge.Batteries;

/// <summary>
/// Batteries of devices paired with this PC: headphones, mice, keyboards, controllers. Needs no setup.
/// Two ways, both read-only: the battery Windows already keeps for Bluetooth devices (what Settings shows,
/// mostly headphones), and the standard Battery Service of connected Bluetooth LE devices (mice, keyboards).
/// </summary>
public sealed class BluetoothBatteries : IBatterySource
{
    public string Via => "Bluetooth";
    public TimeSpan PollInterval => TimeSpan.FromMinutes(2);

    public async Task<IReadOnlyList<BatteryReading>> ReadAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        var found = await Task.Run(ReadWindowsProperty, ct).ConfigureAwait(false);
        try
        {
            foreach (var (name, level) in await ReadLowEnergyAsync(ct).ConfigureAwait(false))
                if (!found.Any(f => SameDevice(f.Name, name))) found.Add((name, level));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { App.LogError(ex); }

        return found.Select(f => new BatteryReading("bt:" + f.Name, f.Name, DeviceClasses.Guess(f.Name), f.Level, ReadAt: now))
            .OrderBy(r => DeviceClasses.Order(r.Class)).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    static bool SameDevice(string a, string b) =>
        a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);

    // ── the battery Windows keeps for each Bluetooth device ─────────────────

    const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
    static readonly DevPropKey BatteryKey = new(new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);
    static readonly DevPropKey FriendlyNameKey = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    static readonly DevPropKey DescriptionKey = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);
    static readonly DevPropKey ContainerKey = new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);

    // A headset shows up once per profile: "H510-PRO Hands-Free AG", "H510-PRO Avrcp Transport"…
    static readonly string[] ProfileSuffixes =
    {
        "Hands-Free AG", "Hands-Free", "Viva-voz", "Avrcp Transport", "Transporte de Avrcp", "Stereo", "Estéreo", "Audio", "Áudio",
    };

    [StructLayout(LayoutKind.Sequential)]
    struct DevPropKey(Guid fmtid, uint pid) { public Guid Fmtid = fmtid; public uint Pid = pid; }

    [StructLayout(LayoutKind.Sequential)]
    struct SpDevInfoData { public uint CbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SpDevInfoData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SpDevInfoData data, ref DevPropKey key, out uint type,
        byte[]? buffer, uint size, out uint required, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    static List<(string Name, double Level)> ReadWindowsProperty()
    {
        var byContainer = new Dictionary<string, (string Name, double Level)>();
        var set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == new IntPtr(-1)) return new();
        try
        {
            var data = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                if (Get(set, ref data, BatteryKey) is not { Length: >= 1 } battery) continue;
                var name = Text(Get(set, ref data, FriendlyNameKey)) ?? Text(Get(set, ref data, DescriptionKey));
                if (string.IsNullOrWhiteSpace(name)) continue;
                name = CleanName(name);
                var container = Get(set, ref data, ContainerKey) is { Length: 16 } g ? new Guid(g).ToString() : name;
                byContainer[container] = (name, Math.Clamp((double)battery[0], 0, 100));
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return byContainer.Values.ToList();
    }

    static byte[]? Get(IntPtr set, ref SpDevInfoData data, DevPropKey key)
    {
        SetupDiGetDevicePropertyW(set, ref data, ref key, out _, null, 0, out uint size, 0);
        if (size == 0 || size > 4096) return null;
        var buf = new byte[size];
        return SetupDiGetDevicePropertyW(set, ref data, ref key, out _, buf, size, out _, 0) ? buf : null;
    }

    static string? Text(byte[]? b) => b == null ? null : System.Text.Encoding.Unicode.GetString(b).TrimEnd('\0');

    public static string CleanName(string name)
    {
        foreach (var s in ProfileSuffixes)
            if (name.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return name[..^s.Length].Trim();
        return name.Trim();
    }

    // ── Bluetooth LE Battery Service (0x180F) of connected, paired devices ──

    static async Task<List<(string Name, double Level)>> ReadLowEnergyAsync(CancellationToken ct)
    {
        var list = new List<(string, double)>();
        var infos = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)).AsTask(ct).ConfigureAwait(false);
        foreach (var info in infos)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var dev = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (dev == null || dev.ConnectionStatus != BluetoothConnectionStatus.Connected) continue;
                var services = await dev.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Cached)
                    .AsTask(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0) continue;
                using var service = services.Services[0];
                var chars = await service.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Cached)
                    .AsTask(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (chars.Status != GattCommunicationStatus.Success || chars.Characteristics.Count == 0) continue;
                var read = await chars.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached)
                    .AsTask(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (read.Status != GattCommunicationStatus.Success || read.Value.Length < 1) continue;
                using var reader = DataReader.FromBuffer(read.Value);
                var name = string.IsNullOrWhiteSpace(dev.Name) ? info.Name : dev.Name;
                list.Add((name, Math.Clamp((double)reader.ReadByte(), 0, 100)));
            }
            catch (Exception ex) when (ex is TimeoutException || (ex is not OperationCanceledException && ex is not OutOfMemoryException))
            {
                // A device that is asleep or refuses access is just skipped.
            }
        }
        return list;
    }
}
