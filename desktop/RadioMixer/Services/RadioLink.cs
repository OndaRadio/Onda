using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace RadioMixer.Services;

internal enum PluginTrustKind
{
    Trusted,
    WrongFolder,
    VersionMismatch,
    ElevationRequired,
    UntrustedHost
}

internal sealed record PluginTrust(PluginTrustKind Kind, string Detail = "")
{
    internal static readonly PluginTrust Ok = new(PluginTrustKind.Trusted);
    internal static readonly PluginTrust Mismatch = new(PluginTrustKind.VersionMismatch);
    internal static readonly PluginTrust Elevation = new(PluginTrustKind.ElevationRequired);
    internal bool Trusted => Kind == PluginTrustKind.Trusted;
}

internal sealed record HostTrustFacts(
    uint ServerPid,
    uint CurrentPid,
    bool ProcessStillActive,
    string? ProcessImagePath,
    bool ImageHasReparsePoint,
    bool ImageOnLocalDrive,
    bool HasGuestModule,
    string? RootDir,
    bool RootHasReparsePoint,
    string? PluginLoadedPath,
    string? PluginDiskPath,
    bool PluginDiskHasReparsePoint,
    string? PluginMappedNtPath,
    string? PluginExpectedNtPath,
    byte[]? PluginDiskSha256,
    string? EmbeddedPluginSha256,
    string? PluginExpectedImageNtPath = null);

/// One request per line on the current Windows user's local pipe. Only a short-lived,
/// playback-scoped grant is sent, and only to a host running the matching radio DLL
/// with a verified guest game image.
internal sealed class RadioLink : IDisposable
{
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessVmRead = 0x0010;
    private const uint StillActive = 259;
    private const uint ListModules64Bit = 0x02;
    private const uint VolumeNameNt = 0x2;
    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;
    private const uint MemCommit = 0x1000;
    private const uint MemImage = 0x1000000;
    private const uint MemMapped = 0x40000;
    private const uint MemPrivate = 0x20000;
    private const uint PageNoAccess = 0x01;
    private const uint PageReadOnly = 0x02;
    private const uint PageGuard = 0x100;
    private const uint SecImageNoExecute = 0x11000000;
    private const uint FileMapRead = 0x0004;
    private const uint ExecProtectMask = 0x10u | 0x20u | 0x40u | 0x80u;
    private const uint ReadableOrExecProtectMask = ExecProtectMask | 0x02u | 0x04u | 0x08u;
    private const uint MinGuestImageSize = 0x04000000u;  // 64 MB
    private const uint MaxGuestImageSize = 0x40000000u;  // 1 GB
    private const uint MinGuestTextSize = 0x02000000u;   // 32 MB
    private const uint MinGuestRawTextSize = 0x01000000u; // 16 MB
    private const long MinBackingFileBytes = 0x02000000L; // 32 MB
    private const int MaxVadRegions = 8192;

