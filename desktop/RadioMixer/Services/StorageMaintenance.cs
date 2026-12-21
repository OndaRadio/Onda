using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RadioMixer.Updates;

namespace RadioMixer.Services;

internal sealed record StorageMaintenanceOptions
{
    public long ArtworkMaxBytes { get; init; } = 48L * 1024 * 1024;
    public int ArtworkMaxFiles { get; init; } = 1_200;
    public long ArtworkTargetBytes { get; init; } = 36L * 1024 * 1024;
    public int ArtworkTargetFiles { get; init; } = 900;
    public long MaxLogBytes { get; init; } = 2L * 1024 * 1024;
    public int LogTailBytes { get; init; } = 512 * 1024;
    public TimeSpan OrphanHistoryMinAge { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan StaleTempMinAge { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan StalePlaybackMinAge { get; init; } = TimeSpan.FromDays(30);
    public TimeSpan StalePreviousBackupMinAge { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan StaleCrashDumpMinAge { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan StaleUpdateFolderMinAge { get; init; } = TimeSpan.FromHours(1);
    public int ArtworkWriteThrottleCount { get; init; } = 100;
    public TimeSpan ArtworkPruneThrottleInterval { get; init; } = TimeSpan.FromMinutes(10);
    public DateTime? NowUtc { get; init; }
}

internal sealed record StorageMaintenanceContext(
    string StorageDir,
    string DataDir,
    string? InstallDir,
    string CurrentVersion,
    string PreviousCleanupVersion,
    bool ForceUpgradeSweep,
    IReadOnlyCollection<string>? KnownStationIds = null,
    IReadOnlyCollection<string>? ActivePlaybackFileNames = null,
    Func<IEnumerable<string>>? ResolveActivePlaybackFiles = null);

internal sealed record StorageMaintenanceReport(
    bool UpgradeSweepRan,
    string CurrentVersion,
    string PreviousCleanupVersion,
    int ArtworkFilesDeleted,
    long ArtworkBytesFreed,
    int OrphanedHistoriesDeleted,
    int LogsTrimmed,
    long LogBytesFreed,
    int StaleFilesDeleted,
    long StaleBytesFreed,
    int StaleDirsDeleted,
    int SkippedLockedOrError,
    int SkippedReparsePoints,
    bool SettingsUnreadable = false,
    bool ConfigUnreadable = false);

internal readonly record struct ArtworkPruneReport(
    int FilesDeleted,
    long BytesFreed,
    int RemainingFiles,
    long RemainingBytes,
    int SkippedLockedOrError,
    int SkippedReparsePoints);

/// Keeps %LOCALAPPDATA%\OndaRadio bounded in size and cleans orphaned or temporary files
/// on startup, after version updates, and periodically after batch artwork writes.
/// User credentials, settings, playlists, library caches, and active history are strictly preserved.
internal static class StorageMaintenance
{
    internal static readonly StorageMaintenanceOptions DefaultOptions = new();

    private static readonly Regex PlaybackSessionFileRegex = new(
        @"\Aplayback-[0-9A-Fa-f]{16}\.json\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex GoogleSessionFileRegex = new(
        @"\Agoogle-[0-9A-Fa-f]{16}\.bin\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ProtectedTopLevelFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "settings.json",
        "RadioPlugin.json",
        "RadioLastStation.txt",
        "RadioHistory.txt",
        "spotify-session.bin",
        "tidal-session.bin",
        "spotify-cache.json",
        "tidal-cache.json",
        "RadioLibrary.local.json",
        "TidalClient.json",
        Workspace.MigrationSentinelFile,
        ".migrated-v1.pending",
        "login.dpapi"
    };

    private static readonly HashSet<string> ProtectedSubdirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Personal",
        "Personal-Private",
        "Personal-Private-Device",
        "Private",
        "artwork"
    };

    private static readonly HashSet<string> ArtworkImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".ico"
    };

    private static readonly HashSet<string> TransientTempExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".part"
    };

    private static readonly HashSet<string> StaleBackupExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bak", ".old", ".prev"
    };

