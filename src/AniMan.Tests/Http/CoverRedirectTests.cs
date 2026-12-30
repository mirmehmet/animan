using System.Net;
using AniMan.Infrastructure.Http;
using FluentAssertions;

namespace AniMan.Tests.Http;

public class CoverRedirectTests
{
    private sealed class Redirects(params string[] targets) : HttpMessageHandler
    {
        public List<Uri> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add(request.RequestUri!);
            if (Sent.Count > targets.Length) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri(targets[Sent.Count - 1], UriKind.RelativeOrAbsolute) }
            });
        }
    }

    private const string Cover = "https://cdn.myanimelist.net/cover.jpg";

    [Theory]
    [InlineData("http://cdn.myanimelist.net/cover.jpg")]
    [InlineData("https://cdn.myanimelist.net:8443/cover.jpg")]
    public async Task Cover_OnlySendsStandardHttpsRequests(string url)
    {
        var transport = new Redirects();
        using var client = new HttpClient(new CoverRedirectHandler { InnerHandler = transport });
        var fetch = () => client.GetByteArrayAsync(url);
        await fetch.Should().ThrowAsync<HttpRequestException>();
        transport.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://example.org/cover.jpg")]
    [InlineData("http://cdn.myanimelist.net/cover.jpg")]
    [InlineData("https://localhost/cover.jpg")]
    [InlineData("https://user@cdn.myanimelist.net/cover.jpg")]
    public async Task Redirect_StopsBeforeSendingToDisallowedDestination(string target)
    {
        var transport = new Redirects("/first", target);
        using var client = new HttpClient(new CoverRedirectHandler { InnerHandler = transport });
        var fetch = () => client.GetByteArrayAsync(Cover);
        await fetch.Should().ThrowAsync<HttpRequestException>();
        transport.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task Redirect_AllowsRelativeAndTrustedCdnHops()
    {
        var transport = new Redirects("/first", "https://s4.anilist.co/cover.jpg");
        using var client = new HttpClient(new CoverRedirectHandler { InnerHandler = transport });
        await client.GetByteArrayAsync(Cover);
        transport.Sent.Select(u => u.AbsoluteUri).Should().Equal(Cover,
            "https://cdn.myanimelist.net/first", "https://s4.anilist.co/cover.jpg");
    }

    [Fact]
    public async Task Redirect_StopsAfterFiveHops()
    {
        var transport = new Redirects(Enumerable.Repeat("/loop", 6).ToArray());
        using var client = new HttpClient(new CoverRedirectHandler { InnerHandler = transport });
        var fetch = () => client.GetByteArrayAsync(Cover);
        await fetch.Should().ThrowAsync<HttpRequestException>();
        transport.Sent.Should().HaveCount(6);
    }
}
