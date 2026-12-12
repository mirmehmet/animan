using System.Net;
using AniMan.Infrastructure.AniList;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using AniMan.Core.Common;

namespace AniMan.Tests.AniList;

public class AniListClientTests : IDisposable
{
    private readonly AniListRateLimiter _limiter = new(NullLogger<AniListRateLimiter>.Instance);

    private sealed class DelegatingMockHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handlerFunc) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handlerFunc(request, cancellationToken);
    }

    [Fact]
    public async Task SearchAnime_WhenSourceReturnsValidGraphQL_MapsToDto()
    {
        var json = """
            {
                "data": {
                    "Page": {
                        "pageInfo": { "hasNextPage": false },
                        "media": [
                            {
                                "idMal": 1,
                                "title": { "romaji": "Cowboy Bebop", "english": "Cowboy Bebop", "native": "カウボーイビバップ" },
                                "description": "Bebop synopsis",
                                "format": "TV",
                                "status": "FINISHED",
                                "episodes": 26,
                                "averageScore": 88,
                                "genres": ["Action", "Sci-Fi"]
                            }
                        ]
                    }
                }
            }
            """;

        var handler = new DelegatingMockHandler((req, ct) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://graphql.anilist.co") };
        var client = new AniListClient(http, _limiter, NullLogger<AniListClient>.Instance);

        var result = await client.SearchAnimeAsync("cowboy");

        result.IsSuccess.Should().BeTrue();
        result.Value!.Data.Should().ContainSingle();
        result.Value!.Data![0].MalId.Should().Be(1);
        result.Value!.Data![0].Title.Should().Be("Cowboy Bebop");
    }

    [Fact]
    public async Task SearchAnime_WhenUserCancels_ThrowsOperationCanceledExceptionDirectly()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var handler = new DelegatingMockHandler((req, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://graphql.anilist.co") };
        var client = new AniListClient(http, _limiter, NullLogger<AniListClient>.Instance);

        var act = async () => await client.SearchAnimeAsync("cowboy", ct: cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SearchAnime_WhenNetworkTimesOut_ReturnsFailureWithoutCrashing()
    {
        var handler = new DelegatingMockHandler((req, ct) =>
            throw new TaskCanceledException("HttpClient timeout"));

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://graphql.anilist.co") };
        var client = new AniListClient(http, _limiter, NullLogger<AniListClient>.Instance);

        var result = await client.SearchAnimeAsync("cowboy");

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.Timeout);
    }

    [Fact]
    public async Task GetAnimeFull_WhenSourceReturns404_ReturnsFailureWithoutCrashing()
    {
        var handler = new DelegatingMockHandler((req, ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://graphql.anilist.co") };
        var client = new AniListClient(http, _limiter, NullLogger<AniListClient>.Instance);

        var result = await client.GetAnimeFullAsync(999999);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task GetAnimeFull_WhenSourceRejectsTheQuery_IsAFailureNotNotFound()
    {
        // 400 is AniList refusing our query, not a missing title (AM-037).
        var handler = new DelegatingMockHandler((req, ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"errors":[{"message":"Cannot query field"}]}""")
            }));

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://graphql.anilist.co") };
        var client = new AniListClient(http, _limiter, NullLogger<AniListClient>.Instance);

        var result = await client.GetAnimeFullAsync(1);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().NotBe(ErrorKind.NotFound);
    }

    // ── AM-059: the error paths, each with the kind the UI turns into a message ──

    private AniListClient ClientAnswering(HttpStatusCode status, string body = "{}")
    {
        var handler = new DelegatingMockHandler((req, ct) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            }));
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://graphql.anilist.co") };
        return new AniListClient(http, _limiter, NullLogger<AniListClient>.Instance);
    }

    [Fact]
    public async Task GraphQLErrorsWithStatus200_AreAFailureCarryingTheMessage()
    {
        // AniList reports query problems in an `errors` array on a 200 answer.
        var result = await ClientAnswering(HttpStatusCode.OK,
            """{"data":null,"errors":[{"message":"Field 'foo' doesn't exist"}]}""").SearchAnimeAsync("x");

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("Field 'foo' doesn't exist");
        result.Kind.Should().NotBe(ErrorKind.NotFound);
    }

    [Fact]
    public async Task Status200WithoutData_IsAFailure()
    {
        var result = await ClientAnswering(HttpStatusCode.OK, """{"data":null}""").SearchAnimeAsync("x");

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("no data");
    }

    [Fact]
    public async Task TooManyRequests_IsRateLimited()
    {
        var result = await ClientAnswering(HttpStatusCode.TooManyRequests).SearchAnimeAsync("x");

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.RateLimited);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ServerError_IsServiceUnavailable(HttpStatusCode status)
    {
        var result = await ClientAnswering(status).GetAnimeFullAsync(1);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.ServiceUnavailable);
    }

    [Fact]
    public async Task OversizedAnswer_ReturnsFailure_AndIsNotReportedAsOffline()
    {
        var body = new string('x', 4096);
        var handler = new DelegatingMockHandler((req, ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            }));

        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://graphql.anilist.co"),
            MaxResponseContentBufferSize = 1024
        };
        var client = new AniListClient(http, _limiter, NullLogger<AniListClient>.Instance);

        var result = await client.SearchAnimeAsync("bebop");

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().NotBe(ErrorKind.NoConnection, "the server did answer, just too much");
    }

    public void Dispose() => _limiter.Dispose();
}

