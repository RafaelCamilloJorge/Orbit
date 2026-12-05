using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Batteries;
using TokenGauge.Config;
using TokenGauge.Providers;
using TokenGauge.SmartHome;

namespace TokenGauge.Connectors;

/// <summary>Which widget sections a connector can feed. One connector may feed several.</summary>
[Flags]
public enum ConnectorKind { Usage = 1, Battery = 2, Home = 4 }

/// <summary>Hidden: not shown in the form; the connector fills it while testing (a generated code).</summary>
public enum FieldType { Text, Url, Secret, Multiline, Choice, Hidden }

public sealed record FieldChoice(string Value, string Label);

/// <summary>One thing the connection form asks for. Secret fields go to <see cref="SecretStore"/>, the rest to the config.</summary>
public sealed record FieldSpec(
    string Key, string Label, FieldType Type = FieldType.Text, bool Required = true,
    string? Hint = null, IReadOnlyList<FieldChoice>? Choices = null, bool Secret = false)
{
    public bool IsSecret => Secret || Type == FieldType.Secret;
}

/// <summary>A device the service listed during a test; <see cref="Data"/> is what the item keeps to reach it.</summary>
public sealed record DeviceOption(string Id, string Name, string Description, Dictionary<string, string> Data);

/// <param name="CopyText">Something the user must paste elsewhere (a link): the form shows a Copy button.</param>
public sealed record TestResult(bool Ok, string Message, IReadOnlyList<DeviceOption>? Devices = null, string? CopyText = null);

/// <summary>What the connection form is editing. Secrets are in clear text only while the form is open.</summary>
public sealed class ConnectionDraft
{
    public string Connector { get; init; } = "";
    /// <summary>Editing an existing connection: a secret left blank keeps the saved one.</summary>
    public string? ExistingId { get; init; }
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Value(string key) => Values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    /// <summary>The connection this draft would save, with its secrets served from the draft (or the saved ones).</summary>
    public (ConnectionConfig Config, ISecretStore Secrets) AsConnection(IConnector connector, ISecretStore saved)
    {
        var cfg = new ConnectionConfig { Id = ExistingId ?? "draft", Connector = Connector, Name = Value("name") };
        foreach (var f in connector.Fields.Where(f => !f.IsSecret))
            if (Value(f.Key) is { } v) cfg.Settings[f.Key] = v;
        return (cfg, new DraftSecrets(this, saved));
    }

    sealed class DraftSecrets(ConnectionDraft draft, ISecretStore saved) : ISecretStore
    {
        public string? Get(string connectionId, string key) =>
            draft.Value(key) ?? (draft.ExistingId != null ? saved.Get(draft.ExistingId, key) : null);
        public void Set(string connectionId, string key, string? value) { }
        public void RemoveAll(string connectionId) { }
    }
}

/// <summary>
/// A kind of integration (Claude, Tuya, iCloud…). A connection is one configured instance of it.
/// Add a new one to <see cref="ConnectorRegistry"/>. Connectors are compiled in on purpose: loading
/// third-party DLLs into an app that keeps credentials isn't worth the risk.
/// </summary>
public interface IConnector
{
    string Id { get; }
    string DisplayName { get; }
    /// <summary>One line shown in the list of connections.</summary>
    string Description { get; }
    string Accent { get; }
    ConnectorKind Kinds { get; }
    IReadOnlyList<FieldSpec> Fields { get; }
    /// <summary>Has its own window instead of the generic form (iCloud: Apple ID and a 6-digit code).</summary>
    bool CustomConnectUi => false;
    /// <summary>Only one connection makes sense (it reads this PC's login, or the widget shows a single device).</summary>
    bool SingleInstance => false;
    string? HelpText => null;
    string? HelpUrl => null;
    /// <summary>Question above the device list, when the test returns devices.</summary>
    string? PickDevicePrompt => null;
    /// <summary>Several devices can be picked from one connection (a smart home account).</summary>
    bool MultiDevice => false;

