using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace RadioMixer.Personal;

internal sealed partial class Catalog
{
    private readonly SemaphoreSlim _searchGate = new(1, 1);
    private sealed record PublicList(string Remote, Playlist List);

    private async Task<TrackInfo> InfoV2(long id, CancellationToken token)
    {
        var lifetime = account.Lifetime;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var key = (lifetime, "v2/track", id);
        if (_metadata.Get<TrackInfo>(key) is { } known) return account.PlaybackRequested ? known.AsCandidate() : known;
        var doc = await GetV2($"tracks/{id}?include=artists,albums.coverArt", null, session.Token, single: true);
        var track = new V2Document(doc).Song(doc.Get("data"));
        if (track == null || track.Id != id) throw new LocalFailure(404, "track_unavailable");
        Cache(key, track, 1, lifetime);
        return account.PlaybackRequested ? track.AsCandidate() : track;
    }

    private async Task<(string Remote, Playlist List)> PublicListV2(string id, bool album, CancellationToken token)
    {
        var lifetime = account.Lifetime;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var key = (lifetime, "v2/public", album, id);
        if (_v2Windows.Get<PublicList>(key) is { } known) return (known.Remote, known.List);
        // IDs obtained from search are opaque. An unseen public ID has already passed GUID/integer validation.
        string route = album ? $"albums/{id}?include=artists,coverArt" : $"playlists/{id}?include=coverArt";
        var doc = await GetV2(route, null, session.Token, single: true);
        var item = doc.Get("data");
        var index = new V2Document(doc);
        var list = album ? index.Album(item) : index.List(item);
        if (list == null || list.Id != id) throw new LocalFailure(404, album ? "unknown_album" : "unknown_playlist");
        var value = new PublicList(item.Text("id"), list);
        CacheV2(key, value, 1, lifetime);
        return (value.Remote, value.List);
    }

    private async Task<string> SearchIdV2(string term, CancellationToken lifetime, CancellationToken token)
    {
        // OpenAPI v2 first issues an opaque result ID. The term itself is never used as a path.
        var key = (lifetime, "v2/search-id", term);
        await _searchGate.WaitAsync(token);
        try
        {
            if (_v2Windows.Get<string>(key) is { } cached) return cached;
            string query = "searchResults?filter%5Bquery%5D=" + Uri.EscapeDataString(term);
            var doc = await GetV2(query, null, token);
            var result = doc.Get("data").Rows().FirstOrDefault(row => row.Text("type") == "searchResults");
            string id = result.Required("id", 2048);
            if (id is "." or "..") throw new LocalFailure(502, "invalid_provider_response");
            string escaped = Uri.EscapeDataString(id);
            CacheV2(key, escaped, 1, lifetime);
            return escaped;
        }
        finally { _searchGate.Release(); }
    }

    private async Task<object> SearchV2(string type, string term, int offset, int limit, CancellationToken token)
    {
        if (!account.SearchEnabled) throw new LocalFailure(403, "search_consent_required");
        var lifetime = account.Lifetime;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        token = session.Token;
        string category = type switch
        {
            "s" => "tracks", "al" => "albums", "p" => "playlists", _ => throw new LocalFailure(400, "invalid_type")
        };
        string id = await SearchIdV2(term, lifetime, token);
        string route = $"searchResults/{id}/relationships/{category}?include=";
        if (category == "tracks")
        {
            var tracks = await V2Tracks(route + "tracks.artists,tracks.albums.coverArt",
                category, offset, limit, token, search: true);
            return new { data = tracks };
        }

        bool album = category == "albums";
        route += album ? "albums.artists,albums.coverArt" : "playlists.coverArt";
        var lists = await V2Read<Playlist>(route, category, offset, limit, token, 0, true, (index, item) =>
        {
            var list = album ? index.Album(item) : index.List(item);
            if (list != null)
                CacheV2((lifetime, "v2/public", album, list.Id), new PublicList(item.Text("id"), list), 1, lifetime);
            return list;
        });
        return new { data = new Dictionary<string, object> { [category] = lists } };
    }
}
