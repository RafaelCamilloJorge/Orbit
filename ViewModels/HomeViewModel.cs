using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using TokenGauge.SmartHome;

namespace TokenGauge.ViewModels;

/// <summary>The Casa section: every device picked from every smart home connection.</summary>
public sealed class HomeViewModel : Observable
{
    public ObservableCollection<HomeDeviceViewModel> Devices { get; } = new();

    bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        private set { if (Set(ref _isConnected, value)) Raise(nameof(IsDisconnected)); }
    }
    public bool IsDisconnected => !_isConnected;

    /// <summary>Replaces the list, keeping the view models (and their last state) of devices that stay.</summary>
    public void Load(System.Collections.Generic.IReadOnlyList<(string Key, IHomeSource? Source, HomeTarget Target, Brush Accent)> devices)
    {
        var old = Devices.ToDictionary(d => d.Key);
        var next = devices.Select(d =>
        {
            var vm = old.TryGetValue(d.Key, out var existing) ? existing : new HomeDeviceViewModel(d.Key);
            vm.Connect(d.Source, d.Target, d.Accent);
            return vm;
        }).ToList();
        if (!next.SequenceEqual(Devices))
        {
            Devices.Clear();
            foreach (var vm in next) Devices.Add(vm);
        }
        IsConnected = Devices.Count > 0;
    }

    /// <param name="maxAge">null: each service's own polling interval (the free Tuya plan has a monthly quota).</param>
    public Task RefreshAsync(TimeSpan? maxAge = null) => Task.WhenAll(Devices.Select(d => d.RefreshAsync(maxAge)));
}

/// <summary>One device: its state and whatever it can do (on/off, temperature, brightness, a reading).</summary>
public sealed class HomeDeviceViewModel(string key) : Observable
{
    IHomeSource? _source;
    HomeTarget? _target;
    DateTime _lastRefresh = DateTime.MinValue;
    int _version; // bumped by every command, so a slower status reply can't overwrite it

    public string Key => key;

    string _name = "";
    public string Name { get => _name; private set => Set(ref _name, value); }

    Brush _accent = Palette.Air;
    public Brush Accent { get => _accent; private set => Set(ref _accent, value); }

    HomeCapability _caps;
    HomeDeviceType _type;
    public string Glyph => HomeTypes.Glyph(_type);
    public bool CanSwitch => _caps.HasFlag(HomeCapability.OnOff);
    public bool HasTarget => _caps.HasFlag(HomeCapability.Temperature);
    public bool HasBrightness => _caps.HasFlag(HomeCapability.Brightness);
    public bool IsSensor => !CanSwitch && _caps.HasFlag(HomeCapability.Reading);

    HomeState _state = new();
    bool? _assumedOn; // infrared and demo: the last command sent

    public bool? Power => _state.On ?? _assumedOn;
    public bool IsOn => Power == true;

    bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) { Raise(nameof(IsReady)); RaiseState(); } }
    }
    public bool IsReady => !_isBusy;

    string? _error;
    public string? Error
    {
        get => _error;
        private set { if (Set(ref _error, value)) Raise(nameof(HasError)); }
    }
    public bool HasError => !string.IsNullOrEmpty(_error);

    /// <summary>One-way (infrared) or an unknown state: show "Ligar" and "Desligar" instead of one toggle.</summary>
    public bool IsReliable => CanSwitch && !_caps.HasFlag(HomeCapability.StateUnknown) && _state.On != null;
    public bool IsUnreliable => CanSwitch && !IsReliable;
    public string PillText => Loc.T(_isBusy ? "Enviando…" : IsOn ? "Ligado" : "Desligado");
    public string ToggleTooltip => $"{Name}: {(IsOn ? "desligar" : "ligar")}";

    public string StateText
    {
        get
        {
            if (_isBusy) return "Enviando…";
            if (IsSensor) return HomeTypes.Describe(_type);
            if (_caps.HasFlag(HomeCapability.StateUnknown))
                return Power switch { true => "Último comando: ligar", false => "Último comando: desligar", _ => "Controle infravermelho" };
            return Loc.T(Power switch { true => "Ligado", false => "Desligado", _ => "Estado desconhecido" });
        }
    }

    /// <summary>The target temperature, the brightness, or the reading: the number shown next to the name.</summary>
    public string ValueText
    {
        get
        {
            if (IsSensor && _state.Reading is double r) return Format(r) + (_state.Unit ?? "");
            if (HasTarget && Target is double t) return Format(t) + "°";
            if (HasBrightness && _state.Brightness is double b && IsOn) return $"{Math.Round(b)}%";
            return "";
        }
    }
    public bool HasValue => ValueText.Length > 0;

    /// <summary>Under the name: the room temperature, when the device reports it.</summary>
    public string MetaText => _state.Current is double c && !IsSensor ? Loc.F("{0}° agora", Format(c)) : "";
    public bool HasMeta => MetaText.Length > 0;

    double? _assumedTarget;
    double? Target => _state.Target ?? _assumedTarget;
    double? _assumedBrightness;

    static string Format(double v) => Math.Abs(v - Math.Round(v)) < 0.05
        ? Math.Round(v).ToString(CultureInfo.CurrentCulture)
        : v.ToString("0.#", CultureInfo.CurrentCulture);

    void RaiseState()
    {
        foreach (var p in new[] { nameof(Power), nameof(IsOn), nameof(IsReliable), nameof(IsUnreliable), nameof(PillText),
                     nameof(ToggleTooltip), nameof(StateText), nameof(ValueText), nameof(HasValue), nameof(MetaText), nameof(HasMeta) })
            Raise(p);
    }

    /// <param name="source">null in demo mode: nothing is ever sent.</param>
    public void Connect(IHomeSource? source, HomeTarget target, Brush accent)
    {
        bool same = _target != null && _source != null == (source != null) && _target.Id == target.Id;
        _source = source;
        _target = target;
        Name = target.Name;
        Accent = Palette.Identity(accent);
        _caps = target.Caps;
        _type = target.Type;
        foreach (var p in new[] { nameof(Glyph), nameof(CanSwitch), nameof(HasTarget), nameof(HasBrightness), nameof(IsSensor) }) Raise(p);
        if (!same)
        {
            _version++;
            _lastRefresh = DateTime.MinValue;
            // Demo: a believable state, as if the device had reported it.
            _state = source != null ? new() : new HomeState
            {
                On = true, Target = HasTarget ? 23 : null, Current = HasTarget ? 27 : null, Brightness = HasBrightness ? 60 : null,
            };
            _assumedOn = null;
            _assumedTarget = null;
            Error = null;
            IsBusy = false;
        }
        RaiseState();
    }

    /// <summary>Reads the state, at most once per <paramref name="maxAge"/> (null: the service's own interval).</summary>
    public async Task RefreshAsync(TimeSpan? maxAge = null)
    {
        if (_source is not { } source || _target is not { } target || _isBusy) return;
        if (DateTime.Now - _lastRefresh < (maxAge ?? source.PollInterval)) return;
        _lastRefresh = DateTime.Now;
        int version = _version;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var state = await source.GetAsync(target, cts.Token);
            if (version != _version) return;
            _state = state;
            if (state.On != null) _assumedOn = null;
            Error = null;
            RaiseState();
        }
        catch (Exception ex)
        {
            if (version == _version) Error = Describe(ex);
        }
    }

    public Task ToggleAsync() => SetPowerAsync(!IsOn);
    public Task SetPowerAsync(bool on) => SendAsync(new SetPower(on), () => _assumedOn = on);

    /// <summary>Temperature up or down by one degree, within the device's range.</summary>
    public Task StepTargetAsync(int delta)
    {
        if (!HasTarget || _target is null) return Task.CompletedTask;
        double min = Num("tempMin") ?? 16, max = Num("tempMax") ?? 30;
        double next = Math.Clamp(Math.Round((Target ?? 23) + delta), min, max);
        return SendAsync(new SetTarget(next), () => _assumedTarget = next);
    }

    /// <summary>Brightness up or down by 10 %.</summary>
    public Task StepBrightnessAsync(int delta)
    {
        if (!HasBrightness) return Task.CompletedTask;
        double next = Math.Clamp(Math.Round(((_state.Brightness ?? _assumedBrightness ?? 50) + delta) / 10) * 10, 10, 100);
        return SendAsync(new SetBrightness(next), () => _assumedBrightness = next);
    }

    double? Num(string key) => double.TryParse(_target?.Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    async Task SendAsync(HomeCommand command, Action applied)
    {
        if (_target is not { } target || _isBusy) return;
        int version = ++_version;
        if (_source is not { } source)
        {
            // Demo: pretend it worked.
            applied();
            _state = new HomeState { On = command is SetPower p ? p.On : _state.On, Target = _state.Target, Brightness = _state.Brightness };
            RaiseState();
            return;
        }

        IsBusy = true;
        Error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await source.SendAsync(target, command, cts.Token);
            if (version != _version) return;
            applied();
            // Until the device reports back, show what was sent.
            _state = command switch
            {
                SetPower p => new HomeState { On = target.Caps.HasFlag(HomeCapability.StateUnknown) ? null : p.On, Target = _state.Target, Current = _state.Current, Brightness = _state.Brightness },
                SetTarget t => new HomeState { On = _state.On, Target = t.Value, Current = _state.Current, Brightness = _state.Brightness },
                SetBrightness b => new HomeState { On = _state.On, Target = _state.Target, Current = _state.Current, Brightness = b.Percent },
                _ => _state,
            };
        }
        catch (Exception ex)
        {
            if (version == _version) Error = Describe(ex);
            return;
        }
        finally
        {
            if (version == _version) IsBusy = false;
            RaiseState();
        }

        if (target.Caps.HasFlag(HomeCapability.StateUnknown)) return;
        // Give the device a moment to report back, then show what it really did.
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (version == _version) await RefreshAsync(TimeSpan.Zero);
    }

    public static string Describe(Exception ex)
    {
        switch (ex)
        {
            case TuyaException or HomeException: return ex.Message;
            case HttpRequestException: return "Sem conexão com o aparelho";
            case OperationCanceledException: return "O aparelho demorou para responder";
            default:
                App.LogError(ex);
                return "Erro: " + ex.Message;
        }
    }
}
