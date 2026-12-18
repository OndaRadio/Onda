using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace RadioMixer.Personal;

internal sealed record BrokerAuthHeaders(string Scheme, string Parameter, string? DpopProof)
{
    public override string ToString() => nameof(BrokerAuthHeaders);
}

internal sealed record DeviceRequest(string Code, Uri Link, int Interval, int ExpiresIn, string UserCode)
{
    public override string ToString() => nameof(DeviceRequest);
}

internal sealed record ActiveLogin(SavedLogin Saved, string Access, DateTimeOffset Expires)
{
    public override string ToString() => nameof(ActiveLogin);
}

// OAuth 2.0 device flow, scoped to one new authorization. No imported token files or bundled secrets.
internal sealed class DeviceLogin
{
    private const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
    private static readonly JsonSerializerOptions BrokerJson = new(JsonSerializerDefaults.Web);
    private readonly ClientSettings settings;
    private readonly HttpClient http;
    private readonly Func<HttpMethod, Uri, string?, BrokerAuthHeaders?>? _brokerHeaders;
    private volatile string[]? _mediaHosts;
    internal string[] MediaHosts => _mediaHosts ?? settings.MediaHosts;

    internal DeviceLogin(ClientSettings settings, HttpClient http, Func<string?>? brokerAuth = null)
        : this(settings, http, WrapBearer(brokerAuth)) { }

    internal DeviceLogin(ClientSettings settings, HttpClient http,
        Func<HttpMethod, Uri, string?, BrokerAuthHeaders?>? brokerHeaders)
    {
        this.settings = settings;
        this.http = http;
        _brokerHeaders = brokerHeaders;
    }

    internal static Func<HttpMethod, Uri, string?, BrokerAuthHeaders?>? WrapBearer(Func<string?>? brokerAuth) =>
        brokerAuth == null
            ? null
            : (_, _, _) => brokerAuth() is { Length: > 0 } b && !string.IsNullOrWhiteSpace(b)
                ? new BrokerAuthHeaders("Bearer", b.Trim(), null)
                : null;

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

    private Task<JsonElement> Request(string endpoint, object? body, CancellationToken token)
    {
        var url = new Uri(settings.Broker ?? new Uri(ClientSettings.TidalAuth), endpoint);
        var method = body == null ? HttpMethod.Get : HttpMethod.Post;
        if (settings.Broker != null && endpoint != "config")
            return SendBrokerAuthJsonAsync(method, url, body, token);
        var request = new HttpRequestMessage(method, url);
        request.Content = body switch
        {
            null => null,
            Dictionary<string, string> form => new FormUrlEncodedContent(form),
            _ => JsonContent.Create(body)
        };
        return Web.JsonAsync(http, request, token, authorization: true, broker: settings.Broker != null);
    }

