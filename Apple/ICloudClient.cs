using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Providers;

namespace TokenGauge.Apple;

public enum AppleError { General, NeedsLogin, WrongCredentials, WrongCode }

public sealed class AppleException(string message, AppleError kind = AppleError.General) : Exception(message)
{
    public AppleError Kind { get; } = kind;
}

public sealed record TrustedPhone(int Id, string Number);

public sealed class AppleDevice
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    /// <summary>"iPhone", "Watch", "iPad", "Mac", "Accessory"…</summary>
    public string DeviceClass { get; init; } = "";
    /// <summary>0..1, or null when Apple doesn't know.</summary>
    public double? Battery { get; init; }
    /// <summary>"Charging", "NotCharging", "Charged", "Unknown".</summary>
    public string BatteryStatus { get; init; } = "";
    public bool Online { get; init; }

    public bool IsCharging => BatteryStatus is "Charging";
    public bool IsCharged => BatteryStatus is "Charged";
}

/// <summary>Everything needed to stay signed in. Kept encrypted in the secret store (secrets.json). Never holds the password.</summary>
public sealed class ICloudState
{
    public string ClientId { get; set; } = "";
    public string AccountName { get; set; } = "";
    public string? Scnt { get; set; }
    public string? SessionId { get; set; }
    public string? AuthAttributes { get; set; }
    public string? SessionToken { get; set; }
    public string? TrustToken { get; set; }
    public string? AccountCountry { get; set; }
    public string? Dsid { get; set; }
    public string? FindMeUrl { get; set; }
    public List<StoredCookie> Cookies { get; set; } = new();
}

public sealed class StoredCookie
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Path { get; set; } = "/";
    public DateTime Expires { get; set; }
    public bool Secure { get; set; }
    public bool HttpOnly { get; set; }
}

/// <summary>
/// Signs in to iCloud the way icloud.com does (SRP + two-factor code) and reads battery levels from Find My.
/// Unofficial: Apple doesn't publish this API, so it can change. Port of the pyicloud library's flow.
/// </summary>
public sealed class ICloudClient : IDisposable
{
    const string AuthRoot = "https://idmsa.apple.com/appleauth/auth";
    const string SetupRoot = "https://setup.icloud.com/setup/ws/1";
    const string Home = "https://www.icloud.com";
    const string WidgetKey = "d39ba9916b7251055b22c7f910e2ea796ee65e98b2ddecea8f5dde8d9d1a815d";
    const string UserAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.3.1 Safari/605.1.15";
    const string BuildNumber = "2534Project66";
    const string MasteringNumber = "2534B22";

    static readonly string ClientInfo = new JsonObject
    {
        ["U"] = UserAgent, ["L"] = "en-US", ["Z"] = "GMT+00:00", ["V"] = "1.1", ["F"] = "",
    }.ToJsonString();

    readonly HttpClient _http;
    readonly CookieContainer _cookies = new();
    readonly SemaphoreSlim _lock = new(1, 1);
    JsonNode? _serverContext;
    string _lastText = "";

    /// <summary>Diagnostics sink (no secrets are ever passed to it).</summary>
    public static Action<string>? Log { get; set; }

    public ICloudState State { get; }

