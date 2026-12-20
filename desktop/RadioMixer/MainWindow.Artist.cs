using System.Windows.Automation;
using UniformGrid=System.Windows.Controls.Primitives.UniformGrid;
using System.Windows.Data;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private const int ArtistReleaseBatch=48;
    private const double ArtistReleaseScrollThreshold=320;

    private sealed class ArtistView(ArtistCredit credit,Track? seed,List<Track> local,string portrait)
    {
        public ArtistCredit Credit {get;}=credit;
        public Track? Seed {get;}=seed;
        public string Portrait {get;}=portrait;
        public List<Track> Local {get;}=local;
        public ArtistCatalog? Catalog {get;set;}
        public bool Releases {get;set;}
        public int Shown {get;set;}=ArtistReleaseBatch;
    }

    private ArtistView? _artistView;

    internal void ShowArtist(ArtistCredit credit,Track seed)=>OpenArtist(credit,seed,"");

    private void OpenArtist(ArtistCredit credit,Track? seed,string portrait)
    {
        if(string.IsNullOrWhiteSpace(credit.Name))return;
        ExpandPlayer();
        if(_page==Page.Artist && _artistView?.Credit.Matches(credit)==true)return;
        var source=Store.History.Concat(_queue).Concat(Store.Tracks.Values);
        if(seed!=null)source=source.Prepend(seed);
        var local=source
            .Where(t=>t.Artist.Contains(credit.Name,StringComparison.OrdinalIgnoreCase) && t.Artists().Any(credit.Matches))
            .Where(IsTrackAvailable).DistinctBy(t=>t.Id).Take(1000).ToList();
        OpenArtistPage(new(credit,seed,local,portrait));
    }

    private void OpenArtistPage(ArtistView view)
    {
        NavigateCore(Page.Artist,null);
        if(_page!=Page.Artist)return;
        _activeList=null;
        _artistView=view;
        if(view.Catalog!=null || Store.InvalidConfig || !_api.CanSearchArtists || (Store.RequiresProfile && !_api.SignedIn))
        {
            DrawArtist(view);
            return;
        }
        LoadArtist(view);
    }

    private void LoadArtist(ArtistView view)
    {
        var ct=PageToken();
        var api=_api;
        var revision=_profileRevision;
        DrawArtist(view,loading:true);
        Run(async()=>
        {
            ArtistCatalog? catalog=null;
            try { catalog=await ArtistCatalog.Load(api,view.Credit,view.Seed,ct); }
            catch(Exception ex) when(ArtistCatalog.Unavailable(ex)) { }
            if(ct.IsCancellationRequested || _shutting || _page!=Page.Artist || _artistView!=view ||
                _profileRevision!=revision || api!=_api)return;
            if(catalog!=null)ObserveCatalogTracks(catalog.Top);
            view.Catalog=catalog;
            DrawArtist(view,failed:catalog==null);
        });
    }

    private void DrawArtist(ArtistView view,bool loading=false,bool failed=false)
    {
        var catalog=view.Catalog;
        var local=view.Local.Where(IsTrackAvailable).ToList();
        var tracks=catalog?.Top.Where(IsTrackAvailable).ToList()??[];
        if(tracks.Count==0)tracks=local;
        var catalogReleases=(catalog?.Releases??[]).Where(m=>!m.SpatialOnly && !m.Unavailable).DistinctBy(m=>m.Id).ToList();
        var coveredLocalIds=catalogReleases.Select(m=>m.Id).ToHashSet(StringComparer.Ordinal);
        var coveredLocalTitles=catalogReleases
            .Select(m=>ArtistCatalog.NormalizeReleaseKeyText(m.Title))
            .Where(k=>k.Length>0)
            .ToHashSet(StringComparer.Ordinal);
        var extraLocal=LocalAlbums(local)
            .Where(m=>!m.SpatialOnly && !m.Unavailable &&
                coveredLocalIds.Add(m.Id) &&
                (ArtistCatalog.NormalizeReleaseKeyText(m.Title) is not {Length:>0} key || coveredLocalTitles.Add(key)));
        var releases=catalogReleases.Concat(extraLocal).ToList();
        _visibleTracks=[];_trackList=null;
        var page=GridOf("*","auto auto *");
        var top=GridOf("auto * auto","auto auto").Spaced(0,0,0,10).Put(page);
        string portrait=catalog?.Portrait is { Length:>0 } picture?picture:view.Portrait;
        FrameworkElement photo=portrait.Length>0
            ?new AlbumArt(portrait,84,42){ArtistPortrait=true}
            :Card(Icon("user-round",34,"Muted"),42,"Input").SizeTo(84,84);
        photo.VerticalAlignment=VerticalAlignment.Center;
        photo.Put(top);
        var label=Text(Loc.T("Artist").ToUpper(Loc.Culture),10.5,"Signal",700);
        var name=Text(view.Credit.Name,30,"Text",750).Spaced(0,2,0,3);
        name.ToolTip=view.Credit.Name;
        var subtitle=loading?Loc.T("SearchingTheCatalog"):failed?Loc.T("ShowingTracksAvailableOnThisPc"):Format.Count(tracks.Count);
        if(!loading && !failed && PlaylistTime(tracks) is {Length:>0} runningTime)
            subtitle+="  ·  "+runningTime;
        var detail=Text(subtitle,12.5,"Muted");
        if(failed)detail.TextWrapping=TextWrapping.Wrap;
        var identity=V(label,name,detail);
        identity.VerticalAlignment=VerticalAlignment.Center;
        identity.Spaced(16,0,16).Put(top,1);
        var actions=H().Put(top,2);
        actions.HorizontalAlignment=HorizontalAlignment.Left;
        if(tracks.Count>0)
        {
            PlaylistPill(PlayCaption,()=>StartFrom(tracks[0],tracks,false),NeedsPlaybackConsent?"arrow-up-right":"play",true).Put(actions);
            PlaylistPill(Loc.T("Shuffle"),()=>StartFrom(PickShuffleStart(tracks,null),tracks,true),"shuffle").Spaced(8).Put(actions);
        }
        if(failed)IconButton("refresh-cw",Loc.T("Retry"),()=>LoadArtist(view)).Spaced(tracks.Count>0?8:0).Put(actions);
        // Use the translated buttons' measured width and the space between the
        // two side panels. A long playback label must not crowd out the artist.
        top.SizeChanged+=(_,e)=>
        {
            if(!e.WidthChanged || e.NewSize.Width<=0)return;
            bool compact=e.NewSize.Width<780;
            photo.Width=photo.Height=compact?72:84;
            name.FontSize=compact?26:30;
            bool stack=e.NewSize.Width-photo.Width-32-actions.DesiredSize.Width<(failed?320:220);
            Grid.SetColumn(actions,stack?0:2);
            Grid.SetColumnSpan(actions,stack?3:1);
            Grid.SetRow(actions,stack?1:0);
            actions.Spaced(0,stack?10:0);
        };

        var tabs=GridOf("auto auto *","37").Spaced(0,0,0,view.Releases?14:3).Put(page,0,1);
        Line(1,"Subtle").Put(tabs,0,0,3).VerticalAlignment=VerticalAlignment.Bottom;
        void Tab(int column,string text,bool albums)
        {
            bool active=view.Releases==albums;
            var content=GridOf("*","* 2");
            Text(text,13.5,active?"Text":"Muted",650).Put(content);
            if(active)Card(null,1,"Signal").Put(content,0,1);
            var button=ButtonOf(content,()=>
            {
                if(active || view!=_artistView)return;
                view.Releases=albums;
                DrawArtist(view,loading,failed);
            },text,"Plain");
            button.VerticalContentAlignment=VerticalAlignment.Stretch;
            AutomationProperties.SetAutomationId(button,albums?"ArtistReleases":"ArtistTracks");
            AutomationProperties.SetName(button,text);
            button.Spaced(0,0,22).Put(tabs,column);
        }
        Tab(0,Loc.T(catalog?.Top.Count>0?"PopularTracks":"Tracks"),false);
        Tab(1,Loc.T("AlbumsAndSingles")+(releases.Count>0?"  ·  "+releases.Count.ToString("N0",Loc.Culture):""),true);
        if(!view.Releases)TrackTable(page,tracks,Loc.T("NoLocalTracks"),2);
        else if(releases.Count==0)
            Empty(loading?Loc.T("Loading"):Loc.T("NoLocalAlbums"),view.Credit.Name,"disc-3").Put(page,0,2);
        else ArtistReleases(view,releases).Put(page,0,2);
        OtherView.Content=page;
    }

    private ScrollViewer ArtistReleases(ArtistView view,List<Mix> releases)
    {
        var grid=new UniformGrid { Columns=5 };
        var body=V(grid);
        var scroller=Scroll(body);
        // Measure the actual viewport after the scrollbar has taken its space.
        grid.SizeChanged+=(_,e)=>
        {
            if(e.WidthChanged)grid.Columns=Math.Clamp((int)Math.Round(e.NewSize.Width/158),2,14);
        };
        bool appending=false;
        void Append()
        {
            if(appending)return;
            appending=true;
            try
            {
                int target=Math.Min(releases.Count,Math.Max(view.Shown,ArtistReleaseBatch));
                for(int i=grid.Children.Count;i<target;i++)
                {
                    var release=releases[i];
                    var art=new AlbumArt(release.Cover,corner:5);
                    art.SetBinding(HeightProperty,new Binding(nameof(ActualWidth)){Source=art});
                    var title=Text(release.Title,13.5,"Text",650).Spaced(0,7,0,3);
                    var caption=release.Total>0?Format.Count(release.Total):view.Credit.Name;
                    var card=ButtonOf(V(art,title,Text(caption,12,"Muted")),()=>OpenList(release),
                        release.Title+" · "+caption,"Plain");
                    card.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                    card.VerticalContentAlignment=VerticalAlignment.Top;
                    AutomationProperties.SetName(card,Loc.T("OpenAlbum")+" · "+release.Title);
                    card.Spaced(0,0,14,17).Put(grid);
                }
                view.Shown=grid.Children.Count;
            }
            finally{appending=false;}
        }
        void MaybeLoadMore()
        {
            if(appending || _shutting || _page!=Page.Artist || view!=_artistView || !view.Releases)return;
            if(grid.Children.Count>=releases.Count)return;
            if(scroller.ViewportHeight<=0)return;
            if(scroller.VerticalOffset+scroller.ViewportHeight<scroller.ExtentHeight-ArtistReleaseScrollThreshold)return;
            view.Shown=Math.Min(releases.Count,grid.Children.Count+ArtistReleaseBatch);
            Append();
        }
        scroller.ScrollChanged+=(_,e)=>
        {
            if(e.VerticalChange<0)return;
            MaybeLoadMore();
        };
        scroller.SizeChanged+=(_,_)=>MaybeLoadMore();
        scroller.Loaded+=(_,_)=>MaybeLoadMore();
        Append();
        return scroller;
    }
}
