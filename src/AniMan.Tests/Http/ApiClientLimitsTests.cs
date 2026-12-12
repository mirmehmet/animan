using AniMan.Infrastructure;
using AniMan.Infrastructure.AniList;
using AniMan.Infrastructure.Tenrai;
using AniMan.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AniMan.Tests.Http;

/// <summary>The data-source clients as the app registers them, not as a test builds them.</summary>
public class ApiClientLimitsTests : IDisposable
{
    private readonly TestStorage _storage = new();

    [Theory]
    [InlineData(nameof(TenraiClient))]
    [InlineData(nameof(AniListClient))]
    public void DataSourceClients_CapHowMuchOfAnAnswerTheyRead(string clientName)
    {
        using var provider = new ServiceCollection()
            .AddInfrastructure(_storage.Paths)
            .BuildServiceProvider();

        var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);

        http.MaxResponseContentBufferSize.Should().Be(ServiceCollectionExtensions.MaxApiResponseBytes,
            "a broken or hostile source must not be able to fill the app's memory with one answer");
    }

    public void Dispose() => _storage.Dispose();
}
