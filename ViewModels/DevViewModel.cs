using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using TokenGauge.Config;
using TokenGauge.Dev;

namespace TokenGauge.ViewModels;

public sealed class WorktreeItemViewModel : Observable
{
    public string Path { get; init; } = "";
    public string Repo { get; init; } = "";
    public string? Branch { get; init; }
    public string Head { get; init; } = "";
    public bool HasUpstream { get; init; }
    public bool Missing { get; init; }

    PullRequestInfo? _pr;
    /// <summary>The branch's pull request, when the service's CLI found one.</summary>
    public PullRequestInfo? Pr
    {
        get => _pr;
        set
        {
            if (!Set(ref _pr, value)) return;
            foreach (var n in new[] { nameof(HasPr), nameof(PrText), nameof(PrBrush), nameof(PrRunning), nameof(PrTooltip), nameof(PrUrl) }) Raise(n);
        }
    }
    public bool HasPr => _pr is { State: not PrState.Closed };
    public string PrText => _pr == null ? "" : $"#{_pr.Number}";
    public string PrUrl => _pr?.Url ?? "";
    /// <summary>CI running: the dot circles, like an agent working.</summary>
    public bool PrRunning => _pr is { Ci: CiState.Pending, State: PrState.Open or PrState.Draft };

    /// <summary>Draft gray, open white, approved green, changes asked amber, CI failing red.</summary>
    public Brush PrBrush => _pr switch
    {
        null => Palette.FgFaint,
        { State: PrState.Merged or PrState.Closed } => Palette.FgFaint,
        { Ci: CiState.Failed } => Palette.Danger,
        { Review: ReviewState.ChangesRequested } => Palette.Accent,
        { State: PrState.Draft } => Palette.FgFaint,
        { Review: ReviewState.Approved } => Palette.Codex,
        _ => Palette.Fg,
    };

    public string PrTooltip
    {
        get
        {
            if (_pr is not { } p) return "";
            var parts = new List<string> { Loc.F("PR {0}", p.Number) };
            parts.Add(p.State switch
            {
                PrState.Draft => Loc.T("rascunho"),
                PrState.Merged => Loc.T("mesclado"),
                PrState.Closed => Loc.T("fechado"),
                _ => p.Review switch
                {
                    ReviewState.Approved => Loc.T("aprovado"),
                    ReviewState.ChangesRequested => Loc.T("mudanças pedidas"),
                    ReviewState.Required => Loc.T("esperando revisão"),
                    _ => Loc.T("aberto"),
                },
            });
            if (p.ChecksTotal > 0)
                parts.Add(p.Ci switch
                {
                    CiState.Failed => Loc.F("verificações falharam ({0} de {1} ok)", p.ChecksPassed, p.ChecksTotal),
                    CiState.Pending => Loc.F("verificações rodando ({0} de {1} ok)", p.ChecksPassed, p.ChecksTotal),
                    _ => Loc.F("{0} de {1} verificações", p.ChecksPassed, p.ChecksTotal),
                });
            return string.Join(" · ", parts) + "\n" + Loc.T("Clique no número para abrir o PR.");
        }
    }

    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Ticket { get; init; } = "";
    public string Title { get; init; } = "";
    public string StatusText { get; init; } = "";
    public string Tooltip { get; init; } = "";
    public bool HasChanges { get; init; }
    public bool HasKind => Kind.Length > 0;
    public string KindSep => Kind.Length > 0 ? " " : "";
    /// <summary>"hotfix · Integrações Bancos" (or the problem, when there is one).</summary>
    public string MetaText { get; init; } = "";
    public bool HasProblem { get; init; }
    /// <summary>Changes (and commits ahead/behind) only when there are any: "6", "6 ↑2", "↑1".</summary>
    public string ChangesText { get; init; } = "";
    /// <summary>No branch and nothing changed: folded into "+N sem branch".</summary>
    public bool IsQuiet { get; init; }
}

