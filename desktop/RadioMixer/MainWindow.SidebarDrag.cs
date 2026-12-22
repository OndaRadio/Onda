using System.Windows.Media.Animation;
using System.Windows.Threading;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    private sealed record SidebarDrop(Mix? Target,string? FolderId,bool After=false);

    private sealed class SidebarDrag(SidebarEntry entry,Button button,SidebarRow source,int index,string key,
        bool pinned,Point start,double grip,string? owner)
    {
        public readonly SidebarEntry Entry=entry;
        public readonly Button Button=button;
        public readonly SidebarRow Source=source;
        public Mix? Playlist=>Source.Playlist;
        public string? FolderId=>Source.Folder?.Id;
        public int BlockLength=>Playlist==null && Source.Folder is {Collapsed:false} ? 1+Source.MemberCount : 1;
        public readonly int Index=index;
        public readonly string Key=key;
        public readonly bool Pinned=pinned;
        public readonly string? Owner=owner;
        public readonly Point Start=start;
        public readonly double Grip=grip;
        public int Slot=index;
        public Point Position=start;
        public double ScrollDelta;
        public bool Capturing;
        public Border? Preview;
    }

    // The slot stays in the StackPanel. Its actual content, including the
    // current artwork, pin and playback state, travels with the pointer.
    private sealed partial class SidebarEntry
    {
        private readonly Grid _rowContent=GridOf();
        private double _shift;
        private FrameworkElement? _dropHint;
        private (string? Name,bool Root) _destination;

        public void Lift(Border layer)
        {
            Root.Children.Remove(_rowContent);
            layer.Child=_rowContent;
            RevealActions();
        }

        public void Dock(Border layer)
        {
            ShowDestination(null);
            layer.Child=null;
            _rowContent.Put(Root);
            RevealActions();
        }

        // The moving row can cover a folder's name. Show the destination
        // on its second line, or a small badge in the cover-only sidebar.
        public void ShowDestination(string? name,bool root=false)
        {
            if(_destination==(name,root))return;
            _destination=(name,root);
            if(_dropHint?.Parent is Panel host)host.Children.Remove(_dropHint);
            _dropHint=null;
            if(_detail.Parent is SingleLineCell detailCell)
                detailCell.Visibility=name==null?Visibility.Visible:Visibility.Collapsed;
            if(name==null)return;
            var glyph=Icon(root?"folder-output":"folder-input",12,"Signal");
            if(_compact==true)
            {
                _dropHint=Card(glyph,9,"Base").SizeTo(19,19).Put(_rowContent);
                _dropHint.HorizontalAlignment=HorizontalAlignment.Right;
                _dropHint.VerticalAlignment=VerticalAlignment.Top;
                return;
            }
            var hint=GridOf("16 *").Spaced(0,1).Put(_info);
            glyph.Put(hint);
            Text(name,12.25,"Signal",500).Spaced(3).Put(hint,1);
            _dropHint=hint;
        }

        public void Shift(double offset,bool animate)
        {
            if(_shift==offset && (animate || Root.RenderTransform is not TranslateTransform {HasAnimatedProperties:true}))return;
            _shift=offset;
            if(Root.RenderTransform is not TranslateTransform slide)
            {
                slide=new TranslateTransform();
                Root.RenderTransform=slide;
            }
            double previous=slide.Y;
            slide.BeginAnimation(TranslateTransform.YProperty,null);
            slide.Y=offset;
            if(!animate || Math.Abs(previous-offset)<.5)return;
            slide.BeginAnimation(TranslateTransform.YProperty,new DoubleAnimation(previous,offset,TimeSpan.FromMilliseconds(115))
            {
                EasingFunction=new QuadraticEase{EasingMode=EasingMode.EaseOut},
                FillBehavior=FillBehavior.Stop
            });
        }
    }

    private static double SidebarRowShift(SidebarDrag drag,int index)=>
        index>drag.Index && index<=drag.Slot ? -RailRowHeight :
        index<drag.Index && index>=drag.Slot ? RailRowHeight : 0;

    // Project the whole folder into its new slot, including expanded members.
    // Hit testing stays on the original slots. The viewport can still recycle
    // rows even if the group being moved is taller than the viewport.
    private SidebarRow DisplaySidebarRow(int index)
    {
        if(_sidebarDrag is {Preview:not null,Playlist:null} drag && drag.Slot!=drag.Index)
        {
            int from=drag.Index,to=drag.Slot,count=drag.BlockLength;
            if(index>=to && index<to+count)index=from+(index-to);
            else if(to>from && index>=from && index<to)index+=count;
            else if(to<from && index>=to+count && index<from+count)index-=count;
        }
        return _railRows[index];
    }

    private void SetSidebarSlot(SidebarDrag drag,int slot)
    {
        if(drag.Slot==slot)return;
        drag.Slot=slot;
        if(drag.Playlist==null)
        {
            UpdateSidebarRows();
            return;
        }
        bool animate=!_isolated && !Store.Prefs.CompactAnimations && SystemParameters.ClientAreaAnimation;
        for(int i=_railRange.Start;i<_railRange.End;i++)
            if(_railEntries.TryGetValue(_railRows[i].Key,out var entry))
                entry.Shift(SidebarRowShift(drag,i),animate);
    }

    private static readonly object SidebarDragPreviewTag=new();
    private SidebarDrag? _sidebarDrag;
    private readonly DispatcherTimer _sidebarEdgeScroll=new(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(35)};

    private void ConfigureSidebarDrag()
    {
        Panel.SetZIndex(PlaylistInsertion,-2); // Never paint a line through the moving title.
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
            if(target==null)return;
            // A long drag can recycle the source slot. Let the next refresh
            // dock the exact same row at the destination, or discard it if
            // the destination is inside a closed folder.
            if(_railEntries.TryAdd(drag.Source.Key,drag.Entry))RefreshSidebar();
            if(drag.Playlist is {} playlist)
            {
                if(target.Target is {} destination)
                    ReorderSidebarPlaylists(playlist,destination,target.After,drag.FolderId,target.FolderId);
                else if(drag.Owner!=null)MoveToPlaylistFolder(playlist,drag.Owner,target.FolderId);
            }
            else if(target.FolderId is {} other)ReorderPlaylistFolders(drag.Key,other);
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

    private void BeginSidebarDrag(SidebarEntry entry,Button button,int index,MouseButtonEventArgs e)
    {
        EndSidebarDrag();
        if(e.Handled || e.StylusDevice!=null || !button.IsLoaded || _shutting || _mini || Overlay.IsVisible ||
           _trackGesture!=null || _scrollTarget!=null || index<0 || index>=_railRows.Count)return;
        var source=_railRows[index];
        if(_railEntries.GetValueOrDefault(source.Key)!=entry)return;
        string? owner=PlaylistFolderOwner();
        string? key=source.Playlist is {} mix ? PlaylistPinKey(mix) : source.Folder?.Id;
        if(key==null)return;
        if(source.Playlist==null && (owner==null || source.Folder?.Owner!=owner ||
            !Store.Prefs.PlaylistFolders.Any(f=>f.Owner==owner && f.Id!=key)))return;
        var bounds=GestureBounds(entry.Root);
        if(bounds.IsEmpty || bounds.Height<=0)return;
        var point=Pointer(e,InputHints);
        // Do not swallow mouse-down. Until the drag threshold is crossed,
        // the button owns the click just as it does for Favorites.
        _sidebarDrag=new(entry,button,source,index,key,source.Playlist!=null && IsPlaylistPinned(source.Playlist),
            point,Math.Clamp((point.Y-bounds.Top)/bounds.Height,0,1),owner);
    }

    private bool CurrentSidebarDrag(SidebarDrag drag)
    {
        if(_shutting || _mini || Overlay.IsVisible || !RailScroll.IsVisible ||
           _railStyle!=(_profileRevision,_tidalRevision,_spotifyRevision,Loc.Code,_railCollapsed) ||
           drag.Index<0 || drag.Index>=_railRows.Count || drag.Owner!=PlaylistFolderOwner() ||
           drag.Preview==null && !drag.Button.IsLoaded)return false;
        var row=_railRows[drag.Index];
        if(row.Key!=drag.Source.Key || row.Folder?.Id!=drag.FolderId)return false;
        return row.Playlist is {} mix
            ? PlaylistPinKey(mix)==drag.Key && IsPlaylistPinned(mix)==drag.Pinned
            : CurrentPlaylistFolder(drag.Key)!=null;
    }

    private void LiftSidebarRow(SidebarDrag drag)
    {
        var layer=Card(null,6,"#303030");
        layer.Tag=SidebarDragPreviewTag;
        layer.FlowDirection=Loc.Direction;
        layer.Language=Sidebar.Language;
        layer.IsHitTestVisible=false;
        layer.SnapsToDevicePixels=true;
        layer.Height=RailRowHeight;
        layer.Width=PlaylistStack.ActualWidth;
        layer.LayoutTransform=LayoutZoom;
        layer.RenderTransform=new TranslateTransform();
        Panel.SetZIndex(layer,-1); // Above the insertion line, below the folder outline.
        drag.Preview=layer;
        InputHints.Children.Add(layer);
        drag.Entry.Lift(layer);
        Surface.ForceCursor=true;
    }

    private SidebarDrop? MoveSidebarDrag(SidebarDrag drag,Point point)
    {
        if(drag.Capturing)return null;
        if(!CurrentSidebarDrag(drag))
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
            LiftSidebarRow(drag);
        }

        if(_sidebarDrag!=drag || drag.Preview is not {} layer)return null;
        double scaleY=LayoutZoom.ScaleY>0.01?LayoutZoom.ScaleY:1.0;
        double rowHeight=RailRowHeight*scaleY;
        var viewport=GestureBounds(RailScroll);
        var rows=GestureBounds(PlaylistStack);
        if(viewport.IsEmpty || rows.IsEmpty){EndSidebarDrag();return null;}
        // Keep the dragged row visually locked inside its allowed group so it
        // never floats over Favorite tracks or crosses the pinned boundary.
        int firstMovable=0;
        while(firstMovable<_railRows.Count && _railRows[firstMovable].Playlist is {} favRow && PlaylistPinKey(favRow)==null)
            firstMovable++;
        int pinnedEnd=firstMovable;
        while(pinnedEnd<_railRows.Count && _railRows[pinnedEnd].Playlist is {} pinRow && IsPlaylistPinned(pinRow))
            pinnedEnd++;
        double maxY=Math.Max(viewport.Top,viewport.Bottom-rowHeight);
        int minRow=drag.Pinned ? firstMovable : pinnedEnd;
        double minY=Math.Clamp(rows.Top+(minRow-_railRange.Start)*rowHeight,viewport.Top,maxY);
        if(drag.Pinned && pinnedEnd>firstMovable)
            maxY=Math.Clamp(rows.Top+(pinnedEnd-1-_railRange.Start)*rowHeight,minY,maxY);
        else if(drag.Playlist==null)
        {
            int lastFolderRow=pinnedEnd;
            for(int i=pinnedEnd;i<_railRows.Count;i++)
                if(_railRows[i].Folder!=null)lastFolderRow=i;
            maxY=Math.Clamp(rows.Top+(lastFolderRow-_railRange.Start)*rowHeight,minY,maxY);
        }
        // Keep the grab point, sidebar width and indentation at every zoom.
        // Only the render transform moves on each mouse event.
        if(layer.Width!=PlaylistStack.ActualWidth)layer.Width=PlaylistStack.ActualWidth;
        if(Canvas.GetLeft(layer)!=rows.Left)Canvas.SetLeft(layer,rows.Left);
        ((TranslateTransform)layer.RenderTransform).Y=Math.Clamp(point.Y-rowHeight*drag.Grip,minY,maxY);
        double edge=Math.Min(30,viewport.Height/3);
        drag.ScrollDelta=!viewport.Contains(point)?0:.85*(point.Y<viewport.Top+edge
            ? point.Y-viewport.Top-edge : Math.Max(0,point.Y-viewport.Bottom+edge))/scaleY;
        _sidebarEdgeScroll.IsEnabled=drag.ScrollDelta<0 ? RailScroll.VerticalOffset>0 :
            drag.ScrollDelta>0 && RailScroll.VerticalOffset<RailScroll.ScrollableHeight;

        SidebarDrop? NoMove(bool outside=true)
        {
            SetSidebarSlot(drag,drag.Index);
            drag.Entry.ShowDestination(null);
            DropOutline.Visibility=Visibility.Collapsed;
            PlaylistInsertion.Visibility=Visibility.Collapsed;
            layer.Opacity=outside ? .55 : 1;
            Surface.Cursor=outside?Cursors.No:Cursors.Hand;
            return null;
        }
        SidebarDrop? IntoFolder(PlaylistFolder? folder,Rect bounds)
        {
            var id=folder?.Id;
            if(drag.Playlist==null || drag.Pinned || drag.Owner==null || drag.FolderId==id || bounds.IsEmpty)return NoMove();
            SetSidebarSlot(drag,drag.Index);
            drag.Entry.ShowDestination(folder?.Name??Loc.T("Playlists"),folder==null);
            layer.Opacity=1;
            PlaylistInsertion.Visibility=Visibility.Collapsed;
            ShowDropOutline(bounds);
            Surface.Cursor=Cursors.Hand;
            return new(null,id);
        }
        bool filtering=!_railCollapsed && !string.IsNullOrWhiteSpace(_railQuery);
        // The heading is always available, even when every playlist is filed.
        if(drag.Playlist!=null && drag.FolderId!=null && !filtering)
        {
            var heading=GestureBounds(PlaylistTools);
            if(heading.Contains(point))return IntoFolder(null,heading);
        }
        if(!viewport.Contains(point) || point.X<rows.Left || point.X>rows.Right)return NoMove();

        // PlaylistStack holds a moving window of rows. Its top already
        // includes the virtual spacer and the current scroll offset.
        int over=_railRange.Start+(int)Math.Floor((point.Y-rows.Top)/rowHeight);
        SidebarDrop InsertAt(int boundaryIndex,SidebarDrop target,bool nested)
        {
            int slot=boundaryIndex>drag.Index?boundaryIndex-drag.BlockLength:boundaryIndex;
            SetSidebarSlot(drag,slot);
            if(drag.Playlist!=null && target.FolderId!=drag.FolderId)
                drag.Entry.ShowDestination(_railRows[over].Folder?.Name??Loc.T("Playlists"),target.FolderId==null);
            else drag.Entry.ShowDestination(null);
            DropOutline.Visibility=Visibility.Collapsed;
            layer.Opacity=1;
            Surface.Cursor=Cursors.Hand;
            double line=rows.Top+(boundaryIndex-_railRange.Start)*rowHeight;
            double indent=nested && !_railCollapsed?15*LayoutZoom.ScaleX:0;
            Canvas.SetLeft(PlaylistInsertion,rows.Left+2+(Loc.Direction==FlowDirection.RightToLeft?0:indent));
            Canvas.SetTop(PlaylistInsertion,Math.Clamp(line-1,viewport.Top,Math.Max(viewport.Top,viewport.Bottom-2)));
            PlaylistInsertion.Width=Math.Max(0,rows.Width-4-indent);
            PlaylistInsertion.Visibility=Visibility.Visible;
            return target;
        }
        if(over>=_railRows.Count && _railRange.End==_railRows.Count)
        {
            if(drag.Playlist==null)return NoMove();
            if(drag.FolderId!=null)
            {
                if(filtering)return NoMove();
                if(_railRows[^1].Folder==null)
                    over=_railRows.Count-1;
                else
                {
                    double space=viewport.Bottom-rows.Bottom;
                    return space>1 ? IntoFolder(null,new Rect(rows.Left,rows.Bottom,rows.Width,space)) : NoMove();
                }
            }
            else
            {
                if(_railRows[^1].Folder!=null)return NoMove();
                over=_railRows.Count-1;
            }
        }
        if(over<_railRange.Start || over>=_railRange.End)return NoMove();
        var row=_railRows[over];
        if(drag.Playlist==null)
        {
            if(row.Folder is not {} other)return NoMove();
            if(other.Id==drag.Key)return NoMove(outside:false);
            // A folder always crosses the complete neighboring group.
            int boundary=over;
            if(over<drag.Index)
                while(boundary>0 && _railRows[boundary-1].Folder?.Id==other.Id)boundary--;
            else
                while(boundary<_railRows.Count && _railRows[boundary].Folder?.Id==other.Id)boundary++;
            return InsertAt(boundary,new(null,other.Id),nested:false);
        }
        double top=rows.Top+(over-_railRange.Start)*rowHeight;
        if(row.Playlist is not {} hovered)
            return IntoFolder(row.Folder,Rect.Intersect(viewport,new Rect(rows.Left,top,rows.Width,rowHeight)));
        if(PlaylistPinKey(hovered)==null || IsPlaylistPinned(hovered)!=drag.Pinned)return NoMove();
        bool sameGroup=row.Folder?.Id==drag.FolderId;
        if(!sameGroup && (drag.Owner==null || filtering))return NoMove();
        // Dropping on the centre of an adjacent row swaps the two, in either
        // direction. The edges show the exact gap for longer moves.
        bool after=point.Y>=top+rowHeight/2+(over<drag.Index?5*scaleY:-5*scaleY);
        int gap=after?over+1:over;
        if(sameGroup && (gap==drag.Index || gap==drag.Index+1))return NoMove(outside:false);
        return InsertAt(gap,new(hovered,row.Folder?.Id,after),row.Folder!=null && !filtering);
    }

    private void ClearSidebarDragPreviews()
    {
        for(int i=InputHints.Children.Count-1;i>=0;i--)
            if(InputHints.Children[i] is FrameworkElement element && ReferenceEquals(element.Tag,SidebarDragPreviewTag))
                InputHints.Children.RemoveAt(i);
    }

    private void EndSidebarDrag()
    {
        if(_sidebarDrag is not {} drag){ClearSidebarDragPreviews();return;}
        _sidebarDrag=null;
        _sidebarEdgeScroll.Stop();
        if(drag.Preview is {} preview)
        {
            drag.Preview=null;
            PlaylistInsertion.Visibility=Visibility.Collapsed;
            DropOutline.Visibility=Visibility.Collapsed;
            drag.Entry.Dock(preview);
            foreach(var entry in _railEntries.Values)entry.Shift(0,animate:false);
            if(drag.Playlist==null)RefreshSidebar();
            Surface.ForceCursor=false;
            Surface.ClearValue(CursorProperty);
        }
        ClearSidebarDragPreviews();
        if(drag.Button.IsMouseCaptured)drag.Button.ReleaseMouseCapture();
        if(Surface.IsMouseCaptured)Surface.ReleaseMouseCapture();
    }
}
