using System.Globalization;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private Mix? _playbackOrigin;
    private bool _queueTrimmed;
    private PendingPages? _pendingPages;
    private const int RecentShuffleHistoryCap = 60;
    private readonly List<long> _recentShuffleIds = [];
    private readonly Dictionary<long, string> _recentShuffleKeys = [];
    private int _recentShuffleProfileRevision = -1;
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
        _queueTrimmed=false;
        _playbackOrigin=source;
        _playbackFavoritesAccount=FavoritesAccount(source);
        _playingDjMix=source is {Kind:ListKind.Radio,Id:"DJ_MIXER"} || (source==null && djMix);
        _djQueueSelection=null;
    }

    private void ClearPlaybackQueue()
    {
        StopFollowingPlaylist();
        SetPlaybackOrigin(null);
        _queue.Clear();
        _originalOrder.Clear();
        _queueIndex=-1;
    }

    // A search with one hit is a useful way to pick the first song. There is
    // nothing to shuffle in that one row. Recover the rest from its own source,
    // never from the page the user happens to be browsing or from history.
    private bool CompleteSingleShuffle()
    {
        if(!DesktopShuffle || GameAudio || _queueTrimmed || _playingDjMix ||
            _queue.Count!=1 || _queueIndex!=0 || _originalOrder.Count!=1 || _originalOrder[0].Id!=_queue[0].Id ||
            _followingPlaylist!=null || _pendingPages!=null || _playbackOrigin is not {} source ||
            !IsPlaybackSource(source) || source.Kind is ListKind.History or ListKind.Queue or ListKind.Radio)return false;
        bool local=source.Kind==ListKind.Local;
        if(local && source.Id!="local-files")return false;
        if(source.Tracks.Count<2)
        {
            var loaded=local ? LocalFilesMix() : LibraryVersion(source);
            if(loaded==null || !IsPlaybackSource(loaded) || loaded.Tracks.Count<2 || loaded.Tracks.Count<loaded.Total)return false;
            source=loaded;
        }
        var current=_queue[0];
        var order=local?_localOrder:_trackOrders.GetValueOrDefault((source.Kind,source.Id));
        var rows=order.Apply(source.Tracks.Where(IsTrackAvailable).ToList()).ToList();
        int index=rows.FindIndex(t=>ReferenceEquals(t,current));
        if(index<0)index=rows.FindIndex(t=>t.Id==current.Id && t.AddedAt==current.AddedAt);
        if(index<0)index=rows.FindIndex(t=>t.Id==current.Id);
        if(index<0 && !string.IsNullOrEmpty(current.SpotifyUri))
            index=rows.FindIndex(t=>t.SpotifyUri==current.SpotifyUri);
        if(index<0)return false;
        rows[index]=current;
        var rest=rows.Where(t=>t.Id!=current.Id &&
            (string.IsNullOrEmpty(current.SpotifyUri) || t.SpotifyUri!=current.SpotifyUri));
        var more=SmartShuffled(rest,[current],source);
        if(more.Count==0)return false;
        _playbackOrigin=source;
        _originalOrder=rows;
        _queue.AddRange(more);
        return true;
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
            tail=SmartShuffled(tail.Where(t=>!queued.Contains(t.Id)),_queue.TakeLast(SmartShuffle.ArtistCooldown),_playbackOrigin);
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
        // Keep manual additions, the listening order and the exact cursor.
        // If the current song was removed, the next advance starts at its successor.
        if(removed.Count>0)
        {
            int heard=_queue.Take(_queueIndex+1).Count(t=>removed.Contains(t.Id));
            _queueIndex-=heard;
            _originalOrder.RemoveAll(t=>removed.Contains(t.Id));
            _queue.RemoveAll(t=>removed.Contains(t.Id));
        }
        if(!CompleteSingleShuffle() && removed.Count==0)return;
        RefreshNowPanel();
        RefreshTaskbarTransport();
        if(_page==Page.Queue)QueuePage();
    }

    private static string SanitizeHistoryToken(string raw)
    {
        var sb=new System.Text.StringBuilder(Math.Min(raw.Length,48));
        foreach(char c in raw)
        {
            if(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            {
                sb.Append(c);
                if(sb.Length>=48)break;
            }
        }
        return sb.Length>0 ? sb.ToString() : "custom";
    }

    private static bool IsLocalHistoryMix(Mix? source) =>
        source != null && (source.Kind == ListKind.Local || source.Id == LocalStationId || source.Id == "local-files");

    private string? ResolveHistoryStationId(Mix? source)
    {
        if(source==null)return null;
        if(IsLocalHistoryMix(source))return LocalStationId;
        if(source.Id=="DJ_MIXER")return "DJ_MIXER";
        if(Store.Stations.Any(s=>s.Id==source.Id))return source.Id;
        if(RadioIdFor(source) is {Length:>0} radioId && Store.Stations.Any(s=>s.Id==radioId))return radioId;
        return null;
    }

    private string? RadioHistoryPathFor(string? stationId)
    {
        if(string.IsNullOrEmpty(stationId) || Store.IsPersonal)return null;
        if(stationId==LocalStationId)return Path.Combine(Store.DataDir,"RadioHistory_local_files.txt");
        string file=stationId=="DJ_MIXER" ? "RadioHistory.txt" : $"RadioHistory_{SanitizeHistoryToken(stationId)}.txt";
        return Path.Combine(Store.DataDir,file);
    }

    private static List<(long Id,string NormKey)> ReadRadioHistoryEntries(string file,bool localStation=false)
    {
        var entries=new List<(long,string)>();
        try
        {
            if(!File.Exists(file))return entries;
            var info=new FileInfo(file);
            if(info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length is <=0 or >512*1024)return entries;
            using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var reader=new StreamReader(stream,System.Text.Encoding.UTF8);
            while(reader.ReadLine() is { } line)
            {
                if(line.Length is 0 or >1024)continue;
                int sep=line.IndexOf('|');
                string idPart=sep<0 ? line : line[..sep];
                string keyPart=sep<0 ? "" : line[(sep+1)..];
                if(!long.TryParse(idPart,out long tid) || tid<=0)continue;
                if(localStation)
                {
                    long localId=-tid;
                    if(!Track.IsLocalId(localId))continue;
                    entries.Add((localId,keyPart));
                }
                else
                {
                    entries.Add((tid,keyPart));
                }
            }
            if(entries.Count>300)entries.RemoveRange(0,entries.Count-300);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
        return entries;
    }

    private void AppendStationRadioHistoryIfIdle(Track track)
    {
        if(_isolated || Store.IsPersonal || _link.Connected || _gameDetected)return;
        bool isLocal=track.IsLocal && Track.IsLocalId(track.Id);
        if(!isLocal && track.Id<=0)return;
        string? stationId=isLocal ? LocalStationId : ResolveHistoryStationId(_playbackOrigin);
        string? path=RadioHistoryPathFor(stationId);
        if(string.IsNullOrEmpty(path))return;
        try
        {
            var entries=ReadRadioHistoryEntries(path,localStation:isLocal);
            if(entries.Count>0 && entries[^1].Id==track.Id)return;
            string normKey=SmartShuffle.NormalizeTrackKey(track.Title,SmartShuffle.PrimaryArtistRaw(track));
            entries.Add((track.Id,normKey));
            while(entries.Count>300)entries.RemoveAt(0);
            var sb=new System.Text.StringBuilder(entries.Count*40);
            foreach(var (id,key) in entries)
            {
                long serializedId=isLocal ? -id : id;
                if(serializedId<=0)continue;
                sb.Append(serializedId).Append('|').Append(key).Append('\n');
            }
            Workspace.AtomicWrite(path,System.Text.Encoding.UTF8.GetBytes(sb.ToString()),durable:false);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
    }

    private void ClearRecentShuffleHistory()
    {
        _recentShuffleIds.Clear();
        _recentShuffleKeys.Clear();
        _recentShuffleProfileRevision=_profileRevision;
    }

    private void EnsureShuffleHistoryProfile()
    {
        if(_recentShuffleProfileRevision==_profileRevision)return;
        ClearRecentShuffleHistory();
    }

    private void RecordShufflePlayed(Track track)
    {
        EnsureShuffleHistoryProfile();
        bool isLocal=track.IsLocal && Track.IsLocalId(track.Id);
        if(!isLocal && track.Id<=0)return;
        _recentShuffleIds.Remove(track.Id);
        _recentShuffleIds.Add(track.Id);
        while(_recentShuffleIds.Count>RecentShuffleHistoryCap)
        {
            long dropped=_recentShuffleIds[0];
            _recentShuffleIds.RemoveAt(0);
            _recentShuffleKeys.Remove(dropped);
        }
        string key=SmartShuffle.NormalizeTrackKey(track.Title,SmartShuffle.PrimaryArtistRaw(track));
        if(key.Length>0)_recentShuffleKeys[track.Id]=key;
        AppendStationRadioHistoryIfIdle(track);
    }

    private long[]? CaptureRecentShuffleIds(bool localOnly=false)
    {
        EnsureShuffleHistoryProfile();
        if(!localOnly)return _recentShuffleIds.Count>0 ? [.._recentShuffleIds] : null;
        var filtered=_recentShuffleIds.Where(Track.IsLocalId).ToArray();
        return filtered.Length>0 ? filtered : null;
    }

    private void RestoreRecentShuffleIds(long[]? ids,bool localOnly=false)
    {
        ClearRecentShuffleHistory();
        if(ids is not {Length:>0})return;
        int start=Math.Max(0,ids.Length-RecentShuffleHistoryCap);
        for(int i=start;i<ids.Length;i++)
        {
            long id=ids[i];
            if(localOnly ? !Track.IsLocalId(id) : (id<=0 && !Track.IsLocalId(id)))continue;
            _recentShuffleIds.Remove(id);
            _recentShuffleIds.Add(id);
            Track? t=Track.IsLocalId(id) ? FindLocalStationTrack(-id) : Store.Tracks.GetValueOrDefault(id);
            if(t!=null)
            {
                string key=SmartShuffle.NormalizeTrackKey(t.Title,SmartShuffle.PrimaryArtistRaw(t));
                if(key.Length>0)_recentShuffleKeys[id]=key;
            }
        }
    }

    private (List<long> OrderedIds,HashSet<string> SongKeys) CollectShuffleHistory(Mix? source,IReadOnlyList<Track>? preceding)
    {
        EnsureShuffleHistoryProfile();
        bool localSource=IsLocalHistoryMix(source) ||
            (source==null && preceding!=null && preceding.Count>0 && preceding.All(t=>t.IsLocal));
        var ordered=new List<long>(128);
        var keys=new HashSet<string>(StringComparer.Ordinal);
        void Push(long id,string? key)
        {
            bool validId=localSource ? Track.IsLocalId(id) : id>0;
            if(validId)
            {
                ordered.Remove(id);
                ordered.Add(id);
            }
            if(!string.IsNullOrEmpty(key))keys.Add(key);
        }

        // 1. In-game persisted RadioHistory*.txt (works for both local_files and cloud stations, never private profile)
        if(localSource)
        {
            if(RadioHistoryPathFor(LocalStationId) is { } localHistoryPath)
            {
                foreach(var (id,key) in ReadRadioHistoryEntries(localHistoryPath,localStation:true))Push(id,key);
            }
        }
        else if(!LocalOnly && RadioHistoryPathFor(ResolveHistoryStationId(source)) is { } historyPath)
        {
            foreach(var (id,key) in ReadRadioHistoryEntries(historyPath,localStation:false))Push(id,key);
        }

        // 2. Desktop listening history (Store.History is newest-first -> reverse to oldest-first)
        if(!localSource && !LocalOnly)
        {
            for(int i=Store.History.Count-1;i>=0;i--)
            {
                var t=Store.History[i];
                Push(t.Id,SmartShuffle.NormalizeTrackKey(t.Title,SmartShuffle.PrimaryArtistRaw(t)));
            }
        }

        // 3. Current desktop session exact shuffle memory (oldest -> newest)
        foreach(long id in _recentShuffleIds)
        {
            if(localSource ? !Track.IsLocalId(id) : id<=0)continue;
            _recentShuffleKeys.TryGetValue(id,out var key);
            Push(id,key);
        }

        // 4. Immediately preceding tracks right before this shuffle segment (highest recency)
        if(preceding!=null)
        {
            foreach(var t in preceding)
                Push(t.Id,SmartShuffle.NormalizeTrackKey(t.Title,SmartShuffle.PrimaryArtistRaw(t)));
        }

        return (ordered,keys);
    }

    private List<Track> SmartShuffled(IEnumerable<Track> tracks,IEnumerable<Track>? preceding=null,Mix? source=null)
    {
        var precedingList=preceding?.ToList();
        var (orderedIds,songKeys)=CollectShuffleHistory(source??_playbackOrigin,precedingList);
        return SmartShuffle.Shuffle(tracks,precedingList,orderedIds,songKeys);
    }

    private Track PickShuffleStart(IReadOnlyList<Track> tracks,Mix? source=null)
    {
        bool localSource=IsLocalHistoryMix(source);
        IReadOnlyList<Track>? preceding=_current is {} cur &&
            (localSource ? (cur.IsLocal && Track.IsLocalId(cur.Id)) : cur.Id>0) ? [cur] : null;
        var (orderedIds,songKeys)=CollectShuffleHistory(source??_playbackOrigin,preceding);
        return SmartShuffle.PickStart(tracks,preceding,orderedIds,songKeys);
    }
}
