using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using TokenGauge.Config;
using TokenGauge.Providers;

namespace TokenGauge;

/// <summary>What "Adicionar IA" saves: non-secret settings for config.json and the secrets to encrypt (null = keep the saved one).</summary>
public sealed record SavedAi(string? Name, Dictionary<string, string> Settings, Dictionary<string, string?> Secrets);

/// <summary>
/// "Adicionar IA": a catalog preset (paste a key) or any JSON API described by hand. For the latter, Testar shows
/// the answer as a tree, and clicking a field fills the selected path box with its path. Testar only reads.
/// </summary>
public partial class AddAiWindow : Window
{
    const string OtherId = "";

    readonly ConnectionConfig? _existing;
    readonly ISecretStore _secrets;
    readonly HttpClient _http;
    readonly Action<SavedAi> _onSaved;
    readonly CancellationTokenSource _closed = new();

    // preset form
    PasswordBox? _keyBox;
    TextBox? _capBox, _nameBox;
    // custom form
    TextBox? _urlBox, _headersBox;
    readonly List<WindowEditor> _editors = new();
    StackPanel? _windowsPanel;
    TextBox? _lastPathBox;

    bool _tested;

    sealed record ServiceItem(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    public AddAiWindow(ConnectionConfig? existing, ISecretStore secrets, HttpClient http, Action<SavedAi> onSaved)
    {
        InitializeComponent();
        _existing = existing;
        _secrets = secrets;
        _http = http;
        _onSaved = onSaved;

        foreach (var e in Catalog.All) ServiceBox.Items.Add(new ServiceItem(e.Id, e.Name));
        ServiceBox.Items.Add(new ServiceItem(OtherId, "Outro serviço (API JSON)"));

        var preset = existing?.Setting("preset");
        if (existing != null)
        {
            Title = TitleText.Text = "Editar " + Connectors.CustomAiConnector.NameOf(existing);
            ServiceBox.IsEnabled = false; // editing keeps the service; remove and add to change it
        }
        ServiceBox.SelectedItem = ServiceBox.Items.Cast<ServiceItem>()
            .FirstOrDefault(i => existing == null ? i.Id == Catalog.All.FirstOrDefault()?.Id : i.Id == (preset ?? OtherId))
            ?? ServiceBox.Items[^1];
        Closed += (_, _) => _closed.Cancel();
    }

    CatalogEntry? Preset => ServiceBox.SelectedItem is ServiceItem { Id.Length: > 0 } i ? Catalog.Get(i.Id) : null;
    bool IsOther => ServiceBox.SelectedItem is ServiceItem { Id: OtherId };

    // ── building the form ───────────────────────────────────────────────────

    void ServiceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        FormPanel.Children.Clear();
        _editors.Clear();
        _keyBox = null; _capBox = _nameBox = _urlBox = _headersBox = null;
        ShowJson(null);
        Invalidate();
        if (Preset is { } p) BuildPreset(p);
        else if (IsOther) BuildOther();
    }

    void BuildPreset(CatalogEntry p)
    {
        var help = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Hex("#A6A6B2"), Margin = new Thickness(0, 10, 0, 0), LineHeight = 19 };
        help.Inlines.Add(new Run(p.Description));
        if (p.HelpUrl is { } url)
        {
            var link = new Hyperlink(new Run("Abrir " + new Uri(url).Host)) { Foreground = Hex("#6CCBF5") };
            link.Click += (_, _) => Open(url);
            help.Inlines.Add(new Run(" "));
            help.Inlines.Add(link);
        }
        FormPanel.Children.Add(help);
        if (p.Warning is { } warn)
            FormPanel.Children.Add(new TextBlock { Text = warn, TextWrapping = TextWrapping.Wrap, Foreground = Hex("#F2C14E"), Margin = new Thickness(0, 8, 0, 0) });

        bool hasKey = _existing != null && _secrets.Get(_existing.Id, "apiKey") != null;
        _keyBox = new PasswordBox();
        _keyBox.PasswordChanged += (_, _) => Invalidate();
        AddLabeled(p.KeyLabel, _keyBox, hasKey ? "Já está salva. Preencha só para trocar." : p.KeyHint);

