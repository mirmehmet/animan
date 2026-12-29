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

        if (overrides is { Count: > 0 })
        {
            foreach (var o in overrides)
            {
                if (string.IsNullOrWhiteSpace(o.PlatformName))
                    continue;

                var safeUrl = HttpUrlGuard.SanitizeWebUrl(o.Url);
                if (!string.IsNullOrWhiteSpace(o.Url) && safeUrl is null)
                    continue;

                var name = o.PlatformName.Trim();
                if (seenPlatforms.Add(name))
                {
                    badges.Add(new StreamingBadgeViewModel
                    {
                        Name = name,
                        Url = safeUrl,
                        IsUserLink = true,
                        Background = StreamingPlatformColors.GetBrush(name)
                    });
                }
            }
        }

        var result = await catalog.GetAnimeStreamingAsync(malId, force, ct);
        ct.ThrowIfCancellationRequested();
        if (result.IsSuccess && result.Value is { Count: > 0 } catalogPlatforms)
        {
            foreach (var s in catalogPlatforms)
            {
                if (string.IsNullOrWhiteSpace(s.PlatformName))
                    continue;

                // Cached rows may predate the mapper's LAN filter, so check again here.
                var safeUrl = HttpUrlGuard.SanitizeExternalWebUrl(s.Url);
                if (!string.IsNullOrWhiteSpace(s.Url) && safeUrl is null)
                    continue;

                if (seenPlatforms.Add(s.PlatformName))
                {
                    badges.Add(new StreamingBadgeViewModel
                    {
                        Name = s.PlatformName,
                        Url = safeUrl,
                        Background = StreamingPlatformColors.GetBrush(s.PlatformName)
                    });
                }
            }
        }

        return badges;
    }
}
