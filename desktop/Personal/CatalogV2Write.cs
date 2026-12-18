using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace RadioMixer.Personal;

internal sealed partial class Catalog
{
    private readonly SemaphoreSlim _favIdsGate = new(1, 1);

    private async Task<JsonElement> SendV2Write(HttpMethod method, string route, object? payload, CancellationToken token)
    {
        if (!account.WriteEnabled) throw new LocalFailure(403, "write_consent_required");
        var login = await account.CurrentAsync(token);
        bool refreshed = false;
        int retries = 0;
        long deadline = Environment.TickCount64 + 24000;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!login.Saved.LibraryOnly) throw new LocalFailure(403, "invalid_profile");
            if (!login.Saved.PkceWrite) throw new LocalFailure(403, "write_consent_required");

            long paused;
            lock (_backoff) paused = _retryAfter - Environment.TickCount64;
            if (paused > 2000) throw new LocalFailure(429, "rate_limited", (int)((paused + 999) / 1000));
            if (paused > 0) await Task.Delay((int)paused, token);
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new LocalFailure(503, "provider_unavailable", 1);

            string url = ClientSettings.TidalOpenApi + route;
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.api+json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.Access);
            if (payload != null)
            {
                string json = JsonSerializer.Serialize(payload);
                request.Content = new StringContent(json, Encoding.UTF8, "application/vnd.api+json");
            }
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(remaining, 14000)));
            try
            {
                return await Web.SendV2WriteAsync(http, request, attempt.Token);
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
            catch (Exception failure) when (!token.IsCancellationRequested &&
                failure is HttpRequestException or IOException or OperationCanceledException)
            {
                if (retries >= 2) throw new LocalFailure(503, "provider_unavailable", 1);
            }
            await Task.Delay(250 << retries++, token);
        }
    }

    private void InvalidateV2Library(CancellationToken lifetime) =>
        _v2Windows.Remove((lifetime, "v2/library"));

    private void InvalidateV2Favorites(CancellationToken lifetime) =>
        _v2Windows.Remove((lifetime, V2Favorites));

    private void InvalidateV2Playlist(CancellationToken lifetime, string remote)
    {
        string route = $"playlists/{Uri.EscapeDataString(remote)}/relationships/items" +
            "?include=items.tracks:artists,items.tracks:albums.coverArt";
        _v2Windows.Remove((lifetime, route));
        PrunePlaylistItemIds(lifetime, remote);
        InvalidateV2Library(lifetime);
    }

    internal async Task<object> FavoriteIds(string? startCursor, int maxPages, CancellationToken token, bool forceRefresh = false)
    {
        if (!account.LibraryOnly) return await FavoriteIdsV1(token, forceRefresh);
        var lifetime = account.Lifetime;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        token = linked.Token;
        var key = (lifetime, "v2/favorite-ids");
        await _favIdsGate.WaitAsync(token);
        try
        {
            if (forceRefresh && string.IsNullOrEmpty(startCursor))
                _v2Windows.Remove(key);
            if (string.IsNullOrEmpty(startCursor) && _v2Windows.Get<HashSet<long>>(key) is { } fullCached)
            {
                long[] snapshot;
                lock (fullCached) snapshot = fullCached.ToArray();
                return new { ids = snapshot, nextCursor = "", done = true, total = snapshot.Length };
            }

            int limitPages = Math.Clamp(maxPages, 1, 12);
            var batch = new List<long>();
            var pages = new V2Pages();
            string? cursor = string.IsNullOrEmpty(startCursor) ? null : startCursor;
            int total = 0;
            bool done = false;

            for (int p = 0; p < limitPages; p++)
            {
                if (p > 0) await Task.Delay(110, token);
                var doc = await GetV2("userCollectionTracks/me/relationships/items", cursor, token);
                total = Math.Max(total, doc.Get("meta").Number("total"));
                foreach (var entry in doc.Get("data").Rows())
                {
                    long id = entry.Id();
                    if (id > 0) batch.Add(id);
                }
                pages.Advance(doc);
                if (pages.Done)
                {
                    done = true;
                    cursor = null;
                    break;
                }
                cursor = pages.Cursor;
            }

            var unique = batch.Distinct().ToArray();
            if (string.IsNullOrEmpty(startCursor) && done)
            {
                var set = new HashSet<long>(unique);
                CacheV2(key, set, Math.Max(32, set.Count), lifetime);
            }
            return new
            {
                ids = unique,
                nextCursor = cursor ?? "",
                done,
                total = string.IsNullOrEmpty(startCursor) && done ? unique.Length : Math.Max(total, unique.Length),
            };
        }
        finally { _favIdsGate.Release(); }
    }

    internal async Task<object> AddFavorite(long trackId, CancellationToken token)
    {
        if (trackId <= 0) throw new LocalFailure(400, "invalid_id");
        if (!account.LibraryOnly) return await AddFavoriteV1(trackId, token);
        var lifetime = account.Lifetime;
        var payload = new
        {
            data = new[] { new { id = trackId.ToString(CultureInfo.InvariantCulture), type = "tracks" } }
        };
        await SendV2Write(HttpMethod.Post, "userCollectionTracks/me/relationships/items", payload, token);
        if (_v2Windows.Get<HashSet<long>>((lifetime, "v2/favorite-ids")) is { } cached)
            lock (cached) cached.Add(trackId);
        InvalidateV2Favorites(lifetime);
        return new { ok = true, trackId, saved = true };
    }

    internal async Task<object> RemoveFavorite(long trackId, CancellationToken token)
    {
        if (trackId <= 0) throw new LocalFailure(400, "invalid_id");
        if (!account.LibraryOnly) return await RemoveFavoriteV1(trackId, token);
        var lifetime = account.Lifetime;
        var payload = new
        {
            data = new[] { new { id = trackId.ToString(CultureInfo.InvariantCulture), type = "tracks" } }
        };
        await SendV2Write(HttpMethod.Delete, "userCollectionTracks/me/relationships/items", payload, token);
        if (_v2Windows.Get<HashSet<long>>((lifetime, "v2/favorite-ids")) is { } cached)
            lock (cached) cached.Remove(trackId);
        InvalidateV2Favorites(lifetime);
        return new { ok = true, trackId, saved = false };
    }

    internal async Task<object> AddPlaylistTrack(string localPlaylistId, long trackId, CancellationToken token)
    {
        if (trackId <= 0) throw new LocalFailure(400, "invalid_id");
        string id = PlaylistId(localPlaylistId);
        if (!account.LibraryOnly) return await AddPlaylistTrackV1(id, trackId, token);
        var lifetime = account.Lifetime;
        var match = await V2Collection(0, 0, id, token);
        string remote = match.Remote ?? throw new LocalFailure(404, "unknown_playlist");
        var payload = new
        {
            data = new[] { new { id = trackId.ToString(CultureInfo.InvariantCulture), type = "tracks" } },
            meta = new { onDuplicates = "SKIP" }
        };
        await SendV2Write(HttpMethod.Post, $"playlists/{Uri.EscapeDataString(remote)}/relationships/items", payload, token);
        InvalidateV2Playlist(lifetime, remote);
        return new { ok = true, playlistId = id, trackId };
    }

    private async Task<string?> FindPlaylistItemId(CancellationToken lifetime, string remote, long trackId, CancellationToken token)
    {
        if (_playlistItemIds.TryGetValue((lifetime, remote, trackId), out var cached) && cached.Length > 0)
            return cached;

        var pages = new V2Pages();
        string route = $"playlists/{Uri.EscapeDataString(remote)}/relationships/items";
        int guard = 0;
        while (!pages.Done && guard++ < 120)
        {
            var doc = await GetV2(route, pages.Cursor, token);
            string? found = null;
            foreach (var entry in doc.Get("data").Rows())
            {
                long tid = entry.Id();
                string itemId = entry.Get("meta").Text("itemId");
                if (tid > 0 && itemId.Length > 0)
                {
                    RememberPlaylistItemId(lifetime, remote, tid, itemId);
                    if (tid == trackId && found == null) found = itemId;
                }
            }
            if (found != null) return found;
            pages.Advance(doc);
        }
        return null;
    }

    internal async Task<object> RemovePlaylistTrack(string localPlaylistId, long trackId, CancellationToken token)
    {
        if (trackId <= 0) throw new LocalFailure(400, "invalid_id");
        string id = PlaylistId(localPlaylistId);
        if (!account.LibraryOnly) return await RemovePlaylistTrackV1(id, trackId, token);
        var lifetime = account.Lifetime;
        var match = await V2Collection(0, 0, id, token);
        string remote = match.Remote ?? throw new LocalFailure(404, "unknown_playlist");
        string route = $"playlists/{Uri.EscapeDataString(remote)}/relationships/items";
        for (int attempt = 0; ; attempt++)
        {
            string itemId = await FindPlaylistItemId(lifetime, remote, trackId, token)
                ?? throw new LocalFailure(404, "track_not_in_playlist");
            var payload = new
            {
                data = new[]
                {
                    new
                    {
                        id = trackId.ToString(CultureInfo.InvariantCulture),
                        type = "tracks",
                        meta = new { itemId }
                    }
                }
            };
            try
            {
                await SendV2Write(HttpMethod.Delete, route, payload, token);
                break;
            }
            catch (LocalFailure failure) when (attempt == 0 && failure.Status is 404 or 409)
            {
                _playlistItemIds.TryRemove((lifetime, remote, trackId), out _);
            }
        }
        _playlistItemIds.TryRemove((lifetime, remote, trackId), out _);
        InvalidateV2Playlist(lifetime, remote);
        return new { ok = true, playlistId = id, trackId };
    }

    internal async Task<object> CreatePlaylist(string name, long[]? trackIds, CancellationToken token)
    {
        string clean = Label(name, 250);
        if (clean.Length == 0) throw new LocalFailure(400, "invalid_name");
        if (!account.LibraryOnly) return await CreatePlaylistV1(clean, trackIds, token);
        var lifetime = account.Lifetime;
        var payload = new
        {
            data = new
            {
                type = "playlists",
                attributes = new
                {
                    name = clean,
                    accessType = "UNLISTED"
                }
            }
        };
        var created = await SendV2Write(HttpMethod.Post, "playlists", payload, token);
        var row = created.Get("data");
        string remote = row.Text("id");
        if (remote.Length == 0) throw new LocalFailure(502, "invalid_provider_response");

        int added = 0;
        if (trackIds is { Length: > 0 })
        {
            var valid = trackIds.Where(t => t > 0).Distinct().ToArray();
            for (int i = 0; i < valid.Length; i += 50)
            {
                var batch = valid.Skip(i).Take(50).Select(t => new { id = t.ToString(CultureInfo.InvariantCulture), type = "tracks" }).ToArray();
                await SendV2Write(HttpMethod.Post, $"playlists/{Uri.EscapeDataString(remote)}/relationships/items",
                    new { data = batch, meta = new { onDuplicates = "SKIP" } }, token);
                added += batch.Length;
            }
        }

        InvalidateV2Library(lifetime);
        if (!Guid.TryParseExact(remote, "D", out var local) || local == Guid.Empty)
            local = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(remote)).AsSpan(0, 16));
        return new { data = new Playlist(local.ToString("D"), clean, "", added, "") };
    }

    internal async Task<object> RenamePlaylist(string localPlaylistId, string name, CancellationToken token)
    {
        string id = PlaylistId(localPlaylistId);
        string clean = Label(name, 250);
        if (clean.Length == 0) throw new LocalFailure(400, "invalid_name");
        if (!account.LibraryOnly) return await RenamePlaylistV1(id, clean, token);
        var lifetime = account.Lifetime;
        var match = await V2Collection(0, 0, id, token);
        string remote = match.Remote ?? throw new LocalFailure(404, "unknown_playlist");
        var payload = new
        {
            data = new
            {
                id = remote,
                type = "playlists",
                attributes = new { name = clean }
            }
        };
        await SendV2Write(HttpMethod.Patch, $"playlists/{Uri.EscapeDataString(remote)}", payload, token);
        InvalidateV2Library(lifetime);
        var existing = match.List!;
        return new { data = existing with { Name = clean } };
    }

    internal async Task<object> DeletePlaylist(string localPlaylistId, CancellationToken token)
    {
        string id = PlaylistId(localPlaylistId);
        if (!account.LibraryOnly) return await DeletePlaylistV1(id, token);
        var lifetime = account.Lifetime;
        var match = await V2Collection(0, 0, id, token);
        string remote = match.Remote ?? throw new LocalFailure(404, "unknown_playlist");
        await SendV2Write(HttpMethod.Delete, $"playlists/{Uri.EscapeDataString(remote)}", null, token);
        InvalidateV2Playlist(lifetime, remote);
        return new { ok = true, playlistId = id };
    }
}
