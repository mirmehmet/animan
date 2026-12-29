using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace AniMan;

internal static class WindowPlacement
{
    private const int WmSysCommand = 0x0112, ScKeyMenu = 0xF100, VkSpace = 0x20;

    // Only Alt+Space. Other menu accelerators and window commands pass through.
    internal static bool IsSystemMenuRequest(int message, nint command, nint key) =>
        message == WmSysCommand && (command & 0xFFF0) == ScKeyMenu && key == VkSpace;

    internal static void ShowSystemMenu(nint handle, Window window, double titleHeight)
    {
        var anchor = window.PointToScreen(new Point(0, titleHeight));
        if (TryGetBounds(handle, out _, out var work))
        {
            anchor.X = Math.Clamp(anchor.X, work.Left, work.Right - 1);
            anchor.Y = Math.Clamp(anchor.Y, work.Top, work.Bottom - 1);
        }

        // ShowSystemMenu takes screen coordinates in device-independent units.
        var dpi = VisualTreeHelper.GetDpi(window);
        SystemCommands.ShowSystemMenu(window, new Point(anchor.X / dpi.DpiScaleX, anchor.Y / dpi.DpiScaleY));
    }

    internal static void EnsureTitleBarVisible(nint handle, Window window)
    {
        if (!TryGetBounds(handle, out var bounds, out var work)) return;
        var (x, y) = CorrectPosition(bounds, work, VisualTreeHelper.GetDpi(window).DpiScaleX);
        if (x != bounds.Left || y != bounds.Top)
            SetWindowPos(handle, 0, x, y, 0, 0, NoSize | NoZOrder | NoActivate);
    }

    private static bool TryGetBounds(nint handle, out Bounds bounds, out Bounds work)
    {
        work = default;
        if (!GetWindowRect(handle, out bounds)) return false;

        // A tall window can have its title on a different display from most of its body.
        var topEdge = bounds;
        topEdge.Bottom = topEdge.Top + 1;
        var monitor = MonitorFromRect(ref topEdge, MonitorDefaultToNull);
        if (monitor == 0)
            monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info)) return false;
        work = info.Work;
        return work.Right > work.Left && work.Bottom > work.Top;
    }

    internal static (int X, int Y) CorrectPosition(Bounds window, Bounds work, double scale)
    {
        var width = window.Right - window.Left;
        var height = window.Bottom - window.Top;
        // Preserve spanning windows if 96 DIPs of title remain accessible outside the caption buttons.
        const double buttonWidth = 144, gripWidth = 96, gripHeight = 32;
        var grip = Math.Min(window.Right - buttonWidth * scale, work.Right) - Math.Max(window.Left, work.Left);
        if (window.Top >= work.Top && window.Top + gripHeight * scale <= work.Bottom && grip >= gripWidth * scale)
            return (window.Left, window.Top);

        return (Math.Clamp(window.Left, work.Left, Math.Max(work.Left, work.Right - width)),
                Math.Clamp(window.Top, work.Top, Math.Max(work.Top, work.Bottom - height)));
    }

    private const uint MonitorDefaultToNull = 0, MonitorDefaultToNearest = 2;
    private const uint NoSize = 1, NoZOrder = 4, NoActivate = 16;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Bounds
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Bounds Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetWindowRect(nint hwnd, out Bounds rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromRect(ref Bounds rect, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
