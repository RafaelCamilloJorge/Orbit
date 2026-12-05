using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TokenGauge.Providers;

/// <summary>
/// How to read one value out of the JSON. Which paths matter depends on <see cref="Kind"/>:
/// <list type="bullet">
/// <item>percent: <c>usedPercentPath</c>, or <c>usedPath</c> + <c>limitPath</c>, or <c>remainingPath</c> + <c>limitPath</c>.</item>
/// <item>balance / spend / count: <c>amountPath</c> (or <c>limitPath</c> − <c>usedPath</c>); <c>cap</c> or <c>limitPath</c> adds an orbit.</item>
/// </list>
/// Any path may contain "[*]" to add up every item of an array.
/// </summary>
public sealed class RecipeWindow
{
    public string Label { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter<ValueKind>))]
    public ValueKind Kind { get; set; } = ValueKind.Percent;
    public string? UsedPercentPath { get; set; }
    public string? UsedPath { get; set; }
    public string? RemainingPath { get; set; }
    public string? LimitPath { get; set; }
    public string? AmountPath { get; set; }
    /// <summary>Multiplies the amounts (0.01 turns cents into dollars).</summary>
    public double? Scale { get; set; }
    public string? Unit { get; set; }
    public string? UnitPath { get; set; }
    /// <summary>A fixed cap typed by the user: full balance, monthly budget, limit.</summary>
    public double? Cap { get; set; }
    public string? ResetPath { get; set; }
    /// <summary>"month" resets on the 1st of next month (API spend); otherwise ResetPath, if any.</summary>
    public string? Period { get; set; }
    public double? WindowMinutes { get; set; }
    /// <summary>Skip this window, instead of failing, when its value is missing or null (e.g. a key without a limit).</summary>
    public bool Optional { get; set; }

    public RecipeWindow Clone() => (RecipeWindow)MemberwiseClone();
}

/// <summary>A JSON endpoint and the windows read from it: what "Outro serviço" saves and what each catalog entry is.</summary>
public sealed class UsageRecipe
{
    public string Url { get; set; } = "";
    /// <summary>"Name: value" per line. May use ${secret:apiKey}, ${env:NAME}, ${monthStartUnix}, ${monthStartIso}, ${nowIso}.</summary>
    public string? Headers { get; set; }
    public string? PlanPath { get; set; }
    public List<RecipeWindow> Windows { get; set; } = new();
}

/// <summary>A ready-made recipe: pick it in "Adicionar IA" and paste a key.</summary>
public sealed class CatalogEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Accent { get; set; } = "#9DB4FF";
    public string Description { get; set; } = "";
    public string KeyLabel { get; set; } = "Chave de API";
    public string? KeyHint { get; set; }
    public string? HelpUrl { get; set; }
    /// <summary>Asks for a budget or full balance, so money gets an orbit.</summary>
    public string? CapLabel { get; set; }
    /// <summary>Shown when the recipe could not be fully checked against the docs.</summary>
    public string? Warning { get; set; }
    public UsageRecipe Recipe { get; set; } = new();
}

public static class Catalog
{
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    static IReadOnlyList<CatalogEntry>? _all;

    /// <summary>The presets in Providers/catalog.json, embedded in the exe.</summary>
    public static IReadOnlyList<CatalogEntry> All => _all ??= Load();

    public static CatalogEntry? Get(string? id) =>
        All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    static IReadOnlyList<CatalogEntry> Load()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("catalog.json", StringComparison.OrdinalIgnoreCase));
            if (name == null) return Array.Empty<CatalogEntry>();
            using var stream = asm.GetManifestResourceStream(name)!;
            return JsonSerializer.Deserialize<List<CatalogEntry>>(stream, Options) ?? new();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            return Array.Empty<CatalogEntry>();
        }
    }

    public static string Serialize(UsageRecipe r) => JsonSerializer.Serialize(r, Options);
    public static UsageRecipe? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<UsageRecipe>(json, Options); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Runs a recipe: one GET, then each window read from the JSON.</summary>
public sealed class RecipeProvider(string name, string accent, UsageRecipe recipe, Func<string, string?> secret) : IUsageProvider
{
    public string Name => name;
    public string Accent => accent;
    public UsageRecipe Recipe => recipe;

