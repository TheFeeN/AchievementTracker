using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AchievementTracker.App;

/// <summary>
/// Resolves the work area (in WPF device-independent units) of the monitor a window sits on,
/// so the unlock toast can follow the app across monitors (owner request, 0.42.1). Fail-soft:
/// any failure returns null and the caller falls back to the primary work area, which was the
/// only behavior before this existed.
/// </summary>
internal static class MonitorWorkArea
{
    [SuppressMessage("Design", "CA1031", Justification =
        "Cosmetic positioning helper; any native/interop failure must degrade to the primary work area, never surface.")]
    public static Rect? ForWindow(Window? window)
    {
        try
        {
            if (window is null) return null;
            if (PresentationSource.FromVisual(window) is not HwndSource source) return null;

            var monitor = MonitorFromWindow(source.Handle, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return null;

            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(monitor, ref info)) return null;

            // The toast lands on the same monitor as this window, so this window's
            // device transform is the right physical-to-DIP conversion for it.
            var transform = source.CompositionTarget.TransformFromDevice;
            var topLeft = transform.Transform(new Point(info.Work.Left, info.Work.Top));
            var bottomRight = transform.Transform(new Point(info.Work.Right, info.Work.Bottom));
            return new Rect(topLeft, bottomRight);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
}
