using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Providers;

namespace TokenGauge.SmartHome;

/// <summary>
/// Home Assistant's REST API with a long-lived access token (Profile > Security).
/// https://developers.home-assistant.io/docs/api/rest/
/// It is the bridge to everything else: Xiaomi, Google, Alexa, Zigbee… anything HA already integrates.
/// </summary>
public sealed class HomeAssistantClient(HttpClient http, string baseUrl, string token)
{
    readonly string _base = baseUrl.TrimEnd('/');

    public async Task<JsonNode?> GetAsync(string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _base + path);
        return await SendAsync(req, ct).ConfigureAwait(false);
    }

    public async Task<JsonNode?> PostAsync(string path, JsonObject body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _base + path)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        return await SendAsync(req, ct).ConfigureAwait(false);
    }

    async Task<JsonNode?> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.Unauthorized) throw new HomeException("O token do Home Assistant foi recusado");
        if (res.StatusCode == HttpStatusCode.NotFound) throw new HomeException("O Home Assistant não encontrou esse endereço ou aparelho");
        if (!res.IsSuccessStatusCode) throw new HomeException($"O Home Assistant respondeu {(int)res.StatusCode}");
        try { return text.Length == 0 ? null : JsonNode.Parse(text); }
        catch { throw new HomeException("O endereço não parece ser um Home Assistant"); }
    }

    /// <summary>All entities with their state and attributes.</summary>
    public async Task<List<JsonNode>> StatesAsync(CancellationToken ct) =>
        ((await GetAsync("/api/states", ct).ConfigureAwait(false)) as JsonArray ?? new JsonArray())
        .OfType<JsonNode>().ToList();
}

public sealed class HomeAssistantHome(HomeAssistantClient ha) : IHomeSource
{
    static readonly string[] SwitchDomains = { "switch", "input_boolean" };

