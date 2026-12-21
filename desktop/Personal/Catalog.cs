using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace RadioMixer.Personal;

internal sealed record Playlist(string Id, string Name, string Cover, int NumberOfTracks, string Description)
{
    public string Uuid => Id;
    public string Title => Name;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Owned { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PublicPlaylist { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Revision { get; init; }
}

internal sealed record TrackInfo(long Id, string Title, int Duration, int Popularity, string AudioQuality,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AllowStreaming,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? StreamReady,
    object Album, object Artist, object[] Artists, Dictionary<string, string> Mixes)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AddedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? AudioModes { get; init; }
    internal bool ExplicitlyUnavailable { get; init; }

    // Unknown availability is deliberately omitted. The audio service checks FULL independently for each song.
    internal TrackInfo AsCandidate() => ExplicitlyUnavailable ? this : this with
    {
        AllowStreaming = null, StreamReady = null,
        Mixes = new Dictionary<string, string> { ["TRACK_MIX"] = "rmv2_" + Id }
    };
}

internal sealed record TrackPage(TrackInfo[] Items, int Offset, int Limit, int TotalNumberOfItems, int Consumed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Playlist? Album { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Playlist? Playlist { get; init; }
    public int NextOffset => Offset + Consumed;
    public bool HasMore => Consumed > 0 && NextOffset < TotalNumberOfItems;
}

// Data contracts match the ONDA desktop API. Only selected metadata leaves the adapter.
internal sealed partial class Catalog(PersonalAccount account, HttpClient http) : IDisposable
{
    private readonly SemaphoreSlim _collectionGate = new(1, 1);
    private readonly SemaphoreSlim[] _pageGates = Enumerable.Range(0, 8).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim _pageRequests = new(2, 2);
    private readonly MemoryCache _metadata = new(new MemoryCacheOptions { SizeLimit = 20000 });
    private int _v1LibVersion, _v1FavVersion, _v1PlVersion;

    private void Cache<T>(object key, T value, int count, CancellationToken lifetime)
    {
        lifetime.ThrowIfCancellationRequested();
        _metadata.Set(key, value, new MemoryCacheEntryOptions()
            .SetSize(Math.Max(1, count)).SetAbsoluteExpiration(TimeSpan.FromSeconds(45))
            .AddExpirationToken(new CancellationChangeToken(lifetime)));
    }

    public void Dispose()
    {
        StopStations();
        _v2Windows.Dispose();
        _metadata.Dispose();
    }

    private async Task<JsonElement> Get(string path, CancellationToken token, params (string Key, string Value)[] query)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        var login = await account.CurrentAsync(token);
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (login.Saved.LibraryOnly) throw new LocalFailure(403, "library_only");
            var url = ClientSettings.TidalApi + path + "?countryCode=" + login.Saved.Country +
                string.Concat(query.Select(q => $"&{q.Key}={Uri.EscapeDataString(q.Value)}"));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.Access);
            try
            {
                var result = await Web.JsonAsync(http, request, token);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (LocalFailure failure) when (failure.Status == 401 && attempt == 0)
            {
                login = await account.CurrentAsync(token, login);
            }
        }
    }

    private static string Label(string raw, int max = 256) => new(raw.Trim().Where(c => !char.IsControl(c)).Take(max).ToArray());
    private static string Image(string raw) => Guid.TryParseExact(raw, "D", out var id) ? id.ToString("D") : "";
    internal static string PlaylistId(string raw) => Guid.TryParseExact(raw, "D", out var id) && id != Guid.Empty
        ? id.ToString("D") : throw new LocalFailure(400, "invalid_playlist");
    private static bool Identifier(string text) => Regex.IsMatch(text, @"\A[a-zA-Z0-9_-]{1,128}\z");
    private static Playlist? ParseList(JsonElement raw, bool album = false, long? owner = null, bool ownCollection = false)
    {
        var item = raw.Get("item").Or(raw.Get("playlist")).Or(raw);
        string id;
        if (album && item.Id() > 0) id = item.Id().ToString();
        else if (!album && Guid.TryParseExact(item.Text("uuid"), "D", out var guid)) id = guid.ToString("D");
        else return null;
        string cover = Image(item.Text("cover"));
        if (cover == "") cover = Image(item.Text("squareImage"));
        if (cover == "") cover = Image(item.Text("image"));
        long creator = item.Get("creator").Id();
        string revision = Label(item.Text("lastUpdated"), 80);
        return new(id, Label(item.Text("title")), cover, item.Number("numberOfTracks"),
            Label(album ? item.Get("artist").Text("name") : item.Text("description")))
        {
            Owned = owner == null ? null : item.Text("type") != "EDITORIAL" &&
                (creator > 0 ? creator == owner : ownCollection),
            PublicPlaylist = item.Get("publicPlaylist").ValueKind == JsonValueKind.True ||
                item.Get("public").ValueKind == JsonValueKind.True || item.Text("type") == "EDITORIAL",
            Revision = revision.Length > 0 ? revision : null
        };
    }