    private async Task<JsonElement> SendBrokerAuthJsonAsync(HttpMethod method, Uri url, object? body, CancellationToken token)
    {
        byte[]? bodyBytes = body != null ? JsonSerializer.SerializeToUtf8Bytes(body, BrokerJson) : null;
        string? dpopNonce = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            BrokerAuthHeaders? headers = _brokerHeaders?.Invoke(method, url, dpopNonce);
            if (headers == null || string.IsNullOrWhiteSpace(headers.Parameter))
                throw new LocalFailure(401, "broker_auth_required");

            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue(headers.Scheme, headers.Parameter.Trim());
            if (!string.IsNullOrEmpty(headers.DpopProof))
                request.Headers.TryAddWithoutValidation("DPoP", headers.DpopProof);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("RadioMixer-Windows/1");
            if (bodyBytes != null)
            {
                var content = new ByteArrayContent(bodyBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                request.Content = content;
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(18));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 401 && attempt == 0 && !string.IsNullOrEmpty(headers.DpopProof) &&
                TryGetDpopNonce(response) is { Length: > 0 } freshNonce)
            {
                dpopNonce = freshNonce;
                continue;
            }
            if (status == 401) throw new LocalFailure(401, "broker_auth_required");
            if (status == 403) throw new LocalFailure(403, "broker_forbidden");
            if (status == 429)
            {
                var header = response.Headers.RetryAfter;
                var seconds = header?.Delta?.TotalSeconds ??
                    (header?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : 0);
                int pause = (int)Math.Clamp(Math.Ceiling(seconds), 0, 86400);
                throw new LocalFailure(429, "rate_limited", pause);
            }
            if (status is 404 or 405 or 503) throw new LocalFailure(503, "unconfigured");
            if (status is not (200 or 400))
                throw new LocalFailure(status switch { 401 or 403 or 404 or 429 => status, _ => 502 },
                    status == 403 ? "access_denied" : "provider_unavailable");

            byte[] data = await Web.ReadAsync(response, 65536, limit.Token).ConfigureAwait(false);
            JsonElement result;
            try
            {
                result = JsonSerializer.Deserialize<JsonElement>(data);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
            if (status != 200)
                throw new LocalFailure(400, result.Text("error") switch
                {
                    "invalid_scope" => "invalid_scope",
                    "authorization_pending" => "authorization_pending",
                    "slow_down" => "slow_down",
                    "access_denied" => "access_denied",
                    "expired_token" => "expired_token",
                    "invalid_grant" => "invalid_grant",
                    _ => "client_unavailable"
                });
            return result;
        }
        throw new LocalFailure(401, "broker_auth_required");
    }

    internal async Task<PkceClient?> ConfigureAsync(CancellationToken token)
    {
        if (!settings.IsConfigured || settings.PublicRegistrationOnly && settings.Broker == null) throw new LocalFailure(503, "unconfigured");
        if (settings.Broker == null) return null;
        JsonElement config;
        try { config = await Request("config", null, token); }
        catch (JsonException) { throw new LocalFailure(503, "unconfigured"); }
        if (config.Text("method") == "pkce") return PkceClient.FromDiscovery(settings, config);
        if (settings.PublicRegistrationOnly || config.Text("method") != "device" || config.Get("mediaHosts").ValueKind != JsonValueKind.Array)
            throw new LocalFailure(503, "unconfigured");
        var hosts = ClientSettings.CleanHosts(config.Get("mediaHosts").Rows().Select(x => x.Text()));
        _mediaHosts = settings.MediaHosts.Length > 0 ? settings.MediaHosts.Intersect(hosts).ToArray() : hosts;
        return null;
    }

    internal async Task<DeviceRequest> BeginAsync(CancellationToken token)
    {
        if (settings.PublicRegistrationOnly || !settings.IsConfigured || settings.Broker != null && _mediaHosts == null)
            throw new LocalFailure(503, "unconfigured");
        var result = settings.Broker != null ? await Request("start", new { }, token)
            : await Request("device_authorization", new Dictionary<string, string> {
                ["client_id"] = settings.PublicId, ["scope"] = settings.Scopes }, token);
        string code = settings.Broker != null ? result.Required("flow", 64) :
            result.Get("deviceCode").ValueKind == JsonValueKind.String ? result.Required("deviceCode", 2048) :
            result.Required("device_code", 2048);
        string raw = result.Get("verificationUriComplete").ValueKind == JsonValueKind.String
            ? result.Required("verificationUriComplete", 1024) : result.Required("verification_uri_complete", 1024);
        if (!raw.Contains("://")) raw = "https://" + raw;
        if (raw.Any(char.IsWhiteSpace) || raw.Contains('\\') || !Uri.TryCreate(raw, UriKind.Absolute, out var link) ||
            link.Scheme != "https" || !link.IsDefaultPort || link.UserInfo != "" ||
            link.Host is not ("link.tidal.com" or "login.tidal.com" or "tidal.com" or "www.tidal.com"))
            throw new LocalFailure(502, "invalid_verification_link");
        int ttl = Math.Min(900, result.Number("expiresIn", result.Number("expires_in", 600)));
        int interval = Math.Clamp(result.Number("interval", 5), 5, 60);
        if (ttl <= interval) throw new LocalFailure(400, "expired_token");
        string userCode = result.Text("userCode");
        if (userCode == "") userCode = result.Text("user_code");
        if (userCode.Length > 20 || userCode.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) userCode = "";
        return new DeviceRequest(code, link, interval, ttl, userCode);
    }

