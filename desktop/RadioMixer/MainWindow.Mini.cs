using System.Windows.Automation;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    private bool _mini;
    private WindowState _fullState;
    private Rect _fullBounds;
    private Point? _miniPosition;
    private Size _fullMinimum;
    private Button _miniPrevious=null!,_miniNext=null!;
    private Button _miniPlay=null!;
    private void SetupMini()
    {
        CompactButton.Content=Icon("picture-in-picture-2",19,"Muted");
        MiniRestore.Content=Icon("maximize-2",15,"Muted");
        MiniClose.Content=Icon("x",17,"Muted");
        MiniMark.Content=Logo(19,"Text");
        RefreshMiniPin();
        MiniShuffle.Click+=(_,_)=>ShuffleClicked();
        static Viewbox Skip(bool next) => Glyph(next?
            "M16 0H13V16H16Z M1 0.6Q0 0 0 1.3V14.7Q0 16 1 15.4L11.4 8.8Q12.5 8 11.4 7.2Z":
            "M0 0H3V16H0Z M15 0.6Q16 0 16 1.3L16 14.7Q16 16 15 15.4L4.6 8.8Q3.5 8 4.6 7.2Z",14,14);
        _miniPrevious=ButtonOf(Skip(false),()=>Advance(-1),Loc.T("Previous"),"Round").SizeTo(30,30).Put(MiniTransport);
        _miniPlay=ButtonOf(PlayIcon(false,13,"Base"),TogglePlayback,Loc.T("Play"),"Round").SizeTo(31,31).Spaced(3,0,3).Put(MiniTransport);
        _miniPlay.Background=BrushFor("Text");
        _miniNext=ButtonOf(Skip(true),()=>Advance(1),Loc.T("Next"),"Round").SizeTo(30,30).Put(MiniTransport);
    }
    private void MiniPinClick(object sender,RoutedEventArgs e)
    {
        if(!_mini)return;
        Store.Prefs.MiniAlwaysOnTop=!Store.Prefs.MiniAlwaysOnTop;
        RefreshMiniPin();
        SaveSoon();
    }
    private void RefreshMiniPin()
    {
        bool pinned=Store.Prefs.MiniAlwaysOnTop;
        Topmost=_mini && pinned;
        MiniPin.Content=Icon("pin",15,pinned?"Signal":"Muted");
        MiniPin.Tip(Loc.T(pinned?"MiniPinOff":"MiniPinOn"));
        AutomationProperties.SetItemStatus(MiniPin,Loc.T(pinned?"On":"Off"));
    }
    private void RefreshMini(string action,bool listening,bool cancel)
    {
        _miniPlay.Content=cancel ? Icon("x",14,"Base") : PlayIcon(listening,13,"Base");
        _miniPlay.Tip(action);
    }
    private void MiniMove(object s,MouseButtonEventArgs e)
    {
        if(e.Handled||e.LeftButton!=MouseButtonState.Pressed||MiniVolume.IsMouseOver||MetadataLinks.IsLink(e.OriginalSource))return;
        if(e.ClickCount==2){ExpandPlayer();return;}
        try{DragMove();}catch(InvalidOperationException){}
    }
    private void CompactClick(object s,RoutedEventArgs e)
    {
        if(_mini){ExpandPlayer();return;}
        if(Store.PrivateProfile && !_api.SignedIn)return;
        if(Overlay.IsVisible)return;
        HideVolumeHint();
        Keyboard.ClearFocus();
        _fullState=WindowState;
        _fullBounds=WindowState==WindowState.Maximized?RestoreBounds:new Rect(Left,Top,ActualWidth,ActualHeight);
        _fullMinimum=new Size(MinWidth,MinHeight);
        _mini=true;
        WindowState=WindowState.Normal;
        Surface.Visibility=Visibility.Collapsed;
        MiniPanel.Visibility=Visibility.Visible;
        MinWidth=0;MinHeight=0;ResizeMode=ResizeMode.NoResize;
        Width=422;Height=143;
        var pos=_miniPosition??new Point(_fullBounds.Right-Width-18,_fullBounds.Bottom-Height-18);
        var screen=SystemParameters.WorkArea;
        if(!_isolated && (pos.X<SystemParameters.VirtualScreenLeft || pos.X+Width>SystemParameters.VirtualScreenLeft+SystemParameters.VirtualScreenWidth ||
            pos.Y<SystemParameters.VirtualScreenTop || pos.Y+Height>SystemParameters.VirtualScreenTop+SystemParameters.VirtualScreenHeight))
            pos=new Point(screen.Right-Width-22,screen.Bottom-Height-22);
        Left=pos.X;Top=pos.Y;
        RefreshMiniPin();
        NowPlaying(true);
        MiniRestore.Focus();
    }
    private void ExpandPlayer()
    {
        if(!_mini)return;
        HideVolumeHint();
        _miniPosition=new Point(Left,Top);
        _mini=false;
        Topmost=false;
        MiniPanel.Visibility=Visibility.Collapsed;
        ResizeMode=ResizeMode.CanResize;
        MinWidth=_fullMinimum.Width;MinHeight=_fullMinimum.Height;
        Width=_fullBounds.Width;Height=_fullBounds.Height;
        Left=_fullBounds.X;Top=_fullBounds.Y;
        WindowState=_fullState;
        Surface.Visibility=Visibility.Visible;
        SetZoom();NowPlaying(true);
        CompactButton.Focus();
    }
}
