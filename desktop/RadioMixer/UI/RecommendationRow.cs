using System.ComponentModel;
using System.Windows.Automation;
using static RadioMixer.UI.Kit;

namespace RadioMixer.UI;

// The Home excerpt and full ONDA Radio list use the same keyboard and pointer actions.
public sealed class RecommendationRow : Grid
{
    internal const int RowHeight=55,TwoColumnWidth=850;
    private readonly AlbumArt _cover=new("",40,3);
    private readonly Border _cue=Card(PlayIcon(false,13),3,"#98000000").SizeTo(40,40);
    private readonly Border _hover=Card(null,4,"#202020");
    private readonly TextBlock _title=Text("",15,"Text",600);
    private readonly TextBlock _credit=Text("",13.5,"Muted",470);
    private readonly TextBlock _duration=Text("",13.5,"Muted",500);
    private readonly Button _play;
    private readonly Button _favorite;
    private readonly Button _more;
    private readonly StackPanel _tools;
    private readonly StackPanel _badges=H();
    private TrackItem? _track;
    private MainWindow? Host=>Window.GetWindow(this) as MainWindow;

    public RecommendationRow()
    {
        Height=RowHeight;
        Background=Brushes.Transparent;
        _hover.Spaced(-8,0,0).Put(this);
        _hover.IsHitTestVisible=false;
        var line=GridOf("* auto").Put(this);
        var main=GridOf("40 * auto");
        _cover.Put(main);
        _cue.Put(main);
        var heading=GridOf("* auto");
        heading.HorizontalAlignment=HorizontalAlignment.Left;
        _title.Put(heading);
        _badges.Put(heading,1);
        V(heading,_credit.Spaced(0,4)).Spaced(14,0,12).Put(main,1).VerticalAlignment=VerticalAlignment.Center;
        _duration.Put(main,2).Typography.NumeralAlignment=FontNumeralAlignment.Tabular;
        _play=ButtonOf(main,()=>{if(_track!=null)Host?.PlayRecommendation(_track.Item);},style:"Plain").Put(line);
        _play.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        _play.VerticalContentAlignment=VerticalAlignment.Stretch;
        _favorite=IconButton("heart",Loc.T("SaveToTidalFavorites"),()=>{if(_track!=null)Host?.ToggleRowFavorite(_track.Item);},16,34);
        _more=IconButton("ellipsis",Loc.T("TrackOptions"),ShowMenu,18,34);
        _tools=H(_favorite,_more).Spaced(12,0,6).Put(line,1);
        MouseEnter+=(_,_)=>Cues();
        MouseLeave+=(_,_)=>Cues();
        IsKeyboardFocusWithinChanged+=(_,_)=>Cues();
        PreviewMouseRightButtonUp+=(_,e)=>{e.Handled=true;ShowMenu(AtCursor(this));};
        KeyDown+=(_,e)=>{
            if(e.Key!=Key.Apps && !(e.Key==Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))return;
            e.Handled=true;ShowMenu();
        };
        DataContextChanged+=(_,_)=>Bind();
        Cues();
    }

    private void ShowMenu()=>ShowMenu(_more);
    private void ShowMenu(MenuAnchor anchor)
    {
        if(_track!=null)Host?.TrackMenu(anchor,_track.Item,false);
    }

    private void Cues()
    {
        bool show=IsMouseOver || IsKeyboardFocusWithin && MainWindow.GetKeyboardCues(this);
        _hover.Opacity=_cue.Opacity=_tools.Opacity=show?1:0;
        _tools.IsHitTestVisible=show;
    }

    private void Bind()
    {
        if(_track!=null)PropertyChangedEventManager.RemoveHandler(_track,Changed,string.Empty);
        _track=DataContext as TrackItem;
        if(_track==null)return;
        PropertyChangedEventManager.AddHandler(_track,Changed,string.Empty);
        var song=_track.Item;
        _cover.Cover=song.Cover;
        _title.Text=song.Title;
        _credit.Text=song.ReleaseYear>0 ? string.Join("  •  ",new[]{song.Artist,song.ReleaseYear.ToString()}.Where(s=>s.Length>0)) : song.Artist;
        _duration.Text=song.Length;
        _badges.Children.Clear();
        void Badge(string text)
        {
            var label=Text(text,10,"Muted",760);
            var box=Card(label,3,"#212121").Spaced(7).Put(_badges);
            box.Padding=new Thickness(5,1,5,2);
        }
        if(song.Explicit)Badge("E");
        if(song.Quality is "FLAC" or "LOSSLESS" or "HI_RES_LOSSLESS" or "HIRES_LOSSLESS")Badge("FLAC");
        _play.Tip(string.Join(" · ",new[]{Loc.T("Play"),song.Title,_credit.Text}.Where(s=>s.Length>0)));
        AutomationProperties.SetHelpText(_more,song.Title);
        AutomationProperties.SetHelpText(_favorite,song.Title);
        Paint();
    }

    private void Changed(object? sender,PropertyChangedEventArgs e)=>Paint();
    private void Paint()
    {
        if(_track==null)return;
        _title.Foreground=BrushFor(_track.Playing?"Signal":"Text");
        _favorite.Visibility=_track.ShowHeart?Visibility.Visible:Visibility.Collapsed;
        if(!_track.ShowHeart)return;
        _favorite.Content=_track.Saved?Glyph("M12 21L3 12C-3 5 6 -1 12 5C18 -1 27 5 21 12Z",16,16):Icon("heart",16,"Muted");
        _favorite.Tip(Host?.FavoriteTooltip(_track.Saved) ?? Loc.T(_track.Saved?"RemoveFromTidalFavorites":"SaveToTidalFavorites"));
    }
}
