using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TokenGauge.Config;

/// <summary>
/// A configured connection: one instance of a connector (Claude, Tuya, iCloud…). Non-secret settings live here;
/// secrets (keys, passwords, sessions) live encrypted in <see cref="SecretStore"/>, keyed by <see cref="Id"/>.
/// </summary>
public sealed class ConnectionConfig
{
    public string Id { get; set; } = "";
    /// <summary>Connector id: claude | codex | elevenlabs | custom | tuya | icloud.</summary>
    public string Connector { get; set; } = "";
    public string? Name { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Orbit color, e.g. "#E8906E"; empty uses the connector's color.</summary>
    public string? Accent { get; set; }
    public Dictionary<string, string> Settings { get; set; } = new();

    public string? Setting(string key) => Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
}

/// <summary>What shows in the widget, in which section and in what order. <see cref="Device"/> is empty for a
/// connection that is itself the item (an AI limit); <see cref="Data"/> keeps what the connector needs for that device.</summary>
public sealed class ItemConfig
{
    public string Connection { get; set; } = "";
    public string? Device { get; set; }
    /// <summary>limits | batteries | home</summary>
    public string Section { get; set; } = "";
    public string? Name { get; set; }
    public string? Accent { get; set; }
    public Dictionary<string, string>? Data { get; set; }

    public string? Get(string key) => Data != null && Data.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : null;
}

/// <summary>Version 1 format of an AI service. Only read, to migrate old config files; see <see cref="ConfigMigration"/>.</summary>
public sealed class ProviderConfig
{
    /// <summary>claude | codex | elevenlabs | custom</summary>
    public string Type { get; set; } = "";
    public string? Name { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Cor do anel, ex.: "#E8906E"; vazio usa a cor padrão do serviço.</summary>
    public string? Accent { get; set; }
    public string? ApiKey { get; set; }

    // ---- Somente para "custom" ----
    public string? Url { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public string? UsedPercentPath { get; set; }
    public string? UsedPath { get; set; }
    public string? LimitPath { get; set; }
    public string? ResetPath { get; set; }
    public string? Label { get; set; }
}

public sealed class WeatherConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>Empty until the user picks a city (first run or Configurações > Clima).</summary>
    public string City { get; set; } = "";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public bool HasCity => Latitude is not null && Longitude is not null;
}

public sealed class DevConfig
{
    /// <summary>Repositórios git cujas worktrees aparecem no widget (pasta principal do repositório).</summary>
    public List<string> Repos { get; set; } = new();
    /// <summary>Mostrar quando o Claude Code ou o Codex estiverem esperando você.</summary>
    public bool Agents { get; set; } = true;
    /// <summary>Por quantas horas uma sessão que terminou continua avisando.</summary>
    public double FinishedHours { get; set; } = 3;
}

/// <summary>"hue" = a color per item; "mono" = shades of white, amber and red only for warnings.
/// Density "compact" tightens the space between items.</summary>
public sealed class StyleConfig
{
    public string Color { get; set; } = "hue";
    public string Density { get; set; } = "comfortable";
}

/// <summary>Windows notices: one per transition (a battery crossing 30%, an agent asking something), never repeated
/// while the state lasts. Thresholds are what is LEFT, like everywhere in Orbit.</summary>
public sealed class NotificationsConfig
{
    public bool Enabled { get; set; } = true;
    public AgentNotices Agents { get; set; } = new();
    public LimitNotices Limits { get; set; } = new();
    public BatteryNotices Batteries { get; set; } = new();
    public AgendaNotices Agenda { get; set; } = new();
    public PrNotices Pr { get; set; } = new();
    /// <summary>A connection that needs you to sign in again (Apple).</summary>
    public bool Login { get; set; } = true;
    public QuietConfig Quiet { get; set; } = new();
}

public sealed class AgentNotices
{
    /// <summary>A question or a permission request: you are holding the agent up.</summary>
    public bool Question { get; set; } = true;
    public bool Finished { get; set; } = true;
    /// <summary>Wait this long after it finished; if you went to look meanwhile, no notice.</summary>
    public int FinishedDelaySeconds { get; set; } = 60;
}

public sealed class LimitNotices
{
    /// <summary>"At this pace it runs out before it renews".</summary>
    public bool Forecast { get; set; } = true;
    public List<double> Thresholds { get; set; } = new() { 20, 5 };
    /// <summary>Renewed, only if it had gone below the first threshold.</summary>
    public bool Renewed { get; set; } = true;
}

public sealed class BatteryNotices
{
    public List<double> Thresholds { get; set; } = new() { 30, 15 };
    public bool Charged { get; set; }
}

public sealed class AgendaNotices
{
    /// <summary>0 = off.</summary>
    public int MinutesBefore { get; set; } = 5;
    public bool Conflicts { get; set; }
}

public sealed class PrNotices
{
    public bool CiFailed { get; set; } = true;
    public bool Approved { get; set; } = true;
}

public sealed class QuietConfig
{
    /// <summary>"22:00" to "07:00"; equal or empty = no quiet hours.</summary>
    public string From { get; set; } = "22:00";
    public string To { get; set; } = "07:00";
    public bool DuringMeetings { get; set; } = true;
}

public sealed class AppConfig
{
    public const int CurrentVersion = 2;

