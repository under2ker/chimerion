using System.Net;
using System.Net.Http;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>Сторонние прокси GitHub не видят, что запрос идет от CHIMERION (аудит U-19).</summary>
public class ProxyUserAgentTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public readonly List<(string Url, string Ua)> Seen = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Seen.Add((r.RequestUri!.AbsoluteUri, r.Headers.UserAgent.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }

    [Fact]
    public async Task Proxy_gets_browser_agent_and_github_keeps_ours()
    {
        var cap = new Capture();
        using var http = new HttpClient(GitHubMirrors.Handler(cap));
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CHIMERION-updater/1.0");
        const string gh = "https://github.com/under2ker/chimerion/releases/download/v1/a.zip";
        foreach (var url in GitHubMirrors.ReleaseUrls(gh)) await http.GetStringAsync(url);

        Assert.Equal(1 + GitHubMirrors.ReleaseProxies.Length, cap.Seen.Count);
        Assert.Equal("CHIMERION-updater/1.0", cap.Seen[0].Ua);
        foreach (var (url, ua) in cap.Seen.Skip(1))
        {
            Assert.True(GitHubMirrors.IsThirdPartyProxy(new Uri(url)), url);
            Assert.Equal(GitHubMirrors.NeutralUserAgent, ua);
            Assert.DoesNotContain("CHIMERION", ua, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Own_mirrors_are_not_third_party()
    {
        Assert.False(GitHubMirrors.IsThirdPartyProxy(new Uri("https://github.com/x")));
        Assert.False(GitHubMirrors.IsThirdPartyProxy(new Uri("https://ru.chimerion.dev/x")));
        Assert.False(GitHubMirrors.IsThirdPartyProxy(null));
    }
}
