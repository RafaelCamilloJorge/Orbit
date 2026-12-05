using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Providers;
using TokenGauge.SmartHome;

namespace TokenGauge.Batteries;

/// <summary>
/// Battery sensors from Home Assistant: any phone with the HA app (Android or iPhone), Zigbee and Xiaomi sensors.
/// Only the entities picked when connecting are shown (<paramref name="ids"/>).
/// </summary>
public sealed class HomeAssistantBatteries(HomeAssistantClient ha) : IBatterySource
{
    public string Via => "Home Assistant";
    public TimeSpan PollInterval => TimeSpan.FromMinutes(2);

    public async Task<IReadOnlyList<BatteryReading>> ReadAsync(CancellationToken ct) =>
        Read(await ha.StatesAsync(ct).ConfigureAwait(false));

    /// <summary>Every battery sensor, with "carregando" taken from a sibling charging sensor when there is one.</summary>
    public static List<BatteryReading> Read(List<JsonNode> states)
    {
        var list = new List<BatteryReading>();
        foreach (var e in states)
        {
            var id = J.Str(e["entity_id"]) ?? "";
            var attrs = e["attributes"];
            if (!id.StartsWith("sensor.", StringComparison.Ordinal) || J.Str(attrs?["device_class"]) != "battery") continue;
            if (J.Str(attrs?["unit_of_measurement"]) is { } unit && unit != "%") continue;
            var name = CleanName(J.Str(attrs?["friendly_name"]) ?? id);
            var prefix = Prefix(id);

            // The HA app adds "<phone>_battery_state" (Charging / Discharging / Full) and a charging binary sensor.
            bool charging = false, full = false;
            foreach (var s in states)
            {
                var sid = J.Str(s["entity_id"]) ?? "";
                if (sid == id || Prefix(sid) != prefix) continue;
                var value = (J.Str(s["state"]) ?? "").ToLowerInvariant();
                if (sid.StartsWith("binary_sensor.", StringComparison.Ordinal) && J.Str(s["attributes"]?["device_class"]) == "battery_charging")
                    charging = value == "on";
                else if (sid.EndsWith("_battery_state", StringComparison.Ordinal))
                {
                    charging |= value is "charging" or "carregando";
                    full = value is "full" or "carregado";
                }
            }
            DateTimeOffset? at = J.Time(e["last_updated"]) ?? J.Time(e["last_changed"]);
            bool online = J.Str(e["state"]) is not ("unavailable" or "unknown");
            list.Add(new BatteryReading(id, name, DeviceClasses.Guess(name), J.Num(e["state"]), charging, full, online, at));
        }
        return list;
    }

    static readonly string[] Suffixes = { " Battery Level", " Battery", " Nível da bateria", " Nível de bateria", " Bateria" };

    static string CleanName(string n)
    {
        foreach (var s in Suffixes)
            if (n.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return n[..^s.Length].Trim();
        return n;
    }

    /// <summary>"sensor.pixel_7_battery_level" → "pixel_7".</summary>
    static string Prefix(string entityId)
    {
        var name = entityId.Contains('.') ? entityId[(entityId.IndexOf('.') + 1)..] : entityId;
        int i = name.IndexOf("_battery", StringComparison.Ordinal);
        return i > 0 ? name[..i] : name;
    }
}

/// <summary>
/// The local receiver: a phone sends its own battery to this PC over the Wi-Fi (an iPhone Shortcuts automation,
/// Tasker or MacroDroid on Android). Off until a "receiver" connection exists. Accepts only
/// <c>POST /bateria/&lt;token&gt;</c> with a small JSON (<c>level</c>, <c>charging</c>), one random token per device,
/// and ignores everything else. Last values are kept in received-batteries.json (levels only, no secrets).
/// </summary>
public sealed class BatteryReceiver : IDisposable
{
    public const int DefaultPort = 47800;
    const int MaxBody = 4096;

    public static BatteryReceiver Shared { get; } = new();

