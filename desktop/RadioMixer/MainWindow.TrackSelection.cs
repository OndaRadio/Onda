using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Track=RadioMixer.Models.Track;

namespace RadioMixer;

public partial class MainWindow
{
    // Use the item collection, not the recycled ListBoxItem containers. This
    // also keeps Ctrl selections in on-screen order when the view is sorted.
    private sealed class TrackTableBox:ListBox
    {
        public int Anchor=-1;

        // Selection follows the original occurrences, not row numbers or IDs:
        // a playlist may contain multiple editions or even the same song twice.
        public sealed record Snapshot(HashSet<Track> Songs,Track? Anchor);
        public Snapshot? CaptureSelection()
        {
            if(SelectedItems.Count==0)return null;
            var songs=new HashSet<Track>(ReferenceEqualityComparer.Instance);
            foreach(TrackItem selected in SelectedItems)songs.Add(selected.Item);
            var anchor=Anchor>=0 && Anchor<Items.Count?((TrackItem)Items[Anchor]).Item:null;
            return new Snapshot(songs,anchor);
        }

        public void RestoreSelection(Snapshot? selection)
        {
            if(selection==null)return;
            var rows=new List<TrackItem>(selection.Songs.Count);
            Anchor=-1;
            for(int i=0;i<Items.Count;i++)
            {
                var row=(TrackItem)Items[i];
                if(ReferenceEquals(row.Item,selection.Anchor))Anchor=i;
                if(selection.Songs.Contains(row.Item))rows.Add(row);
            }
            if(rows.Count>0)SetSelectedItems(rows);
        }

        public void Range(int from,int to,bool append=false)
        {
            int start=Math.Min(from,to),end=Math.Max(from,to);
            if(start<0 || end>=Items.Count)return;
            var rows=Enumerable.Range(start,end-start+1).Select(i=>Items[i]);
            SetSelectedItems(append?SelectedItems.Cast<object>().Union(rows).ToArray():rows.ToArray());
        }
        public List<Track> OrderedSelection(bool distinct=true)
        {
            var selected=SelectedItems.Cast<TrackItem>().ToHashSet();
            var ordered=Items.OfType<TrackItem>().Where(selected.Contains).Select(row=>row.Item);
            return (distinct?ordered.DistinctBy(t=>string.IsNullOrEmpty(t.SpotifyUri)
                ? (t.Id,"") : (0L,t.SpotifyUri)):ordered).ToList();
        }
    }

    private sealed class TrackGesture(TrackTableBox table,int index,Point start,bool wasSelected,int profile,int tidal,int spotify)
    {
        public readonly TrackTableBox Table=table;
        public readonly int First=index;
        public readonly TrackItem Pressed=(TrackItem)table.Items[index];
        public readonly Point Start=start;
        public readonly bool WasSelected=wasSelected;
        public readonly bool Grouped=wasSelected && table.SelectedItems.Count>1;
        public readonly int Profile=profile,Tidal=tidal,Spotify=spotify;
        public int Last=index;
        public Point Position=start;
        public bool Selecting;
        public List<Track>? Songs;
        public bool Dragging=>Songs!=null;
    }

    private TrackGesture? _trackGesture;
    private readonly DispatcherTimer _edgeScroll=new(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(35)};

    private void ConfigureTrackGestures()
    {
        ConfigureSelectionBar();
        PreviewMouseLeftButtonDown+=ClearSelectionOutsideTracks;
        PreviewMouseMove+=(_,e)=>
        {
            if(_trackGesture==null)return;
            if(!_isolated && e.LeftButton!=MouseButtonState.Pressed){EndTrackGesture();return;}
            MoveTrackGesture(Pointer(e,InputHints));
            e.Handled=true;
        };
        PreviewMouseLeftButtonUp+=(_,e)=>
        {
            if(_trackGesture==null)return;
            FinishTrackGesture(Pointer(e,InputHints));
            e.Handled=true;
        };
        PreviewMouseWheel+=(_,e)=>
        {
            if(_trackGesture is not {} drag)return;
            if((drag.Dragging?RailScroll:FindScroll(drag.Table)) is {} viewer)
            {
                viewer.ScrollToVerticalOffset(viewer.VerticalOffset-e.Delta);
                viewer.UpdateLayout();
                // A stationary pointer can now be over a different playlist.
                if(_trackGesture==drag)MoveTrackGesture(drag.Position);
            }
            e.Handled=true;
        };
        Surface.LostMouseCapture+=(_,_)=>{if(!Surface.IsMouseCaptured)EndTrackGesture();};
        _edgeScroll.Tick+=(_,_)=>ScrollTrackGesture();
    }

