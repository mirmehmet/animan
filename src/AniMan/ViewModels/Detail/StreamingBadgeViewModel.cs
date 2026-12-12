using System.Windows.Media;
using AniMan.Core.Common;
using AniMan.Localization;

namespace AniMan.ViewModels.Detail;

public sealed class StreamingBadgeViewModel
{
    public string Name { get; init; } = "";
    public string? Url { get; init; }

    /// <summary>The user's own link (a streaming override), which may point into their LAN.</summary>
    public bool IsUserLink { get; init; }
    public SolidColorBrush Background { get; init; } = new(Colors.DimGray);

    /// <summary>
    /// Clicking would open something: the same check the browser launch makes. Without it the
    /// badge is a plain label, so it does not look clickable (AM-032).
    /// </summary>
    public bool HasLink => HttpUrlGuard.IsLaunchableWebUrl(Url, IsUserLink, out _);

    /// <summary>The host the browser opens first, for the confirmation; <c>null</c> without a link.</summary>
    public string? DisplayHost => HasLink ? HttpUrlGuard.DisplayHost(Url) : null;

    /// <summary>
    /// Where the link ends up, for the tooltip: for a JustWatch redirect link the page it forwards
    /// to ("netflix.com (via JustWatch)"), otherwise the link's own host.
    /// </summary>
    public string? ToolTipText
    {
        get
        {
            if (!HasLink)
                return null;

            if (HttpUrlGuard.DisplayHost(HttpUrlGuard.JustWatchDestination(Url)) is { } destination)
                return string.Format(LocalizationManager.Culture,
                    LocalizationManager.Get("Detail_LinkViaJustWatch"), destination);

            return DisplayHost;
        }
    }

    /// <summary>
    /// A link from the data source to a host that is not a known streaming service: the user
    /// sees the real host and confirms before it opens. The user's own links never ask.
    /// </summary>
    public bool NeedsConfirmation => HasLink && !IsUserLink && !HttpUrlGuard.IsKnownStreamingUrl(Url);
}