    /// <summary>Checks the draft against the service. Reads only: never sends a command to a device.</summary>
    Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct);

    /// <summary>Last step before a chosen device is saved; may ask the service something (Tuya: which on/off code).</summary>
    Task<Dictionary<string, string>> PrepareDeviceAsync(ConnectionDraft draft, ISecretStore saved, DeviceOption device,
        HttpClient http, CancellationToken ct) => Task.FromResult(device.Data);
}

/// <summary>A connector whose connection is itself a usage item (an AI limit, credits).</summary>
public interface IUsageConnector : IConnector
{
    IUsageProvider Create(ConnectionConfig connection, ISecretStore secrets);
}

public static class ConnectorRegistry
{
    public static IReadOnlyList<IConnector> All { get; } = new IConnector[]
    {
        new UsageConnector("claude", "Claude", "#E8906E", "Usa o login do Claude Code neste PC.", single: true),
        new UsageConnector("codex", "Codex", "#7DD3C0", "Usa o login do Codex (conta do ChatGPT) neste PC.", single: true),
        new UsageConnector("elevenlabs", "ElevenLabs", "#B39DFF", "Créditos da sua conta. Precisa de uma chave de API.",
            fields: new[]
            {
                new FieldSpec("apiKey", "Chave de API", FieldType.Secret,
                    Hint: "Crie em elevenlabs.io > Developers > API Keys, com permissão de leitura em User."),
            }),
        new CustomAiConnector(),
        new TuyaConnector(),
        new HomeAssistantConnector(),
        new HttpHomeConnector(),
        new ICloudConnector(),
        new BluetoothConnector(),
        new ReceiverConnector(),
    };

    public static IConnector? Get(string? id) =>
        All.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The name a connection shows: its own, or the connector's.</summary>
    public static string Title(ConnectionConfig c) =>
        c.Connector == "custom" ? CustomAiConnector.NameOf(c)
        : !string.IsNullOrWhiteSpace(c.Name) ? c.Name! : Get(c.Connector)?.DisplayName ?? c.Connector;
}

