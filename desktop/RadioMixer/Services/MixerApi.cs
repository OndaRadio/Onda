using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioMixer.Services;

internal sealed class SiteLoginOffered : Exception { }
internal sealed class PageBackoff(int wait,HttpStatusCode status) : HttpRequestException(Loc.F("RetryInSeconds",wait),null,status)
{
    internal int Seconds {get;}=wait;
}

/// One API instance per active origin. HTTP credentials never follow a redirect or switch host.
internal sealed partial class MixerApi : IDisposable
{
    internal const int MaxPlaylistWriteBatch = 100;
    internal const int MaxMatchCacheLookupBatch = 400;
    internal const int MaxMatchCacheStoreBatch = 200;
    internal readonly record struct SharedMatchCacheEntry(string Key, Track Track);
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);
    internal Func<TimeSpan, CancellationToken, Task>? BatchRetryDelay { get; set; }
    private readonly HttpClient _http;
    private readonly HttpClient _cdnHttp;
    private readonly IClientAttestation _attestation;
    private long _clockSkewSeconds;
    private string? _dpopNonce;
    private volatile bool _useDpop;
    private ClientVersionRevokedException? _revoked;
    internal bool InjectedTransport {get;}
    public string Origin {get;}
    public bool IsConfigured => Origin.Length > 0;
    public bool Personal => Origin == Endpoints.Personal;
    public bool Protected => Origin.Length > 0 && Origin != Endpoints.Existing;
    public bool SitePlayback {get;set;}
    public bool LibraryOnly {get;private set;}
    public bool UsesV2 {get;private set;}
    public bool SearchEnabled {get;private set;} = true;
    public bool CanSearchCatalog => SearchEnabled && !UsesV2;
    // The catalog endpoint supports artist search. The desktop gateway
    // and personal library only expose tracks, albums and playlists.
    public bool CanSearchArtists => CanSearchCatalog && Origin.Length > 0 && Origin==Endpoints.Existing;
    public bool WriteEnabled {get;private set;}
    public bool CanAuthorizeRadio => Origin.Length > 0 && !LibraryOnly && (Protected || (SitePlayback && Origin==Endpoints.Existing));
    public UserInfo? User {get; private set;}
    private string? _bearer;
    public bool SignedIn => User!=null && Volatile.Read(ref _bearer)?.Length>0;
    public bool IsOwner => Origin.Length > 0 && Origin==Endpoints.Existing && User is {IsOwner:true} && Volatile.Read(ref _bearer)?.Length>0;
    internal string? SessionBearer => !Personal && SignedIn ? Volatile.Read(ref _bearer) : null;
    internal bool IsDpopBound => _useDpop && _attestation.IsAvailable;
    internal string? RefreshedToken {get; private set;}
    internal UserSession? RefreshedSession {get; private set;}
    internal event Action<UserSession>? SessionRefreshed;
    public bool CanStreamDesktop => Origin.Length > 0 && !Personal && SignedIn && (CanAuthorizeRadio || Origin==Endpoints.Existing);
    private readonly SemaphoreSlim _localPlayback = new(1,1);
    private CancellationTokenSource? _ownerTransfer;
    private UserInfo? _expired;
    private (UserInfo? Account, Grant? Grant) _personalGrant;
    private (UserInfo? Account, Grant? Grant) _communityGrant;
    private readonly object _warmGate = new();
    private WarmedDashTrack? _warmed;
    private readonly SemaphoreSlim _grantRequest=new(1,1);
    private sealed class WarmedDashTrack(UserInfo account,long trackId,string quality,DashTrackPlan plan,
        byte[] initBytes,string grantToken,DateTimeOffset expires) : IDisposable
    {
        public UserInfo Account {get;}=account;
        public long TrackId {get;}=trackId;
        public string Quality {get;}=quality;
        public DashTrackPlan Plan {get;}=plan;
        public byte[] InitBytes {get;}=initBytes;
        public string GrantToken {get;}=grantToken;
        public DateTimeOffset Expires {get;}=expires;
        public void Dispose()=>CryptographicOperations.ZeroMemory(InitBytes);
    }
    public bool ConsumeExpiration()=>Interlocked.Exchange(ref _expired,null) is {} owner && ReferenceEquals(owner,User);
    public ClientVersionRevokedException? ConsumeVersionRevoked()=>Interlocked.Exchange(ref _revoked,null);
    public MixerApi(string origin, string? bearer = null, HttpMessageHandler? handler = null, IClientAttestation? attestation = null)
    {
        InjectedTransport=handler!=null;
        _attestation=attestation??ClientAttestation.Default;
        Origin=(origin??"").TrimEnd('/');
#if RADIO_MIXER_PUBLIC_BUILD
        bool allowEmpty = Origin.Length == 0;
        if(!allowEmpty && !Endpoints.CommunityAllowed(Origin) && !Personal) throw new HumanError(Loc.T("UnexpectedApiDomain"));
#else
        if(!Endpoints.CommunityAllowed(Origin) && !Personal) throw new HumanError(Loc.T("UnexpectedApiDomain"));
#endif
        Volatile.Write(ref _bearer, bearer);
        _http = new HttpClient(handler??new SocketsHttpHandler
        {
            AllowAutoRedirect=false, UseCookies=false, UseProxy=Origin.Length>0 && !new Uri(Origin).IsLoopback,
            AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate|DecompressionMethods.Brotli,
            ConnectTimeout=TimeSpan.FromSeconds(7), PooledConnectionLifetime=TimeSpan.FromMinutes(6),
            MaxConnectionsPerServer=5
        }) { Timeout=TimeSpan.FromSeconds(155) }; // Limiti espliciti di 30 s per le API e 150 s per un brano.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ONDA-Client/1.0");
        _cdnHttp = handler != null
            ? new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(155) }
            : new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect=false, UseCookies=false, AutomaticDecompression=DecompressionMethods.None,
                ConnectTimeout=TimeSpan.FromSeconds(7), PooledConnectionLifetime=TimeSpan.FromMinutes(6),
                MaxConnectionsPerServer=6
            }) { Timeout=TimeSpan.FromSeconds(155) };
        _cdnHttp.DefaultRequestHeaders.UserAgent.ParseAdd("ONDA-Client/1.0");
    }
    private static string Q(string value) => Uri.EscapeDataString(value);
    internal long CurrentUnixTime() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Interlocked.Read(ref _clockSkewSeconds);
    internal static string CanonicalHtu(Uri uri) => uri.GetLeftPart(UriPartial.Path);
    private string AttestPath(string leaf) => Protected ? "/launcher/attest/" + leaf : "/auth/attest/" + leaf;

    private static string? TryGetDpopNonce(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("DPoP-Nonce", out var values))
        {
            var raw = values.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(raw) && raw.Length <= 512 && !raw.Any(char.IsControl))
                return raw;
        }
        return null;
    }

    private void ObserveServerHeaders(HttpResponseMessage response)
    {
        if (response.Headers.Date is { } serverDate)
        {
            long skew = serverDate.ToUnixTimeSeconds() - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Interlocked.Exchange(ref _clockSkewSeconds, skew);
        }
        if (TryGetDpopNonce(response) is { Length: > 0 } nonce)
            Volatile.Write(ref _dpopNonce, nonce);
    }

    private static ByteArrayContent CreateJsonContent(byte[] utf8Json)
    {
        var content = new ByteArrayContent(utf8Json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    private static async Task<byte[]> TryReadErrorBytesAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        try
        {
            if (response.Content.Headers.ContentLength > maxBytes) return [];
            await response.Content.LoadIntoBufferAsync(maxBytes, ct).ConfigureAwait(false);
            return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            return [];
        }
    }

    private static string TryExtractErrorCode(byte[] errBytes)
    {
        if (errBytes.Length == 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(errBytes);
            var root = doc.RootElement;
            string code = root.Str("error");
            return code.Length > 0 ? code : root.Str("code");
        }
        catch (JsonException) { return ""; }
    }

    private ClientVersionRevokedException CreateRevokedException(byte[] errBytes)
    {
        string? minVersion = null;
        if (errBytes.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(errBytes);
                var root = doc.RootElement;
                string raw = root.Str("minVersion", root.Str("min_version")).Trim();
                if (raw.Length is >= 1 and <= 32 && Regex.IsMatch(raw, @"\A[0-9A-Za-z._-]+\z"))
                    minVersion = raw;
            }
            catch (JsonException) { }
        }
        string msg = minVersion != null
            ? Loc.F("ClientVersionRevokedWithMin", minVersion)
            : Loc.T("ClientVersionRevoked");
        var ex = new ClientVersionRevokedException(msg, minVersion);
        Interlocked.Exchange(ref _revoked, ex);
        return ex;
    }

    internal (string Scheme, string Parameter, string? DpopProof)? CreateDpopHeadersFor(
        HttpMethod method, Uri url, string? dpopNonceOverride = null)
    {
        if (Personal || !SignedIn) return null;
        string? bearer = Volatile.Read(ref _bearer);
        if (string.IsNullOrWhiteSpace(bearer)) return null;
        bearer = bearer.Trim();
        if (!string.IsNullOrEmpty(dpopNonceOverride) && dpopNonceOverride.Length <= 512 && !dpopNonceOverride.Any(char.IsControl))
            Volatile.Write(ref _dpopNonce, dpopNonceOverride);
        if (_useDpop && _attestation.IsAvailable)
        {
            string proof = _attestation.CreateDpopProof(
                method.Method,
                CanonicalHtu(url),
                bearer,
                Volatile.Read(ref _dpopNonce),
                CurrentUnixTime());
            return ("DPoP", bearer, proof);
        }
        return ("Bearer", bearer, null);
    }

    private async Task<(bool Supported, JsonElement Attestation)> RequestAttestationChallengeAsync(CancellationToken ct)
    {
        if (Origin.Length == 0) throw new HumanError(Loc.T("ConfigureBackendServerFirst"));
        var uri = new Uri(Origin + AttestPath("challenge"));
        byte[] emptyJson = "{}"u8.ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = CreateJsonContent(emptyJson) };
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(ct);
        expiry.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, expiry.Token).ConfigureAwait(false);
        ObserveServerHeaders(response);
        if (response.StatusCode == HttpStatusCode.UpgradeRequired)
        {
            var errBytes = await TryReadErrorBytesAsync(response, 8192, expiry.Token).ConfigureAwait(false);
            throw CreateRevokedException(errBytes);
        }
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            return (false, default);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > 65536) throw new HumanError(Loc.T("ResponseTooLarge"));
        await response.Content.LoadIntoBufferAsync(65536, expiry.Token).ConfigureAwait(false);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(expiry.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        string nonce = root.Str("nonce");
        if (string.IsNullOrWhiteSpace(nonce))
            throw new HumanError(Loc.T("UnknownSignInConfirmation"));
        var serverTimeEl = root.Get("serverTime").Or(root.Get("server_time"));
        if (serverTimeEl.ValueKind == JsonValueKind.Number && serverTimeEl.TryGetInt64(out long serverTimeRaw) && serverTimeRaw > 1_600_000_000L)
        {
            long serverTimeSec = serverTimeRaw > 1_000_000_000_000L ? serverTimeRaw / 1000L : serverTimeRaw;
            Interlocked.Exchange(ref _clockSkewSeconds, serverTimeSec - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        string signedJson = _attestation.SignChallengeJson(nonce, CurrentUnixTime());
        using var signedDoc = JsonDocument.Parse(signedJson);
        return (true, signedDoc.RootElement.Clone());
    }

    private async Task<(HttpStatusCode Status, byte[] Body)> SendAttestedPostAsync(
        string path, object body, string? authScheme, string? authToken, bool attachDpop, CancellationToken ct)
    {
        if (Origin.Length == 0) throw new HumanError(Loc.T("ConfigureBackendServerFirst"));
        byte[] bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body, RequestJson);
        var uri = new Uri(Origin + path);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = CreateJsonContent(bodyBytes) };
            if (!string.IsNullOrEmpty(authScheme) && !string.IsNullOrEmpty(authToken))
                request.Headers.Authorization = new AuthenticationHeaderValue(authScheme, authToken);
            if (attachDpop)
            {
                string proof = _attestation.CreateDpopProof(
                    HttpMethod.Post.Method,
                    CanonicalHtu(uri),
                    authToken,
                    Volatile.Read(ref _dpopNonce),
                    CurrentUnixTime());
                request.Headers.TryAddWithoutValidation("DPoP", proof);
            }
            using var expiry = CancellationTokenSource.CreateLinkedTokenSource(ct);
            expiry.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, expiry.Token).ConfigureAwait(false);
            ObserveServerHeaders(response);
            if (response.StatusCode == HttpStatusCode.UpgradeRequired)
            {
                var errBytes = await TryReadErrorBytesAsync(response, 8192, expiry.Token).ConfigureAwait(false);
                throw CreateRevokedException(errBytes);
            }
            if (attachDpop && attempt == 0 && response.StatusCode == HttpStatusCode.Unauthorized &&
                TryGetDpopNonce(response) is { Length: > 0 } freshNonce)
            {
                var errBytes = await TryReadErrorBytesAsync(response, 8192, expiry.Token).ConfigureAwait(false);
                Volatile.Write(ref _dpopNonce, freshNonce);
                if (TryExtractErrorCode(errBytes).Equals("legacy_bearer_session", StringComparison.OrdinalIgnoreCase))
                    return (response.StatusCode, errBytes);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var errBytes = await TryReadErrorBytesAsync(response, 8192, expiry.Token).ConfigureAwait(false);
                return (response.StatusCode, errBytes);
            }
            if (response.Content.Headers.ContentLength > 9 * 1024 * 1024) throw new HumanError(Loc.T("ResponseTooLarge"));
            await response.Content.LoadIntoBufferAsync(9 * 1024 * 1024, expiry.Token).ConfigureAwait(false);
            byte[] data = await response.Content.ReadAsByteArrayAsync(expiry.Token).ConfigureAwait(false);
            return (response.StatusCode, data);
        }
        throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
    }

    private async Task<byte[]> Send(HttpMethod method, string path, object? body, CancellationToken token, int max=9*1024*1024, Grant? playback=null)
    {
        if (!path.StartsWith('/') || path.StartsWith("//",StringComparison.Ordinal) || path.Contains('\\'))
            throw new HumanError(Loc.T("InvalidApiAddress"));
        if (Origin.Length == 0)
            throw new HumanError(Loc.T("ConfigureBackendServerFirst"));
        var owner=User;
        byte[]? bodyBytes = body != null ? JsonSerializer.SerializeToUtf8Bytes(body, RequestJson) : null;
        string? sessionBearer = playback == null ? Volatile.Read(ref _bearer) : null;
        bool useDpop = playback == null && !Personal && _useDpop && _attestation.IsAvailable && !string.IsNullOrEmpty(sessionBearer);
        var uri = new Uri(Origin + path);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var request=new HttpRequestMessage(method, uri);
            if(playback!=null)
            {
                if(!Personal || playback.Origin!=Endpoints.Personal || method!=HttpMethod.Get || !path.StartsWith("/track/?",StringComparison.Ordinal))
                    throw new HumanError(Loc.T("InvalidRadioAuthorization"));
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",playback.Token);
            }
            else if (useDpop)
            {
                request.Headers.Authorization=new AuthenticationHeaderValue("DPoP",sessionBearer!);
                string proof = _attestation.CreateDpopProof(
                    method.Method,
                    CanonicalHtu(uri),
                    sessionBearer,
                    Volatile.Read(ref _dpopNonce),
                    CurrentUnixTime());
                request.Headers.TryAddWithoutValidation("DPoP", proof);
            }
            else if (!string.IsNullOrEmpty(sessionBearer))
            {
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",sessionBearer);
            }
            if (bodyBytes!=null) request.Content=CreateJsonContent(bodyBytes);
            using var expiry=CancellationTokenSource.CreateLinkedTokenSource(token);
            expiry.CancelAfter(TimeSpan.FromSeconds(30));
            using var response=await _http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,expiry.Token).ConfigureAwait(false);
            ObserveServerHeaders(response);
            if (response.StatusCode == HttpStatusCode.UpgradeRequired)
            {
                var errBytes = await TryReadErrorBytesAsync(response, 8192, expiry.Token).ConfigureAwait(false);
                throw CreateRevokedException(errBytes);
            }
            if (useDpop && attempt == 0 && response.StatusCode == HttpStatusCode.Unauthorized &&
                TryGetDpopNonce(response) is { Length: > 0 } freshNonce)
            {
                Volatile.Write(ref _dpopNonce, freshNonce);
                continue;
            }
            if(playback==null && response.StatusCode==HttpStatusCode.Unauthorized && owner!=null &&
                ReferenceEquals(owner,User) && request.Headers.Authorization?.Parameter==Volatile.Read(ref _bearer))
                Interlocked.Exchange(ref _expired,owner);
            if(Personal && response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                && response.Headers.RetryAfter?.Delta is {} retryDelay
                && (path.StartsWith("/personal/playlists/",StringComparison.Ordinal) || path.StartsWith("/personal/favorites",StringComparison.Ordinal)
                    || path.StartsWith("/personal/favorite-ids",StringComparison.Ordinal)
                    || path.StartsWith("/playlist/",StringComparison.Ordinal) || path.StartsWith("/album/",StringComparison.Ordinal)))
                throw new PageBackoff((int)Math.Clamp(Math.Ceiling(retryDelay.TotalSeconds),1,86400),response.StatusCode);
            if(!Personal && response.StatusCode==HttpStatusCode.TooManyRequests
                && (path.StartsWith("/radio/playlists",StringComparison.Ordinal) || path.StartsWith("/info/",StringComparison.Ordinal)))
            {
                int waitSec=2;
                if(response.Headers.RetryAfter?.Delta is {} delta)
                    waitSec=(int)Math.Clamp(Math.Ceiling(delta.TotalSeconds),1,60);
                else if(response.Headers.RetryAfter?.Date is {} retryAt)
                    waitSec=(int)Math.Clamp(Math.Ceiling((retryAt-DateTimeOffset.UtcNow).TotalSeconds),1,60);
                throw new PageBackoff(waitSec,response.StatusCode);
            }
            if(Personal && !response.IsSuccessStatusCode && (path.StartsWith("/track/",StringComparison.Ordinal)
                || (UsesV2 && path=="/launcher/playback" && response.StatusCode!=HttpStatusCode.Unauthorized)))
            {
                string code="";
                try
                {
                    await response.Content.LoadIntoBufferAsync(4096,expiry.Token).ConfigureAwait(false);
                    var reason=JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(expiry.Token).ConfigureAwait(false));
                    code=reason.Str("error");
                }
                catch(Exception e) when(e is JsonException or HttpRequestException){}
                if(playback!=null && response.StatusCode==HttpStatusCode.Unauthorized && code is "unauthorized" or "expired")
                    throw new ExpiredPlaybackGrant();
                throw new PersonalAudioFailure(TidalAudioIssue.From(code));
            }
            if(Personal && response.StatusCode==HttpStatusCode.Forbidden && path.StartsWith("/personal/",StringComparison.Ordinal))
            {
                string code="";
                try
                {
                    await response.Content.LoadIntoBufferAsync(4096,expiry.Token).ConfigureAwait(false);
                    var reason=JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(expiry.Token).ConfigureAwait(false));
                    code=reason.Str("error");
                }
                catch(Exception e) when(e is JsonException or HttpRequestException){}
                if(code=="write_consent_required")
                    throw new HumanError(Loc.T("AuthorizePlaylistSync"));
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > max) throw new HumanError(Loc.T("ResponseTooLarge"));
            await response.Content.LoadIntoBufferAsync(max,expiry.Token).ConfigureAwait(false);
            return await response.Content.ReadAsByteArrayAsync(expiry.Token).ConfigureAwait(false);
        }
        throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
    }
    internal async Task<JsonElement> Call(string path, CancellationToken ct, HttpMethod? method=null, object? body=null)
    {
        var bytes=await Send(method??HttpMethod.Get,path,body,ct).ConfigureAwait(false);
        if (bytes.Length==0) return default;
        return JsonSerializer.Deserialize<JsonElement>(bytes,Workspace.Json);
    }
    private UserInfo ParseUser(JsonElement j)
    {
        var name=j.Str("name",Loc.T("RadioMixerUser"));
        return new UserInfo(j.Str("id"),Format.SafeTitle(name,72),Format.SafeTitle(j.Str("email"),220),
            Origin==Endpoints.Existing && j.Yes("isOwner"));
    }
    private HumanError MapGoogleLoginFailure(HttpStatusCode status, string errCode)
    {
        if (status == HttpStatusCode.TooManyRequests)
            return new HumanError(Loc.T("RequestsLimited"));
        if (status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            return new HumanError(Loc.T("GoogleVerificationUnavailable"));
        bool attestationRequired =
            errCode.Equals("official_client_required", StringComparison.OrdinalIgnoreCase) ||
            errCode.Equals("attestation_required", StringComparison.OrdinalIgnoreCase) ||
            errCode.Equals("untrusted_client", StringComparison.OrdinalIgnoreCase);
        if (attestationRequired || (!_attestation.IsAvailable && status == HttpStatusCode.Forbidden && _attestation.UnavailableReason != AttestationUnavailableReason.NotSupported))
        {
            return new HumanError(_attestation.UnavailableReason switch
            {
                AttestationUnavailableReason.MissingLibrary => Loc.T("GoogleAttestationMissing"),
                AttestationUnavailableReason.HostMismatch => Loc.T("GoogleAttestationMismatch"),
                AttestationUnavailableReason.LoadFailed or AttestationUnavailableReason.UnsafePath => Loc.T("GoogleAttestationBlocked"),
                _ => Loc.T("GoogleAttestationRequired")
            });
        }
        if (status == HttpStatusCode.Forbidden &&
            (errCode.Equals("banned", StringComparison.OrdinalIgnoreCase) ||
             errCode.Equals("account_banned", StringComparison.OrdinalIgnoreCase) ||
             errCode.Equals("ip_banned", StringComparison.OrdinalIgnoreCase) ||
             errCode.Equals("access_denied", StringComparison.OrdinalIgnoreCase)))
        {
            return new HumanError(Loc.T("ProfileAccessDenied"));
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new HumanError(Loc.T("GoogleConfirmationRejected"));
        return new HumanError(Loc.T("GoogleVerificationUnavailable"));
    }

    private static bool IsRecoverableAttestationRetry(HttpStatusCode status, string errCode) =>
        status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout ||
        (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden &&
         (errCode.Equals("attestation_expired", StringComparison.OrdinalIgnoreCase) ||
          errCode.Equals("replay_detected", StringComparison.OrdinalIgnoreCase) ||
          errCode.Equals("invalid_attestation", StringComparison.OrdinalIgnoreCase)));

    private async Task<UserSession> PostGoogleLoginAsync(
        string path,
        Func<JsonElement, object> attestedPayload,
        object fallbackPayload,
        CancellationToken token)
    {
        if (_attestation.IsAvailable)
        {
            for (int round = 0; round < 2; round++)
            {
                try
                {
                    var (supported, attestation) = await RequestAttestationChallengeAsync(token).ConfigureAwait(false);
                    if (!supported) break;
                    var (status, bytes) = await SendAttestedPostAsync(
                        path, attestedPayload(attestation), null, null, attachDpop: true, token).ConfigureAwait(false);
                    if ((int)status is >= 200 and <= 299)
                    {
                        var doc = bytes.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(bytes, Workspace.Json);
                        _useDpop = true;
                        return AcceptLogin(doc);
                    }
                    string errCode = TryExtractErrorCode(bytes);
                    if (round == 0 && IsRecoverableAttestationRetry(status, errCode))
                    {
                        await Task.Delay((int)status >= 500 ? 600 : 250, token).ConfigureAwait(false);
                        continue;
                    }
                    throw MapGoogleLoginFailure(status, errCode);
                }
                catch (ClientVersionRevokedException) { throw; }
                catch (HumanError) { throw; }
                catch (HttpRequestException ex) when (round == 0 && ex.StatusCode is null or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {
                    await Task.Delay(600, token).ConfigureAwait(false);
                }
            }
        }

        _useDpop = false;
        for (int round = 0; round < 2; round++)
        {
            try
            {
                var (status, bytes) = await SendAttestedPostAsync(
                    path, fallbackPayload, null, null, attachDpop: false, token).ConfigureAwait(false);
                if ((int)status is >= 200 and <= 299)
                {
                    var doc = bytes.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(bytes, Workspace.Json);
                    return AcceptLogin(doc);
                }
                string errCode = TryExtractErrorCode(bytes);
                if (round == 0 && status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {
                    await Task.Delay(600, token).ConfigureAwait(false);
                    continue;
                }
                throw MapGoogleLoginFailure(status, errCode);
            }
            catch (ClientVersionRevokedException) { throw; }
            catch (HumanError) { throw; }
            catch (HttpRequestException ex) when (round == 0 && ex.StatusCode is null or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            {
                await Task.Delay(600, token).ConfigureAwait(false);
            }
        }
        throw new HumanError(Loc.T("GoogleVerificationUnavailable"));
    }

    public async Task<UserSession> Google(CancellationToken ct, Action<Uri>? open=null, bool preferSite=false)
    {
        if(Personal) throw new HumanError(Loc.T("SelectOndaFirst"));
        if(Origin.Length==0) throw new HumanError(Loc.T("ConfigureBackendServerFirst"));
        if(!Protected)
        {
            var conf=await Call("/auth/config",ct);
            if(!conf.Yes("enabled")) throw new HumanError(Loc.T("GoogleUnavailable"));
            var id=conf.Str("googleClientId");
            return await BrowserLogin.Site(id,async (credential,token)=>
            {
                try
                {
                    return await PostGoogleLoginAsync(
                        "/auth/google",
                        attestation => new { credential, attestation },
                        new { credential },
                        token).ConfigureAwait(false);
                }
                catch(ClientVersionRevokedException) { throw; }
                catch(HumanError) { throw; }
                catch(HttpRequestException ex) when(ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {throw new HumanError(Loc.T("GoogleConfirmationRejected"));}
                catch(HttpRequestException ex) when(ex.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {throw new HumanError(Loc.T("GoogleVerificationUnavailable"));}
            },ct,open);
        }
        JsonElement gateway;
        try {gateway=await Call("/launcher/config",ct);}
        catch(HttpRequestException ex) when(Origin==Endpoints.Protected && ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {throw new SiteLoginOffered();}
        if(!gateway.Yes("googleEnabled")||gateway.Num("protocol")!=1) throw new HumanError(Loc.T("GoogleSignInNotConfigured"));
        // A 200 on /launcher/config does not guarantee Google accepts the hosted origin.
        // Old packages without a profile can use the same site login as a fresh install.
        if(preferSite && Origin==Endpoints.Protected && !SignedIn &&
           gateway.Yes("sitePlayback") && gateway.Yes("playbackEnabled"))
            throw new SiteLoginOffered();
        var flow=await BrowserLogin.Gateway(Origin,ct,open);
        return await PostGoogleLoginAsync(
            "/launcher/token",
            attestation => new { code = flow.Code, redirect_uri = flow.Redirect, code_verifier = flow.Verifier, attestation },
            new { code = flow.Code, redirect_uri = flow.Redirect, code_verifier = flow.Verifier },
            ct).ConfigureAwait(false);
    }
    private UserSession AcceptLogin(JsonElement result)
    {
        var token=result.Str("token");
        var user=ParseUser(result.Get("user"));
        if(token.Length is <12 or >16000 || string.IsNullOrWhiteSpace(user.Id)) throw new HumanError(Loc.T("UnknownSignInConfirmation"));
        ConsumeExpiration(); RefreshedToken=null; RefreshedSession=null; Volatile.Write(ref _bearer, token); User=user;
        return new UserSession(token,user,Origin);
    }
    public bool RejectedSession(HttpRequestException error) => error.StatusCode==HttpStatusCode.Unauthorized ||
        Origin==Endpoints.Existing && error.StatusCode==HttpStatusCode.Forbidden;
    public async Task Restore(UserSession session,CancellationToken ct)
    {
        if(session.Endpoint!=Origin || Personal || Origin.Length==0) throw new HumanError(Loc.T("SessionServerMismatch"));
        User=null;
        RefreshedToken=null;
        RefreshedSession=null;
        _useDpop=false;
        string activeToken=session.Token;
        Volatile.Write(ref _bearer, activeToken);
        try
        {
            if (_attestation.IsAvailable)
            {
                var (supported, attestation) = await RequestAttestationChallengeAsync(ct).ConfigureAwait(false);
                if (supported)
                {
                    var verify = await SendAttestedPostAsync(
                        AttestPath("verify"), new { attestation }, "DPoP", activeToken, attachDpop: true, ct).ConfigureAwait(false);
                    if ((int)verify.Status is >= 200 and <= 299)
                    {
                        _useDpop = true;
                        if (verify.Body.Length > 0)
                        {
                            var verifyDoc = JsonSerializer.Deserialize<JsonElement>(verify.Body, Workspace.Json);
                            string rotated = verifyDoc.Str("token");
                            if (rotated.Length is >= 12 and <= 16000 && rotated != activeToken)
                            {
                                activeToken = rotated;
                                Volatile.Write(ref _bearer, activeToken);
                                RefreshedToken = activeToken;
                            }
                        }
                    }
                    else if (verify.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                    {
                        _useDpop = false;
                    }
                    else if (verify.Status == HttpStatusCode.Unauthorized ||
                             (verify.Status == HttpStatusCode.Forbidden &&
                              TryExtractErrorCode(verify.Body).Equals("upgrade_required", StringComparison.OrdinalIgnoreCase)))
                    {
                        string errCode = TryExtractErrorCode(verify.Body);
                        bool attestationRejected = errCode is "invalid_attestation" or "attestation_failed"
                            or "untrusted_client" or "attestation_expired" or "replay_detected";
                        if (attestationRejected)
                            throw new HttpRequestException(null, null, verify.Status);

                        // Transparent legacy Bearer -> DPoP session upgrade (zero logout).
                        var (upgradeSupported, upgradeAttestation) = await RequestAttestationChallengeAsync(ct).ConfigureAwait(false);
                        if (upgradeSupported)
                        {
                            var upgrade = await SendAttestedPostAsync(
                                AttestPath("upgrade"),
                                new { attestation = upgradeAttestation },
                                "Bearer",
                                activeToken,
                                attachDpop: true,
                                ct).ConfigureAwait(false);
                            if ((int)upgrade.Status is >= 200 and <= 299)
                            {
                                if (upgrade.Body.Length > 0)
                                {
                                    var upgradeDoc = JsonSerializer.Deserialize<JsonElement>(upgrade.Body, Workspace.Json);
                                    string upgraded = upgradeDoc.Str("token");
                                    if (upgraded.Length is >= 12 and <= 16000 && upgraded != activeToken)
                                    {
                                        activeToken = upgraded;
                                        Volatile.Write(ref _bearer, activeToken);
                                        RefreshedToken = activeToken;
                                    }
                                }
                                _useDpop = true;
                            }
                            else if (upgrade.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                            {
                                _useDpop = false;
                            }
                            else
                            {
                                throw new HttpRequestException(null, null, upgrade.Status);
                            }
                        }
                        else
                        {
                            _useDpop = false;
                        }
                    }
                    else
                    {
                        throw new HttpRequestException(null, null, verify.Status);
                    }
                }
            }

            var response=await Call("/auth/me",ct).ConfigureAwait(false);
            var user=ParseUser(response.Get("user").Or(response));
            if(user.Id!=session.User.Id) throw new HumanError(Loc.T("ProfileChangedSignIn"));
            User=user;
            if (RefreshedToken != null)
            {
                var updated = new UserSession(activeToken, user, Origin);
                RefreshedSession = updated;
                SessionRefreshed?.Invoke(updated);
            }
        }
        catch
        {
            Volatile.Write(ref _bearer, null);
            User=null;
            _useDpop=false;
            RefreshedToken=null;
            RefreshedSession=null;
            throw;
        }
    }
    public void SetPersonal(string name,string libraryKey="local",bool libraryOnly=false,bool searchEnabled=false,bool playbackRequested=false,bool writeEnabled=false)
    {
        if(!Personal) throw new InvalidOperationException();
        _personalGrant=default;
        UsesV2=libraryOnly;
        SearchEnabled=!UsesV2||searchEnabled;
        LibraryOnly=UsesV2&&!playbackRequested;
        WriteEnabled=!UsesV2||writeEnabled;
        LastTidalFolders=null;
        TidalFoldersSupported=false;
        ConsumeExpiration();User=new(libraryKey,string.IsNullOrWhiteSpace(name)?"TIDAL":name,"");
    }
    public async Task Logout(CancellationToken ct)
    {
        try
        {
            if(SignedIn && Origin==Endpoints.Existing && SitePlayback)
            {
                using var expiry=CancellationTokenSource.CreateLinkedTokenSource(ct);
                expiry.CancelAfter(TimeSpan.FromSeconds(2));
                try {await Call("/desktop/launcher/site-logout",expiry.Token,HttpMethod.Post);}
                catch(Exception ex) when(!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException){}
            }
            await Call(Personal?"/personal/logout":"/auth/logout",ct,HttpMethod.Post);
        }
        finally
        {
            ClearWarmedTrack(); User=null; _personalGrant=default; _communityGrant=default;
            LastTidalFolders=null; TidalFoldersSupported=false;
            if(!Personal)
            {
                Volatile.Write(ref _bearer, null);
                _useDpop=false;
                RefreshedToken=null;
                RefreshedSession=null;
            }
        }
    }
    public Task<Grant> GetGrant(CancellationToken ct)=>GetGrant(ct,null);
    private async Task<Grant> GetGrant(CancellationToken ct,Grant? expired)
    {
        if (!SignedIn||!CanAuthorizeRadio) throw new HumanError(Loc.T("SignInToConnectRadio"));
        if(!Personal)return await RequestGrant(ct).ConfigureAwait(false);
        var owner=User;
        await _grantRequest.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if(owner==null || !ReferenceEquals(owner,User) || !CanAuthorizeRadio)
                throw new HumanError(Loc.T("TidalProfileChanged"));
            if(ReferenceEquals(_personalGrant.Account,owner) && _personalGrant.Grant is {} existing &&
                !ReferenceEquals(existing,expired) && existing.RenewAfter>DateTimeOffset.UtcNow)return existing;
            var fresh=await RequestGrant(ct).ConfigureAwait(false);
            if(!ReferenceEquals(owner,User) || !SignedIn)throw new HumanError(Loc.T("TidalProfileChanged"));
            _personalGrant=(owner,fresh);
            return fresh;
        }
        finally{_grantRequest.Release();}
    }
    private sealed class ExpiredPlaybackGrant : Exception {}

    // Keep the launcher and playback authorizations separate, including on renewal.
    // A local 401 can occur after sleep. Only the same profile may renew once.
    // A provider refusal, including a PREVIEW presentation, is final for this attempt.
    internal async Task<(JsonElement Data,Grant Grant)> OpenPersonalTrack(long id,string quality,CancellationToken ct)
    {
        var owner=User;
        if(!Personal || owner==null || !SignedIn || LibraryOnly || id<1)
            throw new HumanError(Loc.T("AllowTidalPlayback"));
        var path="/track/?id="+id.ToString(System.Globalization.CultureInfo.InvariantCulture)+"&quality="+Q(quality);
        Grant? expired=null;
        void CheckProfile()
        {
            ct.ThrowIfCancellationRequested();
            if(!ReferenceEquals(owner,User) || !SignedIn || LibraryOnly)throw new HumanError(Loc.T("TidalProfileChanged"));
        }
        while(true)
        {
            CheckProfile();
            var grant=await GetGrant(ct,expired).ConfigureAwait(false);
            CheckProfile();
            try
            {
                var bytes=await Send(HttpMethod.Get,path,null,ct,1024*1024,grant).ConfigureAwait(false);
                CheckProfile();
                return (JsonSerializer.Deserialize<JsonElement>(bytes,Workspace.Json).Get("data"),grant);
            }
            catch(ExpiredPlaybackGrant) when(expired==null){expired=grant;}
            catch(ExpiredPlaybackGrant){throw new PersonalAudioFailure(TidalAudioIssue.From("local_grant_expired"));}
        }
    }

    private async Task<Grant> RequestGrant(CancellationToken ct)
    {
        var response=await Call(Protected?"/launcher/playback":"/desktop/launcher/site-playback",ct,HttpMethod.Post).ConfigureAwait(false);
        string value=response.Str("token");
        if (!Regex.IsMatch(value,@"\Armp2_[a-zA-Z0-9_-]{43}\z")) throw new HumanError(Loc.T("InvalidRadioAuthorization"));
        return new Grant(value, DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(response.Num("expiresIn",300)-70,5,230)),Protected?Origin:Endpoints.Protected);
    }
    internal async Task<TidalAudioIssue?> GameAudioIssue(long trackId,CancellationToken ct)
    {
        var user=User;
        if(!Personal||!UsesV2||!SignedIn||user==null||trackId<=0)return null;
        var result=await Call("/personal/playback-status",ct).ConfigureAwait(false);
        var code=result.Str("code");
        if(!ReferenceEquals(User,user)||code is "" or "full" ||
            result.Str("trackId")!=trackId.ToString(System.Globalization.CultureInfo.InvariantCulture))return null;
        return TidalAudioIssue.From(code);
    }
    public async Task<Track?> TrackInfo(long id,CancellationToken ct) =>
        Track.Parse((await Call("/info/?id="+id,ct).ConfigureAwait(false)).Get("data"));
    public async Task<List<Track>> Recommendations(long id,CancellationToken ct)
    {
        if(id<=0)return [];
        var r=await Call("/recommendations/?id="+id,ct).ConfigureAwait(false);
        var data=r.Get("data").Or(r);
        return Track.Read(data.Get("items").Or(data.Get("tracks").Get("items")));
    }
    public async Task<List<Track>> Search(string term,CancellationToken ct,int offset=0) =>
        (await SearchTracksPage(term,ct,offset).ConfigureAwait(false)).Items;

    public async Task<List<Mix>> SearchLists(string term,bool albums,CancellationToken ct) =>
        (await SearchCollections(term,albums,ct,0,includeUsers:false).ConfigureAwait(false)).Items;

    public async Task<SearchPage<Track>> SearchTracksPage(string term,CancellationToken ct,int offset=0)
    {
        var data=await SearchCatalog(term,"s",ct,offset).ConfigureAwait(false);
        return ReadSearchPage<Track>(data.Get("tracks").Or(data),Track.Parse,ct,offset);
    }

    public Task<SearchPage<Mix>> SearchListsPage(string term,bool albums,CancellationToken ct,int offset=0) =>
        SearchCollections(term,albums,ct,offset,includeUsers:!albums && Origin==Endpoints.Existing);

    // A track title may have no same-name release. Verify its actual parent
    // with the active catalogue before showing it in Album results.
    public async Task<Mix?> AlbumSummary(long id,CancellationToken ct)
    {
        if(!CanSearchCatalog || Origin!=Endpoints.Existing || id<=0)return null;
        var response=await Call($"/album/?id={id}&limit=1&offset=0",ct).ConfigureAwait(false);
        var album=Mix.Parse(response.Get("data").Or(response),ListKind.Album);
        if(album.Id!=id.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            album.Title==album.Id || album.Title.Length==0)return null;
        // The metadata request contained only one row, never a playable queue.
        return album with {Tracks=[]};
    }

    internal const int ArtistTopTracksPageSize=100;
    internal const int ArtistSupplementSearchPageSize=50;

    internal Task<JsonElement> ArtistProfileRaw(long id,CancellationToken ct) =>
        !CanSearchArtists || id<=0
            ? Task.FromResult(default(JsonElement))
            : Call($"/artist/?id={id}",ct);

    internal Task<JsonElement> ArtistCatalogRaw(long id,int limit,int offset,bool tracksOnly,CancellationToken ct)
    {
        if(!CanSearchArtists || id<=0 || offset<0)return Task.FromResult(default(JsonElement));
        int size=Math.Clamp(limit,1,ArtistTopTracksPageSize);
        string mode=tracksOnly?"&tracks_only=true":"";
        return Call($"/artist/?f={id}&skip_tracks=true{mode}&limit={size}&offset={offset}",ct);
    }

    internal Task<JsonElement> ArtistTrackSearchRaw(string term,int limit,int offset,CancellationToken ct)
    {
        term=term.Trim();
        if(!CanSearchArtists || term.Length==0 || offset<0 || offset>MaxSearchOffset)
            return Task.FromResult(default(JsonElement));
        int size=Math.Clamp(limit,1,100);
        return Call($"/search/?s={Q(term)}&limit={size}&offset={offset}",ct);
    }

    internal Task<JsonElement> AlbumTracksRaw(long id,CancellationToken ct) =>
        !CanSearchCatalog || Origin!=Endpoints.Existing || id<=0
            ? Task.FromResult(default(JsonElement))
            : Call($"/album/?id={id}&limit=100&offset=0",ct);

    private async Task<SearchPage<Mix>> SearchCollections(string term,bool albums,CancellationToken ct,
        int offset,bool includeUsers)
    {
        Mix? Parse(JsonElement entry)
        {
            var mix=Mix.Parse(entry,albums?ListKind.Album:ListKind.PublicPlaylist);
            bool valid=albums ? long.TryParse(mix.Id,out var id) && id>0 :
                Guid.TryParse(mix.Id,out var uuid) && uuid!=Guid.Empty;
            return valid && mix.Title.Length>0 ? mix : null;
        }
        var data=await SearchCatalog(term,albums?"al":"p",ct,offset,includeUsers).ConfigureAwait(false);
        var main=ReadSearchPage<Mix>(data.Get(albums?"albums":"playlists").Or(data),Parse,ct,offset);
        // Most catalog responses combine all playlist types in playlists.items.
        // If a provider separates them, both groups share the requested offset.
        if(!includeUsers || data.Get("userPlaylists").ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return main;
        var users=ReadSearchPage<Mix>(data.Get("userPlaylists"),Parse,ct,offset);
        if(users.Items.Count==0 && !users.HasMore)return main;
        if(main.Items.Count==0 && !main.HasMore)return users;
        var merged=main.Items.Concat(users.Items).DistinctBy(m=>m.Id,StringComparer.OrdinalIgnoreCase).ToList();
        int repeated=main.Items.Count+users.Items.Count-merged.Count;
        // Never skip rows in the shorter group or advance by the sum of both pages.
        int next=main.HasMore && users.HasMore ? Math.Min(main.NextOffset,users.NextOffset) :
            main.HasMore ? main.NextOffset : users.HasMore ? users.NextOffset : Math.Max(main.NextOffset,users.NextOffset);
        int total=(int)Math.Min(int.MaxValue,(long)main.Total+users.Total-repeated);
        return new(merged,next,main.HasMore || users.HasMore,total);
    }

    public async Task<SearchPage<SearchArtist>> SearchArtistsPage(string term,CancellationToken ct,int offset=0)
    {
        var data=await SearchCatalog(term,"a",ct,offset).ConfigureAwait(false);
        // Catalog /search/?a= may include a separate tracks group.
        return ReadSearchPage<SearchArtist>(data.Get("artists").Or(data),entry=>
        {
            var artist=entry.Get("artist").Or(entry.Get("item")).Or(entry);
            var credit=ArtistCredit.Parse(artist);
            if(credit.Id<=0 || credit.Name.Length==0)return null;
            return new(credit,Format.AlbumSlug(artist.Str("picture")),Math.Clamp(artist.Num("popularity"),0,100));
        },ct,offset);
    }

    internal const int SearchPageSize=25;
    internal const int SearchBatchTarget=48;
    private const int SearchMaxPagesPerBatch=4;
    private int MaxSearchOffset=>Personal ? 50000 : Protected ? 10000 : int.MaxValue-SearchPageSize;

    public Task<SearchPage<Track>> SearchTracksBatch(string term,CancellationToken ct,int offset=0,
        int targetCount=SearchBatchTarget,Func<Track,bool>? accept=null,
        IReadOnlySet<long>? alreadySeen=null,CancellationToken hardCancel=default,int maxPages=SearchMaxPagesPerBatch) =>
        ReadSearchBatchAsync(offset,targetCount,maxPages,static t=>t.Id,accept,alreadySeen,null,
            (off,token)=>SearchTracksPage(term,token,off),ct,hardCancel);

    public Task<SearchPage<Mix>> SearchListsBatch(string term,bool albums,CancellationToken ct,int offset=0,
        int targetCount=SearchBatchTarget,Func<Mix,bool>? accept=null,
        IReadOnlySet<string>? alreadySeen=null,CancellationToken hardCancel=default,int maxPages=SearchMaxPagesPerBatch) =>
        ReadSearchBatchAsync(offset,targetCount,maxPages,static m=>m.Id,accept,alreadySeen,StringComparer.OrdinalIgnoreCase,
            (off,token)=>SearchListsPage(term,albums,token,off),ct,hardCancel);

    public Task<SearchPage<SearchArtist>> SearchArtistsBatch(string term,CancellationToken ct,int offset=0,
        int targetCount=SearchBatchTarget,Func<SearchArtist,bool>? accept=null,
        IReadOnlySet<long>? alreadySeen=null,CancellationToken hardCancel=default,int maxPages=SearchMaxPagesPerBatch) =>
        ReadSearchBatchAsync(offset,targetCount,maxPages,static a=>a.Credit.Id,accept,alreadySeen,null,
            (off,token)=>SearchArtistsPage(term,token,off),ct,hardCancel);

    private async Task<SearchPage<T>> ReadSearchBatchAsync<T,TKey>(
        int startOffset,
        int targetCount,
        int maxPages,
        Func<T,TKey> keyOf,
        Func<T,bool>? accept,
        IReadOnlySet<TKey>? alreadySeen,
        IEqualityComparer<TKey>? comparer,
        Func<int,CancellationToken,Task<SearchPage<T>>> fetchPage,
        CancellationToken ct,
        CancellationToken hardCancel) where TKey:notnull
    {
        targetCount=Math.Clamp(targetCount,1,200);
        maxPages=Math.Clamp(maxPages,1,6);
        var items=new List<T>(Math.Max(SearchPageSize,targetCount));
        var seen=comparer!=null ? new HashSet<TKey>(comparer) : new HashSet<TKey>();
        int usable=0;
        int offset=startOffset;
        int total=0;
        bool hasMore=false;

        for(int pageIndex=0;pageIndex<maxPages;pageIndex++)
        {
            if(ct.IsCancellationRequested)
            {
                if(pageIndex>0 && !hardCancel.IsCancellationRequested)
                    return new(items,offset,offset<=MaxSearchOffset,Math.Max(total,offset));
                ct.ThrowIfCancellationRequested();
            }
            SearchPage<T> page;
            try
            {
                page=await fetchPage(offset,ct).ConfigureAwait(false);
            }
            catch(Exception ex) when(pageIndex>0 && !hardCancel.IsCancellationRequested && ArtistCatalog.Unavailable(ex))
            {
                // Keep items already fetched from earlier pages in this batch and
                // preserve the raw cursor so the next scroll resumes seamlessly.
                return new(items,offset,offset<=MaxSearchOffset,Math.Max(total,offset));
            }

            foreach(var item in page.Items)
            {
                var key=keyOf(item);
                if(!seen.Add(key) || alreadySeen?.Contains(key)==true)continue;
                items.Add(item);
                if(accept==null || accept(item))usable++;
            }

            int prevOffset=offset;
            offset=page.NextOffset;
            total=Math.Max(total,page.Total);
            hasMore=page.HasMore && offset>prevOffset && offset<=MaxSearchOffset;

            if(!hasMore || usable>=targetCount)break;
        }

        return new(items,offset,hasMore,Math.Max(total,offset));
    }
    private async Task<JsonElement> SearchCatalog(string term,string key,CancellationToken ct,int offset,
        bool includeUsers=false)
    {
        ct.ThrowIfCancellationRequested();
        term=term.Trim();
        if(!CanSearchCatalog || key=="a" && !CanSearchArtists || term.Length==0 || offset<0 || offset>MaxSearchOffset)
            return default;

        string option=includeUsers?"&includeUserPlaylists=true":"";
        var response=await Call($"/search/?{key}={Q(term)}&limit={SearchPageSize}&offset={offset}{option}",ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return response.Get("data").Or(response);
    }

    private SearchPage<T> ReadSearchPage<T>(JsonElement page,Func<JsonElement,T?> parse,
        CancellationToken ct,int offset) where T:class
    {
        const int size=SearchPageSize;
        if(page.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))return new([],0,false,0);
        var rows=page.Get("items").Or(page);
        if(page.Num("offset",offset)!=offset)return new([],offset,false,offset);
        var items=new List<T>(size);
        int count=0;
        foreach(var row in rows.Items().Take(size))
        {
            ct.ThrowIfCancellationRequested();
            ++count;
            if(parse(row) is {} item)items.Add(item);
        }

        // The cursor counts source rows, even when invalid entries were removed
        // by the provider or when the view hides a region-restricted item.
        int consumed=page.Num("consumed",count);
        if(consumed<count || consumed>size)consumed=count;
        int next=page.Num("nextOffset",offset+consumed);
        if(next<offset+consumed || next>offset+size)next=offset+consumed;
        int total=page.Num("totalNumberOfItems",-1);
        bool more=page.Get("hasMore").ValueKind switch
        {
            JsonValueKind.True=>true,
            JsonValueKind.False=>false,
            _=>total>0 ? next<total : count>=Math.Clamp(page.Num("limit",size),1,size)
        };
        return new(items,next,more && next>offset && next<=MaxSearchOffset,Math.Max(next,total));
    }

    public IReadOnlyList<RemotePlaylistFolder>? LastTidalFolders { get; private set; }
    public bool TidalFoldersSupported { get; private set; }

    public async Task<List<Mix>> Library(CancellationToken ct, bool forceRefresh = false) =>
        (await LibraryWithFoldersAsync(ct, forceRefresh).ConfigureAwait(false)).Lists;

    public async Task<(List<Mix> Lists, IReadOnlyList<RemotePlaylistFolder>? Folders)> LibraryWithFoldersAsync(CancellationToken ct, bool forceRefresh = false)
    {
        if(!SignedIn) return ([], null);
        if (!Personal)
        {
            var r=await Call("/radio/playlists",ct).ConfigureAwait(false);
            return (r.Get("data").Items().Select(x=>Mix.Parse(x)).Where(x=>Format.MixerId(x.Id)).ToList(), null);
        }
        var lists = new List<Mix>();
        IReadOnlyList<RemotePlaylistFolder>? parsedFolders = null;
        for(int offset=0;offset<10000;)
        {
            string refreshParam = forceRefresh && offset == 0 ? "&refresh=1" : "";
            var raw=await Call($"/personal/playlists?offset={offset}&limit=50{refreshParam}",ct).ConfigureAwait(false);
            if (offset == 0)
            {
                var foldersEl = raw.Get("folders");
                if (foldersEl.ValueKind == JsonValueKind.Array)
                {
                    var folderList = new List<RemotePlaylistFolder>();
                    foreach (var item in foldersEl.Items())
                    {
                        string id = Format.SafeTitle(item.Str("id"), 96);
                        string name = Format.SafeTitle(item.Str("name"), PlaylistFolder.MaxNameLength);
                        if (id.Length == 0 || name.Length == 0) continue;
                        var plIds = item.Get("playlistIds").Items()
                            .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "")
                            .Where(pid => Guid.TryParseExact(pid, "D", out var g) && g != Guid.Empty)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        folderList.Add(new RemotePlaylistFolder(id, name, plIds));
                    }
                    parsedFolders = folderList;
                    TidalFoldersSupported = true;
                }
            }
            var items=raw.Get("items").Items().Select(x=>Mix.Parse(x,ListKind.Personal)).Where(x=>!string.IsNullOrEmpty(x.Id)).ToList();
            lists.AddRange(items.Where(item=>lists.All(x=>x.Id!=item.Id)));
            if(!AdvancePage(raw,50,ref offset,raw.Num("totalNumberOfItems"))) break;
        }
        if (parsedFolders != null) LastTidalFolders = parsedFolders;
        return (lists, parsedFolders);
    }

    public async Task<IReadOnlyList<RemotePlaylistFolder>?> ReadTidalFoldersAsync(CancellationToken ct, bool forceRefresh = false)
    {
        if (!SignedIn || !Personal || UsesV2) return null;
        try
        {
            string path = forceRefresh ? "/personal/folders?refresh=1" : "/personal/folders";
            var raw = await Call(path, ct).ConfigureAwait(false);
            if (!raw.Yes("supported")) return null;
            var itemsEl = raw.Get("items");
            if (itemsEl.ValueKind != JsonValueKind.Array) return null;
            var folderList = new List<RemotePlaylistFolder>();
            foreach (var item in itemsEl.Items())
            {
                string id = Format.SafeTitle(item.Str("id"), 96);
                string name = Format.SafeTitle(item.Str("name"), PlaylistFolder.MaxNameLength);
                if (id.Length == 0 || name.Length == 0) continue;
                var plIds = item.Get("playlistIds").Items()
                    .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "")
                    .Where(pid => Guid.TryParseExact(pid, "D", out var g) && g != Guid.Empty)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                folderList.Add(new RemotePlaylistFolder(id, name, plIds));
            }
            TidalFoldersSupported = true;
            LastTidalFolders = folderList;
            return folderList;
        }
        catch (HttpRequestException) { return null; }
    }

    public async Task<string?> CreateTidalFolderAsync(string name, CancellationToken ct)
    {
        if (!SignedIn || !Personal || UsesV2) return null;
        var res = await Call("/personal/folders", ct, HttpMethod.Post, new { name }).ConfigureAwait(false);
        string id = Format.SafeTitle(res.Str("id"), 96);
        return id.Length > 0 ? id : null;
    }

    public async Task RenameTidalFolderAsync(string folderId, string name, CancellationToken ct)
    {
        if (!SignedIn || !Personal || UsesV2 || string.IsNullOrWhiteSpace(folderId)) return;
        await Call("/personal/folders/" + Q(folderId), ct, HttpMethod.Patch, new { name }).ConfigureAwait(false);
    }

    public async Task MoveTidalFolderItemsAsync(string? targetFolderId, IReadOnlyList<string> playlistIds, CancellationToken ct)
    {
        if (!SignedIn || !Personal || UsesV2 || playlistIds.Count == 0) return;
        await Call("/personal/folders/move", ct, HttpMethod.Post,
            new { folderId = targetFolderId ?? "root", playlistIds = playlistIds.ToArray() }).ConfigureAwait(false);
    }

    public async Task DeleteTidalFolderAsync(string folderId, CancellationToken ct)
    {
        if (!SignedIn || !Personal || UsesV2 || string.IsNullOrWhiteSpace(folderId)) return;
        await Call("/personal/folders/" + Q(folderId), ct, HttpMethod.Delete).ConfigureAwait(false);
    }
    public async Task<Mix> MixerList(string id,CancellationToken ct)
    {
        if(!Format.ValidId(id,Personal)) throw new HumanError(Personal?Loc.T("SelectValidTidalPlaylist"):Loc.T("MixerPlaylistIdPrefix"));
        var result=await Call("/radio/playlists/"+id,ct).ConfigureAwait(false);
        var mix=Mix.Parse(result.Get("data"),Personal?(id=="favorites"?ListKind.Favorites:ListKind.Personal):ListKind.Mixer);
        if(mix.Id!=id) throw new HumanError(Loc.T("UnrecognizedPlaylist"));
        return mix;
    }
    private static bool AdvancePage(JsonElement page,int size,ref int offset,int total)
    {
        var items=page.Get("items");
        var count=items.ValueKind==JsonValueKind.Array ? items.GetArrayLength() : 0;
        var consumed=page.Num("consumed",count);
        if(consumed<=0 || consumed>50000)return false;
        offset+=consumed;
        if(page.Get("hasMore").ValueKind is JsonValueKind.True or JsonValueKind.False)return page.Yes("hasMore");
        return total>0 ? offset<total : consumed>=size;
    }
    public async Task PrepareStation(string id,CancellationToken ct)
    {
        if(!Personal||LibraryOnly||!SignedIn||!Format.ValidId(id,true))return;
        await Call("/personal/stations/"+Q(id)+"/prepare",ct,HttpMethod.Post).ConfigureAwait(false);
    }
    public async Task<Mix> FullList(Mix list,CancellationToken ct, IProgress<int>? progress=null, Action<IReadOnlyList<Track>,int>? pageReady=null,
        int resumeAt=0,Action<int>? checkpoint=null,Action<int>? waiting=null,bool forceRefresh=false) =>
        (await ReadListDetailed(list,ct,progress,50000,pageReady,resumeAt,checkpoint,waiting,forceRefresh).ConfigureAwait(false)).Mix;
    public async Task<List<Track>> FirstTracks(Mix list,CancellationToken ct)
    {
        if(list.Tracks.Count>0)return list.Tracks.Take(36).ToList();
        return (await ReadListDetailed(list,ct,null,36).ConfigureAwait(false)).Mix.Tracks.Take(36).ToList();
    }
    public async Task<(Mix Mix,bool Complete)> ReadFavoritesPreview(CancellationToken ct,bool forceRefresh=false)
    {
        var fav=new Mix("favorites",Mix.FavoritesMirrorTitle,"",0,[],ListKind.Favorites);
        return await ReadListDetailed(fav,ct,null,UsesV2?20:100,forceRefresh:forceRefresh).ConfigureAwait(false);
    }
    public Task<(Mix Mix,bool Complete)> ReadListWindow(Mix list,int maxTracks,CancellationToken ct,bool forceRefresh=false,
        List<Track>? occurrences=null) =>
        ReadListDetailed(list,ct,null,Math.Clamp(maxTracks,1,50000),forceRefresh:forceRefresh,occurrences:occurrences);
    private async Task<(Mix Mix,bool Complete)> ReadListDetailed(Mix list,CancellationToken ct, IProgress<int>? progress,int budget,Action<IReadOnlyList<Track>,int>? pageReady=null,
        int resumeAt=0,Action<int>? checkpoint=null,Action<int>? waiting=null,bool forceRefresh=false,
        List<Track>? occurrences=null)
    {
        if(list.Kind==ListKind.Mixer) return (await MixerList(list.Id,ct).ConfigureAwait(false), true);
        if(resumeAt<0 || resumeAt>budget || resumeAt>0 && (!Personal || list.Tracks.Count>resumeAt))
            throw new HumanError(Loc.T("ReopenPlaylistForSync"));
        var tracks=resumeAt>0?new List<Track>(list.Tracks):new List<Track>(); var total=forceRefresh ? 0 : list.Total;
        int reportedTotal=0;
        int size=Math.Min(100,budget);
        string url=list.Kind switch
        {
            ListKind.Personal when Personal && list.Id=="favorites" => "/personal/favorites?limit="+size,
            ListKind.Personal when Personal && Guid.TryParseExact(list.Id,"D",out _) => "/personal/playlists/"+Q(list.Id)+"/tracks?limit="+size,
            ListKind.Favorites when Personal => "/personal/favorites?limit="+size,
            ListKind.Album when long.TryParse(list.Id,out _) => "/album/?id="+Q(list.Id)+"&limit=100",
            ListKind.PublicPlaylist when Guid.TryParse(list.Id,out _) => "/playlist/?id="+Q(list.Id)+"&limit=100",
            _ => ""
        };
        if(url.Length==0) return (list, true);
        var seen=tracks.Select(t=>t.Id).ToHashSet();
        bool complete=false;
        for(int offset=resumeAt;offset<budget;)
        {
            JsonElement doc;
            string refreshParam = forceRefresh && (offset==0 || Personal && !UsesV2) ? "&refresh=1" : "";
            for(int retry=0;;retry++)
            {
                try{doc=await Call($"{url}&offset={offset}{refreshParam}",ct).ConfigureAwait(false);break;}
                catch(PageBackoff pause) when(pause.Seconds<=65 && retry<8)
                {
                    waiting?.Invoke(pause.Seconds);
                    await Task.Delay(TimeSpan.FromSeconds(pause.Seconds),ct).ConfigureAwait(false);
                }
            }
            var result=doc.Get("data").Or(doc);
            var items=result.Get("items");
            if(Personal && !UsesV2 && (items.ValueKind!=JsonValueKind.Array || result.Num("offset",offset)!=offset))
                throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            var page=Track.Read(items);
            // Only a user-initiated radio import needs the original order
            // before the library folds repeated IDs, including across pages.
            occurrences?.AddRange(page);
            int before=tracks.Count;
            foreach(var item in page) if(UsesV2 || seen.Add(item.Id)) tracks.Add(item);
            int reported=result.Num("totalNumberOfItems",result.Num("numberOfTracks",result.Get("playlist").Num("numberOfTracks",total)));
            if(reported>0)
            {
                total=UsesV2?Math.Max(reported,total):reported;
                reportedTotal=UsesV2?Math.Max(reported,reportedTotal):reported;
            }
            if(tracks.Count>before)pageReady?.Invoke(tracks.GetRange(before,tracks.Count-before),total);
            progress?.Report(tracks.Count);
            bool hasNext=AdvancePage(result,size,ref offset,total);
            if(!hasNext)
            {
                complete=!result.Yes("hasMore");
                if(Personal && !UsesV2 && (offset<result.Num("totalNumberOfItems",0) ||
                    result.Num("consumed",0)>0 && page.Count==0 && tracks.Count==0))
                    throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                break;
            }
            if(budget<=36 && page.Count>0)break;
            checkpoint?.Invoke(offset);
        }
        var mosaic=tracks.Select(t=>Format.AlbumSlug(t.Cover)).Where(s=>s.Length>0).Distinct().Take(4).ToArray();
        bool hasCustomCover=list.Cover.Length>0 && (list.Covers==null || list.Covers.Length==0 || !list.Covers.Contains(list.Cover,StringComparer.OrdinalIgnoreCase))
            && !mosaic.Contains(list.Cover,StringComparer.OrdinalIgnoreCase);
        string resolvedCover=hasCustomCover ? list.Cover : (mosaic.FirstOrDefault() ?? list.Cover);
        string[]? resolvedCovers=hasCustomCover ? null : (mosaic.Length>0 ? mosaic : list.Covers);
        var built=list with
        {
            Tracks=tracks,
            Total=Personal&&complete?tracks.Count:Math.Max(total,tracks.Count),
            ProviderTotal=reportedTotal>0 ? reportedTotal : (list.ProviderTotal>0 ? list.ProviderTotal : total),
            Cover=resolvedCover,
            Covers=resolvedCovers
        };
        return (built, complete);
    }
    private void RequireMixer()
    {
        if(!SignedIn || Personal) throw new HumanError(Loc.T("SignInForPlaylistEdits"));
    }
    public Task<Mix> Create(string name,IReadOnlyList<Track>? tracks,CancellationToken ct) =>
        CreateBatchedAsync(name,tracks,ct);
    public async Task<Mix> Change(string id,string? name,Track? track,bool remove,CancellationToken ct)
    {
        RequireMixer();
        if(!Format.MixerId(id)) throw new HumanError(Loc.T("InvalidPlaylistId"));
        var url="/radio/playlists/"+id;
        JsonElement r;
        if (track!=null)
            r=remove ? await Call(url+"/tracks/"+track.Id,ct,HttpMethod.Delete)
                     : await Call(url+"/tracks",ct,HttpMethod.Post,new{track=track.Payload()});
        else r=await Call(url,ct,HttpMethod.Patch,new{name});
        return Mix.Parse(r.Get("data"));
    }
    public async Task<Mix> AddTracksBatch(string id,IReadOnlyList<Track> tracks,CancellationToken ct)
    {
        RequireMixer();
        if(!Format.MixerId(id)) throw new HumanError(Loc.T("InvalidPlaylistId"));
        if(tracks.Count==0) return await MixerList(id,ct).ConfigureAwait(false);
        Mix saved=default!;
        for(int offset=0;offset<tracks.Count;offset+=MaxPlaylistWriteBatch)
        {
            ct.ThrowIfCancellationRequested();
            int take=Math.Min(MaxPlaylistWriteBatch,tracks.Count-offset);
            var batch=new object[take];
            for(int i=0;i<take;i++)batch[i]=tracks[offset+i].Payload();
            var r=await CallPlaylistWriteWithRetryAsync(
                "/radio/playlists/"+id+"/tracks",HttpMethod.Post,new{tracks=batch},ct).ConfigureAwait(false);
            saved=Mix.Parse(r.Get("data"));
        }
        return saved;
    }
    public async Task Delete(string id,CancellationToken ct)
    {
        RequireMixer();
        if(!Format.MixerId(id)) throw new HumanError(Loc.T("InvalidPlaylistId"));
        var result=await Call("/radio/playlists/"+id,ct,HttpMethod.Delete);
        if(result.ValueKind==JsonValueKind.Object && result.TryGetProperty("ok",out var ok) && ok.ValueKind==JsonValueKind.False)
            throw new HumanError(Loc.T("OperationFailed"));
    }
    public async Task<Mix> Reorder(Mix list,long trackId,int index,CancellationToken ct)
    {
        RequireMixer();
        if(!Format.MixerId(list.Id)||list.Kind!=ListKind.Mixer || list.Tracks.Count!=list.Total || list.Total>10000)
            throw new HumanError(Loc.T("ReopenPlaylistForUpdates"));
        var ids=list.Tracks.Select(t=>t.Id).ToList();
        if(index<0||index>=ids.Count || !ids.Remove(trackId))throw new HumanError(Loc.T("InvalidPosition"));
        ids.Insert(index,trackId);
        var response=await Call("/radio/playlists/"+list.Id,ct,HttpMethod.Patch,new {trackIds=ids});
        return Mix.Parse(response.Get("data"));
    }
    public async Task<JobProgress> Import(string? link,string? playlistName,string? playlistId,string? jobId,bool cancel,CancellationToken ct)
    {
        RequireMixer();
        JsonElement r;
        if (jobId==null)
            r=await Call("/radio/import/youtube",ct,HttpMethod.Post,new{url=link,playlistName,playlistId});
        else r=await Call("/radio/import/jobs/"+Q(jobId)+(cancel?"/cancel":""),ct,cancel?HttpMethod.Post:HttpMethod.Get);
        var x=r.Get("data");
        var job=x.Str("jobId",x.Str("id",jobId??""));
        if(string.IsNullOrEmpty(job)) throw new HumanError(Loc.T("ServerImportFailed"));
        return new JobProgress(job,x.Str("status"),x.Str("playlistId"),x.Num("processed"),x.Num("matched"),x.Num("total"),x.Num("failed"));
    }

    internal bool CanUseSharedMatchCache => SignedIn && !Personal && CanSearchCatalog && Origin.Length > 0;

    internal static bool IsValidSharedMatchCacheKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 160) return false;
        if (key.StartsWith("sp:uri:", StringComparison.Ordinal))
        {
            string rawUri = key["sp:uri:".Length..];
            string id = Format.ParseSpotifyTrackId(rawUri);
            return id.Length == 22 && string.Equals(rawUri, "spotify:track:" + id, StringComparison.Ordinal);
        }
        if (key.StartsWith("sp:isrc:", StringComparison.Ordinal))
        {
            string rawIsrc = key["sp:isrc:".Length..];
            string norm = Format.NormalizeIsrc(rawIsrc);
            return norm.Length > 0 && string.Equals(rawIsrc, norm, StringComparison.Ordinal);
        }
        return false;
    }

    private static object BuildMatchCacheTrackPayload(Track track)
    {
        var credits = track.Artists()
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .Take(6)
            .Select(a => new { id = Math.Max(0L, a.Id), name = Format.SafeTitle(a.Name, 80) })
            .ToArray();
        string artistDisplay = Format.SafeTitle(track.Artist, 200);
        if (artistDisplay.Length == 0 && credits.Length > 0)
            artistDisplay = Format.SafeTitle(string.Join(", ", credits.Select(c => c.name)), 200);
        string title = Format.SafeTitle(track.Title, 200);
        string albumTitle = Format.SafeTitle(track.Album, 200);
        string cover = Format.AlbumSlug(track.Cover);
        string quality = Format.SafeTitle(track.Quality, 32);
        string isrc = Format.NormalizeIsrc(track.Isrc);
        long albumId = Math.Max(0L, track.AlbumId);
        int duration = Math.Clamp(track.Seconds, 0, 86400);

        object payload = new
        {
            id = track.Id,
            title,
            artist = artistDisplay,
            artists = credits,
            albumId,
            albumTitle,
            cover,
            duration,
            audioQuality = quality,
            isrc,
            @explicit = track.Explicit
        };

        if (JsonSerializer.SerializeToUtf8Bytes(payload, RequestJson).Length <= 1900)
            return payload;

        return new
        {
            id = track.Id,
            title = Format.SafeTitle(title, 100),
            artist = Format.SafeTitle(artistDisplay, 100),
            artists = Array.Empty<object>(),
            albumId,
            albumTitle = Format.SafeTitle(albumTitle, 100),
            cover,
            duration,
            audioQuality = quality,
            isrc,
            @explicit = track.Explicit
        };
    }

    public async Task<Dictionary<string, Track>> LookupSharedMatchCacheAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var (matches, _) = await LookupSharedMatchCacheDetailedAsync(keys, ct).ConfigureAwait(false);
        return matches;
    }

    internal async Task<(Dictionary<string, Track> Matches, bool Failed)> LookupSharedMatchCacheDetailedAsync(
        IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var matches = new Dictionary<string, Track>(StringComparer.Ordinal);
        if (!CanUseSharedMatchCache || keys == null || keys.Count == 0)
            return (matches, false);

        var cleaned = new List<string>(keys.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < keys.Count; i++)
        {
            string k = keys[i];
            if (IsValidSharedMatchCacheKey(k) && seen.Add(k))
                cleaned.Add(k);
        }
        if (cleaned.Count == 0)
            return (matches, false);

        for (int offset = 0; offset < cleaned.Count; offset += MaxMatchCacheLookupBatch)
        {
            ct.ThrowIfCancellationRequested();
            int take = Math.Min(MaxMatchCacheLookupBatch, cleaned.Count - offset);
            var batch = new string[take];
            for (int i = 0; i < take; i++)
                batch[i] = cleaned[offset + i];

            using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stepCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var doc = await Call("/radio/match-cache/lookup", stepCts.Token, HttpMethod.Post, new { keys = batch }).ConfigureAwait(false);
                var matchesEl = doc.Get("matches").Or(doc.Get("data").Get("matches"));
                if (matchesEl.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in matchesEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    if (Track.Parse(prop.Value) is { Id: > 0, Unavailable: false, SpatialOnly: false } parsed)
                        matches[prop.Name] = parsed;
                }
            }
            catch (ClientVersionRevokedException) { throw; }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                                       ex is HttpRequestException or JsonException or IOException or HumanError or OperationCanceledException)
            {
                return (matches, true);
            }
        }

        return (matches, false);
    }

    public async Task<int> StoreSharedMatchCacheAsync(IReadOnlyList<SharedMatchCacheEntry> entries, CancellationToken ct = default)
    {
        if (!CanUseSharedMatchCache || entries == null || entries.Count == 0 || ct.IsCancellationRequested)
            return 0;

        var valid = new List<SharedMatchCacheEntry>(entries.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Track is { Id: > 0, Unavailable: false, SpatialOnly: false } &&
                !string.IsNullOrWhiteSpace(e.Track.Title) &&
                IsValidSharedMatchCacheKey(e.Key) &&
                seen.Add(e.Key))
            {
                valid.Add(e);
            }
        }
        if (valid.Count == 0)
            return 0;

        int stored = 0;
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(TimeSpan.FromSeconds(8));

        for (int offset = 0; offset < valid.Count; offset += MaxMatchCacheStoreBatch)
        {
            if (budgetCts.IsCancellationRequested) break;
            int take = Math.Min(MaxMatchCacheStoreBatch, valid.Count - offset);
            var batch = new object[take];
            for (int i = 0; i < take; i++)
            {
                var item = valid[offset + i];
                batch[i] = new { key = item.Key, track = BuildMatchCacheTrackPayload(item.Track) };
            }

            try
            {
                var doc = await Call("/radio/match-cache/store", budgetCts.Token, HttpMethod.Post, new { entries = batch }).ConfigureAwait(false);
                stored += Math.Max(0, doc.Num("stored", doc.Get("data").Num("stored", 0)));
            }
            catch (ClientVersionRevokedException) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or HumanError or OperationCanceledException)
            {
                break;
            }
        }

        return stored;
    }

    public async Task<(long[] Ids,string NextCursor,bool Done,int Total)> TidalFavoriteIdsPage(string? cursor,int pages,CancellationToken ct,bool forceRefresh=false)
    {
        if(!Personal||!SignedIn)return ([],"",true,0);
        string path="/personal/favorite-ids?pages="+Math.Clamp(pages,1,12);
        if(!string.IsNullOrEmpty(cursor))path+="&cursor="+Q(cursor);
        else if(forceRefresh)path+="&refresh=1";
        var r=await Call(path,ct).ConfigureAwait(false);
        var list=new List<long>();
        foreach(var el in r.Get("ids").Items())
            if(long.TryParse(el.ToString(),out var id) && id>0)list.Add(id);
        return (list.ToArray(),r.Str("nextCursor"),r.Yes("done"),r.Num("total"));
    }
    public async Task SetTidalFavorite(long trackId,bool save,CancellationToken ct)
    {
        if(!Personal||!SignedIn)throw new HumanError(Loc.T("LinkTidalForFavorites"));
        if(!WriteEnabled)throw new HumanError(Loc.T("AuthorizePlaylistSync"));
        await Call("/personal/favorites/"+trackId.ToString(System.Globalization.CultureInfo.InvariantCulture),ct,save?HttpMethod.Post:HttpMethod.Delete).ConfigureAwait(false);
    }
    public async Task AddTidalPlaylistTrack(string playlistId,long trackId,CancellationToken ct)
    {
        if(!Personal||!SignedIn)throw new HumanError(Loc.T("LinkTidalForPlaylistEdits"));
        if(!WriteEnabled)throw new HumanError(Loc.T("AuthorizePlaylistSync"));
        await Call("/personal/playlists/"+Q(playlistId)+"/tracks",ct,HttpMethod.Post,new{trackId}).ConfigureAwait(false);
    }
    public async Task RemoveTidalPlaylistTrack(string playlistId,long trackId,CancellationToken ct)
    {
        if(!Personal||!SignedIn)throw new HumanError(Loc.T("LinkTidalForPlaylistEdits"));
        if(!WriteEnabled)throw new HumanError(Loc.T("AuthorizePlaylistSync"));
        await Call("/personal/playlists/"+Q(playlistId)+"/tracks/"+trackId.ToString(System.Globalization.CultureInfo.InvariantCulture),ct,HttpMethod.Delete).ConfigureAwait(false);
    }
    public async Task<Mix> CreateTidalPlaylist(string name,IReadOnlyList<Track>? tracks,CancellationToken ct)
    {
        if(!Personal||!SignedIn)throw new HumanError(Loc.T("LinkTidalForPlaylistCreation"));
        if(!WriteEnabled)throw new HumanError(Loc.T("AuthorizePlaylistSync"));
        var trackIds=tracks?.Select(x=>x.Id).Where(x=>x>0).Distinct().ToArray()??[];
        var r=await Call("/personal/playlists",ct,HttpMethod.Post,new{name,trackIds}).ConfigureAwait(false);
        return Mix.Parse(r.Get("data"),ListKind.Personal);
    }
    public async Task<Mix> RenameTidalPlaylist(string playlistId,string name,CancellationToken ct)
    {
        if(!Personal||!SignedIn)throw new HumanError(Loc.T("LinkTidalForPlaylistRename"));
        if(!WriteEnabled)throw new HumanError(Loc.T("AuthorizePlaylistSync"));
        var r=await Call("/personal/playlists/"+Q(playlistId),ct,HttpMethod.Patch,new{name}).ConfigureAwait(false);
        return Mix.Parse(r.Get("data"),ListKind.Personal);
    }
    public async Task DeleteTidalPlaylist(string playlistId,CancellationToken ct)
    {
        if(!Personal||!SignedIn)throw new HumanError(Loc.T("LinkTidalForPlaylistDeletion"));
        if(!WriteEnabled)throw new HumanError(Loc.T("AuthorizePlaylistSync"));
        await Call("/personal/playlists/"+Q(playlistId),ct,HttpMethod.Delete).ConfigureAwait(false);
    }

    private static string NormalizeQuality(string? quality) =>
        quality is "HI_RES_LOSSLESS" or "LOSSLESS" or "HIGH" or "LOW" ? quality : "HI_RES_LOSSLESS";

    private void ClearWarmedTrack()
    {
        WarmedDashTrack? old;
        lock(_warmGate){old=_warmed;_warmed=null;}
        old?.Dispose();
    }

    private WarmedDashTrack? TakeWarmedTrack(UserInfo approved,long id,string quality)
    {
        WarmedDashTrack? hit=null;
        lock(_warmGate)
        {
            if(_warmed is {} cached && ReferenceEquals(cached.Account,approved) &&
               cached.TrackId==id && cached.Quality==quality && cached.Expires>DateTimeOffset.UtcNow)
            {
                hit=cached;
                _warmed=null;
            }
        }
        return hit;
    }

    private async Task<Grant> GetDesktopGrantAsync(UserInfo approved,CancellationToken ct,Grant? expired=null)
    {
        await _grantRequest.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if(!ReferenceEquals(approved,User) || !CanStreamDesktop)
                throw new HumanError(Loc.T("ProfileChangedSelectTrack"));
            if(ReferenceEquals(_communityGrant.Account,approved) && _communityGrant.Grant is {} existing &&
               !ReferenceEquals(existing,expired) && existing.RenewAfter>DateTimeOffset.UtcNow)
                return existing;
            var fresh=await RequestGrant(ct).ConfigureAwait(false);
            if(!ReferenceEquals(approved,User) || !CanStreamDesktop)
                throw new HumanError(Loc.T("ProfileChangedSelectTrack"));
            _communityGrant=(approved,fresh);
            return fresh;
        }
        finally{_grantRequest.Release();}
    }

    private async Task<(DashTrackPlan Plan,byte[] InitBytes,Grant Grant)> FetchDirectDashTrackAsync(
        long id,UserInfo approved,string quality,long durationMs,CancellationToken ct)
    {
        string normalized=NormalizeQuality(quality);
        string track=id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Grant? expired=null;
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            if(!ReferenceEquals(approved,User) || !CanStreamDesktop)
                throw new HumanError(Loc.T("ProfileChangedSelectTrack"));
            var grant=await GetDesktopGrantAsync(approved,ct,expired).ConfigureAwait(false);
            if(!ReferenceEquals(approved,User) || !CanStreamDesktop)
                throw new HumanError(Loc.T("ProfileChangedSelectTrack"));

            using var req=new HttpRequestMessage(HttpMethod.Get,
                $"{grant.Origin}/track/?id={track}&quality={Q(normalized)}");
            req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",grant.Token);
            req.Headers.CacheControl=new CacheControlHeaderValue{NoStore=true};
            using var step=CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp=await _http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,step.Token).ConfigureAwait(false);
            ObserveServerHeaders(resp);
            if(resp.StatusCode==HttpStatusCode.UpgradeRequired)
            {
                var errBytes=await TryReadErrorBytesAsync(resp,8192,step.Token).ConfigureAwait(false);
                throw CreateRevokedException(errBytes);
            }
            if(resp.StatusCode==HttpStatusCode.Unauthorized && expired==null)
            {
                expired=grant;
                continue;
            }
            if(resp.StatusCode==HttpStatusCode.Unauthorized)
                throw new HumanError(Loc.T("SignInToStream"));
            if(resp.StatusCode==HttpStatusCode.Forbidden)
                throw new HumanError(Loc.T("StreamingAccessDenied"));
            resp.EnsureSuccessStatusCode();
            if(resp.Content.Headers.ContentLength>1024*1024)
                throw new HumanError(Loc.T("ResponseTooLarge"));
            await resp.Content.LoadIntoBufferAsync(1024*1024,step.Token).ConfigureAwait(false);
            var payload=await resp.Content.ReadAsByteArrayAsync(step.Token).ConfigureAwait(false);
            DashTrackPlan plan;
            try
            {
                using var doc=JsonDocument.Parse(payload);
                var data=doc.RootElement.Get("data");
                if(!long.TryParse(data.Str("trackId"),out var receivedId) || receivedId!=id ||
                   !string.Equals(data.Str("manifestMimeType"),"application/dash+xml",StringComparison.OrdinalIgnoreCase))
                    throw new HumanError(Loc.T("UnrecognizedFullTrack"));
                string b64=data.Str("manifest");
                if(b64.Length is <=0 or >950_000)
                    throw new HumanError(Loc.T("UnrecognizedFullTrack"));
                byte[] xmlBytes;
                try{xmlBytes=Convert.FromBase64String(b64);}
                catch(FormatException){throw new HumanError(Loc.T("UnrecognizedFullTrack"));}
                try
                {
                    string xml=System.Text.Encoding.UTF8.GetString(xmlBytes);
                    plan=DashManifest.Parse(xml,grant.Origin,data.Num("sampleRate"),data.Num("bitDepth"),durationMs);
                }
                finally{CryptographicOperations.ZeroMemory(xmlBytes);}
            }
            catch(JsonException){throw new HumanError(Loc.T("UnrecognizedFullTrack"));}
            finally{CryptographicOperations.ZeroMemory(payload);}

            ct.ThrowIfCancellationRequested();
            if(!ReferenceEquals(approved,User) || !CanStreamDesktop)
                throw new HumanError(Loc.T("ProfileChangedSelectTrack"));
            using var initTransfer=new DashTransfer(_cdnHttp,_http,grant.Token,4*1024*1024,ct,
                ()=>ReferenceEquals(approved,User) && CanStreamDesktop);
            var initBytes=await initTransfer.FetchSegmentAsync(plan.InitUrl,plan.InitRequiresGrant,ct).ConfigureAwait(false);
            return (plan,initBytes,grant);
        }
    }

    // Pre-warms only the next track's DASH manifest + tiny init segment directly into a 1-slot cache.
    // Zero full audio bytes hit the VPS, and consuming the cache avoids a second /desktop/track/ call.
    internal async Task<bool> WarmPlaybackAsync(long id,string quality,CancellationToken ct)
    {
        if(id<=0 || User is not {} approved || !CanStreamDesktop)return false;
        string normalized=NormalizeQuality(quality);
        lock(_warmGate)
        {
            if(_warmed is {} existing && ReferenceEquals(existing.Account,approved) &&
               existing.TrackId==id && existing.Quality==normalized && existing.Expires>DateTimeOffset.UtcNow)
                return true;
        }
        try
        {
            var (plan,initBytes,grant)=await FetchDirectDashTrackAsync(id,approved,normalized,0,ct).ConfigureAwait(false);
            var cap=DateTimeOffset.UtcNow.AddSeconds(90);
            var expires=grant.RenewAfter < cap ? grant.RenewAfter : cap;
            var entry=new WarmedDashTrack(approved,id,normalized,plan,initBytes,grant.Token,expires);
            WarmedDashTrack? replaced=null;
            bool stored=false;
            lock(_warmGate)
            {
                if(ReferenceEquals(approved,User) && CanStreamDesktop && !ct.IsCancellationRequested)
                {
                    replaced=_warmed;
                    _warmed=entry;
                    stored=true;
                }
            }
            if(!stored)entry.Dispose();
            replaced?.Dispose();
            return stored;
        }
        catch(Exception){return false;}
    }
    internal Task<PlaybackBuffer> OpenPlayback(long id,CancellationToken ct)=>OpenPlayback(id,"HI_RES_LOSSLESS",0,ct);
    internal Task<PlaybackBuffer> OpenPlayback(long id,string quality,CancellationToken ct)=>OpenPlayback(id,quality,0,ct);

    internal async Task<PlaybackBuffer> OpenPlayback(long id,string quality,long durationMs,CancellationToken ct)
    {
        if(id<=0)throw new HumanError(Loc.T("InvalidTrack"));
        ct.ThrowIfCancellationRequested();
        if(User is not {} approved || !CanStreamDesktop)
            throw new HumanError(Loc.T("SignInToStream"));

        // Supersede any earlier track still opening. Keep the gate around manifest+open so
        // concurrent requests cannot race the same session.
        var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token=lifetime.Token;
        StopOwnerTransfer(Interlocked.Exchange(ref _ownerTransfer,lifetime));
        bool entered=false,progressive=false;
        try
        {
            await _localPlayback.WaitAsync(token).ConfigureAwait(false);
            entered=true;
            token.ThrowIfCancellationRequested();
            if(!ReferenceEquals(approved,User) || !CanStreamDesktop)
                throw new HumanError(Loc.T("ProfileChangedSelectTrack"));
            string normalized=NormalizeQuality(quality);
            DashTrackPlan plan;
            byte[] initBytes;
            string grantToken;
            if(TakeWarmedTrack(approved,id,normalized) is {} hit)
            {
                plan=hit.Plan;
                initBytes=hit.InitBytes;
                grantToken=hit.GrantToken;
                if(plan.DurationMs<=0 && durationMs>0)
                    plan=plan with { DurationMs=Math.Min(durationMs,PlaybackBuffer.FullSecondsLimit*1000L) };
            }
            else
            {
                (plan,initBytes,var fetchedGrant)=await FetchDirectDashTrackAsync(id,approved,normalized,durationMs,token).ConfigureAwait(false);
                grantToken=fetchedGrant.Token;
            }
            var buffer=await PlaybackBuffer.OpenDashAsync(plan,initBytes,_cdnHttp,_http,grantToken,token,
                ()=>ReferenceEquals(approved,User) && CanStreamDesktop).ConfigureAwait(false);
            if(ReferenceEquals(approved,User) && CanStreamDesktop && !token.IsCancellationRequested)
            {
                progressive=buffer.Progressive;
                return buffer;
            }
            buffer.Dispose();
            token.ThrowIfCancellationRequested();
            throw new HumanError(Loc.T("ProfileChangedSelectTrack"));
        }
        finally
        {
            if(entered)_localPlayback.Release();
            if(!progressive && ReferenceEquals(Interlocked.CompareExchange(ref _ownerTransfer,null,lifetime),lifetime))
                lifetime.Dispose();
        }
    }

    private static void StopOwnerTransfer(CancellationTokenSource? transfer)
    {
        if(transfer==null)return;
        try{transfer.Cancel();}
        finally{transfer.Dispose();}
    }

    public void Dispose(){StopOwnerTransfer(Interlocked.Exchange(ref _ownerTransfer,null));ClearWarmedTrack();_personalGrant=default;_communityGrant=default;_cdnHttp.Dispose();_http.Dispose();}
}
