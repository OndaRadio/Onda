using RadioMixer.Services.Spotify;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // Companion Spotify library session running alongside the Google/ONDA profile (and optionally TIDAL).
    // Spotify provides Liked Songs, Playlists, and 2-way write sync via spclient/Pathfinder;
    // all FLAC audio streaming (desktop + in-game radio) runs through the ONDA server via SpotifyMatcher.
    internal const string SpotifyFavoritesId="spotify:favorites";
    internal const string SpotifyFavoritesMirrorTitle="Brani che ti piacciono (Spotify)";

    private SpotifySession? _spotifySession;
    private SpotifyClient? _spotifyClient;
    private SpotifyDealer? _spotifyDealer;
    private readonly SpotifyMatcher _spotifyMatcher=new();
    private List<SpotifyPlaylistInfo> _spotifyPlaylists=[];
    private List<Mix> _spotifyLibrary=[];
    private readonly Dictionary<string,List<SpotifyTrackInfo>> _spotifyPlaylistRawTracks=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _spotifyPlaylistRevisions=new(StringComparer.Ordinal);
    private List<SpotifyTrackInfo> _spotifyLikedRaw=[];
    private List<Track> _spotifyFavoriteTracks=[];
    private HashSet<string> _spotifyLikedUris=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _spotifyLikedByIsrc=new(StringComparer.OrdinalIgnoreCase);
    private string _spotifyLikedSyncToken="";
    private bool _spotifyFavoritesHydrated;
    private readonly HashSet<string> _spotifyHydratedIds=new(StringComparer.Ordinal);
    private bool _spotifyConnecting;
    private bool _spotifyLoading;
    private bool _spotifyHydrating;
    private bool _spotifyLikedSyncBusy;
    private bool _spotifyRootlistSyncBusy;
    private bool _spotifyPlaylistSyncBusy;
    private bool _pendingSpotifyLikedSync;
    private bool _pendingSpotifyRootlistSync;
    private int _spotifyLikedWriteCount;
    private int _spotifyLikedMutationVersion;
    private int _spotifyRevision;
    private long _spotifyRefreshSeq;
    private long _spotifyResolveSeq;
    private Track? _pendingSpotifyResolveTrack;
    private int _pendingSpotifyFallbackQueueIndex = -1;
    private const int MaxSpotifyAutoSkipAttempts = 8;
    private const int MaxSpotifyMirrorRetryAttempts = 5;
    private static readonly TimeSpan[] SpotifyMirrorRetryDelays =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(120),
        TimeSpan.FromSeconds(300)
    ];
    private readonly record struct SpotifyMirrorRetryState(int Attempts, DateTimeOffset NextRetryUtc);
    private Func<DateTimeOffset> _spotifyUtcNow = static () => DateTimeOffset.UtcNow;
    private long _spotifyMirrorSyncCounter;
    private readonly Dictionary<string,long> _spotifyMirrorSyncSeq=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,SpotifyMirrorRetryState> _spotifyMirrorPendingRetry=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _spotifyMirrorSyncInFlight=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _spotifyMirrorSyncQueued=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _spotifyMirrorRechecks=new(StringComparer.Ordinal);
    private bool _spotifyResumeMirrorsPending;
    private readonly Dictionary<string,int> _spotifyPlaylistMutationVersions=new(StringComparer.Ordinal);
    private DateTimeOffset _lastSpotifySyncUtc=DateTimeOffset.MinValue;
    private DateTimeOffset _lastSpotifyLikedSyncUtc=DateTimeOffset.MinValue;
    private DateTimeOffset _lastSpotifyPlaylistsSyncUtc=DateTimeOffset.MinValue;
    private DateTimeOffset _lastSpotifyDealerPushUtc=DateTimeOffset.MinValue;
    private CancellationTokenSource? _spotifyBgTask;
    private CancellationTokenSource? _spotifyResolveTask;
    private CancellationTokenSource? _resolvingSpotifyAudio;
    private bool _spotifyCacheDirty;
    private bool _spotifySessionActive;
    private readonly object _spotifyPersistGate=new();
    private long _spotifyCacheGeneration;
    private Task? _spotifyPersistTask;
    private int _spotifyExternalPollCursor;
    private readonly Dictionary<string,Mix> _spotifyExternalMixCache=new(StringComparer.Ordinal);
    private readonly List<string> _spotifyExternalMixOrder=[];
    private const int MaxExternalSpotifyMixCache=16;
    private readonly Dictionary<string,string> _lastSpotifyMirroredHash=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string> _lastSpotifyStationHash=new(StringComparer.Ordinal);
    private readonly Dictionary<string,DateTimeOffset> _lastSpotifyOpenCheckUtc=new(StringComparer.Ordinal);
    private readonly HashSet<string> _spotifyOpenCheckInFlight=new(StringComparer.Ordinal);
    private bool _spotifyLikedMirrorDirty;
    private readonly HashSet<string> _spotifyPlaylistWrites=new(StringComparer.Ordinal);
    private readonly HashSet<string> _spotifyPlaylistRefreshInFlight=new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingSpotifyPlaylistIds=new(StringComparer.Ordinal);
    private readonly HashSet<string> _spotifyUnavailableUris=new(StringComparer.Ordinal);
    private readonly HashSet<string> _spotifyFavoriteInFlight=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,long> _preResolveCooldownUntil=new(StringComparer.Ordinal);
    private string _cachedSpotifyAccountUser="";
    private string _cachedSpotifyAccountKey="";

    private bool SpotifyLinked => GoogleReady && _spotifySession is { IsSignedIn: true } && _spotifyClient != null;
    private bool SpotifyDealerConnected => _spotifyDealer is { IsConnected: true };
    internal bool CanFavorite => TidalLinked || SpotifyLinked;

    private string SpotifyDisplayName =>
        _spotifyClient?.CurrentProfile?.DisplayName is { Length: > 0 } name ? name :
        _spotifySession?.CachedProfile?.DisplayName is { Length: > 0 } cached ? cached : "Spotify";

    private int SpotifyFavoritesDisplayCount => _spotifyFavoritesHydrated
        ? _spotifyFavoriteTracks.Count(IsTrackAvailable)
        : Math.Max(_spotifyLikedUris.Count, Math.Max(_spotifyLikedRaw.Count, _spotifyFavoriteTracks.Count));

    private string SpotifySyncStatusLabel =>
        _spotifyLoading || _spotifyHydrating ? Loc.T("Syncing") :
        _lastSpotifySyncUtc == DateTimeOffset.MinValue ? Loc.T("Ready") :
        Loc.T("UpdatedAt") + _lastSpotifySyncUtc.ToLocalTime().ToString("t", Loc.Culture);

    internal string FavoriteTooltip(bool saved)
    {
        if (TidalLinked && !SpotifyLinked)
            return Loc.T(saved ? "RemoveFromTidalFavorites" : "SaveToTidalFavorites");
        if (SpotifyLinked && !TidalLinked)
            return Loc.T(saved ? "RemoveFromSpotifyFavorites" : "SaveToSpotifyFavorites");
        return Loc.T(saved ? "RemoveFromFavorites" : "SaveToFavorites");
    }

    private void EnsureSpotifySession()
    {
        if (_spotifySession != null) return;
        _spotifySession = new SpotifySession(Store);
        _spotifySession.SessionExpired += OnSpotifySessionExpired;
        _spotifyClient = new SpotifyClient(_spotifySession);
    }

    private static bool IsValidSpotifyBase62Id(string? id) => Format.IsSpotifyBase62Id(id);

    private static bool IsValidSpotifyPairCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length is < 1 or > 32) return false;
        foreach (char c in code)
            if (!char.IsAsciiLetterOrDigit(c) && c != '-') return false;
        return true;
    }

    private static bool TryValidateSpotifyBrowserUrl(string? raw, bool pairOnly, out Uri? validated)
    {
        validated = pairOnly ? Format.SpotifyPairUrl(raw) : Format.SpotifyWebUrl(raw);
        return validated != null;
    }

    private static void OpenValidatedSpotifyUrl(string url, bool pairOnly = false)
    {
        if (!TryValidateSpotifyBrowserUrl(url, pairOnly, out var uri) || uri == null)
            throw new HumanError(Loc.T("SpotifyAuthorizationIncomplete"));
        BrowserLogin.Open(uri);
    }

    private void StartSpotifyDealer()
    {
        if (_shutting || _isolated || !SpotifyLinked || _spotifySession is not {} session) return;
        if (_spotifyDealer == null)
        {
            _spotifyDealer = new SpotifyDealer(session);
            _spotifyDealer.Connected += OnSpotifyDealerConnected;
            _spotifyDealer.Disconnected += OnSpotifyDealerDisconnected;
            _spotifyDealer.CollectionChanged += OnSpotifyDealerCollectionChanged;
            _spotifyDealer.RootlistChanged += OnSpotifyDealerRootlistChanged;
            _spotifyDealer.PlaylistChanged += OnSpotifyDealerPlaylistChanged;
        }
        UpdateSpotifyDealerWatchedPlaylists();
        _spotifyDealer.Start();
    }

    private void StopSpotifyDealer(bool dispose)
    {
        var dealer = _spotifyDealer;
        if (dealer == null) return;
        dealer.Stop();
        if (dispose)
        {
            dealer.Connected -= OnSpotifyDealerConnected;
            dealer.Disconnected -= OnSpotifyDealerDisconnected;
            dealer.CollectionChanged -= OnSpotifyDealerCollectionChanged;
            dealer.RootlistChanged -= OnSpotifyDealerRootlistChanged;
            dealer.PlaylistChanged -= OnSpotifyDealerPlaylistChanged;
            _spotifyDealer = null;
            dealer.Dispose();
        }
    }

    private void UpdateSpotifyDealerWatchedPlaylists()
    {
        var dealer = _spotifyDealer;
        if (dealer == null) return;
        var watched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pl in _spotifyPlaylists)
        {
            if (IsValidSpotifyBase62Id(pl.Id))
                watched.Add(pl.Id);
        }
        if (GameIntegrationEnabled)
        {
            foreach (var station in Store.Stations.Concat(Store.Prefs.DisabledStations))
            {
                if (SpotifySourceOf(station.Id) is {} src && IsValidSpotifyBase62Id(src.PlaylistId))
                    watched.Add(src.PlaylistId);
            }
        }
        if (_page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyPlaylist } open && IsValidSpotifyBase62Id(open.Id))
            watched.Add(open.Id);
        dealer.UpdateWatchedPlaylists(watched);
    }

    private void ResetSpotifyMirrorSync()
    {
        _spotifyMirrorSyncSeq.Clear();
        _spotifyMirrorSyncInFlight.Clear();
        _spotifyMirrorSyncQueued.Clear();
        _spotifyMirrorPendingRetry.Clear();
        _spotifyMirrorRechecks.Clear();
        _lastSpotifyMirroredHash.Clear();
        _lastSpotifyStationHash.Clear();
        _pendingSpotifyMirrorAfterLibrary.Clear();
        _startupReconciledSpotifyStations.Clear();
        _spotifyResumeMirrorsPending = false;
    }

    private void OnSpotifyGameModeChanged()
    {
        UpdateSpotifyDealerWatchedPlaylists();
        ResetSpotifyMirrorSync();
        _spotifyResumeMirrorsPending = GameIntegrationEnabled &&
            (Store.Prefs.SpotifySources.Count > 0 || Store.Prefs.SpotifyMirrors.Count > 0);
        QueueSpotifyMirrorRechecksWhenReady();
    }

    private void QueueSpotifyMirrorRechecksWhenReady()
    {
        // The ONDA library and the linked account can finish restoring in either order.
        if (!_spotifyResumeMirrorsPending || !GameIntegrationEnabled || _shutting || !SpotifyLinked ||
            WaitingForLibrary || LibraryReadFailed || _library.Count == 0 || !_api.CanSearchCatalog ||
            _spotifyConnecting || _spotifyLoading || SpotifyAccountKey().Length == 0) return;
        _spotifyResumeMirrorsPending = false;

        // Changes made while the game was off may already be in the local library.
        // Check just the linked sources on the next provider sync, before uploading.
        foreach (var station in Store.Stations.Concat(Store.Prefs.DisabledStations))
        {
            if (SpotifySourceOf(station.Id) is {} src &&
                (src.PlaylistId == SpotifyFavoritesId || IsValidSpotifyBase62Id(src.PlaylistId)))
                _spotifyMirrorRechecks.Add(src.PlaylistId);
        }
        if (_spotifyMirrorRechecks.Contains(SpotifyFavoritesId)) _lastSpotifyLikedSyncUtc = DateTimeOffset.MinValue;
        if (_spotifyMirrorRechecks.Any(id => id != SpotifyFavoritesId)) _lastSpotifyPlaylistsSyncUtc = DateTimeOffset.MinValue;
    }

    private void OnSpotifyDealerConnected()
    {
        if (_shutting) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_shutting || !SpotifyLinked) return;
            _lastSpotifyDealerPushUtc = DateTimeOffset.UtcNow;
            UpdateSpotifyDealerWatchedPlaylists();
            if (_spotifyFavoritesHydrated || (!_spotifyLoading && !_spotifyHydrating))
                Run(() => SyncSpotifyLikedDeltaAsync(fromDealer: true), true);
            if (!_spotifyLoading)
                Run(() => SyncSpotifyRootlistAsync(fromDealer: true), true);
        });
    }

    private void OnSpotifyDealerDisconnected()
    {
        // Adaptive fallback polling automatically takes over on the next _spotifySync tick.
    }

    private void OnSpotifyDealerCollectionChanged()
    {
        if (_shutting) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_shutting || !SpotifyLinked) return;
            _lastSpotifyDealerPushUtc = DateTimeOffset.UtcNow;
            Run(() => SyncSpotifyLikedDeltaAsync(fromDealer: true), true);
        });
    }

    private void OnSpotifyDealerRootlistChanged()
    {
        if (_shutting) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_shutting || !SpotifyLinked) return;
            _lastSpotifyDealerPushUtc = DateTimeOffset.UtcNow;
            Run(() => SyncSpotifyRootlistAsync(fromDealer: true), true);
        });
    }

    private void OnSpotifyDealerPlaylistChanged(string playlistId)
    {
        if (_shutting || !IsValidSpotifyBase62Id(playlistId)) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_shutting || !SpotifyLinked) return;
            _lastSpotifyDealerPushUtc = DateTimeOffset.UtcNow;
            Run(() => RefreshSingleSpotifyPlaylistFromPushAsync(playlistId), true);
        });
    }

    private void DrainPendingSpotifyDealerWork(int expectedRev)
    {
        if (_shutting || !SpotifyLinked || expectedRev != _spotifyRevision || _spotifyConnecting) return;
        if (_pendingSpotifyLikedSync && !_spotifyLikedSyncBusy && _spotifyLikedWriteCount == 0 && (!_spotifyHydrating || _spotifyFavoritesHydrated))
        {
            _pendingSpotifyLikedSync = false;
            Run(() => SyncSpotifyLikedDeltaAsync(fromDealer: true), true);
        }
        if (_pendingSpotifyRootlistSync && !_spotifyRootlistSyncBusy && !_spotifyLoading)
        {
            _pendingSpotifyRootlistSync = false;
            Run(() => SyncSpotifyRootlistAsync(fromDealer: true), true);
        }
        if (!_spotifyLoading && _pendingSpotifyPlaylistIds.Count > 0)
        {
            var ready = _pendingSpotifyPlaylistIds
                .Where(id => !_spotifyPlaylistRefreshInFlight.Contains(id) && !_spotifyPlaylistWrites.Contains(id))
                .ToList();
            foreach (var id in ready)
            {
                _pendingSpotifyPlaylistIds.Remove(id);
                Run(() => RefreshSingleSpotifyPlaylistFromPushAsync(id), true);
            }
        }
    }

    private async Task RestoreSpotifyCompanion()
    {
        int rev = _spotifyRevision, profile = _profileRevision;
        bool CanRestore() => !_shutting && GoogleReady && !_signingIn && !_spotifyConnecting &&
            !_tidalConnecting && !TidalLinked && _spotifySession == null &&
            rev == _spotifyRevision && profile == _profileRevision;
        if (!CanRestore()) return;
        var (session, cache) = await Task.Run(() =>
        {
            var s = new SpotifySession(Store);
            return (s, s.HasStoredSession && !string.IsNullOrWhiteSpace(s.CachedProfile?.Username)
                ? Store.LoadSpotifyCache(s.CachedProfile.Username) : null);
        });
        if (!CanRestore() || !session.HasStoredSession)
        {
            session.Dispose();
            return;
        }
        _spotifySession = session;
        _spotifySession.SessionExpired += OnSpotifySessionExpired;
        _spotifyClient = new SpotifyClient(session);
        ++_spotifyRevision;
        _spotifySessionActive = true;
        if (cache != null) ApplySpotifyCache(cache);
        ReconcileLinkedStationsIfReady();
        StartSpotifyDealer();
        DisplayAccount();
        RefreshFavoriteLabels();
        if (_page == Page.Settings) SettingsPage();
        else if (GameIntegrationEnabled && _page == Page.Stations) StationsPage();
        else if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();
        if (!_isolated) Run(() => RefreshSpotifyCompanion(forceRefresh: false), true);
    }

    private void OnSpotifySessionExpired()
    {
        if (_shutting) return;
        var srcSession = _spotifySession;
        long firedEpoch = srcSession?.SessionEpoch ?? -1;
        Dispatcher.InvokeAsync(() =>
        {
            if (_shutting || _spotifyConnecting) return;
            if (srcSession != null && (!ReferenceEquals(srcSession, _spotifySession) ||
                (firedEpoch >= 0 && srcSession.SessionEpoch != firedEpoch))) return;
            bool hadState = _spotifySessionActive || SpotifyLinked || _spotifyLibrary.Count > 0 ||
                _spotifyLikedRaw.Count > 0 || _spotifyLikedUris.Count > 0 || _spotifyPlaylists.Count > 0;
            if (!hadState) return;
            _spotifySessionActive = false;
            ++_spotifyRevision;
            StopSpotifyDealer(dispose: true);
            CancelSpotifyBackground();
            lock (_spotifyPersistGate)
            {
                _spotifyCacheGeneration++;
                _spotifySession?.SignOut(clearCache: true);
            }
            ResetSpotifySessionState(clearDiskCache: true);
            Welcome.Content = null;
            DisplayAccount();
            UpdateFavoriteIcon();
            if (_page == Page.Playlist && _activeList?.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist)
                Navigate(Page.Library);
            else if (_page == Page.Library) LibraryPage();
            else if (GameIntegrationEnabled && _page == Page.Stations) StationsPage();
            else if (_page == Page.Settings) SettingsPage();
            Notify(Loc.T("SpotifySessionExpired"));
        });
    }

    private void CancelSpotifyBackground()
    {
        var bg = _spotifyBgTask;
        _spotifyBgTask = null;
        if (bg != null) { try { bg.Cancel(); } catch (ObjectDisposedException) { } }

        var res = _spotifyResolveTask;
        _spotifyResolveTask = null;
        if (res != null) { try { res.Cancel(); } catch (ObjectDisposedException) { } }

        CancelPendingSpotifyResolve(refreshUi: false);
    }

    private void ShutdownSpotify(bool flushCache=true)
    {
        _saveSpotifyCache.Stop();
        StopSpotifyDealer(dispose: true);
        CancelSpotifyBackground();
        if (flushCache) FlushSpotifyCacheNow();
        if (_spotifySession != null)
        {
            _spotifySession.SessionExpired -= OnSpotifySessionExpired;
            _spotifySession.Dispose();
            _spotifySession = null;
        }
        _spotifyClient = null;
    }

    private void ResetSpotifySessionState(bool clearDiskCache = false)
    {
        _saveSpotifyCache.Stop();
        _spotifyCacheDirty = false;
        _spotifySessionActive = false;
        _spotifyClient?.ClearCachedProfile();
        _spotifyPlaylists = [];
        _spotifyLibrary = [];
        _spotifyPlaylistRawTracks.Clear();
        _spotifyPlaylistRevisions.Clear();
        _spotifyLikedRaw = [];
        _spotifyFavoriteTracks = [];
        _spotifyLikedUris = new(StringComparer.Ordinal);
        _spotifyLikedByIsrc.Clear();
        _spotifyLikedSyncToken = "";
        _spotifyFavoritesHydrated = false;
        _spotifyHydratedIds.Clear();
        _spotifyExternalMixCache.Clear();
        _spotifyExternalMixOrder.Clear();
        _spotifyExternalPollCursor = 0;
        _spotifyLoading = false;
        _spotifyHydrating = false;
        _spotifyLikedSyncBusy = false;
        _spotifyRootlistSyncBusy = false;
        _spotifyPlaylistSyncBusy = false;
        _pendingSpotifyLikedSync = false;
        _pendingSpotifyRootlistSync = false;
        _spotifyLikedWriteCount = 0;
        _spotifyLikedMirrorDirty = false;
        _spotifyLikedMutationVersion++;
        _spotifyRefreshSeq++;
        CancelPendingSpotifyResolve(refreshUi: false);
        ResetSpotifyMirrorSync();
        _lastSpotifyOpenCheckUtc.Clear();
        _spotifyOpenCheckInFlight.Clear();
        _spotifyPlaylistMutationVersions.Clear();
        _lastSpotifySyncUtc = DateTimeOffset.MinValue;
        _lastSpotifyLikedSyncUtc = DateTimeOffset.MinValue;
        _lastSpotifyPlaylistsSyncUtc = DateTimeOffset.MinValue;
        _lastSpotifyDealerPushUtc = DateTimeOffset.MinValue;
        ResetRemoteFolderSyncGuards("spotify");
        _spotifyPlaylistWrites.Clear();
        _spotifyPlaylistRefreshInFlight.Clear();
        _pendingSpotifyPlaylistIds.Clear();
        _spotifyUnavailableUris.Clear();
        _spotifyFavoriteInFlight.Clear();
        _preResolveCooldownUntil.Clear();
        _cachedSpotifyAccountUser = "";
        _cachedSpotifyAccountKey = "";
        _spotifyMatcher.Clear();
        lock (_spotifyPersistGate)
        {
            _spotifyCacheGeneration++;
            if (clearDiskCache) Store.ClearSpotifyCache();
        }
        RefreshFavoriteLabels();
    }

    private SpotifyLibraryCache? BuildSpotifyCacheSnapshot()
    {
        if (!SpotifyLinked) return null;
        var profile = _spotifyClient?.CurrentProfile ?? _spotifySession?.CachedProfile;
        var cache = new SpotifyLibraryCache
        {
            Version = 1,
            Username = profile?.Username ?? "",
            SavedUtc = DateTimeOffset.UtcNow,
            Profile = profile,
            LikedComplete = _spotifyFavoritesHydrated,
            LikedSyncToken = _spotifyLikedSyncToken,
            LikedTracks = [.. _spotifyLikedRaw],
            LikedUris = [.. _spotifyLikedUris],
            Playlists = [.. _spotifyPlaylists],
            PlaylistTracks = _spotifyPlaylistRawTracks.ToDictionary(kv => kv.Key, kv => new List<SpotifyTrackInfo>(kv.Value), StringComparer.Ordinal),
            PlaylistRevisions = new Dictionary<string, string>(_spotifyPlaylistRevisions, StringComparer.Ordinal)
        };
        _spotifyMatcher.ExportToCache(cache);
        return cache;
    }

    private void SaveSpotifyCacheSoon()
    {
        RefreshSidebar();
        if (_shutting || _isolated || !SpotifyLinked) return;
        _spotifyCacheDirty = true;
        _saveSpotifyCache.Stop();
        _saveSpotifyCache.Start();
    }

    private void PersistSpotifyCacheAsync()
    {
        _saveSpotifyCache.Stop();
        if ((!_spotifyCacheDirty && !_spotifyMatcher.IsDirty) || _isolated || !SpotifyLinked) return;
        _spotifyCacheDirty = false;
        var snapshot = BuildSpotifyCacheSnapshot();
        if (snapshot == null) return;
        long gen;
        lock (_spotifyPersistGate) gen = ++_spotifyCacheGeneration;
        var task = Task.Run(() =>
        {
            lock (_spotifyPersistGate)
            {
                if (gen != _spotifyCacheGeneration) return;
                Store.SaveSpotifyCache(snapshot);
            }
        });
        Volatile.Write(ref _spotifyPersistTask, task);
    }

    private void FlushSpotifyCacheNow()
    {
        _saveSpotifyCache.Stop();
        if (_isolated) return;
        if ((!_spotifyCacheDirty && !_spotifyMatcher.IsDirty) || !SpotifyLinked)
        {
            var pending = Volatile.Read(ref _spotifyPersistTask);
            if (pending is { IsCompleted: false })
            {
                try { pending.Wait(TimeSpan.FromSeconds(3)); }
                catch (AggregateException) { }
            }
            return;
        }
        _spotifyCacheDirty = false;
        var snapshot = BuildSpotifyCacheSnapshot();
        lock (_spotifyPersistGate)
        {
            _spotifyCacheGeneration++;
            if (snapshot != null) Store.SaveSpotifyCache(snapshot);
        }
        Volatile.Write(ref _spotifyPersistTask, null);
    }

    private void ApplySpotifyCache(SpotifyLibraryCache cache)
    {
        _spotifyMatcher.LoadFromCache(cache);
        _spotifyPlaylists = [.. cache.Playlists.Where(p => p != null && IsValidSpotifyBase62Id(p.Id))];
        _spotifyPlaylistRawTracks.Clear();
        foreach (var kv in cache.PlaylistTracks)
        {
            if (IsValidSpotifyBase62Id(kv.Key) && kv.Value != null)
                _spotifyPlaylistRawTracks[kv.Key] = [.. kv.Value.Where(t => t != null && Format.ParseSpotifyTrackId(t.Uri).Length == 22)];
        }
        _spotifyPlaylistRevisions.Clear();
        foreach (var kv in cache.PlaylistRevisions)
            if (IsValidSpotifyBase62Id(kv.Key))
                _spotifyPlaylistRevisions[kv.Key] = kv.Value;

        _spotifyHydratedIds.Clear();
        _spotifyExternalMixCache.Clear();
        _spotifyExternalMixOrder.Clear();
        foreach (var pl in _spotifyPlaylists)
        {
            if (_spotifyPlaylistRawTracks.TryGetValue(pl.Id, out var raw))
            {
                bool hasRev = _spotifyPlaylistRevisions.TryGetValue(pl.Id, out var cachedRev) && !string.IsNullOrEmpty(cachedRev);
                bool revOk = string.IsNullOrEmpty(pl.Revision) || (hasRev && string.Equals(cachedRev, pl.Revision, StringComparison.Ordinal));
                if (revOk && (raw.Count > 0 || pl.Length == 0 || hasRev))
                    _spotifyHydratedIds.Add(pl.Id);
            }
        }

        _spotifyLikedRaw = [.. cache.LikedTracks.Where(t => t != null && Format.ParseSpotifyTrackId(t.Uri).Length == 22)];
        _spotifyLikedUris = new HashSet<string>(cache.LikedUris.Where(u => Format.ParseSpotifyTrackId(u).Length == 22), StringComparer.Ordinal);
        foreach (var sp in _spotifyLikedRaw)
            if (!string.IsNullOrEmpty(sp.Uri)) _spotifyLikedUris.Add(sp.Uri);
        RebuildSpotifyLikedIsrcIndex();
        _spotifyLikedSyncToken = cache.LikedSyncToken ?? "";
        _spotifyFavoritesHydrated = cache.LikedComplete && (_spotifyLikedRaw.Count > 0 || _spotifyLikedUris.Count == 0);
        if (cache.SavedUtc != default) _lastSpotifySyncUtc = cache.SavedUtc;

        RebuildSpotifyDisplayCollections();
        UpdateSpotifyDealerWatchedPlaylists();
    }

    private void RebuildSpotifyLikedIsrcIndex()
    {
        _spotifyLikedByIsrc.Clear();
        foreach (var sp in _spotifyLikedRaw)
        {
            string isrc = Format.NormalizeIsrc(sp.Isrc);
            if (isrc.Length > 0 && !string.IsNullOrEmpty(sp.Uri))
                _spotifyLikedByIsrc[isrc] = sp.Uri;
        }
    }

    private static string[] ExtractSpotifyCovers(IReadOnlyList<Track> tracks, string fallbackCover = "")
    {
        var covers = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tracks)
        {
            var key = Format.CoverKey(t.Cover);
            if (key.Length > 0 && seen.Add(key))
            {
                covers.Add(key);
                if (covers.Count == 4) break;
            }
        }
        if (covers.Count == 0)
        {
            var fb = Format.CoverKey(fallbackCover);
            if (fb.Length > 0) covers.Add(fb);
        }
        return [.. covers];
    }

    private Track ToSpotifyDisplayTrack(SpotifyTrackInfo sp)
    {
        var track = _spotifyMatcher.ToDisplayTrack(sp);
        if (_spotifyUnavailableUris.Contains(sp.Uri))
            track = track with { Unavailable = true };
        if (track.Id > 0)
            Store.Tracks[track.Id] = track;
        return track;
    }

    private void CacheExternalSpotifyMix(Mix mix)
    {
        if (string.IsNullOrEmpty(mix.Id)) return;
        _spotifyExternalMixCache[mix.Id] = mix;
        _spotifyExternalMixOrder.Remove(mix.Id);
        _spotifyExternalMixOrder.Add(mix.Id);
        while (_spotifyExternalMixOrder.Count > MaxExternalSpotifyMixCache)
        {
            string evict = _spotifyExternalMixOrder[0];
            _spotifyExternalMixOrder.RemoveAt(0);
            _spotifyExternalMixCache.Remove(evict);
        }
    }

    private void RemoveExternalSpotifyMix(string playlistId)
    {
        if (string.IsNullOrEmpty(playlistId)) return;
        _spotifyExternalMixCache.Remove(playlistId);
        _spotifyExternalMixOrder.Remove(playlistId);
    }

    private Mix BuildSpotifyMix(SpotifyPlaylistInfo info, IReadOnlyList<SpotifyTrackInfo>? rawTracks)
    {
        var displayTracks = rawTracks == null ? [] : rawTracks.Select(ToSpotifyDisplayTrack).ToList();
        string explicitCover = Format.SpotifyCoverUrl(info.CoverUrl);
        string[]? covers = explicitCover.Length > 0 ? null : ExtractSpotifyCovers(displayTracks);
        string cover = explicitCover.Length > 0 ? explicitCover : (covers?.FirstOrDefault() ?? "");
        int total = rawTracks != null && (_spotifyHydratedIds.Contains(info.Id) || rawTracks.Count > 0)
            ? displayTracks.Count
            : Math.Max(info.Length, displayTracks.Count);
        long durationSec = rawTracks != null && displayTracks.Count > 0 && (_spotifyHydratedIds.Contains(info.Id) || displayTracks.Count >= total)
            ? displayTracks.Where(IsTrackAvailable).Sum(t => Math.Max(0L, t.Seconds))
            : 0;
        return new Mix(info.Id, info.Name, cover, total, displayTracks, ListKind.SpotifyPlaylist, info.Description, covers)
        {
            Owned = info.CanEditItems,
            Revision = info.Revision,
            Curator = info.OwnerUsername,
            DurationSeconds = durationSec
        };
    }

    private void RebuildSpotifyDisplayCollections()
    {
        _spotifyFavoriteTracks = _spotifyLikedRaw.Select(ToSpotifyDisplayTrack).ToList();
        _spotifyLibrary = _spotifyPlaylists.Select(pl =>
        {
            _spotifyPlaylistRawTracks.TryGetValue(pl.Id, out var raw);
            return BuildSpotifyMix(pl, raw);
        }).ToList();
    }

    private Mix CurrentSpotifyFavoritesMix()
    {
        var covers = ExtractSpotifyCovers(_spotifyFavoriteTracks);
        int total = _spotifyFavoritesHydrated ? _spotifyFavoriteTracks.Count : SpotifyFavoritesDisplayCount;
        return new Mix(SpotifyFavoritesId, Loc.T("SpotifyFavorites"), covers.FirstOrDefault() ?? "",
            total, [.. _spotifyFavoriteTracks], ListKind.SpotifyFavorites, "", covers);
    }

    private bool CanEditSpotifyPlaylist(Mix list) =>
        SpotifyLinked && list.Kind == ListKind.SpotifyPlaylist && list.Owned == true;

    private void RebuildSpotifyCache()
    {
        if (!SpotifyLinked) { Notify(Loc.T("LinkSpotifyAccountFirst")); return; }
        lock (_spotifyPersistGate)
        {
            _spotifyCacheGeneration++;
            Store.ClearSpotifyCache();
        }
        _lastSpotifyMirroredHash.Clear();
        _spotifyMirrorPendingRetry.Clear();
        _spotifyMirrorSyncQueued.Clear();
        _spotifyUnavailableUris.Clear();
        _spotifyMatcher.Clear();
        Notify(Loc.T("RebuildingSpotifyCache"));
        Run(() => RefreshSpotifyCompanion(forceRefresh: true, userTriggered: true));
    }

    private void ConnectSpotifyCompanion() => Run(ConnectSpotifyCompanionAsync);

    private async Task ConnectSpotifyCompanionAsync()
    {
        if (_shutting || _spotifyConnecting || _tidalConnecting || _signingIn || SpotifyLinked) return;
        if (SpotifyLinkBlock is {} reason) { Notify(reason); return; }
        int owner = _profileRevision;
        EnsureSpotifySession();
        if (_spotifySession is not {} session || _spotifyClient is not {} client) return;
        bool Current() => !_shutting && GoogleReady && owner == _profileRevision &&
            ReferenceEquals(_spotifySession, session) && !TidalLinked;

        _spotifyConnecting = true;
        bool ownsGuard = true;
        var handle = CancellationTokenSource.CreateLinkedTokenSource(Life);
        var token = handle.Token;
        _dialogTask = handle;
        Modal(Loc.T("LinkSpotify"), V(
            Paragraph(Loc.T("ConnectingToSpotifyToReadAndSync"), 14),
            ActionButton(Loc.T("Cancel"), EndDialog).Spaced(0, 20)), dismissOnBackdrop: false);

        try
        {
            var pair = await session.StartPairAsync(token);
            token.ThrowIfCancellationRequested();
            if (!Current()) return;

            if (!IsValidSpotifyPairCode(pair.UserCode) ||
                !TryValidateSpotifyBrowserUrl(pair.VerificationUriComplete, pairOnly: true, out var pairUri) ||
                pairUri == null)
                throw new SpotifyAuthException(Loc.T("SpotifyAuthorizationIncomplete"), requiresReauth: true);

            if (!_isolated)
                Safe(() => BrowserLogin.Open(pairUri));

            var codeText = Text(pair.UserCode, 30, "Signal", 750);
            codeText.HorizontalAlignment = HorizontalAlignment.Center;
            var codeBox = Card(codeText, 8, "#111214", 14).Spaced(0, 16, 0, 16);
            codeBox.BorderBrush = BrushFor("#33343A");
            codeBox.BorderThickness = new Thickness(1);

            var pairActions = new WrapPanel { Orientation = Orientation.Horizontal };
            ActionButton(Loc.T("CopyCode"), () => Safe(() =>
            {
                Clipboard.SetText(pair.UserCode);
                Notify(Loc.T("SpotifyCodeCopied"));
            }), "copy", "Text").Spaced(0, 0, 8, 8).Put(pairActions);
            ActionButton(Loc.T("OpenInBrowser"), () => Safe(() => OpenValidatedSpotifyUrl(pairUri.AbsoluteUri, pairOnly: true)), "external-link").Spaced(0, 0, 8, 8).Put(pairActions);
            ActionButton(Loc.T("Cancel"), EndDialog).Spaced(0, 0, 0, 8).Put(pairActions);

            var panel = V(
                H(Spotify(26).Spaced(0, 0, 12), Paragraph(Loc.T("LinkSpotifyInBrowser"), 14)),
                codeBox,
                Paragraph(Loc.T("SpotifyPairWaiting"), 12.5, "Muted").Spaced(0, 0, 0, 16),
                pairActions);
            Modal(Loc.T("ConfirmOnSpotify"), panel, 490, keepTask: true, dismissOnBackdrop: false);

            bool ok = await session.CompletePairAsync(pair, token);
            token.ThrowIfCancellationRequested();
            if (!Current()) return;
            if (!ok)
            {
                EndDialog();
                LoginWarning(Loc.T("SpotifyConnection"), Loc.T("SpotifyAuthorizationIncomplete"), ConnectSpotifyCompanion);
                return;
            }

            SpotifyProfile? profile = null;
            try { profile = await client.GetProfileAsync(token, forceRefresh: true); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { profile = session.CachedProfile; }
            token.ThrowIfCancellationRequested();

            var restore = _isolated || string.IsNullOrWhiteSpace(profile?.Username)
                ? null
                : await Task.Run(() => Store.LoadSpotifyCache(profile.Username), token);
            token.ThrowIfCancellationRequested();
            if (!Current()) return;

            int rev = ++_spotifyRevision;
            _spotifySessionActive = true;
            Welcome.Content = null;
            EndDialog();
            if (restore != null) ApplySpotifyCache(restore);
            StartSpotifyDealer();
            DisplayAccount();
            UpdateFavoriteIcon();
            RefreshSidebar();
            if (_page == Page.Playlist && _activeList?.Kind is ListKind.Personal or ListKind.Favorites)
                Navigate(Page.Library);
            else if (GameIntegrationEnabled && _page == Page.Stations) StationsPage();
            else if (_page == Page.Settings) SettingsPage();
            else if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();

            Notify(Loc.F("SpotifyLinkedNotice", SpotifyDisplayName));

            _spotifyConnecting = false;
            ownsGuard = false;
            await RefreshSpotifyCompanion(rev, forceRefresh: restore == null, userTriggered: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || !Current()) return;
            EndDialog();
            LoginWarning(Loc.T("SpotifyConnection"), Friendly.Error(ex), ConnectSpotifyCompanion);
        }
        finally
        {
            if (ReferenceEquals(_dialogTask, handle)) EndDialog();
            if (ownsGuard)
            {
                _spotifyConnecting = false;
                if (!_shutting && _page == Page.Settings) SettingsPage();
            }
            RefreshSidebar();
        }
    }

    private void DisconnectSpotifyCompanion() => Run(async () =>
    {
        if (_spotifyConnecting) return;
        _spotifyConnecting = true;
        try
        {
            ++_spotifyRevision;
            _spotifySessionActive = false;
            StopSpotifyDealer(dispose: true);
            CancelSpotifyBackground();
            lock (_spotifyPersistGate)
            {
                _spotifyCacheGeneration++;
                _spotifySession?.SignOut(clearCache: true);
            }
            ResetSpotifySessionState(clearDiskCache: true);
        }
        finally { _spotifyConnecting = false; }
        Welcome.Content = null;
        DisplayAccount();
        if (_page == Page.Playlist && _activeList?.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist)
            Navigate(Page.Library);
        else if (_page == Page.Library) LibraryPage();
        else if (GameIntegrationEnabled && _page == Page.Stations) StationsPage();
        else if (_page == Page.Settings) SettingsPage();
        Notify(Loc.T("SpotifyUnlinked"));
        await Task.CompletedTask;
    });

    private async Task RefreshSpotifyCompanion(int? expectedRevision = null, bool forceRefresh = false, bool userTriggered = false)
    {
        if (!SpotifyLinked || _spotifyClient is not {} client) return;
        StartSpotifyDealer();
        int rev = expectedRevision ?? _spotifyRevision;
        long refreshSeq = ++_spotifyRefreshSeq;
        CancelSpotifyBackground();
        _spotifyLoading = true;
        if (forceRefresh && _spotifyLikedRaw.Count == 0)
            _spotifyFavoritesHydrated = false;
        if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();
        else if (_page == Page.Settings) SettingsPage();

        bool expired = false;
        try
        {
            await client.GetProfileAsync(Life, forceRefresh: forceRefresh);
            if (_shutting || rev != _spotifyRevision || refreshSeq != _spotifyRefreshSeq || !ReferenceEquals(client, _spotifyClient)) return;

            long folderVer = CurrentRemoteFolderMutationVersion("spotify");
            var (playlists, remoteFolders) = await client.GetUserPlaylistsWithFoldersAsync(Life);
            if (_shutting || rev != _spotifyRevision || refreshSeq != _spotifyRefreshSeq || !ReferenceEquals(client, _spotifyClient)) return;

            MergeSpotifyPlaylists(playlists, forceRefresh);
            ApplyRemotePlaylistFoldersWithFence("spotify", remoteFolders, folderVer);
            var now = DateTimeOffset.UtcNow;
            _lastSpotifySyncUtc = now;
            _lastSpotifyPlaylistsSyncUtc = now;
            DisplayAccount();
            SaveSpotifyCacheSoon();
            if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();
            else if (GameIntegrationEnabled && _page == Page.Stations) StationsPage();
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth)
        {
            expired = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA Spotify playlists: " + ex.GetType().Name);
        }
        finally
        {
            if (refreshSeq == _spotifyRefreshSeq && rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
            {
                _spotifyLoading = false;
                if (!_shutting && !expired)
                {
                    RefreshSidebar();
                    if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();
                    else if (_page == Page.Settings) SettingsPage();
                    DrainPendingSpotifyDealerWork(rev);
                }
            }
        }

        if (expired)
        {
            if (rev == _spotifyRevision && refreshSeq == _spotifyRefreshSeq)
                OnSpotifySessionExpired();
            return;
        }
        if (_shutting || rev != _spotifyRevision || refreshSeq != _spotifyRefreshSeq || !ReferenceEquals(client, _spotifyClient)) return;

        CancelSpotifyBackground();
        var bg = CancellationTokenSource.CreateLinkedTokenSource(Life);
        var ct = bg.Token;
        _spotifyBgTask = bg;
        Run(() => HydrateSpotifyLibraryBackgroundAsync(client, rev, forceRefresh, userTriggered, bg, ct), true);
    }

    private IReadOnlyDictionary<string, SpotifyTrackInfo>? BuildKnownSpotifyMetadataMap(string playlistId)
    {
        if (!_spotifyPlaylistRawTracks.TryGetValue(playlistId, out var existing) || existing.Count == 0)
            return null;
        var map = new Dictionary<string, SpotifyTrackInfo>(existing.Count, StringComparer.Ordinal);
        foreach (var t in existing)
        {
            if (!string.IsNullOrEmpty(t.Uri) && !string.IsNullOrEmpty(t.Title))
                map.TryAdd(t.Uri, t);
        }
        return map.Count > 0 ? map : null;
    }

    private bool MergeSpotifyPlaylists(List<SpotifyPlaylistInfo> fresh, bool forceRefresh)
    {
        bool changed = fresh.Count != _spotifyPlaylists.Count;
        var prevById = _spotifyPlaylists.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var alive = new HashSet<string>(StringComparer.Ordinal);
        List<string>? renamedLinkedIds = null;

        for (int i = 0; i < fresh.Count; i++)
        {
            var pl = fresh[i];
            alive.Add(pl.Id);
            if (prevById.TryGetValue(pl.Id, out var prev))
            {
                if (i >= _spotifyPlaylists.Count || _spotifyPlaylists[i].Id != pl.Id ||
                    prev.Name != pl.Name || prev.CanEditItems != pl.CanEditItems ||
                    prev.Description != pl.Description ||
                    (!string.IsNullOrEmpty(pl.CoverUrl) && prev.CoverUrl != pl.CoverUrl))
                    changed = true;

                string? knownRev = _spotifyPlaylistRevisions.TryGetValue(pl.Id, out var storedRev) && !string.IsNullOrEmpty(storedRev)
                    ? storedRev
                    : (!string.IsNullOrEmpty(prev.Revision) ? prev.Revision : null);
                bool hasBothRevs = !string.IsNullOrEmpty(pl.Revision) && !string.IsNullOrEmpty(knownRev);
                bool revMatches = hasBothRevs && string.Equals(knownRev, pl.Revision, StringComparison.Ordinal);
                bool revChanged = !string.IsNullOrEmpty(pl.Revision) && !revMatches;
                bool hasRawEntry = _spotifyPlaylistRawTracks.TryGetValue(pl.Id, out var existingRaw);
                bool lenChanged = pl.Length != prev.Length;
                bool missingRaw = !hasRawEntry || (pl.Length > 0 && existingRaw!.Count == 0);
                if (forceRefresh || revChanged || lenChanged || missingRaw)
                {
                    _spotifyHydratedIds.Remove(pl.Id);
                    changed = true;
                }
                else if (prev.Name != pl.Name && _spotifyHydratedIds.Contains(pl.Id))
                {
                    (renamedLinkedIds ??= []).Add(pl.Id);
                }
            }
            else
            {
                changed = true;
                _spotifyHydratedIds.Remove(pl.Id);
            }
        }

        string? keepOpenId = _page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyPlaylist } openPl && IsValidSpotifyBase62Id(openPl.Id)
            ? openPl.Id : null;
        foreach (var stale in _spotifyPlaylistRawTracks.Keys
            .Where(id => !alive.Contains(id) &&
                         !string.Equals(id, keepOpenId, StringComparison.Ordinal) &&
                         !Store.Prefs.SpotifyMirrors.ContainsKey(id) &&
                         !Store.Prefs.SpotifySources.Values.Any(s => s != null && string.Equals(s.PlaylistId, id, StringComparison.Ordinal)))
            .ToList())
        {
            _spotifyPlaylistRawTracks.Remove(stale);
            _spotifyPlaylistRevisions.Remove(stale);
            _spotifyHydratedIds.Remove(stale);
            RemoveExternalSpotifyMix(stale);
            changed = true;
        }

        foreach (var id in alive)
            RemoveExternalSpotifyMix(id);

        _spotifyPlaylists = fresh;
        _spotifyLibrary = fresh.Select(pl =>
        {
            _spotifyPlaylistRawTracks.TryGetValue(pl.Id, out var raw);
            return BuildSpotifyMix(pl, raw);
        }).ToList();
        UpdateSpotifyDealerWatchedPlaylists();
        if (GameIntegrationEnabled && renamedLinkedIds != null)
        {
            foreach (string rid in renamedLinkedIds)
            {
                if (FindAllMirroredSpotifyMixerIds(rid).Any(OnWheel) || (_library.Count == 0 && HasStoredSpotifyBinding(rid)))
                    Run(() => AutoSyncMirroredSpotifyStationAsync(rid, sourceChanged: true), true);
            }
        }
        return changed;
    }

    private static bool AreSpotifyRawTracksEqual(IReadOnlyList<SpotifyTrackInfo>? a, IReadOnlyList<SpotifyTrackInfo> b)
    {
        if (a == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (!string.Equals(x.Uri, y.Uri, StringComparison.Ordinal) ||
                !string.Equals(x.ItemId, y.ItemId, StringComparison.Ordinal) ||
                x.AddedAt != y.AddedAt ||
                !string.Equals(x.Title, y.Title, StringComparison.Ordinal) ||
                !string.Equals(x.Artist, y.Artist, StringComparison.Ordinal) ||
                !string.Equals(x.Isrc, y.Isrc, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private async Task HydrateSpotifyLibraryBackgroundAsync(SpotifyClient client, int rev, bool forceRefresh, bool userTriggered, CancellationTokenSource bg, CancellationToken ct)
    {
        _spotifyHydrating = true;
        try
        {
            // Hydrate Liked Songs and pending playlists concurrently (bounded concurrency 3)
            // so playlist durations and track lists appear 3-4x faster without waiting on Liked Songs first.
            async Task HydrateLikedAsync()
            {
                if (ct.IsCancellationRequested || (!forceRefresh && _spotifyFavoritesHydrated)) return;
                int likedVer = _spotifyLikedMutationVersion;
                try
                {
                    var (liked, syncToken) = await client.GetLikedSongsAsync(ct);
                    if (ct.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                    if (_spotifyLikedWriteCount > 0 || likedVer != _spotifyLikedMutationVersion)
                        _pendingSpotifyLikedSync = true;
                    else
                        ApplySpotifyLikedSongs(liked, syncToken);
                    DrainPendingSpotifyDealerWork(rev);
                }
                catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify hydrate liked: " + ex.GetType().Name); }
            }
            Task likedTask = HydrateLikedAsync();

            string? openId = _page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyPlaylist } openPl ? openPl.Id : null;
            var pending = _spotifyPlaylists
                .Where(p => forceRefresh || !_spotifyHydratedIds.Contains(p.Id))
                .OrderByDescending(p => string.Equals(p.Id, openId, StringComparison.Ordinal))
                .ThenByDescending(p => GameIntegrationEnabled && FindAllMirroredSpotifyMixerIds(p.Id).Any(OnWheel))
                .ThenBy(p => p.Length <= 0 ? 0 : p.Length)
                .ToList();

            using var playlistGate = new SemaphoreSlim(3, 3);
            var playlistTasks = pending.Select(async pl =>
            {
                bool entered = false;
                try
                {
                    await playlistGate.WaitAsync(ct);
                    entered = true;
                    if (ct.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                    if (!forceRefresh && _spotifyHydratedIds.Contains(pl.Id)) return;
                    if (_spotifyPlaylistWrites.Contains(pl.Id) || !_spotifyPlaylistRefreshInFlight.Add(pl.Id)) return;
                    int mutVer = _spotifyPlaylistMutationVersions.GetValueOrDefault(pl.Id);
                    try
                    {
                        var knownMeta = forceRefresh ? null : BuildKnownSpotifyMetadataMap(pl.Id);
                        var (info, rawTracks) = await client.GetPlaylistTracksAsync(pl.Id, knownMeta, ct);
                        if (ct.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                        // A newer library snapshot may have removed this playlist
                        // while its tracks were in flight. Never follow it again.
                        if (info.Id != pl.Id || !_spotifyPlaylists.Any(p => p.Id == pl.Id)) return;
                        if (_spotifyPlaylistWrites.Contains(pl.Id) || mutVer != _spotifyPlaylistMutationVersions.GetValueOrDefault(pl.Id))
                        {
                            _pendingSpotifyPlaylistIds.Add(pl.Id);
                            return;
                        }
                        ApplyHydratedSpotifyPlaylist(info, rawTracks, updateOpenView: true);
                    }
                    catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify hydrate playlist: " + ex.GetType().Name); }
                    finally { if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient)) _spotifyPlaylistRefreshInFlight.Remove(pl.Id); }
                }
                finally { if (entered) playlistGate.Release(); }
            }).ToList();

            await Task.WhenAll(playlistTasks.Append(likedTask));
            if (userTriggered && !ct.IsCancellationRequested && !_shutting && rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                Notify(Loc.T("SpotifyLibraryUpdated"));
            if (!ct.IsCancellationRequested && !_shutting && rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                ReconcileLinkedStationsIfReady();
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify hydrate: " + ex.GetType().Name); }
        finally
        {
            if (ReferenceEquals(_spotifyBgTask, bg))
            {
                _spotifyBgTask = null;
                _spotifyHydrating = false;
                if (!_shutting && rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                {
                    if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();
                    else if (_page == Page.Settings) SettingsPage();
                    DrainPendingSpotifyDealerWork(rev);
                }
            }
            bg.Dispose();
        }
    }

    private void RefreshVisibleTrackRowHearts()
    {
        if (_trackList?.ItemsSource is not ObservableCollection<TrackItem> rows) return;
        bool canFav = CanFavorite;
        for (int i = 0; i < rows.Count; i++)
            rows[i].UpdateHeart(IsSaved(rows[i].Item), canFav);
    }

    private void ApplySpotifyLikedSongs(List<SpotifyTrackInfo> liked, string syncToken, bool triggerMirrorSync = true)
    {
        _spotifyLikedRaw = liked;
        _spotifyLikedUris = new HashSet<string>(liked.Select(t => t.Uri).Where(u => !string.IsNullOrEmpty(u)), StringComparer.Ordinal);
        RebuildSpotifyLikedIsrcIndex();
        _spotifyLikedSyncToken = syncToken ?? "";
        _spotifyFavoritesHydrated = true;
        _spotifyFavoriteTracks = liked.Select(ToSpotifyDisplayTrack).ToList();
        var now = DateTimeOffset.UtcNow;
        _lastSpotifySyncUtc = now;
        _lastSpotifyLikedSyncUtc = now;
        UpdateFavoriteIcon();
        RefreshVisibleTrackRowHearts();
        SaveSpotifyCacheSoon();

        if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();
        else if (GameIntegrationEnabled && _page == Page.Stations) StationsPage();
        else if (_page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyFavorites } && _readingPlaylist == null)
        {
            _activeList = CurrentSpotifyFavoritesMix();
            DrawList(_activeList);
            StartBackgroundSpotifyResolution(_activeList);
        }
        if (GameIntegrationEnabled && triggerMirrorSync)
            Run(() => AutoSyncMirroredSpotifyStationAsync(SpotifyFavoritesId, sourceChanged: true), true);
    }

    private void ApplyHydratedSpotifyPlaylist(SpotifyPlaylistInfo info, List<SpotifyTrackInfo> rawTracks, bool updateOpenView, bool triggerMirrorSync = true)
    {
        _spotifyPlaylistRawTracks.TryGetValue(info.Id, out var prevRaw);
        _spotifyPlaylistRevisions.TryGetValue(info.Id, out var prevRev);

        _spotifyPlaylistRawTracks[info.Id] = rawTracks;
        _spotifyPlaylistRevisions[info.Id] = info.Revision;
        _spotifyHydratedIds.Add(info.Id);
        RemoveExternalSpotifyMix(info.Id);

        int plIdx = _spotifyPlaylists.FindIndex(p => p.Id == info.Id);
        bool inserted = plIdx < 0;
        if (plIdx >= 0) _spotifyPlaylists[plIdx] = info;
        else _spotifyPlaylists.Insert(0, info);
        if (inserted) UpdateSpotifyDealerWatchedPlaylists();

        bool rawChanged = !AreSpotifyRawTracksEqual(prevRaw, rawTracks);
        bool revChanged = !string.IsNullOrEmpty(info.Revision) &&
            !string.Equals(prevRev, info.Revision, StringComparison.Ordinal);

        var updated = BuildSpotifyMix(info, rawTracks);
        bool changed = true;
        int libIdx = _spotifyLibrary.FindIndex(m => m.Id == info.Id);
        if (libIdx >= 0)
        {
            var prev = _spotifyLibrary[libIdx];
            changed = rawChanged || revChanged ||
                prev.Title != updated.Title ||
                prev.Description != updated.Description ||
                prev.Total != updated.Total ||
                prev.Cover != updated.Cover ||
                prev.Owned != updated.Owned ||
                prev.Revision != updated.Revision ||
                prev.Tracks.Count != updated.Tracks.Count ||
                !prev.Tracks.Select(t => (t.DisplayKey, t.SpotifyUri)).SequenceEqual(updated.Tracks.Select(t => (t.DisplayKey, t.SpotifyUri)));
            _spotifyLibrary[libIdx] = updated;
        }
        else _spotifyLibrary.Insert(0, updated);

        _lastSpotifySyncUtc = DateTimeOffset.UtcNow;
        SaveSpotifyCacheSoon();
        _refreshPlaylistRow?.Invoke(updated);

        if (changed && _page == Page.Library && !SearchBox.IsKeyboardFocused)
            LibraryPage();
        else if (changed && GameIntegrationEnabled && _page == Page.Stations)
            StationsPage();
        if (updateOpenView && _page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyPlaylist } open &&
            open.Id == updated.Id && _readingPlaylist == null)
        {
            bool openDiffers = changed ||
                open.Title != updated.Title ||
                open.Description != updated.Description ||
                open.Total != updated.Total ||
                open.Cover != updated.Cover ||
                open.Revision != updated.Revision ||
                open.Tracks.Count != updated.Tracks.Count ||
                !open.Tracks.Select(t => (t.DisplayKey, t.SpotifyUri)).SequenceEqual(updated.Tracks.Select(t => (t.DisplayKey, t.SpotifyUri)));
            if (openDiffers)
            {
                _activeList = updated;
                DrawList(updated);
                StartBackgroundSpotifyResolution(updated);
            }
        }
        if (GameIntegrationEnabled && triggerMirrorSync)
            Run(() => AutoSyncMirroredSpotifyStationAsync(info.Id, sourceChanged: changed || inserted), true);
    }

    private async Task SyncSpotifyLikedDeltaAsync(bool fromDealer)
    {
        if (!SpotifyLinked || _shutting || _spotifyConnecting) return;
        if (_spotifyClient is not {} client) return;

        if (_spotifyLikedSyncBusy || _spotifyLikedWriteCount > 0 || (_spotifyHydrating && !_spotifyFavoritesHydrated))
        {
            if (fromDealer) _pendingSpotifyLikedSync = true;
            return;
        }

        int rev = _spotifyRevision;
        int likedVer = _spotifyLikedMutationVersion;
        _spotifyLikedSyncBusy = true;
        var started = _spotifyUtcNow();
        _lastSpotifyLikedSyncUtc = started;
        _lastSpotifySyncUtc = started;
        try
        {
            bool fullLikedFallback = !_spotifyFavoritesHydrated || string.IsNullOrWhiteSpace(_spotifyLikedSyncToken);
            if (!fullLikedFallback)
            {
                var (deltaPossible, changes, newToken) = await client.GetLikedSongsDeltaAsync(_spotifyLikedSyncToken, Life);
                if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                if (_spotifyLikedWriteCount > 0 || likedVer != _spotifyLikedMutationVersion)
                {
                    _pendingSpotifyLikedSync = true;
                    return;
                }
                if (!deltaPossible)
                {
                    fullLikedFallback = true;
                }
                else
                {
                    var toRemove = new HashSet<string>(StringComparer.Ordinal);
                    var toAdd = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
                    foreach (var (uri, addedAt, isRemoved) in changes)
                    {
                        if (isRemoved)
                        {
                            toAdd.Remove(uri);
                            if (_spotifyLikedUris.Contains(uri)) toRemove.Add(uri);
                        }
                        else
                        {
                            toRemove.Remove(uri);
                            if (!_spotifyLikedUris.Contains(uri)) toAdd[uri] = addedAt;
                        }
                    }

                    bool likedChanged = toRemove.Count > 0 || toAdd.Count > 0;
                    if (likedChanged)
                    {
                        Dictionary<string, SpotifyTrackInfo> newMeta = [];
                        if (toAdd.Count > 0)
                        {
                            newMeta = await client.GetTracksMetadataAsync(toAdd.Keys, Life);
                            if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                            if (_spotifyLikedWriteCount > 0 || likedVer != _spotifyLikedMutationVersion)
                            {
                                _pendingSpotifyLikedSync = true;
                                return;
                            }
                        }

                        if (toAdd.Count > 0 && newMeta.Count < toAdd.Count)
                        {
                            fullLikedFallback = true;
                        }
                        else
                        {
                            string nextToken = !string.IsNullOrWhiteSpace(newToken) ? newToken : _spotifyLikedSyncToken;
                            var updatedRaw = _spotifyLikedRaw.Where(t => !toRemove.Contains(t.Uri)).ToList();
                            foreach (var (uri, addedAt) in toAdd)
                            {
                                if (newMeta.TryGetValue(uri, out var info))
                                    updatedRaw.Add(info with { AddedAt = addedAt ?? DateTimeOffset.UtcNow });
                            }
                            updatedRaw.Sort((a, b) => (b.AddedAt ?? DateTimeOffset.MinValue).CompareTo(a.AddedAt ?? DateTimeOffset.MinValue));
                            ApplySpotifyLikedSongs(updatedRaw, nextToken);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(newToken) && !string.Equals(_spotifyLikedSyncToken, newToken, StringComparison.Ordinal))
                    {
                        _spotifyLikedSyncToken = newToken;
                        SaveSpotifyCacheSoon();
                    }
                }
            }
            if (fullLikedFallback)
            {
                var (liked, syncToken) = await client.GetLikedSongsAsync(Life);
                if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                if (_spotifyLikedWriteCount > 0 || likedVer != _spotifyLikedMutationVersion)
                {
                    _pendingSpotifyLikedSync = true;
                    return;
                }
                if (liked.Count != _spotifyLikedRaw.Count ||
                    !liked.Select(t => t.Uri).SequenceEqual(_spotifyLikedRaw.Select(t => t.Uri)) ||
                    !_spotifyFavoritesHydrated)
                    ApplySpotifyLikedSongs(liked, syncToken);
                else if (!string.IsNullOrWhiteSpace(syncToken) && !string.Equals(_spotifyLikedSyncToken, syncToken, StringComparison.Ordinal))
                {
                    _spotifyLikedSyncToken = syncToken;
                    SaveSpotifyCacheSoon();
                }
            }
            // A successful, unchanged delta confirms the copy already in memory.
            if (GameIntegrationEnabled && _spotifyMirrorRechecks.Contains(SpotifyFavoritesId))
                Run(() => AutoSyncMirroredSpotifyStationAsync(SpotifyFavoritesId), true);
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify liked live sync: " + ex.GetType().Name); }
        finally
        {
            if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
            {
                _spotifyLikedSyncBusy = false;
                DrainPendingSpotifyDealerWork(rev);
            }
        }
    }

    private bool IsOpenSpotifyPlaylist(string id) =>
        _page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyPlaylist } open && open.Id == id;

    private bool ResumeCachedSpotifyMirror(SpotifyPlaylistInfo info)
    {
        // Never replace a saved station with an unconfirmed or partial cache.
        if (!GameIntegrationEnabled || !info.CanView || string.IsNullOrEmpty(info.Revision) ||
            _spotifyPlaylistRevisions.GetValueOrDefault(info.Id) != info.Revision ||
            !_spotifyHydratedIds.Contains(info.Id) ||
            !_spotifyPlaylistRawTracks.TryGetValue(info.Id, out var raw) || raw.Count != info.Length)
            return false;
        Run(() => AutoSyncMirroredSpotifyStationAsync(info.Id), true);
        return true;
    }

    private async Task RefreshSingleSpotifyPlaylistFromPushAsync(string playlistId)
    {
        if (!SpotifyLinked || _shutting || _spotifyConnecting || !IsValidSpotifyBase62Id(playlistId)) return;
        if (_spotifyClient is not {} client) return;
        // A push can already be queued on the dispatcher when the mode changes.
        bool stationOnly = !IsOpenSpotifyPlaylist(playlistId) && !_spotifyPlaylists.Any(p => p.Id == playlistId);
        if (stationOnly && !GameIntegrationEnabled) return;
        var ct = stationOnly ? GameIntegrationToken : Life;
        if (_spotifyPlaylistWrites.Contains(playlistId))
        {
            _pendingSpotifyPlaylistIds.Add(playlistId);
            return;
        }

        if (_spotifyLoading || !_spotifyPlaylistRefreshInFlight.Add(playlistId))
        {
            _pendingSpotifyPlaylistIds.Add(playlistId);
            return;
        }

        int rev = _spotifyRevision;
        int mutVer = _spotifyPlaylistMutationVersions.GetValueOrDefault(playlistId);
        try
        {
            var (info, rawTracks) = await client.GetPlaylistTracksAsync(playlistId, BuildKnownSpotifyMetadataMap(playlistId), ct);
            if (ct.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
            if (info.Id != playlistId || !info.CanView) return;
            if (_spotifyPlaylistWrites.Contains(playlistId) || mutVer != _spotifyPlaylistMutationVersions.GetValueOrDefault(playlistId))
            {
                _pendingSpotifyPlaylistIds.Add(playlistId);
                return;
            }

            if (_spotifyPlaylists.Any(p => p.Id == info.Id))
            {
                ApplyHydratedSpotifyPlaylist(info, rawTracks, updateOpenView: true);
            }
            else
            {
                // External/public playlist opened directly by URL (not in rootlist).
                _spotifyPlaylistRawTracks.TryGetValue(info.Id, out var prevRaw);
                _spotifyPlaylistRevisions.TryGetValue(info.Id, out var prevRev);
                _spotifyPlaylistRawTracks[info.Id] = rawTracks;
                _spotifyPlaylistRevisions[info.Id] = info.Revision;
                _spotifyHydratedIds.Add(info.Id);

                var updated = BuildSpotifyMix(info, rawTracks);
                CacheExternalSpotifyMix(updated);
                bool changed = !AreSpotifyRawTracksEqual(prevRaw, rawTracks) ||
                    (!string.IsNullOrEmpty(info.Revision) && !string.Equals(prevRev, info.Revision, StringComparison.Ordinal));
                if (_page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyPlaylist } open &&
                    open.Id == info.Id && _readingPlaylist == null)
                {
                    if (changed || open.Title != updated.Title || open.Total != updated.Total || open.Tracks.Count != updated.Tracks.Count)
                    {
                        _activeList = updated;
                        DrawList(updated);
                        StartBackgroundSpotifyResolution(updated);
                    }
                }
                if (GameIntegrationEnabled)
                    Run(() => AutoSyncMirroredSpotifyStationAsync(info.Id, sourceChanged: changed), true);
            }
        }
        catch (Exception) when (stationOnly && ct.IsCancellationRequested) { }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
        catch (SpotifyTrackNotFoundException)
        {
            Run(() => SyncSpotifyRootlistAsync(fromDealer: true), true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify push playlist sync: " + ex.GetType().Name); }
        finally
        {
            if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
            {
                _spotifyPlaylistRefreshInFlight.Remove(playlistId);
                if (!_shutting && SpotifyLinked && _pendingSpotifyPlaylistIds.Remove(playlistId))
                    Run(() => RefreshSingleSpotifyPlaylistFromPushAsync(playlistId), true);
            }
        }
    }

    private async Task SyncSpotifyRootlistAsync(bool fromDealer)
    {
        if (!SpotifyLinked || _shutting || _spotifyConnecting) return;
        if (_spotifyClient is not {} client) return;

        if (_spotifyLoading || _spotifyRootlistSyncBusy)
        {
            if (fromDealer) _pendingSpotifyRootlistSync = true;
            return;
        }

        int rev = _spotifyRevision;
        _spotifyRootlistSyncBusy = true;
        var started = _spotifyUtcNow();
        _lastSpotifyPlaylistsSyncUtc = started;
        _lastSpotifySyncUtc = started;
        bool shouldHydrate = false;
        try
        {
            long folderVer = CurrentRemoteFolderMutationVersion("spotify");
            var (freshLists, remoteFolders) = await client.GetUserPlaylistsWithFoldersAsync(Life);
            if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;

            bool changed = MergeSpotifyPlaylists(freshLists, forceRefresh: false);
            bool foldersChanged = ApplyRemotePlaylistFoldersWithFence("spotify", remoteFolders, folderVer);
            if (changed || foldersChanged)
            {
                SaveSpotifyCacheSoon();
                if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();
                else if (GameIntegrationEnabled && _page == Page.Stations) StationsPage();
            }
            shouldHydrate = !_spotifyPlaylistSyncBusy && (fromDealer || !_spotifyHydrating);
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); return; }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify playlist live sync: " + ex.GetType().Name); return; }
        finally
        {
            if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
            {
                _spotifyRootlistSyncBusy = false;
                DrainPendingSpotifyDealerWork(rev);
            }
        }

        if (!shouldHydrate || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
        _spotifyPlaylistSyncBusy = true;
        try
        {

            string? openId = _page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyPlaylist } openPl
                ? openPl.Id : null;

            bool resumingMirrors = GameIntegrationEnabled && _spotifyMirrorRechecks.Count > 0;
            if (resumingMirrors)
                _spotifyMirrorRechecks.RemoveWhere(id => !FindAllMirroredSpotifyMixerIds(id).Any(OnWheel));
            var dirty = _spotifyPlaylists
                .Where(p => (!_spotifyHydratedIds.Contains(p.Id) || resumingMirrors && _spotifyMirrorRechecks.Contains(p.Id)) &&
                            !_spotifyPlaylistWrites.Contains(p.Id) &&
                            !_spotifyPlaylistRefreshInFlight.Contains(p.Id))
                .OrderByDescending(p => string.Equals(p.Id, openId, StringComparison.Ordinal))
                .ThenByDescending(p => GameIntegrationEnabled && FindAllMirroredSpotifyMixerIds(p.Id).Any(OnWheel))
                .ThenBy(p => resumingMirrors && _spotifyHydratedIds.Contains(p.Id))
                .Take(fromDealer ? 5 : 3)
                .ToList();

            foreach (var pl in dirty)
            {
                if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                if (_spotifyPlaylistWrites.Contains(pl.Id) || _spotifyPlaylistRefreshInFlight.Contains(pl.Id)) continue;
                bool stationOnly = _spotifyHydratedIds.Contains(pl.Id);
                if (stationOnly && (!GameIntegrationEnabled || !_spotifyMirrorRechecks.Contains(pl.Id) || ResumeCachedSpotifyMirror(pl))) continue;
                var ct = stationOnly ? GameIntegrationToken : Life;
                _spotifyPlaylistRefreshInFlight.Add(pl.Id);
                int mutVer = _spotifyPlaylistMutationVersions.GetValueOrDefault(pl.Id);
                try
                {
                    var (info, rawTracks) = await client.GetPlaylistTracksAsync(pl.Id, BuildKnownSpotifyMetadataMap(pl.Id), ct);
                    if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                    if (ct.IsCancellationRequested || info.Id != pl.Id || !info.CanView || !_spotifyPlaylists.Any(p => p.Id == pl.Id)) continue;
                    if (_spotifyPlaylistWrites.Contains(pl.Id) || mutVer != _spotifyPlaylistMutationVersions.GetValueOrDefault(pl.Id))
                    {
                        _pendingSpotifyPlaylistIds.Add(pl.Id);
                        continue;
                    }
                    ApplyHydratedSpotifyPlaylist(info, rawTracks, updateOpenView: true);
                }
                catch (Exception) when (stationOnly && ct.IsCancellationRequested) { }
                catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); return; }
                catch (OperationCanceledException) when (Life.IsCancellationRequested || _shutting) { return; }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify dirty playlist sync: " + ex.GetType().Name); }
                finally
                {
                    if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                        _spotifyPlaylistRefreshInFlight.Remove(pl.Id);
                }
            }

            // Also check external/public Spotify playlists (currently open OR mirrored on the radio wheel, not in rootlist).
            // Prioritize the currently open external playlist and rotate through the remaining ones in round-robin order.
            const int maxExternalChecksPerCycle = 3;
            bool IsEligibleExternal(string id) =>
                IsValidSpotifyBase62Id(id) &&
                !_spotifyPlaylists.Any(p => p.Id == id) &&
                !_spotifyPlaylistRefreshInFlight.Contains(id) &&
                !_spotifyPlaylistWrites.Contains(id);

            string? priorityExternalOpen = openId != null && _readingPlaylist == null && IsEligibleExternal(openId)
                ? openId : null;

            var otherExternal = new List<string>();
            var seenExternal = new HashSet<string>(StringComparer.Ordinal);
            if (priorityExternalOpen != null) seenExternal.Add(priorityExternalOpen);
            if (GameIntegrationEnabled)
            {
                foreach (var st in Store.Stations.Concat(Store.Prefs.DisabledStations))
                {
                    if (SpotifySourceOf(st.Id) is {} src && IsEligibleExternal(src.PlaylistId) && seenExternal.Add(src.PlaylistId))
                        otherExternal.Add(src.PlaylistId);
                }
                foreach (var id in _spotifyMirrorRechecks)
                    if (IsEligibleExternal(id) && seenExternal.Add(id)) otherExternal.Add(id);
            }

            var externalBatch = new List<string>(maxExternalChecksPerCycle);
            if (priorityExternalOpen != null)
                externalBatch.Add(priorityExternalOpen);

            int remainingSlots = maxExternalChecksPerCycle - externalBatch.Count;
            if (remainingSlots > 0 && otherExternal.Count > 0)
            {
                int take = Math.Min(remainingSlots, otherExternal.Count);
                if (_spotifyExternalPollCursor < 0) _spotifyExternalPollCursor = 0;
                int start = _spotifyExternalPollCursor % otherExternal.Count;
                for (int i = 0; i < take; i++)
                    externalBatch.Add(otherExternal[(start + i) % otherExternal.Count]);
                _spotifyExternalPollCursor = (start + take) % otherExternal.Count;
            }

            foreach (var extId in externalBatch)
            {
                if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                bool stationOnly = !IsOpenSpotifyPlaylist(extId);
                if (stationOnly && !GameIntegrationEnabled) continue;
                var ct = stationOnly ? GameIntegrationToken : Life;
                try
                {
                    var summary = await client.GetPlaylistSummaryAsync(extId, ct);
                    if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                    if (!ct.IsCancellationRequested && summary is { CanView: true } && summary.Id == extId)
                    {
                        _spotifyPlaylistRevisions.TryGetValue(extId, out var knownRev);
                        bool urlRevChanged = !string.IsNullOrEmpty(summary.Revision) &&
                            !string.Equals(knownRev, summary.Revision, StringComparison.Ordinal);
                        if (urlRevChanged || (GameIntegrationEnabled && _spotifyMirrorRechecks.Contains(extId) && !ResumeCachedSpotifyMirror(summary)))
                            Run(() => RefreshSingleSpotifyPlaylistFromPushAsync(extId), true);
                    }
                }
                catch (Exception) when (stationOnly && ct.IsCancellationRequested) { }
                catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); return; }
                catch (OperationCanceledException) when (Life.IsCancellationRequested || _shutting) { return; }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify external playlist check: " + ex.GetType().Name); }
            }

            if (GameIntegrationEnabled && !_shutting && rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                await RetryPendingSpotifyMirrorsAsync();
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify playlist live sync: " + ex.GetType().Name); }
        finally
        {
            if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
            {
                _spotifyPlaylistSyncBusy = false;
                DrainPendingSpotifyDealerWork(rev);
            }
        }
    }

    private async Task SyncSpotifyExternalChangesAsync(bool triggeredByActivation, bool ignoreCooldown = false)
    {
        if (!SpotifyLinked || _shutting || _spotifyConnecting) return;
        QueueSpotifyMirrorRechecksWhenReady();
        var now = _spotifyUtcNow();
        bool visible = WindowState != WindowState.Minimized;
        bool dealerUp = SpotifyDealerConnected;

        // Adaptive intervals:
        // - When Dealer WS is connected:
        //   * Likes arrive in ~0.3-0.5s via CollectionChanged push; gentle safety-net poll (45s active / 90s minimized; 2s on activation if no recent push).
        //   * Playlists run a 1-call metaItems rootlist check (~80ms) to promptly catch followed friend playlists (14s active / 45s minimized / 1.5s activation).
        // - When Dealer WS is disconnected (fallback):
        //   * Likes delta every 3.5s active / 30s minimized / 1.5s activation.
        //   * Playlists every 10s active / 30s minimized / 1.5s activation.
        bool recentDealerPush = dealerUp && (now - _lastSpotifyDealerPushUtc).TotalSeconds < 2.0;

        double likedInterval = dealerUp
            ? (triggeredByActivation ? 2.0 : (visible ? 45.0 : 90.0))
            : (triggeredByActivation ? 1.5 : (visible ? 3.5 : 30.0));
        double playlistInterval = dealerUp
            ? (triggeredByActivation ? 0.5 : (visible ? 5.0 : 25.0))
            : (triggeredByActivation ? 0.5 : (visible ? 2.5 : 25.0));

        bool likedDue = ignoreCooldown ||
            (!recentDealerPush && (now - _lastSpotifyLikedSyncUtc).TotalSeconds >= likedInterval);
        bool playlistsDue = ignoreCooldown ||
            (now - _lastSpotifyPlaylistsSyncUtc).TotalSeconds >= playlistInterval;
        bool mirrorRetryDue = GameIntegrationEnabled && HasDueSpotifyMirrorRetries(now);

        if (!likedDue && !playlistsDue && !mirrorRetryDue) return;

        Task? likedTask = likedDue && !_spotifyLoading && (!_spotifyHydrating || _spotifyFavoritesHydrated)
            ? SyncSpotifyLikedDeltaAsync(fromDealer: false)
            : null;
        Task? playlistsTask = playlistsDue && !_spotifyLoading
            ? SyncSpotifyRootlistAsync(fromDealer: false)
            : null;

        if (likedTask != null && playlistsTask != null)
            await Task.WhenAll(likedTask, playlistsTask);
        else if (likedTask != null)
            await likedTask;
        else if (playlistsTask != null)
            await playlistsTask;

        if (GameIntegrationEnabled && !_shutting && SpotifyLinked && !_spotifyConnecting)
        {
            await RetryPendingSpotifyMirrorsAsync();
            ReconcileLinkedStationsIfReady();
        }
    }

    private void TriggerSpotifyPlaylistOpenCheck(Mix list)
    {
        if (!SpotifyLinked || _shutting || _spotifyConnecting || _spotifyClient is not {} client) return;
        bool isFav = list.Kind == ListKind.SpotifyFavorites;
        string key = isFav ? SpotifyFavoritesId : list.Id;
        bool linkedToRadio = GameIntegrationEnabled &&
            (FindAllMirroredSpotifyMixerIds(key).Any(OnWheel) || (_library.Count == 0 && HasStoredSpotifyBinding(key)));
        if (_isolated && !linkedToRadio) return;
        if (linkedToRadio &&
            (isFav ? (_spotifyFavoritesHydrated && _spotifyLikedWriteCount == 0)
                   : (_spotifyHydratedIds.Contains(list.Id) && !_spotifyPlaylistWrites.Contains(list.Id))) &&
            (IsSpotifySourceDrifted(key) || (_library.Count == 0 && HasStoredSpotifyBinding(key))))
        {
            Run(() => AutoSyncMirroredSpotifyStationAsync(key), true);
        }
        var now = _spotifyUtcNow();
        if (_lastSpotifyOpenCheckUtc.TryGetValue(key, out var last) && (now - last).TotalSeconds < 10.0) return;
        _lastSpotifyOpenCheckUtc[key] = now;
        if (isFav)
        {
            if (!_spotifyLikedSyncBusy && _spotifyLikedWriteCount == 0 && !_spotifyLoading)
                Run(() => SyncSpotifyLikedDeltaAsync(fromDealer: false), true);
            return;
        }
        if (!IsValidSpotifyBase62Id(list.Id) || _spotifyLoading || _spotifyPlaylistWrites.Contains(list.Id) ||
            _spotifyPlaylistRefreshInFlight.Contains(list.Id) || !_spotifyOpenCheckInFlight.Add(list.Id))
            return;
        int rev = _spotifyRevision;
        Run(async () =>
        {
            try
            {
                var summary = await client.GetPlaylistSummaryAsync(list.Id, Life);
                if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                if (summary is not { CanView: true } || summary.Id != list.Id) return;
                _spotifyPlaylistRevisions.TryGetValue(list.Id, out var knownRev);
                bool revChanged = !string.IsNullOrEmpty(summary.Revision) &&
                    !string.Equals(knownRev, summary.Revision, StringComparison.Ordinal);
                bool hasRaw = _spotifyPlaylistRawTracks.TryGetValue(list.Id, out var raw);
                bool lenChanged = !hasRaw || (summary.Length > 0 && raw!.Count != summary.Length);
                if (revChanged || lenChanged)
                    Run(() => RefreshSingleSpotifyPlaylistFromPushAsync(list.Id), true);
            }
            catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify open check: " + ex.GetType().Name); }
            finally
            {
                if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                    _spotifyOpenCheckInFlight.Remove(list.Id);
            }
        }, true);
    }

    // ---- Opening, Viewing, and Background Batch Resolution of Spotify Lists ----

    private void ShowSpotifyPlaylist(Mix list, bool refresh, bool autoPlay, bool forceRefresh)
    {
        CheckListOwner();
        int initialRequest = _playRevision;
        if (_page != Page.Playlist) _return = _page;
        _typing?.Cancel();
        NavigateCore(Page.Playlist, list);

        bool isFav = list.Kind == ListKind.SpotifyFavorites;
        bool inLibrary = false;
        bool hasCachedExternal = false;
        if (!forceRefresh && SpotifyLinked)
        {
            if (isFav) list = CurrentSpotifyFavoritesMix();
            else if (_spotifyLibrary.FirstOrDefault(m => m.Id == list.Id) is {} cached)
            {
                list = cached;
                inLibrary = true;
            }
            else if (_spotifyExternalMixCache.TryGetValue(list.Id, out var extCached))
            {
                list = extCached;
                hasCachedExternal = true;
            }
        }
        else if (!isFav && SpotifyLinked)
        {
            inLibrary = _spotifyLibrary.Any(m => m.Id == list.Id);
        }
        _activeList = list;
        UpdateSpotifyDealerWatchedPlaylists();
        _playlistFilter = null;
        var token = PageToken();
        var request = _viewTask!;
        _appendPage = null;

        bool hasCachedData = list.Tracks.Count > 0 || (list.Total == 0 && (inLibrary || hasCachedExternal));
        bool alreadyHydrated = !forceRefresh && SpotifyLinked &&
            (isFav ? _spotifyFavoritesHydrated : (_spotifyHydratedIds.Contains(list.Id) && hasCachedData));
        bool canLoad = refresh && !alreadyHydrated;
        if (canLoad && !SpotifyLinked)
        {
            DrawList(list, false, list.Tracks.Count == 0 ? Loc.T("LinkSpotifyToLoadThisPlaylist") : null);
            return;
        }

        DrawList(list, canLoad && (forceRefresh || list.Tracks.Count == 0));
        if (!canLoad)
        {
            StartBackgroundSpotifyResolution(list);
            TriggerSpotifyPlaylistOpenCheck(list);
            if (autoPlay && initialRequest == _playRevision)
            {
                if (list.Tracks.Count == 0) Notify(Loc.T("EmptyPlaylistNotice"));
                else PlayEntireList(list);
            }
            return;
        }

        var client = _spotifyClient!;
        int rev = _spotifyRevision;
        _readingPlaylist = request;
        Run(async () =>
        {
            try
            {
                Mix display;
                if (isFav)
                {
                    int likedVer = _spotifyLikedMutationVersion;
                    var (liked, syncToken) = await client.GetLikedSongsAsync(token);
                    if (token.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                    if (_spotifyLikedWriteCount == 0 && likedVer == _spotifyLikedMutationVersion)
                        ApplySpotifyLikedSongs(liked, syncToken);
                    else
                        _pendingSpotifyLikedSync = true;
                    display = CurrentSpotifyFavoritesMix();
                }
                else
                {
                    int mutVer = _spotifyPlaylistMutationVersions.GetValueOrDefault(list.Id);
                    var knownMeta = forceRefresh ? null : BuildKnownSpotifyMetadataMap(list.Id);
                    var (info, rawTracks) = await client.GetPlaylistTracksAsync(list.Id, knownMeta, token);
                    if (token.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                    if (_spotifyPlaylistWrites.Contains(list.Id) || mutVer != _spotifyPlaylistMutationVersions.GetValueOrDefault(list.Id))
                    {
                        _pendingSpotifyPlaylistIds.Add(list.Id);
                        display = _spotifyLibrary.FirstOrDefault(m => m.Id == list.Id)
                            ?? _spotifyExternalMixCache.GetValueOrDefault(list.Id)
                            ?? list;
                    }
                    else if (_spotifyPlaylists.Any(p => p.Id == info.Id))
                    {
                        ApplyHydratedSpotifyPlaylist(info, rawTracks, updateOpenView: false);
                        display = _spotifyLibrary.FirstOrDefault(m => m.Id == info.Id) ?? BuildSpotifyMix(info, rawTracks);
                    }
                    else
                    {
                        // Public/external Spotify playlist opened directly by URL.
                        _spotifyPlaylistRawTracks.TryGetValue(info.Id, out var prevRaw);
                        _spotifyPlaylistRevisions.TryGetValue(info.Id, out var prevRev);
                        _spotifyPlaylistRawTracks[info.Id] = rawTracks;
                        _spotifyPlaylistRevisions[info.Id] = info.Revision;
                        _spotifyHydratedIds.Add(info.Id);
                        display = BuildSpotifyMix(info, rawTracks);
                        CacheExternalSpotifyMix(display);
                        bool extChanged = !AreSpotifyRawTracksEqual(prevRaw, rawTracks) ||
                            (!string.IsNullOrEmpty(info.Revision) && !string.Equals(prevRev, info.Revision, StringComparison.Ordinal));
                        if (GameIntegrationEnabled)
                            Run(() => AutoSyncMirroredSpotifyStationAsync(info.Id, sourceChanged: extChanged), true);
                    }
                }

                if (_viewTask != request || _page != Page.Playlist) return;
                _activeList = display;
                RefreshSidebar();
                DrawList(display);
                StartBackgroundSpotifyResolution(display);
                if (autoPlay && initialRequest == _playRevision)
                {
                    if (display.Tracks.Count == 0) Notify(Loc.T("EmptyPlaylistNotice"));
                    else PlayEntireList(display);
                }
            }
            catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || _shutting || _viewTask != request || _page != Page.Playlist) return;
                if (list.Tracks.Count == 0) DrawList(list, false, Friendly.Error(ex));
                else if (forceRefresh) DrawList(list);
            }
            finally
            {
                if (_readingPlaylist == request) _readingPlaylist = null;
                if (_viewTask != request) request.Dispose();
            }
        });
    }

    private void PlaySpotifyList(Mix list) => Run(async () =>
    {
        if (Store.RequiresProfile && !_api.SignedIn) { Account(); return; }
        if (GameIntegrationEnabled && _link.Connected && RadioIdFor(list) is {} mirrorId && Store.Stations.Any(s => s.Id == mirrorId))
        {
            TuneStationInGame(mirrorId);
            return;
        }
        bool isFav = list.Kind == ListKind.SpotifyFavorites;
        if (LibraryVersion(list) is {} latest && (latest.Tracks.Count > 0 || latest.Total == 0)) list = latest;
        else if (!isFav && _spotifyExternalMixCache.TryGetValue(list.Id, out var extCached) && (extCached.Tracks.Count > 0 || extCached.Total == 0)) list = extCached;
        bool hydrated = isFav ? _spotifyFavoritesHydrated : (_spotifyHydratedIds.Contains(list.Id) && list.Tracks.Count > 0);
        if (!hydrated || list.Tracks.Count == 0)
        {
            ShowSpotifyPlaylist(list, refresh: true, autoPlay: true, forceRefresh: false);
            return;
        }
        PlayEntireList(list);
        await Task.CompletedTask;
    });

    private void StartBackgroundSpotifyResolution(Mix list)
    {
        var old = _spotifyResolveTask;
        _spotifyResolveTask = null;
        if (old != null) { try { old.Cancel(); } catch (ObjectDisposedException) { } }

        if (_isolated || _shutting || !_api.CanSearchCatalog || (Store.RequiresProfile && !_api.SignedIn)) return;
        IReadOnlyList<SpotifyTrackInfo>? raw = list.Kind == ListKind.SpotifyFavorites
            ? _spotifyLikedRaw
            : _spotifyPlaylistRawTracks.GetValueOrDefault(list.Id);
        if (raw == null || raw.Count == 0) return;

        var unresolved = raw.Where(sp => !_spotifyMatcher.TryGetCachedTidalMatch(sp, out _) && !_spotifyUnavailableUris.Contains(sp.Uri)).ToList();
        if (unresolved.Count == 0) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(Life);
        _spotifyResolveTask = cts;
        var ct = cts.Token;
        var api = _api;
        int rev = _spotifyRevision;

        Run(async () =>
        {
            try
            {
                // Resolve in gentle chunks so visible rows become instant 0ms FLAC without flooding search.
                foreach (var chunk in unresolved.Take(200).Chunk(16))
                {
                    if (ct.IsCancellationRequested || _shutting || !ReferenceEquals(api, _api) || rev != _spotifyRevision) return;
                    var resolved = await _spotifyMatcher.ResolveBatchToTidalAsync(chunk, api, null, ct);
                    if (ct.IsCancellationRequested || _shutting || !ReferenceEquals(api, _api) || rev != _spotifyRevision) return;

                    var resolvedMap = new Dictionary<string, Track>(chunk.Length, StringComparer.Ordinal);
                    for (int i = 0; i < chunk.Length && i < resolved.Count; i++)
                    {
                        if (resolved[i] is { Id: > 0 } match && !string.IsNullOrEmpty(chunk[i].Uri))
                            resolvedMap[chunk[i].Uri] = match;
                    }
                    if (resolvedMap.Count > 0)
                    {
                        ApplyResolvedSpotifyTracks(resolvedMap, refreshTableRow: true);
                        SaveSpotifyCacheSoon();
                    }
                    await Task.Delay(350, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("ONDA Spotify bg resolve: " + ex.GetType().Name); }
            finally
            {
                if (ReferenceEquals(_spotifyResolveTask, cts)) _spotifyResolveTask = null;
                cts.Dispose();
            }
        }, true);
    }

    // ---- On-Demand FLAC Playback Resolution for Unresolved Spotify Tracks ----

    private SpotifyTrackInfo? FindSpotifyTrackInfo(Track t, string? playlistId = null)
    {
        if (!string.IsNullOrEmpty(t.SpotifyUri))
        {
            if (playlistId != null && _spotifyPlaylistRawTracks.TryGetValue(playlistId, out var plRaw))
            {
                var hit = plRaw.FirstOrDefault(x => x.Uri == t.SpotifyUri);
                if (hit != null) return hit;
            }
            var favHit = _spotifyLikedRaw.FirstOrDefault(x => x.Uri == t.SpotifyUri);
            if (favHit != null) return favHit;
            foreach (var list in _spotifyPlaylistRawTracks.Values)
            {
                var hit = list.FirstOrDefault(x => x.Uri == t.SpotifyUri);
                if (hit != null) return hit;
            }
            return SpotifyInfoFromRow(t);
        }
        return null;
    }

    // Display rows carry the metadata needed to match a whole selection in
    // one pass, without scanning every saved playlist for every dragged row.
    private static SpotifyTrackInfo? SpotifyInfoFromRow(Track t)
    {
        if (!string.IsNullOrEmpty(t.SpotifyUri))
        {
            string spId = Format.ParseSpotifyTrackId(t.SpotifyUri);
            if (spId.Length == 22)
            {
                return new SpotifyTrackInfo(
                    Uri: t.SpotifyUri,
                    Id: spId,
                    Title: t.Title,
                    Artist: t.Artist,
                    Album: t.Album,
                    DurationMs: t.Seconds * 1000,
                    Isrc: t.Isrc,
                    CoverUrl: Format.SpotifyCoverUrl(t.ExternalCover ?? t.Cover),
                    Explicit: t.Explicit,
                    AddedAt: t.AddedAt);
            }
        }
        return null;
    }

    private bool CancelPendingSpotifyResolve(bool refreshUi = true)
    {
        _spotifyResolveSeq++;
        _pendingSpotifyResolveTrack = null;
        int fallback = _pendingSpotifyFallbackQueueIndex;
        _pendingSpotifyFallbackQueueIndex = -1;
        var pending = _resolvingSpotifyAudio;
        _resolvingSpotifyAudio = null;
        if (pending == null) return false;
        try { pending.Cancel(); } catch (ObjectDisposedException) { }
        if (fallback >= 0) RestoreQueueIndexIfValid(fallback);
        if (refreshUi && !_shutting) NowPlaying(true);
        return true;
    }

    private void RestoreQueueIndexIfValid(int fallbackQueueIndex)
    {
        if (_current != null)
        {
            if (fallbackQueueIndex >= 0 && fallbackQueueIndex < _queue.Count && _queue[fallbackQueueIndex].Id == _current.Id)
            {
                _queueIndex = fallbackQueueIndex;
                return;
            }
            int idx = _queue.FindIndex(t => t.Id == _current.Id);
            if (idx >= 0)
            {
                _queueIndex = idx;
                return;
            }
        }
        if (fallbackQueueIndex >= 0 && fallbackQueueIndex < _queue.Count)
            _queueIndex = fallbackQueueIndex;
    }

    private void ResolveAndPlaySpotifySelection(Track start, IEnumerable<Track>? collection, bool? shuffle, Mix? origin)
    {
        if (FindSpotifyTrackInfo(start, origin?.Id) is not {} sp)
        {
            Notify(Loc.T("NotAvailableOnOnda"));
            return;
        }
        // Fast synchronous cache hit (0ms)
        if (_spotifyMatcher.TryGetCachedTidalMatch(sp, out var cached) && cached is { Id: > 0 })
        {
            if (!IsTrackAvailable(cached))
            {
                MarkSpotifyTrackUnavailable(sp.Uri, start.Id);
                Notify(Loc.T("NotAvailableOnOnda"));
                return;
            }
            ApplyResolvedSpotifyTrack(sp.Uri, cached, refreshTableRow: true);
            var updatedRows = ReplaceTrackInSequence(collection, sp.Uri, cached);
            PlaySelection(cached, updatedRows, shuffle, origin);
            return;
        }

        if (!_api.CanSearchCatalog)
        {
            Notify(Loc.T("NotAvailableOnOnda"));
            return;
        }

        int playRev = _playRevision;
        int spRev = _spotifyRevision;
        var api = _api;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Life);
        var ct = cts.Token;
        CancelPendingSpotifyResolve(refreshUi: false);
        long resolveSeq = ++_spotifyResolveSeq;
        _resolvingSpotifyAudio = cts;
        _pendingSpotifyResolveTrack = start;

        // Keep _current faithful to whatever track is actually playing until resolution succeeds.
        NowPlaying(true);

        bool IsCurrentResolve() => !ct.IsCancellationRequested && !_shutting &&
            playRev == _playRevision && resolveSeq == _spotifyResolveSeq &&
            spRev == _spotifyRevision && ReferenceEquals(api, _api) &&
            ReferenceEquals(_resolvingSpotifyAudio, cts);

        var snapshotRows = collection?.ToList();
        Run(async () =>
        {
            try
            {
                var (resolved, transientError) = await _spotifyMatcher.ResolveToTidalDetailedAsync(sp, api, ct);
                if (!IsCurrentResolve()) return;
                _resolvingSpotifyAudio = null;
                _pendingSpotifyResolveTrack = null;
                _pendingSpotifyFallbackQueueIndex = -1;

                if (transientError)
                {
                    NowPlaying(true);
                    Notify(Loc.T("SpotifyCatalogTransientError"));
                    return;
                }

                if (resolved is not { Id: > 0 } || !IsTrackAvailable(resolved))
                {
                    MarkSpotifyTrackUnavailable(sp.Uri, start.Id);
                    NowPlaying(true);
                    Notify(Loc.T("NotAvailableOnOnda"));
                    return;
                }

                ApplyResolvedSpotifyTrack(sp.Uri, resolved, refreshTableRow: true);
                SaveSpotifyCacheSoon();
                var updatedRows = ReplaceTrackInSequence(snapshotRows, sp.Uri, resolved);
                PlaySelection(resolved, updatedRows, shuffle, origin);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (IsCurrentResolve())
                {
                    _resolvingSpotifyAudio = null;
                    _pendingSpotifyResolveTrack = null;
                    NowPlaying(true);
                    Notify(Friendly.Error(ex));
                }
            }
            finally
            {
                if (ReferenceEquals(_resolvingSpotifyAudio, cts))
                {
                    _resolvingSpotifyAudio = null;
                    _pendingSpotifyResolveTrack = null;
                    if (!_shutting) NowPlaying(true);
                }
                cts.Dispose();
            }
        });
    }

    private void ResolveAndOpenDesktopSpotifyTrack(Track track, ResumePoint? resume, int autoAdvanceDir = 0, int fallbackQueueIndex = -1, int skipDepth = 0)
    {
        if (!IsTrackAvailable(track))
        {
            Notify(Loc.T(track.SpatialOnly ? "DjSpatialOnly" : "DjUnavailable"));
            if (autoAdvanceDir != 0) SkipUnavailableSpotifyInQueue(autoAdvanceDir, fallbackQueueIndex, skipDepth);
            else { RestoreQueueIndexIfValid(fallbackQueueIndex); NowPlaying(true); }
            return;
        }
        if (FindSpotifyTrackInfo(track, _playbackOrigin?.Id) is not {} sp)
        {
            MarkSpotifyTrackUnavailable(track.SpotifyUri ?? "", track.Id);
            Notify(Loc.T("NotAvailableOnOnda"));
            if (autoAdvanceDir != 0) SkipUnavailableSpotifyInQueue(autoAdvanceDir, fallbackQueueIndex, skipDepth);
            else { RestoreQueueIndexIfValid(fallbackQueueIndex); NowPlaying(true); }
            return;
        }
        if (_spotifyMatcher.TryGetCachedTidalMatch(sp, out var cached) && cached is { Id: > 0 })
        {
            if (!IsTrackAvailable(cached))
            {
                MarkSpotifyTrackUnavailable(sp.Uri, track.Id);
                Notify(Loc.T("NotAvailableOnOnda"));
                if (autoAdvanceDir != 0) SkipUnavailableSpotifyInQueue(autoAdvanceDir, fallbackQueueIndex, skipDepth);
                else { RestoreQueueIndexIfValid(fallbackQueueIndex); NowPlaying(true); }
                return;
            }
            ApplyResolvedSpotifyTrack(sp.Uri, cached, refreshTableRow: true);
            OpenDesktop(cached, resume);
            return;
        }

        if (!_api.CanSearchCatalog)
        {
            RestoreQueueIndexIfValid(fallbackQueueIndex);
            NowPlaying(true);
            Notify(Loc.T("NotAvailableOnOnda"));
            return;
        }

        int playRev = _playRevision;
        int spRev = _spotifyRevision;
        var api = _api;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Life);
        var ct = cts.Token;
        CancelPendingSpotifyResolve(refreshUi: false);
        long resolveSeq = ++_spotifyResolveSeq;
        _resolvingSpotifyAudio = cts;
        _pendingSpotifyResolveTrack = track;
        _pendingSpotifyFallbackQueueIndex = fallbackQueueIndex;

        // Do not close active audio or overwrite _current until the target Spotify track resolves.
        NowPlaying(true);

        bool IsCurrentResolve() => !ct.IsCancellationRequested && !_shutting && !(GameIntegrationEnabled && _link.Connected) &&
            playRev == _playRevision && resolveSeq == _spotifyResolveSeq &&
            spRev == _spotifyRevision && ReferenceEquals(api, _api) &&
            ReferenceEquals(_resolvingSpotifyAudio, cts);

        Run(async () =>
        {
            try
            {
                var (resolved, transientError) = await _spotifyMatcher.ResolveToTidalDetailedAsync(sp, api, ct);
                if (!IsCurrentResolve()) return;
                _resolvingSpotifyAudio = null;
                _pendingSpotifyResolveTrack = null;
                _pendingSpotifyFallbackQueueIndex = -1;

                if (transientError)
                {
                    RestoreQueueIndexIfValid(fallbackQueueIndex);
                    NowPlaying(true);
                    Notify(Loc.T("SpotifyCatalogTransientError"));
                    return;
                }

                if (resolved is not { Id: > 0 } || !IsTrackAvailable(resolved))
                {
                    MarkSpotifyTrackUnavailable(sp.Uri, track.Id);
                    Notify(Loc.T("NotAvailableOnOnda"));
                    if (autoAdvanceDir != 0) SkipUnavailableSpotifyInQueue(autoAdvanceDir, fallbackQueueIndex, skipDepth + 1);
                    else { RestoreQueueIndexIfValid(fallbackQueueIndex); NowPlaying(true); }
                    return;
                }

                ApplyResolvedSpotifyTrack(sp.Uri, resolved, refreshTableRow: true);
                SaveSpotifyCacheSoon();
                OpenDesktop(resolved, resume);
                if (_queue.Any(t => !t.IsResolved)) Run(() => PreResolveUpcomingSpotifyQueueAsync(), true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (IsCurrentResolve())
                {
                    _resolvingSpotifyAudio = null;
                    _pendingSpotifyResolveTrack = null;
                    _pendingSpotifyFallbackQueueIndex = -1;
                    RestoreQueueIndexIfValid(fallbackQueueIndex);
                    NowPlaying(true);
                    Notify(Friendly.Error(ex));
                }
            }
            finally
            {
                if (ReferenceEquals(_resolvingSpotifyAudio, cts))
                {
                    _resolvingSpotifyAudio = null;
                    _pendingSpotifyResolveTrack = null;
                    _pendingSpotifyFallbackQueueIndex = -1;
                    if (!_shutting) NowPlaying(true);
                }
                cts.Dispose();
            }
        });
    }

    private void SkipUnavailableSpotifyInQueue(int dir, int fallbackQueueIndex = -1, int skipDepth = 0)
    {
        if (_shutting || (GameIntegrationEnabled && _link.Connected) || _queue.Count == 0)
        {
            RestoreQueueIndexIfValid(fallbackQueueIndex);
            NowPlaying(true);
            return;
        }
        int step = dir < 0 ? -1 : 1;
        int next = _queueIndex + step;
        while (next >= 0 && next < _queue.Count)
        {
            if (IsTrackAvailable(_queue[next]))
            {
                var candidate = _queue[next];
                if (!candidate.IsResolved && !string.IsNullOrEmpty(candidate.SpotifyUri))
                {
                    if (skipDepth >= MaxSpotifyAutoSkipAttempts)
                    {
                        RestoreQueueIndexIfValid(fallbackQueueIndex);
                        NowPlaying(true);
                        return;
                    }
                    _queueIndex = next;
                    ResolveAndOpenDesktopSpotifyTrack(candidate, null, autoAdvanceDir: step, fallbackQueueIndex: fallbackQueueIndex, skipDepth: skipDepth);
                }
                else
                {
                    _queueIndex = next;
                    StartDesktop(candidate);
                }
                return;
            }
            next += step;
        }
        RestoreQueueIndexIfValid(fallbackQueueIndex);
        NowPlaying(true);
    }

    private bool _preResolvingQueue;
    private async Task PreResolveUpcomingSpotifyQueueAsync()
    {
        if (_preResolvingQueue || _shutting || _isolated || !_api.CanSearchCatalog || (Store.RequiresProfile && !_api.SignedIn)) return;
        _preResolvingQueue = true;
        var api = _api;
        int profRev = _profileRevision;
        int spRev = _spotifyRevision;
        try
        {
            long nowTick = Environment.TickCount64;
            if (_preResolveCooldownUntil.Count > 256)
            {
                var expiredKeys = _preResolveCooldownUntil.Where(kv => kv.Value <= nowTick).Select(kv => kv.Key).ToList();
                foreach (var k in expiredKeys) _preResolveCooldownUntil.Remove(k);
            }
            int start = Math.Max(0, _queueIndex + 1);
            var batch = new List<SpotifyTrackInfo>(6);
            for (int i = start; i < _queue.Count && batch.Count < 6; i++)
            {
                var t = _queue[i];
                if (t.IsResolved || string.IsNullOrEmpty(t.SpotifyUri) || _spotifyUnavailableUris.Contains(t.SpotifyUri)) continue;
                if (_preResolveCooldownUntil.TryGetValue(t.SpotifyUri, out long until) && nowTick < until) continue;
                if (FindSpotifyTrackInfo(t, _playbackOrigin?.Id) is {} sp) batch.Add(sp);
            }
            if (batch.Count == 0) return;
            var (results, _) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(batch, api, null, Life);
            if (_shutting || !ReferenceEquals(api, _api) || profRev != _profileRevision || spRev != _spotifyRevision) return;
            var resolvedMap = new Dictionary<string, Track>(batch.Count, StringComparer.Ordinal);
            long cooldownUntil = Environment.TickCount64 + 15_000;
            for (int i = 0; i < batch.Count && i < results.Count; i++)
            {
                string uri = batch[i].Uri;
                if (results[i] is { Id: > 0 } resolved)
                {
                    _preResolveCooldownUntil.Remove(uri);
                    resolvedMap[uri] = resolved;
                }
                else if (!string.IsNullOrEmpty(uri))
                {
                    _preResolveCooldownUntil[uri] = cooldownUntil;
                }
            }
            if (resolvedMap.Count > 0)
            {
                ApplyResolvedSpotifyTracks(resolvedMap, refreshTableRow: false);
                SaveSpotifyCacheSoon();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally { _preResolvingQueue = false; }
    }

    private static List<Track>? ReplaceTrackInSequence(IEnumerable<Track>? seq, string spotifyUri, Track resolved)
    {
        if (seq == null) return null;
        return seq.Select(t => string.Equals(t.SpotifyUri, spotifyUri, StringComparison.Ordinal) ? resolved with { AddedAt = t.AddedAt ?? resolved.AddedAt } : t).ToList();
    }

    private void ApplyResolvedSpotifyTrack(string spotifyUri, Track resolved, bool refreshTableRow)
    {
        if (string.IsNullOrEmpty(spotifyUri) || resolved.Id <= 0) return;
        ApplyResolvedSpotifyTracks(new Dictionary<string, Track>(1, StringComparer.Ordinal) { [spotifyUri] = resolved }, refreshTableRow);
    }

    private void ApplyResolvedSpotifyTracks(IReadOnlyDictionary<string, Track> resolvedByUri, bool refreshTableRow)
    {
        if (resolvedByUri.Count == 0) return;
        foreach (var (uri, match) in resolvedByUri)
        {
            if (string.IsNullOrEmpty(uri) || match.Id <= 0) continue;
            _spotifyUnavailableUris.Remove(uri);
            Store.Tracks[match.Id] = match;
        }

        // A row, its source playlist and the sorted view must keep sharing
        // the same occurrence. Two entries with the same URI can have
        // different playlist item IDs.
        var replacements = new Dictionary<Track, Track>(ReferenceEqualityComparer.Instance);
        Track Stamp(Track original, Track match)
        {
            if (!replacements.TryGetValue(original, out var updated))
                replacements[original] = updated = match with
                {
                    SpotifyUri = original.SpotifyUri,
                    AddedAt = original.AddedAt ?? match.AddedAt
                };
            return updated;
        }

        void ReplaceInList(List<Track> list, IReadOnlyDictionary<string, Track> map)
        {
            for (int i = 0; i < list.Count; i++)
            {
                string? uri = list[i].SpotifyUri;
                if (!string.IsNullOrEmpty(uri) && map.TryGetValue(uri, out var match) && match.Id > 0 && list[i].Id != match.Id)
                    list[i] = Stamp(list[i], match);
            }
        }

        ReplaceInList(_spotifyFavoriteTracks, resolvedByUri);
        foreach (var mix in _spotifyLibrary) ReplaceInList(mix.Tracks, resolvedByUri);
        foreach (var mix in _spotifyExternalMixCache.Values) ReplaceInList(mix.Tracks, resolvedByUri);
        ReplaceInList(_queue, resolvedByUri);
        ReplaceInList(_originalOrder, resolvedByUri);
        if (_activeList != null) ReplaceInList(_activeList.Tracks, resolvedByUri);
        if (_visibleTracks.Count > 0) ReplaceInList(_visibleTracks, resolvedByUri);

        if (refreshTableRow && _trackList is { ItemsSource: ObservableCollection<TrackItem> rows } table)
        {
            bool canFav = CanFavorite;
            long currentId = _current?.Id ?? 0;
            // Replacing an item in an extended ListBox otherwise clears its selection.
            var selected = table.SelectedItems.Cast<TrackItem>().ToHashSet();
            for (int i = 0; i < rows.Count; i++)
            {
                string? uri = rows[i].Item.SpotifyUri;
                if (!string.IsNullOrEmpty(uri) && resolvedByUri.TryGetValue(uri, out var match) && match.Id > 0 && rows[i].Item.Id != match.Id)
                {
                    var old = rows[i];
                    var stamped = Stamp(old.Item, match);
                    rows[i] = new TrackItem(stamped, old.Index, stamped.Id == currentId, IsSaved(stamped), canFav, old.ShowDate);
                    if (selected.Contains(old)) table.SelectedItems.Add(rows[i]);
                }
            }
        }
    }

    private void MarkSpotifyTrackUnavailable(string spotifyUri, long syntheticId)
    {
        if (!string.IsNullOrEmpty(spotifyUri))
            _spotifyUnavailableUris.Add(spotifyUri);
        if (syntheticId < 0)
            _confirmedUnavailable[syntheticId] = (Environment.TickCount64 + 10 * 60_000, false);

        static bool MarkList(List<Track> list, string uri)
        {
            bool changed = false;
            for (int i = 0; i < list.Count; i++)
                if (string.Equals(list[i].SpotifyUri, uri, StringComparison.Ordinal) && !list[i].Unavailable)
                {
                    list[i] = list[i] with { Unavailable = true };
                    changed = true;
                }
            return changed;
        }
        if (!string.IsNullOrEmpty(spotifyUri))
        {
            bool activeContains = _activeList is { Kind: ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist } openCheck &&
                openCheck.Tracks.Any(t => string.Equals(t.SpotifyUri, spotifyUri, StringComparison.Ordinal));
            bool anyChanged = MarkList(_spotifyFavoriteTracks, spotifyUri);
            foreach (var mix in _spotifyLibrary)
                if (MarkList(mix.Tracks, spotifyUri)) anyChanged = true;
            foreach (var mix in _spotifyExternalMixCache.Values)
                if (MarkList(mix.Tracks, spotifyUri)) anyChanged = true;
            MarkList(_queue, spotifyUri);
            MarkList(_originalOrder, spotifyUri);
            bool activeChanged = _activeList != null && MarkList(_activeList.Tracks, spotifyUri);
            if (_visibleTracks.Count > 0) MarkList(_visibleTracks, spotifyUri);
            if (_trackList?.ItemsSource is ObservableCollection<TrackItem> rows)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if (string.Equals(rows[i].Item.SpotifyUri, spotifyUri, StringComparison.Ordinal) && !rows[i].Item.Unavailable)
                    {
                        var old = rows[i];
                        var marked = old.Item with { Unavailable = true };
                        rows[i] = new TrackItem(marked, old.Index, marked.Id == _current?.Id, IsSaved(marked), CanFavorite, old.ShowDate);
                    }
                }
            }
            if (anyChanged || activeChanged)
            {
                RefreshSidebar();
                if (_page == Page.Library && !SearchBox.IsKeyboardFocused) LibraryPage();
                else if ((activeChanged || activeContains) && _page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist } open && _readingPlaylist == null)
                    DrawList(open);
            }
        }
    }

    // ---- 2-Way Like (Heart Icon) ----

    private bool IsSpotifyFavorite(Track track) => LikedSpotifyUri(track) != null;

    private string? LikedSpotifyUri(Track track)
    {
        if (!SpotifyLinked) return null;
        if (!string.IsNullOrEmpty(track.SpotifyUri) && _spotifyLikedUris.Contains(track.SpotifyUri))
            return track.SpotifyUri;
        if (track.Id > 0 && _spotifyMatcher.TryGetCachedSpotifyUri(track.Id, out var cachedUri) &&
            _spotifyLikedUris.Contains(cachedUri))
            return cachedUri;
        return track.NormalizedIsrc.Length > 0 && _spotifyLikedByIsrc.TryGetValue(track.NormalizedIsrc, out var likedUri)
            ? likedUri : null;
    }

    private async Task<(SpotifyTrackInfo? Info, string Uri)> ResolveSpotifyIdentityAsync(Track track, SpotifyClient client, CancellationToken ct)
    {
        if(track.IsLocal)return (null,"");
        if (!string.IsNullOrEmpty(track.SpotifyUri))
        {
            var found = FindSpotifyTrackInfo(track);
            return (found, track.SpotifyUri);
        }
        if (_spotifyMatcher.TryGetCachedSpotifyMatch(track, out var cached) && cached is { Uri.Length: > 0 })
            return (cached, cached.Uri);
        if (track.Id > 0 && _spotifyMatcher.TryGetCachedSpotifyUri(track.Id, out var cachedUri) && cachedUri.Length > 0)
        {
            var byUri = _spotifyLikedRaw.FirstOrDefault(x => x.Uri == cachedUri);
            return (byUri, cachedUri);
        }
        if (track.NormalizedIsrc.Length > 0 && _spotifyLikedByIsrc.TryGetValue(track.NormalizedIsrc, out var likedUri))
            return (_spotifyLikedRaw.FirstOrDefault(x => x.Uri == likedUri), likedUri);
        var resolved = await _spotifyMatcher.ResolveToSpotifyAsync(track, client, ct);
        return resolved is { Uri.Length: > 0 } ? (resolved, resolved.Uri) : (null, "");
    }

    private void ToggleSpotifyFavorite(Track t, bool? forceWantLiked = null, bool tidalAlreadyUpdated = false)
    {
        if (!SpotifyLinked || _spotifyClient is not {} client) return;
        // Unlike the very same edition that made the heart appear filled.
        string? liked = LikedSpotifyUri(t);
        bool wantLiked = forceWantLiked ?? (liked == null);
        string trackKey = !wantLiked && liked != null ? liked
            : !string.IsNullOrEmpty(t.SpotifyUri) ? t.SpotifyUri
            : (t.Id > 0 ? "tid:" + t.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : (t.NormalizedIsrc.Length > 0 ? "isrc:" + t.NormalizedIsrc
                    : "txt:" + t.Title + "|" + t.Artist));
        if (!_spotifyFavoriteInFlight.Add(trackKey)) return;

        int rev = _spotifyRevision;

        Run(async () =>
        {
            _spotifyLikedWriteCount++;
            _spotifyLikedMutationVersion++;
            try
            {
                var (spInfo, uri) = !wantLiked && liked != null
                    ? (_spotifyLikedRaw.FirstOrDefault(x => x.Uri == liked), liked)
                    : await ResolveSpotifyIdentityAsync(t, client, Life);
                if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;

                if (string.IsNullOrEmpty(uri))
                {
                    UpdateFavoriteIcon();
                    Notify(Loc.T(tidalAlreadyUpdated ? "UpdatedOnTidalNotOnSpotify" : "NotAvailableOnSpotify"));
                    return;
                }

                await client.SetTrackLikedAsync(uri, wantLiked, Life);
                if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;

                _spotifyLikedMutationVersion++;
                if (wantLiked)
                {
                    _spotifyLikedUris.Add(uri);
                    if (_spotifyLikedRaw.All(x => x.Uri != uri))
                    {
                        var entry = (spInfo ?? new SpotifyTrackInfo(
                            uri, Format.ParseSpotifyTrackId(uri), t.Title, t.Artist, t.Album,
                            t.Seconds * 1000, t.Isrc, Format.SpotifyCoverUrl(t.ExternalCover ?? t.Cover), t.Explicit))
                            with { AddedAt = DateTimeOffset.UtcNow };
                        if (t.Id > 0 && IsTrackAvailable(t))
                            _spotifyMatcher.RecordKnownPair(entry, t);
                        _spotifyLikedRaw.Insert(0, entry);
                        var displayTrack = t.IsResolved ? t with { SpotifyUri = uri, AddedAt = entry.AddedAt } : ToSpotifyDisplayTrack(entry);
                        _spotifyFavoriteTracks.Insert(0, displayTrack);
                    }
                }
                else
                {
                    _spotifyLikedUris.Remove(uri);
                    _spotifyLikedRaw.RemoveAll(x => x.Uri == uri);
                    _spotifyFavoriteTracks.RemoveAll(x => string.Equals(x.SpotifyUri, uri, StringComparison.Ordinal) ||
                        (string.IsNullOrEmpty(x.SpotifyUri) && t.Id > 0 && x.Id == t.Id));
                }
                RebuildSpotifyLikedIsrcIndex();
                UpdateFavoriteIcon();
                RefreshVisibleTrackRowHearts();
                SaveSpotifyCacheSoon();

                if (_page == Page.Playlist && _activeList is { Kind: ListKind.SpotifyFavorites })
                {
                    _activeList = CurrentSpotifyFavoritesMix();
                    DrawList(_activeList);
                }
                else if (_page == Page.Library) LibraryPage();

                _spotifyLikedMirrorDirty = true;
                Notify(Loc.T(tidalAlreadyUpdated
                    ? (wantLiked ? "SavedToFavorites" : "RemovedFromFavorites")
                    : (wantLiked ? "SavedToSpotifyFavorites" : "RemovedFromSpotifyFavorites")));
            }
            catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
            catch (Exception ex)
            {
                UpdateFavoriteIcon();
                if (!_shutting) Notify(Friendly.Error(ex));
            }
            finally
            {
                if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                {
                    _spotifyFavoriteInFlight.Remove(trackKey);
                    _spotifyLikedWriteCount = Math.Max(0, _spotifyLikedWriteCount - 1);
                    DrainPendingSpotifyDealerWork(rev);
                    if (_spotifyLikedWriteCount == 0 && _spotifyLikedMirrorDirty)
                    {
                        _spotifyLikedMirrorDirty = false;
                        if (GameIntegrationEnabled && !_shutting)
                            Run(() => AutoSyncMirroredSpotifyStationAsync(SpotifyFavoritesId, sourceChanged: true), true);
                    }
                }
            }
        });
    }

    // ---- 2-Way Spotify Playlist Add / Remove / Create / Batch ----

    private (Mix List, bool Present, bool Complete) SpotifyPlaylistStatus(Mix list, Track song)
    {
        var current = _spotifyLibrary.FirstOrDefault(m => m.Id == list.Id) ?? list;
        bool complete = _spotifyHydratedIds.Contains(current.Id);
        string? songUri = !string.IsNullOrEmpty(song.SpotifyUri) ? song.SpotifyUri :
            (song.Id > 0 && _spotifyMatcher.TryGetCachedSpotifyUri(song.Id, out var u) ? u : null);
        string songIsrc = Format.NormalizeIsrc(song.Isrc);

        if (_spotifyPlaylistRawTracks.TryGetValue(current.Id, out var raw))
        {
            if (songUri != null && raw.Any(x => x.Uri == songUri))
                return (current, true, complete);
            if (songIsrc.Length > 0 && raw.Any(x => string.Equals(Format.NormalizeIsrc(x.Isrc), songIsrc, StringComparison.OrdinalIgnoreCase)))
                return (current, true, complete);
        }
        if (song.Id > 0 && current.Tracks.Any(t => t.Id == song.Id))
            return (current, true, complete);
        if (songUri != null && current.Tracks.Any(t => t.SpotifyUri == songUri))
            return (current, true, complete);
        return (current, false, complete);
    }

    private async Task<Mix> ReadSpotifyPlaylistForEditAsync(Mix list, CancellationToken ct)
    {
        if (!SpotifyLinked || _spotifyClient is not {} client)
            throw new HumanError(Loc.T("LinkSpotifyAccountFirst"));
        int rev = _spotifyRevision;
        var (info, rawTracks) = await client.GetPlaylistTracksAsync(list.Id, BuildKnownSpotifyMetadataMap(list.Id), ct);
        if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient))
            throw new OperationCanceledException(ct);
        ApplyHydratedSpotifyPlaylist(info, rawTracks, updateOpenView: false, triggerMirrorSync: false);
        return _spotifyLibrary.FirstOrDefault(m => m.Id == info.Id) ?? BuildSpotifyMix(info, rawTracks);
    }

    // An ADD returns a revision, but the new occurrence's itemId only arrives
    // on a read of the destination. Never copy that key from another playlist.
    private static SpotifyTrackInfo SpotifyPlaylistAddition(
        Track song, SpotifyTrackInfo? info, string uri, DateTimeOffset addedAt) =>
        (info ?? new SpotifyTrackInfo(
            uri, Format.ParseSpotifyTrackId(uri), song.Title, song.Artist, song.Album,
            song.Seconds * 1000, song.Isrc, Format.SpotifyCoverUrl(song.ExternalCover ?? song.Cover), song.Explicit))
            with { AddedAt = addedAt, ItemId = null };

    private void AddSpotifyPlaylistTrack(Mix list, Track song)
    {
        if (_shutting || !SpotifyLinked || _spotifyClient is not {} client) { Account(); return; }
        var current = _spotifyLibrary.FirstOrDefault(m => m.Id == list.Id);
        if (current == null || !CanEditSpotifyPlaylist(current)) return;

        int rev = _spotifyRevision;
        bool Current() => !_shutting && rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient) &&
            _spotifyLibrary.Any(m => m.Id == list.Id);

        if (!_spotifyPlaylistWrites.Add(list.Id)) return;
        _spotifyPlaylistMutationVersions[list.Id] = _spotifyPlaylistMutationVersions.GetValueOrDefault(list.Id) + 1;
        _refreshPlaylistRow?.Invoke(list);
        Run(async () =>
        {
            bool syncMirrorAfter = false;
            try
            {
                if (!_spotifyHydratedIds.Contains(list.Id))
                {
                    var prevRaw = _spotifyPlaylistRawTracks.GetValueOrDefault(list.Id)?.ToList();
                    current = await ReadSpotifyPlaylistForEditAsync(current, Life);
                    if (Current() && (!AreSpotifyRawTracksEqual(prevRaw, _spotifyPlaylistRawTracks.GetValueOrDefault(list.Id) ?? []) || IsSpotifySourceDrifted(list.Id)))
                        syncMirrorAfter = true;
                }
                if (!Current() || !CanEditSpotifyPlaylist(current)) return;
                var (info, uri) = await ResolveSpotifyIdentityAsync(song, client, Life);
                if (!Current()) return;
                if (string.IsNullOrEmpty(uri))
                {
                    Notify(Loc.T("NotAvailableOnSpotify"));
                    return;
                }
                var rawList = _spotifyPlaylistRawTracks.GetValueOrDefault(list.Id) ?? [];
                if (rawList.Any(x => x.Uri == uri))
                {
                    Notify(Loc.F("AlreadyInPlaylist", current.Title) + ".");
                    return;
                }

                string newRev = await client.AddTrackToPlaylistAsync(list.Id, uri, Life);
                if (!Current()) return;
                var addition = SpotifyPlaylistAddition(song, info, uri, DateTimeOffset.UtcNow);
                if (song.Id > 0 && IsTrackAvailable(song))
                    _spotifyMatcher.RecordKnownPair(addition, song);
                var updatedRaw = new List<SpotifyTrackInfo>(rawList) { addition };

                var plInfo = _spotifyPlaylists.FirstOrDefault(p => p.Id == list.Id)
                    ?? new SpotifyPlaylistInfo(list.Id, "spotify:playlist:" + list.Id, list.Title, updatedRaw.Count, "", true, true, list.Cover, newRev, list.Description);
                int lengthDelta = updatedRaw.Count - rawList.Count;
                int nextLength = Math.Max(updatedRaw.Count, plInfo.Length + lengthDelta);
                plInfo = plInfo with { Length = nextLength, Revision = newRev.Length > 0 ? newRev : plInfo.Revision };
                _spotifyPlaylistMutationVersions[list.Id] = _spotifyPlaylistMutationVersions.GetValueOrDefault(list.Id) + 1;
                ApplyHydratedSpotifyPlaylist(plInfo, updatedRaw, updateOpenView: true, triggerMirrorSync: false);
                syncMirrorAfter = true;

                var latest = _spotifyLibrary.FirstOrDefault(m => m.Id == list.Id);
                if (latest != null)
                {
                    if (_page == Page.Playlist && SamePlaylist(_activeList, latest))
                    {
                        CancelView();
                        _activeList = latest;
                        DrawList(latest);
                    }
                    if (_page == Page.Library) LibraryPage();
                    Notify(Loc.F("SavedInPlaylist", latest.Title));
                }
            }
            catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
            catch (Exception ex) { if (!_shutting) Notify(Friendly.Error(ex)); }
            finally
            {
                if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                {
                    _spotifyPlaylistWrites.Remove(list.Id);
                    if (Current()) _refreshPlaylistRow?.Invoke(list);
                    DrainPendingSpotifyDealerWork(rev);
                    if (GameIntegrationEnabled && syncMirrorAfter && Current())
                        Run(() => AutoSyncMirroredSpotifyStationAsync(list.Id, sourceChanged: true), true);
                }
            }
        });
    }

    private void NewSpotifyPlaylist(Track? add)
    {
        if (!SpotifyLinked || _spotifyClient is not {} client) { Account(); return; }
        Prompt(Loc.T("NewPlaylistOnSpotify"), Loc.T("PlaylistName"), "", Loc.T("CreateOnSpotify"), name => Run(async () =>
        {
            int rev = _spotifyRevision;
            List<string>? initialUris = null;
            List<SpotifyTrackInfo> initialRaw = [];
            if (add != null)
            {
                var (sp, u) = await ResolveSpotifyIdentityAsync(add, client, Life);
                if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                if (string.IsNullOrEmpty(u))
                {
                    Notify(Loc.T("NotAvailableOnSpotify"));
                    return;
                }
                initialUris = [u];
                initialRaw.Add(SpotifyPlaylistAddition(add, sp, u, DateTimeOffset.UtcNow));
            }
            var created = await client.CreatePlaylistAsync(name, "", initialUris, Life);
            if (_shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
            ApplyHydratedSpotifyPlaylist(created, initialRaw, updateOpenView: false);
            if (_page == Page.Library) LibraryPage();
            Notify(Loc.F("SpotifyPlaylistCreated", created.Name));
        }));
    }

    private async Task AddTrackBatchToSpotifyAsync(Mix destination, List<Track> songs)
    {
        if (!SpotifyLinked || _spotifyClient is not {} client) return;
        var list = _spotifyLibrary.FirstOrDefault(m => m.Id == destination.Id);
        if (list == null || !CanEditSpotifyPlaylist(list)) return;

        int rev = _spotifyRevision;
        bool Current() => !_shutting && rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient) &&
            _spotifyLibrary.Any(m => m.Id == list.Id);
        if (!_spotifyPlaylistWrites.Add(list.Id)) return;
        _spotifyPlaylistMutationVersions[list.Id] = _spotifyPlaylistMutationVersions.GetValueOrDefault(list.Id) + 1;
        _refreshPlaylistRow?.Invoke(list);
        bool writing = false;
        bool syncMirrorAfter = false;
        try
        {
            if (!_spotifyHydratedIds.Contains(list.Id))
            {
                var prevRaw = _spotifyPlaylistRawTracks.GetValueOrDefault(list.Id)?.ToList();
                await ReadSpotifyPlaylistForEditAsync(list, Life);
                if (Current() && (!AreSpotifyRawTracksEqual(prevRaw, _spotifyPlaylistRawTracks.GetValueOrDefault(list.Id) ?? []) || IsSpotifySourceDrifted(list.Id)))
                    syncMirrorAfter = true;
            }
            if (!Current()) return;

            var existingUris = (_spotifyPlaylistRawTracks.GetValueOrDefault(list.Id) ?? [])
                .Select(x => x.Uri).ToHashSet(StringComparer.Ordinal);
            var resolvedPairs = new (SpotifyTrackInfo? Info, string Uri)[songs.Count];
            var needMetaUris = new HashSet<string>(StringComparer.Ordinal);
            var needResolveIndices = new List<int>();
            var needResolveTracks = new List<Track>();

            for (int i = 0; i < songs.Count; i++)
            {
                var song = songs[i];
                if (!string.IsNullOrEmpty(song.SpotifyUri))
                {
                    string normUri = SpotifyProtobuf.NormalizeTrackUri(song.SpotifyUri);
                    if (normUri.Length > 0)
                    {
                        var found = FindSpotifyTrackInfo(song);
                        resolvedPairs[i] = (found, normUri);
                        if (found == null) needMetaUris.Add(normUri);
                        continue;
                    }
                }
                if (_spotifyMatcher.TryGetCachedSpotifyMatch(song, out var cached) && cached is { Uri.Length: > 0 })
                {
                    resolvedPairs[i] = (cached, cached.Uri);
                    continue;
                }
                if (song.Id > 0 && _spotifyMatcher.TryGetCachedSpotifyUri(song.Id, out var cachedUri) && cachedUri.Length > 0)
                {
                    var byUri = _spotifyLikedRaw.FirstOrDefault(x => x.Uri == cachedUri);
                    resolvedPairs[i] = (byUri, cachedUri);
                    if (byUri == null) needMetaUris.Add(cachedUri);
                    continue;
                }
                if (!string.IsNullOrEmpty(song.Isrc))
                {
                    string isrc = Format.NormalizeIsrc(song.Isrc);
                    if (isrc.Length > 0 && _spotifyLikedByIsrc.TryGetValue(isrc, out var likedUri))
                    {
                        var byLiked = _spotifyLikedRaw.FirstOrDefault(x => x.Uri == likedUri);
                        resolvedPairs[i] = (byLiked, likedUri);
                        if (byLiked == null) needMetaUris.Add(likedUri);
                        continue;
                    }
                }
                needResolveIndices.Add(i);
                needResolveTracks.Add(song);
            }

            if (needMetaUris.Count > 0)
            {
                try
                {
                    var metaMap = await client.GetTracksMetadataAsync(needMetaUris, Life);
                    if (!Current()) return;
                    for (int i = 0; i < resolvedPairs.Length; i++)
                    {
                        if (resolvedPairs[i].Info == null && !string.IsNullOrEmpty(resolvedPairs[i].Uri) &&
                            metaMap.TryGetValue(resolvedPairs[i].Uri, out var hydrated))
                            resolvedPairs[i] = (hydrated, resolvedPairs[i].Uri);
                    }
                }
                catch (SpotifyAuthException) { throw; }
                catch (Exception) when (!Life.IsCancellationRequested) { }
            }

            if (needResolveTracks.Count > 0)
            {
                var batchResolved = await _spotifyMatcher.ResolveBatchToSpotifyAsync(needResolveTracks, client, null, Life);
                if (!Current()) return;
                for (int k = 0; k < needResolveIndices.Count && k < batchResolved.Count; k++)
                {
                    if (batchResolved[k] is { Uri.Length: > 0 } spHit)
                        resolvedPairs[needResolveIndices[k]] = (spHit, spHit.Uri);
                }
            }

            var toAdd = new List<SpotifyTrackInfo>();
            int notOnSpotify = 0;
            var addedTimestamp = DateTimeOffset.UtcNow;
            for (int i = 0; i < songs.Count; i++)
            {
                var song = songs[i];
                var (sp, u) = resolvedPairs[i];
                if (string.IsNullOrEmpty(u)) { notOnSpotify++; continue; }
                if (!existingUris.Add(u)) continue;
                var addition = SpotifyPlaylistAddition(song, sp, u, addedTimestamp);
                if (song.Id > 0 && IsTrackAvailable(song))
                    _spotifyMatcher.RecordKnownPair(addition, song);
                toAdd.Add(addition);
            }
            if (!Current()) return;
            if (toAdd.Count == 0)
            {
                Notify(notOnSpotify > 0 ? Loc.T("NotAvailableOnSpotify") : Loc.F("SelectionAlreadySaved", list.Title));
                return;
            }

            writing = true;
            string newRev = await client.AddTracksToPlaylistAsync(list.Id, toAdd.Select(x => x.Uri).ToList(), Life);
            if (!Current()) return;

            var updatedRaw = new List<SpotifyTrackInfo>(_spotifyPlaylistRawTracks.GetValueOrDefault(list.Id) ?? []);
            updatedRaw.AddRange(toAdd);
            var existingPlInfo = _spotifyPlaylists.FirstOrDefault(p => p.Id == list.Id);
            var plInfo = (existingPlInfo
                ?? new SpotifyPlaylistInfo(list.Id, "spotify:playlist:" + list.Id, list.Title, updatedRaw.Count, "", true, true, list.Cover, newRev, list.Description))
                with
                {
                    Length = existingPlInfo != null ? Math.Max(updatedRaw.Count, existingPlInfo.Length + toAdd.Count) : updatedRaw.Count,
                    Revision = newRev.Length > 0 ? newRev : (existingPlInfo?.Revision ?? list.Revision)
                };
            _spotifyPlaylistMutationVersions[list.Id] = _spotifyPlaylistMutationVersions.GetValueOrDefault(list.Id) + 1;
            ApplyHydratedSpotifyPlaylist(plInfo, updatedRaw, updateOpenView: true, triggerMirrorSync: false);
            syncMirrorAfter = true;

            Notify(notOnSpotify > 0
                ? Loc.F("SpotifyBatchPartial", Format.Count(toAdd.Count), list.Title, notOnSpotify)
                : Loc.F("BatchSaved", Format.Count(toAdd.Count), list.Title));
        }
        catch (SpotifyAuthException ex) when (ex.RequiresReauth) { OnSpotifySessionExpired(); }
        catch (Exception) when (writing && Current())
        {
            _spotifyHydratedIds.Remove(list.Id);
            _spotifyPlaylistMutationVersions[list.Id] = _spotifyPlaylistMutationVersions.GetValueOrDefault(list.Id) + 1;
            try
            {
                await ReadSpotifyPlaylistForEditAsync(list, Life);
                if (Current()) syncMirrorAfter = true;
            }
            catch (Exception) when (!_shutting) { }
            if (Current()) Notify(Loc.F("BatchIncomplete", list.Title));
        }
        finally
        {
            if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
            {
                _spotifyPlaylistWrites.Remove(list.Id);
                if (Current()) _refreshPlaylistRow?.Invoke(list);
                DrainPendingSpotifyDealerWork(rev);
                if (GameIntegrationEnabled && syncMirrorAfter && Current())
                    Run(() => AutoSyncMirroredSpotifyStationAsync(list.Id, sourceChanged: true), true);
            }
        }
    }

    // ---- In-Game Radio Station Mirroring + Public Spotify URL Import ----

    private string SpotifyAccountKey()
    {
        if (!SpotifyLinked) return "";
        string username = (_spotifyClient?.CurrentProfile?.Username ?? _spotifySession?.CachedProfile?.Username ?? "").Trim().ToLowerInvariant();
        if (username.Length == 0) return "";
        if (string.Equals(_cachedSpotifyAccountUser, username, StringComparison.Ordinal))
            return _cachedSpotifyAccountKey;
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("spotify\n" + username)));
        _cachedSpotifyAccountUser = username;
        _cachedSpotifyAccountKey = hash;
        return hash;
    }

    private SpotifyStationSource? SpotifySourceOf(string stationId)
    {
        if (!SpotifyLinked || !OwnRadioList(stationId)) return null;
        string spKey = SpotifyAccountKey();
        if (spKey.Length == 0) return null;
        string apiKey = AccountKey(_api);
        if (Store.Prefs.SpotifySources.TryGetValue(stationId, out var src))
            return src != null && src.Profile == apiKey && src.SpotifyProfile == spKey ? src : null;

        // Legacy SpotifyMirrors entries had no Spotify account fingerprint.
        // Only match playlists known in this account's library (and never steal a legacy
        // Liked Songs mirror when another scoped Liked Songs station already exists).
        var legacy = Store.Prefs.SpotifyMirrors.FirstOrDefault(e => string.Equals(e.Value, stationId, StringComparison.Ordinal)).Key;
        if (string.IsNullOrEmpty(legacy)) return null;
        if (legacy == SpotifyFavoritesId)
        {
            bool hasAnyScopedFav = Store.Prefs.SpotifySources.Values.Any(s =>
                s != null && s.Profile == apiKey && s.PlaylistId == SpotifyFavoritesId);
            if (hasAnyScopedFav) return null;
            return new(legacy, apiKey, spKey, false);
        }
        if (_spotifyLibrary.Any(m => m.Id == legacy))
            return new(legacy, apiKey, spKey, false);
        return null;
    }

    private void BindSpotifySource(string stationId, string spotifyId, bool isPublic, bool? customTitle = null)
    {
        if (!OwnRadioList(stationId)) throw new HumanError(Loc.T("UnrecognizedPlaylist"));
        var prefs = Store.Prefs;
        bool keepCustom = customTitle ?? (prefs.SpotifySources.TryGetValue(stationId, out var prev) && prev is { CustomTitle: true });
        foreach (var old in prefs.SpotifyMirrors.Where(pair => string.Equals(pair.Value, stationId, StringComparison.Ordinal)).Select(pair => pair.Key).ToList())
        {
            prefs.SpotifyMirrors.Remove(old);
            _lastSpotifyMirroredHash.Remove(old);
            _spotifyMirrorPendingRetry.Remove(old);
            _spotifyMirrorSyncQueued.Remove(old);
        }
        prefs.SpotifySources[stationId] = new(spotifyId, AccountKey(_api), SpotifyAccountKey(), isPublic, keepCustom);
        if (!prefs.SpotifyMirrors.TryGetValue(spotifyId, out var existingMirror) ||
            string.Equals(existingMirror, stationId, StringComparison.Ordinal))
            prefs.SpotifyMirrors[spotifyId] = stationId;
        _lastSpotifyStationHash.Remove(stationId);
        _startupReconciledSpotifyStations.Remove((_profileRevision, _spotifyRevision, stationId));
        _stationChecks.Remove(stationId);
        _publicRevisions.Remove(stationId);
        PersistStationBinding();
    }

    private List<string> FindAllMirroredSpotifyMixerIds(string spotifyKey)
    {
        if (!SpotifyLinked) return [];
        var ids = Store.Prefs.SpotifySources
            .Where(pair => pair.Value != null && string.Equals(pair.Value.PlaylistId, spotifyKey, StringComparison.Ordinal) &&
                SpotifySourceOf(pair.Key) == pair.Value)
            .OrderByDescending(pair => OnWheel(pair.Key))
            .ThenByDescending(pair => Store.Stations.Any(s => s.Id == pair.Key))
            .Select(pair => pair.Key)
            .ToList();
        if (Store.Prefs.SpotifyMirrors.TryGetValue(spotifyKey, out var legacyId) &&
            !Store.Prefs.SpotifySources.ContainsKey(legacyId) &&
            !ids.Contains(legacyId, StringComparer.Ordinal) &&
            SpotifySourceOf(legacyId) is {} src && string.Equals(src.PlaylistId, spotifyKey, StringComparison.Ordinal))
        {
            ids.Add(legacyId);
        }
        return ids;
    }

    private string? FindStoredSpotifyMirrorCandidate(string spotifyKey)
    {
        if (!SpotifyLinked || !_api.SignedIn || _api.Personal) return null;
        string apiKey = AccountKey(_api);
        string spKey = SpotifyAccountKey();
        if (apiKey.Length == 0 || spKey.Length == 0) return null;

        var scoped = Store.Prefs.SpotifySources
            .Where(pair => Format.MixerId(pair.Key) && pair.Value != null &&
                string.Equals(pair.Value.PlaylistId, spotifyKey, StringComparison.Ordinal) &&
                pair.Value.Profile == apiKey && pair.Value.SpotifyProfile == spKey)
            .OrderByDescending(pair => OnWheel(pair.Key))
            .ThenByDescending(pair => Store.Stations.Any(s => s.Id == pair.Key))
            .Select(pair => pair.Key)
            .FirstOrDefault();
        if (scoped != null) return scoped;

        if (Store.Prefs.SpotifyMirrors.TryGetValue(spotifyKey, out var legacyId) &&
            Format.MixerId(legacyId) &&
            !Store.Prefs.SpotifySources.ContainsKey(legacyId))
        {
            if (spotifyKey == SpotifyFavoritesId)
            {
                bool hasAnyScopedFav = Store.Prefs.SpotifySources.Values.Any(s =>
                    s != null && s.Profile == apiKey && s.PlaylistId == SpotifyFavoritesId);
                if (!hasAnyScopedFav) return legacyId;
            }
            else if (_spotifyLibrary.Any(m => m.Id == spotifyKey))
            {
                return legacyId;
            }
        }
        return null;
    }

    private void PruneStaleSpotifyMirrorBinding(string stationId)
    {
        bool changed = Store.Prefs.SpotifySources.Remove(stationId);
        foreach (var old in Store.Prefs.SpotifyMirrors
            .Where(pair => string.Equals(pair.Value, stationId, StringComparison.Ordinal))
            .Select(pair => pair.Key).ToList())
        {
            Store.Prefs.SpotifyMirrors.Remove(old);
            _lastSpotifyMirroredHash.Remove(old);
            changed = true;
        }
        _library.RemoveAll(m => m.Kind == ListKind.Mixer && m.Id == stationId);
        _stationData.Remove(stationId);
        _lastSpotifyStationHash.Remove(stationId);
        if (changed) PersistStationBinding();
    }

    private async Task<string?> EnsureReusableSpotifyMirrorAsync(
        string? existing,
        string spotifyKey,
        IReadOnlyList<SpotifyTrackInfo> rawTracks,
        CancellationToken ct)
    {
        existing ??= FindMirroredSpotifyMixerId(spotifyKey);
        if (existing == null)
        {
            string? storedCandidate = FindStoredSpotifyMirrorCandidate(spotifyKey);
            if (storedCandidate != null)
            {
                try
                {
                    var remote = await _api.MixerList(storedCandidate, ct);
                    if (remote.Id == storedCandidate)
                    {
                        if (_library.All(m => m.Kind != ListKind.Mixer || m.Id != storedCandidate))
                            _library.Insert(0, remote);
                        existing = storedCandidate;
                        if (remote.Tracks.Count > 0)
                            _spotifyMatcher.SeedKnownTidalTracks(rawTracks, remote.Tracks);
                        return existing;
                    }
                }
                catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound && !OnWheel(storedCandidate))
                {
                    PruneStaleSpotifyMirrorBinding(storedCandidate);
                    return null;
                }
            }
            return null;
        }

        if (_stationData.TryGetValue(existing, out var cachedStation) && cachedStation.Tracks.Count > 0)
        {
            _spotifyMatcher.SeedKnownTidalTracks(rawTracks, cachedStation.Tracks);
            return existing;
        }

        var libEntry = _library.FirstOrDefault(m => m.Kind == ListKind.Mixer && m.Id == existing);
        if (libEntry is { Tracks.Count: > 0 })
        {
            _spotifyMatcher.SeedKnownTidalTracks(rawTracks, libEntry.Tracks);
            return existing;
        }

        // Off-wheel or post-restart summary entry: fetch its server track list once to seed
        // SpotifyMatcher before batch resolution and confirm the playlist still exists on the server.
        if (libEntry is not { Total: 0 })
        {
            try
            {
                var remote = await _api.MixerList(existing, ct);
                if (remote.Id == existing && remote.Tracks.Count > 0)
                    _spotifyMatcher.SeedKnownTidalTracks(rawTracks, remote.Tracks);
            }
            catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound && !OnWheel(existing))
            {
                PruneStaleSpotifyMirrorBinding(existing);
                return null;
            }
        }
        return existing;
    }

    private bool HasStoredSpotifyBinding(string spotifyKey)
    {
        if (!SpotifyLinked) return false;
        string apiKey = AccountKey(_api);
        string spKey = SpotifyAccountKey();
        if (apiKey.Length == 0 || spKey.Length == 0) return false;
        if (Store.Prefs.SpotifySources.Any(pair => pair.Value != null &&
            string.Equals(pair.Value.PlaylistId, spotifyKey, StringComparison.Ordinal) &&
            pair.Value.Profile == apiKey && pair.Value.SpotifyProfile == spKey &&
            OnWheel(pair.Key)))
            return true;
        return Store.Prefs.SpotifyMirrors.TryGetValue(spotifyKey, out var legacyId) &&
            !Store.Prefs.SpotifySources.ContainsKey(legacyId) && OnWheel(legacyId);
    }

    private bool IsSpotifyStationDrifted(string stationId, string spotifyKey)
    {
        if (_stationRepairs.Contains(stationId)) return true;
        if (!_stationData.TryGetValue(stationId, out var station)) return true;
        var raw = spotifyKey == SpotifyFavoritesId
            ? _spotifyLikedRaw
            : _spotifyPlaylistRawTracks.GetValueOrDefault(spotifyKey);
        if (raw == null) return false;

        if (station.Tracks.Count > 0)
            _spotifyMatcher.SeedKnownTidalTracks(raw, station.Tracks);

        var resolved = new List<Track>(raw.Count);
        bool allKnown = true;
        foreach (var sp in raw)
        {
            if (_spotifyMatcher.TryGetCachedTidalMatch(sp, out var match))
            {
                if (match != null) resolved.Add(match);
            }
            else if (!_spotifyUnavailableUris.Contains(sp.Uri))
            {
                allKnown = false;
            }
        }
        var expectedSongs = RadioSongs(resolved);
        if (allKnown)
        {
            if (raw.Count > 0 && expectedSongs.Count == 0) return false;
            if (!IsStationDataAligned(stationId, expectedSongs)) return true;
            bool keepTitle = (Store.Prefs.SpotifySources.TryGetValue(stationId, out var ss) && ss is { CustomTitle: true }) ||
                spotifyKey == SpotifyFavoritesId;
            if (!keepTitle)
            {
                string? desiredTitle = _spotifyPlaylists.FirstOrDefault(p => p.Id == spotifyKey)?.Name
                    ?? _spotifyExternalMixCache.GetValueOrDefault(spotifyKey)?.Title;
                if (!string.IsNullOrEmpty(desiredTitle) && !string.Equals(station.Title, desiredTitle, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        return !_startupReconciledSpotifyStations.Contains((_profileRevision, _spotifyRevision, stationId)) || station.Total != raw.Count;
    }

    private bool IsSpotifySourceDrifted(string spotifyKey) =>
        FindAllMirroredSpotifyMixerIds(spotifyKey).Any(sid => OnWheel(sid) && IsSpotifyStationDrifted(sid, spotifyKey));

    private void ReconcileSpotifyLinkedStations()
    {
        if (!GameIntegrationEnabled || _shutting || (_isolated && !_api.InjectedTransport) ||
            !SpotifyLinked || !_api.SignedIn || !_api.CanSearchCatalog || _spotifyConnecting || _library.Count == 0)
            return;

        if (_pendingSpotifyMirrorAfterLibrary.Count > 0)
        {
            var pending = _pendingSpotifyMirrorAfterLibrary.ToList();
            _pendingSpotifyMirrorAfterLibrary.Clear();
            foreach (string key in pending)
            {
                if (_spotifyMirrorSyncInFlight.Contains(key) || _spotifyMirrorPendingRetry.ContainsKey(key)) continue;
                bool isFav = key == SpotifyFavoritesId;
                bool ready = isFav
                    ? (_spotifyFavoritesHydrated && _spotifyLikedWriteCount == 0)
                    : (_spotifyHydratedIds.Contains(key) && !_spotifyPlaylistWrites.Contains(key));
                if (ready && FindAllMirroredSpotifyMixerIds(key).Any(OnWheel))
                    Run(() => AutoSyncMirroredSpotifyStationAsync(key, sourceChanged: true), true);
            }
        }

        foreach (var st in Store.Stations.Concat(Store.Prefs.DisabledStations))
        {
            if (_startupReconciledSpotifyStations.Contains((_profileRevision, _spotifyRevision, st.Id))) continue;
            if (SpotifySourceOf(st.Id) is not {} src) continue;
            string key = src.PlaylistId;
            if (_spotifyMirrorSyncInFlight.Contains(key) || _spotifyMirrorPendingRetry.ContainsKey(key)) continue;
            bool isFav = key == SpotifyFavoritesId;
            bool ready = isFav
                ? (_spotifyFavoritesHydrated && _spotifyLikedWriteCount == 0)
                : (_spotifyHydratedIds.Contains(key) && !_spotifyPlaylistWrites.Contains(key));
            if (!ready) continue;
            _startupReconciledSpotifyStations.Add((_profileRevision, _spotifyRevision, st.Id));
            if (IsSpotifyStationDrifted(st.Id, key))
                Run(() => AutoSyncMirroredSpotifyStationAsync(key, sourceChanged: false), true);
        }
    }

    private async Task PollLinkedSpotifyStationAsync(string stationId, SpotifyStationSource link, CancellationToken ct)
    {
        if (!GameIntegrationEnabled || _shutting || !SpotifyLinked || _spotifyClient is not {} client ||
            !_api.SignedIn || !_api.CanSearchCatalog)
            return;
        string key = link.PlaylistId;
        if (_spotifyMirrorSyncInFlight.Contains(key) || _spotifyMirrorPendingRetry.ContainsKey(key)) return;
        int rev = _spotifyRevision;

        if (key == SpotifyFavoritesId)
        {
            if (_spotifyLikedWriteCount > 0 || _spotifyLikedSyncBusy) return;
            await SyncSpotifyLikedDeltaAsync(fromDealer: false);
            if (ct.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
            if (_spotifyFavoritesHydrated && IsSpotifyStationDrifted(stationId, SpotifyFavoritesId))
                await AutoSyncMirroredSpotifyStationAsync(SpotifyFavoritesId, sourceChanged: false);
            else if (_spotifyFavoritesHydrated)
                _startupReconciledSpotifyStations.Add((_profileRevision, _spotifyRevision, stationId));
            return;
        }

        if (!IsValidSpotifyBase62Id(key)) return;
        if (_spotifyPlaylistWrites.Contains(key) || _spotifyPlaylistRefreshInFlight.Contains(key)) return;

        var summary = await client.GetPlaylistSummaryAsync(key, ct);
        if (ct.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
        if (summary is not { CanView: true } || summary.Id != key) return;

        _spotifyPlaylistRevisions.TryGetValue(key, out var knownRev);
        bool revChanged = !string.IsNullOrEmpty(summary.Revision) &&
            !string.Equals(knownRev, summary.Revision, StringComparison.Ordinal);
        bool hasRaw = _spotifyPlaylistRawTracks.TryGetValue(key, out var raw);
        bool lenChanged = !hasRaw || (summary.Length > 0 && raw!.Count != summary.Length);
        bool titleChanged = _spotifyPlaylists.FirstOrDefault(p => p.Id == key) is {} knownPl &&
            !string.Equals(knownPl.Name, summary.Name, StringComparison.Ordinal);

        if (revChanged || lenChanged || !_spotifyHydratedIds.Contains(key))
        {
            if (!_spotifyPlaylistRefreshInFlight.Add(key)) return;
            int mutVer = _spotifyPlaylistMutationVersions.GetValueOrDefault(key);
            try
            {
                var (info, rawTracks) = await client.GetPlaylistTracksAsync(key, BuildKnownSpotifyMetadataMap(key), ct);
                if (ct.IsCancellationRequested || _shutting || rev != _spotifyRevision || !ReferenceEquals(client, _spotifyClient)) return;
                if (info.Id != key || !info.CanView) return;
                if (_spotifyPlaylistWrites.Contains(key) || mutVer != _spotifyPlaylistMutationVersions.GetValueOrDefault(key))
                {
                    _pendingSpotifyPlaylistIds.Add(key);
                    return;
                }
                if (_spotifyPlaylists.Any(p => p.Id == info.Id))
                {
                    ApplyHydratedSpotifyPlaylist(info, rawTracks, updateOpenView: true, triggerMirrorSync: false);
                }
                else
                {
                    _spotifyPlaylistRawTracks[info.Id] = rawTracks;
                    _spotifyPlaylistRevisions[info.Id] = info.Revision;
                    _spotifyHydratedIds.Add(info.Id);
                    CacheExternalSpotifyMix(BuildSpotifyMix(info, rawTracks));
                }
            }
            finally
            {
                if (rev == _spotifyRevision && ReferenceEquals(client, _spotifyClient))
                    _spotifyPlaylistRefreshInFlight.Remove(key);
            }
            await AutoSyncMirroredSpotifyStationAsync(key, sourceChanged: true);
            return;
        }

        if (titleChanged)
        {
            int plIdx = _spotifyPlaylists.FindIndex(p => p.Id == key);
            if (plIdx >= 0)
            {
                _spotifyPlaylists[plIdx] = _spotifyPlaylists[plIdx] with { Name = summary.Name };
                int libIdx = _spotifyLibrary.FindIndex(m => m.Id == key);
                if (libIdx >= 0) _spotifyLibrary[libIdx] = BuildSpotifyMix(_spotifyPlaylists[plIdx], raw);
                SaveSpotifyCacheSoon();
            }
        }

        if (titleChanged || IsSpotifyStationDrifted(stationId, key))
            await AutoSyncMirroredSpotifyStationAsync(key, sourceChanged: titleChanged);
        else
            _startupReconciledSpotifyStations.Add((_profileRevision, _spotifyRevision, stationId));
    }

    private string? FindMirroredSpotifyMixerId(string spotifyKey) =>
        FindAllMirroredSpotifyMixerIds(spotifyKey).FirstOrDefault();

    private Mix? LinkedSpotifyPlaylist(string stationId)
    {
        var source = SpotifySourceOf(stationId);
        if (source == null) return null;
        if (source.PlaylistId == SpotifyFavoritesId) return CurrentSpotifyFavoritesMix();
        if (_spotifyLibrary.FirstOrDefault(m => m.Id == source.PlaylistId) is {} inLib) return inLib;
        if (source.IsPublic && IsValidSpotifyBase62Id(source.PlaylistId))
        {
            if (_spotifyExternalMixCache.TryGetValue(source.PlaylistId, out var extCached)) return extCached;
            return new Mix(source.PlaylistId, StationTitle(stationId), "", 0, [], ListKind.SpotifyPlaylist) { Owned = false };
        }
        return null;
    }

    private void SpotifyStationAction(List<(string, string, Action)> items, Mix list)
    {
        if (!GameIntegrationEnabled) return;
        if (FindMirroredSpotifyMixerId(list.Id) is {} station && OnWheel(station))
        {
            items.Add(("radio", Loc.T("ManageRadio"), StationCommand(() => Navigate(Page.Stations))));
            items.Add(("refresh-cw", Loc.T("SyncFromSpotify"), StationCommand(() => MirrorSpotifyListToRadio(list, forceResync: true))));
        }
        else items.Add(("radio", Loc.T("AddToInGameRadio"), StationCommand(() => MirrorSpotifyListToRadio(list))));
    }

    private void MirrorSpotifyListToRadio(Mix source, bool forceResync = false, string? customTitle = null)
    {
        if (!GameIntegrationEnabled) return;
        if (!_api.SignedIn) { Account(); return; }
        if (!SpotifyLinked || _spotifyClient is not {} client) { Notify(Loc.T("LinkSpotifyAccountFirst")); return; }
        var existing = FindMirroredSpotifyMixerId(source.Id);
        if (!forceResync && existing != null && OnWheel(existing))
        {
            Confirm(Loc.T("SyncStationFromSpotify"), Loc.F("ConfirmResyncSpotifyStation", PlaylistLabel(source)),
                Loc.T("Sync"), () => MirrorSpotifyListToRadio(source, forceResync: true));
            return;
        }
        if ((existing == null || !OnWheel(existing)) && Store.Stations.Count >= 16) { Notify(Loc.T("WheelFull")); return; }
        bool isFav = source.Kind == ListKind.SpotifyFavorites || source.Id == SpotifyFavoritesId;
        if (isFav && existing == null && FindStoredSpotifyMirrorCandidate(source.Id) == null &&
            string.IsNullOrWhiteSpace(customTitle) && HasOtherFavoritesStation(true, null))
        {
            string suggested = Workspace.SuggestFavoritesStationTitle(Loc.T("SpotifyFavorites"), SpotifyDisplayName, CollectKnownStationTitles());
            Prompt(Loc.T("NameFavoritesStationTitle"), Loc.T("NameFavoritesStationHint"), suggested, Loc.T("AddToRadio"), chosen =>
            {
                string trimmed = Format.SafeTitle(chosen, 120);
                if (trimmed.Length == 0) trimmed = suggested;
                MirrorSpotifyListToRadio(source, forceResync, trimmed);
            });
            return;
        }
        string? explicitTitle = string.IsNullOrWhiteSpace(customTitle) ? null : Format.SafeTitle(customTitle, 120);

        var progress = Paragraph(Loc.T("ReadingPlaylist"), 14, "Muted");
        StationOperation(Loc.T("AddToRadio"), explicitTitle ?? PlaylistLabel(source), progress, async (ct, valid) =>
        {
            // Pause background playlist-view resolution so it does not compete with radio import for catalog search quota.
            var bgResolve = _spotifyResolveTask;
            _spotifyResolveTask = null;
            if (bgResolve != null) { try { bgResolve.Cancel(); } catch (ObjectDisposedException) { } }

            List<SpotifyTrackInfo> rawTracks;
            SpotifyPlaylistInfo? info = null;
            if (isFav)
            {
                int likedVer = _spotifyLikedMutationVersion;
                var (liked, syncToken) = await client.GetLikedSongsAsync(ct, n =>
                    Dispatcher.InvokeAsync(() => { if (valid()) progress.Text = Loc.F("SpotifyReadingCount", n); }));
                if (!valid()) return;
                rawTracks = liked;
                if (_spotifyLikedWriteCount == 0 && likedVer == _spotifyLikedMutationVersion)
                    ApplySpotifyLikedSongs(liked, syncToken, triggerMirrorSync: false);
                else
                    _pendingSpotifyLikedSync = true;
            }
            else
            {
                var knownMeta = forceResync ? null : BuildKnownSpotifyMetadataMap(source.Id);
                var res = await client.GetPlaylistTracksAsync(source.Id, knownMeta, ct, (n, tot) =>
                    Dispatcher.InvokeAsync(() => { if (valid()) progress.Text = Loc.F("SpotifyReadingProgress", n, tot); }));
                if (!valid()) return;
                info = res.Info;
                rawTracks = res.Tracks;
            }

            existing = await EnsureReusableSpotifyMirrorAsync(existing, source.Id, rawTracks, ct);
            if (!valid()) return;

            if (rawTracks.Count == 0 && existing == null)
                throw new HumanError(Loc.T("ThisSpotifyPlaylistIsEmpty"));

            if (rawTracks.Count > 20)
                Notify(Loc.F("SpotifyResolvingToast", rawTracks.Count));

            long lastTick = 0;
            var (matched, transientErrors) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(rawTracks, _api, (done, total, _) =>
            {
                long now = Environment.TickCount64;
                if (done == total || now - lastTick >= 120)
                {
                    lastTick = now;
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (valid()) progress.Text = Loc.F("SpotifyResolvingTracks", done, total);
                    });
                }
            }, ct);
            if (!valid()) return;

            if (info != null && _spotifyPlaylists.Any(p => p.Id == info.Id))
                ApplyHydratedSpotifyPlaylist(info, rawTracks, updateOpenView: false, triggerMirrorSync: false);
            else if (info != null)
            {
                _spotifyPlaylistRawTracks[info.Id] = rawTracks;
                _spotifyPlaylistRevisions[info.Id] = info.Revision;
                _spotifyHydratedIds.Add(info.Id);
                CacheExternalSpotifyMix(BuildSpotifyMix(info, rawTracks));
            }
            else if (isFav)
                RebuildSpotifyDisplayCollections();
            SaveSpotifyCacheSoon();

            if (transientErrors > 0)
            {
                if (existing != null && OnWheel(existing))
                    ScheduleSpotifyMirrorRetry(source.Id, resetAttempts: true);
                throw new HumanError(Loc.T(existing != null ? "SpotifyStationSyncTransientError" : "SpotifyCatalogTransientError"));
            }

            var report = StationImport.FromSpotify(rawTracks, matched);
            var songs = report.Songs;
            if (songs.Count == 0 && report.HasSkipped)
            {
                // Never replace a working station with an empty result.
                ShowImportResult(explicitTitle ?? info?.Name ?? PlaylistLabel(source), report, "");
                return;
            }

            string title = explicitTitle ?? (isFav ? SpotifyFavoritesMirrorTitle : (info?.Name ?? source.Title));
            progress.Text = Loc.F("SyncingItem", Format.Count(songs.Count));

            await _mirrorWriter.WaitAsync(ct);
            try
            {
                if (!valid()) return;
                var latestExisting = FindMirroredSpotifyMixerId(source.Id);
                if (latestExisting != existing)
                {
                    if (existing == null && latestExisting != null && !OnWheel(latestExisting))
                        existing = latestExisting;
                    else
                        return;
                }
                Mix saved;
                try
                {
                    saved = await StationSnapshotAsync(_api, existing, title, songs, ct, (sent, total) =>
                    {
                        if (total > MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(() => { if (valid()) progress.Text = Loc.F("SyncedOfTracks", sent, total); });
                    });
                }
                catch (System.Net.Http.HttpRequestException ex) when (existing != null && !OnWheel(existing) && ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    PruneStaleSpotifyMirrorBinding(existing);
                    existing = null;
                    saved = await StationSnapshotAsync(_api, null, title, songs, ct, (sent, total) =>
                    {
                        if (total > MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(() => { if (valid()) progress.Text = Loc.F("SyncedOfTracks", sent, total); });
                    });
                }
                if (!valid()) return;
                if (_library.All(m => m.Kind != ListKind.Mixer || m.Id != saved.Id)) _library.Insert(0, saved);
                bool isExternalUrl = !isFav && info?.CanEditItems != true && !_spotifyPlaylists.Any(p => p.Id == source.Id);
                BindSpotifySource(saved.Id, source.Id, isExternalUrl, explicitTitle != null ? true : null);
                UpdateSpotifyDealerWatchedPlaylists();
                string mirrorFp = MirrorFingerprint(isFav ? SpotifyFavoritesMirrorTitle : (info?.Name ?? source.Title), songs);
                _lastSpotifyMirroredHash[source.Id] = mirrorFp;
                _lastSpotifyStationHash[saved.Id] = mirrorFp;
                _stationRepairs.Remove(saved.Id);
                _stationChecks[saved.Id] = DateTimeOffset.UtcNow;
                _startupReconciledSpotifyStations.Add((_profileRevision, _spotifyRevision, saved.Id));
                _spotifyMirrorPendingRetry.Remove(source.Id);
                _spotifyMirrorSyncQueued.Remove(source.Id);
                if (!OnWheel(saved.Id) && !AddStation(saved)) return;
                PresentStation(saved);
                if (_page == Page.Playlist && SamePlaylist(_activeList, source) && _readingPlaylist == null)
                    DrawList(_activeList!);

                ShowImportResult(PlaylistLabel(saved), report,
                    Loc.F("SpotifyStationAddedAll", PlaylistLabel(saved), Format.Count(songs.Count)));
            }
            finally { _mirrorWriter.Release(); }
        });
    }

    private void ScheduleSpotifyMirrorRetry(string spotifyKey, bool resetAttempts = false)
    {
        if (!GameIntegrationEnabled || string.IsNullOrEmpty(spotifyKey)) return;
        if (!FindAllMirroredSpotifyMixerIds(spotifyKey).Any(OnWheel))
        {
            _spotifyMirrorPendingRetry.Remove(spotifyKey);
            _spotifyMirrorSyncQueued.Remove(spotifyKey);
            return;
        }

        int prevAttempts = !resetAttempts && _spotifyMirrorPendingRetry.TryGetValue(spotifyKey, out var existing)
            ? existing.Attempts
            : 0;
        int nextAttempts = prevAttempts + 1;
        if (nextAttempts > MaxSpotifyMirrorRetryAttempts)
        {
            _spotifyMirrorPendingRetry.Remove(spotifyKey);
            return;
        }

        var delay = SpotifyMirrorRetryDelays[Math.Min(nextAttempts - 1, SpotifyMirrorRetryDelays.Length - 1)];
        _spotifyMirrorPendingRetry[spotifyKey] = new SpotifyMirrorRetryState(nextAttempts, _spotifyUtcNow() + delay);
    }

    private void PruneUnmirroredSpotifyRetries()
    {
        if (_spotifyMirrorPendingRetry.Count == 0) return;
        List<string>? stale = null;
        foreach (var key in _spotifyMirrorPendingRetry.Keys)
        {
            if (!FindAllMirroredSpotifyMixerIds(key).Any(OnWheel))
                (stale ??= []).Add(key);
        }
        if (stale != null)
        {
            foreach (var key in stale)
            {
                _spotifyMirrorPendingRetry.Remove(key);
                _spotifyMirrorSyncQueued.Remove(key);
            }
        }
    }

    private bool HasDueSpotifyMirrorRetries(DateTimeOffset now)
    {
        if (!GameIntegrationEnabled || _spotifyMirrorPendingRetry.Count == 0) return false;
        PruneUnmirroredSpotifyRetries();
        if (_spotifyMirrorPendingRetry.Count == 0 || !_api.SignedIn || !_api.CanSearchCatalog) return false;
        foreach (var (key, state) in _spotifyMirrorPendingRetry)
        {
            if (state.NextRetryUtc > now || _spotifyMirrorSyncInFlight.Contains(key)) continue;
            bool isFav = key == SpotifyFavoritesId;
            if (isFav ? (!_spotifyFavoritesHydrated || _spotifyLikedWriteCount > 0)
                      : (!_spotifyHydratedIds.Contains(key) || _spotifyPlaylistWrites.Contains(key)))
                continue;
            return true;
        }
        return false;
    }

    private bool IsTransientMirrorSyncException(Exception ex) => ex switch
    {
        OperationCanceledException => !Life.IsCancellationRequested && !_shutting,
        System.Net.Http.HttpRequestException h => h.StatusCode is null or
            System.Net.HttpStatusCode.RequestTimeout or
            System.Net.HttpStatusCode.TooManyRequests or
            >= System.Net.HttpStatusCode.InternalServerError,
        IOException => true,
        System.Text.Json.JsonException => true,
        HumanError h when string.Equals(h.Message, Loc.T("PlaylistCheckIncompleteTryAgain"), StringComparison.Ordinal) => true,
        _ => false
    };

    private async Task RetryPendingSpotifyMirrorsAsync()
    {
        if (!GameIntegrationEnabled || _shutting || (_isolated && !_api.InjectedTransport) || !SpotifyLinked || _spotifyConnecting ||
            !_api.SignedIn || !_api.CanSearchCatalog || _spotifyMirrorPendingRetry.Count == 0)
            return;

        PruneUnmirroredSpotifyRetries();
        if (_spotifyMirrorPendingRetry.Count == 0) return;

        var now = _spotifyUtcNow();
        List<string>? due = null;
        foreach (var (key, state) in _spotifyMirrorPendingRetry)
        {
            if (state.NextRetryUtc > now || _spotifyMirrorSyncInFlight.Contains(key)) continue;
            bool isFav = key == SpotifyFavoritesId;
            if (isFav ? (!_spotifyFavoritesHydrated || _spotifyLikedWriteCount > 0)
                      : (!_spotifyHydratedIds.Contains(key) || _spotifyPlaylistWrites.Contains(key)))
                continue;
            (due ??= []).Add(key);
        }

        if (due == null) return;
        foreach (var key in due)
        {
            if (!GameIntegrationEnabled || _shutting || !SpotifyLinked) break;
            await AutoSyncMirroredSpotifyStationAsync(key, sourceChanged: false, isRetry: true);
        }
    }

    private Task AutoSyncMirroredSpotifyStationAsync(string spotifyKey) =>
        AutoSyncMirroredSpotifyStationAsync(spotifyKey, sourceChanged: false, isRetry: false);

    private async Task AutoSyncMirroredSpotifyStationAsync(string spotifyKey, bool sourceChanged, bool isRetry = false)
    {
        if (!GameIntegrationEnabled || _shutting || (_isolated && !_api.InjectedTransport) || !SpotifyLinked || !_api.SignedIn || !_api.CanSearchCatalog) return;
        if (_library.Count == 0 && HasStoredSpotifyBinding(spotifyKey))
        {
            _pendingSpotifyMirrorAfterLibrary.Add(spotifyKey);
            return;
        }
        var targetIds = FindAllMirroredSpotifyMixerIds(spotifyKey).Where(OnWheel).ToList();
        if (targetIds.Count == 0)
        {
            _spotifyMirrorRechecks.Remove(spotifyKey);
            _spotifyMirrorPendingRetry.Remove(spotifyKey);
            _spotifyMirrorSyncQueued.Remove(spotifyKey);
            return;
        }

        if (sourceChanged)
            _spotifyMirrorPendingRetry.Remove(spotifyKey);

        bool isFav = spotifyKey == SpotifyFavoritesId;
        if (isFav ? (!_spotifyFavoritesHydrated || _spotifyLikedWriteCount > 0) : (!_spotifyHydratedIds.Contains(spotifyKey) || _spotifyPlaylistWrites.Contains(spotifyKey))) return;
        var rawTracks = isFav ? _spotifyLikedRaw : _spotifyPlaylistRawTracks.GetValueOrDefault(spotifyKey);
        if (rawTracks == null)
        {
            _spotifyMirrorPendingRetry.Remove(spotifyKey);
            return;
        }

        _spotifyMirrorRechecks.Remove(spotifyKey);
        if (!_spotifyMirrorSyncInFlight.Add(spotifyKey))
        {
            if (sourceChanged) _spotifyMirrorSyncQueued.Add(spotifyKey);
            return;
        }

        var rawSnapshot = rawTracks.ToList();
        var api = _api;
        var ct = GameIntegrationToken;
        var rev = (_profileRevision, _spotifyRevision);
        long syncSeq = ++_spotifyMirrorSyncCounter;
        _spotifyMirrorSyncSeq[spotifyKey] = syncSeq;
        bool Current() => GameIntegrationEnabled && !ct.IsCancellationRequested && !_shutting && rev == (_profileRevision, _spotifyRevision) &&
            ReferenceEquals(api, _api) && FindAllMirroredSpotifyMixerIds(spotifyKey).Any(OnWheel) &&
            _spotifyMirrorSyncSeq.GetValueOrDefault(spotifyKey) == syncSeq &&
            !(isFav ? _spotifyLikedWriteCount > 0 : _spotifyPlaylistWrites.Contains(spotifyKey));

        try
        {
            // Preserve already-matched ONDA tracks on linked stations by Spotify URI or ISRC
            // so incremental syncs only resolve newly added tracks and avoid catalog search churn.
            foreach (string sid in targetIds)
            {
                if (_stationData.TryGetValue(sid, out var stData) && stData.Tracks.Count > 0)
                    _spotifyMatcher.SeedKnownTidalTracks(rawSnapshot, stData.Tracks);
            }

            var (matched, transientErrors) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(rawSnapshot, api, null, ct);
            if (!Current())
            {
                if (!FindAllMirroredSpotifyMixerIds(spotifyKey).Any(OnWheel))
                    _spotifyMirrorPendingRetry.Remove(spotifyKey);
                return;
            }
            if (transientErrors > 0)
            {
                // Never overwrite the radio copy on transient lookup failures; schedule bounded retry instead.
                ScheduleSpotifyMirrorRetry(spotifyKey, resetAttempts: sourceChanged);
                return;
            }
            var songs = RadioSongs(matched.OfType<Track>());
            if (rawSnapshot.Count > 0 && songs.Count == 0)
            {
                _spotifyMirrorPendingRetry.Remove(spotifyKey);
                return;
            }

            string primaryId = targetIds[0];
            string title = isFav ? SpotifyFavoritesMirrorTitle
                : (_spotifyPlaylists.FirstOrDefault(p => p.Id == spotifyKey)?.Name
                    ?? _spotifyExternalMixCache.GetValueOrDefault(spotifyKey)?.Title
                    ?? StationTitle(primaryId));
            string hash = MirrorFingerprint(title, songs);

            await _mirrorWriter.WaitAsync(ct);
            try
            {
                if (!Current())
                {
                    if (!FindAllMirroredSpotifyMixerIds(spotifyKey).Any(OnWheel))
                        _spotifyMirrorPendingRetry.Remove(spotifyKey);
                    return;
                }
                bool wroteAny = false;
                foreach (string stationId in targetIds)
                {
                    if (!Current())
                    {
                        if (!FindAllMirroredSpotifyMixerIds(spotifyKey).Any(OnWheel))
                            _spotifyMirrorPendingRetry.Remove(spotifyKey);
                        return;
                    }
                    if (!OnWheel(stationId) || !FindAllMirroredSpotifyMixerIds(spotifyKey).Contains(stationId)) continue;
                    bool hashMatches = _lastSpotifyMirroredHash.GetValueOrDefault(spotifyKey) == hash &&
                        (_lastSpotifyStationHash.GetValueOrDefault(stationId) == hash || targetIds.Count == 1);
                    if (hashMatches && !_stationRepairs.Contains(stationId) && IsStationDataAligned(stationId, songs))
                    {
                        _lastSpotifyStationHash[stationId] = hash;
                        _startupReconciledSpotifyStations.Add((_profileRevision, _spotifyRevision, stationId));
                        continue;
                    }
                    var saved = await StationSnapshotAsync(api, stationId, title, songs, ct);
                    if (!Current())
                    {
                        if (!FindAllMirroredSpotifyMixerIds(spotifyKey).Any(OnWheel))
                            _spotifyMirrorPendingRetry.Remove(spotifyKey);
                        return;
                    }
                    _lastSpotifyStationHash[stationId] = hash;
                    _stationRepairs.Remove(stationId);
                    _stationChecks[stationId] = DateTimeOffset.UtcNow;
                    _startupReconciledSpotifyStations.Add((_profileRevision, _spotifyRevision, stationId));
                    if (!Store.Prefs.SpotifySources.ContainsKey(stationId))
                        BindSpotifySource(stationId, spotifyKey, isPublic: false);
                    PresentStation(saved);
                    wroteAny = true;
                }
                _lastSpotifyMirroredHash[spotifyKey] = hash;
                _spotifyMirrorPendingRetry.Remove(spotifyKey);
                if (wroteAny) SaveSpotifyCacheSoon();
            }
            finally { _mirrorWriter.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _shutting) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA Spotify mirror sync: " + ex.GetType().Name);
            if (Current())
            {
                if (IsTransientMirrorSyncException(ex))
                    ScheduleSpotifyMirrorRetry(spotifyKey, resetAttempts: sourceChanged);
                else
                    _spotifyMirrorPendingRetry.Remove(spotifyKey);
            }
            else if (!FindAllMirroredSpotifyMixerIds(spotifyKey).Any(OnWheel))
            {
                _spotifyMirrorPendingRetry.Remove(spotifyKey);
            }
        }
        finally
        {
            if (rev == (_profileRevision, _spotifyRevision) && ReferenceEquals(api, _api) &&
                _spotifyMirrorSyncSeq.GetValueOrDefault(spotifyKey) == syncSeq)
            {
                _spotifyMirrorSyncInFlight.Remove(spotifyKey);
                if (_spotifyMirrorSyncQueued.Remove(spotifyKey) && GameIntegrationEnabled && !_shutting && SpotifyLinked)
                {
                    Run(() => AutoSyncMirroredSpotifyStationAsync(spotifyKey, sourceChanged: true, isRetry: false), true);
                }
            }
        }
    }

    private void StartSpotifyPlaylistImport(string playlistId, Mix? existingMixerList, string? customName, bool autoAddToRadio = false)
    {
        if (!_api.SignedIn) { Account(); return; }
        if (!SpotifyLinked || _spotifyClient is not {} client) { Notify(Loc.T("LinkSpotifyToImport")); return; }

        var state = Paragraph(Loc.T("ReadingPlaylist"), 14, "Text", 600);
        var count = Paragraph(Loc.T("SpotifyReadingPlaylist"), 13, "Muted").Spaced(0, 6);
        var cancel = CollectionAction("CancelImport", EndDialog, "x");
        var api = _api;
        var operation = CancellationTokenSource.CreateLinkedTokenSource(Life);
        _dialogTask = operation;
        var token = operation.Token;
        int profRev = _profileRevision, spRev = _spotifyRevision;
        bool Valid() => !token.IsCancellationRequested && !_shutting &&
            profRev == _profileRevision && spRev == _spotifyRevision &&
            ReferenceEquals(api, _api) && ReferenceEquals(client, _spotifyClient);

        Modal(Loc.T("ImportTitle"), V(state, count, cancel.Spaced(0, 18)), 460, dismissOnBackdrop: false);
        Run(async () =>
        {
            try
            {
                var (info, rawTracks) = await client.GetPlaylistTracksAsync(playlistId, token, (n, tot) =>
                    Dispatcher.InvokeAsync(() => { if (Valid()) count.Text = Loc.F("SpotifyReadingProgress", n, tot); }));
                if (!Valid()) return;
                if (rawTracks.Count == 0)
                {
                    EndDialog();
                    Notify(Loc.T("ThisSpotifyPlaylistIsEmpty"));
                    return;
                }

                state.Text = Loc.T("FindingTracksInTheCatalog");
                int matchedCount = 0;
                long lastTick = 0;
                var (resolved, transientErrors) = await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(rawTracks, api, (done, total, hit) =>
                {
                    if (hit is { Id: > 0, Unavailable: false, SpatialOnly: false }) Interlocked.Increment(ref matchedCount);
                    long now = Environment.TickCount64;
                    if (done == total || now - lastTick >= 100)
                    {
                        lastTick = now;
                        int mNow = Volatile.Read(ref matchedCount);
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (Valid()) count.Text = Loc.F("ImportSummary", done, total, mNow, done - mNow);
                        });
                    }
                }, token);
                if (!Valid()) return;

                SaveSpotifyCacheSoon();
                if (transientErrors > 0)
                    throw new HumanError(Loc.T("SpotifyCatalogTransientError"));

                Mix? destination = null;
                if (existingMixerList != null)
                {
                    destination = await api.MixerList(existingMixerList.Id, token);
                    if (!Valid()) return;
                    if (destination.Total != destination.Tracks.Count)
                        throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                }
                var report = StationImport.FromSpotify(rawTracks, resolved, destination?.Tracks.Select(t => t.Id));
                var songs = report.Songs;
                string title = destination?.Title ?? (!string.IsNullOrWhiteSpace(customName) ? customName : info.Name);
                if (songs.Count == 0)
                {
                    ShowImportResult(title, report, "");
                    return;
                }

                state.Text = Loc.T("Saving");
                Mix saved;
                if (destination != null)
                {
                    int sent = 0;
                    saved = destination;
                    foreach (var chunk in songs.Chunk(MixerApi.MaxPlaylistWriteBatch))
                    {
                        if (!Valid()) return;
                        saved = await api.AddTracksBatch(destination.Id, chunk, token);
                        sent += chunk.Length;
                        if (songs.Count > MixerApi.MaxPlaylistWriteBatch && Valid())
                            state.Text = Loc.F("SyncedOfTracks", sent, songs.Count);
                    }
                }
                else
                {
                    saved = await api.SaveStationCopy(null, title, songs, token, (sent, total) =>
                    {
                        if (total > MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(() => { if (Valid()) state.Text = Loc.F("SyncedOfTracks", sent, total); });
                    });
                }

                if (!Valid()) return;
                if (!report.HasSkipped) EndDialog();
                if (autoAddToRadio && GameIntegrationEnabled && !OnWheel(saved.Id))
                    AddStation(saved);
                ShowImportResult(title, report, Loc.F("ImportCompleteFoundSkipped", Format.Count(songs.Count), 0));
                await RefreshLibrary(_profileRevision);
            }
            catch (SpotifyAuthException ex) when (ex.RequiresReauth) { EndDialog(); OnSpotifySessionExpired(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { if (!token.IsCancellationRequested) { EndDialog(); throw; } }
            finally
            {
                if (ReferenceEquals(_dialogTask, operation)) EndDialog();
            }
        });
    }
}
