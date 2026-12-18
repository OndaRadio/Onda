using System.Text.Json;

namespace RadioMixer.Services;

internal sealed record ArtistCatalog(ArtistCredit Artist, string Portrait, List<Track> Top, List<Mix> Releases)
{
    internal static bool Unavailable(Exception ex) =>
        ex is HttpRequestException or IOException or JsonException or HumanError or OperationCanceledException;

    // Tracks from older caches and from the game often carry only the artist's
    // display name. Prefer the actual track credits over a name search.
    private static async Task<ArtistCredit> Resolve(MixerApi api, ArtistCredit requested, Track? seed, CancellationToken ct)
    {
        if(requested.Id>0)return requested;
        if(seed is { Id: >0 })
        {
            try
            {
                var full=await api.TrackInfo(seed.Id,ct).ConfigureAwait(false);
                if(full?.Id==seed.Id && full.Artists().FirstOrDefault(c=>c.Id>0 && c.Matches(requested)) is {} credit)
                    return credit;
            }
            catch(Exception ex) when(Unavailable(ex) && !ct.IsCancellationRequested) { }
        }
        var result=await api.Call("/search/?a="+Uri.EscapeDataString(requested.Name)+"&limit=10",ct).ConfigureAwait(false);
        var data=result.Get("data").Or(result);
        var artists=data.Get("artists").Or(data);
        var matches=artists.Get("items").Or(artists).Items().Select(ArtistCredit.Parse)
            .Where(a=>a.Id>0 && a.Matches(requested)).DistinctBy(a=>a.Id).Take(2).ToList();
        return matches.Count==1 ? matches[0] : requested;
    }

    private static async Task<string> PortraitFor(MixerApi api,long id,CancellationToken ct)
    {
        try
        {
            var response=await api.Call($"/artist/?id={id}",ct).ConfigureAwait(false);
            var artist=response.Get("artist").Or(response.Get("data")).Or(response);
            return Format.AlbumSlug(artist.Str("picture",artist.Str("selectedAlbumCoverFallback")));
        }
        catch(Exception ex) when(Unavailable(ex) && !ct.IsCancellationRequested) { return ""; }
    }

    internal static async Task<ArtistCatalog> Load(MixerApi api, ArtistCredit requested, Track? seed, CancellationToken ct)
    {
        if(api.CanSearchArtists)
        {
            var artist=await Resolve(api,requested,seed,ct).ConfigureAwait(false);
            if(artist.Id>0)
            {
                // Use the compact catalog response. It includes the popular
                // tracks without asking the server to open every album.
                var picture=PortraitFor(api,artist.Id,ct);
                var catalog=api.Call($"/artist/?f={artist.Id}&skip_tracks=true",ct);
                await Task.WhenAll(picture,catalog).ConfigureAwait(false);
                var response=await catalog.ConfigureAwait(false);
                var data=response.Get("data").Or(response);
                var tracks=data.Get("tracks");
                var releases=data.Get("albums");
                var top=Track.Read(tracks.Get("items").Or(tracks)).DistinctBy(t=>t.Id).ToList();
                var albums=releases.Get("items").Or(releases).Items().Select(x=>Mix.Parse(x,ListKind.Album))
                    .Where(m=>long.TryParse(m.Id,out long id) && id>0).DistinctBy(m=>m.Id).ToList();
                if(top.Count>0 || albums.Count>0)
                    return new(artist,await picture.ConfigureAwait(false),top,albums);
            }
        }
        return new(requested,"",[],[]);
    }
}
