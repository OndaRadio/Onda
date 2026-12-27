using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RadioMixer.Services;

internal sealed record PendingPages(int Received, string Filter, bool Shuffle,
    string? SortBy = null, bool Descending = false, string? Language = null);

// The queue already contains the tracks. A small header lets us identify the
// source after a restart without storing a second copy of a large library.
internal sealed record SessionPlaylist(string Id, ListKind Kind, string Title, string Cover, int Total, string Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FavoritesAccount = null)
{
    internal static SessionPlaylist? Capture(Mix? list, string? favoritesAccount = null) => list is null ? null :
        new(list.Id, list.Kind, list.Title, list.Cover, list.Total, list.Description, favoritesAccount);

    internal Mix? Restore(List<Track> order)
    {
        if (string.IsNullOrEmpty(Id) || Title == null || Cover == null || Description == null ||
            !Enum.IsDefined(Kind) || Total < 0) return null;
        return new Mix(Id, Title, Cover, Math.Max(Total, order.Count), [.. order], Kind, Description);
    }
}

// Desktop metadata only. Online audio uses the current profile. A local ID
// must be rebound to the device's music index before it can be played.
internal sealed record PlaybackSession(
    List<Track> Queue, int Index, long PositionMs, long DurationMs, bool Playing,
    bool Repeat, bool DjMix, long[]? OriginalOrder, SessionPlaylist? Source = null,
    PendingPages? More = null, bool? Shuffle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<int, DateTimeOffset?>? DuplicateDates = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SelectedSlot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long[]? RecentShuffleIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool QueueTrimmed = false)
{
    internal const int QueueLimit = 50_000;
    private const int FileLimit = 32_000_000;
    private const int RecentShuffleLimit = 512;

    internal static PlaybackSession? Read(string file)
    {
        var session = Workspace.TryRead<PlaybackSession>(file, FileLimit);
        if (session is not { Queue.Count: > 0 and <= QueueLimit, Index: >= 0, PositionMs: >= 0 } ||
            session.Index >= session.Queue.Count ||
            (session.DurationMs <= session.PositionMs && (session.PositionMs != 0 || session.DurationMs != 0)) ||
            session.DurationMs > PlaybackBuffer.FullSecondsLimit * 1000L ||
            session.OriginalOrder is { Length: > QueueLimit } ||
            session.RecentShuffleIds is { Length: > RecentShuffleLimit } ||
            session.DuplicateDates is { } dates && (session.OriginalOrder is not { } order ||
                dates.Count > order.Length || dates.Keys.Any(i => i < 0 || i >= order.Length)) ||
            session.Queue.Any(t => t is not { Title: not null, Artist: not null, Album: not null,
                Cover: not null, Quality: not null, Seconds: >= 0 and <= 86400 } ||
                t.Id <= 0 && (!Track.IsLocalId(t.Id) || !string.IsNullOrEmpty(t.SpotifyUri))) ||
            session.SelectedSlot is int slot && (session.OriginalOrder is not { } slots ||
                slot < 0 || slot >= slots.Length || slots[slot] != session.Queue[session.Index].Id)) return null;
        return session.RepairLegacyShuffle();
    }

    // Trust only IDs from the saved queue. The index supplies the entire local
    // row, including its path, artwork, availability and current metadata.
    internal PlaybackSession? BindLocalTracks(List<Track> library)
    {
        var indexed = new Dictionary<long, Track>(library.Count);
        foreach (var song in library)
            if (song.IsLocal && Track.IsLocalId(song.Id) && !song.Unavailable)
                indexed.TryAdd(song.Id, song);

        var rows = new List<Track>(Queue.Count);
        int cursor = 0;
        for (int i = 0; i < Queue.Count; i++)
        {
            if (i == Index) cursor = rows.Count;
            var row = Queue[i];
            if (row.Id > 0) rows.Add(row);
            else if (indexed.TryGetValue(row.Id, out var local))
                rows.Add(local with { }); // Duplicate occurrences have independent cursors.
        }
        if (rows.Count == 0) return null;
        if (cursor < rows.Count && rows[cursor].Id == Queue[Index].Id)
            return this with { Queue = rows, Index = cursor };

        // The bookmarked file disappeared. Select its successor paused without
        // applying the previous track's time or shuffle occurrence to it.
        cursor = Math.Min(cursor, rows.Count - 1);
        return this with { Queue = rows, Index = cursor, SelectedSlot = null, Playing = false,
            PositionMs = 0, DurationMs = rows[cursor].Seconds * 1000L };
    }

    // Older builds could save shuffle OFF with a single middle row pinned
    // ahead of the ordered playlist. Repair only that exact permutation.
    private PlaybackSession RepairLegacyShuffle()
    {
        if (Shuffle != false || DjMix || Source == null || Index != 0 ||
            OriginalOrder is not { Length: > 1 } order || order.Length != Queue.Count) return this;
        var current = Queue[0];
        int position = Array.IndexOf(order, current.Id);
        if (position <= 0 || Array.LastIndexOf(order, current.Id) != position) return this;
        for (int i = 1; i < Queue.Count; i++)
            if (Queue[i].Id != order[i <= position ? i - 1 : i]) return this;
        Queue.RemoveAt(0);
        Queue.Insert(position, current);
        return this with { Index = position, OriginalOrder = null, DuplicateDates = null, SelectedSlot = null };
    }

    internal void Write(string file)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, Workspace.CompactJson);
        if (bytes.Length > FileLimit)
        {
            // Keep at least the playing track when a large queue has oversized metadata.
            long[]? recent = RecentShuffleIds is { Length: > 60 } ids ? ids[^60..] : RecentShuffleIds;
            var single = this with { Queue = [Queue[Index]], Index = 0, OriginalOrder = null, DuplicateDates = null, SelectedSlot = null, More = null, RecentShuffleIds = recent };
            bytes = JsonSerializer.SerializeToUtf8Bytes(single, Workspace.CompactJson);
        }
        Workspace.AtomicWrite(file, bytes);
    }

    // Shuffle can keep only the selected occurrence of a repeated recording.
    // Store dates by source position, including an explicitly undated copy.
    internal static Dictionary<int, DateTimeOffset?>? CaptureDuplicateDates(Track[]? order)
    {
        if (order is not { Length: > 1 } || !order.Any(t => t.AddedAt.HasValue)) return null;
        var first = new Dictionary<long, int>(order.Length);
        Dictionary<int, DateTimeOffset?>? dates = null;
        for (int i = 0; i < order.Length; i++)
        {
            if (first.TryAdd(order[i].Id, i)) continue;
            int previous = first[order[i].Id];
            dates ??= [];
            dates[previous] = order[previous].AddedAt;
            dates[i] = order[i].AddedAt;
        }
        return dates;
    }

    internal List<Track> RestoreOriginalOrder()
    {
        if (OriginalOrder is not { Length: > 0 }) return [.. Queue];
        // A shuffled queue can contain fewer rows than the playlist, and
        // manual additions do not belong to the source playlist. Keep the
        // original positions of repeated IDs instead of grouping them.
        var first = new Dictionary<long, Track>();
        var repeated = new Dictionary<long, Queue<Track>>();
        foreach (var row in Queue)
        {
            if (first.TryAdd(row.Id, row)) continue;
            // Each occurrence can have its own playlist addition date.
            if (!repeated.TryGetValue(row.Id, out var copies))
                repeated[row.Id] = copies = new Queue<Track>([first[row.Id]]);
            copies.Enqueue(row);
        }
        var order = new List<Track>(OriginalOrder.Length);
        for (int i = 0; i < OriginalOrder.Length; i++)
        {
            long id = OriginalOrder[i];
            if (!first.TryGetValue(id, out var row)) continue;
            if (repeated.TryGetValue(id, out var copies) && copies.TryDequeue(out var copy)) row = copy;
            if (DuplicateDates != null && DuplicateDates.TryGetValue(i, out var date) && row.AddedAt != date)
                row = row with { AddedAt = date };
            // Only this slot may share the playing object if identical rows
            // collapsed into one during shuffle.
            if (i == SelectedSlot) row = Queue[Index];
            else if (SelectedSlot != null && ReferenceEquals(row, Queue[Index])) row = row with { };
            order.Add(row);
        }
        return order;
    }
}

