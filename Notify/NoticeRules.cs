using System;
using System.Collections.Generic;
using System.Linq;
using TokenGauge.Config;
using TokenGauge.Dev;
using TokenGauge.Providers;
using TokenGauge.ViewModels;

namespace TokenGauge.Notify;

/// <summary>
/// Turns what the widget shows into <see cref="Signal"/>s for the <see cref="Notifier"/>.
/// Same thresholds as the colors of the widget; everything reads what is LEFT.
/// Something that could not be read gives no signal at all (an error never looks like "fine").
/// </summary>
public static class NoticeRules
{
    static readonly TimeSpan LimitGap = TimeSpan.FromMinutes(30);
    static readonly TimeSpan BatteryGap = TimeSpan.FromMinutes(30);
    static readonly TimeSpan AgentGap = TimeSpan.FromMinutes(1);
    static readonly TimeSpan StaleBattery = TimeSpan.FromHours(6);
    static readonly TimeSpan OldQuestion = TimeSpan.FromMinutes(60);
    static readonly TimeSpan OldFinish = TimeSpan.FromMinutes(15);

    public static List<Signal> Collect(MainViewModel vm, NotificationsConfig c, DateTimeOffset now)
    {
        var list = new List<Signal>();
        Limits(vm, c.Limits, now, list);
        Batteries(vm, c.Batteries, now, list);
        Agents(vm, c.Agents, now, list);
        Agenda(vm, c.Agenda, now, list);
        if (c.Login)
            list.Add(new Signal("login/apple", vm.Batteries.NeedsLogin ? "login" : "ok", vm.Batteries.NeedsLogin ? 1 : 0,
                new Notice(Loc.T("Reconectar conta Apple"),
                    Loc.T("A Apple pediu para entrar de novo. As baterias não estão atualizando."), NotifyLevel.Attention, "settings|conexoes"),
                TimeSpan.FromHours(6)));
        list.AddRange(vm.Dev.PrSignals(c.Pr));
        return list;
    }

    /// <summary>Quiet hours, or a meeting going on (when asked).</summary>
    public static bool Silenced(MainViewModel vm, NotificationsConfig c, DateTimeOffset now) =>
        Quiet.InHours(c.Quiet.From, c.Quiet.To, now.ToLocalTime().TimeOfDay) ||
        c.Quiet.DuringMeetings && vm.Agenda.Items.Any(e => e.Busy && e.Start <= now && e.End > now);

    /// <summary>How many thresholds the value is at or below (thresholds in any order).</summary>
    public static int Rank(double left, IEnumerable<double> thresholds) => thresholds.Count(t => left <= t);

    static void Limits(MainViewModel vm, LimitNotices c, DateTimeOffset now, List<Signal> list)
    {
        var th = c.Thresholds.Where(t => t > 0).ToList();
        foreach (var p in vm.Providers)
        {
            if (!p.HasData || p.HasError) continue;
            foreach (var w in p.Windows.Where(w => w.IsPercent))
            {
                var key = $"limit/{p.Name}/{w.RawLabel}";
                var reset = w.ResetsAt?.ToUnixTimeSeconds().ToString() ?? "-";
                double left = Math.Round(w.RemainingPercent);
                int rank = Rank(left, th);
                if (th.Count > 0)
                {
                    var body = w.ResetsAt is { } r && r > now ? Loc.F("{0} · renova em {1}", w.Label, Fmt.Span(r - now)) : w.Label;
                    list.Add(new Signal(key, $"{rank}@{reset}", rank,
                        new Notice(Loc.F("{0}: {1}% restante", p.Name, left), body,
                            rank >= th.Count ? NotifyLevel.Critical : NotifyLevel.Attention, "open"),
                        LimitGap, OncePerState: true,
                        Recovery: c.Renewed ? new Notice(Loc.F("{0} renovou", p.Name), Loc.F("{0}: {1}% disponível", w.Label, left)) : null));
                }
            }
        }
    }

