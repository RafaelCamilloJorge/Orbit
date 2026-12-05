using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TokenGauge.Notify;

public enum NotifyLevel { Info, Attention, Critical }

/// <summary>What a Windows notice says. <see cref="Activation"/> is what a click on it does ("agent|key", "open", "url|…").
/// Notices of the same <see cref="Group"/> fired together become one; the group is the title, with {0} for the count.</summary>
public sealed record Notice(string Title, string Body, NotifyLevel Level = NotifyLevel.Info, string? Activation = null, string? Group = null);

/// <summary>
/// One thing being watched, as it is right now. <see cref="Rank"/> 0 is "fine"; higher is worse.
/// A notice fires when the state changes to an equal or higher rank above zero (a battery crossing 30% and then 15%,
/// a new question from an agent), never because the state merely persists.
/// </summary>
/// <param name="Key">Stable id: "limit/Claude/Semana", "battery/x", "agent/path".</param>
/// <param name="State">The state, with whatever makes a new occurrence different (the reset time, the turn).</param>
/// <param name="OncePerState">Never fire twice for the same state, even after leaving and coming back to it
/// (a noisy forecast in the same window, an agent turn seen again).</param>
/// <param name="Recovery">Fired when the rank drops from above zero to zero (a limit that renewed).</param>
public sealed record Signal(string Key, string State, int Rank, Notice? Notice, TimeSpan MinInterval,
                            bool OncePerState = false, Notice? Recovery = null);

public interface INotificationSink
{
    void Show(Notice notice);
}

/// <summary>
/// Decides which notices to show. Fires on transitions, keeps the last state of every key on disk
/// (notify-state.json) so a restart doesn't repeat everything, holds a minimum interval per key and
/// groups notices of the same kind. The very first run only records the current state.
/// Notices are never queued: while silenced, the state is recorded and nothing is shown later.
/// </summary>
public sealed class Notifier
{
    sealed class KeyState
    {
        public string State { get; set; } = "";
        public int Rank { get; set; }
        public DateTimeOffset SeenAt { get; set; }
        public DateTimeOffset? FiredAt { get; set; }
        public string? FiredState { get; set; }
        public int FiredRank { get; set; }
    }

    static readonly TimeSpan Forget = TimeSpan.FromDays(14);

    readonly string _path;
    readonly INotificationSink _sink;
    readonly Func<DateTimeOffset> _clock;
    Dictionary<string, KeyState>? _states;
    bool _primed;

    public Notifier(string statePath, INotificationSink sink, Func<DateTimeOffset>? clock = null)
    {
        _path = statePath;
        _sink = sink;
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    Dictionary<string, KeyState> States()
    {
        if (_states != null) return _states;
        try
        {
            if (File.Exists(_path))
            {
                _states = JsonSerializer.Deserialize<Dictionary<string, KeyState>>(File.ReadAllText(_path)) ?? new();
                _primed = true;
            }
        }
        catch { /* unreadable: start over, recording only */ }
        return _states ??= new();
    }

    /// <summary>Looks at the current signals; returns (and, unless silenced, shows) what fired.</summary>
    public IReadOnlyList<Notice> Process(IEnumerable<Signal> signals, bool silenced = false)
    {
        var now = _clock();
        var states = States();
        bool recordOnly = !_primed;
        var fired = new List<Notice>();

        foreach (var s in signals)
        {
            states.TryGetValue(s.Key, out var prev);
            Notice? notice = null;
            bool recovery = false;
            if (prev == null)
            {
                if (s.Rank > 0) notice = s.Notice;
            }
            else if (s.State != prev.State)
            {
                if (s.Rank > 0 && s.Rank >= prev.Rank) notice = s.Notice;
                else if (s.Rank == 0 && prev.Rank > 0) { notice = s.Recovery; recovery = true; }
            }

            var st = prev ?? new KeyState();
            if (notice != null && !recordOnly)
            {
                bool repeat = s.OncePerState && st.FiredState == s.State;
                // the minimum interval holds back repeats, never a step for the worse (20% → 5%)
                bool tooSoon = !recovery && st.FiredAt is { } at && now - at < s.MinInterval && s.Rank <= st.FiredRank;
                if (!repeat && !tooSoon)
                {
                    fired.Add(notice);
                    st.FiredAt = now;
                    st.FiredState = s.State;
                    st.FiredRank = s.Rank;
                }
            }
            st.State = s.State;
            st.Rank = s.Rank;
            st.SeenAt = now;
            states[s.Key] = st;
        }

        foreach (var k in states.Where(kv => now - kv.Value.SeenAt > Forget).Select(kv => kv.Key).ToList())
            states.Remove(k);
        _primed = true;
        Save(states);

        var shown = Group(fired);
        if (!silenced)
            foreach (var n in shown) _sink.Show(n);
        return silenced ? Array.Empty<Notice>() : shown;
    }

    /// <summary>Notices of the same group fired together become one: "3 sessões esperando você".</summary>
    public static List<Notice> Group(List<Notice> fired)
    {
        var result = fired.Where(n => n.Group == null).ToList();
        foreach (var g in fired.Where(n => n.Group != null).GroupBy(n => n.Group))
        {
            var list = g.ToList();
            if (list.Count == 1) { result.Add(list[0]); continue; }
            result.Add(new Notice(
                string.Format(list[0].Group!, list.Count),
                string.Join(" · ", list.Select(n => n.Title)),
                list.Max(n => n.Level),
                "open"));
        }
        return result;
    }

    void Save(Dictionary<string, KeyState> states)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(states));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { /* the state is a convenience */ }
    }
}

/// <summary>Quiet hours ("22:00" to "07:00", across midnight) and quiet during meetings.</summary>
public static class Quiet
{
    public static bool InHours(string? from, string? to, TimeSpan now)
    {
        if (!TimeSpan.TryParse(from, out var f) || !TimeSpan.TryParse(to, out var t) || f == t) return false;
        return f < t ? now >= f && now < t : now >= f || now < t;
    }
}
