using System.Windows.Threading;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    private sealed class SidebarDrag(Button button,Mix playlist,int index,string key,bool pinned,Point start)
    {
        public readonly Button Button=button;
        public readonly Mix Playlist=playlist;
        public readonly int Index=index;
        public readonly string Key=key;
        public readonly bool Pinned=pinned;
        public readonly Point Start=start;
        public Point Position=start;
        public double ScrollDelta;
        public bool Capturing;
        public Border? Preview;
    }

    private static readonly object SidebarDragPreviewTag=new();
    private SidebarDrag? _sidebarDrag;
    private readonly DispatcherTimer _sidebarEdgeScroll=new(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(35)};

    private void ConfigureSidebarDrag()
    {
        PreviewMouseMove+=(_,e)=>
        {
            if(_sidebarDrag is not {} drag || drag.Capturing)return;
            if(!_isolated && e.LeftButton!=MouseButtonState.Pressed){EndSidebarDrag();return;}
            MoveSidebarDrag(drag,Pointer(e,InputHints));
            if(drag.Preview!=null)e.Handled=true;
        };
        PreviewMouseLeftButtonUp+=(_,e)=>
        {
            if(_sidebarDrag is not {} drag || drag.Capturing)return;
            bool wasActive=drag.Preview!=null;
            // Windows can coalesce the last movement into the release.
            var target=MoveSidebarDrag(drag,Pointer(e,InputHints));
            if(!wasActive && drag.Preview==null)
            {
                _sidebarDrag=null;
                return; // Normal Button click, including keyboard focus.
            }
            e.Handled=true;
            EndSidebarDrag();
            if(target!=null)ReorderSidebarPlaylists(drag.Playlist,target);
        };
        PreviewMouseWheel+=(_,e)=>
        {
            if(_sidebarDrag is not {} drag || drag.Capturing)return;
            if(drag.Preview==null){EndSidebarDrag();return;}
            e.Handled=true;
            ScrollSidebarDrag(drag,-e.Delta);
        };
        Surface.LostMouseCapture+=(_,e)=>
        {
            // While starting the drag, capture moves from the button to a
            // stable surface so scrolling can recycle the original row.
            if(_sidebarDrag is {} drag && (e.OriginalSource==Surface ||
                drag.Preview==null && !drag.Capturing && e.OriginalSource==drag.Button))EndSidebarDrag();
        };
        RailScroll.IsVisibleChanged+=(_,_)=>{if(!RailScroll.IsVisible)EndSidebarDrag();};
        _sidebarEdgeScroll.Tick+=(_,_)=>
        {
            if(_sidebarDrag is {Preview:not null} drag)ScrollSidebarDrag(drag,drag.ScrollDelta);
            else _sidebarEdgeScroll.Stop();
        };
    }

    private void ScrollSidebarDrag(SidebarDrag drag,double delta)
    {
        double offset=Math.Clamp(RailScroll.VerticalOffset+delta,0,RailScroll.ScrollableHeight);
        if(offset==RailScroll.VerticalOffset)
        {
            _sidebarEdgeScroll.Stop();
            return;
        }
        RailScroll.ScrollToVerticalOffset(offset);
        RailScroll.UpdateLayout();
        if(_sidebarDrag==drag)MoveSidebarDrag(drag,drag.Position);
    }

    private void BeginSidebarDrag(Button button,Mix mix,int index,MouseButtonEventArgs e)
    {
        EndSidebarDrag();
        if(e.Handled || e.StylusDevice!=null || !button.IsLoaded || _shutting || _mini || Overlay.IsVisible ||
           _trackGesture!=null || _scrollTarget!=null || PlaylistPinKey(mix) is not {} key)return;
        // Do not swallow mouse-down. Until the drag threshold is crossed,
        // the button owns the click just as it does for Favorites.
        _sidebarDrag=new(button,mix,index,key,IsPlaylistPinned(mix),Pointer(e,InputHints));
    }

    private Mix? MoveSidebarDrag(SidebarDrag drag,Point point)
    {
        if(drag.Capturing)return null;
        if(_shutting || _mini || Overlay.IsVisible || !RailScroll.IsVisible ||
           _railStyle!=(_profileRevision,_tidalRevision,_spotifyRevision,Loc.Code,_railCollapsed) ||
           drag.Index<0 || drag.Index>=_railItems.Count || PlaylistPinKey(_railItems[drag.Index])!=drag.Key ||
           IsPlaylistPinned(_railItems[drag.Index])!=drag.Pinned ||
           drag.Preview==null && !drag.Button.IsLoaded)
        {
            EndSidebarDrag();
            return null;
        }
        drag.Position=point;
        if(drag.Preview==null)
        {
            var delta=point-drag.Start;
            if(Math.Abs(delta.X)<SystemParameters.MinimumHorizontalDragDistance &&
               Math.Abs(delta.Y)<SystemParameters.MinimumVerticalDragDistance)return null;
            if(!_isolated)
            {
                drag.Capturing=true;
                bool captured;
                try{captured=Surface.CaptureMouse();}
                finally{drag.Capturing=false;}
                if(!captured || _sidebarDrag!=drag)
                {
                    if(_sidebarDrag==drag)EndSidebarDrag();
                    else if(Surface.IsMouseCaptured)Surface.ReleaseMouseCapture();
                    return null;
                }
            }
            if(drag.Preview!=null)return null;
            var title=Text((PlaylistLabel(drag.Playlist)??"").ReplaceLineEndings(" "),13,"Text",600).Spaced(9,0,5);
            title.MaxWidth=215;
            var content=H(CollectionArt(drag.Playlist,30),title);
            if(drag.Pinned)Icon("pin",14,"Signal").Spaced(4,0,2).Put(content);
            var preview=Card(content,6,"#FA222222",7);
            preview.Tag=SidebarDragPreviewTag;
            preview.FlowDirection=Loc.Direction;
            preview.BorderBrush=BrushFor("#484848");
            preview.BorderThickness=new Thickness(1);
            drag.Preview=preview;
            InputHints.Children.Add(preview);
            preview.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            if(_railEntries.TryGetValue((drag.Playlist.Kind,drag.Playlist.Id),out var row))row.Root.Opacity=.45;
            Surface.ForceCursor=true;
        }

        double scaleY=LayoutZoom.ScaleY>0.01?LayoutZoom.ScaleY:1.0;
        double rowHeight=RailRowHeight*scaleY;
        var chip=drag.Preview;
        double x=GestureBounds(Sidebar).Right+9;
        Canvas.SetLeft(chip,Math.Clamp(x,0,Math.Max(0,InputHints.ActualWidth-chip.DesiredSize.Width)));
        Canvas.SetTop(chip,Math.Clamp(point.Y-chip.DesiredSize.Height/2,0,Math.Max(0,InputHints.ActualHeight-chip.DesiredSize.Height)));
        var viewport=GestureBounds(RailScroll);
        double edge=Math.Min(30,viewport.Height/3);
        drag.ScrollDelta=!viewport.Contains(point)?0:.85*(point.Y<viewport.Top+edge
            ? point.Y-viewport.Top-edge : Math.Max(0,point.Y-viewport.Bottom+edge))/scaleY;
        _sidebarEdgeScroll.IsEnabled=drag.ScrollDelta<0 ? RailScroll.VerticalOffset>0 :
            drag.ScrollDelta>0 && RailScroll.VerticalOffset<RailScroll.ScrollableHeight;

        Mix? NoMove(bool outside=true)
        {
            PlaylistInsertion.Visibility=Visibility.Collapsed;
            Surface.Cursor=outside?Cursors.No:Cursors.Hand;
            return null;
        }
        var rows=GestureBounds(PlaylistStack);
        if(!viewport.Contains(point) || rows.IsEmpty || point.X<rows.Left || point.X>rows.Right)return NoMove();

        // PlaylistStack holds a moving window of rows. Its top already
        // includes the virtual spacer and the current scroll offset.
        int over=_railRange.Start+(int)Math.Floor((point.Y-rows.Top)/rowHeight);
        if(over>=_railItems.Count && _railRange.End==_railItems.Count)over=_railItems.Count-1;
        if(over<_railRange.Start || over>=_railRange.End)return NoMove();
        var hovered=_railItems[over];
        if(PlaylistPinKey(hovered)==null || IsPlaylistPinned(hovered)!=drag.Pinned)return NoMove();
        double top=rows.Top+(over-_railRange.Start)*rowHeight;
        // Dropping on the centre of an adjacent row swaps the two, in either
        // direction. The edges show the exact gap for longer moves.
        bool after=point.Y>=top+rowHeight/2+(over<drag.Index?5*scaleY:-5*scaleY);
        int gap=after?over+1:over;
        int target=gap>drag.Index?gap-1:gap;
        if(target==drag.Index)return NoMove(outside:false);
        Surface.Cursor=Cursors.Hand;
        double line=after?top+rowHeight:top;
        Canvas.SetLeft(PlaylistInsertion,rows.Left+2);
        Canvas.SetTop(PlaylistInsertion,Math.Clamp(line-1,viewport.Top,Math.Max(viewport.Top,viewport.Bottom-2)));
        PlaylistInsertion.Width=Math.Max(0,rows.Width-4);
        PlaylistInsertion.Visibility=Visibility.Visible;
        return _railItems[target];
    }

    private void ClearSidebarDragPreviews()
    {
        for(int i=InputHints.Children.Count-1;i>=0;i--)
            if(InputHints.Children[i] is FrameworkElement element && ReferenceEquals(element.Tag,SidebarDragPreviewTag))
                InputHints.Children.RemoveAt(i);
    }

    private void EndSidebarDrag()
    {
        ClearSidebarDragPreviews();
        if(_sidebarDrag is not {} drag)return;
        _sidebarDrag=null;
        _sidebarEdgeScroll.Stop();
        if(drag.Preview is {} preview)
        {
            drag.Preview=null;
            PlaylistInsertion.Visibility=Visibility.Collapsed;
            InputHints.Children.Remove(preview);
            if(_railEntries.TryGetValue((drag.Playlist.Kind,drag.Playlist.Id),out var row))row.Root.Opacity=1;
            Surface.ForceCursor=false;
            Surface.ClearValue(CursorProperty);
        }
        if(drag.Button.IsMouseCaptured)drag.Button.ReleaseMouseCapture();
        if(Surface.IsMouseCaptured)Surface.ReleaseMouseCapture();
    }
}
