using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace RadioMixer.Services;

internal enum EnvironmentIssueKind
{
    RunningFromZipTemp,
    UncNetworkPath,
    MissingFile
}

internal sealed record EnvironmentIssue(EnvironmentIssueKind Kind, string Detail, string Message);

internal enum ConnectOutcomeKind
{
    Connected,
    AlreadyLoaded,
    LoaderWaiting,
    NoGame,
    TimedOut,
    NeedsElevation,
    WrongFolder,
    MissingFile,
    NotX64,
    ProcessExited,
    InvalidPath,
    Failed,
    Canceled
}

internal sealed record ConnectOutcome(ConnectOutcomeKind Kind, string Detail = "", int ExitCode = 0);

/// Pure process orchestration wrapper around RadioInjector.exe.
/// Keeps ONDA.exe free of remote-process memory or thread injection APIs.
internal sealed class GameConnector : IDisposable
{
    private const int DefaultWaitTimeoutSeconds = 300;
    private static readonly Regex ZipTempPattern = new(
        @"\\Temp\\(Temp\d*_|Rar\$|7z[A-Za-z0-9]|wz[0-9a-f]{4})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly SemaphoreSlim _waitGate = new(1, 1);
    private readonly object _procGate = new();
    private Process? _activeWaitProcess;
    private bool _disposed;

    public bool IsWaiting => _waitGate.CurrentCount == 0;

    internal static IReadOnlyList<EnvironmentIssue> CheckEnvironment(Workspace store)
    {
        List<EnvironmentIssue> issues = [];
        string folder = store.Folder;

        if (IsUncPath(folder))
        {
            issues.Add(new EnvironmentIssue(
                EnvironmentIssueKind.UncNetworkPath,
                folder,
                Loc.T("EnvUncPathWarning")));
        }
        else if (IsZipTempExtractionFolder(folder))
        {
            issues.Add(new EnvironmentIssue(
                EnvironmentIssueKind.RunningFromZipTemp,
                folder,
                Loc.T("EnvZipWarning")));
        }

        foreach (string file in new[] { "RadioPlugin.dll", "OndaRadioLoader.dll", "RadioInjector.exe" })
        {
            string full = Path.Combine(folder, file);
            if (!File.Exists(full))
            {
                issues.Add(new EnvironmentIssue(
                    EnvironmentIssueKind.MissingFile,
                    file,
                    Loc.F("EnvMissingFile", file)));
            }
        }

        return issues;
    }

    internal static bool IsUncPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal));

    internal static bool IsZipTempExtractionFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        string normalized;
        try { normalized = Path.GetFullPath(folder); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }

        if (ZipTempPattern.IsMatch(normalized)) return true;

        string tempRoot;
        try { tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }

        if (normalized.StartsWith(tempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            string relative = normalized[(tempRoot.Length + 1)..];
            foreach (string segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    segment.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) ||
                    segment.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public async Task<ConnectOutcome> AttachNowAsync(Workspace store, bool elevate, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested)
            return new ConnectOutcome(ConnectOutcomeKind.Canceled);

        var preflight = PreflightAndLock(store, out var bundle);
        if (preflight != null || bundle == null)
            return preflight ?? new ConnectOutcome(ConnectOutcomeKind.InvalidPath, store.Folder, 1);

        using (bundle)
        {
            if (elevate)
                return await RunElevatedAttachAsync(bundle.InjectorPath, store.Folder, ct).ConfigureAwait(false);

            return await RunStandardAsync(
                bundle.InjectorPath,
                store.Folder,
                ["--no-pause", "--quiet"],
                isWait: false,
                trackAsWait: false,
                ct).ConfigureAwait(false);
        }
    }

    public async Task<ConnectOutcome> WaitAndAttachAsync(Workspace store, CancellationToken ct, int timeoutSeconds = DefaultWaitTimeoutSeconds)
    {
        if (_disposed || ct.IsCancellationRequested)
            return new ConnectOutcome(ConnectOutcomeKind.Canceled);

        if (!await _waitGate.WaitAsync(0, ct).ConfigureAwait(false))
            return new ConnectOutcome(ConnectOutcomeKind.Canceled);

        try
        {
            var preflight = PreflightAndLock(store, out var bundle);
            if (preflight != null || bundle == null)
                return preflight ?? new ConnectOutcome(ConnectOutcomeKind.InvalidPath, store.Folder, 1);

            using (bundle)
            {
                int clamped = Math.Clamp(timeoutSeconds, 5, 3600);
                return await RunStandardAsync(
                    bundle.InjectorPath,
                    store.Folder,
                    ["--wait", "--wait-timeout", clamped.ToString(System.Globalization.CultureInfo.InvariantCulture), "--no-pause", "--quiet"],
                    isWait: true,
                    trackAsWait: true,
                    ct).ConfigureAwait(false);
            }
        }
        finally
        {
            try { _waitGate.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessCommandLineInformation = 60;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);

    [StructLayout(LayoutKind.Sequential)]
    private struct NtUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle processHandle, uint processInformationClass, IntPtr processInformation, uint processInformationLength, out uint returnLength);

    internal static string? TryGetProcessImagePath(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using SafeProcessHandle hProc = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (hProc.IsInvalid) return null;
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            if (!QueryFullProcessImageNameW(hProc, 0, buffer, ref size) || size == 0 || size >= buffer.Length)
                return null;
            return new string(buffer, 0, (int)size);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? TryGetProcessCommandLine(int pid)
    {
        if (pid <= 0) return null;
        IntPtr mem = IntPtr.Zero;
        try
        {
            using SafeProcessHandle hProc = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (hProc.IsInvalid) return null;

            uint capacity = 4096;
            mem = Marshal.AllocHGlobal((int)capacity);
            int status = NtQueryInformationProcess(hProc, ProcessCommandLineInformation, mem, capacity, out uint needed);
            if ((status == StatusInfoLengthMismatch || status == StatusBufferTooSmall || status == StatusBufferOverflow) &&
                needed > capacity && needed <= 1024u * 1024u)
            {
                Marshal.FreeHGlobal(mem);
                mem = IntPtr.Zero;
                capacity = needed;
                mem = Marshal.AllocHGlobal((int)capacity);
                status = NtQueryInformationProcess(hProc, ProcessCommandLineInformation, mem, capacity, out needed);
            }
            if (status < 0 || capacity < (uint)Marshal.SizeOf<NtUnicodeString>())
                return null;

            var us = Marshal.PtrToStructure<NtUnicodeString>(mem);
            if (us.Buffer == IntPtr.Zero || us.Length == 0 || (us.Length & 1) != 0)
                return null;

            ulong bufStart = (ulong)mem.ToInt64();
            ulong bufEnd = bufStart + capacity;
            ulong strStart = (ulong)us.Buffer.ToInt64();
            if (strStart < bufStart || strStart >= bufEnd || (bufEnd - strStart) < us.Length)
                return null;

            return Marshal.PtrToStringUni(us.Buffer, us.Length / 2);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            if (mem != IntPtr.Zero) Marshal.FreeHGlobal(mem);
        }
    }

    private static bool HasCommandLineFlagToken(string lowerCmd, string token)
    {
        int pos = 0;
        while ((pos = lowerCmd.IndexOf(token, pos, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = pos == 0 || lowerCmd[pos - 1] is ' ' or '\t' or '"';
            int end = pos + token.Length;
            bool rightOk = end == lowerCmd.Length || lowerCmd[end] is ' ' or '\t' or '"' or '=';
            if (leftOk && rightOk) return true;
            pos = end;
        }
        return false;
    }

    internal static bool IsHelperOrNonGameCommandLine(string? cmdLine)
    {
        if (string.IsNullOrWhiteSpace(cmdLine)) return false;
        string lower = cmdLine.ToLowerInvariant();
        if (lower.Contains("prepare-shaders", StringComparison.Ordinal)) return true;
        if (HasCommandLineFlagToken(lower, "--help")) return true;
        if (HasCommandLineFlagToken(lower, "--version")) return true;
        if (HasCommandLineFlagToken(lower, "--uninstall")) return true;
        if (HasCommandLineFlagToken(lower, "--self-update")) return true;
        if (lower.Contains("--type=crashpad", StringComparison.Ordinal)) return true;
        if (lower.Contains("--type=gpu-process", StringComparison.Ordinal)) return true;
        if (lower.Contains("--type=renderer", StringComparison.Ordinal)) return true;
        if (lower.Contains("--type=utility", StringComparison.Ordinal)) return true;
        if (lower.Contains("--type=zygote", StringComparison.Ordinal)) return true;
        if (lower.Contains("crashpad-handler", StringComparison.Ordinal)) return true;
        return false;
    }

    internal static bool IsHelperOrNonGameProcess(int pid) =>
        IsHelperOrNonGameCommandLine(TryGetProcessCommandLine(pid));

    private static string ReadAssemblyMetadata(string key) =>
        typeof(GameConnector).Assembly
            .GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
            .OfType<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.Ordinal))
            ?.Value?.Trim().ToLowerInvariant() ?? "";

    private static readonly string ExpectedInjectorSha256 = ReadAssemblyMetadata("RadioMixer.InjectorSha256");
    private static readonly string ExpectedLoaderSha256 = ReadAssemblyMetadata("RadioMixer.LoaderSha256");
    private static readonly string ExpectedPluginSha256 = ReadAssemblyMetadata("RadioMixer.PluginSha256");

    private sealed class VerifiedBundle(FileStream injector, FileStream loader, FileStream plugin, string injectorPath) : IDisposable
    {
        public string InjectorPath { get; } = injectorPath;
        public void Dispose()
        {
            try { injector.Dispose(); } finally { try { loader.Dispose(); } finally { plugin.Dispose(); } }
        }
    }

    private static bool HasReparseAncestor(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
        if (IsUncPath(full)) return true;

        string? root = Path.GetPathRoot(full);
        string? cur = full;
        while (!string.IsNullOrEmpty(cur) &&
               !string.Equals(cur, root, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(cur + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var attrs = File.GetAttributes(cur);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return true;
            }
            cur = Path.GetDirectoryName(cur);
        }
        return false;
    }

    private static bool IsLocalFinalPath(SafeFileHandle handle, string expectedFullPath)
    {
        var buf = new char[1024];
        uint n = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, 0);
        if (n == 0 || n >= buf.Length) return false;
        string finalPath = new(buf, 0, (int)n);
        if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return false;
        if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            finalPath = finalPath[4..];
        if (finalPath.Length < 3 || !char.IsAsciiLetter(finalPath[0]) || finalPath[1] != ':' || finalPath[2] != '\\')
            return false;
        uint driveType = GetDriveTypeW(finalPath[..3]);
        if (driveType is not (DriveFixed or DriveRemovable)) return false;
        return string.Equals(Path.GetFullPath(finalPath), Path.GetFullPath(expectedFullPath), StringComparison.OrdinalIgnoreCase);
    }

    private static bool OpenAndVerifyBinary(string path, bool expectDll, long maxBytes, string expectedSha256, out FileStream? lockedStream)
    {
        lockedStream = null;
        FileStream? fs = null;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || IsUncPath(path))
                return false;
            string fullPath = Path.GetFullPath(path);
            if (HasReparseAncestor(fullPath)) return false;

            fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!IsLocalFinalPath(fs.SafeFileHandle, fullPath)) return false;
            if (fs.Length < 1024 || fs.Length > maxBytes) return false;

            byte[] hdr = new byte[Math.Min((int)fs.Length, 4096)];
            fs.ReadExactly(hdr);
            if (BitConverter.ToUInt16(hdr, 0) != 0x5A4D) return false;
            int eLfanew = BitConverter.ToInt32(hdr, 0x3C);
            if (eLfanew < 64 || eLfanew + 26 > hdr.Length) return false;
            if (BitConverter.ToUInt32(hdr, eLfanew) != 0x00004550u) return false;
            ushort machine = BitConverter.ToUInt16(hdr, eLfanew + 4);
            ushort characteristics = BitConverter.ToUInt16(hdr, eLfanew + 22);
            ushort optMagic = BitConverter.ToUInt16(hdr, eLfanew + 24);
            if (machine != 0x8664 || optMagic != 0x020B) return false;
            if (((characteristics & 0x2000) != 0) != expectDll) return false;

            if (expectedSha256.Length > 0)
            {
                if (expectedSha256.Length != 64) return false;
                byte[] expectedBytes;
                try { expectedBytes = Convert.FromHexString(expectedSha256); }
                catch (FormatException) { return false; }
                fs.Position = 0;
                byte[] actualBytes = SHA256.HashData(fs);
                if (expectedBytes.Length != 32 || !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
                    return false;
            }
#if !DEBUG && !RADIO_MIXER_PUBLIC_BUILD
            else
            {
                return false;
            }
#endif

            lockedStream = fs;
            fs = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            fs?.Dispose();
        }
    }

    private static ConnectOutcome? PreflightAndLock(Workspace store, out VerifiedBundle? bundle)
    {
        bundle = null;
        string folder = store.Folder;
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) || IsUncPath(folder) || HasReparseAncestor(folder))
            return new ConnectOutcome(ConnectOutcomeKind.InvalidPath, folder, 1);

        string injectorCandidate = Path.GetFullPath(store.InjectorFile);
        string loaderCandidate = Path.GetFullPath(store.LoaderSourceFile);
        string pluginCandidate = Path.GetFullPath(store.PluginFile);

        if (!Path.IsPathFullyQualified(injectorCandidate) || IsUncPath(injectorCandidate))
            return new ConnectOutcome(ConnectOutcomeKind.InvalidPath, injectorCandidate, 1);

        if (!File.Exists(injectorCandidate))
            return new ConnectOutcome(ConnectOutcomeKind.MissingFile, "RadioInjector.exe", 2);
        if (!File.Exists(loaderCandidate))
            return new ConnectOutcome(ConnectOutcomeKind.MissingFile, "OndaRadioLoader.dll", 2);
        if (!File.Exists(pluginCandidate))
            return new ConnectOutcome(ConnectOutcomeKind.MissingFile, "RadioPlugin.dll", 2);

        FileStream? injectorStream = null;
        FileStream? loaderStream = null;
        FileStream? pluginStream = null;
        try
        {
            if (!OpenAndVerifyBinary(injectorCandidate, expectDll: false, 16 * 1024 * 1024, ExpectedInjectorSha256, out injectorStream) || injectorStream == null)
                return new ConnectOutcome(ConnectOutcomeKind.InvalidPath, "RadioInjector.exe", 1);
            if (!OpenAndVerifyBinary(loaderCandidate, expectDll: true, 16 * 1024 * 1024, ExpectedLoaderSha256, out loaderStream) || loaderStream == null)
                return new ConnectOutcome(ConnectOutcomeKind.InvalidPath, "OndaRadioLoader.dll", 1);
            if (!OpenAndVerifyBinary(pluginCandidate, expectDll: true, 32 * 1024 * 1024, ExpectedPluginSha256, out pluginStream) || pluginStream == null)
                return new ConnectOutcome(ConnectOutcomeKind.InvalidPath, "RadioPlugin.dll", 1);

            bundle = new VerifiedBundle(injectorStream, loaderStream, pluginStream, injectorCandidate);
            injectorStream = null;
            loaderStream = null;
            pluginStream = null;
            return null;
        }
        finally
        {
            injectorStream?.Dispose();
            loaderStream?.Dispose();
            pluginStream?.Dispose();
        }
    }

    private async Task<ConnectOutcome> RunStandardAsync(
        string injectorPath,
        string workingDirectory,
        string[] args,
        bool isWait,
        bool trackAsWait,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(injectorPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            WorkingDirectory = workingDirectory
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc == null)
                return new ConnectOutcome(ConnectOutcomeKind.Failed, "ProcessStartNull", -1);

            if (trackAsWait)
            {
                lock (_procGate) _activeWaitProcess = proc;
            }

            using var cancelReg = ct.Register(() => TryKillProcess(proc));
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

            try
            {
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(proc);
                return new ConnectOutcome(ConnectOutcomeKind.Canceled);
            }

            string stdout = "";
            try { stdout = await stdoutTask.ConfigureAwait(false); } catch { }
            try { _ = await stderrTask.ConfigureAwait(false); } catch { }

            return ParseOutcome(proc.ExitCode, stdout, isWait);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new ConnectOutcome(ConnectOutcomeKind.Canceled);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            return new ConnectOutcome(ConnectOutcomeKind.MissingFile, "RadioInjector.exe", 2);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new ConnectOutcome(ConnectOutcomeKind.Failed, ex.GetType().Name, -1);
        }
        finally
        {
            if (trackAsWait && proc != null)
            {
                lock (_procGate)
                {
                    if (ReferenceEquals(_activeWaitProcess, proc))
                        _activeWaitProcess = null;
                }
            }
            proc?.Dispose();
        }
    }

    private static async Task<ConnectOutcome> RunElevatedAttachAsync(string injectorPath, string workingDirectory, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(injectorPath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = "--no-pause --quiet",
            WorkingDirectory = workingDirectory
        };

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc == null)
                return new ConnectOutcome(ConnectOutcomeKind.Failed, "ProcessStartNull", -1);

            using var cancelReg = ct.Register(() => TryKillProcess(proc));
            try
            {
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(proc);
                return new ConnectOutcome(ConnectOutcomeKind.Canceled);
            }

            return ParseOutcome(proc.ExitCode, "", isWait: false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // User declined the Windows UAC elevation prompt.
            return new ConnectOutcome(ConnectOutcomeKind.Canceled);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            return new ConnectOutcome(ConnectOutcomeKind.MissingFile, "RadioInjector.exe", 2);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new ConnectOutcome(ConnectOutcomeKind.Failed, ex.GetType().Name, -1);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    internal static ConnectOutcome ParseOutcome(int exitCode, string? stdout, bool isWait = false)
    {
        string tokenLine = ExtractStatusLine(stdout);

        switch (exitCode)
        {
            case 0:
                if (tokenLine.StartsWith("OK:ALREADY_LOADED", StringComparison.OrdinalIgnoreCase))
                    return new ConnectOutcome(ConnectOutcomeKind.AlreadyLoaded, tokenLine, 0);
                if (tokenLine.StartsWith("OK:LOADER_WAITING", StringComparison.OrdinalIgnoreCase))
                    return new ConnectOutcome(ConnectOutcomeKind.LoaderWaiting, tokenLine, 0);
                return new ConnectOutcome(ConnectOutcomeKind.Connected, tokenLine, 0);

            case 1:
                return new ConnectOutcome(ConnectOutcomeKind.InvalidPath, tokenLine, 1);

            case 2:
            {
                string missing = "RadioPlugin.dll";
                const string prefix = "ERR:MISSING_FILE:";
                int idx = tokenLine.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string parsed = tokenLine[(idx + prefix.Length)..].Trim();
                    if (parsed.Length > 0) missing = parsed;
                }
                return new ConnectOutcome(ConnectOutcomeKind.MissingFile, missing, 2);
            }

            case 3:
                if (tokenLine.StartsWith("ERR:TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
                    (isWait && !tokenLine.StartsWith("ERR:NO_GAME", StringComparison.OrdinalIgnoreCase)))
                    return new ConnectOutcome(ConnectOutcomeKind.TimedOut, tokenLine, 3);
                return new ConnectOutcome(ConnectOutcomeKind.NoGame, tokenLine, 3);

            case 4:
            {
                string target = ExtractField(tokenLine, "name=");
                return new ConnectOutcome(ConnectOutcomeKind.NeedsElevation, target, 4);
            }

            case 5:
                return new ConnectOutcome(ConnectOutcomeKind.NotX64, tokenLine, 5);

            case 6:
            case 7:
                return new ConnectOutcome(ConnectOutcomeKind.Failed, tokenLine, exitCode);

            case 8:
                return new ConnectOutcome(ConnectOutcomeKind.ProcessExited, tokenLine, 8);

            case 9:
            {
                string loadedPath = ExtractTrailingField(tokenLine, "path=");
                return new ConnectOutcome(ConnectOutcomeKind.WrongFolder, loadedPath, 9);
            }

            default:
                return new ConnectOutcome(ConnectOutcomeKind.Failed, tokenLine, exitCode);
        }
    }

    private static string ExtractStatusLine(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return "";
        string fallback = "";
        foreach (string raw in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("OK:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("ERR:", StringComparison.OrdinalIgnoreCase))
                return line;
            if (fallback.Length == 0) fallback = line;
        }
        return fallback;
    }

    private static string ExtractField(string line, string key)
    {
        int idx = line.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";
        string tail = line[(idx + key.Length)..].Trim();
        int space = tail.IndexOf(' ');
        return space >= 0 ? tail[..space].Trim() : tail;
    }

    private static string ExtractTrailingField(string line, string key)
    {
        int idx = line.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";
        return line[(idx + key.Length)..].Trim().Trim('"');
    }

    private static void TryKillProcess(Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Process? proc;
        lock (_procGate)
        {
            proc = _activeWaitProcess;
            _activeWaitProcess = null;
        }
        TryKillProcess(proc);
        _waitGate.Dispose();
    }
}
