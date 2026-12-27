using System.Runtime.CompilerServices;
using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private const int PreviewRowHeight=50;

    // A station can own a different queue. Only preview a game queue when
    // the radio confirms both its order and our exact position in it.
    private int UpcomingCount
    {
        get
        {
            if(_queueIndex < -1 || _queueIndex>=_queue.Count)return 0;
            if(GameAudio && (_link.Current is not { Tuned:true, Shuffle:false } state ||
                state.QueueIndex!=_queueIndex || !MatchesGameQueue(state)))return 0;
            return Math.Max(0,_queue.Count-_queueIndex-1);
        }
    }

    private bool CanStartUpcoming=>CanPlayOnDesktop(_current) && !GameAudio &&
        (_current?.IsLocal==true || !Store.RequiresProfile || _api.SignedIn);

    // Polling playback must stay independent of the size of the library.
    private int UpcomingKey(int limit)
    {
        int count=Math.Min(limit,UpcomingCount);
        var key=new HashCode();
        key.Add(Loc.Code);
        key.Add(_profileRevision);
        key.Add(_queueIndex);
        key.Add(CanStartUpcoming);
        key.Add(count);
        for(int i=0;i<count;i++)key.Add(RuntimeHelpers.GetHashCode(_queue[_queueIndex+1+i]));
        return key.ToHashCode();
    }

    private void SelectUpcoming(int index,Track song,bool play)
    {
        // A shuffle, deletion or late page may have replaced this exact
        // occurrence between mouse-down and click. Never guess by title or id.
        if(_shutting || index<=_queueIndex || index>_queueIndex+UpcomingCount || !ReferenceEquals(_queue[index],song))return;
        if(play && CanStartUpcoming)
        {
            _queueIndex=index;
            StartDesktop(song);
            return;
        }
        if(_page!=Page.Queue)Navigate(Page.Queue);
        if(_page==Page.Queue)RevealTrack(song,index);
    }

    private void AttachPreviewMenu(Button button,Track song)
    {
        button.PreviewMouseRightButtonUp+=(_,e)=>{e.Handled=true;TrackMenu(AtCursor(button),song,false);};
        button.KeyDown+=(_,e)=>
        {
            if(e.Key!=Key.Apps && !(e.Key==Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))return;
            e.Handled=true;
            TrackMenu(button,song,false);
        };
    }

    private Button ContextTrack(Track song,Action select,bool play,bool history=false,bool album=false)
    {
        var row=GridOf(album?"40 1.25* * auto":"40 * auto");
        new AlbumArt(song.Cover,40,2).Put(row);
        var cue=Card(play?PlayIcon(false,13):Icon("arrow-up-right",17,"Text"),2,"#A4000000").SizeTo(40,40).Put(row);
        cue.Opacity=0;
        var labels=V(new SingleLineCell{Child=Text(song.Title,14,"Text",600)});
        if(song.Artist.Length>0)new SingleLineCell{Child=Text(song.Artist,12.5,"Muted")}.Spaced(0,2).Put(labels);
        labels.VerticalAlignment=VerticalAlignment.Center;
        labels.Spaced(12,0,12).Put(row,1);
        if(album)Text(song.Album,13,"Muted",500).Spaced(8,0,24).Put(row,2);
        Text(song.Length,12.5,"Muted",500).Put(row,album?3:2).Typography.NumeralAlignment=FontNumeralAlignment.Tabular;
        var action=Loc.T(play?"Play":history?"History":"PlaybackQueue");
        var button=ButtonOf(row,select,string.Join(" · ",new[]{action,song.Title,song.Artist}.Where(t=>t.Length>0)));
        button.Height=PreviewRowHeight;
        button.Padding=new Thickness(6,0,6,0);
        button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        void UpdateCue()=>cue.Opacity=button.IsMouseOver || button.IsKeyboardFocused && GetKeyboardCues(button)?1:0;
        button.MouseEnter+=(_,_)=>UpdateCue();
        button.MouseLeave+=(_,_)=>UpdateCue();
        button.IsKeyboardFocusedChanged+=(_,_)=>UpdateCue();
        AttachPreviewMenu(button,song);
        return button;
    }

    // Shared by Home and the side panel. Keep exact positions even if the
    // same track occurs multiple times, and never reconstruct a queue here.
    private FrameworkElement UpcomingTracks(int columns=1,int rows=6,bool album=false)
    {
        int count=Math.Min(UpcomingCount,columns*rows);
        bool play=CanStartUpcoming;
        var grid=new Grid{VerticalAlignment=VerticalAlignment.Top};
        for(int c=0;c<columns;c++)grid.ColumnDefinitions.Add(new ColumnDefinition());
        for(int r=0;r*columns<count;r++)grid.RowDefinitions.Add(new RowDefinition{Height=new GridLength(PreviewRowHeight)});
        for(int i=0;i<count;i++)
        {
            int index=_queueIndex+1+i;
            var song=_queue[index];
            int col=i%columns;
            ContextTrack(song,()=>SelectUpcoming(index,song,play),play,album:album)
                .Spaced(col==0?-6:8,0,col==columns-1?-6:8).Put(grid,col,i/columns);
        }
        return grid;
    }

    // Playback status, decoded quality and upcoming entries change independently.
    // Pausing or buffering must not replace the artwork, links or scrolled list.
    private sealed class NowDisplay(Track? song,bool tuning,int profile)
    {
        public readonly Track? Song=song;
        public readonly bool Tuning=tuning;
        public readonly int Profile=profile;
        public readonly string Language=Loc.Code;
        public readonly Grid Root=GridOf("*","auto auto auto auto *");
        public readonly ContentControl IconHost=new(){VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Left};
        public readonly TextBlock Status=Text("",14,"Text",680);
        public readonly TextBlock Quality=Text("",11.8,"Muted",500);
        public readonly Grid Section=GridOf("* auto");
        public readonly ScrollViewer List=new()
        {
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            PanningMode=PanningMode.VerticalOnly,Focusable=false
        };
        public FrameworkElement Cover=null!;
        public TextBlock? QueueLabel;
        public string? State;
        public int? ListKey;
        public int Capacity;
    }

    private NowDisplay? _nowDisplay;
    private bool _watchingPanel;

    private static string PanelHeading(string status)
    {
        if(status=="" || status=="ONDA" || status==Loc.T("PlayingState"))return Loc.T("NowPlaying");
        if(status==Loc.T("OnAirState"))return Loc.T("OnAir");
        if(status==Loc.T("FromTheRadioState"))return Loc.T("FromTheRadio");
        if(status==Loc.T("WaitingForGame"))return Loc.T("WaitingForGameTitle");
        return status[..1]+status[1..].ToLower(Loc.Culture);
    }

    private void RefreshNowPanel()
    {
        if(_shutting || !_ready)return;
        if(!_watchingPanel)
        {
            NowPanel.SizeChanged+=(_,_)=>RefreshNowPanel();
            NowPanel.IsVisibleChanged+=(_,_)=>RefreshNowPanel();
            _watchingPanel=true;
        }
        if(_nowDisplay is {} previous && (previous.Profile!=_profileRevision || previous.Language!=Loc.Code))
        {
            _nowDisplay=null;
            NowPanel.Child=null;
        }
        if(NowPanel.Visibility!=Visibility.Visible || _mini)return;
        var padding=NowPanel.Padding;
        var border=NowPanel.BorderThickness;
        double width=NowPanel.ActualWidth-padding.Left-padding.Right-border.Left-border.Right;
        double height=NowPanel.ActualHeight-padding.Top-padding.Bottom-border.Top-border.Bottom;
        if(width<1 || height<1)return;
        bool tuning=GameIntegrationEnabled && _link.Current is { Tuned:true, Id:0 };
        var song=tuning?null:_current;
        var pane=_nowDisplay;
        if(pane==null || !ReferenceEquals(pane.Song,song) || pane.Tuning!=tuning)
        {
            pane=_nowDisplay=BuildNowDisplay(song,tuning);
            NowPanel.Child=pane.Root;
        }

        // Keep the sleeve square and reserve space for at least two rows in
        // short windows. Taller displays get more tracks, not a larger poster.
        double size=Math.Floor(Math.Min(Math.Min(width,300),Math.Max(112,height-320)));
        if(pane.Cover.Width!=size)pane.Cover.SizeTo(size,size);
        string status=HeroStatus.Text;
        if(pane.State!=status)
        {
            pane.State=status;
            bool playing=status==Loc.T("PlayingState") || status==Loc.T("OnAirState");
            string title=PanelHeading(status);
            string symbol=playing?"audio-lines":status==Loc.T("Paused")?"pause":status==Loc.T("LoadingState")?"loader":"headphones";
            pane.IconHost.Content=Icon(symbol,17,playing?"Signal":"Muted");
            pane.Status.Text=title;
            pane.Status.Tip(title);
        }
        if(song!=null && pane.Quality.Text!=FooterQuality.Text)
        {
            pane.Quality.Text=FooterQuality.Text;
            pane.Quality.ToolTip=pane.Quality.Text;
            pane.Quality.Visibility=pane.Quality.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
        }
        int limit=Math.Clamp((int)Math.Ceiling((height-size-180)/PreviewRowHeight)+1,8,36);
        // Keep the existing preview on a restore; scroll and item identity
        // should survive when the same queue still fills a shorter viewport.
        pane.Capacity=Math.Max(pane.Capacity,limit);
        RefreshNowList(pane,pane.Capacity);
        var queueLabel=width<224?Visibility.Collapsed:Visibility.Visible;
        if(pane.QueueLabel is {} label && label.Visibility!=queueLabel)label.Visibility=queueLabel;
    }

    private NowDisplay BuildNowDisplay(Track? song,bool tuning)
    {
        var pane=new NowDisplay(song,tuning,_profileRevision);
        var heading=GridOf("24 * auto").Spaced(0,0,0,10).Put(pane.Root);
        heading.Height=29;
        pane.IconHost.Put(heading);
        pane.Status.Put(heading,1);
        AutomationProperties.SetAutomationId(pane.Status,"NowStatus");
        if(song!=null)
        {
            var options=IconButton("ellipsis",Loc.T("TrackOptions"),null,19,29).Spaced(3,0,-6).Put(heading,2);
            options.Click+=(_,_)=>TrackMenu(options,song,false);
            var art=ButtonOf(new AlbumArt(song.Cover,0,2,true),()=>ShowCurrentTrack(song),Loc.F("ShowTrackLink",song.Title),"Plain");
            art.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            art.VerticalContentAlignment=VerticalAlignment.Stretch;
            AttachPreviewMenu(art,song);
            pane.Cover=art.Put(pane.Root,0,1);

            var details=V().Spaced(0,12,0,0).Put(pane.Root,0,2);
            var titleRow=GridOf("* auto").Put(details);
            // An explicit empty Text value can outlive Hyperlink insertion in
            // WPF, leaving tooltips and accessibility clients with blank text.
            var title=Text(song.Title,18,"Text",730).Put(titleRow);
            title.TextWrapping=TextWrapping.Wrap;
            title.LineStackingStrategy=LineStackingStrategy.BlockLineHeight;
            title.LineHeight=22;
            title.MaxHeight=44;
            var artist=Text(song.Artist,13,"Text",500).Spaced(0,3).Put(details);
            var album=Text(song.Album,12.2,"Muted",450).Spaced(0,3).Put(details);
            MetadataLinks.Title(title,song,song.Title,ShowCurrentTrack);
            MetadataLinks.Artists(artist,song,song.Artist,ShowArtist);
            MetadataLinks.Album(album,song,"",ShowTrackAlbum);
            title.Tip(song.Title);
            artist.Tip(song.Artist);
            album.Tip(song.Album);
            if(song.Artist.Length==0)artist.Visibility=Visibility.Collapsed;
            if(song.Album.Length==0)album.Visibility=Visibility.Collapsed;
            if(song.Seconds>0)
            {
                var length=Text(song.Length,11.8,"Muted",500).Spaced(9,4).Put(titleRow,1);
                length.VerticalAlignment=VerticalAlignment.Top;
                length.Typography.NumeralAlignment=FontNumeralAlignment.Tabular;
                length.Tip(Loc.T("Duration")+" · "+song.Length);
            }
            pane.Quality.Spaced(0,6).Put(details).Visibility=Visibility.Collapsed;
            AutomationProperties.SetAutomationId(title,"NowTitle");
            AutomationProperties.SetAutomationId(artist,"NowArtist");
            AutomationProperties.SetAutomationId(album,"NowAlbum");
            AutomationProperties.SetAutomationId(pane.Quality,"NowQuality");
        }
        else
        {
            var label=Paragraph(Loc.T(tuning?"TuningInGameRadio":"NothingPlaying"),13).Spaced(9,10,9);
            label.TextAlignment=TextAlignment.Center;
            var placeholder=V(Logo(42,"Muted"),label);
            placeholder.VerticalAlignment=VerticalAlignment.Center;
            pane.Cover=Card(placeholder,7,"Panel").Put(pane.Root,0,1);
            if(!tuning && !LocalOnly)ActionButton(Loc.T("FindATrack"),FocusTrackSearch,"search","Input",35)
                .Spaced(0,12).Put(pane.Root,0,2);
        }
        AutomationProperties.SetAutomationId(pane.Cover,"NowCover");
        var next=GridOf("*","auto auto").Spaced(0,15,0,4).Put(pane.Root,0,3);
        Line(1,"Subtle").Spaced(0,0,0,8).Put(next);
        pane.Section.Put(next,0,1);
        pane.List.Spaced(-6,0,-6).Put(pane.Root,0,4);
        AutomationProperties.SetAutomationId(pane.List,"NowList");
        return pane;
    }

    private void RefreshNowList(NowDisplay pane,int limit)
    {
        bool hasNext=UpcomingCount>0;
        bool offerHistory=!LocalOnly && !hasNext && _page!=Page.History;
        var key=new HashCode();
        key.Add(UpcomingKey(limit));
        key.Add(_availabilityRevision);
        key.Add(GameAudio);
        key.Add(_queue.Count==0);
        if(offerHistory)
            for(int i=0;i<Math.Min(limit+1,Store.History.Count);i++)key.Add(RuntimeHelpers.GetHashCode(Store.History[i]));
        int signature=key.ToHashCode();
        if(pane.ListKey==signature)return;
        pane.ListKey=signature;
        BuildNowList(pane,limit,hasNext,offerHistory);
    }

    // Keep callbacks and captured tracks off the playback timer's hot path.
    private void BuildNowList(NowDisplay pane,int limit,bool hasNext,bool offerHistory)
    {
        // Recent plays are navigation shortcuts only, never a continuation
        // of a playlist which has reached its end.
        var recent=offerHistory ? Store.History.Where(t=>t.Id!=pane.Song?.Id && IsTrackAvailable(t)).Take(limit).ToList() : [];
        bool history=recent.Count>0;
        pane.Section.Children.Clear();
        var caption=Loc.T(history?"RecentlyPlayed":"UpNext");
        Text(caption,14,"Text",680).Tip(caption).Put(pane.Section);
        AutomationProperties.SetName(pane.List,caption);
        pane.QueueLabel=history?null:Text(Loc.T("Queue"),12,"Muted",550);
        var go=ButtonOf(pane.QueueLabel==null?Icon("arrow-up-right",15,"Muted"):
            H(pane.QueueLabel,Icon(Loc.Direction==FlowDirection.RightToLeft?"chevron-left":"chevron-right",14,"Muted").Spaced(3)),
            ()=>ShowPreviewSource(history),Loc.T(history?"History":"PlaybackQueue"));
        go.Padding=new Thickness(5,6,5,6);
        go.Spaced(2,0,-6).Put(pane.Section,1);
        AutomationProperties.SetAutomationId(go,"NowShowAll");
        FrameworkElement content;
        if(hasNext)content=UpcomingTracks(rows:limit);
        else if(history)
        {
            var list=V();
            foreach(var item in recent)
                ContextTrack(item,()=>{Navigate(Page.History);if(_page==Page.History)RevealTrack(item);},false,true)
                    .Spaced(-6,0,-6).Put(list);
            content=list;
        }
        else
        {
            string empty=GameAudio?"NoTracksToShow":_queue.Count==0?"YourQueueIsEmpty":"YouveReachedTheEndOfTheQueue";
            content=Paragraph(Loc.T(empty),12.5);
        }
        pane.List.Content=content.Spaced(6,0,6);
        pane.List.ScrollToTop();
    }

    private void ShowPreviewSource(bool history)
    {
        var target=history?Page.History:Page.Queue;
        if(_page!=target)Navigate(target);
        if(_page==Page.Queue && _queueIndex>=0 && _queueIndex<_queue.Count && _queue[_queueIndex].Id==_current?.Id)
            RevealTrack(_queue[_queueIndex],_queueIndex);
    }
}