    readonly ConcurrentDictionary<string, Received> _last = new();
    readonly object _gate = new();
    HashSet<string> _tokens = new();
    TcpListener? _listener;
    CancellationTokenSource? _stop;
    int _port;

    public sealed record Received(double Level, bool Charging, DateTimeOffset At);

    /// <summary>Raised (on a background thread) when a phone sends a reading.</summary>
    public event Action? Changed;

    public string? Error { get; private set; }
    public bool IsRunning => _listener != null;
    /// <summary>The port actually listened on (tests ask for any free one).</summary>
    public int Port => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0;

    static string StorePath => Path.Combine(Config.AppConfig.Dir, "received-batteries.json");

    BatteryReceiver()
    {
        try
        {
            if (File.Exists(StorePath) && JsonSerializer.Deserialize<Dictionary<string, Received>>(File.ReadAllText(StorePath)) is { } saved)
                foreach (var (k, v) in saved) _last[k] = v;
        }
        catch (Exception ex) { App.LogError(ex); }
    }

    public Received? Last(string token) => _last.TryGetValue(Key(token), out var r) ? r : null;

    /// <summary>Starts, restarts on another port, or stops (no tokens) the listener.</summary>
    public void Configure(IEnumerable<string> tokens, int port)
    {
        lock (_gate)
        {
            _tokens = tokens.Where(t => t.Length >= 16).ToHashSet();
            if (_tokens.Count == 0) { StopLocked(); return; }
            if (_listener != null && _port == port) return;
            StopLocked();
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                _listener = listener;
                _port = port;
                _stop = new CancellationTokenSource();
                Error = null;
                _ = AcceptLoop(listener, _stop.Token);
            }
            catch (SocketException ex)
            {
                Error = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? $"A porta {port} já está em uso por outro programa"
                    : "Não consegui abrir o receptor: " + ex.Message;
            }
        }
    }

    void StopLocked()
    {
        _stop?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _stop = null;
    }

    public void Dispose() { lock (_gate) StopLocked(); }

