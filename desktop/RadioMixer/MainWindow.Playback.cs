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
    private bool DesktopPlayback=>!LocalOnly && !_choosingUsageMode && !_link.Connected && _api.CanStreamDesktop;
    private bool CanPlayOnDesktop(Track? track)=>track?.IsLocal==true
        ? !_choosingUsageMode && !_link.Connected : DesktopPlayback;
    private bool GameAudio=>GameIntegrationEnabled && (_link.Connected||_awaitingGame!=null);
    private bool _changingShuffle;
    private bool _playingDjMix,_refillingDjMix;
    private List<Track>? _djQueueSelection;
    private bool DesktopShuffle=>Store.Prefs.Shuffle;
    private long _warmedTrackId,_warmingTrackId;
    private readonly Dictionary<(long TrackId,string Quality,int ProfileRevision),long> _prewarmFailCooldownUntil=[];
    private bool? _awaitingOrder;
    private bool? _activeOrder;
    private List<Track> _originalOrder=[];
    private (CancellationTokenSource Source,PendingPages Pages)? _followingPlaylist;
    // At a page boundary the last loaded track needn't be the last song.
    // Keep at most one Next tied to this exact load. A newer transport action
    // cancels it, and an unrelated view can never fulfil it.
    private (CancellationTokenSource Load,bool Automatic)? _advanceAfterLoad;
    private CancellationTokenSource? PendingQueueLoad =>
        _gameHandoffHydrateCts is {IsCancellationRequested:false} handoff ? handoff :
        _followingPlaylist is {} page && !page.Source.IsCancellationRequested &&
        (_readingPlaylist==page.Source || _viewTask!=page.Source) ? page.Source : null;

    private bool WaitForQueueTail(bool automatic)
    {
        if(GameAudio || _queue.Count==0 || _queueIndex!=_queue.Count-1 ||
            _resolvingSpotifyAudio!=null || PendingQueueLoad is not {} request)return false;
        if(!automatic || _advanceAfterLoad?.Load!=request)_advanceAfterLoad=(request,automatic);
        if(!automatic)Notify(Loc.T("Loading"));
        return true;
    }

    private void TryDeferredAdvance(CancellationTokenSource request,bool finished=false,bool interrupted=false)
    {
        if(_advanceAfterLoad is not {} pending || pending.Load!=request)return;
        if(!finished && _queueIndex+1>=_queue.Count)return;
        _advanceAfterLoad=null;
        if(_shutting || request.IsCancellationRequested || GameAudio)return;
        if(_queueIndex+1<_queue.Count || (!pending.Automatic && !interrupted))Advance(1);
        else
        {
            if(interrupted && !pending.Automatic)Notify(Loc.T("QueueLoadingInterrupted"));
            NowPlaying(true);
        }
    }

    private void StopFollowingPlaylist()
    {
        if(_followingPlaylist is not {} cursor)return;
        if(_advanceAfterLoad?.Load==cursor.Source)_advanceAfterLoad=null;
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
        if(!finished){TryDeferredAdvance(request);return;}
        _followingPlaylist=null;
        if(cursor.Pages.Shuffle)
        {
            if(!CompleteSingleShuffle())
            {
                int split=Math.Clamp(_queueIndex+1,0,_queue.Count);
                var heard=_queue.Take(split).Select(t=>t.Id).ToHashSet();
                _queue=[.._queue.Take(split),..SmartShuffled(_queue.Skip(split).Where(t=>!heard.Contains(t.Id)),_queue.Take(split))];
            }
            if(_page==Page.Queue)QueuePage();
        }
        TryDeferredAdvance(request,finished:true);
        RefreshTaskbarTransport();
    }
    private string PlayCaption=>_link.Connected?Loc.T("SendToGame"):NeedsPlaybackConsent?Loc.T("Authorize"):Loc.T("Play");
    private CancellationTokenSource? _playRequest;
    private CancellationTokenSource? _waitingForFirstPage;
    private bool _failedSelection;
    private DateTimeOffset? _awaitingGame;
    private int _playRevision;
    private void NewPlayRequest(bool refreshUi=true,bool cancelHandoffHydration=true)
    {
        _advanceAfterLoad=null;
        _pendingResume=null;
        _pendingGameHandoff=null;
        ClearPcToGameHandoff();
        if(cancelHandoffHydration)CancelGameHandoffHydration();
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
            else if(_queueIndex+1<_queue.Count || CompleteSingleShuffle() ||
                    (DesktopShuffle && _queue.Count>0 && RemovedFromSource))Advance(1);
            else if(!WaitForQueueTail(automatic:true))NowPlaying(true);
        };
        _player.Failed+=ex=>{
            if(_shutting||_link.Connected)return;
            _failedSelection=true;
            Notify(Loc.F("PlaybackErrorCode",ex.HResult));
            NowPlaying(true);
        };
        double initialVolume=VolumeScale.Sanitize(Store.Prefs.PreviewVolume,.5);
        Store.Prefs.PreviewVolume=initialVolume;
        _previousVolume=initialVolume>=VolumeScale.AudibleThreshold?initialVolume:.5;
        _manualVolume=true;Volume.Value=initialVolume;_manualVolume=false;UpdateSound();
        UpdateOrder();
    }
    private void UpdateOrder()
    {
        _repeatButton.Content=Icon(_repeat?"repeat-1":"repeat",17,_repeat?"Signal":"Muted");
        _repeatButton.IsEnabled=CanPlayOnDesktop(_current);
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
        Store.Prefs.Shuffle=!Store.Prefs.Shuffle;
        SaveSoon();
        UpdateOrder();
        if(_link.Connected){Notify(Loc.T("PluginShuffleInfo"));return;}
        if(_pendingPages is {} tail)_pendingPages=tail with {Shuffle=Store.Prefs.Shuffle};
        if(_followingPlaylist is {} follow)_followingPlaylist=(follow.Source,follow.Pages with {Shuffle=Store.Prefs.Shuffle});
        if(_awaitingGame!=null)_awaitingOrder=Store.Prefs.Shuffle;
        else if(!CompleteSingleShuffle() && _queue.Count>1)
        {
            if(DesktopShuffle)
            {
                if(_originalOrder.Count==0)_originalOrder=[.._queue];
                if(_queueIndex>=_queue.Count-1)
                {
                    var current=_queue[_queueIndex];
                    var remaining=_queue.Where((t,idx)=>idx!=_queueIndex && t.Id!=current.Id).ToList();
                    if(remaining.Count==0)remaining=_queue.Where((_,idx)=>idx!=_queueIndex).ToList();
                    if(remaining.Count>0)
                    {
                        _queue=[current,..SmartShuffled(remaining,[current],_playbackOrigin)];
                        _queueIndex=0;
                    }
                }
                else
                {
                    int after=Math.Max(0,_queueIndex+1);
                    _queue=[.._queue.Take(after),..SmartShuffled(_queue.Skip(after),_queue.Take(after),_playbackOrigin)];
                }
            }
            else RestoreQueueOrder(alignCurrent:true);
        }
        if(_page==Page.Queue)QueuePage();
        RefreshNowPanel();
        RefreshTaskbarTransport();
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
    internal static List<Track> Shuffled(IEnumerable<Track> tracks)=>SmartShuffle.Shuffle(tracks);
    private string PreferredActiveGameStation()
    {
        // Catalog play/queue commands must never target the device's station.
        string station=_link.Current is { Tuned: true, StationId.Length: > 0 } st
            ? st.StationId : Store.PreferredGameStation();
        return station==LocalStationId ? "DJ_MIXER" : station;
    }
    private string? ResolveStationForMix(Mix? mix)
    {
        if(mix==null || mix.Id==LocalStationId)return null;
        if(mix.Id=="DJ_MIXER")return "DJ_MIXER";
        if(Store.Stations.Any(s=>s.Id==mix.Id))return mix.Id;
        if(RadioIdFor(mix) is {} mirrored && mirrored!=LocalStationId && Store.Stations.Any(s=>s.Id==mirrored))
            return mirrored;
        return null;
    }
    private string ResolveTargetGameStation(bool dj,out bool singleTrackOnly)=>
        ResolveTargetGameStationFor(dj,null,out singleTrackOnly);
    private string ResolveTargetGameStationFor(bool dj,Mix? origin,out bool singleTrackOnly)
    {
        if(dj)
        {
            singleTrackOnly=true;
            return "DJ_MIXER";
        }
        if(origin!=null)
        {
            if(ResolveStationForMix(origin) is {} originStation)
            {
                singleTrackOnly=true;
                return originStation;
            }
            singleTrackOnly=false;
            return PreferredActiveGameStation();
        }
        if(_page==Page.Playlist && _activeList is {} active)
        {
            if(ResolveStationForMix(active) is {} activeStation)
            {
                singleTrackOnly=true;
                return activeStation;
            }
            singleTrackOnly=false;
            return PreferredActiveGameStation();
        }
        if(_page==Page.Search)
        {
            singleTrackOnly=true;
            return PreferredActiveGameStation();
        }
        if(_page==Page.Queue)
        {
            if(ResolveStationForMix(_playbackOrigin) is {} queueStation)
            {
                singleTrackOnly=true;
                return queueStation;
            }
            singleTrackOnly=false;
            return PreferredActiveGameStation();
        }
        singleTrackOnly=true;
        return PreferredActiveGameStation();
    }
    // The plugin reports positive IDs for both sources. A file can only be
    // resolved by its station and the device index, never by a catalog lookup.
    private static bool MatchesLiveTrack(PlayState live,Track? song) =>
        live.Id>0 && song!=null && (live.StationId==LocalStationId
            ? song.IsLocal && song.Id==-live.Id
            : !song.IsLocal && song.Id==live.Id);

    private static bool SameGameRecording(PlayState left,PlayState right) =>
        left.Id==right.Id && (left.StationId==LocalStationId)==(right.StationId==LocalStationId);

    private Track? IndexedLocalStationTrack(long nativeId) =>
        nativeId>0 && Track.IsLocalId(-nativeId) &&
        FindLocalStationTrack(nativeId) is {IsLocal:true,Unavailable:false} song && song.Id==-nativeId ? song : null;

    private bool CanControlGamePlayback()
    {
        if(LocalOnly && _link.Connected)
        {
            if(_link.Current is { DeviceOnly:true, StationId:LocalStationId, RequiresAuth:false, Authorized:false })return true;
            Notify(Loc.T("RestartWithPlugin"));return false;
        }
        if(_link.Connected && Store.RequiresProfile && _link.Current?.RequiresAuth!=true)
        {Notify(Loc.T("RestartWithPlugin"));return false;}
        if(_link is {Connected:true, Current.RequiresAuth:true, Current.Authorized:false})
        {if(!_api.SignedIn)Account();else Notify(_link.Notice.Length>0?_link.Notice:Loc.T("ConnectingToTheRadio"));return false;}
        return true;
    }

    private void TuneLocalStationInGame(Track? track=null)
    {
        if(!GameIntegrationEnabled || !_link.Connected || !Store.Stations.Any(s=>s.Id==LocalStationId))
        {Notify(Loc.T("LocalDesktopOnly"));return;}
        if(!LocalOnly && _link.Current is {RequiresAuth:true} && !_api.SignedIn){Account();return;}
        if(!CanControlGamePlayback())return;
        EnsureLocalIndex();
        if(track!=null && (!track.IsLocal || track.Unavailable || !Track.IsLocalId(track.Id) ||
            IndexedLocalStationTrack(-track.Id)==null))
        {Notify(Loc.T("LocalTrackMissing"));return;}

        NewPlayRequest();
        ClearAudioNote();
        int revision=_playRevision;
        // Never send a filename, a desktop queue, or a generic play command.
        object command=track==null
            ? new {cmd="tune",station=LocalStationId}
            : new {cmd="local",station=LocalStationId,localId=-track.Id};
        RunStationCommand(async token=>{
            if(track==null)await _link.Send(command,token);
            else if(!await _link.SendLocalSelection(command,token,()=>!_shutting && revision==_playRevision &&
                _link.Connected && Store.Stations.Any(s=>s.Id==LocalStationId)))return;
            if(!_shutting && revision==_playRevision)
                Notify(Loc.F(track==null?"SwitchedToInGame":"SentToInGame",StationTitle(LocalStationId)));
        });
    }

    private void TuneStationInGame(string stationKey,bool clearManualQueue=false)
    {
        if(!_link.Connected)return;
        if(stationKey==LocalStationId){TuneLocalStationInGame();return;}
        ClearAudioNote();
        Run(async()=>{
            if(clearManualQueue) await _link.Send(new { cmd="clear_queue", station=stationKey }, Life);
            else await _link.Send(new { cmd="tune", station=stationKey }, Life);
            Notify(clearManualQueue && stationKey=="DJ_MIXER"
                ? Loc.F("DynamicMixRestored",Store.MainStation)
                : Loc.F("SwitchedToInGame",StationTitle(stationKey)));
        });
    }
    private void ClearGameQueueClick(object s,RoutedEventArgs e)=>ClearGameQueue();
    private void ClearGameQueue()
    {
        if(!_link.Connected)return;
        string station=_link.Current is { StationId.Length: > 0 } live ? live.StationId : PreferredActiveGameStation();
        TuneStationInGame(station,clearManualQueue:true);
    }
    private void StartFrom(Track start,IEnumerable<Track>? collection=null,bool? shuffle=null)
    {
        var origin=collection==null ? null :
            ReferenceEquals(collection,_queue) ? _playbackOrigin :
            _page==Page.LocalFiles && start.IsLocal ? LocalFilesMix() :
            _page==Page.Playlist && _activeList is {} active &&
                (ReferenceEquals(collection,_visibleTracks) || ReferenceEquals(collection,active.Tracks))
                ? active : AvailableLists().FirstOrDefault(m=>ReferenceEquals(collection,m.Tracks));
        PlaySelection(start,collection,shuffle,origin);
    }

    private void PlaySelection(Track start,IEnumerable<Track>? collection,bool? shuffle,Mix? origin)
    {
        if(LocalOnly && !start.IsLocal)return;
        if(start.IsLocal)
        {
            if(_link.Connected){TuneLocalStationInGame(start);return;}
            if(!CanPlayOnDesktop(start)){Notify(Loc.T("LocalDesktopOnly"));return;}
            if(start.Unavailable){Notify(Loc.T("LocalTrackMissing"));return;}
        }
        else if(_restoringProfile){Notify(Loc.T("Loading"));return;}
        NewPlayRequest();
        CancelGameHandoffHydration();
        if(!start.IsLocal && Store.RequiresProfile && !_api.SignedIn){Account();return;}
        if(!start.IsLocal && NeedsPlaybackConsent){RequestTidalAccess();return;}
        if(!CanControlGamePlayback())return;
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
        if(i<0 && CanPlayOnDesktop(start) && origin!=null){Notify(Loc.T("TrackNoLongerInList"));return;}
        if(i<0){rows.Insert(0,start);i=0;}
        bool supports=_link.Current?.ShuffleSupported==true;
        bool dj=ReferenceEquals(collection,_djMixTracks) || origin is {Kind:ListKind.Radio,Id:"DJ_MIXER"};
        bool random=shuffle??(supports?_link.Current!.Shuffle:Store.Prefs.Shuffle);
        if(!_link.Connected && !CanPlayOnDesktop(start))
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
            if(_playingDjMix)_djQueueSelection=_djMixTracks;
            if(!_link.Connected && _activeOrder!=DesktopShuffle)UpdateOrder();
        }
        _followingPlaylist=DesktopPlayback && _page==Page.Playlist && _viewTask is {} source && _readingPlaylist==source &&
            ReferenceEquals(collection,_visibleTracks) && _activeList is { Kind: ListKind.Personal or ListKind.Favorites } active
            ? (source,CapturePlaylistPages(active,random)) : null;
        if(!_link.Connected)_originalOrder=[..rows];
        if(random && !supports)
        {rows=[start,..SmartShuffled(rows.Where(t=>t.Id!=start.Id),[start],origin)];i=0;}
        if(_link.Connected)
        {
            ClearAudioNote();
            int revision=_playRevision;
            Mix? effectiveOrigin=origin ?? (ReferenceEquals(collection,_queue) ? _playbackOrigin : null);
            string targetStation=ResolveTargetGameStationFor(dj,effectiveOrigin,out bool singleTrackOnly);
            var ordered=(random && supports
                ? rows.Skip(i).Concat(rows.Take(i)) : rows.Skip(i)).Where(t=>!t.IsLocal && t.Id>0).DistinctBy(t=>t.Id).Take(100).ToList();
            Run(async()=>{
                object payload = (singleTrackOnly || ordered.Count==1)
                    ? new{cmd="play",id=start.Id,station=targetStation}
                    : supports
                        ? new{cmd="queue",ids=ordered.Select(t=>t.Id).ToArray(),artists=ArtistGroups(ordered),enabled=random,station=targetStation}
                        : new{cmd="queue",ids=ordered.Select(t=>t.Id).ToArray(),station=targetStation};
                try
                {
                    await _link.Send(payload,Life);
                }
                catch(HumanError ex) when(ex.Message==Loc.T("PluginRejectedCommand") && _link.Connected && targetStation!="DJ_MIXER")
                {
                    // Station was added to RadioPlugin.json after the game started; target the active in-game station cleanly.
                    object fallbackPayload = (singleTrackOnly || ordered.Count==1)
                        ? new{cmd="play",id=start.Id}
                        : supports
                            ? new{cmd="queue",ids=ordered.Select(t=>t.Id).ToArray(),artists=ArtistGroups(ordered),enabled=random}
                            : new{cmd="queue",ids=ordered.Select(t=>t.Id).ToArray()};
                    await _link.Send(fallbackPayload,Life);
                }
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
            _queue=rows;_queueIndex=i;
            if(random)CompleteSingleShuffle();
            StartDesktop(start);
            if(_queue.Any(t=>!t.IsResolved && !string.IsNullOrEmpty(t.SpotifyUri)))Run(()=>PreResolveUpcomingSpotifyQueueAsync(),true);
        }
    }
    private void SendWhenConnected(List<Track> selection,bool random=false)
    {
        if(!GameIntegrationEnabled || selection.Count==0)return;
        if(selection.Any(t=>t.IsLocal)){Notify(Loc.T("LocalDesktopOnly"));return;}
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
        if(t.IsLocal){EnqueueLocalSelection([t]);return;}
        if(LocalOnly)return;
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
    private void EnqueueLocalSelection(List<Track> songs)
    {
        if(GameAudio){Notify(Loc.T("LocalDesktopOnly"));return;}
        var playable=songs.Where(IsTrackAvailable).ToList();
        if(playable.Count==0){Notify(Loc.T("LocalTrackMissing"));return;}
        if(_queue.Count==0 && _playbackOrigin==null && _current!=null && CanPlayOnDesktop(_current) && _current.Id!=playable[0].Id)
        {_queue.Add(_current);_queueIndex=0;}
        _queue.AddRange(playable);
        if((_current==null || !CanPlayOnDesktop(_current)) && _queue[0].IsLocal)
        {
            _queueIndex=0;
            _current=_queue[0];
            _resumePoint=new ResumePoint(_current.Id,0,_current.Seconds*1000L);
            NowPlaying(true);
        }
        RefreshNowPanel();
        RefreshTaskbarTransport();
        if(_page==Page.Queue)QueuePage();
        Notify(playable.Count==1?Loc.T("TrackAddedToQueue"):Loc.T("Queue")+"  ·  "+Format.Count(_queue.Count));
    }
    private void StopDesktop()
    {
        CancelGameHandoffHydration();
        CloseDesktopAudio();
        UpdateDiscordPresence();
        UpdateMediaKeys();
    }
    private void CloseDesktopAudio(bool cancelHandoffHydration=true)
    {
        NewPlayRequest(refreshUi:false,cancelHandoffHydration:cancelHandoffHydration);
        _resumePoint=null;
        _failedSelection=false;
        var pending=_loadingAudio;_loadingAudio=null;if(pending!=null){try{pending.Cancel();}catch(ObjectDisposedException){}}
        _player.Close();
    }
    private void StartDesktop(Track track)=>OpenDesktop(track,null);
    private void OpenDesktop(Track track,ResumePoint? resume,int direction=0)
    {
        if(track.IsLocal && !CanPlayOnDesktop(track)){Notify(Loc.T("LocalDesktopOnly"));return;}
        if(track.IsLocal && track.Unavailable){Notify(Loc.T("LocalTrackMissing"));return;}
        if(!IsTrackAvailable(track)){Notify(Loc.T(track.SpatialOnly?"DjSpatialOnly":"DjUnavailable"));return;}
        if(!track.IsLocal && Store.RequiresProfile&&!_api.SignedIn){Account();return;}
        if(!track.IsResolved && !string.IsNullOrEmpty(track.SpotifyUri)){ResolveAndOpenDesktopSpotifyTrack(track,resume);return;}
        if(!CanPlayOnDesktop(track)){StartFrom(track,_queue,false);return;}
        bool preserveSameTrackHydration=_gameHandoffHydrateCts!=null && _current?.Id==track.Id &&
            _queueIndex>=0 && _queueIndex<_queue.Count && _queue[_queueIndex].Id==track.Id;
        CloseDesktopAudio(cancelHandoffHydration:!preserveSameTrackHydration);
        _resumePoint=resume;
        ClearAudioNote();
        _toasts.Stop();Toast.Visibility=MiniNotice.Visibility=Visibility.Collapsed;
        if(track.Cover.Length==0 && Store.Tracks.TryGetValue(track.Id,out var enriched) && enriched.Cover.Length>0)
            track=enriched with { AddedAt=track.AddedAt };
        _current=track;
        UpdateOrder();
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
            bool openingLocal=track.IsLocal;
            try
            {
                // A stream request must match the selected row even if a different
                // release happens to have a similar title and artist.
                long hintDurationMs = Math.Max(track.Seconds * 1000L, resume?.DurationMs ?? 0L);
                var data=track.LocalPath is { Length:>0 } path
                    ? await Task.Run(()=>PlaybackBuffer.OpenLocal(path,token),token)
                    : await api.OpenPlayback(track.Id,quality,hintDurationMs,token);
                openingLocal=false;
                if(IsStale() || !CanPlayOnDesktop(track))
                {data.Dispose();return;}
                double vol=VolumeScale.Sanitize(Store.Prefs.PreviewVolume,.5);
                Store.Prefs.PreviewVolume=vol;
                if(!double.IsFinite(Volume.Value) || Math.Abs(Volume.Value-vol)>1e-6)
                {
                    _manualVolume=true;Volume.Value=vol;_manualVolume=false;UpdateSound();
                }
                _player.Start(data,vol,resume?.PositionMs??0);
                _resumePoint=null;
                if(!track.IsLocal)
                {
                    Store.Remember(track);RecordShufflePlayed(track);SaveSoon();_offset=0;
                    ShowShelf();
                }
                else
                {
                    RecordShufflePlayed(track);
                }
                if(_page==Page.Queue)QueuePage();
                if(!track.IsLocal && _playingDjMix && !_refillingDjMix && _queue.Count-_queueIndex<=3)
                    Run(()=>RefillDjMixQueueAsync(track.Id),true);
            }
            catch(Exception error) when(openingLocal && error is not OperationCanceledException)
            {
                if(IsStale())return;
                bool missing=error is FileNotFoundException or DirectoryNotFoundException;
                Notify(Loc.T(missing?"LocalTrackMissing":"LocalReadFailed"));
                // A file can disappear between scanning its folder and reaching
                // its turn. Continue in the requested direction without wrapping
                // or overriding a subsequent click, pause or change of source.
                int next=_queueIndex+direction;
                if(direction!=0 && next>=0 && next<_queue.Count && _queueIndex>=0 && _queueIndex<_queue.Count &&
                    _queue[_queueIndex].Id==track.Id)
                {
                    int revision=_playRevision;
                    _=Dispatcher.InvokeAsync(()=>
                    {
                        if(!_shutting && revision==_playRevision && !_link.Connected &&
                            next==_queueIndex+direction && next<_queue.Count)Advance(direction);
                    });
                }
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
            _queue.AddRange(DesktopShuffle?SmartShuffled(fresh,_queue):fresh);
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
        bool togglingSameDesktopTrack=_link.Current==null && _loadingAudio==null && !wasResolvingSpotify &&
            (_player.Open || HasResumePoint ||
             (_current!=null && _queueIndex>=0 && _queueIndex<_queue.Count && _queue[_queueIndex].Id==_current.Id));
        NewPlayRequest(cancelHandoffHydration:!togglingSameDesktopTrack);
        if(_link.Current is {} live)
        {
            if(live.RequiresAuth && !live.Authorized){if(!_api.SignedIn)Account();else Notify(_link.Notice);return;}
            if(live.Tuned && live.Id>0 && MatchesLiveTrack(live,_current)){Run(()=>_link.Send(new{cmd=live.Paused?"resume":"pause"},Life));return;}
            if(!live.Tuned && live.Paused && live.Id>0){Run(()=>_link.Send(new{cmd="resume"},Life));return;}
            if(live.StationId==LocalStationId){TuneLocalStationInGame();return;}
            if(_current!=null){StartFrom(_current);return;}
        }
        if(_loadingAudio!=null){StopDesktop();NowPlaying(true);return;}
        if(wasResolvingSpotify){NowPlaying(true);return;}
        if(!_player.IsPlaying && RemovedFromSource){Advance(1);return;}
        if(_player.Open){Safe(()=>_player.Toggle());NowPlaying(true);return;}
        if(HasResumePoint){OpenDesktop(_current!,_resumePoint);return;}
        if(_current==null)
        {
            ExpandPlayer();
            if(LocalOnly)
            {
                if(_page!=Page.LocalFiles)Navigate(Page.LocalFiles);
                if(_visibleTracks.Any(IsTrackAvailable))PlayLocalFiles(DesktopShuffle);
                else FocusTrackSearch();
            }
            else if(Store.RequiresProfile&&!_api.SignedIn)Account();
            else SearchBox.Focus();
            return;
        }
        if(_queueIndex>=0 && _queueIndex<_queue.Count && _queue[_queueIndex].Id==_current.Id)StartDesktop(_current);
        else StartFrom(_current);
    }
    private void Advance(int dir)
    {
        if(WaitForQueue(dir))return;
        if(dir>0 && WaitForQueueTail(automatic:false))return;
        bool wasResolvingSpotify=_resolvingSpotifyAudio!=null;
        int resolvingIndex=_queueIndex;
        NewPlayRequest();
        if(_link.Connected){Run(()=>_link.Send(new{cmd=dir>0?"next":"previous"},Life));return;}
        if(_queue.Count==0){Notify(Loc.T("TheQueueIsEmpty"));return;}
        if(dir>0)CompleteSingleShuffle();
        // After removal the cursor already points at the preceding row.
        int previousIndex=_queueIndex;
        int anchor=wasResolvingSpotify && resolvingIndex>=0 && resolvingIndex<_queue.Count ? resolvingIndex : _queueIndex;
        int next=Math.Max(0,anchor+(dir<0 && RemovedFromSource?0:dir));
        if(dir>0)
            while(next<_queue.Count && !IsTrackAvailable(_queue[next]))next++;
        if(next>=_queue.Count)
        {
            if(dir<=0 || !DesktopShuffle || anchor<0 || anchor>=_queue.Count)
            {Notify(Loc.T("YouveReachedTheEndOfTheQueue"));return;}
            // If the playing row was removed, anchor is the PREVIOUS row.
            // Do not skip it or put the removed song back on the new cycle.
            bool removed=!wasResolvingSpotify && _current!=null && _queue[anchor].Id!=_current.Id;
            var current=removed?_current!:_queue[anchor];
            var candidates=_queue.Where(t=>IsTrackAvailable(t) && t.Id!=current.Id).ToList();
            if(candidates.Count==0)
            {
                candidates=_queue.Where((t,idx)=>idx!=anchor && IsTrackAvailable(t)).ToList();
                if(candidates.Count==0){Notify(Loc.T("YouveReachedTheEndOfTheQueue"));return;}
            }
            if(_originalOrder.Count==0)_originalOrder=[.._queue];
            var cycle=SmartShuffled(candidates,[current],_playbackOrigin);
            if(!removed)cycle.Insert(0,current);
            _queue=cycle;
            next=removed?0:1;
            previousIndex=next-1;
            _queueIndex=next;
            if(_page==Page.Queue)QueuePage();
            RefreshNowPanel();
            RefreshTaskbarTransport();
        }
        _queueIndex=next;
        var nextTrack=_queue[next];
        if(!nextTrack.IsResolved && !string.IsNullOrEmpty(nextTrack.SpotifyUri))
            ResolveAndOpenDesktopSpotifyTrack(nextTrack,null,dir,previousIndex);
        else OpenDesktop(nextTrack,null,dir);
    }
    private bool _radioWasConnected;
    private const long GameHandoffTeardownWindowMs = 5000;
    private sealed record GameHandoff(
        PlayState? Last,
        PlayState? Audible,
        long AudibleTick,
        PlayState? Paused,
        long PausedTick,
        long DisconnectTick,
        int Profile);
    private GameHandoff? _pendingGameHandoff;
    private sealed record PcToGameHandoff(
        Track Track,
        long PositionMs,
        long DurationMs,
        string? MatchedStationId,
        bool WasDjMix,
        List<Track> Queue,
        int QueueIndex,
        List<Track> OriginalOrder,
        Mix? PlaybackOrigin,
        bool Shuffle,
        int ProfileRevision,
        long CapturedTickMs);
    private sealed record DispatchedPcHandoff(Track Track,long StartPositionMs,long DurationMs,long DispatchedTickMs)
    {
        public long TrackId => Track.Id;
    }
    private PcToGameHandoff? _pcToGameHandoff;
    private PcToGameHandoff? _preservedDesktopBeforeGame;
    private (PcToGameHandoff Snapshot, string TargetStation)? _lastPcHandoffQueue;
    private DispatchedPcHandoff? _dispatchedPcHandoff;
    private CancellationTokenSource? _pcHandoffDispatchCts;
    private CancellationTokenSource? _gameHandoffHydrateCts;
    private bool _pausedByGameLaunch;
    private bool _dispatchingPcHandoff;

    internal static long ComputeHandoffStartPositionMs(long positionMs,long durationMs)
    {
        const long maxIpcPositionMs=86_400_000L;
        if(positionMs<=0)return 0;
        if(durationMs>2000)
            return Math.Clamp(positionMs,0,Math.Min(maxIpcPositionMs,durationMs-2000));
        if(durationMs>0)
            return 0;
        return positionMs<1500?0:Math.Min(positionMs,maxIpcPositionMs);
    }

    internal static long ComputeGameToPcPositionMs(long positionMs,long durationMs)
    {
        const long maxIpcPositionMs=86_400_000L;
        if(positionMs<=0)return 0;
        if(durationMs>2000)
            return Math.Clamp(positionMs,0,Math.Min(maxIpcPositionMs,durationMs-2000));
        if(durationMs>0)
            return 0;
        return Math.Min(positionMs,maxIpcPositionMs);
    }

    private void CancelGameHandoffHydration()
    {
        var pending=_gameHandoffHydrateCts;
        if(pending!=null && _advanceAfterLoad?.Load==pending)_advanceAfterLoad=null;
        _gameHandoffHydrateCts=null;
        if(pending!=null){try{pending.Cancel();}catch(ObjectDisposedException){}}
    }

    private void CancelPcHandoffDispatch()
    {
        var pending=_pcHandoffDispatchCts;
        _pcHandoffDispatchCts=null;
        if(pending!=null){try{pending.Cancel();}catch(ObjectDisposedException){}}
    }

    private void ClearPcToGameHandoff()
    {
        CancelPcHandoffDispatch();
        _pcToGameHandoff=null;
        _preservedDesktopBeforeGame=null;
        _lastPcHandoffQueue=null;
        _dispatchedPcHandoff=null;
        _pausedByGameLaunch=false;
    }

    private PcToGameHandoff? CaptureCurrentDesktopHandoff(bool preserveLocal=false)
    {
        if(_current is not { } song || song.IsLocal && !preserveLocal)return null;
        long durMs=_player.Open && _player.Duration>0 ? _player.Duration : _resumePoint?.DurationMs ?? song.Seconds*1000L;
        long posMs=_player.Open ? _player.Position : _resumePoint?.PositionMs ?? 0L;
        if(durMs>0) posMs=Math.Clamp(posMs,0,Math.Max(0,durMs-1));
        else if(posMs<0) posMs=0;
        string? matchedStation=song.IsLocal ? null : ResolveStationForMix(_playbackOrigin);
        if(matchedStation=="DJ_MIXER") matchedStation=null;
        bool wasDjMix=_playingDjMix || _playbackOrigin is { Kind: ListKind.Radio, Id: "DJ_MIXER" };
        return new PcToGameHandoff(
            song,
            posMs,
            durMs,
            matchedStation,
            wasDjMix,
            [.._queue],
            _queueIndex,
            [.._originalOrder],
            _playbackOrigin,
            DesktopShuffle,
            _profileRevision,
            Environment.TickCount64);
    }

    private void FlushPendingSave()
    {
        if(!_save.IsEnabled)return;
        _save.Stop();
        Safe(Store.SavePreferences);
    }

    private void PauseDesktopForGameLaunch()
    {
        if(!GameIntegrationEnabled || _shutting || _link.Connected || !DesktopPlayback)return;
        FlushPendingSave();
        CancelGameHandoffHydration();
        bool activeLoading=_loadingAudio!=null || _resolvingSpotifyAudio!=null;
        if(!_player.IsPlaying && !activeLoading)return;
        var snapshot=CaptureCurrentDesktopHandoff();
        if(snapshot==null)return;
        _pcToGameHandoff=snapshot;
        _preservedDesktopBeforeGame=snapshot;
        _pausedByGameLaunch=true;
        if(_player.IsPlaying)
        {
            Safe(()=>_player.Toggle());
        }
        else if(activeLoading)
        {
            var pending=_loadingAudio;_loadingAudio=null;
            if(pending!=null){try{pending.Cancel();}catch(ObjectDisposedException){}}
            CancelPendingSpotifyResolve(refreshUi:false);
            _resumePoint=new ResumePoint(snapshot.Track.Id,snapshot.PositionMs,snapshot.DurationMs);
        }
        NowPlaying(true);
    }

    private void OnGameClosedWithoutPipe()
    {
        CancelPcHandoffDispatch();
        bool wasPaused=_pausedByGameLaunch;
        _pausedByGameLaunch=false;
        _pcToGameHandoff=null;
        _preservedDesktopBeforeGame=null;
        _lastPcHandoffQueue=null;
        _dispatchedPcHandoff=null;
        if(wasPaused)NowPlaying(true);
    }

    private void SuspendDesktopAudioForGame()
    {
        FlushPendingSave();
        bool hadActiveDesktop=_player.IsPlaying || _loadingAudio!=null || _resolvingSpotifyAudio!=null;
        if(_current?.IsLocal==true && (_player.Open || _loadingAudio!=null || _resumePoint!=null))
        {
            // Keep a bookmark for an untuned game. It is never dispatched.
            _pcToGameHandoff=null;
            _preservedDesktopBeforeGame=CaptureCurrentDesktopHandoff(preserveLocal:true);
        }
        else if(_pcToGameHandoff==null && hadActiveDesktop)
        {
            var snapshot=CaptureCurrentDesktopHandoff();
            if(snapshot!=null)
            {
                _pcToGameHandoff=snapshot;
                _preservedDesktopBeforeGame=snapshot;
            }
        }
        else if(_preservedDesktopBeforeGame==null && (_player.Open || _resumePoint!=null) && _current!=null)
        {
            _preservedDesktopBeforeGame=CaptureCurrentDesktopHandoff();
        }
        _pausedByGameLaunch=false;
        _resumePoint=null;
        _failedSelection=false;
        var pending=_loadingAudio;_loadingAudio=null;
        if(pending!=null){try{pending.Cancel();}catch(ObjectDisposedException){}}
        CancelPendingSpotifyResolve(refreshUi:false);
        _player.Close();
        UpdateDiscordPresence();
        UpdateMediaKeys();
    }

    private void TryDispatchPcToGameHandoff(PlayState state)
    {
        if(_dispatchingPcHandoff || _pcToGameHandoff is not {} handoff || !_link.HasLivePipe)return;
        if(state.RequiresAuth && !state.Authorized)return;
        _pcToGameHandoff=null;
        _pausedByGameLaunch=false;
        if(handoff.ProfileRevision!=_profileRevision || Environment.TickCount64-handoff.CapturedTickMs>10*60_000)
            return;

        string targetStation;
        if(!string.IsNullOrEmpty(handoff.MatchedStationId) && Store.Stations.Any(s=>s.Id==handoff.MatchedStationId))
            targetStation=handoff.MatchedStationId;
        else if(handoff.WasDjMix)
            targetStation="DJ_MIXER";
        else
            targetStation=PreferredActiveGameStation();

        if(handoff.Queue.Count>1)
            _lastPcHandoffQueue=(handoff,targetStation);

        long startPosMs=handoff.Track.Id>0
            ? ComputeHandoffStartPositionMs(handoff.PositionMs,handoff.DurationMs)
            : 0L;

        // Already playing the exact track on the target station at roughly the same timestamp -> do not restart it.
        if(state.Tuned && !state.Paused && handoff.Track.Id>0 && state.Id==handoff.Track.Id &&
           string.Equals(state.StationId,targetStation,StringComparison.Ordinal) &&
           (startPosMs==0 || Math.Abs(state.PositionMs-startPosMs)<=5000))
            return;

        List<(object Payload,bool UsesPositionMs,string? NotifyStation)> candidates=[];
        if(handoff.Track.Id>0)
        {
            if(startPosMs>0)
            {
                candidates.Add((new{cmd="play",id=handoff.Track.Id,station=targetStation,positionMs=startPosMs},true,targetStation));
                if(targetStation!="DJ_MIXER")
                    candidates.Add((new{cmd="play",id=handoff.Track.Id,positionMs=startPosMs},true,null));
                candidates.Add((new{cmd="play",id=handoff.Track.Id,station=targetStation},false,targetStation));
                if(targetStation!="DJ_MIXER")
                    candidates.Add((new{cmd="play",id=handoff.Track.Id},false,null));
            }
            else
            {
                candidates.Add((new{cmd="play",id=handoff.Track.Id,station=targetStation},false,targetStation));
                if(targetStation!="DJ_MIXER")
                    candidates.Add((new{cmd="play",id=handoff.Track.Id},false,null));
            }
        }
        else
        {
            candidates.Add((new{cmd="tune",station=targetStation},false,targetStation));
        }

        int revision=_playRevision;
        _dispatchingPcHandoff=true;
        CancelPcHandoffDispatch();
        var dispatchCts=CancellationTokenSource.CreateLinkedTokenSource(Life);
        _pcHandoffDispatchCts=dispatchCts;
        var dispatchToken=dispatchCts.Token;
        long effectiveDurationMs=handoff.DurationMs>0 ? handoff.DurationMs : handoff.Track.Seconds*1000L;
        var activeDispatch=handoff.Track.Id>0
            ? new DispatchedPcHandoff(handoff.Track,startPosMs,effectiveDurationMs,Environment.TickCount64)
            : null;
        _dispatchedPcHandoff=activeDispatch;
        if(handoff.Track.Id>0 && _current?.Id!=handoff.Track.Id)_current=handoff.Track;
        Run(async()=>{
            const long maxBootRetryMs=45_000;
            bool succeeded=false;
            bool usedPositionMs=false;
            long retryStartMs=Environment.TickCount64;
            try
            {
                foreach(var (payload,usesPos,notifyStation) in candidates)
                {
                    if(startPosMs>0 && !usesPos && ReferenceEquals(_dispatchedPcHandoff,activeDispatch))
                        _dispatchedPcHandoff=null;
                    bool rejected=false;
                    for(int attempt=0;;attempt++)
                    {
                        if(_shutting || !_link.Connected || !_link.HasLivePipe || revision!=_playRevision || dispatchToken.IsCancellationRequested)return;
                        try
                        {
                            await _link.Send(payload,Life);
                            succeeded=true;
                            usedPositionMs=usesPos;
                            if(activeDispatch!=null && ReferenceEquals(_dispatchedPcHandoff,activeDispatch))
                            {
                                activeDispatch=activeDispatch with { DispatchedTickMs=Environment.TickCount64 };
                                _dispatchedPcHandoff=activeDispatch;
                            }
                            if(!_shutting && revision==_playRevision && notifyStation!=null)
                                Notify(Loc.F("HandedOffToGame",StationTitle(notifyStation)));
                            return;
                        }
                        catch(HumanError ex) when((ex.Message==Loc.T("TuneInToStation") || ex.Message==Loc.T("WaitForTrackChange")) &&
                            Environment.TickCount64-retryStartMs<maxBootRetryMs)
                        {
                            int delayMs=attempt<6?350:500;
                            await Task.Delay(delayMs,dispatchToken);
                        }
                        catch(HumanError ex) when(ex.Message==Loc.T("PluginRejectedCommand") && _link.Connected && _link.HasLivePipe)
                        {
                            rejected=true;
                            break;
                        }
                    }
                    if(!rejected)break;
                }
            }
            catch(Exception ex) when(ex is HumanError or OperationCanceledException){}
            finally
            {
                _dispatchingPcHandoff=false;
                if(ReferenceEquals(_pcHandoffDispatchCts,dispatchCts))_pcHandoffDispatchCts=null;
                dispatchCts.Dispose();
                bool clearHold=!succeeded || (startPosMs>0 && !usedPositionMs);
                if(clearHold && ReferenceEquals(_dispatchedPcHandoff,activeDispatch))
                {
                    _dispatchedPcHandoff=null;
                    if(!_shutting)NowPlaying(true);
                }
            }
        },silent:true);
    }

    private bool TryGetActivePcHandoff(PlayState? live,out DispatchedPcHandoff held)
    {
        held=default!;
        if(live==null || live.StationId==LocalStationId || !_link.HasLivePipe)return false;
        if(_dispatchedPcHandoff is {} pending)
        {
            if(live.FailedId==pending.TrackId)return false;
            if(live.PendingId>0 && live.PendingId!=pending.TrackId)return false;
            if(live.Id==pending.TrackId)
            {
                bool targetSettled=(pending.StartPositionMs>0 && live.PositionMs>=pending.StartPositionMs) ||
                    (!live.Buffering && live.PendingId==0 && (live.PositionMs>0 || pending.StartPositionMs==0));
                if(targetSettled)return false;
                bool targetWaiting=_dispatchingPcHandoff || live.PendingId==pending.TrackId || live.Buffering || live.PositionMs==0;
                if(!targetWaiting)return false;
            }
            else
            {
                bool replacedByOtherLive=!_dispatchingPcHandoff &&
                    live.Tuned && !live.Buffering && live.PendingId==0 &&
                    live.Id>0 && live.PositionMs>0;
                if(replacedByOtherLive)return false;
            }
            if(!_dispatchingPcHandoff && live.PendingId!=pending.TrackId &&
               Environment.TickCount64-pending.DispatchedTickMs>20_000)
                return false;
            held=pending;
            return true;
        }
        if(_pcToGameHandoff is { Track.Id: > 0 } queued &&
           queued.ProfileRevision==_profileRevision &&
           Environment.TickCount64-queued.CapturedTickMs<=10*60_000 &&
           live.FailedId!=queued.Track.Id &&
           (live.PendingId==0 || live.PendingId==queued.Track.Id))
        {
            long queuedStart=ComputeHandoffStartPositionMs(queued.PositionMs,queued.DurationMs);
            long queuedDur=queued.DurationMs>0 ? queued.DurationMs : queued.Track.Seconds*1000L;
            held=new DispatchedPcHandoff(queued.Track,queuedStart,queuedDur,queued.CapturedTickMs);
            return true;
        }
        return false;
    }

    private bool ShouldHoldPcHandoffClock(PlayState? live,out DispatchedPcHandoff held) =>
        TryGetActivePcHandoff(live,out held) &&
        (held.StartPositionMs>0 || (live!=null && live.Id!=held.TrackId));

    private bool RestorePreservedDesktopAfterUntunedGame()
    {
        if(_preservedDesktopBeforeGame is not {} preserved || !CanPlayOnDesktop(preserved.Track))return false;
        _preservedDesktopBeforeGame=null;
        if(preserved.ProfileRevision!=_profileRevision || !preserved.Track.IsLocal && preserved.Track.Id<=0)return false;
        _queue=preserved.Queue.Count>0 ? [..preserved.Queue] : [preserved.Track];
        _originalOrder=preserved.OriginalOrder.Count>0 ? [..preserved.OriginalOrder] : [.._queue];
        _queueIndex=Math.Clamp(preserved.QueueIndex,0,_queue.Count-1);
        SetPlaybackOrigin(preserved.PlaybackOrigin,preserved.WasDjMix);
        _current=preserved.Track;
        _resumePoint=new ResumePoint(preserved.Track.Id,preserved.PositionMs,preserved.DurationMs);
        UpdateOrder();
        NowPlaying(true);
        if(_page==Page.Queue)QueuePage();
        return true;
    }

    private bool CompleteGameHandoff()
    {
        if(_pendingGameHandoff is not {} pending || _gameDetected || _link.Connected)return false;
        CancelPcHandoffDispatch();
        _pendingGameHandoff=null;
        _pcToGameHandoff=null;
        _dispatchedPcHandoff=null;
        _pausedByGameLaunch=false;
        if(_shutting || pending.Profile!=_profileRevision)
        {
            _preservedDesktopBeforeGame=null;
            _lastPcHandoffQueue=null;
            return false;
        }
        if(TryHandoffFromGame(pending))
        {
            _preservedDesktopBeforeGame=null;
            _lastPcHandoffQueue=null;
            return true;
        }
        _lastPcHandoffQueue=null;
        return RestorePreservedDesktopAfterUntunedGame();
    }
    private PlayState? _lastGameState;
    private PlayState? _lastAudibleGameState;
    private long _lastAudibleGameTickMs;
    private PlayState? _lastPausedGameState;
    private long _lastPausedGameTickMs;
    internal bool CheckGameHandoffInTest { get; init; }

    private Track? BuildGameHandoffTrack(PlayState state)
    {
        if (state.StationId == LocalStationId)
        {
            if (state.RequiresAuth && (!state.Authorized || !_api.SignedIn)) return null;
            var local = IndexedLocalStationTrack(state.Id);
            return local != null && CanPlayOnDesktop(local) ? local : null;
        }
        if (!DesktopPlayback || !_api.SignedIn) return null;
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

    private static Track MergeHandoffTrackMetadata(Track song, Track catalogRow)
    {
        if (catalogRow.Id != song.Id) return song;
        return song with
        {
            Title = song.Title.Length > 0 ? song.Title : catalogRow.Title,
            Artist = song.Artist.Length > 0 ? song.Artist : catalogRow.Artist,
            Album = song.Album.Length > 0 ? song.Album : catalogRow.Album,
            Cover = song.Cover.Length > 0 ? song.Cover : catalogRow.Cover,
            Seconds = song.Seconds > 0 ? song.Seconds : catalogRow.Seconds,
            Quality = song.Quality.Length > 0 ? song.Quality : catalogRow.Quality,
            AlbumId = song.AlbumId > 0 ? song.AlbumId : catalogRow.AlbumId,
            Credits = song.Credits ?? (catalogRow.Artist == song.Artist ? catalogRow.Credits : null),
            AddedAt = song.AddedAt ?? catalogRow.AddedAt
        };
    }

    private bool MatchesGameQueue(PlayState state)=>
        (state.StationId==LocalStationId ? !state.Shuffle && !DesktopShuffle && _playbackOrigin?.Id==LocalStationId : state.ManualQueue) &&
        state.QueueCount==_queue.Count && state.QueueIndex>=0 && state.QueueIndex<_queue.Count &&
        MatchesLiveTrack(state,_queue[state.QueueIndex]);

    private Mix? ResolveHydratedStationMix(string stationId, out bool incomplete)
    {
        incomplete = false;
        if (string.IsNullOrEmpty(stationId) || string.Equals(stationId, "DJ_MIXER", StringComparison.Ordinal))
            return null;

        Mix? best = null;
        Mix? partial = null;
        void Consider(Mix? candidate)
        {
            if (candidate is not { Tracks.Count: > 0 }) return;
            int availableCount = candidate.Tracks.Count(IsTrackAvailable);
            if (availableCount == 0) return;
            bool isComplete = candidate.Total <= 0 || candidate.Tracks.Count >= candidate.Total;
            if (isComplete && availableCount > 1)
            {
                best ??= candidate;
                return;
            }
            if (partial == null || candidate.Tracks.Count > partial.Tracks.Count)
                partial = candidate;
        }

        // Priority 1: _stationData[stationId]
        Consider(_stationData.GetValueOrDefault(stationId));
        if (best != null) return best;

        // Priority 2: _library, linked TIDAL/Spotify playlist, active view, AvailableLists()
        Consider(_library.FirstOrDefault(m => string.Equals(m.Id, stationId, StringComparison.Ordinal)));
        if (best != null) return best;

        Consider(LinkedPlaylist(stationId));
        if (best != null) return best;

        if (_activeList is { Tracks.Count: > 0 } active &&
            (string.Equals(active.Id, stationId, StringComparison.Ordinal) ||
             string.Equals(RadioIdFor(active), stationId, StringComparison.Ordinal) ||
             (SourceOf(stationId) is { IsPublic: true } pub &&
              string.Equals(active.Id, pub.PlaylistId, StringComparison.OrdinalIgnoreCase))))
        {
            Consider(active);
            if (best != null) return best;
        }

        foreach (var list in AvailableLists())
        {
            if (string.Equals(list.Id, stationId, StringComparison.Ordinal) ||
                string.Equals(RadioIdFor(list), stationId, StringComparison.Ordinal))
            {
                Consider(list);
                if (best != null) return best;
            }
        }

        if (partial != null)
        {
            incomplete = partial.Total > partial.Tracks.Count;
            return partial;
        }
        return null;
    }

    private void ApplyStationQueue(ref Track song, Mix stationMix, int preferredIndex = -1)
    {
        var currentSong = song;
        long songId = currentSong.Id;
        var rows = stationMix.Tracks.Where(IsTrackAvailable).ToList();
        int idx = preferredIndex >= 0 && preferredIndex < rows.Count && rows[preferredIndex].Id == songId
            ? preferredIndex : rows.FindIndex(t => t.Id == songId);
        if (idx < 0)
        {
            rows.Insert(0, currentSong);
            idx = 0;
        }
        else
        {
            currentSong = MergeHandoffTrackMetadata(currentSong, rows[idx]);
            rows[idx] = currentSong;
        }
        song = currentSong;
        _originalOrder = [.. rows];
        if (DesktopShuffle && rows.Count > 1)
        {
            var current = rows[idx];
            rows = [current, .. SmartShuffled(rows.Where((t, k) => k != idx && t.Id != songId), [current], stationMix)];
            idx = 0;
        }
        _queue = rows;
        _queueIndex = idx;
        SetPlaybackOrigin(stationMix, djMix: false);
    }

    private bool AlignQueueForGameHandoff(ref Track song, PlayState state)
    {
        if (state.StationId == LocalStationId)
        {
            // Rebuild from the ordered device index only when control returns
            // to the desktop. Native shuffle never transfers a queue over IPC.
            ApplyStationQueue(ref song, LocalStationMix(), state.QueueIndex);
            return false;
        }
        var currentSong = song;
        long songId = currentSong.Id;
        if (MatchesGameQueue(state) && _queue.Count > 1)
        {
            _queueIndex = state.QueueIndex;
            if (_originalOrder.Count == 0) _originalOrder = [.. _queue];
            return false;
        }

        string stationId = state.StationId;
        Mix? stationMix = ResolveHydratedStationMix(stationId, out bool stationIncomplete);

        // A shared track can be on many stations. Only reuse the existing
        // shuffle when the station itself matches the desktop source AND the
        // queue is not a truncated 1-track dead end.
        bool sameStation = stationId == "DJ_MIXER" ? _playingDjMix && !state.ManualQueue :
            !string.IsNullOrEmpty(stationId) && _playbackOrigin is {} origin && IsPlaybackSource(origin) &&
            (origin.Id == stationId || RadioIdFor(origin) == stationId);
        bool existingQueueTooSmall = _queue.Count <= 1 ||
            (stationMix != null && stationMix.Tracks.Count(IsTrackAvailable) > _queue.Count);
        if (sameStation && !existingQueueTooSmall)
        {
            if (_originalOrder.Count == 0) _originalOrder = [.. _queue];
            if (_queueIndex >= 0 && _queueIndex < _queue.Count && _queue[_queueIndex].Id == songId) return false;
            int existingIdx = _queue.FindIndex(t => t.Id == songId);
            if (existingIdx >= 0)
            {
                _queueIndex = existingIdx;
                return false;
            }
        }

        // Priority 1 & 2: Hydrated station / linked playlist tracks
        if (stationMix is { Tracks.Count: > 0 })
        {
            ApplyStationQueue(ref song, stationMix);
            return stationIncomplete && _queue.Count <= 1;
        }

        // Priority 3: _djMixTracks when returning from DJ_MIXER (non-manual queue)
        bool isDj = !state.ManualQueue && string.Equals(stationId, "DJ_MIXER", StringComparison.Ordinal);
        if (isDj)
        {
            var djRows = _djMixTracks.Where(IsTrackAvailable).ToList();
            if (djRows.Count > 0)
            {
                int idx = djRows.FindIndex(t => t.Id == songId);
                if (idx < 0) { djRows.Insert(0, currentSong); idx = 0; }
                else { currentSong = MergeHandoffTrackMetadata(currentSong, djRows[idx]); djRows[idx] = currentSong; }
                song = currentSong;
                _originalOrder = [.. djRows];
                if (DesktopShuffle && djRows.Count > 1)
                {
                    var current = djRows[idx];
                    djRows = [current, .. SmartShuffled(djRows.Where((t, k) => k != idx && t.Id != songId), [current])];
                    idx = 0;
                }
                _queue = djRows;
                _queueIndex = idx;
                SetPlaybackOrigin(null, djMix: true);
                _djQueueSelection = _djMixTracks;
                return false;
            }
        }

        // Priority 4: Preserved desktop queue before game (matching station OR non-station PC->Game handoff containing track)
        PcToGameHandoff? preservedCandidate = _preservedDesktopBeforeGame ??
            (_lastPcHandoffQueue is {} lpq &&
             (string.IsNullOrEmpty(stationId) || string.Equals(lpq.TargetStation, stationId, StringComparison.Ordinal))
                ? lpq.Snapshot : null);
        if (preservedCandidate is { Queue.Count: > 1 } preserved && preserved.ProfileRevision == _profileRevision)
        {
            bool matchesStation = !string.IsNullOrEmpty(stationId) &&
                (string.Equals(preserved.MatchedStationId, stationId, StringComparison.Ordinal) ||
                 (preserved.PlaybackOrigin is {} po &&
                  (string.Equals(po.Id, stationId, StringComparison.Ordinal) ||
                   string.Equals(RadioIdFor(po), stationId, StringComparison.Ordinal))));
            bool isNonStationWithTrack = preserved.MatchedStationId == null &&
                preserved.PlaybackOrigin?.Kind != ListKind.Mixer &&
                preserved.Queue.Any(t => t.Id == songId) &&
                (string.IsNullOrEmpty(stationId) ||
                 (_lastPcHandoffQueue is {} lpqMatch && string.Equals(lpqMatch.TargetStation, stationId, StringComparison.Ordinal)));
            if (matchesStation || isNonStationWithTrack)
            {
                var rows = preserved.Queue.Where(IsTrackAvailable).ToList();
                if (rows.Count > 1)
                {
                    var origRows = preserved.OriginalOrder.Count > 0
                        ? preserved.OriginalOrder.Where(IsTrackAvailable).ToList()
                        : [.. rows];
                    int idx = rows.FindIndex(t => t.Id == songId);
                    if (idx < 0) { rows.Insert(0, currentSong); idx = 0; }
                    else { currentSong = MergeHandoffTrackMetadata(currentSong, rows[idx]); rows[idx] = currentSong; }
                    song = currentSong;
                    if (!origRows.Any(t => t.Id == songId)) origRows.Insert(0, currentSong);
                    _originalOrder = origRows;
                    if (DesktopShuffle && (preserved.Shuffle != true || idx == rows.Count - 1))
                    {
                        var current = rows[idx];
                        rows = [current, .. SmartShuffled(rows.Where((t, k) => k != idx && t.Id != songId), [current], preserved.PlaybackOrigin)];
                        idx = 0;
                    }
                    else if (!DesktopShuffle && preserved.Shuffle)
                    {
                        int origIdx = origRows.FindIndex(t => t.Id == songId);
                        if (origIdx >= 0) { rows = [.. origRows]; idx = origIdx; }
                    }
                    _queue = rows;
                    _queueIndex = idx;
                    SetPlaybackOrigin(preserved.PlaybackOrigin, djMix: preserved.WasDjMix);
                    return false;
                }
            }
        }

        // Only a confirmed dynamic station may add recommendations after this song.
        // For an unhydrated regular station, start immediately with [song] and hydrate asynchronously.
        _queue = [currentSong];
        _originalOrder = [currentSong];
        _queueIndex = 0;
        SetPlaybackOrigin(null, djMix: isDj);
        return isDj || (!string.IsNullOrEmpty(stationId) && !string.Equals(stationId, "DJ_MIXER", StringComparison.Ordinal));
    }

    private void StartGameHandoffStationHydration(string stationId, Track song)
    {
        CancelGameHandoffHydration();
        if (_shutting || _link.Connected || !DesktopPlayback || !_api.SignedIn) return;
        if (song.IsLocal || stationId == LocalStationId || string.IsNullOrEmpty(stationId)) return;
        if (string.Equals(stationId, "DJ_MIXER", StringComparison.Ordinal))
        {
            if (_playingDjMix && !_refillingDjMix && _api.CanSearchCatalog)
                Run(() => RefillDjMixQueueAsync(song.Id), true);
            return;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Life);
        _gameHandoffHydrateCts = cts;
        var api = _api;
        int profileRev = _profileRevision;
        var expectedQueue = _queue;
        Run(() => HydrateGameHandoffStationQueueAsync(stationId, song, api, profileRev, expectedQueue, cts), true);
    }

    private async Task HydrateGameHandoffStationQueueAsync(
        string stationId,
        Track song,
        MixerApi api,
        int profileRev,
        List<Track> expectedQueue,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        bool loaded = false;
        bool StillValid() =>
            !_shutting && !token.IsCancellationRequested && !_link.Connected && !_gameDetected &&
            !_pausedByGameLaunch && _awaitingGame == null && _playRequest == null &&
            _waitingForFirstPage == null && DesktopPlayback &&
            profileRev == _profileRevision && ReferenceEquals(api, _api) &&
            ReferenceEquals(expectedQueue, _queue) && _current?.Id == song.Id &&
            _queue.Count > 0 && _queueIndex >= 0 && _queueIndex < _queue.Count &&
            _queue[_queueIndex].Id == song.Id;

        try
        {
            Mix? fetched = null;
            if (!api.Personal && Format.MixerId(stationId))
            {
                fetched = await api.MixerList(stationId, token);
            }
            else if (api.Personal && Format.ValidId(stationId, true))
            {
                var seed = _stationData.GetValueOrDefault(stationId)
                    ?? _library.FirstOrDefault(m => string.Equals(m.Id, stationId, StringComparison.Ordinal))
                    ?? new Mix(stationId, StationTitle(stationId), "", 0, [],
                        string.Equals(stationId, "favorites", StringComparison.OrdinalIgnoreCase) ? ListKind.Favorites : ListKind.Personal);
                fetched = await api.FullList(seed, token);
            }
            else if (LinkedPlaylist(stationId) is {} linked)
            {
                if (linked.Kind == ListKind.PublicPlaylist && api.CanSearchCatalog && !api.Personal)
                    fetched = await api.PublicPlaylist(linked.Id, token);
                else if (linked.Kind is ListKind.Personal or ListKind.Favorites && _tidal is { SignedIn: true } tidal)
                    fetched = await tidal.FullList(linked, token);
            }

            if (!StillValid() || fetched is not { Tracks.Count: > 0 }) return;

            var available = fetched.Tracks.Where(IsTrackAvailable).ToList();
            if (available.Count == 0) return;

            int naturalIdx = available.FindIndex(t => t.Id == song.Id);
            if (naturalIdx < 0)
            {
                available.Insert(0, song);
                naturalIdx = 0;
            }
            else
            {
                var merged = MergeHandoffTrackMetadata(song, available[naturalIdx]);
                available[naturalIdx] = merged;
                _queue[_queueIndex] = merged;
                if (_current?.Id == merged.Id) _current = merged;
                if (_resumePoint is {} rp && rp.TrackId == merged.Id && rp.DurationMs <= 0 && merged.Seconds > 0)
                {
                    long mergedDur = merged.Seconds * 1000L;
                    _resumePoint = new ResumePoint(merged.Id, ComputeGameToPcPositionMs(rp.PositionMs, mergedDur), mergedDur);
                }
            }

            var currentTrack = _queue[_queueIndex];
            var existingBefore = _queue.Take(_queueIndex).ToList();
            var existingAfter = _queue.Skip(_queueIndex + 1).ToList();
            var alreadyQueuedIds = _queue.Select(t => t.Id).ToHashSet();

            _originalOrder = [.. available];

            if (DesktopShuffle)
            {
                var remaining = available
                    .Where((t, idx) => idx != naturalIdx && t.Id != song.Id && !alreadyQueuedIds.Contains(t.Id))
                    .ToList();
                if (remaining.Count > 0)
                {
                    var shuffledTail = SmartShuffled(remaining, _queue, fetched);
                    _queue.AddRange(shuffledTail);
                }
            }
            else
            {
                var beforeNatural = available
                    .Take(naturalIdx)
                    .Where(t => !alreadyQueuedIds.Contains(t.Id))
                    .ToList();
                var afterNatural = available
                    .Skip(naturalIdx + 1)
                    .Where(t => !alreadyQueuedIds.Contains(t.Id))
                    .ToList();
                _queue.Clear();
                _queue.AddRange(existingBefore);
                _queue.AddRange(beforeNatural);
                _queueIndex = _queue.Count;
                _queue.Add(currentTrack);
                _queue.AddRange(existingAfter);
                _queue.AddRange(afterNatural);
            }

            SetPlaybackOrigin(null, djMix: false);
            CacheMix(fetched);
            SetPlaybackOrigin(fetched, djMix: false);
            loaded = true;
            RefreshTaskbarTransport();
            RefreshNowPanel();
            if (_page == Page.Queue) QueuePage();
        }
        catch (Exception) { }
        finally
        {
            if (ReferenceEquals(_gameHandoffHydrateCts, cts))
            {
                _gameHandoffHydrateCts = null;
                TryDeferredAdvance(cts,finished:true,interrupted:!loaded);
                RefreshTaskbarTransport();
            }
            cts.Dispose();
        }
    }

    private bool TryGetPendingGameHandoffClock(out long positionMs, out long durationMs)
    {
        positionMs = 0;
        durationMs = 0;
        if (_link.Current != null || _player.Open || _resumePoint != null ||
            _pendingGameHandoff is not {} pending || pending.Profile != _profileRevision)
            return false;

        PlayState? source = null;
        long rawPos = 0;
        if (pending.Last is { Tuned: true, Paused: true, Id: > 0 } lastPaused &&
            (!lastPaused.RequiresAuth || lastPaused.Authorized))
        {
            source = lastPaused;
            rawPos = lastPaused.PositionMs > 0 || pending.Paused is not { } previous || !SameGameRecording(previous, lastPaused)
                ? lastPaused.PositionMs
                : previous.PositionMs;
        }
        else if (pending.Paused is { Tuned: true, Paused: true, Id: > 0 } recentPaused &&
                 (!recentPaused.RequiresAuth || recentPaused.Authorized) &&
                 pending.Audible == null &&
                 Math.Max(0L, pending.DisconnectTick - pending.PausedTick) <= GameHandoffTeardownWindowMs)
        {
            source = recentPaused;
            rawPos = recentPaused.PositionMs;
        }
        else if (pending.Audible is { Tuned: true, Paused: false, Id: > 0 } active &&
                 (!active.RequiresAuth || active.Authorized))
        {
            long gapMs = Math.Max(0L, pending.DisconnectTick - pending.AudibleTick);
            if (ReferenceEquals(pending.Last, active) || gapMs <= GameHandoffTeardownWindowMs)
            {
                source = active;
                rawPos = active.PositionMs + Math.Clamp(gapMs, 0, 2000);
            }
        }
        if (source == null || !MatchesLiveTrack(source, _current)) return false;
        durationMs = source.DurationMs > 0 ? source.DurationMs : (_current?.Seconds ?? 0) * 1000L;
        positionMs = ComputeGameToPcPositionMs(rawPos, durationMs);
        return true;
    }

    private bool TryHandoffFromGame(GameHandoff pending)
    {
        // Case 1: User explicitly paused in-game -> preserve exact position as a resume point without auto-playing.
        PlayState? paused = null;
        if (pending.Last is { Tuned: true, Paused: true, Id: > 0 } lastPaused &&
            (!lastPaused.RequiresAuth || lastPaused.Authorized))
        {
            paused = lastPaused.PositionMs == 0 &&
                     pending.Paused is { PositionMs: > 0 } savedPaused &&
                     SameGameRecording(savedPaused, lastPaused)
                ? lastPaused with { PositionMs = savedPaused.PositionMs, DurationMs = lastPaused.DurationMs > 0 ? lastPaused.DurationMs : savedPaused.DurationMs }
                : lastPaused;
        }
        else if (pending.Paused is { Tuned: true, Paused: true, Id: > 0 } recentPaused &&
                 (!recentPaused.RequiresAuth || recentPaused.Authorized) &&
                 pending.Audible == null &&
                 Math.Max(0L, pending.DisconnectTick - pending.PausedTick) <= GameHandoffTeardownWindowMs)
        {
            paused = recentPaused;
        }

        if (paused != null)
        {
            if (BuildGameHandoffTrack(paused) is not { } song || !IsTrackAvailable(song)) return false;
            bool needsHydration = AlignQueueForGameHandoff(ref song, paused);
            long durMs = paused.DurationMs > 0 ? paused.DurationMs : song.Seconds * 1000L;
            long posMs = ComputeGameToPcPositionMs(paused.PositionMs, durMs);
            _current = song;
            _resumePoint = new ResumePoint(song.Id, posMs, durMs);
            UpdateOrder();
            NowPlaying(true);
            if (_page == Page.Queue) QueuePage();
            if (needsHydration) StartGameHandoffStationHydration(paused.StationId, song);
            return true;
        }

        // Case 2: Game crashed/closed while actively listening (including brief plugin teardown frames
        // and crash-dump exit latency after pipe EOF).
        long disconnectGapMs = Math.Max(0L, pending.DisconnectTick - pending.AudibleTick);
        if (pending.Audible is { Tuned: true, Paused: false, Id: > 0 } active &&
            (!active.RequiresAuth || active.Authorized) &&
            (ReferenceEquals(pending.Last, active) || disconnectGapMs <= GameHandoffTeardownWindowMs))
        {
            if (BuildGameHandoffTrack(active) is not { } song || !IsTrackAvailable(song)) return false;
            bool needsHydration = AlignQueueForGameHandoff(ref song, active);
            long durMs = active.DurationMs > 0 ? active.DurationMs : song.Seconds * 1000L;
            long elapsed = Math.Clamp(disconnectGapMs, 0, 2000);
            long posMs = ComputeGameToPcPositionMs(active.PositionMs + elapsed, durMs);
            UpdateOrder();
            OpenDesktop(song, new ResumePoint(song.Id, posMs, durMs));
            if (_page == Page.Queue) QueuePage();
            if (needsHydration) StartGameHandoffStationHydration(active.StationId, song);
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
            var lastPaused=_lastPausedGameState;
            long lastPausedTick=_lastPausedGameTickMs;
            long disconnectTick=Environment.TickCount64;
            _lastGameState=null;
            _lastAudibleGameState=null;
            _lastAudibleGameTickMs=0;
            _lastPausedGameState=null;
            _lastPausedGameTickMs=0;
            CancelPcHandoffDispatch();
            _dispatchedPcHandoff=null;
            // A timeout and a real exit both close the pipe. Keep Windows
            // routing until the process probe confirms the game is gone.
            if(wasConnected && (!_isolated || CheckGameHandoffInTest))
            {
                if(!_isolated)_gameDetected=true;
                _pendingGameHandoff=new(lastState,lastAudible,lastAudibleTick,lastPaused,lastPausedTick,disconnectTick,_profileRevision);
            }
            _nextGameProbe=0;
            UpdateOutputPolicy();
            if(_audioNote is {Game:true})ClearAudioNote();
            else ++_audioRevision;
            _liveId=0;_liveStation="";_lastFail=0;_linkMessage=null;
            Store.RefreshLast();if(_page==Page.Stations)StationsPage();
            double restoredVolume=VolumeScale.Sanitize(Store.Prefs.PreviewVolume,.5);
            Store.Prefs.PreviewVolume=restoredVolume;
            _manualVolume=true;Volume.Value=restoredVolume;_manualVolume=false;
            _player.Volume(restoredVolume);
            UpdateSound();ShowStations();UpdateOrder();
            if(!CompleteGameHandoff())NowPlaying(true);
            if(wasConnected)CheckGamePresence();
            if(wasConnected)RefreshGameSettingsIfOpen();
            return;
        }
        _pendingGameHandoff=null;
        CancelGameHandoffHydration();
        _lastGameState=state;
        if(_waitingForGame)CancelWaitForGame(notify:false);
        if(!wasConnected)
        {
            if(!_isolated && _link.ConnectedHostPath is { Length: > 0 } hostPath && Store.RememberDetectedPortal(hostPath))
                SaveSoon();
            RefreshGameSettingsIfOpen();
        }
        StopFollowingPlaylist();
        if(_player.Open||_loadingAudio!=null||_resolvingSpotifyAudio!=null||_resumePoint!=null)SuspendDesktopAudioForGame();
        if(state.StationId==LocalStationId && state.Tuned)
        {
            // The native station owns transport. Do not retry a pending catalog
            // handoff over it, even when both tracks have the same numeric ID.
            CancelPcHandoffDispatch();
            _pcToGameHandoff=null;
            _dispatchedPcHandoff=null;
        }
        if(_awaitingGame!=null && _queue.Count>0 && (!state.RequiresAuth || state.Authorized))
        {
            CancelPcHandoffDispatch();
            _pcToGameHandoff=null;
            _awaitingGame=null;
            var order=_awaitingOrder;_awaitingOrder=null;
            StartFrom(_queue[0],_queue,order);
        }
        else if(_pcToGameHandoff!=null && _link.HasLivePipe && (!state.RequiresAuth || state.Authorized))
        {
            TryDispatchPcToGameHandoff(state);
        }
        if(_dispatchedPcHandoff!=null && !TryGetActivePcHandoff(state,out _))
            _dispatchedPcHandoff=null;
        bool holdingPcHandoff=TryGetActivePcHandoff(state,out var activePcHandoff);
        long nowTick=Environment.TickCount64;
        if(!holdingPcHandoff)
        {
            if(state.Tuned && state.Id>0 && !state.Paused && (!state.RequiresAuth || state.Authorized))
            {
                _lastPausedGameState=null;
                _lastPausedGameTickMs=0;
                bool suspiciousZeroReset=
                    state.PositionMs==0 &&
                    _lastAudibleGameState is { PositionMs: > 0 } previous &&
                    SameGameRecording(previous,state) &&
                    (state.Buffering || state.PendingId!=0 || nowTick-_lastAudibleGameTickMs<=GameHandoffTeardownWindowMs);
                if(!suspiciousZeroReset)
                {
                    _lastAudibleGameState=state;
                    _lastAudibleGameTickMs=nowTick;
                }
            }
            else if(state.Tuned && state.Id>0 && state.Paused && (!state.RequiresAuth || state.Authorized))
            {
                bool suspiciousPausedZero=
                    state.PositionMs==0 &&
                    _lastPausedGameState is { PositionMs: > 0 } previousPause &&
                    SameGameRecording(previousPause,state) &&
                    nowTick-_lastPausedGameTickMs<=GameHandoffTeardownWindowMs;
                if(!suspiciousPausedZero)
                {
                    PlayState pausedSnapshot=
                        state.PositionMs==0 &&
                        _lastAudibleGameState is { PositionMs: > 0 } prevAud &&
                        SameGameRecording(prevAud,state)
                            ? state with { PositionMs=prevAud.PositionMs, DurationMs=state.DurationMs>0?state.DurationMs:prevAud.DurationMs }
                            : state;
                    _lastPausedGameState=pausedSnapshot;
                    _lastPausedGameTickMs=nowTick;
                }
                _lastAudibleGameState=null;
                _lastAudibleGameTickMs=0;
            }
        }
        if(state.Tuned && state.Id>0 && !holdingPcHandoff)
        {
            _preservedDesktopBeforeGame=null;
            if(_lastPcHandoffQueue is {} lpq && !string.Equals(state.StationId,lpq.TargetStation,StringComparison.Ordinal))
                _lastPcHandoffQueue=null;
        }
        if(_repeatButton.IsEnabled || _activeOrder!=(state.ShuffleSupported?state.Shuffle:Store.Prefs.Shuffle))UpdateOrder();
        UpdateAudioControls();
        if(_linkMessage!=_link.Notice){_linkMessage=_link.Notice;if(_linkMessage.Length>0)Notify(_linkMessage);}
        if(state.Tuned && !string.IsNullOrEmpty(state.StationId))
            Store.NoteActiveGameStation(state.StationId);
        if(_stationKey!=(state.Tuned?state.StationId:Store.LastStation))ShowStations();
        if(_liveStation!=state.StationId)
        {
            _liveStation=state.StationId;
            _liveId=0;
            if(_liveStation==LocalStationId)
            {
                ClearAudioNote();
                EnsureLocalIndex();
            }
        }
        if(state.StationId==LocalStationId)
        {
            // Never fabricate a catalog Track from the file's positive native
            // identifier. A later poll can resolve it once the index has loaded.
            if(state.RequiresAuth && (!state.Authorized || !_api.SignedIn))
            {_liveId=0;_current=null;}
            else if(state.Id==0)
            {
                _liveId=0;
                // Keep the last local row through teardown for the pending clock.
                if(_current?.IsLocal!=true)_current=null;
            }
            else if(state.Id!=_liveId || !MatchesLiveTrack(state,_current))
            {
                _current=IndexedLocalStationTrack(state.Id);
                _liveId=_current==null ? 0 : state.Id;
                _offset=0;
            }
        }
        else if(holdingPcHandoff)
        {
            if(_current?.Id!=activePcHandoff.Track.Id)_current=activePcHandoff.Track;
            _liveId=0;
        }
        else if(state.Id==0)
        {
            _liveId=0;
        }
        else if((state.Id!=_liveId || _current?.Id!=state.Id ||
                 (_current!=null && ((_current.Title==Loc.T("OnAirTrack") && state.Title.Length>0) ||
                                     (_current.Artist.Length==0 && state.Artist.Length>0) ||
                                     (_current.Cover.Length==0 && state.Cover.Length>0)))) &&
                (!state.RequiresAuth || state.Authorized && _api.SignedIn))
        {
            var saved=Store.Tracks.GetValueOrDefault(state.Id)??_queue.FirstOrDefault(x=>x.Id==state.Id);
            var song=new Track(state.Id,state.Title.Length>0?state.Title:saved?.Title??Loc.T("OnAirTrack"),state.Artist.Length>0?state.Artist:saved?.Artist??"",
                saved?.Album??"",state.Cover.Length>0?Format.AlbumSlug(state.Cover):saved?.Cover??"", state.DurationMs>0?(int)(state.DurationMs/1000):saved?.Seconds??0,state.Quality,saved?.AlbumId??0);
            if(saved?.Artist==song.Artist)song=song with {Credits=saved.Credits};
            bool trackChanged=state.Id!=_liveId || _current?.Id!=state.Id;
            _liveId=state.Id;_current=song;
            if(trackChanged)_offset=0;
            if(state.Tuned && !state.Paused)
            {
                Safe(()=>Store.Remember(song));SaveSoon();ShowShelf();
            }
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
                if(state.StationId==LocalStationId)Notify(Loc.T("LocalReadFailed"));
                else Run(()=>ReportGameAudioIssue(state.FailedId));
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
        SyncWindowsMediaSession();
        RefreshPlaybackPanels();
        if(_awaitingGame is {} limit && DateTimeOffset.UtcNow>=limit)
        {
            NewPlayRequest();Notify(Loc.T("RadioConnectionTimeout"));
            if(_page==Page.Queue)QueuePage();NowPlaying(true);return;
        }
        var saved=HasResumePoint?_resumePoint:null;
        var live=_link.Current;
        bool holdingHandoff=ShouldHoldPcHandoffClock(live,out var heldHandoff);
        long pendingGameMs=0,pendingGameDur=0;
        bool holdingPendingGame=!holdingHandoff && TryGetPendingGameHandoffClock(out pendingGameMs,out pendingGameDur);
        bool liveTracksCurrent=live is {Tuned:true} && MatchesLiveTrack(live,_current);
        long ms=holdingHandoff ? heldHandoff.StartPositionMs : holdingPendingGame ? pendingGameMs : liveTracksCurrent ? live!.PositionMs : saved?.PositionMs ?? _player.Position;
        long total=holdingHandoff && heldHandoff.DurationMs>0 ? heldHandoff.DurationMs
            : holdingPendingGame && pendingGameDur>0 ? pendingGameDur
            : liveTracksCurrent && live is {DurationMs:>0} st ? st.DurationMs
            : _dispatchedPcHandoff is {DurationMs:>0} disp && (live?.Id==0 || live?.Id==disp.TrackId || live?.PendingId==disp.TrackId) ? disp.DurationMs
            : _player.Open?_player.Duration:saved?.DurationMs??(_current?.Seconds??0)*1000L;
        var value=total>0?Math.Clamp((double)ms/total,0,1):0;
        if(_dragging && !CurrentScrub)ReleaseScrub();
        if(!_dragging && Math.Abs(Progress.Value-value)>1e-6)Progress.Value=value;
        string elapsedText=Format.Time(_dragging?(long)Math.Round(total*Progress.Value):ms);
        if(Elapsed.Text!=elapsedText)Elapsed.Text=elapsedText;
        string durationText=_loadingAudio!=null && _link.Current==null ? "–:––" : Format.Time(total);
        if(Duration.Text!=durationText)Duration.Text=durationText;
        if(!_dragging && total>0)SyncWindowsMediaTimeline(ms,total);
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
    private void FocusWindowHost()
    {
        if(!ReferenceEquals(FocusManager.GetFocusedElement(this),this))
            FocusManager.SetFocusedElement(this,this);
        if(!_isolated && (IsActive || IsKeyboardFocusWithin) && !ReferenceEquals(Keyboard.FocusedElement,this))
            Keyboard.Focus(this);
    }
    private void ClearProgressFocus()
    {
        if(ReferenceEquals(FocusManager.GetFocusedElement(this),Progress) || Progress.IsKeyboardFocusWithin ||
           (!_isolated && IsActive && Keyboard.FocusedElement==null))
            FocusWindowHost();
    }
    private void ReleaseScrubFocus() => FocusWindowHost();
    private void ScrubStart(object s,MouseButtonEventArgs e)
    {
        ReleaseScrubFocus();
        if(!CanScrubDesktop){e.Handled=true;return;}
        e.Handled=true;
        if(!_isolated && !Progress.CaptureMouse())return;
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
        ClearProgressFocus();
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
        if(_pcToGameHandoff is {} pendingHandoff && _current?.Id==pendingHandoff.Track.Id)
            _pcToGameHandoff=pendingHandoff with { PositionMs=position, DurationMs=total };
        if(_preservedDesktopBeforeGame is {} preservedHandoff && _current?.Id==preservedHandoff.Track.Id)
            _preservedDesktopBeforeGame=preservedHandoff with { PositionMs=position, DurationMs=total };
        UpdateDiscordPresence();
        SyncWindowsMediaTimeline(position,total,force:true);
        TickClock();
    }
    private void UpdateSound()
    {
        var value=VolumeScale.Sanitize(Volume.Value,0);
        SoundButton.Content=Icon(value<VolumeScale.AudibleThreshold?"volume-x":value<.4?"volume-1":"volume-2",18,"Text");
        MiniSound.Content=Icon(value<VolumeScale.AudibleThreshold?"volume-x":value<.4?"volume-1":"volume-2",16,"Muted");
        VolumeLevel.Text=VolumeScale.FormatPercent(value,Loc.Culture);
        Volume.ToolTip=VolumeScale.FormatTooltip(value,Loc.T("VolumePercent"),Loc.Culture);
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
            double saved=VolumeScale.Sanitize(Store.Prefs.PreviewVolume,.5);
            _manualVolume=true;Volume.Value=saved;_manualVolume=false;
            UpdateSound();
            return;
        }
        double level=VolumeScale.Sanitize(Volume.Value,.5);
        if(!double.IsFinite(Volume.Value) || Math.Abs(Volume.Value-level)>1e-9)
        {
            _manualVolume=true;Volume.Value=level;_manualVolume=false;
        }
        if(level>=VolumeScale.AudibleThreshold)_previousVolume=level;
        UpdateSound();
        Store.Prefs.PreviewVolume=level;_player.Volume(level);SaveSoon();
    }
    private void MuteClick(object s,RoutedEventArgs e)
    {
        if(GameAudio)return;
        if(Volume.Value>=VolumeScale.AudibleThreshold)
        {
            _previousVolume=VolumeScale.Sanitize(Volume.Value,.5);
            Volume.Value=0;
        }
        else
        {
            Volume.Value=VolumeScale.Sanitize(_previousVolume>=VolumeScale.AudibleThreshold?_previousVolume:.5,.5);
        }
    }
    private void InstallPortalFolder(string selectedFolder)
    {
        bool autoLoadHint=Store.HasAutoLoadFolderHint(selectedFolder);
        string modsDir=Store.InstallToVodka(selectedFolder);
        if(_page==Page.Settings)SettingsPage();
        Notify(autoLoadHint ? Loc.F("PluginInstalled",modsDir) : Loc.F("PluginInstalledDirectHint",modsDir));
    }
    private void AutoDetectPortalAndInstall()
    {
        if(!GameIntegrationEnabled || !CheckEnvironmentForAction(requireInjector:false))return;
        var portals=Store.DiscoverPortals(_detectedHostExePath ?? _link.ConnectedHostPath);
        if(portals.Count==0)
        {
            PickVodkaAndInstall();
            return;
        }
        if(portals.Count==1)
        {
            InstallPortalFolder(portals[0].Folder);
            return;
        }
        var choices=V();
        foreach(var portal in portals)
        {
            string badge=portal.IsRunning ? Loc.T("PortalDetectedRunning")
                : portal.LoaderInstalled ? Loc.T("PortalLoaderInstalled")
                : Loc.T("PortalReadyToInstall");
            string detail=badge+"  ·  "+portal.Folder;
            var row=GridOf("38 * 22");
            Icon("gamepad-2",19,portal.IsRunning||portal.LoaderInstalled?"Signal":"Muted").Put(row);
            V(Text(portal.Name,14,"Text",650),Text(detail,12,"Muted").Spaced(0,2))
                .Put(row,1).VerticalAlignment=VerticalAlignment.Center;
            Icon("chevron-right",16,"Muted").Put(row,2);
            var btn=ButtonOf(row,()=>{EndDialog();Safe(()=>InstallPortalFolder(portal.Folder));},portal.Name+"\n"+detail);
            btn.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            btn.Padding=new Thickness(8,6,6,6);
            btn.Height=54;
            btn.Put(choices);
        }
        var scroll=Scroll(choices);
        scroll.MaxHeight=6*54;
        var browse=ActionButton(Loc.T("BrowseFolder"),()=>{EndDialog();Safe(()=>PickVodkaAndInstall());},"folder-open").Spaced(0,14);
        Modal(Loc.T("ChooseDetectedPortal"),V(scroll,browse));
    }
    private bool PickVodkaAndInstall()
    {
        if(!GameIntegrationEnabled || !CheckEnvironmentForAction(requireInjector:false))return false;
        string initial="";
        if(Workspace.SafeDirectoryExists(Store.Prefs.VodkaModsPath))
            initial=Store.Prefs.VodkaModsPath;
        else if(Workspace.GameSelected(Store.GameFile))
            initial=Path.GetDirectoryName(Store.GameFile)??"";
        else if(Workspace.GameSelected(_detectedHostExePath ?? _link.ConnectedHostPath))
            initial=Path.GetDirectoryName(_detectedHostExePath ?? _link.ConnectedHostPath)??"";
        var pick=new OpenFolderDialog{Title=Loc.T("ChooseModsFolder"),Multiselect=false};
        if(initial.Length>0)pick.InitialDirectory=initial;
        if(pick.ShowDialog(this)!=true)return false;
        InstallPortalFolder(pick.FolderName);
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