    private static readonly HashSet<string> CrashDumpExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dmp", ".mdmp", ".hdmp"
    };

    private static readonly HashSet<string> BrowserCacheDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "EBWebView",
        "WebView2",
        "BrowserCache",
        "BrowserLoginCache"
    };

    private sealed class ArtworkWriteTracker
    {
        public int WriteCount;
        public long LastPruneTick;
        public int Pruning;
    }

    private static readonly ConcurrentDictionary<string, ArtworkWriteTracker> ArtworkTrackers =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, object> RootGates =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed class Counters
    {
        public int ArtworkFilesDeleted;
        public long ArtworkBytesFreed;
        public int OrphanedHistoriesDeleted;
        public int LogsTrimmed;
        public long LogBytesFreed;
        public int StaleFilesDeleted;
        public long StaleBytesFreed;
        public int StaleDirsDeleted;
        public int SkippedLockedOrError;
        public int SkippedReparsePoints;
        public bool SettingsUnreadable;
        public bool ConfigUnreadable;
    }

    internal static string CurrentAppVersion()
    {
        Version? v = typeof(Workspace).Assembly.GetName().Version
            ?? Assembly.GetEntryAssembly()?.GetName().Version;
        if (v == null) return "1.0.0.0";
        var normalized = new Version(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build),
            Math.Max(0, v.Revision));
        return normalized.ToString(4);
    }

    internal static bool IsProtectedSubdirectory(string dirName) =>
        !string.IsNullOrEmpty(dirName) && ProtectedSubdirectories.Contains(dirName);

    internal static bool IsProtectedTopLevelFile(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return true;
        if (ProtectedTopLevelFiles.Contains(fileName)) return true;
        if (GoogleSessionFileRegex.IsMatch(fileName)) return true;
        string ext = Path.GetExtension(fileName);
        if (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".dpapi", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    internal static StorageMaintenanceContext CreateSnapshotContext(
        Workspace store,
        string? currentVersion = null,
        bool forceUpgradeSweep = false,
        IEnumerable<string>? activePlaybackFileNames = null,
        Func<IEnumerable<string>>? resolveActivePlaybackFiles = null)
    {
        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            string trimmed = id.Trim();
            knownIds.Add(trimmed);
            string sanitized = SanitizeHistoryToken(trimmed);
            if (sanitized.Length > 0) knownIds.Add(sanitized);
        }

        foreach (var s in store.Stations) AddId(s.Id);
        foreach (var s in store.Prefs.DisabledStations) AddId(s.Id);
        foreach (var s in store.Prefs.CommunityStations) AddId(s.Id);
        foreach (var s in store.Prefs.PersonalStations) AddId(s.Id);
        foreach (var key in store.Prefs.StationSources.Keys) AddId(key);
        foreach (var key in store.Prefs.SpotifySources.Keys) AddId(key);
        foreach (var val in store.Prefs.TidalMirrors.Values) AddId(val);
        foreach (var val in store.Prefs.SpotifyMirrors.Values) AddId(val);
        foreach (var key in store.Snapshot.Keys) AddId(key);
        AddId(store.Prefs.PrimaryStation);
        AddId(store.Prefs.LastMode);
        AddId(store.Prefs.PersonalLast);
        AddId(store.LastStation);

        HashSet<string>? activePlayback = null;
        if (activePlaybackFileNames != null)
        {
            activePlayback = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in activePlaybackFileNames)
            {
                string name = Path.GetFileName(raw);
                if (!string.IsNullOrEmpty(name)) activePlayback.Add(name);
            }
        }

        return new StorageMaintenanceContext(
            StorageDir: store.Storage,
            DataDir: store.DataDir,
            InstallDir: store.Folder,
            CurrentVersion: string.IsNullOrWhiteSpace(currentVersion) ? CurrentAppVersion() : currentVersion.Trim(),
            PreviousCleanupVersion: (store.Prefs.LastCleanupVersion ?? "").Trim(),
            ForceUpgradeSweep: forceUpgradeSweep,
            KnownStationIds: knownIds,
            ActivePlaybackFileNames: activePlayback,
            ResolveActivePlaybackFiles: resolveActivePlaybackFiles);
    }

    internal static StorageMaintenanceReport RunForWorkspace(
        Workspace store,
        string? currentVersion = null,
        bool forceUpgradeSweep = false,
        IEnumerable<string>? activePlaybackFileNames = null,
        StorageMaintenanceOptions? options = null)
    {
        var context = CreateSnapshotContext(store, currentVersion, forceUpgradeSweep, activePlaybackFileNames);
        var report = Run(context, options);
        if (!report.SettingsUnreadable &&
            !report.ConfigUnreadable &&
            !string.IsNullOrEmpty(report.CurrentVersion) &&
            !string.Equals(store.Prefs.LastCleanupVersion, report.CurrentVersion, StringComparison.Ordinal))
        {
            store.Prefs.LastCleanupVersion = report.CurrentVersion;
            try { store.SavePreferences(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return report;
    }

    /// Fast O(1) hook called after Workspace.AtomicWrite succeeds.
    /// Triggers throttled background artwork pruning when writes land inside an artwork/ cache folder.
    internal static void NotifyFileWritten(string fullTargetPath)
    {
        if (string.IsNullOrEmpty(fullTargetPath)) return;
        ReadOnlySpan<char> parent = Path.GetDirectoryName(fullTargetPath.AsSpan());
        if (parent.IsEmpty) return;
        ReadOnlySpan<char> leaf = Path.GetFileName(parent);
        if (!leaf.Equals("artwork", StringComparison.OrdinalIgnoreCase)) return;
        RecordArtworkWrite(parent.ToString());
    }

    internal static bool RecordArtworkWrite(
        string artworkDir,
        StorageMaintenanceOptions? options = null,
        bool runSynchronously = false)
    {
        if (string.IsNullOrWhiteSpace(artworkDir)) return false;
        options ??= DefaultOptions;
        string normalized;
        try { normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(artworkDir)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (ArtworkTrackers.Count > 32)
            ArtworkTrackers.Clear();

        long nowTick = Environment.TickCount64;
        var tracker = ArtworkTrackers.GetOrAdd(normalized, _ => new ArtworkWriteTracker { LastPruneTick = nowTick });
        int writes = Interlocked.Increment(ref tracker.WriteCount);
        long lastPrune = Volatile.Read(ref tracker.LastPruneTick);
        long intervalMs = Math.Max(1L, (long)options.ArtworkPruneThrottleInterval.TotalMilliseconds);
        int threshold = Math.Max(1, options.ArtworkWriteThrottleCount);

        bool dueByCount = writes >= threshold;
        bool dueByTime = (nowTick - lastPrune) >= intervalMs;
        if (!dueByCount && !dueByTime) return false;
        if (Interlocked.CompareExchange(ref tracker.Pruning, 1, 0) != 0) return false;

        Interlocked.Exchange(ref tracker.WriteCount, 0);
        Volatile.Write(ref tracker.LastPruneTick, nowTick);

        if (runSynchronously)
        {
            try { PruneArtworkCache(normalized, options); }
            finally { Volatile.Write(ref tracker.Pruning, 0); }
            return true;
        }

        _ = Task.Run(() =>
        {
            try { PruneArtworkCache(normalized, options); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            finally { Volatile.Write(ref tracker.Pruning, 0); }
        });
        return true;
    }

    internal static void ResetThrottleForTests(string? artworkDir = null)
    {
        if (string.IsNullOrWhiteSpace(artworkDir))
        {
            ArtworkTrackers.Clear();
            return;
        }
        try
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(artworkDir));
            ArtworkTrackers.TryRemove(normalized, out _);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
    }

    internal static StorageMaintenanceReport Run(
        StorageMaintenanceContext context,
        StorageMaintenanceOptions? options = null)
    {
        options ??= DefaultOptions;
        DateTime nowUtc = options.NowUtc ?? DateTime.UtcNow;
        var counters = new Counters();

        string currentVersion = (context.CurrentVersion ?? "").Trim();
        string previousVersion = (context.PreviousCleanupVersion ?? "").Trim();
        bool versionChanged = currentVersion.Length > 0 &&
            !string.Equals(previousVersion, currentVersion, StringComparison.Ordinal);
        bool postUpdate = context.ForceUpgradeSweep || LauncherUpdater.ConsumePostUpdateMaintenance();
        bool isUpgradeSweep = versionChanged || postUpdate;

        string? fullStorage = TryNormalizeSafeRoot(context.StorageDir, counters);
        if (fullStorage == null)
        {
            counters.ConfigUnreadable = true;
            return BuildReport(isUpgradeSweep, currentVersion, previousVersion, counters);
        }

        string? fullData = fullStorage;
        if (!string.IsNullOrWhiteSpace(context.DataDir))
        {
            bool sameAsStorage = false;
            try
            {
                if (Path.IsPathFullyQualified(context.DataDir) &&
                    !context.DataDir.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    sameAsStorage = string.Equals(TrimDir(context.DataDir), fullStorage, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            fullData = sameAsStorage ? fullStorage : TryNormalizeSafeRoot(context.DataDir, counters);
        }

        string? fullInstall = null;
        if (!string.IsNullOrWhiteSpace(context.InstallDir))
        {
            try { fullInstall = TrimDir(context.InstallDir); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }

        object gate = RootGates.GetOrAdd(fullStorage, _ => new object());
        lock (gate)
        {
            // 1) Bounded artwork/ cache pruning & corrupt/temp artwork hygiene.
            string artworkDir = Path.Combine(fullStorage, "artwork");
            if (Path.Exists(artworkDir))
            {
                var art = PruneArtworkCacheCore(fullStorage, artworkDir, options, nowUtc);
                counters.ArtworkFilesDeleted += art.FilesDeleted;
                counters.ArtworkBytesFreed += art.BytesFreed;
                counters.SkippedLockedOrError += art.SkippedLockedOrError;
                counters.SkippedReparsePoints += art.SkippedReparsePoints;
                if (ArtworkTrackers.TryGetValue(TrimDir(artworkDir), out var tracker))
                {
                    Interlocked.Exchange(ref tracker.WriteCount, 0);
                    Volatile.Write(ref tracker.LastPruneTick, Environment.TickCount64);
                }
            }

            // 2) Resolve active playback session filenames so active profiles are never removed.
            var activePlaybackNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (context.ActivePlaybackFileNames != null)
            {
                foreach (string item in context.ActivePlaybackFileNames)
                {
                    string name = Path.GetFileName(item);
                    if (!string.IsNullOrEmpty(name)) activePlaybackNames.Add(name);
                }
            }
            if (context.ResolveActivePlaybackFiles != null)
            {
                try
                {
                    foreach (string item in context.ResolveActivePlaybackFiles())
                    {
                        string name = Path.GetFileName(item);
                        if (!string.IsNullOrEmpty(name)) activePlaybackNames.Add(name);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }

            // 3) Clean stale files, leftover temp/updater/browser-cache dirs, and cap log sizes in StorageDir.
            bool storageIsInstall = fullInstall != null &&
                string.Equals(fullStorage, fullInstall, StringComparison.OrdinalIgnoreCase);
            CleanDirectoryRoot(
                fullStorage,
                isUpgradeSweep,
                allowUpdateDirSweep: !storageIsInstall,
                allowBrowserCacheSweep: true,
                allowPlaybackPrune: true,
                activePlaybackNames,
                options,
                nowUtc,
                counters);

            // 4) If DataDir is separate from StorageDir (split layout), also clean DataDir's logs/temps/previous backups.
            if (fullData != null && !string.Equals(fullData, fullStorage, StringComparison.OrdinalIgnoreCase))
            {
                bool dataIsInstall = fullInstall != null &&
                    string.Equals(fullData, fullInstall, StringComparison.OrdinalIgnoreCase);
                CleanDirectoryRoot(
                    fullData,
                    isUpgradeSweep,
                    allowUpdateDirSweep: !dataIsInstall,
                    allowBrowserCacheSweep: false,
                    allowPlaybackPrune: false,
                    activePlaybackNames,
                    options,
                    nowUtc,
                    counters);
            }

            // 5) Orphaned RadioHistory_rm_*.txt cleanup (fail-closed if authoritative config files fail to parse).
            string historyDir = fullData ?? fullStorage;
            if (TryCollectReferencedStationIds(fullStorage, historyDir, context, out var referencedIds, out bool settingsUnreadable))
            {
                CleanOrphanedStationHistories(historyDir, referencedIds, isUpgradeSweep, options, nowUtc, counters);
                if (!string.Equals(historyDir, fullStorage, StringComparison.OrdinalIgnoreCase))
                    CleanOrphanedStationHistories(fullStorage, referencedIds, isUpgradeSweep, options, nowUtc, counters);
            }
            else
            {
                counters.ConfigUnreadable = true;
            }
            if (settingsUnreadable) counters.SettingsUnreadable = true;
        }

        return BuildReport(isUpgradeSweep, currentVersion, previousVersion, counters);
    }

    internal static ArtworkPruneReport PruneArtworkCache(
        string artworkDir,
        StorageMaintenanceOptions? options = null)
    {
        options ??= DefaultOptions;
        DateTime nowUtc = options.NowUtc ?? DateTime.UtcNow;
        var counters = new Counters();
        string? normalized = TryNormalizeSafeRoot(artworkDir, counters);
        if (normalized == null)
            return new ArtworkPruneReport(0, 0, 0, 0, counters.SkippedLockedOrError, counters.SkippedReparsePoints);

        string parent = Path.GetDirectoryName(normalized) ?? normalized;
        return PruneArtworkCacheCore(parent, normalized, options, nowUtc);
    }

    private static ArtworkPruneReport PruneArtworkCacheCore(
        string expectedRoot,
        string artworkDir,
        StorageMaintenanceOptions options,
        DateTime nowUtc)
    {
        int filesDeleted = 0;
        long bytesFreed = 0;
        int skippedLocked = 0;
        int skippedReparse = 0;

        string fullRoot = TrimDir(expectedRoot);
        string fullArtwork;
        try { fullArtwork = TrimDir(artworkDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ArtworkPruneReport(0, 0, 0, 0, 1, 0);
        }

        if (!string.Equals(fullArtwork, fullRoot, StringComparison.OrdinalIgnoreCase) &&
            !IsInsideRoot(fullRoot, fullArtwork))
        {
            return new ArtworkPruneReport(0, 0, 0, 0, 0, 1);
        }

        if (HasReparseOrDeviceAncestor(fullArtwork) || !IsRealDirectory(fullArtwork, ref skippedReparse))
        {
            return new ArtworkPruneReport(0, 0, 0, 0, 0, Math.Max(1, skippedReparse));
        }

        var items = new List<ArtworkEntry>(1024);
        long totalBytes = 0;

        try
        {
            foreach (string entryPath in Directory.EnumerateFileSystemEntries(fullArtwork))
            {
                if (!IsInsideRoot(fullArtwork, entryPath))
                {
                    skippedReparse++;
                    continue;
                }

                FileAttributes attrs;
                try { attrs = File.GetAttributes(entryPath); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skippedLocked++;
                    continue;
                }

                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                {
                    skippedReparse++;
                    continue;
                }

                if ((attrs & FileAttributes.Directory) != 0)
                    continue;

                FileInfo info;
                long length;
                DateTime lastWriteUtc;
                DateTime lastAccessUtc;
                try
                {
                    info = new FileInfo(entryPath);
                    if (!info.Exists) continue;
                    length = info.Length;
                    lastWriteUtc = info.LastWriteTimeUtc;
                    lastAccessUtc = info.LastAccessTimeUtc;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skippedLocked++;
                    continue;
                }

                string name = info.Name;
                string ext = Path.GetExtension(name);

                // Clean stale *.tmp / *.part files inside artwork/ (respecting grace age for active AtomicWrite).
                if (TransientTempExtensions.Contains(ext))
                {
                    if ((nowUtc - lastWriteUtc) >= options.StaleTempMinAge)
                    {
                        if (TryDeleteRegularFile(fullArtwork, entryPath, ref skippedLocked, ref skippedReparse))
                        {
                            filesDeleted++;
                            bytesFreed += length;
                        }
                    }
                    continue;
                }

                if (!ArtworkImageExtensions.Contains(ext))
                    continue;

                // Remove corrupt 0-byte artwork files immediately.
                if (length == 0)
                {
                    if (TryDeleteRegularFile(fullArtwork, entryPath, ref skippedLocked, ref skippedReparse))
                        filesDeleted++;
                    continue;
                }

                DateTime recencyUtc = lastAccessUtc > lastWriteUtc ? lastAccessUtc : lastWriteUtc;
                items.Add(new ArtworkEntry(entryPath, name, length, recencyUtc, lastWriteUtc));
                totalBytes += length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skippedLocked++;
        }

        int remainingFiles = items.Count;
        long maxBytes = Math.Max(0, options.ArtworkMaxBytes);
        int maxFiles = Math.Max(0, options.ArtworkMaxFiles);

        if (totalBytes <= maxBytes && remainingFiles <= maxFiles)
            return new ArtworkPruneReport(filesDeleted, bytesFreed, remainingFiles, totalBytes, skippedLocked, skippedReparse);

        long targetBytes = Math.Clamp(options.ArtworkTargetBytes, 0, maxBytes);
        int targetFiles = Math.Clamp(options.ArtworkTargetFiles, 0, maxFiles);

        items.Sort(static (a, b) =>
        {
            int cmp = a.RecencyUtc.CompareTo(b.RecencyUtc);
            if (cmp != 0) return cmp;
            cmp = a.LastWriteUtc.CompareTo(b.LastWriteUtc);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(a.Name, b.Name);
        });

        for (int i = 0; i < items.Count && (totalBytes > targetBytes || remainingFiles > targetFiles); i++)
        {
            var entry = items[i];
            if (TryDeleteRegularFile(fullArtwork, entry.FullPath, ref skippedLocked, ref skippedReparse))
            {
                filesDeleted++;
                bytesFreed += entry.Length;
                totalBytes -= entry.Length;
                remainingFiles--;
            }
        }

        return new ArtworkPruneReport(filesDeleted, bytesFreed, remainingFiles, Math.Max(0, totalBytes), skippedLocked, skippedReparse);
    }

    private readonly record struct ArtworkEntry(
        string FullPath,
        string Name,
        long Length,
        DateTime RecencyUtc,
        DateTime LastWriteUtc);

    private static void CleanDirectoryRoot(
        string fullRoot,
        bool isUpgradeSweep,
        bool allowUpdateDirSweep,
        bool allowBrowserCacheSweep,
        bool allowPlaybackPrune,
        HashSet<string> activePlaybackNames,
        StorageMaintenanceOptions options,
        DateTime nowUtc,
        Counters counters)
    {
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(fullRoot).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            counters.SkippedLockedOrError++;
            return;
        }

        foreach (string entryPath in entries)
        {
            if (!IsInsideRoot(fullRoot, entryPath))
            {
                counters.SkippedReparsePoints++;
                continue;
            }

            string name = Path.GetFileName(entryPath);
            if (string.IsNullOrEmpty(name)) continue;

            FileAttributes attrs;
            try { attrs = File.GetAttributes(entryPath); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                counters.SkippedLockedOrError++;
                continue;
            }

            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                counters.SkippedReparsePoints++;
                continue;
            }

            if ((attrs & FileAttributes.Directory) != 0)
            {
                if (IsProtectedSubdirectory(name)) continue;

                bool isUpdateLeftover = allowUpdateDirSweep &&
                    name.StartsWith(LauncherUpdater.StageDirectoryName, StringComparison.OrdinalIgnoreCase);
                bool isBrowserCache = allowBrowserCacheSweep && IsBrowserCacheDirectoryName(name);

                if (!isUpdateLeftover && !isBrowserCache) continue;

                if (isUpdateLeftover && !isUpgradeSweep)
                {
                    try
                    {
                        DateTime dirWriteUtc = Directory.GetLastWriteTimeUtc(entryPath);
                        if ((nowUtc - dirWriteUtc) < options.StaleUpdateFolderMinAge)
                            continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        counters.SkippedLockedOrError++;
                        continue;
                    }
                }

                DeleteDirectorySafely(fullRoot, entryPath, counters);
                continue;
            }

            // Regular file handling: never delete any explicitly protected user file.
            if (IsProtectedTopLevelFile(name))
                continue;

            FileInfo info;
            long length;
            DateTime lastWriteUtc;
            try
            {
                info = new FileInfo(entryPath);
                if (!info.Exists) continue;
                length = info.Length;
                lastWriteUtc = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                counters.SkippedLockedOrError++;
                continue;
            }

            string ext = Path.GetExtension(name);
            TimeSpan age = nowUtc - lastWriteUtc;

            // 1) Cap *.log files to <= MaxLogBytes (keep last LogTailBytes tail), handling locked files gracefully.
            if (ext.Equals(".log", StringComparison.OrdinalIgnoreCase))
            {
                if (length > options.MaxLogBytes)
                    TrimOversizedLogFile(fullRoot, entryPath, options.MaxLogBytes, options.LogTailBytes, counters);
                continue;
            }

            // 2) Stale *.tmp / *.part files (with grace window so concurrent AtomicWrite is never disturbed).
            if (TransientTempExtensions.Contains(ext))
            {
                if (age >= options.StaleTempMinAge)
                    DeleteStaleFile(fullRoot, entryPath, length, counters);
                continue;
            }

            // 3) Stale *.bak / *.old / *.prev files.
            if (StaleBackupExtensions.Contains(ext))
            {
                DeleteStaleFile(fullRoot, entryPath, length, counters);
                continue;
            }

            // 4) Old *.previous backups (e.g. RadioPlugin.json.previous older than 7 days).
            if (ext.Equals(".previous", StringComparison.OrdinalIgnoreCase))
            {
                if (age >= options.StalePreviousBackupMinAge)
                    DeleteStaleFile(fullRoot, entryPath, length, counters);
                continue;
            }

            // 5) Stale crash dumps (*.dmp / *.mdmp / *.hdmp).
            if (CrashDumpExtensions.Contains(ext))
            {
                bool due = isUpgradeSweep
                    ? age >= options.StaleTempMinAge
                    : age >= options.StaleCrashDumpMinAge;
                if (due)
                    DeleteStaleFile(fullRoot, entryPath, length, counters);
                continue;
            }

            // 6) Leftover .radio-update* files inside storage root.
            if (allowUpdateDirSweep &&
                name.StartsWith(LauncherUpdater.StageDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                if (isUpgradeSweep || age >= options.StaleUpdateFolderMinAge)
                    DeleteStaleFile(fullRoot, entryPath, length, counters);
                continue;
            }

            // 7) Orphaned playback-*.json older than 30 days (always preserving active profile's file).
            if (allowPlaybackPrune && PlaybackSessionFileRegex.IsMatch(name))
            {
                if (!activePlaybackNames.Contains(name) && age >= options.StalePlaybackMinAge)
                    DeleteStaleFile(fullRoot, entryPath, length, counters);
            }
        }
    }

    private static bool IsBrowserCacheDirectoryName(string name) =>
        BrowserCacheDirNames.Contains(name) ||
        name.EndsWith(".WebView2", StringComparison.OrdinalIgnoreCase);

    private static void TrimOversizedLogFile(
        string fullRoot,
        string logPath,
        long maxLogBytes,
        int logTailBytes,
        Counters counters)
    {
        if (!IsInsideRoot(fullRoot, logPath))
        {
            counters.SkippedReparsePoints++;
            return;
        }
        if (IsReparseOrDevice(logPath))
        {
            counters.SkippedReparsePoints++;
            return;
        }

        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            long originalLength = fs.Length;
            if (originalLength <= maxLogBytes) return;

            long upper = Math.Min(Math.Min(originalLength, Math.Max(0L, maxLogBytes)), int.MaxValue);
            if (upper <= 0)
            {
                fs.SetLength(0);
                fs.Flush();
                counters.LogsTrimmed++;
                counters.LogBytesFreed += originalLength;
                return;
            }
            long lower = upper >= 1024L ? 1024L : 1L;
            int keep = (int)Math.Clamp((long)logTailBytes, lower, upper);
            byte[] tail = new byte[keep];
            fs.Seek(originalLength - keep, SeekOrigin.Begin);
            fs.ReadExactly(tail);

            // Start on a clean line boundary if a newline occurs near the start of the tail slice.
            int start = 0;
            int searchLimit = Math.Min(tail.Length - 1, 4096);
            int nl = Array.IndexOf(tail, (byte)'\n', 0, searchLimit);
            if (nl >= 0 && nl + 1 < tail.Length)
                start = nl + 1;

            int finalLength = tail.Length - start;
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(tail, start, finalLength);
            fs.SetLength(finalLength);
            fs.Flush();

            counters.LogsTrimmed++;
            counters.LogBytesFreed += Math.Max(0, originalLength - finalLength);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            counters.SkippedLockedOrError++;
        }
    }

    private static bool TryCollectReferencedStationIds(
        string storageDir,
        string dataDir,
        StorageMaintenanceContext context,
        out HashSet<string> referencedIds,
        out bool settingsUnreadable)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        referencedIds = ids;
        settingsUnreadable = false;
        bool failedClosed = false;

        void AddId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            string trimmed = id.Trim();
            ids.Add(trimmed);
            string sanitized = SanitizeHistoryToken(trimmed);
            if (sanitized.Length > 0) ids.Add(sanitized);
        }

        if (context.KnownStationIds != null)
        {
            foreach (string id in context.KnownStationIds)
                AddId(id);
        }

        // 1) Always probe settings.json independently so a corrupt/reparse RadioPlugin.json
        //    can never mask an unreadable settings.json and allow callers to overwrite it.
        string prefsPath = Path.Combine(storageDir, "settings.json");
        if (Path.Exists(prefsPath) || IsReparseOrDevice(prefsPath))
        {
            if (IsReparseOrDevice(prefsPath))
            {
                settingsUnreadable = true;
                failedClosed = true;
            }
            else
            {
                var prefs = Workspace.TryRead<Preferences>(prefsPath, 16_000_000);
                if (prefs == null)
                {
                    settingsUnreadable = true;
                    failedClosed = true;
                }
                else
                {
                    if (prefs.DisabledStations != null) foreach (var s in prefs.DisabledStations) AddId(s?.Id);
                    if (prefs.CommunityStations != null) foreach (var s in prefs.CommunityStations) AddId(s?.Id);
                    if (prefs.PersonalStations != null) foreach (var s in prefs.PersonalStations) AddId(s?.Id);
                    if (prefs.StationSources != null) foreach (var k in prefs.StationSources.Keys) AddId(k);
                    if (prefs.SpotifySources != null) foreach (var k in prefs.SpotifySources.Keys) AddId(k);
                    if (prefs.TidalMirrors != null) foreach (var v in prefs.TidalMirrors.Values) AddId(v);
                    if (prefs.SpotifyMirrors != null) foreach (var v in prefs.SpotifyMirrors.Values) AddId(v);
                    AddId(prefs.PrimaryStation);
                    AddId(prefs.LastMode);
                    AddId(prefs.PersonalLast);
                }
            }
        }

        // 2) Read active stations from RadioPlugin.json (fail closed if the file exists but cannot be parsed).
        string radioPath = Path.Combine(dataDir, "RadioPlugin.json");
        if (Path.Exists(radioPath) || IsReparseOrDevice(radioPath))
        {
            if (IsReparseOrDevice(radioPath))
            {
                failedClosed = true;
            }
            else
            {
                var cfg = Workspace.TryRead<JsonObject>(radioPath, 4 * 1024 * 1024);
                if (cfg == null)
                {
                    failedClosed = true;
                }
                else
                {
                    if (cfg["custom_playlists"] is JsonArray playlists)
                    {
                        foreach (var item in playlists.OfType<JsonObject>())
                            AddId(item["id"]?.ToString());
                    }
                    AddId(cfg["custom_playlist_id"]?.ToString());
                }
            }
        }

        if (failedClosed)
            return false;

        // 3) Read known playlists from RadioLibrary.local.json (fail closed if present & corrupt).
        string libraryPath = Path.Combine(dataDir, "RadioLibrary.local.json");
        if (Path.Exists(libraryPath) || IsReparseOrDevice(libraryPath))
        {
            if (IsReparseOrDevice(libraryPath)) return false;
            try
            {
                using var stream = new FileStream(libraryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 64_000_000) return false;
                using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    MaxDepth = 30
                });
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    if (element.ValueKind == JsonValueKind.Object &&
                        element.TryGetProperty("id", out var idProp) &&
                        idProp.ValueKind == JsonValueKind.String)
                    {
                        AddId(idProp.GetString());
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }

        // 4) Include RadioLastStation.txt if present.
        string lastPath = Path.Combine(dataDir, "RadioLastStation.txt");
        if (File.Exists(lastPath) && !IsReparseOrDevice(lastPath))
        {
            try
            {
                using var fs = new FileStream(lastPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length is > 0 and < 256)
                {
                    using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    AddId(reader.ReadLine());
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return true;
    }

    private static void CleanOrphanedStationHistories(
        string fullRoot,
        HashSet<string> referencedIds,
        bool isUpgradeSweep,
        StorageMaintenanceOptions options,
        DateTime nowUtc,
        Counters counters)
    {
        const string prefix = "RadioHistory_";
        const string rmPrefix = "RadioHistory_rm_";
        const string suffix = ".txt";

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(fullRoot, "RadioHistory_rm_*.txt").ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            counters.SkippedLockedOrError++;
            return;
        }

        foreach (string filePath in files)
        {
            if (!IsInsideRoot(fullRoot, filePath))
            {
                counters.SkippedReparsePoints++;
                continue;
            }

            string name = Path.GetFileName(filePath);
            if (!name.StartsWith(rmPrefix, StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                name.Length <= rmPrefix.Length + suffix.Length)
                continue;

            string stationId = name[prefix.Length..^suffix.Length];
            if (referencedIds.Contains(stationId))
                continue;

            if (IsReparseOrDevice(filePath))
            {
                counters.SkippedReparsePoints++;
                continue;
            }

            long length;
            DateTime lastWriteUtc;
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists) continue;
                length = info.Length;
                lastWriteUtc = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                counters.SkippedLockedOrError++;
                continue;
            }

            if (!isUpgradeSweep && (nowUtc - lastWriteUtc) < options.OrphanHistoryMinAge)
                continue;

            if (TryDeleteRegularFile(fullRoot, filePath, ref counters.SkippedLockedOrError, ref counters.SkippedReparsePoints))
            {
                counters.OrphanedHistoriesDeleted++;
                counters.StaleBytesFreed += length;
            }
        }
    }

    private static string SanitizeHistoryToken(string stationId)
    {
        var sb = new StringBuilder(Math.Min(stationId.Length, 48));
        foreach (char c in stationId)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            {
                sb.Append(c);
                if (sb.Length >= 48) break;
            }
        }
        return sb.Length > 0 ? sb.ToString() : "custom";
    }

    private static void DeleteStaleFile(string fullRoot, string filePath, long length, Counters counters)
    {
        if (TryDeleteRegularFile(fullRoot, filePath, ref counters.SkippedLockedOrError, ref counters.SkippedReparsePoints))
        {
            counters.StaleFilesDeleted++;
            counters.StaleBytesFreed += length;
        }
    }

    private static bool TryDeleteRegularFile(
        string fullRoot,
        string filePath,
        ref int skippedLocked,
        ref int skippedReparse)
    {
        if (!IsInsideRoot(fullRoot, filePath))
        {
            skippedReparse++;
            return false;
        }

        try
        {
            var attrs = File.GetAttributes(filePath);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0)
            {
                skippedReparse++;
                return false;
            }
            File.Delete(filePath);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skippedLocked++;
            return false;
        }
    }

    /// Manually walks bottom-up and verifies every directory and file is non-reparse before deleting,
    /// guaranteeing symlinks/junctions can never escape the storage root.
    private static bool DeleteDirectorySafely(string fullRoot, string dirPath, Counters counters)
    {
        if (!IsInsideRoot(fullRoot, dirPath))
        {
            counters.SkippedReparsePoints++;
            return false;
        }

        int reparse = 0;
        if (!IsRealDirectory(dirPath, ref reparse))
        {
            counters.SkippedReparsePoints += reparse;
            return false;
        }

        bool allChildrenRemoved = true;
        IEnumerable<string> children;
        try { children = Directory.EnumerateFileSystemEntries(dirPath).ToArray(); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            counters.SkippedLockedOrError++;
            return false;
        }

        foreach (string child in children)
        {
            if (!IsInsideRoot(dirPath, child))
            {
                counters.SkippedReparsePoints++;
                allChildrenRemoved = false;
                continue;
            }

            FileAttributes attrs;
            try { attrs = File.GetAttributes(child); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                counters.SkippedLockedOrError++;
                allChildrenRemoved = false;
                continue;
            }

            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                counters.SkippedReparsePoints++;
                allChildrenRemoved = false;
                continue;
            }

            if ((attrs & FileAttributes.Directory) != 0)
            {
                if (!DeleteDirectorySafely(fullRoot, child, counters))
                    allChildrenRemoved = false;
            }
            else
            {
                long length = 0;
                try { length = new FileInfo(child).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (TryDeleteRegularFile(fullRoot, child, ref counters.SkippedLockedOrError, ref counters.SkippedReparsePoints))
                {
                    counters.StaleFilesDeleted++;
                    counters.StaleBytesFreed += length;
                }
                else
                {
                    allChildrenRemoved = false;
                }
            }
        }

        if (!allChildrenRemoved) return false;

        try
        {
            var attrs = File.GetAttributes(dirPath);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                counters.SkippedReparsePoints++;
                return false;
            }
            Directory.Delete(dirPath, recursive: false);
            counters.StaleDirsDeleted++;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            counters.SkippedLockedOrError++;
            return false;
        }
    }

    private static string? TryNormalizeSafeRoot(string? path, Counters counters)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string full;
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                return null;
            full = TrimDir(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        // Refuse drive roots (e.g. C:\) as maintenance roots.
        string? pathRoot = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(pathRoot) ||
            string.Equals(full, TrimDir(pathRoot), StringComparison.OrdinalIgnoreCase))
            return null;

        if (!Directory.Exists(full)) return null;

        if (HasReparseOrDeviceAncestor(full))
        {
            counters.SkippedReparsePoints++;
            return null;
        }

        return full;
    }

    private static string TrimDir(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsInsideRoot(string fullRoot, string candidatePath)
    {
        try
        {
            string fullCandidate = Path.GetFullPath(candidatePath);
            if (fullCandidate.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            return fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool HasReparseOrDeviceAncestor(string fullPath)
    {
        try
        {
            string? root = Path.GetPathRoot(fullPath);
            string? current = fullPath;
            while (!string.IsNullOrEmpty(current) &&
                   !string.Equals(current, root, StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(current + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        return true;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                current = Path.GetDirectoryName(current);
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static bool IsReparseOrDevice(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return true; }
    }

    private static bool IsRealDirectory(string path, ref int skippedReparse)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                skippedReparse++;
                return false;
            }
            return (attrs & FileAttributes.Directory) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            skippedReparse++;
            return false;
        }
    }

    private static StorageMaintenanceReport BuildReport(
        bool upgradeSweepRan,
        string currentVersion,
        string previousVersion,
        Counters c) =>
        new(
            upgradeSweepRan,
            currentVersion,
            previousVersion,
            c.ArtworkFilesDeleted,
            c.ArtworkBytesFreed,
            c.OrphanedHistoriesDeleted,
            c.LogsTrimmed,
            c.LogBytesFreed,
            c.StaleFilesDeleted,
            c.StaleBytesFreed,
            c.StaleDirsDeleted,
            c.SkippedLockedOrError,
            c.SkippedReparsePoints,
            c.SettingsUnreadable,
            c.ConfigUnreadable);
}
