using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Config;

namespace TokenGauge.Providers;

/// <summary>What a window measures. Only <see cref="Percent"/> always has an orbit; the others get one when they have a cap.</summary>
public enum ValueKind
{
    /// <summary>A share of a limit (the classic case).</summary>
    Percent,
    /// <summary>Money left (DeepSeek, Kimi). The cap, if any, is the full balance.</summary>
    Balance,
    /// <summary>Money spent in the period (API spend this month). The cap, if any, is the budget.</summary>
    Spend,
    /// <summary>A plain number (requests, credits). The cap, if any, is the limit.</summary>
    Count,
}

/// <summary>One limit window (e.g. "5h session", "week", "credits").</summary>
public sealed class UsageWindow
{
    public string Label { get; init; } = "";
    /// <summary>0..100. For money and counts without a cap it is 0 and the window has no orbit.</summary>
    public double UsedPercent { get; init; }
    public DateTimeOffset? ResetsAt { get; init; }
    public string? Detail { get; init; }
    public ValueKind Kind { get; init; } = ValueKind.Percent;
    /// <summary>The number itself for money and counts (balance left, amount spent, count).</summary>
    public double? Amount { get; init; }
    /// <summary>"US$", "CNY", "créditos"…</summary>
    public string? Unit { get; init; }
    /// <summary>Full balance, budget or limit: when set, money and counts also get an orbit.</summary>
    public double? Cap { get; init; }
    /// <summary>How long the window lasts (5 h, 7 days), when the service says: feeds the "runs out at" forecast.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Percent windows always have an orbit; the others only against a cap.</summary>
    public bool HasOrbit => Kind == ValueKind.Percent || Cap is > 0;
}

public sealed class UsageSnapshot
{
    public List<UsageWindow> Windows { get; } = new();
    public string? Plan { get; set; }
    /// <summary>Optional note on where the data came from (shown dimmed).</summary>
    public string? Source { get; set; }
}

/// <summary>Implement this to add a new service. Register it in <see cref="ProviderFactory"/>.</summary>
public interface IUsageProvider
{
    string Name { get; }
    string Accent { get; }
    /// <summary>Never ask more often than this, whatever triggers the refresh (hover, settings, restart).</summary>
    TimeSpan MinInterval => TimeSpan.FromMinutes(1);
    Task<UsageSnapshot> FetchAsync(HttpClient http, CancellationToken ct);
}

/// <summary>A friendly, user-facing failure message.</summary>
public class ProviderException(string message) : Exception(message);

/// <summary>The service answered 429: wait before asking again (Retry-After, when it says).</summary>
public sealed class RateLimitedException(string message, TimeSpan? retryAfter) : ProviderException(message)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public abstract class ProviderBase(ProviderConfig config) : IUsageProvider
{
    protected ProviderConfig Config { get; } = config;
    protected abstract string DefaultName { get; }
    protected abstract string DefaultAccent { get; }

    public string Name => string.IsNullOrWhiteSpace(Config.Name) ? DefaultName : Config.Name!;
    public string Accent => string.IsNullOrWhiteSpace(Config.Accent) ? DefaultAccent : Config.Accent!;
    public virtual TimeSpan MinInterval => TimeSpan.FromMinutes(1);

    public abstract Task<UsageSnapshot> FetchAsync(HttpClient http, CancellationToken ct);

    protected static async Task<JsonNode> SendJsonAsync(
        HttpClient http, HttpRequestMessage req, CancellationToken ct, Func<HttpStatusCode, string?>? errorFor = null)
    {
        req.Headers.UserAgent.ParseAdd("Orbit/1.0");
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var ra = resp.Headers.RetryAfter;
            TimeSpan? wait = ra?.Delta ?? (ra?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
            throw new RateLimitedException("Muitas consultas", wait is { } w && w > TimeSpan.Zero ? w : null);
        }
        if (!resp.IsSuccessStatusCode)
        {
            var msg = errorFor?.Invoke(resp.StatusCode) ?? (resp.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "Muitas consultas — tento de novo depois",
                _ => $"Erro HTTP {(int)resp.StatusCode}",
            });
            throw new ProviderException(msg);
        }
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonNode.Parse(text) ?? throw new ProviderException("Resposta vazia");
    }

    protected static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }

    protected static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    protected static string? PrettyPlan(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "free" => "Free",
        "plus" => "Plus",
        "pro" => "Pro",
        "prolite" => "Pro Lite",
        "max" => "Max",
        "team" => "Team",
        "enterprise" => "Enterprise",
        "business" => "Business",
        var s => char.ToUpperInvariant(s[0]) + s[1..],
    };
}

/// <summary>Tiny JSON helpers: dotted paths ("a.b[0].c"), numbers and timestamps in any common shape.</summary>
public static class J
{
    public static JsonNode? At(JsonNode? node, string? path)
    {
        if (node is null || string.IsNullOrWhiteSpace(path)) return node;
        foreach (var seg in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            int b = seg.IndexOf('[');
            var name = b >= 0 ? seg[..b] : seg;
            if (name.Length > 0) node = node is JsonObject o ? o[name] : null;
            while (b >= 0 && node != null)
            {
                int e = seg.IndexOf(']', b);
                if (e < 0) break;
                node = int.TryParse(seg[(b + 1)..e], out var i) && node is JsonArray a && i >= 0 && i < a.Count ? a[i] : null;
                b = seg.IndexOf('[', e);
            }
            if (node is null) return null;
        }
        return node;
    }

