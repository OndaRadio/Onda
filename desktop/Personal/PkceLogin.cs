using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Personal;

// Only the app ID is discovered. The compiled broker fixes the HTTPS return address.
internal sealed record PkceClient(string Id, Uri Redirect, bool DeviceGrant = false)
{
    internal const string Scopes = "user.read collection.read playlists.read";
    // Request read + write library scopes for 2-way Favorites & Playlist sync.
    // Audio playback is routed through Radio Mixer's streaming service, so `playback` is not required.
    internal const string ConsentScopes = Scopes + " collection.write playlists.write";
    internal string Binding => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{(DeviceGrant ? "openapi-device" : "pkce")}|{Id}|{Scopes}|{Redirect.AbsoluteUri}")));

    internal static PkceClient? Restore(ClientSettings settings, SavedLogin saved)
    {
        var client = Create(settings, saved.PkceClientId);
        return client != null && client.Binding == saved.Binding ? client : null;
    }

    private static PkceClient? Create(ClientSettings settings, string? id)
    {
        if (settings.Broker is not { Scheme: "https" } broker || !settings.IsConfigured ||
            id is not { Length: >= 3 and <= 160 } || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))) return null;
        return new(id, new Uri(broker, "callback"), settings.RequestDeviceLogin);
    }

    internal static PkceClient FromDiscovery(ClientSettings settings, JsonElement config)
    {
        var client = Create(settings, config.Text("clientId"));
        if (client == null || config.Get("clientId").ValueKind != JsonValueKind.String ||
            config.Text("method") != "pkce" || config.Text("redirectUri") != client.Redirect.AbsoluteUri ||
            !ExpectedScopes(config.Text("scopes")) || config.EnumerateObject().Count() != 4)
            throw new LocalFailure(503, "unconfigured");
        return client;
    }

    internal static bool ExpectedScopes(string scopes, bool allowExtras = false)
    {
        var values = scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var required = Scopes.Split(' ');
        if (!allowExtras)
            return values.Length == required.Length && values.ToHashSet(StringComparer.Ordinal).SetEquals(required);
        var set = values.ToHashSet(StringComparer.Ordinal);
        return required.All(set.Contains);
    }
}

internal sealed class PkceLogin(PkceClient client, HttpClient http)
{
    private const string AuthorizeUrl = "https://login.tidal.com/authorize";
    private readonly string _verifier = PersonalAccount.RandomId();
    internal string State { get; } = PersonalAccount.RandomId();

    internal Uri Link
    {
        get
        {
            if (client.DeviceGrant) throw new InvalidOperationException();
            string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return new Uri(AuthorizeUrl + QueryString.Create(new Dictionary<string, string?>
            {
                ["response_type"] = "code", ["client_id"] = client.Id,
                ["redirect_uri"] = client.Redirect.AbsoluteUri, ["scope"] = PkceClient.ConsentScopes,
                ["code_challenge_method"] = "S256", ["code_challenge"] = challenge, ["state"] = State
            }));
        }
    }

    internal Task<ActiveLogin> ExchangeAsync(string code, CancellationToken token)
    {
        if (client.DeviceGrant) throw new InvalidOperationException();
        return TokenAsync(new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = client.Id,
            ["code"] = code, ["redirect_uri"] = client.Redirect.AbsoluteUri, ["code_verifier"] = _verifier
        }, null, token);
    }

    // Both consent methods request the same scopes on the same Radio Mixer registration.
    // Neither a device code nor the resulting session is submitted to the radio server.
    internal Task<ActiveLogin> PollDeviceAsync(DeviceRequest device, CancellationToken token)
    {
        if (!client.DeviceGrant) throw new InvalidOperationException();
        return TokenAsync(new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = client.Id,
            ["device_code"] = device.Code, ["scope"] = PkceClient.ConsentScopes
        }, null, token);
    }

    internal Task<ActiveLogin> RefreshAsync(SavedLogin previous, CancellationToken token)
    {
        if (previous.PkceClientId != client.Id || previous.Binding != client.Binding)
            throw new LocalFailure(401, "invalid_grant");
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = previous.Refresh,
            ["client_id"] = client.Id,
        };
        return TokenAsync(form, previous, token);
    }

    private async Task<ActiveLogin> TokenAsync(Dictionary<string, string> form, SavedLogin? previous,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ClientSettings.TidalAuth + "token")
        {
            Content = new FormUrlEncodedContent(form)
        };
        JsonElement result;
        try { result = await Web.JsonAsync(http, request, token, authorization: true); }
        catch (LocalFailure failure) when (failure.Status == 401)
        { throw new LocalFailure(401, "invalid_grant"); }
        catch (LocalFailure failure) when (failure.Code == "client_unavailable")
        { throw previous == null ? new LocalFailure(503, "unconfigured") : new LocalFailure(401, "invalid_grant"); }

        string access = result.Required("access_token");
        string refresh = previous != null && result.Get("refresh_token").ValueKind == JsonValueKind.Undefined
            ? previous.Refresh : result.Required("refresh_token");
        int expires = Math.Min(7 * 86400, result.Number("expires_in"));
        if (expires < 30 || access.Any(char.IsWhiteSpace) || refresh.Any(char.IsWhiteSpace) ||
            !result.Text("token_type").Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            result.Get("access_token").ValueKind != JsonValueKind.String ||
            result.Get("refresh_token").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String))
            throw new LocalFailure(502, "invalid_provider_response");

        var scopes = result.Get("scope");
        bool search = previous?.PkceSearch ?? false;
        bool playback = previous?.PkcePlayback ?? false;
        bool write = previous?.PkceWrite ?? true;
        if (scopes.ValueKind != JsonValueKind.Undefined)
        {
            string granted = scopes.ValueKind == JsonValueKind.Array
                ? string.Join(' ', scopes.Rows().Select(s => s.Text())) : scopes.Text();
            var permissions = granted.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!PkceClient.ExpectedScopes(granted, allowExtras: true))
                throw new LocalFailure(403, "invalid_scope");
            bool canSearch = permissions.Contains("search.read");
            bool canPlay = permissions.Contains("playback");
            bool canWrite = permissions.Contains("collection.write") && permissions.Contains("playlists.write");
            search = canSearch;
            playback = canPlay;
            write = canWrite;
        }
        var until = DateTimeOffset.UtcNow.AddSeconds(expires);
        if (previous != null)
            return new(previous with { Refresh = refresh, PkceSearch = search, PkcePlayback = playback, PkceWrite = write }, access, until);

        using var profile = new HttpRequestMessage(HttpMethod.Get, ClientSettings.TidalOpenApi + "users/me");
        profile.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        profile.Headers.Accept.ParseAdd("application/vnd.api+json");
        var user = (await Web.JsonAsync(http, profile, token)).Get("data");
        var attributes = user.Get("attributes");
        var country = attributes.Text("country").ToUpperInvariant();
        if (user.Text("type") != "users" || user.Id() == 0 || !DeviceLogin.Country(country))
            throw new LocalFailure(502, "invalid_provider_response");
        string rawName = attributes.Text("firstName").Trim();
        if (rawName.Length == 0) rawName = attributes.Text("username").Trim();
        if (rawName.Length == 0) rawName = attributes.Text("email").Trim();
        string name = new(rawName.Where(c => !char.IsControl(c)).Take(60).ToArray());
        name = name.Trim();
        if (name.Length == 0) name = "TIDAL";
        return new(new SavedLogin(client.Binding, user.Id(), country, name, refresh, client.Id, search, playback, write), access, until);
    }
}
