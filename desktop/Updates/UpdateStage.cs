using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Updates;

// Always update the installed launcher under its own name. The feed never chooses a target path.
internal sealed class UpdateStage
{
    internal const string DirectoryName = ".radio-update";
    internal const string WorkerName = "Apply.exe";
    internal string Root { get; }
    internal bool Legacy { get; }
    internal string Folder => Path.Combine(Root, DirectoryName);
    internal string App => Path.Combine(Root, Legacy ? Release.LegacyAppName : Release.AppName);
    internal string Attest => Path.Combine(Root, Release.AttestName);
    internal string Plugin => Path.Combine(Root, Release.PluginName);
    internal string Personal => Path.Combine(Root, Legacy ? Release.LegacyPersonalName : Release.PersonalName);
    internal string Injector => Path.Combine(Root, Release.InjectorName);
    internal string Loader => Path.Combine(Root, Release.LoaderName);
    internal string NewApp => Path.Combine(Folder, Release.LegacyAppName + ".pending");
    internal string NewAttest => Path.Combine(Folder, Release.AttestName + ".pending");
    internal string NewPlugin => Path.Combine(Folder, Release.PluginName + ".pending");
    internal string NewPersonal => Path.Combine(Folder, Release.LegacyPersonalName + ".pending");
    internal string NewInjector => Path.Combine(Folder, Release.InjectorName + ".pending");
    internal string NewLoader => Path.Combine(Folder, Release.LoaderName + ".pending");
    internal string OldApp => Path.Combine(Folder, Release.LegacyAppName + ".previous");
    internal string OldAttest => Path.Combine(Folder, Release.AttestName + ".previous");
    internal string OldPlugin => Path.Combine(Folder, Release.PluginName + ".previous");
    internal string OldPersonal => Path.Combine(Folder, Release.LegacyPersonalName + ".previous");
    internal string OldInjector => Path.Combine(Folder, Release.InjectorName + ".previous");
    internal string OldLoader => Path.Combine(Folder, Release.LoaderName + ".previous");
    internal string Worker => Path.Combine(Folder, WorkerName);
    internal string Manifest => Path.Combine(Folder, Release.Manifest);
    internal string Transaction => Path.Combine(Folder, "transaction.json");
    internal string Failed => Path.Combine(Folder, "failed");
    internal string PostUpdateMarker => Path.Combine(Folder, "post-update");
    internal bool HasAppBackup => IsFile(OldApp);
    internal bool HasBackup => IsFile(OldApp) || IsFile(OldAttest) || IsFile(OldPlugin) || IsFile(OldPersonal) ||
        IsFile(OldInjector) || IsFile(OldLoader) || IsFile(Transaction);
    internal bool HasPending => IsFile(Manifest) || IsFile(NewApp) || IsFile(NewAttest) || IsFile(NewPlugin) ||
        IsFile(NewPersonal) || IsFile(NewInjector) || IsFile(NewLoader);

