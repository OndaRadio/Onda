using System.Windows.Automation;
using System.Windows.Data;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private Mix? _activeList;
    private List<Track> _visibleTracks=[];
    private CancellationTokenSource? _typing;
    private string _searchType="Top";
    private bool _clearing;
    private ListBox? _trackList;
    private long? _highlighted;
    private TextBox? _playlistFilter;
    private System.Windows.Threading.DispatcherTimer? _filterDebounce;
    private ScrollViewer? _libraryScroll;
    private Action<int,int,bool,string?>? _appendPage;
    private Action? _retryPage;
    private static ScrollViewer? FindScroll(DependencyObject? root)
    {
        if(root is ScrollViewer viewer)return viewer;
        if(root==null)return null;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            if(FindScroll(VisualTreeHelper.GetChild(root,i)) is {} result)return result;
        return null;
    }
    private void HighlightPlaying()
    {
        foreach(var row in _homeMixRows)row.ShowPlaying(_current?.Id);
        if(_highlighted==_current?.Id)return;
        _highlighted=_current?.Id;
        if(_trackList?.ItemsSource is IEnumerable<TrackItem> rows)
            foreach(var row in rows)row.ShowPlaying(_highlighted);
    }
    private Grid? _searchBody;
    private TextBlock? _searchHeading;
    private string _term="";
    private List<Track> _searchTracks=[];
    private int _searchPage;
    private Grid Screen(string title,string? sub=null,FrameworkElement? actions=null,TextBlock? liveSubtitle=null)
    {
        var g=GridOf("*","auto *");
        var top=GridOf("* auto","auto auto").Spaced(0,0,0,14).Put(g);
        var heading=V(Text(title,26,"Text",750).Tip(title));
        if(liveSubtitle!=null)liveSubtitle.Spaced(0,4,16).Put(heading);
        else if(!string.IsNullOrEmpty(sub))
        {
            var subtitle=Paragraph(sub,12.5,"Muted").Spaced(0,4,16).Put(heading);
            if(_page==Page.Queue)_queueLabel=subtitle;
        }
        heading.VerticalAlignment=VerticalAlignment.Center;heading.Put(top);
        if(actions!=null)
        {
            // Measure the translated controls independently of the current pane
            // width. Moving them to row two must not affect the breakpoint.
            actions.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            double minimum=actions.DesiredSize.Width+(sub==null && liveSubtitle==null?220:300);
            actions.Put(top,1);
            var margin=actions.Margin;
            void Fit(double width)
            {
                bool below=width<minimum;
                Grid.SetColumnSpan(heading,below?2:1);
                Grid.SetRow(actions,below?1:0);
                Grid.SetColumn(actions,below?0:1);
                Grid.SetColumnSpan(actions,below?2:1);
                actions.HorizontalAlignment=below?HorizontalAlignment.Left:HorizontalAlignment.Right;
                actions.Margin=below?new Thickness(margin.Left,margin.Top+10,margin.Right,margin.Bottom):margin;
            }
            top.SizeChanged+=(_,e)=>{if(e.WidthChanged)Fit(e.NewSize.Width);};
            Fit(Body.ActualWidth);
        }
        OtherView.Content=g;
        return g;
    }
    private static UIElement Empty(string title,string caption,string symbol,FrameworkElement? button=null)
    {
        var p=V(Icon(symbol,34,"Muted"),Text(title,19,"Text",650).Spaced(0,15,0,6),Paragraph(caption,13.5));
        p.Children[1].SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
        ((TextBlock)p.Children[2]).TextAlignment=TextAlignment.Center;
        if(button!=null){button.HorizontalAlignment=HorizontalAlignment.Center;button.Spaced(0,20).Put(p);}
        p.VerticalAlignment=VerticalAlignment.Center;p.HorizontalAlignment=HorizontalAlignment.Center;p.MaxWidth=520;
        return p;
    }
    private void TrackTable(Panel host,IReadOnlyList<Track> items,string? empty=null,int row=0,bool keep=false,
        bool showDate=false,TrackOrder order=default,Action<TrackOrder>? resort=null)
    {
        empty??=Loc.T("NoTracksToShow");
        var oldIndex=keep?_trackList?.SelectedIndex??-1:-1;
        _highlighted=_current?.Id;
        // Missing files remain selectable so they can be located or removed.
        _visibleTracks=_page==Page.LocalFiles ? [..items] : items.Where(IsTrackAvailable).ToList();
        items=_visibleTracks;
        if(host is Grid grid) foreach(var existing in grid.Children.OfType<FrameworkElement>().Where(x=>Grid.GetRow(x)==row).ToArray())grid.Children.Remove(existing);
        if(items.Count==0)
        {
            _trackList=null;
            var action=resort!=null && _playlistFilter is { Text.Length: >0 } filter
                ? ActionButton(Loc.T("ClearSearch"),()=>{filter.Clear();filter.Focus();},"x")
                : LocalOnly ? ActionButton(Loc.T("LocalFiles"),()=>Navigate(Page.LocalFiles),"file-music")
                : ActionButton(Loc.T("Search"),()=>SearchBox.Focus(),"search");
            Empty(empty,Loc.T(LocalOnly && _page==Page.Queue?"LocalDropHint":"SearchForATitleArtistOrAlbum"),"music",action).Put(host,0,row);
            return;
        }
        bool dj=_page==Page.Playlist && _activeList is {Id:"DJ_MIXER",Kind:ListKind.Radio};
        var g=GridOf("*",dj?"0 *":"34 *").Put(host,0,row);
        var header=dj?null:TrackHeader(showDate,order,resort).Put(g);
        var table=new TrackTableBox {Style=(Style)FindResource(typeof(ListBox)),BorderThickness=new Thickness(0),Background=Brushes.Transparent,Foreground=BrushFor("Text"),
            HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(0),SelectionMode=SelectionMode.Extended,
            ItemTemplate=(DataTemplate)FindResource(dj?"RecommendationTemplate":"TrackTemplate"),ItemsSource=new ObservableCollection<TrackItem>(items.Select((t,i)=>new TrackItem(t,i+1,t.Id==_current?.Id,IsSaved(t),CanFavorite,showDate)))};
        _trackList=table;
        if(!dj)
        {
            AttachTrackSelection(table);
            _=new TrackCoverPrefetch(table);
        }
        VirtualizingPanel.SetIsVirtualizing(table,true);VirtualizingPanel.SetVirtualizationMode(table,VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(table,ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLength(table,new VirtualizationCacheLength(.25,.5));
        VirtualizingPanel.SetCacheLengthUnit(table,VirtualizationCacheLengthUnit.Page);
        ScrollViewer.SetCanContentScroll(table,!dj);
        if(dj)
        {
            void Columns(double width)
            {
                var panel=(ItemsPanelTemplate)FindResource(width>=RecommendationRow.TwoColumnWidth?"RecommendationColumns":"RecommendationSingle");
                if(table.ItemsPanel!=panel)table.ItemsPanel=panel;
            }
            Columns(Body.ActualWidth);
            table.SizeChanged+=(_,e)=>{if(e.WidthChanged)Columns(e.NewSize.Width);};
        }
        ScrollViewer.SetHorizontalScrollBarVisibility(table,ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(table,ScrollBarVisibility.Auto);
        // The layout must also line up when a filter removes the scrollbar.
        table.Loaded+=(_,_)=>
        {
            if(header==null || FindScroll(table) is not {} viewer)return;
            header.HorizontalAlignment=HorizontalAlignment.Left;
            header.SetBinding(WidthProperty,new Binding(nameof(ScrollViewer.ViewportWidth)){Source=viewer,Mode=BindingMode.OneWay});
        };
        AutomationProperties.SetName(table,Loc.T("Tracks"));
        table.PreviewKeyDown+=(_,e)=>
        {
            // Buttons and metadata links have their own Enter action.
            if(e.Key!=Key.Enter || !ReferenceEquals(_trackList,table) ||
                e.OriginalSource is not (ListBox or ListBoxItem) || table.SelectedItem is not TrackItem t)return;
            e.Handled=true;
            FromList(t.Item);
        };
        if(oldIndex>=0 && oldIndex<items.Count){table.SelectedIndex=oldIndex;table.ScrollIntoView(table.SelectedItem);}
        table.Put(g,0,1);
    }
    internal void FromList(Track t)
    {
        if(_page==Page.Queue && CanPlayOnDesktop(t))
        {
            int index=_queue.FindIndex(row=>ReferenceEquals(row,t));
            if(index<0)index=_queue.FindIndex(row=>row.Id==t.Id);
            if(index>=0){_queueIndex=index;StartDesktop(_queue[index]);}
            return;
        }
        StartFrom(t,_visibleTracks);
    }
    private void FocusTrackSearch()
    {
        if(!LocalOnly){SearchBox.Focus();SearchBox.SelectAll();return;}
        if(_page!=Page.LocalFiles)Navigate(Page.LocalFiles);
        Dispatcher.InvokeAsync(()=>
        {
            if(_shutting || !LocalOnly || _page!=Page.LocalFiles || Overlay.IsVisible)return;
            if(_playlistFilter is {} filter){filter.Focus();filter.SelectAll();}
            else OtherView.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        },System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private void FocusSearch(object s,MouseButtonEventArgs e){SearchBox.Focus();e.Handled=true;}
    private void ClearClick(object s,RoutedEventArgs e){SearchBox.Clear();SearchBox.Focus();}
    private void ClearTerm()
    {
        _typing?.Cancel();_clearing=true;SearchBox.Clear();_term="";_searchPage=0;_searchType="Top";_clearing=false;
        if(SearchBox.IsKeyboardFocused)FocusWindowHost();
    }
    private void SearchFocused(object s,KeyboardFocusChangedEventArgs e)
    {
        SearchBorder.BorderBrush=BrushFor("Signal");
        if(_ready && _page!=Page.Search)Navigate(Page.Search);
    }
    private void SearchBlurred(object s,KeyboardFocusChangedEventArgs e)=>SearchBorder.BorderBrush=BrushFor("Line");
    private void SearchEdited(object s,TextChangedEventArgs e)
    {
        if(!_ready || LocalOnly)return;
        bool blank=SearchBox.Text.Length==0;
        Placeholder.Visibility=SearchHint.Visibility=blank?Visibility.Visible:Visibility.Collapsed;
        UpdateSearchHint();
        ClearSearch.Visibility=blank?Visibility.Collapsed:Visibility.Visible;
        if(_clearing)return;
        if(_page==Page.Search && _forwardPages.Count>0)
        {
            _forwardPages.Clear();
            RefreshHistoryButtons();
        }
        _term=SearchBox.Text.Trim();_searchPage=0;
        if(Format.TryParseAppleMusicPlaylistUrl(_term,out var amSf,out var amPid,out _))
        {
            ClearTerm();
            OpenList(new Mix(AppleMusicListId(amSf,amPid),Loc.T("AppleMusicPlaylist"),"",0,[],ListKind.AppleMusicPlaylist));
            return;
        }
        if(MixerApi.PublicPlaylistId(_term,out _) && _searchType!="Playlist")
        {
            _searchType="Playlist";
            if(_page==Page.Search){Lookup();return;}
        }
        if(_page!=Page.Search)Navigate(Page.Search);
        else SearchNow();
    }
    private IEnumerable<Mix> LocalAlbums(IEnumerable<Track> items)=>items.Where(t=>t.AlbumId>0&&t.Album.Length>0)
        .GroupBy(t=>t.AlbumId).Select(g=>new Mix(g.Key.ToString(),g.First().Album,g.First().Cover,g.Count(),g.ToList(),ListKind.Album,g.First().Artist));
    private List<Mix> AvailableLists()=>_tidalLibrary.Concat(_spotifyLibrary)
        .Concat(GameIntegrationEnabled ? _library.Concat(_stationData.Values) : _library.Where(m=>m.Kind!=ListKind.Radio && !IsRadioCopy(m.Id)))
        .DistinctBy(m=>(m.Kind,m.Id)).ToList();
    private int DisplayTrackCount(Mix mix)
    {
        if(mix.Kind==ListKind.Favorites)
        {
            if(_tidalFavoritesHydrated)return _tidalFavoriteTracks.Count(IsTrackAvailable);
            if(mix.Tracks.Count>0 && mix.Tracks.Count>=mix.Total)return mix.Tracks.Count(IsTrackAvailable);
            return Math.Max(TidalFavoritesDisplayCount,Math.Max(mix.Total,mix.Tracks.Count));
        }
        if(mix.Kind==ListKind.SpotifyFavorites)
        {
            if(_spotifyFavoritesHydrated)return _spotifyFavoriteTracks.Count(IsTrackAvailable);
            if(mix.Tracks.Count>0 && mix.Tracks.Count>=mix.Total)return mix.Tracks.Count(IsTrackAvailable);
            return Math.Max(SpotifyFavoritesDisplayCount,Math.Max(mix.Total,mix.Tracks.Count));
        }
        if(mix.Tracks.Count>0 && (
            mix.Tracks.Count>=mix.Total ||
            mix.Kind==ListKind.Personal && _tidalHydratedIds.Contains(mix.Id) ||
            mix.Kind==ListKind.SpotifyPlaylist && _spotifyHydratedIds.Contains(mix.Id)))
            return mix.Tracks.Count(IsTrackAvailable);
        return Math.Max(mix.Total,mix.Tracks.Count);
    }
    private static FrameworkElement CollectionArt(Mix mix,double size) => mix.Kind switch
    {
        ListKind.Favorites => Card(Glyph("M12 21 C10 19 2 14 2 8 A5 5 0 0 1 12 6 A5 5 0 0 1 22 8 C22 14 14 19 12 21Z",size*.5,size*.47,"#FFFFFF"),2,"#242424").SizeTo(size,size),
        ListKind.SpotifyFavorites => Card(Glyph("M12 21 C10 19 2 14 2 8 A5 5 0 0 1 12 6 A5 5 0 0 1 22 8 C22 14 14 19 12 21Z",size*.5,size*.47,"#1DB954"),2,"#16221A").SizeTo(size,size),
        _ => MixArt(mix,size)
    };
    private ScrollViewer? CollectionList(Panel host,IEnumerable<Mix> source,string empty)
    {
        host.Children.Clear();
        var lists=source.ToList();
        if(lists.Count==0)
        {
            Empty(empty,_api.SignedIn?Loc.T("SearchBarDetails"):Loc.T("SignInForPlaylists"),"list-music",
                !_api.SignedIn?ActionButton(Loc.T("SignIn"),Account,"user-round","Text"):null).Put(host);
            return null;
        }
        var panel=V();
        foreach(var item in lists)
        {
            var row=GridOf("* auto 38 38").Spaced(0,0,8,2).Put(panel);
            var info=GridOf("53 * auto");
            CollectionArt(item,40).Put(info).HorizontalAlignment=HorizontalAlignment.Left;
            var provider=item.Kind switch
            {
                ListKind.Mixer=>AppleMusicSourceOf(item.Id)!=null?"Apple Music · ONDA":"ONDA",
                ListKind.Personal=>AppleMusicLinkOf(item)!=null?"Apple Music · TIDAL":"TIDAL",
                ListKind.Favorites=>Loc.T("TidalFavoritesHeader"),ListKind.PublicPlaylist=>Loc.T("TidalPlaylist"),
                ListKind.SpotifyFavorites=>"Spotify",
                ListKind.SpotifyPlaylist=>AppleMusicLinkOf(item)!=null?"Apple Music · Spotify":"Spotify",
                ListKind.AppleMusicPlaylist=>"Apple Music",
                ListKind.Album=>item.Description,_=>""
            };
            string duration=PlaylistDisplayDuration(item);
            var detail=string.Join("  ·  ",new[]{provider,Format.Count(DisplayTrackCount(item)),duration}.Where(s=>s.Length>0));
            string title=PlaylistLabel(item);
            var caption=Text(detail,12,"Muted").Tip(detail);
            if(PlaylistPinButton(()=>item,"LibraryPlaylistPin",16,36) is {} pin)
            {
                bool pinned=IsPlaylistPinned(item);
                UpdatePlaylistPinButton(pin,title,pinned);
                pin.Put(row,1);
                if(pinned)detail=Loc.T("PinnedPlaylist")+"  ·  "+detail;
            }
            V(Text(title,13.5,"Text",650).Tip(title),caption.Spaced(0,3)).Put(info,1).VerticalAlignment=VerticalAlignment.Center;
            if(GameIntegrationEnabled && (Store.Stations.Any(s=>s.Id==item.Id) ||
                RadioIdFor(item) is {} radioId && Store.Stations.Any(s=>s.Id==radioId)))
                H(Icon("radio",16,"Signal"),Text(Loc.T("OnRadio"),12,"Muted",500).Spaced(6)).Spaced(0,0,16).Put(info,2);
            var open=ButtonOf(info,()=>OpenList(item,true));open.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            open.Padding=new Thickness(6,6,9,6);open.Put(row);
            AutomationProperties.SetName(open,title);
            AutomationProperties.SetHelpText(open,detail);
            open.MouseRightButtonUp+=(_,e)=>{e.Handled=true;ListMenu(AtCursor(open),item);};
            open.KeyDown+=(_,e)=>
            {
                if(e.Key!=Key.Apps && !(e.Key==Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))return;
                e.Handled=true;
                ListMenu(open,item);
            };
            var play=ButtonOf(PlayIcon(false,14),()=>PlayList(item),Loc.T("Play"),"Round").SizeTo(36,36).Put(row,2);
            AutomationProperties.SetHelpText(play,title);
            var opts=IconButton("ellipsis",Loc.T("Options"),null,19);opts.Click+=(_,_)=>ListMenu(opts,item,includePin:false);opts.Put(row,3);
            AutomationProperties.SetHelpText(opts,title);
        }
        var scroller=Scroll(panel);
        scroller.Put(host);
        return scroller;
    }
    private void LibraryPage()
    {
        double savedScroll=_page==Page.Library ? (_libraryScroll?.VerticalOffset ?? 0) : 0;
        _activeList=null;
        var playlists=AccountPlaylists().ToList();
        bool startLibrary=playlists.Count==0 && CanStartLibrary;
        var buttons=new WrapPanel{ItemHeight=43,VerticalAlignment=VerticalAlignment.Center};
        if(TidalLinked)
        {
            IconButton("refresh-cw",Loc.T("RefreshTidalLibrary"),()=>Run(()=>RefreshTidalCompanion(forceRefresh:true,userTriggered:true))).Spaced(0,0,9).Put(buttons);
            if(NeedsTidalWriteConsent)
                ActionButton(Loc.T("EnableTidalSync"),RequestTidalAccess,"arrow-up-right","Text").Spaced(0,0,9).Put(buttons);
            if(TidalWritable)
                ActionButton(Loc.T("NewTidalPlaylist"),()=>NewPlaylist(null,true),"plus","Text").Spaced(0,0,SpotifyLinked?9:0).Put(buttons);
        }
        if(SpotifyLinked)
        {
            IconButton("refresh-cw",Loc.T("RefreshSpotifyLibrary"),()=>Run(()=>RefreshSpotifyCompanion(forceRefresh:true,userTriggered:true))).Spaced(0,0,9).Put(buttons);
            ActionButton(Loc.T("NewSpotifyPlaylist"),()=>NewSpotifyPlaylist(null),"plus",TidalLinked?"Input":"Text").Put(buttons);
        }
        if((TidalLinked || SpotifyLinked) && SupportsLibraryImport && _api.SignedIn && !WaitingForLibrary)
        {
            ActionButton(Loc.T("ImportUrl"),ImportDialog,"import").Spaced(9,0,0).Put(buttons);
        }
        if(!TidalLinked && !SpotifyLinked && SupportsLibraryImport && _api.SignedIn && !WaitingForLibrary)
        {
            if(!startLibrary)
                ActionButton(Loc.T("ImportUrl"),ImportDialog,"import").Spaced(0,0,9).Put(buttons);
            ActionButton(Loc.T("NewPlaylist"),()=>NewPlaylist(null,false),"plus").Spaced(0,0,startLibrary?0:9).Put(buttons);
        }
        if(!TidalLinked && !SpotifyLinked && SupportsLibraryImport && !startLibrary && !WaitingForLibrary && !LibraryReadFailed)
        {
            var linkSpotify=ActionButton(Loc.T("LinkSpotify"),ConnectSpotifyCompanion,"link-2").Spaced(0,0,9).Put(buttons);
            var linkTidal=ActionButton(Loc.T("LinkTidal"),()=>Run(()=>ConnectTidalCompanion(true)),"link-2").Put(buttons);
            ApplyLinkBlock(linkSpotify,SpotifyLinkBlock);
            ApplyLinkBlock(linkTidal,TidalLinkBlock);
        }
        int tidalLikes=TidalLinked?TidalFavoritesDisplayCount:0;
        int spotifyLikes=SpotifyLinked?SpotifyFavoritesDisplayCount:0;
        var summaries=new List<string>(2);
        if(TidalLinked)
        {
            string name=_tidal!.User!.Name, count=Format.PlaylistCount(_tidalLibrary.Count);
            summaries.Add(tidalLikes>0
                ? Loc.F("TidalLibrarySummary",name,Format.Count(tidalLikes),count,TidalSyncStatusLabel)
                : string.Join("  ·  ","TIDAL",name,count,TidalSyncStatusLabel));
        }
        if(SpotifyLinked)
        {
            string count=Format.PlaylistCount(_spotifyLibrary.Count);
            summaries.Add(spotifyLikes>0
                ? Loc.F(TidalLinked?"SpotifyLibrarySummaryShort":"SpotifyLibrarySummary",SpotifyDisplayName,Format.Count(spotifyLikes),count,SpotifySyncStatusLabel)
                : string.Join("  ·  ","Spotify",SpotifyDisplayName,count)+(TidalLinked?"":"  ·  "+SpotifySyncStatusLabel));
        }
        string? sub=summaries.Count>0 ? string.Join("  ·  ",summaries)
            : startLibrary || WaitingForLibrary || LibraryReadFailed || !SupportsLibraryImport ? null
            : _api.SignedIn ? Loc.F("LocalLibrarySummary",Format.PlaylistCount(playlists.Count)) : Loc.T("LibrarySignInHint");
        var page=Screen(Loc.T("Library"),sub,buttons.Children.Count>0?buttons:null);
        var area=GridOf("*","auto auto *").Put(page,0,1);
        if(!_api.SignedIn && !startLibrary && !_restoringProfile && SupportsLibraryImport)
        {
            var row=GridOf("* auto");
            V(Paragraph(Loc.T("SignInWithGoogleToListen"),14,"Text",650),Paragraph(Loc.T("SignInForLibraryPlayback"),12.5,"Muted").Spaced(0,3)).Spaced(0,0,14).Put(row);
            ActionButton(Loc.T("SignInWithGoogle"),Account,"user-round","Text").Put(row,1);
            Card(row,9,"Panel",17).Spaced(0,0,0,19).Put(area);
        }
        var shortcuts=GridOf("* auto").Spaced(0,0,0,8).Put(area,0,1);
        Text(Loc.T("Playlists"),17,"Text",700).Put(shortcuts);
        Button Shortcut(string label,Action action,string symbol)
        {
            var content=H(Icon(symbol,15,"Muted"),Text(label,12.5,"Muted",550).Spaced(7));
            var button=ButtonOf(content,action,style:"Round");
            button.Height=34;
            button.Padding=new Thickness(10,0,10,0);
            AutomationProperties.SetName(button,label);
            return button;
        }
        var links=H(Shortcut(Loc.T("History"),()=>Navigate(Page.History),"history"),
            Shortcut(Loc.T("Queue"),()=>Navigate(Page.Queue),"list-music")).Put(shortcuts,1);
        if(GameIntegrationEnabled)Shortcut(Loc.T("GoToRadio"),StationCommand(()=>Navigate(Page.Stations)),"radio").Put(links);
        else if(_api.SignedIn && SupportsLibraryImport)Shortcut(Loc.T("OpenById"),OpenById,"link-2").Put(links);
        var wrap=GridOf().Put(area,0,2);
        if(!TidalLinked && !SpotifyLinked)
        {
            if(playlists.Count>0)
            {
                _libraryScroll=CollectionList(wrap,playlists,Loc.T("NoPlaylists"));
                if(_libraryScroll!=null && savedScroll>0)
                {
                    var scroller=_libraryScroll;
                    scroller.Loaded+=(_,_)=>scroller.ScrollToVerticalOffset(savedScroll);
                }
                return;
            }
            _libraryScroll=null;
            if(startLibrary)Scroll(LibraryStart()).Put(wrap);
            else if(WaitingForLibrary)Empty(Loc.T("Loading"),"","loader").Put(wrap);
            else if(LibraryReadFailed)Empty(Loc.T("PlaylistUnavailable"),Loc.T("CheckYourConnectionOrTryAgain"),"cloud-off",
                ActionButton(Loc.T("Retry"),()=>Run(()=>TryLoadLibrary(_profileRevision)),"refresh-cw")).Put(wrap);
            else if(!SupportsLibraryImport)
                Empty(Loc.T("NoTidalPlaylistsFound"),"","list-music",_api.SignedIn?null:
                    ActionButton(Loc.T("SignInWithTidal"),Account,"user-round","Text")).Put(wrap);
            else Empty(Loc.T("YourLibraryIsEmpty"),Loc.T("EmptyLibraryHint"),"list-music").Put(wrap);
            return;
        }
        // Keep the same favorites-first and pinned order as the sidebar, even
        // when both providers are linked. The library also needs track durations.
        var combined=new List<Mix>(playlists.Count+2);
        if(tidalLikes>0)combined.Add(CurrentTidalFavoritesMix());
        if(spotifyLikes>0)combined.Add(CurrentSpotifyFavoritesMix());
        combined.AddRange(playlists);
        if(combined.Count==0 && TidalLinked && _tidalLoading)
        {
            _libraryScroll=null;
            Empty(Loc.T("LoadingTidalLibrary"),Loc.T("LoadingTidalLibraryHint"),"loader").Put(wrap);
            return;
        }
        if(combined.Count==0 && SpotifyLinked && _spotifyLoading)
        {
            _libraryScroll=null;
            Empty(Loc.T("LoadingSpotifyLibrary"),Loc.T("LoadingSpotifyLibraryHint"),"loader").Put(wrap);
            return;
        }
        _libraryScroll=CollectionList(wrap,combined,Loc.T(SpotifyLinked?"NoPlaylists":"NoTidalPlaylistsFound"));
        if(_libraryScroll!=null && savedScroll>0)
        {
            var scroller=_libraryScroll;
            scroller.Loaded+=(_,_)=>scroller.ScrollToVerticalOffset(savedScroll);
        }
    }
    private void FavoritesPage()
    {
        // A shortcut to an empty account must not create an empty entry in Back.
        _page=Page.Library;
        if(TidalLinked && TidalFavoritesDisplayCount>0)
            OpenList(CurrentTidalFavoritesMix(),true);
        else if(SpotifyLinked && SpotifyFavoritesDisplayCount>0)
            OpenList(CurrentSpotifyFavoritesMix(),true);
        else LibraryPage();
    }
    private void HistoryPage()
    {
        _activeList=null;
        var page=Screen(Loc.T("History"),Format.Count(Store.History.Count(IsTrackAvailable))+(Store.IsPersonal?Loc.T("ThisSession"):Loc.T("NoDuplicates")));
        TrackTable(page,Store.History,Loc.T("HistoryIsEmpty"),1);
        if(_api.SignedIn && Store.History.Any(t=>t.Cover.Length==0))
            Run(()=>FillMissingArt(_profileRevision),true);
    }
    private TextBlock? _queueLabel;
    private string QueueInfo()=>Format.Count(_queue.Count)+(GameIntegrationEnabled && _link.Connected?Loc.T("GameTransferLimit"):
        _queueIndex>=0?Loc.T("TrackPositionPrefix")+(_queueIndex+1):"");
    private void AppendQueuedRows()
    {
        if(_trackList?.ItemsSource is not ObservableCollection<TrackItem> rows){QueuePage();return;}
        for(int i=rows.Count;i<_queue.Count;i++)
        {
            var item=_queue[i];
            _visibleTracks.Add(item);
            rows.Add(new TrackItem(item,i+1,item.Id==_current?.Id,IsSaved(item),CanFavorite));
        }
        if(_queueLabel!=null)_queueLabel.Text=QueueInfo();
    }
    private void QueuePage()
    {
        _activeList=null;
        var buttons=new WrapPanel{ItemHeight=42,VerticalAlignment=VerticalAlignment.Center};
        if(!LocalOnly || _queue.Count>0)
            PlaylistPill(Loc.T("Clear"),()=>{NewPlayRequest();ClearPlaybackQueue();QueuePage();NowPlaying(true);if(GameIntegrationEnabled && _link.Connected)Notify(Loc.T("QueueCleared"));},"trash-2").Put(buttons);
        if(GameIntegrationEnabled && _link.Current is { StationId: "DJ_MIXER", ManualQueue: true })
            PlaylistPill(Loc.T("BackToMix"),StationCommand(ClearGameQueue),"radio").Spaced(9).Put(buttons);
        if(GameIntegrationEnabled && _awaitingGame!=null)PlaylistPill(Loc.T("CancelTransfer"),StationCommand(TogglePlayback),"x",true).Spaced(9).Put(buttons);
        else if(_queue.Count>0)PlaylistPill(PlayCaption,()=>
        {
            if(_queue.Count==0)return;
            // Playing the current queue must preserve the playlist order,
            // shuffle state and any pages still arriving in the background.
            if(CanPlayOnDesktop(_queue[0]))FromList(_queue[0]);
            else StartFrom(_queue[0],_queue,false);
        },"play",true).Spaced(9).Put(buttons);
        var g=Screen(Loc.T("PlaybackQueue"),QueueInfo(),buttons);
        TrackTable(g,_queue,Loc.T("YourQueueIsEmpty"),1);
    }
    private bool Editable(Mix m) =>
        (m.Kind==ListKind.Mixer && OwnRadioList(m.Id) && !IsRadioCopy(m.Id)) ||
        (TidalWritable && CanEditPersonal(m) && _tidalLibrary.Any(list=>list.Id==m.Id && CanEditPersonal(list))) ||
        (CanEditSpotifyPlaylist(m) && _spotifyLibrary.Any(list=>list.Id==m.Id && CanEditSpotifyPlaylist(list)));

    // Older cached lists do not have ownership information until the first
    // library refresh. Keep them readable without offering remote writes.
    private bool CanEditPersonal(Mix list)=>list.Kind==ListKind.Personal &&
        (list.Owned==true || list.Owned==null && _tidal?.UsesV2==true);
    private void OpenList(Mix list,bool refresh=true)=>ShowPlaylist(list,refresh,false,false);

    // Older snapshots contain complete playlists without dates or modes. A
    // metadata-only read must never trigger mirror sync, update the playing
    // queue, or substitute a new playlist while the user is browsing it.
    private async Task ReadMissingPlaylistDates(Mix cached,MixerApi provider,CancellationTokenSource request,CancellationToken token)
    {
        var owner=(_profileRevision,_tidalRevision);
        var (fresh,complete)=await provider.ReadListWindow(cached,Math.Clamp(cached.Tracks.Count+1,100,50000),token,forceRefresh:true);
        if(token.IsCancellationRequested || _shutting || _viewTask!=request || _page!=Page.Playlist ||
            owner!=(_profileRevision,_tidalRevision) || !TidalLinked || !ReferenceEquals(provider,_tidal) || !ReferenceEquals(_activeList,cached))return;
        if(cached.Kind==ListKind.Personal && PlaylistChangedDuringRead(provider,cached))return;
        _dateReads.Add((cached.Kind,cached.Id));
        if(!complete || fresh.Tracks.Count!=cached.Tracks.Count || fresh.Tracks.Count<fresh.Total ||
            LibraryVersion(cached) is not {} current || current.Tracks.Count!=cached.Tracks.Count ||
            current.Tracks.Count<current.Total)return;
        // Match every occurrence by position and ID, including duplicates.
        // A concurrent edit leaves the next normal library sync in charge.
        List<Track>? updated=null;
        for(int i=0;i<current.Tracks.Count;i++)
        {
            var track=current.Tracks[i];
            if(track.Id!=cached.Tracks[i].Id || track.Id!=fresh.Tracks[i].Id)return;
            var incoming=fresh.Tracks[i];
            var added=track.AddedAt??incoming.AddedAt;
            bool spatial=incoming.HasAudioModes?incoming.SpatialOnly:track.SpatialOnly;
            bool known=incoming.HasAudioModes || track.HasAudioModes;
            if(added==track.AddedAt && known==track.HasAudioModes && spatial==track.SpatialOnly &&
                track.Unavailable==incoming.Unavailable)continue;
            updated??=[..current.Tracks];
            updated[i]=track with { AddedAt=added, HasAudioModes=known, SpatialOnly=spatial, Unavailable=incoming.Unavailable };
        }
        if(updated==null)return;
        var display=current with { Tracks=updated };
        if(current.Kind==ListKind.Favorites && _tidalFavoritesHydrated)_tidalFavoriteTracks=updated;
        else if(current.Kind==ListKind.Personal && _tidalHydratedIds.Contains(current.Id))
        {
            int index=_tidalLibrary.IndexOf(current);
            if(index<0)return;
            _tidalLibrary[index]=display;
        }
        else return;
        foreach(var track in updated)Store.Tracks[track.Id]=track;
        SaveTidalCacheSoon();
        int selected=_trackList?.SelectedItem is TrackItem row?cached.Tracks.FindIndex(t=>ReferenceEquals(t,row.Item)):-1;
        _activeList=display;
        DrawList(display);
        if(selected>=0 && _trackList is {} table)
            table.SelectedIndex=_visibleTracks.FindIndex(t=>ReferenceEquals(t,updated[selected]));
    }

    private void ShowPlaylist(Mix list,bool refresh,bool autoPlay,bool forceRefresh=false)
    {
        if(LocalOnly)return;
        if(list.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist)
        {
            ShowSpotifyPlaylist(list,refresh,autoPlay,forceRefresh);
            return;
        }
        if(list.Kind==ListKind.AppleMusicPlaylist)
        {
            ShowAppleMusicPlaylist(list,refresh,autoPlay,forceRefresh);
            return;
        }
        CheckListOwner();
        int initialRequest=_playRevision;
        if(_page!=Page.Playlist)_return=_page;
        _typing?.Cancel();NavigateCore(Page.Playlist,list);
        bool isTidalList=list.Kind is ListKind.Personal or ListKind.Favorites;
        if(!forceRefresh && TidalLinked)
        {
            if(list.Kind==ListKind.Favorites)list=CurrentTidalFavoritesMix();
            else if(list.Kind==ListKind.Personal && _tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,list.Id,StringComparison.OrdinalIgnoreCase)) is {} freshCached)
                list=freshCached;
        }
        _activeList=list;_playlistFilter=null;
        var token=PageToken();
        var request=_viewTask!;
        _appendPage=null;
        var provider=ProviderFor(list);
        bool alreadyHydrated=!forceRefresh && TidalLinked && list.Tracks.Count>=list.Total && (
            (list.Kind==ListKind.Favorites && _tidalFavoritesHydrated) ||
            (list.Kind==ListKind.Personal && _tidalHydratedIds.Contains(list.Id)));
        var canLoad=refresh && !alreadyHydrated && list.Kind is not (ListKind.Local or ListKind.History or ListKind.Radio or ListKind.Queue);
        if(canLoad && (isTidalList ? !TidalLinked : (Store.InvalidConfig || (Store.RequiresProfile && !_api.SignedIn))))
        {
            DrawList(list,false,list.Tracks.Count==0?(isTidalList?Loc.T("LinkTidalToLoadThisPlaylist"):Loc.T("SignInToLoadThisPlaylist")):null);
            return;
        }
        DrawList(list,canLoad && (forceRefresh || list.Tracks.Count==0));
        if(!canLoad)
        {
            if(refresh && alreadyHydrated && !_isolated && list.Tracks.Count>0 &&
                !_dateReads.Contains((list.Kind,list.Id)) && (!list.Tracks.Any(t=>t.AddedAt.HasValue) ||
                    !provider.UsesV2 && !list.Tracks.Any(t=>t.HasAudioModes)))
                Run(()=>ReadMissingPlaylistDates(list,provider,request,token),true);
            if(list.Kind==ListKind.Personal)OnTidalPlaylistOpened(list);
            if(autoPlay && initialRequest==_playRevision)
            {
                if(list.Tracks.Count==0)Notify(Loc.T("EmptyPlaylistNotice"));
                else PlayEntireList(list);
            }
            return;
        }
        if(isTidalList)_dateReads.Add((list.Kind,list.Id));
        var received=new List<Track>();
        int expected=forceRefresh ? 0 : list.Total;
        bool partial=false;
        int resumeAt=0;
        int favVer=_tidalFavoriteMutationVersion;
        var opened=list.Kind is ListKind.Mixer or ListKind.Personal?OwnedPlaylist(list):null;
        bool FavoritesChanged()=>list.Kind==ListKind.Favorites &&
            (_tidalFavoriteWriteCount!=0 || favVer!=_tidalFavoriteMutationVersion);
        bool IsActiveProvider()=>isTidalList ? ReferenceEquals(provider,_tidal) : ReferenceEquals(provider,_api);
        void OnTracks(IReadOnlyList<Track> incoming,int total)
        {
            if(token.IsCancellationRequested || _shutting)return;
            try
            {
                Dispatcher.Invoke(()=>
                {
                    if(token.IsCancellationRequested || _shutting || !IsActiveProvider() || FavoritesChanged())return;
                    bool viewing=_viewTask==request && _page==Page.Playlist;
                    if(!viewing && _followingPlaylist?.Source!=request)return;
                    int before=received.Count;
                    received.AddRange(incoming);
                    foreach(var item in incoming)
                    {
                        Store.Tracks[item.Id]=item;
                        if(list.Kind==ListKind.Favorites)_tidalFavoriteIds.Add(item.Id);
                    }
                    if(list.Kind==ListKind.Favorites && !_tidalFavoritesHydrated && _tidalFavoriteWriteCount==0)
                    {
                        if(received.Count>_tidalFavoriteTracks.Count)_tidalFavoriteTracks=[..received];
                        _tidalFavoritesTotal=Math.Max(_tidalFavoritesTotal,Math.Max(total,received.Count));
                    }
                    if(!viewing){ExtendDesktopQueue(request,list,received,false);return;}
                    expected=Math.Max(expected,total);
                    if(!partial && !forceRefresh && received.Count<list.Tracks.Count)return;
                    if(!partial)
                    {
                        partial=true;
                        var visible=list with {Tracks=received,Total=Math.Max(received.Count,expected),
                            Cover=list.Cover.Length>0?list.Cover:received[0].Cover};
                        _activeList=visible;
                        DrawList(visible);
                        before=received.Count;
                    }
                    _appendPage?.Invoke(before,expected,false,null);
                    ExtendDesktopQueue(request,list,received,false);
                    if(autoPlay && initialRequest==_playRevision && _visibleTracks.Count>0)
                    {
                        autoPlay=false;
                        StartFrom(_visibleTracks[0],_visibleTracks);
                    }
                },System.Windows.Threading.DispatcherPriority.Background,token);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
        }
        async Task ReadPages()
        {
            if(autoPlay && initialRequest==_playRevision)_waitingForFirstPage=request;
            _readingPlaylist=request;
            try
            {
                var source=partial ? list with {Tracks=received,Total=expected} : list;
                var full=await provider.FullList(source,token,null,provider.Personal?OnTracks:null,resumeAt,next=>resumeAt=next,
                    seconds=>{
                        if(token.IsCancellationRequested||_shutting)return;
                        try
                        {
                            Dispatcher.Invoke(()=>
                            {
                                if(!token.IsCancellationRequested&&!_shutting&&(_viewTask==request||_followingPlaylist?.Source==request)&&IsActiveProvider())
                                    Notify(Loc.F("TidalRetryCountdown",seconds));
                            },System.Windows.Threading.DispatcherPriority.Background,token);
                        }
                        catch(OperationCanceledException) when(token.IsCancellationRequested){}
                    },forceRefresh:forceRefresh && resumeAt==0);
                if(token.IsCancellationRequested||_shutting||!IsActiveProvider())return;
                if(opened!=null && PlaylistChangedDuringRead(provider,opened) && OwnedPlaylist(opened) is {} newer &&
                    (newer.Tracks.Count>=newer.Total || _playlistWrites.Contains((provider,opened.Id))))
                {
                    // A more recent edit or reconciliation wins over a slow
                    // page request, even if both versions have the same size.
                    if(_viewTask==request && _page==Page.Playlist)
                    {
                        _activeList=newer;
                        DrawList(newer);
                        if(autoPlay && initialRequest==_playRevision && newer.Tracks.Count>0)PlayEntireList(newer);
                    }
                    if(_followingPlaylist?.Source==request)ExtendDesktopQueue(request,newer,newer.Tracks,true);
                    return;
                }
                if(ReferenceEquals(provider,_api) && list.Kind is ListKind.PublicPlaylist or ListKind.Album)
                    ObserveCatalogTracks(full.Tracks);
                if(list.Kind==ListKind.Personal)
                    ApplyHydratedTidalPlaylist(full,full.Tracks.Count>=full.Total,updateOpenView:false);
                else if(list.Kind==ListKind.Favorites)
                {
                    if(_tidalFavoriteWriteCount==0 && favVer==_tidalFavoriteMutationVersion)
                    {
                        _tidalFavoriteTracks=[..full.Tracks];
                        _tidalFavoriteIds=full.Tracks.Select(t=>t.Id).ToHashSet();
                        _tidalFavoritesTotal=full.Tracks.Count;
                        _tidalFavoritesReportedTotal=full.ProviderTotal>0 ? full.ProviderTotal : full.Tracks.Count;
                        _tidalFavoritesHydrated=true;
                        RefreshPlayingPlaylist(full);
                        foreach(var t in full.Tracks)Store.Tracks[t.Id]=t;
                        UpdateFavoriteIcon();
                        SaveTidalCacheSoon();
                        OnTidalFavoritesRefreshed();
                    }
                }
                else CacheMix(full);
                if(_viewTask!=request || _page!=Page.Playlist)
                {
                    if(_followingPlaylist?.Source==request)
                        ExtendDesktopQueue(request,list,received,true);
                    return;
                }
                var display=list.Kind==ListKind.Favorites ? CurrentTidalFavoritesMix()
                    : list.Kind==ListKind.Personal ? (_tidalLibrary.FirstOrDefault(m=>string.Equals(m.Id,full.Id,StringComparison.OrdinalIgnoreCase)) ?? full)
                    : full;
                var same=list.Title==display.Title && list.Tracks.Count==display.Tracks.Count &&
                    list.Tracks.Select(t=>t.DisplayKey).SequenceEqual(display.Tracks.Select(t=>t.DisplayKey));
                _activeList=display;
                RefreshSidebar();
                if(FavoritesChanged())DrawList(display);
                else if(partial)
                {
                    _appendPage?.Invoke(received.Count,display.Total,true,null);
                    ExtendDesktopQueue(request,list,received,true);
                }
                else if(!same||list.Tracks.Count==0||forceRefresh)DrawList(display);
                if(_albumReveal is {} target && display.Kind==ListKind.Album)
                {
                    _albumReveal=null;
                    if(display.Tracks.FirstOrDefault(t=>t.Id==target) is {} track)RevealTrack(track);
                }
                if(autoPlay && initialRequest==_playRevision)
                {
                    if(display.Tracks.Count==0)Notify(Loc.T("EmptyPlaylistNotice"));
                    else PlayEntireList(display);
                }
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Exception ex)
            {
                if(token.IsCancellationRequested||_shutting||!IsActiveProvider())return;
                if(_viewTask!=request || _page!=Page.Playlist)
                {
                    if(_followingPlaylist?.Source==request)Notify(Loc.T("QueueLoadingInterrupted"));
                    return;
                }
                if(partial)
                {
                    _retryPage=()=>{
                        if(token.IsCancellationRequested || !IsActiveProvider() || _page!=Page.Playlist)return;
                        _retryPage=null;
                        _appendPage?.Invoke(received.Count,expected,false,null);
                        Run(ReadPages);
                    };
                    _appendPage?.Invoke(received.Count,expected,true,Friendly.Error(ex));
                    Notify(Loc.T("PlaylistLoadingInterrupted"));
                }
                else if(list.Tracks.Count==0)DrawList(list,false,Friendly.Error(ex));
                else if(forceRefresh)DrawList(list);
            }
            finally
            {
                if(_waitingForFirstPage==request)_waitingForFirstPage=null;
                if(_readingPlaylist==request)_readingPlaylist=null;
                if(_advanceAfterLoad?.Load==request)
                    TryDeferredAdvance(request,finished:true,interrupted:true);
                if(_viewTask!=request)
                {
                    if(_followingPlaylist?.Source==request)_followingPlaylist=null;
                    request.Dispose();
                }
            }
        }
        Run(ReadPages);
    }
    private struct PlaylistTotals
    {
        public int Count { get; private set; }
        public bool HasDate { get; private set; }
        private long _seconds;
        private bool _missing;

        public void Add(Track track)
        {
            Count++;
            HasDate|=track.AddedAt.HasValue;
            if(track.Seconds>0)_seconds+=track.Seconds;
            else _missing=true;
        }

        public string Describe(bool partial,string? label=null,long knownDurationSeconds=0)
        {
            string duration=(partial || _missing) && knownDurationSeconds>0
                ? PlaylistTimeTotal(knownDurationSeconds,partial:false)
                : PlaylistTimeTotal(_seconds,partial||_missing);
            return (label??Format.Count(Count))+(duration.Length>0?"  ·  "+duration:"");
        }
    }

    private void DrawList(Mix m,bool loading=false,string? error=null)
    {
        bool dj=m is {Kind:ListKind.Radio,Id:"DJ_MIXER"};
        if(dj && m.Tracks.Count==0)
        {
            loading=_mixRequest!=null;
            if(!loading)error=Loc.T("CannotCreateTheDynamicMixRightNow");
        }
        string termSaved=_playlistFilter?.Text??"";
        var selected=TrackPosition.Capture(_trackList,_visibleTracks);
        double scrollSaved=_playlistFilter==null?0:FindScroll(_trackList)?.VerticalOffset??0;
        bool focused=_playlistFilter?.IsKeyboardFocusWithin==true;
        int caret=_playlistFilter?.CaretIndex??0;
        if(!loading && error==null && _pendingListPosition is {} position)
        {
            termSaved=position.Filter;selected=position.Selected;scrollSaved=position.Offset;
            _pendingListPosition=null;
        }
        CheckListOwner();
        _filterDebounce?.Stop();
        _filterDebounce=null;
        _playlistFilter=null;
        _appendPage=null;
        _trackList=null;
        _visibleTracks=[];
        var page=GridOf("*","auto auto auto *");
        page.Background=Brushes.Black;
        OtherView.Content=page;

        var top=GridOf("auto * auto").Spaced(0,0,0,16).Put(page);
        bool album=m.Kind==ListKind.Album;
        if(album)MixArt(m,78).Put(top);
        string title=PlaylistLabel(m);
        var name=Text(title,26,"#FFFFFF",750).Tip(title);
        var heading=V(name).Spaced(album?16:0,0,12).Put(top,1);
        heading.VerticalAlignment=VerticalAlignment.Center;
        if(album && !loading)
        {
            var artist=m.Tracks.FirstOrDefault(t=>t.Artist.Equals(m.Description,StringComparison.OrdinalIgnoreCase));
            if(string.IsNullOrEmpty(m.Description))artist=m.Tracks.FirstOrDefault();
            if(artist!=null || m.Description.Length>0)
            {
                var credit=Text(m.Description,13,"Text",550).Spaced(0,2).Put(heading);
                if(artist!=null)MetadataLinks.Artists(credit,artist,"",ShowArtist);
            }
        }
        var summary=Text(loading?Loc.T("Loading"):Format.Count(DisplayTrackCount(m)),13,"Muted",500).Spaced(0,4).Put(heading);
        AutomationProperties.SetAutomationId(summary,"PlaylistSummary");
        var actions=H().Put(top,2);
        var details=new List<(Button Button,TextBlock Label)>();
        void Secondary(string label,string symbol,Action click)
        {
            var caption=Text(label,13,"Text",600).Spaced(8);
            var button=ButtonOf(H(Icon(symbol,18,"Text"),caption),click,label,"Round").Spaced(0,0,6).Put(actions);
            button.Height=36;
            details.Add((button,caption));
        }

        if(!loading && error==null && Editable(m))Secondary(Loc.T("AddTracks"),"plus",()=>SearchBox.Focus());
        if(dj)
        {
            Secondary(Loc.T("RefreshMix"),"refresh-cw",()=>Run(()=>OpenDynamicDjMixAsync(true)));
            details[^1].Button.IsEnabled=_mixRequest==null;
        }
        else if(m.Kind is ListKind.Personal or ListKind.Favorites && TidalLinked)
        {
            if(GameIntegrationEnabled && _api.SignedIn)RadioAction();
            IconButton("refresh-cw",Loc.T("RefreshFromTidal"),()=>ShowPlaylist(m,true,false,true),17,35,"Text").Spaced(0,0,4).Put(actions);
        }
        else if(m.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist && SpotifyLinked)
        {
            if(GameIntegrationEnabled && _api.SignedIn)
            {
                if(FindMirroredSpotifyMixerId(m.Id) is {} spStation && OnWheel(spStation))
                    Secondary(Loc.T("ManageRadio"),"radio",StationCommand(()=>Navigate(Page.Stations)));
                else Secondary(Loc.T("AddToRadio"),"radio",StationCommand(()=>MirrorSpotifyListToRadio(m)));
            }
            IconButton("refresh-cw",Loc.T("RefreshFromSpotify"),()=>ShowPlaylist(m,true,false,true),17,35,"Text").Spaced(0,0,4).Put(actions);
        }
        else if(m.Kind==ListKind.AppleMusicPlaylist && TrySplitAppleMusicListId(m.Id,out var amSf,out var amPid))
        {
            string amUrl=$"https://music.apple.com/{amSf}/playlist/{amPid}";
            if(GameIntegrationEnabled && _api.SignedIn)
            {
                if(FindMirroredAppleMusicMixerId(amSf,amPid) is {} amStation && OnWheel(amStation))
                    Secondary(Loc.T("ManageRadio"),"radio",StationCommand(()=>Navigate(Page.Stations)));
                else Secondary(Loc.T("AddToRadio"),"radio",StationCommand(()=>MirrorAppleMusicToRadio(amSf,amPid,amUrl)));
            }
            IconButton("refresh-cw",Loc.T("SyncFromAppleMusic"),()=>ShowPlaylist(m,true,false,true),17,35,"Text").Spaced(0,0,4).Put(actions);
        }
        else if(GameIntegrationEnabled && m.Kind==ListKind.PublicPlaylist && _api.SignedIn && _api.CanSearchCatalog)
            RadioAction();
        else if(CanUseStation(m)&&!OnWheel(m.Id))
            Secondary(Loc.T("AddToRadio"),"radio",StationCommand(()=>AddStation(m)));
        else if(GameIntegrationEnabled && m.Kind==ListKind.Mixer && AppleMusicSourceOf(m.Id)!=null && OnWheel(m.Id))
            Secondary(Loc.T("ManageRadio"),"radio",StationCommand(()=>Navigate(Page.Stations)));
        if(m.Kind==ListKind.Mixer && AppleMusicSourceOf(m.Id) is {} amMixerSrc)
            IconButton("refresh-cw",Loc.T("SyncFromAppleMusic"),()=>Run(()=>PollLinkedAppleMusicStationAsync(m.Id,amMixerSrc,Life,force:true)),17,35,"Text").Spaced(0,0,4).Put(actions);
        else if(m.Kind is ListKind.Personal or ListKind.SpotifyPlaylist && AppleMusicLinkOf(m)!=null)
            IconButton("refresh-cw",Loc.T("SyncFromAppleMusic"),()=>SyncAppleMusicAccountLinkNow(m),17,35,"Text").Spaced(0,0,4).Put(actions);
        void RadioAction()
        {
            if(RadioIdFor(m) is {} station && OnWheel(station))
                Secondary(Loc.T("ManageRadio"),"radio",StationCommand(()=>Navigate(Page.Stations)));
            else Secondary(Loc.T("AddToRadio"),"radio",StationCommand(()=>MirrorTidalListToRadio(m)));
        }
        var more=IconButton("ellipsis",Loc.T("PlaylistOptions"),null,20,35,"Text").Put(actions);
        more.Click+=(_,_)=>ListMenu(more,m);
        void FitHeading(double width)
        {
            name.FontSize=width>=1100?28:26;
            bool small=width<875;
            foreach(var (button,label) in details)
            {
                label.Visibility=small?Visibility.Collapsed:Visibility.Visible;
                button.Width=small?36:double.NaN;
                button.Padding=small?new Thickness(0):new Thickness(11,0,11,0);
            }
        }
        top.SizeChanged+=(_,e)=>{if(e.WidthChanged)FitHeading(e.NewSize.Width);};
        FitHeading(Body.ActualWidth);
        if(loading || error!=null)
        {
            void Retry()
            {
                if(dj)Run(()=>OpenDynamicDjMixAsync(true));
                else OpenList(m);
            }
            Empty(loading?Loc.T("LoadingTracks"):Loc.T("PlaylistUnavailable"),error??Loc.T("ThisMayTakeAFewSeconds"),loading?"loader":"cloud-off",
                loading?null:(!_api.SignedIn && Store.RequiresProfile?ActionButton(Loc.T("SignIn"),Account,"user-round"):ActionButton(Loc.T("Retry"),Retry,"refresh-cw"))).Put(page,0,3);
            return;
        }

        var tools=GridOf("auto * auto","auto auto").Put(page,0,1);
        var controls=H().Put(tools);
        var playActions=new List<(Button Button,TextBlock Label)>();
        Action? flushFilter=null;
        if(m.Tracks.Any(IsTrackAvailable))
        {
            void BeginList(bool shuffle)
            {
                // The routed event may belong to a page that a refresh or
                // navigation already replaced. Its button cannot own the new rows.
                if(_page!=Page.Playlist || !ReferenceEquals(OtherView.Content,page) || !SamePlaylist(_activeList,m))return;
                flushFilter?.Invoke();
                if(_visibleTracks.Count==0){Notify(Loc.T("NoTracksMatchThisFilter"));return;}
                var first=shuffle?PickShuffleStart(_visibleTracks,m):_visibleTracks[0];
                if((!GameIntegrationEnabled || !_link.Connected) && Store.Prefs.Shuffle!=shuffle){Store.Prefs.Shuffle=shuffle;SaveSoon();UpdateOrder();}
                StartFrom(first,_visibleTracks,shuffle);
            }
            void Playback(string label,bool shuffle)
            {
                string tone=shuffle?"#FFFFFF":"#111111";
                var caption=Text(label,15,tone,600).Spaced(9);
                var icon=shuffle?Icon("shuffle",19,tone):NeedsPlaybackConsent?Icon("arrow-up-right",18,tone):PlayIcon(false,17,tone);
                var button=ButtonOf(H(icon,caption),()=>BeginList(shuffle),style:"Round").Spaced(shuffle?12:0).Put(controls);
                button.Background=shuffle?BrushFor("#171717"):Brushes.White;
                AutomationProperties.SetName(button,label);
                AutomationProperties.SetAutomationId(button,shuffle?"PlaylistShuffle":"PlaylistPlay");
                playActions.Add((button,caption));
            }
            Playback(PlayCaption,false);
            Playback(Loc.T("Shuffle"),true);
        }
        var filterHost=GridOf().Put(tools,0,1,2);
        var filter=FilterBox(Loc.T(album || m.Kind==ListKind.Radio?"FindATrack":"FilterPlaylist"),out var input).Put(filterHost);
        filter.HorizontalAlignment=HorizontalAlignment.Right;
        filter.SetBinding(WidthProperty,new Binding(nameof(ActualWidth)){Source=filterHost,Mode=BindingMode.OneWay});
        _playlistFilter=input;
        input.Text=termSaved;
        if(focused)input.Loaded+=(_,_)=>{if(ReferenceEquals(input,_playlistFilter)){input.Focus();input.CaretIndex=Math.Min(input.Text.Length,caret);}};

        var filtered=GridOf("14 *").Spaced(0,4).Put(heading);
        Icon("list-filter",14,"Signal").Put(filtered);
        var matches=Text("",12.5,"Text",550).Spaced(6).Put(filtered,1);
        AutomationProperties.SetAutomationId(matches,"PlaylistMatches");
        var body=GridOf().Put(page,0,3);
        var totals=new PlaylistTotals();
        foreach(var track in m.Tracks)if(IsTrackAvailable(track))totals.Add(track);
        var found=new PlaylistTotals();
        bool partial=m.Tracks.Count<m.Total;
        bool canDate=m.Kind is ListKind.Personal or ListKind.Favorites or ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist or ListKind.Mixer or ListKind.PublicPlaylist ||
            m.Kind==ListKind.Local && !m.Id.StartsWith("track-",StringComparison.Ordinal);
        var key=(m.Kind,m.Id);
        var order=_trackOrders.GetValueOrDefault(key);
        bool showDate=canDate && totals.HasDate;

        void Describe(string? progress=null)
        {
            var suffix=m.Kind==ListKind.Radio?Loc.T("DynamicMixSuffix"):"";
            summary.Text=totals.Describe(partial,progress,m.DurationSeconds)+suffix;
            summary.ToolTip=summary.Text;
            filtered.Visibility=input.Text.Trim().Length==0?Visibility.Collapsed:Visibility.Visible;
            matches.Text=found.Describe(partial);
        }

        var sortLabel=Text("",13,"Text",600).Spaced(8);
        var sortIcon=Icon("arrow-up-down",17,"Muted");
        var sortButton=ButtonOf(H(sortIcon,sortLabel),style:"Round").Put(tools,2,1);
        sortButton.Height=40;
        AutomationProperties.SetAutomationId(sortButton,"PlaylistOrder");
        void FitToolbar(double width,double height)
        {
            // Use one line on shorter screens to preserve space for tracks.
            bool compact=height<=640;
            bool small=compact && width<795;
            bool tight=compact && width<680;
            double extra=Math.Clamp((height-640)/170,0,1);
            double gap=compact || playActions.Count==0?0:20+Math.Round(extra*12);
            top.Margin=new Thickness(0,0,0,compact?12:17);
            tools.Margin=new Thickness(0,0,0,compact?10:20+Math.Round(extra*20));
            foreach(var (button,label) in playActions)
            {
                button.MinWidth=tight?108:small?128:compact?140:160;
                button.Height=compact?42:44;
                button.Padding=new Thickness(tight?11:17,0,tight?11:17,0);
                label.FontSize=tight?13:compact?13.5:15;
            }
            Grid.SetRow(filterHost,compact?0:1);
            Grid.SetColumn(filterHost,compact?1:0);
            Grid.SetColumnSpan(filterHost,compact?1:2);
            filterHost.Margin=new Thickness(compact && playActions.Count>0?16:0,gap,0,0);
            filter.MaxWidth=compact?340:double.PositiveInfinity;
            Grid.SetRow(sortButton,compact?0:1);
            sortButton.Margin=new Thickness(small?6:12,gap,0,0);
            sortButton.Padding=small?new Thickness(0):new Thickness(12,0,12,0);
            sortButton.Width=small?36:double.NaN;
            sortLabel.Visibility=small?Visibility.Collapsed:Visibility.Visible;
        }
        page.SizeChanged+=(_,e)=>FitToolbar(e.NewSize.Width,e.NewSize.Height);
        FitToolbar(Body.ActualWidth,Body.ActualHeight);
        void RefreshSort()
        {
            // A saved date order can still become usable on a later page.
            if(!showDate && !partial && order.By==TrackField.DateAdded)
            {
                _trackOrders.Remove(key);
                order=default;
            }
            bool original=order.By==TrackField.Original;
            sortLabel.Text=Loc.T(original?"Order":order.By.ToString());
            sortIcon.Text=char.ConvertFromUtf32(Symbols[original?"arrow-up-down":order.Descending?"arrow-down":"arrow-up"]);
            sortIcon.Foreground=BrushFor(original?"Muted":"Signal");
            sortButton.Tip(original?Loc.T("Order"):sortLabel.Text+" · "+Loc.T(order.Descending?"Descending":"Ascending"));
        }

        void Sort(TrackOrder next)
        {
            if(!ReferenceEquals(input,_playlistFilter))return;
            _filterDebounce?.Stop();
            if(next.By==TrackField.Original)_trackOrders.Remove(key);
            else _trackOrders[key]=next;
            order=next;
            RefreshSort();
            Filter(preserveSelection:true);
        }
        sortButton.Click+=(_,_)=>
        {
            List<(string,string,Action)> options=[];
            foreach(var field in Enum.GetValues<TrackField>())
            {
                if(field==TrackField.DateAdded && !showDate)continue;
                bool selectedOrder=field==order.By;
                string symbol=field switch
                {
                    TrackField.Title=>"music",TrackField.Artist=>"user-round",TrackField.Album=>"disc-3",
                    TrackField.DateAdded=>"calendar",TrackField.Quality=>"audio-lines",TrackField.Duration=>"clock",_=>"list-ordered"
                };
                if(selectedOrder)symbol=field==TrackField.Original?"check":order.Descending?"arrow-down":"arrow-up";
                var next=selectedOrder && field!=TrackField.Original?new TrackOrder(field,!order.Descending):order.Next(field);
                options.Add((symbol,Loc.T(field==TrackField.Original?"OriginalOrder":field.ToString()),()=>Sort(next)));
            }
            Menu(sortButton,options.ToArray());
        };
        RefreshSort();
        void Filter(bool preserveSelection=false,bool preserveScroll=false)
        {
            var previous=preserveSelection?(_trackList as TrackTableBox)?.CaptureSelection():null;
            double offset=preserveScroll?FindScroll(_trackList)?.VerticalOffset??0:0;
            string term=input.Text.Trim();
            var shown=m.Tracks.Where(t=>IsTrackAvailable(t) && (term.Length==0 || t.Matches(term))).ToList();
            found=default;
            if(term.Length>0)foreach(var track in shown)found.Add(track);
            TrackTable(body,order.Apply(shown),term.Length==0?Loc.T("EmptyPlaylist"):Loc.T("NoResults"),
                showDate:showDate,order:order,resort:Sort);
            (_trackList as TrackTableBox)?.RestoreSelection(previous);
            if(_trackList is {} view && offset>0)view.Loaded+=(_,_)=>FindScroll(view)?.ScrollToVerticalOffset(offset);
            filtered.Visibility=term.Length==0?Visibility.Collapsed:Visibility.Visible;
            matches.Text=found.Describe(partial);
        }
        if(_isolated)
        {
            input.TextChanged+=(_,_)=>Filter();
        }
        else
        {
            var debounce=_filterDebounce=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(120)};
            debounce.Tick+=(_,_)=>
            {
                debounce.Stop();
                if(ReferenceEquals(input,_playlistFilter))Filter();
            };
            flushFilter=()=>
            {
                if(debounce.IsEnabled)
                {
                    debounce.Stop();
                    if(ReferenceEquals(input,_playlistFilter))Filter();
                }
            };
            input.TextChanged+=(_,_)=>
            {
                debounce.Stop();
                debounce.Start();
            };
        }
        input.KeyDown+=(_,e)=>
        {
            if(e.Key is not (Key.Enter or Key.Down))return;
            flushFilter?.Invoke();
            if(_trackList is not { Items.Count:>0 } list)return;
            e.Handled=true;
            if(list is TrackTableBox table)table.Anchor=0;
            list.SelectedIndex=0;
            list.ScrollIntoView(list.SelectedItem);
            if(list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem row)row.Focus();
            else list.Focus();
        };
        Filter();
        Describe();
        Grid? interruption=null;
        _appendPage=(before,total,finished,problem)=>
        {
            if(!ReferenceEquals(input,_playlistFilter))return;
            string term=input.Text.Trim();
            partial=!finished || problem!=null || total>m.Tracks.Count;
            var incoming=new List<Track>(Math.Max(0,m.Tracks.Count-before));
            for(int i=before;i<m.Tracks.Count;i++)
            {
                var track=m.Tracks[i];
                if(!IsTrackAvailable(track))continue;
                totals.Add(track);
                if(term.Length!=0 && !track.Matches(term))continue;
                if(term.Length!=0)found.Add(track);
                incoming.Add(track);
            }
            if(!partial && !totals.HasDate && order.By==TrackField.DateAdded)RefreshSort();
            // If a later page is the first with real dates, rebuild the header
            // and existing rows together. Rows without a date remain unknown.
            if(!showDate && canDate && totals.HasDate)
            {
                showDate=true;
                Filter(preserveSelection:true,preserveScroll:true);
            }
            else if(incoming.Count>0)
            {
                if(_trackList?.ItemsSource is not ObservableCollection<TrackItem> rows)Filter();
                else if(order.By==TrackField.Original)
                {
                    foreach(var track in incoming)
                    {
                        _visibleTracks.Add(track);
                        rows.Add(new TrackItem(track,rows.Count+1,track.Id==_current?.Id,IsSaved(track),CanFavorite,showDate));
                    }
                    if(SelectionBar.IsVisible)UpdateSelectionBar();
                }
                else ReplaceRowsKeepingPosition(_trackList,rows,order.Merge(_visibleTracks,incoming),showDate);
            }
            var progress=m.Tracks.Count.ToString("N0",Loc.Culture);
            if(total>m.Tracks.Count)progress+=Loc.T("CountSeparator")+total.ToString("N0",Loc.Culture);
            Describe(finished?null:Loc.F("LoadedTracks",progress));
            if(interruption!=null){page.Children.Remove(interruption);interruption=null;}
            if(problem!=null)
            {
                // A failed next page leaves the existing table usable. Keep
                // Retry independent of the title, even in a narrow pane.
                interruption=GridOf("auto * auto").Spaced(0,0,0,4).Put(page,0,2);
                Icon("cloud-off",16,"Signal").Spaced(4,0,9).Put(interruption);
                Text(Loc.T("LoadingPaused")+progress,12.5,"Text",550).Tip(problem).Spaced(0,0,8).Put(interruption,1);
                PlaylistPill(Loc.T("Retry"),()=>_retryPage?.Invoke(),"refresh-cw").Put(interruption,2);
            }
        };
        if(_trackList is {} table && (scrollSaved>0 || selected!=null))
        {
            if(selected!=null)table.SelectedIndex=selected.IndexIn(_visibleTracks);
            if(scrollSaved>0)table.Loaded+=(_,_)=>FindScroll(table)?.ScrollToVerticalOffset(scrollSaved);
        }
    }

    private void ReplaceRowsKeepingPosition(ListBox table,ObservableCollection<TrackItem> rows,List<Track> merged,bool showDate)
    {
        // A sorted page can insert tracks above the viewport. Keep the same
        // visible and selected occurrences, even for two copies of one song.
        var selected=(table as TrackTableBox)?.CaptureSelection();
        var scroll=FindScroll(table);
        double offset=scroll?.VerticalOffset??0;
        double height=rows.Count>0?(scroll?.ExtentHeight??0)/rows.Count:0;
        int anchor=height>0 && offset>0?Math.Min(rows.Count-1,(int)(offset/height)):-1;
        var updated=new TrackItem[merged.Count];
        int old=0;
        for(int i=0;i<merged.Count;i++)
        {
            var track=merged[i];
            if(old<rows.Count && ReferenceEquals(rows[old].Item,track))
            {
                if(old==anchor)offset+=(i-old)*height;
                updated[i]=rows[old++];
                updated[i].SetIndex(i+1);
            }
            else updated[i]=new TrackItem(track,i+1,track.Id==_current?.Id,IsSaved(track),CanFavorite,showDate);
        }
        _visibleTracks=merged;
        table.ItemsSource=new ObservableCollection<TrackItem>(updated);
        (table as TrackTableBox)?.RestoreSelection(selected);
        if(offset>0)scroll?.ScrollToVerticalOffset(offset);
    }

    private static Border FilterBox(string hint,out TextBox box)
    {
        var panel=GridOf("38 * auto");
        Icon("search",16,"Text").Spaced(5).Put(panel);
        var ph=Text(hint,13.5,"Muted").Spaced(5,0,6).Put(panel,1);
        ph.IsHitTestVisible=false;
        var input=box=new TextBox
        {
            Background=Brushes.Transparent,BorderThickness=new Thickness(0),
            Padding=new Thickness(5,4,8,4),FontSize=13.5,MaxLength=128
        };
        input.Put(panel,1);
        AutomationProperties.SetName(input,hint);
        AutomationProperties.SetAutomationId(input,"PlaylistFilter");
        AutomationProperties.SetAcceleratorKey(input,Loc.T("FilterKeys"));
        var keys=Text(Loc.T("FilterKeys"),11,"Muted").Spaced(4,0,12).Put(panel,2);
        var clear=IconButton("x",Loc.T("ClearSearch"),()=>{input.Clear();input.Focus();},15,28).Spaced(0,0,4).Put(panel,2);
        var frame=Card(panel,9,"#000000");
        frame.Height=40;
        frame.VerticalAlignment=VerticalAlignment.Center;
        frame.BorderThickness=new Thickness(1);
        var outline=BrushFor("#262626");
        frame.BorderBrush=outline;
        frame.Cursor=Cursors.IBeam;
        frame.PreviewMouseLeftButtonDown+=(_,_)=>{if(!clear.IsMouseOver)input.Focus();};
        input.GotKeyboardFocus+=(_,_)=>frame.BorderBrush=BrushFor("Signal");
        input.LostKeyboardFocus+=(_,_)=>frame.BorderBrush=outline;
        void Refresh()
        {
            bool blank=input.Text.Length==0;
            ph.Visibility=blank?Visibility.Visible:Visibility.Collapsed;
            clear.Visibility=blank?Visibility.Collapsed:Visibility.Visible;
            keys.Visibility=blank && panel.ActualWidth>=242?Visibility.Visible:Visibility.Collapsed;
        }
        panel.SizeChanged+=(_,e)=>{if(e.WidthChanged)Refresh();};
        input.TextChanged+=(_,_)=>Refresh();
        Refresh();
        return frame;
    }
    private void PlayEntireList(Mix list)
    {
        CheckListOwner();
        var playable=list.Tracks.Where(IsTrackAvailable).ToList();
        if(playable.Count==0){Notify(Loc.T("DjUnavailable"));return;}
        var ordered=_trackOrders.GetValueOrDefault((list.Kind,list.Id)).Apply(playable);
        PlaySelection(ordered[0],ordered,null,list);
    }

    private void PlayList(Mix list)=>Run(async()=>{
        if(list.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist)
        {
            PlaySpotifyList(list);
            return;
        }
        if(Store.RequiresProfile&&!_api.SignedIn){Account();return;}
        if(GameIntegrationEnabled && _link.Connected)
        {
            if(list.Id=="DJ_MIXER"){TuneStationInGame("DJ_MIXER",clearManualQueue:true);return;}
            if(Store.Stations.Any(s=>s.Id==list.Id)){TuneStationInGame(list.Id);return;}
            if(RadioIdFor(list) is {} mirrorId &&
               Store.Stations.Any(s=>s.Id==mirrorId))
            { TuneStationInGame(mirrorId); return; }
        }
        if(LibraryVersion(list) is {} latest && (latest.Tracks.Count>0 || latest.Total==0))list=latest;
        var revision=_profileRevision;
        NewPlayRequest();
        using var request=CancellationTokenSource.CreateLinkedTokenSource(Life);
        _playRequest=request;
        var provider=ProviderFor(list);
        try
        {
            if(provider.Personal && (list.Tracks.Count==0 || list.Tracks.Count<list.Total))
            {
                ShowPlaylist(list,true,true);
                return;
            }
            if(list.Tracks.Count==0 || list.Tracks.Count<list.Total)list=await provider.FullList(list,request.Token);
            if(request.IsCancellationRequested || revision!=_profileRevision || _playRequest!=request)return;
        }
        catch(OperationCanceledException)when(request.IsCancellationRequested){return;}
        finally{if(_playRequest==request)_playRequest=null;}
        if(list.Tracks.Count==0){Notify(Loc.T("EmptyPlaylistNotice"));return;}
        PlayEntireList(list);
    });
}