public sealed class AgentItemViewModel
{
    public string Key { get; init; } = "";
    public string Stamp { get; init; } = "";
    public DateTime LastWrite { get; init; }
    public string Tool { get; init; } = "";
    public string Title { get; init; } = "";
    public string StateText { get; init; } = "";
    /// <summary>"Claude · terminou"</summary>
    public string MetaText { get; init; } = "";
    /// <summary>"há 9 min" (empty while it's working)</summary>
    public string AgoText { get; init; } = "";
    public Brush StateAccent { get; init; } = Brushes.Gray;
    public bool NeedsYou { get; init; }
    public bool IsWorking => !NeedsYou;
    public TokenGauge.Dev.AgentState State { get; init; }
    public string Tooltip { get; init; } = "";
    /// <summary>Where it runs and in which folder, to take you there on click.</summary>
    public string Source { get; init; } = "";
    public string? Folder { get; init; }
}

/// <summary>Git worktrees of the configured repositories + Claude/Codex sessions waiting for you.</summary>
public sealed class DevViewModel : Observable
{
    const int MaxAgents = 4;

    // key = session file, value = the turn stamp that was dismissed
    static string SeenPath => System.IO.Path.Combine(AppConfig.Dir, "agents-dismissed.json");

    readonly AgentScanner _scanner = new();
    Dictionary<string, string> _seen = LoadSeen();
    List<AgentSession> _allSessions = new();
    bool _demo;
    List<string> _repos = new();
    bool _agentsOn = true;
    bool _scanning, _gitBusy;
    DateTime _lastGit = DateTime.MinValue;
    List<AgentSession> _lastSessions = new();

    public ObservableCollection<WorktreeItemViewModel> Worktrees { get; } = new();
    public ObservableCollection<AgentItemViewModel> Agents { get; } = new();

    /// <summary>Notices for pull requests: CI failed (once per commit), approved (once).</summary>
    public IEnumerable<TokenGauge.Notify.Signal> PrSignals(TokenGauge.Config.PrNotices c)
    {
        foreach (var w in _allWorktrees)
        {
            if (w.Pr is not { State: PrState.Open or PrState.Draft } p) continue;
            var key = $"pr/{(p.Url.Length > 0 ? p.Url : w.Path + "|" + p.Number)}";
            var what = $"{w.Name} · {w.Title}";
            var open = p.Url.Length > 0 ? "url|" + p.Url : "open";
            if (c.CiFailed)
                yield return new TokenGauge.Notify.Signal(key + "/ci", $"{p.Ci}@{w.Head}", p.Ci == CiState.Failed ? 1 : 0,
                    new TokenGauge.Notify.Notice(Loc.F("Verificações falharam no PR {0}", p.Number), what, TokenGauge.Notify.NotifyLevel.Attention, open),
                    TimeSpan.FromMinutes(30), OncePerState: true);
            if (c.Approved)
                yield return new TokenGauge.Notify.Signal(key + "/approved", p.Review == ReviewState.Approved ? "approved" : "no",
                    p.Review == ReviewState.Approved ? 1 : 0,
                    new TokenGauge.Notify.Notice(Loc.F("PR {0} aprovado", p.Number), what, TokenGauge.Notify.NotifyLevel.Info, open),
                    TimeSpan.Zero, OncePerState: true);
        }
    }

    // ── pull requests: through gh / az / glab, at most once a minute ──
    readonly Dictionary<string, PullRequestInfo?> _prs = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string?> _remotes = new(StringComparer.OrdinalIgnoreCase);
    DateTime _lastPr = DateTime.MinValue;
    bool _prBusy;

    static string PrKey(WorktreeItemViewModel w) => $"{w.Repo}|{w.Branch}";

