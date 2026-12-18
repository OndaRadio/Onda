using System.Windows.Automation;
using static RadioMixer.UI.Kit;

namespace RadioMixer.UI;

// Keep the catalogue item itself, including its type and ID. Identically named
// playlists or an album and its title track must open independently.
internal sealed record SearchResult(Track? Track=null,Mix? Collection=null,SearchArtist? Artist=null,Track? Seed=null)
{
    internal string Title=>Track?.Title??Artist?.Credit.Name??Collection?.Title??"";
    internal bool IsAlbum=>Collection?.Kind==ListKind.Album;
    internal string Id=>Track!=null?"SearchTrack_"+Track.Id:
        Artist!=null?"SearchArtist_"+(Artist.Credit.Id>0?Artist.Credit.Id.ToString():Artist.Credit.Name):
        (IsAlbum?"SearchAlbum_":"SearchPlaylist_")+Collection?.Id;

    internal string Detail
    {
        get
        {
            if(Artist!=null)return Loc.T("Artist");
            if(Track!=null)return Join(Loc.T("Track"),Track.Artist);
            if(Collection is not {} mix)return "";
            if(IsAlbum)return Join(Loc.T("Album"),mix.AlbumArtist?.Name??mix.Description);
            string author=mix.Curator.Length>0?mix.Curator:mix.Kind switch {
                ListKind.Personal or ListKind.Favorites=>"TIDAL",
                ListKind.SpotifyPlaylist or ListKind.SpotifyFavorites=>"Spotify",
                ListKind.Mixer=>"ONDA",_=>""};
            return Join(Loc.T("SearchPlaylist"),author);
        }
    }

    private static string Join(string type,string by)=>string.IsNullOrWhiteSpace(by)?type:type+"  ·  "+by;
}

// The same virtualized, keyboard-accessible row presents mixed results and
// individual album, artist and playlist pages. Only visible covers are loaded.
public sealed class SearchResultRow : Grid
{
    private const int ArtSize=64;
    private readonly ContentControl _art=new(){Width=ArtSize,Height=ArtSize};
    private readonly AlbumArt _photo=new(){Width=ArtSize,Height=ArtSize};
    private readonly Border _artistFallback=Card(Icon("user-round",27,"Muted"),ArtSize/2,"Input").SizeTo(ArtSize,ArtSize);
    private readonly TextBlock _title=Text("",14.5,"Text",660);
    private readonly TextBlock _detail=Text("",13.5,"Muted",530);
    private readonly TextBlock _count=Text("",11,"Muted",650);
    private readonly Border _explicit=Card(Text("E",10,"Base",760),3,"Text");
    private readonly Button _open,_play,_more;
    private MainWindow? _host;
    private MainWindow? Host=>_host??=Window.GetWindow(this) as MainWindow;
    private SearchResult? Result=>DataContext as SearchResult;

    public SearchResultRow()
    {
        Height=84;
        Background=Brushes.Transparent;
        var line=GridOf("* auto").Spaced(8,0,8).Put(this);
        var main=GridOf("64 *");
        _art.Put(main);
        var heading=GridOf("* auto");
        heading.HorizontalAlignment=HorizontalAlignment.Left;
        _title.Put(heading);
        _explicit.Padding=new Thickness(4,1,4,1);
        _explicit.VerticalAlignment=VerticalAlignment.Center;
        _explicit.Spaced(8).Put(heading,1);
        var text=V(heading,_detail.Spaced(0,4),_count.Spaced(0,6)).Spaced(16,0,8).Put(main,1);
        text.VerticalAlignment=VerticalAlignment.Center;
        _open=ButtonOf(main,()=>Open(false),style:"Plain").Put(line);
        _open.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        _open.VerticalContentAlignment=VerticalAlignment.Stretch;
        _open.PreviewKeyDown+=(_,e)=>
        {
            if(Result?.Artist!=null)return;
            if(e.Key==Key.Apps || e.Key==Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                e.Handled=true;
                MenuForResult();
            }
        };
        _play=ButtonOf(Card(PlayIcon(false,17),3,"#95000000").SizeTo(ArtSize,ArtSize),
            ()=>Open(true),Loc.T("Play"),"Plain").SizeTo(ArtSize,ArtSize).Put(line);
        _play.HorizontalAlignment=HorizontalAlignment.Left;
        _play.IsTabStop=false;
        _more=IconButton("ellipsis",Loc.T("Options"),MenuForResult,18,36).Put(line,1);
        _more.IsTabStop=false;
        MouseEnter+=(_,_)=>Cues();
        MouseLeave+=(_,_)=>Cues();
        IsKeyboardFocusWithinChanged+=(_,_)=>Cues();
        PreviewMouseRightButtonUp+=(_,e)=>{
            if(Result?.Artist!=null)return;
            e.Handled=true;
            MenuForResult(AtCursor(this));
        };
        Loaded+=(_,_)=>_host=Window.GetWindow(this) as MainWindow;
        Unloaded+=(_,_)=>_host=null;
        DataContextChanged+=(_,_)=>Bind();
        Cues();
    }