    // Keep stereo alongside Atmos. An absent, partial or future mode must
    // never turn into a false spatial-only flag in a cached V1 playlist.
    private static string[]? ReadAudioModes(JsonElement item)
    {
        var modes = item.Get("audioModes");
        if (modes.ValueKind != JsonValueKind.Array || modes.GetArrayLength() is 0 or > 8) return null;
        var valid = new List<string>(modes.GetArrayLength());
        foreach (var m in modes.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.String ||
                m.GetString() is not ("DOLBY_ATMOS" or "SONY_360RA" or "STEREO")) return null;
            valid.Add(m.GetString()!);
        }
        return valid.ToArray();
    }

    private static TrackInfo? Track(JsonElement raw)
    {
        if (raw.Text("type").Equals("video", StringComparison.OrdinalIgnoreCase)) return null;
        var item = raw.Get("item").Or(raw.Get("track")).Or(raw);
        long id = item.Id();
        if (id == 0 || item.Text("title") == "" || item.Text("type").Equals("video", StringComparison.OrdinalIgnoreCase)) return null;
        var album = item.Get("album");
        var mix = item.Get("mixes").Text("TRACK_MIX");
        return new TrackInfo(
            id, Label(item.Text("title")), Math.Clamp(item.Number("duration"), 0, 86400),
            Math.Clamp(item.Number("popularity"), 0, 100), Label(item.Text("audioQuality"), 30),
            item.Get("allowStreaming").ValueKind != JsonValueKind.False,
            item.Get("streamReady").ValueKind != JsonValueKind.False,
            new { id = album.Id(), title = Label(album.Text("title")), cover = Image(album.Text("cover")) },
            new { name = Label(item.Get("artist").Text("name")) },
            item.Get("artists").Rows().Take(8).Select(artist => new
            {
                name = Label(artist.Text("name")), type = Label(artist.Text("type"), 20)
            }).ToArray(),
            new Dictionary<string, string> { ["TRACK_MIX"] = Identifier(mix) ? mix : "" })
            { AddedAt = Models.PlaylistDate.Read(raw), AudioModes = ReadAudioModes(item) };
    }

    private static int Total(JsonElement data, int offset, int limit, int consumed)
    {
        // If the provider omits the total, a full page warrants one further request.
        int next = offset + consumed;
        int reported = data.Number("totalNumberOfItems", -1);
        if (consumed == 0 && reported >= 0) return reported;
        return reported >= next ? reported : next + (consumed == limit ? 1 : 0);
    }

    private static TrackPage Tracks(JsonElement data, int offset, int limit)
    {
        var raw = data.Get("items").Or(data).Rows().Take(limit).ToArray();
        // Offset counts provider rows, including videos, duplicates and rows omitted from the UI.
        return new(raw.Select(Track).OfType<TrackInfo>().ToArray(), offset, limit,
            Total(data, offset, limit, raw.Length), raw.Length);
    }

    internal async Task<object> Info(long id, CancellationToken token) =>
        new { data = account.LibraryOnly ? await InfoV2(id, token) :
            Track(await Get($"tracks/{id}/", token)) ?? throw new LocalFailure(404, "track_unavailable") };

    internal async Task<object> Search(string type, string term, int offset, int limit, CancellationToken token)
    {
        if (term.Length is < 1 or > 160 || term.Any(char.IsControl)) throw new LocalFailure(400, "invalid_query");
        if (account.LibraryOnly) return await SearchV2(type, term, offset, limit, token);
        if (type == "s")
        {
            var result = await Get("search/tracks", token, ("query", term), ("offset", offset.ToString()), ("limit", limit.ToString()));
            return new { data = Tracks(result, offset, limit) };
        }
        string category = type == "p" ? "playlists" : type == "al" ? "albums" : throw new LocalFailure(400, "invalid_type");
        var data = await Get("search/top-hits", token, ("query", term), ("types", category.ToUpperInvariant()),
            ("offset", offset.ToString()), ("limit", limit.ToString()));
        var rows = data.Get(category).Or(data);
        var source = rows.Get("items").Rows().Take(limit).ToArray();
        var items = source.Select(x => ParseList(x, type == "al")).OfType<Playlist>().ToArray();
        int consumed = source.Length, nextOffset = offset + consumed, totalNumberOfItems = Total(rows, offset, limit, consumed);
        return new { data = new Dictionary<string, object> { [category] = new {
            items, offset, limit, consumed, nextOffset, totalNumberOfItems, hasMore = consumed > 0 && nextOffset < totalNumberOfItems } } };
    }

    internal async Task<object> Recommendations(long id, CancellationToken token) =>
        new { data = account.LibraryOnly ? await RotateV2(id, 20, token) :
            Tracks(await Get($"tracks/{id}/recommendations", token, ("limit", "20")), 0, 20) };

    internal async Task<object> Mix(string id, CancellationToken token)
    {
        if (!Identifier(id)) throw new LocalFailure(400, "invalid_mix");
        if (account.LibraryOnly)
        {
            long seed = id.StartsWith("rmv2_", StringComparison.Ordinal) && long.TryParse(id[5..], out long track) ? track : 0;
            return await RotateV2(seed, 100, token);
        }
        var response = await Get("pages/mix", token, ("mixId", id), ("deviceType", "BROWSER"));
        var tracks = response.Get("rows").Rows().SelectMany(r => r.Get("modules").Rows())
            .FirstOrDefault(module => module.Text("type") == "TRACK_LIST").Get("pagedList");
        return Tracks(tracks, 0, 100);
    }

    private async Task<Playlist[]> Collection(CancellationToken token, bool forceRefresh = false)
    {
        var login = await account.CurrentAsync(token);
        long owner = login.Saved.UserId;
        var lifetime = account.Lifetime;
        var key = (lifetime, owner, Volatile.Read(ref _v1LibVersion));
        await _collectionGate.WaitAsync(token);
        try
        {
            if (forceRefresh) _metadata.Remove(key);
            if (_metadata.TryGetValue(key, out Playlist[]? existing) && existing != null) return existing;
            var lists = new Dictionary<string, Playlist>();
            foreach (string route in new[] { $"users/{owner}/playlists", $"users/{owner}/favorites/playlists" })
            {
                for (int offset = 0, pages = 0; offset < 10000 && pages < 256; pages++)
                {
                    JsonElement page;
                    try
                    {
                        page = await Get(route, token, ("limit", "100"), ("offset", offset.ToString()));
                    }
                    catch (LocalFailure e) when (e.Status == 404 || e.Status == 403 && lists.Count > 0) { break; }
                    var entries = page.Get("items").Or(page).Rows().Take(100).ToArray();
                    bool owned = route == $"users/{owner}/playlists";
                    foreach (var list in entries.Select(x => ParseList(x, owner: owner, ownCollection: owned)).OfType<Playlist>())
                        lists.TryAdd(list.Id, list);
                    int total = Total(page, offset, 100, entries.Length);
                    offset += entries.Length;
                    if (entries.Length == 0 || offset >= total) break;
                }
            }
            token.ThrowIfCancellationRequested();
            var result = lists.Values.ToArray();
            Cache(key, result, result.Length, lifetime);
            return result;
        }
        finally { _collectionGate.Release(); }
    }

    internal async Task<object> Library(int offset, int limit, CancellationToken token, bool forceRefresh = false)
    {
        if (account.LibraryOnly) return await LibraryV2(offset, limit, token, forceRefresh);
        var lists = await Collection(token, forceRefresh);
        var items = lists.Skip(offset).Take(limit).ToArray();
        return new { items, totalNumberOfItems = lists.Length, offset, limit, consumed = items.Length,
            nextOffset = offset + items.Length, hasMore = offset + items.Length < lists.Length };
    }

    private async Task<TrackPage> TrackList(string path, int offset, int limit, CancellationToken token, bool preparing = false, bool forceRefresh = false, int version = 0, (string Key, string Value)[]? extraQuery = null)
    {
        var lifetime = account.Lifetime;
        var key = (lifetime, path, offset, limit, version);
        if (!forceRefresh && _metadata.TryGetValue(key, out TrackPage? cached) && cached != null) return cached;
        // A station and an open playlist can request the same page concurrently. Join that work.
        var gate = _pageGates[key.GetHashCode() & 7];
        await gate.WaitAsync(token);
        try
        {
            if (forceRefresh) _metadata.Remove(key);
            if (_metadata.TryGetValue(key, out cached) && cached != null) return cached;
            if (preparing && offset > 0) await Task.Delay(80, token);
            await _pageRequests.WaitAsync(token);
            try
            {
                var query = new List<(string Key, string Value)>(4)
                {
                    ("limit", limit.ToString()),
                    ("offset", offset.ToString())
                };
                if (extraQuery != null) query.AddRange(extraQuery);
                var response = await Get(path, token, query.ToArray());
                if (path.StartsWith("playlists/", StringComparison.Ordinal) &&
                    (response.Get("items").Or(response).ValueKind != JsonValueKind.Array ||
                    response.Number("offset", offset) != offset))
                    throw new LocalFailure(502, "invalid_provider_response");
                var page = Tracks(response, offset, limit);
                if (path.StartsWith("playlists/", StringComparison.Ordinal) && page.Consumed == 0 &&
                    (page.TotalNumberOfItems > offset || offset == 0 && response.Number("totalNumberOfItems", -1) != 0))
                    throw new LocalFailure(502, "incomplete_playlist");
                token.ThrowIfCancellationRequested();
                Cache(key, page, page.Consumed, lifetime);
                return page;
            }
            finally { _pageRequests.Release(); }
        }
        finally { gate.Release(); }
    }

    internal async Task<TrackPage> Favorites(int offset, int limit, CancellationToken token, bool forceRefresh = false)
    {
        if (account.LibraryOnly) return await FavoritesV2(offset, limit, token, forceRefresh);
        long owner = (await account.CurrentAsync(token)).Saved.UserId;
        return await TrackList($"users/{owner}/favorites/tracks", offset, limit, token, forceRefresh: forceRefresh,
            version: Volatile.Read(ref _v1FavVersion),
            extraQuery: [("order", "DATE"), ("orderDirection", "DESC")]);
    }

    internal async Task<TrackPage> PlaylistItems(string id, int offset, int limit, bool own, CancellationToken token, bool forceRefresh = false)
    {
        id = PlaylistId(id);
        if (account.LibraryOnly)
            return await PlaylistItemsV2(id, offset, limit, own, token, forceRefresh);
        if (own && !(await Collection(token, false)).Any(p => p.Id == id) &&
            !(await Collection(token, true)).Any(p => p.Id == id))
            throw new LocalFailure(404, "unknown_playlist");
        return await TrackList($"playlists/{id}/items", offset, limit, token, forceRefresh: forceRefresh,
            version: Volatile.Read(ref _v1PlVersion));
    }

    internal Task<TrackPage> Album(long id, int offset, int limit, CancellationToken token) =>
        account.LibraryOnly ? AlbumV2(id, offset, limit, token) : TrackList($"albums/{id}/items", offset, limit, token);

    internal Task<JsonElement> Playback(long id, string quality, CancellationToken token)
    {
        if (quality is not ("HI_RES_LOSSLESS" or "LOSSLESS" or "HIGH" or "LOW"))
            throw new LocalFailure(400, "invalid_quality");
        return Get($"tracks/{id}/playbackinfo", token, ("audioquality", quality), ("playbackmode", "STREAM"),
            ("assetpresentation", "FULL"), ("immersiveaudio", "false"));
    }
}