    static readonly Regex Var = new(@"\$\{(env|secret):([A-Za-z0-9_]+)\}|\$\{(monthStartUnix|monthStartIso|nowIso|nowUnix)\}", RegexOptions.Compiled);

    /// <summary>Fills ${...}. Exposed for tests.</summary>
    public static string Expand(string text, Func<string, string?> secret, DateTimeOffset now)
    {
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return Var.Replace(text, m => m.Groups[1].Success
            ? m.Groups[1].Value == "env"
                ? Environment.GetEnvironmentVariable(m.Groups[2].Value) ?? ""
                : secret(m.Groups[2].Value) ?? ""
            : m.Groups[3].Value switch
            {
                "monthStartUnix" => monthStart.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                "monthStartIso" => Uri.EscapeDataString(monthStart.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                "nowIso" => Uri.EscapeDataString(now.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                "nowUnix" => now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                _ => m.Value,
            });
    }

    public static IEnumerable<(string Name, string Value)> ParseHeaders(string? text)
    {
        foreach (var line in (text ?? "").Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var k = line[..colon].Trim();
            if (k.Length > 0) yield return (k, line[(colon + 1)..].Trim());
        }
    }

    /// <summary>The raw JSON, for the assistant's "Testar" (it lets you click a field to pick its path).</summary>
    public async Task<JsonNode> FetchJsonAsync(HttpClient http, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(recipe.Url)) throw new ProviderException("Preencha o endereço");
        var now = DateTimeOffset.UtcNow;
        if (!Uri.TryCreate(Expand(recipe.Url.Trim(), secret, now), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http"))
            throw new ProviderException("Endereço inválido");

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var (k, v) in ParseHeaders(recipe.Headers))
            req.Headers.TryAddWithoutValidation(k, Expand(v, secret, now));
        req.Headers.UserAgent.ParseAdd("Orbit/1.0");
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            throw new RateLimitedException("Muitas consultas", resp.Headers.RetryAfter?.Delta);
        if (!resp.IsSuccessStatusCode)
            throw new ProviderException(resp.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden => "Chave inválida ou sem permissão",
                System.Net.HttpStatusCode.NotFound => "Endereço não encontrado (404)",
                _ => $"Erro HTTP {(int)resp.StatusCode}",
            });
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try { return JsonNode.Parse(text) ?? throw new ProviderException("Resposta vazia"); }
        catch (JsonException) { throw new ProviderException("A resposta não é JSON"); }
    }

    public async Task<UsageSnapshot> FetchAsync(HttpClient http, CancellationToken ct) =>
        Read(recipe, await FetchJsonAsync(http, ct).ConfigureAwait(false), DateTimeOffset.Now);

    /// <summary>Reads every window out of a response. Pure, so it is tested without a network.</summary>
    public static UsageSnapshot Read(UsageRecipe recipe, JsonNode root, DateTimeOffset now)
    {
        if (recipe.Windows.Count == 0) throw new ProviderException("Adicione pelo menos um valor para mostrar");
        var snap = new UsageSnapshot();
        if (!string.IsNullOrWhiteSpace(recipe.PlanPath) && J.Str(J.At(root, recipe.PlanPath)) is { Length: > 0 } plan)
            snap.Plan = plan;
        foreach (var w in recipe.Windows)
        {
            try { snap.Windows.Add(ReadWindow(w, root, now)); }
            catch (ProviderException) when (w.Optional) { /* not there this time: skip it */ }
        }
        if (snap.Windows.Count == 0) throw new ProviderException("A resposta não trouxe nenhum dos valores");
        return snap;
    }

    static double Need(JsonNode root, string? path, string what) =>
        J.Sum(root, path) ?? throw new ProviderException($"Não achei {what} em \"{path}\"");

    static UsageWindow ReadWindow(RecipeWindow w, JsonNode root, DateTimeOffset now)
    {
        string label = string.IsNullOrWhiteSpace(w.Label) ? "Uso" : w.Label.Trim();
        double scale = w.Scale is double s && s != 0 ? s : 1;
        string? unit = !string.IsNullOrWhiteSpace(w.UnitPath) ? J.Str(J.At(root, w.UnitPath)) ?? w.Unit : w.Unit;
        DateTimeOffset? resets = w.Period?.Equals("month", StringComparison.OrdinalIgnoreCase) == true
            ? new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset).AddMonths(1)
            : string.IsNullOrWhiteSpace(w.ResetPath) ? null : J.Time(J.At(root, w.ResetPath));
        TimeSpan? duration = w.WindowMinutes is > 0 ? TimeSpan.FromMinutes(w.WindowMinutes.Value) : null;

        if (w.Kind == ValueKind.Percent)
        {
            double used;
            string? detail = null;
            if (!string.IsNullOrWhiteSpace(w.UsedPercentPath))
                used = Need(root, w.UsedPercentPath, "a % usada");
            else
            {
                double limit = Need(root, w.LimitPath, "o limite") * scale;
                double usedAmount = !string.IsNullOrWhiteSpace(w.RemainingPath)
                    ? limit - Need(root, w.RemainingPath, "o restante") * scale
                    : Need(root, w.UsedPath, "o valor usado") * scale;
                used = limit > 0 ? usedAmount / limit * 100 : 100;
                detail = $"{Fmt.Amount(Math.Max(0, limit - usedAmount), unit)} livres";
            }
            return new UsageWindow { Label = label, UsedPercent = Math.Clamp(used, 0, 100), Detail = detail, ResetsAt = resets, Duration = duration };
        }

        // money and counts
        double amount = !string.IsNullOrWhiteSpace(w.AmountPath)
            ? Need(root, w.AmountPath, "o valor") * scale
            : Need(root, w.LimitPath, "o limite") * scale - Need(root, w.UsedPath, "o valor usado") * scale;
        double? cap = w.Cap is > 0 ? w.Cap
                    : !string.IsNullOrWhiteSpace(w.LimitPath) && J.Sum(root, w.LimitPath) is double l && l > 0 ? l * scale
                    : null;
        double usedPct = 0;
        if (cap is double c && c > 0)
            usedPct = w.Kind == ValueKind.Spend ? amount / c * 100 : 100 - amount / c * 100;
        else if (w.Kind == ValueKind.Balance && amount <= 0)
            usedPct = 100; // an empty balance is critical even without a cap
        return new UsageWindow
        {
            Label = label, Kind = w.Kind, Amount = amount, Unit = unit, Cap = cap,
            UsedPercent = Math.Clamp(usedPct, 0, 100), ResetsAt = resets, Duration = duration,
            Detail = cap is double cc ? (w.Kind == ValueKind.Spend ? $"orçamento {Fmt.Amount(cc, unit)}" : $"de {Fmt.Amount(cc, unit)}") : null,
        };
    }