// ─────────────────────────────────────────────────────────────────────────────
// AI usage: wraps the providers in Providers/.
// ─────────────────────────────────────────────────────────────────────────────
public sealed class UsageConnector(string id, string name, string accent, string description,
    IReadOnlyList<FieldSpec>? fields = null, bool single = false) : IUsageConnector
{
    static readonly FieldSpec NameField = new("name", "Nome no widget", Required: false, Hint: "Deixe em branco para usar o padrão.");

    public string Id => id;
    public string DisplayName => name;
    public string Description => description;
    public string Accent => accent;
    public ConnectorKind Kinds => ConnectorKind.Usage;
    public IReadOnlyList<FieldSpec> Fields { get; } = new[] { NameField }.Concat(fields ?? Array.Empty<FieldSpec>()).ToList();
    public bool SingleInstance => single;

    public IUsageProvider Create(ConnectionConfig c, ISecretStore secrets) =>
        ProviderFactory.Create(ToProviderConfig(c, secrets)) ?? throw new InvalidOperationException($"Conector desconhecido: {c.Connector}");

    public async Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct)
    {
        foreach (var f in Fields.Where(f => f.Required))
            if (draft.Value(f.Key) == null && !(f.IsSecret && draft.ExistingId != null && saved.Get(draft.ExistingId, f.Key) != null))
                return new TestResult(false, $"Preencha \"{f.Label}\".");

        var (cfg, secrets) = draft.AsConnection(this, saved);
        try
        {
            var snap = await Create(cfg, secrets).FetchAsync(http, ct);
            var parts = snap.Windows.Select(w => $"{w.Label} {Math.Round(Math.Clamp(100 - w.UsedPercent, 0, 100))}% restante");
            var plan = snap.Plan != null ? $" · plano {snap.Plan}" : "";
            return new TestResult(true, "Funcionou: " + string.Join(" · ", parts) + plan);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new TestResult(false, ex switch
            {
                ProviderException => ex.Message,
                HttpRequestException => "Sem conexão com o serviço",
                OperationCanceledException => "O serviço demorou para responder",
                _ => "Erro: " + ex.Message,
            });
        }
    }

    /// <summary>The providers still take the old per-service settings; build them from the connection.</summary>
    static ProviderConfig ToProviderConfig(ConnectionConfig c, ISecretStore secrets)
    {
        var p = new ProviderConfig
        {
            Type = c.Connector,
            Name = c.Name,
            Accent = c.Accent,
            ApiKey = secrets.Get(c.Id, "apiKey"),
            Url = c.Setting("url"),
            UsedPercentPath = c.Setting("usedPercentPath"),
            UsedPath = c.Setting("usedPath"),
            LimitPath = c.Setting("limitPath"),
            ResetPath = c.Setting("resetPath"),
            Label = c.Setting("label"),
        };
        if (secrets.Get(c.Id, "headers") is { } headers)
        {
            p.Headers = new();
            foreach (var line in headers.Split('\n'))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                p.Headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }
        return p;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Any other AI: a catalog preset (OpenRouter, DeepSeek…) or a JSON endpoint described by hand.
// Has its own window ("Adicionar IA"), which lets you click the JSON to pick each path.
// ─────────────────────────────────────────────────────────────────────────────
public sealed class CustomAiConnector : IUsageConnector
{
    public string Id => "custom";
    public string DisplayName => "Outra IA";
    public string Description => "OpenRouter, DeepSeek, Kimi, gasto da API da Anthropic ou da OpenAI, ou qualquer API que devolva JSON.";
    public string Accent => "#9DB4FF";
    public ConnectorKind Kinds => ConnectorKind.Usage;
    public IReadOnlyList<FieldSpec> Fields { get; } = Array.Empty<FieldSpec>();
    public bool CustomConnectUi => true;

    /// <summary>The name shown: the connection's, the preset's, or a generic one.</summary>
    public static string NameOf(ConnectionConfig c) =>
        !string.IsNullOrWhiteSpace(c.Name) ? c.Name! : Catalog.Get(c.Setting("preset"))?.Name ?? "Outra IA";

    public static string AccentOf(ConnectionConfig c) =>
        c.Accent ?? Catalog.Get(c.Setting("preset"))?.Accent ?? ViewModels.Palette.AutoHex(c.Id);

    public IUsageProvider Create(ConnectionConfig c, ISecretStore secrets)
    {
        var recipe = RecipeProvider.FromConnection(c) ?? throw new ProviderException("Serviço sem endereço configurado");
        // Headers typed by hand are secret: they live in secrets.json and are added to the recipe's own.
        if (secrets.Get(c.Id, "headers") is { Length: > 0 } extra)
            recipe = new UsageRecipe
            {
                Url = recipe.Url, PlanPath = recipe.PlanPath, Windows = recipe.Windows,
                Headers = string.Join('\n', new[] { recipe.Headers, extra }.Where(h => !string.IsNullOrWhiteSpace(h))),
            };
        return new RecipeProvider(NameOf(c), AccentOf(c), recipe, key => secrets.Get(c.Id, key));
    }

    public Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct) =>
        Task.FromResult(new TestResult(false, "Use a janela Adicionar IA."));
}

// ─────────────────────────────────────────────────────────────────────────────
// Smart home: any connector that lists devices and switches them.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>A connector whose items are smart home devices.</summary>
public interface IHomeConnector : IConnector
{
    IHomeSource CreateHome(ConnectionConfig connection, ISecretStore secrets, HttpClient http);
}

public static class HomeItems
{
    /// <summary>The device the widget shows, from a saved item. Items from before type/caps existed were air conditioners.</summary>
    public static HomeTarget Target(ItemConfig item)
    {
        var data = item.Data ?? new Dictionary<string, string>();
        bool infrared = item.Get("kind") == "infrared";
        var caps = item.Get("caps") is { } c ? HomeTypes.ParseCaps(c)
            : infrared ? HomeCapability.OnOff | HomeCapability.StateUnknown : HomeCapability.OnOff;
        var type = item.Get("type") is { } t ? HomeTypes.Parse(t) : HomeDeviceType.Air;
        return new HomeTarget(item.Device ?? "", item.Name ?? HomeTypes.Describe(type), type, caps, data);
    }

