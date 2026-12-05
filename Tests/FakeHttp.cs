using System.Net;
using System.Net.Http;
using System.Text;

namespace Orbit.Tests;

/// <summary>An HttpClient that never leaves the PC: answers from a list of routes and records every request.</summary>
public sealed class FakeHttp : HttpMessageHandler
{
    readonly List<(string Method, string Contains, Func<string, string> Reply, HttpStatusCode Status)> _routes = new();
    public List<(string Method, string Url, string Body)> Requests { get; } = new();

    public FakeHttp On(string method, string urlContains, string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        _routes.Add((method, urlContains, _ => json, status));
        return this;
    }

    public FakeHttp On(string method, string urlContains, Func<string, string> reply)
    {
        _routes.Add((method, urlContains, reply, HttpStatusCode.OK));
        return this;
    }

    public HttpClient Client() => new(this);

    /// <summary>The bodies sent to URLs containing <paramref name="urlContains"/>.</summary>
    public List<string> Sent(string method, string urlContains) =>
        Requests.Where(r => r.Method == method && r.Url.Contains(urlContains, StringComparison.Ordinal)).Select(r => r.Body).ToList();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request.Method.Method, url, body));
        // The last matching route wins, so a test can override a default.
        for (int i = _routes.Count - 1; i >= 0; i--)
        {
            var r = _routes[i];
            if (r.Method == request.Method.Method && url.Contains(r.Contains, StringComparison.Ordinal))
                return new HttpResponseMessage(r.Status) { Content = new StringContent(r.Reply(body), Encoding.UTF8, "application/json") };
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
    }
}
