using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Personal;

internal sealed record SavedLogin(string Binding, long UserId, string Country, string DisplayName, string Refresh,
    string? PkceClientId = null, bool PkceSearch = false, bool PkcePlayback = false, bool PkceWrite = false)
{
    internal bool LibraryOnly => PkceClientId != null;
    public override string ToString() => nameof(SavedLogin);
}

internal interface ILoginStore
{
    SavedLogin? Load();
    void Save(SavedLogin session);
    void Clear();
}

// DPAPI without CRYPTPROTECT_LOCAL_MACHINE binds the data to the current Windows user.
internal sealed class PersonalStore(string path, string? legacyPath = null) : ILoginStore
{
    internal const string MigrationSentinelFile = ".migrated-v1";
    private static readonly byte[] LoginEntropy = Encoding.UTF8.GetBytes("ONDA.PersonalLogin.v1");
    internal bool Exists => !IsReparsePath(path) && File.Exists(path);
    internal static PersonalStore ForCurrentUser()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string current = Path.Combine(localAppData, "OndaRadio", DesktopProfile.PersonalFolder, "login.dpapi");
        string legacy = Path.Combine(localAppData, "RadioMixer", DesktopProfile.PersonalFolder, "login.dpapi");
        TryMigrateLegacyLogin(legacy, current);
        return new(current, legacy);
    }

    private static bool IsReparsePath(string p)
    {
        try
        {
            var attrs = File.GetAttributes(p);
            return (attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return true; }
    }

    private static void AssertNoReparseAncestors(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) throw new IOException();
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException();
        string? root = Path.GetPathRoot(full);
        string? cur = full;
        while (!string.IsNullOrEmpty(cur) &&
               !string.Equals(cur, root, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(cur + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
        {
            if (IsReparsePath(cur)) throw new IOException();
            cur = Path.GetDirectoryName(cur);
        }
    }

    internal static void TryMigrateLegacyLogin(string legacyPath, string currentPath)
    {
        try
        {
            string? targetDir = Path.GetDirectoryName(currentPath);
            if (string.IsNullOrWhiteSpace(targetDir)) return;
            string? targetParent = Path.GetDirectoryName(targetDir);
            if (!string.IsNullOrWhiteSpace(targetParent) && IsReparsePath(targetParent)) return;

            var dir = Directory.CreateDirectory(targetDir);
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;

            string sentinelPath = Path.Combine(targetDir, MigrationSentinelFile);
            if (File.Exists(sentinelPath) && !IsReparsePath(sentinelPath)) return;

            if (!File.Exists(currentPath) && !Directory.Exists(currentPath) && !IsReparsePath(currentPath) && File.Exists(legacyPath))
            {
                string? legacyDir = Path.GetDirectoryName(legacyPath);
                bool legacyDirSafe = string.IsNullOrWhiteSpace(legacyDir) || (Directory.Exists(legacyDir) && !IsReparsePath(legacyDir));
                if (legacyDirSafe && !IsReparsePath(legacyPath))
                {
                    File.Copy(legacyPath, currentPath, overwrite: false);
                    try
                    {
                        var attrs = File.GetAttributes(currentPath);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(currentPath, attrs & ~FileAttributes.ReadOnly);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
                }
            }

            if (!Directory.Exists(sentinelPath) && !IsReparsePath(sentinelPath))
            {
                string temporary = Path.Combine(targetDir, Guid.NewGuid().ToString("N") + ".pending");
                try
                {
                    using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        output.Write("v1\n"u8);
                        output.Flush(true);
                    }
                    File.Move(temporary, sentinelPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { internal int Size; internal IntPtr Bytes; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    private static byte[] Transform(byte[] input, bool encrypt, byte[]? entropy)
    {
        var buffer = GCHandle.Alloc(input, GCHandleType.Pinned);
        GCHandle entropyPin = default;
        IntPtr entropyBlobPtr = IntPtr.Zero;
        Blob output = default;
        try
        {
            var source = new Blob { Size = input.Length, Bytes = buffer.AddrOfPinnedObject() };
            if (entropy is { Length: > 0 })
            {
                entropyPin = GCHandle.Alloc(entropy, GCHandleType.Pinned);
                var entropyBlob = new Blob { Size = entropy.Length, Bytes = entropyPin.AddrOfPinnedObject() };
                entropyBlobPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Blob>());
                Marshal.StructureToPtr(entropyBlob, entropyBlobPtr, false);
            }
            const uint uiForbidden = 1;
            bool ok = encrypt
                ? CryptProtectData(ref source, null, entropyBlobPtr, 0, 0, uiForbidden, out output)
                : CryptUnprotectData(ref source, 0, entropyBlobPtr, 0, 0, uiForbidden, out output);
            if (!ok || output.Size is < 1 or > 65536) throw new CryptographicException();
            var result = new byte[output.Size];
            Marshal.Copy(output.Bytes, result, 0, result.Length);
            return result;
        }
        finally
        {
            buffer.Free();
            if (entropyBlobPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlobPtr);
            if (entropyPin.IsAllocated) entropyPin.Free();
            if (output.Bytes != IntPtr.Zero)
            {
                if (!encrypt && output.Size is > 0 and <= 65536)
                    Marshal.Copy(new byte[output.Size], 0, output.Bytes, output.Size);
                LocalFree(output.Bytes);
            }
        }
    }

    public SavedLogin? Load()
    {
        AssertNoReparseAncestors(path);
        if (!File.Exists(path)) return null;
        byte[] cipher;
        using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (file.Length is < 1 or > 65536) throw new CryptographicException();
            cipher = new byte[file.Length];
            file.ReadExactly(cipher);
        }
        byte[] data;
        bool legacyUnbound = false;
        try { data = Transform(cipher, false, LoginEntropy); }
        catch (CryptographicException)
        {
            data = Transform(cipher, false, null);
            legacyUnbound = true;
        }
        try
        {
            var login = ReadProfile(data, Save);
            if (legacyUnbound && login is { UserId: > 0, Refresh.Length: > 0 })
            {
                try { Save(login); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { }
            }
            return login;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static SavedLogin? ReadProfile(ReadOnlyMemory<byte> data, Action<SavedLogin> save)
    {
        using var profile = JsonDocument.Parse(data);
        var login = profile.RootElement.Deserialize<SavedLogin>();
        // 1.0.0.7 added an optional field. Discard it without decoding its contents.
        // Rewriting uses the same atomic, per-user protected store as a normal refresh.
        if (login is { UserId: > 0, Refresh.Length: > 0 } && profile.RootElement.TryGetProperty("Audio", out _))
        {
            try { save(login); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // A read-only profile is still usable. The next normal save drops the obsolete field.
            }
        }
        return login;
    }

    public void Save(SavedLogin session)
    {
        AssertNoReparseAncestors(path);
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        if (IsReparsePath(path)) throw new IOException();
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(session);
        string temporary = Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            byte[] cipher = Transform(data, true, LoginEntropy);
            using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(cipher);
                output.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Clear()
    {
        if (File.Exists(path) && !IsReparsePath(path)) File.Delete(path);
        if (!string.IsNullOrWhiteSpace(legacyPath))
            TryDeleteLegacyFile(legacyPath);
    }

    private static void TryDeleteLegacyFile(string candidate)
    {
        try
        {
            AssertNoReparseAncestors(candidate);
            if (File.Exists(candidate) && !IsReparsePath(candidate))
                File.Delete(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }
}