    internal static void OpenBrowser(Uri link)
    {
        if (link == null || !link.IsAbsoluteUri || link.Scheme != "https" || !link.IsDefaultPort || link.UserInfo != "" ||
            link.Host is not ("link.tidal.com" or "login.tidal.com" or "tidal.com" or "www.tidal.com") ||
            link.AbsoluteUri.Any(c => char.IsControl(c) || c == '"'))
            throw new LocalFailure(502, "invalid_verification_link");
        using var browser = Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
    }

    internal async Task<ActiveLogin> PollAsync(DeviceRequest device, CancellationToken token)
    {
        var result = settings.Broker != null ? await Request("poll", new { flow = device.Code }, token)
            : await Request("token", new Dictionary<string, string> {
                ["client_id"] = settings.PublicId, ["scope"] = settings.Scopes, ["device_code"] = device.Code,
                ["grant_type"] = DeviceGrant }, token);
        return await CompleteAsync(result, null, token);
    }

    internal async Task<ActiveLogin> RefreshAsync(SavedLogin saved, CancellationToken token)
    {
        if (saved.LibraryOnly || !settings.IsConfigured || saved.Binding != settings.Binding)
            throw new LocalFailure(401, "invalid_grant");
        if (await ConfigureAsync(token) != null)
            throw new LocalFailure(401, "invalid_grant");
        var result = settings.Broker != null ? await Request("refresh", new { refreshToken = saved.Refresh }, token)
            : await Request("token", new Dictionary<string, string> {
                ["client_id"] = settings.PublicId, ["grant_type"] = "refresh_token", ["refresh_token"] = saved.Refresh }, token);
        return await CompleteAsync(result, saved, token);
    }

    private async Task<ActiveLogin> CompleteAsync(JsonElement result, SavedLogin? previous, CancellationToken token)
    {
        var user = result.Get("user");
        string access = result.Required("access_token");
        string refresh = previous != null && result.Text("refresh_token") == "" ? previous.Refresh :
            result.Required("refresh_token");
        int expires = Math.Min(7 * 86400, result.Number("expires_in", 3600));
        if (expires < 30 || access.Any(char.IsWhiteSpace)) throw new LocalFailure(502, "invalid_provider_response");
        long id = user.Id("userId");
        if (id == 0) id = result.Id("user_id");
        if (id == 0 && previous != null) id = previous.UserId;
        string country = user.Text("countryCode").ToUpperInvariant();
        if (country == "" && previous != null) country = previous.Country;
        if (id == 0 || !Country(country))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ClientSettings.TidalApi + "sessions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            var profile = await Web.JsonAsync(http, request, token);
            id = profile.Id("userId");
            country = profile.Text("countryCode").ToUpperInvariant();
        }
        if (id <= 0 || !Country(country) || previous != null && previous.UserId != id)
            throw new LocalFailure(401, "invalid_grant");
        var name = new string(user.Text("firstName").Where(c => !char.IsControl(c)).Take(60).ToArray()).Trim();
        if (name.Length == 0 || name.Contains('@')) name = previous?.DisplayName ?? "TIDAL";
        return new(new SavedLogin(settings.Binding, id, country, name, refresh), access,
            DateTimeOffset.UtcNow.AddSeconds(expires));
    }

    internal static bool Country(string country) => country.Length == 2 && country.All(char.IsAsciiLetterUpper);
}
