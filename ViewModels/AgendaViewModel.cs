using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using TokenGauge.Calendar;

namespace TokenGauge.ViewModels;

/// <summary>Next appointments across every connected calendar, with overlaps flagged as conflicts.</summary>
public sealed class AgendaViewModel : Observable
{
    static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");
    static readonly TimeSpan Horizon = TimeSpan.FromDays(7);
    const int MaxShown = 3;

    readonly List<(CalendarSource Source, string? Url, MicrosoftCalendar.Session? Session, string? Error)> _sources = new();
    readonly Dictionary<string, List<CalendarEvent>> _events = new();
    readonly Dictionary<string, string> _errors = new();
    DateTime _lastRefresh = DateTime.MinValue;
    bool _refreshing;
    int _version;

    public ObservableCollection<AgendaItemViewModel> Items { get; } = new();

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

    bool _isEmpty;
    public bool IsEmpty { get => _isEmpty; private set => Set(ref _isEmpty, value); }

    bool _loaded;
    public string EmptyText => _loaded ? "Nada marcado nos próximos 7 dias" : "Carregando agenda…";

    // ── collapsed tile ──
    double _ringValue;
    public double RingValue { get => _ringValue; private set => Set(ref _ringValue, value); }

    string _tileText = "—";
    public string TileText { get => _tileText; private set => Set(ref _tileText, value); }

    string _tileLabel = "Agenda";
    public string TileLabel { get => _tileLabel; private set => Set(ref _tileLabel, value); }

    Brush _tileAccent = Brushes.White;
    public Brush TileAccent { get => _tileAccent; private set => Set(ref _tileAccent, value); }

    bool _nextHasConflict;
    public bool NextHasConflict { get => _nextHasConflict; private set => Set(ref _nextHasConflict, value); }

    string _tooltip = "Agenda";
    public string Tooltip { get => _tooltip; private set => Set(ref _tooltip, value); }

    public void Configure(CalendarSettings settings)
    {
        _version++;
        _sources.Clear();
        _events.Clear();
        _errors.Clear();
        foreach (var s in settings.Calendars)
        {
            try
            {
                if (s.IsMicrosoft)
                {
                    var name = s.Name;
                    var session = new MicrosoftCalendar.Session(s.ClientId, s.TenantId, s.GetRefreshToken(),
                        rt => CalendarSource.SaveRefreshToken(name, rt));
                    _sources.Add((s, null, session, null));
                }
                else _sources.Add((s, s.GetUrl(), null, null));
            }
            catch (Exception ex)
            {
                // Saved on another PC or Windows user: the secret can't be decrypted.
                App.LogError(ex);
                _sources.Add((s, null, null, s.IsMicrosoft
                    ? "Não consegui ler o login salvo. Conecte esta agenda de novo."
                    : "Não consegui ler o link salvo. Conecte esta agenda de novo."));
            }
        }
        _lastRefresh = DateTime.MinValue;
        _loaded = false;
        IsConnected = _sources.Count > 0;
        Recompute();
    }

    /// <summary>Fake events, for --demo.</summary>
    public void SetDemo(IEnumerable<CalendarEvent> events)
    {
        _version++;
        _sources.Clear();
        _events.Clear();
        _events["demo"] = events.ToList();
        _loaded = true;
        IsConnected = true;
        Recompute();
    }

