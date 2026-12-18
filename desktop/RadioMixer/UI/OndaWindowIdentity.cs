using System.Runtime.InteropServices;
using System.Windows;

namespace RadioMixer.UI;

internal static class OndaWindowIdentity
{
    // Keep this stable across updates and use it for any installed shortcuts.
    private const string AppId = "ONDA.Desktop";

    internal static void Apply(Window window)
    {
        if (window.IsVisible || Application.Current is not App { IsTestHost: false }) return;

        // Set the taskbar identity before Show(). WPF and the executable already
        // share the same multi-size icon. If the shell declines, keep its default.
        _ = SetCurrentProcessExplicitAppUserModelID(AppId);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}