    /// <param name="handler">For tests. Normally a cookie-keeping HttpClientHandler.</param>
    public ICloudClient(ICloudState? state = null, HttpMessageHandler? handler = null)
    {
        State = state ?? new ICloudState();
        if (string.IsNullOrEmpty(State.ClientId)) State.ClientId = Guid.NewGuid().ToString().ToLowerInvariant();
        foreach (var c in State.Cookies)
        {
            try { _cookies.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain) { Expires = c.Expires, Secure = c.Secure, HttpOnly = c.HttpOnly }); }
            catch (Exception) { /* skip a cookie .NET won't take back */ }
        }
        handler ??= new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public void Dispose() => _http.Dispose();

    // ── sign in ──────────────────────────────────────────────────────────────

    /// <returns>true when signed in; false when Apple wants a two-factor code.</returns>
    public async Task<bool> SignInAsync(string account, string password, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            account = account.Trim();
            if (!string.Equals(State.AccountName, account, StringComparison.OrdinalIgnoreCase)) State.TrustToken = null;
            State.AccountName = account;
            State.Scnt = State.SessionId = State.AuthAttributes = null;
            _serverContext = null;

            var cid = State.ClientId;
            // Same page icloud.com opens first; it hands out the scnt / session ids the next calls need.
            await SendAsync(HttpMethod.Get,
                $"{AuthRoot}/authorize/signin?frame_id={cid}&skVersion=7&iframeid={cid}&client_id={WidgetKey}" +
                $"&response_type=code&redirect_uri={Uri.EscapeDataString(Home)}&response_mode=web_message&state={cid}&authVersion=latest",
                null, auth: true, ct, accept: "text/html");

            var srp = new SrpClient();
            var init = await SendAsync(HttpMethod.Post, $"{AuthRoot}/signin/init", new JsonObject
            {
                ["a"] = Convert.ToBase64String(srp.ABytes),
                ["accountName"] = account,
                ["protocols"] = new JsonArray("s2k", "s2k_fo"),
            }, auth: true, ct);
            if (init.Status != HttpStatusCode.OK || init.Body is null)
                throw Fail(init, "A Apple recusou o Apple ID");

            var salt = Convert.FromBase64String(J.Str(init.Body["salt"]) ?? "");
            var b = Convert.FromBase64String(J.Str(init.Body["b"]) ?? "");
            var iterations = (int)(J.Num(init.Body["iteration"]) ?? 0);
            var protocol = J.Str(init.Body["protocol"]) ?? "s2k";
            if (salt.Length == 0 || b.Length == 0 || iterations <= 0)
                throw new AppleException("A Apple respondeu num formato que eu não conheço");

            var key = SrpClient.DerivePassword(password, salt, iterations, protocol);
            var (m1, m2) = srp.ProcessChallenge(account, key, salt, b);

            var trust = new JsonArray();
            if (!string.IsNullOrEmpty(State.TrustToken)) trust.Add(State.TrustToken);
            var done = await SendAsync(HttpMethod.Post, $"{AuthRoot}/signin/complete?isRememberMeEnabled=true", new JsonObject
            {
                ["accountName"] = account,
                ["c"] = init.Body["c"]?.DeepClone(),
                ["m1"] = Convert.ToBase64String(m1),
                ["m2"] = Convert.ToBase64String(m2),
                ["rememberMe"] = true,
                ["trustTokens"] = trust,
            }, auth: true, ct);

            switch ((int)done.Status)
            {
                case 200: return await AccountLoginAsync(ct);
                case 409: return false; // two-factor code needed
                case 401: throw new AppleException("Apple ID ou senha incorretos", AppleError.WrongCredentials);
                case 412:
                    throw new AppleException("A Apple quer que você confirme algo na conta (termos ou segurança). " +
                                             "Entre uma vez em icloud.com pelo navegador e tente de novo.");
                default: throw Fail(done, "A Apple recusou o login");
            }
        }
        finally { _lock.Release(); }
    }

    /// <summary>Phone numbers Apple can text the code to (shown masked, as Apple sends them).</summary>
    public async Task<List<TrustedPhone>> GetTrustedPhonesAsync(CancellationToken ct)
    {
        var list = new List<TrustedPhone>();
        var json = await SendAsync(HttpMethod.Get, AuthRoot, null, auth: true, ct, accept: "application/json");
        CollectPhones(json.Body, list);
        string shape = $"json {(int)json.Status}: {Shape(json.Body)}";
        if (list.Count > 0) return list;

        // icloud.com reads them from the "boot_args" script of the HTML page instead.
        var html = await SendAsync(HttpMethod.Get, AuthRoot, null, auth: true, ct, accept: "text/html");
        var m = Regex.Match(_lastText, @"<script[^>]*class=""[^""]*boot_args[^""]*""[^>]*>(.*?)</script>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        JsonNode? boot = null;
        if (m.Success)
        {
            try { boot = JsonNode.Parse(m.Groups[1].Value); } catch (Exception) { /* not JSON */ }
        }
        CollectPhones(boot ?? html.Body, list);
        if (list.Count == 0)
            Log?.Invoke($"iCloud: nenhum telefone para SMS. {shape} | html {(int)html.Status}, boot_args {(m.Success ? "sim" : "não")}: {Shape(boot ?? html.Body)}");
        return list;
    }

    /// <summary>Finds trustedPhoneNumbers / trustedPhoneNumber anywhere in the response.</summary>
    static void CollectPhones(JsonNode? node, List<TrustedPhone> list)
    {
        switch (node)
        {
            case JsonArray arr:
                foreach (var item in arr) CollectPhones(item, list);
                break;
            case JsonObject obj:
                foreach (var (name, value) in obj)
                {
                    if (name is "trustedPhoneNumbers" or "trustedPhoneNumber")
                    {
                        foreach (var p in value is JsonArray a ? a.OfType<JsonObject>() : value is JsonObject one ? new[] { one } : Array.Empty<JsonObject>())
                        {
                            if (J.Num(p["id"]) is not double id || list.Any(x => x.Id == (int)id)) continue;
                            var number = J.Str(p["numberWithDialCode"]) ?? J.Str(p["obfuscatedNumber"]) ?? $"Telefone {id}";
                            list.Add(new TrustedPhone((int)id, number));
                        }
                    }
                    else CollectPhones(value, list);
                }
                break;
        }
    }

    /// <summary>The structure of a response with every value hidden, for the error log.</summary>
    static string Shape(JsonNode? n, int depth = 0) => n switch
    {
        null => "null",
        _ when depth > 4 => "…",
        JsonObject o => "{" + string.Join(", ", o.Take(25).Select(kv => kv.Key + ":" + Shape(kv.Value, depth + 1))) + "}",
        JsonArray a => $"[{a.Count}]" + (a.Count > 0 ? Shape(a[0], depth + 1) : ""),
        JsonValue v when v.TryGetValue<string>(out _) => "s",
        JsonValue v when v.TryGetValue<bool>(out _) => "b",
        _ => "n",
    };

    public async Task SendSmsAsync(int phoneId, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Put, $"{AuthRoot}/verify/phone", new JsonObject
        {
            ["phoneNumber"] = new JsonObject { ["id"] = phoneId },
            ["mode"] = "sms",
        }, auth: true, ct, accept: "application/json");
        if ((int)r.Status is < 200 or > 299) throw Fail(r, "A Apple não enviou o SMS");
    }

    /// <param name="smsPhoneId">The phone the SMS went to; null for a code shown on an iPhone or Apple Watch.</param>
    /// <param name="fallbackPhoneId">A trusted phone to try when the device route rejects the code: Apple sometimes
    /// texts the code on its own, without the "Enviar SMS" click, and an SMS code only passes the phone route.</param>
    public async Task<bool> VerifyCodeAsync(string code, int? smsPhoneId, CancellationToken ct, int? fallbackPhoneId = null)
    {
        await _lock.WaitAsync(ct);
        try
        {
            code = new string(code.Where(char.IsDigit).ToArray());

            async Task<(HttpStatusCode Status, JsonNode? Body)> Post(int? phoneId) => phoneId is int id
                ? await SendAsync(HttpMethod.Post, $"{AuthRoot}/verify/phone/securitycode", new JsonObject
                {
                    ["phoneNumber"] = new JsonObject { ["id"] = id },
                    ["securityCode"] = new JsonObject { ["code"] = code },
                    ["mode"] = "sms",
                }, auth: true, ct, accept: "application/json")
                : await SendAsync(HttpMethod.Post, $"{AuthRoot}/verify/trusteddevice/securitycode", new JsonObject
                {
                    ["securityCode"] = new JsonObject { ["code"] = code },
                }, auth: true, ct, accept: "application/json");

            static bool Accepted((HttpStatusCode Status, JsonNode? Body) r)
            {
                int s = (int)r.Status;
                return s is >= 200 and <= 299 or 412
                       || (s == 409 && r.Body?["securityCode"]?["valid"] is JsonValue v && v.TryGetValue<bool>(out var valid) && valid);
            }
            static bool Rejected((HttpStatusCode Status, JsonNode? Body) r) => (int)r.Status is 400 or 401 or 403;

            var r = await Post(smsPhoneId);
            // Not the route the code came from? Try the other one once.
            int? other = smsPhoneId == null ? fallbackPhoneId : null;
            if (!Accepted(r) && Rejected(r) && (other != null || smsPhoneId != null))
                r = await Post(other);

            if (!Accepted(r))
            {
                if (Rejected(r)) throw new AppleException("Código incorreto ou vencido", AppleError.WrongCode);
                throw Fail(r, "A Apple recusou o código");
            }

            // Ask Apple to trust this "browser", so the code isn't needed every time.
            var trust = await SendAsync(HttpMethod.Get, $"{AuthRoot}/2sv/trust", null, auth: true, ct);
            if ((int)trust.Status is < 200 or > 299) throw Fail(trust, "A Apple não confirmou o login");
            return await AccountLoginAsync(ct);
        }
        finally { _lock.Release(); }
    }

    async Task<bool> AccountLoginAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(State.SessionToken)) throw new AppleException("Entre de novo na conta Apple", AppleError.NeedsLogin);
        var r = await SendAsync(HttpMethod.Post, $"{SetupRoot}/accountLogin?{Params(withDsid: false)}", new JsonObject
        {
            ["accountCountryCode"] = State.AccountCountry,
            ["dsWebAuthToken"] = State.SessionToken,
            ["extended_login"] = true,
            ["trustToken"] = State.TrustToken ?? "",
        }, auth: false, ct);
        if (r.Status != HttpStatusCode.OK || r.Body is null)
        {
            if ((int)r.Status is 401 or 403 or 421) throw new AppleException("A sessão da Apple expirou. Entre de novo.", AppleError.NeedsLogin);
            throw Fail(r, "A Apple recusou o login");
        }
        return ApplyAccount(r.Body);
    }

    /// <returns>false when the session still needs a two-factor code.</returns>
    bool ApplyAccount(JsonNode body)
    {
        State.Dsid = J.Str(body["dsInfo"]?["dsid"]) ?? J.Num(body["dsInfo"]?["dsid"])?.ToString("0") ?? State.Dsid;
        State.FindMeUrl = J.Str(body["webservices"]?["findme"]?["url"])?.TrimEnd('/') ?? State.FindMeUrl;
        SaveCookies();

        bool trusted = body["hsaTrustedBrowser"] is JsonValue t && t.TryGetValue<bool>(out var tb) && tb;
        bool twoFactor = J.Num(body["dsInfo"]?["hsaVersion"]) == 2;
        if (twoFactor && !trusted) return false;
        if (string.IsNullOrEmpty(State.FindMeUrl))
            throw new AppleException("Esta conta Apple não tem o Buscar (Find My) disponível no iCloud.com");
        return true;
    }

    /// <summary>Re-opens the saved session without the password: cookies first, then the saved session token.</summary>
    async Task ResumeAsync(CancellationToken ct)
    {
        if (HasCookie("X-APPLE-WEBAUTH-TOKEN"))
        {
            var r = await SendAsync(HttpMethod.Post, $"{SetupRoot}/validate?{Params(withDsid: false)}", null, auth: false, ct, raw: "null");
            if (r.Status == HttpStatusCode.OK && r.Body != null && ApplyAccount(r.Body)) return;
        }
        if (!await AccountLoginAsync(ct)) throw new AppleException("A Apple pediu o código de novo. Reconecte a conta.", AppleError.NeedsLogin);
    }

    // ── Find My ──────────────────────────────────────────────────────────────

    public async Task<List<AppleDevice>> GetDevicesAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (string.IsNullOrEmpty(State.FindMeUrl) || string.IsNullOrEmpty(State.Dsid)) await ResumeAsync(ct);

            for (int attempt = 0; ; attempt++)
            {
                var body = new JsonObject
                {
                    ["clientContext"] = new JsonObject
                    {
                        ["appName"] = "iCloud Find (Web)",
                        ["appVersion"] = "2.0",
                        ["apiVersion"] = "3.0",
                        ["deviceListVersion"] = 1,
                        ["fmly"] = false, // only this account's own devices
                        ["timezone"] = "US/Pacific",
                        ["inactiveTime"] = 0,
                    },
                };
                if (_serverContext != null) body["serverContext"] = _serverContext.DeepClone();

                var action = _serverContext == null ? "initClient" : "refreshClient";
                var r = await SendAsync(HttpMethod.Post, $"{State.FindMeUrl}/fmipservice/client/web/{action}?{Params(withDsid: true)}",
                    body, auth: false, ct);

                if (r.Status == HttpStatusCode.OK && r.Body != null)
                {
                    if (r.Body["serverContext"] is JsonObject ctx)
                    {
                        var copy = (JsonObject)ctx.DeepClone();
                        copy["theftLoss"] = null;
                        _serverContext = copy;
                    }
                    SaveCookies();
                    return ParseDevices(r.Body["content"] as JsonArray);
                }

                int s = (int)r.Status;
                if (attempt == 0 && s is 401 or 403 or 421 or 450)
                {
                    _serverContext = null;
                    await ResumeAsync(ct);
                    continue;
                }
                if (s is 401 or 403 or 421 or 450) throw new AppleException("A sessão da Apple expirou. Entre de novo.", AppleError.NeedsLogin);
                throw Fail(r, "O Buscar não respondeu");
            }
        }
        finally { _lock.Release(); }
    }

    static List<AppleDevice> ParseDevices(JsonArray? content)
    {
        var list = new List<AppleDevice>();
        foreach (var d in content?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
        {
            var id = J.Str(d["id"]);
            if (string.IsNullOrEmpty(id)) continue;
            var level = J.Num(d["batteryLevel"]);
            var status = J.Str(d["batteryStatus"]) ?? "Unknown";
            list.Add(new AppleDevice
            {
                Id = id,
                Name = J.Str(d["name"]) ?? J.Str(d["deviceDisplayName"]) ?? "Aparelho",
                Model = J.Str(d["deviceDisplayName"]) ?? "",
                DeviceClass = J.Str(d["deviceClass"]) ?? "",
                // Apple reports 0 with status "Unknown" when it simply doesn't know.
                Battery = level is double l && !(l <= 0 && status == "Unknown") ? Math.Clamp(l > 1 ? l / 100 : l, 0, 1) : null,
                BatteryStatus = status,
                Online = (J.Str(d["deviceStatus"]) ?? J.Num(d["deviceStatus"])?.ToString("0")) == "200",
            });
        }
        return list;
    }

    // ── plumbing ─────────────────────────────────────────────────────────────

    string Params(bool withDsid)
    {
        var p = $"clientBuildNumber={BuildNumber}&clientMasteringNumber={MasteringNumber}&clientId={State.ClientId}";
        if (withDsid && !string.IsNullOrEmpty(State.Dsid)) p += "&dsid=" + Uri.EscapeDataString(State.Dsid);
        return p;
    }

    async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(
        HttpMethod method, string url, JsonNode? body, bool auth, CancellationToken ct, string? accept = null, string? raw = null)
    {
        using var req = new HttpRequestMessage(method, url);
        var h = req.Headers;
        h.TryAddWithoutValidation("User-Agent", UserAgent);
        h.TryAddWithoutValidation("Origin", Home);
        h.TryAddWithoutValidation("Referer", auth ? "https://idmsa.apple.com" : Home + "/");
        h.TryAddWithoutValidation("Accept", accept ?? (auth ? "application/json, text/javascript" : "application/json"));
        if (auth)
        {
            h.TryAddWithoutValidation("X-Apple-OAuth-Client-Id", WidgetKey);
            h.TryAddWithoutValidation("X-Apple-OAuth-Client-Type", "firstPartyAuth");
            h.TryAddWithoutValidation("X-Apple-OAuth-Redirect-URI", Home);
            h.TryAddWithoutValidation("X-Apple-OAuth-Require-Grant-Code", "true");
            h.TryAddWithoutValidation("X-Apple-OAuth-Response-Mode", "web_message");
            h.TryAddWithoutValidation("X-Apple-OAuth-Response-Type", "code");
            h.TryAddWithoutValidation("X-Apple-OAuth-State", State.ClientId);
            h.TryAddWithoutValidation("X-Apple-Frame-Id", State.ClientId);
            h.TryAddWithoutValidation("X-Apple-Widget-Key", WidgetKey);
            h.TryAddWithoutValidation("X-Apple-FD-Client-Info", ClientInfo);
            if (!string.IsNullOrEmpty(State.Scnt)) h.TryAddWithoutValidation("scnt", State.Scnt);
            if (!string.IsNullOrEmpty(State.SessionId)) h.TryAddWithoutValidation("X-Apple-ID-Session-Id", State.SessionId);
            if (!string.IsNullOrEmpty(State.AuthAttributes)) h.TryAddWithoutValidation("X-Apple-Auth-Attributes", State.AuthAttributes);
        }
        if (raw != null || body != null)
            req.Content = new StringContent(raw ?? body!.ToJsonString(), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct);
        Capture(resp);
        var text = await resp.Content.ReadAsStringAsync(ct);
        _lastText = text;
        JsonNode? node = null;
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try { node = JsonNode.Parse(trimmed); } catch (Exception) { /* not JSON after all */ }
        }
        return (resp.StatusCode, node);
    }

    void Capture(HttpResponseMessage resp)
    {
        string? Get(string name) =>
            resp.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault(x => !string.IsNullOrEmpty(x)) : null;

        State.AccountCountry = Get("X-Apple-ID-Account-Country") ?? State.AccountCountry;
        State.SessionId = Get("X-Apple-ID-Session-Id") ?? State.SessionId;
        State.AuthAttributes = Get("X-Apple-Auth-Attributes") ?? State.AuthAttributes;
        State.SessionToken = Get("X-Apple-Session-Token") ?? State.SessionToken;
        State.TrustToken = Get("X-Apple-TwoSV-Trust-Token") ?? State.TrustToken;
        State.Scnt = Get("scnt") ?? State.Scnt;
    }

    bool HasCookie(string name) => _cookies.GetAllCookies().Any(c => c.Name == name && !c.Expired);

    void SaveCookies() =>
        State.Cookies = _cookies.GetAllCookies().Where(c => !c.Expired).Select(c => new StoredCookie
        {
            Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path,
            Expires = c.Expires, Secure = c.Secure, HttpOnly = c.HttpOnly,
        }).ToList();

    static AppleException Fail((HttpStatusCode Status, JsonNode? Body) r, string fallback)
    {
        var msg = J.Str(r.Body?["serviceErrors"]?[0]?["message"])
                  ?? J.Str(r.Body?["errorMessage"])
                  ?? J.Str(r.Body?["error"]);
        if ((int)r.Status == 429) msg ??= "Muitas tentativas. Espere um pouco.";
        return new AppleException(msg is null ? $"{fallback} (HTTP {(int)r.Status})" : $"{fallback}: {msg}");
    }
}