    /// <summary>1 (or missing) = the old format with "providers"; migrated on load.</summary>
    public int ConfigVersion { get; set; }

    /// <summary>Visual of the open panel: "orbit", "list", "bento", "system" or "console".</summary>
    public string Layout { get; set; } = "orbit";

    /// <summary>Color and spacing, the same for every layout.</summary>
    public StyleConfig Style { get; set; } = new();

    /// <summary>Where the data comes from.</summary>
    public List<ConnectionConfig> Connections { get; set; } = new();

    /// <summary>What appears and in what order.</summary>
    public List<ItemConfig> Items { get; set; } = new();

    /// <summary>Worktrees do git e sessões do Claude/Codex esperando você.</summary>
    public DevConfig Dev { get; set; } = new();

    /// <summary>Avisos do Windows.</summary>
    public NotificationsConfig Notifications { get; set; } = new();

    /// <summary>"liquid" (vidro com o fundo desfocado de verdade) ou "solid".</summary>
    public string Glass { get; set; } = "liquid";

    /// <summary>Temperatura lá fora (Open-Meteo). Troque cidade e coordenadas para outra cidade.</summary>
    public WeatherConfig Weather { get; set; } = new();

    public int RefreshSeconds { get; set; } = 180;
    public bool AlwaysOnTop { get; set; } = true;
    /// <summary>true = passar o mouse não abre os detalhes; abre com um clique.</summary>
    public bool HoverLock { get; set; }
    /// <summary>true = só os anéis; os detalhes abrem ao passar o mouse.</summary>
    public bool Compact { get; set; } = true;
    /// <summary>true = fechado, o widget se esconde para fora da tela e deixa só uma fresta na borda (como uma dock);
    /// encostar o mouse nela traz ele de volta.</summary>
    public bool AutoHide { get; set; }
    /// <summary>"right", "left" ou "top".</summary>
    public string Dock { get; set; } = "right";
    /// <summary>Lado: onde o widget fica na altura. Em cima: <see cref="CenterX"/>, onde fica o centro.</summary>
    public double? Top { get; set; }
    public double? CenterX { get; set; }

    /// <summary>Ordem das seções no widget: limits, dev, batteries, agenda, home.</summary>
    public List<string> Sections { get; set; } = new(DefaultSections);

    public static readonly string[] DefaultSections = { "limits", "dev", "batteries", "agenda", "home" };

    /// <summary>The configured order, cleaned up: unknown names dropped, missing ones added at the end.</summary>
    public List<string> SectionOrder()
    {
        var order = (Sections ?? new()).Select(s => (s ?? "").Trim().ToLowerInvariant())
            .Where(s => DefaultSections.Contains(s)).Distinct().ToList();
        order.AddRange(DefaultSections.Where(s => !order.Contains(s)));
        return order;
    }

    /// <summary>Version 1 only: read to migrate, never written back.</summary>
    public List<ProviderConfig>? Providers { get; set; }

