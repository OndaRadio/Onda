using System.Globalization;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private Mix? _playbackOrigin;
    private PendingPages? _pendingPages;
    // Both providers reuse the same favorites ID for every account. A desktop
    // session can outlive a linked library, including across launcher restarts.
    private string? _playbackFavoritesAccount;
    private string? FavoritesAccount(Mix? source)=>source?.Kind switch
    {
        ListKind.Favorites=>AccountKey(_tidal ?? (_api.Personal?_api:null)),
        ListKind.SpotifyFavorites=>SpotifyAccountKey(),
        _=>null
    };
    private bool IsPlaybackSource(Mix list)
    {
        if(!SamePlaylist(_playbackOrigin,list))return false;
        var account=FavoritesAccount(list);
        return account==null || account.Length>0 && account==_playbackFavoritesAccount;
    }

    private bool RemovedFromSource=>_playbackOrigin is {} source && _current is {} song &&
        (_queueIndex<0 || _queueIndex>=_queue.Count || _queue[_queueIndex].Id!=song.Id) &&
        !source.Tracks.Any(t=>t.Id==song.Id);

    // The playing list and the currently browsed page have independent lifetimes.
    private void SetPlaybackOrigin(Mix? source, bool djMix=false)
    {
        _pendingPages=null;
        _playbackOrigin=source;
        _playbackFavoritesAccount=FavoritesAccount(source);
        _playingDjMix=source is {Kind:ListKind.Radio,Id:"DJ_MIXER"} || (source==null && djMix);
        _djQueueSelection=null;
        _djShuffle=false;
    }

    private void ClearPlaybackQueue()
    {
        StopFollowingPlaylist();
        SetPlaybackOrigin(null);
        _queue.Clear();
        _originalOrder.Clear();
        _queueIndex=-1;
    }

    private PendingPages CapturePlaylistPages(Mix active,bool shuffle)
    {
        var order=_trackOrders.GetValueOrDefault((active.Kind,active.Id));
        return new(active.Tracks.Count,_playlistFilter?.Text.Trim()??"",shuffle,
            order.By==TrackField.Original?null:order.By.ToString(),order.Descending,Loc.Code);
    }

    // Match individual occurrences, not just track IDs. The same song can
    // have two different dates in this list. Keep manual additions in order
    // and never put back a row that was explicitly removed from the queue.
    private void RestoreQueueOrder(bool alignCurrent)
    {
        // Starting in shuffle puts the chosen row at position zero. Returning
        // to playlist order has to move the cursor with that same occurrence.
        // A later page load, by contrast, must only reorder the unplayed tail.
        alignCurrent=alignCurrent && _queueIndex>=0 && _queueIndex<_queue.Count && _queue[_queueIndex].Id==_current?.Id;
        int split=alignCurrent?0:Math.Clamp(_queueIndex+1,0,_queue.Count);
        if(_queue.Count-split<2)return;
        // Two copies can even have the same timestamp. Reserve the playing
        // row's exact place before the fallback below matches by ID and date.
        int selectedSlot=alignCurrent?_originalOrder.FindIndex(t=>ReferenceEquals(t,_queue[_queueIndex])):-1;
        // Artwork enrichment replaces Track objects in the queue, so object
        // identity alone cannot match them to the frozen playlist order.
        static (long,DateTimeOffset?) Key(Track t)=>(t.Id,t.AddedAt);
        var pending=new Dictionary<(long,DateTimeOffset?),int>(_queue.Count-split);
        var duplicates=new Dictionary<int,int>();
        for(int i=_queue.Count-1;i>=split;i--)
        {
            if(selectedSlot>=0 && i==_queueIndex)continue;
            var key=Key(_queue[i]);
            if(pending.TryGetValue(key,out var later))duplicates[i]=later;
            pending[key]=i;
        }
        var ordered=new List<Track>(_queue.Count);
        ordered.AddRange(_queue.Take(split));
        var taken=new bool[_queue.Count-split];
        int cursor=-1;
        for(int slot=0;slot<_originalOrder.Count;slot++)
        {
            var key=Key(_originalOrder[slot]);
            int index;
            if(slot==selectedSlot)index=_queueIndex;
            else if(!pending.Remove(key,out index))continue;
            if(index==_queueIndex)cursor=ordered.Count;
            ordered.Add(_queue[index]);
            taken[index-split]=true;
            if(duplicates.TryGetValue(index,out int next))pending[key]=next;
        }
        if(alignCurrent && cursor<0)
        {
            // A manually queued song has no position in the source playlist.
            RestoreQueueOrder(alignCurrent:false);
            return;
        }
        List<Track>? playedExtras=null;
        for(int i=split;i<_queue.Count;i++)
        {
            if(taken[i-split])continue;
            if(i<_queueIndex)(playedExtras??=[]).Add(_queue[i]);
            else ordered.Add(_queue[i]);
        }
        if(playedExtras!=null)ordered.InsertRange(0,playedExtras);
        if(alignCurrent)_queueIndex=cursor+(playedExtras?.Count??0);
        _queue=ordered;
    }

    // When the app closed during pagination, use only a complete response
    // for the original list. Its already queued prefix must still match.
    private void CompleteSavedPages(Mix latest)
    {
        if(_pendingPages is not {} pages)return;
        _pendingPages=null;
        if(pages.Received>=latest.Tracks.Count || _originalOrder.Count==0)return;
        AppendPlaylistPages(pages,latest.Tracks,verifyPrefix:true);
    }

    private void AppendPlaylistPages(PendingPages pages,List<Track> loaded,bool verifyPrefix=false)
    {
        var culture=CultureInfo.GetCultureInfo(Loc.Resolve(pages.Language,Loc.Code));
        var order=Enum.TryParse<TrackField>(pages.SortBy,out var field) && Enum.IsDefined(field)
            ? new TrackOrder(field,pages.Descending) : default;
        List<Track> Selected(int offset,int count)
        {
            var tracks=loaded.GetRange(offset,count);
            tracks.RemoveAll(t=>!IsTrackAvailable(t));
            if(pages.Filter.Length>0)tracks.RemoveAll(t=>!t.Matches(pages.Filter,culture));
            return tracks;
        }
        if(verifyPrefix)
        {
            var prefix=order.Apply(Selected(0,pages.Received),culture);
            if(!prefix.Select(t=>t.Id).SequenceEqual(_originalOrder.Select(t=>t.Id)))return;
            // Legacy original positions contain IDs only. A second occurrence
            // may have arrived after the first had already been played, but
            // belong before it by date. Recover its rank before merging.
            if(order.By==TrackField.DateAdded)_originalOrder=order.Apply(_originalOrder,culture).ToList();
        }
        var tail=Selected(pages.Received,loaded.Count-pages.Received);
        if(tail.Count==0)return;
        // The sort is stable across page boundaries. Only future songs can move.
        if(order.By==TrackField.Original)_originalOrder.AddRange(tail);
        else _originalOrder=order.Merge(_originalOrder,tail,culture);
        if(pages.Shuffle)
        {
            var queued=_queue.Select(t=>t.Id).ToHashSet();
            tail=Shuffled(tail.Where(t=>!queued.Contains(t.Id)));
        }
        _queue.AddRange(tail);
        if(!pages.Shuffle && order.By!=TrackField.Original)
        {
            RestoreQueueOrder(alignCurrent:false);
            if(_page!=Page.Queue)return;
            if(_trackList is {ItemsSource:ObservableCollection<TrackItem> rows} table)
            {
                ReplaceRowsKeepingPosition(table,rows,[.._queue],showDate:false);
                if(_queueLabel!=null)_queueLabel.Text=QueueInfo();
            }
            else QueuePage();
        }
        else if(_page==Page.Queue)AppendQueuedRows();
    }

    private void RefreshPlayingPlaylist(Mix latest)
    {
        if(!DesktopPlayback || GameAudio || _playbackOrigin is not {} previous ||
            !IsPlaybackSource(latest) || latest.Tracks.Count<latest.Total)return;
        // Never treat a partial page, a different list with the same title or
        // a radio mirror of another list as a new definition of this queue.
        CompleteSavedPages(latest);
        var remaining=latest.Tracks.Where(IsTrackAvailable).Select(t=>t.Id).ToHashSet();
        var removed=previous.Tracks.Select(t=>t.Id).Where(id=>!remaining.Contains(id)).ToHashSet();
        _playbackOrigin=latest;
        if(removed.Count==0)return;
        // Keep manual additions, the listening order and the exact cursor.
        // If the current song was removed, the next advance starts at its successor.
        int heard=_queue.Take(_queueIndex+1).Count(t=>removed.Contains(t.Id));
        _queueIndex-=heard;
        _originalOrder.RemoveAll(t=>removed.Contains(t.Id));
        _queue.RemoveAll(t=>removed.Contains(t.Id));
        if(_page==Page.Queue)QueuePage();
    }
}