    static void Batteries(MainViewModel vm, BatteryNotices c, DateTimeOffset now, List<Signal> list)
    {
        var th = c.Thresholds.Where(t => t > 0).ToList();
        foreach (var b in vm.Batteries.Devices)
        {
            if (!b.HasReading || b.ReadAt is { } at && now - at > StaleBattery) continue;
            double level = Math.Round(b.Level);
            if (th.Count > 0)
            {
                int rank = b.IsCharging ? 0 : Rank(level, th);
                list.Add(new Signal($"battery/{b.Key}", b.IsCharging ? "charging" : rank.ToString(), rank,
                    new Notice(Loc.F("{0} com {1}%", b.Name, level), Loc.T("Bateria baixa · coloque para carregar"),
                        rank >= th.Count ? NotifyLevel.Critical : NotifyLevel.Attention, "open"),
                    BatteryGap));
            }
            if (c.Charged)
            {
                bool full = b.IsCharging && level >= 100;
                list.Add(new Signal($"battery/{b.Key}/full", full ? "full" : "no", full ? 1 : 0,
                    new Notice(Loc.F("{0} carregado", b.Name), Loc.T("Pode tirar do carregador.")), BatteryGap));
            }
        }
    }

    static void Agents(MainViewModel vm, AgentNotices c, DateTimeOffset now, List<Signal> list)
    {
        var group = Loc.T("{0} sessões esperando você");
        foreach (var a in vm.Dev.Agents)
        {
            var key = $"agent/{a.Key}";
            if (!a.NeedsYou) { list.Add(new Signal(key, "working", 0, null, AgentGap)); continue; }
            var age = now.LocalDateTime - a.LastWrite;
            bool finished = a.State == AgentState.Finished;
            if (finished ? !c.Finished : !c.Question) continue;
            if (finished && age.TotalSeconds < Math.Max(0, c.FinishedDelaySeconds)) continue; // wait: you may be looking already
            bool stale = age > (finished ? OldFinish : OldQuestion);
            var title = finished ? Loc.F("{0} terminou", a.Tool)
                      : a.State == AgentState.Question ? Loc.F("{0} fez uma pergunta", a.Tool)
                      : Loc.F("{0} está pedindo permissão", a.Tool);
            list.Add(new Signal(key, $"{a.State}@{a.Stamp}", 1,
                stale ? null : new Notice(title, a.Title, finished ? NotifyLevel.Info : NotifyLevel.Attention, "agent|" + a.Key, group),
                AgentGap, OncePerState: true));
        }
    }

    static void Agenda(MainViewModel vm, AgendaNotices c, DateTimeOffset now, List<Signal> list)
    {
        foreach (var e in vm.Agenda.Items)
        {
            var key = $"agenda/{e.Uid}@{e.Start.ToUnixTimeSeconds()}";
            var until = e.Start - now;
            if (c.MinutesBefore > 0)
            {
                bool soon = until > TimeSpan.Zero && until.TotalMinutes <= c.MinutesBefore;
                list.Add(new Signal(key, soon ? "soon" : "later", soon ? 1 : 0,
                    new Notice(Loc.F("{0} em {1} min", e.Title, Math.Max(1, (int)Math.Ceiling(until.TotalMinutes))),
                        $"{e.CalendarName} · {e.TimeText}" + (e.HasConflict ? "\n" + e.ConflictText : ""),
                        NotifyLevel.Attention, "open"),
                    TimeSpan.Zero, OncePerState: true));
            }
            if (c.Conflicts && until > TimeSpan.Zero)
                list.Add(new Signal(key + "/conflict", e.HasConflict ? "conflict" : "ok", e.HasConflict ? 1 : 0,
                    new Notice(Loc.F("Conflito de agenda: {0}", e.Title), e.ConflictText, NotifyLevel.Attention, "open"),
                    TimeSpan.Zero, OncePerState: true));
        }
    }
}
