using AniMan.Core.Domain.Enums;
using AniMan.Localization;
using AniMan.Views.Detail;
using Wpf.Ui;

namespace AniMan.Navigation;

/// <summary>
/// Opens the detail page for a title; the one place that builds its navigation arguments.
/// Also knows which detail page is on screen, so closing the window can save its edits
/// (this used to be a static field on the page, AM-101).
/// </summary>
public sealed class DetailNavigator(NavigationBag bag, INavigationService navigation)
{
    private WeakReference<DetailPage>? _active;

    /// <param name="malId">MAL id; may be 0 when <paramref name="libraryItemId"/> identifies the title.</param>
    /// <param name="libraryItemId">The library entry, or <c>null</c> to look the title up (and preview it if it is not in the library).</param>
    /// <param name="backPageKey">Resource key of the page name shown on the detail page's back button.</param>
    public void Open(int malId, MediaType mediaType, int? libraryItemId, string backPageKey)
    {
        bag.Put(new DetailNavigationArgs(malId, mediaType, libraryItemId, LocalizationManager.Get(backPageKey)));
        navigation.Navigate(typeof(DetailPage));
    }

    /// <summary>The arguments of the last <see cref="Open"/>; consumed once by the detail page.</summary>
    public DetailNavigationArgs? TakeArgs() => bag.Take<DetailNavigationArgs>();

    /// <summary>The detail page currently on screen, if any.</summary>
    public DetailPage? ActivePage => _active?.TryGetTarget(out var page) == true ? page : null;

    public void PageShown(DetailPage page) => _active = new WeakReference<DetailPage>(page);

    public void PageLeft(DetailPage page)
    {
        if (ReferenceEquals(ActivePage, page))
            _active = null;
    }
}
