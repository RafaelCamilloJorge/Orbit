using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TokenGauge.Dev;

public enum PrState { Open, Draft, Merged, Closed }
public enum ReviewState { None, Required, Approved, ChangesRequested }
public enum CiState { None, Pending, Passed, Failed }

/// <summary>The pull request of a branch, as its service shows it.</summary>
public sealed record PullRequestInfo(int Number, string Url, PrState State, ReviewState Review, CiState Ci,
                                     int ChecksPassed = 0, int ChecksTotal = 0);

/// <summary>Finds the PR of a branch through the service's own command line tool, which already carries
/// your login: Orbit never stores another token. Read-only: never creates, approves or changes a PR.</summary>
public interface IPullRequestSource
{
    string Cli { get; }
    bool Handles(string remoteUrl);
    Task<PullRequestInfo?> FindAsync(string dir, string branch, CancellationToken ct);
}

/// <summary>
/// Picks the source by the "origin" remote. A tool that isn't installed (or isn't logged in) means
/// "no PR information": nothing changes in the widget and nothing is logged over and over.
/// </summary>
public static class PullRequests
{
    public static readonly IPullRequestSource[] Sources = { new GitHubSource(), new AzureDevOpsSource(), new GitLabSource() };

    // tool → until when it is considered missing (not installed / not logged in)
    static readonly ConcurrentDictionary<string, DateTime> Missing = new();
    static readonly TimeSpan RetryMissing = TimeSpan.FromMinutes(30);

    public static IPullRequestSource? For(string? remoteUrl) =>
        string.IsNullOrEmpty(remoteUrl) ? null : Sources.FirstOrDefault(s => s.Handles(remoteUrl));

    /// <summary>Null when there is no PR, no tool, or anything went wrong.</summary>
    public static async Task<PullRequestInfo?> FindAsync(string? remoteUrl, string dir, string branch, CancellationToken ct)
    {
        var src = For(remoteUrl);
        if (src == null) return null;
        if (Missing.TryGetValue(src.Cli, out var until) && DateTime.Now < until) return null;
        try { return await src.FindAsync(dir, branch, ct).ConfigureAwait(false); }
        catch (CliMissingException) { Missing[src.Cli] = DateTime.Now + RetryMissing; return null; }
        catch (Exception) { return null; } // formats change between versions: treat as "no information"
    }

    /// <summary>Is this tool usable right now (for the settings page)?</summary>
    public static bool IsMissing(string cli) => Missing.TryGetValue(cli, out var until) && DateTime.Now < until;

    // ── parsing, public for the tests ──

