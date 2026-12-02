using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WinRT.Interop;

namespace ChingSerials.App.Services;

/// <summary>
/// Centralizes Win32 per-monitor DPI queries for WinUI 3 unpackaged windows so DPI scaling logic
/// stays consistent across <see cref="Shell.MainWindow"/> and secondary tool/settings windows.
/// </summary>
internal static class WindowDpiHelper
{
    private const uint MonitorDefaultToNearest = 2;
    private const int MonitorDpiEffective = 0;

    public static double GetWindowScale(Window window)
    {
        var hwnd = WindowNative.GetWindowHandle(window);
        var dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    public static double GetDisplayScale(RectInt32 workArea)
    {
        var rect = new NativeRect
        {
            Left = workArea.X,
            Top = workArea.Y,
            Right = workArea.X + workArea.Width,
            Bottom = workArea.Y + workArea.Height,
        };
        var monitor = MonitorFromRect(ref rect, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero
            || GetDpiForMonitor(monitor, MonitorDpiEffective, out var dpiX, out _) != 0
            || dpiX == 0)
        {
            return 1.0;
        }

        return dpiX / 96.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);

    [DllImport("shcore.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
