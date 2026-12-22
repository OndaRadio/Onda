using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioMixer.Services.AppleMusic;

/// Strict read-only client for PUBLIC Apple Music playlists (curated pl.* and user-shared pl.u-*).
/// Uses zero credentials or cookies, enforces strict HTTPS allowlist (music.apple.com and
/// amp-api.music.apple.com), supports full pagination up to 10,000 tracks with ISRC metadata,
/// and falls back cleanly to HTML serialized-server-data when needed.
internal sealed class AppleMusicClient : IDisposable
{
    private const int MaxTracksPerPlaylist = 10_000;
    private const int MaxPages = 120;
    private const int MaxHtmlBytes = 12 * 1024 * 1024;
    private const int MaxJsBytes = 12 * 1024 * 1024;
    private const int MaxJsonBytes = 12 * 1024 * 1024;
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly Regex JsAssetRegex = new(
        @"(/assets/index[^""'\s<>]+\.js)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AnyJsAssetRegex = new(
        @"(/assets/[^""'\s<>]+\.js)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex WebJwtRegex = new(
        @"eyJ[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SerializedDataRegex = new(
        @"<script\s+type=""application/json""\s+id=""serialized-server-data""[^>]*>([\s\S]*?)</script>",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NextPathRegex = new(
        @"^/v1/catalog/[a-z]{2}/playlists/pl\.[A-Za-z0-9._-]{3,90}/tracks\?[A-Za-z0-9_=&%.,:-]{1,256}\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _cachedToken;
    private DateTimeOffset _cachedTokenExpiry = DateTimeOffset.MinValue;
    private bool _disposed;

    public AppleMusicClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(6),
            MaxConnectionsPerServer = 4
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
        _tokenGate.Dispose();
    }

    private static Uri BuildStrictUri(string host, string pathAndQuery)
    {
        if (host is not ("music.apple.com" or "amp-api.music.apple.com"))
            throw new HumanError(Loc.T("AppleMusicInvalidUrl"));
        if (string.IsNullOrEmpty(pathAndQuery) || !pathAndQuery.StartsWith('/') || pathAndQuery.StartsWith("//", StringComparison.Ordinal))
            throw new HumanError(Loc.T("AppleMusicInvalidUrl"));
        var uri = new Uri($"https://{host}{pathAndQuery}");
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort || !string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new HumanError(Loc.T("AppleMusicInvalidUrl"));
        return uri;
    }

    private static bool IsRedirectStatus(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private async Task<(HttpStatusCode Status, byte[] Body)> GetBytesAsync(
        Uri uri,
        string? bearerToken,
        int maxBytes,
        CancellationToken ct)
    {
        var currentUri = uri;
        string? activeBearer = bearerToken;
        for (int hop = 0; hop < 4; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
            if (!string.IsNullOrEmpty(activeBearer))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", activeBearer);
                req.Headers.TryAddWithoutValidation("Origin", "https://music.apple.com");
                req.Headers.TryAddWithoutValidation("Referer", "https://music.apple.com/");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            }
            using var reply = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirectStatus(reply.StatusCode) && reply.Headers.Location is { } location && hop < 3)
            {
                if (!Uri.TryCreate(currentUri, location, out var nextUri))
                    return (reply.StatusCode, []);
                // Strict SSRF defense: only follow HTTPS same-host default-port redirects, never forwarding credentials.
                if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                    !nextUri.IsDefaultPort || !string.IsNullOrEmpty(nextUri.UserInfo) ||
                    !string.Equals(nextUri.Host, currentUri.Host, StringComparison.OrdinalIgnoreCase) ||
                    nextUri.AbsolutePath.Contains("..", StringComparison.Ordinal))
                    return (reply.StatusCode, []);
                currentUri = nextUri;
                activeBearer = null;
                continue;
            }
            if (!reply.IsSuccessStatusCode)
                return (reply.StatusCode, []);
            if (reply.Content.Headers.ContentLength > maxBytes)
                throw new HumanError(Loc.T("ResponseTooLarge"));
            await reply.Content.LoadIntoBufferAsync(maxBytes, ct).ConfigureAwait(false);
            var bytes = await reply.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return (reply.StatusCode, bytes);
        }
        return (HttpStatusCode.Redirect, []);
    }

    private static DateTimeOffset ReadJwtExpiry(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length != 3) return DateTimeOffset.UtcNow.AddHours(6);
            string b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight((b64.Length + 3) / 4 * 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(b64));
            if (doc.RootElement.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out long expUnix) && expUnix > 1_600_000_000L)
                return DateTimeOffset.FromUnixTimeSeconds(expUnix).AddMinutes(-15);
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { }
        return DateTimeOffset.UtcNow.AddHours(6);
    }

    private async Task<(string? Token, string? PageHtml)> EnsurePublicWebTokenAsync(
        string storefront,
        string playlistId,
        bool forceRefresh,
        CancellationToken ct)
    {
        if (!forceRefresh && _cachedToken is { Length: > 20 } cached && DateTimeOffset.UtcNow < _cachedTokenExpiry)
            return (cached, null);

        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _cachedToken is { Length: > 20 } again && DateTimeOffset.UtcNow < _cachedTokenExpiry)
                return (again, null);

            string html = "";
            var pageUri = BuildStrictUri("music.apple.com", $"/{storefront}/playlist/{Uri.EscapeDataString(playlistId)}");
            var (pageStatus, pageBytes) = await GetBytesAsync(pageUri, null, MaxHtmlBytes, ct).ConfigureAwait(false);
            if (pageStatus == HttpStatusCode.OK && pageBytes.Length > 0)
                html = Encoding.UTF8.GetString(pageBytes);

            if (html.Length == 0)
            {
                var newUri = BuildStrictUri("music.apple.com", $"/{storefront}/new");
                var (newStatus, newBytes) = await GetBytesAsync(newUri, null, MaxHtmlBytes, ct).ConfigureAwait(false);
                if (newStatus == HttpStatusCode.OK && newBytes.Length > 0)
                    html = Encoding.UTF8.GetString(newBytes);
            }

            if (html.Length == 0 && !string.Equals(storefront, "us", StringComparison.OrdinalIgnoreCase))
            {
                var usUri = BuildStrictUri("music.apple.com", "/us/new");
                var (usStatus, usBytes) = await GetBytesAsync(usUri, null, MaxHtmlBytes, ct).ConfigureAwait(false);
                if (usStatus == HttpStatusCode.OK && usBytes.Length > 0)
                    html = Encoding.UTF8.GetString(usBytes);
            }

            if (html.Length == 0)
                return (null, null);

            var candidates = new List<string>(4);
            var seenCandidates = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in JsAssetRegex.Matches(html))
                if (seenCandidates.Add(m.Groups[1].Value))
                    candidates.Add(m.Groups[1].Value);
            foreach (Match m in AnyJsAssetRegex.Matches(html))
            {
                if (candidates.Count >= 6) break;
                if (seenCandidates.Add(m.Groups[1].Value))
                    candidates.Add(m.Groups[1].Value);
            }

            foreach (string assetPath in candidates)
            {
                if (assetPath.Contains("..", StringComparison.Ordinal)) continue;
                var jsUri = BuildStrictUri("music.apple.com", assetPath);
                var (jsStatus, jsBytes) = await GetBytesAsync(jsUri, null, MaxJsBytes, ct).ConfigureAwait(false);
                if (jsStatus != HttpStatusCode.OK || jsBytes.Length == 0) continue;
                string jsText = Encoding.UTF8.GetString(jsBytes);
                var match = WebJwtRegex.Match(jsText);
                if (match.Success)
                {
                    _cachedToken = match.Value;
                    _cachedTokenExpiry = ReadJwtExpiry(match.Value);
                    return (_cachedToken, html);
                }
            }

            return (null, html);
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    public async Task<AppleMusicPlaylistInfo?> GetPlaylistSummaryAsync(
        string storefront,
        string playlistId,
        CancellationToken ct)
    {
        if (!Format.IsAppleMusicStorefront(storefront) || !Format.IsAppleMusicPlaylistId(playlistId))
            throw new HumanError(Loc.T("AppleMusicInvalidUrl"));
        storefront = storefront.ToLowerInvariant();

        var (token, html) = await EnsurePublicWebTokenAsync(storefront, playlistId, forceRefresh: false, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
        {
            var result = await FetchPlaylistJsonAsync(storefront, playlistId, includeTracks: false, token, ct).ConfigureAwait(false);
            if (result.Status == HttpStatusCode.Unauthorized)
            {
                (token, html) = await EnsurePublicWebTokenAsync(storefront, playlistId, forceRefresh: true, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(token))
                    result = await FetchPlaylistJsonAsync(storefront, playlistId, includeTracks: false, token, ct).ConfigureAwait(false);
            }
            if (result.Status == HttpStatusCode.NotFound && storefront != "us" && !string.IsNullOrEmpty(token))
            {
                var usResult = await FetchPlaylistJsonAsync("us", playlistId, includeTracks: false, token, ct).ConfigureAwait(false);
                if (usResult.Status == HttpStatusCode.OK)
                {
                    storefront = "us";
                    result = usResult;
                }
            }
            if (result.Status == HttpStatusCode.OK && result.Body.Length > 0)
            {
                using var doc = JsonDocument.Parse(result.Body);
                var data = doc.RootElement.Get("data").Items().FirstOrDefault();
                if (data.ValueKind == JsonValueKind.Object)
                    return ParsePlaylistInfo(storefront, playlistId, data, 0);
            }
            if (result.Status == HttpStatusCode.NotFound)
                return null;
        }

        if (!string.IsNullOrEmpty(html) && TryParseSerializedHtml(storefront, playlistId, html, out var htmlInfo, out var htmlTracks))
            return htmlInfo with { TrackCount = htmlTracks.Count };
        return null;
    }

    public async Task<(AppleMusicPlaylistInfo Info, List<AppleMusicTrackInfo> Tracks)> GetPlaylistTracksAsync(
        string storefront,
        string playlistId,
        CancellationToken ct,
        Action<int, int>? onProgress = null)
    {
        if (!Format.IsAppleMusicStorefront(storefront) || !Format.IsAppleMusicPlaylistId(playlistId))
            throw new HumanError(Loc.T("AppleMusicInvalidUrl"));
        storefront = storefront.ToLowerInvariant();

        var (token, html) = await EnsurePublicWebTokenAsync(storefront, playlistId, forceRefresh: false, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
        {
            var first = await FetchPlaylistJsonAsync(storefront, playlistId, includeTracks: true, token, ct).ConfigureAwait(false);
            if (first.Status == HttpStatusCode.Unauthorized)
            {
                (token, html) = await EnsurePublicWebTokenAsync(storefront, playlistId, forceRefresh: true, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(token))
                    first = await FetchPlaylistJsonAsync(storefront, playlistId, includeTracks: true, token, ct).ConfigureAwait(false);
            }
            if (first.Status == HttpStatusCode.NotFound && storefront != "us" && !string.IsNullOrEmpty(token))
            {
                var usFirst = await FetchPlaylistJsonAsync("us", playlistId, includeTracks: true, token, ct).ConfigureAwait(false);
                if (usFirst.Status == HttpStatusCode.OK)
                {
                    storefront = "us";
                    first = usFirst;
                }
            }

            if (first.Status == HttpStatusCode.OK && first.Body.Length > 0)
            {
                using var doc = JsonDocument.Parse(first.Body);
                var data = doc.RootElement.Get("data").Items().FirstOrDefault();
                if (data.ValueKind == JsonValueKind.Object)
                {
                    var tracks = new List<AppleMusicTrackInfo>(128);
                    var relTracks = data.Get("relationships").Get("tracks");
                    AppendApiTracks(relTracks.Get("data"), tracks);
                    int estimatedTotal = Math.Max(tracks.Count, relTracks.Get("meta").Num("total"));
                    onProgress?.Invoke(tracks.Count, estimatedTotal);

                    string? nextPath = SanitizeNextPath(relTracks.Str("next"));
                    int pages = 0;
                    while (!string.IsNullOrEmpty(nextPath) && tracks.Count < MaxTracksPerPlaylist && pages < MaxPages)
                    {
                        ct.ThrowIfCancellationRequested();
                        pages++;
                        string pagedPath = EnsureLimitParam(nextPath);
                        var nextUri = BuildStrictUri("amp-api.music.apple.com", pagedPath);
                        var (pageStatus, pageBody) = await GetBytesAsync(nextUri, token, MaxJsonBytes, ct).ConfigureAwait(false);
                        if (pageStatus == HttpStatusCode.Unauthorized)
                        {
                            (token, _) = await EnsurePublicWebTokenAsync(storefront, playlistId, forceRefresh: true, ct).ConfigureAwait(false);
                            if (string.IsNullOrEmpty(token)) break;
                            (pageStatus, pageBody) = await GetBytesAsync(nextUri, token, MaxJsonBytes, ct).ConfigureAwait(false);
                        }
                        if (pageStatus == HttpStatusCode.TooManyRequests)
                        {
                            await Task.Delay(1500, ct).ConfigureAwait(false);
                            (pageStatus, pageBody) = await GetBytesAsync(nextUri, token, MaxJsonBytes, ct).ConfigureAwait(false);
                        }
                        if (pageStatus != HttpStatusCode.OK || pageBody.Length == 0)
                            throw new HumanError(Loc.T("AppleMusicPlaylistUnavailable"));

                        using var pageDoc = JsonDocument.Parse(pageBody);
                        int before = tracks.Count;
                        AppendApiTracks(pageDoc.RootElement.Get("data"), tracks);
                        estimatedTotal = Math.Max(tracks.Count, Math.Max(estimatedTotal, pageDoc.RootElement.Get("meta").Num("total")));
                        onProgress?.Invoke(tracks.Count, estimatedTotal);
                        string? following = SanitizeNextPath(pageDoc.RootElement.Str("next"));
                        if (tracks.Count == before || string.Equals(following, nextPath, StringComparison.Ordinal))
                            break;
                        nextPath = following;
                    }

                    var info = ParsePlaylistInfo(storefront, playlistId, data, tracks.Count);
                    return (info, tracks);
                }
            }
            else if (first.Status == HttpStatusCode.NotFound)
            {
                throw new HumanError(Loc.T("AppleMusicPlaylistPrivateOrNotFound"));
            }
        }

        // Fallback: parse embedded serialized-server-data directly from public Apple Music HTML page.
        if (string.IsNullOrEmpty(html))
        {
            var pageUri = BuildStrictUri("music.apple.com", $"/{storefront}/playlist/{Uri.EscapeDataString(playlistId)}");
            var (pageStatus, pageBytes) = await GetBytesAsync(pageUri, null, MaxHtmlBytes, ct).ConfigureAwait(false);
            if (pageStatus == HttpStatusCode.NotFound)
                throw new HumanError(Loc.T("AppleMusicPlaylistPrivateOrNotFound"));
            if (pageStatus != HttpStatusCode.OK || pageBytes.Length == 0)
                throw new HumanError(Loc.T("AppleMusicPlaylistUnavailable"));
            html = Encoding.UTF8.GetString(pageBytes);
        }

        if (TryParseSerializedHtml(storefront, playlistId, html, out var fallbackInfo, out var fallbackTracks))
        {
            onProgress?.Invoke(fallbackTracks.Count, fallbackTracks.Count);
            return (fallbackInfo, fallbackTracks);
        }

        throw new HumanError(Loc.T("AppleMusicPlaylistUnavailable"));
    }

    private Task<(HttpStatusCode Status, byte[] Body)> FetchPlaylistJsonAsync(
        string storefront,
        string playlistId,
        bool includeTracks,
        string bearerToken,
        CancellationToken ct)
    {
        string path = includeTracks
            ? $"/v1/catalog/{storefront}/playlists/{Uri.EscapeDataString(playlistId)}?include=tracks&l=en-US"
            : $"/v1/catalog/{storefront}/playlists/{Uri.EscapeDataString(playlistId)}?l=en-US";
        var uri = BuildStrictUri("amp-api.music.apple.com", path);
        return GetBytesAsync(uri, bearerToken, MaxJsonBytes, ct);
    }

    private static string? SanitizeNextPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal)) return null;
        return NextPathRegex.IsMatch(trimmed) ? trimmed : null;
    }

    private static string EnsureLimitParam(string nextPath)
    {
        if (nextPath.Contains("limit=", StringComparison.OrdinalIgnoreCase))
            return nextPath;
        return nextPath + "&limit=100";
    }

    private static AppleMusicPlaylistInfo ParsePlaylistInfo(
        string storefront,
        string playlistId,
        JsonElement data,
        int trackCount)
    {
        var attrs = data.Get("attributes");
        string name = Format.SafeTitle(attrs.Str("name", playlistId), 130);
        string curator = Format.SafeTitle(attrs.Str("curatorName"), 120);
        string desc = Format.SafeTitle(attrs.Get("description").Str("short", attrs.Get("description").Str("standard")), 220);
        string cover = Format.AppleMusicCoverUrl(attrs.Get("artwork").Str("url"));
        string lastMod = Format.SafeTitle(attrs.Str("lastModifiedDate"), 64);
        string versionHash = Format.SafeTitle(attrs.Get("playParams").Str("versionHash"), 80);
        string changeToken = versionHash.Length > 0
            ? (lastMod.Length > 0 ? $"{lastMod}|{versionHash}" : versionHash)
            : lastMod;
        string url = $"https://music.apple.com/{storefront}/playlist/{playlistId}";
        return new AppleMusicPlaylistInfo(storefront, playlistId, url, name, curator, desc, cover, changeToken, trackCount);
    }

    private static void AppendApiTracks(JsonElement dataArray, List<AppleMusicTrackInfo> destination)
    {
        foreach (var item in dataArray.Items())
        {
            if (destination.Count >= MaxTracksPerPlaylist) break;
            string type = item.Str("type");
            if (type.Length > 0 && !string.Equals(type, "songs", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(type, "library-songs", StringComparison.OrdinalIgnoreCase))
                continue;
            var attrs = item.Get("attributes");
            string title = Format.SafeTitle(attrs.Str("name"), 300);
            string artist = Format.SafeTitle(attrs.Str("artistName"), 320);
            if (title.Length == 0 || artist.Length == 0) continue;
            string id = Format.SafeTitle(item.Str("id"), 64);
            if (id.Length == 0) id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title + "|" + artist)))[..16];
            string album = Format.SafeTitle(attrs.Str("albumName"), 300);
            int durationMs = Math.Clamp(attrs.Num("durationInMillis"), 0, 86_400_000);
            string isrc = Format.NormalizeIsrc(attrs.Str("isrc"));
            string cover = Format.AppleMusicCoverUrl(attrs.Get("artwork").Str("url"));
            bool isExplicit = string.Equals(attrs.Str("contentRating"), "explicit", StringComparison.OrdinalIgnoreCase);
            destination.Add(new AppleMusicTrackInfo(id, title, artist, album, durationMs, isrc.Length > 0 ? isrc : null, cover, isExplicit));
        }
    }

    internal static bool TryParseSerializedHtml(
        string storefront,
        string playlistId,
        string html,
        out AppleMusicPlaylistInfo info,
        out List<AppleMusicTrackInfo> tracks)
    {
        info = null!;
        tracks = [];
        var match = SerializedDataRegex.Match(html);
        if (!match.Success) return false;

        try
        {
            using var doc = JsonDocument.Parse(match.Groups[1].Value);
            JsonElement root = doc.RootElement;
            JsonElement dataObj = default;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                dataObj = root[0].Get("data");
            else if (root.ValueKind == JsonValueKind.Object)
                dataObj = root.Get("data").Items().FirstOrDefault().Get("data");
            if (dataObj.ValueKind != JsonValueKind.Object) return false;

            string title = playlistId;
            string curator = "";
            string desc = "";
            string cover = "";
            foreach (var section in dataObj.Get("sections").Items())
            {
                string kind = section.Str("itemKind");
                if (kind == "containerDetailHeaderLockup")
                {
                    var hdr = section.Get("items").Items().FirstOrDefault();
                    if (hdr.ValueKind == JsonValueKind.Object)
                    {
                        title = Format.SafeTitle(hdr.Str("title", title), 130);
                        curator = Format.SafeTitle(hdr.Get("subtitleLinks").Items().FirstOrDefault().Str("title"), 120);
                        desc = Format.SafeTitle(hdr.Get("modalPresentationDescriptor").Str("paragraphText"), 220);
                        cover = Format.AppleMusicCoverUrl(hdr.Get("artwork").Get("dictionary").Str("url"));
                    }
                }
                else if (kind == "trackLockup")
                {
                    foreach (var item in section.Get("items").Items())
                    {
                        if (tracks.Count >= MaxTracksPerPlaylist) break;
                        string songTitle = Format.SafeTitle(item.Str("title"), 300);
                        string artist = Format.SafeTitle(item.Str("artistName"), 320);
                        if (songTitle.Length == 0 || artist.Length == 0) continue;
                        string id = Format.SafeTitle(item.Get("contentDescriptor").Get("identifiers").Str("storeAdamID"), 64);
                        if (id.Length == 0) id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(songTitle + "|" + artist)))[..16];
                        string album = Format.SafeTitle(item.Get("tertiaryLinks").Items().FirstOrDefault().Str("title"), 300);
                        int durMs = Math.Clamp(item.Num("duration"), 0, 86_400_000);
                        string art = Format.AppleMusicCoverUrl(item.Get("artwork").Get("dictionary").Str("url"));
                        bool isExplicit = string.Equals(item.Str("explicitBadge"), "E", StringComparison.OrdinalIgnoreCase);
                        tracks.Add(new AppleMusicTrackInfo(id, songTitle, artist, album, durMs, null, art, isExplicit));
                    }
                }
            }

            if (tracks.Count == 0 && title == playlistId) return false;
            string url = $"https://music.apple.com/{storefront}/playlist/{playlistId}";
            info = new AppleMusicPlaylistInfo(storefront, playlistId, url, title, curator, desc, cover, "", tracks.Count);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static List<SpotifyTrackInfo> ToMatcherTracks(IReadOnlyList<AppleMusicTrackInfo> tracks)
    {
        var list = new List<SpotifyTrackInfo>(tracks.Count);
        foreach (var t in tracks)
        {
            list.Add(new SpotifyTrackInfo(
                Uri: $"apple:track:{t.Id}",
                Id: t.Id,
                Title: t.Title,
                Artist: t.Artist,
                Album: t.Album,
                DurationMs: t.DurationMs,
                Isrc: t.Isrc,
                CoverUrl: t.CoverUrl,
                Explicit: t.Explicit));
        }
        return list;
    }

    internal static string ComputeSourceHash(AppleMusicPlaylistInfo info, IReadOnlyList<AppleMusicTrackInfo> tracks)
    {
        var sb = new StringBuilder(info.Name.Length + tracks.Count * 24);
        sb.Append(info.Name.Trim()).Append('|');
        foreach (var t in tracks)
            sb.Append(t.Id).Append(':').Append(t.Isrc ?? "").Append(',');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
