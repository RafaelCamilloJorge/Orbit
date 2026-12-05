using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using TokenGauge.Config;
using TokenGauge.Connectors;

namespace TokenGauge;

public sealed record SavedDevice(DeviceOption Device, Dictionary<string, string> Data);

/// <summary>What the connection form produced: the tested draft and, for connectors that list devices, the chosen ones.</summary>
public sealed record SavedConnection(ConnectionDraft Draft, IReadOnlyList<SavedDevice> Devices);

/// <summary>
/// One form for every connector: the fields come from <see cref="IConnector.Fields"/>. Always the same steps:
/// fill in, Test (reads only, never sends a command), pick a device when the service lists them, save.
/// </summary>
public partial class ConnectWindow : Window
{
    readonly IConnector _connector;
    readonly ConnectionConfig? _existing;
    readonly ISecretStore _secrets;
    readonly HttpClient _http;
    readonly Action<SavedConnection> _onSaved;
    readonly CancellationTokenSource _closed = new();
    readonly Dictionary<string, Func<string>> _read = new(StringComparer.OrdinalIgnoreCase);

    readonly IReadOnlyCollection<string> _picked;
    ConnectionDraft? _tested;
    bool _hasDevices;

    /// <param name="picked">Devices already shown in the widget, checked again when editing.</param>
    public ConnectWindow(IConnector connector, ConnectionConfig? existing, ISecretStore secrets, HttpClient http,
        Action<SavedConnection> onSaved, IReadOnlyCollection<string>? picked = null)
    {
        InitializeComponent();
        _picked = picked ?? Array.Empty<string>();
        if (connector.MultiDevice) DeviceList.SelectionMode = SelectionMode.Multiple;
        _connector = connector;
        _existing = existing;
        _secrets = secrets;
        _http = http;
        _onSaved = onSaved;

        Title = existing == null ? $"Conectar {connector.DisplayName}" : $"Editar {ConnectorRegistry.Title(existing)}";
        TitleText.Text = Title;
        if (connector.HelpText != null || connector.HelpUrl != null)
        {
            HelpText.Inlines.Add(new Run(connector.HelpText ?? connector.Description));
            if (connector.HelpUrl is { } url)
            {
                var link = new Hyperlink(new Run("Abrir " + new Uri(url).Host)) { Foreground = Hex("#6CCBF5") };
                link.Click += (_, _) => Open(url);
                HelpText.Inlines.Add(new Run(" "));
                HelpText.Inlines.Add(link);
            }
        }
        else HelpText.Text = connector.Description;
        HelpText.Visibility = Visibility.Visible;
        if (connector.PickDevicePrompt is { } prompt) DevicePrompt.Text = prompt;

        foreach (var f in connector.Fields) AddField(f);
        Closed += (_, _) => _closed.Cancel();
        Loaded += (_, _) => FieldsPanel.Children.OfType<Control>().FirstOrDefault()?.Focus();
    }

    void AddField(FieldSpec f)
    {
        if (f.Type == FieldType.Hidden) return; // filled in by the connector while testing
        bool saved = f.IsSecret && _existing != null && _secrets.Get(_existing.Id, f.Key) != null;
        string current = f.Key == "name" ? _existing?.Name ?? "" : _existing?.Setting(f.Key) ?? "";

        FieldsPanel.Children.Add(new TextBlock
        {
            Text = f.Required ? f.Label : f.Label + " (opcional)",
            Foreground = Hex("#D5D5DE"), Margin = new Thickness(0, 14, 0, 5),
        });

        Control control;
        switch (f.Type)
        {
            case FieldType.Secret:
                var pw = new PasswordBox();
                _read[f.Key] = () => pw.Password;
                control = pw;
                break;
            case FieldType.Multiline:
                var area = new TextBox
                {
                    AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 72,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = f.IsSecret ? "" : current,
                };
                _read[f.Key] = () => area.Text;
                control = area;
                break;
            case FieldType.Choice:
                var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var c in f.Choices ?? Array.Empty<FieldChoice>())
                {
                    var item = new ComboBoxItem { Content = c.Label, Tag = c.Value };
                    box.Items.Add(item);
                    if (c.Value == current) box.SelectedItem = item;
                }
                if (box.SelectedItem == null && box.Items.Count > 0) box.SelectedIndex = 0;
                _read[f.Key] = () => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                control = box;
                break;
            default:
                var tb = new TextBox { Text = current };
                _read[f.Key] = () => tb.Text;
                control = tb;
                break;
        }
        System.Windows.Automation.AutomationProperties.SetName(control, f.Label);
        FieldsPanel.Children.Add(control);

