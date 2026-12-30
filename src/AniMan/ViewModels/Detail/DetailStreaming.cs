using AniMan.Core.Common;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;

namespace AniMan.ViewModels.Detail;

internal sealed class DetailStreaming(ICatalogService catalog)
{
    internal async Task<List<StreamingBadgeViewModel>> LoadAsync(int malId, bool force,
        ICollection<UserStreamingOverride>? overrides, CancellationToken ct)
    {
        var badges = new List<StreamingBadgeViewModel>();
        var seenPlatforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddBadge(string? name, string? url, bool userLink)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var target = HttpUrlGuard.ResolveStreamingUrl(url, userLink, out var directUserLink);
            if (!string.IsNullOrWhiteSpace(url) && target is null) return;
            name = name.Trim();
            if (!seenPlatforms.Add(name)) return;

            badges.Add(new StreamingBadgeViewModel
            {
                Name = name,
                Url = target,
                IsUserLink = directUserLink,
                Background = StreamingPlatformColors.GetBrush(name)
            });
        }

        if (overrides is not null)
            foreach (var link in overrides)
                AddBadge(link.PlatformName, link.Url, userLink: true);

        var result = await catalog.GetAnimeStreamingAsync(malId, force, ct);
        ct.ThrowIfCancellationRequested();
        if (result.IsSuccess && result.Value is { } catalogPlatforms)
            foreach (var platform in catalogPlatforms)
                AddBadge(platform.PlatformName, platform.Url, userLink: false);

        return badges;
    }
}
