using System.Net.Http;
using System.Text.Json.Nodes;
using TokenGauge.Batteries;
using TokenGauge.Connectors;
using TokenGauge.ViewModels;

namespace Orbit.Tests;

/// <summary>Phase 3: batteries from Home Assistant, the local receiver and Bluetooth names. Nothing leaves the PC.</summary>
public static class BatteryTests
{
    public static void Run()
    {
        Console.WriteLine("Fase 3 · baterias");
        HomeAssistant();
        Receiver();
        Names();
        Feeds();
    }

    static void HomeAssistant()
    {
        var states = JsonNode.Parse("""
            [
              {"entity_id":"sensor.pixel_7_battery_level","state":"64","last_updated":"2026-12-02T18:00:00+00:00",
               "attributes":{"friendly_name":"Pixel 7 Battery Level","device_class":"battery","unit_of_measurement":"%"}},
              {"entity_id":"sensor.pixel_7_battery_state","state":"Charging","attributes":{"friendly_name":"Pixel 7 Battery State"}},
              {"entity_id":"sensor.sensor_sala_battery","state":"88","attributes":{"friendly_name":"Sensor da sala Bateria","device_class":"battery","unit_of_measurement":"%"}},
              {"entity_id":"sensor.galaxy_watch_battery_level","state":"unavailable","attributes":{"friendly_name":"Galaxy Watch Battery Level","device_class":"battery","unit_of_measurement":"%"}},
              {"entity_id":"sensor.voltagem","state":"3.1","attributes":{"device_class":"voltage","unit_of_measurement":"V"}}
            ]
            """)!.AsArray().OfType<JsonNode>().ToList();
        var list = HomeAssistantBatteries.Read(states);
        Check.Eq(list.Count, 3, "HA: três baterias (sem a voltagem)");
        var pixel = list.First(b => b.Id == "sensor.pixel_7_battery_level");
        Check.Eq(pixel.Name, "Pixel 7", "HA: nome sem 'Battery Level'");
        Check.Eq(pixel.Class, DeviceClass.Phone, "HA: Pixel é celular");
        Check.Near(pixel.Level, 64, "HA: nível");
        Check.That(pixel.Charging, "HA: carregando pelo sensor irmão");
        Check.That(pixel.ReadAt != null, "HA: hora da leitura");
        Check.Eq(list.First(b => b.Id.Contains("sala")).Name, "Sensor da sala", "HA: nome sem 'Bateria'");
        var watch = list.First(b => b.Id.Contains("watch"));
        Check.That(!watch.Online && watch.Level == null, "HA: indisponível fica offline e sem nível");
        Check.Eq(watch.Class, DeviceClass.Watch, "HA: relógio");
    }

