using System.IO;
using TokenGauge.Notify;

namespace Orbit.Tests;

/// <summary>The notice engine: transitions only, no repeats after a restart, grouping, silence.</summary>
public static class NotifyTests
{
    sealed class Sink : INotificationSink
    {
        public readonly List<Notice> Shown = new();
        public void Show(Notice n) => Shown.Add(n);
    }

    public static void Run()
    {
        Console.WriteLine("Avisos");
        var dir = Path.Combine(Path.GetTempPath(), "orbit-notify-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "notify-state.json");
        var t = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.FromHours(-3));
        var sink = new Sink();
        var n = new Notifier(file, sink, () => t);
        var gap = TimeSpan.FromMinutes(30);
        Signal Bat(int rank, string? state = null) =>
            new("battery/watch", state ?? rank.ToString(), rank, new Notice($"Watch {rank}", "", NotifyLevel.Attention), gap);

        // first run ever: only records, even what is already bad
        n.Process(new[] { Bat(1) });
        Check.Eq(sink.Shown.Count, 0, "primeira execução só registra");

        n.Process(new[] { Bat(0) });
        t += TimeSpan.FromMinutes(5);
        n.Process(new[] { Bat(1) });
        Check.Eq(sink.Shown.Count, 1, "cruzou 30%: avisa");
        n.Process(new[] { Bat(1) });
        Check.Eq(sink.Shown.Count, 1, "continua em 30%: não repete");
        t += TimeSpan.FromMinutes(5);
        n.Process(new[] { Bat(2) });
        Check.Eq(sink.Shown.Count, 2, "piorou para 15% dentro do intervalo: avisa assim mesmo");

        // restart: same file, same state → nothing
        var n2 = new Notifier(file, sink, () => t);
        n2.Process(new[] { Bat(2) });
        Check.Eq(sink.Shown.Count, 2, "reiniciar não repete");

        n2.Process(new[] { Bat(0, "charging") });
        t += TimeSpan.FromMinutes(10);
        n2.Process(new[] { Bat(1) });
        Check.Eq(sink.Shown.Count, 2, "voltou a 30% logo depois: segura pelo intervalo mínimo");
        n2.Process(new[] { Bat(0, "charging") });
        t += TimeSpan.FromMinutes(40);
        n2.Process(new[] { Bat(1) });
        Check.Eq(sink.Shown.Count, 3, "voltou a 30% depois do intervalo: avisa de novo");

        // grouping: two agents at once → one notice "2 sessões…"
        sink.Shown.Clear();
        var g = "{0} sessões esperando você";
        n2.Process(new[]
        {
            new Signal("agent/a", "Question@1", 1, new Notice("Claude fez uma pergunta", "A", NotifyLevel.Attention, "agent|a", g), TimeSpan.FromMinutes(1), true),
            new Signal("agent/b", "Finished@1", 1, new Notice("Codex terminou", "B", NotifyLevel.Info, "agent|b", g), TimeSpan.FromMinutes(1), true),
        });
        Check.Eq(sink.Shown.Count, 1, "dois agentes juntos viram um aviso");
        Check.Eq(sink.Shown.FirstOrDefault()?.Title, "2 sessões esperando você", "título do grupo");
        // a new turn of the same agent fires again
        t += TimeSpan.FromMinutes(3);
        n2.Process(new[] { new Signal("agent/a", "Question@2", 1, new Notice("Claude fez uma pergunta", "A", NotifyLevel.Attention, "agent|a", g), TimeSpan.FromMinutes(1), true) });
        Check.Eq(sink.Shown.Count, 2, "nova pergunta do mesmo agente: avisa");
        Check.Eq(sink.Shown[^1].Activation, "agent|a", "um só aviso leva direto ao agente");

        // once per state: a forecast that flickers in the same window fires once
        sink.Shown.Clear();
        Signal Fc(int r, string reset) => new("limit/Claude/5h/forecast", $"{r}@{reset}", r, new Notice("Claude vai acabar", ""), TimeSpan.Zero, true);
        n2.Process(new[] { Fc(1, "r1") });
        n2.Process(new[] { Fc(0, "r1") });
        t += TimeSpan.FromHours(2);
        n2.Process(new[] { Fc(1, "r1") });
        Check.Eq(sink.Shown.Count, 1, "previsão oscilando na mesma janela: um aviso só");
        n2.Process(new[] { Fc(0, "r2") });
        n2.Process(new[] { Fc(1, "r2") });
        Check.Eq(sink.Shown.Count, 2, "janela nova: pode avisar de novo");

        // recovery: renewed after being low
        sink.Shown.Clear();
        var renewed = new Notice("Claude renovou", "");
        n2.Process(new[] { new Signal("limit/Claude/5h", "1@r1", 1, new Notice("Claude 18%", ""), gap, true, renewed) });
        n2.Process(new[] { new Signal("limit/Claude/5h", "0@r2", 0, new Notice("Claude 18%", ""), gap, true, renewed) });
        Check.Eq(sink.Shown.Select(x => x.Title).LastOrDefault(), "Claude renovou", "renovou depois de baixo: avisa");

        // silenced: recorded, never shown later
        sink.Shown.Clear();
        var r1 = n2.Process(new[] { new Signal("agenda/x", "soon", 1, new Notice("Daily em 5 min", ""), TimeSpan.Zero, true) }, silenced: true);
        Check.Eq(r1.Count + sink.Shown.Count, 0, "silêncio: nada aparece");
        n2.Process(new[] { new Signal("agenda/x", "soon", 1, new Notice("Daily em 5 min", ""), TimeSpan.Zero, true) });
        Check.Eq(sink.Shown.Count, 0, "fim do silêncio: não dispara o que passou");

        // quiet hours and thresholds
        Check.That(Quiet.InHours("22:00", "07:00", new TimeSpan(23, 0, 0)), "23h está no silêncio 22–07");
        Check.That(Quiet.InHours("22:00", "07:00", new TimeSpan(6, 59, 0)), "6h59 está no silêncio");
        Check.That(!Quiet.InHours("22:00", "07:00", new TimeSpan(7, 0, 0)), "7h já não está");
        Check.That(!Quiet.InHours("", "", new TimeSpan(3, 0, 0)), "sem horário: nunca silencia");
        Check.That(Quiet.InHours("13:00", "14:00", new TimeSpan(13, 30, 0)), "silêncio no mesmo dia");
        Check.Eq(NoticeRules.Rank(19, new double[] { 20, 5 }), 1, "19% com limiares 20/5");
        Check.Eq(NoticeRules.Rank(5, new double[] { 5, 20 }), 2, "5%: os dois limiares");
        Check.Eq(NoticeRules.Rank(21, new double[] { 20, 5 }), 0, "21%: nenhum");

        try { Directory.Delete(dir, true); } catch { }
    }
}