    public async Task RefreshAsync(HttpClient http, TimeSpan maxAge)
    {
        if (_sources.Count == 0 || _refreshing || DateTime.Now - _lastRefresh < maxAge) return;
        _refreshing = true;
        _lastRefresh = DateTime.Now;
        int version = _version;
        var now = DateTimeOffset.Now;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var jobs = _sources.Select(async s =>
            {
                if (s.Url == null && s.Session == null) return (s.Source.Name, (List<CalendarEvent>?)null, s.Error);
                try
                {
                    var from = now.AddHours(-12);
                    var to = now + Horizon + TimeSpan.FromDays(1);
                    var evs = s.Session != null
                        ? await MicrosoftCalendar.FetchAsync(http, s.Session, s.Source.Name, s.Source.Accent, from, to, cts.Token)
                        : await CalendarSource.FetchAsync(http, s.Source.Name, s.Source.Accent, s.Url!, from, to, cts.Token);
                    return (s.Source.Name, evs, (string?)null);
                }
                catch (Exception ex)
                {
                    return (s.Source.Name, null, Describe(ex));
                }
            }).ToList();

            foreach (var (name, evs, err) in await Task.WhenAll(jobs))
            {
                if (version != _version) return;
                if (evs != null) { _events[name] = evs; _errors.Remove(name); }
                else if (err != null) _errors[name] = err; // keep the last good events
            }
            _loaded = true;
            Recompute();
        }
        finally
        {
            _refreshing = false;
        }
    }

    public static string Describe(Exception ex) => ex switch
    {
        CalendarException => ex.Message,
        HttpRequestException => Loc.T("Sem conexão com a agenda"),
        OperationCanceledException => "A agenda demorou para responder",
        _ => "Erro: " + ex.Message,
    };

    /// <summary>Rebuilds the texts. Cheap: runs every 30 s so the countdowns stay current.</summary>
    public void Recompute()
    {
        var now = DateTimeOffset.Now;
        var upcoming = _events.Values.SelectMany(x => x)
            .Where(e => !e.AllDay && e.End > now && e.Start < now + Horizon)
            .GroupBy(e => (e.CalendarName, e.Title, e.Start, e.End)).Select(g => g.First())
            .OrderBy(e => e.Start).ThenBy(e => e.End)
            .ToList();

        List<CalendarEvent> ConflictsOf(CalendarEvent e) =>
            upcoming.Where(o => !ReferenceEquals(o, e) && o.Busy && e.Busy && o.Start < e.End && e.Start < o.End).ToList();

        // The next few, plus whatever clashes with them, so both sides of a conflict are always on screen.
        var shown = upcoming.Take(MaxShown).ToList();
        foreach (var e in shown.ToList())
            foreach (var o in ConflictsOf(e))
                if (!shown.Contains(o) && shown.Count < MaxShown + 3) shown.Add(o);
        shown = shown.OrderBy(e => e.Start).ThenBy(e => e.End).ToList();

        Items.Clear();
        foreach (var e in shown) Items.Add(new AgendaItemViewModel(e, ConflictsOf(e), now));

        var errors = _sources.Where(s => s.Error != null).Select(s => $"{s.Source.Name}: {s.Error}")
            .Concat(_errors.Select(kv => $"{kv.Key}: {kv.Value}"))
            .Distinct().ToList();
        Error = errors.Count > 0 ? string.Join("\n", errors) : null;

        IsEmpty = shown.Count == 0;
        Raise(nameof(EmptyText));

        var next = upcoming.FirstOrDefault();
        if (next == null)
        {
            RingValue = 0;
            TileText = "—";
            TileLabel = "Agenda";
            TileAccent = Palette.FgDim;
            NextHasConflict = false;
            Tooltip = _loaded ? "Agenda: nada nos próximos 7 dias" : "Agenda";
            return;
        }

        var conflicts = ConflictsOf(next);
        NextHasConflict = conflicts.Count > 0;
        TileAccent = NextHasConflict ? Palette.Accent : Palette.Fg;
        var until = next.Start - now;
        if (until <= TimeSpan.Zero)
        {
            // Happening now: the ring shows how much of it has gone by.
            var total = (next.End - next.Start).TotalMinutes;
            RingValue = total > 0 ? Math.Clamp((now - next.Start).TotalMinutes / total, 0, 1) : 1;
            TileText = Loc.T("agora");
            TileLabel = "Agenda";
        }
        else if (until.TotalMinutes < 60)
        {
            // Last hour before it starts: the ring fills up as it gets closer.
            RingValue = Math.Clamp(1 - until.TotalMinutes / 60, 0, 1);
            TileText = $"{Math.Max(1, (int)Math.Ceiling(until.TotalMinutes))}m";
            TileLabel = "Agenda";
        }
        else
        {
            RingValue = 0;
            TileText = next.Start.ToLocalTime().ToString("HH:mm", Br);
            TileLabel = AgendaItemViewModel.DayLabel(next.Start, now, shortForm: true);
        }

        Tooltip = $"{next.Title}\n{AgendaItemViewModel.DayLabel(next.Start, now, false)}, " +
                  $"{next.Start.ToLocalTime():HH:mm} – {next.End.ToLocalTime():HH:mm} · {next.CalendarName}" +
                  (conflicts.Count > 0 ? "\nConflito com " + string.Join(", ", conflicts.Select(c => $"{c.Title} ({c.CalendarName})")) : "");
    }
}

