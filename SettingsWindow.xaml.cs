using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TokenGauge.Apple;
using TokenGauge.Calendar;
using TokenGauge.Config;
using TokenGauge.Connectors;

namespace TokenGauge;

/// <summary>
/// The settings screen. Every change applies at once (like Windows Settings): it goes through
/// <see cref="MainWindow.UpdateConfig"/>, which saves config.json and updates the widget.
/// Pages are rebuilt from the current state each time they are shown, so they never go stale.
/// </summary>
public partial class SettingsWindow : Window
{
    const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";

    readonly MainWindow _host;
    readonly Dictionary<string, Action> _pages = new();
    string _current = "geral";

    // Clima: results of the last city search, kept across page rebuilds.
    List<CityResult>? _cityResults;
    string _cityQuery = "";
    string? _cityStatus;
    // Avisos: what the last test did
    string? _testResult;

    public SettingsWindow(MainWindow host, string? page = null)
    {
        InitializeComponent();
        _host = host;
        SubtitleText.Text = Loc.T("Configurações");
        Title = "Orbit · " + Loc.T("Configurações");

        if (_host.Config.FirstRun || page == "inicio") AddPage("inicio", "\uE80F", "Boas-vindas", BuildWelcome);
        AddPage("geral", "", "Geral", BuildGeneral);
        AddPage("aparencia", "", "Aparência", BuildAppearance);
        AddPage("conexoes", "", "Conexões", BuildConnections);
        AddPage("clima", "", "Clima", BuildWeather);
        AddPage("agenda", "", "Agenda", BuildAgenda);
        AddPage("dev", "", "Dev", BuildDev);
        AddPage("avisos", "\uE7E7", "Avisos", BuildNotices);
        AddPage("sobre", "", "Avançado", BuildAbout);

        Select(page ?? "geral");
        Activated += (_, _) => Rebuild();
        _host.ConnectionsChanged += OnConnectionsChanged;
        Closed += (_, _) => _host.ConnectionsChanged -= OnConnectionsChanged;
    }

    public void Select(string key)
    {
        if (key is "ia" or "ar" or "apple") key = "conexoes";
        foreach (ListBoxItem item in Nav.Items)
            if ((string)item.Tag == key) { Nav.SelectedItem = item; return; }
    }

    void OnConnectionsChanged() => Dispatcher.BeginInvoke(Rebuild, DispatcherPriority.Background);

