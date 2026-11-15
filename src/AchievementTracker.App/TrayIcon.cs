using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

/// <summary>
/// The system tray icon (0.55.1; owner request 17 September 2026: *"add the ability for this
/// app to be in the system tray"*). Talks to the Shell directly through <c>Shell_NotifyIcon</c>,
/// the same way the app already declares its taskbar identity and title-bar colours, so it
/// adds no package and the right-click menu is Windows' own tray-style menu (his choice of
/// three mechanisms, after a plain-English explanation).
/// <para>
/// <b>His decisions:</b> the icon is shown the whole time the app runs, like Steam's; a left
/// click or double-click opens the window; the menu is Open, Sync now, Check for updates (0.55.5) and Exit; closing the
/// window hides it here only when the Settings option is on (<see cref="CloseHides"/>); and a
/// sign-in launch starts hidden (<see cref="WindowsStartup.TrayArgument"/>).
/// </para>
/// <para>
/// The icon rides the main window's own handle: the callback messages arrive at that window
/// whether it is visible or hidden, and the hook is removed with the icon. Explorer restarting
/// broadcasts <c>TaskbarCreated</c>, on which the icon is added again. Everything here is
/// cosmetic to the tracking itself, so a Shell refusal is a Warning in the diagnostics log,
/// never a crash.
/// </para>
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    /// <summary>The window message the Shell sends for icon events (WM_APP + 1).</summary>
    internal const int CallbackMessage = 0x8000 + 1;

    internal const int MenuOpen = 1;
    internal const int MenuSyncNow = 2;
    internal const int MenuExit = 3;
    // 0.55.5. Ids are dispatch keys, not positions, so the newcomer takes the next free one.
    internal const int MenuCheckUpdates = 4;

    /// <summary>The menu, in order; a separator precedes Exit.</summary>
    internal static readonly IReadOnlyList<(int Id, string Text)> MenuItems =
    [
        (MenuOpen, "Open"),
        (MenuSyncNow, "Sync now"),
        (MenuCheckUpdates, "Check for updates"),
        (MenuExit, "Exit"),
    ];

    /// <summary>What one Shell event asks for.</summary>
    internal enum Gesture { None, Open, Menu }

    // NOTIFYICON_VERSION_4 event codes in the low word of lParam.
    private const int WmContextMenu = 0x007B;
    private const int WmLButtonDblClk = 0x0203;
    private const int NinSelect = 0x0400;
    private const int NinKeySelect = 0x0401;

    /// <summary>
    /// The gesture rule, kept pure so the runner can drive it: a select (left click, Enter or
    /// Space on the icon) or a double-click opens; a context request (right click, the menu
    /// key) shows the menu; everything else (hover, balloon events) is ignored.
    /// </summary>
    internal static Gesture Interpret(int eventCode) => eventCode switch
    {
        NinSelect or NinKeySelect or WmLButtonDblClk => Gesture.Open,
        WmContextMenu => Gesture.Menu,
        _ => Gesture.None,
    };

    /// <summary>
    /// Whether a close request hides the window to the tray instead of closing it: only while
    /// the Settings option is on and nobody has asked the app to exit (the tray menu's Exit, a
    /// Windows sign-out or shutdown, the fatal-error close).
    /// </summary>
    internal static bool CloseHides(bool closeToTray, bool exitRequested) =>
        closeToTray && !exitRequested;

    private readonly HwndSource _source;
    private readonly string _tip;
    private readonly Action _open;
    private readonly Action _syncNow;
    private readonly Action _checkUpdates;
    private readonly Action _exit;
    private readonly uint _taskbarCreated;
    private IntPtr _icon;
    private bool _shown;
    private bool _disposed;

    /// <summary>True while the Shell holds the icon.</summary>
    internal bool IsShown => _shown;

    /// <summary>
    /// Asks the Shell again (code review UIX-04, 15 November 2026): at a sign-in launch Explorer
    /// can exist but be too busy to take the icon, and nothing used to retry. True once shown.
    /// </summary>
    internal bool TryAddAgain()
    {
        Add();
        return _shown;
    }

    internal TrayIcon(HwndSource source, string tip, Action open, Action syncNow, Action checkUpdates, Action exit)
    {
        _source = source;
        _tip = tip;
        _open = open;
        _syncNow = syncNow;
        _checkUpdates = checkUpdates;
        _exit = exit;
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _source.AddHook(WndProc);
        Add();
    }

    /// <summary>The menu dispatch, separated from the native menu so a check can drive it.</summary>
    internal void Invoke(int menuId)
    {
        switch (menuId)
        {
            case MenuOpen: _open(); break;
            case MenuSyncNow: _syncNow(); break;
            case MenuCheckUpdates: _checkUpdates(); break;
            case MenuExit: _exit(); break;
        }
    }

    /// <summary>One Shell event, as the hook receives it; separated so a check can drive it.</summary>
    internal void Handle(int eventCode, int x, int y)
    {
        switch (Interpret(eventCode))
        {
            case Gesture.Open: _open(); break;
            case Gesture.Menu: ShowMenu(x, y); break;
        }
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "A tray icon is a convenience; any Shell or interop failure is logged and the app keeps running.")]
    private void Add()
    {
        if (_disposed || _shown) return;
        try
        {
            if (_icon == IntPtr.Zero) _icon = LoadAppIcon();
            var data = NewData();
            data.uFlags = NifMessage | NifIcon | NifTip | NifShowTip;
            data.uCallbackMessage = CallbackMessage;
            data.hIcon = _icon;
            data.szTip = _tip;
            if (!Shell_NotifyIconW(NimAdd, ref data))
            {
                DiagnosticLog.Current.WriteNote("Application", "Tray.Add", "The Shell refused the tray icon.");
                return;
            }
            data.uVersion = NotifyIconVersion4;
            _ = Shell_NotifyIconW(NimSetVersion, ref data);
            _shown = true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("Application", "Tray.Add", ex, severity: "Warning");
        }
    }

    private void Remove()
    {
        if (!_shown) return;
        try
        {
            var data = NewData();
            _ = Shell_NotifyIconW(NimDelete, ref data);
        }
        finally
        {
            _shown = false;
        }
    }

    private NotifyIconData NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _source.Handle,
        uID = 1,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    /// <summary>
    /// The executable's own icon (the same one the taskbar shows; the apphost carries it in
    /// Debug too), falling back to the stock application icon rather than no icon at all.
    /// </summary>
    private static IntPtr LoadAppIcon()
    {
        if (Environment.ProcessPath is { Length: > 0 } exePath)
        {
            _ = ExtractIconExW(exePath, 0, out _, out var small, 1);
            if (small != IntPtr.Zero) return small;
        }
        return LoadIconW(IntPtr.Zero, new IntPtr(IdiApplication));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed) return IntPtr.Zero;
        if (msg == CallbackMessage)
        {
            // NOTIFYICON_VERSION_4: the event in lParam's low word, the cursor in wParam.
            var eventCode = (int)(lParam.ToInt64() & 0xFFFF);
            var x = (short)(wParam.ToInt64() & 0xFFFF);
            var y = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            Handle(eventCode, x, y);
            handled = true;
        }
        else if (_taskbarCreated != 0 && msg == (int)_taskbarCreated)
        {
            _shown = false;
            Add();
        }
        return IntPtr.Zero;
    }

    [SuppressMessage("Design", "CA1031", Justification =
        "The menu is a convenience; a failure to show it must not take the app down.")]
    private void ShowMenu(int x, int y)
    {
        var menu = IntPtr.Zero;
        try
        {
            menu = CreatePopupMenu();
            if (menu == IntPtr.Zero) return;
            foreach (var (id, text) in MenuItems)
            {
                if (id == MenuExit) _ = AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
                _ = AppendMenuW(menu, MfString, new UIntPtr((uint)id), text);
            }
            _ = SetMenuDefaultItem(menu, (uint)MenuOpen, 0);
            // The documented dance: the owner must be foreground or the menu never closes
            // on an outside click, and the WM_NULL afterwards lets it close cleanly.
            _ = SetForegroundWindow(_source.Handle);
            var chosen = TrackPopupMenuEx(
                menu, TpmReturnCmd | TpmRightButton | TpmBottomAlign | TpmLeftAlign,
                x, y, _source.Handle, IntPtr.Zero);
            _ = PostMessageW(_source.Handle, 0, IntPtr.Zero, IntPtr.Zero);
            if (chosen != 0) Invoke(chosen);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.WriteException("Application", "Tray.Menu", ex, severity: "Warning");
        }
        finally
        {
            if (menu != IntPtr.Zero) _ = DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Remove();
        _source.RemoveHook(WndProc);
        if (_icon != IntPtr.Zero)
        {
            _ = DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    private const uint NimAdd = 0;
    private const uint NimDelete = 2;
    private const uint NimSetVersion = 4;
    private const uint NifMessage = 0x1;
    private const uint NifIcon = 0x2;
    private const uint NifTip = 0x4;
    private const uint NifShowTip = 0x80;
    private const uint NotifyIconVersion4 = 4;
    private const int IdiApplication = 32512;
    private const uint MfString = 0x0;
    private const uint MfSeparator = 0x800;
    private const uint TpmLeftAlign = 0x0;
    private const uint TpmRightButton = 0x2;
    private const uint TpmBottomAlign = 0x20;
    private const uint TpmReturnCmd = 0x100;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
