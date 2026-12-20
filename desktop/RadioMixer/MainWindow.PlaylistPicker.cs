using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // One writer per playlist, even if the user reopens the picker before a reply.
    private readonly HashSet<(MixerApi Provider,string Playlist)> _playlistWrites=[];
    private Action<Mix>? _refreshPlaylistRow;

    private static bool SamePlaylist(Mix? a,Mix b)=>a?.Kind==b.Kind && a.Id==b.Id;
    private Mix? OwnedPlaylist(Mix list)=>(list.Kind==ListKind.Personal ? _tidalLibrary : list.Kind==ListKind.SpotifyPlaylist ? _spotifyLibrary : _library)
        .FirstOrDefault(candidate=>SamePlaylist(candidate,list));

    // A previous page request can return after a successful edit.
    private bool PlaylistChangedDuringRead(MixerApi provider,Mix before)=>
        _playlistWrites.Contains((provider,before.Id)) || OwnedPlaylist(before) is not {} now ||
        !ReferenceEquals(before.Tracks,now.Tracks);

    // A hit is valid even while a long list is still loading. A miss in the
    // first pages (or in a playlist summary) says nothing about the rest.
    private (Mix List,bool Present,bool Complete) PlaylistStatus(Mix list,long trackId)
    {
        var current=OwnedPlaylist(list)??list;
        bool complete=current.Tracks.Count>=current.Total &&
            (current.Kind==ListKind.Mixer || _tidalHydratedIds.Contains(current.Id));
        if(current.Tracks.Any(t=>t.Id==trackId))return (current,true,complete);
        if(_activeList is {} active && SamePlaylist(active,current) &&
            !ReferenceEquals(current.Tracks,active.Tracks) && active.Tracks.Any(t=>t.Id==trackId))
            return (current,true,false);
        if(GameIntegrationEnabled && !complete && _stationData.TryGetValue(current.Id,out var station) && SamePlaylist(station,current) &&
            station.Tracks.Any(t=>t.Id==trackId))return (current,true,false);
        return (current,false,complete);
    }

    private async Task<Mix> ReadPlaylistForEdit(Mix list,MixerApi provider,CancellationToken token,bool forceRefresh=false)
    {
        if(list.Kind==ListKind.Personal)
        {
            if(!Guid.TryParseExact(list.Id,"D",out _))throw new HumanError(Loc.T("UnrecognizedTidalPlaylist"));
            var (full,complete)=await provider.ReadListWindow(list,50000,token,forceRefresh);
            if(complete)return full;
        }
        else
        {
            var full=await provider.MixerList(list.Id,token);
            if(SamePlaylist(full,list) && full.Tracks.Count>=full.Total)return full;
        }
        throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
    }

    private void RememberPlaylist(Mix list,bool complete=true)
    {
        if(list.Kind==ListKind.Personal)
        {
            if(complete)_tidalHydratedIds.Add(list.Id);
            else _tidalHydratedIds.Remove(list.Id);
            SaveTidalCacheSoon();
        }
        CacheMix(list);
    }

    private void ChangeTrack(Mix list,Track song,bool remove,bool fromPicker=false)
    {
        if(list.Kind==ListKind.SpotifyPlaylist)
        {
            if(remove)Run(()=>RemoveSpotifySelectionAsync(list,[song],fromPicker));
            else AddSpotifyPlaylistTrack(list,song);
            return;
        }
        bool personal=list.Kind==ListKind.Personal;
        if(_shutting || OwnedPlaylist(list) is not {} current || personal && !CanEditPersonal(current) ||
           current.Kind==ListKind.Mixer && IsRadioCopy(current.Id))return;
        if(song.Id<=0)
        {
            if(!remove)Run(async()=>
            {
                if(await CatalogPlaylistTracks([song]) is [var resolved])ChangeTrack(list,resolved,false);
            });
            return;
        }
        var provider=personal?_tidal:_api;
        if(provider is not { SignedIn:true }){Account();return;}
        if(personal && !provider.WriteEnabled){RequestTidalAccess(()=>ChangeTrack(list,song,remove));return;}

        int revision=personal?_tidalRevision:_profileRevision;
        bool Current()=>!_shutting && revision==(personal?_tidalRevision:_profileRevision) &&
            ReferenceEquals(provider,personal?_tidal:_api) && provider.SignedIn && OwnedPlaylist(list)!=null;

        var key=(provider,list.Id);
        if(!_playlistWrites.Add(key))return;
        _refreshPlaylistRow?.Invoke(list);
        Run(async()=>
        {
            Mix? syncPersonalAfterReturn=null;
            try
            {
                var state=PlaylistStatus(list,song.Id);
                bool rereadPersonal=false;
                if(!state.Complete && (remove || !state.Present))
                {
                    var full=await ReadPlaylistForEdit(state.List,provider,Life);
                    if(!Current())return;
                    RememberPlaylist(full);
                    state=(full,full.Tracks.Any(t=>t.Id==song.Id),true);
                    rereadPersonal=personal;
                }
                if(state.Present!=remove)
                {
                    if(state.Complete && _page==Page.Playlist && SamePlaylist(_activeList,state.List) &&
                        !ReferenceEquals(_activeList!.Tracks,state.List.Tracks))
                    {
                        CancelView();
                        _activeList=state.List;
                        DrawList(state.List);
                    }
                    if(rereadPersonal && GameIntegrationEnabled && !provider.UsesV2)
                        syncPersonalAfterReturn=state.List;
                    Notify(remove?Loc.T("TrackNoLongerInList"):Loc.F("AlreadyInPlaylist",state.List.Title)+".");
                    return;
                }
                Mix updated;
                if(personal)
                {
                    if(remove)await provider.RemoveTidalPlaylistTrack(list.Id,song.Id,Life);
                    else await provider.AddTidalPlaylistTrack(list.Id,song.Id,Life);
                    if(!Current())return;

                    // A concurrent refresh may already include the write. Never
                    // increase a summary count blindly, or delete every duplicate.
                    var latest=PlaylistStatus(list,song.Id);
                    var source=latest.Complete?latest.List:state.List;
                    var tracks=source.Tracks.ToList();
                    int index=tracks.FindIndex(t=>t.Id==song.Id);
                    if(remove && index>=0 && tracks.Count(t=>t.Id==song.Id)>=state.List.Tracks.Count(t=>t.Id==song.Id))
                        tracks.RemoveAt(index);
                    else if(!remove && index<0)tracks.Add(song with { AddedAt=DateTimeOffset.UtcNow });
                    bool custom=_tidalCustomCoverIds.Contains(list.Id);
                    var covers=custom?null:ExtractCovers(tracks);
                    updated=source with { Tracks=tracks, Total=tracks.Count, Covers=covers,
                        Cover=custom?source.Cover:covers?.FirstOrDefault()??"" };
                    int delta=tracks.Count-source.Tracks.Count;
                    if(_tidalReportedTotals.TryGetValue(list.Id,out int prevRep) && prevRep>0)
                        _tidalReportedTotals[list.Id]=Math.Max(tracks.Count,prevRep+delta);
                    else if(tracks.Count>0 && !_tidalZeroReportedIds.Contains(list.Id))
                        _tidalReportedTotals[list.Id]=tracks.Count;
                    if(_tidalLatestProviderTotals.TryGetValue(list.Id,out int prevLatest) && prevLatest>0)
                        _tidalLatestProviderTotals[list.Id]=Math.Max(tracks.Count,prevLatest+delta);
                    // The remote library API collapses duplicate positions on read and deletes only one.
                    // Verify again before offering '+' or mirroring the final removal.
                    bool verifyRemoval=remove && !provider.UsesV2 && !tracks.Any(t=>t.Id==song.Id);
                    RememberPlaylist(updated,!verifyRemoval);
                    if(GameIntegrationEnabled && !verifyRemoval && (!remove || !tracks.Any(t=>t.Id==song.Id)))
                        Run(()=>SyncTidalTrackToMirrorAsync(list.Id,updated.Title,song,remove),true);
                }
                else
                {
                    updated=await provider.Change(list.Id,null,song,remove,Life);
                    if(!Current())return;
                    if(!SamePlaylist(updated,list))throw new HumanError(Loc.T("UnrecognizedPlaylist"));
                    if(GameIntegrationEnabled && OnWheel(updated.Id))PresentStation(updated);
                    else{CacheMix(updated);ShowStations();}
                }
                if(_page==Page.Playlist && SamePlaylist(_activeList,updated))
                {
                    CancelView();
                    _activeList=updated;
                    DrawList(updated);
                }
                if(_page==Page.Library)LibraryPage();
                Notify(Loc.F(remove?"RemovedFromPlaylist":"SavedInPlaylist",updated.Title));
                if(personal && remove && !provider.UsesV2 && !updated.Tracks.Any(t=>t.Id==song.Id))
                {
                    Mix full;
                    try{full=await ReadPlaylistForEdit(updated,provider,Life,forceRefresh:true);}
                    catch
                    {
                        if(Current())QueueMirrorCheck(list.Id);
                        throw;
                    }
                    if(!Current())return;
                    if(full.Tracks.Count>0 && full.ProviderTotal>0)
                        _tidalReportedTotals[list.Id]=_tidalLatestProviderTotals[list.Id]=full.ProviderTotal;
                    RememberPlaylist(full);
                    if(_page==Page.Playlist && SamePlaylist(_activeList,full)){_activeList=full;DrawList(full);}
                    if(_page==Page.Library)LibraryPage();
                    if(full.Tracks.Any(t=>t.Id==song.Id))Notify(Loc.T("DuplicateRemoved"));
                    else if(GameIntegrationEnabled)Run(()=>SyncTidalTrackToMirrorAsync(list.Id,full.Title,song,true),true);
                }
            }
            finally
            {
                _playlistWrites.Remove(key);
                if(Current())_refreshPlaylistRow?.Invoke(list);
                if(syncPersonalAfterReturn is {} syncList && GameIntegrationEnabled && Current())
                    Run(()=>AutoSyncMirroredStationAsync(syncList.Id,syncList.Title,[..syncList.Tracks]),true);
            }
        });
    }

    // Keep service and ONDA destinations separate. Only a source binding
    // identifies a radio mirror. Titles and track counts are not identities.
    private IEnumerable<Mix> PlaylistDestinations(ListKind kind)
    {
        var source=kind==ListKind.Mixer && (TidalLinked || SpotifyLinked)
            ? MixerSidebarLibrary().OrderBy(PlaylistPinOrder)
            : AccountPlaylists();
        return source.Where(m=>m.Kind==kind && !string.IsNullOrEmpty(m.Id) && m.Id!="DJ_MIXER")
            .DistinctBy(m=>m.Id,kind==ListKind.Personal?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    }

    private void PlaylistSourceTabs(StackPanel host,Track? song,Action<ListKind> show)
    {
        var sources=new List<ListKind>(3);
        if(TidalLinked)sources.Add(ListKind.Personal);
        if(SpotifyLinked)sources.Add(ListKind.SpotifyPlaylist);
        if(_api.SignedIn || sources.Count==0)sources.Add(ListKind.Mixer);
        var revision=(_profileRevision,_tidalRevision,_spotifyRevision);
        bool Current()=>!_shutting && revision==(_profileRevision,_tidalRevision,_spotifyRevision) &&
            Overlay.IsVisible && host.IsVisible;
        var bar=GridOf("auto *").Spaced(0,0,0,5).Put(host);
        var group=H().Put(bar);
        var tabs=new Dictionary<ListKind,Button>();
        ListKind? selected=null;
        Button? create=null;
        void Select(ListKind kind)
        {
            if(selected==kind)return;
            selected=kind;
            foreach(var (source,tab) in tabs)
            {
                bool active=source==kind;
                tab.Background=BrushFor(active?"Text":"Input");
                ((TextBlock)tab.Content).Foreground=BrushFor(active?"Base":"Text");
                AutomationProperties.SetItemStatus(tab,Loc.T(active?"On":"Off"));
            }
            if(create!=null)bar.Children.Remove(create);
            if(song!=null)
            {
                void Start(Action action){if(Current()){EndDialog();action();}}
                create=kind switch
                {
                    ListKind.Personal when TidalWritable=>CollectionAction("NewOnTidal",()=>Start(()=>NewPlaylist(song,true)),"plus"),
                    ListKind.Personal when NeedsTidalWriteConsent=>CollectionAction("EnableTidalSync",()=>Start(()=>RequestTidalAccess()),"arrow-up-right"),
                    ListKind.SpotifyPlaylist=>CollectionAction("NewOnSpotify",()=>Start(()=>NewSpotifyPlaylist(song)),"plus"),
                    ListKind.Mixer when _api.SignedIn=>CollectionAction("NewOnRadioMixer",()=>Start(()=>NewPlaylist(song,false)),"plus"),
                    _=>null
                };
                if(create!=null)
                {
                    create.HorizontalAlignment=sources.Count>1?HorizontalAlignment.Right:HorizontalAlignment.Left;
                    create.Spaced(0,0,0,6).Put(bar,1);
                }
            }
            show(kind);
        }
        if(sources.Count>1)
        {
            foreach(var source in sources)
            {
                string label=source==ListKind.Personal?"TIDAL":source==ListKind.SpotifyPlaylist?"Spotify":"ONDA";
                var button=ActionButton(label,()=>{if(Current())Select(source);},height:35).Spaced(0,0,7,6).Put(group);
                button.Padding=new Thickness(13,0,13,0);
                AutomationProperties.SetAutomationId(button,"PlaylistSource"+label);
                tabs[source]=button;
                button.PreviewKeyDown+=(_,e)=>
                {
                    if(e.Key is not (Key.Left or Key.Right) || Keyboard.Modifiers!=ModifierKeys.None || !Current())return;
                    int step=(e.Key==Key.Right)==(bar.FlowDirection==FlowDirection.LeftToRight)?1:-1;
                    var target=sources[(sources.IndexOf(source)+step+sources.Count)%sources.Count];
                    e.Handled=true;
                    tabs[target].Focus();
                    Select(target);
                };
            }
        }
        var initial=SpotifyLinked && (song?.SpotifyUri is {Length:>0} ||
            _activeList?.Kind is ListKind.SpotifyPlaylist or ListKind.SpotifyFavorites)
            ? ListKind.SpotifyPlaylist : sources[0];
        Select(initial);
    }

    private void PlaylistChoices(Track song,StackPanel body)
    {
        var tabs=V().Put(body);
        var content=V().Put(body);
        CancellationTokenSource? reads=null;
        void CancelReads()
        {
            _refreshPlaylistRow=null;
            reads?.Cancel();
            reads?.Dispose();
            reads=null;
        }
        Modal(Loc.T("AddTrack"),body,484,CancelReads);
        PlaylistSourceTabs(tabs,song,kind=>
        {
            CancelReads();
            // Switching to a shorter list should not move the tabs under the pointer.
            content.MinHeight=content.ActualHeight;
            content.Children.Clear();
            reads=CancellationTokenSource.CreateLinkedTokenSource(Life);
            FillPlaylistChoices(song,body,content,kind,reads.Token);
        });
    }

    private void FillPlaylistChoices(Track song,StackPanel body,StackPanel content,ListKind kind,CancellationToken ct)
    {
        const double rowHeight=50;
        var choices=V();
        var scroll=Scroll(choices);
        scroll.MaxHeight=5*rowHeight;
        scroll.PanningMode=PanningMode.VerticalOnly;
        AutomationProperties.SetName(scroll,Loc.T("Playlists"));
        scroll.Put(content);
        int googleRev=_profileRevision, tidalRev=_tidalRevision, spotifyRev=_spotifyRevision;
        var reads=new SemaphoreSlim(2);
        var refresh=new Dictionary<(ListKind,string),Action>();
        var displayRows=new List<Action<bool>>();
        void AddChoice(Mix entry)
        {
            if(entry.Kind==ListKind.Personal && !CanEditPersonal(entry))return;
            if(entry.Kind==ListKind.SpotifyPlaylist && !CanEditSpotifyPlaylist(entry))return;
            bool personal=entry.Kind==ListKind.Personal;
            bool spotify=entry.Kind==ListKind.SpotifyPlaylist;
            var provider=spotify?null:(personal?_tidal:_api);
            if(!spotify && provider is not { SignedIn:true })return;
            if(spotify && !SpotifyLinked)return;
            bool Active()=>!ct.IsCancellationRequested && ReferenceEquals(DialogContent.Content,body) &&
                (spotify
                    ? SpotifyLinked && spotifyRev==_spotifyRevision
                    : ReferenceEquals(provider,personal?_tidal:_api) && provider!.SignedIn &&
                      (personal?tidalRev==_tidalRevision:googleRev==_profileRevision));
            var slot=new ContentControl{Height=rowHeight,Focusable=false,IsTabStop=false,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                VerticalContentAlignment=VerticalAlignment.Stretch}.Put(choices);
            bool checking=false, failed=false;
            bool Writing()=>spotify ? _spotifyPlaylistWrites.Contains(entry.Id) : _playlistWrites.Contains((provider!,entry.Id));
            (Mix List,bool Present,bool Complete) Status()=>spotify ? SpotifyPlaylistStatus(entry,song) : PlaylistStatus(entry,song.Id);
            bool Known()
            {
                var state=Status();
                return state.Complete || state.Present;
            }

            void Verify()
            {
                if(!Active() || checking || Writing() || OwnedPlaylist(entry)==null || Known())return;
                checking=true;
                failed=false;
                Draw();
                Run(async()=>
                {
                    try
                    {
                        await reads.WaitAsync(ct);
                        try
                        {
                            if(!Active() || Known() || Writing() || OwnedPlaylist(entry) is not {} current)return;
                            if(spotify)
                            {
                                await ReadSpotifyPlaylistForEditAsync(current,ct);
                            }
                            else
                            {
                                var full=await ReadPlaylistForEdit(current,provider!,ct);
                                if(!Active() || Known() || Writing() || OwnedPlaylist(entry)==null)return;
                                RememberPlaylist(full);
                            }
                        }
                        finally{reads.Release();}
                    }
                    catch(OperationCanceledException) when(ct.IsCancellationRequested){}
                    catch(Exception){failed=true;}
                    finally{checking=false;if(Active())Draw();}
                });
            }

            void Draw()
            {
                if(slot.IsKeyboardFocusWithin)scroll.Focus();
                slot.Content=null;
                if(!Active() || OwnedPlaylist(entry)==null)return;
                var (mix,present,complete)=Status();
                bool writing=Writing();
                var row=GridOf("40 * auto");
                MixArt(mix,36).Put(row);
                string origin=personal?"TIDAL":spotify?"Spotify":"ONDA";
                string label=origin+" · "+Format.Count(DisplayTrackCount(mix));
                string title=mix.Title.ReplaceLineEndings(" ").Replace('\t',' ');
                var info=V(Text(title,13,"Text",600).Tip(mix.Title),Text(label,11.5,"Muted").Spaced(0,2));
                info.Spaced(10,0,8).Put(row,1).VerticalAlignment=VerticalAlignment.Center;
                if(writing || (!present && !complete && checking))
                {
                    var status=Text(writing?Loc.T("Saving"):Loc.T("Checking"),12,"Muted",500).Put(row,2);
                    AutomationProperties.SetLiveSetting(status,AutomationLiveSetting.Polite);
                    AutomationProperties.SetName(status,title+" · "+status.Text);
                }
                else if(present)
                {
                    var actions=H();
                    var locked=Loc.F("AlreadyInPlaylist",mix.Title);
                    Icon("lock",16,"Signal").Tip(locked).Spaced(0,0,8).Put(actions);
                    var remove=IconButton("trash-2",Loc.F("RemoveFrom",mix.Title),()=>
                    {
                        if(!Active() || Writing())return;
                        EndDialog();
                        Confirm(Loc.T("RemoveTrack"),Loc.F("ConfirmTrackRemoval",song.Title,mix.Title),Loc.T("Remove"),()=>ChangeTrack(mix,song,true,fromPicker:true));
                    },17,34).Put(actions);
                    AutomationProperties.SetItemStatus(remove,locked);
                    AutomationProperties.SetHelpText(remove,label);
                    actions.Put(row,2);
                }
                else
                {
                    if(complete)
                    {
                        var plus=Icon("plus",18,"Text").Put(row,2);
                        plus.Width=34;
                        plus.TextAlignment=TextAlignment.Center;
                    }
                    else Text(failed?Loc.T("Retry"):Loc.T("Check"),12,"Signal",600).Put(row,2);
                    var button=ButtonOf(row,()=>
                    {
                        if(!Active() || Writing())return;
                        if(!complete){Verify();return;}
                        EndDialog();
                        ChangeTrack(mix,song,false);
                    },Loc.F(complete?"AddTo":failed?"RetryCheck":"VerifyPlaylist",mix.Title));
                    button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                    button.Padding=new Thickness(0,0,4,0);
                    AutomationProperties.SetHelpText(button,label);
                    slot.Content=button.Spaced(0,1,0,1);
                    return;
                }
                slot.Content=row.Spaced(0,0,4);
            }
            refresh[(entry.Kind,entry.Id)]=()=>{if(slot.Content!=null)Draw();};
            displayRows.Add(visible=>
            {
                if(slot.Content==null)Draw();
                if(visible && !failed)Verify();
            });
        }

        foreach(var entry in PlaylistDestinations(kind))AddChoice(entry);
        if(displayRows.Count==0)Text(Loc.T("NoPlaylists"),13,"Muted").Spaced(0,8,0,6).Put(choices);
        _refreshPlaylistRow=entry=>{if(refresh.TryGetValue((entry.Kind,entry.Id),out var draw))draw();};

        // Keep one adjacent row ready for Tab, but only check membership for
        // visible rows. Opening the picker should not load every album cover.
        void CheckViewport()
        {
            if(ct.IsCancellationRequested || scroll.ViewportHeight<=0)return;
            int first=Math.Max(0,(int)(scroll.VerticalOffset/rowHeight));
            int after=(int)Math.Ceiling((scroll.VerticalOffset+scroll.ViewportHeight)/rowHeight);
            for(int i=Math.Max(0,first-1);i<Math.Min(displayRows.Count,after+1);i++)
                displayRows[i](i>=first && i<after);
        }
        scroll.Loaded+=(_,_)=>CheckViewport();
        scroll.ScrollChanged+=(_,_)=>CheckViewport();
    }
}