public sealed class AgendaItemViewModel
{
    static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");
    static readonly Dictionary<string, Brush> Brushes = new();

    public AgendaItemViewModel(CalendarEvent e, List<CalendarEvent> conflicts, DateTimeOffset now)
    {
        Title = e.Title;
        Uid = e.Uid;
        Start = e.Start;
        End = e.End;
        Busy = e.Busy && !e.AllDay;
        CalendarName = e.CalendarName;
        Accent = BrushFor(e.Accent);
        var s = e.Start.ToLocalTime();
        var end = e.End.ToLocalTime();
        TimeText = $"{s:HH:mm} – {end:HH:mm}";
        IsNow = e.Start <= now;

        var until = e.Start - now;
        bool sameDay = s.Date == now.ToLocalTime().Date;
        string when = IsNow ? Loc.F("agora · termina em {0}", Providers.Fmt.Span(e.End - now))
                    : sameDay ? Loc.F("em {0}", Providers.Fmt.Span(until))
                    : until.TotalHours < 12 ? Loc.F("{0}, em {1}", DayLabel(e.Start, now, false), Providers.Fmt.Span(until))
                    : DayLabel(e.Start, now, shortForm: false);
        SubText = $"{CalendarName}  ·  {when}";

        HasConflict = conflicts.Count > 0;
        ConflictText = HasConflict
            ? Loc.T("Conflito com ") + string.Join(", ", conflicts.Select(c =>
                c.CalendarName == e.CalendarName ? c.Title : $"{c.CalendarName} ({c.Title})"))
            : "";
        Tooltip = $"{Title}\n{DayLabel(e.Start, now, false)}, {TimeText} · {CalendarName}" +
                  (e.Location is { Length: > 0 } loc ? $"\n{loc}" : "") +
                  (HasConflict ? "\n" + ConflictText : "");
    }

    public string Title { get; }
    public string Uid { get; }
    public DateTimeOffset Start { get; }
    public DateTimeOffset End { get; }
    /// <summary>A real meeting: busy and with a time (for "quiet during meetings").</summary>
    public bool Busy { get; }
    public string CalendarName { get; }
    public Brush Accent { get; }
    public string TimeText { get; }
    public string SubText { get; }
    public bool IsNow { get; }
    public bool HasConflict { get; }
    public string ConflictText { get; }
    public string Tooltip { get; }

    public static string DayLabel(DateTimeOffset start, DateTimeOffset now, bool shortForm)
    {
        var d = start.ToLocalTime().Date;
        var today = now.ToLocalTime().Date;
        if (d == today) return Loc.T("Hoje");
        if (d == today.AddDays(1)) return Loc.T("Amanhã");
        var name = d.ToString(shortForm ? "ddd" : "dddd, dd/MM", Br).TrimEnd('.');
        return char.ToUpper(name[0], Br) + name[1..];
    }

    public static Brush BrushFor(string hex)
    {
        lock (Brushes)
        {
            if (Brushes.TryGetValue(hex, out var b)) return b;
            try
            {
                var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
                brush.Freeze();
                b = brush;
            }
            catch (Exception)
            {
                b = System.Windows.Media.Brushes.White;
            }
            Brushes[hex] = b;
            return b;
        }
    }
}
