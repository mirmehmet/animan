using System.Diagnostics;
using AniMan.Core.Common;
using Serilog;

namespace AniMan.Navigation;

/// <summary>
/// Opens external HTTPS links or explicitly allowed home servers. OS shell association
/// failures are absorbed cleanly.
/// </summary>
public static class SafeBrowserLauncher
{
    /// <param name="allowLocalNetwork">
    /// <c>true</c> only for links the user entered themselves (streaming overrides from their
    /// own backup), which may legitimately point at a home media server.
    /// </param>
    public static bool TryOpen(string? url, bool allowLocalNetwork = false)
    {
        if (!HttpUrlGuard.IsLaunchableWebUrl(url, allowLocalNetwork, out var uri))
        {
            Log.ForContext(typeof(SafeBrowserLauncher))
                .Warning("Blocked browser launch for disallowed URL");
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.ForContext(typeof(SafeBrowserLauncher))
                .Warning(ex, "Failed to launch external browser");
            return false;
        }
    }
}

