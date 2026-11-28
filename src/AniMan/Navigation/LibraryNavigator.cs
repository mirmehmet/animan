using AniMan.Core.Domain.Enums;
using Wpf.Ui;

namespace AniMan.Navigation;

/// <summary>
/// A filter another page wants the library to open with (e.g. clicking "Action" on the
/// Stats page). 0 / null fields mean "leave unrestricted".
/// </summary>
public sealed record LibraryFilterRequest(
    MediaType MediaType, int StatusId = 0, string? Genre = null, int YearFrom = 0, int YearTo = 0);

/// <summary>
/// Opens a library page with a filter. The filter travels through <see cref="NavigationBag"/>,
/// like the detail page's arguments, instead of a static field (AM-101).
/// </summary>
public sealed class LibraryNavigator(NavigationBag bag, INavigationService navigation)
{
    public void OpenFiltered(LibraryFilterRequest request)
    {
        bag.Put(request);
        navigation.Navigate(request.MediaType == MediaType.Anime
            ? typeof(Views.Library.AnimeLibraryPage)
            : typeof(Views.Library.MangaLibraryPage));
    }

    /// <summary>The pending filter if it is for <paramref name="mediaType"/>'s page; consumed once.</summary>
    public LibraryFilterRequest? TakeFilter(MediaType mediaType) =>
        bag.Take<LibraryFilterRequest>(request => request.MediaType == mediaType);
}
