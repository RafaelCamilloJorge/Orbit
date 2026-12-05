using System.Text.Json.Nodes;
using TokenGauge.Config;
using TokenGauge.Providers;
using TokenGauge.ViewModels;

namespace Orbit.Tests;

/// <summary>Phase 1: recipes, the catalog and how money and counts are shown. Uses the docs' sample responses.</summary>
public static class RecipeTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 2, 15, 0, 0, TimeSpan.FromHours(-3));

    static UsageSnapshot Run(string presetId, string json, double? cap = null)
    {
        var conn = new ConnectionConfig { Id = "x", Connector = "custom", Settings = { ["preset"] = presetId } };
        if (cap != null) conn.Settings["cap"] = cap.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var recipe = RecipeProvider.FromConnection(conn)!;
        return RecipeProvider.Read(recipe, JsonNode.Parse(json)!, Now);
    }

    public static void Run()
    {
        Console.WriteLine("Fase 1 · receitas");

        // catalog loads from the embedded resource
        Check.That(Catalog.All.Count >= 6, $"catálogo carregado ({Catalog.All.Count} entradas)");
        foreach (var e in Catalog.All)
        {
            Check.That(e.Recipe.Url.StartsWith("https://"), $"{e.Id}: endereço https");
            Check.That(e.Recipe.Windows.Count > 0, $"{e.Id}: tem janela");
            Check.That((e.Recipe.Headers ?? "").Contains("${secret:apiKey}"), $"{e.Id}: usa a chave do cofre");
        }

        // OpenRouter key: limit 500, remaining 406.54 → balance with an orbit
        var or = Run("openrouter-key", """{"data":{"limit":500,"limit_remaining":406.54343450199997,"usage":420.006262049,"limit_reset":null}}""");
        var w = or.Windows[0];
        Check.Eq(w.Kind, ValueKind.Balance, "OpenRouter: saldo");
        Check.Near(w.Amount, 406.54, "OpenRouter: restante");
        Check.Near(w.Cap, 500, "OpenRouter: limite vira teto");
        Check.Near(100 - w.UsedPercent, 81.31, "OpenRouter: % restante");
        Check.That(w.HasOrbit, "OpenRouter: com limite tem órbita");

        // OpenRouter key without a limit: just the number, no orbit
        Check.Eq(or.Windows.Count, 1, "OpenRouter com limite: sem gasto do mês (campo ausente)");
        var orFree = Run("openrouter-key", """{"data":{"limit":null,"limit_remaining":null,"usage":12,"usage_monthly":3.5}}""");
        Check.Eq(orFree.Windows.Count, 1, "OpenRouter sem limite: só o gasto");
        Check.Eq(orFree.Windows[0].Label, "Gasto no mês", "OpenRouter sem limite: rótulo");
        Check.That(!orFree.Windows[0].HasOrbit, "OpenRouter sem limite: sem órbita");

        // OpenRouter credits (management key): percent
        var orc = Run("openrouter-credits", """{"data":{"total_credits":100.5,"total_usage":25.75}}""");
        Check.Near(100 - orc.Windows[0].UsedPercent, 74.38, "OpenRouter créditos: % restante");

        // DeepSeek: balance as a string, currency from the response
        var ds = Run("deepseek", """{"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"110.00","granted_balance":"10.00","topped_up_balance":"100.00"}]}""");
        Check.Near(ds.Windows[0].Amount, 110, "DeepSeek: saldo de texto");
        Check.Eq(ds.Windows[0].Unit, "CNY", "DeepSeek: moeda");
        Check.That(!ds.Windows[0].HasOrbit, "DeepSeek sem teto: sem órbita");
        var dsCap = Run("deepseek", """{"balance_infos":[{"currency":"CNY","total_balance":"110.00"}]}""", cap: 200);
        Check.Near(100 - dsCap.Windows[0].UsedPercent, 55, "DeepSeek com teto 200: 55% restante");

        // Kimi
        var kimi = Run("kimi", """{"code":0,"data":{"available_balance":49.58894,"voucher_balance":46.58893,"cash_balance":3.00001},"scode":"0x0","status":true}""");
        Check.Near(kimi.Windows[0].Amount, 49.59, "Kimi: saldo");

        // Anthropic analytics: cents (fractional) as strings, summed over rows, scaled to dollars
        var an = Run("anthropic-cost", """{"data":[{"cost":{"amount":"41280.000000","currency":"USD"}},{"cost":{"amount":"720.5","currency":"USD"}}],"has_more":false}""", cap: 1000);
        Check.Near(an.Windows[0].Amount, 420.005, "Anthropic: soma em dólares", 0.001);
        Check.Near(an.Windows[0].UsedPercent, 42.0, "Anthropic: 42% do orçamento", 0.01);
        Check.Eq(an.Windows[0].ResetsAt, new DateTimeOffset(2027, 1, 1, 0, 0, 0, Now.Offset), "Anthropic: renova no dia 1");

        // OpenAI costs: nested arrays summed
        var oa = Run("openai-cost", """{"data":[{"results":[{"amount":{"value":0.06,"currency":"usd"}},{"amount":{"value":1.5,"currency":"usd"}}]},{"results":[{"amount":{"value":2,"currency":"usd"}}]}]}""");
        Check.Near(oa.Windows[0].Amount, 3.56, "OpenAI: soma de dias e itens");

        // A path that is not there gives a readable error
        Check.Throws(() => Run("deepseek", """{"oops":1}"""), "caminho ausente dá erro");

        // ${monthStartUnix}/${monthStartIso}, secrets and env
        var url = RecipeProvider.Expand("a?s=${monthStartUnix}&i=${monthStartIso}&k=${secret:apiKey}", k => k == "apiKey" ? "abc" : null, Now);
        Check.Eq(url, "a?s=1764547200&i=2025-12-01T00%3A00%3A00Z&k=abc".Replace("1764547200", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds().ToString()).Replace("2025-12", "2026-12"), "variáveis no endereço");

        // version 1 "custom" fields still work
        var v1 = new ConnectionConfig { Id = "c", Connector = "custom", Settings = { ["url"] = "https://x", ["usedPath"] = "u", ["limitPath"] = "l", ["label"] = "Créditos" } };
        var r1 = RecipeProvider.Read(RecipeProvider.FromConnection(v1)!, JsonNode.Parse("""{"u":25,"l":100}""")!, Now);
        Check.Near(100 - r1.Windows[0].UsedPercent, 75, "custom antigo: 75% restante");
        Check.Eq(r1.Windows[0].Label, "Créditos", "custom antigo: rótulo");

        // several windows in one recipe, mixed kinds
        var multi = new UsageRecipe
        {
            Url = "https://x",
            Windows =
            {
                new RecipeWindow { Label = "Hoje", UsedPercentPath = "daily.percent" },
                new RecipeWindow { Label = "Pedidos", Kind = ValueKind.Count, AmountPath = "requests" },
                new RecipeWindow { Label = "Restante", RemainingPath = "left", LimitPath = "max" },
            },
        };
        var m = RecipeProvider.Read(multi, JsonNode.Parse("""{"daily":{"percent":30},"requests":1234,"left":20,"max":80}""")!, Now);
        Check.Eq(m.Windows.Count, 3, "várias janelas");
        Check.Near(100 - m.Windows[2].UsedPercent, 25, "restante + limite");

        // view model: money shows the amount, the ring shows a short form
        var hue = Palette.Fg;
        var vmMoney = new WindowViewModel(ds.Windows[0], hue);
        Check.Eq(vmMoney.PercentText, "CNY 110,00", "texto do saldo");
        Check.Eq(vmMoney.ShortText, "110", "texto curto do saldo");
        var vmUsd = new WindowViewModel(kimi.Windows[0], hue);
        Check.Eq(vmUsd.PercentText, "US$ 49,59", "texto em dólar");
        Check.Eq(vmUsd.ShortText, "$50", "texto curto em dólar");
        var empty = new WindowViewModel(new UsageWindow { Kind = ValueKind.Balance, Amount = 0, Unit = "USD" }, hue);
        Check.Eq(empty.Level, Palette.Level.Critical, "saldo zerado é crítico");
        var spent = new WindowViewModel(an.Windows[0], hue);
        Check.Eq(spent.PercentText, "US$ 420,00", "gasto do mês");
        Check.That(spent.ValueSummary.EndsWith("gastos"), "resumo do gasto");
    }

    static bool SafeHasOrbitOrThrows(Func<UsageSnapshot> f)
    {
        try { return f().Windows[0].HasOrbit; }
        catch (Exception) { return true; } // a crash would count as failure
    }
}
