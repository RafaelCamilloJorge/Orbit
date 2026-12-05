using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using TokenGauge.Providers;

namespace TokenGauge.ViewModels;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name!);
        return true;
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MainViewModel : Observable
{
    public ObservableCollection<ProviderViewModel> Providers { get; } = new();
    public HomeViewModel Home { get; } = new();
    public BatteriesViewModel Batteries { get; } = new();
    public WeatherViewModel Weather { get; } = new();
    public AgendaViewModel Agenda { get; } = new();
    public DevViewModel Dev { get; } = new();

    public MainViewModel()
    {
        Weather.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WeatherViewModel.HasWeather)) Raise(nameof(ShowCollapsedWeather));
        };
        Providers.CollectionChanged += (_, _) => SyncHero();
        Batteries.Devices.CollectionChanged += (_, _) => SyncHero();
    }

    /// <summary>Every limit and battery, for the big glyph of the "Sistema" layout.</summary>
    public ObservableCollection<TokenGauge.Controls.IOrbit> HeroOrbits { get; } = new();

    void SyncHero()
    {
        var all = Providers.Cast<TokenGauge.Controls.IOrbit>().Concat(Batteries.Devices).ToList();
        if (all.SequenceEqual(HeroOrbits)) return;
        HeroOrbits.Clear();
        foreach (var o in all) HeroOrbits.Add(o);
    }

    // ── layout ──────────────────────────────────────────────────────────────

    public static readonly string[] Layouts = { "orbit", "list", "bento", "system", "console" };

    string _layout = "orbit";
    /// <summary>orbit | list | bento | system | console. Only the open panel changes; closed is the same orbits in all.</summary>
    public string Layout
    {
        get => _layout;
        set
        {
            var v = Layouts.Contains(value) ? value : "orbit";
            if (!Set(ref _layout, v)) return;
            RaiseLayout();
        }
    }
    /// <summary>Bento and Sistema lay limits and batteries out in two columns.</summary>
    public bool IsGridLayout => _layout is "bento" or "system";
    public bool IsSystem => _layout == "system";
    /// <summary>The usual one-per-row list (and the closed orbits).</summary>
    public bool ShowList => !(_isExpanded && IsGridLayout);
    /// <summary>The two-column grid, open only.</summary>
    public bool ShowGrid => _isExpanded && IsGridLayout;
    public bool ShowHero => _isExpanded && IsSystem;

    bool _dense;
    /// <summary>Compact spacing ("densidade compacta").</summary>
    public bool Dense { get => _dense; set => Set(ref _dense, value); }

    void RaiseLayout()
    {
        foreach (var p in new[] { nameof(IsGridLayout), nameof(IsSystem), nameof(ShowList), nameof(ShowGrid), nameof(ShowHero) }) Raise(p);
    }

    public bool ShowCollapsedWeather => !_isExpanded && Weather.HasWeather;

    bool _hoverLocked;
    public bool HoverLocked
    {
        get => _hoverLocked;
        set
        {
            if (!Set(ref _hoverLocked, value)) return;
            Raise(nameof(LockGlyph));
            Raise(nameof(LockTooltip));
        }
    }
    public string LockGlyph => _hoverLocked ? "\uE72E" : "\uE785";
    public string LockTooltip => _hoverLocked
        ? "Travado: passar o mouse não abre (clique para abrir). Clique aqui para destravar."
        : "Travar: passar o mouse não abre mais os detalhes";

    bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!Set(ref _isExpanded, value)) return;
            Raise(nameof(IsCollapsed));
            Raise(nameof(ShowCollapsedWeather));
            RaiseLayout();
        }
    }
    public bool IsCollapsed => !_isExpanded;

    bool _compact = true;
    public bool Compact
    {
        get => _compact;
        set { if (Set(ref _compact, value)) Raise(nameof(PinGlyph)); }
    }
    /// <summary>Pin when hover-mode, Unpin when pinned open.</summary>
    public string PinGlyph => _compact ? "" : "";

    bool _dockRight = true;
    public bool DockRight
    {
        get => _dockRight;
        set
        {
            if (!Set(ref _dockRight, value)) return;
            Raise(nameof(RingColumn));
            Raise(nameof(DetailsColumn));
            Raise(nameof(DetailsMargin));
        }
    }
    bool _dockTop;
    /// <summary>Docked at the top edge: closed, the rings sit in a row; open, the panel drops down.</summary>
    public bool DockTop { get => _dockTop; set => Set(ref _dockTop, value); }

    // The ring sits on the screen-edge side so it never moves under the cursor when details open.
    public int RingColumn => _dockRight ? 1 : 0;
    public int DetailsColumn => _dockRight ? 0 : 1;
    // Expanded, the rings are hidden: the details fill the panel with the same margin on both sides.
    public Thickness DetailsMargin => new(4, 0, 4, 0);

    bool _isBusy;
    public bool IsBusy { get => _isBusy; set => Set(ref _isBusy, value); }

    public DateTimeOffset? LastRefresh { get; set; }

    string _updatedText = "Carregando…";
    public string UpdatedText { get => _updatedText; set => Set(ref _updatedText, value); }

    public void Tick()
    {
        foreach (var p in Providers) p.RefreshTexts();
        UpdatedText = LastRefresh is { } t ? Fmt.Ago(t) : Loc.T("carregando…");
    }
}

