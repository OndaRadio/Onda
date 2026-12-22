using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // Companion TIDAL library session running alongside the Google/ONDA profile.
    // TIDAL provides user Favorites, Playlists, and 2-way write sync (Like + Playlist edits);
    // all audio streaming (desktop + in-game radio) runs through the ONDA server.
    private MixerApi? _tidal;
    private List<Mix> _tidalLibrary=[];
    private HashSet<long> _tidalFavoriteIds=[];
    private List<Track> _tidalFavoriteTracks=[];
    private int _tidalFavoritesTotal;
    private int _tidalFavoritesReportedTotal;
    private bool _tidalFavoritesHydrated;
    private bool _tidalFavoritesRefreshing;
    private int _tidalFavoriteWriteCount;
    private int _tidalFavoriteMutationVersion;
    private readonly HashSet<string> _tidalHydratedIds=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _tidalPlaylistHydrateInFlight=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _tidalCustomCoverIds=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _tidalZeroReportedIds=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,int> _tidalReportedTotals=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,int> _tidalLatestProviderTotals=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string> _tidalLatestRevisions=new(StringComparer.OrdinalIgnoreCase);
    private readonly object _tidalPersistGate=new();
    private long _tidalCacheGeneration;
    private Task? _tidalPersistTask;
    private long _tidalRefreshSeq;
    private bool _tidalConnecting;
    private bool _tidalLoading;
    private bool _tidalHydrating;
    private bool _tidalSyncBusy;
    private bool _tidalFolderSyncBusy;
    private int _tidalRevision;
    private int _tidalRoundRobinIndex;
    private DateTimeOffset _lastTidalSyncUtc=DateTimeOffset.MinValue;
    private DateTimeOffset _lastTidalFolderSyncUtc=DateTimeOffset.MinValue;
    private DateTimeOffset _lastTidalDeepSyncUtc=DateTimeOffset.MinValue;
    private DateTimeOffset _lastTidalFullFavoritesSyncUtc=DateTimeOffset.MinValue;
    private static readonly TimeSpan TidalFullFavoritesReconcileInterval=TimeSpan.FromMinutes(5);
    private CancellationTokenSource? _tidalBgTask;
    private bool _tidalCacheDirty;
    private Action? _pendingTidalWriteAction;
    private readonly Dictionary<string,string> _lastMirroredHash=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,(string OldTitle,string NewTitle)> _tidalPendingMirrorRenames=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,DateTimeOffset> _lastTidalOpenCheckUtc=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _tidalOpenCheckInFlight=new(StringComparer.OrdinalIgnoreCase);

    private string TidalSyncStatusLabel =>
        _tidalLoading || _tidalHydrating ? Loc.T("Syncing") :
        _lastTidalSyncUtc==DateTimeOffset.MinValue ? Loc.T("Ready") :
        Loc.T("UpdatedAt")+_lastTidalSyncUtc.ToLocalTime().ToString("t",Loc.Culture);

    private void RebuildTidalCache()
    {
        if(!TidalLinked){Notify(Loc.T("LinkATidalAccountFirst"));return;}
        lock(_tidalPersistGate)
        {
            _tidalCacheGeneration++;
            Store.ClearTidalCache();
        }
        _tidalReportedTotals.Clear();
        _tidalLatestProviderTotals.Clear();
        _tidalLatestRevisions.Clear();
        _tidalFavoritesReportedTotal=0;
        _lastMirroredHash.Clear();
        _lastMirroredStationHash.Clear();
        _startupReconciledTidalStations.Clear();
        Notify(Loc.T("RebuildingTidalCache"));
        Run(()=>RefreshTidalCompanion(forceRefresh:true,userTriggered:true));
    }

    private bool TidalLinked => (GoogleReady || Store.PrivateProfile) && _tidal is { SignedIn: true };
    private bool TidalWritable => TidalLinked && _tidal is { WriteEnabled: true };
    private bool NeedsPlaybackConsent => false;
    private bool NeedsTidalWriteConsent => TidalLinked && _tidal is { UsesV2: true, WriteEnabled: false };
    internal bool NeedsTidalAccess => NeedsTidalWriteConsent;

    private int TidalFavoritesDisplayCount => _tidalFavoritesHydrated
        ? _tidalFavoriteTracks.Count(IsTrackAvailable)
        : Math.Max(_tidalFavoritesTotal, Math.Max(_tidalFavoriteIds.Count, _tidalFavoriteTracks.Count));

    private static string[] ExtractCovers(IReadOnlyList<Track> tracks,string fallbackCover="")
    {
        var covers=new List<string>(4);
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var t in tracks)
        {
            var slug=Format.AlbumSlug(t.Cover);
            if(slug.Length>0 && seen.Add(slug))
            {
                covers.Add(slug);
                if(covers.Count==4)break;
            }
        }
        if(covers.Count==0)
        {
            var fb=Format.AlbumSlug(fallbackCover);
            if(fb.Length>0)covers.Add(fb);
        }
        return [..covers];
    }

    private Mix CurrentTidalFavoritesMix()
    {
        var covers=ExtractCovers(_tidalFavoriteTracks);
        int total=_tidalFavoritesHydrated ? _tidalFavoriteTracks.Count : TidalFavoritesDisplayCount;
        return new("favorites",Loc.T("TidalFavorites"),covers.FirstOrDefault()??"",total,[.._tidalFavoriteTracks],ListKind.Favorites,"",covers);
    }

    private MixerApi ProviderFor(Mix list) =>
        list.Kind is ListKind.Personal or ListKind.Favorites && _tidal is { SignedIn: true } ? _tidal : _api;

    private void CancelTidalBackground()
    {
        var old=_tidalBgTask;
        _tidalBgTask=null;
        if(old!=null){try{old.Cancel();}catch(ObjectDisposedException){}}
    }

    private void ResetTidalSessionState(bool clearDiskCache=false)
    {
        ++_tidalRevision;
        CancelTidalBackground();
        _saveTidalCache.Stop();
        _tidalCacheDirty=false;
        _tidalRefreshSeq++;
        if(!ReferenceEquals(_tidal,_api))_personal.Release(_tidal);
        _tidal=null;
        _tidalLibrary=[];
        _tidalFavoriteIds=[];
        _tidalFavoriteTracks=[];
        _tidalFavoritesTotal=0;
        _tidalFavoritesReportedTotal=0;
        _tidalFavoritesHydrated=false;
        _tidalFavoritesRefreshing=false;
        _tidalFavoriteWriteCount=0;
        _tidalFavoriteMutationVersion++;
        _tidalFavoriteInFlight.Clear();
        _tidalHydratedIds.Clear();
        _tidalPlaylistHydrateInFlight.Clear();
        _tidalCustomCoverIds.Clear();
        _tidalZeroReportedIds.Clear();
        _tidalReportedTotals.Clear();
        _tidalLatestProviderTotals.Clear();
        _tidalLatestRevisions.Clear();
        _stationChecks.Clear();
        _stationRepairs.Clear();
        _lastMirroredHash.Clear();
        _lastMirroredStationHash.Clear();
        _pendingTidalMirrorAfterLibrary.Clear();
        _startupReconciledTidalStations.Clear();
        _tidalPendingMirrorRenames.Clear();
        _lastTidalOpenCheckUtc.Clear();
        _tidalOpenCheckInFlight.Clear();
        _tidalMirrorSyncSeq.Clear();
        _pendingTidalWriteAction=null;
        _tidalLoading=false;
        _tidalHydrating=false;
        _tidalSyncBusy=false;
        _tidalFolderSyncBusy=false;
        _lastTidalSyncUtc=DateTimeOffset.MinValue;
        _lastTidalFolderSyncUtc=DateTimeOffset.MinValue;
        _lastTidalDeepSyncUtc=DateTimeOffset.MinValue;
        _lastTidalFullFavoritesSyncUtc=DateTimeOffset.MinValue;
        ResetRemoteFolderSyncGuards("tidal");
        lock(_tidalPersistGate)
        {
            _tidalCacheGeneration++;
            if(clearDiskCache)Store.ClearTidalCache();
        }
        ResetCatalogAvailability();
        RefreshFavoriteLabels();
    }

    private TidalLibraryCache? BuildTidalCacheSnapshot()
    {
        if(_tidal is not { SignedIn: true, User.Id.Length: > 0 } tidal)return null;
        return new TidalLibraryCache
        {
            Version=1,
            LibraryKey=tidal.User.Id,
            SavedUtc=DateTimeOffset.UtcNow,
            FavoritesComplete=_tidalFavoritesHydrated,
            FavoritesTotal=_tidalFavoritesTotal,
            FavoritesReportedTotal=_tidalFavoritesReportedTotal,
            FavoriteTracks=[.._tidalFavoriteTracks],
            FavoriteIds=[.._tidalFavoriteIds],
            Playlists=_tidalLibrary.Select(m=>m with { Tracks=[..m.Tracks], Covers=m.Covers==null ? null : [..m.Covers] }).ToList(),
            HydratedIds=[.._tidalHydratedIds],
            CustomCoverIds=[.._tidalCustomCoverIds],
            ZeroReportedIds=[.._tidalZeroReportedIds],
            ReportedTotals=new Dictionary<string,int>(_tidalReportedTotals,StringComparer.OrdinalIgnoreCase)
        };
    }

    private void SaveTidalCacheSoon()
    {
        RefreshSidebar();
        if(_shutting || _isolated || _tidal is not { SignedIn: true })return;
        _tidalCacheDirty=true;
        _saveTidalCache.Stop();
        _saveTidalCache.Start();
    }

    private void PersistTidalCacheAsync()
    {
        _saveTidalCache.Stop();
        if(!_tidalCacheDirty || _isolated)return;
        _tidalCacheDirty=false;
        var snapshot=BuildTidalCacheSnapshot();
        if(snapshot==null)return;
        long gen;
        lock(_tidalPersistGate) gen=++_tidalCacheGeneration;
        var task=Task.Run(()=>
        {
            lock(_tidalPersistGate)
            {
                if(gen!=_tidalCacheGeneration)return;
                Store.SaveTidalCache(snapshot);
            }
        });
        Volatile.Write(ref _tidalPersistTask,task);
    }

    private void FlushTidalCacheNow()
    {
        _saveTidalCache.Stop();
        if(_isolated)return;
        if(!_tidalCacheDirty || _tidal is not { SignedIn: true })
        {
            var pending=Volatile.Read(ref _tidalPersistTask);
            if(pending is { IsCompleted: false })
            {
                try{pending.Wait(TimeSpan.FromSeconds(3));}
                catch(AggregateException){}
            }
            return;
        }
        _tidalCacheDirty=false;
        var snapshot=BuildTidalCacheSnapshot();
        lock(_tidalPersistGate)
        {
            _tidalCacheGeneration++;
            if(snapshot!=null)Store.SaveTidalCache(snapshot);
        }
        Volatile.Write(ref _tidalPersistTask,null);
    }

    private sealed record TidalRestore(TidalLibraryCache Cache,HashSet<long> FavoriteIds);

    private static TidalRestore? ReadTidalRestore(Workspace store,string libraryKey,CancellationToken token)
    {
        var cache=store.ReadTidalCache(libraryKey);
        token.ThrowIfCancellationRequested();
        if(cache==null || (cache.Playlists.Count==0 && cache.FavoriteTracks.Count==0 && cache.FavoriteIds.Count==0))
            return null;
        var ids=new HashSet<long>(cache.FavoriteIds);
        foreach(var t in cache.FavoriteTracks)
        {
            if(t is null)return null;
            ids.Add(t.Id);
        }
        foreach(var mix in cache.Playlists)
        {
            token.ThrowIfCancellationRequested();
            if(mix?.Tracks==null || mix.Tracks.Any(t=>t is null))return null;
        }
        return new(cache,ids);
    }

    private void ApplyTidalRestore(TidalRestore restore)
    {
        var cache=restore.Cache;
        _tidalLibrary=cache.Playlists;
        _tidalFavoriteTracks=cache.FavoriteTracks;
        _tidalFavoriteIds=restore.FavoriteIds;
        _tidalFavoritesHydrated=cache.FavoritesComplete && (_tidalFavoriteTracks.Count>0 || cache.FavoritesTotal==0);
        _tidalFavoritesTotal=_tidalFavoritesHydrated
            ? _tidalFavoriteTracks.Count
            : Math.Max(cache.FavoritesTotal,Math.Max(_tidalFavoriteTracks.Count,_tidalFavoriteIds.Count));
        _tidalFavoritesReportedTotal=cache.FavoritesReportedTotal;
        _tidalHydratedIds.Clear();
        foreach(var id in cache.HydratedIds)_tidalHydratedIds.Add(id);
        _tidalCustomCoverIds.Clear();
        foreach(var id in cache.CustomCoverIds)_tidalCustomCoverIds.Add(id);
        _tidalZeroReportedIds.Clear();
        foreach(var id in cache.ZeroReportedIds)_tidalZeroReportedIds.Add(id);
        _tidalReportedTotals.Clear();
        if(cache.ReportedTotals!=null)
            foreach(var kv in cache.ReportedTotals)
                if(kv.Value>0)_tidalReportedTotals[kv.Key]=kv.Value;
        _tidalLatestProviderTotals.Clear();
        _tidalLatestRevisions.Clear();
        if(cache.SavedUtc!=default)
        {
            _lastTidalSyncUtc=cache.SavedUtc;
            if(_tidalFavoritesHydrated)_lastTidalFullFavoritesSyncUtc=cache.SavedUtc;
        }
        if(_playbackOrigin is {} origin &&
            (origin.Kind==ListKind.Favorites && _tidalFavoritesHydrated ||
             origin.Kind==ListKind.Personal && _tidalHydratedIds.Contains(origin.Id)) &&
            LibraryVersion(origin) is {} complete)RefreshPlayingPlaylist(complete);

        foreach(var t in _tidalFavoriteTracks)Store.Tracks[t.Id]=t;
        foreach(var m in _tidalLibrary)
            foreach(var t in m.Tracks)Store.Tracks[t.Id]=t;
        bool historyChanged=ApplyCachedHistory();

        if(historyChanged && _page==Page.Home)ShowShelf();
        if(historyChanged && _page==Page.History)HistoryPage();
        if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
        else if(GameIntegrationEnabled && _page==Page.Stations)StationsPage();
        ReconcileLinkedStationsIfReady();
    }

    private bool ApplyCachedHistory()
    {
        Dictionary<long,Track> known=[];
        foreach(var item in Store.History)
            if(item.Id>0 && item.Cover.Length==0 && Store.Tracks.TryGetValue(item.Id,out var full) && full.Cover.Length>0)
                known[item.Id]=full;
        return ApplyEnrichedTracks(known);
    }

    // Visit each list once, even when thousands of history items need artwork.
    // A duplicate occurrence keeps its own date and position in the queue.
    private bool ApplyEnrichedTracks(Dictionary<long,Track> known)
    {
        if(known.Count==0)return false;
        bool UpdateList(List<Track> list)
        {
            bool changed=false;
            for(int i=0;i<list.Count;i++)
            {
                var item=list[i];
                if((item.Cover.Length==0 || item.Seconds==0) && known.TryGetValue(item.Id,out var full))
                {
                    list[i]=full with { AddedAt=item.AddedAt };
                    changed=true;
                }
            }
            return changed;
        }

        bool historyChanged=UpdateList(Store.History);
        bool save=UpdateList(Store.Prefs.Played);
        UpdateList(_queue);
        var covers=Store.Prefs.TrackCovers;
        foreach(var (id,full) in known)
        {
            if(full.Cover.Length==0 || covers.GetValueOrDefault(id)==full.Cover)continue;
            if(covers.Count>=600)covers.Remove(covers.Keys.First());
            covers[id]=full.Cover;
            save=true;
        }
        if(_current is {} current && (current.Cover.Length==0 || current.Seconds==0 || current.Album.Length==0) &&
            known.TryGetValue(current.Id,out var playing))
        {
            _current=playing with { AddedAt=current.AddedAt };
            NowPlaying(true);
        }
        if(save)SaveSoon();
        return historyChanged;
    }

    private async Task SmartSyncTidalAfterRestoreAsync(MixerApi tidal,int rev)
    {
        if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
        // 1) Lightweight delta check against TIDAL: only downloads what changed while app was closed.
        await SyncTidalExternalChangesAsync(triggeredByActivation:false,ignoreCooldown:true);
        if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;

        // 2) If any playlist or Favorites wasn't completely cached before the last shutdown, finish hydrating only the missing pieces.
        bool needsMore=!_tidalFavoritesHydrated || _tidalLibrary.Any(m=>!_tidalHydratedIds.Contains(m.Id));
        if(needsMore)
        {
            CancelTidalBackground();
            var bg=CancellationTokenSource.CreateLinkedTokenSource(Life);
            var ct=bg.Token;
            _tidalBgTask=bg;
            Run(()=>HydrateTidalLibraryBackgroundAsync(tidal,rev,forceRefresh:false,userTriggered:false,initialErrors:false,favCompleteFromPreview:false,bg,ct),true);
        }
        else
        {
            ReconcileLinkedStationsIfReady();
        }
    }

    private void UpdateLibraryView()
    {
        UpdateSearchHint();
        UpdateOrder();
    }

    private void RequestTidalAccess()=>RequestTidalAccess(null);
    private void RequestTidalAccess(Action? afterUpgrade)
    {
        if(!NeedsTidalAccess || _tidalConnecting || _signingIn)return;
        _pendingTidalWriteAction=afterUpgrade;
        EndDialog();
        if(_isolated)
        {
            Modal(Loc.T("SyncTidal"),V(Paragraph(Loc.T("ConfirmAccessInTheBrowserToSync"),14),
                ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,20)));
            return;
        }
        Run(UpgradeTidalAccess);
    }

    private async Task UpgradeTidalAccess()
    {
        if(_tidalConnecting || !NeedsTidalAccess || _tidal is not {} tidal || tidal.User is not {} user)return;
        var original=user.Id;
        _tidalConnecting=true;
        var handle=_dialogTask=CancellationTokenSource.CreateLinkedTokenSource(Life);
        var token=handle.Token;
        Modal(Loc.T("SyncTidal"),V(Paragraph(Loc.T("ConfirmAccessInTheBrowserToSave"),14),
            ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,20)),dismissOnBackdrop:false);
        bool pending=true;
        Action? resume=null;
        try
        {
            var status=await _personal.Query(false,token,true);
            while(status.State=="pending")
            {
                await Task.Delay(1300,token);
                status=await _personal.Query(false,token);
            }
            token.ThrowIfCancellationRequested();
            pending=false;
            EndDialog();
            if(!ReferenceEquals(tidal,_tidal) || tidal.User?.Id!=original)return;
            if(status.State!="connected" || !tidal.WriteEnabled)
            {
                _pendingTidalWriteAction=null;
                Notify(status.Message.Length>0?status.Message:Loc.T("WriteAccessNotGrantedYourTidalLibrary"));
                return;
            }
            resume=_pendingTidalWriteAction;
            _pendingTidalWriteAction=null;
            DisplayAccount();
            UpdateFavoriteIcon();
            if(_page==Page.Library)LibraryPage();
            else if(GameIntegrationEnabled && _page==Page.Stations)StationsPage();
            else if(_page==Page.Settings)SettingsPage();
            else if(_page==Page.Playlist && _activeList!=null)DrawList(_activeList);
            Notify(Loc.T("SyncingTidalLikesAndPlaylistsIsEnabled"));
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){_pendingTidalWriteAction=null;}
        catch(Exception ex)
        {
            _pendingTidalWriteAction=null;
            if(!_shutting){EndDialog();Notify(Friendly.Error(ex));}
        }
        finally
        {
            if(pending&&!_shutting)
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(Life);
                timeout.CancelAfter(5000);
                try{await tidal.Call("/personal/cancel-consent",timeout.Token,HttpMethod.Post);}
                catch(Exception ex) when(ex is HttpRequestException or HumanError or OperationCanceledException or System.Text.Json.JsonException){}
            }
            if(ReferenceEquals(_dialogTask,handle))EndDialog();
            _tidalConnecting=false;
        }
        resume?.Invoke();
    }

    private async Task ConnectTidalCompanion(bool interactive)
    {
        if(_shutting || _tidalConnecting || _spotifyConnecting || _signingIn || TidalLinked)return;
        if(TidalLinkBlock is {} reason)
        {
            if(interactive)Notify(reason);
            return;
        }
        int owner=_profileRevision;
        bool Current()=>!_shutting && owner==_profileRevision && (GoogleReady || Store.PrivateProfile) && !SpotifyLinked;
        _tidalConnecting=true;
        bool ownsGuard=true;
        var handle=CancellationTokenSource.CreateLinkedTokenSource(Life);
        var token=handle.Token;
        if(interactive)
        {
            _dialogTask=handle;
            Modal(Loc.T("LinkTidal"),V(Paragraph(Loc.T("ConnectingToTidalToReadAndSync"),14),
                ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,20)),dismissOnBackdrop:false);
        }
        MixerApi? local=null;
        bool pending=false;
        try
        {
            local=await _personal.Start(token);
            if(!Current())return;
            var result=await _personal.Query(interactive,token);
            token.ThrowIfCancellationRequested();
            if(!Current())return;
            if(result.State=="pending" && interactive)
            {
                pending=true;
                var panel=V(Paragraph(Loc.T("LinkTidalInBrowser"),14));
                if(result.Code.Length>0)Text(result.Code,30,"Signal",750).Spaced(0,21).Put(panel);
                ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,20).Put(panel);
                Modal(Loc.T("ConfirmOnTidal"),panel,keepTask:true,dismissOnBackdrop:false);
                while(result.State=="pending")
                {
                    await Task.Delay(1500,token);
                    if(!Current())return;
                    result=await _personal.Query(false,token);
                }
                pending=false;
            }
            token.ThrowIfCancellationRequested();
            if(!Current())return;
            if(result.State=="connected")
            {
                // Decode the library off the dispatcher. Publish the connected
                // account and its saved hearts together, before delta sync.
                var previousRevision=_tidalRevision;
                var libraryKey=local.User?.Id ?? "";
                var restore=_isolated || string.IsNullOrWhiteSpace(libraryKey) ? null :
                    await Task.Run(()=>ReadTidalRestore(Store,libraryKey,token),token);
                token.ThrowIfCancellationRequested();
                if(!Current() || previousRevision!=_tidalRevision || local.User?.Id!=libraryKey)return;
                _tidalService=null;
                _tidal=local;
                var rev=++_tidalRevision;
                Welcome.Content=null;
                if(interactive)EndDialog();
                if(restore!=null)ApplyTidalRestore(restore);
                ResetCatalogAvailability();
                DisplayAccount();
                RefreshFavoriteLabels();
                if(_page==Page.Settings)SettingsPage();
                else if(GameIntegrationEnabled && _page==Page.Stations)StationsPage();
                else if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
                bool restored=restore!=null;
                if(interactive)
                {
                    Notify(local.WriteEnabled
                        ? (restored ? Loc.T("LinkedLibraryCached") : Loc.T("LinkedLibraryLoading"))
                        : Loc.T("LinkedLibraryReadOnly"));
                }
                _tidalConnecting=false;
                ownsGuard=false;
                if(restored)
                    await SmartSyncTidalAfterRestoreAsync(local, rev);
                else
                    await RefreshTidalCompanion(rev, forceRefresh: true);
                return;
            }
            if(!interactive)return;
            EndDialog();
            if(result.State=="auth_required")
            {
                Notify(Loc.T("TidalNeedsGoogle"));
            }
            else if(result.State=="unconfigured")
            {
                _tidalService=Task.FromResult<bool?>(false);_tidalChecked=DateTimeOffset.UtcNow;
                Modal(Loc.T("LinkTidal"),V(Tidal(42).Spaced(0,0,0,15),
                    Paragraph(result.Message.Length>0?result.Message:Loc.T("TidalServerLinkRequired"),14),
                    ActionButton(Loc.T("Close"),EndDialog,null,"Text").Spaced(0,20)));
            }
            else LoginWarning(Loc.T("TidalConnection"),result.Message.Length>0?result.Message:Loc.T("TidalAuthorizationIncomplete"),()=>Run(()=>ConnectTidalCompanion(true)));
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(!interactive)return;
            if(token.IsCancellationRequested || !Current())return;
            EndDialog();
            LoginWarning(Loc.T("TidalConnection"),Friendly.Error(ex),()=>Run(()=>ConnectTidalCompanion(true)));
        }
        finally
        {
            if(pending&&local!=null&&!_shutting)
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(Life);
                timeout.CancelAfter(5000);
                try{await local.Call("/personal/cancel-consent",timeout.Token,HttpMethod.Post);}catch(Exception){}
            }
            if(local!=null && !ReferenceEquals(local,_tidal) && !ReferenceEquals(local,_api))_personal.Release(local);
            if(interactive && ReferenceEquals(_dialogTask,handle))EndDialog();
            else if(!interactive)handle.Dispose();
            if(ownsGuard)
            {
                _tidalConnecting=false;
                if(!_shutting && _page==Page.Settings)SettingsPage();
            }
            RefreshSidebar();
        }
    }

    private (List<Mix> Merged, List<string> PriorityIds, bool StructuralChanged) MergeTidalMixList(List<Mix> freshLists)
    {
        var existingById=_tidalLibrary.ToDictionary(m=>m.Id,StringComparer.OrdinalIgnoreCase);
        var merged=new List<Mix>(freshLists.Count);
        var priorityIds=new List<string>();
        bool structuralChanged=freshLists.Count!=_tidalLibrary.Count;

        for(int i=0;i<freshLists.Count;i++)
        {
            var fresh=freshLists[i];
            int freshReported=fresh.ProviderTotal>0 ? fresh.ProviderTotal : fresh.Total;
            if(freshReported>0)_tidalLatestProviderTotals[fresh.Id]=freshReported;
            else _tidalLatestProviderTotals.Remove(fresh.Id);
            if(fresh.Revision.Length>0)_tidalLatestRevisions[fresh.Id]=fresh.Revision;

            if(Format.AlbumSlug(fresh.Cover).Length>0)_tidalCustomCoverIds.Add(fresh.Id);
            bool wasZeroReported=_tidalZeroReportedIds.Contains(fresh.Id);
            if(freshReported==0)_tidalZeroReportedIds.Add(fresh.Id);
            else _tidalZeroReportedIds.Remove(fresh.Id);

            if(existingById.TryGetValue(fresh.Id,out var existing))
            {
                if(i>=_tidalLibrary.Count || !string.Equals(_tidalLibrary[i].Id,fresh.Id,StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(existing.Title,fresh.Title,StringComparison.Ordinal))
                    structuralChanged=true;

                bool hydrated=_tidalHydratedIds.Contains(fresh.Id);
                bool hasKnownReported=_tidalReportedTotals.TryGetValue(fresh.Id,out int knownReported) && knownReported>0;
                if(hydrated && !hasKnownReported && freshReported>0 && freshReported==existing.Tracks.Count &&
                    (fresh.Revision.Length==0 || string.Equals(fresh.Revision,existing.Revision,StringComparison.Ordinal)))
                {
                    knownReported=freshReported;
                    hasKnownReported=true;
                    _tidalReportedTotals[fresh.Id]=freshReported;
                }

                int baseline=hasKnownReported ? knownReported : existing.Total;
                bool revised=fresh.Revision.Length>0 && fresh.Revision!=existing.Revision;
                bool countChanged=freshReported>0
                    ? freshReported!=baseline
                    : (hasKnownReported || (existing.Total>0 && (revised || !wasZeroReported)));
                bool tracksNeedHydration=countChanged || revised;
                if(tracksNeedHydration)
                {
                    _tidalHydratedIds.Remove(fresh.Id);
                    priorityIds.Add(fresh.Id);
                    structuralChanged=true;
                }
                else if(fresh.Title!=existing.Title || fresh.Owned!=existing.Owned)
                {
                    structuralChanged=true;
                    if(fresh.Title!=existing.Title && hydrated)
                        _tidalPendingMirrorRenames[fresh.Id]=(existing.Title,fresh.Title);
                }

                bool hasCustom=_tidalCustomCoverIds.Contains(fresh.Id);
                string cover=hasCustom ? (fresh.Cover.Length>0 ? fresh.Cover : existing.Cover)
                    : (existing.Cover.Length>0 ? existing.Cover : fresh.Cover);
                string[]? covers=hasCustom ? null : (existing.Covers is { Length: > 0 } ? existing.Covers : fresh.Covers);
                int total=existing.Tracks.Count>0 && (hydrated || tracksNeedHydration)
                    ? existing.Total
                    : (fresh.Total>0 ? fresh.Total : Math.Max(existing.Total,existing.Tracks.Count));
                string revision=tracksNeedHydration && existing.Revision.Length>0 ? existing.Revision : fresh.Revision;
                long durationSec=fresh.DurationSeconds>0 ? fresh.DurationSeconds : existing.DurationSeconds;
                merged.Add(fresh with { Cover=cover, Covers=covers, Total=total, Tracks=existing.Tracks, Revision=revision, DurationSeconds=durationSec });
            }
            else
            {
                structuralChanged=true;
                _tidalHydratedIds.Remove(fresh.Id);
                priorityIds.Add(fresh.Id);
                merged.Add(fresh);
            }
        }

        // Remove stale hydrated IDs for playlists that were deleted on TIDAL.
        var alive=merged.Select(m=>m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _tidalHydratedIds.RemoveWhere(id=>!alive.Contains(id));
        _tidalCustomCoverIds.RemoveWhere(id=>!alive.Contains(id));
        _tidalZeroReportedIds.RemoveWhere(id=>!alive.Contains(id));
        foreach(var stale in _tidalReportedTotals.Keys.Where(id=>!alive.Contains(id)).ToList())
            _tidalReportedTotals.Remove(stale);
        foreach(var stale in _tidalLatestProviderTotals.Keys.Where(id=>!alive.Contains(id)).ToList())
            _tidalLatestProviderTotals.Remove(stale);
        foreach(var stale in _tidalLatestRevisions.Keys.Where(id=>!alive.Contains(id)).ToList())
            _tidalLatestRevisions.Remove(stale);
        foreach(var stale in _tidalPendingMirrorRenames.Keys.Where(id=>!alive.Contains(id)).ToList())
            _tidalPendingMirrorRenames.Remove(stale);

        return (merged, priorityIds, structuralChanged);
    }

    private void FlushTidalPendingMirrorRenames()
    {
        if(_tidalPendingMirrorRenames.Count==0)return;
        var pending=_tidalPendingMirrorRenames.ToList();
        _tidalPendingMirrorRenames.Clear();
        if(!GameIntegrationEnabled || _tidal is not {SignedIn:true,UsesV2:false})return;
        foreach(var (pid,(oldTitle,newTitle)) in pending)
        {
            if(FindAllMirroredMixerPlaylistIds(pid).Any(OnWheel) || (_library.Count==0 && HasStoredTidalBinding(pid)))
                Run(()=>SyncTidalRenameToMirrorAsync(pid,oldTitle,newTitle),true);
        }
    }

    private void OnTidalFavoritesRefreshed()
    {
        if(!GameIntegrationEnabled || _shutting || !_tidalFavoritesHydrated ||
           _tidalFavoriteWriteCount>0 || _tidal is not {SignedIn:true,UsesV2:false})return;
        if(FindAllMirroredMixerPlaylistIds("favorites").Any(OnWheel) || (_library.Count==0 && HasStoredTidalBinding("favorites")))
            Run(()=>AutoSyncMirroredStationAsync("favorites",Mix.FavoritesMirrorTitle,[.._tidalFavoriteTracks]),true);
    }

    private void OnTidalPlaylistOpened(Mix list)
    {
        if(!TidalLinked || _shutting || list.Kind!=ListKind.Personal || _tidal is not {SignedIn:true} tidal)return;
        var current=_tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,list.Id,StringComparison.OrdinalIgnoreCase)) ?? list;
        bool linkedToRadio=GameIntegrationEnabled && !tidal.UsesV2 &&
            (FindAllMirroredMixerPlaylistIds(current.Id).Any(OnWheel) || (_library.Count==0 && HasStoredTidalBinding(current.Id)));
        if(_isolated && !linkedToRadio)return;
        if(linkedToRadio && _tidalHydratedIds.Contains(current.Id))
        {
            var songs=TidalRadioSongs(current.Tracks);
            bool drifted=FindAllMirroredMixerPlaylistIds(current.Id).Any(sid=>OnWheel(sid) && !IsStationDataAligned(sid,songs));
            if(drifted || (_library.Count==0 && HasStoredTidalBinding(current.Id)))
                Run(()=>AutoSyncMirroredStationAsync(current.Id,current.Title,[..current.Tracks]),true);
        }
        if(_tidalSyncBusy || _tidalLoading || _playlistWrites.Contains((tidal,current.Id)))return;
        var now=DateTimeOffset.UtcNow;
        if(_lastTidalOpenCheckUtc.TryGetValue(current.Id,out var lastCheck) && (now-lastCheck).TotalSeconds<10.0)return;
        if(!_tidalOpenCheckInFlight.Add(current.Id))return;
        _lastTidalOpenCheckUtc[current.Id]=now;
        int rev=_tidalRevision;
        Run(async()=>
        {
            try
            {
                int probeBudget=current.Tracks.Count>20 && _tidalHydratedIds.Contains(current.Id) ? 20 : 100;
                var (freshMix,complete)=await tidal.ReadListWindow(current,probeBudget,Life,forceRefresh:true);
                if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                if(PlaylistChangedDuringRead(tidal,current))return;
                bool tracksChanged=complete
                    ? freshMix.Tracks.Count!=current.Tracks.Count || !freshMix.Tracks.Select(t=>t.Edition).SequenceEqual(current.Tracks.Select(t=>t.Edition))
                    : !freshMix.Tracks.Select(t=>t.Edition).SequenceEqual(current.Tracks.Take(freshMix.Tracks.Count).Select(t=>t.Edition));
                int freshReported=freshMix.ProviderTotal;
                bool totalChanged=!complete && !tidal.UsesV2 && freshReported>0 &&
                    (_tidalReportedTotals.TryGetValue(current.Id,out int knownReported) && knownReported>0
                        ? freshReported!=knownReported
                        : (_tidalHydratedIds.Contains(current.Id) && freshReported!=current.Tracks.Count));
                if(tracksChanged || totalChanged)
                {
                    if(complete)ApplyHydratedTidalPlaylist(freshMix,true);
                    else Run(()=>HydrateSinglePlaylistFullAsync(tidal,rev,current,true,Life),true);
                }
            }
            catch(OperationCanceledException){}
            catch(Exception ex){System.Diagnostics.Debug.WriteLine("ONDA TIDAL open probe: "+ex.GetType().Name);}
            finally
            {
                if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                    _tidalOpenCheckInFlight.Remove(current.Id);
            }
        },true);
    }

    private void ApplyHydratedTidalPlaylist(Mix hydrated,bool complete,bool updateOpenView=true,bool syncRadio=true)
    {
        int idx=_tidalLibrary.FindIndex(x=>string.Equals(x.Id,hydrated.Id,StringComparison.OrdinalIgnoreCase));
        var prev=idx>=0 ? _tidalLibrary[idx] : null;
        if(!complete && prev!=null && prev.Tracks.Count>0)
        {
            if(prev.Cover.Length==0 && hydrated.Cover.Length>0)
            {
                bool custom=_tidalCustomCoverIds.Contains(hydrated.Id);
                var prevCovers=custom ? null : ExtractCovers(prev.Tracks,hydrated.Cover);
                var refreshed=prev with { Cover=custom ? hydrated.Cover : (prevCovers?.FirstOrDefault() ?? hydrated.Cover), Covers=prevCovers };
                _tidalLibrary[idx]=refreshed;
                _refreshPlaylistRow?.Invoke(refreshed);
                SaveTidalCacheSoon();
            }
            return;
        }

        bool hasCustom=_tidalCustomCoverIds.Contains(hydrated.Id);
        var covers=hasCustom ? null : ExtractCovers(hydrated.Tracks,hydrated.Cover);
        string cover=hasCustom ? hydrated.Cover : (covers?.FirstOrDefault() ?? hydrated.Cover);
        int total=complete ? hydrated.Tracks.Count : Math.Max(hydrated.Total,hydrated.Tracks.Count);
        string revision=complete && _tidalLatestRevisions.TryGetValue(hydrated.Id,out var latestRev) && latestRev.Length>0
            ? latestRev
            : hydrated.Revision;
        long computedDuration=complete
            ? hydrated.Tracks.Where(IsTrackAvailable).Sum(t=>Math.Max(0L,t.Seconds))
            : (hydrated.DurationSeconds>0 ? hydrated.DurationSeconds : (prev?.DurationSeconds ?? 0));
        var updated=hydrated with { Cover=cover, Covers=covers, Total=total, Revision=revision, DurationSeconds=computedDuration };

        bool uiChanged=false;
        bool cacheChanged=false;
        if(idx>=0 && prev!=null)
        {
            uiChanged=prev.Total!=updated.Total || prev.Cover!=updated.Cover || prev.Tracks.Count!=updated.Tracks.Count
                || !prev.Tracks.Select(t=>t.DisplayKey).SequenceEqual(updated.Tracks.Select(t=>t.DisplayKey));
            cacheChanged=uiChanged || !string.Equals(prev.Revision,updated.Revision,StringComparison.Ordinal);
            _tidalLibrary[idx]=updated;
        }
        foreach(var t in updated.Tracks)Store.Tracks[t.Id]=t;
        if(complete)
        {
            _tidalHydratedIds.Add(updated.Id);
            if(hydrated.Tracks.Count>0 && hydrated.ProviderTotal>0)
                _tidalReportedTotals[updated.Id]=_tidalLatestProviderTotals[updated.Id]=hydrated.ProviderTotal;
            else if(_tidalLatestProviderTotals.TryGetValue(updated.Id,out var latestProv) && latestProv>0)
                _tidalReportedTotals[updated.Id]=latestProv;
            else if(updated.Tracks.Count>0 && !_tidalZeroReportedIds.Contains(updated.Id))
                _tidalReportedTotals[updated.Id]=updated.Tracks.Count;
            else
                _tidalReportedTotals.Remove(updated.Id);
            RefreshPlayingPlaylist(updated);
            if(GameIntegrationEnabled && syncRadio)Run(()=>AutoSyncMirroredStationAsync(updated.Id,updated.Title,[..updated.Tracks]),true);
        }
        if(cacheChanged || complete)SaveTidalCacheSoon();
        _refreshPlaylistRow?.Invoke(updated);
        if(uiChanged)RefreshSidebar();

        if(uiChanged && _page==Page.Library && !SearchBox.IsKeyboardFocused)
            LibraryPage();
        else if(uiChanged && GameIntegrationEnabled && _page==Page.Stations)
            StationsPage();
        if(updateOpenView && uiChanged && _page==Page.Playlist && _activeList is { Kind: ListKind.Personal } open
            && string.Equals(open.Id,updated.Id,StringComparison.OrdinalIgnoreCase) && _readingPlaylist==null)
        {
            _activeList=updated;
            DrawList(updated);
        }
    }

    private void RefreshOpenFavoritesViewIfNeeded()
    {
        if(_tidalFavoritesHydrated && _playbackOrigin?.Kind==ListKind.Favorites)
            RefreshPlayingPlaylist(CurrentTidalFavoritesMix());
        if(_page==Page.Library && !SearchBox.IsKeyboardFocused)
            LibraryPage();
        else if(GameIntegrationEnabled && _page==Page.Stations)
            StationsPage();
        else if(_page==Page.Playlist && _activeList is { Kind: ListKind.Favorites } && _readingPlaylist==null)
        {
            _activeList=CurrentTidalFavoritesMix();
            DrawList(_activeList);
        }
    }

    private async Task RefreshTidalCompanion(int? expectedRevision=null,bool forceRefresh=false,bool userTriggered=false)
    {
        if(_tidal is not { SignedIn: true } tidal)return;
        int rev=expectedRevision ?? _tidalRevision;
        long refreshSeq=++_tidalRefreshSeq;
        CancelTidalBackground();
        _tidalLoading=true;
        if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();

        bool expired=false;
        bool playlistsFailed=false;
        bool favoritesFailed=false;
        bool initialErrors=false;
        bool favCompleteFromPreview=false;

        try
        {
            // Step 1: Load TIDAL playlists (bypassing the account cache on refresh).
            try
            {
                long folderVer=CurrentRemoteFolderMutationVersion("tidal");
                var (lists,remoteFolders)=await tidal.LibraryWithFoldersAsync(Life,forceRefresh);
                if(_shutting || rev!=_tidalRevision || refreshSeq!=_tidalRefreshSeq || !ReferenceEquals(tidal,_tidal))return;
                var (merged,_,_)=MergeTidalMixList(lists);
                _tidalLibrary=merged;
                FlushTidalPendingMirrorRenames();
                ApplyRemotePlaylistFoldersWithFence("tidal",remoteFolders,folderVer);
                var nowUtc=DateTimeOffset.UtcNow;
                _lastTidalSyncUtc=nowUtc;
                _lastTidalFolderSyncUtc=nowUtc;
                SaveTidalCacheSoon();
                if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
                else if(GameIntegrationEnabled && _page==Page.Stations)StationsPage();
            }
            catch(HttpRequestException ex) when(ex.StatusCode==System.Net.HttpStatusCode.Unauthorized)
            {
                expired=true;
            }
            catch(OperationCanceledException) when(Life.IsCancellationRequested || _shutting)
            {
                return;
            }
            catch(Exception ex)
            {
                playlistsFailed=true;
                initialErrors=true;
                System.Diagnostics.Debug.WriteLine("ONDA TIDAL playlists: "+ex.GetType().Name);
            }

            if(expired)
            {
                if(rev==_tidalRevision && refreshSeq==_tidalRefreshSeq && ReferenceEquals(tidal,_tidal) && !_shutting)
                {
                    ResetTidalSessionState(clearDiskCache:true);
                    Welcome.Content=null;DisplayAccount();UpdateFavoriteIcon();
                    if(_page==Page.Library)LibraryPage();
                    else if(GameIntegrationEnabled && _page==Page.Stations)StationsPage();
                    Notify(Loc.T("TidalSessionExpired"));
                }
                return;
            }

            // Step 2: Preload page 1 of favorites so the count, artwork and first tracks are ready.
            try
            {
                int favVer=_tidalFavoriteMutationVersion;
                var (favMix,favComplete)=await tidal.ReadFavoritesPreview(Life,forceRefresh);
                if(_shutting || rev!=_tidalRevision || refreshSeq!=_tidalRefreshSeq || !ReferenceEquals(tidal,_tidal))return;
                if(_tidalFavoriteWriteCount==0 && favVer==_tidalFavoriteMutationVersion)
                {
                    if(favComplete)
                    {
                        _tidalFavoriteTracks=[..favMix.Tracks];
                        _tidalFavoriteIds=favMix.Tracks.Select(t=>t.Id).ToHashSet();
                        _tidalFavoritesTotal=favMix.Tracks.Count;
                        _tidalFavoritesReportedTotal=favMix.ProviderTotal>0 ? favMix.ProviderTotal : favMix.Tracks.Count;
                        _tidalFavoritesHydrated=true;
                        _lastTidalFullFavoritesSyncUtc=DateTimeOffset.UtcNow;
                        favCompleteFromPreview=true;
                    }
                    else if(!_tidalFavoritesHydrated || _tidalFavoriteTracks.Count==0)
                    {
                        if(_tidalFavoriteTracks.Count==0 || favMix.Tracks.Count>=_tidalFavoriteTracks.Count)
                            _tidalFavoriteTracks=[..favMix.Tracks];
                        _tidalFavoritesTotal=Math.Max(_tidalFavoritesTotal,Math.Max(favMix.Total,favMix.Tracks.Count));
                        foreach(var t in favMix.Tracks)_tidalFavoriteIds.Add(t.Id);
                    }
                    foreach(var t in favMix.Tracks)Store.Tracks[t.Id]=t;
                    UpdateFavoriteIcon();
                    SaveTidalCacheSoon();
                    if(favComplete)
                    {
                        RefreshOpenFavoritesViewIfNeeded();
                        if(GameIntegrationEnabled)Run(()=>AutoSyncMirroredStationAsync("favorites",Mix.FavoritesMirrorTitle,[.._tidalFavoriteTracks]),true);
                    }
                }
            }
            catch(HttpRequestException ex) when(ex.StatusCode==System.Net.HttpStatusCode.Unauthorized)
            {
                if(rev==_tidalRevision && refreshSeq==_tidalRefreshSeq && ReferenceEquals(tidal,_tidal) && !_shutting)
                {
                    ResetTidalSessionState(clearDiskCache:true);
                    Welcome.Content=null;DisplayAccount();UpdateFavoriteIcon();
                    if(_page==Page.Library)LibraryPage();
                    else if(GameIntegrationEnabled && _page==Page.Stations)StationsPage();
                    Notify(Loc.T("TidalSessionExpired"));
                }
                return;
            }
            catch(OperationCanceledException) when(Life.IsCancellationRequested || _shutting)
            {
                return;
            }
            catch(Exception ex)
            {
                favoritesFailed=true;
                initialErrors=true;
                System.Diagnostics.Debug.WriteLine("ONDA TIDAL favorites preview: "+ex.GetType().Name);
            }
        }
        finally
        {
            if(refreshSeq==_tidalRefreshSeq && rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
            {
                _tidalLoading=false;
                if(!_shutting)
                {
                    if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
                    else if(_page==Page.Settings)SettingsPage();
                }
            }
        }

        if(_shutting || rev!=_tidalRevision || refreshSeq!=_tidalRefreshSeq || !ReferenceEquals(tidal,_tidal))return;
        if(playlistsFailed && favoritesFailed)
        {
            if(userTriggered)Notify(Loc.T("CheckYourConnectionOrTryAgain"));
            return;
        }

        // Step 3: Load playlist counts, covers, favorites and full playlists in the background.
        CancelTidalBackground();
        var bg=CancellationTokenSource.CreateLinkedTokenSource(Life);
        var ct=bg.Token;
        _tidalBgTask=bg;
        Run(()=>HydrateTidalLibraryBackgroundAsync(tidal,rev,forceRefresh,userTriggered,initialErrors,favCompleteFromPreview,bg,ct),true);
    }

    private async Task HydrateTidalLibraryBackgroundAsync(MixerApi tidal,int rev,bool forceRefresh,bool userTriggered,bool initialErrors,bool favCompleteFromPreview,CancellationTokenSource bg,CancellationToken ct)
    {
        _tidalHydrating=true;
        bool hadErrors=initialErrors;
        try
        {
            var pass1Completed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using var hydrateGate=new SemaphoreSlim(2,2);

            // Pass 1: Fast pass — hydrate covers, true track counts, and full tracks for playlists missing metadata/covers FIRST.
            var pass1=_tidalLibrary
                .Where(m=>m.Total==0 || (m.Cover.Length==0 && (m.Covers==null || m.Covers.Length<4)) || (m.Total<=100 && m.Tracks.Count==0))
                .OrderBy(m=>(m.Total==0 || (m.Cover.Length==0 && (m.Covers==null || m.Covers.Length<4))) ? 0 : 1)
                .ThenBy(m=>m.Total==0 ? 0 : m.Total)
                .ToList();

            var pass1Tasks=pass1.Select(async mix=>
            {
                bool entered=false;
                try
                {
                    await hydrateGate.WaitAsync(ct);
                    entered=true;
                    if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                    if(!forceRefresh && _tidalHydratedIds.Contains(mix.Id))return;
                    if(await HydrateSinglePlaylistWindowAsync(tidal,rev,mix,100,forceRefresh,ct))
                        pass1Completed.Add(mix.Id);
                    await Task.Delay(30,ct);
                }
                finally{if(entered)hydrateGate.Release();}
            }).ToList();
            await Task.WhenAll(pass1Tasks);

            // Pass 2: Load all favorite tracks and IDs without requiring a click.
            if(!ct.IsCancellationRequested && !favCompleteFromPreview && (forceRefresh || !_tidalFavoritesHydrated))
            {
                if(!await HydrateTidalFavoritesFullAsync(tidal,rev,forceRefresh,ct))
                    hadErrors=true;
            }

            // Pass 3: Automatically finish loading remaining large playlists (>100 tracks) in background.
            var remaining=_tidalLibrary
                .Where(m=>!pass1Completed.Contains(m.Id) && (forceRefresh || !_tidalHydratedIds.Contains(m.Id)))
                .OrderBy(m=>GameIntegrationEnabled && FindAllMirroredMixerPlaylistIds(m.Id).Any(OnWheel) ? 0 : 1)
                .ToList();
            var pass3Tasks=remaining.Select(async mix=>
            {
                bool entered=false;
                try
                {
                    await hydrateGate.WaitAsync(ct);
                    entered=true;
                    if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                    if(!await HydrateSinglePlaylistFullAsync(tidal,rev,mix,forceRefresh,ct))
                        hadErrors=true;
                    await Task.Delay(30,ct);
                }
                finally{if(entered)hydrateGate.Release();}
            }).ToList();
            await Task.WhenAll(pass3Tasks);

            if(!ct.IsCancellationRequested && !_shutting && rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
            {
                ReconcileLinkedStationsIfReady();
                if(!hadErrors)_lastTidalSyncUtc=DateTimeOffset.UtcNow;
                if(userTriggered)
                    Notify(Loc.T(hadErrors ? "CheckYourConnectionOrTryAgain" : "TidalLibraryUpdated"));
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested || _shutting){}
        catch(Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA TIDAL hydrate: "+ex.GetType().Name);
            if(userTriggered && !ct.IsCancellationRequested && !_shutting && rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                Notify(Loc.T("CheckYourConnectionOrTryAgain"));
        }
        finally
        {
            if(ReferenceEquals(_tidalBgTask,bg))
            {
                _tidalBgTask=null;
                if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                {
                    _tidalHydrating=false;
                    if(!_shutting && _page==Page.Library && !SearchBox.IsKeyboardFocused)
                        LibraryPage();
                }
            }
            bg.Dispose();
        }
    }

    private async Task<bool> HydrateSinglePlaylistWindowAsync(MixerApi tidal,int rev,Mix mix,int maxTracks,bool forceRefresh,CancellationToken ct)
    {
        if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return false;
        if(!_tidalPlaylistHydrateInFlight.Add(mix.Id))return _tidalHydratedIds.Contains(mix.Id);
        try
        {
            for(int attempt=0;attempt<2;attempt++)
            {
                if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return false;
                try
                {
                    var (hydrated,complete)=await tidal.ReadListWindow(mix,maxTracks,ct,forceRefresh);
                    if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return false;
                    if(PlaylistChangedDuringRead(tidal,mix))return _tidalHydratedIds.Contains(mix.Id);
                    ApplyHydratedTidalPlaylist(hydrated,complete);
                    return complete;
                }
                catch(PageBackoff pause)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(pause.Seconds,2,30)),ct);
                }
                catch(OperationCanceledException){return false;}
                catch(Exception){return false;}
            }
            return false;
        }
        finally
        {
            if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                _tidalPlaylistHydrateInFlight.Remove(mix.Id);
        }
    }

    private async Task<bool> HydrateSinglePlaylistFullAsync(MixerApi tidal,int rev,Mix mix,bool forceRefresh,CancellationToken ct)
    {
        if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return false;
        if(!_tidalPlaylistHydrateInFlight.Add(mix.Id))return _tidalHydratedIds.Contains(mix.Id);
        try
        {
            var (full,complete)=await tidal.ReadListWindow(mix,50000,ct,forceRefresh:forceRefresh);
            if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return false;
            if(PlaylistChangedDuringRead(tidal,mix))return true;
            ApplyHydratedTidalPlaylist(full,complete);
            return complete;
        }
        catch(OperationCanceledException){return false;}
        catch(Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA TIDAL full playlist hydrate: "+ex.GetType().Name);
            return false;
        }
        finally
        {
            if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                _tidalPlaylistHydrateInFlight.Remove(mix.Id);
        }
    }

    private async Task<bool> HydrateTidalFavoritesFullAsync(MixerApi tidal,int rev,bool forceRefresh,CancellationToken ct)
    {
        if(_tidalFavoritesRefreshing)return true;
        if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return false;
        _tidalFavoritesRefreshing=true;
        bool silentRefresh=_tidalFavoritesHydrated && _tidalFavoriteTracks.Count>0;
        bool fullFinished=false;
        int favVer=_tidalFavoriteMutationVersion;
        var accumulated=new List<Track>();
        long lastUiTick=Environment.TickCount64;
        var favStub=new Mix("favorites",Mix.FavoritesMirrorTitle,"",_tidalFavoritesTotal,[],ListKind.Favorites);
        try
        {
            var full=await tidal.FullList(favStub,ct,pageReady:silentRefresh ? null : (incoming,total)=>
            {
                if(fullFinished || ct.IsCancellationRequested || _shutting)return;
                Dispatcher.InvokeAsync(()=>
                {
                    if(fullFinished || ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                    if(_tidalFavoriteWriteCount>0 || favVer!=_tidalFavoriteMutationVersion)return;
                    accumulated.AddRange(incoming);
                    foreach(var t in incoming)
                    {
                        _tidalFavoriteIds.Add(t.Id);
                        Store.Tracks[t.Id]=t;
                    }
                    if(accumulated.Count>_tidalFavoriteTracks.Count)
                        _tidalFavoriteTracks=[..accumulated];
                    _tidalFavoritesTotal=Math.Max(_tidalFavoritesTotal,Math.Max(total,accumulated.Count));
                    UpdateFavoriteIcon();
                    long now=Environment.TickCount64;
                    if(now-lastUiTick>=900)
                    {
                        lastUiTick=now;
                        if(!_tidalCacheDirty)SaveTidalCacheSoon();
                        RefreshOpenFavoritesViewIfNeeded();
                    }
                },System.Windows.Threading.DispatcherPriority.Background);
            },forceRefresh:forceRefresh);
            fullFinished=true;
            if(ct.IsCancellationRequested || _shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return false;
            if(_tidalFavoriteWriteCount>0 || favVer!=_tidalFavoriteMutationVersion)return true;
            int prevReported=_tidalFavoritesReportedTotal;
            bool changed=!_tidalFavoritesHydrated || _tidalFavoritesTotal!=full.Tracks.Count ||
                !_tidalFavoriteTracks.Select(t=>t.DisplayKey).SequenceEqual(full.Tracks.Select(t=>t.DisplayKey));
            _tidalFavoriteTracks=[..full.Tracks];
            _tidalFavoriteIds=full.Tracks.Select(t=>t.Id).ToHashSet();
            _tidalFavoritesTotal=full.Tracks.Count;
            _tidalFavoritesReportedTotal=full.ProviderTotal>0 ? full.ProviderTotal : full.Tracks.Count;
            _tidalFavoritesHydrated=true;
            _lastTidalFullFavoritesSyncUtc=DateTimeOffset.UtcNow;
            foreach(var t in full.Tracks)Store.Tracks[t.Id]=t;
            UpdateFavoriteIcon();
            if(changed || prevReported!=_tidalFavoritesReportedTotal)SaveTidalCacheSoon();
            if(changed)RefreshOpenFavoritesViewIfNeeded();
            if(GameIntegrationEnabled)Run(()=>AutoSyncMirroredStationAsync("favorites",Mix.FavoritesMirrorTitle,[.._tidalFavoriteTracks]),true);
            return true;
        }
        catch(OperationCanceledException){return false;}
        catch(Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA TIDAL favorites hydrate: "+ex.GetType().Name);
            return false;
        }
        finally
        {
            fullFinished=true;
            if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                _tidalFavoritesRefreshing=false;
        }
    }

    // Ultra-lightweight folder-only live sync (~100ms, zero playlist list refetch):
    // detects folders created/renamed/edited on TIDAL Desktop within ~2-3s side-by-side
    // and <0.6s when returning focus to ONDA.
    private async Task SyncTidalFoldersFastAsync(bool triggeredByActivation)
    {
        if(!TidalLinked || _shutting || _tidalConnecting || _tidalLoading || _tidalSyncBusy || _tidalFolderSyncBusy)return;
        if(_tidal is not { SignedIn: true, Personal: true, UsesV2: false } tidal)return;
        if(IsRemoteFolderSyncGuarded("tidal"))
        {
            ScheduleDeferredRemoteFolderResync("tidal");
            return;
        }

        var now=DateTimeOffset.UtcNow;
        bool visible=WindowState!=WindowState.Minimized;
        double minInterval=tidal.TidalFoldersSupported
            ? (triggeredByActivation ? 0.5 : (visible ? 2.5 : 20.0))
            : 15.0;
        if((now-_lastTidalFolderSyncUtc).TotalSeconds<minInterval)return;

        int rev=_tidalRevision;
        _tidalFolderSyncBusy=true;
        _lastTidalFolderSyncUtc=now;
        try
        {
            long folderVer=CurrentRemoteFolderMutationVersion("tidal");
            var folders=await tidal.ReadTidalFoldersAsync(Life,forceRefresh:true);
            if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal) || folders==null)return;
            bool changed=ApplyRemotePlaylistFoldersWithFence("tidal",folders,folderVer);
            if(changed && _page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
            if(HasUnknownRemoteFolderPlaylists("tidal",folders))
                Run(()=>SyncTidalExternalChangesAsync(false,ignoreCooldown:true),true);
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA TIDAL fast folder sync: "+ex.GetType().Name);
        }
        finally
        {
            if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                _tidalFolderSyncBusy=false;
        }
    }

    // Automatic live sync: detects playlists or likes added/edited directly on TIDAL app/web
    // whenever the user returns to ONDA or on a gentle periodic interval.
    private async Task SyncTidalExternalChangesAsync(bool triggeredByActivation,bool ignoreCooldown=false)
    {
        if(!TidalLinked || _shutting || _tidalConnecting || _tidalLoading || _tidalSyncBusy)return;
        if(_tidal is not { SignedIn: true } tidal)return;
        var now=DateTimeOffset.UtcNow;
        bool visible=WindowState!=WindowState.Minimized;
        double elapsed=(now-_lastTidalSyncUtc).TotalSeconds;
        double minInterval=triggeredByActivation ? 0.8 : (visible ? 8.0 : 25.0);
        if(!ignoreCooldown && elapsed<minInterval)return;

        double deepElapsed=(now-_lastTidalDeepSyncUtc).TotalSeconds;
        double deepInterval=triggeredByActivation ? 5.0 : (visible ? 25.0 : 55.0);
        bool runDeepProbe=ignoreCooldown || deepElapsed>=deepInterval;

        int rev=_tidalRevision;
        _tidalSyncBusy=true;
        _lastTidalSyncUtc=now;
        _lastTidalFolderSyncUtc=now;
        if(runDeepProbe)_lastTidalDeepSyncUtc=now;
        try
        {
            // 1) Check fresh playlist list directly from TIDAL (bypasses helper cache).
            long folderVer=CurrentRemoteFolderMutationVersion("tidal");
            var (freshLists,remoteFolders)=await tidal.LibraryWithFoldersAsync(Life,forceRefresh:true);
            if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
            var (merged,priorityIds,structuralChanged)=MergeTidalMixList(freshLists);
            _tidalLibrary=merged;
            FlushTidalPendingMirrorRenames();
            bool foldersChanged=ApplyRemotePlaylistFoldersWithFence("tidal",remoteFolders,folderVer);
            if(structuralChanged || foldersChanged)
            {
                SaveTidalCacheSoon();
                if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
            }

            // Immediately hydrate any brand-new or count-changed playlist (linked Radio stations first).
            var orderedPriorityIds=priorityIds
                .OrderBy(pid=>GameIntegrationEnabled && FindAllMirroredMixerPlaylistIds(pid).Any(OnWheel) ? 0 : 1)
                .ToList();
            foreach(var pid in orderedPriorityIds)
            {
                if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                var target=_tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,pid,StringComparison.OrdinalIgnoreCase));
                if(target==null)continue;
                if(target.Tracks.Count>100)
                {
                    Run(()=>HydrateSinglePlaylistFullAsync(tidal,rev,target,true,Life),true);
                    await Task.Delay(120,Life);
                    continue;
                }
                bool done=await HydrateSinglePlaylistWindowAsync(tidal,rev,target,100,true,Life);
                if(!done && !_shutting && rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                {
                    var latest=_tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,pid,StringComparison.OrdinalIgnoreCase));
                    if(latest!=null)Run(()=>HydrateSinglePlaylistFullAsync(tidal,rev,latest,true,Life),true);
                }
                await Task.Delay(120,Life);
            }

            // 2) Check the first favorites page for changes in the TIDAL app.
            if(runDeepProbe && !_tidalFavoritesRefreshing && _tidalFavoriteWriteCount==0)
            {
                int favVer=_tidalFavoriteMutationVersion;
                var favProbe=new Mix("favorites",Mix.FavoritesMirrorTitle,"",0,[],ListKind.Favorites);
                var (topFav,favComplete)=await tidal.ReadListWindow(favProbe,20,Life,forceRefresh:true);
                if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                if(_tidalFavoriteWriteCount==0 && favVer==_tidalFavoriteMutationVersion)
                {
                    int topReported=topFav.ProviderTotal;
                    bool topMismatch=favComplete
                        ? topFav.Tracks.Count!=_tidalFavoriteTracks.Count || !topFav.Tracks.Select(t=>t.Edition).SequenceEqual(_tidalFavoriteTracks.Select(t=>t.Edition))
                        : topFav.Tracks.Count>0 && !topFav.Tracks.Select(t=>t.Edition).SequenceEqual(_tidalFavoriteTracks.Take(topFav.Tracks.Count).Select(t=>t.Edition));
                    if(_tidalFavoritesHydrated && _tidalFavoritesReportedTotal==0 && topReported>0 && !topMismatch)
                        _tidalFavoritesReportedTotal=topReported;
                    bool reportedChanged=!tidal.UsesV2 && topReported>0 && _tidalFavoritesReportedTotal>0 && topReported!=_tidalFavoritesReportedTotal;
                    bool favChanged=topMismatch || reportedChanged || (favComplete && !_tidalFavoritesHydrated);
                    if(favComplete)
                        _lastTidalFullFavoritesSyncUtc=DateTimeOffset.UtcNow;
                    if(favChanged)
                    {
                        if(favComplete)
                        {
                            _tidalFavoriteTracks=[..topFav.Tracks];
                            _tidalFavoriteIds=topFav.Tracks.Select(t=>t.Id).ToHashSet();
                            _tidalFavoritesTotal=topFav.Tracks.Count;
                            _tidalFavoritesReportedTotal=topReported>0 ? topReported : topFav.Tracks.Count;
                            _tidalFavoritesHydrated=true;
                            foreach(var t in topFav.Tracks)Store.Tracks[t.Id]=t;
                            UpdateFavoriteIcon();
                            SaveTidalCacheSoon();
                            RefreshOpenFavoritesViewIfNeeded();
                            if(GameIntegrationEnabled)Run(()=>AutoSyncMirroredStationAsync("favorites",Mix.FavoritesMirrorTitle,[.._tidalFavoriteTracks]),true);
                        }
                        else if(_tidalFavoritesHydrated && _tidalFavoriteTracks.Count>0)
                        {
                            Run(()=>HydrateTidalFavoritesFullAsync(tidal,rev,true,Life),true);
                        }
                        else
                        {
                            var rest=_tidalFavoriteTracks.Where(t=>topFav.Tracks.All(x=>x.Id!=t.Id)).ToList();
                            _tidalFavoriteTracks=[..topFav.Tracks,..rest];
                            foreach(var t in topFav.Tracks)
                            {
                                _tidalFavoriteIds.Add(t.Id);
                                Store.Tracks[t.Id]=t;
                            }
                            _tidalFavoritesTotal=Math.Max(_tidalFavoritesTotal,_tidalFavoriteTracks.Count);
                            UpdateFavoriteIcon();
                            SaveTidalCacheSoon();
                            RefreshOpenFavoritesViewIfNeeded();
                            Run(()=>HydrateTidalFavoritesFullAsync(tidal,rev,true,Life),true);
                        }
                    }
                    else if(!favComplete && !_tidalHydrating &&
                        (_lastTidalFullFavoritesSyncUtc==DateTimeOffset.MinValue ||
                         (DateTimeOffset.UtcNow-_lastTidalFullFavoritesSyncUtc)>=TidalFullFavoritesReconcileInterval))
                    {
                        Run(()=>HydrateTidalFavoritesFullAsync(tidal,rev,true,Life),true);
                    }
                }
            }

            // 3) Probe either the currently open TIDAL playlist OR 1 round-robin playlist (1 page = 20 tracks to keep API light).
            Mix? probeTarget=null;
            if(!runDeepProbe)probeTarget=null;
            else if(_page==Page.Playlist && _activeList is { Kind: ListKind.Personal } openMix && _readingPlaylist==null)
                probeTarget=_tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,openMix.Id,StringComparison.OrdinalIgnoreCase));
            else if(!_tidalHydrating && _tidalLibrary.Count>0 && priorityIds.Count==0)
            {
                var candidates=_tidalLibrary.Where(m=>
                    _tidalZeroReportedIds.Contains(m.Id) ||
                    m.Total<=200 ||
                    (GameIntegrationEnabled && FindAllMirroredMixerPlaylistIds(m.Id).Any(OnWheel))).ToList();
                if(candidates.Count>0)
                {
                    probeTarget=candidates[_tidalRoundRobinIndex % candidates.Count];
                    _tidalRoundRobinIndex=(_tidalRoundRobinIndex+1) % Math.Max(1,candidates.Count);
                }
            }
            if(probeTarget!=null && !priorityIds.Contains(probeTarget.Id,StringComparer.OrdinalIgnoreCase))
            {
                int probeBudget=probeTarget.Tracks.Count>20 && _tidalHydratedIds.Contains(probeTarget.Id) ? 20 : 100;
                var (freshMix,complete)=await tidal.ReadListWindow(probeTarget,probeBudget,Life,forceRefresh:true);
                if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                if(PlaylistChangedDuringRead(tidal,probeTarget))return;
                bool tracksChanged=complete
                    ? freshMix.Tracks.Count!=probeTarget.Tracks.Count || !freshMix.Tracks.Select(t=>t.Edition).SequenceEqual(probeTarget.Tracks.Select(t=>t.Edition))
                    : !freshMix.Tracks.Select(t=>t.Edition).SequenceEqual(probeTarget.Tracks.Take(freshMix.Tracks.Count).Select(t=>t.Edition));
                int freshReported=freshMix.ProviderTotal;
                bool totalChanged=!complete && !tidal.UsesV2 && freshReported>0 &&
                    (_tidalReportedTotals.TryGetValue(probeTarget.Id,out int knownReported) && knownReported>0
                        ? freshReported!=knownReported
                        : (_tidalHydratedIds.Contains(probeTarget.Id) && freshReported!=probeTarget.Tracks.Count));
                if(tracksChanged || totalChanged)
                {
                    if(complete)ApplyHydratedTidalPlaylist(freshMix,true);
                    else Run(()=>HydrateSinglePlaylistFullAsync(tidal,rev,probeTarget,true,Life),true);
                }
                else if(GameIntegrationEnabled && !tidal.UsesV2 && _tidalHydratedIds.Contains(probeTarget.Id) &&
                    FindAllMirroredMixerPlaylistIds(probeTarget.Id).Any(sid=>OnWheel(sid) && !IsStationDataAligned(sid,TidalRadioSongs(probeTarget.Tracks))))
                {
                    Run(()=>AutoSyncMirroredStationAsync(probeTarget.Id,probeTarget.Title,[..probeTarget.Tracks]),true);
                }
            }
            ReconcileLinkedStationsIfReady();
        }
        catch(HttpRequestException ex) when(ex.StatusCode==System.Net.HttpStatusCode.Unauthorized)
        {
            if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal) && !_shutting)
            {
                ResetTidalSessionState(clearDiskCache:true);
                Welcome.Content=null;DisplayAccount();UpdateFavoriteIcon();
                if(_page==Page.Library)LibraryPage();
                else if(GameIntegrationEnabled && _page==Page.Stations)StationsPage();
                Notify(Loc.T("TidalSessionExpired"));
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA TIDAL live sync: "+ex.GetType().Name);
        }
        finally
        {
            if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                _tidalSyncBusy=false;
        }
    }

    private async Task DisconnectTidalForUpgradeAsync()
    {
        if(_tidalConnecting)return;
        _tidalConnecting=true;
        try
        {
            ++_tidalRevision;
            CancelTidalBackground();
            if(_tidal is {} tidal)
            {
                try
                {
                    using var expiry=CancellationTokenSource.CreateLinkedTokenSource(Life);
                    expiry.CancelAfter(TimeSpan.FromSeconds(5));
                    await tidal.Logout(expiry.Token);
                }
                catch(Exception){}
            }
            ResetTidalSessionState(clearDiskCache:false);
            DisplayAccount();
        }
        finally{_tidalConnecting=false;}
    }

    private void DisconnectTidalCompanion()=>Run(async()=>{
        if(_tidalConnecting)return;
        _tidalConnecting=true;
        try
        {
            ++_tidalRevision;
            CancelTidalBackground();
            if(_tidal is {} tidal)
            {
                try
                {
                    using var expiry=CancellationTokenSource.CreateLinkedTokenSource(Life);
                    expiry.CancelAfter(TimeSpan.FromSeconds(5));
                    await tidal.Logout(expiry.Token);
                }
                catch(Exception){}
            }
            ResetTidalSessionState(clearDiskCache:true);
        }
        finally{_tidalConnecting=false;}
        Welcome.Content=null;
        DisplayAccount();
        if(_page==Page.Playlist && _activeList?.Kind is ListKind.Personal or ListKind.Favorites)Navigate(Page.Library);
        else if(_page==Page.Library)LibraryPage();
        else if(GameIntegrationEnabled && _page==Page.Stations)StationsPage();
        else if(_page==Page.Settings)SettingsPage();
        Notify(Loc.T("TidalUnlinked"));
    });
}
