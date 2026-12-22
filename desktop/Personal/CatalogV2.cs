using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace RadioMixer.Personal;

internal sealed partial class Catalog
{
    // TIDAL JSON:API. A relationship's include paths start at its parent resource.
    // https://tidal-music.github.io/tidal-api-reference/tidal-api-oas.json
    private static readonly string[] V2Lists =
    [
        "userCollectionPlaylists/me/relationships/items?collectionView=FLAT&sort=-lastModifiedAt&include=items.playlists:coverArt",
        "playlists?filter%5Bowners.id%5D=me&include=coverArt"
    ];
    private const string V2Favorites = "userCollectionTracks/me/relationships/items?sort=-addedAt&include=items.artists,items.albums.coverArt";

    private readonly MemoryCache _v2Windows = new(new MemoryCacheOptions { SizeLimit = 65000 });
    private readonly ConcurrentDictionary<(CancellationToken Lifetime, string Remote, long TrackId), string> _playlistItemIds = new();
    private readonly object _itemIdGate = new();
    private CancellationToken _itemIdSession;
    private long _retryAfter;
    private long _nextV2Slot;
    private readonly object _backoff = new();

    private void RememberPlaylistItemId(CancellationToken lifetime, string remote, long trackId, string itemId)
    {
        if (lifetime.IsCancellationRequested || trackId <= 0 || itemId.Length == 0) return;
        lock (_itemIdGate)
        {
            if (_itemIdSession != lifetime)
            {
                _itemIdSession = lifetime;
                lifetime.Register(static state => ((Catalog)state!).PrunePlaylistItemIds(), this);
            }
        }
        if (_playlistItemIds.Count > 50_000)
            PrunePlaylistItemIds();
        _playlistItemIds[(lifetime, remote, trackId)] = itemId;
    }

    private void PrunePlaylistItemIds(CancellationToken? targetLifetime = null, string? targetRemote = null)
    {
        foreach (var key in _playlistItemIds.Keys)
        {
            if (key.Lifetime.IsCancellationRequested ||
                (targetLifetime.HasValue && key.Lifetime == targetLifetime.Value &&
                 (targetRemote == null || string.Equals(key.Remote, targetRemote, StringComparison.Ordinal))))
            {
                _playlistItemIds.TryRemove(key, out _);
            }
        }
    }

    private void CacheV2<T>(object key, T value, int count, CancellationToken lifetime)
    {
        lifetime.ThrowIfCancellationRequested();
        _v2Windows.Set(key, value, new MemoryCacheEntryOptions()
            .SetSize(Math.Max(32, count)).SetSlidingExpiration(TimeSpan.FromMinutes(10))
            .AddExpirationToken(new Microsoft.Extensions.Primitives.CancellationChangeToken(lifetime)));
    }

    private async Task<JsonElement> GetV2(string route, string? cursor, CancellationToken token, bool single = false)
    {
        var login = await account.CurrentAsync(token);
        bool refreshed = false;
        int retries = 0;
        long deadline = Environment.TickCount64 + 24000;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!login.Saved.LibraryOnly) throw new LocalFailure(403, "invalid_profile");
            if (route.StartsWith("searchResults", StringComparison.Ordinal) && !login.Saved.PkceSearch)
                throw new LocalFailure(403, "search_consent_required");

            long paused;
            long slotWait;
            lock (_backoff)
            {
                long now = Environment.TickCount64;
                paused = _retryAfter - now;
                if (paused <= 2000)
                {
                    long ready = Math.Max(now, Math.Max(_retryAfter, _nextV2Slot));
                    _nextV2Slot = ready + 100;
                    slotWait = ready - now;
                }
                else slotWait = 0;
            }
            if (paused > 2000) throw new LocalFailure(429, "rate_limited", (int)((paused + 999) / 1000));
            if (slotWait > 0) await Task.Delay((int)slotWait, token);
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new LocalFailure(503, "provider_unavailable", 1);

