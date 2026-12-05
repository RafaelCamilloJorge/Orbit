using Orbit.Tests;

// Runs every group of checks. Add new groups here.
var groups = new (string Name, Action Run)[]
{
    ("receitas", RecipeTests.Run),
    ("casa", HomeTests.Run),
    ("baterias", BatteryTests.Run),
    ("avisos", NotifyTests.Run),
    ("pr", PrTests.Run),
    ("apple", AppleCodeTests.Run),
    ("segredos ilegíveis", () =>
    {
        Console.WriteLine("secrets.json lido vazio");
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"orbit-secrets-{Guid.NewGuid():N}.json");
        try
        {
            System.IO.File.WriteAllText(path, "");
            var store = new TokenGauge.Config.SecretStore(path);
            Check.Eq(store.Get("claude", "k"), null, "arquivo ilegível: lê como vazio");
            Check.Throws(() => store.Set("tuya", "secret", "x"), "arquivo ilegível: não salva por cima");
            Check.Eq(new System.IO.FileInfo(path).Length, 0L, "arquivo ilegível: não foi tocado");
            var good = new TokenGauge.Config.SecretStore(path + ".ok");
            good.Set("tuya", "secret", "abc");
            System.IO.File.Copy(path + ".ok", path, overwrite: true);
            Check.Eq(store.Get("tuya", "secret"), "abc", "quando o arquivo volta a ser lido, as chaves aparecem");
        }
        finally { System.IO.File.Delete(path); System.IO.File.Delete(path + ".ok"); }
    }),
    // Reads this PC's real config.json (read-only).
    ("config deste PC", () =>
    {
        Console.WriteLine("config.json deste PC");
        var raw = System.IO.File.ReadAllText(TokenGauge.Config.AppConfig.FilePath);
        Console.WriteLine($"  {TokenGauge.Config.AppConfig.FilePath}: {raw.Length} caracteres");
        var cfg = TokenGauge.Config.AppConfig.TryLoad(out var err);
        Check.That(cfg != null, "config.json deste PC: " + (err ?? "ok"));
    }),
    ("cores", () =>
    {
        Console.WriteLine("Cores automáticas");
        var a = TokenGauge.ViewModels.Palette.AutoHex("openrouter-1");
        Check.Eq(TokenGauge.ViewModels.Palette.AutoHex("openrouter-1"), a, "mesma conexão, mesma cor");
        var hues = new[] { "a", "b", "c", "d", "e", "f", "g", "h" }.Select(TokenGauge.ViewModels.Palette.AutoHex).Distinct().Count();
        Check.That(hues >= 4, $"ids diferentes espalham as cores ({hues} de 8)");
    }),
    // Reads this PC's Bluetooth for real (read-only) and prints what it finds; checks only that it doesn't fail.
    ("bluetooth deste PC", () =>
    {
        Console.WriteLine("Bluetooth deste PC");
        var found = new TokenGauge.Batteries.BluetoothBatteries().ReadAsync(default).GetAwaiter().GetResult();
        foreach (var f in found) Console.WriteLine($"  {f.Name}: {f.Level}% ({f.Class})");
        Check.That(true, "Bluetooth: leu sem erro");
    }),
};
var only = args.FirstOrDefault();
foreach (var (name, run) in groups)
{
    if (only != null && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
    try { run(); }
    catch (Exception ex) { Check.That(false, $"{name}: exceção {ex}"); }
}
Console.WriteLine($"\n{Check.Passed} ok, {Check.Failed} falharam");
return Check.Failed == 0 ? 0 : 1;