        if (p.CapLabel is { } capLabel)
        {
            _capBox = new TextBox { Text = _existing?.Setting("cap") ?? "" };
            _capBox.TextChanged += (_, _) => Invalidate();
            AddLabeled(capLabel, _capBox, "Com um valor aqui, o saldo ou o gasto ganha uma órbita.");
        }
        _nameBox = new TextBox { Text = _existing?.Name ?? "" };
        AddLabeled("Nome no widget (opcional)", _nameBox, $"Em branco usa \"{p.Name}\".");
        var keyBox = _keyBox;
        Dispatcher.BeginInvoke(() => { if (keyBox.IsLoaded) keyBox.Focus(); });
    }

    void BuildOther()
    {
        var recipe = _existing != null ? RecipeProvider.FromConnection(_existing) : null;
        bool hasHeaders = _existing != null && _secrets.Get(_existing.Id, "headers") != null;

        _nameBox = new TextBox { Text = _existing?.Name ?? "" };
        AddLabeled("Nome no widget", _nameBox, null);

        _urlBox = new TextBox { Text = recipe?.Url ?? "https://" };
        _urlBox.TextChanged += (_, _) => Invalidate();
        AddLabeled("Endereço (GET)", _urlBox, "Aceita ${monthStartUnix} e ${monthStartIso} para \"desde o dia 1\".");

        _headersBox = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60, Text = "" };
        _headersBox.TextChanged += (_, _) => Invalidate();
        AddLabeled("Cabeçalhos (opcional)", _headersBox, hasHeaders
            ? "Já estão salvos, criptografados. Preencha só para trocar."
            : "Um por linha, como \"Authorization: Bearer sua-chave\". Ficam criptografados neste PC. Aceita ${env:NOME}.");

        FormPanel.Children.Add(new TextBlock { Text = "Valores mostrados", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Hex("#F2F2F6"), Margin = new Thickness(0, 20, 0, 0) });
        FormPanel.Children.Add(new TextBlock
        {
            Text = "Cada valor vira uma linha no widget. Teste primeiro: aí dá para clicar no campo da resposta em vez de digitar o caminho.",
            TextWrapping = TextWrapping.Wrap, Foreground = Hex("#A6A6B2"), Margin = new Thickness(0, 4, 0, 0), LineHeight = 18,
        });
        _windowsPanel = new StackPanel();
        FormPanel.Children.Add(_windowsPanel);
        foreach (var w in recipe?.Windows ?? new List<RecipeWindow> { new() { Label = "Uso" } }) AddEditor(w);

        var add = new Button { Content = "+ Adicionar outro valor", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        add.Click += (_, _) => { AddEditor(new RecipeWindow()); Invalidate(); };
        FormPanel.Children.Add(add);
        var urlBox = _urlBox;
        Dispatcher.BeginInvoke(() => { if (urlBox.IsLoaded) urlBox.Focus(); });
    }

    void AddEditor(RecipeWindow w)
    {
        var ed = new WindowEditor(w, box => _lastPathBox = box, Invalidate);
        ed.Removed += () =>
        {
            if (_editors.Count <= 1) return;
            _editors.Remove(ed);
            _windowsPanel!.Children.Remove(ed.Root);
            Invalidate();
        };
        _editors.Add(ed);
        _windowsPanel!.Children.Add(ed.Root);
    }

    void AddLabeled(string label, Control control, string? hint)
    {
        FormPanel.Children.Add(new TextBlock { Text = label, Foreground = Hex("#D5D5DE"), Margin = new Thickness(0, 14, 0, 5) });
        System.Windows.Automation.AutomationProperties.SetName(control, label);
        FormPanel.Children.Add(control);
        if (hint != null)
            FormPanel.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Foreground = Hex("#8A8A96"), Margin = new Thickness(0, 4, 0, 0) });
    }

    // ── test and save ───────────────────────────────────────────────────────

    void Invalidate()
    {
        _tested = false;
        SaveButton.IsEnabled = false;
    }

    /// <summary>The recipe and a secret lookup built from what is typed (falling back to what is saved).</summary>
    (UsageRecipe Recipe, Func<string, string?> Secret)? Current(out string? problem)
    {
        problem = null;
        string? Saved(string key) => _existing != null ? _secrets.Get(_existing.Id, key) : null;
        if (Preset is { } p)
        {
            var key = _keyBox?.Password.Trim();
            if (string.IsNullOrEmpty(key) && Saved("apiKey") == null) { problem = $"Cole a {p.KeyLabel.ToLowerInvariant()}."; return null; }
            var conn = new ConnectionConfig { Settings = { ["preset"] = p.Id } };
            if (ParseCap(out var cap) is { } capProblem) { problem = capProblem; return null; }
            if (cap is double c) conn.Settings["cap"] = c.ToString(CultureInfo.InvariantCulture);
            var recipe = RecipeProvider.FromConnection(conn)!;
            return (recipe, k => k == "apiKey" && !string.IsNullOrEmpty(key) ? key : Saved(k));
        }
        if (_urlBox == null) { problem = "Escolha um serviço."; return null; }
        var own = new UsageRecipe { Url = _urlBox.Text.Trim(), Windows = _editors.Select(e => e.ToRecipeWindow()).ToList() };
        var typedHeaders = _headersBox?.Text.Trim();
        own.Headers = string.IsNullOrEmpty(typedHeaders) ? Saved("headers") : typedHeaders;
        return (own, Saved);
    }

    string? ParseCap(out double? cap)
    {
        cap = null;
        var text = _capBox?.Text.Trim().Replace("US$", "").Replace("R$", "").Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0) { cap = v; return null; }
        return "O valor do orçamento ou saldo cheio precisa ser um número, como 50 ou 12,5.";
    }

    async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (Current(out var problem) is not { } cur) { ShowStatus(problem!, true); return; }
        TestButton.IsEnabled = false;
        ShowStatus("Testando…");
        try
        {
            var provider = new RecipeProvider("teste", "#FFFFFF", cur.Recipe, cur.Secret);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(25));
            var json = await Task.Run(() => provider.FetchJsonAsync(_http, cts.Token));
            if (IsOther) ShowJson(json);
            var snap = RecipeProvider.Read(cur.Recipe, json, DateTimeOffset.Now);
            var parts = snap.Windows.Select(w => $"{w.Label}: {new ViewModels.WindowViewModel(w, ViewModels.Palette.Fg).ValueSummary}");
            ShowStatus("Funcionou. " + string.Join(" · ", parts));
            _tested = true;
            SaveButton.IsEnabled = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_closed.IsCancellationRequested)
        {
            ShowStatus(ex switch
            {
                ProviderException => ex.Message + (IsOther && JsonTree.Items.Count > 0 ? ". Clique no campo certo na resposta à direita." : ""),
                HttpRequestException => "Sem conexão com o serviço.",
                OperationCanceledException => "O serviço demorou para responder.",
                _ => "Erro: " + ex.Message,
            }, true);
        }
        finally { TestButton.IsEnabled = true; }
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!_tested || Current(out _) is not { } cur) return;
        var settings = new Dictionary<string, string>();
        var secrets = new Dictionary<string, string?>();
        if (Preset is { } p)
        {
            settings["preset"] = p.Id;
            ParseCap(out var cap);
            if (cap is double c) settings["cap"] = c.ToString(CultureInfo.InvariantCulture);
            var key = _keyBox?.Password.Trim();
            if (!string.IsNullOrEmpty(key)) secrets["apiKey"] = key;
        }
        else
        {
            // the headers are secret: keep them out of the recipe saved in config.json
            var recipe = new UsageRecipe { Url = cur.Recipe.Url, Windows = cur.Recipe.Windows };
            settings["recipe"] = Catalog.Serialize(recipe);
            var typed = _headersBox?.Text.Trim();
            if (!string.IsNullOrEmpty(typed)) secrets["headers"] = typed;
        }
        var name = _nameBox?.Text.Trim();
        _onSaved(new SavedAi(string.IsNullOrEmpty(name) ? null : name, settings, secrets));
        Close();
    }

    void ShowStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = Hex(isError ? "#FF8A80" : _tested || text.StartsWith("Funcionou") ? "#7EE2A8" : "#A6A6B2");
        StatusText.Visibility = Visibility.Visible;
    }

    // ── the JSON tree ───────────────────────────────────────────────────────

    void ShowJson(JsonNode? root)
    {
        JsonTree.Items.Clear();
        if (root == null)
        {
            JsonPanel.Visibility = Visibility.Collapsed;
            JsonColumn.Width = new GridLength(0);
            Width = 520;
            return;
        }
        JsonTree.Items.Add(Node("resposta", "", root, expand: true));
        JsonPanel.Visibility = Visibility.Visible;
        JsonColumn.Width = new GridLength(380);
        Width = 520 + 400;
    }

    static TreeViewItem Node(string name, string path, JsonNode? node, bool expand = false, int depth = 0)
    {
        var item = new TreeViewItem { Tag = path, IsExpanded = expand || depth < 2 };
        switch (node)
        {
            case JsonObject o:
                item.Header = name;
                foreach (var (k, v) in o) item.Items.Add(Node(k, path.Length == 0 ? k : $"{path}.{k}", v, depth: depth + 1));
                break;
            case JsonArray a:
                item.Header = $"{name}  [{a.Count}]";
                for (int i = 0; i < a.Count && i < 50; i++) item.Items.Add(Node($"[{i}]", $"{path}[{i}]", a[i], depth: depth + 1));
                if (a.Count > 1) item.Items.Insert(0, new TreeViewItem { Header = "[*]  todos somados", Tag = path + "[*]", Foreground = Hex("#A6A6B2") });
                break;
            default:
                var value = node?.ToJsonString() ?? "null";
                if (value.Length > 60) value = value[..57] + "…";
                item.Header = $"{name}:  {value}";
                break;
        }
        return item;
    }

    void JsonTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem { Tag: string path } || path.Length == 0) return;
        var box = _lastPathBox ?? _editors.FirstOrDefault()?.ValueBox;
        if (box == null) return;
        // "[*]" on an array item: the rest of the path continues under each element
        box.Text = path;
        box.Focus();
        box.CaretIndex = box.Text.Length;
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    static SolidColorBrush Hex(string hex) => (SolidColorBrush)new BrushConverter().ConvertFrom(hex)!;

    static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { App.LogError(ex); }
    }

    /// <summary>For --snapshot: the custom form after a test, with a sample answer.</summary>
    internal void ShowDemo()
    {
        ServiceBox.SelectedItem = ServiceBox.Items[^1];
        _nameBox!.Text = "Meu serviço";
        _urlBox!.Text = "https://api.exemplo.com/v1/usage";
        _editors[0].Load(new RecipeWindow { Label = "Créditos", Kind = ValueKind.Percent, UsedPath = "usage.used", LimitPath = "usage.limit", ResetPath = "usage.resets_at" });
        AddEditor(new RecipeWindow { Label = "Saldo", Kind = ValueKind.Balance, AmountPath = "balance.amount", Unit = "USD" });
        var json = JsonNode.Parse("""{"usage":{"used":2500,"limit":10000,"resets_at":"2026-12-20T00:00:00Z"},"balance":{"amount":"12.40","currency":"USD"},"plan":"pro"}""")!;
        ShowJson(json);
        _tested = true;
        SaveButton.IsEnabled = true;
        ShowStatus("Funcionou. Créditos: 75% restante · Saldo: US$ 12,40 de saldo");
    }

    /// <summary>The editor of one value: label, kind, the path boxes. Remembers which path box was last focused.</summary>
    sealed class WindowEditor
    {
        public Border Root { get; }
        public TextBox ValueBox { get; }
        readonly TextBox _label, _limit, _reset, _unit;
        readonly ComboBox _kind;
        readonly CheckBox _isRemaining;
        public event Action? Removed;

        static readonly (ValueKind Kind, string Label)[] Kinds =
        {
            (ValueKind.Percent, "Porcentagem de um limite"),
            (ValueKind.Balance, "Saldo em dinheiro"),
            (ValueKind.Spend, "Gasto em dinheiro"),
            (ValueKind.Count, "Número"),
        };

        public WindowEditor(RecipeWindow w, Action<TextBox> focused, Action changed)
        {
            var panel = new StackPanel();
            Root = new Border
            {
                Child = panel, Background = Hex("#24242C"), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(0, 10, 0, 0),
            };

            var head = new DockPanel();
            var remove = new Button { Content = "Remover", Padding = new Thickness(10, 3, 10, 3) };
            remove.Click += (_, _) => Removed?.Invoke();
            DockPanel.SetDock(remove, Dock.Right);
            head.Children.Add(remove);
            _label = new TextBox { Margin = new Thickness(0, 0, 8, 0) };
            System.Windows.Automation.AutomationProperties.SetName(_label, "Rótulo");
            head.Children.Add(_label);
            panel.Children.Add(Caption("Rótulo"));
            panel.Children.Add(head);

            _kind = new ComboBox();
            foreach (var k in Kinds) _kind.Items.Add(k.Label);
            panel.Children.Add(Caption("O que é"));
            panel.Children.Add(_kind);

            ValueBox = PathBox(focused);
            _isRemaining = new CheckBox { Content = "Esse valor é o que resta (não o que foi usado)", Margin = new Thickness(0, 6, 0, 0), Foreground = Hex("#D5D5DE") };
            _limit = PathBox(focused);
            _reset = PathBox(focused);
            _unit = new TextBox();

            panel.Children.Add(Caption("Caminho do valor"));
            panel.Children.Add(ValueBox);
            panel.Children.Add(_isRemaining);
            panel.Children.Add(Caption("Caminho do limite (opcional)"));
            panel.Children.Add(_limit);
            panel.Children.Add(Caption("Caminho da renovação (opcional)"));
            panel.Children.Add(_reset);
            panel.Children.Add(Caption("Moeda ou unidade (opcional, ex.: USD, créditos)"));
            panel.Children.Add(_unit);

            Load(w);
            foreach (var tb in new[] { _label, ValueBox, _limit, _reset, _unit }) tb.TextChanged += (_, _) => changed();
            _kind.SelectionChanged += (_, _) => { _isRemaining.Visibility = _kind.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed; changed(); };
            _isRemaining.Click += (_, _) => changed();
        }

        public void Load(RecipeWindow w)
        {
            _label.Text = w.Label;
            _kind.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, k => k.Kind == w.Kind));
            _isRemaining.IsChecked = !string.IsNullOrEmpty(w.RemainingPath);
            ValueBox.Text = w.UsedPercentPath ?? w.RemainingPath ?? w.AmountPath ?? w.UsedPath ?? "";
            _limit.Text = w.LimitPath ?? "";
            _reset.Text = w.ResetPath ?? "";
            _unit.Text = w.Unit ?? "";
            _isRemaining.Visibility = _kind.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        public RecipeWindow ToRecipeWindow()
        {
            var kind = Kinds[Math.Max(0, _kind.SelectedIndex)].Kind;
            string? N(TextBox t) => string.IsNullOrWhiteSpace(t.Text) ? null : t.Text.Trim();
            var w = new RecipeWindow { Label = N(_label) ?? "Uso", Kind = kind, ResetPath = N(_reset), Unit = N(_unit), LimitPath = N(_limit) };
            var value = N(ValueBox);
            if (kind == ValueKind.Percent)
            {
                if (w.LimitPath == null) w.UsedPercentPath = value;
                else if (_isRemaining.IsChecked == true) w.RemainingPath = value;
                else w.UsedPath = value;
            }
            else w.AmountPath = value;
            return w;
        }

        static TextBox PathBox(Action<TextBox> focused)
        {
            var tb = new TextBox { FontFamily = new FontFamily("Cascadia Mono, Consolas") };
            tb.GotKeyboardFocus += (_, _) => focused(tb);
            return tb;
        }

        static TextBlock Caption(string text) =>
            new() { Text = text, Foreground = Hex("#A6A6B2"), FontSize = 12, Margin = new Thickness(0, 8, 0, 4) };
    }
}
