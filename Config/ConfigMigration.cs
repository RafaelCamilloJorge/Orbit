using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace TokenGauge.Config;

/// <summary>
/// Version 1 → 2: "providers" become connections + items, and the separate smartlife.json / icloud.json become
/// connections too. Secrets move into secrets.json still encrypted (they are never decrypted on the way), and the
/// API keys that sat in clear text in config.json move there as well.
/// Everything from before is copied to %APPDATA%\Orbit\backup-v1 first.
/// </summary>
public static class ConfigMigration
{
    public static string BackupDir => Path.Combine(AppConfig.Dir, "backup-v1");

    public static void ToV2(AppConfig cfg, SecretStore secrets)
    {
        var old = new[] { "config.json", "smartlife.json", "icloud.json" };
        Directory.CreateDirectory(BackupDir);
        foreach (var name in old)
        {
            var from = Path.Combine(AppConfig.Dir, name);
            var to = Path.Combine(BackupDir, name);
            if (File.Exists(from) && !File.Exists(to)) File.Copy(from, to);
        }

        // AI services, in the order they had
        foreach (var p in cfg.Providers ?? new List<ProviderConfig>())
        {
            var connector = (p.Type ?? "").Trim().ToLowerInvariant() switch
            {
                "http" => "custom",
                var t when t.Length > 0 => t,
                _ => "custom",
            };
            var conn = new ConnectionConfig
            {
                Id = cfg.NewConnectionId(connector),
                Connector = connector,
                Name = string.IsNullOrWhiteSpace(p.Name) ? null : p.Name,
                Enabled = p.Enabled,
                Accent = string.IsNullOrWhiteSpace(p.Accent) ? null : p.Accent,
            };
            if (connector == "custom")
            {
                void Put(string key, string? value) { if (!string.IsNullOrWhiteSpace(value)) conn.Settings[key] = value; }
                Put("url", p.Url);
                Put("usedPercentPath", p.UsedPercentPath);
                Put("usedPath", p.UsedPath);
                Put("limitPath", p.LimitPath);
                Put("resetPath", p.ResetPath);
                Put("label", p.Label);
                if (p.Headers is { Count: > 0 } h)
                    secrets.Set(conn.Id, "headers", string.Join("\n", h.Select(kv => $"{kv.Key}: {kv.Value}")));
            }
            if (!string.IsNullOrWhiteSpace(p.ApiKey)) secrets.Set(conn.Id, "apiKey", p.ApiKey.Trim());
            cfg.Connections.Add(conn);
            cfg.Items.Add(new ItemConfig { Connection = conn.Id, Section = "limits" });
        }

        MigrateSmartLife(cfg, secrets);
        MigrateICloud(cfg, secrets);

        cfg.Providers = null;
        cfg.ConfigVersion = AppConfig.CurrentVersion;
        cfg.Save();

        // Only now that everything is saved: the old files stay in backup-v1.
        foreach (var name in old.Skip(1))
        {
            try { File.Delete(Path.Combine(AppConfig.Dir, name)); } catch (Exception ex) { App.LogError(ex); }
        }
    }

    static JsonNode? Read(string name)
    {
        var path = Path.Combine(AppConfig.Dir, name);
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null; }
        catch (Exception ex) { App.LogError(ex); return null; }
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    static void MigrateSmartLife(AppConfig cfg, SecretStore secrets)
    {
        var s = Read("smartlife.json");
        var target = s?["Target"];
        if (Str(s?["AccessId"]) is not { } accessId || Str(s?["Endpoint"]) is not { } endpoint ||
            Str(s?["ProtectedSecret"]) is not { } secret || Str(target?["Id"]) is not { } deviceId) return;

        var id = cfg.NewConnectionId("tuya");
        cfg.Connections.Add(new ConnectionConfig
        {
            Id = id,
            Connector = "tuya",
            Name = "Smart Life",
            Settings = { ["accessId"] = accessId, ["endpoint"] = endpoint },
        });
        secrets.SetProtected(id, "accessSecret", secret);

        // AcKind was written as a number: 0 = Wi-Fi device, 1 = infrared remote
        var kind = target?["Kind"] is JsonValue k && k.TryGetValue<int>(out var n) ? n
                 : Str(target?["Kind"]) is { } ks && ks.Equals("Infrared", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var data = new Dictionary<string, string> { ["kind"] = kind == 1 ? "infrared" : "device" };
        if (Str(target?["HubId"]) is { } hub) data["hubId"] = hub;
        if (Str(target?["SwitchCode"]) is { } code) data["switchCode"] = code;
        if (Str(target?["Description"]) is { } desc) data["description"] = desc;
        cfg.Items.Add(new ItemConfig
        {
            Connection = id,
            Device = deviceId,
            Section = "home",
            Name = Str(target?["Name"]),
            Data = data,
        });
    }

    static void MigrateICloud(AppConfig cfg, SecretStore secrets)
    {
        var s = Read("icloud.json");
        if (Str(s?["ProtectedState"]) is not { } state) return;

        var id = cfg.NewConnectionId("icloud");
        cfg.Connections.Add(new ConnectionConfig { Id = id, Connector = "icloud", Name = "iCloud" });
        secrets.SetProtected(id, "state", state);
        foreach (var d in s?["DeviceIds"] as JsonArray ?? new JsonArray())
            if (Str(d) is { } deviceId)
                cfg.Items.Add(new ItemConfig { Connection = id, Device = deviceId, Section = "batteries" });
    }
}
