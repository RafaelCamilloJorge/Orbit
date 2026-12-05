using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace TokenGauge.Calendar;

public sealed class CalendarEvent
{
    public string Uid { get; init; } = "";
    public string Title { get; init; } = "";
    public string? Location { get; init; }
    public DateTimeOffset Start { get; init; }
    public DateTimeOffset End { get; init; }
    public bool AllDay { get; init; }
    /// <summary>false for "free" / transparent events: shown, but never a conflict.</summary>
    public bool Busy { get; init; } = true;
    public string CalendarName { get; set; } = "";
    public string Accent { get; set; } = "#4F8CFF";
}

/// <summary>
/// Minimal iCalendar (RFC 5545) reader for published calendars (Outlook / Microsoft 365, Google…):
/// line unfolding, TZID (Windows or IANA names, or the file's own VTIMEZONE), all-day events,
/// RRULE (DAILY/WEEKLY/MONTHLY/YEARLY with INTERVAL, COUNT, UNTIL, BYDAY, BYMONTHDAY, BYMONTH, BYSETPOS, WKST),
/// EXDATE, moved/cancelled single occurrences (RECURRENCE-ID) and cancelled meetings.
/// </summary>
public static class Ics
{
    sealed record Prop(string Name, Dictionary<string, string> Params, string Value)
    {
        public string? Param(string name) => Params.TryGetValue(name, out var v) ? v : null;
    }

    /// <summary>A DTSTART-style value: wall-clock time plus how to turn it into an instant.</summary>
    sealed class When
    {
        public DateTime Wall;
        public bool DateOnly;
        public bool Utc;
        public TimeZoneInfo? Zone;
        public TimeSpan? Fixed;

        public DateTimeOffset At(DateTime wall)
        {
            wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
            if (Utc) return new DateTimeOffset(wall, TimeSpan.Zero);
            if (Fixed is TimeSpan f) return new DateTimeOffset(wall, f);
            var zone = Zone ?? TimeZoneInfo.Local;
            return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
        }

        public DateTimeOffset Instant => At(Wall);
    }

    /// <summary>Events overlapping [from, to], recurrences expanded.</summary>
    public static List<CalendarEvent> Parse(string text, DateTimeOffset from, DateTimeOffset to)
    {
        var (events, zones) = Read(text);
        var result = new List<CalendarEvent>();

        // Single occurrences that were moved or cancelled: UID -> original start instants.
        var overridden = new Dictionary<string, HashSet<DateTimeOffset>>();
        foreach (var e in events)
        {
            if (Get(e, "RECURRENCE-ID") is not { } rid || Get(e, "UID")?.Value is not { } uid) continue;
            if (ParseWhen(rid, zones) is not { } w) continue;
            if (!overridden.TryGetValue(uid, out var set)) overridden[uid] = set = new HashSet<DateTimeOffset>();
            set.Add(w.Instant);
        }

        foreach (var e in events)
        {
            try { Expand(e, zones, overridden, from, to, result); }
            catch (Exception) { /* one odd event shouldn't hide the rest */ }
        }
        return result.OrderBy(x => x.Start).ToList();
    }

