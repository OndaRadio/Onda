using System.Windows.Automation;
using System.Windows.Shell;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private bool _choosingUsageMode, _pendingGameChoice, _launcherStarted, _changingUsageMode;
    private CancellationTokenSource? _gameIntegration;
    private bool GameIntegrationEnabled=>!_choosingUsageMode && Store.Prefs.GameIntegration!=false;
    private CancellationToken GameIntegrationToken=>_gameIntegration?.Token ?? new CancellationToken(canceled:true);

    private void GameUnavailable(string message)
    {
        if(GameIntegrationEnabled)Notify(message);
    }

    private void RegisterGamePlugin()
    {
        if(_isolated || !GameIntegrationEnabled)return;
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
        RadioButton Option(bool game,string symbol,string name,string hint)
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
                IsChecked=game==_pendingGameChoice,GroupName="UsageChoice"
            };
            AutomationProperties.SetName(choice,name);
            AutomationProperties.SetHelpText(choice,hint);
            AutomationProperties.SetAutomationId(choice,game?"ModeMusicGame":"ModeMusicOnly");
            choice.Checked+=(_,_)=>_pendingGameChoice=game;
            return choice.Put(choices);
        }
        var music=Option(false,"headphones",Loc.T("MusicOnlyMode"),Loc.T("MusicOnlyIntro"));
        var both=Option(true,"gamepad-2",Loc.T("MusicAndGameMode"),Loc.T("MusicAndGameIntro")).Spaced(0,5);
        choices.PreviewKeyDown+=(_,e)=>{
            if(e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right))return;
            var target=_pendingGameChoice?music:both;
            target.IsChecked=true;
            target.Focus();
            e.Handled=true;
        };
        Line(1,"Line").Spaced(0,21,0,19).Put(form);
        var footer=GridOf("* auto").Put(form);
        Paragraph(Loc.T("ModeChangeHint"),12.5).Spaced(0,0,28).Put(footer);
        var proceed=ActionButton(Loc.T("ModeContinue"),()=>SetUsageMode(_pendingGameChoice),tone:"Text",height:42).Put(footer,1);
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
        var music=Loc.T("MusicOnlyMode");
        var both=Loc.T("MusicAndGameMode");
        var button=ActionButton(GameIntegrationEnabled?both:music,()=>{},"chevron-down");
        AutomationProperties.SetAutomationId(button,"UsageModePicker");
        AutomationProperties.SetName(button,Loc.T("UsageMode")+" · "+(GameIntegrationEnabled?both:music));
        button.Click+=(_,_)=>Menu(button,
            (GameIntegrationEnabled?"headphones":"check",music,()=>SetUsageMode(false)),
            (GameIntegrationEnabled?"check":"gamepad-2",both,()=>SetUsageMode(true)));
        return button;
    }

    private void SetUsageMode(bool enableGame)
    {
        if(_shutting || _changingUsageMode || (!_choosingUsageMode && GameIntegrationEnabled==enableGame))return;
        if(!CanSwitchUsageMode){Notify(Loc.T("CloseGameBeforeModeSwitch"));return;}
        Run(async()=>{
            _changingUsageMode=true;
            try
            {
                // A station update may consist of several writes. Never cancel it
                // between the initial replacement and the remaining track batches.
                if(_mirrorWriter.CurrentCount==0)Notify(Loc.T("Syncing"));
                await _mirrorWriter.WaitAsync(Life);
                try
                {
                    if(_shutting)return;
                    if(!CanSwitchUsageMode){Notify(Loc.T("CloseGameBeforeModeSwitch"));return;}
                    lock(_prefsPersistGate)
                    {
                        _prefsSaveGen++;
                        var previous=Store.Prefs.GameIntegration;
                        Store.Prefs.GameIntegration=enableGame;
                        try{Store.SavePreferences();}
                        catch{Store.Prefs.GameIntegration=previous;throw;}
                    }
                    var previousIntegration=_gameIntegration;
                    _gameIntegration=enableGame?CancellationTokenSource.CreateLinkedTokenSource(Life):null;
                    previousIntegration?.Cancel();
                    previousIntegration?.Dispose();
                }
                finally{_mirrorWriter.Release();}
                ApplyUsageMode();
            }
            finally{_changingUsageMode=false;}
        });
    }

    private void ApplyUsageMode()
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
        if(GameIntegrationEnabled)
        {
            RegisterGamePlugin();
            ResumeStationSources();
            if(!_isolated && _api.SignedIn && !_api.Personal && !_api.UsesV2)
                Run(()=>LoadStationDetails(_profileRevision,GameIntegrationToken),true);
        }
        RefreshNavigation();
        ShowStations();
        RefitHome();
        ShowShelf();
        if(_page==Page.Settings)SettingsPage();
        else if(_page==Page.Stations && !GameIntegrationEnabled)Navigate(Page.Home);
    }
}
