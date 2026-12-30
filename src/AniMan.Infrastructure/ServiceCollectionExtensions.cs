using System.Net;
using System.Net.Sockets;
using AniMan.Core.Common;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure.AniList;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.MediaSource;
using AniMan.Infrastructure.Services;
using AniMan.Infrastructure.Tenrai;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure;

public static class ServiceCollectionExtensions
{
    private const long MaxCoverResponseBytes = 10L * 1024 * 1024; // 10 MB

    /// <summary>
    /// Largest answer the Tenrai and AniList clients read into memory. Their biggest real pages
    /// are a few hundred KB; past this a broken or hostile source fails the call (and the
    /// fallback answers) instead of filling the app's memory.
    /// </summary>
    internal const long MaxApiResponseBytes = 16L * 1024 * 1024; // 16 MB

    /// <param name="paths">Where the databases and covers are; the caller creates the folders.</param>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, StoragePaths paths)
    {
        var catalogConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.CatalogDbPath,
            DefaultTimeout = 30,
            ForeignKeys = true
        }.ToString();

        var libraryConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.LibraryDbPath,
            DefaultTimeout = 30,
            ForeignKeys = true
        }.ToString();

        var pragmaInterceptor = new SqlitePragmaInterceptor();
        var libraryWrites = new LibraryWriteInterceptor();
        services.AddSingleton<ILibraryVersion>(libraryWrites);

        services.AddDbContextFactory<CatalogDbContext>(options =>
            options.UseSqlite(catalogConnectionString).AddInterceptors(pragmaInterceptor));

        services.AddDbContextFactory<LibraryDbContext>(options =>
            options.UseSqlite(libraryConnectionString).AddInterceptors(pragmaInterceptor, libraryWrites));

        services.AddSingleton(paths);
        services.AddSingleton<DatabaseLifecycle>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<TenraiRateLimiter>();

        services.AddHttpClient<TenraiClient>(client =>
        {
            client.BaseAddress = new Uri("https://api.tenrai.org/v1/");
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = MaxApiResponseBytes;
        }).UseLongLivedHandler();

        services.AddSingleton<AniListRateLimiter>();
        services.AddHttpClient<AniListClient>(client =>
        {
            client.BaseAddress = new Uri("https://graphql.anilist.co");
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = MaxApiResponseBytes;
        }).UseLongLivedHandler();

        // Only the fallback pair is injectable: the concrete clients are registered above
        // as themselves, so nothing can accidentally bind straight to a single source.
        services.AddTransient<IMediaSourceClient>(sp => new FallbackMediaClient(
            sp.GetRequiredService<TenraiClient>(),
            sp.GetRequiredService<AniListClient>(),
            sp.GetRequiredService<ILogger<FallbackMediaClient>>()));

        services.AddHttpClient("covers", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = MaxCoverResponseBytes;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AniMan/{AppVersion()}");
        }).ConfigurePrimaryHttpMessageHandler(CreateCoverHandler)
            .AddHttpMessageHandler(() => new Http.CoverRedirectHandler());

        services.AddSingleton<CoverStore>();
        services.AddSingleton<BackgroundWork>(); // fire-and-forget work, stopped on exit (App.OnExit)
        services.AddTransient<ICatalogService, CatalogService>();
        services.AddTransient<ISnapshotService, SnapshotService>();
        services.AddTransient<ITrackingService, TrackingService>();
        services.AddTransient<IExportService, ExportService>();
        services.AddTransient<IDataManagementService, DataManagementService>();
        services.AddSingleton<SnapshotBackfillService>();

        return services;
    }

    /// <summary>
    /// The source clients end up inside singleton page view models (through the transient
    /// catalog service), so one client lives as long as the app and the factory's 2-minute
    /// handler rotation never happens (AM-113). The handler therefore renews its own
    /// connections every few minutes, which is how a long-lived client still follows DNS
    /// changes; the factory then never needs to replace it. Proxy settings stay the system's.
    /// </summary>
    private static IHttpClientBuilder UseLongLivedHandler(this IHttpClientBuilder builder) => builder
        .ConfigurePrimaryHttpMessageHandler(CreateApiHandler)
        .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

    // The two API clients use fixed HTTPS endpoints and do not need a session.
    internal static SocketsHttpHandler CreateApiHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    /// <summary>
    /// The running app's version for the User-Agent (AM-107: it said 1.0 whatever the release),
    /// from the entry assembly's informational version without the "+commit" part.
    /// </summary>
    private static string AppVersion()
    {
        var version = System.Reflection.Assembly.GetEntryAssembly()?
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        version = version?.Split('+')[0];
        // A product version token allows letters, digits, '.', '-' only; anything else falls back.
        return !string.IsNullOrEmpty(version) && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-')
            ? version
            : "1.0";
    }

    /// <summary>
    /// Primary handler of the "covers" client. Every connection — including each redirect
    /// hop — goes through <see cref="ConnectSafeExternalAsync"/>, which re-checks the
    /// resolved addresses, so a public hostname cannot be used to reach a private one.
    /// The system proxy is bypassed on purpose: through a proxy the callback would only see
    /// the proxy's address, which blocks every cover behind a local proxy (Clash, Fiddler) and
    /// leaves the real target unchecked behind a public one.
    /// Internal so the guard can be exercised by tests.
    /// </summary>
    internal static SocketsHttpHandler CreateCoverHandler() => new()
    {
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        AllowAutoRedirect = false, // CoverRedirectHandler validates each destination.
        ConnectCallback = ConnectSafeExternalAsync
    };

    private static async ValueTask<Stream> ConnectSafeExternalAsync(
        SocketsHttpConnectionContext context,
        CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        if (HttpUrlGuard.IsLocalHostname(host))
            throw new HttpRequestException($"Blocked cover connection to local host '{host}'.");

        var addresses = IPAddress.TryParse(host, out var literalIp)
            ? [literalIp]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

        if (addresses.Length == 0 || addresses.Any(HttpUrlGuard.IsPrivateOrLoopbackIp))
            throw new HttpRequestException($"Blocked cover connection to non-public address for host '{host}'.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