    /// <summary>What an item keeps about a device: the service's own data plus its type and capabilities.</summary>
    public static Dictionary<string, string> Data(HomeDevice d, Dictionary<string, string>? data = null, HomeCapability? caps = null)
    {
        var all = new Dictionary<string, string>(data ?? d.Data)
        {
            ["type"] = d.Type.ToString(),
            ["caps"] = (caps ?? d.Caps).ToString(),
        };
        if (d.Description.Length > 0) all["description"] = d.Description;
        return all;
    }

    public static DeviceOption Option(HomeDevice d) => new(d.Id, d.Name, d.Description, Data(d));

    public static HomeDevice FromOption(DeviceOption o) => new(o.Id, o.Name,
        HomeTypes.Parse(o.Data.GetValueOrDefault("type")), HomeTypes.ParseCaps(o.Data.GetValueOrDefault("caps")), o.Description, o.Data);

    public static string Error(Exception ex) => ViewModels.HomeDeviceViewModel.Describe(ex);
}

// ─────────────────────────────────────────────────────────────────────────────
// Tuya / Smart Life: air conditioners (Wi-Fi or infrared), plugs, switches, lights, fans.
// ─────────────────────────────────────────────────────────────────────────────
public sealed class TuyaConnector : IHomeConnector
{
    const string AutoRegion = "";

    public string Id => "tuya";
    public string DisplayName => "Smart Life (Tuya)";
    public string Description => "Ar-condicionado, tomadas, interruptores, lâmpadas e ventiladores do Smart Life, pela nuvem da Tuya.";
    public string Accent => "#6FD0F2";
    public ConnectorKind Kinds => ConnectorKind.Home;
    public bool SingleInstance => true;
    public bool MultiDevice => true;
    public string HelpText => "O Smart Life usa a nuvem da Tuya. Crie um projeto no site, vincule sua conta pelo QR code e copie o Access ID e o Access Secret do projeto.";
    public string HelpUrl => "https://platform.tuya.com/";
    public string PickDevicePrompt => "Quais aparelhos aparecem no widget?";

    public IReadOnlyList<FieldSpec> Fields { get; } = new[]
    {
        new FieldSpec("accessId", "Access ID"),
        new FieldSpec("accessSecret", "Access Secret", FieldType.Secret, Hint: "Fica criptografado neste PC, só para o seu usuário do Windows."),
        new FieldSpec("endpoint", "Data center do projeto", FieldType.Choice, Required: false,
            Choices: new[] { new FieldChoice(AutoRegion, "Automático (EUA Oeste e Leste, onde fica o Brasil)") }
                .Concat(TuyaRegion.All.Select(r => new FieldChoice(r.Endpoint, r.Name))).ToList()),
    };

    public static TuyaCredentials Credentials(ConnectionConfig c, ISecretStore secrets) =>
        new(c.Setting("accessId") ?? "", secrets.Get(c.Id, "accessSecret") ?? "", c.Setting("endpoint") ?? TuyaRegion.All[0].Endpoint);

    public IHomeSource CreateHome(ConnectionConfig c, ISecretStore secrets, HttpClient http) =>
        new TuyaHome(new TuyaClient(http, Credentials(c, secrets)));

