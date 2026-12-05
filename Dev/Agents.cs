using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace TokenGauge.Dev;

public enum AgentState
{
    Working,
    /// <summary>Finished its turn and is waiting for your next message.</summary>
    Finished,
    /// <summary>Asked you a question / plan approval.</summary>
    Question,
    /// <summary>Stopped mid-turn on a tool: most likely waiting for permission.</summary>
    Permission,
}

public sealed class AgentSession
{
    public string Key { get; init; } = "";          // transcript path
    public string Tool { get; init; } = "";         // "Claude" | "Codex"
    public string Title { get; init; } = "";
    public string? Folder { get; init; }
    public AgentState State { get; init; }
    public DateTime LastWrite { get; init; }         // UTC
    /// <summary>Identifies the last turn event (message uuid / event time). A dismissal holds until this changes,
    /// so bookkeeping writes to the file (titles, snapshots) don't bring the notice back.</summary>
    public string Stamp { get; init; } = "";
    /// <summary>Where it runs: "claude-desktop", "cli", "claude-vscode"… for Claude; "codex-app" or "codex-cli" for Codex.</summary>
    public string Source { get; init; } = "";
    /// <summary>When the last turn event happened (UTC); later bookkeeping writes don't move it.</summary>
    public DateTime TurnAt { get; init; }
    public bool NeedsYou => State != AgentState.Working;
}

