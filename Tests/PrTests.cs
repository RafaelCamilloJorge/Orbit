using System.IO;
using TokenGauge.Dev;

namespace Orbit.Tests;

/// <summary>Pull requests: the formats of gh, az and glab, and "no tool" being quiet.</summary>
public static class PrTests
{
    public static void Run()
    {
        Console.WriteLine("PR e CI");

        // gh pr view --json … (shape taken from a real response of gh)
        var gh = PullRequests.ParseGitHub("""
        {"number":412,"url":"https://github.com/o/r/pull/412","state":"OPEN","isDraft":false,"reviewDecision":"APPROVED",
         "statusCheckRollup":[
           {"__typename":"CheckRun","status":"COMPLETED","conclusion":"SUCCESS","name":"build"},
           {"__typename":"CheckRun","status":"COMPLETED","conclusion":"SUCCESS","name":"lint"},
           {"__typename":"CheckRun","status":"IN_PROGRESS","conclusion":"","name":"test"},
           {"__typename":"CheckRun","status":"COMPLETED","conclusion":"SKIPPED","name":"deploy"},
           {"__typename":"StatusContext","state":"SUCCESS","context":"ci/legacy"}]}
        """);
        Check.Eq(gh?.Number, 412, "gh: número");
        Check.Eq(gh?.Review, ReviewState.Approved, "gh: aprovado");
        Check.Eq(gh?.Ci, CiState.Pending, "gh: uma verificação rodando");
        Check.Eq((gh?.ChecksPassed, gh?.ChecksTotal), (3, 4), "gh: 3 de 4 (pulada não conta)");

        var ghFail = PullRequests.ParseGitHub("""
        {"number":7,"url":"u","state":"OPEN","isDraft":true,"reviewDecision":"CHANGES_REQUESTED",
         "statusCheckRollup":[{"__typename":"CheckRun","status":"COMPLETED","conclusion":"FAILURE"},
                              {"__typename":"CheckRun","status":"IN_PROGRESS","conclusion":""}]}
        """);
        Check.Eq(ghFail?.Ci, CiState.Failed, "gh: falha vence 'rodando'");
        Check.Eq(ghFail?.State, PrState.Draft, "gh: rascunho");
        Check.Eq(ghFail?.Review, ReviewState.ChangesRequested, "gh: mudanças pedidas");
        Check.Eq(PullRequests.ParseGitHub("""{"number":3,"url":"u","state":"MERGED","statusCheckRollup":[]}""")?.State, PrState.Merged, "gh: mesclado");
        Check.Eq(PullRequests.ParseGitHub("""{"number":3,"url":"u","state":"OPEN","statusCheckRollup":[]}""")?.Ci, CiState.None, "gh: sem verificações");

        // az repos pr list + az repos pr policy list
        var azList = """
        [{"pullRequestId":1234,"status":"active","isDraft":false,
          "repository":{"webUrl":"https://dev.azure.com/org/proj/_git/repo"},
          "reviewers":[{"vote":10},{"vote":0}]}]
        """;
        var azPolicies = """
        [{"status":"approved","configuration":{"type":{"displayName":"Minimum number of reviewers"}}},
         {"status":"rejected","configuration":{"type":{"displayName":"Build"}}},
         {"status":"approved","configuration":{"type":{"displayName":"Build"}}}]
        """;
        var az = PullRequests.ParseAzure(azList, azPolicies);
        Check.Eq(az?.Url, "https://dev.azure.com/org/proj/_git/repo/pullrequest/1234", "az: link do PR");
        Check.Eq(az?.Review, ReviewState.Approved, "az: voto 10 = aprovado");
        Check.Eq(az?.Ci, CiState.Failed, "az: build rejeitado = falhou");
        Check.Eq((az?.ChecksPassed, az?.ChecksTotal), (1, 2), "az: só políticas de build contam");
        Check.Eq(PullRequests.ParseAzure(azList.Replace("\"vote\":10", "\"vote\":-10"), null)?.Review, ReviewState.ChangesRequested, "az: voto -10 = mudanças pedidas");
        Check.Eq(PullRequests.ParseAzure("[]", null), null, "az: sem PR");
        Check.Eq(PullRequests.ParseAzure(azList, """[{"status":"running","configuration":{"type":{"displayName":"Build"}}}]""")?.Ci,
            CiState.Pending, "az: build rodando");

        // glab mr view -F json
        var gl = PullRequests.ParseGitLab("""{"iid":12,"web_url":"https://gitlab.com/o/r/-/merge_requests/12","state":"opened","draft":false,"head_pipeline":{"status":"failed"}}""");
        Check.Eq(gl?.Number, 12, "glab: número");
        Check.Eq(gl?.Ci, CiState.Failed, "glab: pipeline falhou");

        // which tool for which remote
        Check.Eq(PullRequests.For("https://github.com/o/r.git")?.Cli, "gh", "github.com → gh");
        Check.Eq(PullRequests.For("https://devops.contoso.example:8081/Col/Proj/_git/Repo")?.Cli, "az", "Azure DevOps Server (/_git/) → az");
        Check.Eq(PullRequests.For("git@gitlab.com:o/r.git")?.Cli, "glab", "gitlab → glab");
        Check.Eq(PullRequests.For("https://bitbucket.org/o/r"), null, "outro serviço: nada");

        // for real, read-only: this repo's main has no PR → null, no error
        var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var none = PullRequests.FindAsync("https://github.com/RafaelCamilloJorge/Orbit.git", repo, "main", default).GetAwaiter().GetResult();
        Check.Eq(none, null, "gh de verdade: main sem PR → nada");
        // a tool that is not installed: nothing, and it's remembered (no retry storm)
        var missing = PullRequests.FindAsync("https://gitlab.com/o/r.git", repo, "main", default).GetAwaiter().GetResult();
        Check.Eq(missing, null, "glab não instalado → nada");
        Check.That(PullRequests.IsMissing("glab"), "glab não instalado fica marcado por 30 min");
    }
}