    /// <summary>gh pr view --json number,url,state,isDraft,reviewDecision,statusCheckRollup</summary>
    public static PullRequestInfo? ParseGitHub(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("number", out var num)) return null;
        var state = Str(r, "state") switch
        {
            "MERGED" => PrState.Merged,
            "CLOSED" => PrState.Closed,
            _ => r.TryGetProperty("isDraft", out var d) && d.ValueKind == JsonValueKind.True ? PrState.Draft : PrState.Open,
        };
        var review = Str(r, "reviewDecision") switch
        {
            "APPROVED" => ReviewState.Approved,
            "CHANGES_REQUESTED" => ReviewState.ChangesRequested,
            "REVIEW_REQUIRED" => ReviewState.Required,
            _ => ReviewState.None,
        };
        int total = 0, passed = 0, failed = 0, pending = 0;
        if (r.TryGetProperty("statusCheckRollup", out var checks) && checks.ValueKind == JsonValueKind.Array)
            foreach (var c in checks.EnumerateArray())
            {
                // CheckRun: status + conclusion; StatusContext: state
                string status = Str(c, "status"), conclusion = Str(c, "conclusion"), ctxState = Str(c, "state");
                string outcome = ctxState.Length > 0 ? ctxState : status is "COMPLETED" ? conclusion : status;
                if (outcome is "NEUTRAL" or "SKIPPED") continue;
                total++;
                if (outcome is "SUCCESS") passed++;
                else if (outcome is "FAILURE" or "ERROR" or "CANCELLED" or "TIMED_OUT" or "ACTION_REQUIRED" or "STARTUP_FAILURE") failed++;
                else pending++;
            }
        var ci = total == 0 ? CiState.None : failed > 0 ? CiState.Failed : pending > 0 ? CiState.Pending : CiState.Passed;
        return new PullRequestInfo(num.GetInt32(), Str(r, "url"), state, review, ci, passed, total);
    }

    /// <summary>az repos pr list (an array; the first active one) + az repos pr policy list for the checks.</summary>
    public static PullRequestInfo? ParseAzure(string listJson, string? policyJson)
    {
        using var doc = JsonDocument.Parse(listJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        var pr = doc.RootElement.EnumerateArray().FirstOrDefault();
        if (pr.ValueKind != JsonValueKind.Object || !pr.TryGetProperty("pullRequestId", out var id)) return null;
        var state = Str(pr, "status") switch
        {
            "completed" => PrState.Merged,
            "abandoned" => PrState.Closed,
            _ => pr.TryGetProperty("isDraft", out var d) && d.ValueKind == JsonValueKind.True ? PrState.Draft : PrState.Open,
        };
        var review = ReviewState.Required;
        if (pr.TryGetProperty("reviewers", out var revs) && revs.ValueKind == JsonValueKind.Array)
        {
            var votes = revs.EnumerateArray().Select(v => v.TryGetProperty("vote", out var x) && x.TryGetInt32(out var n) ? n : 0).ToList();
            review = votes.Any(v => v <= -5) ? ReviewState.ChangesRequested   // -10 rejected, -5 waiting for author
                   : votes.Any(v => v >= 5) ? ReviewState.Approved
                   : ReviewState.Required;
        }
        string url = "";
        if (pr.TryGetProperty("repository", out var repo) && Str(repo, "webUrl") is { Length: > 0 } web)
            url = $"{web}/pullrequest/{id.GetInt32()}";

        int total = 0, passed = 0, failed = 0, pending = 0;
        if (!string.IsNullOrWhiteSpace(policyJson))
        {
            using var pol = JsonDocument.Parse(policyJson);
            if (pol.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var p in pol.RootElement.EnumerateArray())
                {
                    // only build policies count as CI; reviewer policies are the review
                    var type = p.TryGetProperty("configuration", out var cfg) && cfg.TryGetProperty("type", out var t) ? Str(t, "displayName") : "";
                    if (!type.Contains("Build", StringComparison.OrdinalIgnoreCase)) continue;
                    var s = Str(p, "status");
                    if (s is "notApplicable") continue;
                    total++;
                    if (s is "approved") passed++;
                    else if (s is "rejected" or "broken") failed++;
                    else pending++;
                }
        }
        var ci = total == 0 ? CiState.None : failed > 0 ? CiState.Failed : pending > 0 ? CiState.Pending : CiState.Passed;
        return new PullRequestInfo(id.GetInt32(), url, state, review, ci, passed, total);
    }

    /// <summary>glab mr view -F json</summary>
    public static PullRequestInfo? ParseGitLab(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("iid", out var iid)) return null;
        var state = Str(r, "state") switch
        {
            "merged" => PrState.Merged,
            "closed" => PrState.Closed,
            _ => r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True ? PrState.Draft : PrState.Open,
        };
        var pipeline = r.TryGetProperty("head_pipeline", out var hp) && hp.ValueKind == JsonValueKind.Object ? Str(hp, "status") : "";
        var ci = pipeline switch
        {
            "" or "skipped" or "manual" => CiState.None,
            "success" => CiState.Passed,
            "failed" or "canceled" => CiState.Failed,
            _ => CiState.Pending,
        };
        return new PullRequestInfo(iid.GetInt32(), Str(r, "web_url"), state, ReviewState.None, ci,
            ci == CiState.Passed ? 1 : 0, ci == CiState.None ? 0 : 1);
    }

    static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // ── running the tools ──

    sealed class CliMissingException : Exception { }

    internal static async Task<(int Code, string Out, string Err)> Run(string exe, string args, string dir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["GH_PROMPT_DISABLED"] = "1";
        psi.Environment["NO_COLOR"] = "1";
        Process p;
        try { p = Process.Start(psi) ?? throw new CliMissingException(); }
        catch (Win32Exception) { throw new CliMissingException(); } // not installed / not on PATH
        using (p)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var o = p.StandardOutput.ReadToEndAsync(cts.Token);
            var e = p.StandardError.ReadToEndAsync(cts.Token);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
            return (p.ExitCode, await o.ConfigureAwait(false), await e.ConfigureAwait(false));
        }
    }

    /// <summary>"not logged in" from any of the tools: same as not installed.</summary>
    internal static void ThrowIfNoLogin(string err)
    {
        var e = err.ToLowerInvariant();
        if (e.Contains("gh auth login") || e.Contains("az login") || e.Contains("glab auth login") || e.Contains("not logged") ||
            e.Contains("authentication required") || e.Contains("please run 'az login'"))
            throw new CliMissingException();
    }

    static string Q(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    sealed class GitHubSource : IPullRequestSource
    {
        public string Cli => "gh";
        public bool Handles(string url) => url.Contains("github.com", StringComparison.OrdinalIgnoreCase);

        public async Task<PullRequestInfo?> FindAsync(string dir, string branch, CancellationToken ct)
        {
            var (code, o, e) = await Run("gh", $"pr view {Q(branch)} --json number,url,state,isDraft,reviewDecision,statusCheckRollup", dir, ct)
                .ConfigureAwait(false);
            if (code != 0) { ThrowIfNoLogin(e); return null; } // "no pull requests found for branch"
            return ParseGitHub(o);
        }
    }

    sealed class AzureDevOpsSource : IPullRequestSource
    {
        public string Cli => "az";
        public bool Handles(string url) =>
            url.Contains("dev.azure.com", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("visualstudio.com", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("/_git/", StringComparison.OrdinalIgnoreCase);

        public async Task<PullRequestInfo?> FindAsync(string dir, string branch, CancellationToken ct)
        {
            // "az" is a .cmd on Windows: run it through cmd so it's found like in a terminal
            var (code, o, e) = await Run("cmd.exe", $"/c az repos pr list --detect true --source-branch {Q(branch)} --status active --top 1 -o json", dir, ct)
                .ConfigureAwait(false);
            if (code != 0)
            {
                ThrowIfNoLogin(e);
                if (e.Contains("is not recognized", StringComparison.OrdinalIgnoreCase) || e.Contains("não é reconhecido", StringComparison.OrdinalIgnoreCase) ||
                    e.Contains("az devops", StringComparison.OrdinalIgnoreCase) && e.Contains("extension", StringComparison.OrdinalIgnoreCase))
                    throw new CliMissingException();
                return null;
            }
            var first = ParseAzure(o, null);
            if (first == null) return null;
            var (pc, po, _) = await Run("cmd.exe", $"/c az repos pr policy list --detect true --id {first.Number} -o json", dir, ct).ConfigureAwait(false);
            return pc == 0 ? ParseAzure(o, po) : first;
        }
    }

    sealed class GitLabSource : IPullRequestSource
    {
        public string Cli => "glab";
        public bool Handles(string url) => url.Contains("gitlab", StringComparison.OrdinalIgnoreCase);

        public async Task<PullRequestInfo?> FindAsync(string dir, string branch, CancellationToken ct)
        {
            var (code, o, e) = await Run("glab", $"mr view {Q(branch)} -F json", dir, ct).ConfigureAwait(false);
            if (code != 0) { ThrowIfNoLogin(e); return null; }
            return ParseGitLab(o);
        }
    }
}
