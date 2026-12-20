using System.Text;
using System.Text.Json;

namespace RadioMixer.Services;

internal sealed record ArtistTracksBatch(List<Track> Added, List<Track> RawObserved, bool HasMore);

internal sealed class ArtistCatalog
{
    internal const int TopTracksPageSize = MixerApi.ArtistTopTracksPageSize;
    internal const int InitialTargetTracks = 60;
    private const int ScrollSupplementTarget = 40;
    private const int MaxArtistTrackOffset = 2000;
    private const int MaxSupplementSearchOffset = 250;
    private const int MaxFallbackAlbums = 20;
    private const int AlbumsPerSupplementBatch = 4;
    private const int AlbumFetchConcurrency = 3;
    private const int LegacyTopTracksCap = 15;

    private readonly ArtistTrackAccumulator _accumulator;
    private readonly List<long> _fallbackAlbumIds;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private List<Track> _top;
    private bool _serverHasMore;
    private int _serverNextOffset;
    private bool _allowSupplement;
    private bool _searchHasMore;
    private int _searchOffset;
    private int _fallbackAlbumCursor;

    public ArtistCredit Artist { get; }
    public string Portrait { get; }
    public IReadOnlyList<Track> Top => Volatile.Read(ref _top);
    public List<Track> InitialObserved { get; }
    public List<Mix> Releases { get; }
    public bool HasMoreTracks { get; private set; }
    public int KnownTotalTracks { get; private set; }

    private ArtistCatalog(
        ArtistCredit artist,
        string portrait,
        List<Track> top,
        List<Track> initialObserved,
        List<Mix> releases,
        ArtistTrackAccumulator accumulator,
        List<long> fallbackAlbumIds,
        bool serverHasMore,
        int serverNextOffset,
        int knownTotalTracks,
        bool allowSupplement,
        bool searchHasMore,
        int searchOffset,
        int fallbackAlbumCursor)
    {
        Artist = artist;
        Portrait = portrait;
        _top = top;
        InitialObserved = initialObserved;
        Releases = releases;
        _accumulator = accumulator;
        _fallbackAlbumIds = fallbackAlbumIds;
        _serverHasMore = serverHasMore;
        _serverNextOffset = serverNextOffset;
        KnownTotalTracks = knownTotalTracks;
        _allowSupplement = allowSupplement;
        _searchHasMore = searchHasMore;
        _searchOffset = searchOffset;
        _fallbackAlbumCursor = fallbackAlbumCursor;
        HasMoreTracks = ComputeHasMore();
    }

    internal static bool Unavailable(Exception ex) =>
        ex is HttpRequestException or IOException or JsonException or HumanError or OperationCanceledException;

    private bool ComputeHasMore() =>
        _serverHasMore ||
        (_allowSupplement && (_searchHasMore || _fallbackAlbumCursor < _fallbackAlbumIds.Count));

    // Tracks from older caches and from the game often carry only the artist's
    // display name. Prefer the actual track credits over a name search.
    private static async Task<ArtistCredit> Resolve(MixerApi api, ArtistCredit requested, Track? seed, CancellationToken ct)
    {
        if (requested.Id > 0) return requested;
        if (seed is { Id: > 0 })
        {
            try
            {
                var full = await api.TrackInfo(seed.Id, ct).ConfigureAwait(false);
                if (full?.Id == seed.Id && full.Artists().FirstOrDefault(c => c.Id > 0 && c.Matches(requested)) is { } credit)
                    return credit;
            }
            catch (Exception ex) when (Unavailable(ex) && !ct.IsCancellationRequested) { }
        }
        var result = await api.Call("/search/?a=" + Uri.EscapeDataString(requested.Name) + "&limit=10", ct).ConfigureAwait(false);
        var data = result.Get("data").Or(result);
        var artists = data.Get("artists").Or(data);
        var matches = artists.Get("items").Or(artists).Items().Select(ArtistCredit.Parse)
            .Where(a => a.Id > 0 && a.Matches(requested)).DistinctBy(a => a.Id).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : requested;
    }

    private static async Task<string> PortraitFor(MixerApi api, long id, CancellationToken ct)
    {
        try
        {
            var response = await api.ArtistProfileRaw(id, ct).ConfigureAwait(false);
            var artist = response.Get("artist").Or(response.Get("data")).Or(response);
            return Format.AlbumSlug(artist.Str("picture", artist.Str("selectedAlbumCoverFallback")));
        }
        catch (Exception ex) when (Unavailable(ex) && !ct.IsCancellationRequested) { return ""; }
    }

    private readonly record struct ParsedTopTracksPage(
        JsonElement RawItems,
        int RawCount,
        bool HasServerPaging,
        int NextOffset,
        int Total,
        bool HasMore);

