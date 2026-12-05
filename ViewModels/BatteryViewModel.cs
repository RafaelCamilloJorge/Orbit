using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using TokenGauge.Apple;
using TokenGauge.Batteries;
using TokenGauge.Providers;

namespace TokenGauge.ViewModels;

/// <summary>One connection's batteries: where they come from and which devices to show (null = every one it finds).</summary>
public sealed record BatteryFeed(string Key, IBatterySource? Source, IReadOnlyList<string>? Ids,
    IReadOnlyList<BatteryReading>? Initial = null, IReadOnlyDictionary<string, string>? Accents = null);

/// <summary>The Baterias section: every device from every battery source (iCloud, Bluetooth, Home Assistant, a phone).</summary>
public sealed class BatteriesViewModel : Observable
{
    // Apple sometimes turns one read down (401/421/450) and takes the very same session on the next try.
    // So a rejection doesn't ask you to sign in at once: it retries quietly, and only after a few misses
    // in a row shows "Reconectar". Even then it keeps trying, so a session that recovers clears it by itself.
    const int AuthFailuresBeforeAsking = 3;
    static readonly TimeSpan[] AuthRetry = { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30) };

    sealed class FeedState(BatteryFeed feed)
    {
        public BatteryFeed Feed = feed;
        public List<BatteryReading> Readings = feed.Initial?.ToList() ?? new();
        public DateTime LastRefresh = DateTime.MinValue;
        public bool Refreshing;
        public int Version;
        public int AuthFailures;
        public DateTime RetryAt = DateTime.MinValue;
        public string? Error;
        public bool NeedsLogin;
        public DateTimeOffset? UpdatedAt = feed.Initial != null ? DateTimeOffset.Now : null;
    }

    readonly List<FeedState> _feeds = new();

    public ObservableCollection<BatteryViewModel> Devices { get; } = new();

    bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        private set { if (Set(ref _isConnected, value)) Raise(nameof(IsDisconnected)); }
    }
    public bool IsDisconnected => !_isConnected;

    string? _error;
    public string? Error
    {
        get => _error;
        private set { if (Set(ref _error, value)) Raise(nameof(HasError)); }
    }
    public bool HasError => !string.IsNullOrEmpty(_error);

    bool _needsLogin;
    /// <summary>The iCloud session expired: shows "Reconectar conta Apple".</summary>
    public bool NeedsLogin { get => _needsLogin; private set => Set(ref _needsLogin, value); }

    public string UpdatedText
    {
        get
        {
            var via = string.Join(", ", _feeds.Where(f => f.Feed.Source != null).Select(f => f.Feed.Source!.Via).Distinct());
            var latest = _feeds.Max(f => f.UpdatedAt);
            var head = via.Length > 0 ? "Bateria via " + via : "Bateria";
            return latest is { } t ? head + " · " + Fmt.Ago(t) : head;
        }
    }

    /// <summary>Error and login state of one connection, for the settings screen.</summary>
    public (string? Error, bool NeedsLogin, int Count) StatusOf(string key)
    {
        var f = _feeds.FirstOrDefault(x => x.Feed.Key == key);
        return f == null ? (null, false, 0) : (f.Error, f.NeedsLogin, Devices.Count(d => d.Key.StartsWith(key + "|", StringComparison.Ordinal)));
    }

    /// <summary>Replaces the sources. A feed whose source object didn't change keeps its last readings and timers.</summary>
    public void Load(IReadOnlyList<BatteryFeed> feeds)
    {
        var next = new List<FeedState>();
        foreach (var feed in feeds)
        {
            var old = _feeds.FirstOrDefault(f => f.Feed.Key == feed.Key);
            if (old != null && ReferenceEquals(old.Feed.Source, feed.Source) && feed.Initial == null)
            {
                old.Feed = feed;
                next.Add(old);
            }
            else
            {
                if (old != null) old.Version++;
                next.Add(new FeedState(feed));
            }
        }
        foreach (var gone in _feeds.Except(next))
        {
            gone.Version++;
            (gone.Feed.Source as IDisposable)?.Dispose();
        }
        _feeds.Clear();
        _feeds.AddRange(next);
        IsConnected = _feeds.Count > 0;
        Rebuild();
    }

    public void Tick()
    {
        foreach (var d in Devices) d.Tick();
        Raise(nameof(UpdatedText));
    }

    /// <param name="maxAge">null: each source's own interval.</param>
    public Task RefreshAsync(TimeSpan? maxAge = null) => Task.WhenAll(_feeds.ToList().Select(f => RefreshAsync(f, maxAge)));

    async Task RefreshAsync(FeedState f, TimeSpan? maxAge)
    {
        if (f.Feed.Source is not { } source || f.Refreshing || DateTime.Now < f.RetryAt) return;
        if (DateTime.Now - f.LastRefresh < (maxAge ?? source.PollInterval)) return;
        f.Refreshing = true;
        f.LastRefresh = DateTime.Now;
        int version = f.Version;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var readings = await source.ReadAsync(cts.Token);
            if (version != f.Version) return;
            f.Readings = readings.ToList();
            f.Error = null;
            f.NeedsLogin = false;
            f.AuthFailures = 0;
            f.RetryAt = DateTime.MinValue;
            f.UpdatedAt = DateTimeOffset.Now;
        }
        catch (Exception ex)
        {
            if (version != f.Version) return;
            if (ex is AppleException { Kind: AppleError.NeedsLogin })
            {
                f.AuthFailures++;
                f.RetryAt = DateTime.Now + AuthRetry[Math.Min(f.AuthFailures - 1, AuthRetry.Length - 1)];
                // what Apple said and when, so a "pediu login de novo" can be traced (no secrets in these messages)
                App.LogError(new Exception($"Apple recusou a sessão ({f.AuthFailures}ª vez seguida): {ex.Message}"));
                if (f.AuthFailures >= AuthFailuresBeforeAsking) { f.NeedsLogin = true; f.Error = ex.Message; }
                else f.Error = $"A Apple não respondeu agora · tento de novo às {f.RetryAt:HH:mm}";
            }
            else f.Error = Describe(source, ex);
        }
        finally
        {
            f.Refreshing = false;
        }
        Rebuild();
    }

    /// <summary>The devices to show, in the order of the feeds and of each feed's chosen ids.</summary>
    void Rebuild()
    {
        var shown = new List<(string Key, BatteryReading Reading, string? Accent)>();
        foreach (var f in _feeds)
        {
            IEnumerable<BatteryReading> list = f.Readings;
            if (f.Feed.Ids is { } ids)
                list = ids.Select(id => f.Readings.FirstOrDefault(r => r.Id == id)).OfType<BatteryReading>();
            else
                list = list.Where(r => r.Level != null)
                    .OrderBy(r => DeviceClasses.Order(r.Class)).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase);
            foreach (var r in list)
                shown.Add((f.Feed.Key + "|" + r.Id, r, f.Feed.Accents?.GetValueOrDefault(r.Id)));
        }

        // Update in place so the rings animate instead of being rebuilt.
        foreach (var gone in Devices.Where(vm => shown.All(s => s.Key != vm.Key)).ToList()) Devices.Remove(gone);
        for (int i = 0; i < shown.Count; i++)
        {
            var existing = Devices.FirstOrDefault(vm => vm.Key == shown[i].Key);
            if (existing == null) Devices.Insert(i, existing = new BatteryViewModel(shown[i].Key));
            else if (Devices.IndexOf(existing) != i) Devices.Move(Devices.IndexOf(existing), i);
            existing.Update(shown[i].Reading, shown[i].Accent);
        }

        var broken = _feeds.Where(f => f.Error != null).ToList();
        Error = broken.Count == 0 ? null
            : string.Join("\n", broken.Select(f => _feeds.Count(x => x.Feed.Source != null) > 1 && f.Feed.Source != null ? $"{f.Feed.Source.Via}: {f.Error}" : f.Error));
        NeedsLogin = _feeds.Any(f => f.NeedsLogin);
        Raise(nameof(UpdatedText));
    }

    public static string Describe(IBatterySource source, Exception ex)
    {
        switch (ex)
        {
            case AppleException or SmartHome.HomeException: return ex.Message;
            case HttpRequestException: return $"Sem conexão com {source.Via}";
            case OperationCanceledException: return $"{source.Via} demorou para responder";
            default:
                App.LogError(ex);
                return "Erro: " + ex.Message;
        }
    }
}

