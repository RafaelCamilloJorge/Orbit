using System.Net.Http;
using System.Text.Json.Nodes;
using TokenGauge.Config;
using TokenGauge.Connectors;
using TokenGauge.SmartHome;

namespace Orbit.Tests;

/// <summary>Phase 2: Tuya, Home Assistant and plain HTTP devices, against fake servers. Nothing reaches a real device.</summary>
public static class HomeTests
{
    static string Ok(string result) => $"{{\"success\":true,\"result\":{result}}}";

    public static void Run()
    {
        Console.WriteLine("Fase 2 · casa");
        Tuya();
        HomeAssistant();
        Http();
        OldItems();
    }

    static void Tuya()
    {
        var fake = new FakeHttp()
            .On("GET", "/v1.0/token", Ok("{\"access_token\":\"tok\",\"expire_time\":7200}"))
            .On("GET", "/associated-users/devices", Ok("""
                {"devices":[
                  {"id":"plug1","name":"Ar quarto","category":"cz"},
                  {"id":"lamp1","name":"Luz da sala","category":"dj"},
                  {"id":"ac1","name":"Ar da sala","category":"kt"},
                  {"id":"hub1","name":"Controle","category":"wnykq"},
                  {"id":"cam1","name":"Câmera","category":"sp"}
                ],"has_more":false}
                """))
            .On("GET", "/v2.0/infrareds/hub1/remotes", Ok("""[{"remote_id":"ir1","remote_name":"Ar do quarto","category_id":5},{"remote_id":"tv1","remote_name":"TV","category_id":2}]"""))
            .On("GET", "/devices/lamp1/functions", Ok("""
                {"functions":[
                  {"code":"switch_led","type":"Boolean","values":"{}"},
                  {"code":"bright_value_v2","type":"Integer","values":"{\"min\":10,\"max\":1000,\"scale\":0,\"step\":1}"}
                ]}
                """))
            .On("GET", "/devices/ac1/functions", Ok("""
                {"functions":[
                  {"code":"switch","type":"Boolean","values":"{}"},
                  {"code":"temp_set","type":"Integer","values":"{\"min\":160,\"max\":300,\"scale\":1,\"step\":5}"}
                ]}
                """))
            .On("GET", "/devices/ac1/status", Ok("""[{"code":"switch","value":true},{"code":"temp_set","value":235}]"""))
            .On("GET", "/devices/lamp1/status", Ok("""[{"code":"switch_led","value":true},{"code":"bright_value_v2","value":505}]"""))
            .On("POST", "/commands", Ok("true"))
            .On("POST", "/air-conditioners/ir1/command", Ok("true"));

        var home = new TuyaHome(new TuyaClient(fake.Client(), new TuyaCredentials("id", "secret", "https://tuya.test")));
        var list = home.ListAsync(default).GetAwaiter().GetResult();
        Check.Eq(list.Count, 4, "Tuya: lista ar IR, ar Wi-Fi, lâmpada e tomada (sem câmera nem TV)");
        Check.Eq(list[0].Id, "ir1", "Tuya: ar infravermelho primeiro");
        Check.That(list[0].Caps.HasFlag(HomeCapability.StateUnknown), "Tuya: infravermelho tem estado desconhecido");
        Check.That(list.Any(d => d.Id == "lamp1" && d.Type == HomeDeviceType.Light), "Tuya: lâmpada reconhecida");
        Check.That(list.Any(d => d.Id == "plug1" && d.Type == HomeDeviceType.Plug), "Tuya: tomada reconhecida");

        // Picking a device reads its functions only.
        var lamp = list.First(d => d.Id == "lamp1");
        var (lampData, lampCaps) = home.ResolveAsync(lamp, default).GetAwaiter().GetResult();
        Check.That(lampCaps.HasFlag(HomeCapability.Brightness), "Tuya: lâmpada com brilho");
        Check.Eq(lampData.GetValueOrDefault("switchCode"), "switch_led", "Tuya: código de liga/desliga da lâmpada");
        Check.Eq(fake.Requests.Count(r => r.Method == "POST"), 0, "Tuya: listar e conferir não enviam comando");

        var ac = list.First(d => d.Id == "ac1");
        var (acData, acCaps) = home.ResolveAsync(ac, default).GetAwaiter().GetResult();
        Check.That(acCaps.HasFlag(HomeCapability.Temperature), "Tuya: ar Wi-Fi com temperatura");
        Check.Eq(acData.GetValueOrDefault("tempMin"), "16", "Tuya: mínimo 16° (escala 1)");

        var acTarget = new HomeTarget("ac1", "Ar da sala", HomeDeviceType.Air, acCaps, acData);
        var acState = home.GetAsync(acTarget, default).GetAwaiter().GetResult();
        Check.Near(acState.Target, 23.5, "Tuya: lê 23,5° com escala 1");
        home.SendAsync(acTarget, new SetTarget(24), default).GetAwaiter().GetResult();
        Check.That(fake.Sent("POST", "/devices/ac1/commands").LastOrDefault()?.Contains("\"temp_set\",\"value\":240") == true, "Tuya: envia 24° como 240");

        var lampTarget = new HomeTarget("lamp1", "Luz", HomeDeviceType.Light, lampCaps, lampData);
        Check.Near(home.GetAsync(lampTarget, default).GetAwaiter().GetResult().Brightness, 50, "Tuya: brilho 505 de 10–1000 é 50%", 0.5);
        home.SendAsync(lampTarget, new SetPower(false), default).GetAwaiter().GetResult();
        Check.That(fake.Sent("POST", "/devices/lamp1/commands").LastOrDefault()?.Contains("\"switch_led\",\"value\":false") == true, "Tuya: desliga a lâmpada pelo código certo");

        var ir = list[0];
        home.SendAsync(new HomeTarget(ir.Id, ir.Name, ir.Type, ir.Caps, ir.Data), new SetPower(true), default).GetAwaiter().GetResult();
        Check.That(fake.Sent("POST", "/air-conditioners/ir1/command").LastOrDefault()?.Contains("\"power\",\"value\":1") == true, "Tuya: liga o ar infravermelho");
    }

