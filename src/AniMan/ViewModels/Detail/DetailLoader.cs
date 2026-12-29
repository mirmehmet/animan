using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Navigation;

namespace AniMan.ViewModels.Detail;

internal sealed class DetailLoader(ITrackingService tracking, ICatalogService catalog)
{
    internal async Task<int?> ResolveItemIdAsync(DetailNavigationArgs args, CancellationToken ct)
    {
        if (args.LibraryItemId.HasValue) return args.LibraryItemId;

        var found = await tracking.FindItemIdAsync(args.MalId, args.MediaType, ct);
        ct.ThrowIfCancellationRequested();
        return found.IsSuccess ? found.Value : null;
    }

    internal async Task<Result<MediaSnapshot>> LoadPreviewAsync(int malId, MediaType type, CancellationToken ct)
    {
        if (type == MediaType.Anime)
        {
            var anime = await catalog.GetAnimeAsync(malId, ct: ct);
            ct.ThrowIfCancellationRequested();
            return anime.IsSuccess
                ? Result<MediaSnapshot>.Success(PreviewMetadata.From(anime.Value!))
                : Result<MediaSnapshot>.Failure(anime.Error!, anime.Kind);
        }

        var manga = await catalog.GetMangaAsync(malId, ct: ct);
        ct.ThrowIfCancellationRequested();
        return manga.IsSuccess
            ? Result<MediaSnapshot>.Success(PreviewMetadata.From(manga.Value!))
            : Result<MediaSnapshot>.Failure(manga.Error!, manga.Kind);
    }
}
