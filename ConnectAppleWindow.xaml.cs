using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using TokenGauge.Apple;
using TokenGauge.ViewModels;

namespace TokenGauge;

/// <summary>Signs in to iCloud (password + two-factor code), then lets the user pick which devices to show.</summary>
public partial class ConnectAppleWindow : Window
{
    public sealed class DeviceChoice(AppleDevice device, bool isChecked)
    {
        public AppleDevice Device { get; } = device;
        public bool IsChecked { get; set; } = isChecked;
        public string Name => Device.Name;
        public string Description
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(Device.Model)) parts.Add(Device.Model);
                parts.Add(Device.Battery is double b ? $"bateria {Math.Round(b * 100)}%" : "sem leitura de bateria agora");
                return string.Join("  ·  ", parts);
            }
        }
    }

    readonly Action<ICloudClient, List<string>, List<AppleDevice>> _onConnected;
    readonly ICloudState? _saved;
    readonly List<string> _previous;
    readonly CancellationTokenSource _closed = new();
    ICloudClient? _client;
    int? _smsPhoneId;
    bool _handedOff;
    List<AppleDevice> _devices = new();

    /// <param name="saved">The saved session, if any: its trust token may let Apple skip the code.</param>
    /// <param name="previous">The devices chosen last time.</param>
    /// <param name="onConnected">Gets the signed-in client (ownership passes to the caller), the chosen device ids and all devices.</param>
    public ConnectAppleWindow(ICloudState? saved, List<string> previous, Action<ICloudClient, List<string>, List<AppleDevice>> onConnected)
    {
        InitializeComponent();
        _onConnected = onConnected;
        _saved = saved;
        _previous = previous;
        AccountBox.Text = saved?.AccountName ?? "";
        Loaded += (_, _) => (AccountBox.Text.Length == 0 ? (UIElement)AccountBox : PasswordBox).Focus();
        Closed += (_, _) =>
        {
            _closed.Cancel();
            if (!_handedOff) _client?.Dispose();
        };
    }

    CancellationTokenSource Timeout(int seconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }

    async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        var account = AccountBox.Text.Trim();
        var password = PasswordBox.Password;
        if (account.Length == 0 || password.Length == 0)
        {
            ShowStatus("Preencha o Apple ID e a senha.", isError: true);
            return;
        }

        SignInButton.IsEnabled = AccountBox.IsEnabled = PasswordBox.IsEnabled = false;
        ShowStatus("Entrando…");
        try
        {
            // Reuse a saved trust token for this account, so Apple may skip the code.
            ICloudState? state = _client?.State ?? _saved;
            _client?.Dispose();
            _client = new ICloudClient(state);

            using var cts = Timeout(60);
            bool done = await Task.Run(() => _client.SignInAsync(account, password, cts.Token));
            PasswordBox.Clear();
            if (done) { await LoadDevicesAsync(); return; }

            LoginPanel.Visibility = Visibility.Collapsed;
            CodePanel.Visibility = Visibility.Visible;
            VerifyButton.IsEnabled = CodeBox.IsEnabled = true;
            CodeBox.Clear();
            _smsPhoneId = null;
            ShowStatus("");
            CodeBox.Focus();
            await LoadPhonesAsync();
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            ShowStatus(AppleDescribe(ex), isError: true);
            BackToLogin();
        }
    }

    async Task LoadPhonesAsync()
    {
        List<TrustedPhone> phones;
        try
        {
            using var cts = Timeout(30);
            phones = await Task.Run(() => _client!.GetTrustedPhonesAsync(cts.Token));
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            App.LogError(ex);
            phones = new List<TrustedPhone>();
        }
        PhoneBox.IsEnabled = SmsButton.IsEnabled = phones.Count > 0;
        PhoneBox.ItemsSource = phones.Count > 0 ? phones : new List<TrustedPhone> { new(0, "Nenhum telefone para SMS encontrado") };
        PhoneBox.SelectedIndex = 0;
    }

    /// <summary>After a failure that left no step on screen, show the login again.</summary>
    void BackToLogin()
    {
        if (CodePanel.Visibility == Visibility.Visible || DevicesPanel.Visibility == Visibility.Visible) return;
        LoginPanel.Visibility = Visibility.Visible;
        SignInButton.IsEnabled = AccountBox.IsEnabled = PasswordBox.IsEnabled = true;
        PasswordBox.Focus();
    }

    async void Sms_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || PhoneBox.SelectedItem is not TrustedPhone phone || phone.Id == 0) return;
        SmsButton.IsEnabled = false;
        ShowStatus("Pedindo o SMS…");
        try
        {
            using var cts = Timeout(30);
            await Task.Run(() => _client.SendSmsAsync(phone.Id, cts.Token));
            _smsPhoneId = phone.Id;
            ShowStatus($"SMS enviado para {phone.Number}. Digite o código que chegar.");
            CodeBox.Focus();
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            ShowStatus(AppleDescribe(ex), isError: true);
        }
        finally
        {
            if (!_closed.IsCancellationRequested) SmsButton.IsEnabled = true;
        }
    }

    async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null) return;
        var code = new string(CodeBox.Text.Where(char.IsDigit).ToArray());
        if (code.Length != 6)
        {
            ShowStatus("O código tem 6 dígitos.", isError: true);
            return;
        }

        VerifyButton.IsEnabled = CodeBox.IsEnabled = false;
        ShowStatus("Conferindo o código…");
        try
        {
            using var cts = Timeout(45);
            int? fallback = PhoneBox.SelectedItem is TrustedPhone { Id: > 0 } p ? p.Id : null;
            bool done = await Task.Run(() => _client.VerifyCodeAsync(code, _smsPhoneId, cts.Token, fallback));
            if (!done) throw new AppleException("A Apple aceitou o código, mas ainda não liberou o acesso. Tente entrar de novo.");
            CodePanel.Visibility = Visibility.Collapsed;
            await LoadDevicesAsync();
        }
        catch (Exception ex)
        {
            if (_closed.IsCancellationRequested) return;
            var msg = AppleDescribe(ex);
            if (ex is AppleException { Kind: AppleError.WrongCode } && _smsPhoneId == null)
                msg += ". Use sempre o código mais recente; se não der, clique em Enviar SMS e digite o que chegar.";
            ShowStatus(msg, isError: true);
            if (CodePanel.Visibility != Visibility.Visible) { BackToLogin(); return; }
            VerifyButton.IsEnabled = CodeBox.IsEnabled = true;
            CodeBox.SelectAll();
            CodeBox.Focus();
        }
    }

    async Task LoadDevicesAsync()
    {
        LoginPanel.Visibility = CodePanel.Visibility = Visibility.Collapsed;
        ShowStatus("Buscando seus aparelhos…");
        using var cts = Timeout(45);
        _devices = await Task.Run(() => _client!.GetDevicesAsync(cts.Token));
        var previous = _previous;

        var choices = _devices
            .OrderBy(d => Batteries.DeviceClasses.Order(Batteries.DeviceClasses.FromApple(d.DeviceClass))).ThenBy(d => d.Name)
            .Select(d => new DeviceChoice(d, previous.Count > 0 ? previous.Contains(d.Id) : d.DeviceClass is "iPhone" or "Watch"))
            .ToList();
        if (choices.Count == 0)
        {
            ShowStatus("Entrou, mas o Buscar não listou nenhum aparelho desta conta.", isError: true);
            return;
        }
        DeviceList.ItemsSource = choices;
        StatusText.Visibility = Visibility.Collapsed;
        DevicesPanel.Visibility = Visibility.Visible;
    }

    void Use_Click(object sender, RoutedEventArgs e)
    {
        if (_client == null || DeviceList.ItemsSource is not List<DeviceChoice> choices) return;
        var ids = choices.Where(c => c.IsChecked).Select(c => c.Device.Id).ToList();
        if (ids.Count == 0)
        {
            ShowStatus("Marque pelo menos um aparelho.", isError: true);
            return;
        }
        try
        {
            _handedOff = true;
            _onConnected(_client, ids, _devices);
            Close();
        }
        catch (Exception ex)
        {
            ShowStatus(AppleDescribe(ex), isError: true);
        }
    }

    void ShowStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = new SolidColorBrush(isError ? Color.FromRgb(0xF2, 0x8B, 0x82) : Color.FromRgb(0xA6, 0xA6, 0xB2));
        StatusText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Fake results, for --snapshot only.</summary>
    internal void ShowDemo()
    {
        LoginPanel.Visibility = Visibility.Collapsed;
        DeviceList.ItemsSource = new List<DeviceChoice>
        {
            new(new AppleDevice { Id = "1", Name = "iPhone de Exemplo", Model = "iPhone 15 Pro", DeviceClass = "iPhone", Battery = 0.78 }, true),
            new(new AppleDevice { Id = "2", Name = "Apple Watch de Exemplo", Model = "Apple Watch Series 9", DeviceClass = "Watch", Battery = 0.41 }, true),
            new(new AppleDevice { Id = "3", Name = "AirPods Pro", Model = "AirPods Pro", DeviceClass = "Accessory" }, false),
        };
        DevicesPanel.Visibility = Visibility.Visible;
    }

    static string AppleDescribe(System.Exception ex) => ex switch
    {
        Apple.AppleException => ex.Message,
        System.Net.Http.HttpRequestException => "Sem conexão com o iCloud",
        System.OperationCanceledException => "O iCloud demorou para responder",
        _ => LogAndDescribe(ex),
    };

    static string LogAndDescribe(System.Exception ex)
    {
        App.LogError(ex);
        return "Erro: " + ex.Message;
    }
}