    public async Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct)
    {
        var id = draft.Value("accessId");
        var secret = draft.Value("accessSecret") ?? (draft.ExistingId != null ? saved.Get(draft.ExistingId, "accessSecret") : null);
        if (id == null || secret == null) return new TestResult(false, "Preencha o Access ID e o Access Secret.");

        var chosen = draft.Value("endpoint");
        var regions = chosen == null ? TuyaRegion.All.Take(2).ToArray() : TuyaRegion.All.Where(r => r.Endpoint == chosen).ToArray();
        var errors = new List<string>();
        bool connectedButEmpty = false;
        foreach (var region in regions)
        {
            try
            {
                var home = new TuyaHome(new TuyaClient(http, new TuyaCredentials(id, secret, region.Endpoint)));
                var devices = await home.ListAsync(ct);
                if (devices.Count == 0) { connectedButEmpty = true; continue; }
                draft.Values["endpoint"] = region.Endpoint; // remember where it worked
                return new TestResult(true, $"Conectou em {region.Name}.", devices.Select(HomeItems.Option).ToList());
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                errors.Add($"{region.Name}: {HomeItems.Error(ex)}");
            }
        }
        if (connectedButEmpty)
            errors.Insert(0, "Conectou, mas não achei nenhum aparelho. Confira se a sua conta do Smart Life está vinculada ao projeto (aba Devices) e se o data center é o certo.");
        return new TestResult(false, string.Join("\n", errors));
    }

    public async Task<Dictionary<string, string>> PrepareDeviceAsync(ConnectionDraft draft, ISecretStore saved, DeviceOption device,
        HttpClient http, CancellationToken ct)
    {
        var (cfg, secrets) = draft.AsConnection(this, saved);
        var d = HomeItems.FromOption(device);
        var (data, caps) = await new TuyaHome(new TuyaClient(http, Credentials(cfg, secrets))).ResolveAsync(d, ct);
        return HomeItems.Data(d, data, caps);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Home Assistant: the bridge to Xiaomi, Google, Alexa, Zigbee and everything else HA integrates.
// ─────────────────────────────────────────────────────────────────────────────
public sealed class HomeAssistantConnector : IHomeConnector, IBatteryConnector
{
    public string Id => "homeassistant";
    public string DisplayName => "Home Assistant";
    public string Description => "Luzes, tomadas, ar e sensores de qualquer marca, e a bateria de celulares com o app do Home Assistant.";
    public string Accent => "#41BDF5";
    public ConnectorKind Kinds => ConnectorKind.Home | ConnectorKind.Battery;
    public bool MultiDevice => true;
    public string HelpText => "No Home Assistant, abra o seu perfil > Segurança > Tokens de acesso de longa duração > Criar token, e cole aqui.";
    public string HelpUrl => "https://www.home-assistant.io/docs/authentication/#your-account-profile";
    public string PickDevicePrompt => "Quais aparelhos aparecem no widget?";

    public IReadOnlyList<FieldSpec> Fields { get; } = new[]
    {
        new FieldSpec("name", "Nome", Required: false, Hint: "Para diferenciar, se tiver mais de uma casa."),
        new FieldSpec("url", "Endereço", FieldType.Url, Hint: "Ex.: http://homeassistant.local:8123"),
        new FieldSpec("token", "Token de acesso", FieldType.Secret, Hint: "Fica criptografado neste PC, só para o seu usuário do Windows."),
    };

    static HomeAssistantClient Client(ConnectionConfig c, ISecretStore secrets, HttpClient http) =>
        new(http, c.Setting("url") ?? "", secrets.Get(c.Id, "token") ?? "");

    public IHomeSource CreateHome(ConnectionConfig c, ISecretStore secrets, HttpClient http) => new HomeAssistantHome(Client(c, secrets, http));

    public IBatterySource CreateBatteries(ConnectionConfig c, ISecretStore secrets, HttpClient http) => new HomeAssistantBatteries(Client(c, secrets, http));

    public async Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct)
    {
        var (cfg, secrets) = draft.AsConnection(this, saved);
        if (cfg.Setting("url") is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out _))
            return new TestResult(false, "Preencha o endereço do Home Assistant, com http:// e a porta.");
        if (secrets.Get(cfg.Id, "token") == null) return new TestResult(false, "Cole o token de acesso.");
        try
        {
            var client = Client(cfg, secrets, http);
            var states = await client.StatesAsync(ct);
            var options = states.Select(HomeAssistantHome.Describe).OfType<HomeDevice>()
                .OrderBy(d => d.Type == HomeDeviceType.Sensor).ThenBy(d => d.Type).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(HomeItems.Option).ToList();
            // Batteries go to the Baterias section.
            options.AddRange(HomeAssistantBatteries.Read(states).Select(b => new DeviceOption(b.Id, b.Name,
                $"bateria · {(b.Level is double l ? Math.Round(l) + "%" : "sem leitura")}",
                new Dictionary<string, string> { ["section"] = "batteries" })));
            if (options.Count == 0) return new TestResult(false, "Conectou, mas não achei luzes, tomadas, ar, sensores ou baterias.");
            return new TestResult(true, $"Conectou: {options.Count} aparelhos.", options);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new TestResult(false, ex is HttpRequestException ? "Não consegui chegar ao Home Assistant nesse endereço" : HomeItems.Error(ex));
        }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Any device that takes plain HTTP requests: Shelly, Tasmota, ESPHome, webhooks.
// ─────────────────────────────────────────────────────────────────────────────
public sealed class HttpHomeConnector : IHomeConnector
{
    public string Id => "httphome";
    public string DisplayName => "Aparelho por HTTP";
    public string Description => "Shelly, Tasmota, ESPHome ou um webhook: você informa o endereço de ligar e o de desligar.";
    public string Accent => "#A9C1FF";
    public ConnectorKind Kinds => ConnectorKind.Home;
    public string HelpText => "Exemplos: Shelly http://IP/relay/0?turn=on (estado em http://IP/relay/0, campo ison). Tasmota http://IP/cm?cmnd=Power%20On (estado em http://IP/cm?cmnd=Power, campo POWER).";

    public IReadOnlyList<FieldSpec> Fields { get; } = new[]
    {
        new FieldSpec("name", "Nome no widget", Hint: "Ex.: Luz da mesa"),
        new FieldSpec("type", "Tipo", FieldType.Choice, Choices: new[]
        {
            new FieldChoice(nameof(HomeDeviceType.Plug), "Tomada"), new FieldChoice(nameof(HomeDeviceType.Light), "Lâmpada"),
            new FieldChoice(nameof(HomeDeviceType.Fan), "Ventilador"), new FieldChoice(nameof(HomeDeviceType.Air), "Ar-condicionado"),
            new FieldChoice(nameof(HomeDeviceType.Switch), "Interruptor"),
        }),
        new FieldSpec("method", "Método", FieldType.Choice, Choices: new[] { new FieldChoice("GET", "GET"), new FieldChoice("POST", "POST") }),
        new FieldSpec("onUrl", "Endereço para ligar", FieldType.Url),
        new FieldSpec("offUrl", "Endereço para desligar", FieldType.Url),
        new FieldSpec("statusUrl", "Endereço do estado", FieldType.Url, Required: false,
            Hint: "Sem ele, o widget mostra o último comando enviado, com botões Ligar e Desligar."),
        new FieldSpec("statusPath", "Campo do estado no JSON", Required: false, Hint: "Ex.: ison, POWER, state. Vazio usa a resposta inteira."),
        new FieldSpec("onValue", "Valor que quer dizer ligado", Required: false, Hint: "Vazio entende true, on, ON e 1."),
        new FieldSpec("headers", "Cabeçalhos", FieldType.Multiline, Required: false, Secret: true,
            Hint: "Um por linha, ex.: Authorization: Bearer abc. Ficam criptografados."),
    };

    static readonly string[] DeviceKeys = { "method", "onUrl", "offUrl", "statusUrl", "statusPath", "onValue" };

    public IHomeSource CreateHome(ConnectionConfig c, ISecretStore secrets, HttpClient http) =>
        new HttpHome(http, key => secrets.Get(c.Id, key));

    public async Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct)
    {
        foreach (var key in new[] { "onUrl", "offUrl" })
            if (draft.Value(key) is not { } u || !Uri.TryCreate(u, UriKind.Absolute, out _))
                return new TestResult(false, $"Preencha \"{Fields.First(f => f.Key == key).Label}\" com um endereço completo (http://…).");

        var type = HomeTypes.Parse(draft.Value("type"));
        bool hasStatus = draft.Value("statusUrl") != null;
        var data = DeviceKeys.Where(k => draft.Value(k) != null).ToDictionary(k => k, k => draft.Value(k)!);
        var caps = HomeCapability.OnOff | (hasStatus ? HomeCapability.None : HomeCapability.StateUnknown);
        var device = new HomeDevice("http", draft.Value("name") ?? HomeTypes.Describe(type), type, caps, "aparelho por HTTP", data);
        var option = HomeItems.Option(device);
        if (!hasStatus)
            return new TestResult(true, "Pronto. Sem endereço do estado, nada foi enviado ao aparelho; teste ligando pelo widget.", new[] { option });

        var (cfg, secrets) = draft.AsConnection(this, saved);
        try
        {
            var state = await CreateHome(cfg, secrets, http).GetAsync(HomeItems.Target(new ItemConfig { Device = "http", Data = option.Data }), ct);
            return state.On is bool on
                ? new TestResult(true, $"Funcionou: o aparelho está {(on ? "ligado" : "desligado")}.", new[] { option })
                : new TestResult(false, "O endereço do estado respondeu, mas não entendi se está ligado. Confira o campo e o valor.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new TestResult(false, ex is HttpRequestException ? "Não consegui chegar ao aparelho nesse endereço" : HomeItems.Error(ex));
        }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Batteries: any connector that reads battery levels.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>A connector that feeds the Baterias section.</summary>
public interface IBatteryConnector : IConnector
{
    IBatterySource CreateBatteries(ConnectionConfig connection, ISecretStore secrets, HttpClient http);
    /// <summary>With no device picked, show every device it finds (Bluetooth) instead of none.</summary>
    bool ShowsAllWhenNonePicked => false;
}

/// <summary>Headphones, mice, keyboards and controllers paired with this PC. Nothing to set up.</summary>
public sealed class BluetoothConnector : IBatteryConnector
{
    public string Id => "bluetooth";
    public string DisplayName => "Bluetooth do PC";
    public string Description => "Fones, mouse, teclado e controles pareados com este PC. Aparecem sozinhos quando estão conectados.";
    public string Accent => "#B8E986";
    public ConnectorKind Kinds => ConnectorKind.Battery;
    public IReadOnlyList<FieldSpec> Fields { get; } = Array.Empty<FieldSpec>();
    public bool SingleInstance => true;
    public bool ShowsAllWhenNonePicked => true;
    public string HelpText => "Lê a bateria que o Windows já conhece dos aparelhos Bluetooth (a mesma das Configurações), sem enviar nada a eles. Só aparecem os que estão conectados agora.";

    public IBatterySource CreateBatteries(ConnectionConfig c, ISecretStore secrets, HttpClient http) => new BluetoothBatteries();

    public async Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct)
    {
        try
        {
            var found = await new BluetoothBatteries().ReadAsync(ct);
            return new TestResult(true, found.Count == 0
                ? "Nenhum aparelho conectado informa a bateria agora. Quando um fone ou mouse conectar, ele aparece sozinho."
                : "Encontrei: " + string.Join(", ", found.Select(f => $"{f.Name} {Math.Round(f.Level ?? 0)}%")) + ".");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            App.LogError(ex);
            return new TestResult(false, "Não consegui ler o Bluetooth deste PC: " + ex.Message);
        }
    }
}

/// <summary>A phone that sends its own battery to this PC over the Wi-Fi.</summary>
public sealed class ReceiverConnector : IBatteryConnector
{
    public string Id => "receiver";
    public string DisplayName => "Celular pela rede (Android e outros)";
    public string Description => "O celular envia a própria bateria para este PC pelo Wi-Fi: Atalhos no iPhone, Tasker ou MacroDroid no Android.";
    public string Accent => "#7FB8FF";
    public ConnectorKind Kinds => ConnectorKind.Battery;
    public string HelpText =>
        "Ao salvar, o Orbit passa a escutar na porta " + BatteryReceiver.DefaultPort + " e o Windows pode pedir para liberar o acesso na rede privada. " +
        "No celular, crie uma automação que, a cada mudança de bateria, faz um POST no endereço que aparece ao testar, com o JSON " +
        "{\"level\": 82, \"charging\": true}. Android (Tasker): Net > HTTP Request, corpo {\"level\": %BATT}. " +
        "iPhone (Atalhos): Obter Nível da Bateria > Obter conteúdo do URL, método POST, corpo JSON com level. Só funciona com o celular no mesmo Wi-Fi.";

    public IReadOnlyList<FieldSpec> Fields { get; } = new[]
    {
        new FieldSpec("name", "Nome do aparelho", Hint: "Ex.: Galaxy S23"),
        new FieldSpec("class", "Tipo", FieldType.Choice, Choices: new[]
        {
            new FieldChoice(nameof(DeviceClass.Phone), "Celular"), new FieldChoice(nameof(DeviceClass.Watch), "Relógio"),
            new FieldChoice(nameof(DeviceClass.Tablet), "Tablet"), new FieldChoice(nameof(DeviceClass.Other), "Outro"),
        }),
        new FieldSpec("token", "Código", FieldType.Hidden, Required: false, Secret: true),
    };

    public IBatterySource CreateBatteries(ConnectionConfig c, ISecretStore secrets, HttpClient http) =>
        new ReceiverBatteries(secrets.Get(c.Id, "token") ?? "", ConnectorRegistry.Title(c), DeviceClasses.Parse(c.Setting("class")));

    public Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct)
    {
        if (draft.Value("name") is not { } name) return Task.FromResult(new TestResult(false, "Dê um nome ao aparelho."));
        // Editing keeps the same code, so the automation on the phone keeps working.
        var token = (draft.ExistingId != null ? saved.Get(draft.ExistingId, "token") : null) ?? BatteryReceiver.NewToken();
        draft.Values["token"] = token;
        var url = BatteryReceiver.Url(token, BatteryReceiver.DefaultPort);
        var cls = DeviceClasses.Parse(draft.Value("class"));
        var option = new DeviceOption("phone", name, DeviceClasses.Describe(cls),
            new Dictionary<string, string> { ["section"] = "batteries", ["class"] = cls.ToString() });
        return Task.FromResult(new TestResult(true,
            $"Use este endereço na automação do celular (POST):\n{url}\nNada foi enviado ainda: o widget mostra a bateria quando o celular mandar a primeira.",
            new[] { option }, CopyText: url));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// iCloud: batteries from Find My. Signs in through its own window (Apple ID + 6-digit code).
// ─────────────────────────────────────────────────────────────────────────────
public sealed class ICloudConnector : IBatteryConnector
{
    public string Id => "icloud";
    public string DisplayName => "iCloud (Buscar)";
    public string Description => "Bateria do iPhone, Apple Watch, iPad e Mac, pelo Buscar do iCloud. Não é oficial da Apple.";
    public string Accent => "#7FB8FF";
    public ConnectorKind Kinds => ConnectorKind.Battery;
    public IReadOnlyList<FieldSpec> Fields { get; } = Array.Empty<FieldSpec>();
    public bool CustomConnectUi => true;
    public bool SingleInstance => true;

    public Task<TestResult> TestAsync(ConnectionDraft draft, ISecretStore saved, HttpClient http, CancellationToken ct) =>
        Task.FromResult(new TestResult(false, "O iCloud conecta pela própria janela."));

    public IBatterySource CreateBatteries(ConnectionConfig c, ISecretStore secrets, HttpClient http)
    {
        var json = secrets.Get(c.Id, "state");
        var state = json == null ? new Apple.ICloudState() : System.Text.Json.JsonSerializer.Deserialize<Apple.ICloudState>(json) ?? new Apple.ICloudState();
        // Keep the refreshed cookies and tokens, so the session lasts as long as Apple allows.
        return new ICloudBatteries(new Apple.ICloudClient(state), st =>
        {
            try { secrets.Set(c.Id, "state", System.Text.Json.JsonSerializer.Serialize(st)); }
            catch (Exception ex) { App.LogError(ex); }
        });
    }
}
