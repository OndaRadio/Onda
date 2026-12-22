using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioMixer.Personal;

internal sealed class LocalFailure(int status, string code, int retryAfter = 0) : Exception(code)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
    internal int RetryAfter { get; } = retryAfter;
}

internal sealed record ClientSettings(string PublicId, string Scopes, string[] MediaHosts, Uri? Broker)
{
    internal static readonly string LocalOrigin = DesktopProfile.Origin;
    internal bool PublicRegistrationOnly { get; init; }
    internal bool RequestDeviceLogin { get; init; }
    internal const string TidalApi = "https://api.tidal.com/v1/";
    internal const string TidalApiV2 = "https://api.tidal.com/v2/";
    internal const string TidalOpenApi = "https://openapi.tidal.com/v2/";
    internal const string TidalAuth = "https://auth.tidal.com/v1/oauth2/";
    internal bool InvalidPublicFile { get; init; }
    internal bool IsConfigured => !InvalidPublicFile && (Broker != null || PublicId != "") &&
        (!RequestDeviceLogin || PublicRegistrationOnly && Broker != null && PublicId == "");
    internal string Binding => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Broker}|{PublicId}|{Scopes}")));

    internal static ClientSettings Embedded()
    {
        var metadata = typeof(ClientSettings).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        string Read(string key) => metadata.FirstOrDefault(e => e.Key == "RadioMixer." + key)?.Value?.Trim() ?? "";
        var publicId = Read("TidalClientId");
        var scopes = Read("TidalScopes");
        var broker = Read("TidalBroker");
        Uri? url = null;
        if (broker.Length != 0 && (publicId.Length != 0 || !Uri.TryCreate(broker, UriKind.Absolute, out url) ||
            url.Scheme != "https" || url.HostNameType != UriHostNameType.Dns || !url.IsDefaultPort || url.IsLoopback ||
            url.UserInfo != "" || url.Fragment != "" || url.Query != "" || !url.AbsolutePath.EndsWith("/launcher/tidal/")))
            return new("", "", [], null);
        if (publicId.Length != 0 && (!Regex.IsMatch(publicId, @"\A[a-zA-Z0-9._-]{3,160}\z") ||
            !Regex.IsMatch(scopes, @"\A[a-zA-Z0-9._: -]{1,256}\z")))
            return new("", "", [], null);
        if (DesktopProfile.IsPrivate && url == null) return new("", "", [], null);
        return new(publicId, scopes, CleanHosts(Read("TidalMediaHosts").Split(',', StringSplitOptions.TrimEntries)), url)
            { PublicRegistrationOnly = DesktopProfile.IsPrivate, RequestDeviceLogin = DesktopProfile.DeviceLogin };
    }

    internal static readonly string[] MediaCdnSuffixes = ReadMediaCdnSuffixes();

    private static string[] ReadMediaCdnSuffixes()
    {
        string encoded = typeof(ClientSettings).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(e => e.Key == "RadioMixer.MediaCdn")?.Value?.Trim() ?? "";
        if (encoded.Length == 0) return [];
        try
        {
            byte[] raw = Convert.FromBase64String(encoded);
            for (int i = 0; i < raw.Length; i++) raw[i] ^= 0x5A;
            return Encoding.ASCII.GetString(raw)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.ToLowerInvariant())
                .Where(s => s.Length is >= 4 and <= 128 && s[0] == '.' && !s.EndsWith('.') && !s.Contains("..", StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (FormatException) { return []; }
    }

    internal static string[] CleanHosts(IEnumerable<string> hosts) => hosts
        .Select(h => h.ToLowerInvariant()).Where(h => h.Length is > 10 and <= 240 &&
            Uri.CheckHostName(h) == UriHostNameType.Dns && h.EndsWith(".tidal.com", StringComparison.Ordinal) &&
            h is not ("auth.tidal.com" or "login.tidal.com" or "api.tidal.com" or "openapi.tidal.com"))
        .Distinct().Take(32).ToArray();
}

internal static class Json
{
    internal static JsonElement Get(this JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;
    internal static JsonElement Or(this JsonElement item, JsonElement other) =>
        item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? other : item;
    internal static string Text(this JsonElement item) =>
        item.ValueKind is JsonValueKind.String or JsonValueKind.Number ? item.ToString() : "";
    internal static string Text(this JsonElement item, string name) => item.Get(name).Text();
    internal static int Number(this JsonElement item, string name, int fallback = 0) =>
        int.TryParse(item.Text(name), out var value) ? value : fallback;
    internal static long Id(this JsonElement item, string key = "id") =>
        long.TryParse(item.Text(key), out long n) && n > 0 ? n : 0;
    internal static IEnumerable<JsonElement> Rows(this JsonElement item) =>
        item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : [];
    internal static string Required(this JsonElement item, string key, int max = 8192)
    {
        string text = item.Text(key);
        if (text.Length < 1 || text.Length > max || text.Any(char.IsControl))
            throw new LocalFailure(502, "invalid_provider_response");
        return text;
    }
}

internal static class Web
{
    internal static HttpClient NewClient() => new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(8), MaxConnectionsPerServer = 8,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(3), MaxResponseHeadersLength = 32
    }) { Timeout = TimeSpan.FromSeconds(15) };

    internal static async Task<byte[]> ReadAsync(HttpResponseMessage response, int maximum, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maximum || response.Content.Headers.ContentEncoding.Count > 0)
            throw new LocalFailure(502, "invalid_provider_response");
        await using var body = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[32 * 1024];
        try
        {
            while (true)
            {
                int n = await body.ReadAsync(chunk, token);
                if (n == 0) break;
                if (buffer.Length + n > maximum) throw new LocalFailure(502, "provider_response_too_large");
                buffer.Write(chunk, 0, n);
            }
            return buffer.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);
            if (buffer.TryGetBuffer(out var segment))
                CryptographicOperations.ZeroMemory(segment);
        }
    }

    internal static async Task<JsonElement> JsonAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken token, bool authorization = false, bool broker = false, bool catalogV2 = false)
    {
        using (request)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(18));
            if (request.Headers.Accept.Count == 0)
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("RadioMixer-Windows/1");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var status = (int)response.StatusCode;
            if (broker && status == 401) throw new LocalFailure(401, "broker_auth_required");
            if (broker && status == 403) throw new LocalFailure(403, "broker_forbidden");
            if (broker && status == 429)
            {
                var header = response.Headers.RetryAfter;
                var seconds = header?.Delta?.TotalSeconds ??
                    (header?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : 0);
                int pause = (int)Math.Clamp(Math.Ceiling(seconds), 0, 86400);
                throw new LocalFailure(429, "rate_limited", pause);
            }
            if (broker && status is 404 or 405 or 503) throw new LocalFailure(503, "unconfigured");
            if (catalogV2 && status is 408 or 429 or 500 or 502 or 503 or 504)
            {
                var header = response.Headers.RetryAfter;
                var seconds = header?.Delta?.TotalSeconds ??
                    (header?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : 0);
                int pause = (int)Math.Clamp(Math.Ceiling(seconds), 0, 86400);
                throw status == 429 ? new LocalFailure(429, "rate_limited", pause) :
                    new LocalFailure(503, "provider_unavailable", pause);
            }
            if (catalogV2 && status is 400 or 413 or 414 or 422)
                throw new LocalFailure(502, "provider_query_rejected");
            if (status != 200 && !(authorization && status == 400))
                throw new LocalFailure(status switch { 401 or 403 or 404 or 429 => status, _ => 502 },
                    status == 403 ? "access_denied" : "provider_unavailable");
            byte[] data = await ReadAsync(response, authorization ? 65536 : 4 * 1024 * 1024, limit.Token);
            JsonElement result;
            try
            {
                result = JsonSerializer.Deserialize<JsonElement>(data);
            }
            finally
            {
                if (authorization) CryptographicOperations.ZeroMemory(data);
            }
            if (status != 200)
                throw new LocalFailure(400, result.Text("error") switch
                {
                    // Report only a recognized application capability. Never forward provider
                    // bodies or error descriptions to the launcher, even if they contain an ID.
                    "invalid_request" when !broker && request.RequestUri?.AbsoluteUri == ClientSettings.TidalAuth + "device_authorization" &&
                        result.Text("error_description").Trim().TrimEnd('.').EndsWith("is not a Limited Input Device client", StringComparison.OrdinalIgnoreCase)
                        => "device_login_unavailable",
                    "invalid_scope" => "invalid_scope",
                    "authorization_pending" => "authorization_pending", "slow_down" => "slow_down",
                    "access_denied" => "access_denied", "expired_token" => "expired_token",
                    "invalid_grant" => "invalid_grant", _ => "client_unavailable"
                });
            return result;
        }
    }

    internal static async Task<JsonElement> SendV2WriteAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken token)
    {
        using (request)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(18));
            if (request.Headers.Accept.Count == 0)
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.api+json"));
            request.Headers.UserAgent.ParseAdd("RadioMixer-Windows/1");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var status = (int)response.StatusCode;
            if (status is 408 or 429 or 500 or 502 or 503 or 504)
            {
                var header = response.Headers.RetryAfter;
                var seconds = header?.Delta?.TotalSeconds ??
                    (header?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : 0);
                int pause = (int)Math.Clamp(Math.Ceiling(seconds), 0, 86400);
                throw status == 429 ? new LocalFailure(429, "rate_limited", pause) :
                    new LocalFailure(503, "provider_unavailable", pause);
            }
            if (status == 401) throw new LocalFailure(401, "unauthorized");
            if (status == 403) throw new LocalFailure(403, "write_consent_required");
            if (status == 404) throw new LocalFailure(404, "not_found");
            if (status == 409) throw new LocalFailure(409, "conflict");
            if (status is not (200 or 201 or 202 or 204))
                throw new LocalFailure(502, "provider_unavailable");
            byte[] data = await ReadAsync(response, 1024 * 1024, limit.Token);
            if (data.Length == 0) return default;
            try { return JsonSerializer.Deserialize<JsonElement>(data); }
            catch (JsonException) { return default; }
        }
    }
}