    static void HomeAssistant()
    {
        var states = """
            [
              {"entity_id":"light.sala","state":"on","attributes":{"friendly_name":"Luz da sala","brightness":128,"supported_color_modes":["brightness"]}},
              {"entity_id":"switch.cafeteira","state":"off","attributes":{"friendly_name":"Cafeteira","device_class":"outlet"}},
              {"entity_id":"climate.quarto","state":"cool","attributes":{"friendly_name":"Ar do quarto","temperature":22,"current_temperature":26.5}},
              {"entity_id":"sensor.umidade","state":"61","attributes":{"friendly_name":"Umidade","device_class":"humidity","unit_of_measurement":"%"}},
              {"entity_id":"sun.sun","state":"above_horizon","attributes":{}},
              {"entity_id":"sensor.ultimo_boot","state":"2026-12-01","attributes":{"device_class":"timestamp"}}
            ]
            """;
        var fake = new FakeHttp()
            .On("GET", "/api/states", states)
            .On("GET", "/api/states/climate.quarto", """{"entity_id":"climate.quarto","state":"cool","attributes":{"temperature":22,"current_temperature":26.5}}""")
            .On("GET", "/api/states/sensor.umidade", """{"entity_id":"sensor.umidade","state":"61","attributes":{"unit_of_measurement":"%"}}""")
            .On("POST", "/api/services/", "[]");
        var ha = new HomeAssistantHome(new HomeAssistantClient(fake.Client(), "http://ha.test:8123/", "token"));
        var list = ha.ListAsync(default).GetAwaiter().GetResult();
        Check.Eq(list.Count, 4, "HA: luz, tomada, ar e umidade (sem sol nem data)");
        Check.Eq(list.Last().Type, HomeDeviceType.Sensor, "HA: sensores por último");
        Check.That(list.First(d => d.Id == "light.sala").Caps.HasFlag(HomeCapability.Brightness), "HA: luz com brilho");
        Check.Eq(list.First(d => d.Id == "switch.cafeteira").Type, HomeDeviceType.Plug, "HA: tomada pelo device_class");
        Check.That(fake.Requests.All(r => r.Method == "GET"), "HA: listar só lê");

        var climate = new HomeTarget("climate.quarto", "Ar", HomeDeviceType.Air, HomeCapability.OnOff | HomeCapability.Temperature,
            new Dictionary<string, string> { ["domain"] = "climate" });
        var st = ha.GetAsync(climate, default).GetAwaiter().GetResult();
        Check.That(st.On == true, "HA: 'cool' é ligado");
        Check.Near(st.Target, 22, "HA: temperatura alvo");
        Check.Near(st.Current, 26.5, "HA: temperatura atual");
        ha.SendAsync(climate, new SetTarget(23), default).GetAwaiter().GetResult();
        Check.That(fake.Sent("POST", "/api/services/climate/set_temperature").LastOrDefault()?.Contains("\"temperature\":23") == true, "HA: set_temperature 23");
        ha.SendAsync(climate, new SetPower(false), default).GetAwaiter().GetResult();
        Check.Eq(fake.Sent("POST", "/api/services/climate/turn_off").Count, 1, "HA: turn_off");

        var light = new HomeTarget("light.sala", "Luz", HomeDeviceType.Light, HomeCapability.OnOff | HomeCapability.Brightness,
            new Dictionary<string, string> { ["domain"] = "light" });
        ha.SendAsync(light, new SetBrightness(70), default).GetAwaiter().GetResult();
        Check.That(fake.Sent("POST", "/api/services/light/turn_on").LastOrDefault()?.Contains("\"brightness_pct\":70") == true, "HA: brilho 70%");

        var hum = ha.GetAsync(new HomeTarget("sensor.umidade", "Umidade", HomeDeviceType.Sensor, HomeCapability.Reading, new Dictionary<string, string>()), default).GetAwaiter().GetResult();
        Check.Near(hum.Reading, 61, "HA: leitura do sensor");
        Check.Eq(hum.Unit, " %", "HA: unidade");

        var refused = new FakeHttp().On("GET", "/api/states", "{}", System.Net.HttpStatusCode.Unauthorized);
        Check.Throws(() => new HomeAssistantHome(new HomeAssistantClient(refused.Client(), "http://ha.test", "x")).ListAsync(default).GetAwaiter().GetResult(),
            "HA: token recusado vira erro amigável");
    }

