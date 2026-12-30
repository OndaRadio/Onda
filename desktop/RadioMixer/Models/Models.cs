using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RadioMixer.Models;

internal static class Format
{
    public static string Time(long ms)
    {
        ms = Math.Clamp(ms, 0, 7L * 24 * 3600000);
        return ms >= 3600000 ? $"{ms/3600000}:{ms/60000%60:00}:{ms/1000%60:00}" : $"{ms/60000}:{ms/1000%60:00}";
    }
    public static string Count(int n) => Loc.LibraryCount(n,playlists:false);
    public static string PlaylistCount(int n) => Loc.LibraryCount(n,playlists:true);
    public static string Quality(string? value) => value switch
    {
        "HI_RES_LOSSLESS" or "HI_RES" or "HIRES_LOSSLESS" => "Hi-Res",
        "LOSSLESS" => "Lossless",
        "HIGH" => Loc.T("HighQuality"),
        "LOW" => Loc.T("StandardQuality"),
        _ => ""
    };
    public static string AudioQuality(string? code,int rate,int bits,int bandwidth=0,bool estimated=false)
    {
        var codec=code?.Trim().ToUpperInvariant();
        var label=codec switch
        {
            "FLAC" or "DASH FLAC" or "BTS FLAC"=>"FLAC",
            "MP4A.40.2" or "AAC-LC" or "AAC LC" or "AAC"=>"AAC",
            "MP4A.40.5" or "MP4A.40.29" or "HE-AAC" or "HE-AACV2" or "HE-AAC V2"=>"HE-AAC",
            "MP3"=>"MP3",
            "OGG" or "OGA" or "VORBIS" or "OGG VORBIS"=>"Ogg Vorbis",
            "WAV" or "AIFF" or "M4A" or "WMA"=>codec,
            _=>Quality(codec)
        };
        List<string> parts=[];
        if(label.Length>0)parts.Add(label);
        // A lossy decoder can report its PCM output precision. That is not a source bit depth.
        bool sourceDepth=bits is >=8 and <=64 && label is "FLAC" or "Lossless" or "Hi-Res" or "AIFF" or "WAV";
        if(sourceDepth)parts.Add(bits+" bit");
        if(rate is >=8000 and <=768000)parts.Add((rate/1000d).ToString("0.###",Loc.Culture)+" kHz");
        if(!sourceDepth && bandwidth is >=1000 and <=30000000)
            parts.Add((estimated?"≈":"")+Math.Round(bandwidth/1000d).ToString(Loc.Culture)+" kb/s");
        return string.Join(" · ",parts);
    }
    private static readonly HashSet<string> SpotifyBrowserHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "spotify.com",
        "www.spotify.com",
        "open.spotify.com",
        "accounts.spotify.com"
    };
    private static readonly HashSet<string> SpotifyCoverHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "i.scdn.co",
        "mosaic.scdn.co",
        "image-cdn-ak.spotifycdn.com",
        "image-cdn-fa.spotifycdn.com",
        "wrapped-images.spotifycdn.com",
        "lineup-images.scdn.co",
        "seeded-session-images.scdn.co",
        "blend-playlist-covers.spotifycdn.com",
        "newjams-images.scdn.co",
        "dailymix-images.scdn.co",
        "thisis-images.spotifycdn.com",
        "pickasso.spotifycdn.com",
        "charts-images.scdn.co",
        "t.scdn.co"
    };
    public static string AlbumSlug(string? raw)
    {
        if (raw is null) return "";
        return Guid.TryParseExact(raw.Trim(), "D", out var guid) && guid != Guid.Empty ? guid.ToString("D") : "";
    }
    public static string SpotifyCoverUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var trimmed = url.Trim();
        if (trimmed.Length > 512 || trimmed.Contains("..", StringComparison.Ordinal) || trimmed.Contains('\\')) return "";
        for (int i = 0; i < trimmed.Length; i++)
            if (char.IsControl(trimmed[i])) return "";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return "";
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return "";
        if (!uri.IsDefaultPort) return "";
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return "";
        if (!SpotifyCoverHosts.Contains(uri.Host)) return "";
        string path = uri.AbsolutePath;
        if (path.Length < 2 || path.Contains("..", StringComparison.Ordinal) ||
            !Regex.IsMatch(path, @"^/[A-Za-z0-9/_\-\.]{1,384}\z", RegexOptions.CultureInvariant))
            return "";
        return $"https://{uri.Host.ToLowerInvariant()}{path}";
    }
    public static bool IsSpotifyBase62Id(string? raw) =>
        raw is { Length: 22 } && Regex.IsMatch(raw, @"^[0-9A-Za-z]{22}\z", RegexOptions.CultureInvariant);
    public static Uri? SpotifyWebUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var trimmed = url.Trim();
        if (trimmed.Length > 1024 || trimmed.Contains("..", StringComparison.Ordinal)) return null;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '"' or '\'' or '<' or '>' or '`' or '|' or ';' or '^' or '$')
                return null;
        }
        if (trimmed.Contains("%0a", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("%0d", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("%00", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return null;
        if (!uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return null;
        if (!SpotifyBrowserHosts.Contains(uri.Host)) return null;
        if (!string.IsNullOrEmpty(uri.Query) && !Regex.IsMatch(uri.Query, @"^\?[A-Za-z0-9\-_=&%+\./]{1,512}\z", RegexOptions.CultureInvariant))
            return null;
        return uri;
    }
    public static Uri? SpotifyPairUrl(string? url)
    {
        var uri = SpotifyWebUrl(url);
        if (uri == null) return null;
        if (string.Equals(uri.Host, "open.spotify.com", StringComparison.OrdinalIgnoreCase)) return null;
        string path = uri.AbsolutePath;
        if (!string.Equals(path, "/pair", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("/pair/", StringComparison.OrdinalIgnoreCase))
            return null;
        return uri;
    }
    public static Uri? SpotifyBrowserUri(string? url) => SpotifyWebUrl(url);
    public static string AppleMusicCoverUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var trimmed = url.Trim()
            .Replace("{w}", "640", StringComparison.Ordinal)
            .Replace("{h}", "640", StringComparison.Ordinal)
            .Replace("{f}", "jpg", StringComparison.Ordinal);
        if (trimmed.Length > 768 || trimmed.Contains("..", StringComparison.Ordinal) || trimmed.Contains('\\')) return "";
        for (int i = 0; i < trimmed.Length; i++)
            if (char.IsControl(trimmed[i])) return "";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return "";
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return "";
        if (!uri.IsDefaultPort) return "";
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return "";
        if (!Regex.IsMatch(uri.Host, @"^is[1-5]-ssl\.mzstatic\.com\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return "";
        string path = uri.AbsolutePath;
        if (!path.StartsWith("/image/thumb/", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal) ||
            !Regex.IsMatch(path, @"^/[A-Za-z0-9/_\-\.]{1,384}\z", RegexOptions.CultureInvariant))
            return "";
        string query = path.StartsWith("/image/thumb/gen/", StringComparison.Ordinal) ? uri.Query : "";
        if (!string.IsNullOrEmpty(query) && !Regex.IsMatch(query, @"^\?[A-Za-z0-9\-_=&%+\./]{1,512}\z", RegexOptions.CultureInvariant))
            query = "";
        return $"https://{uri.Host.ToLowerInvariant()}{path}{query}";
    }
    public static bool IsAppleMusicStorefront(string? raw) =>
        raw is { Length: 2 } && char.IsAsciiLetter(raw[0]) && char.IsAsciiLetter(raw[1]);
    public static bool IsAppleMusicPlaylistId(string? raw) =>
        raw is { Length: >= 6 and <= 96 } &&
        Regex.IsMatch(raw, @"^pl\.[A-Za-z0-9._-]{3,90}\z", RegexOptions.CultureInvariant);
    public static bool IsAppleMusicPrivateLibraryUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var s = input.Trim();
        if (s.Length > 1024 || !Uri.TryCreate(s, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort) return false;
        if (!string.Equals(uri.Host, "music.apple.com", StringComparison.OrdinalIgnoreCase)) return false;
        return Regex.IsMatch(uri.AbsolutePath, @"^/(?:[A-Za-z]{2}/)?library/playlist/p\.[A-Za-z0-9._-]{4,96}/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
    public static bool TryParseAppleMusicPlaylistUrl(string? input, out string storefront, out string playlistId, out string canonicalUrl)
    {
        storefront = "";
        playlistId = "";
        canonicalUrl = "";
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = input.Trim();
        if (trimmed.Length > 1024 || trimmed.Contains("..", StringComparison.Ordinal)) return false;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '"' or '\'' or '<' or '>' or '`' or '|' or ';' or '^' or '$')
                return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort) return false;
        if (uri.HostNameType != UriHostNameType.Dns || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (!string.Equals(uri.Host, "music.apple.com", StringComparison.OrdinalIgnoreCase)) return false;
        var m = Regex.Match(uri.AbsolutePath, @"^/(?:([A-Za-z]{2})/)?playlist/(?:[^/]+/)?(pl\.[A-Za-z0-9._-]{3,90})/?\z", RegexOptions.CultureInvariant);
        if (!m.Success) return false;
        string sf = m.Groups[1].Success ? m.Groups[1].Value.ToLowerInvariant() : "us";
        string pid = m.Groups[2].Value;
        if (!IsAppleMusicStorefront(sf) || !IsAppleMusicPlaylistId(pid)) return false;
        storefront = sf;
        playlistId = pid;
        canonicalUrl = $"https://music.apple.com/{sf}/playlist/{pid}";
        return true;
    }
    public static Uri? AppleMusicWebUrl(string? url) =>
        TryParseAppleMusicPlaylistUrl(url, out _, out _, out string canonical) ? new Uri(canonical) : null;
    public static bool IsCoverKey(string? raw) => AlbumSlug(raw).Length > 0 || SpotifyCoverUrl(raw).Length > 0 || AppleMusicCoverUrl(raw).Length > 0;
    public static string CoverKey(string? raw) => AlbumSlug(raw) is { Length: > 0 } slug ? slug :
        SpotifyCoverUrl(raw) is { Length: > 0 } sp ? sp : AppleMusicCoverUrl(raw);
    public static string ParseSpotifyPlaylistId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var s = input.Trim();
        var uriMatch = Regex.Match(s, @"^spotify:(?:user:[^:\r\n\0]+:)?playlist:([0-9A-Za-z]{22})\z", RegexOptions.CultureInvariant);
        if (uriMatch.Success) return uriMatch.Groups[1].Value;
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) &&
            (string.Equals(uri.Host, "open.spotify.com", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Host, "play.spotify.com", StringComparison.OrdinalIgnoreCase)))
        {
            var pathMatch = Regex.Match(uri.AbsolutePath, @"^/(?:intl-[A-Za-z0-9_-]+/)?(?:user/[^/]+/)?playlist/([0-9A-Za-z]{22})/?\z", RegexOptions.CultureInvariant);
            if (pathMatch.Success) return pathMatch.Groups[1].Value;
        }
        return "";
    }
    public static string ParseSpotifyTrackId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var s = input.Trim();
        var uriMatch = Regex.Match(s, @"^spotify:track:([0-9A-Za-z]{22})\z", RegexOptions.CultureInvariant);
        if (uriMatch.Success) return uriMatch.Groups[1].Value;
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) &&
            (string.Equals(uri.Host, "open.spotify.com", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Host, "play.spotify.com", StringComparison.OrdinalIgnoreCase)))
        {
            var pathMatch = Regex.Match(uri.AbsolutePath, @"^/(?:intl-[A-Za-z0-9_-]+/)?track/([0-9A-Za-z]{22})/?\z", RegexOptions.CultureInvariant);
            if (pathMatch.Success) return pathMatch.Groups[1].Value;
        }
        return "";
    }
    public static string NormalizeIsrc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        Span<char> buf = stackalloc char[24];
        int len = 0;
        foreach (char c in raw)
        {
            if (c is '-' or ' ' or '\t' or '\r' or '\n') continue;
            if (!char.IsAsciiLetterOrDigit(c) || len >= buf.Length) return "";
            buf[len++] = char.ToUpperInvariant(c);
        }
        return len is >= 10 and <= 16 ? new string(buf[..len]) : "";
    }
    public static bool MixerId(string? id) => id != null && Regex.IsMatch(id, @"^rm_[A-Za-z0-9_-]{1,60}\z", RegexOptions.CultureInvariant);
    public static bool ValidId(string? id,bool personal) => personal ? id=="favorites" || Guid.TryParseExact(id,"D",out _) : MixerId(id);
    public static string Capitalize(string s) => Loc.Culture.TextInfo.ToTitleCase(s.Replace('\t',' ').Trim());
    public static string SafeTitle(string value, int length) => new(value.Trim().Where(c=>!char.IsControl(c)).Take(length).ToArray());
}

