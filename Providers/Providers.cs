using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TokenGauge.Config;

namespace TokenGauge.Providers;

public static class ProviderFactory
{
    /// <summary>Add a new "type" here when you write a new provider.</summary>
    public static IUsageProvider? Create(ProviderConfig c) => c.Type?.Trim().ToLowerInvariant() switch
    {
        "claude" => new ClaudeProvider(c),
        "codex" => new CodexProvider(c),
        "elevenlabs" => new ElevenLabsProvider(c),
        _ => null,
    };

    public static IEnumerable<IUsageProvider> Demo()
    {
        var now = DateTimeOffset.Now;
        yield return new DemoProvider("Claude", "#E8906E", "Pro",
            new UsageWindow { Label = "Sessão 5h", UsedPercent = 28, ResetsAt = now.AddHours(2).AddMinutes(13), Duration = TimeSpan.FromHours(5) },
            new UsageWindow { Label = "Semana", UsedPercent = 41, ResetsAt = now.AddDays(4).AddHours(6), Duration = TimeSpan.FromDays(7) });
        yield return new DemoProvider("Codex", "#7DD3C0", "Pro Lite",
            new UsageWindow { Label = "Semana", UsedPercent = 64, ResetsAt = now.AddDays(3).AddHours(2), Duration = TimeSpan.FromDays(7) });
        yield return new DemoProvider("ElevenLabs", "#B39DFF", "Creator",
            new UsageWindow { Label = "Créditos", UsedPercent = 87.5, Detail = "12,5 mil livres", ResetsAt = now.AddDays(12) });
        yield return new DemoProvider("DeepSeek", "#7AA2F7", "",
            new UsageWindow { Label = "Saldo", Kind = ValueKind.Balance, Amount = 37.8, Unit = "USD" });
        yield return new DemoProvider("Anthropic API", "#E8906E", "",
            new UsageWindow { Label = "Gasto do mês", Kind = ValueKind.Spend, Amount = 61.2, Unit = "USD", Cap = 100, UsedPercent = 61.2,
                Detail = "orçamento US$ 100,00", ResetsAt = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset).AddMonths(1) });
    }
}

sealed class DemoProvider(string name, string accent, string plan, params UsageWindow[] windows) : IUsageProvider
{
    public string Name => name;
    public string Accent => accent;

