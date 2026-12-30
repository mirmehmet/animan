using System.Windows.Media;
using AniMan.Core.Common;

namespace AniMan.ViewModels.Detail;

public sealed class StreamingBadgeViewModel
{
    public string Name { get; init; } = "";
    public string? Url { get; init; }

    /// <summary>A direct user override, which may point into the user's LAN.</summary>
    public bool IsUserLink { get; init; }
    public SolidColorBrush Background { get; init; } = new(Colors.DimGray);

    /// <summary>
    /// Clicking would open something: the same check the browser launch makes. Without it the
    /// badge is a plain label, so it does not look clickable (AM-032).
    /// </summary>
    public bool HasLink => HttpUrlGuard.IsLaunchableWebUrl(Url, IsUserLink, out _);

    /// <summary>Show the protocol and port for local servers, including imported overrides.</summary>
    public string? DisplayHost
    {
        get
        {
            if (!HttpUrlGuard.IsLaunchableWebUrl(Url, IsUserLink, out var uri)) return null;
            if (IsUserLink && !HttpUrlGuard.IsSafeExternalHost(uri))
                return uri.GetLeftPart(UriPartial.Authority);
            return HttpUrlGuard.DisplayHost(Url);
        }
    }

    // Overrides can originate in a backup. Only known HTTPS platforms skip the prompt.
    public bool NeedsConfirmation => HasLink && !HttpUrlGuard.IsKnownStreamingUrl(Url);
}
