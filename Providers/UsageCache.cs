using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TokenGauge.Config;

namespace TokenGauge.Providers;

/// <summary>
/// usage-cache.json: the last good reading of each service and when it may be asked again.
/// Lets the rings show the last numbers right after a restart, and keeps the app from asking a
/// rate-limited service (Claude's usage endpoint is strict) again too soon.
/// </summary>
public static class UsageCache
{
    public sealed class WindowDto
    {
        public string Label { get; set; } = "";
        public double UsedPercent { get; set; }
        public DateTimeOffset? ResetsAt { get; set; }
        public string? Detail { get; set; }
        public ValueKind Kind { get; set; }
        public double? Amount { get; set; }
        public string? Unit { get; set; }
        public double? Cap { get; set; }
        public TimeSpan? Duration { get; set; }

        public static WindowDto From(UsageWindow w) => new()
        {
            Label = w.Label, UsedPercent = w.UsedPercent, ResetsAt = w.ResetsAt, Detail = w.Detail,
            Kind = w.Kind, Amount = w.Amount, Unit = w.Unit, Cap = w.Cap, Duration = w.Duration,
        };

        public UsageWindow ToWindow() => new()
        {
            Label = Label, UsedPercent = UsedPercent, ResetsAt = ResetsAt, Detail = Detail,
            Kind = Kind, Amount = Amount, Unit = Unit, Cap = Cap, Duration = Duration,
        };
    }

    public sealed class Entry
    {
        public DateTimeOffset? FetchedAt { get; set; }
        public DateTimeOffset? CooldownUntil { get; set; }
        public int Strikes { get; set; }
        public string? Plan { get; set; }
        public string? Source { get; set; }
        public List<WindowDto> Windows { get; set; } = new();

        public UsageSnapshot? ToSnapshot()
        {
            if (Windows.Count == 0) return null;
            var s = new UsageSnapshot { Plan = Plan, Source = Source };
            foreach (var w in Windows)
                s.Windows.Add(w.ToWindow());
            return s;
        }
    }

    static readonly object Lock = new();
    static Dictionary<string, Entry>? _entries;
    static string FilePath => Path.Combine(AppConfig.Dir, "usage-cache.json");

    static Dictionary<string, Entry> Entries
    {
        get
        {
            if (_entries != null) return _entries;
            try
            {
                if (File.Exists(FilePath))
                    _entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath));
            }
            catch (Exception) { /* start empty */ }
            return _entries ??= new(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static Entry Get(string name)
    {
        lock (Lock)
        {
            if (!Entries.TryGetValue(name, out var e)) Entries[name] = e = new Entry();
            return e;
        }
    }

    public static void StoreSuccess(string name, UsageSnapshot s, DateTimeOffset at)
    {
        lock (Lock)
        {
            var e = Get(name);
            e.FetchedAt = at;
            e.CooldownUntil = null;
            e.Strikes = 0;
            e.Plan = s.Plan;
            e.Source = s.Source;
            e.Windows = s.Windows.Select(WindowDto.From).ToList();
            Save();
        }
    }

    /// <summary>Drops a service's saved reading (its recipe changed).</summary>
    public static void Forget(string name)
    {
        lock (Lock)
        {
            if (Entries.Remove(name)) Save();
        }
    }

    /// <summary>Records a 429 and returns until when to wait: what the service asked, or 10, 20, then 30 min.</summary>
    public static DateTimeOffset StoreRateLimited(string name, TimeSpan? retryAfter, DateTimeOffset at)
    {
        lock (Lock)
        {
            var e = Get(name);
            e.Strikes = Math.Min(e.Strikes + 1, 3);
            var wait = retryAfter ?? TimeSpan.FromMinutes(e.Strikes switch { 1 => 10, 2 => 20, _ => 30 });
            if (wait < TimeSpan.FromMinutes(2)) wait = TimeSpan.FromMinutes(2);
            e.CooldownUntil = at + wait;
            Save();
            return e.CooldownUntil.Value;
        }
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_entries));
        }
        catch (Exception ex) { App.LogError(ex); }
    }
}
