namespace OnimushaDualSense;

/// <summary>
/// Compile-time platform router for foreground-game detection. Windows uses
/// the user32 window check; Linux falls back to game-process presence.
/// </summary>
static class FocusRouter
{
#if WINDOWS
    public static bool IsGame() => global::OnimushaDualSense.Focus.IsGame();
#else
    public static bool IsGame() => PlatformLinux.IsGameFocused();
#endif
}
