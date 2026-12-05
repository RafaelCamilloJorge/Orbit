using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TokenGauge.Dev;

public sealed class WorktreeInfo
{
    public string Path { get; init; } = "";
    public string? Branch { get; init; }          // null when detached
    public string Head { get; init; } = "";       // short sha
    public bool IsMain { get; init; }
    public bool Missing { get; init; }            // folder deleted (prunable)
    public int Changes { get; set; }
    public int Ahead { get; set; }
    public int Behind { get; set; }
    public bool HasUpstream { get; set; }
    public string? StatusError { get; set; }
    /// <summary>The repository it belongs to (its main folder).</summary>
    public string Repo { get; set; } = "";
}

/// <summary>Reads `git worktree list` and `git status` for each worktree. Read-only: never changes the repository.</summary>
public static class Worktrees
{
    public static async Task<List<WorktreeInfo>> ListAsync(string repo, CancellationToken ct)
    {
        var (code, output, err) = await Git(repo, "worktree list --porcelain", ct).ConfigureAwait(false);
        if (code != 0) throw new IOException(err.Trim().Length > 0 ? err.Trim() : "Não é um repositório git");

        var list = new List<WorktreeInfo>();
        string? path = null, branch = null, head = null;
        bool detached = false, prunable = false, bare = false;
        void Flush()
        {
            if (path != null && !bare)
            {
                list.Add(new WorktreeInfo
                {
                    Path = path.Replace('/', '\\'),
                    Branch = detached ? null : branch,
                    Head = head is { Length: >= 7 } ? head[..7] : head ?? "",
                    IsMain = list.Count == 0,
                    Missing = prunable || !Directory.Exists(path),
                });
            }
            path = branch = head = null;
            detached = prunable = bare = false;
        }
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) { Flush(); continue; }
            if (line.StartsWith("worktree ")) { Flush(); path = line[9..]; }
            else if (line.StartsWith("HEAD ")) head = line[5..];
            else if (line.StartsWith("branch ")) branch = line[7..].Replace("refs/heads/", "");
            else if (line == "detached") detached = true;
            else if (line == "bare") bare = true;
            else if (line.StartsWith("prunable")) prunable = true;
        }
        Flush();
        foreach (var w in list) w.Repo = repo;

        // git status on each (in parallel, each bounded)
        await Task.WhenAll(list.Where(w => !w.Missing).Select(async w =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(25));
                var (c, o, e) = await Git(w.Path, "--no-optional-locks status --porcelain=v2 --branch", cts.Token).ConfigureAwait(false);
                if (c != 0) { w.StatusError = e.Trim(); return; }
                int changes = 0;
                foreach (var raw in o.Split('\n'))
                {
                    var l = raw.TrimEnd('\r');
                    if (l.StartsWith("# branch.ab "))
                    {
                        var p = l[12..].Split(' ');
                        if (p.Length == 2 && int.TryParse(p[0].TrimStart('+'), out var a) && int.TryParse(p[1].TrimStart('-'), out var b))
                        { w.Ahead = a; w.Behind = b; w.HasUpstream = true; }
                    }
                    else if (l.Length > 0 && l[0] != '#') changes++;
                }
                w.Changes = changes;
            }
            catch (OperationCanceledException) { w.StatusError = "git status demorou demais"; }
            catch (Exception ex) { w.StatusError = ex.Message; }
        })).ConfigureAwait(false);
        return list;
    }

    /// <summary>The "origin" remote, to know where its pull requests live. Null when there is none.</summary>
    public static async Task<string?> RemoteUrlAsync(string repo, CancellationToken ct)
    {
        try
        {
            var (c, o, _) = await Git(repo, "remote get-url origin", ct).ConfigureAwait(false);
            return c == 0 && o.Trim().Length > 0 ? o.Trim() : null;
        }
        catch (Exception) { return null; }
    }

    static async Task<(int Code, string Out, string Err)> Git(string dir, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git", $"-C \"{dir}\" -c core.quotepath=off {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var p = Process.Start(psi) ?? throw new IOException("Não consegui rodar o git");
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        return (p.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }
}
