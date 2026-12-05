using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Providers;

namespace TokenGauge.SmartHome;

/// <summary>
/// The Tuya cloud behind Smart Life: Wi-Fi air conditioners, plugs, switches, lights and fans, and air
/// conditioners on an infrared hub. Item data: kind (device|infrared), hubId, switchCode, and optionally
/// tempCode/tempScale/tempMin/tempMax and brightCode/brightMin/brightMax.
/// </summary>
public sealed class TuyaHome(TuyaClient tuya) : IHomeSource
{
    const int InfraredAcCategory = 5;
    static readonly string[] AcCategories = { "kt", "ktkzq" };
    static readonly string[] PlugCategories = { "cz", "pc" };
    static readonly string[] SwitchCategories = { "kg", "tdq" };
    static readonly string[] LightCategories = { "dj", "dd", "xdd", "fwd", "dc", "tgq" };
    static readonly string[] FanCategories = { "fs", "fsd" };
    static readonly string[] HubCategories = { "wnykq", "wsdykq", "hwktwkq" };
    static readonly string[] SwitchCodes = { "switch", "power", "switch_on", "switch_led", "switch_1" };
    static readonly string[] TempCodes = { "temp_set", "temp_set_f" };
    static readonly string[] BrightCodes = { "bright_value_v2", "bright_value", "bright_value_1" };

    sealed record Device(string Id, string Name, string Category, string? GatewayId);

    /// <summary>The free plan has a monthly quota: the widget reads a device at most every 10 minutes.</summary>
    public TimeSpan PollInterval => TimeSpan.FromMinutes(10);

    /// <summary>Air conditioners first, then lights, fans, plugs and switches.</summary>
    public async Task<IReadOnlyList<HomeDevice>> ListAsync(CancellationToken ct)
    {
        var devices = await ListDevicesAsync(ct).ConfigureAwait(false);
        var found = new List<HomeDevice>();
        TuyaException? hubError = null;

        // Infrared: ask each hub for its remotes. Some accounts also list the remote as its own device.
        var hubs = devices.Where(d => HubCategories.Contains(d.Category)).Select(d => d.Id)
            .Concat(devices.Where(d => d.Category.StartsWith("infrared_", StringComparison.Ordinal) && d.GatewayId != null)
                .Select(d => d.GatewayId!))
            .Distinct().ToList();
        foreach (var hub in hubs)
        {
            try
            {
                if (await tuya.GetAsync($"/v2.0/infrareds/{Esc(hub)}/remotes", ct).ConfigureAwait(false) is not JsonArray remotes) continue;
                foreach (var r in remotes)
                {
                    if (J.Num(r?["category_id"]) != InfraredAcCategory || J.Str(r?["remote_id"]) is not { Length: > 0 } id) continue;
                    found.Add(Infrared(id, hub, J.Str(r?["remote_name"])));
                }
            }
            catch (TuyaException ex) { hubError = ex; }
        }
        foreach (var d in devices.Where(d => d.Category == "infrared_ac" && d.GatewayId != null))
            if (found.All(f => f.Id != d.Id)) found.Add(Infrared(d.Id, d.GatewayId!, d.Name));

        void Add(IEnumerable<Device> list, HomeDeviceType type, string description)
        {
            foreach (var d in list)
                found.Add(new HomeDevice(d.Id, d.Name, type, HomeCapability.OnOff, description,
                    new Dictionary<string, string> { ["kind"] = "device", ["category"] = d.Category }));
        }
        Add(devices.Where(d => AcCategories.Contains(d.Category)), HomeDeviceType.Air, "ar-condicionado Wi-Fi");

        // Don't hide "the infrared API isn't authorized" behind a list of unrelated plugs.
        if (found.Count == 0 && hubError != null) throw hubError;

        Add(devices.Where(d => LightCategories.Contains(d.Category)), HomeDeviceType.Light, "lâmpada");
        Add(devices.Where(d => FanCategories.Contains(d.Category)), HomeDeviceType.Fan, "ventilador");
        Add(devices.Where(d => PlugCategories.Contains(d.Category)), HomeDeviceType.Plug, "tomada");
        Add(devices.Where(d => SwitchCategories.Contains(d.Category)), HomeDeviceType.Switch, "interruptor");
        return found;
    }

