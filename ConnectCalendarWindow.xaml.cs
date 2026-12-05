using System;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TokenGauge.Calendar;
using TokenGauge.ViewModels;

namespace TokenGauge;

/// <summary>Adds and removes published calendars (ICS links). Each link is tested before it's saved.</summary>
public partial class ConnectCalendarWindow : Window
{
    public sealed class Row(CalendarSource source)
    {
        public CalendarSource Source { get; } = source;
        public string Name => Source.Name;
        public string Detail => Source.IsMicrosoft
            ? "Microsoft" + (Source.Account.Length > 0 ? " · " + Source.Account : "")
            : "Link ICS";
        public Brush AccentBrush => AgendaItemViewModel.BrushFor(Source.Accent);
    }

    readonly HttpClient _http;
    readonly Action<CalendarSettings> _onChanged;
    readonly CancellationTokenSource _closed = new();
    CalendarSettings _settings;
    CancellationTokenSource? _signIn;

    public ConnectCalendarWindow(HttpClient http, Action<CalendarSettings> onChanged)
    {
        InitializeComponent();
        _http = http;
        _onChanged = onChanged;
        _settings = CalendarSettings.Load();
        Closed += (_, _) => _closed.Cancel();
        ClientIdBox.Text = _settings.LastMicrosoftClientId;
        TenantIdBox.Text = _settings.LastMicrosoftTenantId;
        RefreshList();
        Loaded += (_, _) => NameBox.Focus();
    }

    void RefreshList()
    {
        CalendarList.ItemsSource = _settings.Calendars.Select(c => new Row(c)).ToList();
        EmptyText.Visibility = _settings.Calendars.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (NameBox.Text.Length == 0)
            NameBox.Text = _settings.Calendars.Count == 0 ? "Empresa A" : $"Empresa {(char)('A' + _settings.Calendars.Count)}";
    }

    async void Add_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var url = UrlBox.Password.Trim();
        if (name.Length == 0 || url.Length == 0)
        {
            ShowStatus("Preencha o nome e o link.", isError: true);
            return;
        }
        if (!CheckName(name)) return;

        AddButton.IsEnabled = false;
        ShowStatus("Testando o link…");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(40));
            var now = DateTimeOffset.Now;
            var accent = _settings.NextAccent();
            var events = await CalendarSource.FetchAsync(_http, name, accent, url, now, now.AddDays(7), cts.Token);

            _settings = CalendarSettings.Load();
            _settings.Calendars.Add(CalendarSource.Create(name, url, accent));
            _settings.Save();
            _onChanged(_settings);

            int timed = events.Count(x => !x.AllDay);
            ShowStatus(timed == 0
                ? $"\"{name}\" conectada. Não há compromissos nos próximos 7 dias (se houver, confira se publicou o calendário certo)."
                : $"\"{name}\" conectada: {timed} compromisso(s) nos próximos 7 dias.");
            NameBox.Text = "";
            UrlBox.Clear();
            RefreshList();
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            ShowStatus(AgendaViewModel.Describe(ex), isError: true);
        }
        finally
        {
            if (!_closed.IsCancellationRequested) AddButton.IsEnabled = true;
        }
    }

    bool CheckName(string name)
    {
        if (!_settings.Calendars.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))) return true;
        ShowStatus("Já existe uma agenda com esse nome. Use outro, por exemplo o nome da empresa.", isError: true);
        return false;
    }

    async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var clientId = ClientIdBox.Text.Trim();
        var tenantId = TenantIdBox.Text.Trim();
        if (name.Length == 0) { ShowStatus("Dê um nome para a agenda, por exemplo o nome da empresa.", isError: true); return; }
        if (!Guid.TryParse(clientId, out _) || !Guid.TryParse(tenantId, out _))
        {
            ShowStatus("Preencha o ID do aplicativo e o ID do diretório (os dois são códigos no formato 0000…-0000). Ficam na Visão geral do app no Microsoft Entra.", isError: true);
            return;
        }
        if (!CheckName(name)) return;

        SignInButton.IsEnabled = false;
        AddButton.IsEnabled = false;
        CancelSignInButton.Visibility = Visibility.Visible;
        ShowStatus("Abri o navegador. Entre com a conta da empresa e aceite a permissão de ler a agenda…");
        _signIn = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        _signIn.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var result = await MicrosoftCalendar.SignInAsync(_http, clientId, tenantId, _signIn.Token);
            ShowStatus("Login feito. Lendo a agenda…");

            var accent = _settings.NextAccent();
            var session = new MicrosoftCalendar.Session(clientId, tenantId, result.RefreshToken, _ => { });
            var now = DateTimeOffset.Now;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(40));
            var events = await MicrosoftCalendar.FetchAsync(_http, session, name, accent, now, now.AddDays(7), cts.Token);

            _settings = CalendarSettings.Load(); // pick up any change made meanwhile
            _settings.Calendars.Add(CalendarSource.CreateMicrosoft(name, accent, clientId, tenantId, result.Account, result.RefreshToken));
            _settings.LastMicrosoftClientId = clientId;
            _settings.LastMicrosoftTenantId = tenantId;
            _settings.Save();
            _onChanged(_settings);

            int timed = events.Count(x => !x.AllDay);
            ShowStatus($"\"{name}\" conectada" + (result.Account.Length > 0 ? $" ({result.Account})" : "") +
                       (timed == 0 ? ". Não há compromissos nos próximos 7 dias." : $": {timed} compromisso(s) nos próximos 7 dias."));
            NameBox.Text = "";
            RefreshList();
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            ShowStatus(ex is OperationCanceledException ? "Login cancelado ou demorou demais." : AgendaViewModel.Describe(ex), isError: true);
            if (ex is not (CalendarException or OperationCanceledException)) App.LogError(ex);
        }
        finally
        {
            _signIn?.Dispose();
            _signIn = null;
            if (!_closed.IsCancellationRequested)
            {
                SignInButton.IsEnabled = true;
                AddButton.IsEnabled = true;
                CancelSignInButton.Visibility = Visibility.Collapsed;
            }
        }
    }

    void CancelSignIn_Click(object sender, RoutedEventArgs e) => _signIn?.Cancel();

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Row row) return;
        _settings = CalendarSettings.Load(); // keep refresh tokens rotated in the background
        _settings.Calendars.RemoveAll(c => c.Name == row.Name);
        try { _settings.Save(); }
        catch (Exception ex) { ShowStatus(ex.Message, isError: true); return; }
        _onChanged(_settings);
        ShowStatus($"\"{row.Name}\" removida.");
        RefreshList();
    }

    void OpenOutlook_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://outlook.office.com/calendar/options/calendar/SharedCalendars") { UseShellExecute = true }); }
        catch (Exception ex) { App.LogError(ex); }
    }

    void ShowStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = new SolidColorBrush(isError ? Color.FromRgb(0xF2, 0x8B, 0x82) : Color.FromRgb(0xA6, 0xA6, 0xB2));
        StatusText.Visibility = Visibility.Visible;
    }
}
