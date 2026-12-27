using System.Security.Cryptography;
using System.Text;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // A public rm_ ID already follows its owner on the server. Only a TIDAL
    // source needs an explicit association with an owned ONDA list.
    private readonly SemaphoreSlim _mirrorWriter=new(1,1);
    private readonly Dictionary<string,DateTimeOffset> _stationChecks=[];
    private readonly HashSet<string> _stationRepairs=[];
    private readonly Dictionary<string,string> _publicRevisions=[];
    private readonly Dictionary<string,string> _lastMirroredStationHash=new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingTidalMirrorAfterLibrary=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingSpotifyMirrorAfterLibrary=new(StringComparer.Ordinal);
    private readonly HashSet<(int ProfileRev,int TidalRev,string StationId)> _startupReconciledTidalStations=[];
    private readonly HashSet<(int ProfileRev,int SpotifyRev,string StationId)> _startupReconciledSpotifyStations=[];
    private long _tidalMirrorSyncCounter;
    private readonly Dictionary<string,long> _tidalMirrorSyncSeq=new(StringComparer.OrdinalIgnoreCase);
    private bool _checkingStations;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Origin,string UserId),string> _accountKeyCache=new();
    private static string AccountKey(MixerApi? provider)
    {
        if(provider is not {SignedIn:true,User.Id.Length:>0})return "";
        var key=(Origin:provider.Origin,UserId:provider.User.Id);
        if(_accountKeyCache.TryGetValue(key,out var cached))return cached;
        string hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.Origin+"\n"+key.UserId)));
        if(_accountKeyCache.Count>64)_accountKeyCache.Clear();
        _accountKeyCache[key]=hash;
        return hash;
    }
    private bool OwnRadioList(string id)=>_api.SignedIn && !_api.Personal && Format.MixerId(id) &&
        _library.Any(m=>m.Kind==ListKind.Mixer && m.Id==id);
    private bool OnWheel(string id)=>GameIntegrationEnabled && (Store.Stations.Any(s=>s.Id==id) || Store.IsStationDisabled(id));
    private bool IsRadioCopy(string id)=>Store.Prefs.StationSources.ContainsKey(id) || Store.Prefs.SpotifySources.ContainsKey(id) || Store.Prefs.TidalMirrors.ContainsValue(id) || Store.Prefs.SpotifyMirrors.ContainsValue(id);
    private StationSource? SourceOf(string stationId)
    {
        if(!OwnRadioList(stationId))return null;
        string apiKey=AccountKey(_api);
        if(Store.Prefs.StationSources.TryGetValue(stationId,out var source))
            return source!=null && source.Profile==apiKey &&
                (source.IsPublic || TidalLinked && source.TidalProfile==AccountKey(_tidal)) ? source : null;
        // The previous format stored explicit TIDAL IDs without profile keys.
        // Never guess the source from a title, and never bind a legacy "favorites"
        // entry to a second account when another scoped favorites station already exists.
        if(!TidalLinked)return null;
        var legacy=Store.Prefs.TidalMirrors.FirstOrDefault(e=>e.Value==stationId).Key;
        if(legacy==null)return null;
        if(string.Equals(legacy,"favorites",StringComparison.OrdinalIgnoreCase))
        {
            bool hasAnyScopedFav=Store.Prefs.StationSources.Values.Any(s=>s is {IsPublic:false} &&
                string.Equals(s.PlaylistId,"favorites",StringComparison.OrdinalIgnoreCase) && s.Profile==apiKey);
            if(hasAnyScopedFav)return null;
            return new(legacy,apiKey,AccountKey(_tidal),false);
        }
        return _tidalLibrary.Any(m=>string.Equals(m.Id,legacy,StringComparison.OrdinalIgnoreCase))
            ? new(legacy,apiKey,AccountKey(_tidal),false) : null;
    }

    private string? FindMirroredMixerPlaylistId(string tidalId)
    {
        var scoped=Store.Prefs.StationSources
            .Where(pair=>pair.Value is {IsPublic:false} entry &&
                string.Equals(entry.PlaylistId,tidalId,StringComparison.OrdinalIgnoreCase) &&
                SourceOf(pair.Key)==entry)
            .OrderByDescending(pair=>OnWheel(pair.Key))
            .ThenByDescending(pair=>Store.Stations.Any(s=>s.Id==pair.Key))
            .Select(pair=>pair.Key)
            .FirstOrDefault();
        if(scoped!=null)return scoped;
        var legacyPair=Store.Prefs.TidalMirrors
            .FirstOrDefault(pair=>string.Equals(pair.Key,tidalId,StringComparison.OrdinalIgnoreCase));
        if(string.IsNullOrEmpty(legacyPair.Value))return null;
        string id=legacyPair.Value;
        if(Store.Prefs.StationSources.ContainsKey(id))return null;
        return SourceOf(id) is {IsPublic:false} source &&
            string.Equals(source.PlaylistId,tidalId,StringComparison.OrdinalIgnoreCase) ? id : null;
    }

    private List<string> FindAllMirroredMixerPlaylistIds(string tidalId)
    {
        var found=new List<string>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var pair in Store.Prefs.StationSources
            .Where(pair=>pair.Value is {IsPublic:false} entry &&
                string.Equals(entry.PlaylistId,tidalId,StringComparison.OrdinalIgnoreCase) &&
                SourceOf(pair.Key)==entry && OnWheel(pair.Key))
            .OrderByDescending(pair=>Store.Stations.Any(s=>s.Id==pair.Key)))
        {
            if(seen.Add(pair.Key))found.Add(pair.Key);
        }
        foreach(var pair in Store.Prefs.TidalMirrors
            .Where(pair=>string.Equals(pair.Key,tidalId,StringComparison.OrdinalIgnoreCase) &&
                !Store.Prefs.StationSources.ContainsKey(pair.Value) && OnWheel(pair.Value)))
        {
            if(SourceOf(pair.Value) is {IsPublic:false} src &&
               string.Equals(src.PlaylistId,tidalId,StringComparison.OrdinalIgnoreCase) &&
               seen.Add(pair.Value))
                found.Add(pair.Value);
        }
        return found;
    }

    private bool HasStoredTidalBinding(string tidalId)
    {
        if(!GameIntegrationEnabled || string.IsNullOrEmpty(tidalId) || !TidalLinked || _tidal is not {UsesV2:false})return false;
        string apiKey=AccountKey(_api);
        string tidalKey=AccountKey(_tidal);
        if(apiKey.Length==0 || tidalKey.Length==0)return false;
        foreach(var (sid,src) in Store.Prefs.StationSources)
            if(src is {IsPublic:false} && src.Profile==apiKey && src.TidalProfile==tidalKey &&
               string.Equals(src.PlaylistId,tidalId,StringComparison.OrdinalIgnoreCase) && OnWheel(sid))
                return true;
        foreach(var (legacyId,sid) in Store.Prefs.TidalMirrors)
            if(string.Equals(legacyId,tidalId,StringComparison.OrdinalIgnoreCase) &&
               !Store.Prefs.StationSources.ContainsKey(sid) && OnWheel(sid))
                return true;
        return false;
    }

    private bool IsStationDataAligned(string stationId,IReadOnlyList<Track> expectedSongs)
    {
        if(!_stationData.TryGetValue(stationId,out var cached))return false;
        if(cached.Tracks.Count!=cached.Total || cached.Total!=expectedSongs.Count)return false;
        for(int i=0;i<expectedSongs.Count;i++)
            if(cached.Tracks[i].Id!=expectedSongs[i].Id)return false;
        return true;
    }

    private void OnLibraryLoaded() => ReconcileLinkedStationsIfReady();

    private void ReconcileLinkedStationsIfReady()
    {
        if(!GameIntegrationEnabled || _shutting || !_api.SignedIn || _api.Personal || _api.UsesV2 ||
           WaitingForLibrary || LibraryReadFailed || _library.Count==0 ||
           (_isolated && !_api.InjectedTransport))return;

        if(TidalLinked && _tidal is {SignedIn:true,UsesV2:false})
            ReconcileTidalLinkedStations();
        if(SpotifyLinked && _api.CanSearchCatalog && SpotifyAccountKey().Length>0)
            ReconcileSpotifyLinkedStations();
    }

    private void ReconcileTidalLinkedStations()
    {
        if(_pendingTidalMirrorAfterLibrary.Count>0)
        {
            foreach(var pendingId in _pendingTidalMirrorAfterLibrary.ToList())
            {
                if(string.Equals(pendingId,"favorites",StringComparison.OrdinalIgnoreCase))
                {
                    if(!_tidalFavoritesHydrated || _tidalFavoriteWriteCount>0)continue;
                    _pendingTidalMirrorAfterLibrary.Remove(pendingId);
                    Run(()=>AutoSyncMirroredStationAsync("favorites",Mix.FavoritesMirrorTitle,[.._tidalFavoriteTracks]),true);
                }
                else if(_tidalHydratedIds.Contains(pendingId) &&
                        _tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,pendingId,StringComparison.OrdinalIgnoreCase)) is {} pl)
                {
                    if(_tidal!=null && _playlistWrites.Contains((_tidal,pl.Id)))continue;
                    _pendingTidalMirrorAfterLibrary.Remove(pendingId);
                    Run(()=>AutoSyncMirroredStationAsync(pl.Id,pl.Title,[..pl.Tracks]),true);
                }
            }
        }

        foreach(var station in Store.Stations.Concat(Store.Prefs.DisabledStations).ToList())
        {
            if(SourceOf(station.Id) is not {IsPublic:false} src)continue;
            var key=(_profileRevision,_tidalRevision,station.Id);
            if(_startupReconciledTidalStations.Contains(key))continue;
            if(string.Equals(src.PlaylistId,"favorites",StringComparison.OrdinalIgnoreCase))
            {
                if(!_tidalFavoritesHydrated || _tidalFavoriteWriteCount>0)continue;
                _startupReconciledTidalStations.Add(key);
                var songs=TidalRadioSongs(_tidalFavoriteTracks);
                if(IsStationDataAligned(station.Id,songs))continue;
                Run(()=>AutoSyncMirroredStationAsync("favorites",Mix.FavoritesMirrorTitle,[.._tidalFavoriteTracks]),true);
            }
            else
            {
                if(!_tidalHydratedIds.Contains(src.PlaylistId) ||
                   _tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,src.PlaylistId,StringComparison.OrdinalIgnoreCase)) is not {} pl)
                    continue;
                if(_tidal!=null && _playlistWrites.Contains((_tidal,pl.Id)))continue;
                _startupReconciledTidalStations.Add(key);
                var songs=TidalRadioSongs(pl.Tracks);
                if(IsStationDataAligned(station.Id,songs))continue;
                Run(()=>AutoSyncMirroredStationAsync(pl.Id,pl.Title,[..pl.Tracks]),true);
            }
        }
    }

    private string? PublicStationId(string id)=>Store.Prefs.StationSources
        .Where(pair=>pair.Value is {IsPublic:true} entry &&
            string.Equals(entry.PlaylistId,id,StringComparison.OrdinalIgnoreCase) &&
            SourceOf(pair.Key)==entry)
        .OrderByDescending(pair=>OnWheel(pair.Key))
        .Select(pair=>pair.Key)
        .FirstOrDefault();

    private string? PreferOnWheel(string? primary,string? secondary)=>
        primary!=null && OnWheel(primary)?primary:
        secondary!=null && OnWheel(secondary)?secondary:
        primary??secondary;

    private string? RadioIdFor(Mix list)=>list.Kind switch
    {
        ListKind.PublicPlaylist=>PreferOnWheel(PublicStationId(list.Id),FindMirroredMixerPlaylistId(list.Id)),
        ListKind.Personal when list.Owned==false=>PreferOnWheel(FindMirroredMixerPlaylistId(list.Id),PublicStationId(list.Id)),
        ListKind.Personal or ListKind.Favorites=>FindMirroredMixerPlaylistId(list.Id),
        ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist=>FindMirroredSpotifyMixerId(list.Id),
        ListKind.AppleMusicPlaylist when TrySplitAppleMusicListId(list.Id,out var sf,out var pid)=>FindMirroredAppleMusicMixerId(sf,pid),
        _=>null
    };

    private void StationAction(List<(string,string,Action)> items,Mix list)
    {
        if(!GameIntegrationEnabled)return;
        if(RadioIdFor(list) is {} station && OnWheel(station))
        {
            items.Add(("radio",Loc.T("ManageRadio"),StationCommand(()=>Navigate(Page.Stations))));
            items.Add(("refresh-cw",Loc.T("SyncFromTidal"),StationCommand(()=>MirrorTidalListToRadio(list,true))));
        }
        else items.Add(("radio",Loc.T(list.Kind==ListKind.PublicPlaylist?"AddToRadio":"AddToInGameRadio"),StationCommand(()=>MirrorTidalListToRadio(list))));
    }

    private Mix? LinkedPlaylist(string id)
    {
        var source=SourceOf(id);
        if(source==null)return LinkedSpotifyPlaylist(id);
        if(source.IsPublic)return new(source.PlaylistId,StationTitle(id),"",0,[],ListKind.PublicPlaylist);
        return string.Equals(source.PlaylistId,"favorites",StringComparison.OrdinalIgnoreCase)
            ? CurrentTidalFavoritesMix()
            : _tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,source.PlaylistId,StringComparison.OrdinalIgnoreCase));
    }

    private void CheckCollections(bool activated)
    {
        if(!_ready || _shutting || _isolated || LocalOnly)return;
        ReconcileLinkedStationsIfReady();
        if(TidalLinked)
        {
            Run(()=>SyncTidalExternalChangesAsync(activated),true);
            Run(()=>SyncTidalFoldersFastAsync(activated),true);
        }
        if(activated && SpotifyLinked)Run(()=>SyncSpotifyExternalChangesAsync(true),true);
        if(_api.SignedIn && !_api.Personal && !_api.UsesV2 && Store.Prefs.AppleMusicAccountLinks.Count>0)
            Run(()=>PollAppleMusicAccountLinksAsync(activated),true);
        if(GameIntegrationEnabled && _api.SignedIn && !_api.Personal && !_api.UsesV2)Run(()=>PollStationSources(activated),true);
        else if(!GameIntegrationEnabled && _api.SignedIn && !_api.Personal && !_api.UsesV2 && Store.Prefs.AppleMusicSources.Count>0)
            Run(()=>PollNonWheelAppleMusicPlaylistsAsync(activated),true);
    }

    private async Task PollNonWheelAppleMusicPlaylistsAsync(bool activated)
    {
        if(_checkingStations || _shutting || _restoringProfile || _dialogTask!=null || !_api.CanSearchCatalog)return;
        var now=DateTimeOffset.UtcNow;
        int interval=activated?120:300;
        var id=Store.Prefs.AppleMusicSources.Keys
            .Where(key=>OwnRadioList(key) && AppleMusicSourceOf(key)!=null &&
                !_playlistWrites.Contains((_api,key)) && !_appleMusicSyncInFlight.Contains("station:"+key) &&
                (now-_stationChecks.GetValueOrDefault(key)).TotalSeconds>=interval)
            .OrderBy(key=>_stationChecks.GetValueOrDefault(key))
            .FirstOrDefault();
        if(id==null || AppleMusicSourceOf(id) is not {} link)return;
        _stationChecks[id]=now;
        _checkingStations=true;
        try{await PollLinkedAppleMusicStationAsync(id,link,Life);}
        finally{_checkingStations=false;}
    }

    // Changes made while listening on the desktop must be reconciled from the
    // current source, not replayed as individual adds/removals against an old copy.
    private void ResumeStationSources()
    {
        if(!GameIntegrationEnabled || _shutting)return;
        _stationChecks.Clear();
        _publicRevisions.Clear();
        _lastMirroredHash.Clear();
        _lastMirroredStationHash.Clear();
        _startupReconciledTidalStations.Clear();
        _startupReconciledSpotifyStations.Clear();
        foreach(var station in Store.Stations.Concat(Store.Prefs.DisabledStations))
            if(SourceOf(station.Id) is {IsPublic:false})_stationRepairs.Add(station.Id);
        if(_ready && !_isolated && _api.SignedIn && !_api.Personal && !_api.UsesV2)
        {
            ReconcileLinkedStationsIfReady();
            Run(()=>PollStationSources(true),true);
        }
    }

    // A provider write may already have succeeded. Recover by re-reading
    // the whole source, never by repeating an add/delete on that account.
    private void QueueMirrorCheck(string sourceId)
    {
        if(!GameIntegrationEnabled)return;
        var ids=FindAllMirroredMixerPlaylistIds(sourceId);
        if(ids.Count==0)return;
        _lastMirroredHash.Remove(sourceId);
        foreach(var id in ids)
        {
            _lastMirroredStationHash.Remove(id);
            if(_stationRepairs.Add(id))_stationChecks.Remove(id);
        }
    }

    // At most one lightweight check per tick. The game already polls direct
    // rm_ IDs itself. Updating their display here never writes to the owner.
    private async Task PollStationSources(bool activated)
    {
        if(!GameIntegrationEnabled || _checkingStations || _shutting || _restoringProfile || _dialogTask!=null)return;
        var token=GameIntegrationToken;
        var now=DateTimeOffset.UtcNow;
        // Personal playlists are normally refreshed by the library delta
        // check. A slower full check catches equal-size edits deep in a list.
        bool Due(string key)
        {
            var source=SourceOf(key);
            var spSource=source==null ? SpotifySourceOf(key) : null;
            var amSource=source==null && spSource==null ? AppleMusicSourceOf(key) : null;
            bool owned=OwnRadioList(key);
            bool repair=source is {IsPublic:false} && _stationRepairs.Contains(key);
            if(_playlistWrites.Contains((_api,key)) || (source==null && spSource==null && amSource==null && IsRadioCopy(key)))return false;
            if(source is {IsPublic:false} && (_tidal is not {UsesV2:false} tidal ||
               _playlistWrites.Contains((tidal,source.PlaylistId)) || LinkedPlaylist(key)==null ||
               (string.Equals(source.PlaylistId,"favorites",StringComparison.OrdinalIgnoreCase) &&
                (_tidalFavoriteWriteCount!=0 || _tidalFavoritesRefreshing))))return false;
            if(spSource!=null && (!SpotifyLinked || _spotifyClient==null || !_api.CanSearchCatalog ||
               _spotifyConnecting || _spotifyLoading || _spotifyMirrorSyncInFlight.Contains(spSource.PlaylistId) ||
               (spSource.PlaylistId==SpotifyFavoritesId
                   ? (_spotifyLikedWriteCount!=0 || _spotifyLikedSyncBusy)
                   : (_spotifyPlaylistWrites.Contains(spSource.PlaylistId) || _spotifyPlaylistRefreshInFlight.Contains(spSource.PlaylistId)))))
                return false;
            if(amSource!=null && (!_api.CanSearchCatalog || _appleMusicSyncInFlight.Contains("station:"+key)))
                return false;
            int interval=repair?30
                : (spSource!=null || amSource!=null)?(activated?120:300)
                : source is {IsPublic:false} && string.Equals(source.PlaylistId,"favorites",StringComparison.OrdinalIgnoreCase)?300
                : owned && source is not {IsPublic:true}?(activated?90:300)
                : (activated?15:60);
            return (now-_stationChecks.GetValueOrDefault(key)).TotalSeconds>=interval;
        }
        var id=Store.Stations.Concat(Store.Prefs.DisabledStations).Select(s=>s.Id)
            .Concat(Store.Prefs.AppleMusicSources.Keys.Where(OwnRadioList))
            .Distinct(StringComparer.Ordinal).Where(Format.MixerId).Where(Due)
            .OrderByDescending(_stationRepairs.Contains).ThenBy(key=>_stationChecks.GetValueOrDefault(key)).FirstOrDefault();
        if(id==null)return;
        var link=SourceOf(id);
        var spLink=link==null ? SpotifySourceOf(id) : null;
        var amLink=link==null && spLink==null ? AppleMusicSourceOf(id) : null;
        _stationChecks[id]=now;
        _checkingStations=true;
        var api=_api;
        var profile=(_profileRevision,_tidalRevision,_spotifyRevision);
        bool Valid()=>!token.IsCancellationRequested && !_shutting && ReferenceEquals(api,_api) && api.SignedIn &&
            profile==(_profileRevision,_tidalRevision,_spotifyRevision) &&
            (OnWheel(id) || amLink!=null && OwnRadioList(id)) &&
            SourceOf(id)==link && (link!=null || SpotifySourceOf(id)==spLink && (spLink!=null || AppleMusicSourceOf(id)==amLink));
        try
        {
            if(amLink!=null)
            {
                await PollLinkedAppleMusicStationAsync(id,amLink,token);
                return;
            }
            if(spLink!=null)
            {
                await PollLinkedSpotifyStationAsync(id,spLink,token);
                return;
            }
            if(link==null)
            {
                var old=_stationData.GetValueOrDefault(id);
                var fetched=await api.MixerList(id,token);
                if(!Valid() || IsRadioCopy(id) || _playlistWrites.Contains((api,id)) ||
                    !ReferenceEquals(old,_stationData.GetValueOrDefault(id)) || fetched.Total!=fetched.Tracks.Count)return;
                if(old==null || old.Title!=fetched.Title || old.Total!=fetched.Total ||
                    !old.Tracks.Select(t=>t.DisplayKey).SequenceEqual(fetched.Tracks.Select(t=>t.DisplayKey)))
                    PresentStation(fetched);
                return;
            }
            if(!link.IsPublic)
            {
                if(_tidal is not {UsesV2:false} tidal || LinkedPlaylist(id) is not {} list ||
                   _playlistWrites.Contains((tidal,list.Id)))return;
                if(list.Kind==ListKind.Favorites)
                {
                    await HydrateTidalFavoritesFullAsync(tidal,_tidalRevision,true,token);
                    return;
                }
                var refreshed=await ReadSourceAsync(list,token);
                if(Valid() && !PlaylistChangedDuringRead(tidal,list))
                {
                    // A previous hash describes the source only. The radio copy
                    // could be older or an interrupted multi-page upload.
                    _lastMirroredHash.Remove(list.Id);
                    _lastMirroredStationHash.Remove(id);
                    ApplyHydratedTidalPlaylist(refreshed,true);
                }
                return;
            }
            var head=await api.PublicPlaylist(link.PlaylistId,token,metadataOnly:true);
            string version=head.Id+"|"+head.Revision+"|"+head.Total+"|"+head.Title;
            if(!Valid() || head.Revision.Length>0 && _publicRevisions.GetValueOrDefault(id)==version)return;
            var full=await api.PublicPlaylist(link.PlaylistId,token);
            var songs=RadioSongs(full.Tracks);
            if(!Valid() || full.Tracks.Count>0 && songs.Count==0)return;
            await _mirrorWriter.WaitAsync(token);
            try
            {
                if(!Valid())return;
                var saved=await StationSnapshotAsync(api,id,full.Title,songs,token);
                if(!Valid())return;
                _publicRevisions[id]=version;
                PresentStation(saved);
            }
            finally{_mirrorWriter.Release();}
        }
        finally{_checkingStations=false;}
    }

    private void BindSource(string stationId,Mix source,bool? customTitle=null)
    {
        if(!OwnRadioList(stationId))throw new HumanError(Loc.T("UnrecognizedPlaylist"));
        bool shared=source.Kind==ListKind.PublicPlaylist;
        var prefs=Store.Prefs;
        bool keepCustom=customTitle ?? (prefs.StationSources.TryGetValue(stationId,out var prev) && prev is {CustomTitle:true});
        foreach(var old in prefs.TidalMirrors.Where(pair=>pair.Value==stationId).Select(pair=>pair.Key).ToList())
        {
            prefs.TidalMirrors.Remove(old);
            _lastMirroredHash.Remove(old);
        }
        prefs.StationSources[stationId]=new(source.Id,AccountKey(_api),shared?"":AccountKey(_tidal),shared,keepCustom)
        {
            CheckPlaybackCatalog=!shared && _api.CanSearchCatalog && source.Tracks.Any(t=>t.StreamConfirmed || t.Unavailable)
        };
        if(!shared && (!prefs.TidalMirrors.TryGetValue(source.Id,out var existingMirror) || existingMirror==stationId))
            prefs.TidalMirrors[source.Id]=stationId;
        _lastMirroredStationHash.Remove(stationId);
        _stationChecks.Remove(stationId);
        _publicRevisions.Remove(stationId);
        PersistStationBinding();
    }

    private void PersistStationBinding()
    {
        // Invalidate queued snapshots taken before this link was established.
        lock(_prefsPersistGate)
        {
            Store.SavePreferences();
            _prefsSaveGen++;
        }
    }

    private IEnumerable<string> CollectKnownStationTitles()
    {
        foreach(var m in _library)
            if(m.Kind==ListKind.Mixer && !string.IsNullOrWhiteSpace(m.Title))yield return m.Title;
        foreach(var m in _stationData.Values)
            if(!string.IsNullOrWhiteSpace(m.Title))yield return m.Title;
    }

    private bool HasOtherFavoritesStation(bool isSpotify,string? currentAccountStationId)
    {
        string apiKey=AccountKey(_api);
        if(isSpotify)
        {
            foreach(var (sid,src) in Store.Prefs.SpotifySources)
            {
                if(sid==currentAccountStationId || src==null)continue;
                if(src.Profile==apiKey && src.PlaylistId==SpotifyFavoritesId && (OnWheel(sid) || OwnRadioList(sid)))
                    return true;
            }
            if(Store.Prefs.SpotifyMirrors.TryGetValue(SpotifyFavoritesId,out var legacyId) &&
               legacyId!=currentAccountStationId && (OnWheel(legacyId) || OwnRadioList(legacyId)))
                return true;
            return _library.Any(m=>m.Kind==ListKind.Mixer && m.Id!=currentAccountStationId && OnWheel(m.Id) &&
                (string.Equals(m.Title,SpotifyFavoritesMirrorTitle,StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(m.Title,Loc.T("SpotifyFavorites"),StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            foreach(var (sid,src) in Store.Prefs.StationSources)
            {
                if(sid==currentAccountStationId || src==null)continue;
                if(src.Profile==apiKey && !src.IsPublic && src.PlaylistId=="favorites" && (OnWheel(sid) || OwnRadioList(sid)))
                    return true;
            }
            if(Store.Prefs.TidalMirrors.TryGetValue("favorites",out var legacyId) &&
               legacyId!=currentAccountStationId && (OnWheel(legacyId) || OwnRadioList(legacyId)))
                return true;
            return _library.Any(m=>m.Kind==ListKind.Mixer && m.Id!=currentAccountStationId && OnWheel(m.Id) &&
                (string.Equals(m.Title,Mix.FavoritesMirrorTitle,StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(m.Title,Loc.T("TidalFavorites"),StringComparison.OrdinalIgnoreCase)));
        }
    }

    private static string MirrorFingerprint(string title,IReadOnlyList<Track> tracks)
    {
        var sb=new StringBuilder(title.Length+tracks.Count*11);
        sb.Append(title.Trim()).Append('|');
        foreach(var t in tracks)sb.Append(t.Id).Append(',');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private void PresentStation(Mix saved)
    {
        if(!GameIntegrationEnabled)return;
        CacheMix(saved);
        if(OnWheel(saved.Id))Store.Snapshot[saved.Id]=saved;
        ShowStations();
        if(_page==Page.Stations)StationsPage();
        if(_page==Page.Playlist && SamePlaylist(_activeList,saved) && _readingPlaylist==null)
        {
            _activeList=saved;
            DrawList(saved);
        }
    }

    private static List<Track> RadioSongs(IEnumerable<Track> songs)=>songs
        .Where(StationImport.Playable).DistinctBy(t=>t.Id).ToList();

    internal enum StationDiffKind { NoOp, RenameOnly, IncrementalAppend, IncrementalRemove, FullSnapshot }

    internal readonly record struct StationDiffPlan(
        StationDiffKind Kind,
        IReadOnlyList<Track> AddedTracks,
        IReadOnlyList<Track> RemovedTracks);

    internal static StationDiffPlan PlanStationDiff(
        Mix existing,string title,IReadOnlyList<Track> songs,
        bool inRepair,bool allowSingleDelete)
    {
        bool sameOrder=existing.Total==songs.Count &&
            existing.Tracks.Count==songs.Count &&
            existing.Tracks.Select(t=>t.Id).SequenceEqual(songs.Select(t=>t.Id));
        if(sameOrder)
        {
            return existing.Title==title
                ? new(StationDiffKind.NoOp,[],[])
                : new(StationDiffKind.RenameOnly,[],[]);
        }

        if(inRepair || existing.Title!=title || existing.Total!=existing.Tracks.Count || songs.Count>10000)
            return new(StationDiffKind.FullSnapshot,[],[]);

        // Pure tail append on large stations (>= 100 tracks): append via POST /tracks
        // instead of truncating the live station down to 100 tracks via PATCH.
        if(existing.Total>=MixerApi.MaxPlaylistWriteBatch && songs.Count>existing.Total)
        {
            bool prefixMatches=true;
            for(int i=0;i<existing.Tracks.Count;i++)
            {
                if(existing.Tracks[i].Id!=songs[i].Id){prefixMatches=false;break;}
            }
            if(prefixMatches)
            {
                var added=new List<Track>(songs.Count-existing.Total);
                for(int i=existing.Total;i<songs.Count;i++)added.Add(songs[i]);
                return new(StationDiffKind.IncrementalAppend,added,[]);
            }
        }

        // Order-preserving deletion:
        // - 1 track on TIDAL non-favorites of any size (preserves single-DELETE semantics)
        // - 1..5 tracks on large (> 100 tracks) stations to avoid rewriting hundreds of tracks
        if(existing.Total>songs.Count)
        {
            int delta=existing.Total-songs.Count;
            bool allowed=(allowSingleDelete && delta==1) ||
                (existing.Total>MixerApi.MaxPlaylistWriteBatch && delta<=5);
            if(allowed)
            {
                var removed=new List<Track>(delta);
                int s=0;
                for(int e=0;e<existing.Tracks.Count;e++)
                {
                    if(s<songs.Count && existing.Tracks[e].Id==songs[s].Id) s++;
                    else removed.Add(existing.Tracks[e]);
                }
                if(s==songs.Count && removed.Count==delta)
                    return new(StationDiffKind.IncrementalRemove,[],removed);
            }
        }

        return new(StationDiffKind.FullSnapshot,[],[]);
    }

    private async Task<Mix> StationSnapshotAsync(MixerApi api,string? station,string title,List<Track> songs,CancellationToken ct,Action<int,int>? onProgress=null)
    {
        ct.ThrowIfCancellationRequested();
        if(!GameIntegrationEnabled)throw new OperationCanceledException();
        if(station!=null)
        {
            if(!OwnRadioList(station))throw new HumanError(Loc.T("UnrecognizedPlaylist"));
            // Favorites are a virtual list, and user-renamed stations have CustomTitle=true.
            // Neither should ever be silently renamed back during sync.
            bool hasCustomTitle=
                (Store.Prefs.StationSources.TryGetValue(station,out var ts) && ts is {CustomTitle:true}) ||
                (Store.Prefs.SpotifySources.TryGetValue(station,out var ss) && ss is {CustomTitle:true}) ||
                (Store.Prefs.AppleMusicSources.TryGetValue(station,out var ams) && ams is {CustomTitle:true});
            bool keepTitle=hasCustomTitle ||
                FindAllMirroredMixerPlaylistIds("favorites").Contains(station) ||
                FindAllMirroredSpotifyMixerIds(SpotifyFavoritesId).Contains(station);
            var existing=await api.MixerList(station,ct);
            ct.ThrowIfCancellationRequested();
            if(!GameIntegrationEnabled || _shutting || !ReferenceEquals(api,_api) || !OwnRadioList(station))throw new OperationCanceledException();
            if(keepTitle)title=existing.Title;
            bool allowSingleDelete=SourceOf(station) is {IsPublic:false} src &&
                !string.Equals(src.PlaylistId,"favorites",StringComparison.OrdinalIgnoreCase);
            var plan=PlanStationDiff(existing,title,songs,_stationRepairs.Contains(station),allowSingleDelete);
            switch(plan.Kind)
            {
                case StationDiffKind.NoOp:
                    return existing;
                case StationDiffKind.RenameOnly:
                    return await api.Change(station,title,null,false,ct);
                case StationDiffKind.IncrementalAppend:
                {
                    var appended=await api.AddTracksBatch(station,plan.AddedTracks,ct);
                    ct.ThrowIfCancellationRequested();
                    if(!GameIntegrationEnabled || _shutting || !ReferenceEquals(api,_api) || !OwnRadioList(station))
                        throw new OperationCanceledException();
                    if(appended.Id==station && appended.Total==songs.Count &&
                        appended.Tracks.Select(t=>t.Id).SequenceEqual(songs.Select(t=>t.Id)))
                    {
                        onProgress?.Invoke(songs.Count,songs.Count);
                        return appended;
                    }
                    break;
                }
                case StationDiffKind.IncrementalRemove:
                {
                    if(plan.RemovedTracks.Count==1 && allowSingleDelete)
                        return await UpdateStationTracks(api,existing,songs,ct,onProgress);
                    Mix saved=existing;
                    foreach(var removed in plan.RemovedTracks)
                    {
                        ct.ThrowIfCancellationRequested();
                        saved=await api.Change(station,null,removed,true,ct);
                    }
                    if(saved.Id==station && saved.Total==songs.Count &&
                        saved.Tracks.Select(t=>t.Id).SequenceEqual(songs.Select(t=>t.Id)))
                    {
                        onProgress?.Invoke(songs.Count,songs.Count);
                        return saved;
                    }
                    throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                }
            }
        }
        return await api.SaveStationCopy(station,title,songs,ct,onProgress);
    }

    private async Task AutoSyncMirroredStationAsync(string tidalId,string tidalTitle,IReadOnlyList<Track> tidalTracks)
    {
        if(!GameIntegrationEnabled || _shutting || _isolated && !_api.InjectedTransport || _tidal is not {SignedIn:true,UsesV2:false} tidal)return;
        if(_library.Count==0 && HasStoredTidalBinding(tidalId))
        {
            _pendingTidalMirrorAfterLibrary.Add(tidalId);
            return;
        }
        var targetIds=FindAllMirroredMixerPlaylistIds(tidalId).Where(OnWheel).ToList();
        if(targetIds.Count==0)return;
        var token=GameIntegrationToken;
        bool isFav=string.Equals(tidalId,"favorites",StringComparison.OrdinalIgnoreCase);
        if(isFav ? (!_tidalFavoritesHydrated || _tidalFavoriteWriteCount>0) : !_tidalHydratedIds.Contains(tidalId))return;
        var api=_api;
        var revision=(_profileRevision,_tidalRevision);
        int favVer=_tidalFavoriteMutationVersion;
        long syncSeq=++_tidalMirrorSyncCounter;
        _tidalMirrorSyncSeq[tidalId]=syncSeq;
        bool Current()=>!token.IsCancellationRequested && !_shutting && revision==(_profileRevision,_tidalRevision) &&
            ReferenceEquals(api,_api) && ReferenceEquals(tidal,_tidal) &&
            _tidalMirrorSyncSeq.GetValueOrDefault(tidalId)==syncSeq &&
            !(isFav ? (_tidalFavoriteWriteCount>0 || favVer!=_tidalFavoriteMutationVersion) : _playlistWrites.Contains((tidal,tidalId)));
        // A restored library deliberately omits market flags. Recheck only
        // differences with the saved station, not the entire playlist or
        // previously linked stations that never used the catalog check.
        if(targetIds.FirstOrDefault(id=>SourceOf(id) is {CheckPlaybackCatalog:true}) is {} verifiedId)
        {
            var catalog=RadioCatalog;
            if(!_stationData.TryGetValue(verifiedId,out var previous) || previous.Tracks.Count!=previous.Total)
            {
                previous=await api.MixerList(verifiedId,token);
                if(!Current())return;
            }
            var present=previous.Tracks.Select(t=>t.Id).ToHashSet();
            var changed=tidalTracks.Where(t=>present.Contains(t.Id)!=StationImport.Playable(catalog.ForRadio(t))).ToList();
            if(changed.Count>0)
            {
                var playlist=_tidalLibrary.FirstOrDefault(m=>m.Id==tidalId);
                await catalog.CheckAsync(changed,playlist is {PublicPlaylist:true}?tidalId:null,token,restored:true);
                if(!Current())return;
            }
        }
        var songs=TidalRadioSongs(tidalTracks);
        if(tidalTracks.Count>0 && songs.Count==0)return;
        string hash=MirrorFingerprint(tidalTitle,songs);
        await _mirrorWriter.WaitAsync(token);
        try
        {
            if(!Current())return;
            foreach(string id in targetIds)
            {
                if(!Current())return;
                if(!OnWheel(id) || !FindAllMirroredMixerPlaylistIds(tidalId).Contains(id))continue;
                bool hashMatches=_lastMirroredHash.GetValueOrDefault(tidalId)==hash &&
                    (_lastMirroredStationHash.GetValueOrDefault(id)==hash || targetIds.Count==1);
                if(hashMatches && !_stationRepairs.Contains(id) && IsStationDataAligned(id,songs))
                {
                    _lastMirroredStationHash[id]=hash;
                    _startupReconciledTidalStations.Add((_profileRevision,_tidalRevision,id));
                    continue;
                }
                var saved=await StationSnapshotAsync(api,id,tidalTitle,songs,token);
                if(!Current())return;
                if(!Store.Prefs.StationSources.ContainsKey(id))
                    BindSource(id,new Mix(tidalId,tidalTitle,"",songs.Count,songs,ListKind.Personal));
                _lastMirroredStationHash[id]=hash;
                _stationRepairs.Remove(id);
                _stationChecks[id]=DateTimeOffset.UtcNow;
                _startupReconciledTidalStations.Add((_profileRevision,_tidalRevision,id));
                PresentStation(saved);
            }
            if(Current())_lastMirroredHash[tidalId]=hash;
        }
        catch
        {
            if(Current())QueueMirrorCheck(tidalId);
            throw;
        }
        finally{_mirrorWriter.Release();}
    }

    private async Task SyncTidalTrackToMirrorAsync(string tidalId,string? tidalTitle,Track track,bool remove)
    {
        if(!GameIntegrationEnabled || _shutting || _tidal is not {UsesV2:false})return;
        if(_library.Count==0 && HasStoredTidalBinding(tidalId))
        {
            _pendingTidalMirrorAfterLibrary.Add(tidalId);
            return;
        }
        var targetIds=FindAllMirroredMixerPlaylistIds(tidalId).Where(OnWheel).ToList();
        if(targetIds.Count==0)return;
        var token=GameIntegrationToken;
        var api=_api;
        var revision=(_profileRevision,_tidalRevision);
        _tidalMirrorSyncSeq[tidalId]=++_tidalMirrorSyncCounter;
        bool Current()=>!token.IsCancellationRequested && !_shutting && revision==(_profileRevision,_tidalRevision) && ReferenceEquals(api,_api);
        await _mirrorWriter.WaitAsync(token);
        try
        {
            if(!Current())return;
            _tidalMirrorSyncSeq[tidalId]=++_tidalMirrorSyncCounter;
            _lastMirroredHash.Remove(tidalId);
            foreach(string id in targetIds)
            {
                _lastMirroredStationHash.Remove(id);
                _stationChecks.Remove(id);
            }
            if(!remove && !StationImport.Playable(RadioCatalog.ForRadio(track)))return;
            bool allVerified=true;
            string? alignedHash=null;
            foreach(string id in targetIds)
            {
                if(!Current())return;
                if(!OnWheel(id) || !FindAllMirroredMixerPlaylistIds(tidalId).Contains(id))continue;
                var saved=await api.Change(id,null,track,remove,token);
                if(!Current())return;
                if(saved.Id!=id || saved.Total!=saved.Tracks.Count || saved.Tracks.Any(t=>t.Id==track.Id)==remove)
                {
                    allVerified=false;
                    QueueMirrorCheck(tidalId);
                    continue;
                }
                PresentStation(saved);
                if(_tidalHydratedIds.Contains(tidalId) && LinkedPlaylist(id) is {Kind:ListKind.Personal} source)
                {
                    var expectedSongs=TidalRadioSongs(source.Tracks);
                    if(!saved.Tracks.Select(t=>t.Id).SequenceEqual(expectedSongs.Select(t=>t.Id)))
                    {
                        allVerified=false;
                        QueueMirrorCheck(tidalId);
                    }
                    else
                    {
                        alignedHash=MirrorFingerprint(source.Title,expectedSongs);
                        _lastMirroredStationHash[id]=alignedHash;
                        _stationRepairs.Remove(id);
                        _stationChecks[id]=DateTimeOffset.UtcNow;
                        _startupReconciledTidalStations.Add((_profileRevision,_tidalRevision,id));
                    }
                }
                else allVerified=false;
            }
            if(allVerified && alignedHash!=null && Current())_lastMirroredHash[tidalId]=alignedHash;
        }
        catch
        {
            if(Current())QueueMirrorCheck(tidalId);
            throw;
        }
        finally{_mirrorWriter.Release();}
    }

    private async Task SyncTidalRenameToMirrorAsync(string tidalId,string oldTitle,string newTitle)
    {
        if(!GameIntegrationEnabled || _shutting)return;
        if(_library.Count==0 && HasStoredTidalBinding(tidalId))
        {
            _pendingTidalMirrorAfterLibrary.Add(tidalId);
            return;
        }
        var targetIds=FindAllMirroredMixerPlaylistIds(tidalId)
            .Where(id=>OnWheel(id) && !(Store.Prefs.StationSources.TryGetValue(id,out var src) && src is {CustomTitle:true}))
            .ToList();
        if(targetIds.Count==0)return;
        var token=GameIntegrationToken;
        var api=_api;
        var revision=(_profileRevision,_tidalRevision);
        _tidalMirrorSyncSeq[tidalId]=++_tidalMirrorSyncCounter;
        bool Current()=>!token.IsCancellationRequested && !_shutting && revision==(_profileRevision,_tidalRevision) &&
            ReferenceEquals(api,_api);
        await _mirrorWriter.WaitAsync(token);
        try
        {
            if(!Current())return;
            _tidalMirrorSyncSeq[tidalId]=++_tidalMirrorSyncCounter;
            _lastMirroredHash.Remove(tidalId);
            foreach(string id in targetIds)
            {
                if(!Current())return;
                if(!OnWheel(id) || !FindAllMirroredMixerPlaylistIds(tidalId).Contains(id))continue;
                _lastMirroredStationHash.Remove(id);
                var saved=await api.Change(id,newTitle,null,false,token);
                if(Current())PresentStation(saved);
            }
        }
        finally{_mirrorWriter.Release();}
    }

    private async Task<Mix> ReadSourceAsync(Mix source,CancellationToken ct,List<Track>? occurrences=null)
    {
        if(source.Kind==ListKind.PublicPlaylist)return await _api.PublicPlaylist(source.Id,ct,occurrences:occurrences);
        if(source.Kind==ListKind.Mixer)
        {
            var mix=await _api.MixerList(source.Id,ct);
            if(mix.Tracks.Count!=mix.Total)throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            return mix;
        }
        if(_tidal is not {SignedIn:true,UsesV2:false} tidal)throw new HumanError(Loc.T("LinkYourTidalAccountFirst"));
        var (full,complete)=await tidal.ReadListWindow(source,50000,ct,forceRefresh:true,occurrences:occurrences);
        if(!complete)throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        return full;
    }

    private string? FindStoredTidalMirrorCandidate(Mix source)
    {
        if(!_api.SignedIn || _api.Personal)return null;
        string apiKey=AccountKey(_api);
        if(apiKey.Length==0)return null;
        bool shared=source.Kind==ListKind.PublicPlaylist;
        string tidalKey=!shared && TidalLinked ? AccountKey(_tidal) : "";

        string? FindPublic() => Store.Prefs.StationSources
            .Where(pair=>Format.MixerId(pair.Key) && pair.Value is {IsPublic:true} entry &&
                entry.Profile==apiKey && string.Equals(entry.PlaylistId,source.Id,StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(pair=>OnWheel(pair.Key))
            .ThenByDescending(pair=>Store.Stations.Any(s=>s.Id==pair.Key))
            .Select(pair=>pair.Key)
            .FirstOrDefault();

        string? FindPersonal()
        {
            if(!TidalLinked || tidalKey.Length==0)return null;
            var scoped=Store.Prefs.StationSources
                .Where(pair=>Format.MixerId(pair.Key) && pair.Value is {IsPublic:false} entry &&
                    entry.Profile==apiKey && entry.TidalProfile==tidalKey &&
                    string.Equals(entry.PlaylistId,source.Id,StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(pair=>OnWheel(pair.Key))
                .ThenByDescending(pair=>Store.Stations.Any(s=>s.Id==pair.Key))
                .Select(pair=>pair.Key)
                .FirstOrDefault();
            if(scoped!=null)return scoped;
            var legacyPair=Store.Prefs.TidalMirrors
                .FirstOrDefault(pair=>string.Equals(pair.Key,source.Id,StringComparison.OrdinalIgnoreCase));
            if(string.IsNullOrEmpty(legacyPair.Value) || !Format.MixerId(legacyPair.Value) ||
               Store.Prefs.StationSources.ContainsKey(legacyPair.Value))
                return null;
            if(string.Equals(source.Id,"favorites",StringComparison.OrdinalIgnoreCase))
            {
                bool hasAnyScopedFav=Store.Prefs.StationSources.Values.Any(s=>s is {IsPublic:false} &&
                    string.Equals(s.PlaylistId,"favorites",StringComparison.OrdinalIgnoreCase) && s.Profile==apiKey);
                return hasAnyScopedFav ? null : legacyPair.Value;
            }
            return _tidalLibrary.Any(m=>string.Equals(m.Id,source.Id,StringComparison.OrdinalIgnoreCase))
                ? legacyPair.Value : null;
        }

        return source.Kind switch
        {
            ListKind.PublicPlaylist=>PreferOnWheel(FindPublic(),FindPersonal()),
            ListKind.Personal when source.Owned==false=>PreferOnWheel(FindPersonal(),FindPublic()),
            ListKind.Personal or ListKind.Favorites=>FindPersonal(),
            _=>null
        };
    }

    private void PruneStaleTidalMirrorBinding(string stationId)
    {
        bool changed=Store.Prefs.StationSources.Remove(stationId);
        foreach(var old in Store.Prefs.TidalMirrors
            .Where(pair=>string.Equals(pair.Value,stationId,StringComparison.Ordinal))
            .Select(pair=>pair.Key).ToList())
        {
            Store.Prefs.TidalMirrors.Remove(old);
            _lastMirroredHash.Remove(old);
            changed=true;
        }
        _library.RemoveAll(m=>m.Kind==ListKind.Mixer && m.Id==stationId);
        _stationData.Remove(stationId);
        _lastMirroredStationHash.Remove(stationId);
        if(changed)PersistStationBinding();
    }

    private async Task<string?> EnsureReusableTidalMirrorAsync(string? existing,Mix source,CancellationToken ct)
    {
        existing ??= RadioIdFor(source);
        if(existing!=null)return existing;
        string? storedCandidate=FindStoredTidalMirrorCandidate(source);
        if(storedCandidate==null)return null;
        try
        {
            var remote=await _api.MixerList(storedCandidate,ct);
            if(remote.Id==storedCandidate)
            {
                if(_library.All(m=>m.Kind!=ListKind.Mixer || m.Id!=storedCandidate))
                    _library.Insert(0,remote);
                return storedCandidate;
            }
        }
        catch(System.Net.Http.HttpRequestException ex) when(ex.StatusCode==System.Net.HttpStatusCode.NotFound && !OnWheel(storedCandidate))
        {
            PruneStaleTidalMirrorBinding(storedCandidate);
        }
        return null;
    }

    private void MirrorTidalListToRadio(Mix source,bool forceResync=false,string? customTitle=null)
    {
        if(!GameIntegrationEnabled)return;
        if(!_api.SignedIn){Account();return;}
        bool shared=source.Kind==ListKind.PublicPlaylist;
        if(!shared && _tidal is {SignedIn:true,UsesV2:true}){Notify(Loc.T("ReconnectTidalToSyncRadio"));return;}
        if(!shared && _tidal is not {SignedIn:true,UsesV2:false}){Notify(Loc.T("LinkYourTidalAccountFirst"));return;}
        var existing=RadioIdFor(source);
        if(existing!=null && LinkedPlaylist(existing) is {} previous && previous.Kind!=source.Kind)
        {
            MirrorTidalListToRadio(previous,forceResync,customTitle);
            return;
        }
        if(!forceResync && existing!=null && OnWheel(existing))
        {
            Confirm(Loc.T("SyncStationFromTidal"),Loc.F("ConfirmResyncStation",PlaylistLabel(source)),
                Loc.T("Sync"),()=>MirrorTidalListToRadio(source,true));
            return;
        }
        if((existing==null || !OnWheel(existing)) && Store.Stations.Count>=16){Notify(Loc.T("WheelFull"));return;}
        bool isFav=source.Kind==ListKind.Favorites || string.Equals(source.Id,"favorites",StringComparison.OrdinalIgnoreCase);
        if(isFav && existing==null && FindStoredTidalMirrorCandidate(source)==null && string.IsNullOrWhiteSpace(customTitle) && HasOtherFavoritesStation(false,null))
        {
            string suggested=Workspace.SuggestFavoritesStationTitle(Loc.T("TidalFavorites"),_tidal?.User?.Name,CollectKnownStationTitles());
            Prompt(Loc.T("NameFavoritesStationTitle"),Loc.T("NameFavoritesStationHint"),suggested,Loc.T("AddToRadio"),chosen=>
            {
                string trimmed=Format.SafeTitle(chosen,120);
                if(trimmed.Length==0)trimmed=suggested;
                MirrorTidalListToRadio(source,forceResync,trimmed);
            });
            return;
        }
        string? explicitTitle=string.IsNullOrWhiteSpace(customTitle)?null:Format.SafeTitle(customTitle,120);
        var progress=Paragraph(Loc.T("ReadingPlaylist"),14,"Muted");
        StationOperation(Loc.T("AddToRadio"),explicitTitle??PlaylistLabel(source),progress,async(ct,valid)=>
        {
            var (full,report)=await ReadTidalStationImport(source,ct,progress);
            if(!valid())return;
            existing=await EnsureReusableTidalMirrorAsync(existing,full,ct);
            if(!valid())return;
            var songs=report.Songs;
            if(songs.Count==0 && report.HasSkipped)
            {
                ShowImportResult(explicitTitle??PlaylistLabel(full),report,"");
                return;
            }
            if(songs.Count==0 && existing==null)throw new HumanError(Loc.T("ThisTidalPlaylistIsEmpty"));
            string title=explicitTitle??(source.Kind==ListKind.Favorites?Mix.FavoritesMirrorTitle:full.Title);
            progress.Text=Loc.F("SyncingItem",Format.Count(songs.Count));
            await _mirrorWriter.WaitAsync(ct);
            try
            {
                if(!valid())return;
                var latestExisting=RadioIdFor(source);
                if(latestExisting!=existing)
                {
                    if(existing==null && latestExisting!=null && !OnWheel(latestExisting))
                        existing=latestExisting;
                    else
                        return;
                }
                Mix saved;
                try
                {
                    saved=await StationSnapshotAsync(_api,existing,title,songs,ct,(sent,total)=>
                    {
                        if(total>MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(()=>{if(valid())progress.Text=Loc.F("SyncedOfTracks",sent,total);});
                    });
                }
                catch(System.Net.Http.HttpRequestException ex) when(existing!=null && !OnWheel(existing) && ex.StatusCode==System.Net.HttpStatusCode.NotFound)
                {
                    PruneStaleTidalMirrorBinding(existing);
                    existing=null;
                    saved=await StationSnapshotAsync(_api,null,title,songs,ct,(sent,total)=>
                    {
                        if(total>MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(()=>{if(valid())progress.Text=Loc.F("SyncedOfTracks",sent,total);});
                    });
                }
                if(!valid())return;
                if(_library.All(m=>m.Kind!=ListKind.Mixer || m.Id!=saved.Id))_library.Insert(0,saved);
                BindSource(saved.Id,full,explicitTitle!=null ? true : null);
                if(!shared)
                {
                    string fp=MirrorFingerprint(isFav?Mix.FavoritesMirrorTitle:full.Title,songs);
                    _tidalMirrorSyncSeq[source.Id]=++_tidalMirrorSyncCounter;
                    _lastMirroredHash[source.Id]=fp;
                    _lastMirroredStationHash[saved.Id]=fp;
                    _stationRepairs.Remove(saved.Id);
                    _stationChecks[saved.Id]=DateTimeOffset.UtcNow;
                    _startupReconciledTidalStations.Add((_profileRevision,_tidalRevision,saved.Id));
                    if(full.Kind==ListKind.Personal && OwnedPlaylist(full)!=null)
                        ApplyHydratedTidalPlaylist(full,true,syncRadio:false);
                }
                if(!OnWheel(saved.Id) && !AddStation(saved))return;
                PresentStation(saved);
                if(_page==Page.Playlist && SamePlaylist(_activeList,source) && _readingPlaylist==null)DrawList(_activeList!);
                ShowImportResult(PlaylistLabel(saved),report,Loc.F("SyncedWithTheRadio",PlaylistLabel(saved),Format.Count(saved.Total)));
            }
            finally{_mirrorWriter.Release();}
        });
    }

    private void StationOperation(string title,string name,TextBlock progress,Func<CancellationToken,Func<bool>,Task> action,
        bool requiresStation=true)
    {
        // Plain playlist clones use this progress dialog too. Only a clone
        // explicitly linked to a station belongs to the game session.
        if(requiresStation && !GameIntegrationEnabled)return;
        var op=CancellationTokenSource.CreateLinkedTokenSource(requiresStation?GameIntegrationToken:Life);
        var ct=op.Token;
        _dialogTask=op;
        Modal(title,V(Text(name,15,"Text",600),progress.Spaced(0,8),
            ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,20)),460,dismissOnBackdrop:false);
        var revision=(_profileRevision,_tidalRevision,_spotifyRevision);
        var api=_api;
        var tidal=_tidal;
        bool Valid()=>!ct.IsCancellationRequested && (!requiresStation || GameIntegrationEnabled) &&
            !_shutting && revision==(_profileRevision,_tidalRevision,_spotifyRevision)
            && api.SignedIn && ReferenceEquals(api,_api) && ReferenceEquals(tidal,_tidal);
        Run(async()=>
        {
            try{await action(ct,Valid);}
            catch(OperationCanceledException) when(!Valid()){}
            catch(HumanError ex) when(ex is not ClientVersionRevokedException && requiresStation &&
                (ct.IsCancellationRequested || !GameIntegrationEnabled)){}
            finally{if(ReferenceEquals(_dialogTask,op))EndDialog();}
        });
    }
}
