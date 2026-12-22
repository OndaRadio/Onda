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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Duration { get; init; }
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
    private readonly SemaphoreSlim _foldersGate = new(1, 1);
    private readonly SemaphoreSlim[] _pageGates = Enumerable.Range(0, 8).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim _pageRequests = new(2, 2);
    private readonly MemoryCache _metadata = new(new MemoryCacheOptions { SizeLimit = 20000 });
    private int _v1LibVersion, _v1FavVersion, _v1PlVersion, _v1FolderVersion;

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

    private async Task<JsonElement> GetV2Api(string path, CancellationToken token, params (string Key, string Value)[] query)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        var login = await account.CurrentAsync(token);
        bool refreshed = false;
        int rateRetries = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (login.Saved.LibraryOnly) throw new LocalFailure(403, "library_only");
            var url = ClientSettings.TidalApiV2 + path + "?countryCode=" + Uri.EscapeDataString(login.Saved.Country) +
                string.Concat(query.Select(q => $"&{q.Key}={Uri.EscapeDataString(q.Value)}"));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.Access);
            try
            {
                var result = await Web.JsonAsync(http, request, token);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (LocalFailure failure) when (failure.Status == 401 && !refreshed)
            {
                refreshed = true;
                login = await account.CurrentAsync(token, login);
            }
            catch (LocalFailure failure) when (failure.Status == 429 && rateRetries < 1)
            {
                rateRetries++;
                int waitSec = Math.Clamp(failure.RetryAfter > 0 ? failure.RetryAfter : 1, 1, 3);
                await Task.Delay(TimeSpan.FromSeconds(waitSec), token);
            }
        }
    }

    private async Task<JsonElement> PutV2ApiAsync(string path, CancellationToken token, params (string Key, string Value)[] query)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        var login = await account.CurrentAsync(token);
        bool refreshed = false;
        int rateRetries = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (login.Saved.LibraryOnly) throw new LocalFailure(403, "library_only");
            var url = ClientSettings.TidalApiV2 + path + "?countryCode=" + Uri.EscapeDataString(login.Saved.Country) +
                "&locale=en_US&deviceType=BROWSER" +
                string.Concat(query.Select(q => $"&{q.Key}={Uri.EscapeDataString(q.Value)}"));
            using var request = new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new ByteArrayContent([])
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.Access);
            request.Headers.UserAgent.ParseAdd("RadioMixer-Windows/1");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(18));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            int status = (int)response.StatusCode;
            if (status == 401)
            {
                if (!refreshed)
                {
                    refreshed = true;
                    login = await account.CurrentAsync(token, login);
                    continue;
                }
                throw new LocalFailure(401, "unauthorized");
            }
            if (status == 429)
            {
                var header = response.Headers.RetryAfter;
                double seconds = header?.Delta?.TotalSeconds ??
                    (header?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : 2);
                int clamped = (int)Math.Clamp(Math.Ceiling(seconds), 1, 60);
                if (rateRetries < 1)
                {
                    rateRetries++;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(clamped, 1, 3)), token);
                    continue;
                }
                throw new LocalFailure(429, "rate_limited", clamped);
            }
            if (status == 403) throw new LocalFailure(403, "access_denied");
            if (status == 404) throw new LocalFailure(404, "not_found");
            if (status is not (200 or 201 or 202 or 204))
                throw new LocalFailure(502, "provider_unavailable");
            byte[] data = await Web.ReadAsync(response, 4 * 1024 * 1024, limit.Token);
            if (data.Length == 0) return default;
            try { return JsonSerializer.Deserialize<JsonElement>(data); }
            catch (JsonException) { return default; }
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
            Revision = revision.Length > 0 ? revision : null,
            Duration = Math.Clamp(item.Number("duration"), 0, 86_400_000)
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
        // Resolve/refresh session token once up front so Collection and ReadFoldersOrNullAsync never duplicate cold broker refreshes.
        _ = await account.CurrentAsync(token);
        var listsTask = Collection(token, forceRefresh);
        Task<FolderSummary[]?> foldersTask;
        CancellationTokenSource? foldersLimit = null;
        if (offset == 0)
        {
            foldersLimit = CancellationTokenSource.CreateLinkedTokenSource(token);
            foldersLimit.CancelAfter(TimeSpan.FromSeconds(12));
            var ft = foldersLimit.Token;
            foldersTask = ReadFoldersSafeAsync(ft, token, forceRefresh);
        }
        else
        {
            foldersTask = Task.FromResult<FolderSummary[]?>(null);
        }
        try
        {
            await Task.WhenAll(listsTask, foldersTask);
        }
        finally
        {
            foldersLimit?.Dispose();
        }
        var lists = listsTask.Result;
        var folders = foldersTask.Result;
        var items = lists.Skip(offset).Take(limit).ToArray();
        return new { items, totalNumberOfItems = lists.Length, offset, limit, consumed = items.Length,
            nextOffset = offset + items.Length, hasMore = offset + items.Length < lists.Length, folders };
    }

    private async Task<FolderSummary[]?> ReadFoldersSafeAsync(CancellationToken boundedToken, CancellationToken callerToken, bool forceRefresh)
    {
        try { return await ReadFoldersOrNullAsync(boundedToken, forceRefresh); }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested) { return null; }
    }

    internal sealed record FolderSummary(string Id, string Name, string[] PlaylistIds);

    private static string NormalizeFolderIdCandidate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        if (s.StartsWith("trn:folder:", StringComparison.OrdinalIgnoreCase))
            s = s["trn:folder:".Length..].Trim();
        if (s.Length is < 1 or > 96 || s.Equals("root", StringComparison.OrdinalIgnoreCase)) return "";
        return Identifier(s) ? s : "";
    }

    private static string ExtractTidalFolderId(JsonElement item)
    {
        var data = item.Get("data");
        var inner = item.Get("item").Or(item.Get("folder"));
        foreach (string raw in new[]
        {
            data.Text("id"), data.Text("folderId"), data.Text("uuid"), data.Text("trn"),
            inner.Text("id"), inner.Text("folderId"), inner.Text("uuid"), inner.Text("trn"),
            item.Text("id"), item.Text("folderId"), item.Text("uuid"), item.Text("trn")
        })
        {
            string normalized = NormalizeFolderIdCandidate(raw);
            if (normalized.Length > 0) return normalized;
        }
        return "";
    }

    private static string ExtractTidalPlaylistUuid(JsonElement item)
    {
        var data = item.Get("data");
        foreach (string raw in new[]
        {
            data.Text("uuid"), data.Text("id"), data.Text("trn"),
            item.Text("uuid"), item.Text("id"), item.Text("trn")
        })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string s = raw.Trim();
            if (s.StartsWith("trn:playlist:", StringComparison.OrdinalIgnoreCase))
                s = s["trn:playlist:".Length..].Trim();
            if (Guid.TryParseExact(s, "D", out var g) && g != Guid.Empty) return g.ToString("D");
        }
        return "";
    }

    private async Task<(List<(string Id, string Name)> Subfolders, List<string> Playlists)> ReadSingleTidalFolderAsync(
        string folderId, bool foldersOnly, CancellationToken token)
    {
        var subfolders = new List<(string Id, string Name)>();
        var seenSub = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var playlists = new List<string>();
        var seenPl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? cursor = null;
        int offset = 0;
        for (int page = 0; page < 40; page++)
        {
            token.ThrowIfCancellationRequested();
            var query = new List<(string Key, string Value)>(8)
            {
                ("folderId", folderId),
                ("includeOnly", foldersOnly ? "FOLDER" : ""),
                ("limit", "50"),
                ("order", "DATE"),
                ("orderDirection", "DESC"),
                ("locale", "en_US"),
                ("deviceType", "BROWSER")
            };
            if (!string.IsNullOrEmpty(cursor)) query.Add(("cursor", cursor));
            else query.Add(("offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture)));

            JsonElement doc = await GetV2Api("my-collection/playlists/folders", token, query.ToArray());
            var itemsEl = doc.Get("items");
            if (itemsEl.ValueKind != JsonValueKind.Array)
                throw new LocalFailure(502, "invalid_provider_response");
            var items = itemsEl.Rows().ToArray();
            if (items.Length == 0) break;

            foreach (var item in items)
            {
                string itemType = item.Text("itemType");
                if (itemType.Length == 0) itemType = item.Text("type");
                string trn = item.Text("trn");
                if (trn.Length == 0) trn = item.Get("data").Text("trn");
                bool isFolder = itemType.Equals("FOLDER", StringComparison.OrdinalIgnoreCase) ||
                    trn.StartsWith("trn:folder:", StringComparison.OrdinalIgnoreCase);
                if (isFolder)
                {
                    string fid = ExtractTidalFolderId(item);
                    string name = Label(item.Text("name"), 64);
                    if (name.Length == 0) name = Label(item.Text("title"), 64);
                    if (name.Length == 0) name = Label(item.Get("data").Text("name"), 64);
                    if (name.Length == 0) name = Label(item.Get("data").Text("title"), 64);
                    if (fid.Length > 0 && name.Length > 0 && seenSub.Add(fid))
                        subfolders.Add((fid, name));
                }
                else if (!foldersOnly)
                {
                    string pid = ExtractTidalPlaylistUuid(item);
                    if (pid.Length > 0 && seenPl.Add(pid))
                        playlists.Add(pid);
                }
            }

            offset += items.Length;
            string nextCursor = doc.Text("cursor");
            if (nextCursor.Length > 0 && !string.Equals(nextCursor, cursor, StringComparison.Ordinal))
            {
                cursor = nextCursor;
                continue;
            }
            if (!string.IsNullOrEmpty(cursor))
                break;
            int total = doc.Number("totalNumberOfItems", -1);
            if (total >= 0 ? offset >= total : items.Length < 50)
                break;
        }
        return (subfolders, playlists);
    }

    private async Task<FolderSummary[]?> ReadFoldersOrNullAsync(CancellationToken token, bool forceRefresh = false)
    {
        if (account.LibraryOnly) return null;
        var login = await account.CurrentAsync(token);
        long owner = login.Saved.UserId;
        var lifetime = account.Lifetime;
        var cacheKey = ("folders", lifetime, owner, Volatile.Read(ref _v1FolderVersion));
        if (!forceRefresh && _metadata.TryGetValue(cacheKey, out FolderSummary[]? cached) && cached != null)
            return cached;

        await _foldersGate.WaitAsync(token);
        try
        {
            cacheKey = ("folders", lifetime, owner, Volatile.Read(ref _v1FolderVersion));
            if (!forceRefresh && _metadata.TryGetValue(cacheKey, out cached) && cached != null)
                return cached;

            var result = new List<FolderSummary>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "root" };

            var (rootFolders, _) = await ReadSingleTidalFolderAsync("root", foldersOnly: true, token);
            var currentLevel = new List<(string FolderId, string DisplayName, int Depth)>();
            foreach (var (fid, name) in rootFolders)
            {
                if (visited.Add(fid) && currentLevel.Count < 128)
                    currentLevel.Add((fid, name, 1));
            }

            using var concurrency = new SemaphoreSlim(4, 4);
            while (currentLevel.Count > 0 && result.Count < 128)
            {
                var batch = currentLevel.Take(128 - result.Count).ToList();
                var tasks = batch.Select(async entry =>
                {
                    await concurrency.WaitAsync(token);
                    try
                    {
                        var (subfolders, playlists) = await ReadSingleTidalFolderAsync(entry.FolderId, foldersOnly: false, token);
                        return (entry, subfolders, playlists);
                    }
                    finally { concurrency.Release(); }
                }).ToArray();
                var completed = await Task.WhenAll(tasks);

                var nextLevel = new List<(string FolderId, string DisplayName, int Depth)>();
                foreach (var (entry, subfolders, playlists) in completed)
                {
                    result.Add(new FolderSummary(entry.FolderId, entry.DisplayName, playlists.ToArray()));
                    if (entry.Depth < 4)
                    {
                        foreach (var (subId, subName) in subfolders)
                        {
                            if (!visited.Add(subId)) continue;
                            if (result.Count + nextLevel.Count >= 128) break;
                            string nested = Label(entry.DisplayName + " / " + subName, 64);
                            nextLevel.Add((subId, nested.Length > 0 ? nested : subName, entry.Depth + 1));
                        }
                    }
                }
                currentLevel = nextLevel;
            }

            var array = result.ToArray();
            Cache(cacheKey, array, Math.Max(1, array.Length), lifetime);
            return array;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA Personal ReadFolders: " + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
        finally
        {
            _foldersGate.Release();
        }
    }

    internal async Task<object> Folders(CancellationToken token, bool forceRefresh = false)
    {
        var folders = await ReadFoldersOrNullAsync(token, forceRefresh);
        return new { supported = folders != null, items = folders ?? Array.Empty<FolderSummary>() };
    }

    private static string ValidFolderId(string raw) =>
        raw is { Length: >= 1 and <= 96 } && !raw.Equals("root", StringComparison.OrdinalIgnoreCase) && Identifier(raw)
            ? raw : throw new LocalFailure(400, "invalid_folder");

    internal async Task<object> CreateFolder(string name, CancellationToken token)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        string safeName = Label(name, 64);
        if (safeName.Length == 0) throw new LocalFailure(400, "invalid_name");
        var doc = await PutV2ApiAsync("my-collection/playlists/folders/create-folder", token,
            ("name", safeName), ("folderId", "root"), ("trns", ""));
        string id = ExtractTidalFolderId(doc);
        if (id.Length == 0) throw new LocalFailure(502, "provider_unavailable");
        Interlocked.Increment(ref _v1FolderVersion);
        return new { id, name = safeName };
    }

    internal async Task<object> RenameFolder(string folderId, string name, CancellationToken token)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        folderId = ValidFolderId(folderId);
        string safeName = Label(name, 64);
        if (safeName.Length == 0) throw new LocalFailure(400, "invalid_name");
        await PutV2ApiAsync("my-collection/playlists/folders/rename", token,
            ("trn", "trn:folder:" + folderId), ("name", safeName));
        Interlocked.Increment(ref _v1FolderVersion);
        return new { ok = true };
    }

    private async Task MoveFolderItemsCoreAsync(string dest, IEnumerable<string> playlistIds, int? maxCount, CancellationToken token)
    {
        var query = playlistIds
            .Where(p => Guid.TryParseExact(p, "D", out var g) && g != Guid.Empty)
            .Select(p => "trn:playlist:" + Guid.ParseExact(p, "D").ToString("D"))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var validTrns = (maxCount.HasValue ? query.Take(maxCount.Value) : query).ToArray();
        if (validTrns.Length == 0) return;
        bool movedAny = false;
        try
        {
            foreach (var chunk in validTrns.Chunk(20))
            {
                await PutV2ApiAsync("my-collection/playlists/folders/move", token,
                    ("folderId", dest), ("trns", string.Join(",", chunk)));
                movedAny = true;
            }
        }
        finally
        {
            if (movedAny) Interlocked.Increment(ref _v1FolderVersion);
        }
    }

    internal async Task<object> MoveFolderItems(string? targetFolderId, string[] playlistIds, CancellationToken token)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        string dest = string.IsNullOrWhiteSpace(targetFolderId) || targetFolderId.Equals("root", StringComparison.OrdinalIgnoreCase)
            ? "root" : ValidFolderId(targetFolderId);
        await MoveFolderItemsCoreAsync(dest, playlistIds, 200, token);
        return new { ok = true };
    }

    private async Task<List<string>> CollectSubtreePlaylistIdsAsync(string rootFolderId, CancellationToken token)
    {
        var playlists = new List<string>();
        var seenPl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "root", rootFolderId };
        var queue = new Queue<(string Id, int Depth)>();
        queue.Enqueue((rootFolderId, 0));
        while (queue.Count > 0)
        {
            var (fid, depth) = queue.Dequeue();
            var (subfolders, items) = await ReadSingleTidalFolderAsync(fid, foldersOnly: false, token);
            foreach (string pid in items)
                if (seenPl.Add(pid)) playlists.Add(pid);
            if (depth < 6)
            {
                foreach (var (subId, _) in subfolders)
                    if (visited.Add(subId)) queue.Enqueue((subId, depth + 1));
            }
        }
        return playlists;
    }

    internal async Task<object> DeleteFolder(string folderId, CancellationToken token)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        folderId = ValidFolderId(folderId);
        // Safety: ALWAYS evacuate every playlist in this folder (and any nested subfolders)
        // back to root BEFORE removing the folder. If reading the subtree fails (except 404
        // meaning already deleted), fail closed so playlists can NEVER be deleted.
        List<string> toEvacuate;
        try
        {
            toEvacuate = await CollectSubtreePlaylistIdsAsync(folderId, token);
        }
        catch (LocalFailure lf) when (lf.Status == 404)
        {
            Interlocked.Increment(ref _v1FolderVersion);
            return new { ok = true };
        }
        if (toEvacuate.Count > 0)
            await MoveFolderItemsCoreAsync("root", toEvacuate, null, token);
        await PutV2ApiAsync("my-collection/playlists/folders/remove", token,
            ("trns", "trn:folder:" + folderId));
        Interlocked.Increment(ref _v1FolderVersion);
        return new { ok = true };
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
