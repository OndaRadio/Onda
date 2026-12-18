using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private void SearchForArtist(Track track)
    {
        if(track.Artists().FirstOrDefault()?.Name is not {Length:>0} name)return;
        if(_page!=Page.Search)Navigate(Page.Search);
        else RememberPage(Page.Search,category:"Artisti");
        if(_page!=Page.Search)return;
        _searchType="Artisti";
        _clearing=true;
        try{SearchBox.Text=_term=name;}
        finally{_clearing=false;}
        Lookup();
        SearchBox.Focus();
        SearchBox.CaretIndex=SearchBox.Text.Length;
    }

    private void Lookup()
    {
        _activeList=null;
        var page=GridOf("*","auto 1 *");
        var filters=new WrapPanel{ItemHeight=46,VerticalAlignment=VerticalAlignment.Center};
        filters.Spaced(0,0,0,13).Put(page);
        Line(1,"Subtle").Put(page,0,1);
        _searchBody=GridOf("*","auto * auto").Spaced(0,6).Put(page,0,2);
        AutomationProperties.SetAutomationId(_searchBody,"SearchBody");
        var tabs=new Dictionary<string,Button>();
        void Paint()
        {
            foreach(var (type,button) in tabs)
            {
                bool selected=type==_searchType;
                button.Background=BrushFor(selected?"Text":"#161616");
                ((TextBlock)button.Content).Foreground=BrushFor(selected?"Base":"Text");
                AutomationProperties.SetItemStatus(button,Loc.T(selected?"On":"Off"));
            }
        }
        void Select(string type)
        {
            if(type==_searchType || _page!=Page.Search || _searchBody?.Tag is not SearchSession session || !session.Current(this))return;
            RememberPage(Page.Search,category:type);
            _searchType=type;
            Paint();
            RequestSearch(session);
            DrawSearch(session,reset:true);
        }
        void Tab(string type,string key,string automationId)
        {
            var button=ActionButton(Loc.T(key),()=>Select(type),null,"Input",39).Spaced(0,0,8).Put(filters);
            AutomationProperties.SetAutomationId(button,automationId);
            tabs.Add(type,button);
            button.PreviewKeyDown+=(_,e)=>
            {
                if(Keyboard.Modifiers!=ModifierKeys.None)return;
                if(e.Key==Key.Down){e.Handled=FocusSearchResults();return;}
                if(e.Key==Key.Up){e.Handled=true;SearchBox.Focus();return;}
                if(e.Key is not (Key.Right or Key.Left))return;
                var all=tabs.Keys.ToArray();
                int index=Array.IndexOf(all,type);
                string target=all[(index+all.Length+(e.Key==Key.Right?1:-1))%all.Length];
                e.Handled=true;
                tabs[target].Focus();
                Select(target);
            };
        }
        Tab("Top","SearchTop","SearchTop");
        Tab("Brani","Tracks","SearchTracks");
        Tab("Artisti","SearchArtists","SearchArtists");
        Tab("Album","Album","SearchAlbums");
        Tab("Playlist","Playlists","SearchPlaylists");
        if(!tabs.ContainsKey(_searchType))_searchType="Top";
        Paint();
        if(NeedsTidalAccess && _api.CanSearchCatalog)
            ActionButton(Loc.T("AuthorizeTidal"),RequestTidalAccess,"arrow-up-right","Text",39).Put(filters);
        SearchBox.PreviewKeyDown-=SearchKeys;
        SearchBox.PreviewKeyDown+=SearchKeys;
        OtherView.Content=page;
        SearchNow();
    }

    private ListBox? SearchList()=>_searchBody?.Children.OfType<ListBox>().FirstOrDefault()??_trackList;

    private void SearchKeys(object sender,KeyEventArgs e)
    {
        if(_page!=Page.Search || e.Key is not (Key.Down or Key.Enter) || Keyboard.Modifiers!=ModifierKeys.None)return;
        e.Handled=FocusSearchResults();
    }

    private bool FocusSearchResults()
    {
        if(SearchList() is not {Items.Count:>0} list)return false;
        if(list is TrackTableBox table)table.Anchor=0;
        list.SelectedIndex=0;
        list.ScrollIntoView(list.Items[0]);
        list.UpdateLayout();
        if(list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem first)first.Focus();
        return true;
    }

    private void DrawSearch(SearchSession session,bool reset=false)
    {
        if(!session.Current(this) || _searchBody is not {} host)return;
        var old=SearchList();
        bool hadFocus=old?.IsKeyboardFocusWithin==true;
        var selected=reset?null:old?.SelectedItem;
        double offset=reset?0:FindScroll(host)?.VerticalOffset??0;
        host.Children.Clear();_trackList=null;_visibleTracks=[];
        var data=session.Data;
        bool blank=data.Term.Length==0;
        bool tracks=_searchType=="Brani";
        var parts=SearchGroups();
        bool busy=session.Preparing || parts.Any(session.Busy.Contains);
        bool failed=parts.Any(session.Failed.Contains);
        var songs=tracks || _searchType is "Top" or "Artisti"?SearchSongs(session):[];
        var rows=tracks?[]:SearchRows(session,songs);
        bool empty=tracks?songs.Count==0:rows.Count==0;
        _searchTracks=tracks?data.Tracks?.Items??[]:[];
        _searchPage=tracks?Math.Max(0,((data.Tracks?.NextOffset??0)-1)/25):0;

        string status=failed?Loc.T(empty?"CheckYourConnectionOrTryAgain":"SearchPartial"):
            blank?Loc.T("SearchTheCatalogOrYourOwnTracks"):
            data.Term.Length<2?Loc.T("EnterAtLeastTwoCharactersToSearch"):
            !CanSearchOnline?Loc.T(_api.CanSearchCatalog?"SignInForMoreResults":"LocalResults"):
            busy?Loc.T("SearchingTheCatalog"):"";
        _searchHeading=Text(status,13,"Muted",500);
        AutomationProperties.SetLiveSetting(_searchHeading,AutomationLiveSetting.Polite);
        if(status.Length>0)
        {
            var message=GridOf("* auto").Spaced(8,4,8,4).Put(host);
            _searchHeading.MinHeight=25;
            _searchHeading.Put(message);
            if(failed)
            {
                var retry=ActionButton(Loc.T("Retry"),()=>
                {
                    if(!session.Current(this))return;
                    RequestSearch(session,retry:true);
                    DrawSearch(session);
                },"refresh-cw","Input",32).Put(message,1);
                AutomationProperties.SetAutomationId(retry,"SearchRetry");
            }
        }
        if(empty)
        {
            if(!busy)
            {
                var signIn=Store.RequiresProfile && !_api.SignedIn?ActionButton(Loc.T("SignIn"),Account):null;
                string heading=blank?"Search":_searchType=="Playlist"?"NoPlaylistsFound":"NoResults";
                Empty(Loc.T(heading),Loc.T(blank?"SearchBarHint":"TryTheArtistsNameOrADifferent"),"search",signIn).Put(host,0,1);
            }
        }
        else if(tracks)TrackTable(host,songs,Loc.T("NoResults"),1);
        else
        {
            _visibleTracks=rows.Select(r=>r.Track).OfType<Track>().ToList();
            var list=new ListBox {BorderThickness=new Thickness(0),Padding=new Thickness(0),
                HorizontalContentAlignment=HorizontalAlignment.Stretch,ItemsSource=rows,SelectionMode=SelectionMode.Single,
                ItemTemplate=(DataTemplate)FindResource("SearchResultTemplate")};
            VirtualizingPanel.SetIsVirtualizing(list,true);
            VirtualizingPanel.SetVirtualizationMode(list,VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(list,ScrollUnit.Pixel);
            VirtualizingPanel.SetCacheLength(list,new VirtualizationCacheLength(.25,.5));
            VirtualizingPanel.SetCacheLengthUnit(list,VirtualizationCacheLengthUnit.Page);
            ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(list,ScrollBarVisibility.Auto);
            list.PreviewKeyDown+=(_,e)=>
            {
                if(list.SelectedItem is not SearchResult hit || e.OriginalSource is not (ListBox or ListBoxItem))return;
                if(e.Key==Key.Enter){e.Handled=true;OpenSearchResult(hit,false);}
                if(e.Key==Key.Apps || e.Key==Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                {
                    e.Handled=true;
                    SearchResultMenu(hit,list.ItemContainerGenerator.ContainerFromItem(hit) as FrameworkElement??list);
                }
            };
            AutomationProperties.SetAutomationId(list,"SearchResults");
            AutomationProperties.SetName(list,Loc.T("Search"));
            list.Put(host,0,1);
        }
        if(!busy && !failed && _searchType!="Top" && data.More(PrimaryGroup()))
        {
            var more=ActionButton(Loc.T("MoreResults"),()=>
            {
                if(!session.Current(this))return;
                RequestSearch(session,more:true);
                DrawSearch(session);
            },"chevron-down","Input",34).Spaced(0,8).Put(host,0,2);
            more.HorizontalAlignment=HorizontalAlignment.Center;
            AutomationProperties.SetAutomationId(more,"SearchMore");
        }
        if(SearchList() is not {} current)return;
        if(selected is SearchResult result)
            current.SelectedItem=rows.FirstOrDefault(r=>r.Id==result.Id);
        if(selected is TrackItem track)
            current.SelectedItem=current.Items.OfType<TrackItem>().FirstOrDefault(t=>t.Item.Id==track.Item.Id);
        if(offset>0 || hadFocus)
            _=Dispatcher.InvokeAsync(()=>
            {
                if(!session.Current(this) || !ReferenceEquals(current,SearchList()))return;
                if(offset>0)FindScroll(current)?.ScrollToVerticalOffset(offset);
                if(hadFocus && Keyboard.FocusedElement==null && current.SelectedIndex>=0)
                    (current.ItemContainerGenerator.ContainerFromIndex(current.SelectedIndex) as ListBoxItem)?.Focus();
            },System.Windows.Threading.DispatcherPriority.Loaded);
    }

    internal static FrameworkElement SearchCollectionArt(Mix mix,double size)=>CollectionArt(mix,size);

    private bool ActiveSearchResult(SearchResult hit)=>_searchBody?.Tag is SearchSession session && session.Current(this) &&
        SearchList()?.Items.Contains(hit)==true;

    internal void OpenSearchResult(SearchResult hit,bool play)
    {
        if(!ActiveSearchResult(hit))return;
        if(hit.Track is {} song)
        {
            if(IsTrackAvailable(song))FromList(song);
            return;
        }
        if(hit.Artist is {} artist){OpenArtist(artist.Credit,hit.Seed,artist.Portrait);return;}
        if(hit.Collection is not {} list)return;
        if(play)PlayList(list);
        else OpenList(list,_api.CanSearchCatalog || list.Kind is ListKind.Mixer or ListKind.Personal);
    }

    internal void SearchResultMenu(SearchResult hit,MenuAnchor anchor)
    {
        if(!ActiveSearchResult(hit))return;
        if(hit.Track!=null)TrackMenu(anchor,hit.Track,false);
        else if(hit.Collection!=null)ListMenu(anchor,hit.Collection);
    }
}