    static void Receiver()
    {
        var r = BatteryReceiver.Shared;
        var token = BatteryReceiver.NewToken();
        Check.That(token.Length == 32, "receptor: código de 32 caracteres");
        r.Configure(new[] { token }, 0); // port 0: any free port, only for the test
        try
        {
            var now = DateTimeOffset.Now;
            Check.That(!r.Accept("GET", "/bateria/" + token, """{"level":50}""", now), "receptor: recusa GET");
            Check.That(!r.Accept("POST", "/bateria/outro-codigo-qualquer-1234", """{"level":50}""", now), "receptor: recusa código errado");
            Check.That(!r.Accept("POST", "/admin", "{}", now), "receptor: recusa outro caminho");
            Check.That(!r.Accept("POST", "/bateria/" + token, """{"x":1}""", now), "receptor: recusa sem nível");
            Check.That(r.Accept("POST", "/bateria/" + token, """{"level":82,"charging":true}""", now), "receptor: aceita JSON");
            Check.Near(r.Last(token)?.Level, 82, "receptor: guarda o nível");
            Check.That(r.Last(token)?.Charging == true, "receptor: guarda carregando");
            Check.That(r.Accept("POST", "/bateria/" + token + "?level=0.45", "", now), "receptor: aceita na URL");
            Check.Near(r.Last(token)?.Level, 45, "receptor: 0.45 vira 45%");
            Check.Near(BatteryReceiver.ParseLevel(JsonValue.Create("77%")), 77, "receptor: '77%'");
            Check.Near(BatteryReceiver.ParseLevel(JsonValue.Create(100)), 100, "receptor: 100 é 100%");
            Check.Near(BatteryReceiver.ParseLevel(JsonValue.Create(1)), 1, "receptor: 1 inteiro é 1%");

            var reading = new ReceiverBatteries(token, "Galaxy", DeviceClass.Phone).ReadAsync(default).GetAwaiter().GetResult().Single();
            Check.Near(reading.Level, 45, "receptor: a fonte devolve o último");

            // Through a real socket on localhost.
            var url = BatteryReceiver.Url(token, 0);
            Check.That(url.Contains("/bateria/" + token), "receptor: endereço com o código");
            using var http = new HttpClient();
            var res = http.PostAsync($"http://127.0.0.1:{r.Port}/bateria/{token}",
                new StringContent("""{"level": 33, "charging": false}""", System.Text.Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            Check.That(res.IsSuccessStatusCode, "receptor: POST de verdade responde 200");
            Check.Near(r.Last(token)?.Level, 33, "receptor: POST de verdade grava o nível");
            var bad = http.PostAsync($"http://127.0.0.1:{r.Port}/bateria/errado", new StringContent("{}")).GetAwaiter().GetResult();
            Check.Eq((int)bad.StatusCode, 404, "receptor: código errado responde 404");
        }
        finally { r.Configure(Array.Empty<string>(), 0); }
        Check.That(!r.IsRunning, "receptor: para sem aparelhos");

        var connector = new ReceiverConnector();
        var draft = new ConnectionDraft { Connector = "receiver" };
        draft.Values["name"] = "Galaxy S23";
        draft.Values["class"] = "Phone";
        var test = connector.TestAsync(draft, new MemorySecrets(), new HttpClient(), default).GetAwaiter().GetResult();
        Check.That(test.Ok && test.CopyText?.Contains("/bateria/") == true, "receptor: o teste dá o endereço para copiar");
        Check.That(draft.Value("token")?.Length == 32, "receptor: o teste gera o código");
        Check.Eq(test.Devices?.Single().Data.GetValueOrDefault("section"), "batteries", "receptor: vai para Baterias");
    }

    static void Names()
    {
        Check.Eq(BluetoothBatteries.CleanName("H510-PRO Hands-Free AG"), "H510-PRO", "Bluetooth: tira 'Hands-Free AG'");
        Check.Eq(BluetoothBatteries.CleanName("H848 Transporte de Avrcp"), "H848", "Bluetooth: tira 'Transporte de Avrcp'");
        Check.Eq(DeviceClasses.Guess("BT5.2 Mouse"), DeviceClass.Peripheral, "Bluetooth: mouse é periférico");
        Check.Eq(DeviceClasses.Guess("Xbox Wireless Controller"), DeviceClass.Peripheral, "Bluetooth: controle é periférico");
        Check.Eq(DeviceClasses.Guess("AirPods Pro"), DeviceClass.Headphones, "Bluetooth: AirPods é fone");
        Check.Eq(DeviceClasses.Guess("H510-PRO"), DeviceClass.Headphones, "Bluetooth: H510 é fone");
    }

    /// <summary>The section joins several sources, keeps the chosen order, and says how old a reading is.</summary>
    static void Feeds()
    {
        var vm = new BatteriesViewModel();
        var old = DateTimeOffset.Now.AddHours(-2);
        vm.Load(new[]
        {
            new BatteryFeed("icloud", null, new[] { "w", "p" }, new[]
            {
                new BatteryReading("p", "iPhone", DeviceClass.Phone, 90), new BatteryReading("w", "Watch", DeviceClass.Watch, 40),
                new BatteryReading("x", "iPad", DeviceClass.Tablet, 10),
            }),
            new BatteryFeed("bt", null, null, new[]
            {
                new BatteryReading("m", "Mouse", DeviceClass.Peripheral, 12), new BatteryReading("f", "Fone", DeviceClass.Headphones, null),
            }),
            new BatteryFeed("android", null, new[] { "phone" }, new[] { new BatteryReading("phone", "Galaxy", DeviceClass.Phone, 50, ReadAt: old) }),
        });
        Check.Eq(string.Join(",", vm.Devices.Select(d => d.Name)), "Watch,iPhone,Mouse,Galaxy", "seção: ordem escolhida, sem iPad, sem fone sem leitura");
        Check.That(vm.Devices.First(d => d.Name == "Galaxy").MetaText.Contains("há"), "seção: leitura antiga mostra a idade");
        Check.That(vm.Devices.First(d => d.Name == "Mouse").IsLow, "seção: 12% é baixo");
    }
}