    private void ClearSelectionOutsideTracks(object sender,MouseButtonEventArgs e)
    {
        if(e.Handled || e.StylusDevice!=null || _trackGesture!=null || _scrollTarget!=null ||
            _mini || Overlay.IsVisible || Keyboard.Modifiers!=ModifierKeys.None ||
            _trackList is not TrackTableBox {IsVisible:true,SelectedItems.Count:>0} table ||
            e.OriginalSource is not DependencyObject hit || MetadataLinks.IsLink(hit))return;

        // Empty areas can hit the scroll presenter, the heading, or Surface
        // itself. Leave actionable controls alone, especially the row's + menu.
        for(var node=hit;node!=null;node=InputParent(node))
        {
            if(node==SelectionBar || node is ButtonBase or TextBoxBase or ScrollBar or Thumb or Slider or ComboBox or ListBoxItem)return;
            if(node==Surface)break;
        }
        table.UnselectAll();
        table.Anchor=-1;
    }

    private static DependencyObject? InputParent(DependencyObject node)=>node switch
    {
        Visual => VisualTreeHelper.GetParent(node),
        ContentElement content => ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent,
        _=>null
    };

    private void AttachTrackSelection(TrackTableBox table)
    {
        table.SelectionChanged+=(_,_)=>{if(table==_trackList)UpdateSelectionBar();};
        table.IsVisibleChanged+=(_,_)=>UpdateSelectionBar();
        table.Unloaded+=(_,_)=>
        {
            if(_trackGesture?.Table==table)EndTrackGesture();
            UpdateSelectionBar();
        };
        table.PreviewMouseLeftButtonDown+=(_,e)=>
        {
            if(e.Handled || e.ClickCount!=1 || e.StylusDevice!=null || e.OriginalSource is not DependencyObject hit ||
               MetadataLinks.IsLink(hit) || !ReferenceEquals(_trackList,table))return;
            var row=ItemsControl.ContainerFromElement(table,hit) as ListBoxItem;
            if(row?.Content is not TrackItem)return;
            for(var node=hit;node!=null && node!=row;node=InputParent(node))
                if(node is ButtonBase or TextBoxBase or ScrollBar)return;
            // The blank gutter beside the row number belongs to the margin.
            // The actual Play button, above, still handles its own click.
            if(hit is TrackColumns columns && Pointer(e,columns).X<columns.ColumnDefinitions[0].ActualWidth &&
                Keyboard.Modifiers==ModifierKeys.None)
            {
                table.UnselectAll();
                table.Anchor=-1;
                e.Handled=true;
                return;
            }
            int index=table.ItemContainerGenerator.IndexFromContainer(row);
            if(index<0)return;
            e.Handled=true;
            BeginTrackGesture(table,index,Pointer(e,InputHints),Keyboard.Modifiers);
        };
        table.PreviewKeyDown+=(_,e)=>
        {
            if(e.OriginalSource is not (ListBox or ListBoxItem))return;
            if(e.Key==Key.A && Keyboard.Modifiers==ModifierKeys.Control)
            {table.SelectAll();e.Handled=true;return;}
            if(e.Key==Key.Apps || e.Key==Key.F10 && Keyboard.Modifiers==ModifierKeys.Shift)
            {
                if(table.SelectedItems.Count>1){ChooseBatchPlaylist(table.OrderedSelection());e.Handled=true;}
                return;
            }
            if(e.Key is not (Key.Up or Key.Down) || Keyboard.Modifiers!=ModifierKeys.Shift)return;
            int current=e.OriginalSource is ListBoxItem focused?table.ItemContainerGenerator.IndexFromContainer(focused):table.SelectedIndex;
            if(current<0)return;
            int next=Math.Clamp(current+(e.Key==Key.Down?1:-1),0,table.Items.Count-1);
            if(table.Anchor<0 || table.Anchor>=table.Items.Count || table.SelectedItems.Count<=1)table.Anchor=current;
            table.Range(table.Anchor,next);
            table.ScrollIntoView(table.Items[next]);
            table.UpdateLayout();
            (table.ItemContainerGenerator.ContainerFromIndex(next) as ListBoxItem)?.Focus();
            e.Handled=true;
        };
    }

    private void BeginTrackGesture(TrackTableBox table,int index,Point point,ModifierKeys modifiers)
    {
        EndTrackGesture();
        var row=table.Items[index];
        bool ctrl=modifiers.HasFlag(ModifierKeys.Control);
        bool shift=modifiers.HasFlag(ModifierKeys.Shift);
        bool selected=table.SelectedItems.Contains(row);
        bool group=selected && table.SelectedItems.Count>1;
        if(shift)
        {
            int anchor=table.Anchor>=0 && table.Anchor<table.Items.Count?table.Anchor:Math.Max(0,table.SelectedIndex);
            table.Range(anchor,index,ctrl);
        }
        else
        {
            table.Anchor=index;
            if(ctrl)
            {
                if(selected)table.SelectedItems.Remove(row);
                else table.SelectedItems.Add(row);
            }
            else if(!group)table.SelectedItem=row;
        }
        (table.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem)?.Focus();
        if(ctrl || shift || !_isolated && !Surface.CaptureMouse())return;
        _trackGesture=new TrackGesture(table,index,point,selected,_profileRevision,_tidalRevision,_spotifyRevision);
    }

