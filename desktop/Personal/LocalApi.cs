using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace RadioMixer.Personal;

internal sealed partial class LocalApi(string secret, PersonalAccount account, Catalog catalog, RadioStream radio)
{
    private sealed class Window(int maximum, int seconds = 60)
    {
        private readonly Queue<long> _times = new();
        internal void Enter()
        {
            long now = Environment.TickCount64;
            lock (_times)
            {
                while (_times.TryPeek(out long oldest) && now - oldest >= seconds * 1000) _times.Dequeue();
                if (_times.Count >= maximum)
                    throw new LocalFailure(429, "rate_limited", Math.Max(1, (int)Math.Ceiling(
                        (_times.Peek() + seconds * 1000 - now) / 1000.0)));
                _times.Enqueue(now);
            }
        }
    }

    private static readonly JsonSerializerOptions BodyJsonOptions = new() { MaxDepth = 8 };
    private readonly Window _native = new(360);
    private readonly Window _login = new(4, 120);
    private readonly Window _grants = new(8);
    private readonly Window _prepare = new(10);
    private readonly Window _tracks = new(24);
    private readonly Window _segments = new(240);
    private readonly SemaphoreSlim _concurrency = new(8, 8);

    internal WebApplication Create()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [], ApplicationName = typeof(LocalApi).Assembly.GetName().Name!,
            ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, DesktopProfile.Port, listen => listen.Protocols = HttpProtocols.Http1);
            options.Limits.MaxRequestBodySize = 65536;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
            options.Limits.MaxRequestLineSize = 2048;
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(4);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        });
        builder.WebHost.UseSockets(options => options.CreateBoundListenSocket = endpoint =>
        {
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.Bind(endpoint);
                return socket;
            }
            catch { socket.Dispose(); throw; }
        });
        var app = builder.Build();
        app.Run(Handle);
        return app;
    }

    internal async Task Handle(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers.XContentTypeOptions = "nosniff";
        try
        {
            var request = context.Request;
            var headers = request.Headers;
            if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) || request.Host.Value != DesktopProfile.Host ||
                headers.ContainsKey("Origin") || headers.ContainsKey("Referer") || headers.ContainsKey("Range") ||
                headers.Keys.Any(name => name.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase)))
                throw new LocalFailure(403, "native_only");
            var result = await Execute(request.Method, request.Path.Value ?? "", request.Query, request.QueryString.HasValue,
                request.Body, headers.Authorization.ToString(), context.RequestAborted);
            if (result is byte[] bytes)
            {
                response.ContentType = "audio/mp4";
                response.ContentLength = bytes.Length;
                await response.Body.WriteAsync(bytes, context.RequestAborted);
            }
            else await response.WriteAsJsonAsync(result, context.RequestAborted);
        }
        catch (Exception ex)
        {
            if (response.HasStarted || context.RequestAborted.IsCancellationRequested) return;
            var error = MapFailure(ex);
            response.StatusCode = error.Status;
            if (error.RetryAfter > 0 || error.Status is 429 or 503)
                response.Headers.RetryAfter = Math.Max(1, error.RetryAfter).ToString(CultureInfo.InvariantCulture);
            await response.WriteAsJsonAsync(new { error = error.Code }, context.RequestAborted);
        }
    }

    private static LocalFailure MapFailure(Exception ex) =>
        ex as LocalFailure ?? new LocalFailure(ex is OperationCanceledException ? 408 : 502, "service_unavailable");

    // Both transports share the same role checks, rate limits and account lifetime.
    private async Task<object> Execute(string method, string path, IQueryCollection query, bool hasQuery,
        Stream body, string auth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (method is not ("GET" or "POST" or "PATCH" or "DELETE")) throw new LocalFailure(403, "native_only");
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal)) throw new LocalFailure(401, "unauthorized");
        string bearer = auth[7..];
        bool launcher = PersonalAccount.Matches(secret, bearer);
        bool player = !launcher && account.AcceptGrant(bearer);
        if (!launcher && !player) throw new LocalFailure(401, "unauthorized");
        if (query.Any(p => p.Value.Count != 1 || p.Key.Length > 20 || p.Value.ToString().Length > 4096))
            throw new LocalFailure(400, "invalid_query");
        if (!_concurrency.Wait(0)) throw new LocalFailure(429, "busy");
        try
        {
            var result = await Dispatch(method, path, query, hasQuery, body, player, token);
            if (result is byte[] && !account.AcceptGrant(bearer)) throw new LocalFailure(401, "expired");
            return result;
        }
        finally { _concurrency.Release(); }
    }

    private async Task<object> Dispatch(string method, string path, IQueryCollection q, bool hasQuery,
        Stream requestBody, bool player, CancellationToken token)
    {
        string Query(string key) => q[key].ToString();
        int Number(string key, int fallback, int min, int max)
        {
            if (!q.ContainsKey(key)) return fallback;
            return int.TryParse(Query(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
                n >= min && n <= max ? n : throw new LocalFailure(400, "invalid_pagination");
        }
        long Id() => long.TryParse(Query("id"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n : throw new LocalFailure(400, "invalid_id");
        if (path == "/personal/playback-status")
        {
            if (player) throw new LocalFailure(403, "launcher_only");
            if (method != "GET") throw new LocalFailure(405, "method_not_allowed");
            if (hasQuery) throw new LocalFailure(400, "invalid_query");
            _native.Enter();
            return radio.PlaybackStatus();
        }
        bool radioRequest = account.PlaybackRequested && (path is "/launcher/playback" or "/track/" or "/mix/" or "/recommendations/" ||
            path.StartsWith("/radio/audio/", StringComparison.Ordinal) || path.StartsWith("/radio/playlists/", StringComparison.Ordinal) ||
            path.StartsWith("/personal/stations/", StringComparison.Ordinal));
        if (account.LibraryOnly && !radioRequest && path is not ("/personal/login" or "/personal/logout" or "/personal/status" or
            "/personal/search-consent" or "/personal/write-consent" or "/personal/cancel-consent" or "/personal/favorites" or
            "/personal/favorite-ids" or "/personal/playlists" or "/personal/folders" or "/search/" or "/info/" or "/album/" or "/playlist/") &&
            !path.StartsWith("/personal/playlists/", StringComparison.Ordinal) &&
            !path.StartsWith("/personal/favorites/", StringComparison.Ordinal))
            throw new LocalFailure(403, "library_only");
        if (method is "POST" or "PATCH" or "DELETE")
        {
            if (player || q.Count != 0) throw new LocalFailure(403, "launcher_only");
            _native.Enter();
            async Task<JsonElement> ReadBody()
            {
                using var ms = new MemoryStream();
                byte[] chunk = new byte[4096];
                while (true)
                {
                    int n = await requestBody.ReadAsync(chunk, token);
                    if (n == 0) break;
                    if (ms.Length + n > 65536) throw new LocalFailure(413, "body_too_large");
                    ms.Write(chunk, 0, n);
                }
                if (ms.Length == 0) return default;
                try { return JsonSerializer.Deserialize<JsonElement>(ms.GetBuffer().AsSpan(0, (int)ms.Length), BodyJsonOptions); }
                catch (JsonException) { throw new LocalFailure(400, "invalid_body"); }
            }
            const string favPrefix = "/personal/favorites/";
            if (path.StartsWith(favPrefix, StringComparison.Ordinal))
            {
                if (!long.TryParse(path[favPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out long tid) || tid <= 0)
                    throw new LocalFailure(400, "invalid_id");
                return method == "POST"
                    ? await catalog.AddFavorite(tid, token)
                    : method == "DELETE"
                        ? await catalog.RemoveFavorite(tid, token)
                        : throw new LocalFailure(405, "method_not_allowed");
            }
            if (path == "/personal/playlists" && method == "POST")
            {
                var body = await ReadBody();
                string name = body.Text("name");
                long[] trackIds = body.Get("trackIds").Rows()
                    .Select(x => long.TryParse(x.Text(), NumberStyles.None, CultureInfo.InvariantCulture, out var tid) ? tid : x.Id())
                    .Where(x => x > 0).Distinct().Take(501).ToArray();
                if (trackIds.Length > 500) throw new LocalFailure(400, "batch_too_large");
                return await catalog.CreatePlaylist(name, trackIds, token);
            }
            const string plPrefix = "/personal/playlists/";
            if (path.StartsWith(plPrefix, StringComparison.Ordinal))
            {
                string rest = path[plPrefix.Length..];
                int tracksIdx = rest.IndexOf("/tracks", StringComparison.Ordinal);
                if (tracksIdx > 0)
                {
                    string pid = rest[..tracksIdx];
                    string tail = rest[(tracksIdx + "/tracks".Length)..];
                    if (method == "POST" && tail.Length == 0)
                    {
                        var body = await ReadBody();
                        if (body.Get("trackIds").ValueKind == JsonValueKind.Array)
                        {
                            var ids = body.Get("trackIds").Rows()
                                .Select(x => long.TryParse(x.Text(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0)
                                .Take(101).ToArray();
                            return await catalog.AppendV1(pid, ids, token);
                        }
                        long tid = body.Id("trackId");
                        if (tid <= 0) throw new LocalFailure(400, "invalid_id");
                        return await catalog.AddPlaylistTrack(pid, tid, token);
                    }
                    if (method == "DELETE" && tail.StartsWith('/') &&
                        long.TryParse(tail[1..], NumberStyles.None, CultureInfo.InvariantCulture, out long rmTid) && rmTid > 0)
                        return await catalog.RemovePlaylistTrack(pid, rmTid, token);
                    throw new LocalFailure(405, "method_not_allowed");
                }
                if (!rest.Contains('/'))
                {
                    if (method == "PATCH")
                    {
                        var body = await ReadBody();
                        return await catalog.RenamePlaylist(rest, body.Text("name"), token);
                    }
                    if (method == "DELETE")
                        return await catalog.DeletePlaylist(rest, token);
                }
            }
            if (path == "/personal/folders" && method == "POST")
            {
                using var opCts = CancellationTokenSource.CreateLinkedTokenSource(token, account.Lifetime);
                opCts.CancelAfter(TimeSpan.FromSeconds(28));
                var body = await ReadBody();
                return await catalog.CreateFolder(body.Text("name"), opCts.Token);
            }
            if (path == "/personal/folders/move" && method == "POST")
            {
                using var opCts = CancellationTokenSource.CreateLinkedTokenSource(token, account.Lifetime);
                opCts.CancelAfter(TimeSpan.FromSeconds(28));
                var body = await ReadBody();
                string[] ids = body.Get("playlistIds").Rows()
                    .Select(x => x.Text())
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(201)
                    .ToArray();
                if (ids.Length > 200) throw new LocalFailure(400, "batch_too_large");
                return await catalog.MoveFolderItems(body.Text("folderId"), ids, opCts.Token);
            }
            const string folderPrefix = "/personal/folders/";
            if (path.StartsWith(folderPrefix, StringComparison.Ordinal))
            {
                string rest = path[folderPrefix.Length..];
                if (rest.Length > 0 && !rest.Contains('/') && !rest.Equals("move", StringComparison.OrdinalIgnoreCase))
                {
                    using var opCts = CancellationTokenSource.CreateLinkedTokenSource(token, account.Lifetime);
                    opCts.CancelAfter(TimeSpan.FromSeconds(28));
                    if (method == "PATCH")
                    {
                        var body = await ReadBody();
                        return await catalog.RenameFolder(rest, body.Text("name"), opCts.Token);
                    }
                    if (method == "DELETE")
                        return await catalog.DeleteFolder(rest, opCts.Token);
                }
            }
            if (method != "POST") throw new LocalFailure(405, "method_not_allowed");
            const string stations = "/personal/stations/";
            const string prepare = "/prepare";
            if (path.StartsWith(stations, StringComparison.Ordinal) && path.EndsWith(prepare, StringComparison.Ordinal) &&
                path.Length > stations.Length + prepare.Length)
            {
                _prepare.Enter();
                return catalog.PrepareStation(path[stations.Length..^prepare.Length]);
            }
            switch (path)
            {
                case "/personal/login":
                    _login.Enter();
                    return await account.LoginAsync(token);
                case "/personal/search-consent":
                case "/personal/write-consent":
                    _login.Enter();
                    return await account.LoginAsync(token, searchConsent: true);
                case "/personal/cancel-consent":
                    return account.CancelConsent();
                case "/personal/logout":
                    return account.Logout();
                case "/launcher/playback":
                    _grants.Enter();
                    return new { token = account.Grant(await account.CurrentAsync(token)), expiresIn = 300 };
                default: throw new LocalFailure(404, "unknown_route");
            }
        }

        if (player && path.StartsWith("/personal/", StringComparison.Ordinal))
            throw new LocalFailure(403, "launcher_only");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token, account.Lifetime);
        session.CancelAfter(TimeSpan.FromSeconds(28));
        token = session.Token;
        if (path.StartsWith("/radio/audio/", StringComparison.Ordinal))
        {
            if (!player || q.Count != 0) throw new LocalFailure(403, "player_only");
            _segments.Enter();
            var parts = path["/radio/audio/".Length..].Split('/');
            if (parts.Length != 2 || parts[0].Length != 43 ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                throw new LocalFailure(400, "invalid_segment");
            return await radio.SegmentAsync(parts[0], index, token);
        }
        _native.Enter();
        int offset = Number("offset", 0, 0, 50000);
        int limit = Number("limit", 100, 1, 100);
        bool refresh = q.ContainsKey("refresh") && Query("refresh") is "1" or "true";
        switch (path)
        {
            case "/personal/status": return account.Status();
            case "/personal/playlists": return await catalog.Library(offset, limit, token, refresh);
            case "/personal/folders": return await catalog.Folders(token, refresh);
            case "/personal/favorites": return await catalog.Favorites(offset, limit, token, refresh);
            case "/personal/favorite-ids":
                return await catalog.FavoriteIds(q.ContainsKey("cursor") ? Query("cursor") : null, Number("pages", 8, 1, 12), token, refresh);
            case "/info/": return await catalog.Info(Id(), token);
            case "/mix/": return await catalog.Mix(Query("id"), token);
            case "/recommendations/": return await catalog.Recommendations(Id(), token);
            case "/playlist/": return await catalog.PlaylistItems(Query("id"), offset, limit, false, token, refresh);
            case "/album/": return await catalog.Album(Id(), offset, limit, token);
            case "/search/":
                var keys = new[] { "s", "p", "al" }.Where(q.ContainsKey).ToArray();
                if (keys.Length != 1) throw new LocalFailure(400, "invalid_query");
                return await catalog.Search(keys[0], Query(keys[0]).Trim(), offset, limit, token);
            case "/track/":
                if (!player) throw new LocalFailure(403, "player_only");
                _tracks.Enter();
                return await radio.TuneAsync(Id(), q.ContainsKey("quality") ? Query("quality") : "HI_RES_LOSSLESS", token);
        }
        const string personal = "/personal/playlists/";
        if (path.StartsWith(personal, StringComparison.Ordinal) && path.EndsWith("/tracks", StringComparison.Ordinal) &&
            path.Length > personal.Length + "/tracks".Length)
            return await catalog.PlaylistItems(path[personal.Length..^"/tracks".Length], offset, limit, true, token, refresh);
        const string station = "/radio/playlists/";
        if (path.StartsWith(station, StringComparison.Ordinal))
            return await catalog.Station(path[station.Length..], token);
        throw new LocalFailure(404, "unknown_route");
    }
}