    /// <summary>
    /// The recipe of a "custom" connection: its catalog entry (the user's cap applied), its own saved
    /// recipe, or the single-window fields of version 1.
    /// </summary>
    public static UsageRecipe? FromConnection(Config.ConnectionConfig c)
    {
        if (Catalog.Get(c.Setting("preset")) is { } preset)
        {
            var r = new UsageRecipe { Url = preset.Recipe.Url, Headers = preset.Recipe.Headers, PlanPath = preset.Recipe.PlanPath };
            r.Windows = preset.Recipe.Windows.Select(w => w.Clone()).ToList();
            if (double.TryParse(c.Setting("cap"), NumberStyles.Float, CultureInfo.InvariantCulture, out var cap) && cap > 0 && r.Windows.Count > 0)
                r.Windows[0].Cap = cap;
            return r;
        }
        if (Catalog.Deserialize(c.Setting("recipe")) is { } own) return own;
        if (c.Setting("url") is not { } url) return null;
        // version 1: one window from loose fields
        return new UsageRecipe
        {
            Url = url,
            Windows =
            {
                new RecipeWindow
                {
                    Label = c.Setting("label") ?? "Uso",
                    UsedPercentPath = c.Setting("usedPercentPath"),
                    UsedPath = c.Setting("usedPath"),
                    LimitPath = c.Setting("limitPath"),
                    ResetPath = c.Setting("resetPath"),
                },
            },
        };
    }
}