    private static ParsedTopTracksPage ParseTopTracksPage(JsonElement data, int requestedOffset, int requestedLimit)
    {
        var tracksNode = data.Get("tracks");
        var rawItems = tracksNode.Get("items").Or(tracksNode);
        int rawCount = rawItems.ValueKind == JsonValueKind.Array ? rawItems.GetArrayLength() : 0;

        var topHasMoreEl = data.Get("tracksHasMore");
        var nestedHasMoreEl = tracksNode.Get("hasMore");
        var topTotalEl = data.Get("tracksTotal");
        var nestedTotalEl = tracksNode.Get("totalNumberOfItems");
        var topLimitEl = data.Get("tracksLimit");
        var nestedLimitEl = tracksNode.Get("limit");

        bool hasServerPaging =
            topHasMoreEl.ValueKind is JsonValueKind.True or JsonValueKind.False ||
            nestedHasMoreEl.ValueKind is JsonValueKind.True or JsonValueKind.False ||
            topTotalEl.ValueKind == JsonValueKind.Number ||
            nestedTotalEl.ValueKind == JsonValueKind.Number ||
            topLimitEl.ValueKind == JsonValueKind.Number ||
            nestedLimitEl.ValueKind == JsonValueKind.Number;

        if (!hasServerPaging)
        {
            return new(rawItems, rawCount, false, requestedOffset + rawCount, rawCount, false);
        }

        int serverOffset = data.Num("tracksOffset", tracksNode.Num("offset", requestedOffset));
        if (serverOffset != requestedOffset)
        {
            return new(default, 0, true, requestedOffset, requestedOffset, false);
        }

        int reportedLimit = Math.Clamp(data.Num("tracksLimit", tracksNode.Num("limit", requestedLimit)), 1, TopTracksPageSize);
        int nextOffset = data.Num("tracksNextOffset", tracksNode.Num("nextOffset", requestedOffset + rawCount));
        if (rawCount > 0 && nextOffset < requestedOffset + rawCount)
            nextOffset = requestedOffset + rawCount;
        int total = data.Num("tracksTotal", tracksNode.Num("totalNumberOfItems", -1));

        bool hasMore = topHasMoreEl.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => nestedHasMoreEl.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => total >= 0 ? nextOffset < total : rawCount >= reportedLimit
            }
        };

        hasMore = hasMore && rawCount > 0 && nextOffset > requestedOffset && nextOffset <= MaxArtistTrackOffset;
        return new(rawItems, rawCount, true, nextOffset, Math.Max(total, nextOffset), hasMore);
    }

    internal static async Task<ArtistCatalog> Load(
        MixerApi api,
        ArtistCredit requested,
        Track? seed,
        CancellationToken ct,
        Func<Track, bool>? isAvailable = null)
    {
        if (api.CanSearchArtists)
        {
            var artist = await Resolve(api, requested, seed, ct).ConfigureAwait(false);
            if (artist.Id > 0)
            {
                var pictureTask = PortraitFor(api, artist.Id, ct);
                var catalogTask = api.ArtistCatalogRaw(artist.Id, TopTracksPageSize, 0, tracksOnly: false, ct);
                await Task.WhenAll(pictureTask, catalogTask).ConfigureAwait(false);

                var response = await catalogTask.ConfigureAwait(false);
                var data = response.Get("data").Or(response);
                var releasesNode = data.Get("albums");
                var (albums, fallbackAlbumIds) = DeduplicateReleasesWithRanking(releasesNode.Get("items").Or(releasesNode).Items());

                var page1 = ParseTopTracksPage(data, requestedOffset: 0, requestedLimit: TopTracksPageSize);
                var accumulator = new ArtistTrackAccumulator();
                var rawObserved = new List<Track>();
                accumulator.AddBatch(page1.RawItems.Items(), fromTopTracks: true, requiredArtist: null, rawObserved);

                bool serverHasMore = page1.HasMore;
                int serverNextOffset = page1.NextOffset;
                int knownTotal = page1.Total;

                bool Available(Track t) => !t.Unavailable && !t.SpatialOnly && (isAvailable == null || isAvailable(t));

                // If the server supports pagination and heavy deduplication / availability filtering
                // left fewer than InitialTargetTracks on page 1, pull one extra top-tracks page
                // immediately so the first render is already rich.
                if (serverHasMore && accumulator.CountPending(Available) < InitialTargetTracks)
                {
                    try
                    {
                        var page2Resp = await api.ArtistCatalogRaw(artist.Id, TopTracksPageSize, serverNextOffset, tracksOnly: true, ct).ConfigureAwait(false);
                        var page2 = ParseTopTracksPage(page2Resp.Get("data").Or(page2Resp), serverNextOffset, TopTracksPageSize);
                        accumulator.AddBatch(page2.RawItems.Items(), fromTopTracks: true, requiredArtist: null, rawObserved);
                        serverNextOffset = page2.NextOffset;
                        serverHasMore = page2.HasMore;
                        knownTotal = Math.Max(knownTotal, page2.Total);
                    }
                    catch (Exception ex) when (Unavailable(ex) && !ct.IsCancellationRequested)
                    {
                        // Keep page 1 and leave serverHasMore=true so infinite scroll retries cleanly.
                    }
                }

                int totalAlbumTracks = 0;
                foreach (var album in albums)
                {
                    if (!album.Unavailable && !album.SpatialOnly && album.Total > 0)
                        totalAlbumTracks += album.Total;
                }

                int pendingAvailable = accumulator.CountPending(Available);
                // Detect legacy server hardcoded 15-track cap (no pagination metadata returned).
                // When the server provides explicit pagination metadata, trust its tracksHasMore contract.
                bool legacy15Cap = !page1.HasServerPaging && page1.RawCount == LegacyTopTracksCap &&
                                   (albums.Count > 1 || totalAlbumTracks > LegacyTopTracksCap);

                bool allowSupplement = legacy15Cap;
                bool searchHasMore = allowSupplement && !string.IsNullOrWhiteSpace(artist.Name);
                int searchOffset = 0;
                int fallbackAlbumCursor = 0;

                if (allowSupplement && pendingAvailable < InitialTargetTracks)
                {
                    if (searchHasMore)
                    {
                        var searchStep = await TryFetchSearchSupplementAsync(
                            api, artist, searchOffset, accumulator, rawObserved, ct).ConfigureAwait(false);
                        searchOffset = searchStep.NextOffset;
                        searchHasMore = searchStep.HasMore;
                        pendingAvailable = accumulator.CountPending(Available);
                    }

                    if (pendingAvailable < InitialTargetTracks && fallbackAlbumCursor < fallbackAlbumIds.Count)
                    {
                        var albumStep = await TryFetchAlbumsSupplementAsync(
                            api, artist, fallbackAlbumIds, fallbackAlbumCursor, AlbumsPerSupplementBatch,
                            accumulator, rawObserved, ct).ConfigureAwait(false);
                        fallbackAlbumCursor = albumStep.NextCursor;
                    }
                }

                var top = accumulator.CommitPending();
                if (top.Count > 0 || albums.Count > 0)
                {
                    return new ArtistCatalog(
                        artist,
                        await pictureTask.ConfigureAwait(false),
                        top,
                        rawObserved,
                        albums,
                        accumulator,
                        fallbackAlbumIds,
                        serverHasMore,
                        serverNextOffset,
                        Math.Max(knownTotal, top.Count),
                        allowSupplement,
                        searchHasMore,
                        searchOffset,
                        fallbackAlbumCursor);
                }
            }
        }
        return new ArtistCatalog(
            requested, "", [], [], [], new ArtistTrackAccumulator(), [],
            serverHasMore: false, serverNextOffset: 0, knownTotalTracks: 0,
            allowSupplement: false, searchHasMore: false, searchOffset: 0, fallbackAlbumCursor: 0);
    }

    internal async Task<ArtistTracksBatch> LoadMoreAsync(
        MixerApi api,
        CancellationToken ct,
        Func<Track, bool>? isAvailable = null)
    {
        if (!HasMoreTracks || Artist.Id <= 0 || !api.CanSearchArtists)
            return new([], [], false);

        await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!HasMoreTracks)
                return new([], [], false);

            var rawObserved = new List<Track>();
            bool Available(Track t) => !t.Unavailable && !t.SpatialOnly && (isAvailable == null || isAvailable(t));

            if (_serverHasMore)
            {
                var resp = await api.ArtistCatalogRaw(Artist.Id, TopTracksPageSize, _serverNextOffset, tracksOnly: true, ct).ConfigureAwait(false);
                var page = ParseTopTracksPage(resp.Get("data").Or(resp), _serverNextOffset, TopTracksPageSize);
                _accumulator.AddBatch(page.RawItems.Items(), fromTopTracks: true, requiredArtist: null, rawObserved);
                _serverNextOffset = page.NextOffset;
                _serverHasMore = page.HasMore;
                KnownTotalTracks = Math.Max(KnownTotalTracks, page.Total);

                var added = _accumulator.CommitPending();
                if (added.Count > 0)
                {
                    var nextTop = new List<Track>(_top.Count + added.Count);
                    nextTop.AddRange(_top);
                    nextTop.AddRange(added);
                    Volatile.Write(ref _top, nextTop);
                    KnownTotalTracks = Math.Max(KnownTotalTracks, nextTop.Count);
                }
                HasMoreTracks = ComputeHasMore();
                return new(added, rawObserved, HasMoreTracks);
            }

            if (_allowSupplement)
            {
                int attempts = 0;
                int successes = 0;
                Exception? lastFailure = null;
                int initialSearchOffset = _searchOffset;
                bool initialSearchHasMore = _searchHasMore;
                int initialAlbumCursor = _fallbackAlbumCursor;

                if (_searchHasMore && _searchOffset < MaxSupplementSearchOffset)
                {
                    attempts++;
                    var step = await TryFetchSearchSupplementAsync(
                        api, Artist, _searchOffset, _accumulator, rawObserved, ct, throwOnFailure: false).ConfigureAwait(false);
                    if (step.Succeeded)
                    {
                        successes++;
                        _searchOffset = step.NextOffset;
                        _searchHasMore = step.HasMore;
                    }
                    else
                    {
                        lastFailure = step.Error;
                    }
                }

                if (_accumulator.CountPending(Available) < ScrollSupplementTarget &&
                    _fallbackAlbumCursor < _fallbackAlbumIds.Count)
                {
                    attempts++;
                    var step = await TryFetchAlbumsSupplementAsync(
                        api, Artist, _fallbackAlbumIds, _fallbackAlbumCursor, AlbumsPerSupplementBatch,
                        _accumulator, rawObserved, ct).ConfigureAwait(false);
                    if (step.Succeeded)
                    {
                        successes++;
                        _fallbackAlbumCursor = step.NextCursor;
                    }
                    else if (lastFailure == null)
                    {
                        lastFailure = step.Error;
                    }
                }

                if (attempts > 0 && successes == 0 && lastFailure != null)
                {
                    // Preserve exact cursors so inline Retry resumes cleanly.
                    _searchOffset = initialSearchOffset;
                    _searchHasMore = initialSearchHasMore;
                    _fallbackAlbumCursor = initialAlbumCursor;
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastFailure).Throw();
                }

                var added = _accumulator.CommitPending();
                if (added.Count > 0)
                {
                    var nextTop = new List<Track>(_top.Count + added.Count);
                    nextTop.AddRange(_top);
                    nextTop.AddRange(added);
                    Volatile.Write(ref _top, nextTop);
                    KnownTotalTracks = Math.Max(KnownTotalTracks, nextTop.Count);
                }
                HasMoreTracks = ComputeHasMore();
                return new(added, rawObserved, HasMoreTracks);
            }

            HasMoreTracks = false;
            return new([], [], false);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private readonly record struct SearchSupplementStep(bool Succeeded, int NextOffset, bool HasMore, Exception? Error);

    private static async Task<SearchSupplementStep> TryFetchSearchSupplementAsync(
        MixerApi api,
        ArtistCredit artist,
        int offset,
        ArtistTrackAccumulator accumulator,
        List<Track> rawObserved,
        CancellationToken ct,
        bool throwOnFailure = false)
    {
        const int size = MixerApi.ArtistSupplementSearchPageSize;
        try
        {
            var resp = await api.ArtistTrackSearchRaw(artist.Name, size, offset, ct).ConfigureAwait(false);
            var data = resp.Get("data").Or(resp);
            var tracksNode = data.Get("tracks").Or(data);
            var rows = tracksNode.Get("items").Or(tracksNode);
            if (rows.ValueKind != JsonValueKind.Array || tracksNode.Num("offset", offset) != offset)
                return new(true, offset, false, null);

            int rawCount = rows.GetArrayLength();
            accumulator.AddBatch(rows.Items(), fromTopTracks: false, requiredArtist: artist, rawObserved);

            int consumed = tracksNode.Num("consumed", rawCount);
            if (consumed < rawCount || consumed > size) consumed = rawCount;
            int nextOffset = tracksNode.Num("nextOffset", offset + consumed);
            if (nextOffset < offset + consumed) nextOffset = offset + consumed;
            int total = tracksNode.Num("totalNumberOfItems", -1);
            bool hasMore = tracksNode.Get("hasMore").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => total >= 0 ? nextOffset < total : rawCount >= Math.Clamp(tracksNode.Num("limit", size), 1, size)
            };
            hasMore = hasMore && rawCount > 0 && nextOffset > offset && nextOffset < MaxSupplementSearchOffset;
            return new(true, nextOffset, hasMore, null);
        }
        catch (Exception ex) when (Unavailable(ex) && !ct.IsCancellationRequested)
        {
            if (throwOnFailure) throw;
            return new(false, offset, true, ex);
        }
    }

    private readonly record struct AlbumSupplementStep(bool Succeeded, int NextCursor, Exception? Error);

    private static async Task<AlbumSupplementStep> TryFetchAlbumsSupplementAsync(
        MixerApi api,
        ArtistCredit artist,
        List<long> albumIds,
        int startCursor,
        int count,
        ArtistTrackAccumulator accumulator,
        List<Track> rawObserved,
        CancellationToken ct)
    {
        int end = Math.Min(albumIds.Count, startCursor + count);
        if (startCursor >= end) return new(true, end, null);

        var batchIds = albumIds.GetRange(startCursor, end - startCursor);
        using var sem = new SemaphoreSlim(AlbumFetchConcurrency, AlbumFetchConcurrency);
        var tasks = batchIds.Select(async albumId =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var resp = await api.AlbumTracksRaw(albumId, ct).ConfigureAwait(false);
                var data = resp.Get("data").Or(resp);
                var items = data.Get("items").Or(data.Get("tracks").Get("items")).Or(data.Get("tracks"));
                return (Ok: true, Items: items, Error: (Exception?)null);
            }
            catch (Exception ex) when (Unavailable(ex) && !ct.IsCancellationRequested)
            {
                return (Ok: false, Items: default(JsonElement), Error: (Exception?)ex);
            }
            finally
            {
                sem.Release();
            }
        }).ToArray();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        int okCount = 0;
        Exception? firstError = null;
        foreach (var r in results)
        {
            if (r.Ok)
            {
                okCount++;
                accumulator.AddBatch(r.Items.Items(), fromTopTracks: false, requiredArtist: artist, rawObserved);
            }
            else if (firstError == null)
            {
                firstError = r.Error;
            }
        }
        return okCount > 0 ? new(true, end, null) : new(false, startCursor, firstError);
    }

    internal static bool TrackMatchesArtist(Track track, ArtistCredit artist)
    {
        if (artist.Id > 0)
        {
            bool anyId = false;
            foreach (var credit in track.Artists())
            {
                if (credit.Id > 0)
                {
                    anyId = true;
                    if (credit.Id == artist.Id) return true;
                }
            }
            if (anyId) return false;
        }
        return !string.IsNullOrWhiteSpace(artist.Name) &&
               track.Artists().Any(c => c.Name.Equals(artist.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly HashSet<string> EditionOnlyVersions = new(StringComparer.OrdinalIgnoreCase)
    {
        "explicit", "clean", "dolby atmos", "atmos",
        "sony 360 reality audio", "360 reality audio",
        "master", "mqa", "hi-res", "hires", "hi-res lossless", "lossless", "stereo"
    };

    private static readonly HashSet<string> TrackEditionTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "explicit", "clean", "remaster", "remastered", "remastering",
        "album", "single", "radio", "edit", "version", "edition",
        "original", "standard", "deluxe", "super", "bonus", "track",
        "mono", "stereo", "dolby", "atmos", "sony", "360", "reality", "audio",
        "master", "mqa", "hi", "res", "hires", "lossless",
        "anniversary", "reissue", "special", "digital", "expanded", "complete",
        "explicitly", "censored", "uncensored", "cut"
    };

    private static readonly HashSet<string> TrackEditionCues = new(StringComparer.OrdinalIgnoreCase)
    {
        "explicit", "clean", "remaster", "remastered", "remastering",
        "album", "single", "radio", "edit", "version", "edition",
        "original", "standard", "deluxe", "bonus", "mono", "stereo",
        "dolby", "atmos", "360", "master", "mqa", "hires", "lossless",
        "anniversary", "reissue"
    };

    private static readonly HashSet<string> DistinctVersionKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "live", "unplugged", "mtv", "acoustic", "remix", "remixes", "demo", "demos",
        "instrumental", "extended", "dub", "club", "vip", "session", "sessions",
        "outtake", "outtakes", "alternate", "alt", "rehearsal", "boombox",
        "orchestral", "symphonic", "piano", "stripped", "cover", "karaoke",
        "rework", "mashup", "medley", "acapella", "slowed", "reverb", "sped",
        "mix", "bootleg", "soundcheck", "bbc", "peel", "concert", "tour"
    };

    private enum TagKind { Empty, Feature, EditionOnly, DistinctVersion, TitleContent }

    internal static string NormalizeReleaseKeyText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(raw.Length);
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

    private static string NormalizeTrackWords(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        bool prevSpace = true;
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    private static bool IsYearOrOrdinalToken(string word)
    {
        if (word.Length == 4 &&
            ((word[0] == '1' && word[1] == '9') || (word[0] == '2' && word[1] == '0')) &&
            char.IsAsciiDigit(word[2]) && char.IsAsciiDigit(word[3]))
            return true;

        if (word.Length is >= 3 and <= 5 &&
            (word.EndsWith("th", StringComparison.Ordinal) ||
             word.EndsWith("st", StringComparison.Ordinal) ||
             word.EndsWith("nd", StringComparison.Ordinal) ||
             word.EndsWith("rd", StringComparison.Ordinal)))
        {
            for (int i = 0; i < word.Length - 2; i++)
                if (!char.IsAsciiDigit(word[i])) return false;
            return true;
        }
        return false;
    }

    private static bool IsPureEditionWords(string[] words)
    {
        if (words.Length == 0) return false;
        bool hasCue = false;
        // Allow "original mix" / "album mix" / "stereo mix" / "mono mix" as edition-only,
        // while keeping named/dated mixes like "scott litt mix" or "2011 mix" distinct.
        if (words.Length == 2 && words[1] == "mix" &&
            words[0] is "original" or "album" or "stereo" or "mono" or "master" or "remastered")
            return true;

        foreach (var w in words)
        {
            if (TrackEditionCues.Contains(w)) hasCue = true;
            else if (!TrackEditionTokens.Contains(w) && !IsYearOrOrdinalToken(w)) return false;
        }
        return hasCue;
    }

    private static TagKind ClassifyTag(string rawTag, bool fromVersionField, out string cleanedVersion)
    {
        cleanedVersion = "";
        string norm = NormalizeTrackWords(rawTag);
        if (norm.Length == 0) return TagKind.Empty;
        var words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return TagKind.Empty;

        if (words[0] is "feat" or "ft" or "featuring" or "with")
            return TagKind.Feature;

        if (IsPureEditionWords(words))
            return TagKind.EditionOnly;

        // Split compound version fields like "Live / 2021 Remaster" so edition parts drop cleanly.
        var parts = rawTag.Split(['/', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keptParts = new List<string>(parts.Length);
        bool sawDistinctCue = false;
        foreach (var part in parts)
        {
            string partNorm = NormalizeTrackWords(part);
            if (partNorm.Length == 0) continue;
            var partWords = partNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (partWords.Length == 0) continue;
            if (partWords[0] is "feat" or "ft" or "featuring" or "with") continue;
            if (IsPureEditionWords(partWords)) continue;
            foreach (var pw in partWords)
            {
                if (DistinctVersionKeywords.Contains(pw))
                {
                    sawDistinctCue = true;
                    break;
                }
            }
            keptParts.Add(partNorm);
        }

        if (keptParts.Count == 0)
            return TagKind.EditionOnly;

        if (sawDistinctCue || fromVersionField)
        {
            cleanedVersion = string.Join(" ", keptParts);
            return TagKind.DistinctVersion;
        }
        return TagKind.TitleContent;
    }

    internal static (string BaseTitle, string DistinctVersion) TrackDeduplicationKey(string? rawTitle, string? rawVersion)
    {
        string title = (rawTitle ?? "").Trim();
        var distinctParts = new List<string>();

        void AddDistinct(string part)
        {
            if (string.IsNullOrEmpty(part)) return;
            for (int i = 0; i < distinctParts.Count; i++)
            {
                if (distinctParts[i] == part || distinctParts[i].Contains(part, StringComparison.Ordinal))
                    return;
                if (part.Contains(distinctParts[i], StringComparison.Ordinal))
                {
                    distinctParts[i] = part;
                    return;
                }
            }
            distinctParts.Add(part);
        }

        // 1. Inspect trailing " - ..." suffixes (e.g. "Song - 2011 Remaster" or "Song - Live").
        while (true)
        {
            int dash = title.LastIndexOf(" - ", StringComparison.Ordinal);
            if (dash <= 0) break;
            string suffix = title[(dash + 3)..].Trim();
            var kind = ClassifyTag(suffix, fromVersionField: false, out string cleaned);
            if (kind is TagKind.Feature or TagKind.EditionOnly)
            {
                title = title[..dash].TrimEnd();
            }
            else if (kind == TagKind.DistinctVersion)
            {
                AddDistinct(cleaned);
                title = title[..dash].TrimEnd();
            }
            else
            {
                break;
            }
        }

        // 2. Inspect (...) and [...] segments. Keep title content like "(Don't Fear) The Reaper"
        //    or "Good Riddance (Time of Your Life)", strip feat/edition tags, extract distinct versions.
        var rebuilt = new StringBuilder(title.Length);
        int pos = 0;
        while (pos < title.Length)
        {
            char c = title[pos];
            if (c is '(' or '[')
            {
                char close = c == '(' ? ')' : ']';
                int depth = 1;
                int j = pos + 1;
                while (j < title.Length && depth > 0)
                {
                    if (title[j] == c) depth++;
                    else if (title[j] == close) depth--;
                    j++;
                }
                if (depth == 0)
                {
                    string inner = title[(pos + 1)..(j - 1)];
                    var kind = ClassifyTag(inner, fromVersionField: false, out string cleaned);
                    if (kind == TagKind.DistinctVersion)
                        AddDistinct(cleaned);
                    else if (kind == TagKind.TitleContent)
                        rebuilt.Append(' ').Append(inner).Append(' ');
                    // Feature, EditionOnly, Empty -> drop cleanly.
                    pos = j;
                    continue;
                }
            }
            rebuilt.Append(c);
            pos++;
        }

        string baseNorm = NormalizeTrackWords(rebuilt.ToString());
        foreach (string featTok in new[] { " feat ", " ft ", " featuring " })
        {
            int idx = baseNorm.IndexOf(featTok, StringComparison.Ordinal);
            if (idx > 0) baseNorm = baseNorm[..idx].TrimEnd();
        }
        if (baseNorm.Length == 0)
            baseNorm = NormalizeTrackWords(rawTitle);

        // 3. Process explicit JSON "version" field.
        if (!string.IsNullOrWhiteSpace(rawVersion))
        {
            var kind = ClassifyTag(rawVersion, fromVersionField: true, out string cleaned);
            if (kind == TagKind.DistinctVersion)
                AddDistinct(cleaned);
        }

        string distinctVersion = distinctParts.Count > 0 ? string.Join(" ", distinctParts) : "";
        return (baseNorm, distinctVersion);
    }

    private static int TrackQualityRank(Track track, JsonElement row)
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
        string aq = (row.ValueKind == JsonValueKind.Object ? row.Str("audioQuality") : track.Quality).ToUpperInvariant();
        return aq switch
        {
            "HI_RES_LOSSLESS" or "HIRES_LOSSLESS" or "HI_RES" => 3,
            "LOSSLESS" => 2,
            "HIGH" => 1,
            _ => 0
        };
    }

    internal static List<Track> DeduplicateTracks(IEnumerable<JsonElement> rawItems, ArtistCredit? requiredArtist = null)
    {
        var acc = new ArtistTrackAccumulator();
        acc.AddBatch(rawItems, fromTopTracks: true, requiredArtist: requiredArtist, rawObserved: null);
        return acc.CommitPending();
    }

    private sealed class ArtistTrackAccumulator
    {
        private sealed class Slot
        {
            public Track Track;
            public (int Avail, int NotSpatial, int Explicit, int Quality, int FromTop, int Pop, long Id) Rank;
            public int Order;
            public bool FromTopTracks;
            public bool Committed;
            public string IsrcKey;
            public (string BaseTitle, string DistinctVersion) TitleKey;

            public Slot(
                Track track,
                (int Avail, int NotSpatial, int Explicit, int Quality, int FromTop, int Pop, long Id) rank,
                int order,
                bool fromTopTracks,
                string isrcKey,
                (string BaseTitle, string DistinctVersion) titleKey)
            {
                Track = track;
                Rank = rank;
                Order = order;
                FromTopTracks = fromTopTracks;
                IsrcKey = isrcKey;
                TitleKey = titleKey;
            }
        }

        private readonly HashSet<long> _seenIds = [];
        private readonly List<Slot> _slots = [];
        private readonly Dictionary<string, int> _slotByIsrc = new(StringComparer.Ordinal);
        private readonly Dictionary<(string BaseTitle, string DistinctVersion), int> _slotByTitle = [];
        private int _nextOrder;

        public void AddBatch(
            IEnumerable<JsonElement> rawItems,
            bool fromTopTracks,
            ArtistCredit? requiredArtist,
            List<Track>? rawObserved)
        {
            foreach (var raw in rawItems)
            {
                if (raw.Str("type").Equals("video", StringComparison.OrdinalIgnoreCase)) continue;
                var row = raw.Get("item").Or(raw.Get("track")).Or(raw);
                if (row.Str("type").Equals("video", StringComparison.OrdinalIgnoreCase)) continue;

                var track = Track.Parse(raw);
                if (track == null) continue;
                rawObserved?.Add(track);

                if (requiredArtist != null && !TrackMatchesArtist(track, requiredArtist))
                    continue;
                if (!_seenIds.Add(track.Id))
                    continue;

                string isrcKey = track.NormalizedIsrc;
                var titleKey = TrackDeduplicationKey(track.Title, row.Str("version"));
                int quality = TrackQualityRank(track, row);
                var rank = (
                    Avail: track.Unavailable ? 0 : 1,
                    NotSpatial: track.SpatialOnly ? 0 : 1,
                    Explicit: track.Explicit ? 1 : 0,
                    Quality: quality,
                    FromTop: fromTopTracks ? 1 : 0,
                    Pop: track.Popularity,
                    Id: track.Id);

                int existingIndex = -1;
                if (isrcKey.Length > 0 && _slotByIsrc.TryGetValue(isrcKey, out int isrcSlot))
                    existingIndex = isrcSlot;
                else if (titleKey.BaseTitle.Length > 0 && _slotByTitle.TryGetValue(titleKey, out int titleSlot))
                    existingIndex = titleSlot;

                if (existingIndex < 0)
                {
                    int idx = _slots.Count;
                    _slots.Add(new Slot(track, rank, _nextOrder++, fromTopTracks, isrcKey, titleKey));
                    if (isrcKey.Length > 0) _slotByIsrc[isrcKey] = idx;
                    if (titleKey.BaseTitle.Length > 0) _slotByTitle[titleKey] = idx;
                    continue;
                }

                var existing = _slots[existingIndex];
                bool candidatePlayable = !track.Unavailable && !track.SpatialOnly;
                bool existingPlayable = !existing.Track.Unavailable && !existing.Track.SpatialOnly;

                if (existing.Committed)
                {
                    // Never mutate or re-emit an already-rendered playable row across pages.
                    // If the committed row was hidden (unavailable/spatial-only) and a playable
                    // edition arrives later, emit it cleanly as a new pending row.
                    if (!existingPlayable && candidatePlayable)
                    {
                        int mergedPop = Math.Max(existing.Track.Popularity, track.Popularity);
                        var upgraded = mergedPop != track.Popularity ? track with { Popularity = mergedPop } : track;
                        int idx = _slots.Count;
                        _slots.Add(new Slot(upgraded, rank with { Pop = mergedPop }, _nextOrder++, fromTopTracks, isrcKey, titleKey));
                        if (isrcKey.Length > 0) _slotByIsrc[isrcKey] = idx;
                        if (titleKey.BaseTitle.Length > 0) _slotByTitle[titleKey] = idx;
                    }
                    else
                    {
                        if (isrcKey.Length > 0 && !_slotByIsrc.ContainsKey(isrcKey)) _slotByIsrc[isrcKey] = existingIndex;
                        if (titleKey.BaseTitle.Length > 0 && !_slotByTitle.ContainsKey(titleKey)) _slotByTitle[titleKey] = existingIndex;
                    }
                    continue;
                }

                int combinedPop = Math.Max(existing.Track.Popularity, track.Popularity);
                if (rank.CompareTo(existing.Rank) > 0)
                {
                    existing.Track = combinedPop != track.Popularity ? track with { Popularity = combinedPop } : track;
                    existing.Rank = rank with { Pop = combinedPop };
                    existing.FromTopTracks |= fromTopTracks;
                }
                else
                {
                    if (combinedPop > existing.Track.Popularity)
                    {
                        existing.Track = existing.Track with { Popularity = combinedPop };
                        existing.Rank = existing.Rank with { Pop = combinedPop };
                    }
                    existing.FromTopTracks |= fromTopTracks;
                }

                if (isrcKey.Length > 0 && !_slotByIsrc.ContainsKey(isrcKey)) _slotByIsrc[isrcKey] = existingIndex;
                if (titleKey.BaseTitle.Length > 0 && !_slotByTitle.ContainsKey(titleKey)) _slotByTitle[titleKey] = existingIndex;
            }
        }

        public int CountPending(Func<Track, bool> predicate)
        {
            int count = 0;
            foreach (var slot in _slots)
                if (!slot.Committed && predicate(slot.Track))
                    count++;
            return count;
        }

        public List<Track> CommitPending()
        {
            var pending = new List<Slot>();
            foreach (var slot in _slots)
            {
                if (!slot.Committed)
                {
                    slot.Committed = true;
                    pending.Add(slot);
                }
            }
            if (pending.Count == 0) return [];
            pending.Sort(static (a, b) =>
            {
                int popCmp = b.Track.Popularity.CompareTo(a.Track.Popularity);
                if (popCmp != 0) return popCmp;
                int topCmp = (b.FromTopTracks ? 1 : 0).CompareTo(a.FromTopTracks ? 1 : 0);
                if (topCmp != 0) return topCmp;
                return a.Order.CompareTo(b.Order);
            });
            var result = new List<Track>(pending.Count);
            foreach (var slot in pending)
                result.Add(slot.Track);
            return result;
        }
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

    internal static List<Mix> DeduplicateReleases(IEnumerable<JsonElement> rawItems) =>
        DeduplicateReleasesWithRanking(rawItems).Releases;

    private static (List<Mix> Releases, List<long> FallbackAlbumIds) DeduplicateReleasesWithRanking(IEnumerable<JsonElement> rawItems)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Mix>();
        var slotByKey = new Dictionary<(string Title, string Version, string Type, string Year), int>();
        var rankByKey = new Dictionary<(string Title, string Version, string Type, string Year), (int Avail, int NotSpatial, int Explicit, int Tracks, int Quality, int Pop, long Id)>();
        var candidateBySlot = new List<(long Id, int TypePriority, int Pop, int Tracks, bool Eligible)>();

        foreach (var raw in rawItems)
        {
            var row = raw.Get("playlist").Or(raw.Get("item")).Or(raw);
            var mix = Mix.Parse(raw, ListKind.Album);
            if (!long.TryParse(mix.Id, out long id) || id <= 0 || !seenIds.Add(mix.Id))
                continue;

            string normTitle = NormalizeReleaseKeyText(mix.Title);
            string normType = row.Str("type").Trim().ToUpperInvariant();
            int typePriority = normType switch
            {
                "ALBUM" => 2,
                "EP" => 1,
                _ => 0
            };
            int pop = row.Num("popularity", 0);
            int tracks = Math.Max(0, mix.Total);
            bool eligible = !mix.Unavailable && !mix.SpatialOnly;

            if (normTitle.Length == 0)
            {
                result.Add(mix);
                candidateBySlot.Add((id, typePriority, pop, tracks, eligible));
                continue;
            }

            string normVersion = NormalizeReleaseKeyText(row.Str("version"));
            if (EditionOnlyVersions.Contains(normVersion)) normVersion = "";
            string rdate = row.Str("releaseDate").Trim();
            string year = rdate.Length >= 4 && char.IsAsciiDigit(rdate[0]) && char.IsAsciiDigit(rdate[1]) &&
                          char.IsAsciiDigit(rdate[2]) && char.IsAsciiDigit(rdate[3]) ? rdate[..4] : "";

            var key = (normTitle, normVersion, normType, year);
            var rank = (
                Avail: mix.Unavailable ? 0 : 1,
                NotSpatial: mix.SpatialOnly ? 0 : 1,
                Explicit: mix.Explicit ? 1 : 0,
                Tracks: tracks,
                Quality: AlbumQualityRank(row),
                Pop: pop,
                Id: id);

            if (!slotByKey.TryGetValue(key, out int slot))
            {
                slotByKey[key] = result.Count;
                rankByKey[key] = rank;
                result.Add(mix);
                candidateBySlot.Add((id, typePriority, pop, tracks, eligible));
            }
            else if (rank.CompareTo(rankByKey[key]) > 0)
            {
                rankByKey[key] = rank;
                result[slot] = mix;
                candidateBySlot[slot] = (id, typePriority, pop, tracks, eligible);
            }
        }

        var fallbackIds = candidateBySlot
            .Where(c => c.Eligible && c.Id > 0)
            .OrderByDescending(c => c.TypePriority)
            .ThenByDescending(c => c.Pop)
            .ThenByDescending(c => c.Tracks)
            .Select(c => c.Id)
            .Take(MaxFallbackAlbums)
            .ToList();

        return (result, fallbackIds);
    }
}
