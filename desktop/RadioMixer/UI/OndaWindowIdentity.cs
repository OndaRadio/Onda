using System.Runtime.InteropServices;
using System.Windows;

namespace RadioMixer.UI;

internal static class OndaWindowIdentity
{
    // Keep this stable across updates and use it for any installed shortcuts.
    internal const string AppId = "ONDA.Desktop";

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-c000-000000000046");
    private static readonly Guid IidShellLinkW = new("000214f9-0000-0000-c000-000000000046");
    private static readonly Guid IidPersistFile = new("0000010b-0000-0000-c000-000000000046");
    private static readonly Guid IidPropertyStore = new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
    private static readonly Guid FmtidAppUserModel = new("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3");

    private const uint ClsctxInprocServer = 1;
    private const ushort VtLpwstr = 31;
    private const uint ShcneCreate = 0x00000002;
    private const uint ShcneUpdateItem = 0x00002000;
    private const uint ShcneUpdateDir = 0x00001000;
    private const uint ShcnfPathW = 0x0005;

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Ptr1;
        public nint Ptr2;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceFn(nint self, ref Guid riid, out nint ppv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPathFn(nint self, nint pszFile, int cch, nint pfd, uint fFlags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetStringFn(nint self, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIconLocationFn(nint self, nint pszIconPath, int cch, out int piIcon);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetIconLocationFn(nint self, [MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int LoadFileFn(nint self, [MarshalAs(UnmanagedType.LPWStr)] string fileName, uint dwMode);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SaveFileFn(nint self, [MarshalAs(UnmanagedType.LPWStr)] string fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetValueFn(nint self, ref PropertyKey key, out PropVariant pv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetValueFn(nint self, ref PropertyKey key, ref PropVariant pv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CommitFn(nint self);

    internal static void Apply(Window window)
    {
        if (window.IsVisible || Application.Current is not App { IsTestHost: false }) return;

        // Set the taskbar & SMTC identity before Show(). Register a per-user Start Menu
        // shortcut + AppUserModelId metadata so Windows 11 Quick Settings Media Controls
        // and Lock Screen display "ONDA" and its icon instead of "Unknown app".
        _ = SetCurrentProcessExplicitAppUserModelID(AppId);
        if (Environment.ProcessPath is { Length: > 0 } exePath)
            EnsureShellIdentity(exePath);
    }

    internal static void EnsureShellIdentity(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
        try
        {
            EnsureStartMenuShortcut(exePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException)
        {
            // Never block launcher startup if shell registration is restricted.
        }
    }

    private static void EnsureStartMenuShortcut(string exePath)
    {
        string programsDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrWhiteSpace(programsDir)) return;
        Directory.CreateDirectory(programsDir);
        string shortcutPath = Path.Combine(programsDir, "ONDA.lnk");
        string fullExe = Path.GetFullPath(exePath);
        string workingDir = Path.GetDirectoryName(fullExe) ?? "";
        bool existed = File.Exists(shortcutPath);

        if (existed && ShortcutMatches(shortcutPath, fullExe))
            return;

        nint shellLink = 0, propStore = 0, persistFile = 0;
        PropVariant pv = default;
        try
        {
            Guid clsid = ClsidShellLink;
            Guid iid = IidShellLinkW;
            if (CoCreateInstance(ref clsid, 0, ClsctxInprocServer, ref iid, out shellLink) < 0 || shellLink == 0)
                return;

            if (Vtbl<SetStringFn>(shellLink, 20)(shellLink, fullExe) < 0) return;
            if (workingDir.Length > 0) _ = Vtbl<SetStringFn>(shellLink, 9)(shellLink, workingDir);
            _ = Vtbl<SetStringFn>(shellLink, 7)(shellLink, "ONDA");
            _ = Vtbl<SetIconLocationFn>(shellLink, 17)(shellLink, fullExe, 0);

            propStore = QueryInterface(shellLink, IidPropertyStore);
            if (propStore == 0) return;
            var key = new PropertyKey { FmtId = FmtidAppUserModel, Pid = 5 };
            pv = new PropVariant { Vt = VtLpwstr, Ptr1 = Marshal.StringToCoTaskMemUni(AppId) };
            if (Vtbl<SetValueFn>(propStore, 6)(propStore, ref key, ref pv) < 0) return;
            if (Vtbl<CommitFn>(propStore, 7)(propStore) < 0) return;

            persistFile = QueryInterface(shellLink, IidPersistFile);
            if (persistFile == 0) return;
            if (Vtbl<SaveFileFn>(persistFile, 6)(persistFile, shortcutPath, true) < 0) return;

            SHChangeNotify(existed ? ShcneUpdateItem : ShcneCreate, ShcnfPathW, shortcutPath, 0);
            SHChangeNotify(ShcneUpdateDir, ShcnfPathW, programsDir, 0);
        }
        finally
        {
            if (pv.Vt != 0) _ = PropVariantClear(ref pv);
            SafeRelease(ref persistFile);
            SafeRelease(ref propStore);
            SafeRelease(ref shellLink);
        }
    }

    private static bool ShortcutMatches(string shortcutPath, string expectedExe)
    {
        nint shellLink = 0, persistFile = 0, propStore = 0, buf = 0;
        PropVariant pv = default;
        try
        {
            Guid clsid = ClsidShellLink;
            Guid iid = IidShellLinkW;
            if (CoCreateInstance(ref clsid, 0, ClsctxInprocServer, ref iid, out shellLink) < 0 || shellLink == 0)
                return false;

            persistFile = QueryInterface(shellLink, IidPersistFile);
            if (persistFile == 0 || Vtbl<LoadFileFn>(persistFile, 5)(persistFile, shortcutPath, 0) < 0)
                return false;

            const int maxChars = 1024;
            buf = Marshal.AllocHGlobal(maxChars * sizeof(char));
            Marshal.WriteInt16(buf, 0, 0);
            if (Vtbl<GetPathFn>(shellLink, 3)(shellLink, buf, maxChars, 0, 0) < 0)
                return false;
            string currentTarget = Marshal.PtrToStringUni(buf) ?? "";
            if (!string.Equals(currentTarget, expectedExe, StringComparison.OrdinalIgnoreCase))
                return false;

            Marshal.WriteInt16(buf, 0, 0);
            if (Vtbl<GetIconLocationFn>(shellLink, 16)(shellLink, buf, maxChars, out int iconIndex) < 0 || iconIndex != 0)
                return false;
            string currentIcon = Marshal.PtrToStringUni(buf) ?? "";
            if (!string.Equals(currentIcon, expectedExe, StringComparison.OrdinalIgnoreCase))
                return false;

            propStore = QueryInterface(shellLink, IidPropertyStore);
            if (propStore == 0) return false;
            var key = new PropertyKey { FmtId = FmtidAppUserModel, Pid = 5 };
            if (Vtbl<GetValueFn>(propStore, 5)(propStore, ref key, out pv) < 0 || pv.Vt != VtLpwstr || pv.Ptr1 == 0)
                return false;
            string currentAumid = Marshal.PtrToStringUni(pv.Ptr1) ?? "";
            return string.Equals(currentAumid, AppId, StringComparison.Ordinal);
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            if (pv.Vt != 0) _ = PropVariantClear(ref pv);
            if (buf != 0) Marshal.FreeHGlobal(buf);
            SafeRelease(ref propStore);
            SafeRelease(ref persistFile);
            SafeRelease(ref shellLink);
        }
    }

    private static T Vtbl<T>(nint comPtr, int slot) where T : Delegate
    {
        nint vtbl = Marshal.ReadIntPtr(comPtr);
        nint fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    private static nint QueryInterface(nint comPtr, Guid iid)
    {
        if (comPtr == 0) return 0;
        int hr = Vtbl<QueryInterfaceFn>(comPtr, 0)(comPtr, ref iid, out nint result);
        return hr >= 0 ? result : 0;
    }

    private static void SafeRelease(ref nint ptr)
    {
        nint value = ptr;
        ptr = 0;
        if (value == 0) return;
        try { Vtbl<ReleaseFn>(value, 2)(value); } catch (COMException) { }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, nint dwItem2);

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid, out nint ppv);

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int PropVariantClear(ref PropVariant pvar);
}
