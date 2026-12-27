using System.ComponentModel;
using static RadioMixer.UI.Kit;
namespace RadioMixer.UI;
internal sealed class TrackItem(Track item,int index,bool playing,bool saved=false,bool showHeart=false,bool showDate=false) : INotifyPropertyChanged
{
    public Track Item { get; }=item;
    public int Index { get; private set; }=index;
    public bool Playing { get; private set; }=playing;
    public bool Saved { get; private set; }=saved;
    public bool ShowHeart { get; private set; }=showHeart && !item.IsLocal;
    public bool ShowDate { get; }=showDate;
    public string DateLabel=>Loc.AddedDate(Item.AddedAt);
    public string DateTip=>Loc.AddedDateTip(Item.AddedAt);
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void SetIndex(int index)
    {
        if(Index==index)return;
        Index=index;
        PropertyChanged?.Invoke(this,new(nameof(Index)));
    }
    public void ShowPlaying(long? id)
    {
        bool next=Item.Id==id;
        if(next==Playing)return;
        Playing=next;
        PropertyChanged?.Invoke(this,new(nameof(Playing)));
    }
    public void UpdateHeart(bool saved,bool showHeart)
    {
        if(Item.IsLocal)showHeart=false;
        if(Saved!=saved)
        {
            Saved=saved;
            PropertyChanged?.Invoke(this,new(nameof(Saved)));
        }
        if(ShowHeart!=showHeart)
        {
            ShowHeart=showHeart;
            PropertyChanged?.Invoke(this,new(nameof(ShowHeart)));
        }
    }
    public string Quality=>Item.IsLocal ? Item.Quality : Format.Quality(Item.Quality) is {Length:>0} label ? label : "—";
}
public partial class TrackRow: UserControl
{
    private MainWindow? _host;
    private MainWindow? Host=>_host??=Window.GetWindow(this) as MainWindow;
    private TrackItem? _bound;
    private FrameworkElement? _heartOutline,_heartFilled;
    public TrackRow()
    {
        InitializeComponent();
        PlayTrack.Content=PlayIcon(false,13);
        PlayingIcon.Content=Icon("audio-lines",16,"Signal");
        Add.Content=Icon("plus",18,"#9A9A9A");
        More.Content=Icon("ellipsis",18,"#E5E5E5");
        RowRoot.DensityChanged+=FitCredits;
        FitCredits();
        Loaded+=(_,_)=>_host=Window.GetWindow(this) as MainWindow;
        Unloaded+=(_,_)=>_host=null;
        DataContextChanged+=OnContextChanged;
    }
    private void FitCredits()
    {
        bool compact=RowRoot.Stacked;
        int gap=RowRoot.Narrow ? 12 : 18;
        Grid.SetColumn(ArtistCell,compact?2:3);
        RowArtist.FontSize=compact?12.5:13.5;
        RowTitle.Spaced(0,0,gap,compact?18:0);
        RowArtist.Spaced(0,compact?18:0,gap);
        RowAlbum.Spaced(0,0,gap);
        AlbumCell.Visibility=RowRoot.AlbumVisible?Visibility.Visible:Visibility.Collapsed;
        RowQuality.Visibility=RowRoot.QualityVisible?Visibility.Visible:Visibility.Collapsed;
    }
    private void OnContextChanged(object sender,DependencyPropertyChangedEventArgs e)
    {
        // A sorted page can reuse TrackItems while WPF discards the old
        // containers without changing their DataContext. A direct event
        // subscription would retain the controls from every previous page.
        if(_bound!=null)PropertyChangedEventManager.RemoveHandler(_bound,OnItemChanged,string.Empty);
        _bound=DataContext as TrackItem;
        if(_bound!=null)PropertyChangedEventManager.AddHandler(_bound,OnItemChanged,string.Empty);
        RowRoot.ShowDate=_bound?.ShowDate==true;
        bool local=_bound?.Item.IsLocal==true;
        bool missing=local && _bound!.Item.Unavailable;
        RowRoot.Opacity=missing ? .52 : 1;
        Add.IsEnabled=PlayTrack.IsEnabled=!missing;
        if(missing)RowTitle.ToolTip=Loc.T("LocalTrackMissing");
        else RowTitle.SetBinding(ToolTipProperty,"Item.Title");
        Add.Content=Icon(local?"list-plus":"plus",18,"#9A9A9A");
        Add.Tip(Loc.T(local?"LocalAddToQueue":"AddToPlaylist"));
        System.Windows.Automation.AutomationProperties.SetName(Add,Loc.T(local?"LocalAddToQueue":"AddToPlaylist"));
        RowDate.Visibility=RowRoot.ShowDate?Visibility.Visible:Visibility.Collapsed;
        MetadataLinks.Artists(RowArtist,_bound?.Item,"",(credit,t)=>Host?.ShowArtist(credit,t),false);
        if(missing)RowArtist.Text=Loc.T("LocalUnavailable");
        MetadataLinks.Album(RowAlbum,_bound?.Item,"",t=>Host?.ShowTrackAlbum(t),false);
        RenderHeart();
    }
    private void OnItemChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName is nameof(TrackItem.Saved) or nameof(TrackItem.ShowHeart))RenderHeart();
    }
    private void RenderHeart()
    {
        // Keep the persistent action at the far edge even on profiles
        // without TIDAL favourites. Recycled containers can switch profiles.
        bool showHeart=_bound?.ShowHeart==true;
        Grid.SetColumn(More,showHeart?8:9);
        Grid.SetColumn(Add,showHeart?9:10);
        if(!showHeart || _bound==null)
        {
            Heart.Visibility=Visibility.Collapsed;
            return;
        }
        Heart.Visibility=Visibility.Visible;
        // A virtualized row is reused many times during a long scroll.
        Heart.Content=_bound.Saved
            ? (_heartFilled??=Glyph("M12 21L3 12C-3 5 6 -1 12 5C18 -1 27 5 21 12Z",15,14,"#FFFFFF"))
            : (_heartOutline??=Icon("heart",16,"#9A9A9A"));
        Heart.Tip(Host?.FavoriteTooltip(_bound.Saved) ?? Loc.T(_bound.Saved?"RemoveFromTidalFavorites":"SaveToTidalFavorites"));
    }
    private void TrackPressed(object sender,MouseButtonEventArgs e)
    {
        if(MetadataLinks.IsLink(e.OriginalSource))return;
        if(e.ClickCount==2 && DataContext is TrackItem t){Host?.FromList(t.Item);e.Handled=true;}
    }
    private void Play(object s,RoutedEventArgs e){if(DataContext is TrackItem t)Host?.FromList(t.Item);}
    private void ToggleHeart(object s,RoutedEventArgs e){if(DataContext is TrackItem t)Host?.ToggleRowFavorite(t.Item);}
    private void Plus(object s,RoutedEventArgs e){if(DataContext is TrackItem t)Host?.AddTrackSelection(t.Item);}
    private void Options(object s,RoutedEventArgs e){if(DataContext is TrackItem t)Host?.TrackMenu(More,t.Item);}
    private void OptionsPressed(object s,MouseButtonEventArgs e){if(DataContext is TrackItem t){Host?.TrackMenu(AtCursor(RowRoot),t.Item);e.Handled=true;}}
}