    public Task<UsageSnapshot> FetchAsync(HttpClient http, CancellationToken ct)
    {
        var s = new UsageSnapshot { Plan = plan.Length == 0 ? null : plan };
        s.Windows.AddRange(windows);
        return Task.FromResult(s);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Claude (claude.ai subscription): reads the OAuth login that Claude Code keeps
// in ~/.claude/.credentials.json and asks the same usage endpoint /usage uses.
// The token is only read, never refreshed or rewritten.
// ─────────────────────────────────────────────────────────────────────────────
public sealed class ClaudeProvider(ProviderConfig c) : ProviderBase(c)
{
    protected override string DefaultName => "Claude";
    protected override string DefaultAccent => "#E8906E";
    /// <summary>The /usage endpoint answers 429 quickly; Claude Code itself shares the same limit.</summary>
    public override TimeSpan MinInterval => TimeSpan.FromMinutes(5);

    static readonly (string Key, string Label)[] WindowMap =
    {
        ("five_hour", "Sessão 5h"),
        ("seven_day", "Semana"),
        ("seven_day_opus", "Semana · Opus"),
        ("seven_day_sonnet", "Semana · Sonnet"),
    };

    public override async Task<UsageSnapshot> FetchAsync(HttpClient http, CancellationToken ct)
    {
        var dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d ? d : Path.Combine(Home, ".claude");
        var file = Path.Combine(dir, ".credentials.json");
        if (!File.Exists(file)) throw new ProviderException("Faça login no Claude Code primeiro");

        var creds = JsonNode.Parse(ReadShared(file))?["claudeAiOauth"];
        var token = J.Str(creds?["accessToken"]);
        if (string.IsNullOrEmpty(token)) throw new ProviderException("Login do Claude Code não encontrado");

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
        req.Headers.Authorization = new("Bearer", token);
        req.Headers.Add("anthropic-beta", "oauth-2025-04-20");

        var root = await SendJsonAsync(http, req, ct, code => code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? "Login expirado — abra o Claude Code para renovar"
            : null);

        var snap = new UsageSnapshot { Plan = PrettyPlan(J.Str(creds?["subscriptionType"])) };
        foreach (var (key, label) in WindowMap)
        {
            if (root[key] is not JsonObject w || J.Num(w["utilization"]) is not double used) continue;
            snap.Windows.Add(new UsageWindow
            {
                Label = label, UsedPercent = used, ResetsAt = J.Time(w["resets_at"]),
                Duration = key == "five_hour" ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7),
            });
        }
        if (snap.Windows.Count == 0) throw new ProviderException("Sem dados de uso na resposta");
        return snap;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Codex (ChatGPT plan): tries the live usage endpoint with the login in
// ~/.codex/auth.json; if that fails, falls back to the rate-limit snapshot the
// Codex CLI writes into its session logs (~/.codex/sessions/**.jsonl).
// ─────────────────────────────────────────────────────────────────────────────
public sealed class CodexProvider(ProviderConfig c) : ProviderBase(c)
{
    protected override string DefaultName => "Codex";
    protected override string DefaultAccent => "#7DD3C0";

    public override async Task<UsageSnapshot> FetchAsync(HttpClient http, CancellationToken ct)
    {
        var dir = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } d ? d : Path.Combine(Home, ".codex");

        string? apiError = null;
        try
        {
            var live = await FetchLiveAsync(http, dir, ct);
            if (live != null) return live;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { apiError = ex is ProviderException ? ex.Message : "API indisponível"; }

        var fromLogs = FromLogs(dir);
        if (fromLogs != null) return fromLogs;

        throw new ProviderException(apiError ?? "Use o Codex uma vez para gerar dados");
    }

    static async Task<UsageSnapshot?> FetchLiveAsync(HttpClient http, string dir, CancellationToken ct)
    {
        var authFile = Path.Combine(dir, "auth.json");
        if (!File.Exists(authFile)) return null;
        var tokens = JsonNode.Parse(ReadShared(authFile))?["tokens"];
        var access = J.Str(tokens?["access_token"]);
        if (string.IsNullOrEmpty(access)) return null;

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
        req.Headers.Authorization = new("Bearer", access);
        if (J.Str(tokens?["account_id"]) is { Length: > 0 } account) req.Headers.Add("chatgpt-account-id", account);

        var root = await SendJsonAsync(http, req, ct, code => code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? "Login expirado — abra o Codex para renovar"
            : null);

        var snap = new UsageSnapshot { Plan = PrettyPlan(J.Str(root["plan_type"])) };
        var rl = root["rate_limit"];
        foreach (var key in new[] { "primary_window", "secondary_window" })
        {
            if (rl?[key] is not JsonObject w || J.Num(w["used_percent"]) is not double used) continue;
            var reset = J.Time(w["reset_at"]);
            if (reset == null && J.Num(w["reset_after_seconds"]) is double after)
                reset = DateTimeOffset.Now.AddSeconds(after);
            snap.Windows.Add(new UsageWindow
            {
                Label = Fmt.WindowLabel(J.Num(w["limit_window_seconds"]) / 60),
                UsedPercent = used,
                ResetsAt = reset,
                Duration = J.Num(w["limit_window_seconds"]) is double secs && secs > 0 ? TimeSpan.FromSeconds(secs) : null,
            });
        }
        return snap.Windows.Count > 0 ? snap : null;
    }

    static UsageSnapshot? FromLogs(string dir)
    {
        var sessions = Path.Combine(dir, "sessions");
        if (!Directory.Exists(sessions)) return null;

        foreach (var f in RecentFiles(sessions))
        {
            if (ScanTail(f) is not JsonObject rl) continue;

            var snap = new UsageSnapshot
            {
                Plan = PrettyPlan(J.Str(rl["plan_type"])),
                Source = $"via registro local · {f.LastWriteTime:dd/MM HH:mm}",
            };
            foreach (var key in new[] { "primary", "secondary" })
            {
                if (rl[key] is not JsonObject w || J.Num(w["used_percent"]) is not double used) continue;
                snap.Windows.Add(new UsageWindow
                {
                    Label = Fmt.WindowLabel(J.Num(w["window_minutes"])),
                    UsedPercent = used,
                    ResetsAt = J.Time(w["resets_at"]),
                    Duration = J.Num(w["window_minutes"]) is double mins && mins > 0 ? TimeSpan.FromMinutes(mins) : null,
                });
            }
            if (snap.Windows.Count > 0) return snap;
        }
        return null;
    }

    static IEnumerable<FileInfo> RecentFiles(string root)
    {
        // Layout is sessions/YYYY/MM/DD/rollout-*.jsonl — only look at the last few days.
        static IEnumerable<string> Desc(string p) =>
            Directory.GetDirectories(p).OrderByDescending(x => x, StringComparer.Ordinal);

        var dayDirs = Desc(root).SelectMany(Desc).SelectMany(Desc).Take(4).ToList();
        var files = dayDirs.SelectMany(d => new DirectoryInfo(d).GetFiles("*.jsonl")).ToList();
        files.AddRange(new DirectoryInfo(root).GetFiles("*.jsonl"));
        return files.OrderByDescending(f => f.LastWriteTimeUtc).Take(10);
    }

    static JsonNode? ScanTail(FileInfo f)
    {
        string text;
        try
        {
            using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Max(0, fs.Length - 2_000_000), SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            text = sr.ReadToEnd();
        }
        catch (IOException) { return null; }

        var lines = text.Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            if (!lines[i].Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
            try
            {
                var n = JsonNode.Parse(lines[i]);
                var rl = n?["payload"]?["rate_limits"] ?? n?["rate_limits"];
                if (rl is JsonObject o && o["primary"] is JsonObject && J.Str(o["limit_id"]) is null or "codex")
                    return rl;
            }
            catch { /* partial or unrelated line */ }
        }
        return null;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// ElevenLabs: official API, needs an API key with the "user_read" permission.
// ─────────────────────────────────────────────────────────────────────────────
public sealed class ElevenLabsProvider(ProviderConfig c) : ProviderBase(c)
{
    protected override string DefaultName => "ElevenLabs";
    protected override string DefaultAccent => "#B39DFF";

    public override async Task<UsageSnapshot> FetchAsync(HttpClient http, CancellationToken ct)
    {
        var key = !string.IsNullOrWhiteSpace(Config.ApiKey) ? Config.ApiKey : Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
        if (string.IsNullOrWhiteSpace(key)) throw new ProviderException("Adicione sua API key em Configurações");

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/user/subscription");
        req.Headers.Add("xi-api-key", key.Trim());

        var root = await SendJsonAsync(http, req, ct, code => code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? "API key inválida ou sem permissão user_read"
            : null);

        double used = J.Num(root["character_count"]) ?? 0;
        double limit = J.Num(root["character_limit"]) ?? 0;
        var snap = new UsageSnapshot { Plan = PrettyPlan(J.Str(root["tier"])) };
        snap.Windows.Add(new UsageWindow
        {
            Label = "Créditos",
            UsedPercent = limit > 0 ? used / limit * 100 : 100,
            Detail = $"{Fmt.Compact(Math.Max(0, limit - used))} livres",
            ResetsAt = J.Time(root["next_character_count_reset_unix"]),
        });
        return snap;
    }
}
