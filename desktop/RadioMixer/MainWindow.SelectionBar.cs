using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private void ConfigureSelectionBar()
    {
        SelectionAll.Content=Icon("list-checks",18,"Text");
        SelectionAddIcon.Content=Icon("list-plus",18,"Text");
        SelectionRemoveIcon.Content=Icon("circle-minus",16,"Muted");
        SelectionClear.Content=Icon("x",17,"Muted");
        SelectionAll.Click+=(_,_)=>SelectedTable()?.SelectAll();
        SelectionClear.Click+=(_,_)=>DismissTrackSelection();
        SelectionAdd.Click+=(_,_)=>
        {
            if(SelectedTable() is {} table)ChooseBatchPlaylist(table.OrderedSelection());
        };
        SelectionRemove.Click+=(_,_)=>ConfirmSelectionRemoval();
        Body.SizeChanged+=(_,e)=>{if(e.WidthChanged && SelectionBar.IsVisible)UpdateSelectionBar();};
    }

    private TrackTableBox? SelectedTable()=>!_shutting && !_mini &&
        _trackList is TrackTableBox {IsVisible:true,SelectedItems.Count:>=2} table ? table : null;

    private void DismissTrackSelection()
    {
        if(_trackList is not TrackTableBox table)return;
        table.UnselectAll();
        table.Anchor=-1;
    }

    private bool EditableSelection(Mix list)=>_page==Page.Playlist &&
        list.Kind is ListKind.Mixer or ListKind.Personal or ListKind.SpotifyPlaylist &&
        Editable(list) && OwnedPlaylist(list) is {} owner && Editable(owner);

    private void UpdateSelectionBar()
    {
        var table=SelectedTable();
        bool show=table!=null && _trackGesture?.Dragging!=true;
        SelectionBar.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        // Keep the last track reachable. Never move a row out from under a
        // pressed pointer while the range is still being drawn.
        if(_trackGesture==null && _trackList is TrackTableBox current)
            current.Margin=new Thickness(0,0,0,show?52:0);
        Toast.Margin=new Thickness(0,0,0,show?145:115);
        if(!show || table==null)return;

        int count=table.SelectedItems.Count;
        string number=Format.Count(count);
        string summary=Loc.F("TrackSelectionCount",number);
        SelectionBar.FlowDirection=Loc.Direction;
        bool local=_page==Page.LocalFiles;
        bool toQueue=local || (_page==Page.Queue && table.SelectedItems.Cast<TrackItem>().Any(s=>s.Item.IsLocal));
        string add=Loc.T(toQueue?"LocalAddToQueue":"AddToPlaylist");
        SelectionAddLabel.Text=add;
        SelectionAdd.Tip(add);
        AutomationProperties.SetName(SelectionAdd,add);
        string remove=Loc.T(local?"LocalRemove":"RemoveFromPlaylist");
        SelectionRemove.Tip(remove);
        AutomationProperties.SetName(SelectionRemove,remove);
        bool editable=local || _activeList is {} mix && EditableSelection(mix);
        bool wide=Body.ActualWidth>=(editable?630:510);
        SelectionSummary.Text=wide?summary:number;
        SelectionSummary.ToolTip=summary;
        AutomationProperties.SetName(SelectionSummary,summary);
        SelectionAll.IsEnabled=count<table.Items.Count;
        SelectionAddLabel.Visibility=wide?Visibility.Visible:Visibility.Collapsed;
        SelectionRemoveLabel.Visibility=wide?Visibility.Visible:Visibility.Collapsed;
        SelectionRemove.Visibility=editable?Visibility.Visible:Visibility.Collapsed;
        if(local)SelectionRemove.IsEnabled=true;
        else if(_activeList is {} list && editable)
            SelectionRemove.IsEnabled=list.Kind==ListKind.SpotifyPlaylist
                ? !_spotifyPlaylistWrites.Contains(list.Id)
                : !_playlistWrites.Contains((list.Kind==ListKind.Personal?_tidal!:_api,list.Id));
    }

    private void ConfirmSelectionRemoval()
    {
        if(_page==Page.LocalFiles && SelectedTable() is {} locals)
        {
            RemoveLocalTracks(locals.OrderedSelection());
            return;
        }
        if(SelectedTable() is not {} table || _activeList is not {} list || !EditableSelection(list))return;
        var revision=(_profileRevision,_tidalRevision,_spotifyRevision);
        // A selected duplicate is an occurrence, not permission to delete
        // every copy of a recording.
        var songs=table.OrderedSelection(distinct:false);
        Confirm(Loc.T("RemoveFromPlaylist"),Loc.F("ConfirmRemoveSelected",Format.Count(songs.Count),list.Title),
            Loc.T("Remove"),()=>
            {
                if(revision!=(_profileRevision,_tidalRevision,_spotifyRevision) ||
                    !ReferenceEquals(_activeList,list) || !ReferenceEquals(SelectedTable(),table) ||
                    !EditableSelection(list) || !table.OrderedSelection(false).SequenceEqual(songs,ReferenceEqualityComparer.Instance))
                {
                    Notify(Loc.F("SelectionRemovalIncomplete",list.Title));
                    return;
                }
                Run(async()=>
                {
                    try
                    {
                        SelectionRemove.IsEnabled=false;
                        if(list.Kind==ListKind.SpotifyPlaylist)await RemoveSpotifySelectionAsync(list,songs);
                        else await RemoveCatalogSelectionAsync(list,songs);
                    }
                    finally{if(!_shutting)UpdateSelectionBar();}
                });
            });
    }
}