    public async Task<IReadOnlyList<HomeDevice>> ListAsync(CancellationToken ct)
    {
        var list = new List<HomeDevice>();
        foreach (var e in await ha.StatesAsync(ct).ConfigureAwait(false))
            if (Describe(e) is { } d) list.Add(d);
        // Things you switch first, then readings.
        return list.OrderBy(d => d.Type == HomeDeviceType.Sensor).ThenBy(d => d.Type).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Which entities make sense in the widget, and what each can do.</summary>
    public static HomeDevice? Describe(JsonNode e)
    {
        if (J.Str(e["entity_id"]) is not { } id) return null;
        var domain = id.Split('.')[0];
        var attrs = e["attributes"];
        var name = J.Str(attrs?["friendly_name"]) ?? id;
        var deviceClass = J.Str(attrs?["device_class"]);
        HomeDeviceType type;
        HomeCapability caps;
        switch (domain)
        {
            case "climate":
                type = HomeDeviceType.Air; caps = HomeCapability.OnOff | HomeCapability.Temperature; break;
            case "light":
                type = HomeDeviceType.Light; caps = HomeCapability.OnOff;
                if (attrs?["supported_color_modes"] is JsonArray modes && modes.Any(m => J.Str(m) != "onoff")) caps |= HomeCapability.Brightness;
                break;
            case "fan":
                type = HomeDeviceType.Fan; caps = HomeCapability.OnOff; break;
            case var s when SwitchDomains.Contains(s):
                type = deviceClass == "outlet" ? HomeDeviceType.Plug : HomeDeviceType.Switch; caps = HomeCapability.OnOff; break;
            case "sensor" when deviceClass is "temperature" or "humidity" or "power" or "energy" or "co2" or "pm25" or "illuminance":
                type = HomeDeviceType.Sensor; caps = HomeCapability.Reading; break;
            default:
                return null;
        }
        return new HomeDevice(id, name, type, caps, $"{HomeTypes.Describe(type)} · {id}",
            new Dictionary<string, string> { ["domain"] = domain });
    }

    public async Task<HomeState> GetAsync(HomeTarget device, CancellationToken ct)
    {
        var e = await ha.GetAsync("/api/states/" + Uri.EscapeDataString(device.Id), ct).ConfigureAwait(false);
        return ReadState(e);
    }

    public static HomeState ReadState(JsonNode? e)
    {
        var state = J.Str(e?["state"]);
        var attrs = e?["attributes"];
        var domain = (J.Str(e?["entity_id"]) ?? "").Split('.')[0];
        if (state is "unavailable" or "unknown") return new HomeState();
        if (domain == "sensor")
            return new HomeState { Reading = J.Num(e?["state"]), Unit = J.Str(attrs?["unit_of_measurement"]) is { } u ? (u.StartsWith('°') ? u[..1] : " " + u) : null };
        double? bright = J.Num(attrs?["brightness"]) is double b ? Math.Round(b / 255 * 100) : null;
        return new HomeState
        {
            On = state != "off",
            Target = domain == "climate" ? J.Num(attrs?["temperature"]) : null,
            Current = domain == "climate" ? J.Num(attrs?["current_temperature"]) : null,
            Brightness = bright,
        };
    }

    public async Task SendAsync(HomeTarget device, HomeCommand command, CancellationToken ct)
    {
        var domain = device.Get("domain") ?? device.Id.Split('.')[0];
        var body = new JsonObject { ["entity_id"] = device.Id };
        string service;
        switch (command)
        {
            case SetPower p:
                service = p.On ? "turn_on" : "turn_off";
                break;
            case SetTarget t when domain == "climate":
                service = "set_temperature";
                body["temperature"] = t.Value;
                break;
            case SetBrightness b when domain == "light":
                service = "turn_on";
                body["brightness_pct"] = (int)Math.Round(Math.Clamp(b.Percent, 1, 100));
                break;
            default:
                throw new HomeException("Este aparelho não aceita esse comando");
        }
        await ha.PostAsync($"/api/services/{domain}/{service}", body, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Any device that takes plain HTTP requests: Shelly, Tasmota, ESPHome, an IFTTT or Home Assistant webhook.
/// The user writes the request that turns it on, the one that turns it off and, optionally, one that reads the state.
/// Item data: onUrl, offUrl, method, statusUrl, statusPath, onValue. Headers live in the secret store.
/// </summary>
public sealed class HttpHome(HttpClient http, Func<string, string?> secret) : IHomeSource
{
    public TimeSpan PollInterval => TimeSpan.FromMinutes(1);

    public Task<IReadOnlyList<HomeDevice>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HomeDevice>>(Array.Empty<HomeDevice>());

    public async Task<HomeState> GetAsync(HomeTarget device, CancellationToken ct)
    {
        if (device.Get("statusUrl") is not { } url) return new HomeState();
        var text = await SendAsync(HttpMethod.Get, url, null, ct).ConfigureAwait(false);
        return new HomeState { On = ReadOn(text, device.Get("statusPath"), device.Get("onValue")) };
    }

    /// <summary>Reads "on" from a status reply: a JSON path, or the whole body when there's no path.</summary>
    public static bool? ReadOn(string body, string? path, string? onValue)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(body); }
        catch { node = JsonValue.Create(body.Trim()); }
        var value = J.At(node, path);
        if (value is null) return null;
        string text = value is JsonValue v && v.TryGetValue<bool>(out var b) ? (b ? "true" : "false") : (J.Str(value) ?? value.ToJsonString()).Trim('"');
        if (!string.IsNullOrWhiteSpace(onValue)) return string.Equals(text, onValue.Trim(), StringComparison.OrdinalIgnoreCase);
        return text.ToLowerInvariant() switch
        {
            "true" or "on" or "1" or "ligado" => true,
            "false" or "off" or "0" or "desligado" => false,
            _ => null,
        };
    }

    public async Task SendAsync(HomeTarget device, HomeCommand command, CancellationToken ct)
    {
        if (command is not SetPower p) throw new HomeException("Este aparelho só liga e desliga");
        var url = (p.On ? device.Get("onUrl") : device.Get("offUrl")) ?? throw new HomeException("Falta o endereço para " + (p.On ? "ligar" : "desligar"));
        var method = string.Equals(device.Get("method"), "POST", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Post : HttpMethod.Get;
        await SendAsync(method, url, p.On ? device.Get("onBody") : device.Get("offBody"), ct).ConfigureAwait(false);
    }

    async Task<string> SendAsync(HttpMethod method, string url, string? body, CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        using var req = new HttpRequestMessage(method, RecipeProvider.Expand(url, secret, now));
        if (method == HttpMethod.Post)
            req.Content = new StringContent(body == null ? "" : RecipeProvider.Expand(body, secret, now), Encoding.UTF8,
                body?.TrimStart().StartsWith('{') == true ? "application/json" : "text/plain");
        foreach (var (name, value) in RecipeProvider.ParseHeaders(secret("headers")))
            req.Headers.TryAddWithoutValidation(name, RecipeProvider.Expand(value, secret, now));
        using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) throw new HomeException($"O aparelho respondeu {(int)res.StatusCode}");
        return text;
    }
}
