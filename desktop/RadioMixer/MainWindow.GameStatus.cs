using System.Diagnostics;
using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private readonly GameConnector _connector = new();
    private bool _gameDetected, _attachingGame, _waitingForGame;
    private string? _detectedHostExePath;
    private CancellationTokenSource? _gameProbeCts, _waitGameCts;
    private long _nextGameProbe;
    private (int State, string Language)? _gameStatusKey;
    private TextBlock? _directConnectNote;

    // Detection and a cancellable wait do not give the game ownership of audio.
    private bool CanSwitchUsageMode=>!_link.Connected && !_attachingGame && _pendingGameHandoff==null;

    private void RefreshGameIntegration()
    {
        if(_shutting)return;
        // A probe that predates even a quick off/on switch must not change routing.
        _gameProbeCts?.Cancel();
        _gameProbeCts=null;
        _nextGameProbe=0;
        if(!GameLinkEnabled)
        {
            _gameDetected=false;
            _detectedHostExePath=null;
            ClearPcToGameHandoff();
            CancelWaitForGame(notify:false);
            // Only drop the transfer. A new play request would also cancel
            // a pending desktop resume or Spotify lookup.
            bool transferring=_awaitingGame!=null;
            _awaitingGame=null;
            _awaitingOrder=null;
            if(transferring && _page==Page.Queue)QueuePage();
        }
        NowPlaying(true);
        if(GameIntegrationEnabled)CheckGamePresence();
    }

    // The game is started externally. Detection temporarily selects the
    // Windows default for ONDA, but cannot authorize a radio command.
    private void CheckGamePresence()
    {
        if(!GameLinkEnabled || _isolated || _shutting || _link.Connected ||
            _gameProbeCts!=null || Environment.TickCount64<_nextGameProbe)return;
        _nextGameProbe=Environment.TickCount64+(_pendingGameHandoff!=null?450:2500);
        var probe=_gameProbeCts=CancellationTokenSource.CreateLinkedTokenSource(Life);
        string? configuredGame=Store.GameFile;
        var handoff=_pendingGameHandoff;
        Run(async()=>
        {
            try
            {
                var detected=await Task.Run(()=>DetectRunningGameProcess(configuredGame,probe.Token),probe.Token);
                // Ignore a snapshot taken before the last disconnection.
                if(!probe.IsCancellationRequested && !_shutting && !_link.Connected && ReferenceEquals(handoff,_pendingGameHandoff))
                    ApplyGamePresence(detected.Running,detected.HostExePath);
            }
            catch(System.ComponentModel.Win32Exception) { /* Retry at the next poll. */ }
            finally
            {
                if(ReferenceEquals(_gameProbeCts,probe))_gameProbeCts=null;
                probe.Dispose();
            }
        },true);
    }

    private static (bool Running,string? HostExePath) DetectRunningGameProcess(string? configuredGamePath,CancellationToken token)
    {
        // One system snapshot per probe, independent of the number of hosts (Tequila, Vodka, LARP, etc.).
        token.ThrowIfCancellationRequested();
        var processes=Process.GetProcesses();
        try
        {
            foreach(var process in processes)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if(RadioLink.IsKnownOrSelectedHost(process.ProcessName,configuredGamePath))
                    {
                        if(GameConnector.IsHelperOrNonGameProcess(process.Id))continue;
                        return (true,GameConnector.TryGetProcessImagePath(process.Id));
                    }
                }
                catch(Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            return (false,null);
        }
        finally { foreach(var process in processes)process.Dispose(); }
    }

    private void SetGamePresence(bool running)=>ApplyGamePresence(running,null);

    private void ApplyGamePresence(bool running,string? detectedHostExePath)
    {
        if(!GameIntegrationEnabled)return;
        if(running && !string.IsNullOrWhiteSpace(detectedHostExePath))
        {
            bool hostChanged=!string.Equals(_detectedHostExePath,detectedHostExePath,StringComparison.OrdinalIgnoreCase);
            _detectedHostExePath=detectedHostExePath;
            if(hostChanged && !_isolated && Store.RememberDetectedPortal(detectedHostExePath))
            {
                SaveSoon();
                RefreshGameSettingsIfOpen();
            }
        }
        else if(!running)
        {
            _detectedHostExePath=null;
        }
        if(_gameDetected==running)
        {
            if(!running && _pendingGameHandoff!=null && !_link.Connected)
            {
                CompleteGameHandoff();
                RefreshGameSettingsIfOpen();
            }
            return;
        }
        _gameDetected=running;
        if(running)
        {
            CancelGameHandoffHydration();
            if(!_link.Connected)PauseDesktopForGameLaunch();
        }
        UpdateOutputPolicy();
        if(!running && _pendingGameHandoff!=null)
        {
            CompleteGameHandoff();
            RefreshGameSettingsIfOpen();
        }
        if(!running && !_link.Connected)
        {
            OnGameClosedWithoutPipe();
        }
        if(!running && !_link.Connected && _awaitingGame!=null)
        {
            NewPlayRequest();
            _awaitingOrder=null;
            NowPlaying(true);
            if(_page==Page.Queue)QueuePage();
            Notify(Loc.T("TransferToGameCanceled"));
        }
        RenderGameStatus();
        UpdateDirectConnectNote();
    }

    private void RenderGameStatus()
    {
        int state=!GameIntegrationEnabled ? 0
            : _link.Connected ? 1
            : _attachingGame ? 2
            : _waitingForGame ? 3
            : _gameDetected ? (!_isolated || Store.InjectorBundled ? 5 : 4)
            : 0;
        var key=(state,Loc.Code);
        if(_gameStatusKey==key)return;
        _gameStatusKey=key;

        switch(state)
        {
            case 1:
            case 4:
            {
                string label=Loc.T("GameRunning");
                GameStatus.Visibility=Visibility.Visible;
                GameStatus.IsHitTestVisible=false;
                GameStatus.Cursor=Cursors.Arrow;
                GameStatus.Background=Brushes.Transparent;
                GameStatus.BorderBrush=Brushes.Transparent;
                GameStatus.BorderThickness=new Thickness(0);
                GameStatus.CornerRadius=new CornerRadius(0);
                GameStatus.Padding=new Thickness(0);
                GameMark.Content=Icon("gamepad-2",18,"Signal");
                GameStatusText.Text=label;
                GameStatus.ToolTip=null;
                AutomationProperties.SetName(GameStatus,label);
                break;
            }
            case 2:
            {
                string label=Loc.T("ConnectingToGame");
                GameStatus.Visibility=Visibility.Visible;
                GameStatus.IsHitTestVisible=false;
                GameStatus.Cursor=Cursors.Wait;
                GameStatus.Background=BrushFor("Input");
                GameStatus.BorderBrush=BrushFor("Line");
                GameStatus.BorderThickness=new Thickness(1);
                GameStatus.CornerRadius=new CornerRadius(14);
                GameStatus.Padding=new Thickness(10,5,11,5);
                GameMark.Content=Icon("loader",16,"Signal");
                GameStatusText.Text=label;
                GameStatus.ToolTip=label;
                AutomationProperties.SetName(GameStatus,label);
                break;
            }
            case 3:
            {
                string label=Loc.T("WaitingForGamePill");
                GameStatus.Visibility=Visibility.Visible;
                GameStatus.IsHitTestVisible=true;
                GameStatus.Cursor=Cursors.Hand;
                GameStatus.Background=BrushFor("Input");
                GameStatus.BorderBrush=BrushFor("Signal");
                GameStatus.BorderThickness=new Thickness(1);
                GameStatus.CornerRadius=new CornerRadius(14);
                GameStatus.Padding=new Thickness(10,5,11,5);
                GameMark.Content=Icon("loader",16,"Signal");
                GameStatusText.Text=label;
                GameStatus.ToolTip=Loc.T("ClickToCancelGameWait");
                AutomationProperties.SetName(GameStatus,label);
                break;
            }
            case 5:
            {
                string label=Loc.T("ConnectToGame");
                GameStatus.Visibility=Visibility.Visible;
                GameStatus.IsHitTestVisible=true;
                GameStatus.Cursor=Cursors.Hand;
                GameStatus.Background=BrushFor("Input");
                GameStatus.BorderBrush=BrushFor("Signal");
                GameStatus.BorderThickness=new Thickness(1);
                GameStatus.CornerRadius=new CornerRadius(14);
                GameStatus.Padding=new Thickness(10,5,11,5);
                GameMark.Content=Icon("link-2",16,"Signal");
                GameStatusText.Text=label;
                GameStatus.ToolTip=Loc.T("ConnectToGameTooltip");
                AutomationProperties.SetName(GameStatus,label);
                break;
            }
            default:
            {
                GameStatus.Visibility=Visibility.Collapsed;
                GameStatus.IsHitTestVisible=false;
                GameStatus.Cursor=Cursors.Arrow;
                GameStatus.Background=Brushes.Transparent;
                GameStatus.BorderBrush=Brushes.Transparent;
                GameStatus.BorderThickness=new Thickness(0);
                GameStatus.CornerRadius=new CornerRadius(0);
                GameStatus.Padding=new Thickness(0);
                GameStatusText.Text="";
                GameStatus.ToolTip=null;
                AutomationProperties.SetName(GameStatus,"");
                break;
            }
        }
    }

    private void GameStatusClick(object sender,MouseButtonEventArgs e)
    {
        if(!GameIntegrationEnabled || _shutting || _link.Connected || _attachingGame)return;
        e.Handled=true;
        if(_waitingForGame)
        {
            CancelWaitForGame(notify:true);
            return;
        }
        if(_gameDetected)
            Run(()=>AttachToGameAsync(elevate:false));
    }

    private bool CheckEnvironmentForAction(bool requireInjector)
    {
        if(!GameIntegrationEnabled)return false;
        var issues=GameConnector.CheckEnvironment(Store);
        var zip=issues.FirstOrDefault(i=>i.Kind==EnvironmentIssueKind.RunningFromZipTemp);
        if(zip!=null) { Notify(zip.Message); return false; }

        var unc=issues.FirstOrDefault(i=>i.Kind==EnvironmentIssueKind.UncNetworkPath);
        if(unc!=null) { Notify(unc.Message); return false; }

        string[] required=requireInjector
            ? ["RadioInjector.exe","RadioPlugin.dll"]
            : ["OndaRadioLoader.dll","RadioPlugin.dll"];
        foreach(var file in required)
        {
            var missing=issues.FirstOrDefault(i=>i.Kind==EnvironmentIssueKind.MissingFile &&
                i.Detail.Equals(file,StringComparison.OrdinalIgnoreCase));
            if(missing!=null) { Notify(missing.Message); return false; }
        }
        return true;
    }

    private string DirectConnectDescription()
    {
        if(!GameIntegrationEnabled)return "";
        if(!_isolated)
        {
            var issues=GameConnector.CheckEnvironment(Store);
            var zip=issues.FirstOrDefault(i=>i.Kind==EnvironmentIssueKind.RunningFromZipTemp);
            if(zip!=null) return zip.Message;
            var unc=issues.FirstOrDefault(i=>i.Kind==EnvironmentIssueKind.UncNetworkPath);
            if(unc!=null) return unc.Message;
            var missing=issues.Where(i=>i.Kind==EnvironmentIssueKind.MissingFile).Select(i=>i.Detail).ToArray();
            if(missing.Length>0) return Loc.F("EnvMissingFiles",string.Join(", ",missing));
        }
        if(_link.Connected) return _link.Notice.Length>0 ? _link.Notice : Loc.T("DirectConnectConnected");
        if(_attachingGame) return Loc.T("ConnectingToGame");
        if(_waitingForGame) return Loc.T("DirectConnectWaiting");
        if(_gameDetected) return Loc.T("DirectConnectGameReady");
        return Loc.T("DirectConnectDescription");
    }

    private void UpdateDirectConnectNote()
    {
        if(_page==Page.Settings && _directConnectNote!=null && !_shutting)
            _directConnectNote.Text=DirectConnectDescription();
    }

    private void RefreshGameSettingsIfOpen()
    {
        if(_page==Page.Settings && !_shutting) SettingsPage();
        else if(LocalOnly && _page==Page.Stations && !_shutting)DeviceRadioPage();
    }

    private async Task AttachToGameAsync(bool elevate)
    {
        if(!GameIntegrationEnabled || _shutting || _attachingGame)return;
        if(_link.Connected){Notify(Loc.T("GameAlreadyConnected"));return;}
        CancelWaitForGame(notify:false);
        if(!CheckEnvironmentForAction(requireInjector:true))return;

        _attachingGame=true;
        RenderGameStatus();
        RefreshGameSettingsIfOpen();
        ConnectOutcome outcome;
        try
        {
            outcome=await _connector.AttachNowAsync(Store,elevate,Life);
        }
        finally
        {
            _attachingGame=false;
            if(!_shutting)
            {
                RenderGameStatus();
                RefreshGameSettingsIfOpen();
            }
        }
        if(GameIntegrationEnabled && !_shutting) HandleConnectOutcome(outcome,wasElevated:elevate);
    }

    private void ToggleWaitForGame()
    {
        if(!GameIntegrationEnabled)return;
        if(_waitingForGame){CancelWaitForGame(notify:true);return;}
        Run(StartWaitForGameAsync);
    }

    private async Task StartWaitForGameAsync()
    {
        if(!GameIntegrationEnabled || _shutting || _attachingGame || _waitingForGame)return;
        if(_link.Connected){Notify(Loc.T("GameAlreadyConnected"));return;}
        if(!CheckEnvironmentForAction(requireInjector:true))return;

        var cts=CancellationTokenSource.CreateLinkedTokenSource(Life);
        _waitGameCts=cts;
        _waitingForGame=true;
        RenderGameStatus();
        RefreshGameSettingsIfOpen();
        Notify(Loc.T("WaitingForGameStarted"));
        ConnectOutcome outcome;
        try
        {
            outcome=await _connector.WaitAndAttachAsync(Store,cts.Token);
            if(cts.IsCancellationRequested || !ReferenceEquals(_waitGameCts,cts))return;
        }
        catch(OperationCanceledException) when(cts.IsCancellationRequested){return;}
        finally
        {
            cts.Dispose();
            if(ReferenceEquals(_waitGameCts,cts))
            {
                _waitGameCts=null;
                _waitingForGame=false;
                if(!_shutting && GameIntegrationEnabled)
                {
                    RenderGameStatus();
                    RefreshGameSettingsIfOpen();
                }
            }
        }
        if(GameIntegrationEnabled && !_shutting && !_link.Connected)
            HandleConnectOutcome(outcome,wasElevated:false);
    }

    private void CancelWaitForGame(bool notify)
    {
        var cts=_waitGameCts;
        bool wasWaiting=_waitingForGame || cts!=null;
        _waitGameCts=null;
        _waitingForGame=false;
        if(cts!=null)
        {
            try{cts.Cancel();}catch(ObjectDisposedException){}
        }
        if(wasWaiting && !_shutting && GameIntegrationEnabled)
        {
            RenderGameStatus();
            RefreshGameSettingsIfOpen();
            if(notify) Notify(Loc.T("WaitForGameCanceled"));
        }
    }

    private void HandleConnectOutcome(ConnectOutcome outcome,bool wasElevated)
    {
        switch(outcome.Kind)
        {
            case ConnectOutcomeKind.Connected:
                _nextGameProbe=0;
                Notify(Loc.T("AttachSuccess"));
                break;
            case ConnectOutcomeKind.AlreadyLoaded:
                _nextGameProbe=0;
                Notify(Loc.T("AttachAlreadyLoaded"));
                break;
            case ConnectOutcomeKind.LoaderWaiting:
                Notify(Loc.T("AttachLoaderWaiting"));
                break;
            case ConnectOutcomeKind.NoGame:
                Notify(Loc.T("AttachNoGame"));
                break;
            case ConnectOutcomeKind.TimedOut:
                Notify(Loc.T("WaitForGameTimeout"));
                break;
            case ConnectOutcomeKind.NeedsElevation:
                if(!wasElevated)
                {
                    Confirm(Loc.T("AdminElevationTitle"),
                        Loc.T("AdminElevationMessage"),
                        Loc.T("RetryAsAdministrator"),
                        ()=>Run(()=>AttachToGameAsync(elevate:true)));
                }
                else
                {
                    Notify(Loc.T("AttachAccessDeniedElevated"));
                }
                break;
            case ConnectOutcomeKind.WrongFolder:
                Notify(Loc.F("RadioWrongFolder",string.IsNullOrEmpty(outcome.Detail)?"RadioPlugin.dll":outcome.Detail));
                break;
            case ConnectOutcomeKind.MissingFile:
                Notify(Loc.F("EnvMissingFile",string.IsNullOrEmpty(outcome.Detail)?"RadioInjector.exe":outcome.Detail));
                break;
            case ConnectOutcomeKind.NotX64:
                Notify(Loc.T("AttachNotX64"));
                break;
            case ConnectOutcomeKind.ProcessExited:
                Notify(Loc.T("AttachProcessExited"));
                break;
            case ConnectOutcomeKind.InvalidPath:
                Notify(Loc.T("EnvUncPathWarning"));
                break;
            case ConnectOutcomeKind.Canceled:
                if(wasElevated) Notify(Loc.T("AdminElevationCanceled"));
                break;
            default:
                Notify(Loc.T("AttachFailed"));
                break;
        }
    }
}