public sealed class ProviderViewModel : Observable, TokenGauge.Controls.IOrbit
{
    UsageSnapshot? _last;

    public ProviderViewModel(IUsageProvider provider)
    {
        Provider = provider;
        _tooltip = provider.Name;
        Hue = Palette.Hex(provider.Accent);
    }

    /// <summary>The service's own color on its orbits (config "accent" overrides it).</summary>
    public Brush Hue { get; }

    public IUsageProvider Provider { get; }
    public string Name => Provider.Name;
    public ObservableCollection<WindowViewModel> Windows { get; } = new();

    double _remaining;
    public double Remaining
    {
        get => _remaining;
        set { if (Set(ref _remaining, value)) Raise(nameof(OrbitValue)); }
    }

    Palette.Level _level;
    /// <summary>The state of the tightest window: drives the collapsed ring and the header glyph.</summary>
    public Palette.Level Level
    {
        get => _level;
        private set
        {
            if (!Set(ref _level, value)) return;
            Raise(nameof(DotBrush));
            Raise(nameof(ArcBrush));
            Raise(nameof(OrbitBrush));
        }
    }
    public Brush DotBrush => Palette.Dot(_level, Hue);
    public Brush ArcBrush => Palette.Arc(_level, Hue);

    string TokenGauge.Controls.IOrbit.OrbitName => Name;
    public double OrbitValue => _remaining;
    public Brush OrbitBrush => DotBrush;

    /// <summary>Name tooltip: the plan lives here instead of a badge.</summary>
    public string NameTooltip => HasPlan ? $"{Name} · plano {Plan}" : Name;

    string _remainingText = "…";
    public string RemainingText { get => _remainingText; set => Set(ref _remainingText, value); }

    string _primaryText = "";
    /// <summary>The window that stops you first and when it renews ("Semana · 2d 4h"), for the Bento card.</summary>
    public string PrimaryText { get => _primaryText; private set => Set(ref _primaryText, value); }

    bool _isLow;
    public bool IsLow { get => _isLow; set => Set(ref _isLow, value); }

    string? _plan;
    public string? Plan
    {
        get => _plan;
        set { if (Set(ref _plan, value)) { Raise(nameof(HasPlan)); Raise(nameof(NameTooltip)); } }
    }
    public bool HasPlan => !string.IsNullOrEmpty(_plan);

    string? _error;
    public string? Error
    {
        get => _error;
        set { if (Set(ref _error, value)) Raise(nameof(HasError)); }
    }
    public bool HasError => !string.IsNullOrEmpty(_error);

    string? _source;
    public string? Source
    {
        get => _source;
        set { if (Set(ref _source, value)) Raise(nameof(HasSource)); }
    }
    public bool HasSource => !string.IsNullOrEmpty(_source);

    string _tooltip;
    public string Tooltip { get => _tooltip; set => Set(ref _tooltip, value); }

    public void Apply(UsageSnapshot s)
    {
        _last = s;
        Error = null;
        Plan = s.Plan;
        Source = s.Source;
        Windows.Clear();
        foreach (var w in s.Windows) Windows.Add(new WindowViewModel(w, Hue, Name));
        Recompute();
    }

    public void ApplyError(string message)
    {
        Error = message;
        if (_last == null)
        {
            Remaining = 0;
            RemainingText = "—";
            IsLow = false;
        }
        Tooltip = $"{Name}\n{message}";
    }

