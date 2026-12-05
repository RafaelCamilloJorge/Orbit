using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Config;

namespace TokenGauge.Calendar;

public sealed class CalendarException(string message) : Exception(message);

/// <summary>One published calendar (ICS link). The link works like a password, so it's stored encrypted.</summary>
public sealed class CalendarSource
{
    public const string KindIcs = "ics";
    public const string KindMicrosoft = "microsoft";

    public string Name { get; set; } = "";
    public string Accent { get; set; } = "#4F8CFF";
    /// <summary>"ics" (published link, the default for older files) or "microsoft" (sign-in + Graph).</summary>
    public string Kind { get; set; } = KindIcs;
    public string ProtectedUrl { get; set; } = "";

    // Microsoft sign-in
    public string ClientId { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string Account { get; set; } = "";
    public string ProtectedRefreshToken { get; set; } = "";

    public bool IsMicrosoft => string.Equals(Kind, KindMicrosoft, StringComparison.OrdinalIgnoreCase);

    public string GetUrl() => Unprotect(ProtectedUrl);
    public string GetRefreshToken() => Unprotect(ProtectedRefreshToken);

    static string Protect(string s) => Convert.ToBase64String(ProtectedData.Protect(
        Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
    static string Unprotect(string s) => Encoding.UTF8.GetString(ProtectedData.Unprotect(
        Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser));

    public static CalendarSource Create(string name, string url, string accent) => new()
    {
        Name = name,
        Accent = accent,
        ProtectedUrl = Protect(url),
    };

    public static CalendarSource CreateMicrosoft(string name, string accent, string clientId, string tenantId,
        string account, string refreshToken) => new()
    {
        Name = name,
        Accent = accent,
        Kind = KindMicrosoft,
        ClientId = clientId,
        TenantId = tenantId,
        Account = account,
        ProtectedRefreshToken = Protect(refreshToken),
    };

    static readonly object SaveLock = new();

    /// <summary>Microsoft rotates refresh tokens: keep the newest one on disk so the next start still works.</summary>
    public static void SaveRefreshToken(string name, string refreshToken)
    {
        lock (SaveLock)
        {
            var settings = CalendarSettings.Load();
            var src = settings.Calendars.Find(c => c.IsMicrosoft && c.Name == name);
            if (src == null) return; // removed meanwhile
            src.ProtectedRefreshToken = Protect(refreshToken);
            settings.Save();
        }
    }

    /// <summary>Downloads the calendar and returns the events overlapping [from, to].</summary>
    public static async Task<List<CalendarEvent>> FetchAsync(HttpClient http, string name, string accent, string url,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        url = url.Trim();
        if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url["webcal://".Length..];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new CalendarException("Esse não parece um link de calendário (precisa começar com https://)");

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd("Orbit/1.0");
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new CalendarException(resp.StatusCode switch
            {
                HttpStatusCode.NotFound or HttpStatusCode.Gone => "Link não encontrado. A agenda pode ter sido despublicada",
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "Acesso negado ao link da agenda",
                _ => $"A agenda respondeu com erro HTTP {(int)resp.StatusCode}",
            });
        }
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
            throw new CalendarException("O link abriu, mas não é um calendário ICS. Use o link que termina em .ics");

        var events = await Task.Run(() => Ics.Parse(text, from, to), ct).ConfigureAwait(false);
        foreach (var e in events)
        {
            e.CalendarName = name;
            e.Accent = accent;
        }
        return events;
    }
}

/// <summary>calendars.json in the settings folder.</summary>
public sealed class CalendarSettings
{
    public static readonly string[] Palette = { "#4F8CFF", "#C084FC", "#F59E0B", "#2DD4BF", "#F472B6" };

    public List<CalendarSource> Calendars { get; set; } = new();

    /// <summary>Last app/directory used for "Entrar com a Microsoft", to prefill the window.</summary>
    public string LastMicrosoftClientId { get; set; } = "";
    public string LastMicrosoftTenantId { get; set; } = "";

    static string FilePath => Path.Combine(AppConfig.Dir, "calendars.json");

    public static CalendarSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<CalendarSettings>(File.ReadAllText(FilePath)) ?? new CalendarSettings();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
        return new CalendarSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppConfig.Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public string NextAccent()
    {
        foreach (var c in Palette)
            if (!Calendars.Exists(x => string.Equals(x.Accent, c, StringComparison.OrdinalIgnoreCase))) return c;
        return Palette[Calendars.Count % Palette.Length];
    }
}