    public ConnectionConfig? Connection(string? id) =>
        id == null ? null : Connections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Items of a section whose connection exists and is turned on, in order.</summary>
    public IEnumerable<(ItemConfig Item, ConnectionConfig Connection)> ItemsIn(string section) =>
        Items.Where(i => string.Equals(i.Section, section, StringComparison.OrdinalIgnoreCase))
             .Select(i => (Item: i, Connection: Connection(i.Connection)))
             .Where(x => x.Connection is { Enabled: true })
             .Select(x => (x.Item, x.Connection!));

    /// <summary>A short readable id: "claude", "tuya", then "custom-2"…</summary>
    public string NewConnectionId(string connector)
    {
        var id = connector.ToLowerInvariant();
        for (int n = 2; Connection(id) != null; n++) id = $"{connector.ToLowerInvariant()}-{n}";
        return id;
    }

    /// <summary>Drops a connection and everything shown from it (the caller forgets its secrets).</summary>
    public void RemoveConnection(string id)
    {
        Connections.RemoveAll(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        Items.RemoveAll(i => string.Equals(i.Connection, id, StringComparison.OrdinalIgnoreCase));
    }

    public static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Orbit");

    static string OldDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TokenGauge");

    /// <summary>
    /// The app used to be called TokenGauge: copy its settings and connections once. The encrypted secrets are
    /// tied to the Windows user, not the folder, so they keep working. The old folder is left as a backup.
    /// </summary>
    public static void MigrateFromOldName()
    {
        try
        {
            if (Directory.Exists(Dir) || !Directory.Exists(OldDir)) return;
            Directory.CreateDirectory(Dir);
            foreach (var name in new[] { "config.json", "smartlife.json", "icloud.json" })
            {
                var from = Path.Combine(OldDir, name);
                if (File.Exists(from)) File.Copy(from, Path.Combine(Dir, name));
            }
        }
        catch (Exception) { /* start fresh rather than not start */ }
    }

    public static string FilePath => Path.Combine(Dir, "config.json");

    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Loads the config, creating the default file on first run. Returns null + error if the file is invalid.</summary>
    public static AppConfig? TryLoad(out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(FilePath))
            {
                var def = CreateDefault();
                def.Save();
                return def;
            }
            // Right after Windows sign-in (encrypted AppData) or mid-save the file can read as empty
            // for a moment: wait a little before calling it broken.
            var text = File.ReadAllText(FilePath);
            for (int i = 0; i < 6 && string.IsNullOrWhiteSpace(text); i++)
            {
                System.Threading.Thread.Sleep(250);
                try { text = File.ReadAllText(FilePath); } catch (IOException) { }
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                // Say what Windows reports, so the log tells "really empty" from "can't be read yet".
                var info = new FileInfo(FilePath);
                error = $"{EmptyError} (Windows diz {info.Length} bytes, {info.Attributes})";
                return null;
            }
            var cfg = JsonSerializer.Deserialize<AppConfig>(text, Options);
            if (cfg == null) { error = EmptyError; return null; }
            if (cfg.ConfigVersion < CurrentVersion) ConfigMigration.ToV2(cfg, SecretStore.Default);
            return cfg;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public const string EmptyError = "config.json vazio";

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        // Write a temp file and swap it in, so nobody ever reads a half-written (empty) config.
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
        File.Move(tmp, FilePath, overwrite: true);
    }

    /// <summary>First run: Claude and Codex only when their login is on this PC; everything else is added later.</summary>
    public static AppConfig CreateDefault()
    {
        var cfg = new AppConfig { ConfigVersion = CurrentVersion, FirstRun = true };
        foreach (var id in TokenGauge.Providers.LocalLogins.Detected())
        {
            cfg.Connections.Add(new ConnectionConfig { Id = id, Connector = id });
            cfg.Items.Add(new ItemConfig { Connection = id, Section = "limits" });
        }
        return cfg;
    }

    /// <summary>True until the welcome screen is closed once.</summary>
    public bool FirstRun { get; set; }

    /// <summary>"pt" or "en". Empty = the Windows language.</summary>
    public string? Language { get; set; }
}