public sealed class BatteryViewModel(string key) : Observable, TokenGauge.Controls.IOrbit
{
    string TokenGauge.Controls.IOrbit.OrbitName => Name;
    double TokenGauge.Controls.IOrbit.OrbitValue => Level;
    Brush TokenGauge.Controls.IOrbit.OrbitBrush => Accent;

    /// <summary>"██████░░░░" for the Console layout.</summary>
    public string Bar => Fmt.Bar(Level);
    /// <summary>Connection id + "|" + device id.</summary>
    public string Key { get; } = key;

    BatteryReading? _reading;
    /// <summary>When the device last reported (null = unknown).</summary>
    public DateTimeOffset? ReadAt => _reading?.ReadAt;
    public bool HasReading => _reading?.Level is not null;

    string _name = "";
    public string Name { get => _name; private set => Set(ref _name, value); }

    string _shortName = "";
    public string ShortName { get => _shortName; private set => Set(ref _shortName, value); }

    string _model = "";
    public string Model { get => _model; private set { if (Set(ref _model, value)) Raise(nameof(HasModel)); } }
    public bool HasModel => !string.IsNullOrEmpty(_model);

    double _level;
    /// <summary>0..1, for the rings.</summary>
    public double Level { get => _level; private set { if (Set(ref _level, value)) { Raise("OrbitValue"); Raise(nameof(Bar)); } } }