    async Task AcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => Handle(client, ct), ct);
        }
    }

    async Task Handle(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var stream = client.GetStream();
        int status;
        try
        {
            var (method, path, body) = await ReadRequest(stream, timeout.Token).ConfigureAwait(false);
            status = Accept(method, path, body, DateTimeOffset.Now) ? 200 : 404;
        }
        catch { status = 400; }
        var text = status == 200 ? "ok" : "";
        var reply = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 404 ? "Not Found" : "Bad Request")}\r\nContent-Type: text/plain\r\nContent-Length: {text.Length}\r\nConnection: close\r\n\r\n{text}");
        try { await stream.WriteAsync(reply, timeout.Token).ConfigureAwait(false); } catch { }
    }

    /// <summary>Reads one small HTTP/1.1 request. Anything large or odd throws.</summary>
    static async Task<(string Method, string Path, string Body)> ReadRequest(Stream stream, CancellationToken ct)
    {
        var buf = new byte[MaxBody + 2048];
        int len = 0, headerEnd = -1;
        while (headerEnd < 0)
        {
            int n = await stream.ReadAsync(buf.AsMemory(len), ct).ConfigureAwait(false);
            if (n == 0) throw new IOException();
            len += n;
            headerEnd = IndexOf(buf, len, "\r\n\r\n"u8);
            if (headerEnd < 0 && len >= buf.Length) throw new IOException();
        }
        var head = Encoding.ASCII.GetString(buf, 0, headerEnd).Split("\r\n");
        var first = head[0].Split(' ');
        if (first.Length < 2) throw new IOException();
        int contentLength = 0;
        foreach (var h in head.Skip(1))
            if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                contentLength = int.Parse(h[15..].Trim(), CultureInfo.InvariantCulture);
        if (contentLength < 0 || contentLength > MaxBody) throw new IOException();
        int bodyStart = headerEnd + 4;
        while (len - bodyStart < contentLength)
        {
            int n = await stream.ReadAsync(buf.AsMemory(len), ct).ConfigureAwait(false);
            if (n == 0) break;
            len += n;
        }
        var body = Encoding.UTF8.GetString(buf, bodyStart, Math.Min(contentLength, len - bodyStart));
        return (first[0], first[1], body);
    }

    static int IndexOf(byte[] buf, int len, ReadOnlySpan<byte> what) => buf.AsSpan(0, len).IndexOf(what);

    /// <summary>Takes a reading if the method, path and token are right. Exposed for tests.</summary>
    public bool Accept(string method, string path, string body, DateTimeOffset now)
    {
        if (method != "POST") return false;
        var q = path.IndexOf('?');
        var route = q >= 0 ? path[..q] : path;
        const string prefix = "/bateria/";
        if (!route.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var token = Uri.UnescapeDataString(route[prefix.Length..].TrimEnd('/'));
        lock (_gate) if (!_tokens.Contains(token)) return false;

        double? level = null;
        bool charging = false;
        try
        {
            var json = body.Trim().Length > 0 ? JsonNode.Parse(body) : null;
            level = ParseLevel(json?["level"] ?? json?["battery"] ?? json?["nivel"]);
            charging = ParseBool(json?["charging"] ?? json?["carregando"]);
        }
        catch (JsonException) { }
        if (level == null && q >= 0)
            foreach (var pair in path[(q + 1)..].Split('&'))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length != 2) continue;
                var v = Uri.UnescapeDataString(kv[1]);
                if (kv[0] is "level" or "battery") level = ParseLevel(JsonValue.Create(v));
                else if (kv[0] == "charging") charging = ParseBool(JsonValue.Create(v));
            }
        if (level is not double l) return false;

        _last[Key(token)] = new Received(l, charging, now);
        Save();
        Changed?.Invoke();
        return true;
    }

    /// <summary>0..100. Shortcuts may send 0..1 ("0.82") or text ("82%").</summary>
    public static double? ParseLevel(JsonNode? n)
    {
        var text = J.Str(n) ?? n?.ToJsonString();
        var raw = J.Num(n) ?? (text is { } s && double.TryParse(s.Replace("%", "").Replace(',', '.').Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null);
        if (raw is not double v || double.IsNaN(v)) return null;
        bool fraction = v > 0 && v < 1 || (v == 1 && (J.Str(n) ?? n?.ToJsonString() ?? "").Contains('.'));
        return Math.Clamp(fraction ? v * 100 : v, 0, 100);
    }

    static bool ParseBool(JsonNode? n)
    {
        if (n is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        var s = (J.Str(n) ?? n?.ToJsonString() ?? "").Trim('"').ToLowerInvariant();
        return s is "true" or "1" or "yes" or "sim" or "on" or "charging" or "carregando";
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Config.AppConfig.Dir);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(_last.ToDictionary(kv => kv.Key, kv => kv.Value)));
        }
        catch (Exception ex) { App.LogError(ex); }
    }

    /// <summary>The file keys readings by a hash of the token, so the token itself is never written in clear.</summary>
    static string Key(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..16];

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>This PC's address on the home network, for the link the phone calls.</summary>
    public static string LocalAddress()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                         .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                         .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count > 0))
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address) &&
                        !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        return a.Address.ToString();
        }
        catch (Exception ex) { App.LogError(ex); }
        return "IP-DO-PC";
    }

    public static string Url(string token, int port) => $"http://{LocalAddress()}:{port}/bateria/{token}";
}

/// <summary>One phone that sends its own battery to the receiver.</summary>
public sealed class ReceiverBatteries(string token, string name, DeviceClass cls) : IBatterySource
{
    public string Via => "o próprio aparelho";
    public TimeSpan PollInterval => TimeSpan.FromSeconds(30);

    public Task<IReadOnlyList<BatteryReading>> ReadAsync(CancellationToken ct)
    {
        var last = BatteryReceiver.Shared.Last(token);
        IReadOnlyList<BatteryReading> list = new[]
        {
            new BatteryReading("phone", name, cls, last?.Level, last?.Charging ?? false, ReadAt: last?.At),
        };
        return Task.FromResult(list);
    }
}
