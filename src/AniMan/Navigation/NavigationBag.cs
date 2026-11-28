namespace AniMan.Navigation;

/// <summary>
/// Hands arguments to the page being navigated to: WPF-UI creates and shows pages without
/// parameters, so the caller puts them here and the page takes them when it is shown.
/// Used on the UI thread only.
/// </summary>
public sealed class NavigationBag
{
    private object? _payload;

    public void Put(object data) => _payload = data;

    /// <summary>
    /// Takes the payload when it is a <typeparamref name="T"/> (and matches); anything else is
    /// left for the page it was meant for.
    /// </summary>
    public T? Take<T>(Func<T, bool>? match = null) where T : class
    {
        if (_payload is not T value || (match is not null && !match(value)))
            return null;
        _payload = null;
        return value;
    }
}