    /// <summary>Every node a path reaches; "[*]" walks all items of an array ("data[*].results[*].amount.value").</summary>
    public static IEnumerable<JsonNode> All(JsonNode? node, string? path)
    {
        if (node is null) yield break;
        if (string.IsNullOrWhiteSpace(path)) { yield return node; yield break; }
        int star = path.IndexOf("[*]", StringComparison.Ordinal);
        if (star < 0)
        {
            if (At(node, path) is { } one) yield return one;
            yield break;
        }
        var head = path[..star];
        var rest = path[(star + 3)..].TrimStart('.');
        if ((head.Length == 0 ? node : At(node, head)) is not JsonArray arr) yield break;
        foreach (var item in arr)
            foreach (var n in All(item, rest))
                yield return n;
    }

    /// <summary>The number at a path, or the sum of all of them when the path has "[*]". null when none is a number.</summary>
    public static double? Sum(JsonNode? node, string? path)
    {
        double? total = null;
        foreach (var n in All(node, path))
            if (Num(n) is double d) total = (total ?? 0) + d;
        return total;
    }

    public static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<string>(out var s) &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    public static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static DateTimeOffset? Time(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s))
        {
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var num)) return FromUnix(num);
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) return dto;
            return null;
        }
        return Num(n) is double d ? FromUnix(d) : null;
    }

    static DateTimeOffset? FromUnix(double d)
    {
        if (d <= 0) return null;
        return d > 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)d) : DateTimeOffset.FromUnixTimeSeconds((long)d);
    }
}

public static class Fmt
{
    static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");

    public static string Until(DateTimeOffset t) => Span(t - DateTimeOffset.Now);

    public static string Span(TimeSpan t)
    {
        if (t.TotalMinutes < 1) return "<1 min";
        if (t.TotalHours < 1) return $"{(int)t.TotalMinutes} min";
        if (t.TotalDays < 1) return $"{(int)t.TotalHours}h {t.Minutes:00}m";
        return $"{(int)t.TotalDays}d {t.Hours}h";
    }

    /// <summary>A 10-character text bar, "██████░░░░", for the Console layout.</summary>
    public static string Bar(double fraction, int width = 10)
    {
        int full = (int)Math.Round(Math.Clamp(fraction, 0, 1) * width);
        return new string('█', full) + new string('░', width - full);
    }

    public static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        if (d.TotalSeconds < 45) return Loc.T("agora");
        if (d.TotalHours < 1) return Loc.F("há {0} min", Math.Max(1, (int)d.TotalMinutes));
        return Loc.F("há {0}h", (int)d.TotalHours);
    }

    public static string Compact(double n)
    {
        if (Math.Abs(n) >= 1_000_000) return (n / 1_000_000).ToString("0.#", Br) + " mi";
        if (Math.Abs(n) >= 1_000) return (n / 1_000).ToString("0.#", Br) + " mil";
        return n.ToString("0", Br);
    }

    /// <summary>"US$ 12,40", "CNY 110,00", "1,2 mil créditos".</summary>
    public static string Amount(double value, string? unit)
    {
        var u = (unit ?? "").Trim();
        var upper = u.ToUpperInvariant();
        if (upper is "USD" or "US$" or "$") return "US$ " + value.ToString("N2", Br);
        if (upper is "BRL" or "R$") return "R$ " + value.ToString("N2", Br);
        if (upper is "EUR" or "€") return "€ " + value.ToString("N2", Br);
        if (upper.Length == 3 && upper.All(char.IsLetter)) return upper + " " + value.ToString("N2", Br);
        var n = Math.Abs(value) >= 1000 ? Compact(value) : value.ToString(value % 1 == 0 ? "N0" : "N2", Br);
        return u.Length == 0 ? n : $"{n} {u}";
    }

    /// <summary>Short form for the collapsed ring: "$12", "R$3", "1,2k".</summary>
    public static string AmountShort(double value, string? unit)
    {
        var upper = (unit ?? "").Trim().ToUpperInvariant();
        string sym = upper switch { "USD" or "US$" or "$" => "$", "BRL" or "R$" => "R$", "EUR" or "€" => "€", _ => "" };
        string n = Math.Abs(value) >= 1000 ? (value / 1000).ToString("0.#", Br) + "k"
                 : Math.Abs(value) >= 10 ? Math.Round(value).ToString("0", Br)
                 : value.ToString("0.#", Br);
        return sym + n;
    }

    public static string WindowLabel(double? minutes)
    {
        if (minutes is not double m || m <= 0) return "Limite";
        if (m <= 360) return $"Sessão {Math.Round(m / 60)}h";
        if (m >= 10000) return "Semana";
        if (m >= 1440) return $"{Math.Round(m / 1440)} dias";
        return $"{Math.Round(m / 60)}h";
    }
}