    static HomeDevice Infrared(string id, string hub, string? name) => new(
        id, string.IsNullOrWhiteSpace(name) ? "Ar-condicionado" : name!, HomeDeviceType.Air,
        HomeCapability.OnOff | HomeCapability.Temperature | HomeCapability.StateUnknown, "controle infravermelho",
        new Dictionary<string, string> { ["kind"] = "infrared", ["hubId"] = hub, ["tempMin"] = "16", ["tempMax"] = "30" });

    async Task<List<Device>> ListDevicesAsync(CancellationToken ct)
    {
        var list = new List<Device>();
        string? cursor = null;
        for (int page = 0; page < 20; page++)
        {
            // Query keys must be in alphabetical order for the signature.
            var query = (cursor == null ? "" : $"last_row_key={cursor}&") + "size=50";
            var result = await tuya.GetAsync("/v1.0/iot-01/associated-users/devices?" + query, ct).ConfigureAwait(false);

            foreach (var d in result?["devices"] as JsonArray ?? new JsonArray())
            {
                if (J.Str(d?["id"]) is not { Length: > 0 } id) continue;
                var gateway = J.Str(d?["gateway_id"]);
                list.Add(new Device(id, J.Str(d?["name"]) ?? id, J.Str(d?["category"]) ?? "",
                    string.IsNullOrEmpty(gateway) ? null : gateway));
            }

            var next = J.Str(result?["last_row_key"]);
            bool more = result?["has_more"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            if (!more || string.IsNullOrEmpty(next) || next == cursor) break;
            cursor = next;
        }
        return list;
    }

    /// <summary>
    /// Before saving a Wi-Fi device: which on/off, temperature and brightness codes it uses, and their ranges.
    /// Reads the device's function list only; sends no command. Returns the data plus the capabilities found.
    /// </summary>
    public async Task<(Dictionary<string, string> Data, HomeCapability Caps)> ResolveAsync(HomeDevice device, CancellationToken ct)
    {
        var data = new Dictionary<string, string>(device.Data);
        if (data.GetValueOrDefault("kind") == "infrared") return (data, device.Caps);

        var result = await DeviceCallAsync(device.Id, "functions", null, ct).ConfigureAwait(false);
        var functions = (result?["functions"] as JsonArray ?? new JsonArray()).OfType<JsonNode>().ToList();
        string? Find(string[] codes, string type) => codes.FirstOrDefault(c => functions.Any(f =>
            string.Equals(J.Str(f["code"]), c, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(J.Str(f["type"]), type, StringComparison.OrdinalIgnoreCase)));

        var caps = HomeCapability.None;
        if (Find(SwitchCodes, "Boolean") is { } sw) { data["switchCode"] = sw; caps |= HomeCapability.OnOff; }
        else throw new TuyaException("Este aparelho não tem um comando de liga/desliga que eu conheça");

        // Integer functions describe their range in "values": {"min":16,"max":30,"scale":0,"step":1}
        JsonNode? Range(string code)
        {
            var f = functions.First(f => string.Equals(J.Str(f["code"]), code, StringComparison.OrdinalIgnoreCase));
            try { return J.Str(f["values"]) is { } v ? JsonNode.Parse(v) : f["values"]; } catch { return null; }
        }
        if (Find(TempCodes, "Integer") is { } temp && Range(temp) is { } tr)
        {
            data["tempCode"] = temp;
            data["tempScale"] = (J.Num(tr["scale"]) ?? 0).ToString(CultureInfo.InvariantCulture);
            double div = Math.Pow(10, J.Num(tr["scale"]) ?? 0);
            data["tempMin"] = ((J.Num(tr["min"]) ?? 16) / div).ToString(CultureInfo.InvariantCulture);
            data["tempMax"] = ((J.Num(tr["max"]) ?? 30) / div).ToString(CultureInfo.InvariantCulture);
            caps |= HomeCapability.Temperature;
        }
        if (Find(BrightCodes, "Integer") is { } bright && Range(bright) is { } br)
        {
            data["brightCode"] = bright;
            data["brightMin"] = (J.Num(br["min"]) ?? 10).ToString(CultureInfo.InvariantCulture);
            data["brightMax"] = (J.Num(br["max"]) ?? 1000).ToString(CultureInfo.InvariantCulture);
            caps |= HomeCapability.Brightness;
        }
        return (data, caps);
    }

    public async Task<HomeState> GetAsync(HomeTarget device, CancellationToken ct)
    {
        if (device.Get("kind") == "infrared")
        {
            var ac = await tuya.GetAsync($"/v2.0/infrareds/{Esc(device.Get("hubId")!)}/remotes/{Esc(device.Id)}/ac/status", ct).ConfigureAwait(false);
            return new HomeState
            {
                On = J.Num(ac?["power"]) switch { 1 => true, 0 => false, _ => null },
                Target = J.Num(ac?["temp"]),
            };
        }

        var status = await DeviceCallAsync(device.Id, "status", null, ct).ConfigureAwait(false) as JsonArray;
        JsonNode? Value(string? code) => code == null ? null : status?.FirstOrDefault(s => J.Str(s?["code"]) == code)?["value"];
        bool? on = Value(device.Get("switchCode")) is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        double? target = J.Num(Value(device.Get("tempCode"))) is double t ? t / Math.Pow(10, Num(device, "tempScale") ?? 0) : null;
        double? bright = null;
        if (J.Num(Value(device.Get("brightCode"))) is double raw && Num(device, "brightMin") is double min && Num(device, "brightMax") is double max && max > min)
            bright = Math.Clamp((raw - min) / (max - min) * 100, 0, 100);
        return new HomeState { On = on, Target = target, Brightness = bright };
    }

    public async Task SendAsync(HomeTarget device, HomeCommand command, CancellationToken ct)
    {
        JsonNode? result;
        if (device.Get("kind") == "infrared")
        {
            var (code, value) = command switch
            {
                SetPower p => ("power", p.On ? 1 : 0),
                SetTarget t => ("temp", (int)Math.Round(t.Value)),
                _ => throw new HomeException("Este aparelho não aceita esse comando"),
            };
            result = await tuya.PostAsync($"/v2.0/infrareds/{Esc(device.Get("hubId")!)}/air-conditioners/{Esc(device.Id)}/command",
                new JsonObject { ["code"] = code, ["value"] = value }, ct).ConfigureAwait(false);
        }
        else
        {
            JsonObject cmd = command switch
            {
                SetPower p => new JsonObject { ["code"] = device.Get("switchCode"), ["value"] = p.On },
                SetTarget t when device.Get("tempCode") is { } tc =>
                    new JsonObject { ["code"] = tc, ["value"] = (int)Math.Round(t.Value * Math.Pow(10, Num(device, "tempScale") ?? 0)) },
                SetBrightness b when device.Get("brightCode") is { } bc && Num(device, "brightMin") is double min && Num(device, "brightMax") is double max =>
                    new JsonObject { ["code"] = bc, ["value"] = (int)Math.Round(min + (max - min) * Math.Clamp(b.Percent, 0, 100) / 100) },
                _ => throw new HomeException("Este aparelho não aceita esse comando"),
            };
            result = await DeviceCallAsync(device.Id, "commands", () => new JsonObject { ["commands"] = new JsonArray(cmd) }, ct).ConfigureAwait(false);
        }

        if (result is JsonValue r && r.TryGetValue<bool>(out var accepted) && !accepted)
            throw new TuyaException("O aparelho não aceitou o comando");
    }

    static double? Num(HomeTarget d, string key) =>
        double.TryParse(d.Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>The same calls exist under two services; which one works depends on what the project authorized.</summary>
    async Task<JsonNode?> DeviceCallAsync(string id, string action, Func<JsonObject>? body, CancellationToken ct)
    {
        Task<JsonNode?> Call(string prefix)
        {
            var path = $"{prefix}/devices/{Esc(id)}/{action}";
            return body == null ? tuya.GetAsync(path, ct) : tuya.PostAsync(path, body(), ct);
        }

        try { return await Call("/v1.0/iot-03").ConfigureAwait(false); }
        catch (TuyaException ex) when (ex.IsApiNotAuthorized) { return await Call("/v1.0").ConfigureAwait(false); }
    }

    static string Esc(string s) => Uri.EscapeDataString(s);
}
