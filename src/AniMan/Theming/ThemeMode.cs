namespace AniMan.Theming;

/// <summary>
/// The theme the user picked. Lives with the theme code rather than the Settings view model,
/// so Theming and Settings no longer depend on each other (AM-106).
/// </summary>
public enum ThemeMode { Light, Dark, System }