    internal UpdateStage(string root, bool legacy = false)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Legacy = legacy;
    }

    private static void CheckPath(string path, bool directory = false)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) ||
            attributes.HasFlag(FileAttributes.Device) ||
            attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new InvalidDataException("Percorso di installazione non valido.");
    }

    internal static bool IsFile(string path)
    {
        try { CheckPath(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    internal FileStream Acquire()
    {
        CheckPath(Root, directory: true);
        Directory.CreateDirectory(Folder);
        CheckPath(Folder, directory: true);
        string path = Path.Combine(Folder, "busy");
        IsFile(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal FileStream? TryAcquire()
    {
        try { return Acquire(); }
        catch (IOException) { return null; }
    }

    internal void EnsureClean()
    {
        if (HasBackup)
            throw new InvalidOperationException("È presente il backup di un aggiornamento interrotto.");
    }

    internal static FileStream Open(string path)
    {
        CheckPath(path);
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    internal static void Delete(string path)
    {
        if (IsFile(path)) File.Delete(path);
    }

    internal void DiscardPending()
    {
        EnsureClean();
        Delete(Manifest);
        Delete(NewApp);
        Delete(NewAttest);
        Delete(NewPlugin);
        Delete(NewPersonal);
        Delete(NewInjector);
        Delete(NewLoader);
    }

    internal void CleanupStaleTempFiles()
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            CheckPath(Folder, directory: true);
            foreach (string entry in Directory.EnumerateFiles(Folder))
            {
                string ext = Path.GetExtension(entry);
                if (!ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".part", StringComparison.OrdinalIgnoreCase))
                    continue;
                try { Delete(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    internal void MarkPostUpdateCleanupPending(string? updatedVersion = null)
    {
        try
        {
            if (HasBackup || IsFile(Failed)) return;
            Directory.CreateDirectory(Folder);
            CheckPath(Folder, directory: true);
            string payload = IsCanonicalVersion(updatedVersion) ? updatedVersion! + "\n" : "1\n";
            string temp = Path.Combine(Folder, $".post-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(Encoding.ASCII.GetBytes(payload));
                    stream.Flush(flushToDisk: true);
                }
                IsFile(PostUpdateMarker);
                File.Move(temp, PostUpdateMarker, overwrite: true);
            }
            catch
            {
                Delete(temp);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private static bool IsCanonicalVersion(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        Version.TryParse(value, out var parsed) &&
        parsed.Revision >= 0 &&
        string.Equals(parsed.ToString(4), value, StringComparison.Ordinal);

    internal bool ConsumePostUpdateMarker() => ConsumePostUpdateMarker(out _);

    internal bool ConsumePostUpdateMarker(out string? updatedVersion)
    {
        updatedVersion = null;
        try
        {
            if (HasBackup || IsFile(Failed) || !IsFile(PostUpdateMarker)) return false;
            try
            {
                using var stream = Open(PostUpdateMarker);
                if (stream.Length is > 0 and <= 64)
                {
                    byte[] raw = new byte[stream.Length];
                    stream.ReadExactly(raw);
                    string text = Encoding.ASCII.GetString(raw).Trim();
                    if (IsCanonicalVersion(text))
                        updatedVersion = text;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            Delete(PostUpdateMarker);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            updatedVersion = null;
            return false;
        }
    }

    private static bool MatchesInstalled(string path, Artifact artifact)
    {
        if (!IsFile(path)) return false;
        try
        {
            using var file = Open(path);
            if (file.Length != artifact.Bytes) return false;
            return Artifact.Measure(file) == artifact;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal bool IncludesAttest(Release release) => release.Attest != null;
    internal bool IncludesPlugin(Release release) => release.Plugin != null && IsFile(Plugin);
    internal bool IncludesPersonal(Release release) => release.Personal != null && IsFile(Personal);
    internal bool IncludesInjector(Release release) => release.Injector != null && !MatchesInstalled(Injector, release.Injector);
    internal bool IncludesLoader(Release release) => release.Loader != null && !MatchesInstalled(Loader, release.Loader);

    internal Release Verify(UpdateChannel channel, Version current, DateTimeOffset? now = null)
    {
        EnsureClean();
        using var file = Open(Manifest);
        if (file.Length > Release.MaxManifestBytes) throw new InvalidDataException();
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        var release = SignedRelease.Verify(bytes, channel, now ?? DateTimeOffset.UtcNow);
        if (new Version(release.Version) <= LauncherUpdater.NormalizeVersion(current))
            throw new InvalidDataException("Versione già installata.");
        using var app = Open(NewApp);
        release.Launcher.Verify(app);
        if (IncludesAttest(release))
        {
            using var attest = Open(NewAttest);
            release.Attest!.Verify(attest);
        }
        if (IncludesPlugin(release))
        {
            using var plugin = Open(NewPlugin);
            release.Plugin!.Verify(plugin);
        }
        if (IncludesPersonal(release))
        {
            using var personal = Open(NewPersonal);
            release.Personal!.Verify(personal);
        }
        if (IncludesInjector(release))
        {
            using var injector = Open(NewInjector);
            release.Injector!.Verify(injector);
        }
        if (IncludesLoader(release))
        {
            using var loader = Open(NewLoader);
            release.Loader!.Verify(loader);
        }
        return release;
    }

    internal bool IsCommittedFor(UpdateChannel channel, Version current, DateTimeOffset? now = null)
    {
        if (!IsFile(Manifest)) return false;
        try
        {
            using var file = Open(Manifest);
            if (file.Length > Release.MaxManifestBytes) return false;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            var release = SignedRelease.Verify(bytes, channel, now ?? DateTimeOffset.UtcNow);
            if (new Version(release.Version) != LauncherUpdater.NormalizeVersion(current)) return false;
            if (!MatchesInstalled(App, release.Launcher)) return false;
            if (release.Attest != null && !MatchesInstalled(Attest, release.Attest)) return false;
            if (release.Plugin != null && (IsFile(Plugin) || IsFile(OldPlugin)) && !MatchesInstalled(Plugin, release.Plugin)) return false;
            if (release.Personal != null && (IsFile(Personal) || IsFile(OldPersonal)) && !MatchesInstalled(Personal, release.Personal)) return false;
            if (release.Injector != null && !MatchesInstalled(Injector, release.Injector)) return false;
            if (release.Loader != null && !MatchesInstalled(Loader, release.Loader)) return false;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException or FormatException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void DeleteBackupsAndTransaction()
    {
        Delete(OldApp);
        Delete(OldAttest);
        Delete(OldPlugin);
        Delete(OldPersonal);
        Delete(OldInjector);
        Delete(OldLoader);
        Delete(Transaction);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        internal int Size;
        internal IntPtr Bytes;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    private static byte[] TransformDpapi(byte[] input, byte[] entropy, bool encrypt)
    {
        var inputPin = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyPin = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        IntPtr entropyBlobPtr = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            var source = new DataBlob { Size = input.Length, Bytes = inputPin.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = entropy.Length, Bytes = entropyPin.AddrOfPinnedObject() };
            entropyBlobPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
            Marshal.StructureToPtr(entropyBlob, entropyBlobPtr, false);
            const uint uiForbidden = 1;
            bool ok = encrypt
                ? CryptProtectData(ref source, null, entropyBlobPtr, IntPtr.Zero, IntPtr.Zero, uiForbidden, out output)
                : CryptUnprotectData(ref source, IntPtr.Zero, entropyBlobPtr, IntPtr.Zero, IntPtr.Zero, uiForbidden, out output);
            if (!ok || output.Size is < 1 or > 65536) throw new CryptographicException();
            var result = new byte[output.Size];
            Marshal.Copy(output.Bytes, result, 0, result.Length);
            return result;
        }
        finally
        {
            inputPin.Free();
            entropyPin.Free();
            if (entropyBlobPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlobPtr);
            if (output.Bytes != IntPtr.Zero)
            {
                if (!encrypt && output.Size is > 0 and <= 65536)
                    Marshal.Copy(new byte[output.Size], 0, output.Bytes, output.Size);
                LocalFree(output.Bytes);
            }
        }
    }

    private byte[] TransactionEntropy() =>
        Encoding.UTF8.GetBytes("ONDA.UpdateTx.v1|" + Root.ToUpperInvariant());

    internal static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    private byte[] ReadManifestBytes()
    {
        using var file = Open(Manifest);
        if (file.Length <= 0 || file.Length > Release.MaxManifestBytes) throw new InvalidDataException();
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal void WriteTransaction(UpdateTransaction tx, string manifestSha256)
    {
        if (manifestSha256 is not { Length: 64 } || !manifestSha256.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("Impronta del manifest non valida.");
        Directory.CreateDirectory(Folder);
        CheckPath(Folder, directory: true);
        string temp = Path.Combine(Folder, $".tx-{Guid.NewGuid():N}.tmp");
        byte[] txBytes = JsonSerializer.SerializeToUtf8Bytes(tx, ReleaseJson.Default.UpdateTransaction);
        byte[]? plain = null;
        try
        {
            using (var ms = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(ms))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 1);
                    writer.WriteString("root", Root);
                    writer.WriteString("manifestSha256", manifestSha256);
                    writer.WritePropertyName("tx");
                    using (var txDoc = JsonDocument.Parse(txBytes))
                        txDoc.RootElement.WriteTo(writer);
                    writer.WriteEndObject();
                }
                plain = ms.ToArray();
                if (ms.TryGetBuffer(out var seg)) CryptographicOperations.ZeroMemory(seg);
            }
            byte[] cipher = TransformDpapi(plain, TransactionEntropy(), encrypt: true);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(cipher);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, Transaction, overwrite: true);
        }
        catch
        {
            Delete(temp);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(txBytes);
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    private UpdateTransaction? TryReadTransaction(string expectedManifestSha256)
    {
        if (expectedManifestSha256 is not { Length: 64 } || !expectedManifestSha256.All(char.IsAsciiHexDigitUpper))
            return null;
        if (!IsFile(Transaction)) return null;
        byte[]? plain = null;
        try
        {
            byte[] cipher;
            using (var file = Open(Transaction))
            {
                if (file.Length is < 1 or > 65536) return null;
                cipher = new byte[file.Length];
                file.ReadExactly(cipher);
            }
            plain = TransformDpapi(cipher, TransactionEntropy(), encrypt: false);
            using var doc = JsonDocument.Parse(plain, new JsonDocumentOptions { MaxDepth = 8 });
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object) return null;
            int propCount = 0;
            foreach (var _ in obj.EnumerateObject()) propCount++;
            if (propCount != 4) return null;
            if (!obj.TryGetProperty("version", out var versionProp) || versionProp.ValueKind != JsonValueKind.Number ||
                !versionProp.TryGetInt32(out int version) || version != 1)
                return null;
            if (!obj.TryGetProperty("root", out var rootProp) || rootProp.ValueKind != JsonValueKind.String ||
                !string.Equals(rootProp.GetString(), Root, StringComparison.OrdinalIgnoreCase))
                return null;
            if (!obj.TryGetProperty("manifestSha256", out var hashProp) || hashProp.ValueKind != JsonValueKind.String)
                return null;
            string? storedHash = hashProp.GetString();
            if (storedHash is not { Length: 64 } ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(storedHash), Encoding.ASCII.GetBytes(expectedManifestSha256)))
                return null;
            if (!obj.TryGetProperty("tx", out var txProp) || txProp.ValueKind != JsonValueKind.Object)
                return null;
            return txProp.Deserialize(ReleaseJson.Default.UpdateTransaction);
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal UpdateTransaction? ReadVerifiedTransaction(UpdateChannel channel, DateTimeOffset? now = null)
    {
        if (!IsFile(Manifest) || !IsFile(Transaction)) return null;
        try
        {
            byte[] manifestBytes = ReadManifestBytes();
            _ = SignedRelease.Verify(manifestBytes, channel, now ?? DateTimeOffset.UtcNow);
            return TryReadTransaction(ComputeSha256Hex(manifestBytes));
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException or FormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Artifact? InspectBackup(string backup, Artifact? recorded)
    {
        if (!IsFile(backup)) return null;
        if (recorded == null)
            throw new InvalidDataException("Backup privo di transazione autenticata.");
        using var file = Open(backup);
        recorded.Verify(file);
        return recorded;
    }

    // Recovers an interrupted installation left with .previous backups or a transaction journal.
    // Caller should hold the update lease. Returns true if recovery or post-commit cleanup ran.
    internal bool RecoverInterrupted(UpdateChannel? channel = null, Version? current = null, Func<bool>? gameOpen = null, DateTimeOffset? now = null)
    {
        if (!HasBackup) return false;
        if (gameOpen?.Invoke() == true)
            throw new InvalidOperationException("Gioco in esecuzione.");
        if (channel == null)
            throw new InvalidDataException("Canale di aggiornamento richiesto per il ripristino.");
        if (!IsFile(Manifest))
            throw new InvalidDataException("Manifest firmato mancante per il ripristino.");

        byte[] manifestBytes = ReadManifestBytes();
        _ = SignedRelease.Verify(manifestBytes, channel, now ?? DateTimeOffset.UtcNow);
        string manifestSha256 = ComputeSha256Hex(manifestBytes);

        if (current != null && IsCommittedFor(channel, current, now))
        {
            DeleteBackupsAndTransaction();
            DiscardPending();
            return true;
        }

        UpdateTransaction tx = TryReadTransaction(manifestSha256)
            ?? throw new InvalidDataException("Transazione di aggiornamento mancante o non valida.");
        Artifact? appExpected = InspectBackup(OldApp, tx.OriginalApp);
        Artifact? attestExpected = InspectBackup(OldAttest, tx.OriginalAttest);
        Artifact? personalExpected = InspectBackup(OldPersonal, tx.OriginalPersonal);
        Artifact? pluginExpected = InspectBackup(OldPlugin, tx.OriginalPlugin);
        Artifact? injectorExpected = InspectBackup(OldInjector, tx.OriginalInjector);
        Artifact? loaderExpected = InspectBackup(OldLoader, tx.OriginalLoader);

        // Verify targets can be accessed exclusively before mutating any file.
        if (appExpected != null && IsFile(App)) OpenExclusive(App, false).Dispose();
        if ((attestExpected != null || tx.CreatedAttest) && IsFile(Attest)) OpenExclusive(Attest, false).Dispose();
        if (personalExpected != null && IsFile(Personal)) OpenExclusive(Personal, true).Dispose();
        if (pluginExpected != null && IsFile(Plugin)) OpenExclusive(Plugin, false).Dispose();
        if ((injectorExpected != null || tx.CreatedInjector) && IsFile(Injector)) OpenExclusive(Injector, false).Dispose();
        if ((loaderExpected != null || tx.CreatedLoader) && IsFile(Loader)) OpenExclusive(Loader, false).Dispose();

        if (appExpected != null) Restore(OldApp, App, appExpected);
        if (attestExpected != null) Restore(OldAttest, Attest, attestExpected);
        else if (tx.CreatedAttest) Delete(Attest);
        if (personalExpected != null) Restore(OldPersonal, Personal, personalExpected, waitForExit: true);
        if (pluginExpected != null) Restore(OldPlugin, Plugin, pluginExpected);
        if (injectorExpected != null) Restore(OldInjector, Injector, injectorExpected);
        else if (tx.CreatedInjector) Delete(Injector);
        if (loaderExpected != null) Restore(OldLoader, Loader, loaderExpected);
        else if (tx.CreatedLoader) Delete(Loader);

        Delete(Transaction);
        DiscardPending();
        return true;
    }

    // The companion exits when the launcher closes its stdin. Give it time to release its own image.
    // This helper never enumerates, signals or terminates a companion process.
    private static FileStream OpenExclusive(string path, bool waitForExit)
    {
        long deadline = Environment.TickCount64 + (waitForExit ? 10000 : 0);
        while (true)
        {
            CheckPath(path);
            try { return File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(125);
            }
        }
    }

    private static Artifact Inspect(string path, bool waitForExit = false)
    {
        using var file = OpenExclusive(path, waitForExit);
        return Artifact.Measure(file);
    }

    private static void Restore(string backup, string target, Artifact original, bool waitForExit = false)
    {
        if (IsFile(backup))
        {
            using (var file = Open(backup)) original.Verify(file);
            if (IsFile(target))
            {
                if (waitForExit) OpenExclusive(target, true).Dispose();
                File.Replace(backup, target, null);
            }
            else File.Move(backup, target);
        }
        using var restored = Open(target);
        original.Verify(restored);
    }

    // Called with the update lease held. A running game, locked file or failed restart cancels the transaction.
    internal void ReplaceAndStart(Release release, Artifact originalApp, Func<bool> gameOpen, Action start)
    {
        EnsureClean();
        byte[] manifestBytes = ReadManifestBytes();
        string manifestSha256 = ComputeSha256Hex(manifestBytes);
        using (var app = Open(App)) originalApp.Verify(app);
        if (gameOpen()) throw new InvalidOperationException("Gioco in esecuzione.");
        // ONDA.exe and Onda.Attest.dll are cryptographically bound; verify both staged files before any swap.
        using (var stagedApp = Open(NewApp)) release.Launcher.Verify(stagedApp);
        bool replaceAttest = IncludesAttest(release);
        if (replaceAttest)
        {
            using var stagedAttest = Open(NewAttest);
            release.Attest!.Verify(stagedAttest);
        }
        Artifact? originalAttest = replaceAttest && IsFile(Attest) ? Inspect(Attest) : null;
        Artifact? originalPersonal = IncludesPersonal(release) ? Inspect(Personal, waitForExit: true) : null;
        Artifact? originalPlugin = IncludesPlugin(release) ? Inspect(Plugin) : null;
        bool replaceInjector = IncludesInjector(release);
        Artifact? originalInjector = replaceInjector && IsFile(Injector) ? Inspect(Injector) : null;
        if (!replaceInjector && release.Injector != null)
        {
            using var existingInjector = Open(Injector);
            release.Injector.Verify(existingInjector);
        }
        bool replaceLoader = IncludesLoader(release);
        Artifact? originalLoader = replaceLoader && IsFile(Loader) ? Inspect(Loader) : null;
        if (!replaceLoader && release.Loader != null)
        {
            using var existingLoader = Open(Loader);
            release.Loader.Verify(existingLoader);
        }
        if (originalPersonal != null && gameOpen()) throw new InvalidOperationException("Gioco in esecuzione.");
        bool createdAttest = false, createdInjector = false, createdLoader = false;
        WriteTransaction(new UpdateTransaction(
            originalApp, originalPlugin, originalPersonal, originalInjector, originalLoader,
            replaceInjector && originalInjector == null, replaceLoader && originalLoader == null,
            originalAttest, replaceAttest && originalAttest == null),
            manifestSha256);
        try
        {
            if (originalPlugin != null) File.Replace(NewPlugin, Plugin, OldPlugin);
            if (originalPersonal != null) File.Replace(NewPersonal, Personal, OldPersonal);
            if (replaceInjector)
            {
                if (originalInjector != null) File.Replace(NewInjector, Injector, OldInjector);
                else { File.Move(NewInjector, Injector); createdInjector = true; }
            }
            if (replaceLoader)
            {
                if (originalLoader != null) File.Replace(NewLoader, Loader, OldLoader);
                else { File.Move(NewLoader, Loader); createdLoader = true; }
            }
            if (replaceAttest)
            {
                if (originalAttest != null) File.Replace(NewAttest, Attest, OldAttest);
                else { File.Move(NewAttest, Attest); createdAttest = true; }
            }
            File.Replace(NewApp, App, OldApp);
            using var installedApp = Open(App);
            release.Launcher.Verify(installedApp);
            using var installedAttest = release.Attest == null ? null : Open(Attest);
            if (installedAttest != null) release.Attest!.Verify(installedAttest);
            using var installedPlugin = originalPlugin == null ? null : Open(Plugin);
            if (installedPlugin != null) release.Plugin!.Verify(installedPlugin);
            using var installedPersonal = originalPersonal == null ? null : Open(Personal);
            if (installedPersonal != null) release.Personal!.Verify(installedPersonal);
            using var installedInjector = release.Injector == null ? null : Open(Injector);
            if (installedInjector != null) release.Injector!.Verify(installedInjector);
            using var installedLoader = release.Loader == null ? null : Open(Loader);
            if (installedLoader != null) release.Loader!.Verify(installedLoader);
            // Hold the verified files read-only during process startup.
            start();
        }
        catch
        {
            try { Restore(OldApp, App, originalApp); }
            finally
            {
                try
                {
                    if (originalAttest != null) Restore(OldAttest, Attest, originalAttest);
                    else if (createdAttest) Delete(Attest);
                }
                finally
                {
                    try { if (originalPersonal != null) Restore(OldPersonal, Personal, originalPersonal, waitForExit: true); }
                    finally
                    {
                        try { if (originalPlugin != null) Restore(OldPlugin, Plugin, originalPlugin); }
                        finally
                        {
                            try
                            {
                                if (originalInjector != null) Restore(OldInjector, Injector, originalInjector);
                                else if (createdInjector) Delete(Injector);
                            }
                            finally
                            {
                                if (originalLoader != null) Restore(OldLoader, Loader, originalLoader);
                                else if (createdLoader) Delete(Loader);
                            }
                        }
                    }
                }
            }
            Delete(Transaction);
            throw;
        }

        DeleteBackupsAndTransaction();
        DiscardPending();
        CleanupStaleTempFiles();
        MarkPostUpdateCleanupPending(release.Version);
    }
}
