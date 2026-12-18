using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    private ContextMenu? _outputMenu;
    private bool _readingOutputs,_settingOutput,_onDefaultFallback;
    private string? _selectedDeviceName;
    private bool SystemOutputOnly=>GameIntegrationEnabled && (_gameDetected || GameAudio);
    private double _playerSideWidth=345;
    private void FitOutputStatus()
    {
        double controls=!SystemOutputOnly?218:GameAudio?56:184;
        GameStatus.MaxWidth=Math.Max(76,_playerSideWidth-controls);
    }

    private void UpdateOutputPolicy()
    {
        bool system=SystemOutputOnly;
        _player.UseSystemOutput(system);
        OutputButton.Visibility=system?Visibility.Collapsed:Visibility.Visible;
        AudioColumn.MaxWidth=!system?239:GameAudio?0:205;
        FitOutputStatus();
    }

    private void SetupAudioOutput()
    {
        _player.RestoreOutput(Store.Prefs.AudioOutputId);
        OutputButton.Click+=(_,_)=>Run(ShowAudioOutputs);
        OutputButton.IsVisibleChanged+=(_,_)=>{
            if(!OutputButton.IsVisible && _outputMenu!=null)_outputMenu.IsOpen=false;
        };
        _player.OutputChanged+=()=>
        {
            if(_shutting)return;
            bool fallback=!SystemOutputOnly && _player.PreferredOutputId.Length>0 && _player.CurrentOutput is {} live &&
                !string.Equals(live.Id,_player.PreferredOutputId,StringComparison.OrdinalIgnoreCase);
            if(fallback && !_onDefaultFallback)Notify(Loc.T("AudioOutputFallback"));
            _onDefaultFallback=fallback;
            RefreshOutputButton();
            if(_ready && !_settingOutput && !GameAudio)NowPlaying(true);
        };
        _player.OutputUnavailable+=()=>
        {
            if(_shutting)return;
            _onDefaultFallback=false;
            RefreshOutputButton();
            Notify(Loc.T("AudioOutputEmpty"));
            NowPlaying(true);
        };
        RefreshOutputButton();
    }

    private void RefreshOutputButton()
    {
        bool custom=_player.PreferredOutputId.Length>0 && !_onDefaultFallback;
        OutputButton.Content=AudioOutputIcon.Create(custom);
        string title=Loc.T("AudioOutput");
        string? active=custom?_player.CurrentOutput?.Name??_selectedDeviceName:Loc.T("AudioOutputDefault");
        OutputButton.Tip(string.IsNullOrEmpty(active)?title:title+"  ·  "+active);
        AutomationProperties.SetName(OutputButton,title);
        AutomationProperties.SetItemStatus(OutputButton,active??"");
    }

    private async Task ShowAudioOutputs()
    {
        if(_readingOutputs || _settingOutput || SystemOutputOnly || _shutting || _mini)return;
        if(_outputMenu is {IsOpen:true} open){open.IsOpen=false;return;}
        _readingOutputs=true;
        AudioOutputList devices;
        try{devices=await _player.AudioOutputsAsync();}
        catch(Exception){if(!_shutting)Notify(Loc.T("AudioOutputUnavailable"));return;}
        finally{_readingOutputs=false;}
        if(_shutting || SystemOutputOnly || !OutputButton.IsVisible || Overlay.IsVisible || !_isolated && !IsActive)return;

        var popup=new ContextMenu
        {
            PlacementTarget=OutputButton,Placement=PlacementMode.Top,VerticalOffset=-6,HorizontalOffset=-161,
            Language=OutputButton.Language,FlowDirection=Loc.Direction,
            MinWidth=265,MaxWidth=362,MaxHeight=360,StaysOpen=false
        };
        AutomationProperties.SetName(popup,Loc.T("AudioOutput"));
        string preferred=_player.PreferredOutputId;
        var selected=devices.Find(preferred);
        if(preferred.Length>0 && selected!=null)_selectedDeviceName=selected.Name;
        bool fallback=preferred.Length>0 && (selected==null || _onDefaultFallback);
        string chosen=fallback?"":preferred;

        void Option(string id,string name,string? detail=null)
        {
            bool current=string.Equals(id,chosen,StringComparison.OrdinalIgnoreCase);
            var title=Text(name,13,"Text",current?650:500);
            var header=V(title);
            if(!string.IsNullOrEmpty(detail))
                Text(detail,11.5,"Muted").Spaced(0,3).Put(header);
            var choice=new MenuItem
            {
                Tag=id,Header=header,IsCheckable=true,IsChecked=current,
                Icon=current?Icon("check",16,"Signal"):null,ToolTip=name
            };
            AutomationProperties.SetName(choice,name);
            choice.Click+=(_,_)=>Run(()=>ChangeAudioOutput(id,name));
            popup.Items.Add(choice);
        }
        Option("",Loc.T("AudioOutputDefault"),devices.Find("")?.Name);
        var duplicates=devices.Items.GroupBy(d=>d.Name,StringComparer.CurrentCultureIgnoreCase)
            .Where(g=>g.Count()>1).ToDictionary(g=>g.Key,_=>0,StringComparer.CurrentCultureIgnoreCase);
        foreach(var device in devices.Items)
        {
            var name=device.Name;
            if(duplicates.ContainsKey(name))name+="  ·  "+(++duplicates[device.Name]).ToString(Loc.Culture);
            Option(device.Id,name);
        }
        if(devices.Items.Count==0 || fallback)
        {
            var hint=Paragraph(Loc.T(devices.Items.Count==0?"AudioOutputEmpty":"AudioOutputFallback"),12);
            hint.MaxWidth=268;
            popup.Items.Add(new MenuItem{Header=hint,IsEnabled=false});
        }
        if(Application.Current is App {IsTestHost:true,TestContextMenu:{} inspect})inspect(popup);
        else
        {
            _outputMenu=popup;
            popup.Closed+=(_,_)=>{if(ReferenceEquals(_outputMenu,popup))_outputMenu=null;};
            popup.IsOpen=true;
        }
    }

    private async Task ChangeAudioOutput(string id,string name)
    {
        if(_shutting || _settingOutput || SystemOutputOnly || !OutputButton.IsVisible)return;
        if(!_onDefaultFallback && id==_player.PreferredOutputId && (!_player.Open || _player.CurrentOutput!=null))return;
        _settingOutput=true;
        try
        {
            bool changed=await _player.SelectOutputAsync(id);
            if(_shutting)return;
            if(!changed){if(!SystemOutputOnly)Notify(Loc.T("AudioOutputUnavailable"));return;}
            _selectedDeviceName=id.Length>0?name:null;
            Store.Prefs.AudioOutputId=id;
            SaveSoon();
            RefreshOutputButton();
            NowPlaying(true);
        }
        finally{_settingOutput=false;}
    }
}
