using System.Buffers;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace RadioMixer.Updates;

internal sealed class UpdateFeed(UpdateChannel channel, HttpClient http, Func<DateTimeOffset>? clock = null)
{
    internal const int MaxRedirects = 5;
    internal const int MaxZipEntries = 256;
    internal const long MaxTotalExtractedBytes = 384L * 1024 * 1024;
    private const long MaxNonBinaryEntryBytes = 1024L * 1024;

    private DateTimeOffset UtcNow => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxResponseHeadersLength = 32
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private async Task<HttpResponseMessage> OpenAsync(string relative, long? expected, CancellationToken token)
    {
        var uri = new Uri(channel.Root, relative);
        if (!channel.Root.IsBaseOf(uri)) throw new InvalidDataException();
        var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentEncoding.Count != 0 ||
            response.RequestMessage?.RequestUri != uri ||
            (headers.ContentLength is long length && (expected is long size ? length != size : length > Release.MaxManifestBytes)))
        {
            response.Dispose();
            throw new HttpRequestException("Risposta del canale non valida.");
        }
        return response;
    }

    private async Task<HttpResponseMessage?> TryOpenOptionalManifestAsync(string relative, CancellationToken token)
    {
        var uri = new Uri(channel.Root, relative);
        if (!channel.Root.IsBaseOf(uri)) throw new InvalidDataException();
        var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound && response.RequestMessage?.RequestUri == uri)
        {
            response.Dispose();
            return null;
        }
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentEncoding.Count != 0 ||
            response.RequestMessage?.RequestUri != uri ||
            (headers.ContentLength is long length && length > Release.MaxManifestBytes))
        {
            response.Dispose();
            throw new HttpRequestException("Risposta del canale non valida.");
        }
        return response;
    }

    private async Task<(Release Release, byte[] Manifest)> ReadManifestResponseAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[Release.MaxManifestBytes + 1];
        int count = 0;
        while (count < bytes.Length)
        {
            int n = await body.ReadAsync(bytes.AsMemory(count), token).ConfigureAwait(false);
            if (n == 0) break;
            count += n;
        }
        var data = bytes[..count];
        return (SignedRelease.Verify(data, channel, UtcNow), data);
    }

    internal async Task<(Release Release, byte[] Manifest)> ReadAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var v2 = await TryOpenOptionalManifestAsync(Release.ManifestV2, limit.Token).ConfigureAwait(false);
        if (v2 != null)
            return await ReadManifestResponseAsync(v2, limit.Token).ConfigureAwait(false);
        using var v1 = await OpenAsync(Release.Manifest, null, limit.Token).ConfigureAwait(false);
        return await ReadManifestResponseAsync(v1, limit.Token).ConfigureAwait(false);
    }

    private async Task FetchAsync(string relative, string local, Artifact artifact,
        Action<long> report, CancellationToken token)
    {
        using var response = await OpenAsync(relative, artifact.Bytes, token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long written = 0;
            while (true)
            {
                int n = await body.ReadAsync(buffer, token).ConfigureAwait(false);
                if (n == 0) break;
                written += n;
                if (written > artifact.Bytes) throw new InvalidDataException();
                sha.AppendData(buffer, 0, n);
                await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                report(written);
            }
            if (written != artifact.Bytes || !HashMatches(sha.GetHashAndReset(), artifact.Sha256))
                throw new InvalidDataException("Impronta del pacchetto non valida.");
            await output.FlushAsync(token).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool IsRedirectStatus(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool HashMatches(byte[] actualHash, string expectedHex)
    {
        byte[] expected = Convert.FromHexString(expectedHex);
        return CryptographicOperations.FixedTimeEquals(actualHash, expected);
    }

    private async Task<HttpResponseMessage> OpenPackageAsync(ReleasePackage package, CancellationToken token)
    {
        package.Validate(channel);
        Uri currentUri = ReleasePackage.ValidatePackageUri(package.Url, channel);

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri != currentUri)
            {
                response.Dispose();
                throw new InvalidDataException("Reindirizzamento del pacchetto non previsto.");
            }
            if (IsRedirectStatus(response.StatusCode))
            {
                Uri? location = response.Headers.Location;
                string? rawLocation = response.Headers.TryGetValues("Location", out var locValues)
                    ? locValues.FirstOrDefault()
                    : location?.OriginalString;
                response.Dispose();
                if (hop >= MaxRedirects)
                    throw new InvalidDataException("Troppi reindirizzamenti durante il download del pacchetto.");
                if (location == null || string.IsNullOrWhiteSpace(rawLocation))
                    throw new InvalidDataException("Reindirizzamento del pacchetto privo di destinazione.");
                if (ReleasePackage.HasUnsafeRawPath(rawLocation))
                    throw new InvalidDataException("Reindirizzamento del pacchetto verso un percorso non consentito.");
                Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (!ReleasePackage.IsAllowedRedirectTarget(nextUri, channel, rawLocation))
                    throw new InvalidDataException("Reindirizzamento del pacchetto verso un host non consentito.");
                currentUri = nextUri;
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var status = response.StatusCode;
                response.Dispose();
                throw new HttpRequestException($"Risposta HTTP {(int)status} durante il download del pacchetto.", null, status);
            }
            var headers = response.Content.Headers;
            if (headers.ContentEncoding.Count != 0)
            {
                response.Dispose();
                throw new InvalidDataException("Codifica del contenuto del pacchetto non consentita.");
            }
            if (headers.ContentLength is long contentLength &&
                (contentLength != package.Size || contentLength > ReleasePackage.MaxPackageBytes))
            {
                response.Dispose();
                throw new InvalidDataException("Dimensione dichiarata del pacchetto non valida.");
            }
            return response;
        }
        throw new InvalidDataException("Troppi reindirizzamenti durante il download del pacchetto.");
    }

    private async Task<long> DownloadPackageZipAsync(UpdateStage stage, Release release, ReleasePackage package,
        IProgress<double>? progress, Action<long, long>? onByteProgress, Action? onVerifying, CancellationToken token)
    {
        long total = package.Size;
        int lastPercent = -1;
        void Report(long bytes)
        {
            onByteProgress?.Invoke(bytes, total);
            int percent = total > 0 ? (int)Math.Min(99, 100L * bytes / total) : 0;
            if (percent > lastPercent)
            {
                lastPercent = percent;
                progress?.Report(percent / 100d);
            }
        }

        string tempZip = Path.Combine(stage.Folder, $".package-{Guid.NewGuid():N}.part");
        try
        {
            Report(0);
            using var response = await OpenPackageAsync(package, token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var zipFile = new FileStream(tempZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                long written = 0;
                while (true)
                {
                    int n = await body.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (n == 0) break;
                    written += n;
                    if (written > package.Size || written > ReleasePackage.MaxPackageBytes)
                        throw new InvalidDataException("Dimensione del pacchetto ZIP oltre il limite consentito.");
                    sha.AppendData(buffer, 0, n);
                    await zipFile.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                    Report(written);
                }
                if (written != package.Size)
                    throw new InvalidDataException("Dimensione del pacchetto ZIP non corrispondente.");
                if (!HashMatches(sha.GetHashAndReset(), package.Sha256))
                    throw new InvalidDataException("Impronta SHA-256 del pacchetto ZIP non valida.");
                await zipFile.FlushAsync(token).ConfigureAwait(false);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }

            // Only open the ZIP archive AFTER exact size and ECDSA-signed package SHA-256 match!
            onVerifying?.Invoke();
            zipFile.Position = 0;
            using var archive = new ZipArchive(zipFile, ZipArchiveMode.Read, leaveOpen: true);
            await ExtractVerifiedPackageEntriesAsync(archive, stage, release, token).ConfigureAwait(false);
            return total;
        }
        finally
        {
            UpdateStage.Delete(tempZip);
        }
    }

    private sealed record ZipBinaryTarget(Artifact Artifact, long MaxBytes, string? DestinationPath, bool Required);

    private static async Task ExtractVerifiedPackageEntriesAsync(ZipArchive archive, UpdateStage stage,
        Release release, CancellationToken token)
    {
        if (archive.Entries.Count == 0 || archive.Entries.Count > MaxZipEntries)
            throw new InvalidDataException("Archivio di aggiornamento non valido.");

        var targets = new Dictionary<string, ZipBinaryTarget>(StringComparer.OrdinalIgnoreCase)
        {
            [Release.AppName] = new(release.Launcher, Release.MaxLauncherBytes, stage.NewApp, Required: true)
        };
        if (release.Attest != null)
        {
            bool stageAttest = stage.IncludesAttest(release);
            targets[Release.AttestName] = new(release.Attest, Release.MaxAttestBytes,
                stageAttest ? stage.NewAttest : null, Required: stageAttest);
        }
        if (release.Plugin != null)
        {
            bool stagePlugin = stage.IncludesPlugin(release);
            targets[Release.PluginName] = new(release.Plugin, Release.MaxPluginBytes,
                stagePlugin ? stage.NewPlugin : null, Required: stagePlugin);
        }
        if (release.Personal != null)
        {
            bool stagePersonal = stage.IncludesPersonal(release);
            targets[Release.PersonalName] = new(release.Personal, Release.MaxPersonalBytes,
                stagePersonal ? stage.NewPersonal : null, Required: stagePersonal);
        }
        if (release.Injector != null)
        {
            bool stageInjector = stage.IncludesInjector(release);
            targets[Release.InjectorName] = new(release.Injector, Release.MaxInjectorBytes,
                stageInjector ? stage.NewInjector : null, Required: stageInjector);
        }
        if (release.Loader != null)
        {
            bool stageLoader = stage.IncludesLoader(release);
            targets[Release.LoaderName] = new(release.Loader, Release.MaxLoaderBytes,
                stageLoader ? stage.NewLoader : null, Required: stageLoader);
        }

        var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extractedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalExtracted = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                string normalized = ValidateZipEntryPathAndAttributes(entry, seenEntries);
                if (normalized.EndsWith('/'))
                {
                    if (!IsAllowedDistributionDirectory(normalized) || entry.Length != 0)
                        throw new InvalidDataException("Cartella non consentita nell'archivio di aggiornamento.");
                    continue;
                }

                if (!normalized.Contains('/') && targets.TryGetValue(normalized, out var target))
                {
                    if (entry.Length <= 0 || entry.Length > target.MaxBytes || entry.Length != target.Artifact.Bytes)
                        throw new InvalidDataException("Dimensione del file nell'archivio non valida.");
                    await ExtractAndVerifyEntryAsync(entry, target, buffer, () => totalExtracted,
                        delta => totalExtracted += delta, token).ConfigureAwait(false);
                    extractedNames.Add(normalized);
                    continue;
                }

                if (IsAllowedNonBinaryDistributionEntry(normalized))
                {
                    if (entry.Length < 0 || entry.Length > MaxNonBinaryEntryBytes)
                        throw new InvalidDataException("Dimensione di un file informativo nell'archivio non valida.");
                    continue;
                }

                throw new InvalidDataException("File non consentito nell'archivio di aggiornamento.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        foreach (var pair in targets)
        {
            if (pair.Value.Required && !extractedNames.Contains(pair.Key))
                throw new InvalidDataException("Archivio di aggiornamento incompleto.");
        }
    }

    private static string ValidateZipEntryPathAndAttributes(ZipArchiveEntry entry, HashSet<string> seenEntries)
    {
        string rawName = entry.FullName;
        if (string.IsNullOrWhiteSpace(rawName) || rawName.Length > 260)
            throw new InvalidDataException("Nome voce nell'archivio non valido.");
        foreach (char c in rawName)
        {
            if (c == '\0' || char.IsControl(c) || c == ':')
                throw new InvalidDataException("Nome voce nell'archivio non valido.");
        }
        if (rawName.StartsWith('/') || rawName.StartsWith('\\'))
            throw new InvalidDataException("Percorso assoluto non consentito nell'archivio.");

        int unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
        bool isUnixSymlink = (unixMode & 0xF000) == 0xA000;
        bool isWindowsReparse = (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0;
        if (isUnixSymlink || isWindowsReparse)
            throw new InvalidDataException("Collegamento simbolico non consentito nell'archivio.");

        string normalized = rawName.Replace('\\', '/');
        bool isDirectory = normalized.EndsWith('/');
        string trimmed = isDirectory ? normalized.TrimEnd('/') : normalized;
        if (trimmed.Length == 0)
            throw new InvalidDataException("Nome voce nell'archivio non valido.");

        foreach (string segment in trimmed.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                throw new InvalidDataException("Attraversamento di percorso non consentito nell'archivio.");
        }

        if (!seenEntries.Add(normalized))
            throw new InvalidDataException("Voce duplicata nell'archivio di aggiornamento.");

        return normalized;
    }

    private static bool IsAllowedDistributionDirectory(string normalized)
    {
        if (!normalized.StartsWith("Licenses/", StringComparison.OrdinalIgnoreCase))
            return false;
        int slashes = 0;
        foreach (char c in normalized)
            if (c == '/') slashes++;
        return slashes is 1 or 2;
    }

    private static bool IsAllowedNonBinaryDistributionEntry(string normalized)
    {
        if (normalized.Equals("README.txt", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("RadioPlugin.defaults.json", StringComparison.OrdinalIgnoreCase))
            return true;
        if (normalized.StartsWith("Licenses/", StringComparison.OrdinalIgnoreCase) &&
            normalized.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            int slashes = 0;
            foreach (char c in normalized)
                if (c == '/') slashes++;
            return slashes is 1 or 2;
        }
        return false;
    }

    private static async Task ExtractAndVerifyEntryAsync(ZipArchiveEntry entry, ZipBinaryTarget target,
        byte[] buffer, Func<long> getTotalExtracted, Action<long> addTotalExtracted, CancellationToken token)
    {
        await using var source = entry.Open();
        FileStream? output = target.DestinationPath != null
            ? new FileStream(target.DestinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan)
            : null;
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long written = 0;
            while (true)
            {
                int n = await source.ReadAsync(buffer, token).ConfigureAwait(false);
                if (n == 0) break;
                written += n;
                if (written > target.Artifact.Bytes || written > target.MaxBytes ||
                    getTotalExtracted() + written > MaxTotalExtractedBytes)
                    throw new InvalidDataException("Dimensione decompressa del file oltre il limite consentito.");
                sha.AppendData(buffer, 0, n);
                if (output != null)
                    await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
            }
            if (written != target.Artifact.Bytes || !HashMatches(sha.GetHashAndReset(), target.Artifact.Sha256))
                throw new InvalidDataException("Impronta SHA-256 del file estratto non valida.");
            if (output != null)
                await output.FlushAsync(token).ConfigureAwait(false);
            addTotalExtracted(written);
        }
        finally
        {
            if (output != null)
                await output.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static long ComputeExpectedDownloadBytes(UpdateStage stage, Release release)
    {
        if (release.Package != null) return release.Package.Size;
        var attest = stage.IncludesAttest(release) ? release.Attest : null;
        var plugin = stage.IncludesPlugin(release) ? release.Plugin : null;
        var personal = stage.IncludesPersonal(release) ? release.Personal : null;
        var injector = stage.IncludesInjector(release) ? release.Injector : null;
        var loader = stage.IncludesLoader(release) ? release.Loader : null;
        return release.Launcher.Bytes + (attest?.Bytes ?? 0) + (plugin?.Bytes ?? 0) +
            (personal?.Bytes ?? 0) + (injector?.Bytes ?? 0) + (loader?.Bytes ?? 0);
    }

    private async Task<long> DownloadChannelBinariesAsync(UpdateStage stage, Release release,
        IProgress<double>? progress, Action<long, long>? onByteProgress, CancellationToken token)
    {
        var attest = stage.IncludesAttest(release) ? release.Attest : null;
        var plugin = stage.IncludesPlugin(release) ? release.Plugin : null;
        var personal = stage.IncludesPersonal(release) ? release.Personal : null;
        var injector = stage.IncludesInjector(release) ? release.Injector : null;
        var loader = stage.IncludesLoader(release) ? release.Loader : null;
        long total = release.Launcher.Bytes + (attest?.Bytes ?? 0) + (plugin?.Bytes ?? 0) +
            (personal?.Bytes ?? 0) + (injector?.Bytes ?? 0) + (loader?.Bytes ?? 0);
        int lastPercent = -1;
        void Report(long bytes)
        {
            onByteProgress?.Invoke(bytes, total);
            int percent = total > 0 ? (int)Math.Min(99, 100L * bytes / total) : 0;
            if (percent > lastPercent)
            {
                lastPercent = percent;
                progress?.Report(percent / 100d);
            }
        }

        long completed = 0;
        Report(0);
        await FetchAsync($"{release.Version}/{Release.LegacyAppName}", stage.NewApp, release.Launcher,
            n => Report(completed + n), token).ConfigureAwait(false);
        completed += release.Launcher.Bytes;
        if (attest != null)
        {
            await FetchAsync($"{release.Version}/{Release.AttestName}", stage.NewAttest, attest,
                n => Report(completed + n), token).ConfigureAwait(false);
            using (var stagedAttest = UpdateStage.Open(stage.NewAttest))
                attest.Verify(stagedAttest);
            completed += attest.Bytes;
        }
        if (plugin != null)
        {
            await FetchAsync($"{release.Version}/{Release.PluginName}", stage.NewPlugin, plugin,
                n => Report(completed + n), token).ConfigureAwait(false);
            completed += plugin.Bytes;
        }
        if (personal != null)
        {
            await FetchAsync($"{release.Version}/{Release.LegacyPersonalName}", stage.NewPersonal, personal,
                n => Report(completed + n), token).ConfigureAwait(false);
            completed += personal.Bytes;
        }
        if (injector != null)
        {
            await FetchAsync($"{release.Version}/{Release.InjectorName}", stage.NewInjector, injector,
                n => Report(completed + n), token).ConfigureAwait(false);
            completed += injector.Bytes;
        }
        if (loader != null)
        {
            await FetchAsync($"{release.Version}/{Release.LoaderName}", stage.NewLoader, loader,
                n => Report(completed + n), token).ConfigureAwait(false);
            completed += loader.Bytes;
        }
        return total;
    }

    private static void VerifyAllStagedBinaries(UpdateStage stage, Release release)
    {
        using (var app = UpdateStage.Open(stage.NewApp))
            release.Launcher.Verify(app);
        if (stage.IncludesAttest(release))
        {
            using var attest = UpdateStage.Open(stage.NewAttest);
            release.Attest!.Verify(attest);
        }
        if (stage.IncludesPlugin(release))
        {
            using var plugin = UpdateStage.Open(stage.NewPlugin);
            release.Plugin!.Verify(plugin);
        }
        if (stage.IncludesPersonal(release))
        {
            using var personal = UpdateStage.Open(stage.NewPersonal);
            release.Personal!.Verify(personal);
        }
        if (stage.IncludesInjector(release))
        {
            using var injector = UpdateStage.Open(stage.NewInjector);
            release.Injector!.Verify(injector);
        }
        if (stage.IncludesLoader(release))
        {
            using var loader = UpdateStage.Open(stage.NewLoader);
            release.Loader!.Verify(loader);
        }
    }

    internal Task DownloadAsync(UpdateStage stage, Release release, byte[] manifest,
        IProgress<double>? progress, CancellationToken token) =>
        DownloadAsync(stage, release, manifest, progress, onByteProgress: null, onVerifying: null, token);

    internal async Task DownloadAsync(UpdateStage stage, Release release, byte[] manifest,
        IProgress<double>? progress, Action<long, long>? onByteProgress, Action? onVerifying, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(15));
        using var lease = stage.Acquire();
        stage.DiscardPending();
        try
        {
            long finalTotal;
            bool enteredVerifying = false;
            void SignalVerifying()
            {
                if (!enteredVerifying)
                {
                    enteredVerifying = true;
                    onVerifying?.Invoke();
                }
            }

            if (release.Package != null)
            {
                try
                {
                    finalTotal = await DownloadPackageZipAsync(stage, release, release.Package,
                        progress, onByteProgress, SignalVerifying, limit.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (release.MinSchemaVersion == 1 && !token.IsCancellationRequested &&
                    ex is HttpRequestException or HttpIOException or SocketException or OperationCanceledException)
                {
                    // Hybrid release fallback: GitHub package download failed due to a network/HTTP outage,
                    // so fall back cleanly to the signed individual binaries on the pinned update channel.
                    // Security/integrity violations (InvalidDataException) NEVER fall back and always fail closed.
                    stage.DiscardPending();
                    enteredVerifying = false;
                    finalTotal = await DownloadChannelBinariesAsync(stage, release, progress, onByteProgress, limit.Token).ConfigureAwait(false);
                }
            }
            else
            {
                finalTotal = await DownloadChannelBinariesAsync(stage, release, progress, onByteProgress, limit.Token).ConfigureAwait(false);
            }

            SignalVerifying();
            VerifyAllStagedBinaries(stage, release);

            // The manifest is the commit marker. Incomplete files are never offered for install.
            if (SignedRelease.Verify(manifest, channel, UtcNow) != release)
                throw new InvalidDataException();
            string tempManifest = Path.Combine(stage.Folder, $".manifest-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var file = new FileStream(tempManifest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await file.WriteAsync(manifest, limit.Token).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }
                File.Move(tempManifest, stage.Manifest, overwrite: false);
            }
            catch
            {
                UpdateStage.Delete(tempManifest);
                throw;
            }
            onByteProgress?.Invoke(finalTotal, finalTotal);
            progress?.Report(1d);
        }
        catch { stage.DiscardPending(); throw; }
    }
}