    public void RefreshTexts()
    {
        foreach (var w in Windows) w.RefreshTexts();
        if (_last != null) Recompute();
    }

    // ── cache and rate limits ──

    public DateTimeOffset? FetchedAt { get; set; }
    public DateTimeOffset? CooldownUntil { get; set; }
    public bool HasData => _last != null;

    /// <summary>Shows the last reading saved on disk (e.g. right after a restart).</summary>
    public void ApplyCached(UsageCache.Entry e)
    {
        FetchedAt = e.FetchedAt;
        CooldownUntil = e.CooldownUntil;
        if (e.ToSnapshot() is not { } saved) return;
        // A window whose reset already passed is back to 0% used.
        var s = new UsageSnapshot { Plan = saved.Plan };
        foreach (var w in saved.Windows)
            s.Windows.Add(w.ResetsAt is { } r && r <= DateTimeOffset.Now ? WindowViewModel.AfterReset(w) : w);
        Apply(s);
        Source = e.FetchedAt is { } f ? $"último valor salvo · {Fmt.Ago(f)}" : "último valor salvo";
    }

    /// <summary>The service asked for a pause: keep the last numbers, just say when it tries again.</summary>
    public void ApplyCooldown(DateTimeOffset until)
    {
        CooldownUntil = until;
        var msg = $"{Name} pediu uma pausa nas consultas · tento de novo às {until.ToLocalTime():HH:mm}";
        if (_last == null) { ApplyError(msg); return; }
        Error = null;
        Source = msg + (FetchedAt is { } f ? $" · dados de {Fmt.Ago(f)}" : "");
        Recompute();
    }

    void Recompute()
    {
        if (Windows.Count == 0)
        {
            Remaining = 0;
            RemainingText = "—";
            return;
        }
        // The tightest window is the one that will actually stop you. Money without a cap has no orbit:
        // then the ring is full and shows the amount.
        var orbits = Windows.Where(w => w.HasOrbit).ToList();
        if (orbits.Count > 0)
        {
            var tight = orbits.MinBy(w => w.RemainingPercent)!;
            PrimaryText = tight.HasTime ? $"{tight.Label} · {tight.TimeText}" : tight.Label;
            double rem = tight.RemainingPercent;
            Remaining = rem / 100;
            RemainingText = tight.ShortText;
            IsLow = rem < 15;
            var lvl = Palette.ForLimit(rem);
            foreach (var w in orbits) if (w.Level > lvl) lvl = w.Level;
            Level = lvl;
        }
        else
        {
            var first = Windows[0];
            PrimaryText = first.HasTime ? $"{first.Label} · {first.TimeText}" : first.Label;
            Remaining = 1;
            RemainingText = first.ShortText;
            IsLow = false;
            Level = first.Level;
        }
        Tooltip = Name + (HasPlan ? $" · plano {Plan}" : "") + "\n"
                  + string.Join("\n", Windows.Select(w => $"{w.Label}: {w.ValueSummary}{w.ResetText}"))
                  + (HasError ? $"\n{Error}" : "");
    }
}

/// <summary>One limit of a service (5 h session, week, credits). Percentages are what is LEFT.</summary>
public sealed class WindowViewModel : Observable
{
    readonly UsageWindow _w;

    readonly Brush _hue;

    readonly string? _service;

    public WindowViewModel(UsageWindow w, Brush hue, string? service = null)
    {
        _w = w;
        _hue = hue;
        _service = service;
    }

    /// <summary>Where the dot "should" be if the use were even across the window (what is left = 1 − time gone). NaN = none.</summary>
    public double Pace => !RolledOver && Forecast.Elapsed(_w, DateTimeOffset.Now) is double e && e >= 0.05 ? 1 - e : double.NaN;

    public string Label => Loc.T(_w.Label);
    /// <summary>The label as the service gives it (stable, for keys).</summary>
    public string RawLabel => _w.Label;
    public DateTimeOffset? ResetsAt => _w.ResetsAt;

    /// <summary>The same window right after its reset: nothing used, nothing spent.</summary>
    public static UsageWindow AfterReset(UsageWindow w) => new()
    {
        Label = w.Label, UsedPercent = 0, Detail = w.Detail, Kind = w.Kind, Unit = w.Unit, Cap = w.Cap, Duration = w.Duration,
        Amount = w.Kind == ValueKind.Spend ? 0 : w.Amount,
    };

