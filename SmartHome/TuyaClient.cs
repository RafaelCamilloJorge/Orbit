using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Providers;

namespace TokenGauge.SmartHome;

public sealed record TuyaCredentials(string AccessId, string AccessSecret, string Endpoint);

public sealed record TuyaRegion(string Name, string Endpoint)
{
    // https://developer.tuya.com/en/docs/iot/api-request?id=Ka4a8uuo1j4t4
    public static readonly TuyaRegion[] All =
    {
        new("Western America (EUA Oeste)", "https://openapi.tuyaus.com"),
        new("Eastern America (EUA Leste)", "https://openapi-ueaz.tuyaus.com"),
        new("Central Europe", "https://openapi.tuyaeu.com"),
        new("Western Europe", "https://openapi-weaz.tuyaeu.com"),
        new("India", "https://openapi.tuyain.com"),
        new("Singapore", "https://openapi-sg.iotbing.com"),
        new("China", "https://openapi.tuyacn.com"),
    };
}

public sealed class TuyaException(string message, long code = 0) : Exception(message)
{
    public long Code => code;
    /// <summary>The project can't call this particular API, but an equivalent one may be allowed.</summary>
    public bool IsApiNotAuthorized => code is 28841101 or 28841105 or 28841106;
}

/// <summary>
/// Minimal Tuya OpenAPI client (the cloud behind the Smart Life app).
/// Signing: https://developer.tuya.com/en/docs/iot/new-singnature?id=Kbw0q34cs2e5g
/// </summary>
public sealed class TuyaClient(HttpClient http, TuyaCredentials creds)
{
    readonly SemaphoreSlim _tokenLock = new(1, 1);
    string? _token;
    DateTimeOffset _tokenExpires;

    public Task<JsonNode?> GetAsync(string pathAndQuery, CancellationToken ct) =>
        CallAsync(HttpMethod.Get, pathAndQuery, "", ct);

    public Task<JsonNode?> PostAsync(string path, JsonObject body, CancellationToken ct) =>
        CallAsync(HttpMethod.Post, path, body.ToJsonString(), ct);

    async Task<JsonNode?> CallAsync(HttpMethod method, string path, string body, CancellationToken ct)
    {
        var token = await GetTokenAsync(null, ct).ConfigureAwait(false);
        try
        {
            return await SendAsync(method, path, body, token, ct).ConfigureAwait(false);
        }
        catch (TuyaException ex) when (ex.Code is 1010 or 1011)
        {
            // Token expired or was replaced by another client: renew once and retry.
            token = await GetTokenAsync(token, ct).ConfigureAwait(false);
            return await SendAsync(method, path, body, token, ct).ConfigureAwait(false);
        }
    }

    async Task<string> GetTokenAsync(string? rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token != null && _token != rejected && DateTimeOffset.UtcNow < _tokenExpires) return _token;

            var result = await SendAsync(HttpMethod.Get, "/v1.0/token?grant_type=1", "", "", ct).ConfigureAwait(false);
            _token = J.Str(result?["access_token"]) ?? throw new TuyaException("A Tuya não devolveu um token");
            _tokenExpires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, (J.Num(result?["expire_time"]) ?? 7200) - 120));
            return _token;
        }
        finally { _tokenLock.Release(); }
    }

    async Task<JsonNode?> SendAsync(HttpMethod method, string path, string body, string token, CancellationToken ct)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        using var req = new HttpRequestMessage(method, creds.Endpoint + path);
        req.Headers.Add("client_id", creds.AccessId);
        req.Headers.Add("sign", Sign(creds.AccessId, creds.AccessSecret, token, t, "", StringToSign(method.Method, body, "", path)));
        req.Headers.Add("sign_method", "HMAC-SHA256");
        req.Headers.Add("t", t);
        req.Headers.Add("lang", "en");
        if (token.Length > 0) req.Headers.Add("access_token", token);
        if (method == HttpMethod.Post) req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        JsonObject? root;
        try { root = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { root = null; }
        if (root == null) throw new TuyaException($"Resposta inesperada da Tuya (HTTP {(int)resp.StatusCode})");

        if (root["success"] is JsonValue ok && ok.TryGetValue<bool>(out var success) && success)
            return root["result"];

        var code = (long)(J.Num(root["code"]) ?? 0);
        throw new TuyaException(Explain(code, J.Str(root["msg"]) ?? "erro desconhecido"), code);
    }

    /// <param name="signedHeaders">"key:value\n" per header listed in Signature-Headers, or "".</param>
    public static string StringToSign(string method, string body, string signedHeaders, string pathAndQuery)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        return $"{method}\n{hash}\n{signedHeaders}\n{pathAndQuery}";
    }

    /// <param name="accessToken">Empty for token requests.</param>
    public static string Sign(string id, string secret, string accessToken, string t, string nonce, string stringToSign)
    {
        var data = Encoding.UTF8.GetBytes(id + accessToken + t + nonce + stringToSign);
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), data));
    }

    // https://developer.tuya.com/en/docs/iot/error-code?id=K989ruxx88swc
    static string Explain(long code, string msg)
    {
        var hint = code switch
        {
            1004 => "Access Secret incorreto",
            1005 => "Access ID incorreto, ou data center errado",
            1013 => "O relógio do Windows está errado",
            1106 => "Sem permissão. Confira o data center e se o aparelho foi vinculado com permissão de controle",
            1114 => "O projeto só aceita IPs autorizados. Desative a lista de IPs na Tuya",
            2001 => "O aparelho está offline",
            2008 or 2009 => "O aparelho não aceita este comando",
            28841002 => "O plano do projeto na Tuya venceu. Renove o IoT Core",
            28841004 => "A cota grátis da Tuya acabou",
            28841101 or 28841105 or 28841106 => "Falta autorizar esta API no projeto da Tuya (aba Service API)",
            _ => "A Tuya recusou o pedido",
        };
        return $"{hint} ({code}: {msg})";
    }
}