internal interface IShuffleRng
{
    ulong NextU64();
    int NextIndex(int bound);
    double NextUnitDouble();
}

// Deterministic 64-bit SplitMix64 PRNG — bit-identical to C++ SplitMix64Rng for cross-language parity checks.
internal sealed class SplitMix64Rng(ulong seed = 0x9E3779B97F4A7C15UL) : IShuffleRng
{
    private ulong _state = seed;

    public ulong NextU64()
    {
        unchecked
        {
            _state += 0x9E3779B97F4A7C15UL;
            ulong z = _state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    public int NextIndex(int bound)
    {
        if (bound <= 1) return 0;
        ulong b = (ulong)bound;
        ulong threshold = unchecked(0UL - b) % b;
        while (true)
        {
            ulong r = NextU64();
            if (r >= threshold) return (int)(r % b);
        }
    }

    public double NextUnitDouble() => (NextU64() >> 11) * (1.0 / 9007199254740992.0);
}

// High-entropy CSPRNG backed by System.Security.Cryptography.RandomNumberGenerator (Windows BCryptGenRandom).
internal sealed class CsprngShuffleRng : IShuffleRng
{
    private readonly ulong[] _buf = new ulong[64];
    private int _pos = 64;

    public ulong NextU64()
    {
        if (_pos >= _buf.Length)
        {
            RandomNumberGenerator.Fill(MemoryMarshal.AsBytes(_buf.AsSpan()));
            _pos = 0;
        }
        return _buf[_pos++];
    }

    public int NextIndex(int bound)
    {
        if (bound <= 1) return 0;
        ulong b = (ulong)bound;
        ulong threshold = unchecked(0UL - b) % b;
        while (true)
        {
            ulong r = NextU64();
            if (r >= threshold) return (int)(r % b);
        }
    }

    public double NextUnitDouble() => (NextU64() >> 11) * (1.0 / 9007199254740992.0);
}

internal readonly record struct ShuffleEntry(long Id, string Artist, string Album, string SongKey);

// Unified SmartShuffle core — exact algorithmic parity with the native plugin PlaybackOrder SmartShuffle.
// Stage 1: Cross-deck anti-repeat partitioning (sliding window min(30, N/2) + deferred mid-cycle recents).
// Stage 2A: Unbiased CSPRNG Fisher-Yates + proportional stratified artist & within-artist album spread.
// Stage 2B: Sliding-window artist (8) / album (4) / song-key (12) conflict repair + EDF deadline guarantee.
internal static class SmartShuffle
{
    internal const int MaxAntiRepeatWindow = 30;
    internal const int ArtistCooldown = 8;
    internal const int AlbumCooldown = 4;
    internal const int SongKeyCooldown = 12;
    private const int LocalRepairWindow = 64;

    private static readonly string[] EditionWords =
    [
        "remix", "remaster", "radio", "edit", "version", "single", "live",
        "acoustic", "clean", "explicit", "bonus", "deluxe", "extended",
        "instrumental", "sped up", "slowed", "feat", "ft ", "from ", "mono",
        "stereo", "original", "mix", "dub", "club", "vip", "session",
        "demo", "anniversary", "reissue", "soundtrack", "mixtape", "rework"
    ];

    private static readonly string[] FeatTokens = [" feat ", " ft ", " featuring "];

    internal static int AntiRepeatWindow(int playlistSize) =>
        playlistSize <= 1 ? 0 : Math.Min(MaxAntiRepeatWindow, playlistSize / 2);

    internal static string NormalizeWords(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        bool prevSpace = true;
        foreach (char c in text)
        {
            if (c >= 0x80)
            {
                sb.Append(c);
                prevSpace = false;
            }
            else if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                prevSpace = false;
            }
            else
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
        }
        while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    internal static string NormalizePrimaryArtist(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        int comma = raw.IndexOf(',');
        string head = comma < 0 ? raw : raw[..comma];
        string norm = NormalizeWords(head);
        return norm == "unknown artist" ? "" : norm;
    }

    internal static string PrimaryArtistRaw(Track track) =>
        track.Credits is { Length: > 0 } credits && !string.IsNullOrWhiteSpace(credits[0].Name)
            ? credits[0].Name
            : track.Artist;

    internal static string PrimaryArtistKey(Track track) =>
        NormalizePrimaryArtist(PrimaryArtistRaw(track));

    internal static string NormalizeAlbumKey(long albumId, string? albumTitle)
    {
        string norm = NormalizeWords(albumTitle);
        if (norm.Length > 0) return norm;
        if (albumId > 0) return "#" + albumId;
        return "";
    }

    internal static string AlbumKey(Track track) =>
        NormalizeAlbumKey(track.AlbumId, track.Album);

    private static bool ContainsEditionKeyword(string lowerSuffix)
    {
        foreach (string kw in EditionWords)
            if (lowerSuffix.Contains(kw, StringComparison.Ordinal)) return true;
        for (int i = 0; i + 4 <= lowerSuffix.Length; i++)
        {
            if (((lowerSuffix[i] == '1' && lowerSuffix[i + 1] == '9') ||
                 (lowerSuffix[i] == '2' && lowerSuffix[i + 1] == '0')) &&
                char.IsAsciiDigit(lowerSuffix[i + 2]) &&
                char.IsAsciiDigit(lowerSuffix[i + 3]))
                return true;
        }
        return false;
    }

    private static string StripTitleVariants(string title)
    {
        var stripped = new StringBuilder(title.Length);
        int parenDepth = 0, bracketDepth = 0;
        foreach (char c in title)
        {
            if (c == '(') { parenDepth++; continue; }
            if (c == ')') { if (parenDepth > 0) parenDepth--; continue; }
            if (c == '[') { bracketDepth++; continue; }
            if (c == ']') { if (bracketDepth > 0) bracketDepth--; continue; }
            if (parenDepth == 0 && bracketDepth == 0) stripped.Append(c);
        }

        string s = stripped.ToString();
        int dashPos = s.IndexOf(" - ", StringComparison.Ordinal);
        if (dashPos > 0)
        {
            string suffixLower = NormalizeWords(s[(dashPos + 3)..]);
            if (ContainsEditionKeyword(suffixLower)) s = s[..dashPos];
        }

        string norm = NormalizeWords(s);
        foreach (string tok in FeatTokens)
        {
            int pos = norm.IndexOf(tok, StringComparison.Ordinal);
            if (pos > 0) norm = norm[..pos].TrimEnd(' ');
        }

        return norm.Length > 0 ? norm : NormalizeWords(title);
    }

    internal static string NormalizeTrackKey(string? title, string? primaryArtist)
    {
        string normArtist = NormalizeWords(primaryArtist).Replace('|', ' ');
        string normTitle = StripTitleVariants(title ?? "").Replace('|', ' ');
        return normArtist + "::" + normTitle;
    }

    internal static ShuffleEntry EntryOf(Track track)
    {
        string rawArtist = PrimaryArtistRaw(track);
        return new ShuffleEntry(
            track.Id,
            NormalizePrimaryArtist(rawArtist),
            AlbumKey(track),
            NormalizeTrackKey(track.Title, rawArtist));
    }

    internal static List<Track> Shuffle(
        IEnumerable<Track> tracks,
        IReadOnlyList<Track>? preceding = null,
        IReadOnlyList<long>? recentOrderedIds = null,
        IReadOnlySet<string>? recentSongKeys = null,
        IShuffleRng? rng = null)
    {
        var list = tracks.DistinctBy(t => t.Id).ToList();
        if (list.Count <= 1) return list;

        var entries = new ShuffleEntry[list.Count];
        for (int i = 0; i < list.Count; i++) entries[i] = EntryOf(list[i]);

        List<string>? recentArtists = null;
        List<string>? recentAlbums = null;
        long lastId = 0;
        string lastKey = "";

        if (preceding is { Count: > 0 })
        {
            recentArtists = new List<string>(Math.Min(preceding.Count, ArtistCooldown));
            int aStart = Math.Max(0, preceding.Count - ArtistCooldown);
            for (int i = aStart; i < preceding.Count; i++)
            {
                string ak = PrimaryArtistKey(preceding[i]);
                if (ak.Length > 0) recentArtists.Add(ak);
            }
            recentAlbums = new List<string>(Math.Min(preceding.Count, AlbumCooldown));
            int bStart = Math.Max(0, preceding.Count - AlbumCooldown);
            for (int i = bStart; i < preceding.Count; i++)
            {
                string bk = AlbumKey(preceding[i]);
                if (bk.Length > 0) recentAlbums.Add(bk);
            }
            var tail = preceding[^1];
            lastId = tail.Id;
            lastKey = NormalizeTrackKey(tail.Title, PrimaryArtistRaw(tail));
        }
        else if (recentOrderedIds is { Count: > 0 })
        {
            lastId = recentOrderedIds[^1];
        }

        int[] order = BuildDeckIndices(
            entries,
            recentOrderedIds,
            recentIdSet: null,
            recentSongKeys,
            recentArtists,
            recentAlbums,
            lastId,
            lastKey,
            rng ?? new CsprngShuffleRng());

        var result = new List<Track>(order.Length);
        for (int i = 0; i < order.Length; i++) result.Add(list[order[i]]);
        return result;
    }

    internal static Track PickStart(
        IReadOnlyList<Track> tracks,
        IReadOnlyList<Track>? preceding = null,
        IReadOnlyList<long>? recentOrderedIds = null,
        IReadOnlySet<string>? recentSongKeys = null,
        IShuffleRng? rng = null)
    {
        if (tracks.Count == 0) throw new ArgumentException("Track list must not be empty.", nameof(tracks));
        if (tracks.Count == 1) return tracks[0];

        rng ??= new CsprngShuffleRng();
        int n = tracks.Count;
        int window = AntiRepeatWindow(n);

        // Compute recency ranks from recentOrderedIds (oldest -> newest)
        var recencyRank = new Dictionary<long, int>();
        int maxRank = 0;
        if (recentOrderedIds != null)
        {
            for (int i = 0; i < recentOrderedIds.Count; i++)
            {
                long id = recentOrderedIds[i];
                if (id > 0)
                {
                    int r = i + 1;
                    recencyRank[id] = r;
                    if (r > maxRank) maxRank = r;
                }
            }
        }
        string? lastArtist = null;
        string? lastAlbum = null;
        long lastId = 0;
        if (preceding is { Count: > 0 })
        {
            var tail = preceding[^1];
            lastId = tail.Id;
            if (lastId > 0) recencyRank[lastId] = ++maxRank;
            lastArtist = PrimaryArtistKey(tail);
            if (lastArtist.Length == 0) lastArtist = null;
            lastAlbum = AlbumKey(tail);
            if (lastAlbum.Length == 0) lastAlbum = null;
        }

        // Partition into fresh vs recent matching BuildDeckIndices Tier 0 logic
        var fresh = new List<int>(n);
        var recent = new List<(int Rank, int Index)>(n);
        for (int i = 0; i < n; i++)
        {
            var t = tracks[i];
            bool inIds = recencyRank.TryGetValue(t.Id, out int rank);
            bool inKeys = !inIds && recentSongKeys != null && recentSongKeys.Count > 0 &&
                          recentSongKeys.Contains(NormalizeTrackKey(t.Title, PrimaryArtistRaw(t)));
            if (inIds || inKeys) recent.Add((inIds ? rank : 1, i));
            else fresh.Add(i);
        }

        List<int> eligible;
        if (fresh.Count > 0)
        {
            eligible = fresh;
        }
        else if (window > 0 && recent.Count > window)
        {
            recent.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Index.CompareTo(b.Index));
            int keepCount = recent.Count - window;
            eligible = new List<int>(keepCount);
            for (int i = 0; i < keepCount; i++) eligible.Add(recent[i].Index);
        }
        else
        {
            eligible = new List<int>(n);
            for (int i = 0; i < n; i++)
                if (tracks[i].Id != lastId || n == 1) eligible.Add(i);
            if (eligible.Count == 0) eligible.Add(0);
        }

        // Avoid repeating the immediately preceding artist & album when possible
        if (lastArtist != null || lastAlbum != null)
        {
            var clean = new List<int>(eligible.Count);
            foreach (int idx in eligible)
            {
                var t = tracks[idx];
                if (lastArtist != null && PrimaryArtistKey(t) == lastArtist) continue;
                if (lastAlbum != null && AlbumKey(t) == lastAlbum) continue;
                clean.Add(idx);
            }
            if (clean.Count > 0) eligible = clean;
            else if (lastArtist != null)
            {
                var artistClean = new List<int>(eligible.Count);
                foreach (int idx in eligible)
                    if (PrimaryArtistKey(tracks[idx]) != lastArtist) artistClean.Add(idx);
                if (artistClean.Count > 0) eligible = artistClean;
            }
        }

        return tracks[eligible[rng.NextIndex(eligible.Count)]];
    }

    internal static int[] BuildDeckIndices(
        IReadOnlyList<ShuffleEntry> items,
        IReadOnlyList<long>? recentOrderedIds,
        IReadOnlySet<long>? recentIdSet,
        IReadOnlySet<string>? recentSongKeys,
        IReadOnlyList<string>? recentArtists,
        IReadOnlyList<string>? recentAlbums,
        long lastPlayedId,
        string? lastPlayedKey,
        IShuffleRng rng,
        int pinnedIndex = -1,
        bool deferDuplicateIds = false)
    {
        int n = items.Count;
        if (n == 0) return [];
        if (n == 1) return [0];

        var result = new List<int>(n);
        var ctxArtists = new Queue<string>();
        if (recentArtists != null)
        {
            int start = Math.Max(0, recentArtists.Count - ArtistCooldown);
            for (int i = start; i < recentArtists.Count; i++)
                if (!string.IsNullOrEmpty(recentArtists[i])) ctxArtists.Enqueue(recentArtists[i]);
        }

        var ctxAlbums = new Queue<string>();
        if (recentAlbums != null)
        {
            int start = Math.Max(0, recentAlbums.Count - AlbumCooldown);
            for (int i = start; i < recentAlbums.Count; i++)
                if (!string.IsNullOrEmpty(recentAlbums[i])) ctxAlbums.Enqueue(recentAlbums[i]);
        }

        long ctxLastId = lastPlayedId;
        string ctxLastKey = lastPlayedKey ?? "";

        void PushContext(in ShuffleEntry e)
        {
            if (e.Artist.Length > 0)
            {
                ctxArtists.Enqueue(e.Artist);
                while (ctxArtists.Count > ArtistCooldown) ctxArtists.Dequeue();
            }
            if (e.Album.Length > 0)
            {
                ctxAlbums.Enqueue(e.Album);
                while (ctxAlbums.Count > AlbumCooldown) ctxAlbums.Dequeue();
            }
            ctxLastId = e.Id;
            ctxLastKey = e.SongKey;
        }

        var seenIds = deferDuplicateIds ? new HashSet<long>() : null;
        if (pinnedIndex >= 0 && pinnedIndex < n)
        {
            result.Add(pinnedIndex);
            var pinned = items[pinnedIndex];
            PushContext(in pinned);
            seenIds?.Add(pinned.Id);
        }

        var primaryCand = new List<int>(n);
        var tierDup = new List<int>();
        for (int i = 0; i < n; i++)
        {
            if (i == pinnedIndex) continue;
            if (seenIds != null && !seenIds.Add(items[i].Id)) tierDup.Add(i);
            else primaryCand.Add(i);
        }

        if (primaryCand.Count > 0)
        {
            int pCount = primaryCand.Count;
            int antiWindow = AntiRepeatWindow(pCount);

            var recencyRank = new Dictionary<long, int>((recentOrderedIds?.Count ?? 0) + (recentIdSet?.Count ?? 0) + 2);
            int maxRank = 0;
            if (recentOrderedIds != null)
            {
                for (int i = 0; i < recentOrderedIds.Count; i++)
                {
                    long id = recentOrderedIds[i];
                    if (id != 0)
                    {
                        int rank = i + 1;
                        recencyRank[id] = rank;
                        if (rank > maxRank) maxRank = rank;
                    }
                }
            }
            if (recentIdSet != null)
            {
                foreach (long id in recentIdSet)
                {
                    if (id != 0 && recencyRank.TryAdd(id, 1) && maxRank == 0) maxRank = 1;
                }
            }
            if (ctxLastId != 0)
            {
                maxRank++;
                recencyRank[ctxLastId] = maxRank;
            }

            var tierFresh = new List<int>(pCount);
            var tierOlderRecent = new List<int>();
            var tierRecent = new List<int>();
            var allRecent = new List<int>(pCount);

            foreach (int idx in primaryCand)
            {
                var e = items[idx];
                bool inIds = recencyRank.ContainsKey(e.Id);
                bool inKeys = recentSongKeys != null && e.SongKey.Length > 0 && recentSongKeys.Contains(e.SongKey);
                if (inIds || inKeys) allRecent.Add(idx);
                else tierFresh.Add(idx);
            }

            int RankOf(int idx)
            {
                var e = items[idx];
                if (recencyRank.TryGetValue(e.Id, out int r)) return r;
                return recentSongKeys != null && e.SongKey.Length > 0 && recentSongKeys.Contains(e.SongKey) ? 1 : 0;
            }

            bool hasOrderedRecent = recentOrderedIds is { Count: > 0 };
            if (tierFresh.Count > 0)
            {
                if (allRecent.Count > antiWindow && antiWindow > 0 && hasOrderedRecent)
                {
                    var ranked = new (int Rank, int Order, int Idx)[allRecent.Count];
                    for (int i = 0; i < allRecent.Count; i++) ranked[i] = (RankOf(allRecent[i]), i, allRecent[i]);
                    Array.Sort(ranked, static (a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Order.CompareTo(b.Order));
                    int split = ranked.Length - antiWindow;
                    tierOlderRecent.Capacity = split;
                    tierRecent.Capacity = antiWindow;
                    for (int i = 0; i < split; i++) tierOlderRecent.Add(ranked[i].Idx);
                    for (int i = split; i < ranked.Length; i++) tierRecent.Add(ranked[i].Idx);
                }
                else
                {
                    tierRecent = allRecent;
                }
            }
            else
            {
                if (antiWindow > 0 && (hasOrderedRecent || ctxLastId != 0))
                {
                    var ranked = new (int Rank, int Order, int Idx)[allRecent.Count];
                    for (int i = 0; i < allRecent.Count; i++) ranked[i] = (RankOf(allRecent[i]), i, allRecent[i]);
                    Array.Sort(ranked, static (a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Order.CompareTo(b.Order));
                    int split = ranked.Length - antiWindow;
                    tierFresh.Capacity = split;
                    tierRecent.Capacity = antiWindow;
                    for (int i = 0; i < split; i++) tierFresh.Add(ranked[i].Idx);
                    for (int i = split; i < ranked.Length; i++) tierRecent.Add(ranked[i].Idx);
                }
                else
                {
                    tierFresh = allRecent;
                }
            }

            ShuffleTier(tierFresh, items, ctxArtists, ctxAlbums, ref ctxLastId, ref ctxLastKey, rng, result);
            ShuffleTier(tierOlderRecent, items, ctxArtists, ctxAlbums, ref ctxLastId, ref ctxLastKey, rng, result);
            ShuffleTier(tierRecent, items, ctxArtists, ctxAlbums, ref ctxLastId, ref ctxLastKey, rng, result);
        }

        if (tierDup.Count > 0)
            ShuffleTier(tierDup, items, ctxArtists, ctxAlbums, ref ctxLastId, ref ctxLastKey, rng, result);

        return [.. result];
    }

    private readonly record struct Placed(double Pos, int FyOrder, int ItemIndex);
    private struct SlotMeta(int itemIndex, int artistId, int albumId, int songId)
    {
        public int ItemIndex = itemIndex;
        public int ArtistId = artistId;
        public int AlbumId = albumId;
        public int SongId = songId;
    }

    private static void ShuffleTier(
        List<int> tier,
        IReadOnlyList<ShuffleEntry> items,
        Queue<string> ctxArtists,
        Queue<string> ctxAlbums,
        ref long ctxLastId,
        ref string ctxLastKey,
        IShuffleRng rng,
        List<int> output)
    {
        int k = tier.Count;
        if (k == 0) return;

        void CommitContext(int idx, ref long lastId, ref string lastKey)
        {
            var e = items[idx];
            if (e.Artist.Length > 0)
            {
                ctxArtists.Enqueue(e.Artist);
                while (ctxArtists.Count > ArtistCooldown) ctxArtists.Dequeue();
            }
            if (e.Album.Length > 0)
            {
                ctxAlbums.Enqueue(e.Album);
                while (ctxAlbums.Count > AlbumCooldown) ctxAlbums.Dequeue();
            }
            lastId = e.Id;
            lastKey = e.SongKey;
        }

        if (k == 1)
        {
            output.Add(tier[0]);
            CommitContext(tier[0], ref ctxLastId, ref ctxLastKey);
            return;
        }

        // Stage 2A.1: Unbiased Fisher-Yates shuffle
        for (int i = k - 1; i > 0; i--)
        {
            int j = rng.NextIndex(i + 1);
            (tier[i], tier[j]) = (tier[j], tier[i]);
        }

        // Stage 2A.2: Group by primary artist (empty artist -> unique singleton group)
        var artistGroupMap = new Dictionary<string, int>(k, StringComparer.Ordinal);
        var artistGroups = new List<List<int>>(k);
        for (int fyPos = 0; fyPos < k; fyPos++)
        {
            var e = items[tier[fyPos]];
            if (e.Artist.Length == 0)
            {
                artistGroups.Add([fyPos]);
            }
            else
            {
                if (!artistGroupMap.TryGetValue(e.Artist, out int gid))
                {
                    gid = artistGroups.Count;
                    artistGroupMap.Add(e.Artist, gid);
                    artistGroups.Add([]);
                }
                artistGroups[gid].Add(fyPos);
            }
        }

        // Stage 2A.3: Within-artist album sub-spread + stratified proportional target positions
        var placed = new Placed[k];
        int placedCount = 0;
        foreach (var members in artistGroups)
        {
            int m = members.Count;
            if (m == 1)
            {
                double p = rng.NextUnitDouble();
                placed[placedCount++] = new Placed(p, members[0], tier[members[0]]);
                continue;
            }

            var albMap = new Dictionary<string, int>(StringComparer.Ordinal);
            var albGroups = new List<List<int>>(m);
            foreach (int fyPos in members)
            {
                var e = items[tier[fyPos]];
                if (e.Album.Length == 0)
                {
                    albGroups.Add([fyPos]);
                }
                else
                {
                    if (!albMap.TryGetValue(e.Album, out int bid))
                    {
                        bid = albGroups.Count;
                        albMap.Add(e.Album, bid);
                        albGroups.Add([]);
                    }
                    albGroups[bid].Add(fyPos);
                }
            }

            if (albGroups.Count >= 2)
            {
                var sub = new (double Pos, int Order, int FyPos)[m];
                int subIdx = 0;
                foreach (var ag in albGroups)
                {
                    int ma = ag.Count;
                    if (ma == 1)
                    {
                        sub[subIdx] = (rng.NextUnitDouble(), subIdx, ag[0]);
                        subIdx++;
                    }
                    else
                    {
                        double invMa = 1.0 / ma;
                        for (int r = 0; r < ma; r++)
                        {
                            sub[subIdx] = ((r + rng.NextUnitDouble()) * invMa, subIdx, ag[r]);
                            subIdx++;
                        }
                    }
                }
                Array.Sort(sub, static (a, b) => a.Pos != b.Pos ? a.Pos.CompareTo(b.Pos) : a.Order.CompareTo(b.Order));
                for (int r = 0; r < m; r++) members[r] = sub[r].FyPos;
            }

            double invM = 1.0 / m;
            for (int r = 0; r < m; r++)
            {
                double p = (r + rng.NextUnitDouble()) * invM;
                placed[placedCount++] = new Placed(p, members[r], tier[members[r]]);
            }
        }

        // Stage 2A.4: Stable sort by stratified position (tie-break by Fisher-Yates order)
        Array.Sort(placed, static (a, b) => a.Pos != b.Pos ? a.Pos.CompareTo(b.Pos) : a.FyOrder.CompareTo(b.FyOrder));
        for (int i = 0; i < k; i++) tier[i] = placed[i].ItemIndex;

        // Stage 2B: Sliding-window artist/album/songKey conflict repair + EDF deadline guarantee
        var denseArtist = new Dictionary<string, int>(k, StringComparer.Ordinal);
        var denseAlbum = new Dictionary<string, int>(k, StringComparer.Ordinal);
        var denseSong = new Dictionary<string, int>(k, StringComparer.Ordinal);

        var deck = new SlotMeta[k];
        var remArtistList = new List<int>();
        var remAlbumList = new List<int>();
        int emptyArtistCount = 0;

        for (int i = 0; i < k; i++)
        {
            int idx = tier[i];
            var e = items[idx];
            int aid = -1;
            if (e.Artist.Length > 0)
            {
                if (!denseArtist.TryGetValue(e.Artist, out aid))
                {
                    aid = remArtistList.Count;
                    denseArtist.Add(e.Artist, aid);
                    remArtistList.Add(0);
                }
                remArtistList[aid]++;
            }
            else
            {
                emptyArtistCount++;
            }

            int bid = -1;
            if (e.Album.Length > 0)
            {
                if (!denseAlbum.TryGetValue(e.Album, out bid))
                {
                    bid = remAlbumList.Count;
                    denseAlbum.Add(e.Album, bid);
                    remAlbumList.Add(0);
                }
                remAlbumList[bid]++;
            }

            int sid = -1;
            if (e.SongKey.Length > 0)
            {
                if (!denseSong.TryGetValue(e.SongKey, out sid))
                {
                    sid = denseSong.Count;
                    denseSong.Add(e.SongKey, sid);
                }
            }

            deck[i] = new SlotMeta(idx, aid, bid, sid);
        }

        int numArtists = remArtistList.Count;
        int numAlbums = remAlbumList.Count;
        int numSongs = denseSong.Count;
        int[] remArtist = [.. remArtistList];
        int[] remAlbum = [.. remAlbumList];

        int distinctEntities = numArtists + emptyArtistCount;
        int maxGlobalCooldown = Math.Min(ArtistCooldown, Math.Max(0, distinctEntities - 1));

        int[] targetCooldown = new int[numArtists];
        int[] currentDeadline = new int[numArtists];
        int[] lastArtistPos = new int[numArtists];
        int[] lastAlbumPos = new int[numAlbums];
        int[] lastSongPos = new int[numSongs];
        Array.Fill(targetCooldown, maxGlobalCooldown);
        Array.Fill(currentDeadline, int.MaxValue);
        Array.Fill(lastArtistPos, -1000);
        Array.Fill(lastAlbumPos, -1000);
        Array.Fill(lastSongPos, -1000);

        int artIdx = 0;
        int artLen = ctxArtists.Count;
        string? lastCtxArtist = null;
        foreach (string a in ctxArtists)
        {
            if (denseArtist.TryGetValue(a, out int aid)) lastArtistPos[aid] = artIdx - artLen;
            lastCtxArtist = a;
            artIdx++;
        }

        int albIdx = 0;
        int albLen = ctxAlbums.Count;
        string? lastCtxAlbum = null;
        foreach (string b in ctxAlbums)
        {
            if (denseAlbum.TryGetValue(b, out int bid)) lastAlbumPos[bid] = albIdx - albLen;
            lastCtxAlbum = b;
            albIdx++;
        }

        if (ctxLastKey.Length > 0 && denseSong.TryGetValue(ctxLastKey, out int lastSid))
            lastSongPos[lastSid] = -1;

        var edfHeap = new PriorityQueue<(int Deadline, int ArtistId), (int Deadline, int ArtistId)>();
        for (int a = 0; a < numArtists; a++)
        {
            int k0 = remArtist[a];
            if (k0 >= 2)
            {
                int feasibleStride = (k - 1) / (k0 - 1);
                int cd = Math.Min(maxGlobalCooldown, Math.Max(0, feasibleStride - 1));
                targetCooldown[a] = cd;
                if (cd >= 1)
                {
                    int stride = cd + 1;
                    int dl = (k - 1) - (k0 - 1) * stride;
                    currentDeadline[a] = dl;
                    edfHeap.Enqueue((dl, a), (dl, a));
                }
            }
        }

        int lastEmittedArtist = -1;
        int artistStreak = 0;
        if (lastCtxArtist != null && denseArtist.TryGetValue(lastCtxArtist, out int prevAid))
        {
            lastEmittedArtist = prevAid;
            artistStreak = 1;
        }
        int lastEmittedAlbum = -1;
        int albumStreak = 0;
        if (lastCtxAlbum != null && denseAlbum.TryGetValue(lastCtxAlbum, out int prevBid))
        {
            lastEmittedAlbum = prevBid;
            albumStreak = 1;
        }

        long initialLastId = ctxLastId;
        long CalcPenalty(in SlotMeta slot, int pos)
        {
            long pen = 0;
            int remaining = k - pos;
            if (pos == 0 && initialLastId != 0 && items[slot.ItemIndex].Id == initialLastId)
                pen += 1_000_000;
            if (slot.SongId >= 0)
            {
                int d = pos - lastSongPos[slot.SongId];
                if (d == 1) pen += 200_000;
                else if (d <= SongKeyCooldown) pen += (SongKeyCooldown + 1L - d) * 400;
            }
            if (slot.ArtistId >= 0)
            {
                int d = pos - lastArtistPos[slot.ArtistId];
                int cd = targetCooldown[slot.ArtistId];
                if (d == 1)
                {
                    int aRem = remArtist[slot.ArtistId];
                    int bRem = remaining - aRem;
                    int maxRun = bRem > 0 ? (aRem + bRem) / (bRem + 1) : aRem;
                    if (bRem > 0 && (artistStreak >= maxRun || cd >= 1))
                        pen += 100_000;
                }
                else if (cd >= 1 && d <= cd)
                {
                    pen += (cd + 1L - d) * 1_000;
                }
            }
            if (slot.AlbumId >= 0)
            {
                int d = pos - lastAlbumPos[slot.AlbumId];
                int albRem = remAlbum[slot.AlbumId];
                int otherRem = remaining - albRem;
                int albMaxRun = otherRem > 0 ? (albRem + otherRem) / (otherRem + 1) : albRem;
                if (d == 1)
                {
                    if (otherRem > 0 && albumStreak >= albMaxRun) pen += 40_000;
                }
                else if (d <= AlbumCooldown && otherRem >= albRem)
                {
                    pen += (AlbumCooldown + 1L - d) * 200;
                }
            }
            return pen;
        }

        int domArtist = -1;
        int domMaxRun = 1;
        for (int a = 0; a < numArtists; a++)
        {
            if (remArtist[a] * 2 > k + 1)
            {
                domArtist = a;
                int b0 = k - remArtist[a];
                domMaxRun = b0 > 0 ? (remArtist[a] + b0) / (b0 + 1) : k;
                break;
            }
        }

        var popped = new List<(int Deadline, int ArtistId)>(12);
        for (int pos = 0; pos < k; pos++)
        {
            bool urgentApplied = false;

            // Step 0: Dominant-artist (>50%) Pigeonhole invariant balancer:
            // Maintains aRem <= (bRem + 1) * domMaxRun so max streak is strictly bounded by ceil(a0 / (b0 + 1)).
            if (domArtist >= 0)
            {
                int remaining = k - pos;
                int aRem = remArtist[domArtist];
                int bRem = remaining - aRem;
                if (bRem > 0 && aRem > 0)
                {
                    bool onDom = lastEmittedArtist == domArtist;
                    int curStreak = onDom ? artistStreak : 0;
                    bool mustKeepDom = aRem > bRem * domMaxRun;
                    bool forceDom = (!onDom && pos > 0 && aRem > bRem) || (curStreak < domMaxRun && mustKeepDom);
                    bool forceSep = onDom && curStreak >= domMaxRun;
                    if (forceDom || forceSep)
                    {
                        int bestJ = k;
                        long bestPen = long.MaxValue;
                        for (int j = pos; j < k; j++)
                        {
                            bool isDom = deck[j].ArtistId == domArtist;
                            if (forceDom ? !isDom : isDom) continue;
                            long p = CalcPenalty(in deck[j], pos);
                            if (p < bestPen)
                            {
                                bestPen = p;
                                bestJ = j;
                                if (p == 0) break;
                            }
                        }
                        if (bestJ < k)
                        {
                            if (bestJ != pos) (deck[pos], deck[bestJ]) = (deck[bestJ], deck[pos]);
                            urgentApplied = true;
                        }
                    }
                    else if (deck[pos].ArtistId == domArtist)
                    {
                        long p0 = CalcPenalty(in deck[pos], pos);
                        if (p0 > 0)
                        {
                            int bestJ = pos;
                            long bestPen = p0;
                            int nearEnd = Math.Min(k, pos + 1 + LocalRepairWindow);
                            for (int j = pos + 1; j < nearEnd; j++)
                            {
                                if (deck[j].ArtistId != domArtist) continue;
                                long p = CalcPenalty(in deck[j], pos);
                                if (p < bestPen)
                                {
                                    bestPen = p;
                                    bestJ = j;
                                    if (p == 0) break;
                                }
                            }
                            if (bestJ != pos) (deck[pos], deck[bestJ]) = (deck[bestJ], deck[pos]);
                        }
                        urgentApplied = true;
                    }
                }
            }

            // Step 1: EDF urgency check — inspect up to 10 top live deadlines
            popped.Clear();
            while (!urgentApplied && edfHeap.Count > 0 && popped.Count < 10)
            {
                var top = edfHeap.Peek();
                if (top.Deadline > pos + 9) break;
                edfHeap.Dequeue();
                if (remArtist[top.ArtistId] < 2 || currentDeadline[top.ArtistId] != top.Deadline) continue;
                popped.Add(top);
            }
            if (popped.Count > 0)
            {
                int urgentCutoff = -1;
                int urgentCount = 0;
                for (int m = 0; m < popped.Count; m++)
                {
                    if (popped[m].Deadline <= pos + m)
                    {
                        urgentCutoff = popped[m].Deadline;
                        urgentCount = m + 1;
                    }
                }
                for (int m = 0; m < popped.Count; m++) edfHeap.Enqueue(popped[m], popped[m]);

                if (urgentCount > 0)
                {
                    int curA = deck[pos].ArtistId;
                    bool curIsUrgent =
                        curA >= 0 &&
                        remArtist[curA] >= 2 &&
                        targetCooldown[curA] >= 1 &&
                        currentDeadline[curA] <= urgentCutoff &&
                        pos - lastArtistPos[curA] >= targetCooldown[curA] + 1;
                    if (curIsUrgent && CalcPenalty(in deck[pos], pos) < 10_000)
                    {
                        urgentApplied = true;
                    }
                    else
                    {
                        int chosenArtist = -1;
                        for (int m = 0; m < urgentCount; m++)
                        {
                            int a = popped[m].ArtistId;
                            if (pos - lastArtistPos[a] >= targetCooldown[a] + 1)
                            {
                                chosenArtist = a;
                                break;
                            }
                        }
                        if (chosenArtist >= 0)
                        {
                            int bestJ = k;
                            long bestPen = long.MaxValue;
                            for (int j = pos; j < k; j++)
                            {
                                if (deck[j].ArtistId != chosenArtist) continue;
                                long p = CalcPenalty(in deck[j], pos);
                                if (p < bestPen)
                                {
                                    bestPen = p;
                                    bestJ = j;
                                    if (p == 0) break;
                                }
                            }
                            if (bestJ < k)
                            {
                                if (bestJ != pos) (deck[pos], deck[bestJ]) = (deck[bestJ], deck[pos]);
                                urgentApplied = true;
                            }
                        }
                    }
                }
            }

            // Step 2: Standard conflict repair if no EDF override was required
            if (!urgentApplied)
            {
                long p0 = CalcPenalty(in deck[pos], pos);
                if (p0 > 0)
                {
                    int bestJ = pos;
                    long bestPen = p0;
                    int nearEnd = Math.Min(k, pos + 1 + LocalRepairWindow);
                    for (int j = pos + 1; j < nearEnd; j++)
                    {
                        long p = CalcPenalty(in deck[j], pos);
                        if (p < bestPen)
                        {
                            bestPen = p;
                            bestJ = j;
                            if (p == 0) break;
                        }
                    }
                    if (bestPen >= 10_000 && nearEnd < k)
                    {
                        for (int j = nearEnd; j < k; j++)
                        {
                            long p = CalcPenalty(in deck[j], pos);
                            if (p < bestPen)
                            {
                                bestPen = p;
                                bestJ = j;
                                if (p < 10_000) break;
                            }
                        }
                    }
                    if (bestJ != pos) (deck[pos], deck[bestJ]) = (deck[bestJ], deck[pos]);
                }
            }

            // Step 3: Commit emitted slot
            var chosen = deck[pos];
            output.Add(chosen.ItemIndex);
            CommitContext(chosen.ItemIndex, ref ctxLastId, ref ctxLastKey);

            if (chosen.ArtistId >= 0)
            {
                int ua = chosen.ArtistId;
                lastArtistPos[ua] = pos;
                if (ua == lastEmittedArtist) artistStreak++;
                else { lastEmittedArtist = ua; artistStreak = 1; }
                remArtist[ua]--;
                if (remArtist[ua] >= 2 && targetCooldown[ua] >= 1)
                {
                    int stride = targetCooldown[ua] + 1;
                    int dl = (k - 1) - (remArtist[ua] - 1) * stride;
                    currentDeadline[ua] = dl;
                    edfHeap.Enqueue((dl, ua), (dl, ua));
                }
                else
                {
                    currentDeadline[ua] = int.MaxValue;
                }
            }
            else
            {
                lastEmittedArtist = -1;
                artistStreak = 0;
            }
            if (chosen.AlbumId >= 0)
            {
                int ub = chosen.AlbumId;
                lastAlbumPos[ub] = pos;
                if (ub == lastEmittedAlbum) albumStreak++;
                else { lastEmittedAlbum = ub; albumStreak = 1; }
                remAlbum[ub]--;
            }
            else
            {
                lastEmittedAlbum = -1;
                albumStreak = 0;
            }
            if (chosen.SongId >= 0)
            {
                lastSongPos[chosen.SongId] = pos;
            }
        }
    }
}
