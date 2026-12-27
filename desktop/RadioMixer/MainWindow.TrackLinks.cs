using System.Windows.Threading;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private long? _albumReveal;

    // Select the row without invoking FromList, moving playback or resetting
    // shuffle. Virtualized lists need to finish layout before scrolling.
    private void RevealTrack(Track song, int preferred=-1)
    {
        if(_playlistFilter is {Text.Length:>0} filter && !_visibleTracks.Any(t=>t.Id==song.Id))
            filter.Clear();
        if(_trackList is not {} table)return;
        int index=preferred>=0 && preferred<_visibleTracks.Count && _visibleTracks[preferred].Id==song.Id
            ? preferred : _visibleTracks.FindIndex(t=>ReferenceEquals(t,song));
        if(index<0)index=_visibleTracks.FindIndex(t=>t.Id==song.Id);
        if(index<0 || index>=table.Items.Count)return;
        table.SelectedIndex=index;
        var item=table.SelectedItem;
        Dispatcher.InvokeAsync(()=>
        {
            if(ReferenceEquals(_trackList,table) && ReferenceEquals(table.SelectedItem,item))table.ScrollIntoView(item);
        },DispatcherPriority.Loaded);
    }

    private void ShowCurrentTrack(Track song)
    {
        ExpandPlayer();
        if(song.IsLocal)
        {
            if(_page!=Page.LocalFiles)Navigate(Page.LocalFiles);
            RevealTrack(song);
            return;
        }
        if(_playbackOrigin is {} source && (!IsPlaybackSource(source) ||
            !GameIntegrationEnabled && source.Kind==ListKind.Mixer && IsRadioCopy(source.Id)))
        {
            // Stay in the queue when the source belongs to a different
            // account or would reopen a hidden station copy.
            if(_page!=Page.Queue)Navigate(Page.Queue);
            RevealTrack(song,_queueIndex);
            return;
        }
        if(_page==Page.Playlist && _activeList is {} open &&
           (_playbackOrigin==null || IsPlaybackSource(open)) &&
           open.Tracks.Any(t=>t.Id==song.Id))
        {
            RevealTrack(song);
            return;
        }
        if(_playbackOrigin is {} origin)
        {
            var list=LibraryVersion(origin) is { Tracks.Count: >0 } current ? current : origin;
            if(list.Tracks.Any(t=>t.Id==song.Id))
            {
                OpenList(list,false);
                RevealTrack(song);
                return;
            }
        }
        if(song.AlbumId<=0 && Store.Tracks.GetValueOrDefault(song.Id) is { AlbumId:>0 } known)
            song=known;
        if(song.AlbumId>0){ShowTrackAlbum(song);return;}
        if(_queue.Any(t=>t.Id==song.Id))
        {
            if(_page!=Page.Queue)Navigate(Page.Queue);
            RevealTrack(song,_queueIndex);
            return;
        }
        if(Store.History.Any(t=>t.Id==song.Id))
        {
            if(_page!=Page.History)Navigate(Page.History);
            RevealTrack(song);
            return;
        }
        OpenList(new Mix("track-"+song.Id,song.Title,song.Cover,1,[song],ListKind.Local,song.Artist),false);
        RevealTrack(song);
    }

    internal void ShowTrackAlbum(Track song)
    {
        if(song.AlbumId<=0)return;
        ExpandPlayer();
        string id=song.AlbumId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if(_activeList is {Kind:ListKind.Album} open && _page==Page.Playlist && open.Id==id)
        {
            RevealTrack(song);
            return;
        }
        var local=Store.Tracks.Values.Where(t=>t.AlbumId==song.AlbumId && t.Id!=song.Id).Prepend(song).ToList();
        string title=string.IsNullOrWhiteSpace(song.Album)?song.Title:song.Album;
        OpenList(new Mix(id,title,song.Cover,local.Count,local,ListKind.Album,song.Artist),_api.SearchEnabled);
        if(_page!=Page.Playlist)return;
        if(_readingPlaylist!=null)_albumReveal=song.Id;
        RevealTrack(song);
    }
}