    static void Http()
    {
        Check.Eq(HttpHome.ReadOn("""{"ison":true,"power":0}""", "ison", null), true, "HTTP: Shelly ison");
        Check.Eq(HttpHome.ReadOn("""{"POWER":"OFF"}""", "POWER", null), false, "HTTP: Tasmota POWER OFF");
        Check.Eq(HttpHome.ReadOn("ON", null, null), true, "HTTP: resposta em texto puro");
        Check.Eq(HttpHome.ReadOn("""{"state":"aberto"}""", "state", "aberto"), true, "HTTP: valor personalizado");
        Check.Eq(HttpHome.ReadOn("""{"x":1}""", "y", null), null, "HTTP: campo ausente é desconhecido");

        var fake = new FakeHttp().On("GET", "/relay/0?turn=on", """{"ison":true}""").On("GET", "/relay/0", """{"ison":true}""");
        var http = new HttpHome(fake.Client(), _ => null);
        var target = new HomeTarget("http", "Tomada", HomeDeviceType.Plug, HomeCapability.OnOff, new Dictionary<string, string>
        {
            ["onUrl"] = "http://shelly.test/relay/0?turn=on", ["offUrl"] = "http://shelly.test/relay/0?turn=off",
            ["statusUrl"] = "http://shelly.test/relay/0", ["statusPath"] = "ison",
        });
        http.SendAsync(target, new SetPower(true), default).GetAwaiter().GetResult();
        Check.That(fake.Requests.Any(r => r.Url.EndsWith("turn=on")), "HTTP: chama o endereço de ligar");
        Check.That(http.GetAsync(target, default).GetAwaiter().GetResult().On == true, "HTTP: lê o estado");

        // The connector's test only reads the status URL.
        var connector = new HttpHomeConnector();
        var draft = new ConnectionDraft { Connector = "httphome" };
        foreach (var (k, v) in target.Data) draft.Values[k] = v;
        draft.Values["name"] = "Tomada da mesa";
        draft.Values["type"] = "Plug";
        fake.Requests.Clear();
        var result = connector.TestAsync(draft, new MemorySecrets(), fake.Client(), default).GetAwaiter().GetResult();
        Check.That(result.Ok && result.Devices?.Count == 1, "HTTP: o teste devolve o aparelho");
        Check.That(fake.Requests.All(r => !r.Url.Contains("turn=")), "HTTP: o teste não liga nem desliga");
    }

    /// <summary>Items saved before the generic smart home (the Smart Life "Ar quarto") keep working.</summary>
    static void OldItems()
    {
        var old = new ItemConfig { Device = "plug1", Name = "Ar quarto", Data = new() { ["kind"] = "device", ["switchCode"] = "switch_1" } };
        var t = HomeItems.Target(old);
        Check.Eq(t.Type, HomeDeviceType.Air, "item antigo: ar-condicionado");
        Check.That(t.Caps == HomeCapability.OnOff, "item antigo: só liga e desliga");
        var ir = HomeItems.Target(new ItemConfig { Device = "ir", Data = new() { ["kind"] = "infrared" } });
        Check.That(ir.Caps.HasFlag(HomeCapability.StateUnknown), "item antigo infravermelho: estado desconhecido");
    }
}

/// <summary>A secret store that lives only in memory.</summary>
public sealed class MemorySecrets : ISecretStore
{
    readonly Dictionary<string, string> _d = new();
    public string? Get(string connectionId, string key) => _d.GetValueOrDefault(connectionId + "/" + key);
    public void Set(string connectionId, string key, string? value) { if (value == null) _d.Remove(connectionId + "/" + key); else _d[connectionId + "/" + key] = value; }
    public void RemoveAll(string connectionId) { foreach (var k in _d.Keys.Where(k => k.StartsWith(connectionId + "/")).ToList()) _d.Remove(k); }
}
