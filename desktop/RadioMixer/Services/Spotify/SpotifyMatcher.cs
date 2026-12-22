using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioMixer.Services.Spotify;

/// Bidirectional Spotify <-> ONDA/TIDAL FLAC track matcher with persistent ISRC & URI caches,
/// 24-hour negative miss caching, strict version-tag/duration verification, and bounded batch resolution.
internal sealed class SpotifyMatcher
{
    internal const int CurrentMatcherVersion = 2;
    private static readonly TimeSpan NegativeMissTtl = TimeSpan.FromHours(24);
    private const int MaxDurationDeltaSeconds = 4;
    private const int MaxExactMetaDurationDeltaSeconds = 7;
    private const int MaxParallelSearches = 4;
    private const int BulkPacingThreshold = 24;
    private static readonly long BulkSearchSpacingTicks = TimeSpan.FromMilliseconds(45).Ticks;
    private static readonly TimeSpan[] RateLimitRetryDelays =
    [
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromMilliseconds(1000),
        TimeSpan.FromMilliseconds(2000),
        TimeSpan.FromMilliseconds(3500)
    ];

    private static readonly Regex FeatSuffixRegex = new(
        @"(?:\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring|with|con|prod\.?(?:\s+by)?)\s+[^\)\]]+[\)\]]|\s+(?:(?:-\s*)?(?:feat\.?|ft\.?|featuring)|-\s*prod\.?(?:\s+by)?|prod\.(?:\s+by)?|prod\s+by)\s+.+$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NoiseEditionRegex = new(
        @"(?:\s*[\(\[]\s*(?:(?:19|20)\d{2}\s+)?(?:remaster(?:ed)?(?:\s+(?:19|20)\d{2})?|deluxe(?:\s+edition)?|expanded(?:\s+edition)?|special(?:\s+edition)?|anniversary(?:\s+edition)?|explicit|clean|single\s+version|album\s+version|radio\s+edit|mono|stereo|bonus\s+track|original\s+mix|digital\s+master)\s*[\)\]]|\s+-\s+(?:(?:19|20)\d{2}\s+)?(?:remaster(?:ed)?(?:\s+(?:19|20)\d{2})?|single\s+version|album\s+version|radio\s+edit|mono|stereo|explicit|clean)\b.*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly (string Tag, Regex Pattern)[] VersionTagRules =
    [
        ("karaoke", new Regex(@"\b(?:karaoke|backing\s+track|in\s+the\s+style\s+of|originally\s+performed\s+by|made\s+famous\s+by|soundalike)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("tribute", new Regex(@"\b(?:tribute|lullaby|piano\s+rendition|music\s+box|vitamin\s+string|ringtone)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("cover", new Regex(@"\b(?:cover(?:\s+version)?|covered\s+by)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("live", new Regex(@"\b(?:live(?:\s+(?:at|in|from|on|version|session|recording))?|unplugged|bbc\s+session|tiny\s+desk|concert)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("remix", new Regex(@"\b(?:remix|rmx|club\s+mix|dub\s+mix|extended\s+mix|vip\s+mix|rework|bootleg|mashup|edit\s+mix)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("acoustic", new Regex(@"\b(?:acoustic|stripped)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("instrumental", new Regex(@"\b(?:instrumental|a\s*capp?ella)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("spedup", new Regex(@"\b(?:sped\s*up|speed\s*up|nightcore)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("slowed", new Regex(@"\b(?:slowed|reverb|chopped|screwed)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("demo", new Regex(@"\bdemo\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("8bit", new Regex(@"\b(?:8[\s-]?bit|chiptune|lo[\s-]?fi\s+version)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled))
    ];

    private static readonly Regex SuspiciousArtistRegex = new(
        @"\b(?:karaoke|tribute|ringtone|soundalike|backing\s+track|lullaby|cover\s+band|hit\s+crew|prosource|ameritz|party\s+tyme)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly Dictionary<string, SpotifyMatchEntry> _spotifyToTidal = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _tidalToSpotifyUri = [];
    private readonly Dictionary<long, SpotifyTrackInfo> _tidalToSpotifyTrack = [];
    private readonly Dictionary<string, SpotifyMatchEntry> _isrcToTidal = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SpotifyTrackInfo> _isrcToSpotify = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _tidalMisses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _spotifyMisses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(MixerApi Api, string Key), Task<(Track? Track, bool TransientError)>> _inFlightToTidal = new();
    private readonly ConcurrentDictionary<(SpotifyClient Client, string Key), Task<(SpotifyTrackInfo? Track, bool TransientError)>> _inFlightToSpotify = new();
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<DateTimeOffset> _utcNow;
    private long _rateLimitUntilTicks;
    private long _nextBulkSlotTicks;

    private bool _dirty;

    public SpotifyMatcher(SpotifyLibraryCache? initialCache = null)
        : this(initialCache, delayAsync: null, utcNow: null)
    {
    }

    internal SpotifyMatcher(
        SpotifyLibraryCache? initialCache,
        Func<TimeSpan, CancellationToken, Task>? delayAsync,
        Func<DateTimeOffset>? utcNow = null)
    {
        _delayAsync = delayAsync ?? DefaultDelayAsync;
        _utcNow = utcNow ?? DefaultUtcNow;
        if (initialCache != null)
            LoadFromCache(initialCache);
    }

    private static Task DefaultDelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
    private static DateTimeOffset DefaultUtcNow() => DateTimeOffset.UtcNow;

    public bool IsDirty
    {
        get { lock (_gate) return _dirty; }
    }

    public void LoadFromCache(SpotifyLibraryCache cache)
    {
        if (cache == null) return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _spotifyToTidal.Clear();
            _tidalToSpotifyUri.Clear();
            _tidalToSpotifyTrack.Clear();
            _isrcToTidal.Clear();
            _isrcToSpotify.Clear();
            _tidalMisses.Clear();
            _spotifyMisses.Clear();

            if (cache.SpotifyToTidal != null)
                foreach (var kv in cache.SpotifyToTidal)
                    if (kv.Value?.Track is { Id: > 0 })
                        _spotifyToTidal[kv.Key] = kv.Value;

            if (cache.TidalToSpotifyUri != null)
                foreach (var kv in cache.TidalToSpotifyUri)
                    if (kv.Key > 0 && !string.IsNullOrEmpty(kv.Value))
                        _tidalToSpotifyUri[kv.Key] = kv.Value;

            if (cache.TidalToSpotifyTrack != null)
                foreach (var kv in cache.TidalToSpotifyTrack)
                    if (kv.Key > 0 && kv.Value is { Uri.Length: > 0 })
                        _tidalToSpotifyTrack[kv.Key] = kv.Value;

            if (cache.IsrcToTidal != null)
                foreach (var kv in cache.IsrcToTidal)
                    if (Format.NormalizeIsrc(kv.Key) is { Length: > 0 } k && kv.Value?.Track is { Id: > 0 })
                        _isrcToTidal[k] = kv.Value;

            if (cache.IsrcToSpotify != null)
                foreach (var kv in cache.IsrcToSpotify)
                    if (Format.NormalizeIsrc(kv.Key) is { Length: > 0 } k && kv.Value is { Uri.Length: > 0 })
                        _isrcToSpotify[k] = kv.Value;

            bool preserveTidalMisses = cache.MatcherVersion >= CurrentMatcherVersion;
            if (preserveTidalMisses && cache.TidalMisses != null)
                foreach (var kv in cache.TidalMisses)
                    if (now - kv.Value < NegativeMissTtl)
                        _tidalMisses[kv.Key] = kv.Value;

            if (cache.SpotifyMisses != null)
                foreach (var kv in cache.SpotifyMisses)
                    if (now - kv.Value < NegativeMissTtl)
                        _spotifyMisses[kv.Key] = kv.Value;

            _dirty = !preserveTidalMisses && (cache.TidalMisses?.Count ?? 0) > 0;
        }
    }

    public void ExportToCache(SpotifyLibraryCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            cache.MatcherVersion = CurrentMatcherVersion;
            cache.SpotifyToTidal = new Dictionary<string, SpotifyMatchEntry>(_spotifyToTidal, StringComparer.Ordinal);
            cache.TidalToSpotifyUri = new Dictionary<long, string>(_tidalToSpotifyUri);
            cache.TidalToSpotifyTrack = new Dictionary<long, SpotifyTrackInfo>(_tidalToSpotifyTrack);
            cache.IsrcToTidal = new Dictionary<string, SpotifyMatchEntry>(_isrcToTidal, StringComparer.OrdinalIgnoreCase);
            cache.IsrcToSpotify = new Dictionary<string, SpotifyTrackInfo>(_isrcToSpotify, StringComparer.OrdinalIgnoreCase);
            cache.TidalMisses = _tidalMisses
                .Where(kv => now - kv.Value < NegativeMissTtl)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            cache.SpotifyMisses = _spotifyMisses
                .Where(kv => now - kv.Value < NegativeMissTtl)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            _dirty = false;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _spotifyToTidal.Clear();
            _tidalToSpotifyUri.Clear();
            _tidalToSpotifyTrack.Clear();
            _isrcToTidal.Clear();
            _isrcToSpotify.Clear();
            _tidalMisses.Clear();
            _spotifyMisses.Clear();
            _dirty = false;
        }
    }

    /// Synchronous O(1) lookup of an already-cached Spotify -> TIDAL match.
    public bool TryGetCachedTidalMatch(SpotifyTrackInfo sp, out Track? matched)
    {
        matched = null;
        if (sp == null) return false;
        string isrc = Format.NormalizeIsrc(sp.Isrc);

        lock (_gate)
        {
            if (_spotifyToTidal.TryGetValue(sp.Uri, out var byUri) && byUri.Track is { Id: > 0 })
            {
                matched = StampTidalTrack(byUri.Track, sp);
                return true;
            }
            if (isrc.Length > 0 && _isrcToTidal.TryGetValue(isrc, out var byIsrc) && byIsrc.Track is { Id: > 0 })
            {
                matched = StampTidalTrack(byIsrc.Track, sp);
                return true;
            }
        }
        return false;
    }

    /// Synchronous O(1) lookup of an already-cached TIDAL -> Spotify match.
    public bool TryGetCachedSpotifyMatch(Track tidalTrack, out SpotifyTrackInfo? matched)
    {
        matched = null;
        if (tidalTrack == null) return false;
        string isrc = Format.NormalizeIsrc(tidalTrack.Isrc);

        lock (_gate)
        {
            if (tidalTrack.Id > 0 && _tidalToSpotifyTrack.TryGetValue(tidalTrack.Id, out var byId))
            {
                matched = byId;
                return true;
            }
            if (isrc.Length > 0 && _isrcToSpotify.TryGetValue(isrc, out var byIsrc))
            {
                matched = byIsrc;
                return true;
            }
        }
        return false;
    }

    public bool TryGetCachedSpotifyUri(long tidalTrackId, out string spotifyUri)
    {
        spotifyUri = "";
        if (tidalTrackId <= 0) return false;
        lock (_gate)
        {
            if (_tidalToSpotifyUri.TryGetValue(tidalTrackId, out var uri) && !string.IsNullOrEmpty(uri))
            {
                spotifyUri = uri;
                return true;
            }
        }
        return false;
    }

    /// Records a verified bidirectional Spotify <-> ONDA track match (e.g. when an already-resolved ONDA track
    /// is added directly to a Spotify playlist) so downstream station sync avoids redundant catalog searches.
    public void RecordKnownPair(SpotifyTrackInfo sp, Track tidal)
    {
        if (sp == null || tidal == null || tidal.Id <= 0 || tidal.Unavailable || tidal.SpatialOnly || string.IsNullOrEmpty(sp.Uri))
            return;
        RecordBidirectionalMatch(sp, StampTidalTrack(tidal, sp));
    }

    /// Preserves already-matched ONDA tracks from an existing mirrored Radio station (by SpotifyUri or ISRC)
    /// so incremental diff sync only resolves genuinely new Spotify tracks.
    public int SeedKnownTidalTracks(IEnumerable<SpotifyTrackInfo> rawTracks, IEnumerable<Track>? existingStationTracks)
    {
        if (rawTracks == null || existingStationTracks == null) return 0;

        Dictionary<string, Track>? byUri = null;
        Dictionary<string, Track>? byIsrc = null;
        foreach (var existing in existingStationTracks)
        {
            if (existing is not { Id: > 0, Unavailable: false, SpatialOnly: false }) continue;
            if (!string.IsNullOrWhiteSpace(existing.SpotifyUri))
            {
                string normUri = SpotifyProtobuf.NormalizeTrackUri(existing.SpotifyUri);
                if (normUri.Length > 0)
                    (byUri ??= new(StringComparer.Ordinal)).TryAdd(normUri, existing);
            }
            string isrc = Format.NormalizeIsrc(existing.Isrc);
            if (isrc.Length > 0)
                (byIsrc ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(isrc, existing);
        }
        if (byUri == null && byIsrc == null) return 0;

        int seeded = 0;
        foreach (var sp in rawTracks)
        {
            if (sp == null || string.IsNullOrEmpty(sp.Uri) || TryGetCachedTidalMatch(sp, out _)) continue;
            Track? match = null;
            if (byUri != null && byUri.TryGetValue(sp.Uri, out var uriHit))
                match = uriHit;
            else if (byIsrc != null && Format.NormalizeIsrc(sp.Isrc) is { Length: > 0 } spIsrc &&
                     byIsrc.TryGetValue(spIsrc, out var isrcHit))
                match = isrcHit;
            if (match != null)
            {
                RecordBidirectionalMatch(sp, StampTidalTrack(match, sp));
                seeded++;
            }
        }
        return seeded;
    }

    /// Resolves a Spotify track to a playable ONDA/TIDAL FLAC Track using exact ISRC first,
    /// then strict normalized title + primary artist + ±4s duration + version-tag verification.
    public async Task<Track?> ResolveToTidalAsync(
        SpotifyTrackInfo sp,
        MixerApi api,
        CancellationToken ct = default)
    {
        var (track, _) = await ResolveToTidalDetailedAsync(sp, api, ct).ConfigureAwait(false);
        return track;
    }

    /// Resolves a Spotify track and reports whether failure was due to a transient error rather than confirmed unavailability.
    public Task<(Track? Track, bool TransientError)> ResolveToTidalDetailedAsync(
        SpotifyTrackInfo sp,
        MixerApi api,
        CancellationToken ct = default) =>
        ResolveToTidalDetailedInternalAsync(sp, api, bulkPaced: false, ct);

    private async Task<(Track? Track, bool TransientError)> ResolveToTidalDetailedInternalAsync(
        SpotifyTrackInfo sp,
        MixerApi api,
        bool bulkPaced,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sp);
        ArgumentNullException.ThrowIfNull(api);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (TryGetCachedTidalMatch(sp, out var cached))
                return (cached, false);

            if (IsRecentTidalMiss(sp.Uri))
                return (null, false);

            var dedupKey = (api, sp.Uri);
            Task<(Track? Track, bool TransientError)>? created = null;
            var task = _inFlightToTidal.GetOrAdd(dedupKey, _ =>
            {
                created = ResolveToTidalCoreAsync(sp, api, bulkPaced, ct);
                return created;
            });

            if (ReferenceEquals(task, created))
            {
                try
                {
                    return await task.ConfigureAwait(false);
                }
                finally
                {
                    _inFlightToTidal.TryRemove(new KeyValuePair<(MixerApi, string), Task<(Track?, bool)>>(dedupKey, task));
                }
            }

            try
            {
                var (sharedTrack, sharedTransient) = await task.WaitAsync(ct).ConfigureAwait(false);
                return (sharedTrack != null ? StampTidalTrack(sharedTrack, sp) : null, sharedTransient);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Initiator cancelled; retry against cache or launch our own lookup.
            }
        }
    }

    private async Task WaitForRateLimitCooldownAsync(CancellationToken ct)
    {
        long untilTicks = Volatile.Read(ref _rateLimitUntilTicks);
        if (untilTicks <= 0) return;
        long remaining = untilTicks - _utcNow().UtcTicks;
        if (remaining > 0)
            await _delayAsync(TimeSpan.FromTicks(remaining), ct).ConfigureAwait(false);
    }

    private void ExtendRateLimitCooldown(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return;
        long target = _utcNow().UtcTicks + delay.Ticks;
        while (true)
        {
            long current = Volatile.Read(ref _rateLimitUntilTicks);
            if (current >= target) return;
            if (Interlocked.CompareExchange(ref _rateLimitUntilTicks, target, current) == current)
                return;
        }
    }

    private async Task WaitForBulkSearchSlotAsync(CancellationToken ct)
    {
        long waitTicks = 0;
        while (true)
        {
            long now = _utcNow().UtcTicks;
            long prev = Volatile.Read(ref _nextBulkSlotTicks);
            long scheduled = Math.Max(now, prev);
            long next = scheduled + BulkSearchSpacingTicks;
            if (Interlocked.CompareExchange(ref _nextBulkSlotTicks, next, prev) == prev)
            {
                waitTicks = scheduled - now;
                break;
            }
        }
        if (waitTicks > 0)
            await _delayAsync(TimeSpan.FromTicks(waitTicks), ct).ConfigureAwait(false);
    }

    private async Task<List<Track>> SearchTidalWithRateLimitRetryAsync(
        MixerApi api,
        string query,
        bool bulkPaced,
        CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await WaitForRateLimitCooldownAsync(ct).ConfigureAwait(false);
            if (bulkPaced)
                await WaitForBulkSearchSlotAsync(ct).ConfigureAwait(false);

            try
            {
                return await api.Search(query, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests &&
                                                  attempt < RateLimitRetryDelays.Length &&
                                                  !ct.IsCancellationRequested)
            {
                TimeSpan backoff = RateLimitRetryDelays[attempt];
                ExtendRateLimitCooldown(backoff);
                await _delayAsync(backoff, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<(Track? Track, bool TransientError)> ResolveToTidalCoreAsync(
        SpotifyTrackInfo sp,
        MixerApi api,
        bool bulkPaced,
        CancellationToken ct)
    {
        string spIsrc = Format.NormalizeIsrc(sp.Isrc);
        string primaryArtist = ExtractPrimaryArtist(sp.Artist, sp.Artists);
        string searchQuery = BuildSearchQuery(sp.Title, primaryArtist);

        var candidates = new List<Track>();
        Track? winner = null;
        bool isrcLookupFailed = false;

        // Step 1 (ONDA catalog): /search/?s=<12-char-ISRC> routes directly to exact ISRC lookup on TIDAL.
        // Try exact ISRC first so ~95% of tracks resolve in 1 request regardless of title/artist formatting.
        if (!api.Personal && spIsrc.Length > 0)
        {
            try
            {
                var isrcHits = await SearchTidalWithRateLimitRetryAsync(api, spIsrc, bulkPaced, ct).ConfigureAwait(false);
                if (isrcHits.Count > 0)
                {
                    winner = FindExactIsrcMatch(isrcHits, spIsrc);
                    if (winner != null)
                    {
                        Track stampedIsrc = StampTidalTrack(winner, sp);
                        RecordBidirectionalMatch(sp, stampedIsrc);
                        return (stampedIsrc, false);
                    }
                    candidates.AddRange(isrcHits);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or HumanError or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return (null, true); // Transient network error — fail fast and do not record a 24h miss!
            }
        }

        // Step 2: Text search (primary path on Personal TIDAL bridge or fallback when exact ISRC had no playable hit).
        if (searchQuery.Length > 0)
        {
            try
            {
                var found = await SearchTidalWithRateLimitRetryAsync(api, searchQuery, bulkPaced, ct).ConfigureAwait(false);
                if (found.Count > 0)
                    candidates.AddRange(found.Where(h => candidates.All(c => c.Id != h.Id)));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or HumanError or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return (null, true); // Transient network error — do not record as a 24h miss!
            }
        }

        winner = FindExactIsrcMatch(candidates, spIsrc);

        // Personal TIDAL bridge fallback: if title/artist search missed, try one direct ISRC search.
        if (winner == null && api.Personal && spIsrc.Length > 0)
        {
            try
            {
                var isrcHits = await SearchTidalWithRateLimitRetryAsync(api, spIsrc, bulkPaced, ct).ConfigureAwait(false);
                if (isrcHits.Count > 0)
                {
                    winner = FindExactIsrcMatch(isrcHits, spIsrc);
                    if (winner == null)
                        candidates.AddRange(isrcHits.Where(h => candidates.All(c => c.Id != h.Id)));
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or HumanError or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                isrcLookupFailed = true;
            }
        }

        // Step 3: Strict metadata fallback (version tags + artist overlap + title match + duration check)
        winner ??= SelectBestTidalFallback(sp, candidates);

        if (winner != null)
        {
            Track stamped = StampTidalTrack(winner, sp);
            RecordBidirectionalMatch(sp, stamped);
            return (stamped, false);
        }

        if (isrcLookupFailed)
            return (null, true);

        RecordTidalMiss(sp.Uri);
        return (null, false);
    }

    /// Resolves a batch of Spotify tracks to ONDA/TIDAL tracks with bounded concurrency (max 4).
    /// Returns a list aligned 1:1 with the input order (null for tracks unavailable on ONDA/TIDAL).
    public async Task<List<Track?>> ResolveBatchToTidalAsync(
        IReadOnlyList<SpotifyTrackInfo> tracks,
        MixerApi api,
        Action<int, int, Track?>? onProgress = null,
        CancellationToken ct = default)
    {
        var (resolved, _) = await ResolveBatchToTidalDetailedAsync(tracks, api, onProgress, ct).ConfigureAwait(false);
        return resolved;
    }

    /// Resolves a batch of Spotify tracks and counts transient lookup errors separately from confirmed unavailability.
    public async Task<(List<Track?> Tracks, int TransientErrors)> ResolveBatchToTidalDetailedAsync(
        IReadOnlyList<SpotifyTrackInfo> tracks,
        MixerApi api,
        Action<int, int, Track?>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(api);
        if (tracks.Count == 0) return ([], 0);

        var results = new Track?[tracks.Count];
        int completed = 0;
        int transientErrors = 0;

        // Pass 1: handle cached hits & recent negative misses synchronously, and deduplicate identical URIs in the batch.
        var workGroups = new List<(SpotifyTrackInfo Rep, List<int> Indices)>();
        var groupByUri = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int index = 0; index < tracks.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var sp = tracks[index];
            if (TryGetCachedTidalMatch(sp, out var cached))
            {
                results[index] = cached;
                int doneCached = Interlocked.Increment(ref completed);
                onProgress?.Invoke(doneCached, tracks.Count, cached);
                continue;
            }
            if (IsRecentTidalMiss(sp.Uri))
            {
                results[index] = null;
                int doneMiss = Interlocked.Increment(ref completed);
                onProgress?.Invoke(doneMiss, tracks.Count, null);
                continue;
            }
            if (!string.IsNullOrEmpty(sp.Uri) && groupByUri.TryGetValue(sp.Uri, out var existingGroup))
            {
                existingGroup.Add(index);
            }
            else
            {
                var list = new List<int>(1) { index };
                if (!string.IsNullOrEmpty(sp.Uri))
                    groupByUri[sp.Uri] = list;
                workGroups.Add((sp, list));
            }
        }

        // Pass 1.5: shared server SQLite match-cache batch lookup (skipped in Personal/offline mode).
        // Client-side anti-poisoning validation verifies every cached hit against SpotifyTrackInfo before accepting.
        if (workGroups.Count > 0 && api.CanUseSharedMatchCache)
        {
            workGroups = await ResolveSharedMatchCacheGroupsAsync(
                workGroups, tracks, results, api,
                (hit) =>
                {
                    int doneHit = Interlocked.Increment(ref completed);
                    onProgress?.Invoke(doneHit, tracks.Count, hit);
                },
                ct).ConfigureAwait(false);
        }

        // Pass 2: bounded 4-worker loop with immediate cancellation on fatal auth failure.
        var newlyMatched = new ConcurrentQueue<(SpotifyTrackInfo Rep, Track Resolved)>();
        if (workGroups.Count > 0)
        {
            int cursor = -1;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken workCt = linkedCts.Token;
            SpotifyAuthException? fatalAuth = null;

            bool bulkPaced = workGroups.Count > BulkPacingThreshold;
            int workerCount = Math.Min(MaxParallelSearches, workGroups.Count);
            var workers = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    while (!workCt.IsCancellationRequested)
                    {
                        int slot = Interlocked.Increment(ref cursor);
                        if (slot >= workGroups.Count) break;
                        var (rep, indices) = workGroups[slot];
                        try
                        {
                            var (resolved, transient) = await ResolveToTidalDetailedInternalAsync(rep, api, bulkPaced, workCt).ConfigureAwait(false);
                            if (transient) Interlocked.Add(ref transientErrors, indices.Count);
                            if (resolved is { Id: > 0, Unavailable: false, SpatialOnly: false })
                                newlyMatched.Enqueue((rep, resolved));
                            foreach (int idx in indices)
                            {
                                Track? stamped = resolved != null ? StampTidalTrack(resolved, tracks[idx]) : null;
                                results[idx] = stamped;
                                int done = Interlocked.Increment(ref completed);
                                onProgress?.Invoke(done, tracks.Count, stamped);
                            }
                        }
                        catch (SpotifyAuthException ex) when (ex.RequiresReauth)
                        {
                            Interlocked.CompareExchange(ref fatalAuth, ex, null);
                            try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
                            throw;
                        }
                        catch (OperationCanceledException) when (workCt.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }, CancellationToken.None);
            }

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                if (fatalAuth != null) throw fatalAuth;
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                throw;
            }
            if (fatalAuth != null) throw fatalAuth;
        }

        // Pass 3: best-effort positive-only write-back of newly matched tracks to the shared server cache.
        if (api.CanUseSharedMatchCache && !newlyMatched.IsEmpty && !ct.IsCancellationRequested)
        {
            await StoreNewlyMatchedTracksAsync(newlyMatched, api, ct).ConfigureAwait(false);
        }

        return ([.. results], Volatile.Read(ref transientErrors));
    }

    internal static string BuildSharedUriKey(string? spotifyUri)
    {
        string id = Format.ParseSpotifyTrackId(spotifyUri);
        return id.Length == 22 ? "sp:uri:spotify:track:" + id : "";
    }

    internal static string BuildSharedIsrcKey(string? isrc)
    {
        string norm = Format.NormalizeIsrc(isrc);
        return norm.Length > 0 ? "sp:isrc:" + norm : "";
    }

    internal static bool IsValidSharedCacheHit(SpotifyTrackInfo sp, Track? candidate)
    {
        if (sp == null || candidate is not { Id: > 0, Unavailable: false, SpatialOnly: false })
            return false;
        if (string.IsNullOrWhiteSpace(candidate.Title))
            return false;

        string spIsrc = Format.NormalizeIsrc(sp.Isrc);
        string candIsrc = Format.NormalizeIsrc(candidate.Isrc);
        if (spIsrc.Length > 0 && candIsrc.Length > 0 &&
            string.Equals(spIsrc, candIsrc, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(sp.Title))
            return false;

        var srcTags = ExtractVersionTags(sp.Title);
        bool srcSuspiciousArtist = SuspiciousArtistRegex.IsMatch(sp.Artist);
        string srcTitle = NormalizeCoreTitle(sp.Title);
        var srcArtists = SplitNormalizedArtists(sp.Artist, sp.Artists);
        return TryScoreCandidate(
            srcTitle, srcArtists, srcTags, srcSuspiciousArtist, sp.Seconds,
            candidate.Title, candidate.Artist, null, candidate.Seconds,
            out _);
    }

    private async Task<List<(SpotifyTrackInfo Rep, List<int> Indices)>> ResolveSharedMatchCacheGroupsAsync(
        List<(SpotifyTrackInfo Rep, List<int> Indices)> workGroups,
        IReadOnlyList<SpotifyTrackInfo> allTracks,
        Track?[] results,
        MixerApi api,
        Action<Track> onHit,
        CancellationToken ct)
    {
        var uriKeyList = new List<string>(workGroups.Count);
        var uriSeen = new HashSet<string>(StringComparer.Ordinal);
        var isrcKeyList = new List<string>(workGroups.Count);
        var isrcSeen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (rep, _) in workGroups)
        {
            string uKey = BuildSharedUriKey(rep.Uri);
            if (uKey.Length > 0 && uriSeen.Add(uKey)) uriKeyList.Add(uKey);
            string iKey = BuildSharedIsrcKey(rep.Isrc);
            if (iKey.Length > 0 && isrcSeen.Add(iKey)) isrcKeyList.Add(iKey);
        }

        if (uriKeyList.Count == 0 && isrcKeyList.Count == 0)
            return workGroups;

        void AcceptGroup(SpotifyTrackInfo rep, List<int> indices, Track candidate)
        {
            Track stampedRep = StampTidalTrack(candidate, rep);
            RecordBidirectionalMatch(rep, stampedRep);
            foreach (int idx in indices)
            {
                Track stamped = StampTidalTrack(candidate, allTracks[idx]);
                results[idx] = stamped;
                onHit(stamped);
            }
        }

        // Small batches (<= 400 total keys): query URI + ISRC keys together in 1 HTTP call.
        if (uriKeyList.Count + isrcKeyList.Count <= MixerApi.MaxMatchCacheLookupBatch)
        {
            var combinedKeys = new List<string>(uriKeyList.Count + isrcKeyList.Count);
            combinedKeys.AddRange(uriKeyList);
            combinedKeys.AddRange(isrcKeyList);
            var (matches, _) = await api.LookupSharedMatchCacheDetailedAsync(combinedKeys, ct).ConfigureAwait(false);
            if (matches.Count == 0) return workGroups;

            var remaining = new List<(SpotifyTrackInfo Rep, List<int> Indices)>();
            foreach (var group in workGroups)
            {
                string uKey = BuildSharedUriKey(group.Rep.Uri);
                if (uKey.Length > 0 && matches.TryGetValue(uKey, out var uriCand) && IsValidSharedCacheHit(group.Rep, uriCand))
                {
                    AcceptGroup(group.Rep, group.Indices, uriCand);
                    continue;
                }
                string iKey = BuildSharedIsrcKey(group.Rep.Isrc);
                if (iKey.Length > 0 && matches.TryGetValue(iKey, out var isrcCand) && IsValidSharedCacheHit(group.Rep, isrcCand))
                {
                    AcceptGroup(group.Rep, group.Indices, isrcCand);
                    continue;
                }
                remaining.Add(group);
            }
            return remaining;
        }

        // Large batches (> 400 total keys): query sp:uri: keys first (<=2 HTTP calls for 500..800 tracks),
        // then query sp:isrc: keys ONLY for tracks that missed or failed URI validation.
        bool stage1Failed = false;
        var afterUri = workGroups;
        if (uriKeyList.Count > 0)
        {
            var (uriMatches, failed) = await api.LookupSharedMatchCacheDetailedAsync(uriKeyList, ct).ConfigureAwait(false);
            stage1Failed = failed;
            if (uriMatches.Count > 0)
            {
                var unresolved = new List<(SpotifyTrackInfo Rep, List<int> Indices)>();
                foreach (var group in workGroups)
                {
                    string uKey = BuildSharedUriKey(group.Rep.Uri);
                    if (uKey.Length > 0 && uriMatches.TryGetValue(uKey, out var uriCand) && IsValidSharedCacheHit(group.Rep, uriCand))
                    {
                        AcceptGroup(group.Rep, group.Indices, uriCand);
                    }
                    else
                    {
                        unresolved.Add(group);
                    }
                }
                afterUri = unresolved;
            }
        }

        if (afterUri.Count == 0 || stage1Failed)
            return afterUri;

        var fallbackIsrcKeys = new List<string>(afterUri.Count);
        var fallbackIsrcSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rep, _) in afterUri)
        {
            string iKey = BuildSharedIsrcKey(rep.Isrc);
            if (iKey.Length > 0 && fallbackIsrcSeen.Add(iKey)) fallbackIsrcKeys.Add(iKey);
        }
        if (fallbackIsrcKeys.Count == 0)
            return afterUri;

        var (isrcMatches, _) = await api.LookupSharedMatchCacheDetailedAsync(fallbackIsrcKeys, ct).ConfigureAwait(false);
        if (isrcMatches.Count == 0)
            return afterUri;

        var remainingAfterIsrc = new List<(SpotifyTrackInfo Rep, List<int> Indices)>();
        foreach (var group in afterUri)
        {
            string iKey = BuildSharedIsrcKey(group.Rep.Isrc);
            if (iKey.Length > 0 && isrcMatches.TryGetValue(iKey, out var isrcCand) && IsValidSharedCacheHit(group.Rep, isrcCand))
            {
                AcceptGroup(group.Rep, group.Indices, isrcCand);
            }
            else
            {
                remainingAfterIsrc.Add(group);
            }
        }
        return remainingAfterIsrc;
    }

    private static async Task StoreNewlyMatchedTracksAsync(
        ConcurrentQueue<(SpotifyTrackInfo Rep, Track Resolved)> newlyMatched,
        MixerApi api,
        CancellationToken ct)
    {
        var entries = new List<MixerApi.SharedMatchCacheEntry>(newlyMatched.Count * 2);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        while (newlyMatched.TryDequeue(out var item))
        {
            var (rep, resolved) = item;
            if (resolved is not { Id: > 0, Unavailable: false, SpatialOnly: false } ||
                string.IsNullOrWhiteSpace(resolved.Title))
                continue;

            string uKey = BuildSharedUriKey(rep.Uri);
            if (uKey.Length > 0 && seenKeys.Add(uKey))
                entries.Add(new MixerApi.SharedMatchCacheEntry(uKey, resolved));

            string isrc = Format.NormalizeIsrc(rep.Isrc) is { Length: > 0 } s ? s : Format.NormalizeIsrc(resolved.Isrc);
            string iKey = BuildSharedIsrcKey(isrc);
            if (iKey.Length > 0 && seenKeys.Add(iKey))
                entries.Add(new MixerApi.SharedMatchCacheEntry(iKey, resolved));
        }

        if (entries.Count > 0)
            await api.StoreSharedMatchCacheAsync(entries, ct).ConfigureAwait(false);
    }

    /// Reverse-resolves a TIDAL/ONDA Track to its corresponding Spotify track via Pathfinder v2
    /// ("isrc:<ISRC>" first, then strict normalized "<title> <primaryArtist>" fallback).
    /// Returns null when the track is not reliably available on Spotify.
    public async Task<SpotifyTrackInfo?> ResolveToSpotifyAsync(
        Track tidalTrack,
        SpotifyClient sp,
        CancellationToken ct = default)
    {
        var (track, _) = await ResolveToSpotifyDetailedAsync(tidalTrack, sp, ct).ConfigureAwait(false);
        return track;
    }

    /// Reverse-resolves a TIDAL/ONDA Track and reports whether failure was due to a transient error rather than confirmed unavailability.
    public async Task<(SpotifyTrackInfo? Track, bool TransientError)> ResolveToSpotifyDetailedAsync(
        Track tidalTrack,
        SpotifyClient sp,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tidalTrack);
        ArgumentNullException.ThrowIfNull(sp);

        string batchKey = SpotifyBatchKey(tidalTrack);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (TryGetCachedSpotifyMatch(tidalTrack, out var cached))
                return (cached, false);

            if (string.IsNullOrWhiteSpace(tidalTrack.SpotifyUri) && IsRecentSpotifyMiss(SpotifyMissKey(tidalTrack)))
                return (null, false);

            var dedupKey = (sp, batchKey);
            Task<(SpotifyTrackInfo? Track, bool TransientError)>? created = null;
            var task = _inFlightToSpotify.GetOrAdd(dedupKey, _ =>
            {
                created = ResolveToSpotifyCoreAsync(tidalTrack, sp, ct);
                return created;
            });

            if (ReferenceEquals(task, created))
            {
                try
                {
                    return await task.ConfigureAwait(false);
                }
                finally
                {
                    _inFlightToSpotify.TryRemove(new KeyValuePair<(SpotifyClient, string), Task<(SpotifyTrackInfo?, bool)>>(dedupKey, task));
                }
            }

            try
            {
                return await task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Initiator cancelled; retry against cache or start our own lookup.
            }
        }
    }

    private async Task<(SpotifyTrackInfo? Track, bool TransientError)> ResolveToSpotifyCoreAsync(
        Track tidalTrack,
        SpotifyClient sp,
        CancellationToken ct)
    {
        bool hadTransient = false;

        // If the Track already carries a SpotifyUri, hydrate directly via TRACK_V4!
        if (!string.IsNullOrWhiteSpace(tidalTrack.SpotifyUri))
        {
            string normUri = SpotifyProtobuf.NormalizeTrackUri(tidalTrack.SpotifyUri);
            if (normUri.Length > 0)
            {
                try
                {
                    var map = await sp.GetTracksMetadataAsync([normUri], ct).ConfigureAwait(false);
                    if (map.TryGetValue(normUri, out var hydrated))
                    {
                        if (tidalTrack.Id > 0) RecordBidirectionalMatch(hydrated, tidalTrack);
                        return (hydrated, false);
                    }
                }
                catch (SpotifyAuthException) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or HumanError or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    hadTransient = true; // Fall through to search below.
                }
            }
        }

        string missKey = SpotifyMissKey(tidalTrack);
        if (!hadTransient && IsRecentSpotifyMiss(missKey))
            return (null, false);

        string isrc = Format.NormalizeIsrc(tidalTrack.Isrc);

        // Step 1: Exact ISRC query on Pathfinder v2 searchTracks ("isrc:<ISRC>")
        if (isrc.Length > 0)
        {
            try
            {
                var isrcResults = await sp.SearchTracksAsync("isrc:" + isrc, limit: 5, ct).ConfigureAwait(false);
                if (isrcResults.Count > 0)
                {
                    var picked = PickBestIsrcSpotifyHit(tidalTrack, isrcResults) with { Isrc = isrc };
                    if (tidalTrack.Id > 0) RecordBidirectionalMatch(picked, tidalTrack);
                    else RecordIsrcToSpotify(isrc, picked);
                    return (picked, false);
                }
            }
            catch (SpotifyAuthException) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or HumanError or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return (null, true); // Transient network failure — do not cache negative miss
            }
        }

        // Step 2: Strict normalized "<title> <primaryArtist>" text fallback
        string primaryArtist = ExtractPrimaryArtist(tidalTrack.Artist, null);
        string query = BuildSearchQuery(tidalTrack.Title, primaryArtist);
        if (query.Length > 0)
        {
            try
            {
                var textResults = await sp.SearchTracksAsync(query, limit: 5, ct).ConfigureAwait(false);
                var strictWinner = SelectBestSpotifyFallback(tidalTrack, textResults);
                if (strictWinner != null)
                {
                    if (isrc.Length > 0 && string.IsNullOrEmpty(strictWinner.Isrc))
                        strictWinner = strictWinner with { Isrc = isrc };
                    if (tidalTrack.Id > 0) RecordBidirectionalMatch(strictWinner, tidalTrack);
                    else if (isrc.Length > 0) RecordIsrcToSpotify(isrc, strictWinner);
                    return (strictWinner, false);
                }
            }
            catch (SpotifyAuthException) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or HumanError or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return (null, true);
            }
        }

        if (hadTransient)
            return (null, true);

        RecordSpotifyMiss(missKey);
        return (null, false);
    }

    /// Reverse-resolves a batch of ONDA/TIDAL tracks to Spotify tracks with bounded concurrency (max 4).
    /// Returns a list aligned 1:1 with the input order (null for tracks not reliably found on Spotify).
    public async Task<List<SpotifyTrackInfo?>> ResolveBatchToSpotifyAsync(
        IReadOnlyList<Track> tracks,
        SpotifyClient sp,
        Action<int, int, SpotifyTrackInfo?>? onProgress = null,
        CancellationToken ct = default)
    {
        var (resolved, _) = await ResolveBatchToSpotifyDetailedAsync(tracks, sp, onProgress, ct).ConfigureAwait(false);
        return resolved;
    }

    /// Reverse-resolves a batch of ONDA/TIDAL tracks and counts transient errors separately from confirmed unavailability.
    public async Task<(List<SpotifyTrackInfo?> Tracks, int TransientErrors)> ResolveBatchToSpotifyDetailedAsync(
        IReadOnlyList<Track> tracks,
        SpotifyClient sp,
        Action<int, int, SpotifyTrackInfo?>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(sp);
        if (tracks.Count == 0) return ([], 0);

        var results = new SpotifyTrackInfo?[tracks.Count];
        int completed = 0;
        int transientErrors = 0;

        // Pass 1: fast synchronous cache & miss-cache resolution + batch deduplication.
        var workGroups = new List<(Track Rep, List<int> Indices)>();
        var groupByKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int index = 0; index < tracks.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var track = tracks[index];
            if (TryGetCachedSpotifyMatch(track, out var cached))
            {
                results[index] = cached;
                int doneCached = Interlocked.Increment(ref completed);
                onProgress?.Invoke(doneCached, tracks.Count, cached);
                continue;
            }
            if (string.IsNullOrWhiteSpace(track.SpotifyUri) && IsRecentSpotifyMiss(SpotifyMissKey(track)))
            {
                results[index] = null;
                int doneMiss = Interlocked.Increment(ref completed);
                onProgress?.Invoke(doneMiss, tracks.Count, null);
                continue;
            }
            string key = SpotifyBatchKey(track);
            if (groupByKey.TryGetValue(key, out var existingGroup))
            {
                existingGroup.Add(index);
            }
            else
            {
                var list = new List<int>(1) { index };
                groupByKey[key] = list;
                workGroups.Add((track, list));
            }
        }

        // Pass 2: bounded 4-worker loop with immediate cancellation on fatal SpotifyAuthException.
        if (workGroups.Count > 0)
        {
            int cursor = -1;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken workCt = linkedCts.Token;
            SpotifyAuthException? fatalAuth = null;

            int workerCount = Math.Min(MaxParallelSearches, workGroups.Count);
            var workers = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    while (!workCt.IsCancellationRequested)
                    {
                        int slot = Interlocked.Increment(ref cursor);
                        if (slot >= workGroups.Count) break;
                        var (rep, indices) = workGroups[slot];
                        try
                        {
                            var (resolved, transient) = await ResolveToSpotifyDetailedAsync(rep, sp, workCt).ConfigureAwait(false);
                            if (transient) Interlocked.Add(ref transientErrors, indices.Count);
                            foreach (int idx in indices)
                            {
                                results[idx] = resolved;
                                int done = Interlocked.Increment(ref completed);
                                onProgress?.Invoke(done, tracks.Count, resolved);
                            }
                        }
                        catch (SpotifyAuthException ex)
                        {
                            Interlocked.CompareExchange(ref fatalAuth, ex, null);
                            try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
                            throw;
                        }
                        catch (OperationCanceledException) when (workCt.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }, CancellationToken.None);
            }

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                if (fatalAuth != null) throw fatalAuth;
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                throw;
            }
            if (fatalAuth != null) throw fatalAuth;
        }

        return ([.. results], Volatile.Read(ref transientErrors));
    }

    private static string SpotifyBatchKey(Track t)
    {
        if (!string.IsNullOrWhiteSpace(t.SpotifyUri))
        {
            string norm = SpotifyProtobuf.NormalizeTrackUri(t.SpotifyUri);
            if (norm.Length > 0) return "uri:" + norm;
        }
        return SpotifyMissKey(t);
    }

    /// Converts a SpotifyTrackInfo into a WPF display Track using any cached TIDAL match if available,
    /// or a deterministic negative-ID placeholder Track so UI rows render immediately and resolve on click/play.
    public Track ToDisplayTrack(SpotifyTrackInfo sp)
    {
        TryGetCachedTidalMatch(sp, out var matched);
        return ToDisplayTrack(sp, matched);
    }

    /// Converts a SpotifyTrackInfo + optional matched TIDAL Track into an ONDA display Track.
    /// Matched tracks preserve their positive TIDAL Id and audio quality while stamping SpotifyUri/Isrc/AddedAt.
    /// Unresolved tracks receive a unique, deterministic negative Id (< 0) and validated Spotify artwork in Cover.
    public static Track ToDisplayTrack(SpotifyTrackInfo sp, Track? matchedTidal)
    {
        ArgumentNullException.ThrowIfNull(sp);
        if (matchedTidal is { Id: > 0 })
            return StampTidalTrack(matchedTidal, sp);

        string validCover = Format.SpotifyCoverUrl(sp.CoverUrl);
        ArtistCredit[]? credits = sp.Artists is { Length: > 0 } arr
            ? arr.Where(a => !string.IsNullOrWhiteSpace(a))
                 .Take(8)
                 .Select(a => new ArtistCredit(0, a))
                 .ToArray()
            : null;

        return new Track(
            Id: SyntheticTrackId(sp.Uri),
            Title: sp.Title,
            Artist: sp.Artist,
            Album: sp.Album,
            Cover: validCover,
            Seconds: sp.Seconds,
            Quality: "",
            AlbumId: 0)
        {
            Credits = credits is { Length: > 0 } ? credits : null,
            AddedAt = sp.AddedAt,
            Explicit = sp.Explicit,
            Isrc = sp.Isrc,
            SpotifyUri = sp.Uri,
            ExternalCover = validCover.Length > 0 ? validCover : null
        };
    }

    /// Computes a deterministic, unique negative Track.Id (< 0, never 0 or long.MinValue) for an unresolved Spotify URI.
    /// Ensures TrackTableBox multi-selection DistinctBy(t => t.Id) and playing-row highlight never collide.
    public static long SyntheticTrackId(string spotifyUri)
    {
        string key = string.IsNullOrWhiteSpace(spotifyUri) ? "spotify:track:unknown" : spotifyUri.Trim();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        ulong positive = (BinaryPrimitives.ReadUInt64BigEndian(hash) & 0x7FFF_FFFF_FFFF_FFFFUL) | 1UL;
        return -(long)positive;
    }

    private static Track StampTidalTrack(Track tidal, SpotifyTrackInfo sp)
    {
        bool isRealSpotify = Format.ParseSpotifyTrackId(sp.Uri).Length == 22;
        string validExternalCover = Format.SpotifyCoverUrl(sp.CoverUrl) is { Length: > 0 } spCover
            ? spCover
            : Format.AppleMusicCoverUrl(sp.CoverUrl);
        return tidal with
        {
            Cover = tidal.Cover.Length > 0 ? tidal.Cover : validExternalCover,
            SpotifyUri = isRealSpotify ? sp.Uri : tidal.SpotifyUri,
            Isrc = sp.Isrc ?? tidal.Isrc,
            ExternalCover = validExternalCover.Length > 0 ? validExternalCover : tidal.ExternalCover,
            AddedAt = sp.AddedAt ?? tidal.AddedAt
        };
    }

    private void RecordBidirectionalMatch(SpotifyTrackInfo sp, Track tidal)
    {
        if (tidal.Id <= 0 || string.IsNullOrEmpty(sp.Uri)) return;
        bool isRealSpotify = Format.ParseSpotifyTrackId(sp.Uri).Length == 22;
        string isrc = Format.NormalizeIsrc(sp.Isrc) is { Length: > 0 } s ? s : Format.NormalizeIsrc(tidal.Isrc);
        var entry = new SpotifyMatchEntry(sp.Uri, tidal.Id, isrc.Length > 0 ? isrc : null, tidal, DateTimeOffset.UtcNow);

        lock (_gate)
        {
            _spotifyToTidal[sp.Uri] = entry;
            if (isRealSpotify)
            {
                _tidalToSpotifyUri[tidal.Id] = sp.Uri;
                _tidalToSpotifyTrack[tidal.Id] = isrc.Length > 0 && string.IsNullOrEmpty(sp.Isrc) ? sp with { Isrc = isrc } : sp;
            }
            if (isrc.Length > 0)
            {
                _isrcToTidal[isrc] = entry;
                if (isRealSpotify)
                    _isrcToSpotify[isrc] = _tidalToSpotifyTrack[tidal.Id];
            }
            _tidalMisses.Remove(sp.Uri);
            if (isRealSpotify)
                _spotifyMisses.Remove(SpotifyMissKey(tidal));
            _dirty = true;
        }
    }

    private void RecordIsrcToSpotify(string isrc, SpotifyTrackInfo sp)
    {
        lock (_gate)
        {
            _isrcToSpotify[isrc] = sp;
            _dirty = true;
        }
    }

    private bool IsRecentTidalMiss(string spotifyUri)
    {
        lock (_gate)
        {
            if (!_tidalMisses.TryGetValue(spotifyUri, out var when)) return false;
            if (DateTimeOffset.UtcNow - when < NegativeMissTtl) return true;
            _tidalMisses.Remove(spotifyUri);
            return false;
        }
    }

    private void RecordTidalMiss(string spotifyUri)
    {
        lock (_gate)
        {
            _tidalMisses[spotifyUri] = DateTimeOffset.UtcNow;
            _dirty = true;
        }
    }

    private bool IsRecentSpotifyMiss(string key)
    {
        lock (_gate)
        {
            if (!_spotifyMisses.TryGetValue(key, out var when)) return false;
            if (DateTimeOffset.UtcNow - when < NegativeMissTtl) return true;
            _spotifyMisses.Remove(key);
            return false;
        }
    }

    private void RecordSpotifyMiss(string key)
    {
        lock (_gate)
        {
            _spotifyMisses[key] = DateTimeOffset.UtcNow;
            _dirty = true;
        }
    }

    private static string SpotifyMissKey(Track t)
    {
        if (t.Id > 0) return "tid:" + t.Id.ToString(CultureInfo.InvariantCulture);
        string isrc = Format.NormalizeIsrc(t.Isrc);
        if (isrc.Length > 0) return "isrc:" + isrc;
        return "txt:" + NormalizeCoreTitle(t.Title) + "|" + NormalizeText(t.Artist);
    }

    private static Track? FindExactIsrcMatch(List<Track> candidates, string normalizedIsrc)
    {
        if (normalizedIsrc.Length == 0 || candidates.Count == 0) return null;
        return candidates
            .Where(c => c.Id > 0 && !c.Unavailable && !c.SpatialOnly &&
                        string.Equals(Format.NormalizeIsrc(c.Isrc), normalizedIsrc, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => QualityRank(c.Quality))
            .ThenByDescending(c => c.StreamConfirmed)
            .ThenByDescending(c => c.Popularity)
            .FirstOrDefault();
    }

    private static Track? SelectBestTidalFallback(SpotifyTrackInfo sp, List<Track> candidates)
    {
        if (candidates.Count == 0) return null;
        var srcTags = ExtractVersionTags(sp.Title);
        bool srcSuspiciousArtist = SuspiciousArtistRegex.IsMatch(sp.Artist);
        string srcTitle = NormalizeCoreTitle(sp.Title);
        var srcArtists = SplitNormalizedArtists(sp.Artist, sp.Artists);
        int srcSec = sp.Seconds;

        Track? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (var cand in candidates)
        {
            if (cand.Id <= 0 || cand.Unavailable || cand.SpatialOnly) continue;
            if (!TryScoreCandidate(
                srcTitle, srcArtists, srcTags, srcSuspiciousArtist, srcSec,
                cand.Title, cand.Artist, null, cand.Seconds,
                out double score))
                continue;

            score += QualityRank(cand.Quality) * 0.08 + (cand.StreamConfirmed ? 0.05 : 0);
            if (score > bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }
        return best;
    }

    private static SpotifyTrackInfo PickBestIsrcSpotifyHit(Track tidal, List<SpotifyTrackInfo> hits)
    {
        if (hits.Count == 1) return hits[0];
        string srcTitle = NormalizeCoreTitle(tidal.Title);
        return hits
            .OrderByDescending(h => string.Equals(NormalizeCoreTitle(h.Title), srcTitle, StringComparison.Ordinal) ? 2 : 0)
            .ThenBy(h => tidal.Seconds > 0 && h.Seconds > 0 ? Math.Abs(h.Seconds - tidal.Seconds) : 0)
            .First();
    }

    private static SpotifyTrackInfo? SelectBestSpotifyFallback(Track tidal, List<SpotifyTrackInfo> candidates)
    {
        if (candidates.Count == 0) return null;
        var srcTags = ExtractVersionTags(tidal.Title);
        bool srcSuspiciousArtist = SuspiciousArtistRegex.IsMatch(tidal.Artist);
        string srcTitle = NormalizeCoreTitle(tidal.Title);
        var srcArtists = SplitNormalizedArtists(tidal.Artist, null);
        int srcSec = tidal.Seconds;

        SpotifyTrackInfo? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (var cand in candidates)
        {
            if (!TryScoreCandidate(
                srcTitle, srcArtists, srcTags, srcSuspiciousArtist, srcSec,
                cand.Title, cand.Artist, cand.Artists, cand.Seconds,
                out double score))
                continue;

            if (score > bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }
        return best;
    }

    private static bool TryScoreCandidate(
        string srcTitle,
        List<string> srcArtists,
        HashSet<string> srcTags,
        bool srcSuspiciousArtist,
        int srcSec,
        string candRawTitle,
        string candRawArtist,
        string[]? candArtistArray,
        int candSec,
        out double score)
    {
        score = 0;

        // 1. Duration gate: allow up to ±7s only when normalized title + artist are near-exact,
        //    otherwise require ±4s when both durations are known.
        int durationDelta = 0;
        if (srcSec > 0 && candSec > 0)
        {
            durationDelta = Math.Abs(srcSec - candSec);
            if (durationDelta > MaxExactMetaDurationDeltaSeconds) return false;
        }

        // 2. Version-tag gate: never confuse original studio track with karaoke/tribute/cover/live/remix/acoustic/spedup/slowed.
        if (!srcSuspiciousArtist && SuspiciousArtistRegex.IsMatch(candRawArtist))
            return false;

        var candTags = ExtractVersionTags(candRawTitle);
        if (!srcTags.SetEquals(candTags))
            return false;

        // 3. Primary artist overlap gate.
        var candArtists = SplitNormalizedArtists(candRawArtist, candArtistArray);
        double artistScore = ComputeArtistSimilarity(srcArtists, candArtists);
        if (artistScore < 0.65)
            return false;

        // 4. Normalized core title match gate.
        string candTitle = NormalizeCoreTitle(candRawTitle);
        double titleScore = ComputeTitleSimilarity(srcTitle, candTitle);
        if (titleScore < 0.85)
            return false;

        if (durationDelta > MaxDurationDeltaSeconds && (titleScore < 0.95 || artistScore < 0.90))
            return false;

        score = titleScore * 5.0 + artistScore * 3.0 - durationDelta * 0.25;
        return true;
    }

    private static HashSet<string> ExtractVersionTags(string title)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(title)) return tags;
        foreach (var (tag, regex) in VersionTagRules)
        {
            if (regex.IsMatch(title))
                tags.Add(tag);
        }
        return tags;
    }

    private static double ComputeArtistSimilarity(List<string> srcArtists, List<string> candArtists)
    {
        if (srcArtists.Count == 0 || candArtists.Count == 0) return 0;

        string primary = srcArtists[0];
        foreach (string ca in candArtists)
        {
            if (string.Equals(primary, ca, StringComparison.Ordinal))
                return 1.0;
        }

        // Check primary artist token overlap against every candidate artist.
        var primaryTokens = Tokenize(primary);
        double best = 0;
        foreach (string ca in candArtists)
        {
            var candTokens = Tokenize(ca);
            double sim = TokenOverlap(primaryTokens, candTokens);
            if (sim > best) best = sim;
        }
        if (best >= 0.65) return best;

        // Fallback: check union of all artist tokens (handles "Artist A & Artist B" ordering flips).
        var allSrc = srcArtists.SelectMany(Tokenize).ToHashSet(StringComparer.Ordinal);
        var allCand = candArtists.SelectMany(Tokenize).ToHashSet(StringComparer.Ordinal);
        int shared = allSrc.Count(allCand.Contains);
        if (shared == 0) return 0;
        double recall = (double)shared / Math.Max(1, primaryTokens.Count);
        return Math.Min(0.9, recall * 0.85);
    }

    private static double ComputeTitleSimilarity(string srcTitle, string candTitle)
    {
        if (srcTitle.Length == 0 || candTitle.Length == 0) return 0;
        if (string.Equals(srcTitle, candTitle, StringComparison.Ordinal)) return 1.0;

        var srcTokens = Tokenize(srcTitle);
        var candTokens = Tokenize(candTitle);
        if (srcTokens.Count == 0 || candTokens.Count == 0) return 0;

        int shared = srcTokens.Count(candTokens.Contains);
        if (shared == 0) return 0;

        double jaccard = (double)shared / (srcTokens.Count + candTokens.Count - shared);
        if (jaccard >= 0.85) return jaccard;

        // Allow exact prefix/containment when only one minor trailing token differs (e.g. "Pt. 1")
        double containment = (double)shared / Math.Min(srcTokens.Count, candTokens.Count);
        int tokenDiff = Math.Abs(srcTokens.Count - candTokens.Count);
        if (containment >= 0.99 && tokenDiff <= 1 && Math.Min(srcTokens.Count, candTokens.Count) >= 2)
            return 0.88;

        return jaccard;
    }

    private static double TokenOverlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        int shared = a.Count(b.Contains);
        if (shared == 0) return 0;
        double jaccard = (double)shared / (a.Count + b.Count - shared);
        double contain = (double)shared / Math.Min(a.Count, b.Count);
        return Math.Max(jaccard, contain * 0.9);
    }

    private static string BuildSearchQuery(string title, string primaryArtist)
    {
        string cleanTitle = FeatSuffixRegex.Replace(title ?? "", "");
        cleanTitle = NoiseEditionRegex.Replace(cleanTitle, "").Trim();
        if (cleanTitle.Length == 0) cleanTitle = (title ?? "").Trim();

        string cleanArtist = (primaryArtist ?? "").Trim();
        string combined = cleanArtist.Length > 0 ? $"{cleanTitle} {cleanArtist}" : cleanTitle;
        return combined.Length > 120 ? combined[..120].Trim() : combined;
    }

    private static string ExtractPrimaryArtist(string artistDisplay, string[]? artists)
    {
        if (artists is { Length: > 0 } && !string.IsNullOrWhiteSpace(artists[0]))
            return artists[0].Trim();
        if (string.IsNullOrWhiteSpace(artistDisplay)) return "";
        int comma = artistDisplay.IndexOf(',');
        return comma > 0 ? artistDisplay[..comma].Trim() : artistDisplay.Trim();
    }

    private static List<string> SplitNormalizedArtists(string artistDisplay, string[]? artists)
    {
        var list = new List<string>(4);
        void AddRaw(string raw)
        {
            foreach (string part in Regex.Split(raw, @"\s*(?:,|&|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b|\bx\b|\band\b)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                string norm = NormalizeText(part);
                if (norm.Length > 0 && !list.Contains(norm, StringComparer.Ordinal))
                    list.Add(norm);
            }
        }

        if (artists is { Length: > 0 })
        {
            foreach (string a in artists)
                if (!string.IsNullOrWhiteSpace(a)) AddRaw(a);
        }
        if (list.Count == 0 && !string.IsNullOrWhiteSpace(artistDisplay))
            AddRaw(artistDisplay);
        return list;
    }

    internal static string NormalizeCoreTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        string stripped = FeatSuffixRegex.Replace(title, "");
        stripped = NoiseEditionRegex.Replace(stripped, "");
        return NormalizeText(stripped);
    }

    internal static string NormalizeText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        string decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        bool prevSpace = true;
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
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
        return sb.ToString().Trim();
    }

    private static HashSet<string> Tokenize(string normalized)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(normalized)) return set;
        foreach (string tok in normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            set.Add(tok);
        return set;
    }

    private static int QualityRank(string? quality) => (quality ?? "").Trim().ToUpperInvariant() switch
    {
        "HI_RES_LOSSLESS" or "HI_RES" or "HIRES_LOSSLESS" => 4,
        "LOSSLESS" => 3,
        "HIGH" => 2,
        "LOW" => 1,
        _ => 0
    };
}