internal static class Element
{
    public static JsonElement Get(this JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var node) ? node : default;
    public static JsonElement Or(this JsonElement root, JsonElement other) =>
        root.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? other : root;
    public static string Str(this JsonElement root, string key, string fallback = "") =>
        root.Get(key) is {ValueKind: JsonValueKind.String or JsonValueKind.Number} node && !string.IsNullOrWhiteSpace(node.ToString()) ? node.ToString() : fallback;
    public static int Num(this JsonElement root, string key, int fallback = 0) =>
        int.TryParse(root.Str(key), out var number) ? number : fallback;
    public static long Long(this JsonElement root, string key, long fallback = 0) =>
        long.TryParse(root.Str(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;
    public static bool Yes(this JsonElement root, string key) => root.Get(key).ValueKind == JsonValueKind.True;
    public static IEnumerable<JsonElement> Items(this JsonElement node) =>
        node.ValueKind == JsonValueKind.Array ? node.EnumerateArray() : Enumerable.Empty<JsonElement>();
}

internal sealed record SearchPage<T>(List<T> Items,int NextOffset,bool HasMore,int Total);
internal sealed record SearchArtist(ArtistCredit Credit,string Portrait,int Popularity=0);
internal sealed record ArtistCredit(long Id,string Name)
{
    internal static ArtistCredit Parse(JsonElement entry)
    {
        var artist=entry.Get("artist").Or(entry.Get("item")).Or(entry);
        return new(long.TryParse(artist.Str("id"),out long id) && id>0?id:0,
            Format.SafeTitle(artist.Str("name"),320));
    }

    internal bool Matches(ArtistCredit other) => Id>0 && other.Id>0 ? Id==other.Id :
        Name.Equals(other.Name,StringComparison.OrdinalIgnoreCase);
}

internal sealed record Track(long Id, string Title, string Artist, string Album = "", string Cover = "", int Seconds = 0, string Quality = "", long AlbumId = 0)
{
    // Keep individual credits where available. Older library snapshots only
    // have a display string, so those names are resolved on demand.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ArtistCredit[]? Credits {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(PlaylistDate.Converter))]
    public DateTimeOffset? AddedAt {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int ReleaseYear {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Explicit {get;init;}
    // Market flags are valid only for the current catalog response. Never persist
    // account restrictions or ranking signals in playlists or saved queues.
    [JsonIgnore] public bool Unavailable {get;init;}
    [JsonIgnore] public bool StreamConfirmed {get;init;}
    [JsonIgnore] public int Popularity {get;init;}
    [JsonIgnore] public int Bpm {get;init;}
    [JsonIgnore] public string Version {get;init;}="";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool SpatialOnly {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasAudioModes {get;init;}
    private readonly string? _isrc;
    private readonly string _normalizedIsrc="";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Isrc
    {
        get=>_isrc;
        init
        {
            _isrc=value;
            _normalizedIsrc=string.IsNullOrWhiteSpace(value)?"":Format.NormalizeIsrc(value);
        }
    }
    [JsonIgnore] internal string NormalizedIsrc=>_normalizedIsrc;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SpotifyUri {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ExternalCover {get;init;}
    // Paths belong exclusively to the device's music index. A playlist or
    // saved play queue can never supply a filename to the desktop decoder.
    [JsonIgnore] public string? LocalPath { get; init; }
    [JsonIgnore] public bool IsLocal => !string.IsNullOrEmpty(LocalPath);
    internal static bool IsLocalId(long id) => id is < 0 and not long.MinValue && (id & 1) == 0;
    [JsonIgnore] public bool IsResolved => Id > 0;
    internal (long Id,bool SpatialOnly,bool Unavailable) Edition=>(Id,SpatialOnly,Unavailable);
    internal (long Id,DateTimeOffset? AddedAt,int Seconds,string Quality,bool SpatialOnly,bool Unavailable) DisplayKey=>
        (Id,AddedAt,Seconds,Quality,SpatialOnly,Unavailable);
    internal IEnumerable<ArtistCredit> Artists()
    {
        if(Credits is { Length: >0 and <=8 } credits && credits.All(a=>a is { Name.Length: >0 }) &&
           string.Join(", ",credits.Select(a=>a.Name))==Artist) return credits;
        return Artist.Split(", ",StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Take(8).Select(name=>new ArtistCredit(0,name));
    }
    [JsonIgnore] public string Length => Seconds > 0 ? Format.Time(Seconds * 1000L) : "—";
    [JsonIgnore] public string Detail => string.Join("  ·  ", new[]{Album, Format.Quality(Quality),Seconds>0 ? Length:""}.Where(s=>s.Length>0));
    public bool Matches(string query) => Matches(query,Loc.Culture);
    internal bool Matches(string query,CultureInfo culture)
    {
        if(string.IsNullOrEmpty(query))return true;
        var compare=culture.CompareInfo;
        const CompareOptions options=CompareOptions.IgnoreCase|CompareOptions.IgnoreNonSpace;
        ReadOnlySpan<char> span=query.AsSpan();
        ReadOnlySpan<char> title=Title.AsSpan();
        ReadOnlySpan<char> artist=Artist.AsSpan();
        ReadOnlySpan<char> album=Album.AsSpan();
        int i=0;
        while(i<span.Length)
        {
            while(i<span.Length && span[i]==' ')i++;
            if(i>=span.Length)break;
            int start=i;
            while(i<span.Length && span[i]!=' ')i++;
            var term=span[start..i];
            if(compare.IndexOf(title,term,options)<0 &&
               compare.IndexOf(artist,term,options)<0 &&
               compare.IndexOf(album,term,options)<0)
                return false;
        }
        return true;
    }
    private static int DurationSeconds(JsonElement track)
    {
        int seconds=track.Num("duration");
        if(seconds<=0)seconds=track.Num("seconds");
        if(seconds>0)return Math.Min(seconds,86400);
        if(track.Str("duration") is {Length: >1 and <=64} duration && duration[0]=='P')
        {
            try { return (int)Math.Clamp(System.Xml.XmlConvert.ToTimeSpan(duration).TotalSeconds,0,86400); }
            catch(Exception e) when(e is FormatException or OverflowException) { }
        }
        return Math.Clamp(track.Num("durationMs")/1000,0,86400);
    }
    private static int? CatalogYear(JsonElement entry)
    {
        var date=entry.Get("releaseDate");
        if(date.ValueKind==JsonValueKind.String && date.TryGetDateTimeOffset(out var stamp) && stamp.Year>=1000)
            return stamp.Year;
        var year=entry.Str("releaseYear",entry.Str("releaseDate"));
        return year.Length==4 && int.TryParse(year,NumberStyles.None,CultureInfo.InvariantCulture,out var n) && n>=1000 ? n : null;
    }
    public static Track? Parse(JsonElement t)
    {
        var added=PlaylistDate.Read(t);
        t = t.Get("item").Or(t.Get("track")).Or(t);
        if (!long.TryParse(t.Str("id",t.Str("trackId")), out var id) || id < 1) return null;
        var a = t.Get("album");
        var artists=t.Get("artists").Items().Select(ArtistCredit.Parse).Where(x=>x.Name.Length>0)
            .DistinctBy(x=>x.Name).Take(8).ToArray();
        if(artists.Length==0 && ArtistCredit.Parse(t.Get("artist")) is {Name.Length:>0} credit)artists=[credit];
        string artist=artists.Length>0 ? string.Join(", ",artists.Select(a=>a.Name)) : t.Str("artist",t.Str("artistName"));
        return new Track(id, Format.SafeTitle(t.Str("title",Loc.F("FallbackTrackName",id)), 300), Format.SafeTitle(artist, 320),
            Format.SafeTitle(a.Str("title",t.Str("albumTitle", t.Str("album"))), 300),
            Format.AlbumSlug(a.Str("cover",t.Str("cover",t.Str("coverSlug")))),
            DurationSeconds(t), t.Str("audioQuality",t.Str("quality")),
            long.TryParse(a.Str("id",t.Str("albumId")),out var albumId)?albumId:0)
            { Credits=artists.Length>0 ? artists : null, AddedAt=added,
              ReleaseYear=CatalogYear(t)??CatalogYear(a)??0, Explicit=t.Yes("explicit"),
              Popularity=Math.Clamp(t.Num("popularity"),0,100),
              Bpm=t.Num("bpm") is >=40 and <=240 ? t.Num("bpm") : 0,
              Version=Format.SafeTitle(t.Str("version"),120),
              Unavailable=RadioMixer.Services.CatalogAvailability.IsUnavailable(t),
              StreamConfirmed=t.Yes("allowStreaming") && t.Yes("streamReady"),
              HasAudioModes=t.Get("audioModes") is {ValueKind:JsonValueKind.Array} modes && modes.GetArrayLength()>0,
              SpatialOnly=RadioMixer.Services.CatalogAvailability.IsSpatialOnly(t),
              Isrc=t.Str("isrc") is {Length:>0} rawIsrc ? (Format.NormalizeIsrc(rawIsrc) is {Length:>0} normIsrc ? normIsrc : rawIsrc.Trim().ToUpperInvariant()) : null };
    }
    public object Payload() => IsLocal ? throw new InvalidOperationException(Loc.T("LocalOnDevice")) :
        new { id=Id,title=Title,artist=new{name=Artist},album=new {id = AlbumId, title = Album,cover=Cover},duration=Seconds,audioQuality=Quality };
    public static List<Track> Read(JsonElement list) => list.Items().Select(Parse).OfType<Track>().ToList();
}

internal enum ListKind { Mixer, Album, PublicPlaylist, Personal, Favorites, History, Queue, Local, Radio, SpotifyFavorites, SpotifyPlaylist, AppleMusicPlaylist }
internal sealed record Mix(string Id, string Title, string Cover, int Total, List<Track> Tracks, ListKind Kind = ListKind.Mixer, string Description = "", string[]? Covers = null)
{
    // The existing mirror lookup stores this name. Only translate its display label.
    internal const string FavoritesMirrorTitle = "Preferiti TIDAL";
    public bool? Owned {get;init;}
    public string Revision {get;init;}="";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long DurationSeconds {get;init;}
    [JsonIgnore] public string Curator {get;init;}="";
    [JsonIgnore] public bool IsEditorial {get;init;}
    [JsonIgnore] public bool PublicPlaylist {get;init;}
    [JsonIgnore] public ArtistCredit? AlbumArtist {get;init;}
    [JsonIgnore] public bool Unavailable {get;init;}
    [JsonIgnore] public bool SpatialOnly {get;init;}
    [JsonIgnore] public bool Explicit {get;init;}
    [JsonIgnore] public int Popularity {get;init;}
    [JsonIgnore] public int ProviderTotal {get;init;}

    public static Mix Parse(JsonElement json, ListKind kind = ListKind.Mixer)
    {
        var row = json.Get("playlist").Or(json.Get("item")).Or(json);
        var tracks = Track.Read(row.Get("tracks").Or(row.Get("items")));
        var id = row.Str("uuid",row.Str("id"));
        string[] covers = row.Get("images").Items().Select(x=>Format.AlbumSlug(x.ToString())).Where(s=>s.Length>0).Take(4).ToArray();
        var cover = Format.AlbumSlug(row.Str("cover", row.Str("squareImage",row.Str("image"))));
        ArtistCredit? albumArtist=null;
        if(kind==ListKind.Album)
        {
            var credits=row.Get("artists").Items().ToArray();
            var main=credits.FirstOrDefault(x=>x.Str("type")=="MAIN").Or(credits.FirstOrDefault());
            var artist=ArtistCredit.Parse(row.Get("artist").Or(main));
            if(artist.Name.Length>0)albumArtist=artist;
        }
        bool editorial=row.Str("type")=="EDITORIAL";
        var creator=row.Get("creator");
        var author=creator.Str("name",creator.Str("displayName",creator.Str("nickname",row.Str("creatorName"))));
        if(kind==ListKind.PublicPlaylist && (editorial || author.StartsWith("TIDAL",StringComparison.OrdinalIgnoreCase)))
        {
            editorial=true;
            if(string.IsNullOrWhiteSpace(author) || author.StartsWith("TIDAL",StringComparison.OrdinalIgnoreCase))
                author="ONDA";
        }
        int rawCount = row.Num("trackCount",row.Num("numberOfTracks",row.Num("totalNumberOfItems")));
        long rawDuration = ParseCollectionDurationSeconds(row);
        return new Mix(id, Format.SafeTitle(row.Str("name",row.Str("title",id)), 130),
            cover.Length>0 ? cover : covers.FirstOrDefault() ?? tracks.FirstOrDefault()?.Cover ?? "",
            Math.Max(tracks.Count,rawCount),
            tracks,kind,Format.SafeTitle(row.Str("description",row.Get("artist").Str("name")), 220), covers)
        {
            Curator=Format.SafeTitle(author,120),
            IsEditorial=editorial,
            PublicPlaylist=row.Yes("publicPlaylist"),
            Owned=row.Get("owned").ValueKind is JsonValueKind.True or JsonValueKind.False ? row.Yes("owned") : null,
            Revision=Format.SafeTitle(row.Str("revision",row.Str("lastUpdated")),80),
            DurationSeconds=rawDuration,
            AlbumArtist=albumArtist,
            Explicit=kind==ListKind.Album && row.Yes("explicit"),
            Popularity=Math.Clamp(row.Num("popularity"),0,100),
            Unavailable=kind==ListKind.Album && RadioMixer.Services.CatalogAvailability.IsUnavailable(row),
            SpatialOnly=kind is ListKind.Album or ListKind.PublicPlaylist &&
                RadioMixer.Services.CatalogAvailability.IsSpatialOnly(row),
            ProviderTotal=rawCount
        };
    }

    private static long ParseCollectionDurationSeconds(JsonElement row)
    {
        long seconds = row.Long("duration");
        if (seconds <= 0) seconds = row.Long("totalDuration");
        if (seconds <= 0) seconds = row.Long("durationSeconds");
        if (seconds > 0) return Math.Min(seconds, 86_400_000L);
        if (row.Str("duration") is { Length: > 1 and <= 64 } iso && iso[0] == 'P')
        {
            try { return (long)Math.Clamp(System.Xml.XmlConvert.ToTimeSpan(iso).TotalSeconds, 0, 86_400_000d); }
            catch (Exception e) when (e is FormatException or OverflowException) { }
        }
        return 0;
    }
}
internal sealed record Station(string Id, bool Shuffle);
// Il ruolo viene riletto dal sito a ogni accesso. Non entra nel profilo persistente.
internal sealed record UserInfo(string Id, string Name, string Email, [property:JsonIgnore] bool IsOwner=false);
internal sealed record UserSession(string Token, UserInfo User, string Endpoint)
{
    public override string ToString() => nameof(UserSession);
}
internal sealed record Grant(string Token, DateTimeOffset RenewAfter, string Origin)
{
    public override string ToString() => nameof(Grant);
}
internal sealed record PlayState
{
    public bool DeviceOnly {get;init;}
    public bool ShuffleSupported {get;init;}
    public bool Shuffle {get;init;}
    public int V {get;init;}
    public bool Ok {get;init;}
    public string Error {get;init;} = "";
    public string Station {get;init;} = "";
    public string StationId {get;init;} = "";
    public bool Tuned {get;init;}
    public bool Paused {get;init;}
    public bool Buffering {get;init;}
    public bool ManualQueue {get;init;}
    public int Volume {get;init;} = 100;
    public long Id {get;init;}
    public string Title {get;init;} = "";
    public string Artist {get;init;} = "";
    public string Cover {get;init;} = "";
    public long PositionMs {get;init;}
    public long DurationMs {get;init;}
    public long PendingId {get;init;}
    public long FailedId {get;init;}
    public string Quality {get;init;} = "";
    public string Codec {get;init;} = "";
    public int Bandwidth {get;init;}
    public int SampleRate {get;init;}
    public int BitDepth {get;init;}
    public int QueueIndex {get;init;} = -1;
    public int QueueCount {get;init;}
    public bool Authorized {get;init;}
    public bool RequiresAuth {get;init;}
}
internal sealed record JobProgress(string JobId, string Status, string PlaylistId, int Processed, int Matched, int Total, int Failed);
internal enum ProfileMode { Community, Personal }
internal enum Page { Home, Library, Stations, Search, Playlist, Queue, History, Settings, Favorites, Artist, LocalFiles }
internal class HumanError(string message): Exception(message);

// Only locally recognized statuses reach the user. Never surface the upstream
// body, a signed URL, the account, or an arbitrary description from the network.
internal sealed record TidalAudioIssue(string Code, string TitleKey, string ExplanationKey, bool Temporary=false)
{
    internal string Title=>Loc.T(TitleKey);
    internal string Explanation=>Loc.T(ExplanationKey);

    internal static TidalAudioIssue From(string code) => code switch
    {
        "personal_higher_tier" => new("FULL_REQUIRES_HIGHER_ACCESS_TIER",
            "AppPlaybackLimited",
            "AppPlaybackLevelInfo"),
        "personal_client_restricted" => new("CLIENT_NOT_ENTITLED",
            "TidalTrackNotEnabled",
            "TidalTrackNotEnabledHint"),
        "personal_prerequisite" => new("PREREQUISITE_MISSING",
            "PlaybackRequirementMissing",
            "UnknownPlaybackRequirement"),
        "personal_subscription" => new("FULL_REQUIRES_SUBSCRIPTION",
            "TidalSubscriptionRequired",
            "CheckSubscriptionProfile"),
        "personal_purchase" or "personal_purchase_required" => new(
            code=="personal_purchase"?"FULL_REQUIRES_PURCHASE":"PURCHASE_REQUIRED",
            "TrackPurchaseRequired",
            "SeparatePurchaseInfo"),
        "personal_forbidden" => new("UNAUTHORIZED","TidalTrackAccessDenied",
            "CheckProfilePermissions"),
        "personal_preview_only" => new("PREVIEW","TidalPreviewOnly",
            "NoPreviewPlayback"),
        "personal_protected" => new("PROTECTED_CONTENT","ProtectedPlayerRequired",
            "ProtectedFormatUnsupported"),
        "personal_country" => new("GEO_RESTRICTED","TrackCountryRestriction",
            "CatalogRegionInfo"),
        "personal_already_playing" => new("CONCURRENT_PLAYBACK","PlaybackOnAnotherDevice",
            "StopOtherDevice",true),
        "playback_consent_required" or "library_only" => new("PLAYBACK_CONSENT_REQUIRED","AllowProfilePlayback",
            "ConfirmPlaybackPermissions"),
        "unsupported_stream" => new("UNSUPPORTED_STREAM","UnsupportedRadioFormat",
            "CheckAudioQuality"),
        "local_grant_expired" => new("LOCAL_GRANT_EXPIRED","LocalAudioLinkExpired",
            "LocalAudioRenewalFailed",true),
        "invalid_local_manifest" => new("INVALID_MANIFEST","IncompleteAudioResponse",
            "MissingPlaybackData"),
        "decoder_open" or "decoder_failed" => new(code=="decoder_open"?"DECODER_OPEN_FAILED":"DECODER_FAILED",
            "PlayerCannotStart",
            "PlayerReadFailureHint",true),
        "busy" or "rate_limited" => new("RATE_LIMITED","AudioRequestsLimited",
            "RetryShortly",true),
        "personal_unavailable" or "service_unavailable" => new("SERVICE_UNAVAILABLE","TidalUnavailable",
            "PlaylistsRemainAvailable",true),
        "track_mismatch" => new("TRACK_MISMATCH","TidalTrackMismatch",
            "PlaybackStoppedOnMismatch"),
        _ => new("PLAYBACK_UNAVAILABLE","FullTrackUnavailable",
            "LibraryRemainsAvailable")
    };
}
internal sealed class PersonalAudioFailure(TidalAudioIssue issue): HumanError(issue.Title)
{
    internal TidalAudioIssue Issue { get; }=issue;
}
internal static class Friendly
{
    public static string Error(Exception e) => e switch {
        HumanError he => he.Message,
        HttpRequestException {StatusCode: System.Net.HttpStatusCode.Unauthorized} => Loc.T("SessionExpiredSignInAgain"),
        HttpRequestException {StatusCode: System.Net.HttpStatusCode.Forbidden} => Loc.T("ProfileAccessDenied"),
        HttpRequestException {StatusCode: System.Net.HttpStatusCode.NotFound} => Loc.T("ContentUnavailable"),
        HttpRequestException {StatusCode: System.Net.HttpStatusCode.TooManyRequests} => Loc.T("RequestsLimited"),
        HttpRequestException => Loc.T("ServiceNotResponding"),
        OperationCanceledException => Loc.T("OperationInterrupted"),
        UnauthorizedAccessException => Loc.T("FolderAccessDenied"),
        IOException => Loc.T("RadioFileAccessError"),
        JsonException => Loc.T("InvalidDataFormat"),
        _ => Loc.T("OperationFailed")
    };
}

internal sealed record SpotifyPairStart(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    string VerificationUriComplete,
    int ExpiresInSeconds,
    int IntervalSeconds)
{
    public override string ToString() => nameof(SpotifyPairStart);
}

internal sealed record SpotifyProfile(
    string Username,
    string DisplayName,
    string Uri,
    string AvatarUrl = "");

internal sealed record SpotifyTrackInfo(
    string Uri,
    string Id,
    string Title,
    string Artist,
    string Album = "",
    int DurationMs = 0,
    string? Isrc = null,
    string CoverUrl = "",
    bool Explicit = false,
    DateTimeOffset? AddedAt = null,
    string? ItemId = null,
    string[]? Artists = null)
{
    [JsonIgnore] public int Seconds => DurationMs > 0 ? (int)Math.Clamp((DurationMs + 500L) / 1000L, 1, 86400) : 0;
}

internal sealed record SpotifyPlaylistInfo(
    string Id,
    string Uri,
    string Name,
    int Length,
    string OwnerUsername = "",
    bool CanView = true,
    bool CanEditItems = false,
    string CoverUrl = "",
    string Revision = "",
    string Description = "");

internal sealed record SpotifyMatchEntry(
    string SpotifyUri,
    long TidalTrackId,
    string? Isrc,
    Track Track,
    DateTimeOffset MatchedUtc);

internal sealed record SpotifyStoredSession(
    string RefreshToken,
    string DeviceId,
    string? Username = null,
    string? DisplayName = null,
    string? AvatarUrl = null,
    string? ClientToken = null,
    DateTimeOffset? ClientTokenExpiresUtc = null)
{
    public override string ToString() => nameof(SpotifyStoredSession);
}

internal sealed class SpotifyLibraryCache
{
    public int Version {get;set;} = 1;
    public int MatcherVersion {get;set;}
    public string Username {get;set;} = "";
    public DateTimeOffset SavedUtc {get;set;}
    public SpotifyProfile? Profile {get;set;}
    public bool LikedComplete {get;set;}
    public string LikedSyncToken {get;set;} = "";
    public List<SpotifyTrackInfo> LikedTracks {get;set;} = [];
    public List<string> LikedUris {get;set;} = [];
    public List<SpotifyPlaylistInfo> Playlists {get;set;} = [];
    public Dictionary<string, List<SpotifyTrackInfo>> PlaylistTracks {get;set;} = new(StringComparer.Ordinal);
    public Dictionary<string, string> PlaylistRevisions {get;set;} = new(StringComparer.Ordinal);
    public Dictionary<string, SpotifyMatchEntry> SpotifyToTidal {get;set;} = new(StringComparer.Ordinal);
    public Dictionary<long, string> TidalToSpotifyUri {get;set;} = [];
    public Dictionary<long, SpotifyTrackInfo> TidalToSpotifyTrack {get;set;} = [];
    public Dictionary<string, SpotifyMatchEntry> IsrcToTidal {get;set;} = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SpotifyTrackInfo> IsrcToSpotify {get;set;} = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DateTimeOffset> TidalMisses {get;set;} = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> SpotifyMisses {get;set;} = new(StringComparer.Ordinal);
}

internal class SpotifyAuthException(string message, bool requiresReauth = false) : HumanError(message)
{
    public bool RequiresReauth {get;} = requiresReauth;
}

internal sealed class SpotifyTrackNotFoundException(string message) : HumanError(message);

internal sealed class SpotifyWriteException(string message, int statusCode = 0) : HumanError(message)
{
    public int StatusCode {get;} = statusCode;
}

internal sealed record AppleMusicTrackInfo(
    string Id,
    string Title,
    string Artist,
    string Album = "",
    int DurationMs = 0,
    string? Isrc = null,
    string CoverUrl = "",
    bool Explicit = false)
{
    [JsonIgnore] public int Seconds => DurationMs > 0 ? (int)Math.Clamp((DurationMs + 500L) / 1000L, 1, 86400) : 0;
}

internal sealed record AppleMusicPlaylistInfo(
    string Storefront,
    string Id,
    string Url,
    string Name,
    string CuratorName = "",
    string Description = "",
    string CoverUrl = "",
    string LastModified = "",
    int TrackCount = 0);

internal sealed record RemotePlaylistFolder(
    string Id,
    string Name,
    IReadOnlyList<string> PlaylistIds);