    private void Open(bool play)
    {
        if(Result is {} hit)Host?.OpenSearchResult(hit,play);
    }

    private void MenuForResult()=>MenuForResult(_more);
    private void MenuForResult(MenuAnchor anchor)
    {
        if(Result is {} hit)Host?.SearchResultMenu(hit,anchor);
    }

    private void Cues()
    {
        bool show=Result is { Artist:null } && (IsMouseOver || IsKeyboardFocusWithin && MainWindow.GetKeyboardCues(this));
        _play.Opacity=_more.Opacity=show?1:0;
        _play.IsHitTestVisible=_more.IsHitTestVisible=show;
    }

    private void ShowPhoto(string cover,double radius,bool portrait)
    {
        bool styleChanged=_photo.Radius!=radius || _photo.ArtistPortrait!=portrait;
        _photo.Radius=radius;
        _photo.ArtistPortrait=portrait;
        if(styleChanged && _photo.Cover==cover)_photo.Cover="";
        _photo.Cover=cover;
        if(!ReferenceEquals(_art.Content,_photo))_art.Content=_photo;
    }

    private void Bind()
    {
        if(Result is not {} hit){_photo.Cover="";_art.Content=null;return;}
        _title.Text=hit.Title;
        _detail.Text=hit.Detail;
        _explicit.Visibility=hit.Track?.Explicit==true || hit.Collection?.Explicit==true ? Visibility.Visible:Visibility.Collapsed;
        int total=hit.Collection?.Total??0;
        _count.Text=total>0?Format.Count(total).ToUpper(Loc.Culture):"";
        _count.Visibility=total>0?Visibility.Visible:Visibility.Collapsed;
        switch(hit)
        {
            case { Track:{} song }:
                ShowPhoto(song.Cover,3,false);
                break;
            case { Collection:{ Kind:ListKind.Album } album }:
                string albumCover=Format.CoverKey(album.Cover) is { Length:>0 } c ? c
                    : (album.Covers?.FirstOrDefault(s=>Format.CoverKey(s).Length>0)
                        ?? album.Tracks.FirstOrDefault(t=>Format.CoverKey(t.Cover).Length>0)?.Cover ?? "");
                ShowPhoto(albumCover,2,false);
                break;
            case { Collection:{} mix }:
                _photo.Cover="";
                _art.Content=MainWindow.SearchCollectionArt(mix,ArtSize);
                break;
            case { Artist.Portrait.Length:>0 }:
                ShowPhoto(hit.Artist.Portrait,ArtSize/2.0,true);
                break;
            default:
                _photo.Cover="";
                if(!ReferenceEquals(_art.Content,_artistFallback))_art.Content=_artistFallback;
                break;
        }
        _more.Visibility=_play.Visibility=hit.Artist==null?Visibility.Visible:Visibility.Collapsed;
        _open.Tip(hit.Title+" · "+hit.Detail);
        AutomationProperties.SetAutomationId(_open,hit.Id);
        AutomationProperties.SetHelpText(_more,hit.Title);
        AutomationProperties.SetHelpText(_play,hit.Title);
        Cues();
    }
}
