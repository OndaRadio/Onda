using RadioMixer.UI;
using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private LocalMusicWatcher? _localWatcher;
    private bool _localRescan;
    private string LocalStationName => Store.Get("local_station_name","").Trim() is { Length:>0 } name
        ? name : Loc.T("LocalFiles");

    // A standalone radio has exactly one source: this Windows user's index.
    // Never draw the cloud wheel, its station names or the account onboarding.
    private void DeviceRadioPage()
    {
        if(!LocalOnly || _page!=Page.Stations || _shutting)return;
        EnsureLocalIndex();
        _activeList=null;
        _directConnectNote=null;
        var station=Store.Stations.FirstOrDefault(s=>s.Id==LocalStationId);
        bool disabled=Store.IsStationDisabled(LocalStationId);
        bool hasMusic=_localStationSongs.Count>0;
        var page=Screen(Loc.T("Radio"),Loc.T("LocalRadioHint"));
        if(station==null && !disabled)
        {
            var add=hasMusic ? ActionButton(Loc.T("AddToRadio"),AddLocalStation,"radio","Text")
                : ActionButton(Loc.T("LocalFiles"),()=>Navigate(Page.LocalFiles),"file-music","Text");
            AutomationProperties.SetAutomationId(add,hasMusic?"DeviceRadioAdd":"DeviceRadioFiles");
            add.IsEnabled=!hasMusic || !LocalImportBusy;
            Empty(Loc.T("LocalFiles"),hasMusic ? LocalStatus() : Loc.T("LocalRadioEmpty"),"radio",add).Put(page,0,1);
            return;
        }
        var list=V();
        var rename=ActionButton(Loc.T("RenameStation"),()=>EditLocalStationName(false),"pencil");
        AutomationProperties.SetAutomationId(rename,"DeviceRadioRename");
        Setting(LocalStationName,hasMusic?LocalStatus():Loc.T("LocalRadioEmpty"),
            H(ActionButton(Loc.T("LocalFiles"),()=>Navigate(Page.LocalFiles),"file-music").Spaced(0,0,8),rename)).Put(list);
        var enabled=Toggle(station!=null,v=>ToggleStationEnabled(LocalStationId,v),Loc.T("InGame"));
        AutomationProperties.SetAutomationId(enabled,"DeviceRadioEnabled");
        Setting(Loc.T("InGame"),Loc.T(station!=null?"LocalRadioEmptyFolder":"StationDisabled"),enabled).Put(list);
        if(station!=null)
        {
            var shuffle=Toggle(station.Shuffle,v=>ToggleStationShuffle(LocalStationId,v),Loc.T("Shuffle"));
            AutomationProperties.SetAutomationId(shuffle,"DeviceRadioShuffle");
            Setting(Loc.T("Shuffle"),Loc.T(station.Shuffle?"StationShuffleOnTip":"StationShuffleOffTip"),shuffle).Put(list);
            Section(list,Loc.T("GameAndRadio"));
            AddGameConnectionSettings(list);
            AddRadioSettings(list);
        }
        Scroll(list).Spaced(0,0,12,16).Put(page,0,1);
    }

    // Keep device tracks outside _library, _stationData and the catalog cache.
    // The local station uses a separate ID space on the playback link.
    private Mix LocalStationMix()
    {
        string title=LocalStationName;
        if(_localStationMix==null || _localStationMix.Title!=title)
        {
            var songs=_localTracks.Where(t=>!t.Unavailable).ToList();
            _localStationMix=new Mix(LocalStationId,title,"",songs.Count,songs,ListKind.Local);
        }
        return _localStationMix;
    }

    private Track? FindLocalStationTrack(long nativeId)=>nativeId>0?_localStationSongs.GetValueOrDefault(nativeId):null;

    private void AcceptLocalIndex(List<Track> tracks)
    {
        _localLoaded=true;
        _localTracks=tracks;
        _localStationMix=null;
        _localStationSongs=new(tracks.Count);
        foreach(var track in tracks)if(!track.Unavailable)_localStationSongs.TryAdd(-track.Id,track);
        Covers.SetLocalTracks(tracks);
        SyncLocalQueue();
        if(GameIntegrationEnabled)
        {
            if(OnWheel(LocalStationId))ShowStations();
            if(_page==Page.Stations)StationsPage();
        }
    }

    private void EnsureLocalIndex()
    {
        if(!_localLoaded && !_shutting && _localRead==null)Run(ReadLocalIndex,true);
    }

    private async Task ReadLocalIndex()
    {
        if(_localLoaded)return;
        _localRead??=Load();
        await _localRead;
        async Task Load()
        {
            var tracks=await Task.Run(_localMusic.LoadCached,Life);
            if(!_shutting)AdoptCachedLocalTracks(tracks);
        }
    }

    private void WatchLocalFolders()
    {
        if(_shutting || _localFolders.Count==0)
        {
            _localWatcher?.Dispose();
            _localWatcher=null;
            return;
        }
        _localWatcher??=new LocalMusicWatcher(()=>
        {
            if(Dispatcher.HasShutdownStarted)return;
            _=Dispatcher.InvokeAsync(()=>
            {
                if(_shutting || _localWatcher==null)return;
                if(_localWork!=0){_localRescan=true;return;}
                Run(()=>UpdateLocalFiles(automatic:true),true);
            },System.Windows.Threading.DispatcherPriority.Background);
        });
        _localWatcher.Update(_localFolders);
    }

    private void AddLocalStation()
    {
        if(!GameIntegrationEnabled || _shutting)return;
        if(Store.LibraryOnly){RequestTidalAccess();return;}
        if(Store.Stations.Any(s=>s.Id==LocalStationId)){Navigate(Page.Stations);return;}
        if(Store.Stations.Count>=16){Notify(Loc.T("WheelFull"));return;}
        if(Store.IsStationDisabled(LocalStationId))
        {
            ToggleStationEnabled(LocalStationId,true);
            if(_page==Page.LocalFiles)DrawLocalFiles();
            return;
        }
        if(!_localLoaded)
        {
            Run(async()=>
            {
                var previous=_page;
                await ReadLocalIndex();
                if(!_shutting && _localLoaded && previous==_page && !Overlay.IsVisible)AddLocalStation();
            });
            return;
        }
        if(_localStationSongs.Count==0 || LocalImportBusy)
        {
            if(_page!=Page.LocalFiles)Navigate(Page.LocalFiles);
            Notify(Loc.T(LocalImportBusy?"LocalImporting":"LocalRadioEmpty"));
            return;
        }
        EditLocalStationName(true);
    }

    private void EditLocalStationName(bool create)
    {
        if(!GameIntegrationEnabled || _shutting)return;
        if(Store.LibraryOnly){RequestTidalAccess();return;}
        var lifetime=GameIntegrationToken;
        string hint=!create ? Loc.T("StationName") : Loc.T("LocalRadioHint");
        if(create && _localFolders.Count>0)hint=Loc.T("LocalRadioEmptyFolder");
        Prompt(Loc.T(create?"AddToRadio":"RenameStation"),hint,
            LocalStationName,Loc.T(create?"AddToRadio":"Save"),value=>
            {
                if(_shutting || !GameIntegrationEnabled || lifetime.IsCancellationRequested || Store.LibraryOnly)return;
                string title=Format.SafeTitle(value,60).Trim();
                if(title.Length==0){Notify(Loc.T("EnterAValueToContinue"));return;}
                if(create && OnWheel(LocalStationId)){Notify(Loc.T("ThisPlaylistIsAlreadyOnTheRadio"));return;}
                if(!create && !OnWheel(LocalStationId))return;
                if(create && Store.Stations.Count>=16){Notify(Loc.T("WheelFull"));return;}
                if(create && _localStationSongs.Count==0){Notify(Loc.T("LocalRadioEmpty"));return;}
                // Save the label and slot together. The plugin reads the audio
                // index by its fixed, per-Windows-user name, never a path here.
                Store.SaveConfig(c=>c["local_station_name"]=title,stations:create
                    ? [..Store.Stations,new Station(LocalStationId,true)] : null);
                if(create && LocalOnly){RegisterGamePlugin();RefreshGameIntegration();}
                _localStationMix=null;
                ShowStations();
                if(_page==Page.LocalFiles)DrawLocalFiles();
                else if(_page==Page.Stations)StationsPage();
                Notify(_link.Connected?Loc.T("RestartForStations"):create?Loc.F("LocalRadioAdded",title):Loc.T("NameUpdated"));
                // A station created directly from Radio might refer to a library
                // from an earlier version. Refresh also attaches its folder watchers.
                if(_localWork==0)Run(()=>UpdateLocalFiles(automatic:true),true);
            },60);
    }
}
