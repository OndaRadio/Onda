using System.Windows.Automation;
using System.Windows.Input;
using Microsoft.Win32;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private Track? _current;
    private List<Track> _queue=[];
    private int _queueIndex=-1;
    private bool _manualVolume,_dragging,_repeat;
    private int _scrubRevision;
    private long _lastFail, _liveId;
    private string _liveStation="";
    private double _previousVolume=.5;
    private string? _linkMessage;
    private CancellationTokenSource? _loadingAudio;
    private bool DesktopPlayback=>!_choosingUsageMode && !_link.Connected && _api.CanStreamDesktop;
    private bool GameAudio=>GameIntegrationEnabled && (_link.Connected||_awaitingGame!=null);
    private bool _changingShuffle;
    private bool _playingDjMix,_refillingDjMix;
    private bool _djShuffle;
    private List<Track>? _djQueueSelection;
    private bool DesktopShuffle=>_playingDjMix?_djShuffle:Store.Prefs.Shuffle;
    private long _warmedTrackId,_warmingTrackId;
    private readonly Dictionary<(long TrackId,string Quality,int ProfileRevision),long> _prewarmFailCooldownUntil=[];
    private bool? _awaitingOrder;
    private bool? _activeOrder;
    private List<Track> _originalOrder=[];
    private (CancellationTokenSource Source,PendingPages Pages)? _followingPlaylist;
    private void StopFollowingPlaylist()
    {
        if(_followingPlaylist is not {} cursor)return;
        _followingPlaylist=null;
        if(cursor.Source!=_viewTask)cursor.Source.Cancel();
    }
    // Keep the list, filter and sort from the moment Play was pressed. Later
    // header clicks or navigation affect the view only.
    private void ExtendDesktopQueue(CancellationTokenSource request,Mix source,List<Track> loaded,bool finished)
    {
        if(_followingPlaylist is not {} cursor || cursor.Source!=request || !DesktopPlayback)return;
        if(!IsPlaybackSource(source)){StopFollowingPlaylist();return;}
        if(loaded.Count>cursor.Pages.Received)
        {
            AppendPlaylistPages(cursor.Pages,loaded);
            _followingPlaylist=(request,cursor.Pages with {Received=loaded.Count});
        }
        if(!finished)return;
        _followingPlaylist=null;
        if(!cursor.Pages.Shuffle)return;
        int split=Math.Clamp(_queueIndex+1,0,_queue.Count);
        var heard=_queue.Take(split).Select(t=>t.Id).ToHashSet();
        _queue=[.._queue.Take(split),..Shuffled(_queue.Skip(split).Where(t=>!heard.Contains(t.Id)))];
        if(_page==Page.Queue)QueuePage();
    }
    private string PlayCaption=>_link.Connected?Loc.T("SendToGame"):NeedsPlaybackConsent?Loc.T("Authorize"):Loc.T("Play");
    private CancellationTokenSource? _playRequest;
    private CancellationTokenSource? _waitingForFirstPage;
    private bool _failedSelection;
    private DateTimeOffset? _awaitingGame;
    private int _playRevision;
    private void NewPlayRequest(bool refreshUi=true)
    {
        _pendingResume=null;
        _pendingGameHandoff=null;
        _waitingForFirstPage=null;
        _playRevision++;
        _playRequest?.Cancel();_playRequest=null;
        _awaitingGame=null;
        CancelPendingSpotifyResolve(refreshUi);
    }
    private Button _previousButton=null!,_nextButton=null!;
    private Button _playButton=null!,_repeatButton=null!,_shuffleButton=null!;
    private void SetupTransport()
    {
        // Slider handles its navigation keys before the instance handler runs.
        // Commit the resulting value now, before the next player clock tick.
        Progress.AddHandler(Keyboard.KeyDownEvent,new KeyEventHandler(ScrubKey),true);
        HeroMore.Content=Icon("ellipsis",22,"Text");
        AddTrackButton.Content=Icon("plus",19,"#C0C0C0");
        _shuffleButton=IconButton("shuffle",Loc.T("ShufflePlayback"),ShuffleClicked,17,34).Spaced(0,0,9);
        _shuffleButton.Put(Transport);
        var prev=_previousButton=ButtonOf(Glyph(PreviousPath,16,16),()=>Advance(-1),Loc.T("PreviousShortcut"),"Round").SizeTo(36,36);
        prev.Put(Transport);
        _playButton=ButtonOf(PlayIcon(false,16,"Base"),TogglePlayback,Loc.T("PlayShortcut"),"Round").SizeTo(38,38).Spaced(12,0,12);
        _playButton.Background=BrushFor("Text");_playButton.Put(Transport);
        var next=_nextButton=ButtonOf(Glyph(NextPath,16,16),()=>Advance(1),Loc.T("NextShortcut"),"Round").SizeTo(36,36);
        next.Put(Transport);
        _repeatButton=IconButton("repeat",Loc.T("RepeatTrack"),()=>{_repeat=!_repeat;UpdateOrder();},17,34).Spaced(9);
        _repeatButton.Put(Transport);
        _player.Ended+=()=>{
            if(_shutting||_link.Connected)return;
            // Advancing the old list also cancels a newer Play request. Wait
            // for the selected playlist to supply its first row instead.
            if(_playRequest!=null || _resolvingSpotifyAudio!=null || _waitingForFirstPage is { IsCancellationRequested:false })
            {NowPlaying(true);return;}
            if(_repeat && _current!=null && _queueIndex>=0 && _queueIndex<_queue.Count && _queue[_queueIndex].Id==_current.Id)
                StartDesktop(_current);
            else if(_queueIndex+1<_queue.Count)Advance(1);
            else NowPlaying(true);
        };
        _player.Failed+=ex=>{
            if(_shutting||_link.Connected)return;
            _failedSelection=true;
            Notify(Loc.F("PlaybackErrorCode",ex.HResult));
            NowPlaying(true);
        };
        _manualVolume=true;Volume.Value=Store.Prefs.PreviewVolume;_manualVolume=false;UpdateSound();
        UpdateOrder();
    }
    private void UpdateOrder()
    {
        _repeatButton.Content=Icon(_repeat?"repeat-1":"repeat",17,_repeat?"Signal":"Muted");
        _repeatButton.IsEnabled=DesktopPlayback;
        bool shuffle=_link.Current is {ShuffleSupported:true} live ? live.Shuffle : DesktopShuffle;
        _activeOrder=shuffle;
        void SetShuffleButton(Button button,double size)
        {
            button.IsEnabled=!_changingShuffle;
            button.Content=Icon("shuffle",size,shuffle?"Signal":"Muted");
            button.Tip(Loc.T(shuffle?"TurnOffShuffle":"TurnOnSmartShuffle"));
            AutomationProperties.SetItemStatus(button,Loc.T(shuffle?"On":"Off"));
        }
        SetShuffleButton(_shuffleButton,17);
        SetShuffleButton(MiniShuffle,16);
    }
    private void ShuffleClicked()
    {
        if(_changingShuffle)return;
        if(_link.Current is {ShuffleSupported:true} live)
        {
            string activeKey=live.StationId;
            if(activeKey=="DJ_MIXER" && !live.ManualQueue)
            {
                Notify(Loc.F("DjShuffleInfo",Store.MainStation));
                return;
            }
            _changingShuffle=true;
            UpdateOrder();
            bool want=!live.Shuffle;
            object payload=string.IsNullOrEmpty(activeKey)
                ? new {cmd="shuffle",enabled=want}
                : new {cmd="shuffle",enabled=want,station=activeKey};
            Run(async()=>{
                try
                {
                    await _link.Send(payload,Life);
                    int pos=Store.Stations.FindIndex(s=>s.Id==activeKey);
                    if(pos>=0 && Store.Stations[pos].Shuffle!=want)
                    {
                        var edited=Store.Stations.ToList();
                        edited[pos]=edited[pos] with { Shuffle=want };
                        Safe(()=>Store.SaveConfig(stations:edited));
                        if(_page==Page.Stations)StationsPage();
                    }
                    if(_link.Current is {ShuffleSupported:true} current)
                        Notify(current.Shuffle?Loc.T("GameShuffleOn"):Loc.T("GameShuffleOff"));
                }
                finally{_changingShuffle=false;if(!_shutting)UpdateOrder();}
            });
            return;
        }
        if(_playingDjMix && !_link.Connected)_djShuffle=!_djShuffle;
        else {Store.Prefs.Shuffle=!Store.Prefs.Shuffle;SaveSoon();}
        UpdateOrder();
        if(_link.Connected){Notify(Loc.T("PluginShuffleInfo"));return;}
        if(_pendingPages is {} tail)_pendingPages=tail with {Shuffle=Store.Prefs.Shuffle};
        if(_followingPlaylist is {} follow)_followingPlaylist=(follow.Source,follow.Pages with {Shuffle=Store.Prefs.Shuffle});
        if(_awaitingGame!=null)_awaitingOrder=Store.Prefs.Shuffle;
        else if(_queue.Count>1)
        {
            if(DesktopShuffle)
            {
                if(_originalOrder.Count==0)_originalOrder=[.._queue];
                int after=Math.Max(0,_queueIndex+1);
                _queue=[.._queue.Take(after),..Shuffled(_queue.Skip(after))];
            }
            else RestoreQueueOrder(alignCurrent:true);
            if(_page==Page.Queue)QueuePage();
            RefreshNowPanel();
        }
        Notify(DesktopShuffle?Loc.T("ShuffleEnabledForUpcomingTracks"):Loc.T("PlaylistOrderRestored"));
    }
    private static string ArtistKey(Track t)=>t.Artist.Split(',')[0].Trim().Normalize().ToUpperInvariant();
    internal static int[] ArtistGroups(IEnumerable<Track> tracks)
    {
        var groups=new Dictionary<string,int>(StringComparer.Ordinal);
        return tracks.Select(t=>{
            string key=ArtistKey(t);
            if(key.Length==0)return 0;
            if(!groups.TryGetValue(key,out var id))groups.Add(key,id=groups.Count+1);
            return id;
        }).ToArray();
    }
    internal static List<Track> Shuffled(IEnumerable<Track> tracks)
    {
        var pools=tracks.DistinctBy(t=>t.Id).GroupBy(ArtistKey)
            .Select(g=>(name:g.Key,items:new Queue<Track>(g.OrderBy(_=>Random.Shared.Next())))).OrderBy(_=>Random.Shared.Next()).ToList();
        var ordered=new List<Track>();var recent=new Queue<string>();
        // Keep nearby artists varied without discarding the remaining tracks of prolific artists.
        while(pools.Count>0)
        {
            int pick=-1;
            for(int t=0;t<Math.Min(16,pools.Count*2);t++)
            {
                var j=Random.Shared.Next(pools.Count);
                if(!recent.Contains(pools[j].name)){pick=j;break;}
            }
            if(pick<0)pick=pools.FindIndex(p=>!recent.Contains(p.name));
            if(pick<0)pick=Random.Shared.Next(pools.Count);
            var (name,items)=pools[pick];
            ordered.Add(items.Dequeue());recent.Enqueue(name);
            if(recent.Count>7)recent.Dequeue();
            if(items.Count==0){pools[pick]=pools[^1];pools.RemoveAt(pools.Count-1);}
        }
        return ordered;
    }
    private string ResolveTargetGameStation(bool dj,out bool singleTrackOnly)
    {
        if(dj)
        {
            singleTrackOnly=true;
            return "DJ_MIXER";
        }
        if(_page==Page.Playlist && _activeList is {} active)
        {
            if(active.Id=="DJ_MIXER") { singleTrackOnly=true; return "DJ_MIXER"; }
            if(Store.Stations.Any(s=>s.Id==active.Id)) { singleTrackOnly=true; return active.Id; }
            if(RadioIdFor(active) is {} mirrored &&
               Store.Stations.Any(s=>s.Id==mirrored))
            { singleTrackOnly=true; return mirrored; }
            singleTrackOnly=false;
            return "DJ_MIXER";
        }
        if(_page==Page.Search)
        {
            singleTrackOnly=true;
            return "DJ_MIXER";
        }
        if(_page==Page.Queue)
        {
            singleTrackOnly=false;
            return "DJ_MIXER";
        }
        singleTrackOnly=true;
        return _link.Current is { Tuned: true, StationId.Length: > 0 } st ? st.StationId : "DJ_MIXER";
    }
    private void TuneStationInGame(string stationKey,bool clearManualQueue=false)
    {
        if(!_link.Connected)return;
        ClearAudioNote();
        Run(async()=>{
            if(clearManualQueue) await _link.Send(new { cmd="clear_queue", station=stationKey }, Life);
            else await _link.Send(new { cmd="tune", station=stationKey }, Life);
            Notify(clearManualQueue ? Loc.F("DynamicMixRestored",Store.MainStation) : Loc.F("SwitchedToInGame",StationTitle(stationKey)));
        });
    }
    private void ClearGameQueueClick(object s,RoutedEventArgs e)=>ClearGameQueue();
    private void ClearGameQueue()
    {
        if(!_link.Connected)return;
        TuneStationInGame("DJ_MIXER",clearManualQueue:true);
    }
    private void StartFrom(Track start,IEnumerable<Track>? collection=null,bool? shuffle=null)
    {
        var origin=collection==null ? null :
            ReferenceEquals(collection,_queue) ? _playbackOrigin :
            _page==Page.Playlist && _activeList is {} active &&
                (ReferenceEquals(collection,_visibleTracks) || ReferenceEquals(collection,active.Tracks))
                ? active : AvailableLists().FirstOrDefault(m=>ReferenceEquals(collection,m.Tracks));
        PlaySelection(start,collection,shuffle,origin);
    }

    private void PlaySelection(Track start,IEnumerable<Track>? collection,bool? shuffle,Mix? origin)
    {
        if(_restoringProfile){Notify(Loc.T("Loading"));return;}
        NewPlayRequest();
        if(Store.RequiresProfile && !_api.SignedIn){Account();return;}
        if(NeedsPlaybackConsent){RequestTidalAccess();return;}
        if(_link.Connected && Store.RequiresProfile && _link.Current?.RequiresAuth!=true)
        {Notify(Loc.T("RestartWithPlugin"));return;}
        if(_link is {Connected:true, Current.RequiresAuth:true, Current.Authorized:false})
        { if(!_api.SignedIn)Account();else Notify(_link.Notice.Length>0?_link.Notice:Loc.T("ConnectingToTheRadio"));return;}
        if(!IsTrackAvailable(start)){Notify(Loc.T(start.SpatialOnly?"DjSpatialOnly":"DjUnavailable"));return;}
        if(!start.IsResolved && !string.IsNullOrEmpty(start.SpotifyUri))
        {
            ResolveAndPlaySpotifySelection(start,collection,shuffle,origin);
            return;
        }
        var rows=collection?.Where(IsTrackAvailable).ToList()??[start];
        int i=rows.FindIndex(t=>ReferenceEquals(t,start));
        if(i<0)i=rows.FindIndex(t=>t.Id==start.Id);
        if(i<0 && !string.IsNullOrEmpty(start.SpotifyUri))
        {
            i=rows.FindIndex(t=>string.Equals(t.SpotifyUri,start.SpotifyUri,StringComparison.Ordinal));
            if(i>=0 && start.IsResolved && !rows[i].IsResolved)rows[i]=start;
        }
        if(i<0 && DesktopPlayback && origin!=null){Notify(Loc.T("TrackNoLongerInList"));return;}
        if(i<0){rows.Insert(0,start);i=0;}
        bool supports=_link.Current?.ShuffleSupported==true;
        bool dj=ReferenceEquals(collection,_djMixTracks) || origin is {Kind:ListKind.Radio,Id:"DJ_MIXER"};
        // A shuffled personal playlist must not reshuffle the programmed set.
        bool random=shuffle??(!dj && (supports?_link.Current!.Shuffle:Store.Prefs.Shuffle));
        if(!_link.Connected && !DesktopPlayback)
        {
            if(!GameIntegrationEnabled)
            {
                if(!_api.SignedIn)Account();
                else Notify(Loc.T("PlaybackFailed"));
                return;
            }
            var selection=random?new List<Track>{start}:rows.Skip(i).Take(100).ToList();
            if(random)selection.AddRange(rows.Where(t=>t.Id!=start.Id).Take(99));
            SendWhenConnected(selection,random);return;
        }
        StopFollowingPlaylist();
        if(!ReferenceEquals(collection,_queue))
        {
            SetPlaybackOrigin(origin,ReferenceEquals(collection,_djMixTracks));
            if(_playingDjMix){_djQueueSelection=_djMixTracks;_djShuffle=random;}
            if(!_link.Connected && _activeOrder!=DesktopShuffle)UpdateOrder();
        }
        _followingPlaylist=DesktopPlayback && _page==Page.Playlist && _viewTask is {} source && _readingPlaylist==source &&
            ReferenceEquals(collection,_visibleTracks) && _activeList is { Kind: ListKind.Personal or ListKind.Favorites } active
            ? (source,CapturePlaylistPages(active,random)) : null;
        if(!_link.Connected)_originalOrder=[..rows];
        if(random && !supports)
        {rows=[start,..Shuffled(rows.Where(t=>t.Id!=start.Id))];i=0;}
        if(_link.Connected)
        {
            ClearAudioNote();
            int revision=_playRevision;
            string targetStation=ResolveTargetGameStation(dj,out bool singleTrackOnly);
            var ordered=(random && supports
                ? rows.Skip(i).Concat(rows.Take(i)) : rows.Skip(i)).Where(t=>t.Id>0).DistinctBy(t=>t.Id).Take(100).ToList();
            Run(async()=>{
                if(singleTrackOnly || ordered.Count==1)
                    await _link.Send(new{cmd="play",id=start.Id,station=targetStation},Life);
                else if(supports)
                    await _link.Send(new{cmd="queue",ids=ordered.Select(t=>t.Id).ToArray(),artists=ArtistGroups(ordered),enabled=random,station=targetStation},Life);
                else
                    await _link.Send(new{cmd="queue",ids=ordered.Select(t=>t.Id).ToArray(),station=targetStation},Life);
                if(revision!=_playRevision||_shutting)return;
                _queue=ordered;_queueIndex=0;
                if(_page==Page.Queue)QueuePage();
                Notify(targetStation=="DJ_MIXER" && !singleTrackOnly
                    ? Loc.F("GameQueuePlaying",Store.MainStation)
                    : Loc.F("SentToInGame",StationTitle(targetStation)));
            });
        }
        else
        {
            _queue=rows;_queueIndex=i;StartDesktop(start);
            if(_queue.Any(t=>!t.IsResolved))Run(()=>PreResolveUpcomingSpotifyQueueAsync(),true);
        }
    }
    private void SendWhenConnected(List<Track> selection,bool random=false)
    {
        if(!GameIntegrationEnabled || selection.Count==0)return;
        if(NeedsPlaybackConsent){RequestTidalAccess();return;}
        if(Store.InvalidConfig){Notify(Store.Warning??Loc.T("CheckYourSettings"));return;}
        if(Store.RequiresProfile&&!_api.SignedIn){Account();return;}
        if(_link.Connected){StartFrom(selection[0],selection,random);return;}
        if(!_gameDetected)
        {
            if(!_api.SignedIn)Account();
            else Notify(Loc.T("InGameRadioDisconnected"));
            return;
        }
        var revision=_profileRevision;
        var song=selection[0];
        Confirm(Loc.T("ListenInTheGame"),Loc.F("SendTrackConfirmation",song.Title),Loc.T("SendWhenConnected"),()=>{
            if(!GameIntegrationEnabled || revision!=_profileRevision)return;
            if(_link.Connected){StartFrom(song,selection,random);return;}
            if(!_gameDetected){Notify(Loc.T("InGameRadioDisconnected"));return;}
            StopDesktop();_queue=selection;_queueIndex=0;_current=song;
            _awaitingGame=DateTimeOffset.UtcNow.AddMinutes(4);_awaitingOrder=random;
            NowPlaying(true);
            if(_page==Page.Queue)QueuePage();
            Notify(Loc.T("WaitingForRadioHint"));
        });
    }
    private void AddToQueue(Track t)
    {
        if(_link.Connected || _awaitingGame!=null)
        {
            if(_queue.Any(x=>x.Id==t.Id)){Notify(Loc.T("TrackAlreadyQueued"));return;}
            if(_queue.Count>=100){Notify(Loc.T("GameQueueFull"));return;}
        }
        if(_queue.Count==0 && _playbackOrigin==null && _current!=null && _current.Id!=t.Id)
        {_queue.Add(_current);_queueIndex=0;}
        _queue.Add(t);
        RefreshTaskbarTransport();
        if(_page==Page.Queue)QueuePage();
        Notify(_link.Connected?Loc.T("AddedToLauncherQueue"):Loc.T("TrackAddedToQueue"));
    }
    private void StopDesktop()
    {
        CloseDesktopAudio();
        UpdateDiscordPresence();
        UpdateMediaKeys();
    }
    private void CloseDesktopAudio()
    {
        NewPlayRequest(refreshUi:false);
        _resumePoint=null;
        _failedSelection=false;
        var pending=_loadingAudio;_loadingAudio=null;if(pending!=null){try{pending.Cancel();}catch(ObjectDisposedException){}}
        _player.Close();
    }
    private void StartDesktop(Track track)=>OpenDesktop(track,null);
    private void OpenDesktop(Track track,ResumePoint? resume)
    {
        if(!IsTrackAvailable(track)){Notify(Loc.T(track.SpatialOnly?"DjSpatialOnly":"DjUnavailable"));return;}
        if(Store.RequiresProfile&&!_api.SignedIn){Account();return;}
        if(!track.IsResolved && !string.IsNullOrEmpty(track.SpotifyUri)){ResolveAndOpenDesktopSpotifyTrack(track,resume);return;}
        if(!DesktopPlayback){StartFrom(track,_queue,false);return;}
        CloseDesktopAudio();
        _resumePoint=resume;
        ClearAudioNote();
        _toasts.Stop();Toast.Visibility=MiniNotice.Visibility=Visibility.Collapsed;
        if(track.Cover.Length==0 && Store.Tracks.TryGetValue(track.Id,out var enriched) && enriched.Cover.Length>0)
            track=enriched with { AddedAt=track.AddedAt };
        _current=track;
        if(track.Cover.Length==0 && track.Id>0)
            Run(()=>EnrichTrackMetadataAsync(track,_profileRevision),true);
        var source=CancellationTokenSource.CreateLinkedTokenSource(Life);
        _loadingAudio=source;
        var token=source.Token;
        var api=_api;
        bool owner=api.IsOwner;
        var quality=Store.Get("preferred_quality","HI_RES_LOSSLESS");
        if(_warmedTrackId==track.Id)_warmedTrackId=0;
        NowPlaying(true);
        Run(async()=>{
            bool IsStale()=>token.IsCancellationRequested || _shutting || api!=_api || _loadingAudio!=source || _link.Connected;
            try
            {
                // A stream request must match the selected row even if a different
                // release happens to have a similar title and artist.
                long hintDurationMs = Math.Max(track.Seconds * 1000L, resume?.DurationMs ?? 0L);
                var data=await api.OpenPlayback(track.Id,quality,hintDurationMs,token);
                if(token.IsCancellationRequested || _link.Connected || _loadingAudio!=source || api!=_api || !DesktopPlayback)
                {data.Dispose();return;}
                _player.Start(data,Store.Prefs.PreviewVolume,resume?.PositionMs??0);
                _resumePoint=null;
                Store.Remember(track);SaveSoon();_offset=0;
                ShowShelf();
                if(_page==Page.Queue)QueuePage();
                if(_playingDjMix && !_refillingDjMix && _queue.Count-_queueIndex<=3)
                    Run(()=>RefillDjMixQueueAsync(track.Id),true);
            }
            catch(PersonalAudioFailure ex)
            {
                if(IsStale())return;
                if(api.UsesV2)ReportAudioIssue(track.Id,ex.Issue,false);
                else Notify(ex.Message);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(OperationCanceledException)
            {
                if(IsStale())return;
                Notify(Loc.T("ServerAudioTimeout"));
            }
            catch(HttpRequestException ex) when(ex.StatusCode==System.Net.HttpStatusCode.NotFound || ex.StatusCode==System.Net.HttpStatusCode.BadGateway)
            {
                if(!IsStale())
                    Run(()=>CheckFailedRecordingAsync(api,track,ex.StatusCode.Value),true);
            }
            catch(HttpRequestException ex) when(ex.StatusCode==null || ex.StatusCode is System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.GatewayTimeout)
            {
                if(IsStale())return;
                Notify(Loc.T("ServerAudioUnavailable"));
            }
            catch(Exception ex)
            {
                if(IsStale())return;
                Notify(Friendly.Error(ex));
            }
            finally
            {
                if(_loadingAudio==source)
                {
                    _loadingAudio=null;
                    _failedSelection=!_player.Open && !token.IsCancellationRequested;
                }
                source.Dispose();
                if(!_shutting && owner && api==_api && !api.IsOwner)
                {
                    DisplayAccount();
                    if(_page==Page.Library)LibraryPage();
                    if(_page==Page.Playlist && _activeList is {Tracks.Count:>0} list)DrawList(list);
                }
                if(!_shutting)NowPlaying(true);
            }
        });
    }
    private async Task PrewarmNextTrackAsync(Track next)
    {
        try
        {
            if(_shutting || _link.Connected || !DesktopPlayback || _api is not { CanStreamDesktop: true } api)return;
            string quality=Store.Get("preferred_quality","HI_RES_LOSSLESS");
            int profileRev=_profileRevision;
            var warmKey=(next.Id,quality,profileRev);
            bool ok=false;
            try
            {
                ok=await api.WarmPlaybackAsync(next.Id,quality,Life);
            }
            catch(Exception){}
            if(_shutting || !ReferenceEquals(api,_api) || profileRev!=_profileRevision)return;
            if(ok)
            {
                _warmedTrackId=next.Id;
                _prewarmFailCooldownUntil.Remove(warmKey);
            }
            else if(!Life.IsCancellationRequested)
            {
                long now=Environment.TickCount64;
                if(_prewarmFailCooldownUntil.Count>=128)
                {
                    var expired=_prewarmFailCooldownUntil.Where(kv=>kv.Value<=now).Select(kv=>kv.Key).ToList();
                    foreach(var k in expired)_prewarmFailCooldownUntil.Remove(k);
                    if(_prewarmFailCooldownUntil.Count>=128)_prewarmFailCooldownUntil.Remove(_prewarmFailCooldownUntil.MinBy(kv=>kv.Value).Key);
                }
                _prewarmFailCooldownUntil[warmKey]=now+15_000;
            }
        }
        finally
        {
            if(_warmingTrackId==next.Id)_warmingTrackId=0;
        }
    }
    private async Task RefillDjMixQueueAsync(long seedTrackId)
    {
        if(_refillingDjMix || !_playingDjMix || !_api.SignedIn || !_api.CanSearchCatalog)return;
        _refillingDjMix=true;
        try
        {
            var target=_queue;
            var selection=_djQueueSelection;
            var api=_api;
            var recs=await api.Recommendations(seedTrackId,Life);
            if(_shutting || !_playingDjMix || !ReferenceEquals(api,_api) || !ReferenceEquals(target,_queue) || recs.Count==0)return;
            recs.RemoveAll(t=>!IsTrackAvailable(t));
            var fresh=DjProgramme.Sequence([recs],Store.History,[],25,_queue);
            if(fresh.Count==0)return;
            _originalOrder.AddRange(fresh);
            _queue.AddRange(_djShuffle?Shuffled(fresh):fresh);
            if(ReferenceEquals(selection,_djMixTracks))_djMixTracks.AddRange(fresh);
            foreach(var t in fresh)Store.Tracks[t.Id]=t;
            if(_page==Page.Queue)AppendQueuedRows();
        }
        catch(Exception){}
        finally{_refillingDjMix=false;}
    }

    private void PrimaryPlayClick(object sender,RoutedEventArgs e)=>TogglePlayback();
    private void TogglePlayback()
    {
        if(WaitForQueue(0))return;
        if(_awaitingGame!=null){NewPlayRequest();NowPlaying(true);if(_page==Page.Queue)QueuePage();Notify(Loc.T("TransferToGameCanceled"));return;}
        bool wasResolvingSpotify=_resolvingSpotifyAudio!=null;
        NewPlayRequest();
        if(_link.Current is {} live)
        {
            if(live.RequiresAuth && !live.Authorized){if(!_api.SignedIn)Account();else Notify(_link.Notice);return;}
            if(live.Tuned && live.Id>0){Run(()=>_link.Send(new{cmd=live.Paused?"resume":"pause"},Life));return;}
            if(_current!=null){StartFrom(_current);return;}
        }
        if(_loadingAudio!=null){StopDesktop();NowPlaying(true);return;}
        if(wasResolvingSpotify){NowPlaying(true);return;}
        if(!_player.IsPlaying && RemovedFromSource){Advance(1);return;}
        if(_player.Open){Safe(()=>_player.Toggle());NowPlaying(true);return;}
        if(HasResumePoint){OpenDesktop(_current!,_resumePoint);return;}
        if(_current==null){ExpandPlayer();if(Store.RequiresProfile&&!_api.SignedIn)Account();else SearchBox.Focus();return;}
        if(_queueIndex>=0 && _queueIndex<_queue.Count && _queue[_queueIndex].Id==_current.Id)StartDesktop(_current);
        else StartFrom(_current);
    }
    private void Advance(int dir)
    {
        if(WaitForQueue(dir))return;
        bool wasResolvingSpotify=_resolvingSpotifyAudio!=null;
        int resolvingIndex=_queueIndex;
        NewPlayRequest();
        if(_link.Connected){Run(()=>_link.Send(new{cmd=dir>0?"next":"previous"},Life));return;}
        if(_queue.Count==0){Notify(Loc.T("TheQueueIsEmpty"));return;}
        // After removal the cursor already points at the preceding row.
        int previousIndex=_queueIndex;
        int anchor=wasResolvingSpotify && resolvingIndex>=0 && resolvingIndex<_queue.Count ? resolvingIndex : _queueIndex;
        var next=Math.Clamp(anchor+(dir<0 && RemovedFromSource?0:dir),0,_queue.Count-1);
        if(next==anchor && dir>0){Notify(Loc.T("YouveReachedTheEndOfTheQueue"));return;}
        _queueIndex=next;
        var nextTrack=_queue[next];
        if(!nextTrack.IsResolved && !string.IsNullOrEmpty(nextTrack.SpotifyUri))
            ResolveAndOpenDesktopSpotifyTrack(nextTrack,null,dir,previousIndex);
        else StartDesktop(nextTrack);
    }
    private bool _radioWasConnected;
    private sealed record GameHandoff(PlayState? Last,PlayState? Audible,long AudibleTick,int Profile);
    private GameHandoff? _pendingGameHandoff;
    private bool CompleteGameHandoff()
    {
        if(_pendingGameHandoff is not {} pending || _gameDetected || _link.Connected)return false;
        _pendingGameHandoff=null;
        return !_shutting && pending.Profile==_profileRevision &&
            TryHandoffFromGame(pending.Last,pending.Audible,pending.AudibleTick);
    }
    private PlayState? _lastGameState;
    private PlayState? _lastAudibleGameState;
    private long _lastAudibleGameTickMs;
    internal bool CheckGameHandoffInTest { get; init; }

    private Track BuildGameHandoffTrack(PlayState state)
    {
        if (_current is { } cur && cur.Id == state.Id)
        {
            if (cur.Seconds <= 0 && state.DurationMs > 0)
                return cur with { Seconds = (int)(state.DurationMs / 1000) };
            return cur;
        }
        var saved = Store.Tracks.GetValueOrDefault(state.Id) ?? _queue.FirstOrDefault(x => x.Id == state.Id);
        var song = new Track(
            state.Id,
            state.Title.Length > 0 ? state.Title : saved?.Title ?? Loc.T("OnAirTrack"),
            state.Artist.Length > 0 ? state.Artist : saved?.Artist ?? "",
            saved?.Album ?? "",
            state.Cover.Length > 0 ? Format.AlbumSlug(state.Cover) : saved?.Cover ?? "",
            state.DurationMs > 0 ? (int)(state.DurationMs / 1000) : saved?.Seconds ?? 0,
            state.Quality,
            saved?.AlbumId ?? 0);
        if (saved?.Artist == song.Artist) song = song with { Credits = saved.Credits };
        return song;
    }

    private bool MatchesGameQueue(PlayState state)=>state.ManualQueue && state.QueueCount==_queue.Count &&
        state.QueueIndex>=0 && state.QueueIndex<_queue.Count && _queue[state.QueueIndex].Id==state.Id;

    private void AlignQueueForGameHandoff(Track song, PlayState state)
    {
        if (MatchesGameQueue(state))
        {
            _queueIndex = state.QueueIndex;
            return;
        }
        // A shared track can be on many stations. Only reuse the existing
        // shuffle when the station itself matches the desktop source.
        string stationId = state.StationId;
        bool sameStation = stationId == "DJ_MIXER" ? _playingDjMix && !state.ManualQueue :
            !string.IsNullOrEmpty(stationId) && _playbackOrigin is {} origin && IsPlaybackSource(origin) &&
            (origin.Id == stationId || RadioIdFor(origin) == stationId);
        if (sameStation)
        {
            if (_queueIndex >= 0 && _queueIndex < _queue.Count && _queue[_queueIndex].Id == song.Id) return;
            int existingIdx = _queue.FindIndex(t => t.Id == song.Id);
            if (existingIdx >= 0)
            {
                _queueIndex = existingIdx;
                return;
            }
        }
        if (!string.IsNullOrEmpty(stationId) && !string.Equals(stationId, "DJ_MIXER", StringComparison.Ordinal))
        {
            Mix? stationMix = _stationData.GetValueOrDefault(stationId);
            if (stationMix is not { Tracks.Count: > 0 })
                stationMix = LinkedPlaylist(stationId) is { Tracks.Count: > 0 } linked ? linked :
                    AvailableLists().FirstOrDefault(m => m.Tracks.Count > 0 && (m.Id == stationId || RadioIdFor(m) == stationId));
            if (stationMix is { Tracks.Count: > 0 })
            {
                var rows = stationMix.Tracks.Where(IsTrackAvailable).ToList();
                int idx = rows.FindIndex(t => t.Id == song.Id);
                if (idx < 0) { rows.Insert(0, song); idx = 0; }
                _originalOrder = [.. rows];
                if (Store.Prefs.Shuffle && rows.Count > 1)
                {
                    rows = [rows[idx], .. Shuffled(rows.Where(t => t.Id != song.Id))];
                    idx = 0;
                }
                _queue = rows;
                _queueIndex = idx;
                SetPlaybackOrigin(stationMix, djMix: false);
                return;
            }
        }
        // Only a confirmed dynamic station may add recommendations after this song.
        _queue = [song];
        _originalOrder = [song];
        _queueIndex = 0;
        bool isDj = !state.ManualQueue && string.Equals(stationId, "DJ_MIXER", StringComparison.Ordinal);
        SetPlaybackOrigin(null, djMix: isDj);
    }

    private bool TryHandoffFromGame(PlayState? lastState, PlayState? lastAudible, long lastAudibleTickMs)
    {
        if (!DesktopPlayback || !_api.SignedIn) return false;

        // Case 1: User explicitly paused in-game -> preserve exact position as a resume point without auto-playing.
        if (lastState is { Tuned: true, Paused: true, Id: > 0 } paused &&
            (!paused.RequiresAuth || paused.Authorized))
        {
            var song = BuildGameHandoffTrack(paused);
            if (!IsTrackAvailable(song)) return false;
            long durMs = paused.DurationMs > 0 ? paused.DurationMs : song.Seconds * 1000L;
            long maxPos = durMs > 1000 ? durMs - 1000 : durMs;
            long posMs = Math.Clamp(paused.PositionMs, 0, Math.Max(0, maxPos));
            AlignQueueForGameHandoff(song, paused);
            _current = song;
            _resumePoint = new ResumePoint(song.Id, posMs, durMs);
            UpdateOrder();
            NowPlaying(true);
            if (_page == Page.Queue) QueuePage();
            return true;
        }

        // Case 2: Game closed while actively listening to the radio (including brief <=3s plugin teardown tick).
        if (lastAudible is { Tuned: true, Paused: false, Id: > 0 } active &&
            lastState?.Paused != true &&
            (ReferenceEquals(lastState, lastAudible) || Environment.TickCount64 - lastAudibleTickMs <= 3000))
        {
            var song = BuildGameHandoffTrack(active);
            if (!IsTrackAvailable(song)) return false;
            long durMs = active.DurationMs > 0 ? active.DurationMs : song.Seconds * 1000L;
            long elapsed = Math.Clamp(Environment.TickCount64 - lastAudibleTickMs, 0, 2000);
            long maxPos = durMs > 1000 ? durMs - 1000 : durMs;
            long posMs = Math.Clamp(active.PositionMs + elapsed, 0, Math.Max(0, maxPos));
            AlignQueueForGameHandoff(song, active);
            UpdateOrder();
            OpenDesktop(song, new ResumePoint(song.Id, posMs, durMs));
            if (_page == Page.Queue) QueuePage();
            return true;
        }

        return false;
    }

    private void OnRadio(PlayState? state)
    {
        if(!GameIntegrationEnabled)return;
        if(_shutting)return;
        bool wasConnected=_radioWasConnected;
        _radioWasConnected=state!=null;
        if(state==null)
        {
            var lastState=_lastGameState;
            var lastAudible=_lastAudibleGameState;
            long lastAudibleTick=_lastAudibleGameTickMs;
            _lastGameState=null;
            _lastAudibleGameState=null;
            _lastAudibleGameTickMs=0;
            // A timeout and a real exit both close the pipe. Keep Windows
            // routing until the process probe confirms the game is gone.
            if(wasConnected && (!_isolated || CheckGameHandoffInTest))
            {
                if(!_isolated)_gameDetected=true;
                _pendingGameHandoff=new(lastState,lastAudible,lastAudibleTick,_profileRevision);
            }
            _nextGameProbe=0;
            UpdateOutputPolicy();
            if(_audioNote is {Game:true})ClearAudioNote();
            else ++_audioRevision;
            _liveId=0;_liveStation="";_lastFail=0;_linkMessage=null;
            Store.RefreshLast();if(_page==Page.Stations)StationsPage();
            _manualVolume=true;Volume.Value=Store.Prefs.PreviewVolume;_manualVolume=false;
            UpdateSound();ShowStations();UpdateOrder();
            if(!CompleteGameHandoff())NowPlaying(true);
            if(wasConnected)CheckGamePresence();
            if(wasConnected)RefreshGameSettingsIfOpen();
            return;
        }
        _pendingGameHandoff=null;
        _lastGameState=state;
        if(state.Tuned && state.Id>0 && !state.Paused && (!state.RequiresAuth || state.Authorized))
        {
            _lastAudibleGameState=state;
            _lastAudibleGameTickMs=Environment.TickCount64;
        }
        else if(state.Paused)
        {
            _lastAudibleGameState=null;
            _lastAudibleGameTickMs=0;
        }
        if(_waitingForGame)CancelWaitForGame(notify:false);
        if(!wasConnected)RefreshGameSettingsIfOpen();
        StopFollowingPlaylist();
        if(_player.Open||_loadingAudio!=null||_resolvingSpotifyAudio!=null||_resumePoint!=null)StopDesktop();
        if(_awaitingGame!=null && _queue.Count>0 && (!state.RequiresAuth || state.Authorized))
        {
            _awaitingGame=null;
            var order=_awaitingOrder;_awaitingOrder=null;
            StartFrom(_queue[0],_queue,order);
        }
        if(_repeatButton.IsEnabled || _activeOrder!=(state.ShuffleSupported?state.Shuffle:Store.Prefs.Shuffle))UpdateOrder();
        UpdateAudioControls();
        if(_linkMessage!=_link.Notice){_linkMessage=_link.Notice;if(_linkMessage.Length>0)Notify(_linkMessage);}
        if(_stationKey!=(state.Tuned?state.StationId:Store.LastStation))ShowStations();
        if(_liveStation!=state.StationId)
        {
            _liveStation=state.StationId;
            _liveId=0;
        }
        if(state.Id==0)
        {
            _liveId=0;
        }
        else if((state.Id!=_liveId || _current?.Id!=state.Id) && (!state.RequiresAuth || state.Authorized && _api.SignedIn))
        {
            var saved=Store.Tracks.GetValueOrDefault(state.Id)??_queue.FirstOrDefault(x=>x.Id==state.Id);
            var song=new Track(state.Id,state.Title.Length>0?state.Title:saved?.Title??Loc.T("OnAirTrack"),state.Artist.Length>0?state.Artist:saved?.Artist??"",
                saved?.Album??"",state.Cover.Length>0?Format.AlbumSlug(state.Cover):saved?.Cover??"", state.DurationMs>0?(int)(state.DurationMs/1000):saved?.Seconds??0,state.Quality,saved?.AlbumId??0);
            if(saved?.Artist==song.Artist)song=song with {Credits=saved.Credits};
            _liveId=state.Id;_current=song;_offset=0;
            Safe(()=>Store.Remember(song));SaveSoon();ShowShelf();
            if(song.Cover.Length==0 && song.Id>0)
                Run(()=>EnrichTrackMetadataAsync(song,_profileRevision),true);
        }
        if(_queueIndex!=state.QueueIndex && MatchesGameQueue(state))
        {_queueIndex=state.QueueIndex;if(_page==Page.Queue)QueuePage();}
        if(_audioNote is {Game:false} || (_audioNote!=null && state.FailedId==0 && state.Id>0 && state.Tuned && !state.Buffering))
            ClearAudioNote();
        if(_lastFail!=state.FailedId)
        {
            _lastFail=state.FailedId;
            if(_lastFail>0)
            {
                ClearAudioNote();
                Run(()=>ReportGameAudioIssue(state.FailedId));
            }
            else ++_audioRevision;
        }
        NowPlaying();
    }
    private void TickClock()
    {
        if(_shutting||!_ready)return;
        // A queue can grow or be reordered without a track change.
        RefreshTaskbarTransport();
        RefreshPlaybackPanels();
        if(_awaitingGame is {} limit && DateTimeOffset.UtcNow>=limit)
        {
            NewPlayRequest();Notify(Loc.T("RadioConnectionTimeout"));
            if(_page==Page.Queue)QueuePage();NowPlaying(true);return;
        }
        var saved=HasResumePoint?_resumePoint:null;
        long ms=_link.Current?.PositionMs??saved?.PositionMs??_player.Position;
        long total=_link.Current is {DurationMs:>0} st ? st.DurationMs : _player.Open?_player.Duration:saved?.DurationMs??(_current?.Seconds??0)*1000L;
        var value=total>0?Math.Clamp((double)ms/total,0,1):0;
        if(_dragging && !CurrentScrub)ReleaseScrub();
        if(!_dragging && Math.Abs(Progress.Value-value)>1e-6)Progress.Value=value;
        string elapsedText=Format.Time(_dragging?(long)Math.Round(total*Progress.Value):ms);
        if(Elapsed.Text!=elapsedText)Elapsed.Text=elapsedText;
        string durationText=_loadingAudio!=null && _link.Current==null ? "–:––" : Format.Time(total);
        if(Duration.Text!=durationText)Duration.Text=durationText;
        // Pre-warm the next queued track on the server during the last 18 seconds for near-instant transitions.
        if(!_link.Connected && DesktopPlayback && _player.Open && _player.IsPlaying && total>=20000 && !_repeat)
        {
            long remainingMs=total-ms;
            if(remainingMs is >1000 and <=18000 && _queueIndex>=0 && _queueIndex+1<_queue.Count)
            {
                var upcoming=_queue[_queueIndex+1];
                if(!upcoming.IsResolved && !string.IsNullOrEmpty(upcoming.SpotifyUri))
                    Run(()=>PreResolveUpcomingSpotifyQueueAsync(),true);
                else if(upcoming.Id>0 && upcoming.Id!=_current?.Id && upcoming.Id!=_warmedTrackId && upcoming.Id!=_warmingTrackId)
                {
                    string quality=Store.Get("preferred_quality","HI_RES_LOSSLESS");
                    var warmKey=(upcoming.Id,quality,_profileRevision);
                    if(!_prewarmFailCooldownUntil.TryGetValue(warmKey,out long until) || Environment.TickCount64>=until)
                    {
                        _prewarmFailCooldownUntil.Remove(warmKey);
                        _warmingTrackId=upcoming.Id;
                        Run(()=>PrewarmNextTrackAsync(upcoming),true);
                    }
                }
            }
        }
    }
    private bool CanScrubDesktop => !_shutting && !GameAudio && _loadingAudio==null &&
        (_player.CanSeek && _player.Duration>0 || HasResumePoint && _resumePoint is { DurationMs:>0 });
    private bool CurrentScrub => _scrubRevision==_playRevision && CanScrubDesktop;
    private void ScrubStart(object s,MouseButtonEventArgs e)
    {
        if(!CanScrubDesktop)return;
        e.Handled=true;
        if(!_isolated)
        {
            Progress.Focus();
            if(!Progress.CaptureMouse())return;
        }
        _scrubRevision=_playRevision;
        _dragging=true;
        PositionScrub(e);
    }
    private void PositionScrub(MouseEventArgs e)
    {
        // Use the thumb's travel in local WPF units, including at non-default DPI.
        if(Progress.Template.FindName("PART_Track",Progress) is not System.Windows.Controls.Primitives.Track rail)return;
        double inset=rail.Thumb.ActualWidth/2;
        double x=Pointer(e,rail).X;
        Progress.Value=Math.Clamp((x-inset)/Math.Max(1,rail.ActualWidth-2*inset),0,1);
        long total=_resumePoint?.DurationMs??_player.Duration;
        Elapsed.Text=Format.Time((long)Math.Round(total*Progress.Value));
    }
    private void ScrubMove(object s,MouseEventArgs e)
    {
        if(!_dragging)return;
        e.Handled=true;
        if(!CurrentScrub || (!_isolated && e.LeftButton!=MouseButtonState.Pressed)){ReleaseScrub();return;}
        PositionScrub(e);
    }
    private void ScrubEnd(object s,MouseButtonEventArgs e)
    {
        if(!_dragging)return;
        e.Handled=true;
        if(!CurrentScrub){ReleaseScrub();return;}
        PositionScrub(e);
        ReleaseScrub();
        SeekDesktop();
    }
    private void ScrubLost(object s,MouseEventArgs e)
    {
        if(!_dragging)return;
        ReleaseScrub();
        TickClock();
    }
    private void ReleaseScrub()
    {
        _dragging=false;
        if(Progress.IsMouseCaptured)Progress.ReleaseMouseCapture();
    }
    private void ScrubKey(object s,KeyEventArgs e)
    {
        if(_dragging || Keyboard.Modifiers!=ModifierKeys.None)return;
        if(e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
            SeekDesktop();
    }
    private void SeekDesktop()
    {
        if(!CanScrubDesktop)return;
        // Match the preview even on exact second boundaries after a DPI conversion.
        long total=_resumePoint?.DurationMs??_player.Duration;
        long position=Math.Min(total-1,(long)Math.Round(total*Progress.Value));
        if(_resumePoint is {} mark)_resumePoint=mark with { PositionMs=position };
        else Safe(()=>_player.Seek((double)position/total));
        UpdateDiscordPresence();
        TickClock();
    }
    private void UpdateSound()
    {
        var value=Volume.Value;
        SoundButton.Content=Icon(value<=.001?"volume-x":value<.4?"volume-1":"volume-2",18,"Text");
        MiniSound.Content=Icon(value<=.001?"volume-x":value<.4?"volume-1":"volume-2",16,"Muted");
        Volume.ToolTip=Loc.F("VolumePercent",value);
    }
    private void UpdateAudioControls()
    {
        var visible=GameAudio?Visibility.Collapsed:Visibility.Visible;
        UpdateOutputPolicy();
        if(GameAudioControls.Visibility==visible && MiniVolume.Visibility==visible)return;
        if(GameAudio)EndVolume();
        // Reserve only the space needed by the translated game button. The
        // slider stretches into the remaining width and disappears in game.
        GameAudioControls.Visibility=MiniSound.Visibility=MiniVolume.Visibility=visible;
    }
    private void VolumeUpdated(object s,RoutedPropertyChangedEventArgs<double> e)
    {
        if(!_ready||_manualVolume)return;
        if(GameAudio)
        {
            _manualVolume=true;Volume.Value=Store.Prefs.PreviewVolume;_manualVolume=false;return;
        }
        UpdateSound();
        Store.Prefs.PreviewVolume=Volume.Value;_player.Volume(Volume.Value);SaveSoon();
    }
    private void MuteClick(object s,RoutedEventArgs e)
    {
        if(GameAudio)return;
        if(Volume.Value>0){_previousVolume=Volume.Value;Volume.Value=0;}else Volume.Value=_previousVolume;
    }
    private bool PickVodkaAndInstall()
    {
        if(!GameIntegrationEnabled || !CheckEnvironmentForAction(requireInjector:false))return false;
        string initial="";
        if(Workspace.SafeDirectoryExists(Store.Prefs.VodkaModsPath))
            initial=Store.Prefs.VodkaModsPath;
        else if(Workspace.GameSelected(Store.GameFile))
            initial=Path.GetDirectoryName(Store.GameFile)??"";
        var pick=new OpenFolderDialog{Title=Loc.T("ChooseModsFolder"),Multiselect=false};
        if(initial.Length>0)pick.InitialDirectory=initial;
        if(pick.ShowDialog(this)!=true)return false;
        bool autoLoadHint=Store.HasAutoLoadFolderHint(pick.FolderName);
        string modsDir=Store.InstallToVodka(pick.FolderName);
        if(_page==Page.Settings)SettingsPage();
        Notify(autoLoadHint ? Loc.F("PluginInstalled",modsDir) : Loc.F("PluginInstalledDirectHint",modsDir));
        return true;
    }
    private void ConfirmUninstallVodka()
    {
        if(!GameIntegrationEnabled)return;
        Confirm(Loc.T("RemovePluginLoader"),
            Loc.T("ConfirmPluginRemoval"),
            Loc.T("Remove"),()=>Safe(()=>{
                if(!GameIntegrationEnabled)return;
                Store.UninstallFromVodka();
                if(_page==Page.Settings)SettingsPage();
                Notify(Loc.T("PluginRemoved"));
            }));
    }
}