    private bool CurrentGesture(TrackGesture drag)=>!_shutting && !_mini && !Overlay.IsVisible &&
        ReferenceEquals(drag.Table,_trackList) && drag.Table.IsVisible &&
        drag.Profile==_profileRevision && drag.Tidal==_tidalRevision && drag.Spotify==_spotifyRevision &&
        drag.Table.Items.Count>drag.First && drag.Table.Items[drag.First] is TrackItem row &&
        (ReferenceEquals(row,drag.Pressed) || drag.Pressed.Item.SpotifyUri is {Length:>0} uri && row.Item.SpotifyUri==uri);

    private Rect GestureBounds(FrameworkElement element)
    {
        if(!element.IsVisible || !element.IsLoaded || !IsAncestorOf(element))return Rect.Empty;
        return new Rect(element.TranslatePoint(new Point(),InputHints),
            element.TranslatePoint(new Point(element.ActualWidth,element.ActualHeight),InputHints));
    }

    private (Mix? List,Rect Bounds,bool Picker) PlaylistUnder(Point point)
    {
        if(_railAdd is {IsVisible:true,IsEnabled:true} add)
        {
            var plus=GestureBounds(add);
            if(plus.Contains(point))return (null,plus,true);
        }
        var viewport=GestureBounds(RailScroll);
        if(!viewport.Contains(point))return (null,Rect.Empty,false);
        foreach(var entry in _railEntries.Values)
        {
            var bounds=GestureBounds(entry.Root);
            if(!bounds.Contains(point))continue;
            if(entry.Playlist is not {} playlist || playlist.Kind is ListKind.Favorites or ListKind.SpotifyFavorites)break;
            var target=CurrentSidebarMix(playlist);
            if(target==null || !CanDropTracks(target))break;
            bounds.Intersect(viewport);
            return (target,bounds,false);
        }
        return (null,Rect.Empty,false);
    }