/// <summary>
/// Reads Claude Code and Codex session files (read-only) to tell which sessions are waiting for you.
/// Claude: ~/.claude/projects/*/*.jsonl. Codex: ~/.codex/sessions/**/rollout-*.jsonl.
/// No configuration of either tool is changed.
/// </summary>
public sealed class AgentScanner
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string ClaudeDir = Path.Combine(Home, ".claude", "projects");
    static readonly string CodexDir = Path.Combine(Home, ".codex", "sessions");
    static readonly string CodexIndex = Path.Combine(Home, ".codex", "session_index.jsonl");
    static readonly HashSet<string> ClaudeInteractive = new(StringComparer.OrdinalIgnoreCase) { "claude-desktop", "cli", "claude-vscode", "vscode", "jetbrains" };
    static readonly TimeSpan PermissionAfter = TimeSpan.FromSeconds(40);
    static readonly TimeSpan CodexStalledAfter = TimeSpan.FromSeconds(90);
    static readonly int[] TailSizes = { 384 * 1024, 4 * 1024 * 1024, 24 * 1024 * 1024 };

    readonly Dictionary<string, (DateTime Write, long Len, AgentSession? Result)> _cache = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, string>? _codexTitles;
    DateTime _codexIndexWrite;

    public bool Claude { get; set; } = true;
    public bool Codex { get; set; } = true;
    /// <summary>How long a finished session keeps asking for you.</summary>
    public TimeSpan FinishedWindow { get; set; } = TimeSpan.FromHours(3);
    /// <summary>Questions/permissions stay up longer.</summary>
    public TimeSpan PendingWindow { get; set; } = TimeSpan.FromHours(12);

    public List<AgentSession> Scan()
    {
        var now = DateTime.UtcNow;
        var result = new List<AgentSession>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var horizon = now - (PendingWindow > FinishedWindow ? PendingWindow : FinishedWindow);

        if (Claude && Directory.Exists(ClaudeDir))
        {
            foreach (var dir in SafeDirs(ClaudeDir))
                foreach (var f in SafeFiles(dir, "*.jsonl"))
                    Consider(f, horizon, now, ParseClaude, result, seen);
        }
        if (Codex && Directory.Exists(CodexDir))
        {
            // Only the day folders that can hold recent files: sessions/YYYY/MM/DD.
            for (var d = now.ToLocalTime().Date; d >= horizon.ToLocalTime().Date.AddDays(-1); d = d.AddDays(-1))
            {
                var dayDir = Path.Combine(CodexDir, d.ToString("yyyy"), d.ToString("MM"), d.ToString("dd"));
                if (!Directory.Exists(dayDir)) continue;
                foreach (var f in SafeFiles(dayDir, "rollout-*.jsonl"))
                    Consider(f, horizon, now, ParseCodex, result, seen);
            }
        }

        foreach (var k in _cache.Keys.Where(k => !seen.Contains(k)).ToList()) _cache.Remove(k);
        return result
            .Where(s => s.State switch
            {
                AgentState.Working => now - s.LastWrite < TimeSpan.FromMinutes(15),
                AgentState.Finished => now - s.LastWrite < FinishedWindow,
                _ => now - s.LastWrite < PendingWindow,
            })
            .OrderByDescending(s => s.NeedsYou).ThenByDescending(s => s.LastWrite)
            .ToList();
    }

    void Consider(FileInfo f, DateTime horizon, DateTime now, Func<FileInfo, DateTime, AgentSession?> parse,
        List<AgentSession> result, HashSet<string> seen)
    {
        if (f.LastWriteTimeUtc < horizon) return;
        seen.Add(f.FullName);
        AgentSession? s;
        // Time-based states (permission/stalled) depend on "now", so re-parse while the file is quiet but young.
        if (_cache.TryGetValue(f.FullName, out var c) && c.Write == f.LastWriteTimeUtc && c.Len == f.Length &&
            now - f.LastWriteTimeUtc > TimeSpan.FromMinutes(3))
            s = c.Result;
        else
        {
            try { s = parse(f, now); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            _cache[f.FullName] = (f.LastWriteTimeUtc, f.Length, s);
        }
        if (s != null) result.Add(s);
    }

    // ── Claude Code ──

    AgentSession? ParseClaude(FileInfo f, DateTime now)
    {
        foreach (var size in TailSizes)
        {
            var r = ParseClaude(f, now, size, out bool foundMessage);
            if (foundMessage || f.Length <= size) return r;
        }
        return null;
    }

    AgentSession? ParseClaude(FileInfo f, DateTime now, int tailBytes, out bool foundMessage)
    {
        foundMessage = false;
        string? title = null, cwd = null, entry = null;
        JsonElement? last = null;
        JsonDocument? lastDoc = null;
        try
        {
            foreach (var line in TailLines(f.FullName, tailBytes))
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); } catch (JsonException) { continue; }
                var r = doc.RootElement;
                var type = Str(r, "type");
                if (type == "custom-title") title = Str(r, "customTitle") ?? title;
                if (Str(r, "entrypoint") is { } ep) entry = ep;
                if (Str(r, "cwd") is { } cw) cwd = cw;
                bool sidechain = r.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True;
                if (!sidechain && type is "assistant" or "user" or "system")
                {
                    // skip bookkeeping system lines except the end-of-turn marker
                    if (type == "system" && Str(r, "subtype") != "stop_hook_summary") { doc.Dispose(); continue; }
                    lastDoc?.Dispose();
                    lastDoc = doc;
                    last = r;
                    continue;
                }
                doc.Dispose();
            }
            if (last is not { } m) return null;
            foundMessage = true;
            if (entry == null || !ClaudeInteractive.Contains(entry)) return null; // SDK / automation runs

            var state = AgentState.Working;
            var type2 = Str(m, "type");
            if (type2 == "system") state = AgentState.Finished;
            else if (type2 == "assistant" && m.TryGetProperty("message", out var msg))
            {
                var stop = Str(msg, "stop_reason");
                var tools = new List<string>();
                if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    foreach (var part in content.EnumerateArray())
                        if (Str(part, "type") == "tool_use") tools.Add(Str(part, "name") ?? "");
                if (tools.Count == 0 && stop is "end_turn" or "stop_sequence") state = AgentState.Finished;
                else if (tools.Any(t => t is "AskUserQuestion" or "ExitPlanMode")) state = AgentState.Question;
                else if (tools.Count > 0 && now - f.LastWriteTimeUtc > PermissionAfter) state = AgentState.Permission;
            }
            return new AgentSession
            {
                Key = f.FullName,
                Tool = "Claude",
                Title = Clean(title) ?? FolderName(cwd) ?? "Sessão",
                Folder = cwd,
                State = state,
                LastWrite = f.LastWriteTimeUtc,
                Stamp = Str(m, "uuid") ?? Str(m, "timestamp") ?? f.LastWriteTimeUtc.Ticks.ToString(),
                Source = entry,
                TurnAt = Utc(Str(m, "timestamp")) ?? f.LastWriteTimeUtc,
            };
        }
        finally
        {
            lastDoc?.Dispose();
        }
    }

    // ── Codex ──

    AgentSession? ParseCodex(FileInfo f, DateTime now)
    {
        // First line: session_meta. Only main threads from the Codex app / CLI (no sub-agents, no `codex exec`).
        string? cwd = null, originator = null, source = null;
        using (var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8))
        {
            var first = sr.ReadLine();
            if (first == null) return null;
            try
            {
                using var meta = JsonDocument.Parse(first);
                if (!meta.RootElement.TryGetProperty("payload", out var p)) return null;
                if (p.TryGetProperty("source", out var src) && src.ValueKind != JsonValueKind.String) return null; // sub-agent
                source = src.ValueKind == JsonValueKind.String ? src.GetString() : null;
                if (source is "exec" or "mcp") return null;
                originator = Str(p, "originator");
                if (originator is { } o && !o.StartsWith("Codex", StringComparison.OrdinalIgnoreCase) && o != "codex_cli_rs") return null;
                cwd = Str(p, "cwd");
            }
            catch (JsonException) { return null; }
        }

        string? lastEvent = null, lastStamp = null;
        foreach (var line in TailLines(f.FullName, TailSizes[0]))
        {
            if (!line.Contains("\"event_msg\"")) continue;
            if (!(line.Contains("task_complete") || line.Contains("task_started") || line.Contains("turn_aborted"))) continue;
            try
            {
                using var d = JsonDocument.Parse(line);
                if (d.RootElement.TryGetProperty("payload", out var p) && Str(p, "type") is { } t &&
                    t is "task_complete" or "task_started" or "turn_aborted")
                {
                    lastEvent = t;
                    lastStamp = Str(d.RootElement, "timestamp");
                }
            }
            catch (JsonException) { }
        }
        if (lastEvent == null) return null;

        var state = lastEvent switch
        {
            "task_started" => now - f.LastWriteTimeUtc > CodexStalledAfter ? AgentState.Permission : AgentState.Working,
            _ => AgentState.Finished,
        };

        var id = CodexId(f.Name);
        string? title = null;
        if (id != null) CodexTitles().TryGetValue(id, out title);
        return new AgentSession
        {
            Key = f.FullName,
            Tool = "Codex",
            Title = Clean(title) ?? FolderName(cwd) ?? "Sessão",
            Folder = cwd,
            State = state,
            LastWrite = f.LastWriteTimeUtc,
            Stamp = (lastStamp ?? f.LastWriteTimeUtc.Ticks.ToString()) + "|" + lastEvent,
            Source = originator == "codex_cli_rs" || source == "cli" ? "codex-cli" : "codex-app",
            TurnAt = Utc(lastStamp) ?? f.LastWriteTimeUtc,
        };
    }

    /// <summary>rollout-2026-12-01T20-04-17-01a233da-0b1d-7993-ad2b-06eedb5b816f.jsonl → the uuid at the end.</summary>
    static string? CodexId(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return name.Length >= 36 ? name[^36..] : null;
    }

    Dictionary<string, string> CodexTitles()
    {
        try
        {
            var w = File.Exists(CodexIndex) ? File.GetLastWriteTimeUtc(CodexIndex) : DateTime.MinValue;
            if (_codexTitles != null && w == _codexIndexWrite) return _codexTitles;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(CodexIndex))
            {
                using var fs = new FileStream(CodexIndex, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                while (sr.ReadLine() is { } line)
                {
                    try
                    {
                        using var d = JsonDocument.Parse(line);
                        if (Str(d.RootElement, "id") is { } id && Str(d.RootElement, "thread_name") is { } n) map[id] = n;
                    }
                    catch (JsonException) { }
                }
            }
            _codexTitles = map;
            _codexIndexWrite = w;
        }
        catch (IOException) { _codexTitles ??= new(); }
        return _codexTitles!;
    }

    // ── helpers ──

    /// <summary>Complete lines from the last part of a (possibly huge, still being written) file.</summary>
    static IEnumerable<string> TailLines(string path, int tailBytes)
    {
        byte[] buf;
        bool fromStart;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            long start = Math.Max(0, fs.Length - tailBytes);
            fromStart = start == 0;
            fs.Seek(start, SeekOrigin.Begin);
            buf = new byte[fs.Length - start];
            int read = 0;
            while (read < buf.Length)
            {
                int n = fs.Read(buf, read, buf.Length - read);
                if (n == 0) break;
                read += n;
            }
            if (read < buf.Length) Array.Resize(ref buf, read);
        }
        var text = Encoding.UTF8.GetString(buf);
        var lines = text.Split('\n');
        int from = fromStart ? 0 : 1;                   // first piece may be a partial line
        int to = text.EndsWith('\n') ? lines.Length : lines.Length - 1; // last piece may be half-written
        for (int i = from; i < to; i++)
        {
            var l = lines[i].TrimEnd('\r');
            if (l.Length > 1 && l[0] == '{') yield return l;
        }
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static DateTime? Utc(string? iso) =>
        DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().Replace('\n', ' ');
        return s.Length > 80 ? s[..80] + "…" : s;
    }

    static string? FolderName(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : Path.GetFileName(path.TrimEnd('\\', '/'));

    static IEnumerable<DirectoryInfo> SafeDirs(string dir)
    {
        try { return new DirectoryInfo(dir).EnumerateDirectories(); }
        catch (Exception) { return Array.Empty<DirectoryInfo>(); }
    }

    static IEnumerable<FileInfo> SafeFiles(DirectoryInfo dir, string pattern)
    {
        try { return dir.EnumerateFiles(pattern).ToList(); }
        catch (Exception) { return Array.Empty<FileInfo>(); }
    }

    static IEnumerable<FileInfo> SafeFiles(string dir, string pattern) => SafeFiles(new DirectoryInfo(dir), pattern);
}
