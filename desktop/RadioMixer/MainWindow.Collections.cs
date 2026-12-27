using System.Windows.Automation;
using System.Windows.Data;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // Let the heart respond immediately, but never persist another request's
    // pending change when a concurrent like finishes or the window closes.
    private readonly Dictionary<long,bool> _tidalFavoriteInFlight=[];
    private bool IsSaved(Track track)
    {
        if(track.IsLocal)return false;
        if(TidalLinked && track.Id>0)
        {
            if(_tidalFavoriteInFlight.TryGetValue(track.Id,out bool pending))return pending;
            if(_tidalFavoriteIds.Contains(track.Id))return true;
        }
        return IsSpotifyFavorite(track);
    }
    private void UpdateCurrentFavoriteIcon()
    {
        bool show=!LocalOnly && CanFavorite && _current?.IsLocal!=true;
        HeroHeart.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        FooterHeart.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if(!show)return;
        bool saved=_current!=null&&IsSaved(_current);
        const string heart="M12 21L3 12C-3 5 6 -1 12 5C18 -1 27 5 21 12Z";
        string tip=FavoriteTooltip(saved);
        HeroHeart.Content=saved?Glyph(heart,21,20,"#FFFFFF"):Icon("heart",21,"#C0C0C0");
        HeroHeart.ToolTip=tip;
        FooterHeart.Content=saved?Glyph(heart,17,16,"#FFFFFF"):Icon("heart",17,"#C0C0C0");
        FooterHeart.ToolTip=tip;
    }
    private void UpdateTableFavoriteIcons(long? changedTrackId=null)
    {
        bool show=CanFavorite;
        if(_trackList?.ItemsSource is IEnumerable<TrackItem> rows)
        {
            if(changedTrackId is {} tid)
            {
                foreach(var row in rows)
                    if(row.Item.Id==tid)row.UpdateHeart(IsSaved(row.Item),show);
            }
            else
            {
                foreach(var row in rows)row.UpdateHeart(IsSaved(row.Item),show);
            }
        }
        if(changedTrackId is {} homeTid)
        {
            foreach(var row in _homeMixRows)
                if(row.Item.Id==homeTid)row.UpdateHeart(IsSaved(row.Item),show);
        }
        else
        {
            foreach(var row in _homeMixRows)row.UpdateHeart(IsSaved(row.Item),show);
        }
    }
    private void UpdateFavoriteIcon()
    {
        UpdateCurrentFavoriteIcon();
        UpdateTableFavoriteIcons();
    }
    internal void ToggleRowFavorite(Track t)=>Favorite(t);
    private void Favorite(Track t)
    {
        if(t.IsLocal)return;
        if(!TidalLinked && !SpotifyLinked)return;
        if(!TidalLinked && SpotifyLinked){ToggleSpotifyFavorite(t);return;}
        if(_tidal is not {} tidal)return;
        if(!TidalWritable)
        {
            if(SpotifyLinked){ToggleSpotifyFavorite(t);return;}
            RequestTidalAccess(()=>Favorite(t));return;
        }
        if(!t.IsResolved && SpotifyLinked)
        {
            if(FindSpotifyTrackInfo(t) is {} sp && _spotifyMatcher.TryGetCachedTidalMatch(sp,out var cached) && cached is {Id:>0})
                t=cached;
            else {ToggleSpotifyFavorite(t);return;}
        }
        if(t.Id<=0 || _tidalFavoriteInFlight.ContainsKey(t.Id))return;
        bool hadTidal=_tidalFavoriteIds.Contains(t.Id);
        bool wantLiked=!IsSaved(t);
        bool exists=!wantLiked;
        _tidalFavoriteInFlight.Add(t.Id,wantLiked);
        UpdateCurrentFavoriteIcon();
        UpdateTableFavoriteIcons(t.Id);
        int rev=_tidalRevision;
        int? syncSpotify=SpotifyLinked?_spotifyRevision:null;
        Run(async()=>{
            _tidalFavoriteWriteCount++;
            _tidalFavoriteMutationVersion++;
            try
            {
                await tidal.SetTidalFavorite(t.Id,wantLiked,Life);
                if(_shutting || rev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                _tidalFavoriteMutationVersion++;
                var favorite=exists?t:t with { AddedAt=DateTimeOffset.UtcNow };
                if(exists)
                {
                    _tidalFavoriteIds.Remove(t.Id);
                    _tidalFavoriteTracks.RemoveAll(x=>x.Id==t.Id);
                    _tidalFavoritesTotal=_tidalFavoritesHydrated ? _tidalFavoriteTracks.Count :
                        Math.Max(_tidalFavoriteTracks.Count,_tidalFavoritesTotal-(hadTidal?1:0));
                    if(hadTidal && _tidalFavoritesReportedTotal>0)_tidalFavoritesReportedTotal--;
                }
                else
                {
                    _tidalFavoriteIds.Add(t.Id);
                    if(_tidalFavoriteTracks.All(x=>x.Id!=t.Id))_tidalFavoriteTracks.Insert(0,favorite);
                    _tidalFavoritesTotal=_tidalFavoritesHydrated ? _tidalFavoriteTracks.Count :
                        Math.Max(_tidalFavoritesTotal+1,_tidalFavoriteTracks.Count);
                    if(_tidalFavoritesReportedTotal>0)_tidalFavoritesReportedTotal++;
                }
                if(exists && _playbackOrigin?.Kind==ListKind.Favorites)
                    RefreshPlayingPlaylist(CurrentTidalFavoritesMix());
                SaveTidalCacheSoon();
                Run(()=>SyncTidalTrackToMirrorAsync("favorites",Mix.FavoritesMirrorTitle,t,exists),true);
                if(_page==Page.Playlist && _activeList is { Kind: ListKind.Favorites } fav)
                {
                    if(_tidalFavoritesHydrated)
                    {
                        _activeList=CurrentTidalFavoritesMix();
                    }
                    else
                    {
                        var tracks=fav.Tracks.ToList();
                        if(exists)tracks.RemoveAll(x=>x.Id==t.Id);
                        else if(tracks.All(x=>x.Id!=t.Id))tracks.Insert(0,favorite);
                        _activeList=fav with { Tracks=tracks, Total=Math.Max(tracks.Count, _tidalFavoritesTotal) };
                    }
                    DrawList(_activeList);
                }
                else if(_page==Page.Library)LibraryPage();
                if(syncSpotify==_spotifyRevision && SpotifyLinked)
                    ToggleSpotifyFavorite(t,forceWantLiked:wantLiked,tidalAlreadyUpdated:true);
                else
                    Notify(exists?Loc.T("RemovedFromTidalFavorites"):Loc.T("SavedToTidalFavorites"));
            }
            catch(Exception ex)
            {
                if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                {
                    _tidalFavoriteInFlight.Remove(t.Id);
                    UpdateCurrentFavoriteIcon();
                    UpdateTableFavoriteIcons(t.Id);
                    RefreshSidebar();
                    if(_page==Page.Library)LibraryPage();
                }
                if(!_shutting)Notify(Friendly.Error(ex));
            }
            finally
            {
                if(rev==_tidalRevision && ReferenceEquals(tidal,_tidal))
                {
                    _tidalFavoriteInFlight.Remove(t.Id);
                    _tidalFavoriteWriteCount=Math.Max(0,_tidalFavoriteWriteCount-1);
                }
            }
        });
    }
    private void FavoriteClick(object s,RoutedEventArgs e){if(_current!=null)Favorite(_current);}
    private void CurrentOptions(object s,RoutedEventArgs e){if(_current!=null)TrackMenu(HeroMore,_current,false);}
    private void SaveCurrentClick(object s,RoutedEventArgs e){if(_current!=null)AddToList(_current);}
    internal void TrackMenu(MenuAnchor anchor,Track t,bool inTable=true)
    {
        if(inTable && SelectedGroup(t) is {} selected)
        {
            if(selected.Any(row=>row.IsLocal))
            {
                var options=new List<(string,string,Action)>();
                if(!GameAudio)options.Add(("list-plus",Loc.T("LocalAddToQueue"),()=>EnqueueLocalSelection(selected)));
                if(_page==Page.LocalFiles)options.Add(("circle-minus",Loc.T("LocalRemove"),()=>RemoveLocalTracks(selected)));
                if(options.Count>0)Menu(anchor,options.ToArray());
                return;
            }
            Menu(anchor,("circle-plus",Loc.F("AddSelectedTracks",Format.Count(selected.Count)),()=>ChooseBatchPlaylist(selected)));
            return;
        }
        List<(string,string,Action)> items=[];
        if(t.IsLocal)
        {
            if(!t.Unavailable)
            {
                if(!GameAudio)items.Add(("list-plus",Loc.T("LocalAddToQueue"),()=>AddToList(t)));
                items.Add(("folder-open",Loc.T("LocalShowFolder"),()=>ShowLocalFile(t)));
            }
            if(_page!=Page.Queue || !inTable)items.Add(("circle-minus",Loc.T("LocalRemove"),()=>RemoveLocalTracks([t])));
        }
        else
        {
            items.Add(("circle-plus",Loc.T("AddToPlaylist"),()=>AddToList(t)));
            if(t.AlbumId>0)items.Add(("disc-3",Loc.T("OpenAlbum"),()=>ShowTrackAlbum(t)));
            items.Add(("search",Loc.T("SearchForArtist"),()=>SearchForArtist(t)));
        }
        if(!LocalOnly && !t.IsLocal && !string.IsNullOrEmpty(t.SpotifyUri) && Format.ParseSpotifyTrackId(t.SpotifyUri) is {Length:22} spTid)
            items.Add(("external-link",Loc.T("OpenInSpotify"),()=>Safe(()=>OpenValidatedSpotifyUrl($"https://open.spotify.com/track/{spTid}"))));
        if(inTable && _page==Page.Playlist && _activeList is {} mix && Editable(mix))
        {
            if(mix.Kind==ListKind.Mixer && mix.Tracks.Count>1)items.Add(("arrow-up-down",Loc.T("MoveToPosition"),()=>Prompt(Loc.T("MoveTrack"),
                Loc.F("MoveTrackPrompt",mix.Tracks.Count,t.Title),(mix.Tracks.FindIndex(item=>item.Id==t.Id)+1).ToString(),Loc.T("Move"),value=>{
                    if(!int.TryParse(value,out int n)||n<1||n>mix.Tracks.Count){Notify(Loc.T("ChooseAPositionInTheList"));return;}
                    MoveTrack(mix,t,n-1);
                },5)));
            string removeLabel=mix.Kind==ListKind.Personal?Loc.T("RemoveFromTidalPlaylist"):
                mix.Kind==ListKind.SpotifyPlaylist?Loc.T("RemoveFromSpotifyPlaylist"):Loc.T("RemoveFromPlaylist");
            items.Add(("minus-circle",removeLabel,
                ()=>Confirm(Loc.T("RemoveTrack"),Loc.F("ConfirmTrackRemoval",t.Title,mix.Title),Loc.T("Remove"),()=>ChangeTrack(mix,t,true))));
        }
        if(inTable && _page==Page.Queue)items.Add(("list-minus",Loc.T("RemoveFromQueue"),()=>RemoveFromQueue(t)));
        Menu(anchor,items.ToArray());
    }
    private void RemoveFromQueue(Track t)
    {
        int index=_queue.FindIndex(x=>ReferenceEquals(x,t));
        if(index<0)index=_queue.FindIndex(x=>x.Id==t.Id);
        if(index<0)return;
        bool wasCurrent=index==_queueIndex;
        _queueTrimmed=true;
        _queue.RemoveAt(index);
        if(index<=_queueIndex)_queueIndex--;
        if(GameIntegrationEnabled && _awaitingGame!=null && index==0){NewPlayRequest();NowPlaying(true);Notify(Loc.T("TransferToGameCanceled"));}
        else if(wasCurrent)NowPlaying(true);
        if(_page==Page.Queue)QueuePage();
    }
    internal void AddToList(Track t)
    {
        if(t.IsLocal){AddToQueue(t);return;}
        var list=V();
        var summary=GridOf("50 *").Put(list);
        new AlbumArt(t.Cover,40,5){HorizontalAlignment=HorizontalAlignment.Left}.Put(summary);
        V(Text(t.Title,13.5,"Text",650).Tip(t.Title),Text(t.Artist,12,"Muted").Tip(t.Artist).Spaced(0,2))
            .Put(summary,1).VerticalAlignment=VerticalAlignment.Center;
        Line().Spaced(0,12,0,12).Put(list);
        if(!_api.SignedIn && !TidalLinked && !SpotifyLinked)
        {
            Paragraph(Loc.T("LinkAccountForPlaylists")).Spaced(0,0,0,16).Put(list);
            ActionButton(Loc.T("SignIn"),()=>{EndDialog();Account();},"user-round","Text").Put(list);
        }
        else
        {
            PlaylistChoices(t,list);
            return;
        }
        Modal(Loc.T("AddTrack"),list);
    }
    private static Button CollectionAction(string label,Action action,string icon,string tone="Input")
    {
        var button=ActionButton(Loc.T(label),action,icon,tone,35);
        button.Padding=new Thickness(10,0,10,0);
        return button;
    }
    private void MoveTrack(Mix list,Track song,int index)=>Run(async()=>{
        int revision=_profileRevision;
        var result=await _api.Reorder(list,song.Id,index,Life);
        if(revision!=_profileRevision)return;
        CacheMix(result);ShowStations();
        if(_page==Page.Playlist&&_activeList?.Id==list.Id)
        {
            CancelView();_activeList=result;DrawList(result);
            if(_trackList is {} table && table.Items.OfType<TrackItem>().FirstOrDefault(r=>r.Item.Id==song.Id) is {} selected)
            {
                table.SelectedItem=selected;
                _=Dispatcher.InvokeAsync(()=>table.ScrollIntoView(selected),System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
        }
        if(_page==Page.Library)LibraryPage();
        Notify(Loc.T("TrackOrderSaved"));
    });
    private void OpenById()
    {
        if(Store.RequiresProfile && !_api.SignedIn){Account();return;}
        Prompt(Loc.T("OpenById"),Loc.T("StationIdHint"),"",Loc.T("Open"),id=>{
            if(Format.IsAppleMusicPrivateLibraryUrl(id))
            {
                Notify(Loc.T("AppleMusicPrivatePlaylistHint"));
                return;
            }
            if(Format.TryParseAppleMusicPlaylistUrl(id,out var amStorefront,out var amPlaylistId,out _))
            {
                OpenList(new Mix(AppleMusicListId(amStorefront,amPlaylistId),Loc.T("AppleMusicPlaylist"),"",0,[],ListKind.AppleMusicPlaylist));
                return;
            }
            if(Format.ParseSpotifyPlaylistId(id) is {Length:22} spPid)
            {
                if(!SpotifyLinked){Notify(Loc.T("LinkSpotifyToImport"));return;}
                OpenList(new Mix(spPid,Loc.T("SpotifyPlaylist"),"",0,[],ListKind.SpotifyPlaylist));
                return;
            }
            if(Store.RequiresProfile && !_api.SignedIn){Account();return;}
            if(MixerApi.PublicPlaylistId(id,out var guid))
            {
                Run(async()=>{
                    var api=_api;
                    var item=await api.PublicPlaylist(guid,Life,metadataOnly:true);
                    if(ReferenceEquals(api,_api))OpenList(item);
                });
                return;
            }
            if(!Format.MixerId(id)){Notify(Loc.T("EnterAnIdStartingWithRm"));return;}
            var match=AvailableLists().FirstOrDefault(m=>m.Id==id);
            OpenList(match??new Mix(id,id,"",0,[]));
        },512);
    }
    private void NewPlaylist(Track? add,bool onTidal=false)
    {
        if(add is {Id:<=0} && (onTidal || _api.SignedIn))
        {
            Run(async()=>
            {
                if(await CatalogPlaylistTracks([add]) is [var resolved])NewPlaylist(resolved,onTidal);
            });
            return;
        }
        if(onTidal)
        {
            if(_tidal is not { SignedIn: true } tidal){Account();return;}
            if(!tidal.WriteEnabled){RequestTidalAccess(()=>NewPlaylist(add,true));return;}
            Prompt(Loc.T("NewPlaylistOnTidal"),Loc.T("PlaylistName"),"",Loc.T("CreateOnTidal"),name=>Run(async()=>{
                int trev=_tidalRevision;
                var saved=await tidal.CreateTidalPlaylist(name,add==null?null:[add],Life);
                if(trev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                var initialTracks=new List<Track>();
                if(add!=null)
                {
                    // This is a new playlist entry, independent of the source list.
                    var addedAt=saved.Tracks.FirstOrDefault(x=>x.Id==add.Id)?.AddedAt??DateTimeOffset.UtcNow;
                    initialTracks.Add(add with { AddedAt=addedAt });
                }
                var covers=ExtractCovers(initialTracks,saved.Cover);
                var ready=saved with { Tracks=initialTracks, Cover=covers.FirstOrDefault()??saved.Cover, Covers=covers, Total=initialTracks.Count };
                _tidalLibrary.Insert(0,ready);
                _tidalHydratedIds.Add(ready.Id);
                if(ready.Tracks.Count>0)
                {
                    _tidalReportedTotals[ready.Id]=ready.Tracks.Count;
                    _tidalLatestProviderTotals[ready.Id]=ready.Tracks.Count;
                }
                SaveTidalCacheSoon();
                if(_page==Page.Library)LibraryPage();
                Notify(Loc.F("TidalPlaylistCreated",name));
            }));
            return;
        }
        if(!_api.SignedIn)
        {
            if(SpotifyLinked){NewSpotifyPlaylist(add);return;}
            Account();return;
        }
        Prompt(Loc.T("NewPlaylist"),Loc.T("PlaylistName"),"",Loc.T("Create"),name=>Run(async()=>{
            int revision=_profileRevision;
            var saved=await _api.Create(name,add==null?null:[add],Life);
            if(_shutting || revision!=_profileRevision)return;
            _library.Insert(0,saved);
            RefreshSidebar();
            if(_page==Page.Library)LibraryPage();
            else if(_page==Page.Stations)StationsPage();
            Notify(Loc.F("PlaylistCreated",name));
        }));
    }
    private void ListMenu(MenuAnchor anchor,Mix m,bool includePin=true)
    {
        if(m.Id==LocalStationId)
        {
            if(Store.IsStationDisabled(m.Id))DisabledStationMenu(anchor,m.Id,LocalStationName);
            else StationMenu(anchor,m.Id);
            return;
        }
        List<(string,string,Action)> items=[("list-music",Loc.T("Open"),()=>OpenList(m))];
        if(includePin && CanPinPlaylist(m))
        {
            var owner=(_profileRevision,_tidalRevision,_spotifyRevision);
            bool pinned=IsPlaylistPinned(m);
            items.Add((pinned?"pin-off":"pin",Loc.T(pinned?"UnpinPlaylist":"PinPlaylist"),()=>
            {
                if(owner==(_profileRevision,_tidalRevision,_spotifyRevision) && pinned==IsPlaylistPinned(m))
                    TogglePlaylistPin(m);
            }));
        }
        AddPlaylistFolderActions(items,m);
        if(m.Kind is ListKind.Personal or ListKind.Favorites)
        {
            if(_api.SignedIn)StationAction(items,m);
            if(AppleMusicLinkOf(m) is {} amPersonalLink)
            {
                items.Add(("refresh-cw",Loc.T("SyncFromAppleMusic"),()=>SyncAppleMusicAccountLinkNow(m)));
                items.Add(("external-link",Loc.T("OpenInAppleMusic"),()=>Safe(()=>OpenValidatedAppleMusicUrl(amPersonalLink.Url))));
                items.Add(("unlink",Loc.T("UnlinkAppleMusicSync"),()=>UnbindAppleMusicAccountLink(m)));
            }
            CloneAction(items,m);
            if(CanEditPersonal(m) && TidalWritable && _tidal is {} tidal)
            {
                items.Add(("pencil",Loc.T("RenameOnTidal"),()=>Prompt(Loc.T("RenameTidalPlaylist"),Loc.T("NewName"),m.Title,Loc.T("Save"),value=>Run(async()=>{
                    int trev=_tidalRevision;
                    var saved=await tidal.RenameTidalPlaylist(m.Id,value,Life);
                    if(trev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                    var merged=m with { Title=saved.Title };
                    CacheMix(merged);
                    SaveTidalCacheSoon();
                    Run(()=>SyncTidalRenameToMirrorAsync(m.Id,m.Title,saved.Title),true);
                    if(_page==Page.Library)LibraryPage();
                    if(_page==Page.Playlist && _activeList?.Id==m.Id){CancelView();_activeList=merged;DrawList(merged);}
                    Notify(Loc.T("TidalPlaylistNameUpdated"));
                }))));
                items.Add(("trash-2",Loc.T("DeleteFromTidal"),()=>Confirm(Loc.T("DeleteTidalPlaylist"),Loc.F("ConfirmTidalPlaylistDeletion",m.Title),Loc.T("Delete"),()=>Run(async()=>{
                    int trev=_tidalRevision;
                    await tidal.DeleteTidalPlaylist(m.Id,Life);
                    if(trev!=_tidalRevision || !ReferenceEquals(tidal,_tidal))return;
                    _tidalLibrary.RemoveAll(x=>x.Id==m.Id);
                    _tidalHydratedIds.Remove(m.Id);
                    _tidalReportedTotals.Remove(m.Id);
                    _tidalLatestProviderTotals.Remove(m.Id);
                    _tidalLatestRevisions.Remove(m.Id);
                    _tidalCustomCoverIds.Remove(m.Id);
                    _tidalZeroReportedIds.Remove(m.Id);
                    SaveTidalCacheSoon();
                    Navigate(Page.Library);Notify(Loc.T("TidalPlaylistDeleted"));
                }))));
            }
            Menu(anchor,items.ToArray());
            return;
        }
        if(m.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist)
        {
            if(GameIntegrationEnabled && _api.SignedIn)SpotifyStationAction(items,m);
            if(AppleMusicLinkOf(m) is {} amSpotifyLink)
            {
                items.Add(("refresh-cw",Loc.T("SyncFromAppleMusic"),()=>SyncAppleMusicAccountLinkNow(m)));
                items.Add(("external-link",Loc.T("OpenInAppleMusic"),()=>Safe(()=>OpenValidatedAppleMusicUrl(amSpotifyLink.Url))));
                items.Add(("unlink",Loc.T("UnlinkAppleMusicSync"),()=>UnbindAppleMusicAccountLink(m)));
            }
            CloneAction(items,m);
            if(m.Kind==ListKind.SpotifyPlaylist && IsValidSpotifyBase62Id(m.Id))
                items.Add(("external-link",Loc.T("OpenInSpotify"),()=>Safe(()=>OpenValidatedSpotifyUrl($"https://open.spotify.com/playlist/{m.Id}"))));
            Menu(anchor,items.ToArray());
            return;
        }
        if(m.Kind==ListKind.AppleMusicPlaylist && TrySplitAppleMusicListId(m.Id,out var amSf,out var amPid))
        {
            string amUrl=$"https://music.apple.com/{amSf}/playlist/{amPid}";
            if(GameIntegrationEnabled && _api.SignedIn)
            {
                if(FindMirroredAppleMusicMixerId(amSf,amPid) is {} amStation && OnWheel(amStation))
                {
                    items.Add(("radio",Loc.T("ManageRadio"),StationCommand(()=>Navigate(Page.Stations))));
                    items.Add(("refresh-cw",Loc.T("SyncFromAppleMusic"),StationCommand(()=>MirrorAppleMusicToRadio(amSf,amPid,amUrl,forceResync:true))));
                }
                else items.Add(("radio",Loc.T("AddToRadio"),StationCommand(()=>MirrorAppleMusicToRadio(amSf,amPid,amUrl))));
            }
            if(TidalLinked && TidalWritable)
                items.Add(("refresh-cw",Loc.F("AppleMusicSyncToProvider","TIDAL"),()=>SyncAppleMusicPlaylistToAccount(amSf,amPid,amUrl,m.Title,toTidal:true)));
            if(SpotifyLinked)
                items.Add(("refresh-cw",Loc.F("AppleMusicSyncToProvider","Spotify"),()=>SyncAppleMusicPlaylistToAccount(amSf,amPid,amUrl,m.Title,toTidal:false)));
            if(_api.SignedIn && !Store.IsPersonal)
                items.Add(("import",Loc.T("ImportToLibrary"),()=>ImportDialog(null,amUrl)));
            items.Add(("external-link",Loc.T("OpenInAppleMusic"),()=>Safe(()=>OpenValidatedAppleMusicUrl(amUrl))));
            Menu(anchor,items.ToArray());
            return;
        }
        if(m.Kind==ListKind.PublicPlaylist && _api.SignedIn && _api.CanSearchCatalog)StationAction(items,m);
        CloneAction(items,m);
        if(CanUseStation(m))
        {
            if(OnWheel(m.Id))items.Add(("radio",Loc.T("ManageStation"),StationCommand(()=>Navigate(Page.Stations))));
            else items.Add(("radio",Loc.T("AddToRadio"),StationCommand(()=>AddStation(m))));
        }
        if(m.Kind==ListKind.Mixer)
        {
            if(AppleMusicSourceOf(m.Id) is {} amStationSrc)
            {
                items.Add(("refresh-cw",Loc.T("SyncFromAppleMusic"),()=>Run(()=>PollLinkedAppleMusicStationAsync(m.Id,amStationSrc,Life,force:true))));
                if(TidalLinked && TidalWritable)
                    items.Add(("copy",Loc.F("AppleMusicSyncToProvider","TIDAL"),()=>SyncAppleMusicPlaylistToAccount(amStationSrc.Storefront,amStationSrc.PlaylistId,amStationSrc.Url,m.Title,toTidal:true)));
                if(SpotifyLinked)
                    items.Add(("copy",Loc.F("AppleMusicSyncToProvider","Spotify"),()=>SyncAppleMusicPlaylistToAccount(amStationSrc.Storefront,amStationSrc.PlaylistId,amStationSrc.Url,m.Title,toTidal:false)));
                items.Add(("external-link",Loc.T("OpenInAppleMusic"),()=>Safe(()=>OpenValidatedAppleMusicUrl(amStationSrc.Url))));
                items.Add(("unlink",Loc.T("UnlinkAppleMusicSync"),()=>UnbindAppleMusicSource(m.Id)));
            }
            items.Add(("copy",Loc.T("CopyPlaylistId"),()=>CopyId(m.Id)));
        }
        if(Editable(m))
        {
            items.Add(("pencil",Loc.T("Rename"),()=>Prompt(Loc.T("RenamePlaylist"),Loc.T("NewName"),m.Title,Loc.T("Save"),value=>Run(async()=>{
                int revision=_profileRevision;
                var saved=await _api.Change(m.Id,value,null,false,Life);
                if(revision!=_profileRevision)return;
                bool prefsChanged=false;
                if(Store.Prefs.StationSources.TryGetValue(m.Id,out var ts) && ts!=null && !ts.CustomTitle)
                {
                    Store.Prefs.StationSources[m.Id]=ts with { CustomTitle=true };
                    prefsChanged=true;
                }
                if(Store.Prefs.SpotifySources.TryGetValue(m.Id,out var ss) && ss!=null && !ss.CustomTitle)
                {
                    Store.Prefs.SpotifySources[m.Id]=ss with { CustomTitle=true };
                    prefsChanged=true;
                }
                if(Store.Prefs.AppleMusicSources.TryGetValue(m.Id,out var ams) && ams!=null && !ams.CustomTitle)
                {
                    Store.Prefs.AppleMusicSources[m.Id]=ams with { CustomTitle=true };
                    prefsChanged=true;
                }
                if(prefsChanged)Store.SavePreferences();
                if(GameIntegrationEnabled && OnWheel(saved.Id))PresentStation(saved);
                else{CacheMix(saved);ShowStations();}
                if(_page==Page.Library)LibraryPage();
                if(_page==Page.Playlist && _activeList?.Id==m.Id){CancelView();_activeList=saved;DrawList(saved);}Notify(Loc.T("NameUpdated"));
            }))));
            items.Add(("import",Loc.T("ImportTracks"),()=>ImportDialog(m)));
            int ownerRevision=_profileRevision;
            items.Add(("trash-2",Loc.T("DeletePlaylist"),()=>
            {
                if(ownerRevision!=_profileRevision || !Editable(m))return;
                Confirm(Loc.T("DeletePlaylist"),Loc.F("ConfirmPlaylistDeletion",m.Title),Loc.T("Delete"),()=>
                {
                    if(ownerRevision==_profileRevision)Run(()=>DeleteMixerPlaylistAsync(m.Id));
                });
            }));
        }
        if(m.Kind==ListKind.PublicPlaylist)items.Add(("import",Loc.T("ImportToLibrary"),()=>ImportDialog(null,"https://tidal.com/browse/playlist/"+m.Id)));
        Menu(anchor,items.ToArray());
    }
    private async Task DeleteMixerPlaylistAsync(string id)
    {
        var api=_api;
        int revision=_profileRevision;
        // A station source must not be bound to this ID while DELETE is pending.
        // Only a confirmed deletion of an owned, independent ONDA playlist can
        // invalidate a direct reference, even if game integration is currently off.
        if(_shutting || !OwnRadioList(id) || IsRadioCopy(id) || !_playlistWrites.Add((api,id)))return;
        try{await api.Delete(id,Life);}
        finally{_playlistWrites.Remove((api,id));}
        if(_shutting || revision!=_profileRevision || !ReferenceEquals(api,_api) || IsRadioCopy(id))return;
        _library.RemoveAll(x=>x.Kind==ListKind.Mixer && x.Id==id);
        _stationData.Remove(id);
        Store.Snapshot.Remove(id);
        if(Store.Prefs.AppleMusicSources.Remove(id))
            Safe(Store.SavePreferences);
        var notice=Loc.T("PlaylistDeleted");
        bool active=Store.Stations.Any(s=>s.Id==id);
        if(active || Store.IsStationDisabled(id))
        {
            try
            {
                lock(_prefsPersistGate)
                {
                    _prefsSaveGen++;
                    if(active)Store.SaveConfig(stations:Store.Stations.Where(s=>s.Id!=id).ToList());
                    if(Store.Prefs.LastMode==id)Store.Prefs.LastMode="";
                    Store.Prefs.DisabledStations.RemoveAll(s=>s.Id==id);
                    Store.SavePreferences();
                }
            }
            catch(Exception ex) when(ex is HumanError or IOException or UnauthorizedAccessException)
            {
                // The server deletion succeeded. A local save conflict must
                // leave the externally edited file untouched and be reported.
                notice+=" "+(!GameIntegrationEnabled && Store.InvalidConfig && ex is HumanError
                    ? Loc.T("InvalidConfiguration") : Friendly.Error(ex));
            }
        }
        ShowStations();
        Navigate(Page.Library);
        Notify(notice);
    }
    private void CopyId(string id)=>Safe(()=>{Clipboard.SetText(id);Notify(Loc.T("PlaylistIdCopied"));});
    private void ImportDialog()=>ImportDialog(null);
    private void ImportDialog(Mix? existing,string link="",bool autoAddToRadio=false)
    {
        if(!_api.SignedIn||Store.IsPersonal){Account();return;}
        bool radioImport=autoAddToRadio && GameIntegrationEnabled;
        var source=new TextBox{MaxLength=2000,Text=link};
        var name=new TextBox{MaxLength=120};
        System.Windows.Automation.AutomationProperties.SetName(source,Loc.T("ImportUrlHint"));
        System.Windows.Automation.AutomationProperties.SetName(name,Loc.T("PlaylistName"));
        var nameField=V(Text(Loc.T("Name"),12.5,"Muted",550).Spaced(0,14,0,6),name);
        var pick=existing;
        string? syncAccountTarget=null;
        void Follow()
        {
            if(!GameIntegrationEnabled || pick!=null || syncAccountTarget!=null)return;
            if(Format.IsAppleMusicPrivateLibraryUrl(source.Text))
            {
                Notify(Loc.T("AppleMusicPrivatePlaylistHint"));
                return;
            }
            if(Format.TryParseAppleMusicPlaylistUrl(source.Text,out var amSf,out var amPid,out var amUrl))
            {
                EndDialog();
                MirrorAppleMusicToRadio(amSf,amPid,amUrl);
                return;
            }
            if(Format.ParseSpotifyPlaylistId(source.Text) is {Length:22} spId)
            {
                if(!SpotifyLinked){Notify(Loc.T("LinkSpotifyToImport"));return;}
                EndDialog();
                MirrorSpotifyListToRadio(new Mix(spId,Loc.T("SpotifyPlaylist"),"",0,[],ListKind.SpotifyPlaylist));
                return;
            }
            if(!MixerApi.PublicPlaylistId(source.Text,out var guid))return;
            EndDialog();
            MirrorTidalListToRadio(new Mix(guid,Loc.T("TidalPlaylist"),"",0,[],ListKind.PublicPlaylist));
        }
        Action? showFollow=null;
        var destination=GridOf("20 * 20");
        Icon("list-music",16,"Muted").Put(destination);
        var label=Text("",13,"Text",600).Spaced(8,0,8).Put(destination,1);
        Icon("chevron-down",16,"Muted").Put(destination,2);
        var choose=ButtonOf(destination);
        choose.Height=38;
        choose.Background=BrushFor("Input");
        choose.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        void SetMix(Mix? m,string? targetProvider=null)
        {
            pick=m;
            syncAccountTarget=m==null ? targetProvider : null;
            label.Text=m?.Title ?? (syncAccountTarget switch
            {
                "tidal"=>Loc.F("AppleMusicSyncToProvider","TIDAL"),
                "spotify"=>Loc.F("AppleMusicSyncToProvider","Spotify"),
                _=>Loc.T("CreateANewPlaylist")
            });
            choose.Tip(Loc.T("Destination")+" · "+label.Text);
            nameField.Visibility=m==null?Visibility.Visible:Visibility.Collapsed;
            showFollow?.Invoke();
        }
        choose.Click+=(_,_)=>{
            var options=new List<(string,string,Action)>{("plus",Loc.T("CreateANewPlaylist"),()=>SetMix(null,null))};
            if(TidalLinked && TidalWritable)
                options.Add(("refresh-cw",Loc.F("AppleMusicSyncToProvider","TIDAL"),()=>SetMix(null,"tidal")));
            if(SpotifyLinked)
                options.Add(("refresh-cw",Loc.F("AppleMusicSyncToProvider","Spotify"),()=>SetMix(null,"spotify")));
            options.AddRange(_library.Where(m=>!IsRadioCopy(m.Id)).Select(m=>("list-music",m.Title,(Action)(()=>SetMix(m,null)))));
            Menu(choose,options.ToArray());
        };
        var view=V(Paragraph(Loc.T("ImportUrlHint")).Spaced(0,0,0,8),
            source,Text(Loc.T("Destination"),12.5,"Muted",550).Spaced(0,14,0,6),choose,nameField);
        var submit=CollectionAction(radioImport?"AddToRadio":"Import",()=>{
            var raw=source.Text.Trim();
            string? customName=pick==null&&name.Text.Trim().Length>0?name.Text.Trim():null;
            if(Format.IsAppleMusicPrivateLibraryUrl(raw))
            {
                Notify(Loc.T("AppleMusicPrivatePlaylistHint"));
                return;
            }
            if(Format.TryParseAppleMusicPlaylistUrl(raw,out var amSf,out var amPid,out var amUrl))
            {
                EndDialog();
                if(radioImport && pick==null && syncAccountTarget==null)
                    MirrorAppleMusicToRadio(amSf,amPid,amUrl,forceResync:false,customTitle:customName);
                else
                    StartAppleMusicImport(amSf,amPid,amUrl,pick,customName,syncAccountTarget,radioImport);
                return;
            }
            if(syncAccountTarget!=null)
            {
                Notify(Loc.T("AppleMusicAccountSyncOnlyForAppleMusic"));
                return;
            }
            if(Format.ParseSpotifyPlaylistId(raw) is {Length:22} spPlaylistId)
            {
                if(!SpotifyLinked){Notify(Loc.T("LinkSpotifyToImport"));return;}
                EndDialog();
                if(radioImport && pick==null)
                    MirrorSpotifyListToRadio(new Mix(spPlaylistId,customName??Loc.T("SpotifyPlaylist"),"",0,[],ListKind.SpotifyPlaylist));
                else
                    StartSpotifyPlaylistImport(spPlaylistId,pick,customName,radioImport);
                return;
            }
            if(radioImport && pick==null && _api.CanSearchCatalog && MixerApi.PublicPlaylistId(raw,out var publicGuid))
            {
                EndDialog();
                MirrorTidalListToRadio(new Mix(publicGuid,customName??Loc.T("TidalPlaylist"),"",0,[],ListKind.PublicPlaylist));
                return;
            }
            if(!Uri.TryCreate(raw,UriKind.Absolute,out var uri) || uri.Scheme!="https" || uri.UserInfo!="" ||
                uri.Host is not ("tidal.com" or "www.tidal.com" or "listen.tidal.com" or "www.youtube.com" or "youtube.com" or "music.youtube.com" or "m.youtube.com" or "youtu.be"))
            {Notify(Loc.T("InvalidImportUrl"));return;}
            EndDialog();StartImport(raw,pick?.Id,customName,radioImport);
        },radioImport?"radio":"import","Signal");
        var actions=H(submit);
        if(GameIntegrationEnabled && !radioImport)
        {
            var follow=CollectionAction("AddToRadio",StationCommand(Follow),"radio","Text").Spaced(8).Put(actions);
            var hint=Paragraph(Loc.T("FollowPlaylistHint"),12.5,"Muted").Spaced(0,12,0,0).Put(view);
            showFollow=()=>
            {
                bool isTidalPublic=_api.CanSearchCatalog && MixerApi.PublicPlaylistId(source.Text,out _);
                bool isSpotifyPublic=Format.ParseSpotifyPlaylistId(source.Text).Length==22;
                bool isAppleMusicPublic=_api.CanSearchCatalog && Format.TryParseAppleMusicPlaylistUrl(source.Text,out _,out _,out _);
                follow.Visibility=hint.Visibility=GameIntegrationEnabled && pick==null && syncAccountTarget==null && (isTidalPublic || isSpotifyPublic || isAppleMusicPublic)
                    ? Visibility.Visible : Visibility.Collapsed;
            };
            source.TextChanged+=(_,_)=>showFollow?.Invoke();
        }
        SetMix(existing,null);
        actions.Spaced(0,18).Put(view);
        Modal(Loc.T(radioImport?"AddStation":"ImportPlaylist"),view,486);source.Focus();
    }
    private void StartImport(string url,string? id,string? name,bool autoAddToRadio=false)
    {
        var state=Paragraph(Loc.T("ReadingPlaylist"),14,"Text",600);
        var count=Paragraph(Loc.T("WaitingForTheServerToRespond"),13,"Muted").Spaced(0,6);
        var jobId="";
        var cancel=CollectionAction("CancelImport",EndDialog,"x");
        cancel.IsEnabled=false;
        var api=_api;
        var operation=CancellationTokenSource.CreateLinkedTokenSource(Life);_dialogTask=operation;
        var token=operation.Token;
        Modal(Loc.T("ImportTitle"),V(state,count,cancel.Spaced(0,18)),460,()=>{
            if(jobId!="")Run(async()=>{await api.Import(null,null,null,jobId,true,Life);},true);
        },dismissOnBackdrop:false);
        Run(async()=>{
            try
            {
                JobProgress job=await api.Import(url,name,id,null,false,token);
                jobId=job.JobId;cancel.IsEnabled=true;
                while(!token.IsCancellationRequested)
                {
                    count.Text=Loc.F("ImportSummary",job.Processed,job.Total,job.Matched,job.Failed);
                    state.Text=job.Status switch {"matching"=>Loc.T("FindingTracksInTheCatalog"),"saving"=>Loc.T("Saving"),"extracting"=>Loc.T("ReadingPlaylist"),_=>Loc.T("ImportProgress")};
                    if(job.Status is "done" or "failed" or "cancelled" or "completed")
                    {
                        jobId="";EndDialog();
                        if(job.Status is "done" or "completed")
                        {
                            await RefreshLibrary(_profileRevision);
                            if(autoAddToRadio && GameIntegrationEnabled)
                            {
                                string targetId=!string.IsNullOrEmpty(job.PlaylistId)?job.PlaylistId:(id??"");
                                var created=_library.FirstOrDefault(m=>m.Kind==ListKind.Mixer && m.Id==targetId);
                                if(created!=null && !OnWheel(created.Id))AddStation(created);
                            }
                            Notify(Loc.F("ImportCompleteFoundSkipped",Format.Count(job.Matched),job.Failed));
                        }
                        else Notify(job.Status=="cancelled"?Loc.T("ImportCanceled"):Loc.T("ImportFailure"));
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2.2),token);
                    job=await api.Import(null,null,null,jobId,false,token);
                }
            }
            catch(OperationCanceledException)when(token.IsCancellationRequested){}
            catch(Exception){if(!token.IsCancellationRequested){EndDialog();throw;}}
        });
    }
    private void StationsPage()
    {
        if(LocalOnly){DeviceRadioPage();return;}
        if(!GameIntegrationEnabled)
        {
            if(_page==Page.Stations)Navigate(Page.Library);
            return;
        }
        if(NeedsPlaybackConsent)
        {
            var area=Screen(Loc.T("Stations"),Loc.T("PersonalTidal"));
            Empty(Loc.T("UsePlaylistsOnTheRadio"),Loc.T("ConfirmRadioPermissions"),
                "radio",ActionButton(Loc.T("AuthorizeTidal"),RequestTidalAccess,"arrow-up-right","Text")).Put(area,0,1);
            return;
        }
        EnsureLocalIndex();
        _activeList=null;
        // A toggle, a reorder or a refresh can rebuild this page while the
        // listener is working on the last stations. Keep their place.
        double offset=OtherView.Content is Grid {Tag:Page.Stations} old ? FindScroll(old)?.VerticalOffset??0 : 0;
        bool startLibrary=Store.Stations.Count==0 && Store.Prefs.DisabledStations.Count==0 &&
            CanStartLibrary && !AccountPlaylists().Any();
        var toolbar=H();
        var adapt=new List<(double Minimum,Action<bool> SetWide)>();
        Button AddAction(string label,Action action,string icon,double minimum,string tone="Input")
        {
            var button=CollectionAction(label,action,icon,tone).Spaced(toolbar.Children.Count>0?7:0).Put(toolbar);
            button.ToolTip=Loc.T(label);
            if(minimum>0)
            {
                var caption=button.Content;
                var symbol=Icon(icon,17,"Text");
                adapt.Add((minimum,wide=>button.Content=wide?caption:symbol));
            }
            return button;
        }
        if(_api.SignedIn)
        {
            AddAction("OpenById",OpenById,"link-2",1000);
            if(SupportsLibraryImport)
                AddAction("NewStation",()=>NewPlaylist(null,false),"plus",440);
        }
        bool canAdd=Store.Stations.Count<16;
        var add=AddAction("AddStation",AddStationDialog,"radio",0,canAdd?"Text":"Input");
        add.IsEnabled=canAdd;
        if(!add.IsEnabled){add.ToolTip=Loc.T("WheelFull");ToolTipService.SetShowOnDisabled(add,true);}

        var page=Screen(Loc.T("Radio"),startLibrary?Loc.F("LibraryStartRadio",Loc.T("AddToRadio")):
            Loc.F("StationSummary",Store.Stations.Count),toolbar);
        page.Tag=Page.Stations;
        var table=GridOf("*","30 *").Put(page,0,1);
        var content=V();
        var scroll=Scroll(content).Put(table,0,1);
        if(offset>0)scroll.Loaded+=(_,_)=>scroll.ScrollToVerticalOffset(offset);

        // The header stays visible as the station list scrolls. Its width
        // follows the actual viewport, including when a scrollbar appears.
        const string columns="36 * 0 0 100 122 140 82 38";
        const double detailed=1020, full=735, medium=550;
        bool hasCounts=false,hasTimes=false;
        var header=GridOf(columns).Put(table);
        header.HorizontalAlignment=HorizontalAlignment.Left;
        header.SetBinding(WidthProperty,new Binding(nameof(ScrollViewer.ViewportWidth)){Source=scroll,Mode=BindingMode.OneWay});
        var rows=new List<Grid>{header};
        void Condense(double minimum,FrameworkElement label,FrameworkElement? replacement=null)
        {
            adapt.Add((minimum,wide=>{
                label.Visibility=wide?Visibility.Visible:Visibility.Collapsed;
                if(replacement!=null)replacement.Visibility=wide?Visibility.Collapsed:Visibility.Visible;
            }));
        }
        void ColumnLabel(int column,string name,string icon,double minimum)
        {
            var label=Text(Loc.T(name),11.5,"Muted",600).Put(header,column);
            label.HorizontalAlignment=HorizontalAlignment.Center;
            Condense(minimum,label,Icon(icon,15,"Muted").Tip(Loc.T(name)).Put(header,column));
        }
        void Statistic(Grid host,int column,string text)
        {
            bool heading=host==header;
            var value=Text(text,heading?11.5:12.5,"Muted",heading?600:500).Put(host,column);
            value.Typography.NumeralAlignment=FontNumeralAlignment.Tabular;
            value.HorizontalAlignment=HorizontalAlignment.Center;
            adapt.Add((detailed,wide=>value.Visibility=wide && (column==2?hasCounts:hasTimes)
                ? Visibility.Visible:Visibility.Collapsed));
        }
        var number=Text("#",11.5,"Muted",600).Put(header);
        number.HorizontalAlignment=HorizontalAlignment.Center;
        Condense(medium,number);
        Text(Loc.T("Station"),11.5,"Muted",600).Spaced(6).Put(header,1);
        Statistic(header,2,Loc.T("Tracks"));
        Statistic(header,3,Loc.T("Duration"));
        ColumnLabel(4,"InGame","gamepad-2",medium);
        ColumnLabel(5,"AtStartup","power",full);
        ColumnLabel(6,"Shuffle","shuffle",medium);
        ColumnLabel(7,"Order","arrow-up-down",medium);
        Line(1,"Subtle").Put(table).VerticalAlignment=VerticalAlignment.Bottom;

        void StationRow(Station? station,int position,bool disabled=false)
        {
            bool dj=station==null;
            string key=station?.Id??"DJ_MIXER";
            bool active=!disabled && Store.LastStation==key;
            bool local=key==LocalStationId;
            var mix=StationDisplayMix(key)??_library.FirstOrDefault(m=>m.Id==key);
            var linked=dj || local?null:LinkedPlaylist(key);
            string title=dj?Store.MainStation:mix!=null?PlaylistLabel(mix):disabled?Loc.T("Station"):StationTitle(key);
            int count=mix==null || dj ? -1 : StationDisplayCount(mix);
            string duration=dj ? "" : PlaylistDisplayDuration(mix,linked);
            hasCounts|=count>=0;
            hasTimes|=duration.Length>0;
            string detail=dj?Loc.T("DynamicMix"):count<0?Loc.T("Station"):Format.Count(count);
            string summary=duration.Length>0?detail+" · "+duration:detail;
            var row=GridOf(columns).SizeTo(double.NaN,58).Put(content);
            rows.Add(row);
            var index=Text(disabled?"—":(position+2).ToString("00"),12,"Muted",500).Put(row);
            index.HorizontalAlignment=HorizontalAlignment.Center;
            Condense(medium,index);

            var info=GridOf("52 *");
            var art=dj?Card(Logo(24,"Text"),2,"Input").SizeTo(42,42):MixArt(mix,42);
            art.HorizontalAlignment=HorizontalAlignment.Left;
            art.Put(info);
            var subtitle=Text(summary,12,"Muted").Spaced(0,3);
            if(count>=0)
            {
                // Keep a localized duration intact. When only the track count
                // fits, the full summary is still available on hover.
                subtitle.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
                double required=Math.Ceiling(subtitle.DesiredSize.Width)+2;
                bool separateColumns=false;
                bool isStoredSpotifyMirror=!local && OwnRadioList(key) && (Store.Prefs.SpotifySources.ContainsKey(key) || Store.Prefs.SpotifyMirrors.ContainsValue(key));
                bool isStoredTidalMirror=!local && OwnRadioList(key) && (Store.Prefs.StationSources.ContainsKey(key) || Store.Prefs.TidalMirrors.ContainsValue(key));
                bool isStoredAppleMusic=!local && OwnRadioList(key) && AppleMusicSourceOf(key)!=null;
                string provider=local?Loc.T("LocalRadioDevice"):linked switch
                {
                    {Kind:ListKind.SpotifyPlaylist,Owned:true}=>Loc.T("MySpotifyStation"),
                    {Kind:ListKind.SpotifyPlaylist,Owned:false}=>Loc.T("FollowedSpotifyStation"),
                    {Kind:ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist}=>"Spotify",
                    {Kind:ListKind.Personal,Owned:true}=>Loc.T("MyTidalStation"),
                    {Kind:ListKind.PublicPlaylist} or {Kind:ListKind.Personal,Owned:false}=>Loc.T("FollowedStation"),
                    {Kind:ListKind.AppleMusicPlaylist}=>"Apple Music",
                    not null=>"TIDAL",
                    _=>isStoredAppleMusic?"Apple Music":
                       isStoredSpotifyMirror || mix?.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist?"Spotify":
                       isStoredTidalMirror || mix?.Kind is ListKind.Personal or ListKind.Favorites or ListKind.PublicPlaylist?"TIDAL":"ONDA"
                };
                var compact=provider+" · "+detail;
                if(local || linked!=null)
                {
                    subtitle.Text=compact;
                    subtitle.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
                    required=Math.Ceiling(subtitle.DesiredSize.Width)+2;
                }
                void FitSummary()=>subtitle.Text=separateColumns?provider:
                    local || linked!=null?(subtitle.ActualWidth>=required?compact:local?detail:provider):
                    subtitle.ActualWidth>=required?summary:detail;
                adapt.Add((detailed,wide=>{separateColumns=wide;FitSummary();}));
                subtitle.SizeChanged+=(_,e)=>{if(e.WidthChanged)FitSummary();};
            }
            V(Text(title,13.5,disabled?"Muted":active?"Signal":"Text",650),subtitle)
                .Put(info,1).VerticalAlignment=VerticalAlignment.Center;
            var open=ButtonOf(info,()=>OpenStation(key),Loc.T("OpenPrefix")+title).Put(row,1);
            open.ToolTip=title+"\n"+summary+(dj?"":"\n"+(local?Loc.T("LocalRadioHint"):key));
            open.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            open.Padding=new Thickness(6,0,8,0);
            open.Height=54;
            Statistic(row,2,count<0?"—":count.ToString("N0",Loc.Culture));
            Statistic(row,3,duration.Length==0?"—":duration);

            if(dj)
            {
                var always=Text(Loc.T("AlwaysOn"),12,"Muted").Put(row,4);
                always.HorizontalAlignment=HorizontalAlignment.Center;
                Condense(full,always,Icon("infinity",17,"Muted").Tip(Loc.T("AlwaysOn")).Put(row,4));
                var auto=Text(Loc.T("Automatic"),12,"Muted").Put(row,6);
                auto.HorizontalAlignment=HorizontalAlignment.Center;
                Condense(medium,auto,Icon("infinity",17,"Muted").Tip(Loc.T("Automatic")).Put(row,6));
            }
            else
            {
                var toggle=Toggle(!disabled,value=>ToggleStationEnabled(key,value),
                    Loc.T(disabled?"EnableStationInGameAgain":"ToggleWheelStation")).Put(row,4);
                toggle.HorizontalAlignment=HorizontalAlignment.Center;
                toggle.Height=36;toggle.Width=48;
                if(disabled && !canAdd)
                {
                    toggle.IsEnabled=false;
                    toggle.ToolTip=Loc.T("ActiveStationLimit");
                    ToolTipService.SetShowOnDisabled(toggle,true);
                }
            }
            if(disabled)Text("—",12,"Muted").Put(row,5).HorizontalAlignment=HorizontalAlignment.Center;
            else
            {
                var label=Text(Loc.T(active?"Default":"Set"),12.5,active?"Text":"Muted",550).Spaced(6);
                Condense(full,label);
                var choose=ButtonOf(H(Icon(active?"circle-dot":"circle",18,active?"Signal":"Muted"),label),
                    ()=>SetDefault(key),Loc.T(active?"StartupStation":"UseAtStartup")).Put(row,5);
                choose.HorizontalAlignment=HorizontalAlignment.Center;
                choose.Padding=new Thickness(8,0,8,0);choose.Height=34;
            }
            if(station!=null)
            {
                bool shuffled=station.Shuffle;
                string ink=shuffled?"Signal":"Muted";
                var order=Text(Loc.T(shuffled?"Shuffle":"InOrder"),12.5,ink,550).Spaced(6);
                Condense(medium,order);
                var toggle=ButtonOf(H(Icon(shuffled?"shuffle":"list-ordered",16,ink),order),()=>{
                    if(!GameIntegrationEnabled)return;
                    if(disabled)Safe(()=>{Store.SetDisabledStationShuffle(key,!shuffled);StationsPage();});
                    else ToggleStationShuffle(key,!shuffled);
                },Loc.T(disabled?"ToggleShuffle":shuffled?"StationShuffleOnTip":"StationShuffleOffTip")).Put(row,6);
                toggle.HorizontalAlignment=HorizontalAlignment.Center;
                toggle.Padding=new Thickness(8,0,8,0);toggle.Height=34;
                if(!disabled)
                {
                    var up=IconButton("arrow-up",Loc.T("MoveUp"),()=>MoveStation(position,-1),16,32);
                    var down=IconButton("arrow-down",Loc.T("MoveDown"),()=>MoveStation(position,1),16,32);
                    up.IsEnabled=position>0;down.IsEnabled=position<Store.Stations.Count-1;
                    H(up,down).Put(row,7).HorizontalAlignment=HorizontalAlignment.Center;
                }
            }
            var options=IconButton("ellipsis",Loc.T("OptionsFor")+title,null,19,34).Put(row,8);
            void ShowOptions(MenuAnchor anchor)
            {
                if(disabled)DisabledStationMenu(anchor,key,title);
                else StationMenu(anchor,key);
            }
            options.Click+=(_,_)=>ShowOptions(options);
            open.MouseRightButtonUp+=(_,e)=>{e.Handled=true;ShowOptions(AtCursor(open));};
        }
        StationRow(null,-1);
        if(startLibrary)
        {
            Line(1,"Subtle").Put(content);
            LibraryStart(radio:true).Spaced(0,20,0,12).Put(content);
            var local=LocalStationChoice(inDialog:false).Put(content);
            local.MaxWidth=590;
        }
        for(int i=0;i<Store.Stations.Count;i++)StationRow(Store.Stations[i],i);
        if(Store.Prefs.DisabledStations.Count>0)
        {
            Line(1,"Subtle").Spaced(0,12,0,12).Put(content);
            Paragraph(Loc.T("DisabledHiddenOnTheRadioWheel"),12.5,"Muted",600).Spaced(6,0,6,6).Put(content);
            foreach(var station in Store.Prefs.DisabledStations)StationRow(station,-1,true);
        }

        // Reflow only when the viewport passes a breakpoint. Rows, focus and
        // artwork stay in place while either side panel is opened or closed.
        double previous=-1;
        void Fit(double width)
        {
            if(width<=0)return;
            foreach(var (minimum,update) in adapt)
                if(previous<0 || (previous>=minimum)!=(width>=minimum))update(width>=minimum);
            if(previous<0 || (previous>=detailed)!=(width>=detailed)
                || (previous>=full)!=(width>=full) || (previous>=medium)!=(width>=medium))
            {
                // In fullscreen distribute the extra width across the columns.
                static GridLength Star(double value=1)=>new(value,GridUnitType.Star);
                GridLength[] widths=width switch
                {
                    >=detailed=>[new(36),Star(3),hasCounts?Star(.94):new(0),hasTimes?Star(1.3):new(0),
                        Star(1.14),Star(1.31),Star(1.52),Star(.94),new(38)],
                    >=full=>[new(36),Star(),new(0),new(0),new(100),new(122),new(140),new(82),new(38)],
                    >=medium=>[new(36),Star(),new(0),new(0),new(74),new(50),new(140),new(82),new(38)],
                    _=>[new(0),Star(),new(0),new(0),new(54),new(50),new(46),new(66),new(38)]
                };
                foreach(var grid in rows)
                    for(int i=0;i<widths.Length;i++)grid.ColumnDefinitions[i].Width=widths[i];
            }
            previous=width;
        }
        Fit(Body.ActualWidth);
        content.SizeChanged+=(_,e)=>{if(e.WidthChanged)Fit(e.NewSize.Width);};
        if(GameIntegrationEnabled && !_isolated && _api.SignedIn && !_api.Personal && !_api.UsesV2 &&
           Store.Stations.Concat(Store.Prefs.DisabledStations).Any(s=>StationNeedsDetails(s.Id)))
            Run(()=>LoadStationDetails(_profileRevision,GameIntegrationToken),true);
    }

    private string PlaylistDisplayDuration(Mix? mix,Mix? fallback=null)
    {
        string FromMix(Mix? item)
        {
            if(item==null)return "";
            if(item.Tracks.Count>0 && (item.Total<=0 || item.Tracks.Count>=item.Total))
            {
                string computed=PlaylistTime(item.Tracks.Where(IsTrackAvailable));
                if(computed.Length>0)return computed;
            }
            if(item.DurationSeconds>0)
                return PlaylistTimeTotal(item.DurationSeconds,partial:false);
            return "";
        }
        if(FromMix(mix) is {Length:>0} primary)return primary;
        if(FromMix(fallback) is {Length:>0} linkedTime)return linkedTime;
        if(mix is {Tracks.Count:>0})
        {
            long partialSec=mix.Tracks.Where(IsTrackAvailable).Sum(t=>Math.Max(0L,t.Seconds));
            if(partialSec>0)return PlaylistTimeTotal(partialSec,partial:true);
        }
        if(fallback is {Tracks.Count:>0})
        {
            long partialSec=fallback.Tracks.Where(IsTrackAvailable).Sum(t=>Math.Max(0L,t.Seconds));
            if(partialSec>0)return PlaylistTimeTotal(partialSec,partial:true);
        }
        return "";
    }
    // Context menus live in their own WPF popup. Invalidate commands captured
    // before a mode or profile change, even if game integration was re-enabled.
    private Action StationCommand(Action command)
    {
        var token=GameIntegrationToken;
        var owner=(_profileRevision,_tidalRevision,_spotifyRevision);
        return ()=>
        {
            if(GameIntegrationEnabled && !token.IsCancellationRequested && owner==(_profileRevision,_tidalRevision,_spotifyRevision))command();
        };
    }

    private void RunStationCommand(Func<CancellationToken,Task> command)
    {
        if(!GameIntegrationEnabled)return;
        var token=GameIntegrationToken;
        Run(async()=>
        {
            try{if(!token.IsCancellationRequested)await command(token);}
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
        });
    }

    private void ToggleStationEnabled(string key,bool enabled)
    {
        if(!GameIntegrationEnabled)return;
        Safe(()=>{
            Store.SetStationEnabled(key,enabled);
            if(LocalOnly && key==LocalStationId)
            {
                if(enabled)RegisterGamePlugin();
                RefreshGameIntegration();
            }
            ShowStations();
            if(_page==Page.Stations)StationsPage();
            else if(_page==Page.Library)LibraryPage();
            Notify(enabled
                ? (_link.Connected?Loc.T("StationEnabledAfterRestart"):Loc.T("StationRestored"))
                : (_link.Connected?Loc.T("StationHiddenAfterRestart"):Loc.T("StationDisabled")));
        });
    }
    private void ToggleStationShuffle(string key,bool enabled)
    {
        if(!GameIntegrationEnabled)return;
        int pos=Store.Stations.FindIndex(s=>s.Id==key);
        if(pos<0)return;
        var edited=Store.Stations.ToList();
        edited[pos]=edited[pos] with { Shuffle=enabled };
        Safe(()=>{
            Store.SaveConfig(stations:edited);
            ShowStations();
            if(_page==Page.Stations)StationsPage();
            if(_link.Connected)
            {
                RunStationCommand(async token=>{
                    await _link.Send(new { cmd="shuffle", enabled, station=key }, token);
                    if(token.IsCancellationRequested)return;
                    UpdateOrder();
                    Notify(enabled
                        ? Loc.F("GameShuffleEnabled",StationTitle(key))
                        : Loc.F("GameShuffleDisabled",StationTitle(key)));
                });
            }
            else Notify(enabled ? Loc.F("StationShuffled",StationTitle(key)) : Loc.F("StationInOrder",StationTitle(key)));
        });
    }
    private void RenameStationAction(List<(string,string,Action)> opts,string key)
    {
        if(!GameIntegrationEnabled || key=="DJ_MIXER" || Store.IsPersonal || !OwnRadioList(key))return;
        string currentTitle=StationTitle(key);
        opts.Add(("pencil",Loc.T("Rename"),()=>Prompt(Loc.T("RenameStation"),Loc.T("NewName"),currentTitle,Loc.T("Save"),value=>RunStationCommand(async token=>{
            string trimmed=Format.SafeTitle(value,120);
            if(trimmed.Length==0)return;
            int revision=_profileRevision;
            var api=_api;
            await _mirrorWriter.WaitAsync(token);
            try
            {
                if(token.IsCancellationRequested || revision!=_profileRevision || !ReferenceEquals(api,_api) || !OwnRadioList(key))return;
                var saved=await api.Change(key,trimmed,null,false,token);
                if(token.IsCancellationRequested || revision!=_profileRevision || !ReferenceEquals(api,_api))return;
                bool prefsChanged=false;
                if(Store.Prefs.StationSources.TryGetValue(key,out var ts) && ts!=null && !ts.CustomTitle)
                {
                    Store.Prefs.StationSources[key]=ts with { CustomTitle=true };
                    prefsChanged=true;
                }
                if(Store.Prefs.SpotifySources.TryGetValue(key,out var ss) && ss!=null && !ss.CustomTitle)
                {
                    Store.Prefs.SpotifySources[key]=ss with { CustomTitle=true };
                    prefsChanged=true;
                }
                if(Store.Prefs.AppleMusicSources.TryGetValue(key,out var ams) && ams!=null && !ams.CustomTitle)
                {
                    Store.Prefs.AppleMusicSources[key]=ams with { CustomTitle=true };
                    prefsChanged=true;
                }
                if(prefsChanged)Store.SavePreferences();
                PresentStation(saved);
                if(_page==Page.Library)LibraryPage();
                Notify(Loc.T("NameUpdated"));
            }
            finally{_mirrorWriter.Release();}
        }))));
    }
    private void DisabledStationMenu(MenuAnchor anchor,string key,string title)
    {
        if(!GameIntegrationEnabled)return;
        List<(string,string,Action)> opts=[
            ("radio",Loc.T("EnableInGame"),()=>ToggleStationEnabled(key,true)),
            ("list-music",Loc.T("OpenStation"),()=>OpenStation(key))
        ];
        if(key==LocalStationId)opts.Add(("pencil",Loc.T("Rename"),()=>EditLocalStationName(false)));
        else
        {
            StationSourceAction(opts,key);
            RenameStationAction(opts,key);
            CloneAction(opts,RadioEntry(key));
            opts.Add(("copy",Loc.T("CopyId"),()=>CopyId(key)));
        }
        opts.Add(("trash-2",Loc.T("RemovePermanentlyFromRadio"),()=>Confirm(Loc.T("RemoveFromRadio"),Loc.F("ConfirmRadioRemoval",title),Loc.T("Remove"),()=>Safe(()=>{
            if(!GameIntegrationEnabled)return;
            Store.RemoveDisabledStation(key);
            if(_page==Page.Stations)StationsPage();
            Notify(Loc.T("StationRemovedFromTheList"));
        }))));
        Menu(anchor,opts.Select(o=>(o.Item1,o.Item2,StationCommand(o.Item3))).ToArray());
    }
    private void SetDefault(string key)=>Safe(()=>{
        if(!GameIntegrationEnabled)return;
        Store.SetLastStation(key);ShowStations();
        if(key!=LocalStationId && _api.Personal)Run(()=>_api.PrepareStation(key,GameIntegrationToken),true);
        if(_page==Page.Stations)StationsPage();
        Notify(_link.Connected?Loc.T("StationSavedForStartup"):Loc.T("StartupStationSaved"));
    });
    private bool ApplyStations(List<Station> edited,Mix? added=null)
    {
        if(!GameIntegrationEnabled)return false;
        bool applied=false;
        Safe(()=>{
            Store.SaveConfig(stations:edited);
            if(added!=null && added.Id!=LocalStationId)_stationData[added.Id]=added;
            ShowStations();if(_page==Page.Stations)StationsPage();else if(_page==Page.Library)LibraryPage();else if(_page==Page.Playlist&&_activeList!=null)DrawList(_activeList);
            Notify(_link.Connected?Loc.T("RestartForStations"):Loc.T("StationsSaved"));
            applied=true;
        });
        return applied;
    }
    private void MoveStation(int index,int change)
    {
        if(!GameIntegrationEnabled)return;
        var edited=Store.Stations.ToList();
        if(index+change<0||index+change>=edited.Count)return;
        (edited[index],edited[index+change])=(edited[index+change],edited[index]);ApplyStations(edited);
    }
    private void StationMenu(MenuAnchor anchor,string key)
    {
        if(!GameIntegrationEnabled)return;
        if(key!=LocalStationId && NeedsPlaybackConsent){RequestTidalAccess();return;}
        List<(string,string,Action)> opts=[("list-music",Loc.T("OpenStation"),()=>OpenStation(key))];
        if(_link.Connected)opts.Add(("radio",Loc.T("TuneInGame"),()=>TuneStationInGame(key)));
        opts.Add(("circle-dot",Loc.T("UseAtStartup"),()=>SetDefault(key)));
        if(key!="DJ_MIXER")
        {
            if(key==LocalStationId)opts.Add(("pencil",Loc.T("Rename"),()=>EditLocalStationName(false)));
            else
            {
                StationSourceAction(opts,key);
                RenameStationAction(opts,key);
                CloneAction(opts,RadioEntry(key));
                if(!Store.IsPersonal)opts.Add(("copy",Loc.T("CopyId"),()=>CopyId(key)));
            }
            opts.Add(("radio",Loc.T("ManageRadio"),()=>Navigate(Page.Stations)));
            opts.Add(("eye-off",Loc.T("DisableInGame"),()=>ToggleStationEnabled(key,false)));
            opts.Add(("minus",Loc.T("RemoveFromRadio"),()=>Confirm(Loc.T("RemoveFromRadio"),Loc.F("ConfirmWheelRemoval",StationTitle(key)),Loc.T("Remove"),()=>ApplyStations(Store.Stations.Where(st=>st.Id!=key).ToList()))));
        }
        else opts.Add(("settings",Loc.T("RadioSettings"),()=>Navigate(Page.Settings)));
        Menu(anchor,opts.Select(o=>(o.Item1,o.Item2,StationCommand(o.Item3))).ToArray());
    }
    private Button LocalStationChoice(bool inDialog)
    {
        var mix=LocalStationMix();
        string title=PlaylistLabel(mix);
        bool disabled=Store.IsStationDisabled(LocalStationId);
        string action=Loc.T(disabled?"EnableInGame":mix.Tracks.Count==0?"LocalAddFiles":"AddToRadio");
        var row=GridOf("48 * auto");
        MixArt(mix,38).Put(row).HorizontalAlignment=HorizontalAlignment.Left;
        string detail=Loc.T("LocalRadioDevice")+(mix.Tracks.Count>0?"  ·  "+Format.Count(mix.Tracks.Count):"");
        V(Text(title,13.5,"Text",600),Text(detail,12,"Muted").Spaced(0,2)).Put(row,1)
            .VerticalAlignment=VerticalAlignment.Center;
        H(Icon(disabled?"radio":"plus",17,"Signal"),Text(action,12.5,"Signal",600).Spaced(6)).Spaced(8).Put(row,2);
        var button=ButtonOf(row,StationCommand(()=>
        {
            if(inDialog)EndDialog();
            AddLocalStation();
        }),Loc.T("LocalRadioHint"));
        AutomationProperties.SetAutomationId(button,inDialog?"AddLocalStation":"StartLocalStation");
        AutomationProperties.SetName(button,title+" · "+action);
        button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        button.Padding=new Thickness(7,0,10,0);
        button.Height=54;
        return button;
    }
    private void AddStationDialog()
    {
        if(!GameIntegrationEnabled)return;
        EnsureLocalIndex();
        bool canAddLocal=!Store.Stations.Any(s=>s.Id==LocalStationId);
        var wrapper=V(Paragraph(Loc.T(canAddLocal && !_api.SignedIn?"LocalRadioHint":"StationSlotHint")).Spaced(0,0,0,12));
        if(canAddLocal)
        {
            LocalStationChoice(inDialog:true).Put(wrapper);
            Line(1,"Subtle").Spaced(0,8,0,8).Put(wrapper);
        }
        if(!_api.SignedIn)
        {
            Paragraph(Loc.T("SignInForPlaylists")).Spaced(0,4,0,10).Put(wrapper);
            CollectionAction("SignIn",()=>{EndDialog();Account();},"user-round").Put(wrapper);
            Modal(Loc.T("AddStation"),wrapper);
            return;
        }
        bool AlreadyOnRadio(Mix mix)=>OnWheel(mix.Id) || (RadioIdFor(mix) is {} radioId && OnWheel(radioId));
        var choicesList=new List<Mix>();
        if(TidalLinked)
        {
            if(TidalFavoritesDisplayCount>0 && CurrentTidalFavoritesMix() is {} tidalFav && !AlreadyOnRadio(tidalFav))
                choicesList.Add(tidalFav);
            choicesList.AddRange(_tidalLibrary.Where(m=>!AlreadyOnRadio(m)));
        }
        if(SpotifyLinked)
        {
            if(SpotifyFavoritesDisplayCount>0 && CurrentSpotifyFavoritesMix() is {} spotifyFav && !AlreadyOnRadio(spotifyFav))
                choicesList.Add(spotifyFav);
            choicesList.AddRange(_spotifyLibrary.Where(m=>!AlreadyOnRadio(m)));
        }
        choicesList.AddRange(_library.Where(m=>!AlreadyOnRadio(m) && CanUseStation(m) && !IsRadioCopy(m.Id) &&
            ((!TidalLinked && !SpotifyLinked) || AppleMusicSourceOf(m.Id)!=null)));
        var choices=V();
        foreach(var m in choicesList)
        {
            bool isTidal=m.Kind is ListKind.Personal or ListKind.Favorites;
            bool isSpotify=m.Kind is ListKind.SpotifyPlaylist or ListKind.SpotifyFavorites;
            var row=GridOf("48 * 28");
            CollectionArt(m,38).Put(row).HorizontalAlignment=HorizontalAlignment.Left;
            string title=PlaylistLabel(m);
            string provider=isTidal?(AppleMusicLinkOf(m)!=null?"Apple Music · TIDAL":"TIDAL")
                :isSpotify?(AppleMusicLinkOf(m)!=null?"Apple Music · Spotify":"Spotify")
                :(AppleMusicSourceOf(m.Id)!=null?"Apple Music · ONDA":"ONDA");
            string detail=provider+"  ·  "+Format.Count(DisplayTrackCount(m));
            V(Text(title,13.5,"Text",600),Text(detail,12,"Muted").Spaced(0,2)).Put(row,1).VerticalAlignment=VerticalAlignment.Center;
            Icon("plus",18,isTidal||isSpotify?"Signal":"Muted").Put(row,2);
            var b=ButtonOf(row,()=>{EndDialog();if(isTidal)MirrorTidalListToRadio(m);else if(isSpotify)MirrorSpotifyListToRadio(m);else AddStation(m);},title+"\n"+detail);
            b.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            b.Padding=new Thickness(7,0,5,0);
            b.Height=52;
            b.Put(choices);
        }
        if(choices.Children.Count==0 && !canAddLocal)
            Paragraph(TidalLinked||SpotifyLinked?Loc.T("AllStationsInUse"):Loc.T("ChooseTidalOrId")).Spaced(0,0,0,10).Put(choices);
        var scroll=Scroll(choices);scroll.MaxHeight=(canAddLocal?5:6)*52;scroll.Put(wrapper);
        var extra=H(
            CollectionAction("StationIdOrLink",()=>{
                EndDialog();Prompt(Loc.T("AddStation"),Loc.T("StationIdHint"),"",Loc.T("Add"),id=>RunStationCommand(async token=>{
                    if(Format.IsAppleMusicPrivateLibraryUrl(id))
                    {
                        Notify(Loc.T("AppleMusicPrivatePlaylistHint"));
                        return;
                    }
                    if(Format.TryParseAppleMusicPlaylistUrl(id,out var amSf,out var amPid,out var amUrl))
                    {
                        MirrorAppleMusicToRadio(amSf,amPid,amUrl);
                        return;
                    }
                    if(Format.ParseSpotifyPlaylistId(id) is {Length:22} spPid)
                    {
                        if(!SpotifyLinked){Notify(Loc.T("LinkSpotifyToImport"));return;}
                        MirrorSpotifyListToRadio(new Mix(spPid,Loc.T("SpotifyPlaylist"),"",0,[],ListKind.SpotifyPlaylist));
                        return;
                    }
                    if(MixerApi.PublicPlaylistId(id,out var guid))
                    {
                        MirrorTidalListToRadio(new Mix(guid,Loc.T("TidalPlaylist"),"",0,[],ListKind.PublicPlaylist));
                        return;
                    }
                    if(!Format.MixerId(id))throw new HumanError(Loc.T("InvalidIdFormat"));
                    var api=_api;
                    var found=await api.MixerList(id,token);
                    if(!token.IsCancellationRequested && ReferenceEquals(api,_api))AddStation(found);
                }),512);
            },"link-2","Text"),
            CollectionAction("ImportFromUrl",()=>{EndDialog();ImportDialog(null,"",autoAddToRadio:true);},"import").Spaced(8)
        );
        extra.Spaced(0,12).Put(wrapper);
        Modal(Loc.T("AddStation"),wrapper);
    }
    private bool CanUseStation(Mix m) => GameIntegrationEnabled && !Store.LibraryOnly && m.Id!=LocalStationId && Format.ValidId(m.Id,Store.IsPersonal)
        && (!Store.IsPersonal || _api.SignedIn && (m.Id=="favorites" || _library.Any(item=>item.Id==m.Id)));
    private bool AddStation(Mix m)
    {
        if(!GameIntegrationEnabled)return false;
        if(Store.Stations.Count>=16){Notify(Loc.T("WheelFull"));return false;}
        if(!CanUseStation(m)){Notify(Loc.T("ChoosePlaylist"));return false;}
        if(Store.Stations.Any(x=>x.Id==m.Id)){Notify(Loc.T("ThisPlaylistIsAlreadyOnTheRadio"));return false;}
        if(!ApplyStations([..Store.Stations,new Station(m.Id,true)],m))return false;
        if(_api.Personal)Run(()=>_api.PrepareStation(m.Id,GameIntegrationToken),true);
        return true;
    }
}
