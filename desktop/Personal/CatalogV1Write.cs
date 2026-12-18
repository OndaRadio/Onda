using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace RadioMixer.Personal;

internal sealed partial class Catalog
{
    private async Task<(JsonElement Body, string? ETag)> SendV1Async(
        HttpMethod method,
        string path,
        IEnumerable<KeyValuePair<string, string>>? form,
        string? ifNoneMatch,
        CancellationToken token)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        var login = await account.CurrentAsync(token);
        var formPairs = form?.ToArray();
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (login.Saved.LibraryOnly) throw new LocalFailure(403, "library_only");
            string sep = path.Contains('?') ? "&" : "?";
            string url = ClientSettings.TidalApi + path + sep + "countryCode=" + Uri.EscapeDataString(login.Saved.Country);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.Access);
            request.Headers.UserAgent.ParseAdd("RadioMixer-Windows/1");
            if (!string.IsNullOrEmpty(ifNoneMatch))
                request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            if (formPairs != null)
                request.Content = new FormUrlEncodedContent(formPairs);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(18));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            int status = (int)response.StatusCode;
            if (status == 401 && attempt == 0)
            {
                login = await account.CurrentAsync(token, login);
                continue;
            }
            if (status == 429)
            {
                var header = response.Headers.RetryAfter;
                double seconds = header?.Delta?.TotalSeconds ??
                    (header?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : 2);
                int pause = (int)Math.Clamp(Math.Ceiling(seconds), 1, 60);
                throw new LocalFailure(429, "rate_limited", pause);
            }
            if (status == 412) throw new LocalFailure(412, "precondition_failed");
            if (status == 403) throw new LocalFailure(403, "access_denied");
            if (status == 404) throw new LocalFailure(404, "not_found");
            if (status is not (200 or 201 or 202 or 204))
                throw new LocalFailure(502, "provider_unavailable");

            string? etag = response.Headers.ETag?.Tag;
            byte[] data = await Web.ReadAsync(response, 4 * 1024 * 1024, limit.Token);
            if (data.Length == 0) return (default, etag);
            try { return (JsonSerializer.Deserialize<JsonElement>(data), etag); }
            catch (JsonException) { return (default, etag); }
        }
    }

    private async Task<object> FavoriteIdsV1(CancellationToken token, bool forceRefresh)
    {
        var login = await account.CurrentAsync(token);
        var lifetime = account.Lifetime;
        int ver = Volatile.Read(ref _v1FavVersion);
        var key = (lifetime, "v1/favorite-ids", ver);
        await _favIdsGate.WaitAsync(token);
        try
        {
            if (forceRefresh) _metadata.Remove(key);
            if (_metadata.TryGetValue(key, out HashSet<long>? cached) && cached != null)
            {
                long[] snapshot;
                lock (cached) snapshot = cached.ToArray();
                return new { ids = snapshot, nextCursor = "", done = true, total = snapshot.Length };
            }

            var doc = await Get($"users/{login.Saved.UserId}/favorites/ids", token);
            var set = new HashSet<long>();
            foreach (var row in doc.Get("TRACK").Rows())
            {
                if (long.TryParse(row.Text(), NumberStyles.None, CultureInfo.InvariantCulture, out long tid) && tid > 0)
                    set.Add(tid);
            }
            Cache(key, set, Math.Max(32, set.Count), lifetime);
            return new { ids = set.ToArray(), nextCursor = "", done = true, total = set.Count };
        }
        finally { _favIdsGate.Release(); }
    }

    private async Task<object> AddFavoriteV1(long trackId, CancellationToken token)
    {
        var login = await account.CurrentAsync(token);
        await SendV1Async(
            HttpMethod.Post,
            $"users/{login.Saved.UserId}/favorites/tracks",
            [new("trackIds", trackId.ToString(CultureInfo.InvariantCulture))],
            null,
            token);
        Interlocked.Increment(ref _v1FavVersion);
        return new { ok = true, trackId, saved = true };
    }

    private async Task<object> RemoveFavoriteV1(long trackId, CancellationToken token)
    {
        var login = await account.CurrentAsync(token);
        await SendV1Async(
            HttpMethod.Delete,
            $"users/{login.Saved.UserId}/favorites/tracks/{trackId.ToString(CultureInfo.InvariantCulture)}",
            null,
            null,
            token);
        Interlocked.Increment(ref _v1FavVersion);
        return new { ok = true, trackId, saved = false };
    }

    internal async Task<object> AppendV1(string playlistId, long[] trackIds, CancellationToken token)
    {
        if (account.LibraryOnly) throw new LocalFailure(403, "library_only");
        string id = PlaylistId(playlistId);
        if (trackIds.Length is 0 or > 100 || trackIds.Any(t => t <= 0))
            throw new LocalFailure(400, "invalid_batch");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, account.Lifetime);
        token = lifetime.Token;
        var owner = (await account.CurrentAsync(token)).Saved.UserId;
        string path = $"playlists/{id}";
        string values = string.Join(",", trackIds.Distinct().Select(t => t.ToString(CultureInfo.InvariantCulture)));
        for (int attempt = 0; ; attempt++)
        {
            var (info, etag) = await SendV1Async(HttpMethod.Get, path, null, null, token);
            long creator = info.Get("creator").Id();
            if (info.Text("type") == "EDITORIAL" || (creator > 0 ? creator != owner :
                !(await Collection(token, false)).Any(p => p.Id == id && p.Owned == true)))
                throw new LocalFailure(403, "access_denied");
            try
            {
                await SendV1Async(HttpMethod.Post, path + "/items",
                    [new("trackIds", values), new("onDupes", "SKIP")], etag ?? "*", token);
                break;
            }
            catch (LocalFailure ex) when (ex.Status == 412 && attempt == 0) { }
        }
        Interlocked.Increment(ref _v1PlVersion);
        Interlocked.Increment(ref _v1LibVersion);
        return new { ok = true, playlistId = id };
    }

    private async Task<object> AddPlaylistTrackV1(string id, long trackId, CancellationToken token)
    {
        string escaped = Uri.EscapeDataString(id);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var (_, etag) = await SendV1Async(HttpMethod.Get, $"playlists/{escaped}", null, null, token);
            try
            {
                await SendV1Async(
                    HttpMethod.Post,
                    $"playlists/{escaped}/items",
                    [
                        new("trackIds", trackId.ToString(CultureInfo.InvariantCulture)),
                        new("onDupes", "SKIP")
                    ],
                    etag ?? "*",
                    token);
                break;
            }
            catch (LocalFailure ex) when (ex.Status == 412 && attempt == 0) { }
        }
        Interlocked.Increment(ref _v1PlVersion);
        Interlocked.Increment(ref _v1LibVersion);
        return new { ok = true, playlistId = id, trackId };
    }

    private async Task<object> RemovePlaylistTrackV1(string id, long trackId, CancellationToken token)
    {
        string escaped = Uri.EscapeDataString(id);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int foundIndex = -1;
            string? etag = null;
            for (int offset = 0, pages = 0; offset < 50000 && pages < 500; pages++)
            {
                var (doc, pageEtag) = await SendV1Async(
                    HttpMethod.Get,
                    $"playlists/{escaped}/items?limit=100&offset={offset.ToString(CultureInfo.InvariantCulture)}",
                    null,
                    null,
                    token);
                if (!string.IsNullOrEmpty(pageEtag)) etag = pageEtag;
                var rows = doc.Get("items").Or(doc).Rows().ToArray();
                for (int i = 0; i < rows.Length; i++)
                {
                    var item = rows[i].Get("item").Or(rows[i].Get("track")).Or(rows[i]);
                    if (item.Id() == trackId)
                    {
                        foundIndex = offset + i;
                        break;
                    }
                }
                if (foundIndex >= 0) break;
                int total = Total(doc, offset, 100, rows.Length);
                offset += rows.Length;
                if (rows.Length == 0 || offset >= total) break;
            }
            if (foundIndex < 0) throw new LocalFailure(404, "track_not_in_playlist");
            try
            {
                await SendV1Async(
                    HttpMethod.Delete,
                    $"playlists/{escaped}/items/{foundIndex.ToString(CultureInfo.InvariantCulture)}",
                    null,
                    etag ?? "*",
                    token);
                break;
            }
            catch (LocalFailure ex) when (ex.Status == 412 && attempt == 0) { }
        }
        Interlocked.Increment(ref _v1PlVersion);
        Interlocked.Increment(ref _v1LibVersion);
        return new { ok = true, playlistId = id, trackId };
    }

    private async Task<object> CreatePlaylistV1(string clean, long[]? trackIds, CancellationToken token)
    {
        var login = await account.CurrentAsync(token);
        var (created, etag) = await SendV1Async(
            HttpMethod.Post,
            $"users/{login.Saved.UserId}/playlists",
            [new("title", clean), new("description", "")],
            null,
            token);
        string uuid = created.Text("uuid");
        if (!Guid.TryParseExact(uuid, "D", out var parsed) || parsed == Guid.Empty)
            throw new LocalFailure(502, "invalid_provider_response");
        string id = parsed.ToString("D");

        int added = 0;
        if (trackIds is { Length: > 0 })
        {
            var valid = trackIds.Where(t => t > 0).Distinct().ToArray();
            string escaped = Uri.EscapeDataString(id);
            for (int i = 0; i < valid.Length; i += 100)
            {
                var batch = valid.Skip(i).Take(100).ToArray();
                if (string.IsNullOrEmpty(etag))
                {
                    var (_, freshEtag) = await SendV1Async(HttpMethod.Get, $"playlists/{escaped}", null, null, token);
                    etag = freshEtag;
                }
                var (_, nextEtag) = await SendV1Async(
                    HttpMethod.Post,
                    $"playlists/{escaped}/items",
                    [
                        new("trackIds", string.Join(",", batch.Select(t => t.ToString(CultureInfo.InvariantCulture)))),
                        new("onDupes", "SKIP")
                    ],
                    etag ?? "*",
                    token);
                etag = nextEtag;
                added += batch.Length;
            }
        }

        Interlocked.Increment(ref _v1LibVersion);
        return new { data = new Playlist(id, clean, "", added, "") { Owned = true } };
    }

    private async Task<object> RenamePlaylistV1(string id, string clean, CancellationToken token)
    {
        string escaped = Uri.EscapeDataString(id);
        Playlist? existing = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var (doc, etag) = await SendV1Async(HttpMethod.Get, $"playlists/{escaped}", null, null, token);
            existing = ParseList(doc);
            try
            {
                await SendV1Async(
                    HttpMethod.Post,
                    $"playlists/{escaped}",
                    [new("title", clean)],
                    etag ?? "*",
                    token);
                break;
            }
            catch (LocalFailure ex) when (ex.Status == 412 && attempt == 0) { }
        }
        Interlocked.Increment(ref _v1LibVersion);
        var result = existing != null ? existing with { Name = clean } : new Playlist(id, clean, "", 0, "");
        return new { data = result };
    }

    private async Task<object> DeletePlaylistV1(string id, CancellationToken token)
    {
        string escaped = Uri.EscapeDataString(id);
        await SendV1Async(HttpMethod.Delete, $"playlists/{escaped}", null, null, token);
        Interlocked.Increment(ref _v1PlVersion);
        Interlocked.Increment(ref _v1LibVersion);
        return new { ok = true, playlistId = id };
    }
}
