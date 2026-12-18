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
        if(legacy=="favorites")
        {
            bool hasAnyScopedFav=Store.Prefs.StationSources.Values.Any(s=>s is {IsPublic:false} && s.PlaylistId=="favorites" && s.Profile==apiKey);
            if(hasAnyScopedFav)return null;
            return new(legacy,apiKey,AccountKey(_tidal),false);
        }
        return _tidalLibrary.Any(m=>m.Id==legacy)
            ? new(legacy,apiKey,AccountKey(_tidal),false) : null;
    }

    private string? FindMirroredMixerPlaylistId(string tidalId)
    {
        var scoped=Store.Prefs.StationSources
            .Where(pair=>pair.Value is {IsPublic:false} entry && entry.PlaylistId==tidalId && SourceOf(pair.Key)==entry)
            .OrderByDescending(pair=>OnWheel(pair.Key))
            .Select(pair=>pair.Key)
            .FirstOrDefault();
        if(scoped!=null)return scoped;
        if(!Store.Prefs.TidalMirrors.TryGetValue(tidalId,out var id))return null;
        if(Store.Prefs.StationSources.ContainsKey(id))return null;
        return SourceOf(id) is {IsPublic:false} source && source.PlaylistId==tidalId?id:null;
    }

    private string? PublicStationId(string id)=>Store.Prefs.StationSources
        .Where(pair=>pair.Value is {IsPublic:true} entry && entry.PlaylistId==id && SourceOf(pair.Key)==entry)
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
        return source.PlaylistId=="favorites"?CurrentTidalFavoritesMix():_tidalLibrary.FirstOrDefault(m=>m.Id==source.PlaylistId);
    }

    private void CheckCollections(bool activated)
    {
        if(!_ready || _shutting || _isolated)return;
        if(TidalLinked)Run(()=>SyncTidalExternalChangesAsync(activated),true);
        if(activated && SpotifyLinked)Run(()=>SyncSpotifyExternalChangesAsync(true),true);
        if(GameIntegrationEnabled && _api.SignedIn && !_api.Personal && !_api.UsesV2)Run(()=>PollStationSources(activated),true);
    }

    // Changes made while listening on the desktop must be reconciled from the
    // current source, not replayed as individual adds/removals against an old copy.
    private void ResumeStationSources()
    {
        if(!GameIntegrationEnabled || _shutting)return;
        _stationChecks.Clear();
        _publicRevisions.Clear();
        _lastMirroredHash.Clear();
        foreach(var station in Store.Stations.Concat(Store.Prefs.DisabledStations))
            if(SourceOf(station.Id) is {IsPublic:false})_stationRepairs.Add(station.Id);
        if(_ready && !_isolated && _api.SignedIn && !_api.Personal && !_api.UsesV2)
            Run(()=>PollStationSources(true),true);
    }

    // A provider write may already have succeeded. Recover by re-reading
    // the whole source, never by repeating an add/delete on that account.
    private void QueueMirrorCheck(string sourceId)
    {
        if(!GameIntegrationEnabled || FindMirroredMixerPlaylistId(sourceId) is not {} id || !OnWheel(id))return;
        _lastMirroredHash.Remove(sourceId);
        if(_stationRepairs.Add(id))_stationChecks.Remove(id);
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
            bool owned=OwnRadioList(key);
            bool repair=source is {IsPublic:false} && _stationRepairs.Contains(key);
            if(_playlistWrites.Contains((_api,key)) || source==null && IsRadioCopy(key))return false;
            if(source is {IsPublic:false} && (_tidal is not {UsesV2:false} tidal ||
               _playlistWrites.Contains((tidal,source.PlaylistId)) || LinkedPlaylist(key)==null ||
               source.PlaylistId=="favorites" && (!repair || _tidalFavoriteWriteCount!=0)))return false;
            int interval=repair?30:owned && source is not {IsPublic:true}?(activated?90:300):(activated?15:60);
            return (now-_stationChecks.GetValueOrDefault(key)).TotalSeconds>=interval;
        }
        var id=Store.Stations.Concat(Store.Prefs.DisabledStations).Select(s=>s.Id).Where(Format.MixerId).Where(Due)
            .OrderByDescending(_stationRepairs.Contains).ThenBy(key=>_stationChecks.GetValueOrDefault(key)).FirstOrDefault();
        if(id==null)return;
        var link=SourceOf(id);
        _stationChecks[id]=now;
        _checkingStations=true;
        var api=_api;
        var profile=(_profileRevision,_tidalRevision);
        bool Valid()=>!token.IsCancellationRequested && !_shutting && ReferenceEquals(api,_api) && api.SignedIn && profile==(_profileRevision,_tidalRevision)
            && OnWheel(id) && SourceOf(id)==link;
        try
        {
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
        prefs.StationSources[stationId]=new(source.Id,AccountKey(_api),shared?"":AccountKey(_tidal),shared,keepCustom);
        if(!shared && (!prefs.TidalMirrors.TryGetValue(source.Id,out var existingMirror) || existingMirror==stationId))
            prefs.TidalMirrors[source.Id]=stationId;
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
        ShowStations();
        if(_page==Page.Stations)StationsPage();
        if(_page==Page.Playlist && SamePlaylist(_activeList,saved) && _readingPlaylist==null)
        {
            _activeList=saved;
            DrawList(saved);
        }
    }

    private static List<Track> RadioSongs(IEnumerable<Track> songs)=>songs
        .Where(t=>t.Id>0 && !t.SpatialOnly && !t.Unavailable).DistinctBy(t=>t.Id).ToList();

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
                (Store.Prefs.SpotifySources.TryGetValue(station,out var ss) && ss is {CustomTitle:true});
            bool keepTitle=hasCustomTitle ||
                FindMirroredMixerPlaylistId("favorites")==station ||
                FindMirroredSpotifyMixerId(SpotifyFavoritesId)==station;
            var existing=await api.MixerList(station,ct);
            ct.ThrowIfCancellationRequested();
            if(!GameIntegrationEnabled || _shutting || !ReferenceEquals(api,_api) || !OwnRadioList(station))throw new OperationCanceledException();
            if(keepTitle)title=existing.Title;
            if(existing.Total==songs.Count && existing.Tracks.Select(t=>t.Id).SequenceEqual(songs.Select(t=>t.Id)))
                return existing.Title==title ? existing : await api.Change(station,title,null,false,ct);
            // A repair must not repeat a rejected single-track operation.
            // Favorites are a virtual list and use their full ordered snapshot.
            if(existing.Title==title && existing.Total==existing.Tracks.Count && existing.Total==songs.Count+1 &&
               !_stationRepairs.Contains(station) && SourceOf(station) is {IsPublic:false,PlaylistId:not "favorites"})
                return await UpdateStationTracks(api,existing,songs,ct,onProgress);
        }
        return await api.SaveStationCopy(station,title,songs,ct,onProgress);
    }

    private async Task AutoSyncMirroredStationAsync(string tidalId,string tidalTitle,IReadOnlyList<Track> tidalTracks)
    {
        if(!GameIntegrationEnabled || _shutting || _isolated && !_api.InjectedTransport || _tidal is not {SignedIn:true,UsesV2:false} tidal ||
           FindMirroredMixerPlaylistId(tidalId) is not {} id || !OnWheel(id))return;
        var token=GameIntegrationToken;
        bool isFav=string.Equals(tidalId,"favorites",StringComparison.OrdinalIgnoreCase);
        if(isFav ? (!_tidalFavoritesHydrated || _tidalFavoriteWriteCount>0) : !_tidalHydratedIds.Contains(tidalId))return;
        var api=_api;
        var revision=(_profileRevision,_tidalRevision);
        int favVer=_tidalFavoriteMutationVersion;
        long syncSeq=++_tidalMirrorSyncCounter;
        _tidalMirrorSyncSeq[tidalId]=syncSeq;
        var songs=RadioSongs(tidalTracks);
        if(tidalTracks.Count>0 && songs.Count==0)return;
        string hash=MirrorFingerprint(tidalTitle,songs);
        bool Current()=>!token.IsCancellationRequested && !_shutting && revision==(_profileRevision,_tidalRevision) &&
            ReferenceEquals(api,_api) && ReferenceEquals(tidal,_tidal) && OnWheel(id) &&
            FindMirroredMixerPlaylistId(tidalId)==id &&
            _tidalMirrorSyncSeq.GetValueOrDefault(tidalId)==syncSeq &&
            !(isFav ? (_tidalFavoriteWriteCount>0 || favVer!=_tidalFavoriteMutationVersion) : _playlistWrites.Contains((tidal,tidalId)));
        await _mirrorWriter.WaitAsync(token);
        try
        {
            if(!Current())return;
            if(_lastMirroredHash.GetValueOrDefault(tidalId)==hash && !_stationRepairs.Contains(id) &&
                _stationData.TryGetValue(id,out var cached) && cached.Total==songs.Count &&
                cached.Tracks.Select(t=>t.Id).SequenceEqual(songs.Select(t=>t.Id)))return;
            var saved=await StationSnapshotAsync(api,id,tidalTitle,songs,token);
            if(!Current())return;
            if(!Store.Prefs.StationSources.ContainsKey(id))
                BindSource(id,new Mix(tidalId,tidalTitle,"",songs.Count,songs,ListKind.Personal));
            _lastMirroredHash[tidalId]=hash;
            _stationRepairs.Remove(id);
            _stationChecks[id]=DateTimeOffset.UtcNow;
            PresentStation(saved);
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
        if(!GameIntegrationEnabled || _shutting || FindMirroredMixerPlaylistId(tidalId) is not {} id || !OnWheel(id) || _tidal is not {UsesV2:false})return;
        var token=GameIntegrationToken;
        var api=_api;
        var revision=(_profileRevision,_tidalRevision);
        _tidalMirrorSyncSeq[tidalId]=++_tidalMirrorSyncCounter;
        bool Current()=>!token.IsCancellationRequested && !_shutting && revision==(_profileRevision,_tidalRevision) && ReferenceEquals(api,_api) &&
            OnWheel(id) && FindMirroredMixerPlaylistId(tidalId)==id;
        await _mirrorWriter.WaitAsync(token);
        try
        {
            if(!Current())return;
            _tidalMirrorSyncSeq[tidalId]=++_tidalMirrorSyncCounter;
            _lastMirroredHash.Remove(tidalId);
            _stationChecks.Remove(id);
            if(!remove && (track.SpatialOnly || track.Unavailable))return;
            var saved=await api.Change(id,null,track,remove,token);
            if(!Current())return;
            if(saved.Id!=id || saved.Total!=saved.Tracks.Count || saved.Tracks.Any(t=>t.Id==track.Id)==remove)
            {
                QueueMirrorCheck(tidalId);
                return;
            }
            PresentStation(saved);
            if(_tidalHydratedIds.Contains(tidalId) && LinkedPlaylist(id) is {Kind:ListKind.Personal} source)
            {
                if(!saved.Tracks.Select(t=>t.Id).SequenceEqual(RadioSongs(source.Tracks).Select(t=>t.Id)))
                    QueueMirrorCheck(tidalId);
                else
                {
                    _stationRepairs.Remove(id);
                    _stationChecks[id]=DateTimeOffset.UtcNow;
                }
            }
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
        if(!GameIntegrationEnabled || _shutting || FindMirroredMixerPlaylistId(tidalId) is not {} id || !OnWheel(id))return;
        var token=GameIntegrationToken;
        if(Store.Prefs.StationSources.TryGetValue(id,out var src) && src is {CustomTitle:true})return;
        var api=_api;
        var revision=(_profileRevision,_tidalRevision);
        _tidalMirrorSyncSeq[tidalId]=++_tidalMirrorSyncCounter;
        bool Current()=>!token.IsCancellationRequested && !_shutting && revision==(_profileRevision,_tidalRevision) &&
            ReferenceEquals(api,_api) && OnWheel(id) && FindMirroredMixerPlaylistId(tidalId)==id;
        await _mirrorWriter.WaitAsync(token);
        try
        {
            if(!Current())return;
            _tidalMirrorSyncSeq[tidalId]=++_tidalMirrorSyncCounter;
            _lastMirroredHash.Remove(tidalId);
            var saved=await api.Change(id,newTitle,null,false,token);
            if(Current())PresentStation(saved);
        }
        finally{_mirrorWriter.Release();}
    }

    private async Task<Mix> ReadSourceAsync(Mix source,CancellationToken ct)
    {
        if(source.Kind==ListKind.PublicPlaylist)return await _api.PublicPlaylist(source.Id,ct);
        if(source.Kind==ListKind.Mixer)
        {
            var mix=await _api.MixerList(source.Id,ct);
            if(mix.Tracks.Count!=mix.Total)throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            return mix;
        }
        if(_tidal is not {SignedIn:true,UsesV2:false} tidal)throw new HumanError(Loc.T("LinkYourTidalAccountFirst"));
        var (full,complete)=await tidal.ReadListWindow(source,50000,ct,forceRefresh:true);
        if(!complete)throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        return full;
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
        if(isFav && existing==null && string.IsNullOrWhiteSpace(customTitle) && HasOtherFavoritesStation(false,null))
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
            var full=await ReadSourceAsync(source,ct);
            if(!valid())return;
            var songs=RadioSongs(full.Tracks);
            if(songs.Count==0 && (existing==null || full.Tracks.Count>0))throw new HumanError(Loc.T("ThisTidalPlaylistIsEmpty"));
            string title=explicitTitle??(source.Kind==ListKind.Favorites?Mix.FavoritesMirrorTitle:full.Title);
            progress.Text=Loc.F("SyncingItem",Format.Count(songs.Count));
            await _mirrorWriter.WaitAsync(ct);
            try
            {
                if(!valid() || existing!=RadioIdFor(source))return;
                var saved=await StationSnapshotAsync(_api,existing,title,songs,ct,(sent,total)=>
                {
                    if(total>MixerApi.MaxPlaylistWriteBatch)
                        Dispatcher.InvokeAsync(()=>{if(valid())progress.Text=Loc.F("SyncedOfTracks",sent,total);});
                });
                if(!valid())return;
                if(existing==null)_library.Insert(0,saved);
                BindSource(saved.Id,full,explicitTitle!=null ? true : null);
                if(!shared)
                {
                    _tidalMirrorSyncSeq[source.Id]=++_tidalMirrorSyncCounter;
                    _lastMirroredHash[source.Id]=MirrorFingerprint(title,songs);
                    _stationRepairs.Remove(saved.Id);
                    _stationChecks[saved.Id]=DateTimeOffset.UtcNow;
                    if(full.Kind==ListKind.Personal && OwnedPlaylist(full)!=null)
                        ApplyHydratedTidalPlaylist(full,true,syncRadio:false);
                }
                if(!OnWheel(saved.Id) && !AddStation(saved))return;
                PresentStation(saved);
                if(_page==Page.Playlist && SamePlaylist(_activeList,source) && _readingPlaylist==null)DrawList(_activeList!);
                Notify(Loc.F("SyncedWithTheRadio",PlaylistLabel(saved),Format.Count(saved.Total)));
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
