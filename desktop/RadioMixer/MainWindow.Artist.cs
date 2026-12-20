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
    private const double ArtistTrackScrollThreshold=320;
    private const int MaxArtistTrackAutoFills=2;

    private sealed class ArtistView(ArtistCredit credit,Track? seed,List<Track> local,string portrait)
    {
        public ArtistCredit Credit {get;}=credit;
        public Track? Seed {get;}=seed;
        public string Portrait {get;}=portrait;
        public List<Track> Local {get;}=local;
        public ArtistCatalog? Catalog {get;set;}
        public bool Releases {get;set;}
        public int Shown {get;set;}=ArtistReleaseBatch;
        public bool LoadingMore {get;set;}
        public bool MoreFailed {get;set;}
        public int LoadMoreSerial {get;set;}
        public int RenderGeneration {get;set;}
        public int TrackAutoFillCount {get;set;}
        public int TrackEmptyBatches {get;set;}
        public TextBlock? DetailText {get;set;}
        public Grid? FooterHost {get;set;}
        public ListBox? RenderedTrackList {get;set;}
        public HashSet<long> RenderedTrackIds {get;}=[];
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
        view.LoadMoreSerial++;
        view.LoadingMore=false;
        view.MoreFailed=false;
        if(view.Catalog!=null || Store.InvalidConfig || !_api.CanSearchArtists || (Store.RequiresProfile && !_api.SignedIn))
        {
            DrawArtist(view);
            return;
        }
        LoadArtist(view);
    }

    private List<Track> AvailableArtistTracks(ArtistView view)
    {
        var tracks=view.Catalog?.Top.Where(IsTrackAvailable).ToList()??[];
        return tracks.Count>0?tracks:view.Local.Where(IsTrackAvailable).ToList();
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
            try { catalog=await ArtistCatalog.Load(api,view.Credit,view.Seed,ct,IsTrackAvailable); }
            catch(Exception ex) when(ArtistCatalog.Unavailable(ex)) { }
            if(ct.IsCancellationRequested || _shutting || _page!=Page.Artist || _artistView!=view ||
                _profileRevision!=revision || api!=_api)return;
            if(catalog!=null)ObserveCatalogTracks(catalog.InitialObserved.Count>0?catalog.InitialObserved:catalog.Top);
            view.Catalog=catalog;
            view.LoadMoreSerial++;
            view.LoadingMore=false;
            view.MoreFailed=false;
            view.TrackAutoFillCount=0;
            view.TrackEmptyBatches=0;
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
        view.RenderedTrackList=null;
        view.RenderedTrackIds.Clear();
        int generation=++view.RenderGeneration;

        var page=GridOf("*","auto auto * auto");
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
        var detail=Text("",12.5,"Muted");
        AutomationProperties.SetAutomationId(detail,"ArtistSubtitle");
        if(failed)detail.TextWrapping=TextWrapping.Wrap;
        view.DetailText=detail;
        UpdateArtistSubtitle(view,tracks,loading,failed);
        var identity=V(label,name,detail);
        identity.VerticalAlignment=VerticalAlignment.Center;
        identity.Spaced(16,0,16).Put(top,1);
        var actions=H().Put(top,2);
        actions.HorizontalAlignment=HorizontalAlignment.Left;
        if(tracks.Count>0)
        {
            void BeginArtist(bool shuffle)
            {
                var current=AvailableArtistTracks(view);
                if(current.Count==0)return;
                var first=shuffle?PickShuffleStart(current,null):current[0];
                if((!GameIntegrationEnabled || !_link.Connected) && Store.Prefs.Shuffle!=shuffle){Store.Prefs.Shuffle=shuffle;SaveSoon();UpdateOrder();}
                StartFrom(first,current,shuffle);
            }
            var playBtn=PlaylistPill(PlayCaption,()=>BeginArtist(false),NeedsPlaybackConsent?"arrow-up-right":"play",true).Put(actions);
            AutomationProperties.SetAutomationId(playBtn,"ArtistPlay");
            var shuffleBtn=PlaylistPill(Loc.T("Shuffle"),()=>BeginArtist(true),"shuffle").Spaced(8).Put(actions);
            AutomationProperties.SetAutomationId(shuffleBtn,"ArtistShuffle");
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

        var footer=GridOf().Put(page,0,3);
        view.FooterHost=footer;

        if(!view.Releases)
        {
            TrackTable(page,tracks,Loc.T("NoLocalTracks"),2);
            view.RenderedTrackList=_trackList;
            foreach(var song in _visibleTracks)view.RenderedTrackIds.Add(song.Id);
            if(_trackList is {} table)
            {
                AttachArtistTracksInfiniteScroll(table,view,generation);
                _=Dispatcher.InvokeAsync(()=>
                {
                    if(!_shutting && _page==Page.Artist && _artistView==view && !view.Releases &&
                        generation==view.RenderGeneration && ReferenceEquals(table,_trackList))
                        CheckArtistTracksViewport(view,FindScroll(table),generation,userScrolled:false);
                },System.Windows.Threading.DispatcherPriority.Loaded);
            }
            UpdateArtistFooter(view);
        }
        else if(releases.Count==0)
        {
            footer.Visibility=Visibility.Collapsed;
            Empty(loading?Loc.T("Loading"):Loc.T("NoLocalAlbums"),view.Credit.Name,"disc-3").Put(page,0,2);
        }
        else
        {
            footer.Visibility=Visibility.Collapsed;
            ArtistReleases(view,releases).Put(page,0,2);
        }
        OtherView.Content=page;
    }

    private void UpdateArtistSubtitle(ArtistView view,IReadOnlyList<Track> tracks,bool loading=false,bool failed=false)
    {
        if(view.DetailText is not {} detail)return;
        string subtitle=loading?Loc.T("SearchingTheCatalog"):failed?Loc.T("ShowingTracksAvailableOnThisPc"):Format.Count(tracks.Count);
        if(!loading && !failed && PlaylistTime(tracks) is {Length:>0} runningTime)
            subtitle+="  ·  "+runningTime;
        detail.Text=subtitle;
    }

    private void UpdateArtistFooter(ArtistView view)
    {
        if(view!=_artistView || view.FooterHost is not {} footer)return;
        footer.Children.Clear();
        if(view.Releases || view.RenderedTrackList is not { Items.Count: >0 })
        {
            footer.Visibility=Visibility.Collapsed;
            return;
        }
        if(view.LoadingMore)
        {
            var loading=H(Icon("loader",13,"Muted"),Text(Loc.T("Loading"),12,"Muted",500).Spaced(6));
            loading.HorizontalAlignment=HorizontalAlignment.Center;
            loading.Spaced(0,6,0,2).Put(footer);
            AutomationProperties.SetAutomationId(loading,"ArtistTracksLoadingMore");
            footer.Visibility=Visibility.Visible;
            return;
        }
        if(view.MoreFailed && view.Catalog?.HasMoreTracks==true)
        {
            var retry=ActionButton(Loc.T("Retry"),()=>
            {
                if(view!=_artistView || _page!=Page.Artist)return;
                view.TrackEmptyBatches=0;
                LoadMoreArtistTracks(view);
            },"refresh-cw","Input",28);
            AutomationProperties.SetAutomationId(retry,"ArtistTracksRetry");
            var bar=H(Icon("cloud-off",13,"Muted"),
                Text(Loc.T("CheckYourConnectionOrTryAgain"),12,"Muted",500).Spaced(6,0,10,0),retry);
            bar.HorizontalAlignment=HorizontalAlignment.Center;
            bar.Spaced(0,6,0,2).Put(footer);
            footer.Visibility=Visibility.Visible;
            return;
        }
        footer.Visibility=Visibility.Collapsed;
    }

    private void AttachArtistTracksInfiniteScroll(ListBox table,ArtistView view,int generation)
    {
        ScrollViewer? viewer=null;
        table.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler((_,e)=>
        {
            if(e.OriginalSource is not ScrollViewer sv)return;
            viewer=sv;
            if(e.VerticalChange<0)return;
            CheckArtistTracksViewport(view,sv,generation,userScrolled:e.VerticalChange>0);
        }));
        table.SizeChanged+=(_,_)=>
        {
            viewer??=FindScroll(table);
            if(viewer!=null)CheckArtistTracksViewport(view,viewer,generation,userScrolled:false);
        };
        table.Loaded+=(_,_)=>
        {
            viewer??=FindScroll(table);
            if(viewer!=null)CheckArtistTracksViewport(view,viewer,generation,userScrolled:false);
        };
    }

    private void CheckArtistTracksViewport(ArtistView view,ScrollViewer? viewer,int generation,bool userScrolled)
    {
        if(viewer==null || _shutting || _page!=Page.Artist || _artistView!=view || view.Releases)return;
        if(generation!=view.RenderGeneration)return;
        if(view.LoadingMore || view.MoreFailed)return;
        if(view.Catalog is not { HasMoreTracks: true })return;
        if(Store.InvalidConfig || !_api.CanSearchArtists || (Store.RequiresProfile && !_api.SignedIn))return;
        if(viewer.ViewportHeight<=0 || viewer.ExtentHeight<=0)return;

        if(userScrolled)
        {
            view.TrackAutoFillCount=0;
            view.TrackEmptyBatches=0;
        }
        else if(view.TrackEmptyBatches>=2)
        {
            return;
        }

        bool shortViewport=viewer.ScrollableHeight<=0 ||
            viewer.VerticalOffset<=0 && viewer.ExtentHeight<=viewer.ViewportHeight+ArtistTrackScrollThreshold;
        if(shortViewport && !userScrolled)
        {
            if(view.TrackAutoFillCount>=MaxArtistTrackAutoFills)return;
            view.TrackAutoFillCount++;
        }
        else if(viewer.VerticalOffset+viewer.ViewportHeight<viewer.ExtentHeight-ArtistTrackScrollThreshold)
        {
            return;
        }

        LoadMoreArtistTracks(view);
    }

    private void LoadMoreArtistTracks(ArtistView view)
    {
        if(_shutting || _page!=Page.Artist || _artistView!=view || view.LoadingMore)return;
        if(view.Catalog is not { HasMoreTracks: true } catalog)return;
        if(Store.InvalidConfig || !_api.CanSearchArtists || (Store.RequiresProfile && !_api.SignedIn))return;

        var ct=PageToken();
        var api=_api;
        var revision=_profileRevision;
        int generation=view.RenderGeneration;
        int serial=++view.LoadMoreSerial;
        view.LoadingMore=true;
        view.MoreFailed=false;
        UpdateArtistFooter(view);

        Run(async()=>
        {
            ArtistTracksBatch? batch=null;
            bool failed=false;
            try
            {
                batch=await catalog.LoadMoreAsync(api,ct,IsTrackAvailable);
            }
            catch(Exception ex) when(ArtistCatalog.Unavailable(ex))
            {
                failed=!ct.IsCancellationRequested;
            }
            finally
            {
                if(!_shutting && view.LoadMoreSerial==serial)view.LoadingMore=false;
            }

            if(ct.IsCancellationRequested || _shutting || _page!=Page.Artist || _artistView!=view ||
                _profileRevision!=revision || api!=_api || view.Catalog!=catalog || view.LoadMoreSerial!=serial)
                return;

            if(failed || batch==null)
            {
                view.MoreFailed=true;
                UpdateArtistFooter(view);
                return;
            }

            view.MoreFailed=false;
            if(batch.RawObserved.Count>0)ObserveCatalogTracks(batch.RawObserved);
            AppendArtistTracks(view,batch.Added,generation);
        });
    }

    private void AppendArtistTracks(ArtistView view,IReadOnlyList<Track> newlyAdded,int generation)
    {
        if(_shutting || _page!=Page.Artist || _artistView!=view)return;
        if(view.Releases)
        {
            UpdateArtistSubtitle(view,AvailableArtistTracks(view));
            UpdateArtistFooter(view);
            return;
        }
        if(view.RenderedTrackList is not {} table || !ReferenceEquals(table,_trackList) ||
            table.ItemsSource is not ObservableCollection<TrackItem> rows)
        {
            if(AvailableArtistTracks(view).Count>0)DrawArtist(view);
            else UpdateArtistFooter(view);
            return;
        }

        int added=0;
        foreach(var song in newlyAdded)
        {
            if(!IsTrackAvailable(song) || !view.RenderedTrackIds.Add(song.Id))continue;
            _visibleTracks.Add(song);
            rows.Add(new TrackItem(song,rows.Count+1,song.Id==_current?.Id,IsSaved(song),CanFavorite));
            added++;
        }

        if(added>0)
        {
            view.TrackEmptyBatches=0;
            UpdateArtistSubtitle(view,_visibleTracks);
            if(SelectionBar.IsVisible)UpdateSelectionBar();
        }
        else if(!view.MoreFailed)
        {
            view.TrackEmptyBatches++;
        }

        UpdateArtistFooter(view);
        if(!view.MoreFailed && view.Catalog?.HasMoreTracks==true)
        {
            _=Dispatcher.InvokeAsync(()=>
            {
                if(!_shutting && _page==Page.Artist && _artistView==view && !view.Releases &&
                    generation==view.RenderGeneration && ReferenceEquals(table,_trackList))
                    CheckArtistTracksViewport(view,FindScroll(table),generation,userScrolled:false);
            },System.Windows.Threading.DispatcherPriority.Loaded);
        }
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