    void AddPage(string key, string glyph, string title, Action build)
    {
        _pages[key] = build;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily(IconFont), FontSize = 15, Width = 22,
            Foreground = Brush("#C8C8D2"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
        });
        title = Loc.T(title);
        row.Children.Add(new TextBlock { Text = title, Foreground = Brush("#E8E8EE"), VerticalAlignment = VerticalAlignment.Center });
        var item = new ListBoxItem { Content = row, Tag = key };
        System.Windows.Automation.AutomationProperties.SetName(item, title);
        Nav.Items.Add(item);
    }

    void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is not ListBoxItem { Tag: string key }) return;
        _current = key;
        Scroller.ScrollToTop();
        Rebuild();
    }

    void Rebuild()
    {
        double offset = Scroller.VerticalOffset;
        Page.Children.Clear();
        if (!_host.ConfigWritable)
        {
            Page.Children.Add(Banner("O config.json tem um erro e não está sendo lido. As mudanças feitas aqui não serão salvas até ele ser corrigido (Avançado > Editar config.json)."));
        }
        _pages[_current]();
        Dispatcher.BeginInvoke(() => Scroller.ScrollToVerticalOffset(offset), DispatcherPriority.Loaded);
    }

    AppConfig Cfg => _host.Config;

    // ── pages ───────────────────────────────────────────────────────────────

    void BuildGeneral()
    {
        PageTitle("Geral", "Como o widget se comporta na sua tela.");

        Section("Ao ligar o PC");
        Card(Row("", "Iniciar com o Windows", "Abre o Orbit sozinho quando você entra no Windows.",
            Switch(MainWindow.IsStartupEnabled(), on =>
            {
                try { MainWindow.SetStartup(on); }
                catch (Exception ex) { App.LogError(ex); Rebuild(); }
            })));

        Section("Comportamento");
        Card(
            Row("", "Abrir os detalhes ao passar o mouse", "Desligado: o mouse só destaca o widget, e um clique abre os detalhes.",
                Switch(!Cfg.HoverLock, on => _host.UpdateConfig(c => c.HoverLock = !on))),
            Row("", "Manter os detalhes sempre abertos", "Mostra o painel completo o tempo todo, em vez de só os anéis.",
                Switch(!Cfg.Compact, on => _host.UpdateConfig(c => c.Compact = !on))),
            Row("", "Esconder na borda da tela", "Como uma dock: fechado, o widget se recolhe numa fresta fina na borda da tela. Encoste o mouse nela para ele voltar.",
                Switch(Cfg.AutoHide, on => _host.UpdateConfig(c => c.AutoHide = on))),
            Row("", "Sempre na frente das outras janelas", null,
                Switch(Cfg.AlwaysOnTop, on => _host.UpdateConfig(c => c.AlwaysOnTop = on))),
            Row("", "Posição na tela", "Você também pode arrastar o widget até outra borda. Em cima, os anéis ficam em fileira e o painel abre para baixo.",
                Choice(new[] { ("Direita", "right"), ("Esquerda", "left"), ("Em cima", "top") },
                    (Cfg.Dock ?? "right").ToLowerInvariant() is "left" or "top" ? Cfg.Dock!.ToLowerInvariant() : "right",
                    v => _host.UpdateConfig(c => c.Dock = v))));

        Section("Ordem no widget");
        var order = Cfg.SectionOrder();
        var sectionRows = new List<UIElement>();
        for (int i = 0; i < order.Count; i++)
        {
            int index = i;
            var (glyph, title, desc) = SectionInfo(order[i]);
            var controls = new StackPanel { Orientation = Orientation.Horizontal };
            controls.Children.Add(IconButton("", "Subir", index > 0, () => MoveSection(index, -1)));
            controls.Children.Add(IconButton("", "Descer", index < order.Count - 1, () => MoveSection(index, +1)));
            sectionRows.Add(Row(glyph, title, desc, controls));
        }
        Card(sectionRows.ToArray());
        Card(Row("", "Voltar para a ordem padrão", "Limites, Dev, Baterias, Agenda e Casa.",
            Btn("Restaurar", () =>
            {
                _host.UpdateConfig(c => c.Sections = new List<string>(AppConfig.DefaultSections));
                Rebuild();
            })));

        Section("Atualização");
        var seconds = new[] { 60, 120, 180, 300, 600, 900 };
        int current = seconds.OrderBy(s => Math.Abs(s - Cfg.RefreshSeconds)).First();
        Card(Row("", "Atualizar o uso das IAs a cada", "Ao passar o mouse, ele também atualiza se os dados tiverem mais de 1,5 min.",
            Choice(seconds.Select(s => ($"{s / 60} min", s.ToString(CultureInfo.InvariantCulture))),
                current.ToString(CultureInfo.InvariantCulture),
                v => _host.UpdateConfig(c => c.RefreshSeconds = int.Parse(v, CultureInfo.InvariantCulture)))));
    }

    // ── Boas-vindas (primeira execução) ─────────────────────────────────────

    void BuildWelcome()
    {
        PageTitle("Boas-vindas ao Orbit", "Alguns passos rápidos. Dá para mudar tudo depois, nas outras páginas.");

        Section("Idioma");
        string lang = Cfg.Language is "en" or "pt" ? Cfg.Language : Loc.SystemLanguage;
        Card(Row("\uE775", "Idioma do Orbit", "Vale ao reabrir o Orbit.",
            Choice(new[] { ("Português", "pt"), ("English", "en") }, lang,
                v => { _host.UpdateConfig(c => c.Language = v); Rebuild(); })));

        Section("Encontrado neste PC");
        var found = new List<UIElement>();
        foreach (var (id, name, has, how) in new[]
                 {
                     ("claude", "Claude Code", TokenGauge.Providers.LocalLogins.HasClaude, "Entre no Claude Code com a sua assinatura (/login) e volte aqui."),
                     ("codex", "Codex", TokenGauge.Providers.LocalLogins.HasCodex, "Entre no Codex com a sua conta do ChatGPT e volte aqui."),
                 })
        {
            bool added = Cfg.Connections.Any(c => c.Connector == id);
            UIElement? action = has && !added ? Btn("Adicionar", () =>
            {
                _host.UpdateConfig(c =>
                {
                    c.Connections.Add(new ConnectionConfig { Id = id, Connector = id });
                    c.Items.Add(new ItemConfig { Connection = id, Section = "limits" });
                }, rebuildProviders: true);
                Rebuild();
            }, accent: true) : null;
            string status = added ? "No widget, em Limites." : has ? "Login encontrado. Quer mostrar no widget?" : how;
            found.Add(Row(null, name, null, action, status, added ? Brush("#7EE2A8") : null, dot: added ? "#7EE2A8" : has ? "#F2C14E" : "#55FFFFFF"));
        }
        Card(found.ToArray());

        Section("Clima");
        var w = Cfg.Weather;
        Card(Row("\uE706", w.HasCity ? w.City : "Escolha a sua cidade", "A temperatura de agora, no topo do widget.",
            Btn(w.HasCity ? "Trocar" : "Escolher", () => Select("clima"))));

        Section("Mais coisas");
        Card(Row("\uE71B", "Conexões", "Outras IAs (OpenRouter, DeepSeek…), casa inteligente, baterias do iPhone, Android e fones.",
            Btn("Abrir", () => Select("conexoes"))),
            Row("\uE790", "Aparência", "Cinco layouts, cores e densidade.", Btn("Abrir", () => Select("aparencia"))));

        Section("Neste PC");
        var pc = new List<UIElement>
        {
            Row("\uE7E8", "Iniciar com o Windows", "Abre o Orbit sozinho quando você entra no Windows.",
                Switch(MainWindow.IsStartupEnabled(), on =>
                {
                    try { MainWindow.SetStartup(on); }
                    catch (Exception ex) { App.LogError(ex); Rebuild(); }
                })),
        };
        if (!Installer.IsRunningInstalled)
            pc.Insert(0, Row("\uE896", "Instalar o Orbit", Installer.IsInstalled
                    ? "Já existe uma cópia instalada. Atualizar troca ela por esta e reabre o Orbit."
                    : "Copia o programa para a sua pasta de programas, cria o atalho no Menu Iniciar e aparece em Aplicativos instalados, com desinstalar. Não pede administrador.",
                Btn(Installer.IsInstalled ? "Atualizar" : "Instalar", () =>
                {
                    if (App.RunInstall()) _host.ExitApp();
                }, accent: true)));
        Card(pc.ToArray());

        Page.Children.Add(new Border { Height = 16 });
        var done = Btn("Pronto", () =>
        {
            _host.UpdateConfig(c => c.FirstRun = false);
            Close();
        }, accent: true);
        done.HorizontalAlignment = HorizontalAlignment.Left;
        Page.Children.Add(done);
    }

    // ── Aparência ───────────────────────────────────────────────────────────

    static readonly (string Key, string Title, string Desc)[] LayoutChoices =
    {
        ("orbit", "Órbita", "Linha fina com um ponto no valor."),
        ("list", "Lista", "Uma linha por valor. O mais compacto."),
        ("bento", "Bento", "Cartões em duas colunas, número grande."),
        ("system", "Sistema", "Todas as órbitas juntas, grandes, com legenda."),
        ("console", "Console", "Colunas em fonte mono com barras de texto."),
    };

    void BuildAppearance()
    {
        PageTitle("Aparência", "Como o painel aberto é desenhado. Fechado, o widget é sempre a coluna de órbitas.");

        Section("Layout");
        string current = LayoutChoices.Any(l => l.Key == Cfg.Layout) ? Cfg.Layout : "orbit";
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var (key, title, desc) in LayoutChoices)
            grid.Children.Add(LayoutTile(key, title, desc, key == current));
        Page.Children.Add(grid);

        Section("Estilo");
        Card(
            Row("", "Cores", "Por item: cada serviço e aparelho com a sua cor. Monocromático: tudo em branco; âmbar e vermelho só nos avisos.",
                Choice(new[] { ("Por item", "hue"), ("Monocromático", "mono") },
                    string.Equals(Cfg.Style.Color, "mono", StringComparison.OrdinalIgnoreCase) ? "mono" : "hue",
                    v => { _host.UpdateConfig(c => c.Style.Color = v); _host.RestyleItems(); })),
            Row("", "Densidade", "Compacta aproxima os itens, para caber mais coisa na tela.",
                Choice(new[] { ("Confortável", "comfortable"), ("Compacta", "compact") },
                    string.Equals(Cfg.Style.Density, "compact", StringComparison.OrdinalIgnoreCase) ? "compact" : "comfortable",
                    v => _host.UpdateConfig(c => c.Style.Density = v))),
            Row("", "Vidro", "Vidro desfoca o que está atrás do widget, ao vivo. Sólido é um cartão escuro opaco.",
                Choice(new[] { ("Vidro (Liquid Glass)", "liquid"), ("Sólido", "solid") },
                    string.Equals(Cfg.Glass, "solid", StringComparison.OrdinalIgnoreCase) ? "solid" : "liquid",
                    v => _host.UpdateConfig(c => c.Glass = v))));
    }

    /// <summary>A clickable card with a small drawing of the layout.</summary>
    FrameworkElement LayoutTile(string key, string title, string desc, bool selected)
    {
        var stack = new StackPanel();
        stack.Children.Add(new Border
        {
            Background = Brush("#14141A"), CornerRadius = new CornerRadius(6), Height = 96, Margin = new Thickness(0, 0, 0, 8),
            Child = LayoutSketch(key), ClipToBounds = true,
        });
        stack.Children.Add(new TextBlock { Text = title, Foreground = (Brush)FindResource("Fg"), FontWeight = FontWeights.SemiBold });
        stack.Children.Add(new TextBlock
        {
            Text = desc, Foreground = (Brush)FindResource("FgDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
        });
        var tile = new Border
        {
            Background = (Brush)FindResource("CardBg"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10),
            BorderBrush = selected ? Brush("#E8906E") : Brush("#2A2A33"), BorderThickness = new Thickness(selected ? 2 : 1),
            Margin = new Thickness(0, 0, 8, 8), Cursor = System.Windows.Input.Cursors.Hand, Child = stack,
            ToolTip = selected ? $"{title} (em uso)" : $"Usar o layout {title}",
        };
        tile.MouseLeftButtonUp += (_, _) =>
        {
            if (selected) return;
            _host.UpdateConfig(c => c.Layout = key);
            Rebuild();
        };
        return tile;
    }

    /// <summary>A tiny vector drawing of each layout: shapes only, no data.</summary>
    static FrameworkElement LayoutSketch(string key)
    {
        var c = new Canvas { Width = 140, Height = 96 };
        Brush text = Brush("#55FFFFFF"), faint = Brush("#2AFFFFFF"), coral = Brush("#E8906E"), mint = Brush("#7DD3C0"),
              blue = Brush("#7FB8FF"), lav = Brush("#B39DFF");
        void Rect(double x, double y, double w, double h, Brush b, double r = 1.5) =>
            Add(new Rectangle { Width = w, Height = h, Fill = b, RadiusX = r, RadiusY = r }, x, y);
        void Dot(double x, double y, double d, Brush b) => Add(new Ellipse { Width = d, Height = d, Fill = b }, x - d / 2, y - d / 2);
        void Circle(double cx, double cy, double d, Brush b, double t = 1) =>
            Add(new Ellipse { Width = d, Height = d, Stroke = b, StrokeThickness = t }, cx - d / 2, cy - d / 2);
        void Add(UIElement e, double x, double y) { Canvas.SetLeft(e, x); Canvas.SetTop(e, y); c.Children.Add(e); }

        var hues = new[] { coral, mint, lav, blue };
        switch (key)
        {
            case "orbit":
                for (int i = 0; i < 3; i++)
                {
                    double y = 14 + i * 26;
                    Rect(12, y, 34, 4, text); Rect(112, y, 16, 4, text);
                    Rect(12, y + 11, 116, 1, faint);
                    double v = new[] { 0.8, 0.35, 0.6 }[i];
                    Rect(12, y + 11, 116 * v, 1, hues[i]);
                    Dot(12 + 116 * v, y + 11.5, 5, hues[i]);
                }
                break;
            case "list":
                for (int i = 0; i < 6; i++)
                {
                    double y = 12 + i * 13;
                    Dot(15, y + 2, 4, hues[i % 4]);
                    Rect(22, y, 50 - (i % 3) * 8, 4, text); Rect(112, y, 16, 4, text);
                }
                break;
            case "bento":
                for (int i = 0; i < 4; i++)
                {
                    double x = 10 + (i % 2) * 62, y = 10 + (i / 2) * 40;
                    Add(new Rectangle { Width = 58, Height = 36, RadiusX = 4, RadiusY = 4, Fill = Brush("#14FFFFFF") }, x, y);
                    Rect(x + 6, y + 6, 20, 3, text);
                    Rect(x + 6, y + 15, 22, 9, Brush("#88FFFFFF"), 2);
                    Circle(x + 46, y + 21, 14, faint, 1.5);
                    Add(new System.Windows.Shapes.Path
                    {
                        Data = Geometry.Parse("M 0,-7 A 7,7 0 1 1 -6,3.5"), Stroke = hues[i], StrokeThickness = 1.5,
                    }, x + 46, y + 21);
                }
                break;
            case "system":
                double cx = 70, cy = 38;
                var radii = new[] { 34, 26, 18, 10 };
                var angles = new[] { 40, 200, 300, 110 };
                for (int i = 0; i < 4; i++)
                {
                    Circle(cx, cy, radii[i] * 2, faint);
                    double a = angles[i] * Math.PI / 180;
                    Dot(cx + radii[i] * Math.Sin(a), cy - radii[i] * Math.Cos(a), 5, hues[i]);
                }
                for (int i = 0; i < 4; i++)
                {
                    double x = 14 + (i % 2) * 62, y = 78 + (i / 2) * 9;
                    Dot(x, y + 2, 4, hues[i]); Rect(x + 6, y, 30, 3, text);
                }
                break;
            case "console":
                for (int i = 0; i < 6; i++)
                {
                    double y = 12 + i * 13;
                    Rect(10, y, 24, 4, Brush("#88FFFFFF"), 0); Rect(38, y, 14, 4, text, 0);
                    int full = new[] { 8, 3, 10, 6, 9, 4 }[i];
                    for (int k = 0; k < 10; k++)
                        Rect(58 + k * 5.2, y, 4, 5, k < full ? hues[i % 4] : faint, 0);
                    Rect(116, y, 14, 4, text, 0);
                }
                break;
        }
        return new Viewbox { Child = c, Stretch = Stretch.Uniform, Margin = new Thickness(6) };
    }

    static (string Glyph, string Title, string Desc) SectionInfo(string key) => key switch
    {
        "limits" => ("", "Limites", "Claude, Codex, ElevenLabs e outros serviços de IA."),
        "dev" => ("", "Dev", "Claude e Codex esperando você, e as worktrees."),
        "batteries" => ("", "Baterias", "Celulares, relógio, fones e o que mais tiver bateria."),
        "agenda" => ("", "Agenda", "Próximos compromissos do Outlook."),
        "home" => ("", "Casa", "Ar, luzes, tomadas e sensores."),
        _ => ("", key, ""),
    };

    void MoveSection(int index, int delta)
    {
        _host.UpdateConfig(c =>
        {
            var order = c.SectionOrder();
            int to = index + delta;
            if (to < 0 || to >= order.Count) return;
            (order[index], order[to]) = (order[to], order[index]);
            c.Sections = order;
        });
        Rebuild();
    }

    void BuildConnections()
    {
        PageTitle("Conexões", "De onde vêm os limites de IA, as baterias e os aparelhos da casa.");

        var groups = new (ConnectorKind Kind, string Title)[]
        {
            (ConnectorKind.Usage, "Limites de IA"),
            (ConnectorKind.Battery, "Baterias"),
            (ConnectorKind.Home, "Casa"),
        };
        foreach (var (kind, title) in groups)
        {
            var conns = Cfg.Connections
                .Where(c => ConnectorRegistry.Get(c.Connector) is { } k && k.Kinds.HasFlag(kind))
                .ToList();
            if (kind == ConnectorKind.Usage)
            {
                // Limits show in the widget in the order of their items.
                var order = Cfg.Items.Where(i => i.Section == "limits").Select(i => i.Connection).ToList();
                conns = conns.OrderBy(c => order.IndexOf(c.Id) is var n && n < 0 ? int.MaxValue : n).ToList();
            }
            Section(title);
            if (conns.Count == 0) { Card(Note("Nada conectado ainda.")); continue; }

            var rows = new List<UIElement>();
            for (int i = 0; i < conns.Count; i++)
                rows.Add(ConnectionRow(conns[i], kind, i, conns.Count));
            Card(rows.ToArray());
        }

        Section("Adicionar");
        var add = new List<UIElement>();
        foreach (var k in ConnectorRegistry.All)
        {
            bool taken = k.SingleInstance && Cfg.Connections.Any(c => string.Equals(c.Connector, k.Id, StringComparison.OrdinalIgnoreCase));
            var btn = Btn(taken ? "Conectado" : "Conectar…", () => _host.OpenConnect(k.Id), accent: !taken);
            btn.IsEnabled = !taken;
            add.Add(Row(null, k.DisplayName, k.Description, btn, dot: k.Accent));
        }
        Card(add.ToArray());

        Section("Bom saber");
        Card(Note("Chaves, senhas e sessões ficam criptografadas neste PC (secrets.json), só para o seu usuário do Windows. O config.json guarda apenas o que não é segredo."));
    }

    FrameworkElement ConnectionRow(ConnectionConfig conn, ConnectorKind kind, int index, int count)
    {
        var connector = ConnectorRegistry.Get(conn.Connector)!;
        var name = ConnectorRegistry.Title(conn);
        string desc = connector.Description;
        string? status = null;
        Brush? statusColor = null;

        if (kind == ConnectorKind.Usage)
        {
            var vm = _host.Vm.Providers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (conn.Enabled && vm != null)
            {
                if (vm.HasError) { status = vm.Error; statusColor = Brush("#FF8A80"); }
                else if (vm.RemainingText is not ("…" or "—")) { status = $"{vm.RemainingText} restante" + (vm.HasPlan ? $" · plano {vm.Plan}" : ""); statusColor = Brush("#7EE2A8"); }
            }
        }
        else if (kind == ConnectorKind.Home)
        {
            var devices = Cfg.Items.Where(i => i.Connection == conn.Id && i.Section == "home").Select(i => i.Name ?? i.Device).ToList();
            if (devices.Count > 0) desc = string.Join(", ", devices);
            var shown = _host.Vm.Home.Devices.Where(d => d.Key.StartsWith(conn.Id + "|", StringComparison.Ordinal)).ToList();
            if (conn.Enabled && shown.FirstOrDefault(d => d.HasError) is { } broken) { status = $"{broken.Name}: {broken.Error}"; statusColor = Brush("#FF8A80"); }
            else if (conn.Enabled && shown.Count > 0) { status = shown.Count == 1 ? "Conectado" : $"Conectado · {shown.Count} aparelhos"; statusColor = Brush("#7EE2A8"); }
        }
        else if (kind == ConnectorKind.Battery)
        {
            var b = _host.Vm.Batteries;
            var names = b.Devices.Where(d => d.Key.StartsWith(conn.Id + "|", StringComparison.Ordinal))
                .Select(d => $"{d.Name} {d.PercentText}".Trim()).ToList();
            if (names.Count > 0) desc = string.Join(" · ", names);
            var (error, needsLogin, _) = b.StatusOf(conn.Id);
            if (!conn.Enabled) { }
            else if (needsLogin) { status = "A sessão venceu. Entre de novo."; statusColor = Brush("#FF8A80"); }
            else if (error != null) { status = error; statusColor = Brush("#FF8A80"); }
            else if (conn.Connector == "receiver" && Batteries.BatteryReceiver.Shared.Error is { } recv) { status = recv; statusColor = Brush("#FF8A80"); }
            else if (names.Count > 0) { status = "Conectado"; statusColor = Brush("#7EE2A8"); }
            else if (conn.Connector == "bluetooth") { status = "Nenhum aparelho conectado informa a bateria agora"; }
            else if (conn.Connector == "receiver") { status = "Aguardando o celular enviar a primeira leitura"; }
        }

        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        if (kind == ConnectorKind.Usage)
        {
            controls.Children.Add(IconButton("", "Subir", index > 0, () => _host.MoveLimit(conn.Id, -1)));
            controls.Children.Add(IconButton("", "Descer", index < count - 1, () => _host.MoveLimit(conn.Id, +1)));
            controls.Children.Add(Spacer(8));
        }
        if (connector.Fields.Count > 0 || connector.CustomConnectUi)
            controls.Children.Add(IconButton("", "Editar", true, () => _host.OpenConnect(conn.Connector, conn.Id)));
        controls.Children.Add(IconButton("", "Remover", true, () =>
        {
            if (Confirm($"Remover {name}?",
                "O Orbit apaga desta conexão as chaves e sessões guardadas neste PC. Para voltar, você vai precisar conectar de novo."))
                _host.RemoveConnection(conn.Id);
        }));
        controls.Children.Add(Spacer(12));
        controls.Children.Add(Switch(conn.Enabled, on => _host.SetConnectionEnabled(conn.Id, on)));

        return Row(null, name, desc, controls, status, statusColor, dot: conn.Accent ?? connector.Accent);
    }

    void BuildWeather()
    {
        PageTitle("Clima", "A temperatura de agora, mostrada no topo do widget. Dados do Open-Meteo, sem cadastro.");

        var w = Cfg.Weather;
        string? now = _host.Vm.Weather.Temperature is double t ? $"Agora: {t.ToString("0.#", CultureInfo.GetCultureInfo("pt-BR"))}°C" : null;
        Card(Row("", "Mostrar a temperatura", null,
            Switch(w.Enabled, on => _host.UpdateConfig(c => c.Weather = Copy(c.Weather, enabled: on)))));

        Section("Cidade");
        var query = new TextBox { Width = 320, Text = _cityQuery, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(query, "Buscar cidade");
        var search = Btn("Buscar", () => _ = SearchCityAsync(query.Text), accent: true);
        query.TextChanged += (_, _) => _cityQuery = query.Text;
        query.KeyDown +=(_, e) => { if (e.Key == System.Windows.Input.Key.Enter) _ = SearchCityAsync(query.Text); };
        var searchPanel = new StackPanel { Orientation = Orientation.Horizontal };
        searchPanel.Children.Add(query);
        searchPanel.Children.Add(Spacer(8));
        searchPanel.Children.Add(search);

        var rows = new List<UIElement>
        {
            Row("", w.HasCity ? w.City : "Sem cidade", w.HasCity ? string.Format(CultureInfo.InvariantCulture, "{0:0.####}, {1:0.####}", w.Latitude, w.Longitude) : "Nenhuma cidade escolhida ainda.", null,
                now, Brush("#7EE2A8")),
            Row("", "Trocar de cidade", "Digite o nome e escolha na lista.", searchPanel, below: true),
        };
        if (_cityStatus != null) rows.Add(Note(_cityStatus, indent: true));
        if (_cityResults != null)
        {
            foreach (var r in _cityResults)
            {
                var pick = r;
                rows.Add(Row(null, r.Name, r.Region, Btn("Usar", () =>
                {
                    _host.UpdateConfig(c => c.Weather = new WeatherConfig
                    {
                        Enabled = true, City = pick.Name, Latitude = pick.Latitude, Longitude = pick.Longitude,
                    });
                    _cityResults = null;
                    _cityStatus = null;
                    _cityQuery = "";
                    Rebuild();
                }), indent: true));
            }
        }
        Card(rows.ToArray());
    }

    static WeatherConfig Copy(WeatherConfig w, bool enabled) =>
        new() { Enabled = enabled, City = w.City, Latitude = w.Latitude, Longitude = w.Longitude };

    sealed record CityResult(string Name, string Region, double Latitude, double Longitude);

    async Task SearchCityAsync(string text)
    {
        _cityQuery = text.Trim();
        if (_cityQuery.Length < 2) { _cityStatus = "Digite pelo menos 2 letras."; _cityResults = null; Rebuild(); return; }
        _cityStatus = "Buscando…";
        _cityResults = null;
        Rebuild();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var url = "https://geocoding-api.open-meteo.com/v1/search?count=6&language=pt&format=json&name=" + Uri.EscapeDataString(_cityQuery);
            var json = JsonNode.Parse(await _host.Http.GetStringAsync(url, cts.Token));
            var list = new List<CityResult>();
            if (json?["results"] is JsonArray arr)
            {
                foreach (var n in arr)
                {
                    if (n?["name"]?.GetValue<string>() is not { } name) continue;
                    var parts = new[] { n["admin1"]?.GetValue<string>(), n["country"]?.GetValue<string>() }
                        .Where(s => !string.IsNullOrEmpty(s));
                    list.Add(new CityResult(name, string.Join(", ", parts),
                        n["latitude"]?.GetValue<double>() ?? 0, n["longitude"]?.GetValue<double>() ?? 0));
                }
            }
            _cityResults = list;
            _cityStatus = list.Count == 0 ? "Nenhuma cidade encontrada com esse nome." : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _cityStatus = "Não consegui buscar agora. Confira a internet e tente de novo.";
        }
        if (_current == "clima") Rebuild();
    }

    void BuildAgenda()
    {
        PageTitle("Agenda", "Próximos compromissos de todas as agendas juntos, com aviso de conflito.");
        var settings = CalendarSettings.Load();
        var rows = new List<UIElement>();
        foreach (var cal in settings.Calendars)
        {
            var target = cal;
            string desc = cal.IsMicrosoft
                ? $"Microsoft · {(string.IsNullOrEmpty(cal.Account) ? "conta da empresa" : cal.Account)}"
                : "Link ICS publicado do Outlook";
            rows.Add(Row(null, cal.Name, desc, IconButton("", "Remover", true, () =>
            {
                if (!Confirm($"Remover a agenda \"{target.Name}\"?", "Ela some do widget. Para voltar, adicione de novo.")) return;
                var s = CalendarSettings.Load();
                s.Calendars.RemoveAll(c => c.Name == target.Name && c.Kind == target.Kind);
                try { s.Save(); } catch (Exception ex) { App.LogError(ex); return; }
                _host.CalendarsChanged(s);
                Rebuild();
            }), dot: cal.Accent));
        }
        if (rows.Count == 0) rows.Add(Note("Nenhuma agenda conectada ainda."));
        rows.Add(Row("", "Adicionar agenda", "Pelo link ICS publicado no Outlook, ou entrando com a Microsoft.",
            Btn("Adicionar…", _host.OpenCalendarWindow, accent: true)));
        Card(rows.ToArray());
    }

    void BuildDev()
    {
        PageTitle("Dev", "Sessões do Claude e do Codex esperando você e as worktrees dos seus repositórios.");

        Section("Claude Code e Codex");
        var hours = new[] { 1, 3, 6, 12, 24 };
        int h = hours.OrderBy(x => Math.Abs(x - Cfg.Dev.FinishedHours)).First();
        Card(
            Row("", "Avisar quando estiverem esperando você", "Lê, só para leitura, os registros que o Claude Code e o Codex já gravam neste PC.",
                Switch(Cfg.Dev.Agents, on => _host.UpdateConfig(c => c.Dev.Agents = on))),
            Row("", "Mostrar sessões que terminaram por", "Depois disso elas somem sozinhas. Um clique na sessão também tira ela da lista.",
                Choice(hours.Select(x => (x == 1 ? "1 hora" : $"{x} horas", x.ToString(CultureInfo.InvariantCulture))),
                    h.ToString(CultureInfo.InvariantCulture),
                    v => _host.UpdateConfig(c => c.Dev.FinishedHours = int.Parse(v, CultureInfo.InvariantCulture)))));

        Section("Repositórios (worktrees)");
        var rows = new List<UIElement>();
        foreach (var repo in Cfg.Dev.Repos.ToList())
        {
            var path = repo;
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            actions.Children.Add(IconButton("", "Abrir pasta", Directory.Exists(path), () => Open(path)));
            actions.Children.Add(IconButton("", "Remover", true, () =>
            {
                _host.UpdateConfig(c => c.Dev.Repos.RemoveAll(r => string.Equals(r, path, StringComparison.OrdinalIgnoreCase)));
                Rebuild();
            }));
            string name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
            rows.Add(Row("", string.IsNullOrEmpty(name) ? path : name, path, actions,
                Directory.Exists(path) ? null : "Pasta não encontrada", Brush("#FF8A80")));
        }
        if (rows.Count == 0) rows.Add(Note("Nenhum repositório ainda."));
        rows.Add(Row("", "Adicionar repositório", "Escolha a pasta principal do repositório git. Todas as worktrees dele aparecem no widget.",
            Btn("Escolher pasta…", AddRepo, accent: true)));
        Card(rows.ToArray());
    }

    void BuildNotices()
    {
        PageTitle("Avisos", "Notificações do Windows quando algo pede você. Cada aviso aparece uma vez, quando a situação muda; não repete enquanto ela continua.");
        var n = Cfg.Notifications;
        var status = Notify.ToastSink.Status();
        if (status.Length > 0) Page.Children.Add(Banner(status));
        else if (!Notify.ToastSink.HasShortcut)
            Page.Children.Add(Banner("O Orbit não tem atalho no Menu Iniciar, e sem ele o Windows guarda os avisos só na central de notificações (o sino perto do relógio), sem mostrar na tela. " +
                                     "Instale o Orbit (Configurações > Geral) para criar o atalho."));
        else if (Notify.ToastSink.BannersHeldBack() is { } why)
            Page.Children.Add(Banner(why + ". Os avisos chegam, mas ficam só na central de notificações (o sino perto do relógio), sem aparecer na tela. " +
                                     "Para vê-los na tela, desligue o \"Não incomodar\" no sino, ou em Configurações do Windows > Sistema > Notificações."));

        Card(
            Row("\uE7E7", "Avisos do Windows", "Desligado, nada aparece. O \"Não incomodar\" do Windows também segura os avisos.",
                Switch(n.Enabled, on => _host.UpdateConfig(c => c.Notifications.Enabled = on))),
            Row("\uE724", "Enviar um aviso de teste", _testResult ?? "Para ver como ele aparece.",
                Btn("Testar", () => { _testResult = _host.TestNotice(); Rebuild(); })));

        Section("Claude e Codex");
        var delays = new[] { 0, 30, 60, 120, 300 };
        int d = delays.OrderBy(x => Math.Abs(x - n.Agents.FinishedDelaySeconds)).First();
        Card(
            Row("\uE8F2", "Fez uma pergunta ou pede permissão", "O mais útil: a sessão está parada esperando você.",
                Switch(n.Agents.Question, on => _host.UpdateConfig(c => c.Notifications.Agents.Question = on))),
            Row("\uE73E", "Terminou", "Só se você não foi olhar antes. Um clique no aviso leva até a sessão.",
                Switch(n.Agents.Finished, on => _host.UpdateConfig(c => c.Notifications.Agents.Finished = on))),
            Row("\uE916", "Esperar antes de avisar que terminou", null,
                Choice(delays.Select(x => (x == 0 ? "Nada" : x < 60 ? $"{x} s" : $"{x / 60} min", x.ToString(CultureInfo.InvariantCulture))),
                    d.ToString(CultureInfo.InvariantCulture),
                    v => _host.UpdateConfig(c => c.Notifications.Agents.FinishedDelaySeconds = int.Parse(v, CultureInfo.InvariantCulture)))));

        Section("Limites das IAs");
        Card(
            Row("\uE9D9", "Avisar quando restar", "Os mesmos limites deixam a linha âmbar e vermelha no widget.",
                Pair(n.Limits.Thresholds, new[] { (20.0, 5.0), (30.0, 10.0), (10.0, 3.0) },
                    v => _host.UpdateConfig(c => c.Notifications.Limits.Thresholds = v))),
            Row("\uE72C", "Renovou", "Só quando tinha ficado abaixo do primeiro limite.",
                Switch(n.Limits.Renewed, on => _host.UpdateConfig(c => c.Notifications.Limits.Renewed = on))));

        Section("Baterias");
        Card(
            Row("\uE850", "Avisar quando restar", "Não avisa enquanto está carregando.",
                Pair(n.Batteries.Thresholds, new[] { (30.0, 15.0), (20.0, 10.0), (15.0, 5.0) },
                    v => _host.UpdateConfig(c => c.Notifications.Batteries.Thresholds = v))),
            Row("\uE83E", "Carregou até 100%", null,
                Switch(n.Batteries.Charged, on => _host.UpdateConfig(c => c.Notifications.Batteries.Charged = on))));

        Section("Agenda");
        var mins = new[] { 0, 1, 5, 10, 15 };
        int m = mins.OrderBy(x => Math.Abs(x - n.Agenda.MinutesBefore)).First();
        Card(
            Row("\uE787", "Avisar antes de um compromisso", null,
                Choice(mins.Select(x => (x == 0 ? "Não avisar" : $"{x} min antes", x.ToString(CultureInfo.InvariantCulture))),
                    m.ToString(CultureInfo.InvariantCulture),
                    v => _host.UpdateConfig(c => c.Notifications.Agenda.MinutesBefore = int.Parse(v, CultureInfo.InvariantCulture)))),
            Row("\uE7BA", "Conflito de horário novo", "Já aparece em âmbar no widget.",
                Switch(n.Agenda.Conflicts, on => _host.UpdateConfig(c => c.Notifications.Agenda.Conflicts = on))));

        Section("Pull requests e conexões");
        Card(
            Row("\uE7BA", "Verificações do PR falharam", "Pelas worktrees da seção Dev. Precisa do GitHub CLI (gh) instalado e logado.",
                Switch(n.Pr.CiFailed, on => _host.UpdateConfig(c => c.Notifications.Pr.CiFailed = on))),
            Row("\uE8FB", "PR aprovado", null,
                Switch(n.Pr.Approved, on => _host.UpdateConfig(c => c.Notifications.Pr.Approved = on))),
            Row("\uE77B", "Uma conexão pede para entrar de novo", "Por exemplo, a conta Apple das baterias.",
                Switch(n.Login, on => _host.UpdateConfig(c => c.Notifications.Login = on))));

        Section("Silêncio");
        var quiet = new List<(string Label, string Value)> { ("Nunca", "-"), ("22:00 às 07:00", "22:00-07:00"), ("23:00 às 08:00", "23:00-08:00"), ("00:00 às 07:00", "00:00-07:00") };
        bool hasQuiet = !string.IsNullOrEmpty(n.Quiet.From) && n.Quiet.From != n.Quiet.To;
        var cur = hasQuiet ? $"{n.Quiet.From}-{n.Quiet.To}" : "-";
        if (!quiet.Any(q => q.Value == cur)) quiet.Add(($"{n.Quiet.From} às {n.Quiet.To}", cur));
        Card(
            Row("\uE708", "Sem avisos entre", "O que acontecer nesse horário não aparece depois.",
                Choice(quiet, cur, v => _host.UpdateConfig(c =>
                {
                    var parts = v == "-" ? new[] { "", "" } : v.Split('-');
                    c.Notifications.Quiet.From = parts[0];
                    c.Notifications.Quiet.To = parts[1];
                }))),
            Row("\uE787", "Sem avisos durante compromissos", "Enquanto um compromisso da agenda está acontecendo.",
                Switch(n.Quiet.DuringMeetings, on => _host.UpdateConfig(c => c.Notifications.Quiet.DuringMeetings = on))));
    }

    /// <summary>Two thresholds as one choice ("20% e 5%"), plus "never".</summary>
    ComboBox Pair(List<double> current, (double, double)[] options, Action<List<double>> set)
    {
        static string Key(IEnumerable<double> v) => string.Join("/", v.OrderByDescending(x => x).Select(x => x.ToString(CultureInfo.InvariantCulture)));
        var items = options.Select(o => (Label: $"{o.Item1:0}% e {o.Item2:0}%", Value: Key(new[] { o.Item1, o.Item2 }))).ToList();
        items.Add(("Não avisar", ""));
        var cur = Key(current);
        if (!items.Any(i => i.Value == cur)) items.Insert(0, (string.Join(" e ", current.OrderByDescending(x => x).Select(x => $"{x:0}%")), cur));
        return Choice(items, cur, v => set(v.Length == 0 ? new List<double>()
            : v.Split('/').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToList()));
    }

    void AddRepo()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Escolha a pasta do repositório git" };
        if (dlg.ShowDialog(this) != true) return;
        var path = dlg.FolderName;
        if (!File.Exists(System.IO.Path.Combine(path, ".git")) && !Directory.Exists(System.IO.Path.Combine(path, ".git")))
        {
            MessageBox.Show(this, "Essa pasta não é um repositório git (não tem a pasta .git). Escolha a pasta raiz do projeto.",
                "Orbit", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (Cfg.Dev.Repos.Any(r => string.Equals(r.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return;
        _host.UpdateConfig(c => c.Dev.Repos.Add(path));
        Rebuild();
    }

    void BuildAbout()
    {
        PageTitle("Avançado", "Arquivos de configuração e informações do Orbit.");
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        string log = System.IO.Path.Combine(AppConfig.Dir, "error.log");

        Card(
            Row("", "Editar config.json", "Para ajustes que não aparecem nesta tela. O widget recarrega sozinho ao salvar.",
                Btn("Abrir", _host.OpenConfig)),
            Row("", "Pasta de configuração", AppConfig.Dir, Btn("Abrir", () => Open(AppConfig.Dir))),
            Row("", "Registro de erros", File.Exists(log) ? "Erros inesperados ficam anotados aqui." : "Nenhum erro registrado.",
                File.Exists(log) ? Btn("Abrir", () => Open(log)) : null));

        Section("Sobre");
        Card(Row("", "Orbit", $"Versão {version?.ToString(3) ?? "?"} · {Environment.ProcessPath}", null));
    }

    // ── building blocks ─────────────────────────────────────────────────────

    void PageTitle(string title, string subtitle)
    {
        Page.Children.Add(new TextBlock { Text = Loc.T(title), FontSize = 26, FontWeight = FontWeights.SemiBold, Foreground = Brush("#F4F4F8") });
        Page.Children.Add(new TextBlock
        {
            Text = Loc.T(subtitle), Foreground = (Brush)FindResource("FgDim"), Margin = new Thickness(0, 4, 0, 8), TextWrapping = TextWrapping.Wrap,
        });
    }

    void Section(string text) => Page.Children.Add(new TextBlock
    {
        Text = Loc.T(text), FontWeight = FontWeights.SemiBold, Foreground = Brush("#E2E2EA"), Margin = new Thickness(2, 18, 0, 8),
    });

    void Card(params UIElement[] rows)
    {
        var stack = new StackPanel();
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) stack.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("CardLine") });
            stack.Children.Add(rows[i]);
        }
        Page.Children.Add(new Border
        {
            Background = (Brush)FindResource("CardBg"), CornerRadius = new CornerRadius(8), BorderBrush = Brush("#2A2A33"),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 4), Child = stack,
        });
    }

    /// <summary>One settings line: icon (or a coloured dot), title, description, optional status line, control on the right.</summary>
    FrameworkElement Row(string? glyph, string title, string? desc, UIElement? control,
        string? status = null, Brush? statusColor = null, string? dot = null, bool indent = false, bool below = false)
    {
        title = Loc.T(title);
        desc = desc == null ? null : Loc.T(desc);
        status = status == null ? null : Loc.T(status);
        var g = new Grid { Margin = new Thickness(indent ? 52 : 16, 13, 16, 13), MinHeight = 34 };
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement lead;
        if (dot != null)
            lead = new Ellipse { Width = 12, Height = 12, Fill = Brush(dot), Margin = new Thickness(6, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
        else if (glyph != null)
            lead = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily(IconFont), FontSize = 18, Foreground = Brush("#C8C8D2"),
                Width = 24, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center,
            };
        else lead = new FrameworkElement { Width = 0 };
        g.Children.Add(lead);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        text.Children.Add(new TextBlock { Text = title, Foreground = (Brush)FindResource("Fg"), TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(desc))
            text.Children.Add(new TextBlock
            {
                Text = desc, Foreground = (Brush)FindResource("FgDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            });
        if (!string.IsNullOrEmpty(status))
            text.Children.Add(new TextBlock
            {
                Text = status, Foreground = statusColor ?? (Brush)FindResource("FgDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0),
            });
        Grid.SetColumn(text, 1);
        g.Children.Add(text);

        if (control is FrameworkElement fe)
        {
            fe.VerticalAlignment = VerticalAlignment.Center;
            if (below)
            {
                // wide inputs go under the text, so the description keeps its width
                fe.HorizontalAlignment = HorizontalAlignment.Left;
                fe.Margin = new Thickness(0, 10, 0, 0);
                Grid.SetRow(fe, 1);
                Grid.SetColumn(fe, 1);
                Grid.SetColumnSpan(fe, 2);
            }
            else Grid.SetColumn(fe, 2);
            g.Children.Add(fe);
        }
        return g;
    }

    UIElement Note(string text, bool indent = false) => new TextBlock
    {
        Text = Loc.T(text), Foreground = (Brush)FindResource("FgDim"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(indent ? 52 : 16, 12, 16, 12),
    };

    UIElement Banner(string text) => new Border
    {
        Background = Brush("#3A2A1A"), BorderBrush = Brush("#6B4A22"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 16),
        Child = new TextBlock { Text = Loc.T(text), Foreground = Brush("#FFD8A8"), TextWrapping = TextWrapping.Wrap },
    };

    CheckBox Switch(bool value, Action<bool> onChange)
    {
        var cb = new CheckBox { IsChecked = value, Style = (Style)FindResource("Switch") };
        cb.Checked += (_, _) => onChange(true);
        cb.Unchecked += (_, _) => onChange(false);
        return cb;
    }

    ComboBox Choice(IEnumerable<(string Label, string Value)> options, string current, Action<string> onChange)
    {
        var box = new ComboBox { MinWidth = 190 };
        foreach (var (label, value) in options)
        {
            var item = new ComboBoxItem { Content = Loc.T(label), Tag = value };
            box.Items.Add(item);
            if (value == current) box.SelectedItem = item;
        }
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is ComboBoxItem { Tag: string v } && v != current) { current = v; onChange(v); }
        };
        return box;
    }

    Button Btn(string text, Action onClick, bool accent = false)
    {
        text = Loc.T(text);
        var b = new Button { Content = text, MinWidth = 96, Padding = new Thickness(14, 5, 14, 6) };
        if (accent)
        {
            b.Background = (Brush)FindResource("Accent");
            b.Foreground = Brush("#0E0E14");
            b.BorderThickness = new Thickness(0);
        }
        b.Click += (_, _) => onClick();
        return b;
    }

    Button IconButton(string glyph, string tip, bool enabled, Action onClick)
    {
        var b = new Button { Content = glyph, ToolTip = Loc.T(tip), IsEnabled = enabled, Style = (Style)FindResource("IconBtn") };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => onClick();
        return b;
    }

    static FrameworkElement Spacer(double w) => new FrameworkElement { Width = w };

    bool Confirm(string title, string text) =>
        MessageBox.Show(this, text, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { App.LogError(ex); }
    }

    static SolidColorBrush Brush(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch (FormatException) { return new SolidColorBrush(Colors.Gray); }
    }


}
