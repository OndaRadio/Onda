using System.ComponentModel;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RadioMixer.Updates;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow : Window
{
    internal readonly Workspace Store;
    private readonly CancellationTokenSource _life=new();
    private CancellationToken Life=>_life.Token;
    private readonly DispatcherTimer _poll=new(){Interval=TimeSpan.FromMilliseconds(375)};
    private readonly DispatcherTimer _clock=new(){Interval=TimeSpan.FromMilliseconds(125)};
    private readonly DispatcherTimer _toasts=new(){Interval=TimeSpan.FromSeconds(4)};
    private readonly DispatcherTimer _save=new(){Interval=TimeSpan.FromMilliseconds(480)};
    private readonly DispatcherTimer _saveTidalCache=new(){Interval=TimeSpan.FromMilliseconds(1500)};
    private readonly DispatcherTimer _saveSpotifyCache=new(){Interval=TimeSpan.FromMilliseconds(1500)};
    private readonly DispatcherTimer _tidalSync=new(){Interval=TimeSpan.FromSeconds(2.5)};
    private readonly DispatcherTimer _spotifySync=new(){Interval=TimeSpan.FromSeconds(2.5)};
    private readonly RadioLink _link;
    private readonly PersonalHost _personal;
    private MixerApi _api;
    private readonly DesktopPlayer _player=new();
    private readonly DiscordPresence? _discordPresence;
    private readonly Dictionary<string,Mix> _stationData=[];
    private List<Mix> _library=[];
    private readonly Dictionary<Page,(TextBlock title,Border under)> _tabs=[];
    private Page _page=Page.Home;
    private Page _return=Page.Home;
    private bool _ready,_shutting,_closingAfterFolderFlush,_signingIn,_restoringProfile;
    private int _profileRevision;
    private Button _settings=null!;
    private CancellationTokenSource? _dialogTask;
    private CancellationTokenSource? _activeDialogTask;
    private CancellationTokenSource? _viewTask;
    private readonly object _prefsPersistGate=new();
    private long _prefsSaveGen;
    private Action? _onClose;
    private bool _dismissDialogOnBackdrop=true;
    private IInputElement? _focusBefore;
    private readonly bool _isolated;
    internal MainWindow(Workspace store, RadioLink? link=null, bool isolated=false, bool? chooseUsageMode=null)
    {
        Store=store;_isolated=isolated;
        _localMusic=new LocalMusicLibrary(store.Storage);
        _choosingUsageMode=chooseUsageMode ?? (!isolated && !LocalOnly && store.Prefs.GameIntegration==null);
        if(GameIntegrationEnabled)_gameIntegration=CancellationTokenSource.CreateLinkedTokenSource(Life);
        _api=new MixerApi(store.ClientOrigin){SitePlayback=store.SiteProfile};
        _link=link??new RadioLink(store);
        _personal=isolated
            ?new PersonalHost((_,_)=>throw new InvalidOperationException("An isolated window requires a test account."))
            :new PersonalHost(CreateBrokerHeaders);
        Covers.Initialize(store.Storage);
        Loc.Apply(Store.Prefs.UiLanguage);
        InitializeComponent();
        Frame.Measuring+=size=>FitFrame(size,resizing:true);
        OndaWindowIdentity.Apply(this);
        if (!_isolated) _discordPresence=new DiscordPresence();
        ApplyWindowLanguage();
        LocalizeWindowTitle();
        ConfigureWindowInput();
        ConfigureLocalDrop();
        BrandMark.Content=Logo(26,"Text");
        GameMark.Content=Icon("gamepad-2",18,"Signal");
        BackButton.Content=Icon("chevron-left",19);
        ForwardButton.Content=Icon("chevron-right",19);
        SetHomeLinks();
        MinBtn.Content=Icon("minus",16,"#BDBEC3");MaxBtn.Content=Icon("square",13,"#BDBEC3");CloseBtn.Content=Icon("x",17,"#BDBEC3");
        DialogClose.Content=Icon("x",19,"Muted");
        SearchIcon.Content=Icon("search",16,"Muted");ClearSearch.Content=Icon("x",15,"Muted");
        _settings=IconButton("settings",Loc.T("Settings"),()=>Navigate(Page.Settings),19);
        SettingsHost.Content=_settings;
        EditStations.Content=Icon("sliders-horizontal",18,"Muted");
        SetupNavigation();
        SetupTransport();SetupMini();SetupAudioOutput();SetupTaskbarTransport();
        InitializeUpdaterState();
        _link.Updated+=OnRadio;_link.Unavailable+=GameUnavailable;
        int discordTick=0,idleTick=0;
        _clock.Tick+=(_,_)=>{
            bool active=_player.IsPlaying || _link.Connected || _awaitingGame!=null || _dragging || _loadingAudio!=null || _resolvingSpotifyAudio!=null;
            if(!active && ++idleTick<8)return;
            idleTick=0;
            TickClock();
            if(++discordTick<8)return;
            discordTick=0;
            if(!_link.Connected && _player.Open)UpdateDiscordPresence();
        };
        _poll.Tick+=(_,_)=>{
            if(_shutting)return;
            if(GameIntegrationEnabled)CheckGamePresence();
            PollUpdaterGameState();
            if(_signingIn)return;
            if(_api.ConsumeVersionRevoked() is {} revoked){HandleClientVersionRevoked(revoked);return;}
            if(_api.ConsumeExpiration()&&_api.SignedIn){Logout(true);return;}
            if(GameLinkEnabled && _radioPoll.IsCompleted && !Store.LibraryOnly && (!Store.PrivateProfile || _api.SignedIn))
                Run(()=>_radioPoll=_link.Poll(_api,GameIntegrationToken,LocalOnly),true);
        };
        _save.Tick+=(_,_)=>PersistPreferencesAsync();
        _saveTidalCache.Tick+=(_,_)=>PersistTidalCacheAsync();
        _saveSpotifyCache.Tick+=(_,_)=>PersistSpotifyCacheAsync();
        _toasts.Tick+=(_,_)=>{_toasts.Stop();Toast.Visibility=MiniNotice.Visibility=Visibility.Collapsed;ToastIcon.Visibility=Visibility.Collapsed;ToastIcon.Content=null;Toast.BorderBrush=BrushFor("#383838");_toasts.Interval=TimeSpan.FromSeconds(4);};
        _tidalSync.Tick+=(_,_)=>CheckCollections(false);
        _spotifySync.Tick+=(_,_)=>{if(_ready && !_shutting && !_isolated && SpotifyLinked)Run(()=>SyncSpotifyExternalChangesAsync(false),true);};
        Activated+=(_,_)=>{if(!_choosingUsageMode)CheckCollections(true);};
        // The presence of a saved account affects only the first screen.
        // Playback and account operations still require a verified profile.
        _restoringProfile=HasSavedProfile;
        _ready=true;
        if(_choosingUsageMode){ShowUsageChoice();return;}
        SetInitialLibrary();
        DisplayAccount();
    }

    private void Startup(object sender,RoutedEventArgs args)
    {
        if(_choosingUsageMode){SetZoom();return;}
        StartLauncher();
    }
    private void StartLauncher()
    {
        if(_launcherStarted || _shutting)return;
        _launcherStarted=true;
        if(LocalOnly)Navigate(Page.LocalFiles);
        if(!LocalOnly && GameIntegrationEnabled && OnWheel(LocalStationId))Run(()=>UpdateLocalFiles(automatic:true),true);
        RegisterGamePlugin();
        SetZoom(); RefreshNavigation(); RefitHome(); ShowStations(); ShowShelf(); NowPlaying(true);
        _clock.Start();_poll.Start();
        if(GameIntegrationEnabled)CheckGamePresence();
        StartMusicSession();
        StartLauncherUpdates();
    }
    private bool HasSavedProfile=>!LocalOnly && Store.RequiresProfile && !Store.PrivateProfile &&
        !Store.InvalidConfig && File.Exists(Store.UserFile);
    private bool _maintenanceStarted;
    private void StartMusicSession()
    {
        if(!LocalOnly)
        {
            if(Store.Warning!=null)Notify(Store.Warning);
            _tidalSync.Start();
            _spotifySync.Start();
            if(!_isolated && !_maintenanceStarted)
            {
                _maintenanceStarted=true;
                StartStorageMaintenance();
            }
        }
        if(!_isolated || (LocalOnly && CheckResumeInTest))Run(InitializeProfile);
    }
    private void StartStorageMaintenance()
    {
        var context=StorageMaintenance.CreateSnapshotContext(
            Store,
            resolveActivePlaybackFiles:()=>
            {
                var session=Store.ReadSession();
                if(session is not { User.Id.Length: > 0 })return [];
                return [
                    Store.PlaybackFile(Store.AccountOrigin,session.User.Id),
                    Store.PlaybackFile(Store.ClientOrigin,session.User.Id),
                    Store.PlaybackFile(Store.Origin,session.User.Id)
                ];
            });
        var token=Life;
        _=Task.Run(()=>
        {
            if(token.IsCancellationRequested)return;
            var report=StorageMaintenance.Run(context);
            if(token.IsCancellationRequested || _shutting)return;
            if(!report.SettingsUnreadable &&
               !report.ConfigUnreadable &&
               !string.IsNullOrEmpty(report.CurrentVersion) &&
               !string.Equals(context.PreviousCleanupVersion,report.CurrentVersion,StringComparison.Ordinal))
            {
                try
                {
                    Dispatcher.BeginInvoke(()=>
                    {
                        if(_shutting)return;
                        Store.Prefs.LastCleanupVersion=report.CurrentVersion;
                        SaveSoon();
                    });
                }
                catch(Exception ex) when(ex is TaskCanceledException or InvalidOperationException){}
            }
        });
    }
    private void SetInitialLibrary(bool keepDevicePlayback=false)
    {
        _stationData.Clear(); _library=[];
        _offset=0;
        if(keepDevicePlayback)return;
        ClearPlaybackQueue();
        _resumePoint=null;
        if(LocalOnly)
        {
            _page=Page.LocalFiles;
            _current=null;
            _restoringProfile=false;
            return;
        }
        foreach(var pair in Store.Snapshot) _stationData[pair.Key]=pair.Value;
        _current=Store.History.FirstOrDefault(IsTrackAvailable);
        if(_current==null && GameIntegrationEnabled)_current=_stationData.Values.SelectMany(m=>m.Tracks).FirstOrDefault(IsTrackAvailable);
    }
    private async Task InitializeProfile()
    {
        // The local player needs no saved login, catalog or service configuration.
        // Switching sources restores a paused bookmark, never unexpected audio.
        bool launch=_sourceStartRevision==0;
        if(LocalOnly)
        {
            if(_playRevision==_sourceStartRevision)await RestoreDesktopSession(autoPlay:launch);
            return;
        }
        if(Store.InvalidConfig)return;
        var api=_api;
        var revision=_profileRevision;
        var startup=_pendingResume=new PendingResume();
        bool Current()=>!_shutting && revision==_profileRevision && ReferenceEquals(api,_api);
        void CompleteRestore()
        {
            // Signed-in profiles redraw these pages in RefreshLibrary. Guests
            // never reach it, including when a saved session has expired.
            bool refreshGuest=_restoringProfile && !api.SignedIn;
            _restoringProfile=false;
            DisplayAccount();
            if(_page==Page.Settings)SettingsPage();
            if(!refreshGuest)return;
            if(_page==Page.Library)LibraryPage();
            else if(_page==Page.Stations)StationsPage();
        }
        async Task Resume()
        {
            try
            {
                if(_playRevision==_sourceStartRevision)await RestoreDesktopSession(autoPlay:launch);
            }
            finally
            {
                if(_pendingResume==startup)_pendingResume=null;
            }
        }

        try
        {
            var login=await Task.Run(Store.ReadSession,Life);
            if(!Current())return;
            if(login!=null)
            {
                PreloadDesktopQueue(startup,login);
                try
                {
                    await api.Restore(login,Life);
                    if(Current() && api.RefreshedSession is {} refreshed)
                        Safe(()=>Store.SaveSession(refreshed));
                }
                catch(ClientVersionRevokedException revoked)
                {
                    if(Current())HandleClientVersionRevoked(revoked);
                }
                catch(HttpRequestException ex) when(api.RejectedSession(ex))
                {
                    if(Current()){Store.ForgetSession();Notify(Loc.T("SessionExpiredSignInWithGoogleAgain"));}
                }
                catch(Exception ex) when(ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or HumanError)
                {
                    if(Current())Notify(Loc.T("SavedProfileVerificationFailed"));
                }
            }
            if(!Current())return;
            CompleteRestore();
            if(_page==Page.Search && _searchCatalog?.Matches(this)!=true)InvalidateSearchCatalog();
            NowPlaying(true);
            RefitHome();
            // The local queue can wait for the in-game radio. The Home view
            // and library do not need that handshake to become interactive.
            var resume=Resume();
            RestoreLinkedLibrary();
            await Task.WhenAll(resume,LoadProfile(revision));
        }
        catch(Exception ex) when(!Current() && ex is OperationCanceledException or ObjectDisposedException or HttpRequestException)
        {
            // A source change retired the previous profile while it was loading.
        }
        finally
        {
            if(_pendingResume==startup)_pendingResume=null;
            if(Current() && _restoringProfile)CompleteRestore();
        }
    }

    private async Task LoadProfile(int revision)
    {
        if(_shutting || revision!=_profileRevision)return;
        if(!_isolated || _api.InjectedTransport)Run(()=>LoadDjMixAsync(false),true);
        if(_api.SignedIn && !await TryLoadLibrary(revision))return;
        if(_shutting || revision!=_profileRevision || (Store.RequiresProfile && !_api.SignedIn))return;
        // ONDA Radio now supplies the Home excerpt and the empty search view.
        // Do not fetch favourites, the first playlist or nine individual tracks
        // just to fill the first screen while a saved queue is still loading.
        if(GameIntegrationEnabled && Store.LastStation!=LocalStationId && _api.Personal && !_api.LibraryOnly && (!_api.UsesV2 || Store.LastStation!="DJ_MIXER"))
            Run(()=>_api.PrepareStation(Store.LastStation,GameIntegrationToken),true);
        if(_api.UsesV2)return;
        if(GameIntegrationEnabled)await LoadStationDetails(revision,GameIntegrationToken);
        await FillMissingArt(revision);
    }
    private readonly HashSet<string> _stationDetailsInFlight=new(StringComparer.Ordinal);

    private bool StationNeedsDetails(string id)
    {
        if(id==LocalStationId || !Format.MixerId(id))return false;
        if(!_stationData.TryGetValue(id,out var cur))return true;
        return cur.Total>0 && cur.Tracks.Count<cur.Total;
    }

    private async Task LoadStationDetails(int revision,CancellationToken token)
    {
        if(_api.Personal || _api.UsesV2 || !_api.SignedIn || _shutting)return;
        var api=_api;
        var pending=Store.Stations.Concat(Store.Prefs.DisabledStations)
            .Select(s=>s.Id)
            .Distinct(StringComparer.Ordinal)
            .Where(id=>StationNeedsDetails(id) && !_playlistWrites.Contains((api,id)) && !_stationDetailsInFlight.Contains(id))
            .ToList();
        if(pending.Count==0)return;
        foreach(var id in pending)_stationDetailsInFlight.Add(id);

        using var gate=new SemaphoreSlim(4,4);
        bool anyLoaded=false;
        var tasks=pending.Select(async id=>
        {
            bool entered=false;
            try
            {
                await gate.WaitAsync(token);
                entered=true;
                if(token.IsCancellationRequested || _shutting || revision!=_profileRevision || !ReferenceEquals(api,_api))return;
                if(!OnWheel(id) || !StationNeedsDetails(id) || _playlistWrites.Contains((api,id)))return;
                var data=await api.MixerList(id,token);
                if(token.IsCancellationRequested || _shutting || revision!=_profileRevision || !ReferenceEquals(api,_api))return;
                if(!OnWheel(id) || _playlistWrites.Contains((api,id)))return;
                CacheMix(data);
                if(Store.Stations.Any(s=>s.Id==data.Id))Store.Snapshot[data.Id]=data;
                anyLoaded=true;
                ShowStations();
                ShowShelf();
                if(_page==Page.Stations)StationsPage();
                else if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Exception ex) when(ex is HttpRequestException or HumanError or System.Text.Json.JsonException or IOException){}
            finally
            {
                if(entered)gate.Release();
                _stationDetailsInFlight.Remove(id);
            }
        }).ToList();

        try { await Task.WhenAll(tasks); }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        if(anyLoaded && !token.IsCancellationRequested && !_shutting && revision==_profileRevision)
        {
            if(_page==Page.Stations)StationsPage();
            else if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
        }
    }
    private bool _fillingArt;
    private bool ApplyEnrichedTrack(Track full,bool refreshUi=true)
    {
        if(full.Id<=0)return false;
        Store.Tracks[full.Id]=full;
        bool updatedHistory=ApplyEnrichedTracks(new(){[full.Id]=full});
        if(refreshUi && updatedHistory)
        {
            if(_page==Page.Home && ShelfSource().Skip(_offset).Take(_shelfSlots).Any(x=>x.Id==full.Id))
                ShowShelf();
            if(_page==Page.History)HistoryPage();
        }
        return updatedHistory;
    }
    private async Task EnrichTrackMetadataAsync(Track track,int revision)
    {
        if(track.Id<=0 || track.Cover.Length>0 || _shutting)return;
        if(Store.Tracks.TryGetValue(track.Id,out var cached) && cached.Cover.Length>0)
        {
            ApplyEnrichedTrack(cached);
            return;
        }
        try
        {
            var full=await _api.TrackInfo(track.Id,Life);
            if(full==null || full.Cover.Length==0 || _shutting || revision!=_profileRevision)return;
            ApplyEnrichedTrack(full);
        }
        catch(Exception){}
    }
    private async Task FillMissingArt(int revision)
    {
        if(_fillingArt || _shutting)return;
        _fillingArt=true;
        try
        {
            // Fast pass: fill from already-known tracks in memory/cache with 0 HTTP calls, then refresh UI once.
            bool anyFast=ApplyCachedHistory();
            if(anyFast)
            {
                if(_page==Page.Home)ShowShelf();
                if(_page==Page.History)HistoryPage();
            }

            // Network pass: backfill remaining history tracks without touching off-screen shelf tiles.
            foreach(var item in Store.History.Where(x=>!x.IsLocal && x.Id>0 && x.Cover.Length==0).Take(80).ToList())
            {
                if(_shutting||revision!=_profileRevision)break;
                try
                {
                    var full=await _api.TrackInfo(item.Id,Life);
                    if(full==null || _shutting||revision!=_profileRevision) continue;
                    ApplyEnrichedTrack(full);
                    await Task.Delay(90,Life);
                }
                catch(HttpRequestException ex) when(ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or null) { break; }
                catch(HttpRequestException) { continue; }
                catch(OperationCanceledException) { break; }
                catch(Exception) { continue; }
            }
        }
        finally { _fillingArt=false; }
    }
    private long _libraryRead;
    private async Task RefreshLibrary(int revision)
    {
        if(!_api.SignedIn)return;
        var api=_api;
        long request=++_libraryRead;
        var before=_library.Where(m=>m.Kind==ListKind.Mixer).DistinctBy(m=>m.Id).ToDictionary(m=>m.Id);
        var lists=await api.Library(Life);
        if(_shutting || revision!=_profileRevision || request!=_libraryRead || !ReferenceEquals(api,_api))return;
        _loadingLibraryFor=_failedLibraryFor=null;
        // A refresh begun before a local edit can finish after the newer,
        // verified station. Preserve creations, deletions and edits in flight.
        var current=_library.Where(m=>m.Kind==ListKind.Mixer).DistinctBy(m=>m.Id).ToDictionary(m=>m.Id);
        lists.RemoveAll(m=>m.Kind==ListKind.Mixer && before.ContainsKey(m.Id) && !current.ContainsKey(m.Id));
        foreach(var (id,latest) in current)
        {
            if(before.TryGetValue(id,out var prior) && ReferenceEquals(latest,prior) && !_playlistWrites.Contains((api,id)))continue;
            int index=lists.FindIndex(m=>SamePlaylist(m,latest));
            if(index>=0)lists[index]=latest;
            else lists.Insert(0,latest);
        }
        _library=lists;
        foreach(var m in lists)
        {
            if(m.Tracks.Count>0 && m.Tracks.Count>=m.Total)RefreshPlayingPlaylist(m);
            if(!Store.Stations.Any(s=>s.Id==m.Id) && !Store.IsStationDisabled(m.Id))continue;
            if(m.Tracks.Count==0 && _stationData.TryGetValue(m.Id,out var old) && old.Tracks.Count==m.Total &&
                (m.Revision.Length==0 || m.Revision==old.Revision))
                _stationData[m.Id]=m with{Tracks=old.Tracks,DurationSeconds=m.DurationSeconds>0?m.DurationSeconds:old.DurationSeconds};
            else
            {
                _stationData[m.Id]=m;
                if(m.Total>m.Tracks.Count && m.Kind==ListKind.Mixer)_stationChecks.Remove(m.Id);
            }
        }
        ShowStations();
        if(_page==Page.Library)LibraryPage();
        if(_page==Page.Stations)StationsPage();
        OnLibraryLoaded();
        if(GameIntegrationEnabled && !api.Personal && !api.UsesV2 &&
           Store.Stations.Concat(Store.Prefs.DisabledStations).Any(s=>StationNeedsDetails(s.Id)))
            Run(()=>LoadStationDetails(revision,GameIntegrationToken),true);
    }
    private void CacheMix(Mix m)
    {
        if(m.Id==LocalStationId || (m.Kind==ListKind.Local && m.Id=="local-files"))return;
        if(Store.Stations.Any(s=>s.Id==m.Id) || Store.IsStationDisabled(m.Id))_stationData[m.Id]=m;
        if(m.Kind is ListKind.Personal or ListKind.Favorites)
        {
            int tidx=_tidalLibrary.FindIndex(x=>x.Id==m.Id);
            if(tidx>=0)_tidalLibrary[tidx]=m;
            if(m.Kind==ListKind.Favorites && !_tidalFavoritesHydrated && _tidalFavoriteWriteCount==0)
            {
                if(m.Tracks.Count>_tidalFavoriteTracks.Count)_tidalFavoriteTracks=[..m.Tracks];
                _tidalFavoritesTotal=Math.Max(_tidalFavoritesTotal,Math.Max(m.Total,m.Tracks.Count));
                foreach(var t in m.Tracks) _tidalFavoriteIds.Add(t.Id);
            }
        }
        else
        {
            int idx=_library.FindIndex(x=>x.Id==m.Id);
            if(idx>=0)_library[idx]=m;
        }
        foreach(var t in m.Tracks)Store.Tracks[t.Id]=t;
        if(m.Kind==ListKind.Mixer || (m.Kind==ListKind.Personal && _tidalHydratedIds.Contains(m.Id)))
            RefreshPlayingPlaylist(m);
        _refreshPlaylistRow?.Invoke(m);
        RefreshSidebar();
    }
    private void ClosingApp(object? sender, CancelEventArgs args)
    {
        if(_shutting)return;
        if(!CheckLocalImportBeforeClose()){args.Cancel=true;return;}
        if(!_closingAfterFolderFlush && HasPendingRemoteFolderWrites)
        {
            _closingAfterFolderFlush=true;
            args.Cancel=true;
            _clock.Stop();_poll.Stop();_tidalSync.Stop();_spotifySync.Stop();
            _=FinishClosingAfterFolderFlushAsync();
            return;
        }
        _shutting=true;
        _localWatcher?.Dispose();
        DisposeUpdaterState();
        _discordPresence?.Dispose();
        DisposeWindowsMediaSession();
        UpdateMediaKeys();
        if(!_choosingUsageMode)SaveDesktopSession();
        _clock.Stop();_poll.Stop();_tidalSync.Stop();_spotifySync.Stop();_save.Stop();_saveTidalCache.Stop();_saveSpotifyCache.Stop();_toasts.Stop();
        FlushTidalCacheNow();
        ShutdownSpotify();
        _life.Cancel();CancelTidalBackground();_dialogTask?.Cancel();_viewTask?.Cancel(); _loadingAudio?.Cancel();_typing?.Cancel();
        _gameIntegration?.Dispose();
        _link.Updated-=OnRadio;_link.Unavailable-=GameUnavailable; _link.Dispose();
        _connector.Dispose();
        _player.Dispose();_api.Dispose();_personal.Dispose();_appleMusic.Dispose();
        lock(_prefsPersistGate)
        {
            _prefsSaveGen++;
            if(!_isolated)try{Store.SavePreferences();}catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        }
    }
    private async Task FinishClosingAfterFolderFlushAsync()
    {
        try
        {
            await Task.WhenAny(FlushRemoteFolderWritesAsync(),Task.Delay(3000));
        }
        catch(Exception){}
        if(!_shutting)
            try{Close();}catch(InvalidOperationException){}
    }
    private void PersistPreferencesAsync()
    {
        _save.Stop();
        if(_shutting)return;
        Store.SavePreferencesAsync(ex=>{if(!_shutting)Notify(Friendly.Error(ex));});
    }
    private void SaveSoon(){_save.Stop();_save.Start();}
    private void AddNav(string caption,Page page)
    {
        var symbol=page switch {Page.Home=>"house",Page.Library=>"library",Page.LocalFiles=>"file-music",Page.Stations=>"radio",_=>"history"};
        var row=GridOf("auto *");
        var icon=Card(Icon(symbol,19),0,"#00000000").SizeTo(44,36).Put(row);
        var title=Text(caption,14,"Muted",600).Spaced(1,0,8).Put(row,1);
        var button=ButtonOf(row,()=>Navigate(page)).Spaced(0,0,0,2);
        button.Height=38;
        button.Tag=page;
        button.Padding=new Thickness(0);
        System.Windows.Automation.AutomationProperties.SetName(button,caption);
        Nav.Children.Add(button);_tabs.Add(page,(title,icon));
    }
    private void RefreshNavigation()
    {
        foreach(var button in LocalNavigation.Children.OfType<Button>())
            button.Background=Equals(button.Tag,_page)?BrushFor("Input"):Brushes.Transparent;
        RefreshSidebar();
        RefreshHistoryButtons();
        RefreshNowPanel();
        _settings.Content=Icon("settings",18,_page==Page.Settings?"Text":"Muted");
        _settings.Background=_page==Page.Settings?BrushFor("Input"):Brushes.Transparent;
        QueueButton.Content=Icon("list-music",19,_page==Page.Queue?"Signal":"Text");
        RefreshUpdateHeader();
    }
    private void Navigate(Page page) => NavigateCore(page, null);
    private void NavigateCore(Page page, Mix? playlist)
    {
        if(_choosingUsageMode)return;
        if(LocalOnly && page is not (Page.LocalFiles or Page.Stations or Page.Queue or Page.Settings))
        {
            page=Page.LocalFiles;
            playlist=null;
        }
        if(!GameIntegrationEnabled && page==Page.Stations)page=Page.Home;
        EndSidebarDrag();
        EndTrackGesture();
        if(Store.PrivateProfile && !_api.SignedIn && page!=Page.Settings)page=Page.Home;
        RememberPage(page, playlist);
        _playlistFromLibrary=playlist!=null && (playlist.Kind==ListKind.Favorites && TidalLinked || playlist.Kind==ListKind.SpotifyFavorites && SpotifyLinked || LibraryVersion(playlist)!=null);
        ExpandPlayer();
        EndDialog(); CancelView();
        _artistView=null;_albumReveal=null;_updateCard=null;
        _refreshLocalStatus=null;_localStatus=null;
        _audioSummary=null;_queueLabel=null;_trackList=null;_playlistFilter=null;_appendPage=null;_retryPage=null;_visibleTracks=[];
        if(page!=Page.Library)_libraryScroll=null;
        if(page!=Page.Search){_searchBody=null;_searchHeading=null;_searchTracks=[];}
        if(page!=Page.Search && page!=Page.Playlist)ClearTerm();
        _page=page;
        if(Store.Prefs.ShowNowPlaying==null)SetZoom();
        RefreshNavigation();
        HomeView.Visibility=page==Page.Home?Visibility.Visible:Visibility.Collapsed;
        UpdateWelcome();
        OtherView.Visibility=page==Page.Home?Visibility.Collapsed:Visibility.Visible;
        if(page==Page.Home)
        {
            OtherView.Content=null;_activeList=null;
            ShowStations();RefitHome();NowPlaying(true);
        }
        else switch(page)
        {
            case Page.Library: LibraryPage(); break;
            case Page.LocalFiles: LocalFilesPage();break;
            case Page.Stations: StationsPage();break;
            case Page.Queue: QueuePage();break;
            case Page.History:HistoryPage();break;
            case Page.Favorites:FavoritesPage();break;
            case Page.Settings:SettingsPage();break;
            case Page.Search:Lookup();break;
        }
        if(!Store.Prefs.CompactAnimations && !_isolated && page!=Page.Search)
        {
            var destination=page==Page.Home ? (FrameworkElement)HomeView : OtherView;
            destination.BeginAnimation(OpacityProperty,new DoubleAnimation(.55,1,TimeSpan.FromMilliseconds(130)){FillBehavior=FillBehavior.Stop});
        }
    }
    private CancellationTokenSource? _readingPlaylist;
    private void CancelView()
    {
        if(_viewTask is not {} view)return;
        // Transfer an active playlist request to its desktop queue. Other
        // navigation cancels immediately, including a list opened just to browse.
        if(_followingPlaylist?.Source==view && _readingPlaylist==view)
        {
            _readingPlaylist=null;
            _viewTask=null;
            return;
        }
        if(_followingPlaylist?.Source==view)_followingPlaylist=null;
        view.Cancel();view.Dispose();_viewTask=null;
    }
    private CancellationToken PageToken()
    {
        CancelView(); _viewTask=CancellationTokenSource.CreateLinkedTokenSource(Life);return _viewTask.Token;
    }
    private void Back()
    {
        if(Overlay.IsVisible){EndDialog();return;}
        if(_page!=Page.Home && MoveInHistory(false))return;
        if(_page==Page.Playlist && _return!=Page.Playlist){ Navigate(_return);return;}
        Navigate(Page.Home);
    }
    private void SwapMax()=>WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;
    private void WindowStateChanged(object? s,EventArgs e)
    {
        UpdateChrome();
        MaxBtn.Content=Icon(WindowState==WindowState.Maximized?"copy":"square",13,"#BDBEC3");
    }
    private (double Width,bool Wide)? _workspaceSize;
    private void SetZoom()=>FitFrame(Frame.RenderSize,resizing:false);
    private void FitFrame(Size size,bool resizing)
    {
        if(_mini || !_ready || _shutting || size.Width<=0 || size.Height<=0)return;
        // Only a work area below the minimum window can require a downscale.
        // All normal layouts are in native WPF DIPs, independent of monitor DPI.
        var zoom=Math.Clamp(Math.Min(size.Width/895,size.Height/585),.35,1);
        if(LayoutZoom.ScaleX!=zoom)
        {
            LayoutZoom.ScaleX=LayoutZoom.ScaleY=zoom;
            UpdateChrome();
        }
        // A vertical drag only needs normal WPF layout. Explicit changes to the
        // library, account or panel preference still apply at the same width.
        var width=Math.Floor((size.Width-Frame.BorderThickness.Left-Frame.BorderThickness.Right)/zoom);
        bool wide=size.Width>=1600;
        if(resizing && _workspaceSize==(width,wide))return;
        _workspaceSize=(width,wide);
        bool panelChanged=ArrangeWorkspace(width,wide);
        FitUpdatePillHeader(width);
        if(panelChanged || !resizing)RefreshPlaybackPanels();
    }
    private void FitUpdatePillHeader(double width)
    {
        if(UpdatePill.Visibility!=Visibility.Visible)return;
        var locked=Store.PrivateProfile && !_api.SignedIn;
        if(locked)return;
        UpdatePill.MaxWidth=width<960?156:width<1140?186:220;
        UpdatePill.Measure(new Size(UpdatePill.MaxWidth,34));
        double pillSpace=Math.Ceiling(Math.Min(UpdatePill.DesiredSize.Width,UpdatePill.MaxWidth))+8;
        const double frameLimit=2640;
        double edge=Math.Round(Math.Max(0,width-1040)/40);
        double inset=Math.Max(edge,(width-frameLimit)/2);
        double captionGap=Math.Max(0,inset-130);
        var account=Math.Clamp(145+(width-1140)*.20,_api.SignedIn?100:128,228);
        var reserved=BrandColumn.Width.Value+78+Math.Max(AccountBtn.MinWidth,account)+9+pillSpace+36+79+127+9+54;
        var search=Math.Min(SearchColumn.Width.Value,Math.Max(142,width-inset-captionGap-reserved));
        SearchColumn.Width=new GridLength(Math.Floor(search));
    }
    private void HomeSizeChanged(object s,SizeChangedEventArgs e){if(_ready && _page==Page.Home)RefitHome();}
    private void MinClick(object s,RoutedEventArgs e)=>WindowState=WindowState.Minimized;
    private void MaxClick(object s,RoutedEventArgs e)=>SwapMax();
    private void CloseClick(object s,RoutedEventArgs e)=>Close();
    private void CloseEnter(object s,MouseEventArgs e)=>CloseBtn.Background=BrushFor("#BB373A");
    private void CloseLeave(object s,MouseEventArgs e)=>CloseBtn.Background=Brushes.Transparent;
    private void HomeClick(object s,RoutedEventArgs e)=>Navigate(Page.Home);
    private void AccountClick(object s,RoutedEventArgs e)=>Account();
    private void StationsClick(object s,RoutedEventArgs e)=>Navigate(Page.Stations);
    private void QueueClick(object s,RoutedEventArgs e)
    {
        if(_page==Page.Queue)Back();else Navigate(Page.Queue);
    }
    private void KeyPressed(object s,KeyEventArgs e)=>HandleShortcut(s,e,Keyboard.Modifiers,e.IsRepeat);
    private void HandleShortcut(object s,KeyEventArgs e,ModifierKeys modifiers,bool isRepeat=false)
    {
        if(_choosingUsageMode)return;
        if(HandleMediaKey(e)){e.Handled=true;return;}
        var ctrl=modifiers.HasFlag(ModifierKeys.Control);
        if(!Overlay.IsVisible && e.Key==Key.M && ctrl)
        {e.Handled=true;if(!isRepeat)CompactClick(s,e);return;}
        if(_mini && e.Key==Key.Escape){e.Handled=true;ExpandPlayer();return;}
        if(_mini && ctrl && e.Key is Key.K or Key.F)ExpandPlayer();
        if(e.Key==Key.Escape && !Overlay.IsVisible)
        {
            if(DismissSidebarFilter(e.OriginalSource)){e.Handled=true;return;}
            if(_playlistFilter is { Text.Length:>0 } filter &&
                (filter.IsKeyboardFocusWithin || ReferenceEquals(e.OriginalSource,filter)))
            {e.Handled=true;filter.Clear();return;}
            if(SelectionBar.IsVisible){e.Handled=true;DismissTrackSelection();return;}
        }
        if(e.Key==Key.Escape){e.Handled=true;Back();FocusWindowHost();return;}
        if(Overlay.IsVisible)return;
        if(e.Key==Key.O && modifiers==ModifierKeys.Control && CanImportLocal)
        {e.Handled=true;if(!isRepeat)ChooseLocalFiles();return;}
        if(ctrl && (e.Key==Key.K || LocalOnly && e.Key==Key.F)){e.Handled=true;FocusTrackSearch();return;}
        if(ctrl && e.Key==Key.F && _page is Page.Playlist or Page.LocalFiles && _playlistFilter is {} local)
        {e.Handled=true;local.Focus();local.SelectAll();return;}
        if(Keyboard.FocusedElement is TextBox)return;
        if(AdjustVolumeKey(e,modifiers)){e.Handled=true;return;}
        switch(e.Key)
        {
            case Key.Space: if(!isRepeat)TogglePlayback();break;
            case Key.Right when ctrl:Advance(1);break;
            case Key.Left when ctrl:Advance(-1);break;
            case Key.OemComma when ctrl:Navigate(Page.Settings);break;
            case Key.L when ctrl:Navigate(Page.Library);break;
            case Key.H when ctrl:Navigate(Page.History);break;
            case Key.Back:Back();break;
            default:return;
        }
        e.Handled=true;
    }
    private async void Run(Func<Task> action, bool silent=false)
    {
        try{await action();}
        catch(OperationCanceledException) when(_shutting || silent){ }
        catch(ClientVersionRevokedException revoked) when(!_shutting)
        {
            HandleClientVersionRevoked(revoked);
        }
        catch(Exception ex)
        {
            if(!_shutting && !silent)Notify(Friendly.Error(ex));
            System.Diagnostics.Debug.WriteLine("RadioMixer: "+ex.GetType().Name);
        }
    }
    private void Safe(Action action)
    {
        try{action();}catch(Exception ex){if(!_shutting)Notify(Friendly.Error(ex));}
    }
    private void Notify(string message)
    {
        if(_shutting||string.IsNullOrWhiteSpace(message))return;
        AudioDetails.Visibility=Visibility.Collapsed;
        ToastIcon.Visibility=Visibility.Collapsed;
        ToastIcon.Content=null;
        Toast.BorderBrush=BrushFor("#383838");
        Toast.IsHitTestVisible=false;
        _toasts.Stop();
        _toasts.Interval=TimeSpan.FromSeconds(4);
        ToastMessage.Text=message;Toast.Visibility=Visibility.Visible;
        if(_mini){MiniNotice.Text=message;MiniNotice.ToolTip=message;MiniNotice.Visibility=Visibility.Visible;}
        _toasts.Start();
    }
    private void NotifyUpdateSuccess(string message)
    {
        if(_shutting||string.IsNullOrWhiteSpace(message))return;
        AudioDetails.Visibility=Visibility.Collapsed;
        ToastIcon.Content=Icon("circle-check",17,"#4ADE80");
        ToastIcon.Visibility=Visibility.Visible;
        Toast.BorderBrush=BrushFor("#1F5137");
        Toast.IsHitTestVisible=false;
        _toasts.Stop();
        _toasts.Interval=TimeSpan.FromSeconds(6);
        ToastMessage.Text=message;Toast.Visibility=Visibility.Visible;
        if(_mini){MiniNotice.Text=message;MiniNotice.ToolTip=message;MiniNotice.Visibility=Visibility.Visible;}
        _toasts.Start();
    }
    private void Modal(string title,UIElement view,double width=465,Action? onClose=null,bool keepTask=false,bool dismissOnBackdrop=true)
    {
        EndSidebarDrag();
        EndTrackGesture();
        ExpandPlayer();
        if (!Overlay.IsVisible)_focusBefore=Keyboard.FocusedElement;
        else
        {
            var prevClose=_onClose;_onClose=null;prevClose?.Invoke();
            if(!keepTask && !(_signingIn && title==Loc.T("ConfirmOnTidal")))
            {
                if(_activeDialogTask!=null && !ReferenceEquals(_activeDialogTask,_dialogTask))
                {
                    var old=_activeDialogTask;_activeDialogTask=null;
                    try{old.Cancel();}catch(ObjectDisposedException){}
                    try{old.Dispose();}catch(ObjectDisposedException){}
                }
                else if(_dialogTask!=null)
                {
                    var old=_dialogTask;_dialogTask=null;_activeDialogTask=null;
                    try{old.Cancel();}catch(ObjectDisposedException){}
                    try{old.Dispose();}catch(ObjectDisposedException){}
                }
            }
        }
        _activeDialogTask=_dialogTask;
        _onClose=onClose;
        _dismissDialogOnBackdrop=dismissOnBackdrop;
        Toast.Visibility=Visibility.Collapsed;
        DialogTitle.Text=title;DialogContent.Content=view;
        Dialog.Width=Math.Min(width,Math.Max(Surface.ActualWidth-70,390));
        Overlay.Visibility=Visibility.Visible;
        for(int i=0;i<3;i++)Surface.Children[i].IsEnabled=false;
        DialogClose.Focus();
    }
    private void EndDialog()
    {
        if(Overlay.Visibility!=Visibility.Visible)return;
        var task=_dialogTask;_dialogTask=null;
        var active=_activeDialogTask;_activeDialogTask=null;
        _dismissDialogOnBackdrop=true;
        if(task!=null){try{task.Cancel();}catch(ObjectDisposedException){} try{task.Dispose();}catch(ObjectDisposedException){}}
        if(active!=null && !ReferenceEquals(active,task)){try{active.Cancel();}catch(ObjectDisposedException){} try{active.Dispose();}catch(ObjectDisposedException){}}
        Overlay.Visibility=Visibility.Collapsed;
        DialogContent.Content=null;
        for(int i=0;i<3;i++)Surface.Children[i].IsEnabled=true;
        var f=_onClose;_onClose=null;f?.Invoke();
        if(_focusBefore is UIElement {IsVisible:true} el && el!=SearchBox)el.Focus();
        else FocusWindowHost();
        _focusBefore=null;
    }
    private void OverlayDown(object s,MouseButtonEventArgs e){if(ReferenceEquals(e.OriginalSource,Overlay) && _dismissDialogOnBackdrop)EndDialog();}
    private void DialogCloseClick(object s,RoutedEventArgs e)=>EndDialog();
    private void Confirm(string title,string description,string yes,Action next)
    {
        var row=H(ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,0,8),ActionButton(yes,()=>{EndDialog();Safe(next);},null,"Text"));
        row.HorizontalAlignment=HorizontalAlignment.Right;
        Modal(title,V(Paragraph(description,14),row.Spaced(0,24)));
    }
    private void Prompt(string title,string label,string value,string ok,Action<string> done,int max=120)
    {
        var input=new TextBox{Text=value, MaxLength=max};
        void Submit()
        {
            var result=input.Text.Trim();
            if(result.Length==0){input.Focus();Notify(Loc.T("EnterAValueToContinue"));return;}
            EndDialog(); Safe(()=>done(result));
        }
        input.KeyDown+=(_,e)=>{if(e.Key==Key.Enter){e.Handled=true;Submit();}};
        var row=H(ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,0,8),ActionButton(ok,Submit,null,"Text"));row.HorizontalAlignment=HorizontalAlignment.Right;
        Modal(title,V(Paragraph(label).Spaced(0,0,0,10),input,row.Spaced(0,24)));input.Focus();input.SelectAll();
    }
}
