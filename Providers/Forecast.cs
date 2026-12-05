using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TokenGauge.Config;

namespace TokenGauge.Providers;

/// <summary>
/// "Will this limit run out before it renews?" Two readings:
/// the pace of the whole window (used so far vs. time gone), and, when there is history,
/// the recent rate (the 5 h session is used in bursts, so the whole-window average misleads).
/// It is an estimate: shown rounded ("~40 min"), never on a single reading.
/// </summary>
public static class Forecast
{
    /// <summary>How far into the window we are, 0..1; null without duration or reset.</summary>
    public static double? Elapsed(UsageWindow w, DateTimeOffset now)
    {
        if (w.Duration is not { } d || d <= TimeSpan.Zero || w.ResetsAt is not { } r) return null;
        double left = (r - now).TotalSeconds / d.TotalSeconds;
        if (left <= 0 || left > 1) return null;
        return 1 - left;
    }

    /// <summary>When the limit runs out at the current pace, if that is before it renews. Null = no risk or not enough data.</summary>
    /// <param name="recentRatePerHour">Percentage points per hour from the history; when given it wins over the window average.
    /// Zero means "no recent use": no forecast.</param>
    public static DateTimeOffset? RunsOutAt(UsageWindow w, DateTimeOffset now, double? recentRatePerHour = null)
    {
        if (w.Kind != ValueKind.Percent || w.ResetsAt is not { } reset || reset <= now) return null;
        double used = Math.Clamp(w.UsedPercent, 0, 100);
        if (used >= 100) return null; // already out: nothing to predict

        double ratePerHour;
        if (recentRatePerHour is double rr)
        {
            if (rr <= 0) return null;
            ratePerHour = rr;
        }
        else
        {
            if (Elapsed(w, now) is not double e || e < 0.10) return null; // too early in the window: unstable
            double hoursGone = e * w.Duration!.Value.TotalHours;
            if (hoursGone <= 0 || used <= 0) return null;
            ratePerHour = used / hoursGone;
        }

        var empty = now + TimeSpan.FromHours((100 - used) / ratePerHour);
        return empty < reset ? empty : null;
    }

    /// <summary>"~40 min", "~1h 30m", "~5h": rounded, since the data is coarse.</summary>
    public static string Approx(TimeSpan t)
    {
        if (t.TotalMinutes < 60) return $"~{Math.Max(5, (int)Math.Round(t.TotalMinutes / 5) * 5)} min";
        if (t.TotalHours < 6)
        {
            int quarters = (int)Math.Round(t.TotalMinutes / 15);
            int h = quarters / 4, m = quarters % 4 * 15;
            return m == 0 ? $"~{h}h" : $"~{h}h {m}m";
        }
        if (t.TotalHours < 48) return $"~{(int)Math.Round(t.TotalHours)}h";
        return $"~{(int)Math.Round(t.TotalDays)}d";
    }
}

/// <summary>
/// usage-history.json: samples (when, used %, reset) per service and window, kept 30 days.
/// Feeds the recent rate of <see cref="Forecast"/>; a new sample is stored when the value
/// changes or every 15 minutes.
/// </summary>
public sealed class UsageHistory
{
    public sealed class Sample
    {
        public DateTimeOffset At { get; set; }
        public double Used { get; set; }
        public DateTimeOffset? ResetsAt { get; set; }
    }

    public static readonly UsageHistory Default = new(Path.Combine(AppConfig.Dir, "usage-history.json"));

    static readonly TimeSpan Keep = TimeSpan.FromDays(30);
    static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(15);

    readonly string _path;
    readonly object _lock = new();
    Dictionary<string, List<Sample>>? _data;

    public UsageHistory(string path) => _path = path;

    public static string Key(string service, string window) => $"{service}/{window}";

    Dictionary<string, List<Sample>> Data()
    {
        if (_data != null) return _data;
        try
        {
            _data = File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, List<Sample>>>(File.ReadAllText(_path)) ?? new()
                : new();
        }
        catch { _data = new(); }
        return _data;
    }

    /// <summary>Stores the windows of a good reading (percent windows only).</summary>
    public void Record(string service, UsageSnapshot s, DateTimeOffset at)
    {
        lock (_lock)
        {
            var data = Data();
            bool changed = false;
            foreach (var w in s.Windows.Where(w => w.Kind == ValueKind.Percent))
            {
                var key = Key(service, w.Label);
                if (!data.TryGetValue(key, out var list)) data[key] = list = new();
                var last = list.Count > 0 ? list[^1] : null;
                bool same = last != null && Math.Abs(last.Used - w.UsedPercent) < 0.01 && SameReset(last.ResetsAt, w.ResetsAt);
                if (same && at - last!.At < Heartbeat) continue;
                list.Add(new Sample { At = at, Used = w.UsedPercent, ResetsAt = w.ResetsAt });
                list.RemoveAll(x => at - x.At > Keep);
                changed = true;
            }
            if (changed) Save(data);
        }
    }

    public IReadOnlyList<Sample> Samples(string service, string window)
    {
        lock (_lock) return Data().TryGetValue(Key(service, window), out var l) ? l.ToList() : Array.Empty<Sample>();
    }

    /// <summary>
    /// Percentage points per hour over the recent past (45 min for windows up to 6 h, 24 h for longer ones),
    /// inside the current stretch only (never across a reset). Null when there isn't enough data:
    /// at least 3 samples, 10 minutes and 2 points of change; 0 when there was no use recently.
    /// </summary>
    public double? RecentRate(string service, UsageWindow w, DateTimeOffset now)
    {
        var all = Samples(service, w.Label);
        if (all.Count == 0) return null;
        var span = w.Duration is { } d && d <= TimeSpan.FromHours(6) ? TimeSpan.FromMinutes(45) : TimeSpan.FromHours(24);

        // the current stretch: walk back while the reset stays the same and the value doesn't go up going back
        var stretch = new List<Sample>();
        for (int i = all.Count - 1; i >= 0; i--)
        {
            var x = all[i];
            if (stretch.Count > 0 && (!SameReset(x.ResetsAt, stretch[^1].ResetsAt) || x.Used > stretch[^1].Used + 0.01)) break;
            if (now - x.At > span) break;
            stretch.Add(x);
        }
        if (stretch.Count < 3) return null;
        var first = stretch[^1];
        var lastS = stretch[0];
        var hours = (lastS.At - first.At).TotalHours;
        if (hours < 10.0 / 60) return null;
        double delta = lastS.Used - first.Used;
        if (delta < 2) return 0; // enough samples, but no real use: nothing to predict
        return delta / hours;
    }

    static bool SameReset(DateTimeOffset? a, DateTimeOffset? b) =>
        a == null && b == null || a is { } x && b is { } y && Math.Abs((x - y).TotalMinutes) < 2;

    void Save(Dictionary<string, List<Sample>> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { /* history is a nice-to-have */ }
    }
}
