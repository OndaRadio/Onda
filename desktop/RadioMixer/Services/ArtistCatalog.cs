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
                var albums=DeduplicateReleases(releases.Get("items").Or(releases).Items());
                if(top.Count>0 || albums.Count>0)
                    return new(artist,await picture.ConfigureAwait(false),top,albums);
            }
        }
        return new(requested,"",[],[]);
    }

    private static readonly HashSet<string> EditionOnlyVersions = new(StringComparer.OrdinalIgnoreCase)
    {
        "explicit", "clean", "dolby atmos", "atmos",
        "sony 360 reality audio", "360 reality audio",
        "master", "mqa", "hi-res", "hires", "hi-res lossless", "lossless", "stereo"
    };

    internal static string NormalizeReleaseKeyText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new System.Text.StringBuilder(raw.Length);
        bool prevSpace = false;
        foreach (char c in raw.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && sb.Length > 0) { sb.Append(' '); prevSpace = true; }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(c));
                prevSpace = false;
            }
        }
        return sb.ToString();
    }

    private static int AlbumQualityRank(JsonElement row)
    {
        var tags = row.Get("mediaMetadata").Get("tags");
        if (tags.ValueKind == JsonValueKind.Array)
        {
            bool hasLossless = false;
            foreach (var t in tags.EnumerateArray())
            {
                string s = t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "") : "";
                if (s.Equals("HIRES_LOSSLESS", StringComparison.OrdinalIgnoreCase) ||
                    s.Equals("HI_RES_LOSSLESS", StringComparison.OrdinalIgnoreCase))
                    return 3;
                if (s.Equals("LOSSLESS", StringComparison.OrdinalIgnoreCase))
                    hasLossless = true;
            }
            if (hasLossless) return 2;
        }
        string aq = row.Str("audioQuality").ToUpperInvariant();
        return aq switch
        {
            "HI_RES_LOSSLESS" or "HIRES_LOSSLESS" or "HI_RES" => 3,
            "LOSSLESS" => 2,
            "HIGH" => 1,
            _ => 0
        };
    }

    internal static List<Mix> DeduplicateReleases(IEnumerable<JsonElement> rawItems)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Mix>();
        var slotByKey = new Dictionary<(string Title, string Version, string Type, string Year), int>();
        var rankByKey = new Dictionary<(string Title, string Version, string Type, string Year), (int Avail, int NotSpatial, int Explicit, int Tracks, int Quality, int Pop, long Id)>();

        foreach (var raw in rawItems)
        {
            var row = raw.Get("playlist").Or(raw.Get("item")).Or(raw);
            var mix = Mix.Parse(raw, ListKind.Album);
            if (!long.TryParse(mix.Id, out long id) || id <= 0 || !seenIds.Add(mix.Id))
                continue;

            string normTitle = NormalizeReleaseKeyText(mix.Title);
            if (normTitle.Length == 0)
            {
                result.Add(mix);
                continue;
            }

            string normVersion = NormalizeReleaseKeyText(row.Str("version"));
            if (EditionOnlyVersions.Contains(normVersion)) normVersion = "";
            string normType = row.Str("type").Trim().ToUpperInvariant();
            string rdate = row.Str("releaseDate").Trim();
            string year = rdate.Length >= 4 && char.IsAsciiDigit(rdate[0]) && char.IsAsciiDigit(rdate[1]) &&
                          char.IsAsciiDigit(rdate[2]) && char.IsAsciiDigit(rdate[3]) ? rdate[..4] : "";

            var key = (normTitle, normVersion, normType, year);
            var rank = (
                Avail: mix.Unavailable ? 0 : 1,
                NotSpatial: mix.SpatialOnly ? 0 : 1,
                Explicit: mix.Explicit ? 1 : 0,
                Tracks: Math.Max(0, mix.Total),
                Quality: AlbumQualityRank(row),
                Pop: row.Num("popularity", 0),
                Id: id);

            if (!slotByKey.TryGetValue(key, out int slot))
            {
                slotByKey[key] = result.Count;
                rankByKey[key] = rank;
                result.Add(mix);
            }
            else if (rank.CompareTo(rankByKey[key]) > 0)
            {
                rankByKey[key] = rank;
                result[slot] = mix;
            }
        }
        return result;
    }
}
