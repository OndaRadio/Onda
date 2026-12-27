using System.Windows.Automation;
using System.Windows.Shell;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    internal enum UsageMode { Music, MusicAndGame, Local }
    private bool _choosingUsageMode, _launcherStarted, _changingUsageMode;
    private UsageMode _pendingUsage;
    private CancellationTokenSource? _gameIntegration;
    private bool LocalOnly=>!Store.PrivateProfile && Store.Prefs.LocalOnly;
    private bool GameIntegrationEnabled=>!_choosingUsageMode && (LocalOnly || Store.Prefs.GameIntegration!=false);
    // Expose Radio without attaching to a game until the listener opts in.
    private bool GameLinkEnabled=>GameIntegrationEnabled &&
        (!LocalOnly || _link.Connected || Store.Stations.Any(s=>s.Id==LocalStationId));
    private UsageMode CurrentUsage=>LocalOnly ? UsageMode.Local : GameIntegrationEnabled ? UsageMode.MusicAndGame : UsageMode.Music;
    private CancellationToken GameIntegrationToken=>_gameIntegration?.Token ?? new CancellationToken(canceled:true);

    private IEnumerable<(UsageMode Mode,string Icon,string Name,string Hint,string Id)> UsageChoices()
    {
        yield return (UsageMode.Music,"headphones",Loc.T("MusicOnlyMode"),Loc.T("MusicOnlyIntro"),"ModeMusicOnly");
        yield return (UsageMode.MusicAndGame,"gamepad-2",Loc.T("MusicAndGameMode"),Loc.T("MusicAndGameIntro"),"ModeMusicGame");
        if(!Store.PrivateProfile)
            yield return (UsageMode.Local,"file-music",Loc.T("LocalOnlyMode"),Loc.T("LocalOnlyIntro"),"ModeLocalOnly");
    }

    private void GameUnavailable(string message)
    {
        if(GameIntegrationEnabled)Notify(message);
    }

    private void RegisterGamePlugin()
    {
        if(_isolated || !GameLinkEnabled)return;
        var token=GameIntegrationToken;
        _=Task.Run(()=>{
            if(!token.IsCancellationRequested)
                try{Store.RegisterPluginPath();}catch(Exception){}
        });
    }

    // Same native caption controls as the launcher. No sign-in, plugin or
    // session restoration until the user actually chooses Continue.
    private void ShowUsageChoice()
    {
        AppBar.Visibility=WorkspaceGrid.Visibility=RadioFooter.Visibility=Visibility.Collapsed;
        ModeHeader.Visibility=ModeSetup.Visibility=Visibility.Visible;
        var bar=GridOf("auto * auto").Spaced(20,0,14);
        H(Logo(26,"Text"),Text("ONDA",18,"Text",800).Spaced(7)).Put(bar);
        var language=LanguagePicker(compact:true).Put(bar,2);
        language.FlowDirection=Loc.Direction;
        WindowChrome.SetIsHitTestVisibleInChrome(language,true);
        ModeHeader.Content=bar;

        var form=V();
        form.FlowDirection=Loc.Direction;
        form.MaxWidth=544;
        var title=Text(Loc.T("ChooseUsageMode"),30,"Text",780).Spaced(0,0,0,24).Put(form);
        title.TextWrapping=TextWrapping.Wrap;
        title.TextTrimming=TextTrimming.None;
        AutomationProperties.SetHeadingLevel(title,AutomationHeadingLevel.Level1);

        var choices=V().Put(form);
        KeyboardNavigation.SetDirectionalNavigation(choices,KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetTabNavigation(choices,KeyboardNavigationMode.Once);
        var buttons=new List<RadioButton>();
        foreach(var (mode,symbol,name,hint,id) in UsageChoices())
        {
            var row=GridOf("26 *");
            Icon(symbol,23,"Text").Put(row);
            var label=Text(name,16,"Text",680);
            label.TextWrapping=TextWrapping.Wrap;
            label.TextTrimming=TextTrimming.None;
            V(label,Paragraph(hint,13).Spaced(0,4)).Spaced(16).Put(row,1);
            var choice=new RadioButton
            {
                Content=row,Style=(Style)FindResource("ModeOption"),
                IsChecked=mode==_pendingUsage,GroupName="UsageChoice"
            };
            AutomationProperties.SetName(choice,name);
            AutomationProperties.SetHelpText(choice,hint);
            AutomationProperties.SetAutomationId(choice,id);
            choice.Checked+=(_,_)=>_pendingUsage=mode;
            buttons.Add(choice.Spaced(0,buttons.Count==0?0:5).Put(choices));
        }
        choices.PreviewKeyDown+=(_,e)=>{
            if(e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right))return;
            int step=e.Key is Key.Up or Key.Left ? -1 : 1;
            if((e.Key is Key.Left or Key.Right) && Loc.Direction==FlowDirection.RightToLeft)step=-step;
            int index=buttons.FindIndex(b=>b.IsChecked==true);
            var target=buttons[(index+step+buttons.Count)%buttons.Count];
            target.IsChecked=true;
            target.Focus();
            e.Handled=true;
        };
        Line(1,"Line").Spaced(0,21,0,19).Put(form);
        var footer=GridOf("* auto").Put(form);
        Paragraph(Loc.T("ModeChangeHint"),12.5).Spaced(0,0,28).Put(footer);
        var proceed=ActionButton(Loc.T("ModeContinue"),()=>SetUsageMode(_pendingUsage),tone:"Text",height:42).Put(footer,1);
        proceed.MinWidth=126;
        proceed.IsDefault=true;
        AutomationProperties.SetAutomationId(proceed,"ModeContinue");

        var scroll=Scroll(form.Spaced(28,16,28,44));
        scroll.Focusable=false;
        scroll.VerticalAlignment=VerticalAlignment.Center;
        scroll.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        AutomationProperties.SetLabeledBy(scroll,title);
        ModeSetup.Content=scroll;
    }

    private Button UsageModePicker()
    {
        var options=UsageChoices().ToArray();
        var active=options.Single(o=>o.Mode==CurrentUsage).Name;
        var button=ActionButton(active,()=>{},"chevron-down");
        AutomationProperties.SetAutomationId(button,"UsageModePicker");
        AutomationProperties.SetName(button,Loc.T("UsageMode")+" · "+active);
        button.Click+=(_,_)=>Menu(button,options.Select(o=>
            (o.Mode==CurrentUsage?"check":o.Icon,o.Name,(Action)(()=>SetUsageMode(o.Mode)))).ToArray());
        return button;
    }

    private void SetUsageMode(UsageMode mode)
    {
        if(_shutting || _changingUsageMode || (!_choosingUsageMode && CurrentUsage==mode))return;
        bool enableGame=mode is UsageMode.MusicAndGame or UsageMode.Local;
        bool local=mode==UsageMode.Local;
        if(local && Store.PrivateProfile)return;
        bool switchingSource=!_choosingUsageMode && LocalOnly!=local;
        if(!CanSwitchUsageMode){Notify(Loc.T("CloseGameBeforeModeSwitch"));return;}
        Run(async()=>{
            _changingUsageMode=true;
            try
            {
                if(switchingSource && HasPendingRemoteFolderWrites)
                {
                    Notify(Loc.T("Syncing"));
                    await FlushRemoteFolderWritesAsync();
                }
                // A station update may consist of several writes. Never cancel it
                // between the initial replacement and the remaining track batches.
                if(_mirrorWriter.CurrentCount==0)Notify(Loc.T("Syncing"));
                await _mirrorWriter.WaitAsync(Life);
                try
                {
                    if(_shutting)return;
                    if(!CanSwitchUsageMode){Notify(Loc.T("CloseGameBeforeModeSwitch"));return;}
                    if(switchingSource && (_signingIn || _spotifyConnecting || _tidalConnecting ||
                        _playlistWrites.Count!=0 || HasPendingRemoteFolderWrites))
                    {Notify(Loc.T("Syncing"));return;}
                    if(switchingSource)
                    {
                        // The old mode still owns its bookmark. In local mode a
                        // paused stream no longer qualifies as a resume point.
                        SaveDesktopSession();
                        FlushTidalCacheNow();
                        FlushSpotifyCacheNow();
                    }
                    lock(_prefsPersistGate)
                    {
                        _prefsSaveGen++;
                        var previous=(Store.Prefs.GameIntegration,Store.Prefs.LocalOnly);
                        Store.Prefs.GameIntegration=enableGame;
                        Store.Prefs.LocalOnly=local;
                        try{Store.SavePreferences();}
                        catch{(Store.Prefs.GameIntegration,Store.Prefs.LocalOnly)=previous;throw;}
                    }
                    var previousIntegration=_gameIntegration;
                    _gameIntegration=enableGame?CancellationTokenSource.CreateLinkedTokenSource(Life):null;
                    previousIntegration?.Cancel();
                    previousIntegration?.Dispose();
                }
                finally{_mirrorWriter.Release();}
                ApplyUsageMode(switchingSource);
            }
            finally{_changingUsageMode=false;}
        });
    }

    // Keep credentials and playlists on disk. A queue of device files already
    // playing on this PC can continue without carrying an online source over.
    private int _sourceStartRevision;
    private void ResetMusicSource()
    {
        _tidalSync.Stop();
        _spotifySync.Stop();
        bool keepDevicePlayback=LocalOnly && _current is {IsLocal:true} && _player.Open &&
            _loadingAudio==null && (_playbackOrigin is null or {Kind:ListKind.Local}) &&
            _queue.All(t=>t.IsLocal) && _originalOrder.All(t=>t.IsLocal);
        StopFollowingPlaylist();
        if(keepDevicePlayback)NewPlayRequest();
        else StopDesktop();
        _sourceStartRevision=_playRevision;
        ChangeProfile();
        if(LocalOnly)ReleasePlaylistRows();
        if(!_api.Personal)_api.Dispose();
        _api=new MixerApi(Store.ClientOrigin){SitePlayback=Store.SiteProfile};
        _personalFavorites.Clear();
        _activeList=null;
        _page=LocalOnly?Page.LocalFiles:Page.Home;
        HistoryIsCurrent();
        _return=_page;
        InvalidateSearchCatalog();
        ClearAudioNote();
        SetInitialLibrary(keepDevicePlayback);
        _restoringProfile=HasSavedProfile;
    }

    private void ApplyUsageMode(bool switchingSource)
    {
        bool starting=_choosingUsageMode;
        _choosingUsageMode=false;
        if(starting)
        {
            ModeSetup.Visibility=ModeHeader.Visibility=Visibility.Collapsed;
            ModeSetup.Content=ModeHeader.Content=null;
            AppBar.Visibility=WorkspaceGrid.Visibility=RadioFooter.Visibility=Visibility.Visible;
            SetInitialLibrary();
        }
        if(switchingSource)ResetMusicSource();
        Nav.Children.Clear();
        _tabs.Clear();
        SetupNavigation();
        SetHomeLinks();
        UpdatePanelButtons();
        _settings.Tip(Loc.T("Settings"));
        Welcome.Content=null;
        _shelfKey=null;
        DisplayAccount();
        RefreshTransportLabels();
        RefreshOutputButton();
        if(starting)
        {
            if(IsLoaded)StartLauncher();
            return;
        }

        RefreshGameIntegration();
        OnSpotifyGameModeChanged();
        if(switchingSource)
        {
            Navigate(LocalOnly?Page.LocalFiles:Page.Home);
            NowPlaying(true);
            StartMusicSession();
        }
        if(GameIntegrationEnabled)
        {
            RegisterGamePlugin();
            if(!LocalOnly)ResumeStationSources();
            if(OnWheel(LocalStationId) && _localWatcher==null && _localWork==0)
                Run(()=>UpdateLocalFiles(automatic:true),true);
            if(!LocalOnly && !_isolated && _api.SignedIn && !_api.Personal && !_api.UsesV2)
                Run(()=>LoadStationDetails(_profileRevision,GameIntegrationToken),true);
        }
        RefreshNavigation();
        ShowStations();
        RefitHome();
        ShowShelf();
        if(switchingSource)return;
        if(_page==Page.Settings)SettingsPage();
        else if(_page==Page.LocalFiles)DrawLocalFiles();
        else if(_page==Page.Stations && !GameIntegrationEnabled)Navigate(Page.Home);
    }
}
