using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TokenGauge.Calendar;

/// <summary>
/// "Sign in with Microsoft" for a work calendar: OAuth 2.0 authorization code + PKCE with a loopback redirect
/// (http://localhost:port, registered as a "Mobile and desktop" platform), then Microsoft Graph /me/calendarView.
/// Delegated Calendars.Read only. Requests carry no custom User-Agent.
/// </summary>
public static class MicrosoftCalendar
{
    public const string Scopes = "openid profile offline_access User.Read Calendars.Read";
    const string Graph = "https://graph.microsoft.com/v1.0";

    public sealed record SignInResult(string RefreshToken, string Account);

    static string Authority(string tenantId) => $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenantId)}/oauth2/v2.0";

    // ── interactive sign-in ──

    public static async Task<SignInResult> SignInAsync(HttpClient http, string clientId, string tenantId, CancellationToken ct)
    {
        var verifier = B64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64Url(RandomNumberGenerator.GetBytes(16));

        // Loopback listener on both IPv4 and IPv6 ("localhost" may resolve to either).
        var listener = new TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = true;
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var redirect = $"http://localhost:{port}";
            var url = $"{Authority(tenantId)}/authorize?client_id={Uri.EscapeDataString(clientId)}" +
                      $"&response_type=code&response_mode=query&redirect_uri={Uri.EscapeDataString(redirect)}" +
                      $"&scope={Uri.EscapeDataString(Scopes)}&state={state}" +
                      $"&code_challenge={challenge}&code_challenge_method=S256&prompt=select_account";
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            var query = await WaitForRedirectAsync(listener, state, ct).ConfigureAwait(false);
            if (query.TryGetValue("error", out var err))
            {
                query.TryGetValue("error_description", out var desc);
                throw new CalendarException(DescribeAuthError(err, desc));
            }
            if (!query.TryGetValue("code", out var code) || code.Length == 0)
                throw new CalendarException("A Microsoft não devolveu o código de login. Tente de novo");

            var tokens = await PostTokenAsync(http, tenantId, new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirect,
                ["code_verifier"] = verifier,
                ["scope"] = Scopes,
            }, ct).ConfigureAwait(false);

            if (tokens.RefreshToken == null) throw new CalendarException("A Microsoft não devolveu acesso permanente (offline_access)");
            return new SignInResult(tokens.RefreshToken, tokens.Account ?? "");
        }
        finally
        {
            listener.Stop();
        }
    }

    static async Task<Dictionary<string, string>> WaitForRedirectAsync(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var stream = client.GetStream();
            var buf = new byte[8192];
            int n = 0;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    while (n < buf.Length)
                    {
                        int r = await stream.ReadAsync(buf.AsMemory(n), readCts.Token).ConfigureAwait(false);
                        if (r == 0) break;
                        n += r;
                        if (Encoding.ASCII.GetString(buf, 0, n).Contains("\r\n\r\n")) break;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
            }

            var request = Encoding.ASCII.GetString(buf, 0, n);
            var firstLine = request.Split("\r\n")[0];
            var parts = firstLine.Split(' ');
            var target = parts.Length > 1 ? parts[1] : "/";
            int q = target.IndexOf('?');
            var query = ParseQuery(q >= 0 ? target[(q + 1)..] : "");

            // Ignore stray requests (favicon, probes) until the real redirect arrives.
            bool isRedirect = query.ContainsKey("code") || query.ContainsKey("error");
            bool ok = isRedirect && query.TryGetValue("state", out var s) && s == state;
            var html = !isRedirect ? "" : ok && !query.ContainsKey("error")
                ? Page("Pronto!", "O Orbit já está conectado à sua agenda. Pode fechar esta aba.")
                : Page("Não deu certo", "Volte para o Orbit para ver o motivo. Pode fechar esta aba.");
            var body = Encoding.UTF8.GetBytes(html);
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {(isRedirect ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\n" +
                $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            try
            {
                await stream.WriteAsync(head, ct).ConfigureAwait(false);
                await stream.WriteAsync(body, ct).ConfigureAwait(false);
            }
            catch (IOException) { }

            if (!isRedirect) continue;
            if (!ok) throw new CalendarException("Resposta de login inválida (state). Tente de novo");
            return query;
        }
    }

    static string Page(string title, string text) =>
        "<!doctype html><html lang=\"pt-BR\"><meta charset=\"utf-8\"><title>Orbit</title>" +
        "<body style=\"font-family:Segoe UI,sans-serif;background:#16161b;color:#eee;display:grid;place-items:center;height:100vh;margin:0\">" +
        $"<div style=\"text-align:center\"><h2>{WebUtility.HtmlEncode(title)}</h2><p style=\"color:#aaa\">{WebUtility.HtmlEncode(text)}</p></div></body></html>";

    static Dictionary<string, string> ParseQuery(string q)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            var k = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            var v = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            d[k] = v;
        }
        return d;
    }

    // ── tokens ──

    sealed record TokenResponse(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt, string? Account);

    static async Task<TokenResponse> PostTokenAsync(HttpClient http, string tenantId, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Authority(tenantId)}/token")
        {
            Content = new FormUrlEncodedContent(form),
        };
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonElement root;
        try { root = JsonDocument.Parse(text).RootElement; }
        catch (JsonException) { throw new CalendarException($"A Microsoft respondeu com erro HTTP {(int)resp.StatusCode}"); }

        if (!resp.IsSuccessStatusCode || !root.TryGetProperty("access_token", out var at))
        {
            var err = root.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
            var desc = root.TryGetProperty("error_description", out var d) ? d.GetString() : null;
            throw new CalendarException(DescribeAuthError(err, desc));
        }

        string? account = null;
        if (root.TryGetProperty("id_token", out var idt) && idt.GetString() is { } jwt)
            account = ReadClaim(jwt, "preferred_username") ?? ReadClaim(jwt, "email");

        int expires = root.TryGetProperty("expires_in", out var ex) && ex.TryGetInt32(out var x) ? x : 3600;
        return new TokenResponse(at.GetString()!, root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
            DateTimeOffset.UtcNow.AddSeconds(expires - 120), account);
    }

    static string? ReadClaim(string jwt, string claim)
    {
        try
        {
            var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.TryGetProperty(claim, out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>Errors in Portuguese. AADSTS codes: https://learn.microsoft.com/entra/identity-platform/reference-error-codes</summary>
    public static string DescribeAuthError(string error, string? description)
    {
        var d = description ?? "";
        string code = "";
        int i = d.IndexOf("AADSTS", StringComparison.Ordinal);
        if (i >= 0)
        {
            int j = i + 6;
            while (j < d.Length && char.IsDigit(d[j])) j++;
            code = d[i..j];
        }
        return code switch
        {
            "AADSTS65001" => "Falta aceitar a permissão de ler a agenda. Clique em Entrar de novo e aceite",
            "AADSTS90094" or "AADSTS90008" or "AADSTS65004" => "A empresa exige aprovação de um administrador para este app (" + code + ")",
            "AADSTS50105" => "O TI da empresa não liberou este app para a sua conta (" + code + ")",
            "AADSTS50011" => "O endereço http://localhost não está cadastrado no app como 'Aplicativos móveis e de área de trabalho' (" + code + ")",
            "AADSTS7000218" => "O app não aceita login de desktop sem segredo. Confira a plataforma de desktop no app (" + code + ")",
            "AADSTS700016" => "App não encontrado nesse diretório. Confira o ID do app e do diretório (" + code + ")",
            "AADSTS90002" => "Diretório (locatário) não encontrado. Confira o ID do diretório (" + code + ")",
            "AADSTS50020" => "Essa conta não pertence ao diretório da empresa. Entre com o e-mail da empresa (" + code + ")",
            "AADSTS53003" => "Uma regra de acesso condicional da empresa bloqueou o login (" + code + ")",
            "AADSTS700082" or "AADSTS70043" or "AADSTS50173" or "AADSTS50078" or "AADSTS50076" =>
                "O login da Microsoft expirou. Conecte a agenda de novo (" + code + ")",
            _ when error == "invalid_grant" => "O login da Microsoft expirou. Conecte a agenda de novo" + (code.Length > 0 ? $" ({code})" : ""),
            _ when error == "access_denied" => "O login foi cancelado ou negado",
            _ => "A Microsoft recusou o login" + (code.Length > 0 ? $" ({code})" : error.Length > 0 ? $" ({error})" : ""),
        };
    }

    // ── per-account session (access token cache + rotating refresh token) ──

    public sealed class Session(string clientId, string tenantId, string refreshToken, Action<string> onRefreshTokenChanged)
    {
        readonly SemaphoreSlim _gate = new(1, 1);
        string _refreshToken = refreshToken;
        string? _accessToken;
        DateTimeOffset _expiresAt;

        public async Task<string> GetAccessTokenAsync(HttpClient http, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_accessToken != null && DateTimeOffset.UtcNow < _expiresAt) return _accessToken;
                var t = await PostTokenAsync(http, tenantId, new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = _refreshToken,
                    ["scope"] = Scopes,
                }, ct).ConfigureAwait(false);
                _accessToken = t.AccessToken;
                _expiresAt = t.ExpiresAt;
                if (t.RefreshToken != null && t.RefreshToken != _refreshToken)
                {
                    _refreshToken = t.RefreshToken;
                    try { onRefreshTokenChanged(_refreshToken); } catch (Exception ex) { App.LogError(ex); }
                }
                return _accessToken;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    // ── Graph ──

    public static async Task<List<CalendarEvent>> FetchAsync(HttpClient http, Session session, string name, string accent,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var token = await session.GetAccessTokenAsync(http, ct).ConfigureAwait(false);
        var list = new List<CalendarEvent>();
        string? url = $"{Graph}/me/calendarView?startDateTime={Uri.EscapeDataString(from.UtcDateTime.ToString("o", CultureInfo.InvariantCulture))}" +
                      $"&endDateTime={Uri.EscapeDataString(to.UtcDateTime.ToString("o", CultureInfo.InvariantCulture))}" +
                      "&$select=id,iCalUId,subject,start,end,isAllDay,showAs,isCancelled,location&$orderby=start/dateTime&$top=100";
        int pages = 0;
        while (url != null && pages++ < 10)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("Prefer", "outlook.timezone=\"UTC\"");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new CalendarException(resp.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "A Microsoft recusou o acesso à agenda. Conecte de novo",
                    HttpStatusCode.Forbidden => "Sem permissão para ler a agenda (Calendars.Read não aceito)",
                    HttpStatusCode.NotFound => "Essa conta não tem caixa de correio/agenda no Exchange Online",
                    _ => $"A Microsoft respondeu com erro HTTP {(int)resp.StatusCode}",
                });
            }
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("value", out var arr))
                foreach (var e in arr.EnumerateArray())
                    if (Parse(e, name, accent) is { } ev) list.Add(ev);
            url = root.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
        }
        return list;
    }

    internal static CalendarEvent? Parse(JsonElement e, string name, string accent)
    {
        if (e.TryGetProperty("isCancelled", out var c) && c.ValueKind == JsonValueKind.True) return null;
        bool allDay = e.TryGetProperty("isAllDay", out var ad) && ad.ValueKind == JsonValueKind.True;
        if (!TryTime(e, "start", allDay, out var start) || !TryTime(e, "end", allDay, out var end)) return null;
        var showAs = e.TryGetProperty("showAs", out var sa) ? sa.GetString() : null;
        string? loc = e.TryGetProperty("location", out var l) && l.ValueKind == JsonValueKind.Object &&
                      l.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
        var subject = e.TryGetProperty("subject", out var s) ? s.GetString() : null;
        return new CalendarEvent
        {
            Uid = (e.TryGetProperty("iCalUId", out var u) ? u.GetString() : null)
                  ?? (e.TryGetProperty("id", out var id) ? id.GetString() : null) ?? "",
            Title = string.IsNullOrWhiteSpace(subject) ? "(sem título)" : subject.Trim(),
            Location = string.IsNullOrWhiteSpace(loc) ? null : loc.Trim(),
            Start = start,
            End = end,
            AllDay = allDay,
            Busy = showAs is not ("free" or "workingElsewhere"),
            CalendarName = name,
            Accent = accent,
        };
    }

    static bool TryTime(JsonElement e, string prop, bool allDay, out DateTimeOffset value)
    {
        value = default;
        if (!e.TryGetProperty(prop, out var t) || !t.TryGetProperty("dateTime", out var dt) || dt.GetString() is not { } s) return false;
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)) return false;
        // All-day events are dates: keep them on the local calendar day. Timed ones come in UTC (Prefer header).
        value = allDay
            ? new DateTimeOffset(DateTime.SpecifyKind(wall.Date, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(wall.Date))
            : new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Utc));
        return true;
    }

    static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