    string _percentText = "—";
    public string PercentText { get => _percentText; private set => Set(ref _percentText, value); }

    bool _isCharging;
    public bool IsCharging { get => _isCharging; private set => Set(ref _isCharging, value); }

    bool _isLow;
    public bool IsLow { get => _isLow; private set => Set(ref _isLow, value); }

    Palette.Level _state;
    Palette.Level State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(Accent));
            Raise(nameof(ArcBrush));
            Raise(nameof(ValueBrush));
            Raise("OrbitBrush");
        }
    }

    Brush _hue = Palette.Fg;
    /// <summary>The device's own color: phone blue, watch pink, tablet green…</summary>
    Brush Hue
    {
        get => _hue;
        set
        {
            if (ReferenceEquals(_hue, value)) return;
            _hue = value;
            Raise(nameof(Accent));
            Raise(nameof(ArcBrush));
            Raise("OrbitBrush");
        }
    }
    /// <summary>The dot: the device's color, Accent at 30% or less, Danger at 15% or less (not while charging).</summary>
    public Brush Accent => Palette.Dot(_state, _hue);
    public Brush ArcBrush => Palette.Arc(_state, _hue);
    public Brush ValueBrush => _state == Palette.Level.Normal ? Palette.Fg : Palette.Dot(_state);

    string _metaText = "";
    /// <summary>"carregando", "offline", "há 2 h"… next to the name; empty when there is nothing to say.</summary>
    public string MetaText { get => _metaText; private set { if (Set(ref _metaText, value)) Raise(nameof(HasMeta)); } }
    public bool HasMeta => _metaText.Length > 0;

    string _tooltip = "";
    public string Tooltip { get => _tooltip; private set => Set(ref _tooltip, value); }

    public void Update(BatteryReading r, string? accent = null)
    {
        _reading = r;
        Name = r.Name;
        Model = r.Model ?? "";
        ShortName = DeviceClasses.Short(r.Class, r.Name);
        Hue = accent != null ? Palette.Hex(accent)
            : r.Class == Batteries.DeviceClass.Other ? Palette.Hex(Palette.AutoHex(Key)) : Palette.ForDevice(r.Class);

        Level = (r.Level ?? 0) / 100;
        PercentText = r.Level is double b ? $"{Math.Round(b)}%" : "—";
        IsCharging = r.Charging || r.Full;
        IsLow = r.Level is double l && l < 20 && !IsCharging;
        State = r.Level is double lv ? Palette.ForBattery(lv, IsCharging) : Palette.Level.Normal;
        Tick();
    }

    /// <summary>Recomputes "há 12 min" as time passes.</summary>
    public void Tick()
    {
        if (_reading is not { } r) return;
        var parts = new List<string>();
        if (r.Full) parts.Add("carregado");
        else if (r.Charging) parts.Add(Loc.T("carregando"));
        if (!r.Online) parts.Add(Loc.T("offline"));
        if (r.Level is null) parts.Add(Loc.T(r.ReadAt == null ? "aguardando a primeira leitura" : "sem leitura"));
        // An old reading says so: a phone that sends its own battery may not have sent it in hours.
        if (r.ReadAt is { } at && DateTimeOffset.Now - at > TimeSpan.FromMinutes(10)) parts.Add(Fmt.Ago(at));
        MetaText = string.Join(" · ", parts);
        Tooltip = $"{Name}" + (string.IsNullOrEmpty(Model) ? "" : $" · {Model}") + "\n" + PercentText
                  + (parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "")
                  + (r.ReadAt is { } t ? $"\nLido {Fmt.Ago(t)}" : "");
    }
}
