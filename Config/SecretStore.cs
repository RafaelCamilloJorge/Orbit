using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TokenGauge.Config;

/// <summary>Where connections keep their secrets (API keys, access secrets, sessions).</summary>
public interface ISecretStore
{
    string? Get(string connectionId, string key);
    void Set(string connectionId, string key, string? value);
    /// <summary>Forgets every secret of a connection.</summary>
    void RemoveAll(string connectionId);
}

/// <summary>
/// secrets.json in %APPDATA%\Orbit: one entry per "connectionId/key", each encrypted with Windows DPAPI
/// (CurrentUser), so only this Windows user on this PC can read it. Nothing here is ever written in clear text.
/// </summary>
public sealed class SecretStore : ISecretStore
{
    public static SecretStore Default { get; } = new(Path.Combine(AppConfig.Dir, "secrets.json"));

    readonly string _path;
    readonly object _lock = new();
    Dictionary<string, string>? _entries;

    public SecretStore(string path) => _path = path;

    static string Key(string connectionId, string key) => connectionId + "/" + key;

    public string? Get(string connectionId, string key)
    {
        lock (_lock)
        {
            if (!Entries.TryGetValue(Key(connectionId, key), out var b64) || string.IsNullOrEmpty(b64)) return null;
            return Unprotect(b64);
        }
    }

    public void Set(string connectionId, string key, string? value)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(value)) Entries.Remove(Key(connectionId, key));
            else Entries[Key(connectionId, key)] = Protect(value);
            Save();
        }
    }

    /// <summary>Takes a value that is already DPAPI-protected the same way (UTF-8, CurrentUser, no entropy).
    /// Used to move the old smartlife.json / icloud.json secrets without ever decrypting them.</summary>
    public void SetProtected(string connectionId, string key, string protectedBase64)
    {
        lock (_lock)
        {
            Entries[Key(connectionId, key)] = protectedBase64;
            Save();
        }
    }

    public void RemoveAll(string connectionId)
    {
        lock (_lock)
        {
            var prefix = connectionId + "/";
            foreach (var k in Entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) Entries.Remove(k);
            Save();
        }
    }

    public static string Protect(string value) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));

    public static string Unprotect(string b64) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(b64), null, DataProtectionScope.CurrentUser));

    Dictionary<string, string> Entries
    {
        get
        {
            if (_entries != null) return _entries;
            if (!File.Exists(_path)) return _entries = new(StringComparer.Ordinal);
            try
            {
                var text = File.ReadAllText(_path);
                if (!string.IsNullOrWhiteSpace(text))
                    return _entries = JsonSerializer.Deserialize<Dictionary<string, string>>(text) ?? new(StringComparer.Ordinal);
            }
            catch (Exception ex) { App.LogError(ex); }
            // The file is there but can't be read right now (it can read as empty for a while after Windows
            // starts): don't remember that, try again next time, and never save over it (see Save).
            return new(StringComparer.Ordinal);
        }
    }

    void Save()
    {
        if (_entries == null && File.Exists(_path))
            throw new IOException("Ainda não deu para ler o secrets.json; nada foi salvo para não apagar suas chaves.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Entries, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true); // never leave a half-written file behind
    }
}