            string url = ClientSettings.TidalOpenApi + route;
            if (!route.StartsWith("userCollection", StringComparison.Ordinal))
                url += (route.Contains('?') ? "&" : "?") + "countryCode=" + Uri.EscapeDataString(login.Saved.Country);
            if (cursor != null) url += "&page%5Bcursor%5D=" + Uri.EscapeDataString(cursor);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.api+json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.Access);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(remaining, 14000)));
            try
            {
                var doc = await Web.JsonAsync(http, request, attempt.Token, catalogV2: true);
                token.ThrowIfCancellationRequested();
                if (doc.Get("data").ValueKind != (single ? JsonValueKind.Object : JsonValueKind.Array))
                    throw new LocalFailure(502, "invalid_provider_response");
                return doc;
            }
            catch (LocalFailure failure) when (failure.Status == 401 && !refreshed)
            {
                refreshed = true;
                login = await account.CurrentAsync(token, login);
                continue;
            }
            catch (LocalFailure failure) when (failure.Status == 429)
            {
                int seconds = failure.RetryAfter > 0 ? failure.RetryAfter : 1 << retries;
                lock (_backoff) _retryAfter = Math.Max(_retryAfter, Environment.TickCount64 + seconds * 1000L);
                if (seconds > 2 || retries >= 1)
                    throw new LocalFailure(429, "rate_limited", seconds);
                retries++;
                continue;
            }
            catch (LocalFailure failure) when (failure.Status == 503)
            {
                if (retries >= 2 || failure.RetryAfter > 2) throw;
                if (failure.RetryAfter != 0)
                {
                    retries++;
                    await Task.Delay(TimeSpan.FromSeconds(failure.RetryAfter), token);
                    continue;
                }
            }
            catch (Exception failure) when (!token.IsCancellationRequested &&
                failure is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                if (retries >= 2) throw new LocalFailure(503, "provider_unavailable", 1);
            }
            await Task.Delay(250 << retries++, token);
        }
    }

    // Rebuild every request against the original route. Only the opaque cursor changes.
    private sealed class V2Pages
    {
        private readonly HashSet<Guid> _seen = [];
        public string? Cursor { get; private set; }
        public bool Done { get; private set; }
        public void Advance(JsonElement doc)
        {
            var links = doc.Get("links");
            var next = links.Get("next");
            string cursor = links.Get("meta").Text("nextCursor");
            if (cursor.Length == 0)
            {
                if (next.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                    next.ValueKind == JsonValueKind.String && next.Text().Length == 0)
                {
                    Done = true;
                    return;
                }
                string link = next.ValueKind == JsonValueKind.String ? next.Text() : next.Text("href");
                int query = link.IndexOf('?');
                if (query < 0 || !QueryHelpers.ParseQuery(link[query..].Replace("+", "%2B"))
                    .TryGetValue("page[cursor]", out var value) || value.Count != 1)
                    throw new LocalFailure(502, "invalid_pagination");
                cursor = value.ToString();
            }
            if (cursor.Length is < 1 or > 4096 || cursor.Any(char.IsControl) || _seen.Count >= 50100 ||
                !_seen.Add(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(cursor)).AsSpan(0, 16))))
                throw new LocalFailure(502, "invalid_pagination");
            Cursor = cursor;
        }
    }

    // The included array is unordered and IDs are unique only within a resource type.
    private sealed class V2Document
    {
        private readonly Dictionary<(string Type, string Id), JsonElement> _index = [];
        public V2Document(JsonElement doc)
        {
            foreach (var row in doc.Get("included").Rows())
                _index[(row.Text("type"), row.Text("id"))] = row;
        }
        private JsonElement Resolve(JsonElement row) => row.Get("attributes").ValueKind == JsonValueKind.Object
            ? row : _index.GetValueOrDefault((row.Text("type"), row.Text("id")));
        private static IEnumerable<JsonElement> Related(JsonElement row, string name, string type)
        {
            var data = row.Get("relationships").Get(name).Get("data");
            return data.ValueKind == JsonValueKind.Object
                ? (data.Text("type") == type ? [data] : [])
                : data.Rows().Where(x => x.Text("type") == type);
        }
        private string Cover(JsonElement item)
        {
            // The desktop artwork cache accepts only a TIDAL image slug, never an arbitrary URL.
            foreach (var link in Related(item, "coverArt", "artworks"))
            {
                foreach (var file in Resolve(link).Get("attributes").Get("files").Rows())
                {
                    if (!Uri.TryCreate(file.Text("href"), UriKind.Absolute, out var uri)
                        || uri.Scheme != "https" || uri.Host != "resources.tidal.com") continue;
                    var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 7 && parts[0] == "images" &&
                        Image(string.Join("-", parts, 1, 5)) is { Length: > 0 } slug) return slug;
                }
                if (Image(link.Text("id")) is { Length: > 0 } image) return image;
            }
            return "";
        }
        public Playlist? List(JsonElement entry)
        {
            string id = entry.Text("id");
            if (entry.Text("type") != "playlists" || id is "" or "." or ".." || id.Length > 512 || id.Any(char.IsControl))
                return null;
            var row = Resolve(entry);
            var attrs = row.Get("attributes");
            var name = Label(attrs.Text("name"));
            if (name.Length == 0) return null;
            // Local playlist keys must be GUIDs. Keep the provider's original opaque ID for actual requests.
            if (!Guid.TryParseExact(id, "D", out var local) || local == Guid.Empty)
                local = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 16));
            int trackCount = attrs.Number("numberOfTrackItems");
            int count = trackCount > 0 ? trackCount : attrs.Number("numberOfItems");
            int duration = 0;
            string rawDur = attrs.Text("duration");
            if (rawDur.Length > 1 && rawDur[0] == 'P')
            {
                try { duration = (int)Math.Clamp(XmlConvert.ToTimeSpan(rawDur).TotalSeconds, 0, 86_400_000); }
                catch (Exception ex) when (ex is FormatException or OverflowException) { }
            }
            return new(local.ToString("D"), name, Cover(row), Math.Max(0, count), Label(attrs.Text("description")))
            {
                Duration = duration
            };
        }
        public Playlist? Album(JsonElement entry)
        {
            if (entry.Text("type") != "albums" || entry.Id() == 0) return null;
            var row = Resolve(entry);
            var attrs = row.Get("attributes");
            string title = Label(attrs.Text("title"));
            if (title.Length == 0) return null;
            string artists = string.Join(", ", Related(row, "artists", "artists").Select(Resolve)
                .Select(x => Label(x.Get("attributes").Text("name"))).Where(x => x.Length != 0).Distinct().Take(8));
            int duration = 0;
            string rawDur = attrs.Text("duration");
            if (rawDur.Length > 1 && rawDur[0] == 'P')
            {
                try { duration = (int)Math.Clamp(XmlConvert.ToTimeSpan(rawDur).TotalSeconds, 0, 86_400_000); }
                catch (Exception ex) when (ex is FormatException or OverflowException) { }
            }
            return new(entry.Id().ToString(), title, Cover(row), Math.Max(0, attrs.Number("numberOfItems")), Label(artists))
            {
                Duration = duration
            };
        }
        public TrackInfo? Song(JsonElement entry)
        {
            if (entry.Text("type") != "tracks" || entry.Id() == 0) return null;
            var row = Resolve(entry);
            var attrs = row.Get("attributes");
            string title = Label(attrs.Text("title"));
            if (title.Length == 0) return null;
            var artists = Related(row, "artists", "artists").Select(Resolve)
                .Select(x => Label(x.Get("attributes").Text("name"))).Where(x => x.Length != 0)
                .Distinct().Take(8).Select(name => new { name }).ToArray();
            var album = Related(row, "albums", "albums").Select(Resolve).FirstOrDefault();
            int seconds = 0;
            try { seconds = (int)Math.Clamp(XmlConvert.ToTimeSpan(attrs.Text("duration")).TotalSeconds, 0, 86400); }
            catch (Exception ex) when (ex is FormatException or OverflowException) { }
            int popularity = attrs.Get("popularity") is { ValueKind: JsonValueKind.Number } p && p.TryGetDouble(out var score)
                ? (int)Math.Round(100 * Math.Clamp(score, 0, 1)) : 0;
            var tags = attrs.Get("mediaTags").Rows().Select(tag => tag.Text()).ToArray();
            string quality = tags.Contains("HIRES_LOSSLESS") ? "HI_RES_LOSSLESS" : tags.Contains("LOSSLESS") ? "LOSSLESS" : "";
            var available = attrs.Get("availability");
            return new(entry.Id(), title, seconds, popularity, quality, false, false,
                new { id = album.Id(), title = Label(album.Get("attributes").Text("title")), cover = Cover(album) },
                new { name = artists.FirstOrDefault()?.name ?? "" }, artists, [])
            {
                AddedAt = Models.PlaylistDate.Read(entry),
                ExplicitlyUnavailable = available.ValueKind == JsonValueKind.Array &&
                    !available.Rows().Any(value => value.Text() == "STREAM")
            };
        }
    }

    private sealed class V2Library
    {
        public readonly long Started = Environment.TickCount64;
        public int Source;
        public V2Pages Pages = new();
        public readonly Dictionary<string, (Playlist List, string Remote)> Lists = [];
    }

    private async Task<(Playlist[] Items, int Total, string? Remote, Playlist? List)> V2Collection(
        int offset, int limit, string? lookup, CancellationToken token, bool forceRefresh = false)
    {
        var lifetime = account.Lifetime;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        token = request.Token;
        var key = (lifetime, "v2/library");
        await _collectionGate.WaitAsync(token);
        try
        {
            if (forceRefresh && (lookup != null || offset == 0))
                _v2Windows.Remove(key);
            var state = _v2Windows.Get<V2Library>(key) ?? new();
            if (lookup == null && offset == 0 && (forceRefresh || Environment.TickCount64 - state.Started > 10000))
                state = new();
            int target = lookup == null ? offset + Math.Max(1, limit) : int.MaxValue;
            int maxPages = lookup != null ? 64 : 12;
            const int hardMaxPages = 64;
            int fetchedPages = 0;
            while (state.Source < V2Lists.Length && (lookup == null
                ? state.Lists.Count < target : !state.Lists.ContainsKey(lookup)))
            {
                if (fetchedPages >= maxPages && (lookup != null || state.Lists.Count > offset || fetchedPages >= hardMaxPages))
                    break;
                fetchedPages++;
                if (fetchedPages > 1) await Task.Delay(75, token);
                JsonElement doc;
                try
                {
                    doc = await GetV2(V2Lists[state.Source], state.Pages.Cursor, token);
                }
                catch (LocalFailure failure) when (failure.Status is 400 or 403 or 404 or 502 &&
                    (state.Source + 1 < V2Lists.Length || state.Lists.Count > 0))
                {
                    state.Source++;
                    state.Pages = new();
                    continue;
                }
                var index = new V2Document(doc);
                var page = doc.Get("data").Rows().Select(entry => (List: index.List(entry), Remote: entry.Text("id"))).ToArray();
                state.Pages.Advance(doc);
                foreach (var item in page)
                {
                    if (item.List == null) continue;
                    if (state.Lists.TryGetValue(item.List.Id, out var existing))
                    {
                        var merged = existing.List with
                        {
                            Cover = existing.List.Cover.Length > 0 ? existing.List.Cover : item.List.Cover,
                            NumberOfTracks = Math.Max(existing.List.NumberOfTracks, item.List.NumberOfTracks),
                            Description = existing.List.Description.Length > 0 ? existing.List.Description : item.List.Description
                        };
                        state.Lists[item.List.Id] = (merged, existing.Remote);
                    }
                    else state.Lists[item.List.Id] = (item.List, item.Remote);
                }
                if (state.Pages.Done) { state.Source++; state.Pages = new(); }
                CacheV2(key, state, state.Lists.Count, lifetime);
            }
            token.ThrowIfCancellationRequested();
            var items = state.Lists.Values.Skip(offset).Take(limit).Select(pair => pair.List).ToArray();
            int total = state.Lists.Count + (state.Source == V2Lists.Length ? 0 : 1);
            var match = lookup == null ? default : state.Lists.GetValueOrDefault(lookup);
            return (items, total, match.Remote, match.List);
        }
        finally { _collectionGate.Release(); }
    }

    private async Task<object> LibraryV2(int offset, int limit, CancellationToken token, bool forceRefresh = false)
    {
        var (items, totalNumberOfItems, _, _) = await V2Collection(offset, limit, null, token, forceRefresh);
        return new { items, totalNumberOfItems, offset, limit, consumed = items.Length,
            nextOffset = offset + items.Length, hasMore = offset + items.Length < totalNumberOfItems };
    }

    private Task<TrackPage> FavoritesV2(int offset, int limit, CancellationToken token, bool forceRefresh = false) =>
        V2Tracks(V2Favorites, "items", offset, limit, token, forceRefresh: forceRefresh);

    private async Task<TrackPage> PlaylistItemsV2(string id, int offset, int limit, bool own, CancellationToken token, bool forceRefresh = false)
    {
        var lifetime = account.Lifetime;
        string remote;
        Playlist list;
        if (own)
        {
            var match = await V2Collection(0, 0, id, token, forceRefresh: false);
            remote = match.Remote ?? throw new LocalFailure(404, "unknown_playlist");
            list = match.List!;
        }
        else (remote, list) = await PublicListV2(id, false, token);
        var page = await V2Tracks($"playlists/{Uri.EscapeDataString(remote)}/relationships/items" +
            "?include=items.tracks:artists,items.tracks:albums.coverArt", "items", offset, limit, token, list.NumberOfTracks,
            onEntry: entry =>
            {
                if (!own) return;
                long tid = entry.Id();
                string itemId = entry.Get("meta").Text("itemId");
                if (tid > 0 && itemId.Length > 0) RememberPlaylistItemId(lifetime, remote, tid, itemId);
            }, forceRefresh: forceRefresh);
        int resolvedCount = !page.HasMore ? page.TotalNumberOfItems : Math.Max(list.NumberOfTracks, page.TotalNumberOfItems);
        var updatedList = list with { NumberOfTracks = Math.Max(0, resolvedCount) };
        if (own && updatedList.NumberOfTracks != list.NumberOfTracks)
        {
            if (await _collectionGate.WaitAsync(0, token))
            {
                try
                {
                    if (_v2Windows.Get<V2Library>((lifetime, "v2/library")) is { } cached && cached.Lists.TryGetValue(id, out var existing))
                        cached.Lists[id] = (existing.List with { NumberOfTracks = updatedList.NumberOfTracks }, existing.Remote);
                }
                finally { _collectionGate.Release(); }
            }
        }
        return page with { Playlist = updatedList };
    }

    private async Task<TrackPage> AlbumV2(long id, int offset, int limit, CancellationToken token)
    {
        var (_, album) = await PublicListV2(id.ToString(), true, token);
        var page = await V2Tracks($"albums/{id}/relationships/items?include=items.tracks:artists,items.tracks:albums.coverArt",
            "items", offset, limit, token, album.NumberOfTracks);
        return page with { Album = album };
    }

    // One contiguous snapshot per account and route. An overlapping preview never rewinds the reader.
    // The total memory cache is bounded across all lists, with sliding expiration and logout cancellation.
    private sealed class V2Window<T> where T : class
    {
        public readonly V2Pages Pages = new();
        public readonly List<T?> Rows = [];
        public int Reported;
        public bool Simple;
    }

    private sealed record V2Result<T>(T[] Items, int Offset, int Limit, int TotalNumberOfItems, int Consumed)
    {
        public int NextOffset => Offset + Consumed;
        public bool HasMore => Consumed > 0 && NextOffset < TotalNumberOfItems;
    }

    private async Task<TrackPage> V2Tracks(string route, string minimalInclude, int offset, int limit,
        CancellationToken token, int knownCount = 0, bool search = false, Action<JsonElement>? onEntry = null, bool forceRefresh = false)
    {
        var page = await V2Read(route, minimalInclude, offset, limit, token, knownCount, search,
            static (index, item) => index.Song(item), onEntry, forceRefresh);
        var items = account.PlaybackRequested ? page.Items.Select(item => item.AsCandidate()).ToArray() : page.Items;
        return new(items, offset, limit, page.TotalNumberOfItems, page.Consumed);
    }

    private async Task<V2Result<T>> V2Read<T>(string route, string minimalInclude, int offset, int limit,
        CancellationToken token, int knownCount, bool fill, Func<V2Document, JsonElement, T?> map,
        Action<JsonElement>? onEntry = null, bool forceRefresh = false) where T : class
    {
        var lifetime = account.Lifetime;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        token = request.Token;
        var key = (lifetime, route);
        var gate = _pageGates[key.GetHashCode() & 7];
        await gate.WaitAsync(token);
        try
        {
            if (forceRefresh && offset == 0) _v2Windows.Remove(key);
            var window = _v2Windows.Get<V2Window<T>>(key) ?? new();
            int required = offset + (fill ? limit : 1);
            string minimal = route[..(route.IndexOf("include=", StringComparison.Ordinal) + "include=".Length)] + minimalInclude;
            int pages = 0;
            while (!window.Pages.Done && window.Rows.Count < required)
            {
                // A stale caller resuming far into an evicted list can continue the same offset on retry.
                if (pages++ >= 24) throw new LocalFailure(503, "loading_page", 1);
                if (pages > 1) await Task.Delay(85, token);
                await _pageRequests.WaitAsync(token);
                JsonElement doc;
                try
                {
                    doc = await GetV2(window.Simple ? minimal : route, window.Pages.Cursor, token);
                }
                catch (LocalFailure failure) when (!window.Simple &&
                    failure.Code is "provider_query_rejected" or "provider_response_too_large")
                {
                    window.Simple = true;
                    continue;
                }
                finally { _pageRequests.Release(); }
                var index = new V2Document(doc);
                var source = doc.Get("data").Rows().ToArray();
                if (onEntry != null) foreach (var rawEntry in source) onEntry(rawEntry);
                var rows = source.Select(item => map(index, item)).ToArray();
                // Some relationship endpoints deliver only identifiers for a nested include.
                // Retry the same cursor with the documented direct relationship before committing it.
                if (!window.Simple && rows.All(item => item == null) &&
                    source.Any(item => item.Text("type") is "tracks" or "playlists" or "albums"))
                {
                    window.Simple = true;
                    continue;
                }
                token.ThrowIfCancellationRequested();
                window.Pages.Advance(doc);
                window.Reported = Math.Max(window.Reported, doc.Get("meta").Number("total"));
                window.Rows.AddRange(rows);
                CacheV2(key, window, window.Rows.Count, lifetime);
            }
            token.ThrowIfCancellationRequested();
            int consumed = Math.Clamp(window.Rows.Count - offset, 0, limit);
            var items = window.Rows.GetRange(Math.Min(offset, window.Rows.Count), consumed).OfType<T>().ToArray();
            // The provider's meta.total can be approximate. Only its cursor decides whether to continue.
            int total = window.Pages.Done ? window.Rows.Count :
                Math.Max(window.Rows.Count + 1, Math.Max(knownCount, window.Reported));
            return new(items, offset, limit, total, consumed);
        }
        finally { gate.Release(); }
    }
}
