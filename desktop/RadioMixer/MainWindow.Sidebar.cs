using System.Globalization;
using System.Windows.Automation;
using System.Windows.Threading;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private const int RailRowHeight=50;
    private readonly Brush _railInactive=ColorOf("#999999");
    private readonly Dictionary<(ListKind,string),SidebarEntry> _railEntries=[];
    private List<Mix> _railItems=[];
    private (int Start,int End) _railRange;
    private (int Profile,int Tidal,int Spotify,string Language,bool Compact)? _railStyle;
    private bool _railPending;
    private TextBox? _railFilter;
    private Button? _railFind;
    private Button? _railAdd;
    private Border? _railEditor;
    private bool _railFiltering;
    private string _railQuery="";
    private (ListKind Kind,string Id)? _railSelection;

    // Several page/queue/cache callbacks can arrive together. Let the active
    // view settle first, particularly while navigating between two playlists.
    private void RefreshSidebar()
    {
        if(!_ready || _shutting || _railPending)return;
        _railPending=true;
        Dispatcher.InvokeAsync(()=>
        {
            _railPending=false;
            if(_shutting)return;
            var style=(_profileRevision,_tidalRevision,_spotifyRevision,Loc.Code,_railCollapsed);
            if(_railStyle!=style)
            {
                EndSidebarDrag();
                if(_railStyle==null)
                {
                    RailScroll.ScrollChanged+=SidebarScrolled;
                    // Enter the list once with Tab, then move between rows
                    // with arrows instead of tabbing through a whole library.
                    KeyboardNavigation.SetTabNavigation(PlaylistStack,KeyboardNavigationMode.Once);
                }
                bool newOwner=_railStyle is not {} old || old.Profile!=_profileRevision || old.Tidal!=_tidalRevision || old.Spotify!=_spotifyRevision;
                if(newOwner)
                {
                    _railFiltering=false;
                    _railQuery="";
                    _railSelection=null;
                    RailScroll.ScrollToTop();
                }
                // Compact and expanded use the same buttons and cover images.
                // Never reuse them across providers, profile changes or languages.
                if(newOwner || _railStyle?.Language!=Loc.Code)
                {
                    _railEntries.Clear();
                    PlaylistStack.Children.Clear();
                }
                _railStyle=style;
                BuildPlaylistTools();
            }
            foreach(var button in Nav.Children.OfType<Button>())
            {
                var page=(Page)button.Tag;
                var (caption,icon)=_tabs[page];
                bool selected=page==_page || page==Page.Library && _page==Page.Favorites;
                button.Background=selected?BrushFor("Input"):Brushes.Transparent;
                button.Foreground=selected?BrushFor("Text"):_railInactive;
                button.HorizontalContentAlignment=_railCollapsed?HorizontalAlignment.Center:HorizontalAlignment.Stretch;
                button.ToolTip=_railCollapsed?caption.Text:null;
                caption.Foreground=button.Foreground;
                caption.Visibility=_railCollapsed?Visibility.Collapsed:Visibility.Visible;
                icon.Width=38;
                if(icon.Child is TextBlock glyph)glyph.FontSize=17;
            }
            string query=_railCollapsed?"":_railQuery.Trim();
            var items=FilteredSidebarPlaylists(query).ToList();
            if(_sidebarDrag!=null && !_railItems.Select(m=>(m.Kind,m.Id)).SequenceEqual(items.Select(m=>(m.Kind,m.Id))))
                EndSidebarDrag();
            _railItems=items;
            UpdateSidebarRows();
            // Reveal a newly opened list once. Playback ticks and background
            // updates must not pull the user back while browsing the sidebar.
            (ListKind Kind,string Id)? selection=_page==Page.Playlist && _activeList is {} active
                ? (active.Kind,active.Id) : null;
            if(selection!=_railSelection && selection is {} target)
            {
                int index=_railItems.FindIndex(m=>(m.Kind,m.Id)==target);
                if(index>=0)RevealSidebarRow(index);
            }
            _railSelection=selection;
        },DispatcherPriority.DataBind);
    }

    private IEnumerable<Mix> FilteredSidebarPlaylists(string query)=>
        SidebarPlaylists().Where(m=>m.Id!="DJ_MIXER" && !string.IsNullOrEmpty(m.Id))
            .DistinctBy(m=>(m.Kind,m.Id))
            .Where(m=>query.Length==0 || Loc.Culture.CompareInfo.IndexOf(PlaylistLabel(m)??"",query,
                CompareOptions.IgnoreCase|CompareOptions.IgnoreNonSpace)>=0)
            .OrderBy(SidebarPlaylistPosition);

    private IEnumerable<Mix> SidebarPlaylists()
    {
        if(TidalLinked || SpotifyLinked)
        {
            if(TidalLinked)
            {
                // Only materialise the full favourites list on activation.
                int favorites=TidalFavoritesDisplayCount;
                if(favorites>0)yield return new Mix("favorites",Loc.T("TidalFavorites"),"",favorites,[],ListKind.Favorites);
                foreach(var mix in _tidalLibrary)
                    if(mix.Kind==ListKind.Personal && mix.Id!="favorites")yield return mix;
            }
            if(SpotifyLinked)
            {
                int favorites=SpotifyFavoritesDisplayCount;
                if(favorites>0)yield return new Mix(SpotifyFavoritesId,Loc.T("SpotifyFavorites"),"",favorites,[],ListKind.SpotifyFavorites);
                foreach(var mix in _spotifyLibrary)
                    if(mix.Kind==ListKind.SpotifyPlaylist && mix.Id!=SpotifyFavoritesId)yield return mix;
            }
            yield break;
        }
        foreach(var mix in MixerSidebarLibrary())
        {
            if(mix.Kind is ListKind.Favorites or ListKind.SpotifyFavorites && DisplayTrackCount(mix)==0)continue;
            // A station may supply missing artwork, never library membership.
            if(mix.Tracks.Count==0 && mix.Total>0 && string.IsNullOrEmpty(mix.Cover) &&
                mix.Covers is not {Length:>0} && _stationData.TryGetValue(mix.Id,out var station) &&
                SamePlaylist(station,mix) && station.Tracks.Count==mix.Total)
                yield return mix with { Tracks=station.Tracks };
            else yield return mix;
        }
    }

    private IEnumerable<Mix> AccountPlaylists()=>
        FilteredSidebarPlaylists("").Where(m=>m.Kind is not (ListKind.Favorites or ListKind.SpotifyFavorites));

    private IEnumerable<Mix> MixerSidebarLibrary()
    {
        if(!_api.SignedIn)return [];
        var mirrors=Store.Prefs.TidalMirrors.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        mirrors.UnionWith(Store.Prefs.SpotifyMirrors.Values);
        mirrors.UnionWith(Store.Prefs.SpotifySources.Keys);
        mirrors.UnionWith(Store.Prefs.StationSources.Keys);
        return _library.Where(m=>m.Kind!=ListKind.Radio && !mirrors.Contains(m.Id));
    }

    private Mix? CurrentSidebarMix(Mix mix)
    {
        // A refresh may have deleted or replaced this item since mouse-down.
        // Resolve its owner and identity again, never by its display name.
        if(_shutting || _railStyle is not {} owner || owner.Profile!=_profileRevision ||
            owner.Tidal!=_tidalRevision || owner.Spotify!=_spotifyRevision)return null;
        if(mix.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist)
            return SpotifyLinked ? LibraryVersion(mix) : null;
        if(TidalLinked)
            return mix.Kind is ListKind.Personal or ListKind.Favorites ? LibraryVersion(mix) : null;
        if(SpotifyLinked)return null;
        return MixerSidebarLibrary().FirstOrDefault(m=>SamePlaylist(m,mix));
    }

    private void BuildPlaylistTools()
    {
        var tools=V();
        var heading=GridOf("* auto auto").Spaced(0,_railCollapsed?18:25,0,5).Put(tools);
        var add=_railAdd=IconButton("plus",Loc.T("NewPlaylist"),null,17,30,"Muted");
        AutomationProperties.SetAutomationId(add,"SidebarNewPlaylist");
        add.Click+=(_,_)=>SidebarCreate(add);
        add.Put(heading,_railCollapsed?0:2);
        _railFilter=null;_railEditor=null;_railFind=null;
        if(!_railCollapsed)
        {
            Text(Loc.T("Playlists"),13.5,"Dim",650).Spaced(1,0,4).Put(heading);
            _railFind=IconButton("search",Loc.T("FilterPlaylists"),ToggleSidebarFilter,15,30).Put(heading,1);
            AutomationProperties.SetAutomationId(_railFind,"SidebarFind");
            _railFind.Background=_railFiltering?BrushFor("Input"):Brushes.Transparent;
            var editor=GridOf("auto * auto");
            Icon("search",14,"Muted").Spaced(9,0,2).Put(editor);
            var input=new TextBox
            {
                FontSize=12.5, BorderThickness=new Thickness(0), Padding=new Thickness(6,0,0,0),
                MaxLength=130, Text=_railQuery, Background=Brushes.Transparent, Height=31,
                VerticalContentAlignment=VerticalAlignment.Center
            }.Tip(Loc.T("FilterPlaylists")).Put(editor,1);
            AutomationProperties.SetAutomationId(input,"SidebarFilter");
            _railFilter=input;
            var hint=Text(Loc.T("FilterPlaylists"),12,"Muted").Spaced(6).Put(editor,1);
            hint.IsHitTestVisible=false;
            hint.Visibility=input.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
            input.TextChanged+=(_,_)=>
            {
                _railQuery=input.Text;
                hint.Visibility=input.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
                RailScroll.ScrollToTop();
                RefreshSidebar();
            };
            void FilterKey(object sender,KeyEventArgs e)
            {
                if(e.Key is not (Key.Enter or Key.Down))return;
                e.Handled=true;
                if(e.Key==Key.Down)
                {
                    SetKeyboardCues(true);
                    if(_railPending)Dispatcher.InvokeAsync(()=>
                    {
                        if(input==_railFilter && input.IsKeyboardFocusWithin)FocusSidebarRow(0);
                    },DispatcherPriority.Loaded);
                    else FocusSidebarRow(0);
                    return;
                }
                string query=input.Text.Trim();
                var match=_railPending ? FilteredSidebarPlaylists(query).FirstOrDefault()
                    : _railItems.FirstOrDefault();
                if(match!=null && CurrentSidebarMix(match) is {} mix)OpenList(mix);
            }
            // TextBox consumes arrow keys before its bubbling KeyDown.
            input.PreviewKeyDown+=FilterKey;
            input.KeyDown+=FilterKey;
            IconButton("x",Loc.T("Close"),ToggleSidebarFilter,15,28).Put(editor,2);
            _railEditor=Card(editor,7,"Input").Spaced(3,0,3,7).Put(tools);
            _railEditor.Visibility=_railFiltering?Visibility.Visible:Visibility.Collapsed;
        }
        PlaylistTools.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        PlaylistTools.Content=tools;
    }

    private void ToggleSidebarFilter()
    {
        if(_railFilter==null || _railEditor==null || _railFind==null)return;
        bool open=_railFiltering=_railEditor.Visibility!=Visibility.Visible;
        _railEditor.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        _railFind.Background=open?BrushFor("Input"):Brushes.Transparent;
        if(open)_railFilter.Focus();
        else {_railFilter.Clear();_railFind.Focus();}
    }

    private bool DismissSidebarFilter(object? source=null)
    {
        if(_railFilter is not { IsVisible:true } input ||
            (!input.IsKeyboardFocusWithin && !ReferenceEquals(input,source)))return false;
        ToggleSidebarFilter();
        return true;
    }

    private void SidebarCreate(Button anchor)
    {
        List<(string,string,Action)> items=[];
        if(TidalLinked)items.Add(("plus",Loc.T("NewOnTidal"),()=>NewPlaylist(null,true)));
        if(SpotifyLinked)items.Add(("plus",Loc.T("NewOnSpotify"),()=>NewSpotifyPlaylist(null)));
        if(_api.SignedIn && !_api.Personal)
        {
            items.Add(("plus",Loc.T("NewOnRadioMixer"),()=>NewPlaylist(null,false)));
            items.Add(("import",Loc.T("ImportPlaylist"),ImportDialog));
        }
        if(items.Count==0)Account();
        else if(items.Count==1)items[0].Item3();
        else Menu(anchor,items.ToArray());
    }

    private void SidebarScrolled(object sender,ScrollChangedEventArgs e)
    {
        if(e.OriginalSource!=RailScroll)return;
        // Let the scrollbar occupy the gutter, so the cover centres remain
        // aligned with the navigation icons when the library grows or shrinks.
        if(e.ViewportWidthChange!=0 || e.ExtentHeightChange!=0)
            RailScroll.Margin=new Thickness(0,0,
                RailScroll.ComputedVerticalScrollBarVisibility==Visibility.Visible?-Sidebar.Padding.Right:0,0);
        if(e.VerticalChange!=0 || e.ViewportHeightChange!=0)UpdateSidebarRows(false);
        if(e.ViewportHeightChange>0 && e.ViewportHeightChange==e.ViewportHeight && _railSelection is {} target)
        {
            int index=_railItems.FindIndex(m=>(m.Kind,m.Id)==target);
            if(index>=0)RevealSidebarRow(index);
        }
    }

    private void RevealSidebarRow(int index)
    {
        if(RailScroll.ViewportHeight<=0)return;
        double top=index*RailRowHeight;
        if(top<RailScroll.VerticalOffset)RailScroll.ScrollToVerticalOffset(top);
        else if(top+RailRowHeight>RailScroll.VerticalOffset+RailScroll.ViewportHeight)
            RailScroll.ScrollToVerticalOffset(top+RailRowHeight-Math.Max(RailRowHeight,RailScroll.ViewportHeight));
    }

    private void FocusSidebarRow(int index)
    {
        if(index<0 || index>=_railItems.Count)return;
        var target=_railItems[index];
        var key=(target.Kind,target.Id);
        RevealSidebarRow(index);
        if(_railEntries.TryGetValue(key,out var entry)){entry.Focus();return;}
        // Home/End and page jumps can land outside the realized buffer.
        // Defer focus until WPF has applied the new scroll offset.
        var owner=_railStyle;
        Dispatcher.InvokeAsync(()=>
        {
            if(!_shutting && !Overlay.IsVisible && _railStyle==owner &&
                _railEntries.TryGetValue(key,out var row))row.Focus();
        },DispatcherPriority.Loaded);
    }

    private void SidebarRowKeyDown(KeyEventArgs e,int index)
    {
        if(Keyboard.Modifiers!=ModifierKeys.None)return;
        int step=Math.Max(1,(int)(RailScroll.ViewportHeight/RailRowHeight));
        int target=e.Key switch
        {
            Key.Home=>0,
            Key.End=>_railItems.Count-1,
            Key.Up=>index-1,
            Key.Down=>index+1,
            Key.PageUp=>Math.Max(0,index-step),
            Key.PageDown=>Math.Min(_railItems.Count-1,index+step),
            _=>-1
        };
        if(target<0 || target>=_railItems.Count)return;
        e.Handled=true;
        SetKeyboardCues(true);
        FocusSidebarRow(target);
    }

    private void UpdateSidebarRows(bool refresh=true)
    {
        // Keep only the viewport plus a small keyboard/scroll buffer alive.
        // Leave the rest as measured space so the scrollbar never changes size.
        int last=_railItems.Count;
        int visible=(int)Math.Ceiling(RailScroll.ViewportHeight/RailRowHeight);
        int offset=Math.Clamp((int)(RailScroll.VerticalOffset/RailRowHeight),0,Math.Max(0,last-visible));
        int start=Math.Max(0,offset-5);
        int end=Math.Min(last,offset+visible+6);
        if(!refresh && _railRange==(start,end))return;
        _railRange=(start,end);
        PlaylistStack.Margin=new Thickness(0,start*RailRowHeight,0,(last-end)*RailRowHeight);
        var rows=PlaylistStack.Children;
        if(last==0)
        {
            if(_sidebarDrag!=null)EndSidebarDrag();
            _railEntries.Clear();
            rows.Clear();
            if(!_railCollapsed)
                Paragraph(Loc.T(!string.IsNullOrWhiteSpace(_railQuery)?"NoPlaylistsFound":
                    WaitingForLibrary?"Loading":LibraryReadFailed?"PlaylistUnavailable":_tidalLoading || _tidalConnecting?"LoadingTidalLibrary":
                    _spotifyLoading || _spotifyConnecting?"LoadingSpotifyLibrary":"NoPlaylists"),12)
                    .Spaced(2,8,7).Put(PlaylistStack);
            return;
        }
        var keep=new HashSet<(ListKind,string)>();
        for(int i=start;i<end;i++)keep.Add((_railItems[i].Kind,_railItems[i].Id));
        if(_sidebarDrag is {Preview:null} pending && !keep.Contains((pending.Playlist.Kind,pending.Playlist.Id)))
            EndSidebarDrag();
        foreach(var key in _railEntries.Keys.Where(k=>!keep.Contains(k)).ToArray())
        {
            rows.Remove(_railEntries[key].Root);
            _railEntries.Remove(key);
        }
        for(int i=start;i<end;i++)
        {
            var mix=_railItems[i];
            var key=(mix.Kind,mix.Id);
            bool needsUpdate=refresh;
            if(!_railEntries.TryGetValue(key,out var entry))
            {
                _railEntries.Add(key,entry=new SidebarEntry(this,mix));
                needsUpdate=true;
            }
            if(needsUpdate)
            {
                entry.SetCompact(_railCollapsed);
                entry.Root.Opacity=_sidebarDrag is {Preview:not null} drag && drag.Index==i ? .45 : 1;
                bool active=_page==Page.Playlist && SamePlaylist(_activeList,mix);
                bool source=GameIntegrationEnabled && _link.Connected
                    ? _link.Current is { Tuned:true,ManualQueue:false } live && live.StationId==mix.Id
                    : IsPlaybackSource(mix);
                entry.Update(mix,PlaylistLabel(mix),DisplayTrackCount(mix),i,last,active,source?HeroStatus.Text:"",IsPlaylistPinned(mix));
            }
            if(rows.Count<=i-start || rows[i-start]!=entry.Root)
            {
                if(entry.Root.Parent==PlaylistStack)rows.Remove(entry.Root);
                rows.Insert(i-start,entry.Root);
            }
        }
        while(rows.Count>end-start)rows.RemoveAt(rows.Count-1);
    }

    private sealed class SidebarEntry
    {
        public Mix Playlist=>_mix;
        public readonly Grid Root=GridOf();
        private readonly Button _open;
        private readonly Button _options;
        private readonly StackPanel _info;
        private readonly Border _badge;
        private readonly ContentControl _cover;
        private readonly TextBlock _title=Text("",13.5,"Text",600);
        private readonly TextBlock _detail=Text("",12.25,"Muted",500);
        private readonly Button? _pin;
        private readonly TextBlock _signal=Icon("audio-lines",16,"Signal");
        private Mix _mix;
        private int _index;
        private bool _hasState;
        private bool? _compact;
        private string? _imageKey;

        public void Focus()=>_open.Focus();

        public SidebarEntry(MainWindow window,Mix mix)
        {
            _mix=mix;
            Root.Height=RailRowHeight;
            var content=GridOf("38 *");
            _cover=new ContentControl{Width=36,Height=36,VerticalAlignment=VerticalAlignment.Center,
                HorizontalAlignment=HorizontalAlignment.Center}.Put(content);
            _open=ButtonOf(content,()=>
            {
                if(window.CurrentSidebarMix(_mix) is {} current)window.OpenList(current);
            }).Spaced(0,1,0,1).Put(Root);
            AutomationProperties.SetAutomationId(_open,"SidebarPlaylist");
            _open.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            _open.Padding=new Thickness(0);
            void ShowOptions(MenuAnchor anchor,bool includePin=true)
            {
                if(window.CurrentSidebarMix(_mix) is {} current)window.ListMenu(anchor,current,includePin);
            }
            _open.MouseRightButtonUp+=(_,e)=>{e.Handled=true;ShowOptions(AtCursor(_open));};
            _open.KeyDown+=(_,e)=>
            {
                if(e.Key==Key.Apps || e.Key==Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                {e.Handled=true;ShowOptions(_open);}
                else window.SidebarRowKeyDown(e,_index);
            };
            _pin=window.PlaylistPinButton(()=>_mix,"SidebarPlaylistPin",15,28);
            if(_pin!=null)
                _open.PreviewMouseLeftButtonDown+=(_,e)=>window.BeginSidebarDrag(_open,_mix,_index,e);
            _pin?.Put(Root);
            _badge=Card(_signal,9,"Base").SizeTo(19,19).Put(Root);
            _badge.IsHitTestVisible=false;
            _badge.HorizontalAlignment=HorizontalAlignment.Right;
            _info=V(new SingleLineCell{Child=_title},new SingleLineCell{Child=_detail}.Spaced(0,1))
                .Spaced(11,0,_pin==null?32:60).Put(content,1);
            _info.VerticalAlignment=VerticalAlignment.Center;
            _options=IconButton("ellipsis",Loc.T("PlaylistOptions"),null,17,28).Spaced(0,0,3).Put(Root);
            _options.Click+=(_,_)=>ShowOptions(_options,includePin:false);
            AutomationProperties.SetAutomationId(_options,"SidebarPlaylistOptions");
            _options.IsTabStop=false;
            _options.HorizontalAlignment=HorizontalAlignment.Right;
            Root.MouseEnter+=(_,_)=>RevealActions();
            Root.MouseLeave+=(_,_)=>RevealActions();
        }

        public void SetCompact(bool compact)
        {
            if(_compact==compact)return;
            _compact=compact;
            Grid.SetColumnSpan(_cover,compact?2:1);
            _info.Visibility=compact?Visibility.Collapsed:Visibility.Visible;
            _badge.VerticalAlignment=compact?VerticalAlignment.Bottom:VerticalAlignment.Center;
            _badge.Background=compact?BrushFor("Base"):Brushes.Transparent;
            _badge.Spaced(0,0,compact?0:8);
            if(_pin==null)return;
            _pin.HorizontalAlignment=compact?HorizontalAlignment.Left:HorizontalAlignment.Right;
            _pin.VerticalAlignment=compact?VerticalAlignment.Bottom:VerticalAlignment.Center;
            _pin.Background=compact?BrushFor("Base"):Brushes.Transparent;
            _pin.Width=_pin.Height=compact?21:28;
            ((TextBlock)_pin.Content).FontSize=compact?12:15;
            _pin.Spaced(0,0,compact?0:31);
        }

        private static string SourceName(Mix mix)=>mix.Kind switch
        {
            ListKind.Favorites or ListKind.Personal or ListKind.PublicPlaylist=>"TIDAL",
            ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist=>"Spotify",
            _=>"ONDA"
        };

        public void Update(Mix mix,string title,int displayCount,int index,int total,bool active,string status,bool pinned)
        {
            _mix=mix;
            _index=index;
            string? symbol=string.IsNullOrEmpty(status)?null:
                status==Loc.T("PlayingState") || status==Loc.T("OnAirState")?"audio-lines":
                status==Loc.T("Paused")?"pause":status==Loc.T("LoadingState")?"loader":null;
            _hasState=symbol!=null;
            if(symbol!=null)
            {
                _signal.Text=char.ConvertFromUtf32(Symbols[symbol]);
                _signal.Foreground=BrushFor(symbol=="audio-lines"?"Signal":"Muted");
            }
            if(_pin!=null)UpdatePlaylistPinButton(_pin,title,pinned);
            var state=_hasState?status:"";
            if(pinned)state=Loc.T("PinnedPlaylist")+(_hasState?" · "+status:"");
            AutomationProperties.SetItemStatus(_open,state);
            AutomationProperties.SetPositionInSet(_open,index+1);
            AutomationProperties.SetSizeOfSet(_open,total);
            _open.Background=active?BrushFor("Input"):Brushes.Transparent;
            _title.Text=title;
            var count=Format.Count(displayCount);
            _detail.Text=count;
            _open.Tip(title+"\n"+SourceName(mix)+" · "+count+(pinned?" · "+Loc.T("PinnedPlaylist"):""));
            var imageKey=mix.Cover+"|"+string.Join("|",mix.Covers??[])+"|"+
                string.Join("|",mix.Tracks.Take(24).Select(t=>t.Cover));
            if(_imageKey!=imageKey)
            {
                _imageKey=imageKey;
                var art=CollectionArt(mix,36);
                _cover.Content=art is AlbumArt {Cover.Length:0}
                    ? Card(Icon("list-music",17,"Muted"),2,"Panel").SizeTo(36,36)
                    : art;
            }
            RevealActions();
        }

        private void RevealActions()
        {
            bool hover=_compact==false && Root.IsMouseOver;
            _options.Visibility=hover?Visibility.Visible:Visibility.Collapsed;
            _badge.Visibility=_hasState && !hover?Visibility.Visible:Visibility.Collapsed;
        }
    }
}
