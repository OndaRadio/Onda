using System.Buffers;
using System.Net;
using System.Security.Cryptography;

namespace RadioMixer.Updates;

internal sealed class UpdateFeed(UpdateChannel channel, HttpClient http, Func<DateTimeOffset>? clock = null)
{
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

    internal async Task<(Release Release, byte[] Manifest)> ReadAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await OpenAsync(Release.Manifest, null, limit.Token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        var bytes = new byte[Release.MaxManifestBytes + 1];
        int count = 0;
        while (count < bytes.Length)
        {
            int n = await body.ReadAsync(bytes.AsMemory(count), limit.Token).ConfigureAwait(false);
            if (n == 0) break;
            count += n;
        }
        var data = bytes[..count];
        return (SignedRelease.Verify(data, channel, UtcNow), data);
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
            if (written != artifact.Bytes || Convert.ToHexString(sha.GetHashAndReset()) != artifact.Sha256)
                throw new InvalidDataException("Impronta del pacchetto non valida.");
            await output.FlushAsync(token).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal async Task DownloadAsync(UpdateStage stage, Release release, byte[] manifest,
        IProgress<double>? progress, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(15));
        using var lease = stage.Acquire();
        stage.DiscardPending();
        try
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
                int percent = (int)Math.Min(99, 100 * bytes / total);
                if (percent > lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report(percent / 100d);
                }
            }

            long completed = 0;
            Report(0);
            await FetchAsync($"{release.Version}/{Release.LegacyAppName}", stage.NewApp, release.Launcher,
                n => Report(completed + n), limit.Token).ConfigureAwait(false);
            completed += release.Launcher.Bytes;
            if (attest != null)
            {
                await FetchAsync($"{release.Version}/{Release.AttestName}", stage.NewAttest, attest,
                    n => Report(completed + n), limit.Token).ConfigureAwait(false);
                using (var stagedAttest = UpdateStage.Open(stage.NewAttest))
                    attest.Verify(stagedAttest);
                completed += attest.Bytes;
            }
            if (plugin != null)
            {
                await FetchAsync($"{release.Version}/{Release.PluginName}", stage.NewPlugin, plugin,
                    n => Report(completed + n), limit.Token).ConfigureAwait(false);
                completed += plugin.Bytes;
            }
            if (personal != null)
            {
                await FetchAsync($"{release.Version}/{Release.LegacyPersonalName}", stage.NewPersonal, personal,
                    n => Report(completed + n), limit.Token).ConfigureAwait(false);
                completed += personal.Bytes;
            }
            if (injector != null)
            {
                await FetchAsync($"{release.Version}/{Release.InjectorName}", stage.NewInjector, injector,
                    n => Report(completed + n), limit.Token).ConfigureAwait(false);
                completed += injector.Bytes;
            }
            if (loader != null)
            {
                await FetchAsync($"{release.Version}/{Release.LoaderName}", stage.NewLoader, loader,
                    n => Report(completed + n), limit.Token).ConfigureAwait(false);
                completed += loader.Bytes;
            }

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
            progress?.Report(1d);
        }
        catch { stage.DiscardPending(); throw; }
    }
}
