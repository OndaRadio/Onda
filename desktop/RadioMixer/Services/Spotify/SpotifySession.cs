using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioMixer.Services.Spotify;

/// Manages Spotify Device Authorization (Pair), rotating OAuth refresh tokens (DPAPI-protected),
/// 14-day Win32 Desktop Client-Tokens, and regional SpClient host resolution via apresolve.
internal sealed class SpotifySession : IDisposable
{
    internal const string ClientId = "65b708073fc0480ea92a077233ca87bd";
    internal const string AppVersion = "1.2.52.442.g04c61224";
    internal const string AppPlatform = "Win32_x86_64";
    internal const string DefaultScopes =
        "playlist-read playlist-read-private playlist-read-collaborative " +
        "playlist-modify playlist-modify-private playlist-modify-public " +
        "user-library-read user-library-modify user-read-private streaming";

    internal const int MaxAuthResponseBytes = 64 * 1024;
    internal const int MaxApiResponseBytes = 16 * 1024 * 1024;
    internal static readonly JsonDocumentOptions SafeJsonOptions = new() { MaxDepth = 32 };

    private const string DeviceAuthorizeUrl = "https://accounts.spotify.com/oauth2/device/authorize";
    private const string TokenUrl = "https://accounts.spotify.com/api/token";
    private const string ClientTokenUrl = "https://clienttoken.spotify.com/v1/clienttoken";
    private const string ApResolveUrl = "https://apresolve.spotify.com/?type=spclient";
    private const string ApResolveDealerUrl = "https://apresolve.spotify.com/?type=dealer";
    private const string FallbackSpClientBaseUrl = "https://spclient.wg.spotify.com";
    private const string FallbackDealerBaseUrl = "wss://dealer.spotify.com";
    private const string PathfinderHost = "api-partner.spotify.com";

    private static readonly Regex UserCodeRegex = new(@"^[A-Za-z0-9-]{1,32}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SpClientHostRegex = new(
        @"^(?:[a-z0-9][a-z0-9-]{0,30}-spclient\.spotify\.com|spclient\.wg\.spotify\.com)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DealerHostRegex = new(
        @"^(?:[a-z0-9][a-z0-9-]{0,30}-dealer\.spotify\.com|dealer\.spotify\.com)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> KnownOAuthErrors = new(StringComparer.Ordinal)
    {
        "authorization_pending",
        "slow_down",
        "expired_token",
        "access_denied",
        "invalid_grant",
        "invalid_token",
        "unauthorized_client",
        "invalid_request",
        "server_error",
        "temporarily_unavailable"
    };

    private readonly Workspace _store;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _clientTokenLock = new(1, 1);
    private readonly SemaphoreSlim _apLock = new(1, 1);
    private readonly SemaphoreSlim _dealerApLock = new(1, 1);
    private readonly object _stateGate = new();
    private readonly object _persistGate = new();

    private long _sessionEpoch;
    private string _deviceId;
    private string? _refreshToken;
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresUtc = DateTimeOffset.MinValue;
    private string? _clientToken;
    private DateTimeOffset _clientTokenExpiresUtc = DateTimeOffset.MinValue;
    private SpotifyProfile? _cachedProfile;

    private List<string> _spClientHosts = [];
    private int _spClientHostIndex;
    private DateTimeOffset _spClientResolvedUtc = DateTimeOffset.MinValue;

    private List<string> _dealerHosts = [];
    private int _dealerHostIndex;
    private DateTimeOffset _dealerResolvedUtc = DateTimeOffset.MinValue;

    public SpotifySession(Workspace store, HttpClient? http = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (http != null)
        {
            _http = http;
            _ownsHttp = false;
        }
        else
        {
            _http = CreateHttpClient();
            _ownsHttp = true;
        }

        var stored = _store.ReadSpotifySession();
        if (stored != null && IsSafeToken(stored.RefreshToken))
        {
            _refreshToken = stored.RefreshToken;
            _deviceId = IsSafeToken(stored.DeviceId) ? stored.DeviceId : GenerateDeviceId();
            if (IsSafeToken(stored.ClientToken))
            {
                _clientToken = stored.ClientToken;
                _clientTokenExpiresUtc = stored.ClientTokenExpiresUtc ?? DateTimeOffset.MinValue;
            }
            if (!string.IsNullOrWhiteSpace(stored.Username))
            {
                _cachedProfile = new SpotifyProfile(
                    stored.Username,
                    string.IsNullOrWhiteSpace(stored.DisplayName) ? stored.Username : stored.DisplayName,
                    "spotify:user:" + stored.Username,
                    Format.SpotifyCoverUrl(stored.AvatarUrl));
            }
        }
        else
        {
            _deviceId = GenerateDeviceId();
        }
    }

    internal static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(12)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Spotify/{AppVersion} Win32_x86_64/0 (PC desktop)");
        return client;
    }

