using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using AchievementTracker.Core.Services;

namespace AchievementTracker.App;

/// <summary>
/// Gives the Shell a stable identity for grouping and pinning this app's windows.
/// </summary>
/// <remarks>
/// Without an explicit AppUserModelID the Shell chooses identity through heuristics. In the
/// observed Debug launch through <c>dotnet run</c>, it grouped the window with <c>dotnet.exe</c> and
/// displayed that group's icon; the Explorer-launched build did not reproduce the problem.
/// <c>Window.Icon</c> supplies title-bar, taskbar-button, and Alt-Tab imagery, but was insufficient
/// under that observed grouping. The explicit ID made the grouping deterministic.
/// </remarks>
internal static class TaskbarIdentity
{
    /// <summary>
    /// Stable identity for this app. It must not change between releases — the
    /// taskbar keys pinning and grouping off this exact string.
    /// </summary>
    /// <remarks>
    /// Changed ONCE, 16 August 2026, on the owner's instruction, to match the project's
    /// published identity. The documented cost was accepted knowingly: an existing pinned
    /// taskbar shortcut carries the OLD id, so it stops grouping with the running window
    /// until it is re-pinned. That affects only installs predating this build. Do not
    /// change it again.
    /// </remarks>
    internal const string AppUserModelId = "TheFeeN_.AchievementTracker";

    /// <summary>
    /// Applies the explicit identity. Must run before any window is created,
    /// because Windows caches a window's identity when it is first shown.
    /// </summary>
    public static void Apply() => Apply(SetCurrentProcessExplicitAppUserModelID);

    [SuppressMessage("Design", "CA1031", Justification =
        "This cosmetic Shell hint runs before WPF's dispatcher exception handler and must never block application startup.")]
    internal static void Apply(Func<string, int> setIdentity)
    {
        try
        {
            var result = setIdentity(AppUserModelId);
            if (result != 0 && Marshal.GetExceptionForHR(result) is { } failure)
            {
                DiagnosticLog.Current.WriteException(
                    "Application", "TaskbarIdentity", failure, severity: "Warning");
            }
        }
        catch (Exception ex)
        {
            // Cosmetic only — never block startup over a taskbar grouping hint.
            DiagnosticLog.Current.WriteException(
                "Application", "TaskbarIdentity", ex, severity: "Warning");
        }
    }

    /// <summary>
    /// Friendly name for Shell surfaces. Fallbacks otherwise show the raw assembly name —
    /// the jump list read "AchievementTracker.App" (owner screenshot, 6 August 2026).
    /// </summary>
    internal const string DisplayName = "Achievement Tracker";

    // System.AppUserModel property keys (fmtid 9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3):
    // pid 2 = RelaunchCommand, 3 = RelaunchIconResource, 4 = RelaunchDisplayNameResource.
    internal const uint RelaunchCommandPid = 2;
    internal const uint RelaunchIconResourcePid = 3;
    internal const uint RelaunchDisplayNamePid = 4;
    private static readonly Guid AppUserModelFormatId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    /// <summary>
    /// Declares the taskbar button's relaunch command, icon, and display name on the window's
    /// property store. An explicit AppUserModelID with NO shortcut registered anywhere leaves
    /// the Shell to guess both from fallbacks — observed for two weeks as the recurring blank
    /// taskbar icon (escalated 30 July 2026; Alt-Tab was always correct because it reads
    /// <c>Window.Icon</c>) and a jump-list header showing the raw assembly name. Declaring
    /// the relaunch properties is the documented contract for exactly this configuration.
    /// Cosmetic, so every failure logs and never throws.
    /// </summary>
    public static void DeclareRelaunch(IntPtr windowHandle)
    {
        try
        {
            if (Environment.ProcessPath is not { Length: > 0 } exePath) return;
            var iid = typeof(IPropertyStore).GUID;
            var hr = SHGetPropertyStoreForWindow(windowHandle, ref iid, out var store);
            if (hr != 0)
            {
                if (Marshal.GetExceptionForHR(hr) is { } failure)
                {
                    DiagnosticLog.Current.WriteException(
                        "Application", "TaskbarIdentity.Relaunch", failure, severity: "Warning");
                }
                return;
            }
            try
            {
                SetStringValue(store, RelaunchCommandPid, $"\"{exePath}\"");
                SetStringValue(store, RelaunchIconResourcePid, $"{exePath},0");
                SetStringValue(store, RelaunchDisplayNamePid, DisplayName);
                var commit = store.Commit();
                if (commit != 0) Marshal.ThrowExceptionForHR(commit);
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch (Exception ex)
        {
            // Cosmetic only — never break a window over a taskbar hint.
            DiagnosticLog.Current.WriteException(
                "Application", "TaskbarIdentity.Relaunch", ex, severity: "Warning");
        }
    }

    /// <summary>Test seam: reads one relaunch property back from a window's store.</summary>
    internal static string? ReadRelaunchProperty(IntPtr windowHandle, uint propertyId)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(windowHandle, ref iid, out var store) != 0) return null;
        try
        {
            var key = new PropertyKey(AppUserModelFormatId, propertyId);
            var value = default(PropVariant);
            if (store.GetValue(ref key, ref value) != 0) return null;
            try
            {
                return value.VarType == VarTypeLpwstr ? Marshal.PtrToStringUni(value.Pointer) : null;
            }
            finally
            {
                _ = PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    private const ushort VarTypeLpwstr = 31; // VT_LPWSTR

    private static void SetStringValue(IPropertyStore store, uint propertyId, string value)
    {
        var key = new PropertyKey(AppUserModelFormatId, propertyId);
        var variant = new PropVariant
        {
            VarType = VarTypeLpwstr,
            Pointer = Marshal.StringToCoTaskMemUni(value),
        };
        try
        {
            var hr = store.SetValue(ref key, ref variant);
            if (hr != 0) Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            _ = PropVariantClear(ref variant);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid formatId, uint propertyId)
    {
        public Guid FormatId = formatId;
        public uint PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort VarType;
        private readonly ushort _reserved1;
        private readonly ushort _reserved2;
        private readonly ushort _reserved3;
        public IntPtr Pointer;
        private readonly IntPtr _padding;
    }

    [ComImport]
    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    // Restrict the native library lookup to System32 — shell32.dll is a Windows
    // system DLL, so this removes an avoidable DLL-search-path risk (CA5392, D-L01).
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHGetPropertyStoreForWindow(
        IntPtr hwnd, ref Guid iid, out IPropertyStore store);

    [DllImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int PropVariantClear(ref PropVariant value);
}