    private void MoveTrackGesture(Point point)
    {
        if(_trackGesture is not {} drag)return;
        if(!CurrentGesture(drag)){EndTrackGesture();return;}
        drag.Position=point;
        var delta=point-drag.Start;
        if(!drag.Dragging && !drag.Selecting && Math.Abs(delta.X)<SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y)<SystemParameters.MinimumVerticalDragDistance)return;
        var table=drag.Table;
        var area=GestureBounds(table);
        if(area.IsEmpty){EndTrackGesture();return;}
        double dx=Math.Abs(delta.X),dy=Math.Abs(delta.Y);
        // An existing selection moves as a unit. On a fresh row, only a
        // deliberate vertical sweep selects neighbours. Turning towards the
        // sidebar must never add the rows crossed on the way to a playlist.
        if(!drag.Dragging && (drag.WasSelected || point.X<area.Left ||
           dx>=SystemParameters.MinimumHorizontalDragDistance && dx*2>=dy || delta.X<=-40))
        {
            if(!drag.Grouped && drag.Selecting)table.Range(drag.First,drag.First);
            drag.Selecting=false;
            drag.Songs=drag.Grouped ? table.OrderedSelection() : [((TrackItem)table.Items[drag.First]).Item];
            if(drag.Songs.Count==0 || drag.Songs.Any(t=>t.IsLocal)){EndTrackGesture();return;}
            DragCountText.Text=drag.Songs.Count==1 ? Loc.T("DragOne") : Loc.F("DragMany",drag.Songs.Count);
            DragCount.FlowDirection=Loc.Direction;
            DragCover.Cover=drag.Songs[0].Cover;
            DragCount.Visibility=Visibility.Visible;
            UpdateSelectionBar();
        }
        if(drag.Songs is not {} songs)
        {
            if(area.Height<4)return;
            var target=new Point(Math.Clamp(point.X,area.Left+1,Math.Max(area.Left+1,area.Right-16)),
                Math.Clamp(point.Y,area.Top+2,area.Bottom-2));
            if(table.InputHitTest(InputHints.TranslatePoint(target,table)) is not DependencyObject node ||
               ItemsControl.ContainerFromElement(table,node) is not ListBoxItem row)return;
            int index=table.ItemContainerGenerator.IndexFromContainer(row);
            if(index>=0 && index!=drag.Last)
            {
                drag.Selecting=true;
                table.Range(drag.First,index);
                drag.Last=index;
            }
            if(drag.Selecting || point.Y<area.Top || point.Y>area.Bottom)_edgeScroll.Start();
            return;
        }
        _edgeScroll.Start();
        var (list,bounds,picker)=PlaylistUnder(point);
        bool valid=list!=null || picker;
        var rail=GestureBounds(Sidebar);
        bool overRail=rail.Contains(point);
        string title=songs.Count==1?songs[0].Title.ReplaceLineEndings(" "):"";
        string detail=list!=null?Loc.F("DropIntoPlaylist",PlaylistLabel(list).ReplaceLineEndings(" ")):
            picker || songs.Count>1?Loc.T("AddToPlaylist"):title;
        DragTitleText.Text=valid && title.Length>0?"  ·  "+title:"";
        DragDetailText.Text=detail;
        DragCount.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        // Keep both the destination and the next playlist visible when browsing.
        double x=overRail?rail.Right+10:point.X+15;
        double y=overRail?point.Y-DragCount.DesiredSize.Height/2:point.Y+18;
        Canvas.SetLeft(DragCount,Math.Clamp(x,0,Math.Max(0,InputHints.ActualWidth-DragCount.DesiredSize.Width)));
        Canvas.SetTop(DragCount,Math.Clamp(y,0,Math.Max(0,InputHints.ActualHeight-DragCount.DesiredSize.Height)));
        Surface.ForceCursor=true;
        Surface.Cursor=valid?Cursors.Arrow:overRail?Cursors.No:Cursors.Hand;
        if(valid)ShowDropOutline(bounds);
        else DropOutline.Visibility=Visibility.Collapsed;
    }

    private void ShowDropOutline(Rect bounds)
    {
        DropOutline.Visibility=Visibility.Visible;
        Canvas.SetLeft(DropOutline,bounds.Left+1);
        Canvas.SetTop(DropOutline,bounds.Top+1);
        DropOutline.Width=Math.Max(0,bounds.Width-2);
        DropOutline.Height=Math.Max(0,bounds.Height-2);
    }

    private void ScrollTrackGesture()
    {
        if(_trackGesture is not {} drag || !CurrentGesture(drag)){EndTrackGesture();return;}
        var view=drag.Dragging?RailScroll:FindScroll(drag.Table);
        if(view==null)return;
        var area=GestureBounds(view);
        var point=drag.Position;
        if(area.IsEmpty || point.X<area.Left || point.X>area.Right || drag.Dragging && !area.Contains(point))return;
        double distance=point.Y<area.Top+30?point.Y-area.Top-30:Math.Max(0,point.Y-area.Bottom+30);
        if(distance==0)return;
        view.ScrollToVerticalOffset(view.VerticalOffset+Math.Clamp(distance*.8,-32,32));
        view.UpdateLayout();
        MoveTrackGesture(point);
    }

    private void FinishTrackGesture(Point point)
    {
        if(_trackGesture is not {} drag)return;
        var table=drag.Table;
        if(!CurrentGesture(drag)){EndTrackGesture();return;}
        // Windows may coalesce the last move into the button-up event.
        if(!drag.Dragging && point!=drag.Position &&
           (GestureBounds(Sidebar).Contains(point) || GestureBounds(table).Contains(point)))MoveTrackGesture(point);
        if(_trackGesture!=drag)return;
        if(!drag.Dragging && !drag.Selecting && drag.Grouped)table.Range(drag.First,drag.First);
        var songs=drag.Songs;
        var target=songs==null?default:PlaylistUnder(point);
        EndTrackGesture();
        if(songs is not {Count:>0})return;
        if(target.Picker)
        {
            if(songs.Count==1)AddToList(songs[0]);
            else ChooseBatchPlaylist(songs);
        }
        else if(target.List is {} destination)Run(()=>AddTrackBatch(destination,songs));
    }

    private void EndTrackGesture()
    {
        if(_trackGesture==null)return;
        _trackGesture=null;
        _edgeScroll.Stop();
        DropOutline.Visibility=DragCount.Visibility=Visibility.Collapsed;
        DragCover.Cover="";
        DragTitleText.Text="";
        DragDetailText.Text="";
        Surface.ForceCursor=false;
        Surface.ClearValue(CursorProperty);
        if(Surface.IsMouseCaptured)Surface.ReleaseMouseCapture();
        UpdateSelectionBar();
    }

    private List<Track>? SelectedGroup(Track song)
    {
        if(_trackList is not TrackTableBox {SelectedItems.Count:>1} table ||
            !table.SelectedItems.OfType<TrackItem>().Any(item=>ReferenceEquals(item.Item,song)))return null;
        return table.OrderedSelection();
    }

    internal void AddTrackSelection(Track song)
    {
        if(SelectedGroup(song) is {} selected)ChooseBatchPlaylist(selected);
        else AddToList(song);
    }
}