    static void Expand(List<Prop> e, Dictionary<string, TimeSpan> zones, Dictionary<string, HashSet<DateTimeOffset>> overridden,
        DateTimeOffset from, DateTimeOffset to, List<CalendarEvent> result)
    {
        if (Get(e, "DTSTART") is not { } dtStart || ParseWhen(dtStart, zones) is not { } start) return;
        if (string.Equals(Get(e, "STATUS")?.Value, "CANCELLED", StringComparison.OrdinalIgnoreCase)) return;

        var title = Unescape(Get(e, "SUMMARY")?.Value ?? "").Trim();
        if (IsCancelledTitle(title)) return;
        if (title.Length == 0) title = "(sem título)";

        bool allDay = start.DateOnly
                      || string.Equals(Get(e, "X-MICROSOFT-CDO-ALLDAYEVENT")?.Value, "TRUE", StringComparison.OrdinalIgnoreCase);
        bool busy = !string.Equals(Get(e, "TRANSP")?.Value, "TRANSPARENT", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(Get(e, "X-MICROSOFT-CDO-BUSYSTATUS")?.Value, "FREE", StringComparison.OrdinalIgnoreCase);

        TimeSpan duration;
        if (Get(e, "DTEND") is { } dtEnd && ParseWhen(dtEnd, zones) is { } end) duration = end.Instant - start.Instant;
        else if (Get(e, "DURATION")?.Value is { } dur) duration = ParseDuration(dur);
        else duration = start.DateOnly ? TimeSpan.FromDays(1) : TimeSpan.Zero;
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;

        var uid = Get(e, "UID")?.Value ?? "";
        var location = Get(e, "LOCATION")?.Value is { Length: > 0 } loc ? Unescape(loc) : null;

        CalendarEvent Make(DateTimeOffset s) => new()
        {
            Uid = uid, Title = title, Location = location, Start = s, End = s + duration, AllDay = allDay, Busy = busy,
        };

        var rrule = Get(e, "RRULE");
        bool isOverride = Get(e, "RECURRENCE-ID") != null;
        if (rrule == null || isOverride)
        {
            var s = start.Instant;
            if (s <= to && s + duration > from) result.Add(Make(s));
            return;
        }

        var exdates = new HashSet<DateTimeOffset>();
        var exDays = new HashSet<DateTime>();
        foreach (var ex in e.Where(p => p.Name == "EXDATE"))
        {
            foreach (var part in ex.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (ParseWhen(ex with { Value = part.Trim() }, zones) is not { } w) continue;
                exdates.Add(w.Instant);
                exDays.Add(w.Wall.Date);
            }
        }
        overridden.TryGetValue(uid, out var moved);

        var rule = ParseRule(rrule.Value);
        int? count = rule.TryGetValue("COUNT", out var c) && int.TryParse(c, out var ci) ? ci : null;
        When? until = rule.TryGetValue("UNTIL", out var u) ? ParseWhen(new Prop("UNTIL", new(), u), zones) : null;
        if (until != null && !until.Utc && until.Zone == null && until.Fixed == null)
        {
            until.Zone = start.Zone;
            until.Fixed = start.Fixed;
        }

        int n = 0;
        foreach (var wall in Occurrences(start.Wall, rule))
        {
            n++;
            if (count is int max && n > max) break;
            var s = start.At(wall);
            if (until != null && (until.DateOnly ? wall.Date > until.Wall.Date : s > until.Instant)) break;
            if (s > to) break;
            if (s + duration <= from) continue;
            if (exdates.Contains(s) || (start.DateOnly && exDays.Contains(wall.Date))) continue;
            if (moved != null && moved.Contains(s)) continue;
            result.Add(Make(s));
        }
    }

    static bool IsCancelledTitle(string t) =>
        t.StartsWith("Canceled:", StringComparison.OrdinalIgnoreCase)
        || t.StartsWith("Cancelled:", StringComparison.OrdinalIgnoreCase)
        || t.StartsWith("Cancelado:", StringComparison.OrdinalIgnoreCase)
        || t.StartsWith("Cancelada:", StringComparison.OrdinalIgnoreCase);

    // ── recurrence ──────────────────────────────────────────────────────────

    static Dictionary<string, string> ParseRule(string value) =>
        value.Split(';', StringSplitOptions.RemoveEmptyEntries)
             .Select(p => p.Split('=', 2))
             .Where(p => p.Length == 2)
             .GroupBy(p => p[0].Trim().ToUpperInvariant())
             .ToDictionary(g => g.Key, g => g.First()[1].Trim());

    static readonly Dictionary<string, DayOfWeek> Days = new()
    {
        ["SU"] = DayOfWeek.Sunday, ["MO"] = DayOfWeek.Monday, ["TU"] = DayOfWeek.Tuesday, ["WE"] = DayOfWeek.Wednesday,
        ["TH"] = DayOfWeek.Thursday, ["FR"] = DayOfWeek.Friday, ["SA"] = DayOfWeek.Saturday,
    };

    static List<int> Ints(Dictionary<string, string> r, string key) =>
        r.TryGetValue(key, out var v)
            ? v.Split(',').Select(x => int.TryParse(x, out var i) ? i : 0).Where(i => i != 0).ToList()
            : new List<int>();

    static List<(int Ord, DayOfWeek Day)> ByDay(Dictionary<string, string> r)
    {
        var list = new List<(int, DayOfWeek)>();
        if (!r.TryGetValue("BYDAY", out var v)) return list;
        foreach (var raw in v.Split(','))
        {
            var s = raw.Trim().ToUpperInvariant();
            if (s.Length < 2 || !Days.TryGetValue(s[^2..], out var day)) continue;
            int ord = s.Length > 2 && int.TryParse(s[..^2], out var o) ? o : 0;
            list.Add((ord, day));
        }
        return list;
    }

    /// <summary>Candidate wall-clock starts in ascending order (COUNT/UNTIL/window are applied by the caller).</summary>
    static IEnumerable<DateTime> Occurrences(DateTime start, Dictionary<string, string> r)
    {
        var freq = r.TryGetValue("FREQ", out var f) ? f.ToUpperInvariant() : "DAILY";
        int interval = r.TryGetValue("INTERVAL", out var iv) && int.TryParse(iv, out var ivi) && ivi > 0 ? ivi : 1;
        var byDay = ByDay(r);
        var byMonthDay = Ints(r, "BYMONTHDAY");
        var byMonth = Ints(r, "BYMONTH").Where(m => m is >= 1 and <= 12).Distinct().OrderBy(m => m).ToList();
        var bySetPos = Ints(r, "BYSETPOS");
        var wkst = r.TryGetValue("WKST", out var w) && Days.TryGetValue(w.ToUpperInvariant(), out var wd) ? wd : DayOfWeek.Monday;
        var time = start.TimeOfDay;
        const int MaxPeriods = 50_000;

        switch (freq)
        {
            case "DAILY":
                for (int k = 0; k < MaxPeriods; k++)
                {
                    var d = start.AddDays((long)k * interval);
                    if (byMonth.Count > 0 && !byMonth.Contains(d.Month)) continue;
                    if (byDay.Count > 0 && byDay.All(b => b.Day != d.DayOfWeek)) continue;
                    if (byMonthDay.Count > 0 && !byMonthDay.Contains(d.Day)) continue;
                    yield return d;
                }
                break;

            case "WEEKLY":
            {
                var days = byDay.Count > 0 ? byDay.Select(b => b.Day).ToList() : new List<DayOfWeek> { start.DayOfWeek };
                var offsets = days.Select(d => (7 + (int)d - (int)wkst) % 7).Distinct().OrderBy(o => o).ToList();
                var weekStart = start.Date.AddDays(-((7 + (int)start.DayOfWeek - (int)wkst) % 7));
                for (int k = 0; k < MaxPeriods; k++)
                {
                    foreach (var off in offsets)
                    {
                        var d = weekStart.AddDays((long)k * 7 * interval + off) + time;
                        if (d < start) continue;
                        if (byMonth.Count > 0 && !byMonth.Contains(d.Month)) continue;
                        yield return d;
                    }
                }
                break;
            }

            case "MONTHLY":
            {
                var first = new DateTime(start.Year, start.Month, 1);
                for (int k = 0; k < MaxPeriods / 10; k++)
                {
                    var month = first.AddMonths(k * interval);
                    if (byMonth.Count > 0 && !byMonth.Contains(month.Month)) continue;
                    foreach (var d in MonthDays(month, byMonthDay, byDay, bySetPos, start.Day))
                    {
                        var at = d + time;
                        if (at >= start) yield return at;
                    }
                }
                break;
            }

            case "YEARLY":
            {
                var months = byMonth.Count > 0 ? byMonth : new List<int> { start.Month };
                for (int k = 0; k < 500; k++)
                {
                    int year = start.Year + k * interval;
                    if (year > 9998) yield break;
                    foreach (var m in months)
                    {
                        foreach (var d in MonthDays(new DateTime(year, m, 1), byMonthDay, byDay, bySetPos, start.Day))
                        {
                            var at = d + time;
                            if (at >= start) yield return at;
                        }
                    }
                }
                break;
            }
        }
    }

    static List<DateTime> MonthDays(DateTime first, List<int> byMonthDay, List<(int Ord, DayOfWeek Day)> byDay, List<int> bySetPos, int defaultDay)
    {
        int dim = DateTime.DaysInMonth(first.Year, first.Month);
        var set = new SortedSet<DateTime>();

        if (byMonthDay.Count > 0)
        {
            foreach (var md in byMonthDay)
            {
                int day = md > 0 ? md : dim + md + 1;
                if (day >= 1 && day <= dim) set.Add(first.AddDays(day - 1));
            }
        }

        if (byDay.Count > 0)
        {
            var fromDays = new SortedSet<DateTime>();
            foreach (var (ord, dow) in byDay)
            {
                var all = Enumerable.Range(0, dim).Select(i => first.AddDays(i)).Where(d => d.DayOfWeek == dow).ToList();
                if (ord == 0) foreach (var d in all) fromDays.Add(d);
                else
                {
                    int idx = ord > 0 ? ord - 1 : all.Count + ord;
                    if (idx >= 0 && idx < all.Count) fromDays.Add(all[idx]);
                }
            }
            if (byMonthDay.Count > 0) set.IntersectWith(fromDays);
            else set = fromDays;
        }

        if (byMonthDay.Count == 0 && byDay.Count == 0 && defaultDay <= dim) set.Add(first.AddDays(defaultDay - 1));

        var list = set.ToList();
        if (bySetPos.Count == 0) return list;
        var picked = new SortedSet<DateTime>();
        foreach (var pos in bySetPos)
        {
            int idx = pos > 0 ? pos - 1 : list.Count + pos;
            if (idx >= 0 && idx < list.Count) picked.Add(list[idx]);
        }
        return picked.ToList();
    }

    // ── values ──────────────────────────────────────────────────────────────

    static When? ParseWhen(Prop p, Dictionary<string, TimeSpan> zones)
    {
        var v = p.Value.Trim();
        bool dateOnly = v.Length == 8 || string.Equals(p.Param("VALUE"), "DATE", StringComparison.OrdinalIgnoreCase);
        bool utc = v.EndsWith('Z');
        var core = utc ? v[..^1] : v;
        if (!DateTime.TryParseExact(core, dateOnly && core.Length == 8 ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
        {
            if (!DateTime.TryParseExact(core, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out wall)) return null;
            dateOnly = true;
        }

        var when = new When { Wall = wall, DateOnly = dateOnly, Utc = utc && !dateOnly };
        if (!when.Utc && !dateOnly && p.Param("TZID") is { Length: > 0 } tzid)
        {
            tzid = tzid.Trim('"');
            when.Zone = FindZone(tzid);
            if (when.Zone == null && zones.TryGetValue(tzid, out var fixedOffset)) when.Fixed = fixedOffset;
        }
        return when;
    }

    static readonly Dictionary<string, TimeZoneInfo?> ZoneCache = new();

    static TimeZoneInfo? FindZone(string id)
    {
        lock (ZoneCache)
        {
            if (ZoneCache.TryGetValue(id, out var z)) return z;
            try { z = TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception) { z = null; }
            ZoneCache[id] = z;
            return z;
        }
    }

    static TimeSpan ParseDuration(string s)
    {
        // P[n]W | P[n]DT[n]H[n]M[n]S, optionally negative
        s = s.Trim().ToUpperInvariant();
        int sign = s.StartsWith('-') ? -1 : 1;
        s = s.TrimStart('+', '-');
        if (!s.StartsWith('P')) return TimeSpan.Zero;
        var total = TimeSpan.Zero;
        bool inTime = false;
        var num = new StringBuilder();
        foreach (var ch in s[1..])
        {
            if (char.IsDigit(ch)) { num.Append(ch); continue; }
            if (ch == 'T') { inTime = true; continue; }
            int n = num.Length > 0 ? int.Parse(num.ToString(), CultureInfo.InvariantCulture) : 0;
            num.Clear();
            total += ch switch
            {
                'W' => TimeSpan.FromDays(7 * n),
                'D' => TimeSpan.FromDays(n),
                'H' when inTime => TimeSpan.FromHours(n),
                'M' when inTime => TimeSpan.FromMinutes(n),
                'S' when inTime => TimeSpan.FromSeconds(n),
                _ => TimeSpan.Zero,
            };
        }
        return sign * total;
    }

    static string Unescape(string s) =>
        s.Replace("\\n", "\n").Replace("\\N", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");

    static Prop? Get(List<Prop> e, string name) => e.FirstOrDefault(p => p.Name == name);

    // ── reading ─────────────────────────────────────────────────────────────

    static (List<List<Prop>> Events, Dictionary<string, TimeSpan> Zones) Read(string text)
    {
        var events = new List<List<Prop>>();
        var zones = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        List<Prop>? current = null;
        string? tzid = null;
        TimeSpan? standard = null;

        foreach (var line in Unfold(text))
        {
            var p = ParseLine(line);
            if (p == null) continue;
            if (p.Name == "BEGIN")
            {
                var comp = p.Value.Trim().ToUpperInvariant();
                stack.Push(comp);
                if (comp == "VEVENT") current = new List<Prop>();
                if (comp == "VTIMEZONE") { tzid = null; standard = null; }
                continue;
            }
            if (p.Name == "END")
            {
                var comp = stack.Count > 0 ? stack.Pop() : "";
                if (comp == "VEVENT" && current != null) { events.Add(current); current = null; }
                if (comp == "VTIMEZONE" && tzid != null && standard != null) zones[tzid] = standard.Value;
                continue;
            }

            var top = stack.Count > 0 ? stack.Peek() : "";
            if (top == "VEVENT") current?.Add(p);
            else if (top == "VTIMEZONE" && p.Name == "TZID") tzid = p.Value.Trim();
            else if (top == "STANDARD" && p.Name == "TZOFFSETTO" && standard == null) standard = ParseOffset(p.Value);
        }
        return (events, zones);
    }

    static TimeSpan? ParseOffset(string v)
    {
        v = v.Trim();
        if (v.Length < 5) return null;
        int sign = v[0] == '-' ? -1 : 1;
        if (!int.TryParse(v.AsSpan(1, 2), out var h) || !int.TryParse(v.AsSpan(3, 2), out var m)) return null;
        return sign * new TimeSpan(h, m, 0);
    }

    static IEnumerable<string> Unfold(string text)
    {
        var sb = new StringBuilder();
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t')) { sb.Append(raw, 1, raw.Length - 1); continue; }
            if (sb.Length > 0) yield return sb.ToString();
            sb.Clear().Append(raw);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    static Prop? ParseLine(string line)
    {
        // NAME;PARAM=a;PARAM2="x:y":VALUE — the value starts at the first ':' outside quotes.
        bool quoted = false;
        int colon = -1;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) { colon = i; break; }
        }
        if (colon <= 0) return null;

        var head = line[..colon];
        var parts = new List<string>();
        var sb = new StringBuilder();
        quoted = false;
        foreach (var ch in head)
        {
            if (ch == '"') quoted = !quoted;
            if (ch == ';' && !quoted) { parts.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        parts.Add(sb.ToString());

        var prms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prm in parts.Skip(1))
        {
            var kv = prm.Split('=', 2);
            if (kv.Length == 2) prms[kv[0].Trim()] = kv[1].Trim().Trim('"');
        }
        return new Prop(parts[0].Trim().ToUpperInvariant(), prms, line[(colon + 1)..]);
    }
}