    bool RolledOver => _w.ResetsAt is { } r && r <= DateTimeOffset.Now;
    UsageWindow Current => RolledOver ? AfterReset(_w) : _w;

    public bool IsPercent => _w.Kind == ValueKind.Percent;
    /// <summary>Money and counts without a cap show only the number.</summary>
    public bool HasOrbit => _w.HasOrbit;

    public double RemainingPercent =>
        RolledOver && _w.Kind != ValueKind.Balance
            ? 100 // the window already rolled over since we last looked
            : Math.Clamp(100 - _w.UsedPercent, 0, 100);

    /// <summary>For the collapsed ring: "42%", "$12".</summary>
    public string ShortText => IsPercent || Current.Amount is not double a ? $"{Math.Round(RemainingPercent)}%" : Fmt.AmountShort(a, _w.Unit);

    /// <summary>"42% restante", "US$ 12,40 de saldo", "US$ 3,10 gastos".</summary>
    public string ValueSummary => _w.Kind switch
    {
        ValueKind.Balance => $"{PercentText} de saldo",
        ValueKind.Spend => $"{PercentText} gastos",
        ValueKind.Count => PercentText,
        _ => Loc.F("{0} restante", PercentText),
    };

    public double Fraction => RemainingPercent / 100;
    /// <summary>The value on the right: "42%", "US$ 12,40", "1,2 mil".</summary>
    public string PercentText => IsPercent || Current.Amount is not double a ? $"{Math.Round(RemainingPercent)}%" : Fmt.Amount(a, _w.Unit);

    internal Palette.Level Level =>
        HasOrbit ? Palette.ForLimit(RemainingPercent)
        : _w.Kind == ValueKind.Balance && Current.Amount is <= 0 ? Palette.Level.Critical
        : Palette.Level.Normal;
    public Brush DotBrush => Palette.Dot(Level, _hue);
    public Brush ArcBrush => Palette.Arc(Level, _hue);
    /// <summary>The number turns Accent/Danger with the dot; white otherwise.</summary>
    public Brush ValueBrush => Level == Palette.Level.Normal ? Palette.Fg : Palette.Dot(Level);

    /// <summary>Just the time to the reset ("1h 49m"); the detail and "renova" go to the tooltip.</summary>
    public string TimeText =>
        _w.ResetsAt is { } r ? (r <= DateTimeOffset.Now ? Loc.T("renovado") : Fmt.Until(r)) : "";
    public bool HasTime => TimeText.Length > 0;
    public Brush TimeBrush => Palette.FgFaint;

    /// <summary>Old long form, kept for the tray and provider tooltips.</summary>
    public string ResetText
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(_w.Detail)) parts.Add(_w.Detail!);
            if (_w.ResetsAt is { } r)
                parts.Add(r <= DateTimeOffset.Now ? Loc.T("renovado") : Loc.F("renova {0}", Fmt.Until(r)));
            return parts.Count == 0 ? "" : " · " + string.Join(" · ", parts);
        }
    }

    public string Tooltip
    {
        get
        {
            var lines = new List<string> { $"{Label}: {ValueSummary}" };
            if (!string.IsNullOrEmpty(_w.Detail)) lines.Add(_w.Detail!);
            if (_w.ResetsAt is { } r)
                lines.Add(r <= DateTimeOffset.Now ? Loc.T("Já renovou") : Loc.F("Renova em {0} ({1})", Fmt.Until(r), r.ToLocalTime().ToString("dd/MM HH:mm")));
            return string.Join("\n", lines);
        }
    }

    /// <summary>"████░░░░░░" for the Console layout; blank when there is no cap.</summary>
    public string Bar => HasOrbit ? Fmt.Bar(Fraction) : new string(' ', 10);

    public void RefreshTexts()
    {
        foreach (var n in new[] { nameof(Pace), nameof(Bar), nameof(RemainingPercent), nameof(Fraction), nameof(PercentText), nameof(ShortText), nameof(DotBrush),
                     nameof(ArcBrush), nameof(ValueBrush), nameof(TimeText), nameof(HasTime), nameof(ResetText), nameof(Tooltip) })
            Raise(n);
    }
}