    private readonly string _pipeName;
    private readonly Func<NamedPipeClientStream, PluginTrust> _trustCheck;
    private NamedPipeClientStream? _pipe;
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };
    private DateTimeOffset _nextAttempt, _renew;
    private bool _canGrant, _disposed;
    public PlayState? Current { get; private set; }
    public bool Connected => Current != null;
    internal bool HasLivePipe => _pipe is { IsConnected: true };
    internal string? ConnectedHostPath { get; private set; }
    public string Notice { get; private set; } = "";
    internal PluginTrust? LastTrust { get; private set; }
    public event Action<PlayState?>? Updated;
    public event Action<string>? Unavailable;

    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
        { "larp", "larp-znver5", "larp-alderlake", "native-vi", "darner", "vodka", "vodka-avx1", "vodka-continued", "tequila", "tequila-native", "victory", "victory-suspect", "suspect", "xcl", "foxhound", "kelvaroq", "coroq-engine", "game_scarlett_master" };

    private static readonly HashSet<string> SelfToolNames = new(StringComparer.OrdinalIgnoreCase)
        { "onda", "radiomixer", "radioinjector" };

    private static readonly HashSet<string> NonGameLauncherNames = new(StringComparer.OrdinalIgnoreCase)
        { "tequila-launcher", "vodka-launcher", "vodka-setup", "vodka-continued-launcher", "vodka-continued-setup", "meshemu-conv", "larp-launcher", "larpcity-launcher", "larp-convert", "larp-baker", "larp-shader-baker", "scarlett-gut", "native-vi-convert", "native-vi-baker", "victory-suspect-launcher", "coroq", "coroq-desktop", "coroq-cli", "coroq-watch", "coroqsetup", "onda", "radiomixer", "radioinjector" };

    internal static readonly string ExpectedPluginSha256 =
        typeof(RadioLink).Assembly
            .GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
            .OfType<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, "RadioMixer.PluginSha256", StringComparison.Ordinal))
            ?.Value?.Trim().ToLowerInvariant() ?? "";

    // Display hint only. The radio connection always verifies host path hygiene,
    // a real guest game module, and the exact mapped RadioPlugin.dll.
    internal static bool IsGameHost(string name) => Hosts.Contains(name);

    internal static bool IsNonGameLauncher(string name) =>
        !string.IsNullOrWhiteSpace(name) && NonGameLauncherNames.Contains(name);

    internal static bool IsKnownOrSelectedHost(string processName, string? configuredGamePath)
    {
        if (string.IsNullOrWhiteSpace(processName) || IsNonGameLauncher(processName)) return false;
        if (IsGameHost(processName)) return true;
        if (!string.IsNullOrWhiteSpace(configuredGamePath))
        {
            try
            {
                string selected = Path.GetFileNameWithoutExtension(configuredGamePath);
                if (!string.IsNullOrEmpty(selected) && !IsNonGameLauncher(selected) &&
                    processName.Equals(selected, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (ArgumentException) { }
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MODULEINFO
    {
        public IntPtr lpBaseOfDll;
        public uint SizeOfImage;
        public IntPtr EntryPoint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out uint pid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessId(SafeProcessHandle hProcess);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EnumProcessModulesEx(SafeProcessHandle hProcess, [Out] IntPtr[] lphModule, uint cb, out uint lpcbNeeded, uint dwFilterFlag);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetModuleInformation(SafeProcessHandle hProcess, IntPtr hModule, out MODULEINFO lpmodinfo, uint cb);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint K32GetModuleFileNameExW(SafeProcessHandle hProcess, IntPtr hModule, [Out] char[] lpFilename, uint nSize);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint K32GetMappedFileNameW(SafeProcessHandle hProcess, IntPtr lpv, [Out] char[] lpFilename, uint nSize);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMappingW(SafeFileHandle hFile, IntPtr lpAttributes, uint flProtect, uint dwMaximumSizeHigh, uint dwMaximumSizeLow, string? lpName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, nuint dwNumberOfBytesToMap);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(SafeProcessHandle hProcess, IntPtr lpBaseAddress, [Out] byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesRead);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(SafeProcessHandle hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, nuint dwLength);

    private static string? GetProcessImagePath(SafeProcessHandle hProc)
    {
        var buffer = new char[1024];
        uint size = (uint)buffer.Length;
        if (!QueryFullProcessImageNameW(hProc, 0, buffer, ref size) || size == 0 || size >= buffer.Length)
            return null;
        return new string(buffer, 0, (int)size);
    }

    private static string? ModuleFileName(SafeProcessHandle hProc, IntPtr moduleBase)
    {
        var buffer = new char[1024];
        uint n = K32GetModuleFileNameExW(hProc, moduleBase, buffer, (uint)buffer.Length);
        return n > 0 && n < buffer.Length ? new string(buffer, 0, (int)n) : null;
    }

    private static string? MappedNtPath(SafeProcessHandle hProc, IntPtr baseAddress)
    {
        var buffer = new char[1024];
        uint n = K32GetMappedFileNameW(hProc, baseAddress, buffer, (uint)buffer.Length);
        return n > 0 && n < buffer.Length ? new string(buffer, 0, (int)n) : null;
    }

    private static string? FinalNtPath(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        uint n = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, VolumeNameNt);
        return n > 0 && n < buffer.Length ? new string(buffer, 0, (int)n) : null;
    }

    internal static string? ExpectedImageSectionNtPath(SafeFileHandle fileHandle)
    {
        // After an NTFS file/directory rename (auto-update File.Replace, folder move, or Publish.ps1
        // Directory.Move), the Windows kernel CONTROL_AREA->FilePointer->FileName can retain the
        // pre-rename NT path until evicted. Mapping the verified local file with SEC_IMAGE_NO_EXECUTE
        // (no code execution) queries the exact same kernel CONTROL_AREA for GetMappedFileNameW parity.
        IntPtr hMap = CreateFileMappingW(fileHandle, IntPtr.Zero, PageReadOnly | SecImageNoExecute, 0, 0, null);
        if (hMap == IntPtr.Zero) return null;
        try
        {
            IntPtr view = MapViewOfFile(hMap, FileMapRead, 0, 0, 0);
            if (view == IntPtr.Zero) return null;
            try
            {
                using var self = new SafeProcessHandle(GetCurrentProcess(), ownsHandle: false);
                return MappedNtPath(self, view);
            }
            finally { UnmapViewOfFile(view); }
        }
        finally { CloseHandle(hMap); }
    }

    private static string? TryFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    internal static bool IsLocalFixedOrRemovableDrive(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || fullPath.Length < 3) return false;
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath.StartsWith("//", StringComparison.Ordinal))
            return false;
        if (!char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':' || fullPath[2] != '\\')
            return false;
        uint driveType = GetDriveTypeW(fullPath[..3]);
        return driveType is DriveFixed or DriveRemovable;
    }

    internal static bool HasReparsePointInPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string? full = TryFullPath(path);
        if (string.IsNullOrEmpty(full) || full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        string trimmed = Path.TrimEndingDirectorySeparator(full);
        string? root = Path.GetPathRoot(trimmed);
        string? cur = trimmed;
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
                // Non-existent segment cannot be trusted for an active image/root; fail closed on missing leaf.
                if (string.Equals(cur, trimmed, StringComparison.OrdinalIgnoreCase))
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

    private static bool IsUnderDirectory(string normalizedFilePath, string? candidateDir)
    {
        string? fullDir = TryFullPath(candidateDir);
        if (string.IsNullOrEmpty(fullDir)) return false;
        string normDir = Path.TrimEndingDirectorySeparator(fullDir);
        return normalizedFilePath.Equals(normDir, StringComparison.OrdinalIgnoreCase) ||
               normalizedFilePath.StartsWith(normDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsUntrustedHostLocation(string? exePath, string? rootDir)
    {
        string? full = TryFullPath(exePath);
        if (string.IsNullOrEmpty(full) || full.StartsWith(@"\\", StringComparison.Ordinal))
            return true;

        string stem = Path.GetFileNameWithoutExtension(full);
        if (string.IsNullOrWhiteSpace(stem) || SelfToolNames.Contains(stem))
            return true;

        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string inetCache = Environment.GetFolderPath(Environment.SpecialFolder.InternetCache);
        string[] blockedDirs =
        [
            Path.GetTempPath(),
            Environment.GetEnvironmentVariable("TEMP") ?? "",
            Environment.GetEnvironmentVariable("TMP") ?? "",
            string.IsNullOrEmpty(windowsDir) ? "" : Path.Combine(windowsDir, "Temp"),
            string.IsNullOrEmpty(localAppData) ? "" : Path.Combine(localAppData, "Temp"),
            inetCache,
            windowsDir,
            rootDir ?? ""
        ];

        foreach (string dir in blockedDirs)
        {
            if (IsUnderDirectory(full, dir))
                return true;
        }

        string lower = full.ToLowerInvariant();
        if (lower.Contains(@"\$recycle.bin\", StringComparison.Ordinal) ||
            lower.Contains(@"\inetcache\", StringComparison.Ordinal) ||
            lower.Contains(@"\temporary internet files\", StringComparison.Ordinal) ||
            lower.Contains(@"\appdata\local\temp\", StringComparison.Ordinal) ||
            lower.Contains(@"\windows\temp\", StringComparison.Ordinal))
            return true;

        return false;
    }

    private static bool IsUntrustedNtBackingPath(string? ntPath)
    {
        if (string.IsNullOrWhiteSpace(ntPath)) return false;
        if (ntPath.StartsWith(@"\Device\Mup\", StringComparison.OrdinalIgnoreCase) ||
            ntPath.StartsWith(@"\Device\LanmanRedirector\", StringComparison.OrdinalIgnoreCase) ||
            ntPath.StartsWith(@"\Device\WebDavRedirector\", StringComparison.OrdinalIgnoreCase))
            return true;
        string lower = ntPath.ToLowerInvariant();
        return lower.Contains(@"\temp\", StringComparison.Ordinal) ||
               lower.Contains(@"\tmp\", StringComparison.Ordinal) ||
               lower.Contains(@"\inetcache\", StringComparison.Ordinal) ||
               lower.Contains(@"\$recycle.bin\", StringComparison.Ordinal);
    }

    private static bool IsKnownGuestModuleName(string? moduleName)
    {
        if (string.IsNullOrWhiteSpace(moduleName)) return false;
        return moduleName.Equals("game_scarlett_master.exe", StringComparison.OrdinalIgnoreCase) ||
               moduleName.StartsWith("larp-image-", StringComparison.OrdinalIgnoreCase) ||
               moduleName.StartsWith("darner-image-", StringComparison.OrdinalIgnoreCase) ||
               moduleName.StartsWith("vodka-image-", StringComparison.OrdinalIgnoreCase) ||
               moduleName.StartsWith("tequila-image-", StringComparison.OrdinalIgnoreCase) ||
               moduleName.StartsWith("suspect-image-", StringComparison.OrdinalIgnoreCase) ||
               moduleName.StartsWith("bogdy-image-", StringComparison.OrdinalIgnoreCase) ||
               moduleName.StartsWith("coroq-image-", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool InspectPe64GuestImage(
        ReadOnlySpan<byte> hdr,
        uint reportedImageSize,
        long backingFileSize,
        bool textCommittedReadable,
        bool textCommittedExecutable,
        bool hasCodeViewPdb,
        string? moduleName,
        bool isTier1,
        out uint textRva,
        out uint textVirtSize,
        out uint sizeOfImage,
        out uint debugRva,
        out uint debugSize)
    {
        textRva = 0;
        textVirtSize = 0;
        sizeOfImage = 0;
        debugRva = 0;
        debugSize = 0;

        if (hdr.Length < 512) return false;
        if (reportedImageSize != 0 && reportedImageSize is < MinGuestImageSize or > MaxGuestImageSize)
            return false;
        if (BitConverter.ToUInt16(hdr) != 0x5A4D) return false; // MZ
        int eLfanew = BitConverter.ToInt32(hdr[0x3C..]);
        if (eLfanew < 64 || eLfanew + 264 > hdr.Length) return false;
        if (BitConverter.ToUInt32(hdr[eLfanew..]) != 0x00004550u) return false; // PE\0\0

        ushort machine = BitConverter.ToUInt16(hdr[(eLfanew + 4)..]);
        ushort numSec = BitConverter.ToUInt16(hdr[(eLfanew + 6)..]);
        ushort optSize = BitConverter.ToUInt16(hdr[(eLfanew + 20)..]);
        ushort optMagic = BitConverter.ToUInt16(hdr[(eLfanew + 24)..]);
        if (machine != 0x8664 || optMagic != 0x020B) return false; // AMD64 + PE32+

        sizeOfImage = BitConverter.ToUInt32(hdr[(eLfanew + 24 + 56)..]);
        if (sizeOfImage is < MinGuestImageSize or > MaxGuestImageSize) return false;

        if (optSize >= 112 + 7 * 8)
        {
            uint numDataDirs = BitConverter.ToUInt32(hdr[(eLfanew + 24 + 108)..]);
            if (numDataDirs > 6)
            {
                debugRva = BitConverter.ToUInt32(hdr[(eLfanew + 24 + 112 + 6 * 8)..]);
                debugSize = BitConverter.ToUInt32(hdr[(eLfanew + 24 + 112 + 6 * 8 + 4)..]);
            }
        }

        int secOff = eLfanew + 24 + optSize;
        if (numSec == 0 || numSec > 96 || secOff < 0 || secOff + numSec * 40 > hdr.Length) return false;

        uint textRawSize = 0;
        bool hasText = false;
        bool hasXbld = false;
        for (int s = 0; s < numSec; s++)
        {
            int off = secOff + s * 40;
            int nameLen = 0;
            while (nameLen < 8 && hdr[off + nameLen] != 0) nameLen++;
            string secName = Encoding.ASCII.GetString(hdr.Slice(off, nameLen));
            uint virtSize = BitConverter.ToUInt32(hdr[(off + 8)..]);
            uint virtAddr = BitConverter.ToUInt32(hdr[(off + 12)..]);
            uint rawSize = BitConverter.ToUInt32(hdr[(off + 16)..]);
            if (secName == ".text")
            {
                hasText = true;
                textRva = virtAddr;
                textVirtSize = virtSize;
                textRawSize = rawSize;
            }
            else if (secName == ".xbld")
            {
                hasXbld = true;
            }
        }

        if (!hasText || textRva == 0 || textRva >= sizeOfImage) return false;

        if (isTier1)
        {
            bool hasLargeText = Math.Max(textVirtSize, textRawSize) >= MinGuestTextSize;
            bool backingOk = backingFileSize >= MinBackingFileBytes ||
                             (backingFileSize < 0 && textRawSize >= MinGuestRawTextSize);
            bool committedOk = textCommittedReadable || textCommittedExecutable;
            bool identityOk = hasXbld || hasCodeViewPdb || IsKnownGuestModuleName(moduleName);
            return hasLargeText && backingOk && committedOk && identityOk;
        }
        else
        {
            bool hasLargeText = textVirtSize >= MinGuestTextSize && textRawSize >= MinGuestRawTextSize;
            bool identityOk = hasXbld || hasCodeViewPdb;
            return hasLargeText && textCommittedExecutable && identityOk;
        }
    }

    private static bool CheckCodeViewPdb(SafeProcessHandle hProc, IntPtr baseAddr, uint sizeOfImage, uint debugRva, uint debugSize)
    {
        if (debugRva == 0 || debugSize < 28 || debugRva >= sizeOfImage) return false;
        int toRead = (int)Math.Min(debugSize, 28u * 16u);
        byte[] dbgBuf = new byte[toRead];
        if (!ReadProcessMemory(hProc, (IntPtr)((nuint)baseAddr + debugRva), dbgBuf, (nuint)toRead, out nuint read) || read < 28)
            return false;

        int entries = (int)read / 28;
        byte[] cvBuf = new byte[512];
        for (int i = 0; i < entries; i++)
        {
            int off = i * 28;
            uint type = BitConverter.ToUInt32(dbgBuf, off + 12);
            uint sizeOfData = BitConverter.ToUInt32(dbgBuf, off + 16);
            uint addrOfRawData = BitConverter.ToUInt32(dbgBuf, off + 20);
            if (type != 2u || addrOfRawData == 0 || addrOfRawData >= sizeOfImage || sizeOfData is < 25 or > 4096)
                continue;
            int cvLen = (int)Math.Min(sizeOfData, (uint)cvBuf.Length);
            if (!ReadProcessMemory(hProc, (IntPtr)((nuint)baseAddr + addrOfRawData), cvBuf, (nuint)cvLen, out nuint cvRead) || cvRead < 25)
                continue;
            if (BitConverter.ToUInt32(cvBuf, 0) != 0x53445352u) // "RSDS"
                continue;
            int end = 24;
            int limit = (int)Math.Min(cvRead, (nuint)cvBuf.Length);
            while (end < limit && cvBuf[end] != 0) end++;
            if (end <= 24) continue;
            string pdb = Encoding.UTF8.GetString(cvBuf, 24, end - 24);
            if (pdb.Contains("game_scarlett_master", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void ProbeTextPages(SafeProcessHandle hProc, IntPtr baseAddr, uint textRva, uint textVirtSize,
        out bool committedReadable, out bool committedExecutable)
    {
        committedReadable = false;
        committedExecutable = false;
        if (textRva == 0) return;

        nuint mbiSize = (nuint)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
        bool Probe(nuint offset, out bool exec)
        {
            exec = false;
            if (VirtualQueryEx(hProc, (IntPtr)((nuint)baseAddr + offset), out var mbi, mbiSize) == 0)
                return false;
            if (mbi.State != MemCommit || (mbi.Protect & (PageNoAccess | PageGuard)) != 0)
                return false;
            if ((mbi.Protect & ReadableOrExecProtectMask) == 0)
                return false;
            exec = (mbi.Protect & ExecProtectMask) != 0;
            return true;
        }

        if (!Probe(textRva, out bool execStart)) return;
        bool execDeep = execStart;
        if (textVirtSize >= MinGuestTextSize)
        {
            // Verify deep inside .text (+16 MB) is also committed to defeat forged 4 KB headers.
            if (!Probe((nuint)textRva + MinGuestRawTextSize, out execDeep))
                return;
        }
        committedReadable = true;
        committedExecutable = execStart && execDeep;
    }

    private static bool InspectRemoteCandidate(SafeProcessHandle hProc, IntPtr baseAddr, uint reportedSize,
        string? modName, string? modWinPath, bool isTier1, byte[] hdr)
    {
        if (isTier1)
        {
            string? ntPath = MappedNtPath(hProc, baseAddr);
            if (IsUntrustedNtBackingPath(ntPath)) return false;
            if (!string.IsNullOrEmpty(modWinPath) && IsUntrustedHostLocation(modWinPath, null))
                return false;
        }

        if (!ReadProcessMemory(hProc, baseAddr, hdr, (nuint)hdr.Length, out nuint nRead) || nRead < 512)
            return false;

        int readLen = (int)Math.Min(nRead, (nuint)hdr.Length);
        var span = hdr.AsSpan(0, readLen);

        long backingFileSize = -1;
        if (isTier1 && !string.IsNullOrEmpty(modWinPath) && TryFullPath(modWinPath) is { } fullModPath &&
            !fullModPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            try
            {
                var info = new FileInfo(fullModPath);
                if (info.Exists) backingFileSize = info.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }

        // First parse headers optimistically (assuming committed & PDB check pending) to get .text RVA and debug directory.
        if (!InspectPe64GuestImage(span, reportedSize, backingFileSize,
                textCommittedReadable: true, textCommittedExecutable: true,
                hasCodeViewPdb: true, moduleName: modName, isTier1: isTier1,
                out uint textRva, out uint textVirtSize, out uint sizeOfImage, out uint debugRva, out uint debugSize))
            return false;

        ProbeTextPages(hProc, baseAddr, textRva, textVirtSize, out bool committedReadable, out bool committedExecutable);
        if (isTier1 ? !(committedReadable || committedExecutable) : !committedExecutable)
            return false;

        // Fast check without reading PDB; if header lacks .xbld (and nameHint for Tier 1), probe CodeView PDB.
        if (InspectPe64GuestImage(span, reportedSize, backingFileSize,
                committedReadable, committedExecutable, hasCodeViewPdb: false, modName, isTier1,
                out _, out _, out _, out _, out _))
            return true;

        bool hasPdb = CheckCodeViewPdb(hProc, baseAddr, sizeOfImage, debugRva, debugSize);
        return hasPdb && InspectPe64GuestImage(span, reportedSize, backingFileSize,
            committedReadable, committedExecutable, hasCodeViewPdb: true, modName, isTier1,
            out _, out _, out _, out _, out _);
    }

    private static bool HasGuestModule(SafeProcessHandle hProc, IntPtr mainModuleBase, IntPtr[] modules, int moduleCount)
    {
        byte[] hdr = new byte[4096];
        var checkedBases = new HashSet<IntPtr>();
        uint modInfoSize = (uint)Marshal.SizeOf<MODULEINFO>();

        // Tier 1: Enumerated 64-bit modules (including [0] for direct game_scarlett_master.exe).
        for (int i = 0; i < moduleCount; i++)
        {
            IntPtr modBase = modules[i];
            if (modBase == IntPtr.Zero || !checkedBases.Add(modBase)) continue;
            if (!K32GetModuleInformation(hProc, modBase, out var modInfo, modInfoSize)) continue;
            if (modInfo.SizeOfImage is < MinGuestImageSize or > MaxGuestImageSize) continue;

            string? modPath = ModuleFileName(hProc, modBase);
            string? modName = string.IsNullOrEmpty(modPath) ? null : Path.GetFileName(modPath);
            if (InspectRemoteCandidate(hProc, modBase, modInfo.SizeOfImage, modName, modPath, isTier1: true, hdr))
                return true;
        }

        // Tier 2: Bounded VirtualQueryEx VAD scan (up to 8192 regions) for manual-mapped portals.
        nuint mbiSize = (nuint)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
        nuint addr = 0;
        for (int region = 0; region < MaxVadRegions; region++)
        {
            if (VirtualQueryEx(hProc, (IntPtr)addr, out var mbi, mbiSize) == 0)
                break;

            nuint regionBase = (nuint)mbi.BaseAddress;
            nuint regionSize = mbi.RegionSize;
            if (regionSize == 0 || regionBase > nuint.MaxValue - regionSize)
                break;
            nuint nextAddr = regionBase + regionSize;

            if (mbi.State == MemCommit &&
                mbi.BaseAddress == mbi.AllocationBase &&
                mbi.BaseAddress != IntPtr.Zero &&
                mbi.BaseAddress != mainModuleBase &&
                (mbi.Type is MemImage or MemMapped or MemPrivate) &&
                (mbi.Protect & (PageNoAccess | PageGuard)) == 0 &&
                (mbi.Protect & ReadableOrExecProtectMask) != 0 &&
                checkedBases.Add(mbi.BaseAddress))
            {
                if (InspectRemoteCandidate(hProc, mbi.BaseAddress, reportedSize: 0, modName: null, modWinPath: null, isTier1: false, hdr))
                    return true;
            }

            if (nextAddr <= addr) break;
            addr = nextAddr;
        }

        return false;
    }

    internal static PluginTrust EvaluateHostPolicy(HostTrustFacts facts)
    {
        if (facts.ServerPid == 0 || facts.ServerPid > int.MaxValue || !facts.ProcessStillActive)
            return PluginTrust.Mismatch;
        if (facts.ServerPid == facts.CurrentPid)
            return new PluginTrust(PluginTrustKind.UntrustedHost, "self");
        if (string.IsNullOrWhiteSpace(facts.ProcessImagePath))
            return PluginTrust.Mismatch;

        string procName = Path.GetFileNameWithoutExtension(facts.ProcessImagePath);
        if (!facts.ImageOnLocalDrive || facts.ImageHasReparsePoint ||
            IsUntrustedHostLocation(facts.ProcessImagePath, facts.RootDir))
            return new PluginTrust(PluginTrustKind.UntrustedHost, procName);

        if (!facts.HasGuestModule)
            return new PluginTrust(PluginTrustKind.UntrustedHost, procName);

        if (string.IsNullOrWhiteSpace(facts.RootDir) || facts.RootHasReparsePoint)
            return PluginTrust.Mismatch;
        string? normRoot = TryFullPath(facts.RootDir);
        if (string.IsNullOrEmpty(normRoot) || normRoot.StartsWith(@"\\", StringComparison.Ordinal))
            return PluginTrust.Mismatch;
        string rootDir = Path.TrimEndingDirectorySeparator(normRoot);
        string expectedDll = Path.GetFullPath(Path.Combine(rootDir, "RadioPlugin.dll"));

        if (string.IsNullOrWhiteSpace(facts.PluginLoadedPath))
            return PluginTrust.Mismatch;
        string? normLoaded = TryFullPath(facts.PluginLoadedPath);
        if (string.IsNullOrEmpty(normLoaded) || normLoaded.StartsWith(@"\\", StringComparison.Ordinal))
            return new PluginTrust(PluginTrustKind.WrongFolder, facts.PluginLoadedPath);
        string? loadedDir = Path.GetDirectoryName(normLoaded);
        if (string.IsNullOrEmpty(loadedDir) ||
            !Path.TrimEndingDirectorySeparator(loadedDir).Equals(rootDir, StringComparison.OrdinalIgnoreCase) ||
            !normLoaded.Equals(expectedDll, StringComparison.OrdinalIgnoreCase))
            return new PluginTrust(PluginTrustKind.WrongFolder, normLoaded);

        if (string.IsNullOrWhiteSpace(facts.PluginDiskPath) || facts.PluginDiskHasReparsePoint ||
            !string.Equals(TryFullPath(facts.PluginDiskPath), expectedDll, StringComparison.OrdinalIgnoreCase))
            return PluginTrust.Mismatch;

        if (string.IsNullOrEmpty(facts.PluginMappedNtPath) || string.IsNullOrEmpty(facts.PluginExpectedNtPath))
            return PluginTrust.Mismatch;
        bool ntPathMatches = facts.PluginMappedNtPath.Equals(facts.PluginExpectedNtPath, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(facts.PluginExpectedImageNtPath) &&
             facts.PluginMappedNtPath.Equals(facts.PluginExpectedImageNtPath, StringComparison.OrdinalIgnoreCase));
        if (!ntPathMatches)
            return PluginTrust.Mismatch;

        if (facts.PluginDiskSha256 is not { Length: 32 })
            return PluginTrust.Mismatch;

        if (!string.IsNullOrEmpty(facts.EmbeddedPluginSha256))
        {
            if (facts.EmbeddedPluginSha256.Length != 64)
                return PluginTrust.Mismatch;
            byte[] embeddedBytes;
            try { embeddedBytes = Convert.FromHexString(facts.EmbeddedPluginSha256); }
            catch (FormatException) { return PluginTrust.Mismatch; }
            if (embeddedBytes.Length != 32 || !CryptographicOperations.FixedTimeEquals(facts.PluginDiskSha256, embeddedBytes))
                return PluginTrust.Mismatch;
        }

        return PluginTrust.Ok;
    }

    public RadioLink(Workspace store) : this(DesktopProfile.PlaybackPipe, stream => EvaluatePluginTrust(stream, store.Folder, store.GameFile, store.Prefs.VodkaModsPath)) { }
    public RadioLink(string root) : this(DesktopProfile.PlaybackPipe, stream => EvaluatePluginTrust(stream, root, null, null)) { }
    internal RadioLink(string name, Func<NamedPipeClientStream, bool> trusted)
        : this(name, stream => trusted(stream) ? PluginTrust.Ok : PluginTrust.Mismatch) { }
    internal RadioLink(string name, Func<NamedPipeClientStream, PluginTrust> trustCheck)
    {
        _pipeName = name;
        _trustCheck = trustCheck;
    }

    internal static PluginTrust EvaluatePluginTrust(NamedPipeClientStream stream, string root, string? gamePath, string? modsPath)
    {
        _ = gamePath;
        _ = modsPath;
        try
        {
            if (!GetNamedPipeServerProcessId(stream.SafePipeHandle, out uint id))
                return PluginTrust.Mismatch;
            if (id == 0 || id > int.MaxValue)
                return PluginTrust.Mismatch;
            uint currentPid = (uint)Environment.ProcessId;
            if (id == currentPid)
                return new PluginTrust(PluginTrustKind.UntrustedHost, "self");

            using SafeProcessHandle hProc = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, id);
            if (hProc.IsInvalid)
                return Marshal.GetLastWin32Error() == 5 ? PluginTrust.Elevation : PluginTrust.Mismatch;

            if (GetProcessId(hProc) != id)
                return PluginTrust.Mismatch;
            if (!GetExitCodeProcess(hProc, out uint exitCode) || exitCode != StillActive)
                return PluginTrust.Mismatch;

            string? imagePath = GetProcessImagePath(hProc);
            if (string.IsNullOrWhiteSpace(imagePath))
                return PluginTrust.Mismatch;

            string? normRoot = TryFullPath(root);
            string? rootDir = string.IsNullOrEmpty(normRoot) ? null : Path.TrimEndingDirectorySeparator(normRoot);

            bool localDrive = IsLocalFixedOrRemovableDrive(imagePath);
            bool imageReparse = HasReparsePointInPath(imagePath);
            if (!localDrive || imageReparse || IsUntrustedHostLocation(imagePath, rootDir))
                return new PluginTrust(PluginTrustKind.UntrustedHost, Path.GetFileNameWithoutExtension(imagePath));

            IntPtr[] modules = new IntPtr[512];
            if (!K32EnumProcessModulesEx(hProc, modules, (uint)(modules.Length * IntPtr.Size), out uint needed, ListModules64Bit))
                return Marshal.GetLastWin32Error() == 5 ? PluginTrust.Elevation : PluginTrust.Mismatch;
            int count = (int)(needed / (uint)IntPtr.Size);
            if (count > modules.Length)
            {
                modules = new IntPtr[Math.Min(count, 4096)];
                if (!K32EnumProcessModulesEx(hProc, modules, (uint)(modules.Length * IntPtr.Size), out needed, ListModules64Bit))
                    return Marshal.GetLastWin32Error() == 5 ? PluginTrust.Elevation : PluginTrust.Mismatch;
                count = Math.Min((int)(needed / (uint)IntPtr.Size), modules.Length);
            }
            if (count <= 0)
                return PluginTrust.Mismatch;

            IntPtr mainModuleBase = modules[0];
            bool hasGuest = HasGuestModule(hProc, mainModuleBase, modules, count);
            if (!hasGuest)
                return new PluginTrust(PluginTrustKind.UntrustedHost, Path.GetFileNameWithoutExtension(imagePath));

            IntPtr pluginBase = IntPtr.Zero;
            string? pluginLoadedPath = null;
            for (int i = 0; i < count; i++)
            {
                string? modPath = ModuleFileName(hProc, modules[i]);
                if (!string.IsNullOrEmpty(modPath) &&
                    Path.GetFileName(modPath).Equals("RadioPlugin.dll", StringComparison.OrdinalIgnoreCase))
                {
                    pluginBase = modules[i];
                    pluginLoadedPath = modPath;
                    break;
                }
            }

            if (string.IsNullOrEmpty(rootDir) || rootDir.StartsWith(@"\\", StringComparison.Ordinal))
                return PluginTrust.Mismatch;
            bool rootReparse = HasReparsePointInPath(rootDir);
            string dll = Path.GetFullPath(Path.Combine(rootDir, "RadioPlugin.dll"));
            bool dllReparse = HasReparsePointInPath(dll);

            string? expectedNt = null;
            string? expectedImageNt = null;
            byte[]? expectedHash = null;
            string? mappedNt = pluginBase != IntPtr.Zero ? MappedNtPath(hProc, pluginBase) : null;

            if (!rootReparse && !dllReparse && File.Exists(dll))
            {
                using var expected = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (expected.Length > 0)
                {
                    expectedNt = FinalNtPath(expected.SafeFileHandle);
                    expectedHash = SHA256.HashData(expected);
                    if (!string.IsNullOrEmpty(mappedNt) && !string.IsNullOrEmpty(expectedNt) &&
                        !mappedNt.Equals(expectedNt, StringComparison.OrdinalIgnoreCase))
                    {
                        expectedImageNt = ExpectedImageSectionNtPath(expected.SafeFileHandle);
                    }
                }
            }

            var facts = new HostTrustFacts(
                ServerPid: id,
                CurrentPid: currentPid,
                ProcessStillActive: true,
                ProcessImagePath: imagePath,
                ImageHasReparsePoint: imageReparse,
                ImageOnLocalDrive: localDrive,
                HasGuestModule: hasGuest,
                RootDir: rootDir,
                RootHasReparsePoint: rootReparse,
                PluginLoadedPath: pluginLoadedPath,
                PluginDiskPath: dll,
                PluginDiskHasReparsePoint: dllReparse,
                PluginMappedNtPath: mappedNt,
                PluginExpectedNtPath: expectedNt,
                PluginDiskSha256: expectedHash,
                EmbeddedPluginSha256: ExpectedPluginSha256,
                PluginExpectedImageNtPath: expectedImageNt);

            return EvaluateHostPolicy(facts);
        }
        catch (UnauthorizedAccessException) { return PluginTrust.Elevation; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or NotSupportedException) { }
        return PluginTrust.Mismatch;
    }

    private static string FormatTrustFailure(PluginTrust trust) => trust.Kind switch
    {
        PluginTrustKind.ElevationRequired => Loc.T("RadioElevationRequired"),
        PluginTrustKind.WrongFolder => Loc.F("RadioWrongFolder", string.IsNullOrEmpty(trust.Detail) ? "RadioPlugin.dll" : trust.Detail),
        PluginTrustKind.UntrustedHost => Loc.F("RadioUntrustedHost", string.IsNullOrEmpty(trust.Detail) ? "?" : trust.Detail),
        _ => Loc.T("RadioVersionMismatch")
    };

    private void Disconnect()
    {
        _pipe?.Dispose(); _pipe = null; _canGrant = false; _renew = default;
        ConnectedHostPath = null;
        _nextAttempt = DateTimeOffset.UtcNow.AddSeconds(1.7);
        if (Current != null) { Current = null; Updated?.Invoke(null); }
    }

    private static string? TryReadPipeServerImagePath(NamedPipeClientStream pipe)
    {
        try
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint id) || id == 0 || id > int.MaxValue)
                return null;
            using SafeProcessHandle hProc = OpenProcess(ProcessQueryInformation, false, id);
            if (hProc.IsInvalid) return null;
            return GetProcessImagePath(hProc);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<PlayState> Exchange(object command, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        var pipe = _pipe ?? throw new IOException();
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(command, _json);
        byte[] msg = new byte[jsonBytes.Length + 1];
        try
        {
            if (msg.Length > 2048) throw new HumanError(Loc.T("TooManyTracks"));
            Buffer.BlockCopy(jsonBytes, 0, msg, 0, jsonBytes.Length);
            msg[^1] = (byte)'\n';
            await pipe.WriteAsync(msg, limit.Token);
            await pipe.FlushAsync(limit.Token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(jsonBytes);
            CryptographicOperations.ZeroMemory(msg);
        }

        byte[] response = new byte[16384];
        try
        {
            int used = 0;
            while (used < response.Length)
            {
                var n = await pipe.ReadAsync(response.AsMemory(used), limit.Token);
                if (n == 0) throw new EndOfStreamException();
                used += n;
                int nl = Array.IndexOf(response, (byte)'\n', 0, used);
                if (nl < 0) continue;
                var parsed = JsonSerializer.Deserialize<PlayState>(response.AsSpan(0, nl), _json);
                if (parsed?.V != 1 || parsed.Volume is < 0 or > 100 || parsed.PositionMs < 0 || parsed.DurationMs < 0)
                    throw new IOException();
                return parsed;
            }
            throw new IOException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(response);
        }
    }

    public async Task Poll(MixerApi api, CancellationToken lifetime, bool deviceOnly = false)
    {
        if (_disposed || DateTimeOffset.UtcNow < _nextAttempt || !await _io.WaitAsync(0, lifetime)) return;
        try
        {
            lifetime.ThrowIfCancellationRequested();
            if (_pipe == null)
            {
                _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
                await _pipe.ConnectAsync(200, lifetime);
                var trust = await Task.Run(() => _trustCheck(_pipe), lifetime);
                lifetime.ThrowIfCancellationRequested();
                LastTrust = trust;
                _canGrant = trust.Trusted;
                if (!_canGrant)
                {
                    Disconnect();
                    string message = FormatTrustFailure(trust);
                    if (Notice != message) Unavailable?.Invoke(message);
                    Notice = message; return;
                }
                ConnectedHostPath = TryReadPipeServerImagePath(_pipe);
            }
            var state = await Exchange(new { cmd = "state" }, lifetime);
            lifetime.ThrowIfCancellationRequested();
            // Mode changes take effect at the next game start. A device-only
            // session never requests or transfers a streaming grant.
            if (state.DeviceOnly != deviceOnly || deviceOnly &&
                (state.StationId != Workspace.LocalStationId || state.RequiresAuth || state.Authorized))
            {
                Disconnect();
                var message = Loc.T("RestartWithPlugin");
                if (Notice != message) Unavailable?.Invoke(message);
                Notice = message;
                return;
            }
            Notice = "";
            if (state.RequiresAuth)
            {
                if (Current?.Authorized == true && !state.Authorized) _renew = default;
                if (!api.SignedIn) Notice = Loc.T("SignInForGameRadio");
                else if (api.LibraryOnly) Notice = Loc.T("AllowPlaybackFromProfile");
                else if (!api.CanAuthorizeRadio) Notice = Loc.T("CheckProtectedService");
                else if (DateTimeOffset.UtcNow >= _renew)
                {
                    if (!_canGrant) { Disconnect(); return; }
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime); timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        var grant = await api.GetGrant(timeout.Token);
                        lifetime.ThrowIfCancellationRequested();
                        if (!_canGrant) { Disconnect(); return; }
                        state = await Exchange(new { cmd = "authorize", token = grant.Token, origin = grant.Origin }, lifetime);
                        if (state.Ok && state.Authorized) _renew = grant.RenewAfter;
                        else { Notice = Loc.T("PluginServiceChanged"); _renew = DateTimeOffset.UtcNow.AddSeconds(12); }
                    }
                    catch (Exception ex) when (ex is HttpRequestException or HumanError or OperationCanceledException)
                    {
                        lifetime.ThrowIfCancellationRequested();
                        Notice = Friendly.Error(ex); _renew = DateTimeOffset.UtcNow.AddSeconds(12);
                    }
                }
                else if (!state.Authorized) Notice = Loc.T("WaitingForRadioAuthorization");
            }
            lifetime.ThrowIfCancellationRequested();
            Current = state; Updated?.Invoke(state);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or UnauthorizedAccessException or JsonException or ObjectDisposedException or InvalidOperationException)
        { Disconnect(); }
        finally { _io.Release(); }
    }

    public Task Send(object command, CancellationToken ct) => SendOnce(command, ct, false);

    // The launcher can finish committing a new song a moment before the
    // audio worker sees it. Only retry this specific response. A newer
    // selection must win, and the pipe stays free for state polls and pause.
    internal async Task<bool> SendLocalSelection(object command, CancellationToken ct, Func<bool> current)
    {
        for (int attempt = 0; current(); ++attempt)
        {
            if (await SendOnce(command, ct, attempt < 4)) return true;
            await Task.Delay(250 + attempt * 100, ct);
        }
        return false;
    }

    private async Task<bool> SendOnce(object command, CancellationToken ct, bool retryLocal)
    {
        if (!Connected || _disposed) throw new HumanError(Loc.T("InGameRadioDisconnected"));
        await _io.WaitAsync(ct);
        try
        {
            var state = await Exchange(command, ct);
            if (!state.Ok && retryLocal && state.Error == "local_pending") return false;
            if (!state.Ok) throw new HumanError(state.Error switch
            {
                "local_pending" => Loc.T("LocalTrackMissing"),
                "local_restart" => Loc.T("RestartForStations"),
                "authorization_required" => Loc.T("SignInToControlRadio"),
                "slow_down" => Loc.T("WaitForTrackChange"),
                "station_offline" => Loc.T("TuneInToStation"),
                _ => Loc.T("PluginRejectedCommand")
            });
            Current = state; Updated?.Invoke(state);
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or ObjectDisposedException)
        { Disconnect(); throw new HumanError(Loc.T("GameConnectionLost")); }
        finally { _io.Release(); }
    }

    public async Task Reset(CancellationToken ct)
    {
        await _io.WaitAsync(ct);
        try
        {
            if (Current?.Authorized == true && _pipe != null)
            {
                try { await Exchange(new { cmd = "logout" }, ct); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or ObjectDisposedException or HumanError) { }
            }
            Disconnect();
        }
        finally { _io.Release(); }
    }

    public void Dispose() { _disposed = true; Disconnect(); }
}
