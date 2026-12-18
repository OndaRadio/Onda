using RadioMixer.Updates;
using System.Diagnostics;
using System.Runtime.InteropServices;
namespace RadioMixer;

public partial class App : Application
{
    private Mutex? _mutex;
    private int _handlingFatal;
    internal bool IsTestHost { get; init; }
    internal Action<ContextMenu>? TestContextMenu { get; set; }

    private void RegisterUnhandledExceptionSanitizers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            if (Interlocked.Exchange(ref _handlingFatal, 1) != 0) return;
            try
            {
                MessageBox.Show(Friendly.Error(args.Exception), "ONDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { }
            try { Shutdown(1); } catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (Interlocked.Exchange(ref _handlingFatal, 1) != 0) return;
            string safeMessage = args.ExceptionObject is Exception ex ? Friendly.Error(ex) : Loc.T("OperationFailed");
            try
            {
                if (args.IsTerminating)
                    MessageBox.Show(safeMessage, "ONDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { }
            if (args.IsTerminating)
                Environment.Exit(1);
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (IsTestHost) return;
        RegisterUnhandledExceptionSanitizers();
        if (e.Args is ["--verify-installation"])
        {
            // Validate native discovery in the actual single-file distribution
            // without opening the user's profile, browser or audio device.
            try
            {
#if !RADIO_MIXER_PUBLIC_BUILD
                var decoder = NativeLibrary.Load("RadioMixer.Streaming.dll", typeof(App).Assembly, DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32);
                try
                {
                    foreach (var export in new[] { "RM_Create","RM_Renew","RM_Info","RM_Read","RM_Destroy",
                        "RM_FlacOpen","RM_FlacRead","RM_FlacSeek","RM_FlacClose","RM_FlacFrame",
                        "RM_AacOpen","RM_AacDecode","RM_AacFlush","RM_AacClose" })
                        _ = NativeLibrary.GetExport(decoder, export);
                }
                finally { NativeLibrary.Free(decoder); }
                DiscordIpc.VerifyInstallation();
#endif
                Personal.PersonalRuntime.VerifyInstallationAsync().GetAwaiter().GetResult();
                Shutdown(0);
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            { Shutdown(2); }
            catch (Exception) { Shutdown(3); }
            return;
        }
        if (!DesktopProfile.IsPrivate && LauncherUpdater.TryHandleApply(e.Args)) { Shutdown(); return; }
        // Single-instance mutex is keyed to the shared profile storage so launching ONDA
        // from two different folders cannot corrupt settings.json or RadioPlugin.json.
        if (!TryAcquireSingleInstanceMutex(Workspace.SingleInstanceMutexName(DesktopProfile.IsPrivate), out _mutex))
        {
            ActivateExistingInstance(DesktopProfile.IsPrivate);
            Shutdown();
            return;
        }
        base.OnStartup(e);
        try
        {
            var profile = new Workspace(AppContext.BaseDirectory);
            MainWindow = new MainWindow(profile);
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Friendly.Error(ex), "ONDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
        }
    }

    internal static string SingleInstanceMutexName(string appFolder, bool privateProfile, string? storageOverride = null) =>
        Workspace.SingleInstanceMutexName(privateProfile, storageOverride);

    internal static bool TryAcquireSingleInstanceMutex(string mutexName, out Mutex? mutex)
    {
        mutex = null;
        if (string.IsNullOrWhiteSpace(mutexName)) return false;
        string cleanName = mutexName.StartsWith(@"Local\", StringComparison.OrdinalIgnoreCase)
            ? mutexName[6..]
            : mutexName;
        if (cleanName.Length == 0 || cleanName.Contains('\\')) return false;
        Mutex candidate;
        bool created;
        try
        {
            var options = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true };
            candidate = new Mutex(true, cleanName, options, out created);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (created)
        {
            mutex = candidate;
            return true;
        }

        try
        {
            if (candidate.WaitOne(0, false))
            {
                mutex = candidate;
                return true;
            }
        }
        catch (AbandonedMutexException)
        {
            // Previous owner terminated without releasing; WaitOne granted ownership to us.
            mutex = candidate;
            return true;
        }

        candidate.Dispose();
        return false;
    }

    internal static bool MatchesProfileWindowTitle(string? title, bool privateProfile)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        string trimmed = title.Trim();
        bool looksPrivate = trimmed.Contains('·') ||
            trimmed.Contains("Personal", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Personale", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Personnel", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Persönlich", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Pessoal", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Link device", StringComparison.OrdinalIgnoreCase);
        return privateProfile ? looksPrivate : !looksPrivate;
    }

    private static void ActivateExistingInstance(bool privateProfile)
    {
        int currentPid = Environment.ProcessId;
        int currentSessionId;
        using (var current = Process.GetCurrentProcess())
            currentSessionId = current.SessionId;

        var processes = Process.GetProcessesByName("ONDA")
            .Concat(Process.GetProcessesByName("RadioMixer"))
            .ToArray();
        IntPtr fallbackHwnd = IntPtr.Zero;
        try
        {
            foreach (var other in processes)
            {
                try
                {
                    if (other.Id == currentPid || other.SessionId != currentSessionId) continue;
                    var hwnd = other.MainWindowHandle;
                    if (hwnd == IntPtr.Zero) continue;
                    string title = other.MainWindowTitle;
                    if (MatchesProfileWindowTitle(title, privateProfile))
                    {
                        BringWindowToFront(hwnd);
                        return;
                    }
                    if (fallbackHwnd == IntPtr.Zero && string.IsNullOrWhiteSpace(title))
                        fallbackHwnd = hwnd;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
            if (fallbackHwnd != IntPtr.Zero)
                BringWindowToFront(fallbackHwnd);
        }
        finally
        {
            foreach (var other in processes) other.Dispose();
        }
    }

    private static void BringWindowToFront(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9);
        SetForegroundWindow(hwnd);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_mutex != null)
        {
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            catch (ObjectDisposedException) { }
            _mutex.Dispose();
            _mutex = null;
        }
        base.OnExit(e);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int value);
}
