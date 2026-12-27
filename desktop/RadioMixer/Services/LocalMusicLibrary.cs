using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Services;

internal sealed record LocalMusicSnapshot(List<Track> Tracks, int Added, int Missing, int Skipped,
    IReadOnlyList<string> Folders, int Duplicates = 0);

internal sealed record LocalScanProgress(bool Discovering, int Found, int Processed, int Added, int Skipped,
    string Current, IReadOnlyList<Track>? Batch = null);

// The index belongs to the desktop profile. It never contains audio or artwork.
internal sealed class LocalMusicLibrary(string storage)
{
    private const int MaxTracks = 100_000, MaxFolders = 4096, MaxScanned = 500_000;
    private const int MaxIndexBytes = 96_000_000;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] Extensions = [".mp3", ".flac", ".wav", ".ogg", ".oga", ".m4a", ".aac", ".wma", ".aif", ".aiff"];
    private static readonly string Pattern = string.Join(";", Extensions.Select(x => "*" + x));
    private readonly string _file = Path.Combine(storage, "local-music.json");
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal static string FileDialogFilter => $"{Loc.T("LocalAudioFiles")} ({Pattern})|{Pattern}";
    internal static bool IsSupported(string? path) => Extensions.Contains(Path.GetExtension(path), Paths);

    private sealed record Song(string Path, long Size, long Ticks, DateTimeOffset AddedAt,
        string Title, string Artist, string Album, int Seconds, bool Direct, bool Missing = false)
    {
        private static long TrackId(string path)
        {
            // Spotify's synthetic IDs are negative odd numbers. Keep these negative and even.
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
            return -((BinaryPrimitives.ReadInt64BigEndian(hash) & 0x7FFF_FFFF_FFFF_FFFEL) | 2L);
        }

        private long Id { get; } = string.IsNullOrEmpty(Path) ? 0 : TrackId(Path);
        internal bool HasStationTrackId { get; private init; }
        // Old indexes have no station ID. Never trust a value supplied by the index over the path.
        public string StationTrackId
        {
            get => (-Id).ToString(CultureInfo.InvariantCulture);
            init => HasStationTrackId = value == StationTrackId;
        }

        public Track ToTrack()
        {
            string cover = "local:" + StationTrackId + ":" + Ticks.ToString(CultureInfo.InvariantCulture);
            return new Track(Id, Title, Artist, Album, cover, Seconds, System.IO.Path.GetExtension(Path)[1..].ToUpperInvariant())
                { LocalPath = Path, AddedAt = AddedAt, Unavailable = Missing };
        }
    }

    private sealed record Candidate(string Path, long Size, long Ticks, Song? Old)
    {
        public bool Direct { get; set; }
        public bool Cached => Old != null && Old.Size == Size && Old.Ticks == Ticks;

        public LocalAudioMetadata? ReadTags(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Cached || Size == 0) return null;
            try { return LocalAudioMetadata.Read(Path, ct); }
            catch (Exception ex) when (FileError(ex)) { return null; }
        }
    }

    private sealed record Library(int Version, List<string> Folders, List<string> Excluded, List<Song> Songs);
    private enum Change { Import, Refresh, Remove, Clear }

    // No directory walk, drive probe or source file checks when displaying a saved library.
    internal List<Track> LoadCached() => Read()?.Songs.ConvertAll(x => x.ToTrack()) ?? [];

    internal Task<LocalMusicSnapshot> ImportAsync(IEnumerable<string> paths, CancellationToken ct = default,
        IProgress<LocalScanProgress>? progress = null) => UpdateAsync(Change.Import, paths, ct, progress);
    internal Task<LocalMusicSnapshot> RefreshAsync(CancellationToken ct = default,
        IProgress<LocalScanProgress>? progress = null) => UpdateAsync(Change.Refresh, [], ct, progress);
    internal Task<LocalMusicSnapshot> RemoveAsync(IEnumerable<string> paths, CancellationToken ct = default) =>
        UpdateAsync(Change.Remove, paths, ct);
    internal Task<LocalMusicSnapshot> ClearAsync(CancellationToken ct = default) =>
        UpdateAsync(Change.Clear, [], ct);

    private async Task<LocalMusicSnapshot> UpdateAsync(Change action, IEnumerable<string> paths, CancellationToken ct,
        IProgress<LocalScanProgress>? progress = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await Task.Run(() => Update(action, paths, ct, progress), ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private Library? Read()
    {
        if (!File.Exists(_file)) return new(1, [], [], []);
        var state = Workspace.TryRead<Library>(_file, MaxIndexBytes);
        if (state is not { Version: 1, Folders.Count: <= MaxFolders, Excluded.Count: <= MaxTracks, Songs.Count: <= MaxTracks })
            return null;
        static bool Canonical(string? path) => Normalize(path) is { } full && Paths.Equals(full, path);
        var unique = new HashSet<string>(Paths);
        if (state.Folders.Any(p => !Canonical(p)) || state.Excluded.Any(p => !Canonical(p) || !IsSupported(p)) ||
            state.Songs.Any(s => s is null || !Canonical(s.Path) || !IsSupported(s.Path) || !unique.Add(s.Path) ||
                s.Title is null || s.Artist is null || s.Album is null)) return null;
        return state;
    }

    private LocalMusicSnapshot Update(Change action, IEnumerable<string> paths, CancellationToken ct,
        IProgress<LocalScanProgress>? progress)
    {
        // Never overwrite an unreadable index with a partial scan. An explicit clear can reset it.
        Library state = action == Change.Clear ? new(1, [], [], []) : Read() ?? throw new InvalidDataException();
        var songs = state.Songs;
        int previous = songs.Count, skipped = 0, duplicates = 0;
        bool dirty = action == Change.Clear;
        var folders = new HashSet<string>(state.Folders, Paths);
        var excluded = new HashSet<string>(state.Excluded, Paths);

        if (action == Change.Remove)
        {
            var removed = new HashSet<string>(paths.Take(MaxTracks + MaxFolders).Select(Normalize).OfType<string>(), Paths);
            bool FromFolder(string path)
            {
                for (string? dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir))
                    if (folders.Contains(dir)) return true;
                return false;
            }
            // A file can belong to several nested folders and also be an explicit import.
            dirty = state.Folders.RemoveAll(removed.Contains) > 0;
            if (dirty)
            {
                folders.ExceptWith(removed);
                excluded.RemoveWhere(path => !FromFolder(path));
                songs.RemoveAll(song => !song.Direct && !FromFolder(song.Path));
            }
            dirty |= songs.RemoveAll(song =>
            {
                if (!removed.Contains(song.Path)) return false;
                if (FromFolder(song.Path)) excluded.Add(song.Path);
                return true;
            }) > 0;
        }
        else if (action != Change.Clear)
        {
            // Update existing slots in place and append discoveries after the original selection.
            var slots = new Dictionary<string, int>(songs.Count, Paths);
            for (int i = 0; i < songs.Count; i++) slots.Add(songs[i].Path, i);
            dirty = songs.Any(s => !s.HasStationTrackId);
            var seen = new Dictionary<string, Candidate>(Paths);
            var candidates = new List<Candidate>();
            var scannedFolders = new HashSet<string>(Paths);
            int budget = MaxScanned, pendingNew = 0, reads = 0, processed = 0;
            long nextReport = 0;
            var batch = new List<Track>();

            void Report(bool discovering, string current, bool force = false)
            {
                if (progress == null) return;
                long now = Environment.TickCount64;
                if (!force && now < nextReport) return;
                nextReport = now + 100;
                progress.Report(new(discovering, candidates.Count, processed, songs.Count - previous, skipped,
                    Path.GetFileName(current), batch.Count == 0 ? null : batch.ToArray()));
                batch.Clear();
                ct.ThrowIfCancellationRequested();
            }

            void Duplicate()
            {
                if (action != Change.Import) return;
                duplicates++;
                skipped++;
            }

            void Failed(string path)
            {
                if (!slots.TryGetValue(path, out int index)) { skipped++; return; }
                if (songs[index].Missing) return;
                songs[index] = songs[index] with { Missing = true };
                dirty = true;
            }

            // Collect the entire selection before opening any tag reader. Overlapping
            // folders and explicit selections share a single candidate and metadata read.
            void DiscoverFile(FileInfo file, bool selected)
            {
                string path = file.FullName;
                if (!IsSupported(path)) { if (selected) skipped++; return; }
                if (!selected && excluded.Contains(path)) return;
                if (seen.ContainsKey(path)) { Duplicate(); return; }
                bool known = slots.TryGetValue(path, out int index);
                if (!known && previous + pendingNew >= MaxTracks) { skipped++; return; }
                try
                {
                    Song? old = known ? songs[index] : null;
                    var item = new Candidate(path, file.Length, file.LastWriteTimeUtc.Ticks, old)
                        { Direct = selected || old?.Direct == true };
                    seen.Add(path, item);
                    candidates.Add(item);
                    if (!known) pendingNew++;
                    if (!item.Cached) reads++;
                }
                catch (Exception ex) when (FileError(ex)) { Failed(path); }
            }

            void VisitFolder(string root)
            {
                if (!scannedFolders.Add(root)) return;
                if (!folders.Contains(root))
                {
                    if (folders.Count >= MaxFolders) { skipped++; return; }
                    folders.Add(root);
                    state.Folders.Add(root);
                    dirty = true;
                }
                if (budget <= 0) { skipped++; return; }
                int start = candidates.Count;
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 128,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline
                };
                try
                {
                    foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (--budget < 0) { skipped++; break; }
                        if (IsSupported(file.Name)) DiscoverFile(file, false);
                        Report(true, root);
                    }
                }
                catch (Exception ex) when (FileError(ex)) { skipped++; }
                candidates.Sort(start, candidates.Count - start,
                    Comparer<Candidate>.Create((a, b) => Paths.Compare(a.Path, b.Path)));
            }

            void Visit(string? raw, bool selected, bool folder = false)
            {
                ct.ThrowIfCancellationRequested();
                if (Normalize(raw) is not { } path) { skipped++; return; }
                Report(true, path);
                if (seen.TryGetValue(path, out var item))
                {
                    Duplicate();
                    if (selected) item.Direct = true;
                    return;
                }
                if (!TryAttributes(path, out var attributes)) { Failed(path); return; }
                bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (!selected && folder != isDirectory) { Failed(path); return; }
                if (isDirectory) VisitFolder(path);
                else DiscoverFile(new FileInfo(path), selected);
            }

            if (action == Change.Import)
            {
                int remaining = MaxTracks + MaxFolders;
                foreach (var path in paths)
                {
                    if (--remaining < 0) { skipped++; break; }
                    Visit(path, true);
                }
            }
            else
            {
                foreach (var root in state.Folders) Visit(root, false, true);
                // Don't probe every missing file on an unplugged drive. Only individual
                // imports and incomplete scans need a second check outside folder discovery.
                for (int i = 0; i < previous; i++)
                {
                    var song = songs[i];
                    if (seen.ContainsKey(song.Path)) continue;
                    if (song.Direct || budget <= 0) Visit(song.Path, false);
                    else Failed(song.Path);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (nextReport == 0) Report(true, "", true);
            Report(false, candidates.Count == 0 ? "" : candidates[0].Path, true);

            // Dynamic partitions give both readers adjacent files. Ordered streaming keeps
            // the first rows visible while later tags load. Only this consumer changes state.
            IEnumerable<LocalAudioMetadata?> results = reads < 2
                ? candidates.Select(item => item.ReadTags(ct))
                : Partitioner.Create(candidates, EnumerablePartitionerOptions.NoBuffering)
                    .AsParallel().AsOrdered().WithDegreeOfParallelism(2).WithCancellation(ct)
                    .WithMergeOptions(ParallelMergeOptions.NotBuffered).Select(item => item.ReadTags(ct));
            foreach (var tags in results)
            {
                ct.ThrowIfCancellationRequested();
                var item = candidates[processed++];
                var old = item.Old;
                if (item.Cached && old != null)
                {
                    if (!old.Missing) Duplicate();
                    if (old.Missing || old.Direct != item.Direct)
                    {
                        songs[slots[item.Path]] = old with { Missing = false, Direct = item.Direct };
                        dirty = true;
                    }
                }
                else if (tags != null)
                {
                    var song = new Song(item.Path, item.Size, item.Ticks, old?.AddedAt ?? DateTimeOffset.UtcNow,
                        tags.Title, tags.Artist, tags.Album, tags.Seconds, item.Direct);
                    if (old != null) songs[slots[item.Path]] = song;
                    else
                    {
                        songs.Add(song);
                        excluded.Remove(item.Path);
                        if (progress != null) batch.Add(song.ToTrack());
                    }
                    dirty = true;
                }
                else Failed(item.Path);
                bool firstRow = batch.Count == 1 && songs.Count == previous + 1;
                Report(false, item.Path, firstRow || processed == candidates.Count || batch.Count >= 128);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (dirty)
        {
            if (excluded.Count > MaxTracks) throw new InvalidDataException();
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state with { Excluded = [.. excluded] }, Workspace.CompactJson);
            if (bytes.Length > MaxIndexBytes) throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
            Workspace.AtomicWrite(_file, bytes);
        }
        return new(songs.ConvertAll(x => x.ToTrack()), Math.Max(0, songs.Count - previous), songs.Count(s => s.Missing), skipped, state.Folders.AsReadOnly(), duplicates);
    }

    // Lexical checks must run before any filesystem call, including File.Exists.
    private static string? Normalize(string? path)
    {
        if (path is not { Length: >= 3 } || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':')) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (FileError(ex)) { return null; }
    }

    internal static bool IsReadableLocalFile(string? path) =>
        Normalize(path) is { } full && IsSupported(full) && TryAttributes(full, out var attrs) &&
        (attrs & FileAttributes.Directory) == 0;

    private static bool TryAttributes(string path, out FileAttributes attrs)
    {
        attrs = 0;
        try
        {
            if (new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
                return false;
            Workspace.AssertNoReparseAncestors(path);
            attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) == 0;
        }
        catch (Exception ex) when (FileError(ex)) { return false; }
    }

    private static bool FileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidDataException;
}