    async Task RefreshPrsAsync(TimeSpan maxAge)
    {
        if (_demo || _prBusy || DateTime.Now - _lastPr < maxAge) return;
        var candidates = _allWorktrees.Where(w => w.Branch != null && !w.Missing && w.Repo.Length > 0).ToList();
        if (candidates.Count == 0) return;
        _prBusy = true;
        _lastPr = DateTime.Now;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            foreach (var repo in candidates.Select(w => w.Repo).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!_remotes.ContainsKey(repo)) _remotes[repo] = await Task.Run(() => Dev.Worktrees.RemoteUrlAsync(repo, cts.Token));
            using var gate = new SemaphoreSlim(3);
            var results = await Task.WhenAll(candidates.Select(async w =>
            {
                // a branch nobody pushed has no PR: skip the call
                if (!w.HasUpstream) return (w, (PullRequestInfo?)null);
                await gate.WaitAsync(cts.Token);
                try { return (w, await Task.Run(() => PullRequests.FindAsync(_remotes[w.Repo], w.Path, w.Branch!, cts.Token))); }
                finally { gate.Release(); }
            }));
            foreach (var (w, pr) in results)
            {
                _prs[PrKey(w)] = pr;
                // the list may have been rebuilt meanwhile: update whichever item shows this branch now
                foreach (var cur in _allWorktrees.Where(x => PrKey(x) == PrKey(w))) cur.Pr = pr;
            }
        }
        catch (Exception) { /* no PR information this time */ }
        finally { _prBusy = false; }
    }

    bool _isConnected;
    public bool IsConnected { get => _isConnected; private set => Set(ref _isConnected, value); }

    string _repoTitle = "Worktrees";
    public string RepoTitle { get => _repoTitle; private set => Set(ref _repoTitle, value); }

    string? _gitError;
    public string? GitError
    {
        get => _gitError;
        private set { if (Set(ref _gitError, value)) Raise(nameof(HasGitError)); }
    }
    public bool HasGitError => !string.IsNullOrEmpty(_gitError);

    public bool HasWorktrees => Worktrees.Count > 0;
    public bool HasAgents => Agents.Count > 0;

    string _moreAgentsText = "";
    public string MoreAgentsText { get => _moreAgentsText; private set { if (Set(ref _moreAgentsText, value)) Raise(nameof(HasMoreAgents)); } }
    public bool HasMoreAgents => _moreAgentsText.Length > 0;

    // ── collapsed tile ──
    int _waitingCount;
    public int WaitingCount
    {
        get => _waitingCount;
        private set
        {
            if (!Set(ref _waitingCount, value)) return;
            Raise(nameof(IsWaiting));
            Raise(nameof(TileLabel));
            Raise(nameof(TileAccent));
            Raise(nameof(BadgeText));
            Raise(nameof(ActivityBrush));
        }
    }
    public bool IsWaiting => _waitingCount > 0;
    public string BadgeText => _waitingCount > 9 ? "9+" : _waitingCount.ToString();
    public Brush TileAccent => _waitingCount > 0 ? Palette.Accent : Palette.FgDim;

    /// <summary>The header glyph's circling dot: Accent while something waits for you, dim while agents work, none otherwise.</summary>
    public Brush? ActivityBrush => _waitingCount > 0 ? Palette.Accent : _workingCount > 0 ? Palette.FgDim : null;

    int _workingCount;
    public int WorkingCount
    {
        get => _workingCount;
        private set { if (Set(ref _workingCount, value)) { Raise(nameof(TileLabel)); Raise(nameof(ActivityBrush)); } }
    }

    // ── worktrees with no branch and no changes fold into one line ──
    readonly List<WorktreeItemViewModel> _allWorktrees = new();
    bool _showQuiet;
    int _quietCount;
    public bool HasQuiet => _quietCount > 0;
    public string QuietText => _showQuiet ? Loc.T("esconder sem branch") : Loc.F("+{0} sem branch", _quietCount);

    public void ToggleQuiet()
    {
        _showQuiet = !_showQuiet;
        ShowWorktrees();
    }

    void SetWorktrees(IEnumerable<WorktreeItemViewModel> items)
    {
        _allWorktrees.Clear();
        _allWorktrees.AddRange(items);
        foreach (var w in _allWorktrees)
            if (w.Branch != null && _prs.TryGetValue(PrKey(w), out var pr)) w.Pr = pr;
        ShowWorktrees();
    }

    void ShowWorktrees()
    {
        Worktrees.Clear();
        foreach (var w in _allWorktrees.Where(w => !w.IsQuiet)) Worktrees.Add(w);
        _quietCount = _allWorktrees.Count(w => w.IsQuiet);
        if (_showQuiet) foreach (var w in _allWorktrees.Where(w => w.IsQuiet)) Worktrees.Add(w);
        Raise(nameof(HasQuiet));
        Raise(nameof(QuietText));
        Raise(nameof(HasWorktrees));
    }

    // the count is on the badge already
    public string TileLabel => _waitingCount > 0 ? "esperando"
        : _workingCount > 0 ? Loc.T("trabalhando")
        : _allWorktrees.Count > 0 ? $"{_allWorktrees.Count} worktrees" : "Dev";

    string _tooltip = "Dev";
    public string Tooltip { get => _tooltip; private set => Set(ref _tooltip, value); }

    /// <summary>Raised when a session newly starts waiting (for a tray notification).</summary>
    public event Action<AgentItemViewModel>? StartedWaiting;

    public void Configure(DevConfig cfg)
    {
        _repos = cfg.Repos.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToList();
        _agentsOn = cfg.Agents;
        _scanner.FinishedWindow = TimeSpan.FromHours(Math.Clamp(cfg.FinishedHours, 0.1, 48));
        _lastGit = DateTime.MinValue;
        RepoTitle = _repos.Count == 1 ? System.IO.Path.GetFileName(_repos[0].TrimEnd('\\', '/')) : "Worktrees";
        if (_repos.Count == 0) SetWorktrees(Array.Empty<WorktreeItemViewModel>());
        if (!_agentsOn) { Agents.Clear(); _lastSessions.Clear(); WaitingCount = 0; WorkingCount = 0; Raise(nameof(HasAgents)); }
        IsConnected = _repos.Count > 0 || _agentsOn;
        UpdateTooltip();
    }

    // ── agents ──

    public async Task ScanAgentsAsync()
    {
        if (!_agentsOn || _scanning) return;
        _scanning = true;
        try
        {
            var sessions = await Task.Run(_scanner.Scan);
            ApplyAgents(sessions);
        }
        catch (Exception ex) { App.LogError(ex); }
        finally { _scanning = false; }
    }

    void ApplyAgents(List<AgentSession> sessions)
    {
        var now = DateTime.UtcNow;
        _allSessions = sessions;
        // Forget dismissals once that session has a new turn (or is gone). Bookkeeping writes don't count.
        bool changed = false;
        foreach (var k in _seen.Keys.ToList())
            if (!sessions.Any(s => s.Key == k && s.Stamp == _seen[k])) { _seen.Remove(k); changed = true; }
        if (changed) SaveSeen();

        var visible = sessions.Where(s => !(_seen.TryGetValue(s.Key, out var st) && st == s.Stamp)).ToList();
        var before = _lastSessions.Where(s => s.NeedsYou).Select(s => s.Key + "|" + s.Stamp).ToHashSet();
        bool firstScan = _lastSessions.Count == 0 && Agents.Count == 0;
        _lastSessions = visible;

        var items = visible.Select(s => ToItem(s, now)).ToList();
        Agents.Clear();
        foreach (var i in items.Take(MaxAgents)) Agents.Add(i);
        MoreAgentsText = items.Count > MaxAgents ? $"e mais {items.Count - MaxAgents}" : "";
        WaitingCount = items.Count(i => i.NeedsYou);
        WorkingCount = items.Count(i => !i.NeedsYou);
        Raise(nameof(HasAgents));
        Raise(nameof(TileLabel));
        UpdateTooltip();

        if (!firstScan)
            foreach (var (s, i) in visible.Zip(items))
                if (s.NeedsYou && !before.Contains(s.Key + "|" + s.Stamp) && now - s.LastWrite < TimeSpan.FromMinutes(2))
                    StartedWaiting?.Invoke(i);
    }

    static AgentItemViewModel ToItem(AgentSession s, DateTime now)
    {
        var ago = Ago(now - s.LastWrite);
        var label = s.State switch
        {
            AgentState.Finished => Loc.T("terminou"),
            AgentState.Question => Loc.T("fez uma pergunta"),
            AgentState.Permission => Loc.T(s.Tool == "Codex" ? "parado, talvez pedindo aprovação" : "pedindo permissão"),
            _ => Loc.T("trabalhando…"),
        };
        var state = s.NeedsYou ? $"{label} · {ago}" : label;
        return new AgentItemViewModel
        {
            Key = s.Key,
            Stamp = s.Stamp,
            LastWrite = s.LastWrite,
            Tool = s.Tool,
            Title = s.Title,
            StateText = state,
            MetaText = $"{s.Tool} · {label}",
            AgoText = s.NeedsYou ? ago : "",
            StateAccent = s.NeedsYou ? Palette.Accent : Palette.FgFaint,
            NeedsYou = s.NeedsYou,
            State = s.State,
            Source = s.Source,
            Folder = s.Folder,
            Tooltip = $"{s.Tool} · {s.Title}" + (s.Folder != null ? $"\n{s.Folder}" : "") + "\n" + Loc.T("Clique para ir até a sessão · botão direito para mais opções") +
                      (s.NeedsYou ? (s.State == AgentState.Finished
                          ? "\nSome quando você abre o app dessa sessão, ou pela lixeira. Volta só com uma resposta nova."
                          : "\nSome quando você responder, ou pela lixeira.") : ""),
        };
    }

    // ── "you went to look" ──
    // Bringing the app a session runs in to the front means you saw that it finished: those notices go away.
    // Only sessions that had already finished when you switched in; a question or a permission stays until answered.

    static readonly Dictionary<string, string[]> SourcesByApp = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = new[] { "claude-desktop" },
        ["ChatGPT"] = new[] { "codex-app" },
        ["Codex"] = new[] { "codex-app" },
        ["WindowsTerminal"] = new[] { "cli", "codex-cli" },
        ["OpenConsole"] = new[] { "cli", "codex-cli" },
        ["pwsh"] = new[] { "cli", "codex-cli" },
        ["powershell"] = new[] { "cli", "codex-cli" },
        ["cmd"] = new[] { "cli", "codex-cli" },
        ["wezterm-gui"] = new[] { "cli", "codex-cli" },
        ["alacritty"] = new[] { "cli", "codex-cli" },
        ["Code"] = new[] { "claude-vscode", "vscode", "cli", "codex-cli" },
        ["Cursor"] = new[] { "claude-vscode", "vscode", "cli", "codex-cli" },
        ["idea64"] = new[] { "jetbrains", "cli", "codex-cli" },
        ["rider64"] = new[] { "jetbrains", "cli", "codex-cli" },
        ["pycharm64"] = new[] { "jetbrains", "cli", "codex-cli" },
        ["webstorm64"] = new[] { "jetbrains", "cli", "codex-cli" },
    };
    static readonly TimeSpan LookDwell = TimeSpan.FromSeconds(1.5); // a quick Alt+Tab past it doesn't count

    string? _frontApp;
    DateTime _frontSince;
    bool _frontHandled;

    /// <summary>Called about once a second with the process name of the window in front.</summary>
    public void NoteForeground(string? processName)
    {
        if (!_agentsOn || _demo) return;
        var now = DateTime.UtcNow;
        if (!string.Equals(processName, _frontApp, StringComparison.OrdinalIgnoreCase))
        {
            _frontApp = processName;
            _frontSince = now;
            _frontHandled = false;
            return;
        }
        if (_frontHandled || processName is null || now - _frontSince < LookDwell) return;
        _frontHandled = true;
        if (!SourcesByApp.TryGetValue(processName, out var sources)) return;

        bool any = false;
        foreach (var s in _allSessions)
            if (s.State == AgentState.Finished && s.TurnAt <= _frontSince && sources.Contains(s.Source) &&
                !(_seen.TryGetValue(s.Key, out var st) && st == s.Stamp))
            {
                _seen[s.Key] = s.Stamp;
                any = true;
            }
        if (!any) return;
        SaveSeen();
        ApplyAgents(_allSessions);
    }

    /// <summary>Hides a session until it has a new turn (a new reply or question).</summary>
    public void Dismiss(AgentItemViewModel item)
    {
        _seen[item.Key] = item.Stamp;
        SaveSeen();
        ApplyAgents(_allSessions);
    }

    /// <summary>Hides every session that is waiting for you.</summary>
    public void DismissAllWaiting()
    {
        foreach (var s in _allSessions.Where(s => s.NeedsYou)) _seen[s.Key] = s.Stamp;
        SaveSeen();
        ApplyAgents(_allSessions);
    }

    static string Ago(TimeSpan t) =>
        t.TotalMinutes < 1 ? Loc.T("agora") : t.TotalMinutes < 60 ? Loc.F("há {0} min", (int)t.TotalMinutes) : Loc.F("há {0}h", (int)t.TotalHours);

    static Dictionary<string, string> LoadSeen()
    {
        try
        {
            if (File.Exists(SeenPath) &&
                JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SeenPath)) is { } d)
                return new(d, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception) { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    void SaveSeen()
    {
        if (_demo) return;
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.WriteAllText(SeenPath, JsonSerializer.Serialize(_seen));
        }
        catch (Exception ex) { App.LogError(ex); }
    }

    // ── worktrees ──

    public async Task RefreshWorktreesAsync(TimeSpan maxAge)
    {
        if (_repos.Count == 0 || _gitBusy || DateTime.Now - _lastGit < maxAge) return;
        _gitBusy = true;
        _lastGit = DateTime.Now;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var all = new List<WorktreeInfo>();
            var errors = new List<string>();
            foreach (var repo in _repos)
            {
                try { all.AddRange(await Task.Run(() => Dev.Worktrees.ListAsync(repo, cts.Token))); }
                catch (Exception ex) { errors.Add($"{System.IO.Path.GetFileName(repo.TrimEnd('\\'))}: {ex.Message}"); }
            }
            SetWorktrees(all.Select(ToItem));
            GitError = errors.Count > 0 ? string.Join("\n", errors) : null;
            Raise(nameof(HasWorktrees));
            Raise(nameof(TileLabel));
            UpdateTooltip();
        }
        catch (Exception ex) { GitError = ex.Message; App.LogError(ex); }
        finally { _gitBusy = false; }
        _ = RefreshPrsAsync(maxAge < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : maxAge);
    }

    static readonly Regex TicketRx = new(@"^(?<n>\d{3,})[ _\-]*(?<t>.*)$", RegexOptions.Compiled);

    static WorktreeItemViewModel ToItem(WorktreeInfo w)
    {
        string kind = "", ticket = "", title;
        if (w.Branch == null) title = $"sem branch · {w.Head}";
        else
        {
            var rest = w.Branch;
            int slash = rest.IndexOf('/');
            if (slash > 0) { kind = rest[..slash]; rest = rest[(slash + 1)..]; }
            var m = TicketRx.Match(rest);
            if (m.Success) { ticket = m.Groups["n"].Value; rest = m.Groups["t"].Value; }
            title = Regex.Replace(rest.Replace('_', ' '), @"\s+", " ").Replace(" - ", " · ").Trim(' ', '-', '·');
            if (title.Length == 0) title = w.Branch;
        }

        string status;
        if (w.Missing) status = "pasta não existe mais";
        else if (w.StatusError != null) status = w.StatusError;
        else
        {
            var parts = new List<string> { w.Changes == 0 ? Loc.T("sem alterações") : w.Changes == 1 ? Loc.T("1 alteração") : Loc.F("{0} alterações", w.Changes) };
            if (w.Ahead > 0) parts.Add($"↑{w.Ahead}");
            if (w.Behind > 0) parts.Add($"↓{w.Behind}");
            status = string.Join(" · ", parts);
        }

        bool problem = w.Missing || w.StatusError != null;
        var changes = new List<string>();
        if (!problem)
        {
            if (w.Changes > 0) changes.Add(w.Changes.ToString());
            if (w.Ahead > 0) changes.Add($"↑{w.Ahead}");
            if (w.Behind > 0) changes.Add($"↓{w.Behind}");
        }

        return new WorktreeItemViewModel
        {
            Path = w.Path,
            Repo = w.Repo,
            Branch = w.Branch,
            Head = w.Head,
            HasUpstream = w.HasUpstream,
            Missing = w.Missing,
            Name = DisplayName(w),
            Kind = kind,
            Ticket = ticket,
            Title = title,
            StatusText = status,
            HasChanges = w.Changes > 0,
            MetaText = problem ? status : kind.Length > 0 ? $"{kind} · {title}" : title,
            HasProblem = problem,
            ChangesText = string.Join(" ", changes),
            IsQuiet = w.Branch == null && w.Changes == 0 && !problem,
            Tooltip = $"{w.Path}\n{w.Branch ?? "HEAD destacado em " + w.Head}\nClique para abrir a pasta.",
        };
    }

    static string DisplayName(WorktreeInfo w)
    {
        var p = w.Path.Replace('/', '\\');
        foreach (var (marker, label) in new[] { (@"\.codex\worktrees\", "Codex"), (@"\.claude\worktrees\", "Claude") })
        {
            int i = p.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                var seg = p[(i + marker.Length)..].Split('\\')[0];
                return $"{label} {seg}";
            }
        }
        var name = System.IO.Path.GetFileName(p.TrimEnd('\\'));
        return w.IsMain ? "principal" : name;
    }

    void UpdateTooltip()
    {
        var lines = new List<string>();
        if (_waitingCount > 0) lines.Add(_waitingCount == 1 ? "1 sessão esperando você" : $"{_waitingCount} sessões esperando você");
        if (_workingCount > 0) lines.Add(_workingCount == 1 ? Loc.T("1 sessão trabalhando") : Loc.F("{0} sessões trabalhando", _workingCount));
        if (_allWorktrees.Count > 0) lines.Add($"{_allWorktrees.Count} worktrees");
        Tooltip = lines.Count > 0 ? string.Join("\n", lines) : "Dev";
    }

    // ── demo ──

    public void SetDemo()
    {
        IsConnected = true;
        _agentsOn = false;
        RepoTitle = "MeuApp";
        SetWorktrees(new[]
        {
            new WorktreeInfo { Path = @"C:\repo\App", Branch = "hotfix/1234_Corrige_login_social", Head = "26cde3e", IsMain = true, Changes = 3 },
            new WorktreeInfo { Path = @"D:\wt\App-1", Branch = "feature/1240_Exportar_relatorio_PDF", Head = "dc4509f", Ahead = 2 },
            new WorktreeInfo { Path = @"D:\wt\App-2", Branch = null, Head = "5054c7f" },
            new WorktreeInfo { Path = @"D:\wt\App-3", Branch = null, Head = "9a1c2e0" },
        }.Select(ToItem));
        if (_allWorktrees.Count >= 2)
        {
            _allWorktrees[0].Pr = new PullRequestInfo(412, "https://example.com/pr/412", PrState.Open, ReviewState.Approved, CiState.Pending, 2, 3);
            _allWorktrees[1].Pr = new PullRequestInfo(408, "https://example.com/pr/408", PrState.Open, ReviewState.Required, CiState.Failed, 1, 3);
        }
        // Same path as real sessions (so the trash works in the demo), but nothing is written to disk.
        _demo = true;
        _seen = new(StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow;
        ApplyAgents(new List<AgentSession>
        {
            new() { Key = "a", Stamp = "a1", Tool = "Claude", Title = "1251 · Dashboard de indicadores", State = AgentState.Question, LastWrite = now.AddMinutes(-3) },
            new() { Key = "b", Stamp = "b1", Tool = "Codex", Title = "Encontrar app para compartilhar áudio", State = AgentState.Finished, LastWrite = now.AddMinutes(-12) },
            new() { Key = "c", Stamp = "c1", Tool = "Claude", Title = "Orbit", State = AgentState.Working, LastWrite = now },
        });
        Raise(nameof(HasWorktrees));
        UpdateTooltip();
    }
}
