using System.Windows.Shell;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    private readonly ThumbButtonInfo _taskbarPrevious=new(), _taskbarToggle=new(), _taskbarNext=new();
    private DrawingImage _taskbarPlayIcon=null!, _taskbarPauseIcon=null!;
    private (bool Previous,bool Toggle,bool Next,bool Playing,string Language)? _lastTaskbarState;

    private static DrawingImage TaskbarGlyph(string path)
    {
        // Keep the four glyphs on the same square grid at every taskbar DPI.
        // A dark edge keeps white controls legible on a light Windows theme.
        var drawing=new DrawingGroup();
        using(var dc=drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent,null,new Rect(-2,-2,20,20));
            var geometry=GeometryOf(path);
            dc.DrawGeometry(null,new Pen(ColorOf("#A0000000"),2){LineJoin=PenLineJoin.Round},geometry);
            dc.DrawGeometry(Brushes.White,null,geometry);
        }
        var image=new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private void SetupTaskbarTransport()
    {
        _taskbarPlayIcon=TaskbarGlyph(PlayPath);
        _taskbarPauseIcon=TaskbarGlyph(PausePath);
        void Bind(ThumbButtonInfo button,DrawingImage icon,Action action)
        {
            button.ImageSource=icon;
            button.DismissWhenClicked=false;
            button.Click+=(_,_)=>{
                // The queue or the active player may have changed since hover.
                RefreshTaskbarTransport();
                if(button.IsEnabled)Safe(action);
            };
        }
        Bind(_taskbarPrevious,TaskbarGlyph(PreviousPath),()=>Advance(-1));
        Bind(_taskbarToggle,_taskbarPlayIcon,TogglePlayback);
        Bind(_taskbarNext,TaskbarGlyph(NextPath),()=>Advance(1));
        RefreshTaskbarTransport();
        TaskbarItemInfo=new TaskbarItemInfo
        {
            ThumbButtonInfos=new ThumbButtonInfoCollection{_taskbarPrevious,_taskbarToggle,_taskbarNext}
        };
    }

    private void RefreshTaskbarTransport()
    {
        var live=GameIntegrationEnabled?_link.Current:null;
        bool active=_ready && !_choosingUsageMode && _awaitingGame==null && CanUseMediaKeys &&
            (live==null?_current!=null:live is {Tuned:true,Id:>0});
        bool previous=active && (live!=null || _queue.Count>0);
        bool next=active && (live!=null || _queueIndex+1<_queue.Count || PendingQueueLoad!=null ||
            (DesktopShuffle && (_queue.Count>1 || _queue.Count==1 && _queue[0].Id!=_current?.Id)));
        // The main player's centre button means Cancel during a desktop load.
        // A thumbnail Play click must never cancel an incoming track.
        bool toggle=active && _loadingAudio==null && _resolvingSpotifyAudio==null;
        bool playing=toggle && (live!=null?!live.Paused:_player.IsPlaying);
        var state=(previous,toggle,next,playing,Loc.Code);
        if(_lastTaskbarState==state)return;
        _lastTaskbarState=state;
        _taskbarPrevious.Description=Loc.T("Previous");
        _taskbarToggle.Description=Loc.T(playing?"Pause":"Play");
        _taskbarNext.Description=Loc.T("Next");
        _taskbarToggle.ImageSource=playing?_taskbarPauseIcon:_taskbarPlayIcon;
        _taskbarPrevious.IsEnabled=previous;
        _taskbarToggle.IsEnabled=toggle;
        _taskbarNext.IsEnabled=next;
    }
}