    internal static bool TryValidatePairUrl(string? url, out Uri? validated)
    {
        validated = Format.SpotifyPairUrl(url);
        return validated != null;
    }

    internal static bool IsAllowedSpClientHost(string? host) =>
        !string.IsNullOrEmpty(host) && SpClientHostRegex.IsMatch(host);

    internal static bool IsAllowedDealerHost(string? host) =>
        !string.IsNullOrEmpty(host) && DealerHostRegex.IsMatch(host);

    internal static bool IsAllowedDealerUri(Uri? uri)
    {
        if (uri == null) return false;
        if (!string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Port != 443 || !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (!IsAllowedDealerHost(uri.Host)) return false;
        if (!string.IsNullOrEmpty(uri.Query))
        {
            const string prefix = "?access_token=";
            if (!uri.Query.StartsWith(prefix, StringComparison.Ordinal) || uri.Query.Length <= prefix.Length)
                return false;
            for (int i = prefix.Length; i < uri.Query.Length; i++)
            {
                char c = uri.Query[i];
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '~' or '%'))
                    return false;
            }
        }
        return true;
    }

    internal static bool IsAllowedCredentialTarget(Uri? uri)
    {
        if (uri == null) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        return string.Equals(uri.Host, PathfinderHost, StringComparison.OrdinalIgnoreCase) ||
               IsAllowedSpClientHost(uri.Host);
    }

    /// Reads an HTTP response stream with a strict decompressed byte ceiling to prevent OOM / zip-bomb DoS.
    internal static async Task<byte[]> ReadBoundedBytesAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
            throw new InvalidDataException("Risposta Spotify troppo grande.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        int initialCapacity = response.Content.Headers.ContentLength is long len and > 0 and <= 65536 ? (int)len : 4096;
        using var output = new MemoryStream(initialCapacity);
        byte[] buffer = new byte[16384];
        int total = 0;
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException("Risposta Spotify oltre il limite consentito.");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    internal HttpClient Http => _http;

    internal DateTimeOffset AccessTokenExpiresUtc
    {
        get { lock (_stateGate) return _accessTokenExpiresUtc; }
    }

    internal long SessionEpoch
    {
        get { lock (_stateGate) return _sessionEpoch; }
    }

    public bool HasStoredSession
    {
        get { lock (_stateGate) return !string.IsNullOrEmpty(_refreshToken); }
    }

    public bool IsSignedIn
    {
        get { lock (_stateGate) return !string.IsNullOrEmpty(_refreshToken) || !string.IsNullOrEmpty(_accessToken); }
    }

    public string DeviceId
    {
        get { lock (_stateGate) return _deviceId; }
    }

    public SpotifyProfile? CachedProfile
    {
        get { lock (_stateGate) return _cachedProfile; }
    }

    public event Action? SessionExpired;

    /// Initiates Spotify OAuth2 Device Authorization (Pair) flow.
    /// Strictly validates user_code, verification_uri, and verification_uri_complete before returning.
    public async Task<SpotifyPairStart> StartPairAsync(CancellationToken ct = default)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = DefaultScopes
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, DeviceAuthorizeUrl) { Content = form };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        byte[] raw = await ReadBoundedBytesAsync(res, MaxAuthResponseBytes, ct).ConfigureAwait(false);
        try
        {
            if (!res.IsSuccessStatusCode)
                throw new SpotifyAuthException($"Impossibile avviare l'abbinamento Spotify (HTTP {(int)res.StatusCode}).");

            using var doc = JsonDocument.Parse(raw, SafeJsonOptions);
            var root = doc.RootElement;
            string deviceCode = root.Str("device_code");
            string userCode = root.Str("user_code").Trim();
            if (!IsSafeToken(deviceCode) || deviceCode.Length > 2048 || !UserCodeRegex.IsMatch(userCode))
                throw new SpotifyAuthException("Risposta di abbinamento Spotify non valida.");

            string rawVerificationUri = root.Str("verification_uri");
            Uri? validVerificationUri = rawVerificationUri.Length == 0
                ? Format.SpotifyPairUrl("https://spotify.com/pair")
                : Format.SpotifyPairUrl(rawVerificationUri);
            if (validVerificationUri == null)
                throw new SpotifyAuthException("URL di abbinamento Spotify non valido.");

            string rawComplete = root.Str("verification_uri_complete");
            Uri? validCompleteUri = rawComplete.Length == 0
                ? Format.SpotifyPairUrl($"https://spotify.com/pair?code={Uri.EscapeDataString(userCode)}")
                : Format.SpotifyPairUrl(rawComplete);
            if (validCompleteUri == null)
                throw new SpotifyAuthException("URL completo di abbinamento Spotify non valido.");

            int expiresIn = Math.Clamp(root.Num("expires_in", 300), 30, 3600);
            int interval = Math.Clamp(root.Num("interval", 5), 2, 30);

            return new SpotifyPairStart(
                deviceCode,
                userCode,
                validVerificationUri.AbsoluteUri,
                validCompleteUri.AbsoluteUri,
                expiresIn,
                interval);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    /// Polls Spotify's token endpoint until the user authorizes the pair code, cancels, or the code expires.
    public async Task<bool> CompletePairAsync(SpotifyPairStart pair, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pair);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(pair.ExpiresInSeconds, 30, 3600));
        int intervalSec = Math.Clamp(pair.IntervalSeconds, 2, 30);

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["client_id"] = ClientId,
                ["device_code"] = pair.DeviceCode
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = form };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            byte[] raw = await ReadBoundedBytesAsync(res, MaxAuthResponseBytes, ct).ConfigureAwait(false);
            try
            {
                if (res.IsSuccessStatusCode)
                {
                    StoreTokenResponse(raw, previousRefreshToken: null, expectedEpoch: null);
                    return true;
                }

                string errCode = ExtractKnownOAuthError(raw);
                switch (errCode)
                {
                    case "authorization_pending":
                        continue;
                    case "slow_down":
                        intervalSec = Math.Min(intervalSec + 5, 30);
                        continue;
                    case "expired_token":
                        throw new SpotifyAuthException("Codice di abbinamento Spotify scaduto. Riprova.", requiresReauth: true);
                    case "access_denied":
                        throw new SpotifyAuthException("Accesso Spotify rifiutato dall'utente.", requiresReauth: false);
                    case "server_error" or "temporarily_unavailable":
                        intervalSec = Math.Min(intervalSec + 2, 20);
                        continue;
                    default:
                        if ((int)res.StatusCode >= 500 || res.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            intervalSec = Math.Min(intervalSec + 2, 20);
                            continue;
                        }
                        throw new SpotifyAuthException($"Abbinamento Spotify fallito (HTTP {(int)res.StatusCode}).", requiresReauth: true);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(raw);
            }
        }

        throw new SpotifyAuthException("Tempo scaduto per l'abbinamento Spotify. Riprova.", requiresReauth: true);
    }

    /// Returns a valid OAuth access token, transparently refreshing and persisting rotated refresh tokens.
    public async Task<string> GetAccessTokenAsync(CancellationToken ct = default, bool forceRefresh = false, string? rejectedAccessToken = null)
    {
        lock (_stateGate)
        {
            if (!string.IsNullOrEmpty(_accessToken) &&
                DateTimeOffset.UtcNow < _accessTokenExpiresUtc - TimeSpan.FromSeconds(90) &&
                (!forceRefresh || (rejectedAccessToken != null && !string.Equals(_accessToken, rejectedAccessToken, StringComparison.Ordinal))))
                return _accessToken;
        }

        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string? refreshToken;
            long epoch;
            lock (_stateGate)
            {
                if (!string.IsNullOrEmpty(_accessToken) &&
                    DateTimeOffset.UtcNow < _accessTokenExpiresUtc - TimeSpan.FromSeconds(90) &&
                    (!forceRefresh || (rejectedAccessToken != null && !string.Equals(_accessToken, rejectedAccessToken, StringComparison.Ordinal))))
                    return _accessToken;
                refreshToken = _refreshToken;
                epoch = _sessionEpoch;
            }

            if (string.IsNullOrEmpty(refreshToken))
                throw new SpotifyAuthException("Collega il tuo account Spotify per continuare.", requiresReauth: true);

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = ClientId,
                ["refresh_token"] = refreshToken
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = form };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            byte[] raw = await ReadBoundedBytesAsync(res, MaxAuthResponseBytes, ct).ConfigureAwait(false);
            try
            {
                if (!res.IsSuccessStatusCode)
                {
                    string errCode = ExtractKnownOAuthError(raw);
                    if (res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized &&
                        errCode is "invalid_grant" or "invalid_token" or "unauthorized_client")
                    {
                        if (ClearTokensOnly(expectedEpoch: epoch))
                            SessionExpired?.Invoke();
                        throw new SpotifyAuthException("Sessione Spotify scaduta. Ricollega il tuo account.", requiresReauth: true);
                    }
                    throw new SpotifyAuthException($"Rinnovo token Spotify fallito (HTTP {(int)res.StatusCode}).");
                }

                return StoreTokenResponse(raw, refreshToken, expectedEpoch: epoch);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(raw);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// Fetches or returns the cached 14-day Win32 Desktop Client-Token (zero challenges).
    public async Task<string> GetClientTokenAsync(CancellationToken ct = default, bool forceRefresh = false, string? rejectedClientToken = null)
    {
        lock (_stateGate)
        {
            if (!string.IsNullOrEmpty(_clientToken) &&
                DateTimeOffset.UtcNow < _clientTokenExpiresUtc - TimeSpan.FromHours(1) &&
                (!forceRefresh || (rejectedClientToken != null && !string.Equals(_clientToken, rejectedClientToken, StringComparison.Ordinal))))
                return _clientToken;
        }

        await _clientTokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string deviceId;
            long epoch;
            lock (_stateGate)
            {
                if (!string.IsNullOrEmpty(_clientToken) &&
                    DateTimeOffset.UtcNow < _clientTokenExpiresUtc - TimeSpan.FromHours(1) &&
                    (!forceRefresh || (rejectedClientToken != null && !string.Equals(_clientToken, rejectedClientToken, StringComparison.Ordinal))))
                    return _clientToken;
                deviceId = _deviceId;
                epoch = _sessionEpoch;
            }

            int osBuild = Environment.OSVersion.Version.Build >= 19041 ? Environment.OSVersion.Version.Build : 22631;
            byte[] payload = SpotifyProtobuf.EncodeClientTokenRequest(AppVersion, ClientId, deviceId, osVersion: 10, osBuild: osBuild);

            using var req = new HttpRequestMessage(HttpMethod.Post, ClientTokenUrl)
            {
                Content = new ByteArrayContent(payload)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            byte[] raw = await ReadBoundedBytesAsync(res, MaxAuthResponseBytes, ct).ConfigureAwait(false);
            try
            {
                if (!res.IsSuccessStatusCode)
                    throw new SpotifyAuthException($"Impossibile ottenere il client-token Spotify (HTTP {(int)res.StatusCode}).");

                string token = "";
                int lifetimeSec = 14 * 24 * 3600;
                string? mediaType = res.Content.Headers.ContentType?.MediaType;

                if (mediaType != null && mediaType.Contains("protobuf", StringComparison.OrdinalIgnoreCase))
                {
                    var parsed = SpotifyProtobuf.DecodeClientTokenResponse(raw);
                    if (parsed is { } p)
                    {
                        token = p.Token;
                        lifetimeSec = ChooseTokenLifetime(p.ExpiresAfterSeconds, p.RefreshAfterSeconds);
                    }
                }
                else
                {
                    using var doc = JsonDocument.Parse(raw, SafeJsonOptions);
                    var granted = doc.RootElement.Get("granted_token");
                    token = granted.Str("token");
                    int expires = granted.Num("expires_after_seconds", 0);
                    int refresh = granted.Num("refresh_after_seconds", 0);
                    lifetimeSec = ChooseTokenLifetime(expires, refresh);
                }

                if (!IsSafeToken(token))
                    throw new SpotifyAuthException("Spotify non ha restituito un client-token valido.");

                DateTimeOffset expiresUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(lifetimeSec, 300, 30 * 24 * 3600));
                lock (_persistGate)
                {
                    SpotifyStoredSession? updatedSession = null;
                    lock (_stateGate)
                    {
                        if (epoch != _sessionEpoch)
                            return token;
                        _clientToken = token;
                        _clientTokenExpiresUtc = expiresUtc;
                        updatedSession = BuildStoredSessionLocked();
                    }
                    if (updatedSession != null)
                    {
                        try { _store.SaveSpotifySession(updatedSession); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { }
                    }
                }
                return token;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(raw);
            }
        }
        finally
        {
            _clientTokenLock.Release();
        }
    }

    /// Resolves and caches the regional SpClient HTTPS base URL (strictly port 443 on allowlisted spclient hosts).
    public async Task<string> GetSpClientBaseUrlAsync(CancellationToken ct = default)
    {
        lock (_stateGate)
        {
            if (_spClientHosts.Count > 0 &&
                DateTimeOffset.UtcNow - _spClientResolvedUtc < TimeSpan.FromHours(6))
            {
                return _spClientHosts[_spClientHostIndex % _spClientHosts.Count];
            }
        }

        await _apLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateGate)
            {
                if (_spClientHosts.Count > 0 &&
                    DateTimeOffset.UtcNow - _spClientResolvedUtc < TimeSpan.FromHours(6))
                {
                    return _spClientHosts[_spClientHostIndex % _spClientHosts.Count];
                }
            }

            var resolved = new List<string>();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, ApResolveUrl);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (res.IsSuccessStatusCode)
                {
                    byte[] raw = await ReadBoundedBytesAsync(res, MaxAuthResponseBytes, ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(raw, SafeJsonOptions);
                    foreach (var entry in doc.RootElement.Get("spclient").Items())
                    {
                        string hostPort = entry.GetString()?.Trim() ?? "";
                        if (TryNormalizeSpClientUrl(hostPort, out string normalized) && !resolved.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                            resolved.Add(normalized);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException && !ct.IsCancellationRequested)
            {
                // Fall back to canonical spclient host below.
            }

            if (resolved.Count == 0)
                resolved.Add(FallbackSpClientBaseUrl);

            lock (_stateGate)
            {
                _spClientHosts = resolved;
                _spClientHostIndex = 0;
                _spClientResolvedUtc = DateTimeOffset.UtcNow;
                return _spClientHosts[0];
            }
        }
        finally
        {
            _apLock.Release();
        }
    }

    /// Rotates to the next regional SpClient host after a network or 5xx transport failure.
    public void ReportSpClientFailure(string failedBaseUrl)
    {
        lock (_stateGate)
        {
            if (_spClientHosts.Count == 0) return;
            if (string.Equals(_spClientHosts[_spClientHostIndex % _spClientHosts.Count], failedBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                _spClientHostIndex++;
                if (_spClientHostIndex >= _spClientHosts.Count)
                {
                    _spClientResolvedUtc = DateTimeOffset.MinValue;
                    _spClientHostIndex = 0;
                }
            }
        }
    }

    /// Resolves and caches the regional Dealer WSS base URL (strictly wss:// port 443 on allowlisted dealer hosts).
    public async Task<string> GetDealerBaseUrlAsync(CancellationToken ct = default)
    {
        lock (_stateGate)
        {
            if (_dealerHosts.Count > 0 &&
                DateTimeOffset.UtcNow - _dealerResolvedUtc < TimeSpan.FromHours(6))
            {
                return _dealerHosts[_dealerHostIndex % _dealerHosts.Count];
            }
        }

        await _dealerApLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateGate)
            {
                if (_dealerHosts.Count > 0 &&
                    DateTimeOffset.UtcNow - _dealerResolvedUtc < TimeSpan.FromHours(6))
                {
                    return _dealerHosts[_dealerHostIndex % _dealerHosts.Count];
                }
            }

            var resolved = new List<string>();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, ApResolveDealerUrl);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (res.IsSuccessStatusCode)
                {
                    byte[] raw = await ReadBoundedBytesAsync(res, MaxAuthResponseBytes, ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(raw, SafeJsonOptions);
                    foreach (var entry in doc.RootElement.Get("dealer").Items())
                    {
                        string hostPort = entry.GetString()?.Trim() ?? "";
                        if (TryNormalizeDealerUrl(hostPort, out string normalized) && !resolved.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                            resolved.Add(normalized);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException && !ct.IsCancellationRequested)
            {
                // Fall back to canonical dealer host below.
            }

            if (resolved.Count == 0)
                resolved.Add(FallbackDealerBaseUrl);

            lock (_stateGate)
            {
                _dealerHosts = resolved;
                _dealerHostIndex = 0;
                _dealerResolvedUtc = DateTimeOffset.UtcNow;
                return _dealerHosts[0];
            }
        }
        finally
        {
            _dealerApLock.Release();
        }
    }

    /// Rotates to the next regional Dealer host after a transport or handshake failure.
    public void ReportDealerFailure(string failedBaseUrl)
    {
        lock (_stateGate)
        {
            if (_dealerHosts.Count == 0) return;
            if (string.Equals(_dealerHosts[_dealerHostIndex % _dealerHosts.Count], failedBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                _dealerHostIndex++;
                if (_dealerHostIndex >= _dealerHosts.Count)
                {
                    _dealerResolvedUtc = DateTimeOffset.MinValue;
                    _dealerHostIndex = 0;
                }
            }
        }
    }

    /// Applies the exact live-verified Win32 desktop headers ONLY to strictly allowlisted Spotify HTTPS:443 hosts.
    public async Task ApplyHeadersAsync(
        HttpRequestMessage req,
        CancellationToken ct = default,
        bool forceRefreshAccess = false,
        bool forceRefreshClient = false,
        string? rejectedAccessToken = null,
        string? rejectedClientToken = null)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (!IsAllowedCredentialTarget(req.RequestUri))
            throw new SpotifyAuthException("Host di destinazione Spotify non autorizzato.");

        Task<string> accessTask = GetAccessTokenAsync(ct, forceRefreshAccess, rejectedAccessToken);
        Task<string> clientTask = GetClientTokenAsync(ct, forceRefreshClient, rejectedClientToken);
        await Task.WhenAll(accessTask, clientTask).ConfigureAwait(false);

        string accessToken = accessTask.Result;
        string clientToken = clientTask.Result;
        if (!IsSafeToken(accessToken) || !IsSafeToken(clientToken))
            throw new SpotifyAuthException("Token Spotify non valido.", requiresReauth: true);

        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Remove("client-token");
        req.Headers.Add("client-token", clientToken);
        req.Headers.Remove("App-Platform");
        req.Headers.Add("App-Platform", AppPlatform);
        req.Headers.Remove("Spotify-App-Version");
        req.Headers.Add("Spotify-App-Version", AppVersion);
    }

    public void UpdateProfile(SpotifyProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_persistGate)
        {
            SpotifyStoredSession? updated;
            lock (_stateGate)
            {
                _cachedProfile = profile;
                updated = BuildStoredSessionLocked();
            }
            if (updated != null)
            {
                try { _store.SaveSpotifySession(updated); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { }
            }
        }
    }

    public void SignOut(bool clearCache = true)
    {
        ClearTokensOnly();
        if (clearCache) _store.ClearSpotifyCache();
    }

    private bool ClearTokensOnly(long? expectedEpoch = null)
    {
        lock (_persistGate)
        {
            lock (_stateGate)
            {
                if (expectedEpoch.HasValue && expectedEpoch.Value != _sessionEpoch)
                    return false;
                _sessionEpoch++;
                _refreshToken = null;
                _accessToken = null;
                _accessTokenExpiresUtc = DateTimeOffset.MinValue;
                _clientToken = null;
                _clientTokenExpiresUtc = DateTimeOffset.MinValue;
                _cachedProfile = null;
                _deviceId = GenerateDeviceId();
            }
            _store.ForgetSpotifySession();
            return true;
        }
    }

    private string StoreTokenResponse(byte[] rawJsonBytes, string? previousRefreshToken, long? expectedEpoch = null)
    {
        using var doc = JsonDocument.Parse(rawJsonBytes, SafeJsonOptions);
        var root = doc.RootElement;
        string accessToken = root.Str("access_token");
        if (!IsSafeToken(accessToken))
            throw new SpotifyAuthException("Spotify non ha restituito un access_token valido.", requiresReauth: true);

        string rotatedRefresh = root.Str("refresh_token");
        if (rotatedRefresh.Length > 0 && !IsSafeToken(rotatedRefresh))
            throw new SpotifyAuthException("Spotify non ha restituito un refresh_token valido.", requiresReauth: true);

        string effectiveRefresh = rotatedRefresh.Length > 0 ? rotatedRefresh : (previousRefreshToken ?? "");
        int expiresIn = Math.Clamp(root.Num("expires_in", 3600), 60, 86400);

        lock (_persistGate)
        {
            SpotifyStoredSession? toPersist;
            lock (_stateGate)
            {
                if (expectedEpoch.HasValue && expectedEpoch.Value != _sessionEpoch)
                    throw new SpotifyAuthException("Collega il tuo account Spotify per continuare.", requiresReauth: true);
                if (!expectedEpoch.HasValue)
                    _sessionEpoch++;
                _accessToken = accessToken;
                _accessTokenExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
                if (effectiveRefresh.Length > 0) _refreshToken = effectiveRefresh;
                toPersist = BuildStoredSessionLocked();
            }

            if (toPersist != null)
                _store.SaveSpotifySession(toPersist);
        }

        return accessToken;
    }

    private SpotifyStoredSession? BuildStoredSessionLocked()
    {
        if (string.IsNullOrEmpty(_refreshToken)) return null;
        return new SpotifyStoredSession(
            RefreshToken: _refreshToken,
            DeviceId: _deviceId,
            Username: _cachedProfile?.Username,
            DisplayName: _cachedProfile?.DisplayName,
            AvatarUrl: _cachedProfile?.AvatarUrl,
            ClientToken: _clientToken,
            ClientTokenExpiresUtc: _clientTokenExpiresUtc > DateTimeOffset.MinValue ? _clientTokenExpiresUtc : null);
    }

    private static int ChooseTokenLifetime(int expiresAfterSeconds, int refreshAfterSeconds)
    {
        if (expiresAfterSeconds > 0 && refreshAfterSeconds > 0)
            return Math.Min(expiresAfterSeconds, refreshAfterSeconds);
        if (expiresAfterSeconds > 0) return expiresAfterSeconds;
        if (refreshAfterSeconds > 0) return refreshAfterSeconds;
        return 14 * 24 * 3600;
    }

    /// Strictly validates an apresolve spclient entry: raw host or host:443, no scheme/path/query/userinfo/control chars,
    /// DNS hostname matching *-spclient.spotify.com or spclient.wg.spotify.com on HTTPS port 443 only.
    internal static bool TryNormalizeSpClientUrl(string hostPort, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(hostPort) || hostPort.Length > 128) return false;
        for (int i = 0; i < hostPort.Length; i++)
        {
            char c = hostPort[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '?' or '#' or '@')
                return false;
        }
        if (!Uri.TryCreate("https://" + hostPort, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (!IsAllowedSpClientHost(uri.Host)) return false;

        normalized = $"https://{uri.Host.ToLowerInvariant()}";
        return true;
    }

    /// Strictly validates an apresolve dealer entry: raw host or host:443, no scheme/path/query/userinfo/control chars,
    /// DNS hostname matching *-dealer.spotify.com or dealer.spotify.com on WSS port 443 only.
    internal static bool TryNormalizeDealerUrl(string hostPort, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(hostPort) || hostPort.Length > 128 || hostPort.EndsWith(':')) return false;
        for (int i = 0; i < hostPort.Length; i++)
        {
            char c = hostPort[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '?' or '#' or '@')
                return false;
        }
        if (!Uri.TryCreate("wss://" + hostPort, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Port != 443 || !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (!IsAllowedDealerHost(uri.Host)) return false;

        normalized = $"wss://{uri.Host.ToLowerInvariant()}";
        return true;
    }

    internal static bool IsSafeToken(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 8192) return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x21 || c > 0x7E) return false;
        }
        return true;
    }

    private static string ExtractKnownOAuthError(byte[] rawJsonBytes)
    {
        if (rawJsonBytes.Length == 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(rawJsonBytes, SafeJsonOptions);
            string err = doc.RootElement.Str("error").Trim().ToLowerInvariant();
            return KnownOAuthErrors.Contains(err) ? err : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static string GenerateDeviceId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
        _tokenLock.Dispose();
        _clientTokenLock.Dispose();
        _apLock.Dispose();
        _dealerApLock.Dispose();
    }
}