        var hint = saved ? "Já está salvo. Deixe em branco para manter." + (f.Hint != null ? " " + f.Hint : "") : f.Hint;
        if (hint != null)
            FieldsPanel.Children.Add(new TextBlock
            {
                Text = hint, Foreground = Hex("#85858F"), FontSize = 11.5, Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap,
            });
    }

    ConnectionDraft ReadDraft()
    {
        var d = new ConnectionDraft { Connector = _connector.Id, ExistingId = _existing?.Id };
        foreach (var (key, read) in _read) d.Values[key] = read();
        return d;
    }

    async void Test_Click(object sender, RoutedEventArgs e)
    {
        var draft = ReadDraft();
        TestButton.IsEnabled = false;
        SaveButton.Visibility = DevicePanel.Visibility = CopyButton.Visibility = Visibility.Collapsed;
        CopyButton.Content = "Copiar endereço";
        _tested = null;
        ShowStatus("Testando…");
        TestResult result;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(45));
            result = await _connector.TestAsync(draft, _secrets, _http, cts.Token);
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            App.LogError(ex);
            result = new TestResult(false, "Erro: " + ex.Message);
        }
        if (_closed.IsCancellationRequested) return;
        TestButton.IsEnabled = true;
        ShowStatus(result.Message, ok: result.Ok);
        _copyText = result.Ok ? result.CopyText : null;
        CopyButton.Visibility = _copyText != null ? Visibility.Visible : Visibility.Collapsed;
        if (!result.Ok) return;

        _tested = draft;
        _hasDevices = result.Devices is { Count: > 0 };
        if (_hasDevices)
        {
            DeviceList.ItemsSource = result.Devices;
            DeviceList.SelectedIndex = -1;
            if (result.Devices!.Count == 1) DeviceList.SelectedIndex = 0;
            else if (_connector.MultiDevice)
                foreach (var d in result.Devices.Where(d => _picked.Contains(d.Id))) DeviceList.SelectedItems.Add(d);
            DevicePanel.Visibility = result.Devices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            UpdateSaveButton();
        }
        else
        {
            SaveButton.Content = "Salvar";
            SaveButton.IsEnabled = true;
        }
        SaveButton.Visibility = Visibility.Visible;
    }

    string? _copyText;

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_copyText == null) return;
        try { Clipboard.SetText(_copyText); CopyButton.Content = "Copiado"; }
        catch (Exception ex) { App.LogError(ex); }
    }

    void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSaveButton();

    void UpdateSaveButton()
    {
        int n = DeviceList.SelectedItems.Count;
        SaveButton.Content = DeviceList.Items.Count <= 1 ? "Salvar" : n <= 1 ? "Usar este aparelho" : $"Usar estes {n} aparelhos";
        SaveButton.IsEnabled = n > 0;
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_tested == null) return;
        // Keep the list's order, not the order they were clicked.
        var devices = _hasDevices ? DeviceList.Items.OfType<DeviceOption>().Where(DeviceList.SelectedItems.Contains).ToList() : new List<DeviceOption>();
        if (_hasDevices && devices.Count == 0) return;

        SaveButton.IsEnabled = TestButton.IsEnabled = false;
        try
        {
            var saved = new List<SavedDevice>();
            foreach (var device in devices)
            {
                ShowStatus(devices.Count == 1 ? "Conferindo o aparelho…" : $"Conferindo {device.Name}…");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                saved.Add(new SavedDevice(device, await _connector.PrepareDeviceAsync(_tested, _secrets, device, _http, cts.Token)));
            }
            _onSaved(new SavedConnection(_tested, saved));
            Close();
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            ShowStatus(ex is SmartHome.TuyaException or SmartHome.HomeException ? ex.Message : "Erro: " + ex.Message, ok: false);
            SaveButton.IsEnabled = TestButton.IsEnabled = true;
        }
    }

    void ShowStatus(string text, bool? ok = null)
    {
        StatusText.Text = text;
        StatusText.Foreground = ok switch { true => Hex("#7EE2A8"), false => Hex("#FF8A80"), _ => Hex("#A6A6B2") };
        StatusText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Fake results, for --snapshot only.</summary>
    internal void ShowDemo()
    {
        foreach (var box in FieldsPanel.Children.OfType<TextBox>()) box.Text = "exemplo";
        ShowStatus("Conectou em Western America (EUA Oeste).", ok: true);
        DeviceList.ItemsSource = new[]
        {
            new DeviceOption("1", "Ar do quarto", "controle infravermelho", new()),
            new DeviceOption("2", "Ar da sala", "ar-condicionado Wi-Fi", new()),
            new DeviceOption("3", "Luz da sala", "lâmpada", new()),
            new DeviceOption("4", "Tomada da mesa", "tomada", new()),
        };
        DevicePanel.Visibility = SaveButton.Visibility = Visibility.Visible;
        if (_connector.MultiDevice) { DeviceList.SelectedItems.Add(DeviceList.Items[0]); DeviceList.SelectedItems.Add(DeviceList.Items[2]); }
        else DeviceList.SelectedIndex = 0;
        UpdateSaveButton();
    }

    static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { App.LogError(ex); }
    }

    static SolidColorBrush Hex(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
}
