using System.Net;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // A cached playlist may have no catalog availability metadata. Remember a
    // failed stream only if the catalogue confirms that exact recording.
    private readonly Dictionary<long,(long Until,bool Spatial)> _confirmedUnavailable = [];
    private int _availabilityRevision;

    // Apply the active catalog response to earlier metadata-free copies of the
    // same recording. No additional requests and no changes to saved lists.
    private void ObserveCatalogTracks(IEnumerable<Track> songs)
    {
        bool changed=false;
        long now=Environment.TickCount64;
        foreach(var song in songs)
        {
            bool known=_confirmedUnavailable.TryGetValue(song.Id,out var prior);
            if(song.SpatialOnly || song.Unavailable)
            {
                if(!known || prior.Until<=now || prior.Spatial!=song.SpatialOnly)changed=true;
                _confirmedUnavailable[song.Id]=(song.SpatialOnly?long.MaxValue:now+5*60_000,song.SpatialOnly);
            }
            else if(known && (prior.Spatial?song.HasAudioModes:song.StreamConfirmed))
            {
                _confirmedUnavailable.Remove(song.Id);
                changed=true;
            }
        }
        if(!changed)return;
        _availabilityRevision++;
        if(_djMixTracks.RemoveAll(t=>!IsTrackAvailable(t))>0)_homeLibraryKey=null;
        // Never interrupt a song that is already playing, or change the
        // game's queue in response to a desktop search.
        if(!_link.Connected && _queue.Count>0 && (_current==null || IsTrackAvailable(_current) ||
            !_player.Open && _loadingAudio==null))DiscardUnavailableQueueItems();
        RefreshSidebar();
        if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
        else if(_page==Page.Stations)StationsPage();
    }

    private bool IsTrackAvailable(Track song)
    {
        if(LocalOnly && !song.IsLocal)return false;
        if(song.SpatialOnly || song.Unavailable)return false;
        if(!song.HasAudioModes && Store.Tracks.TryGetValue(song.Id,out var known) && known.SpatialOnly)return false;
        if(!_confirmedUnavailable.TryGetValue(song.Id,out var flag))return true;
        if(Environment.TickCount64<flag.Until)return false;
        _confirmedUnavailable.Remove(song.Id);
        return true;
    }

    private void ResetCatalogAvailability()
    {
        _confirmedUnavailable.Clear();
        _availabilityRevision++;
        InvalidateSearchCatalog();
    }

    private async Task CheckFailedRecordingAsync(MixerApi catalog,Track song,HttpStatusCode status)
    {
        int profile=_profileRevision,tidal=_tidalRevision,play=_playRevision;
        bool Current()=>!_shutting && ReferenceEquals(catalog,_api) && profile==_profileRevision &&
            tidal==_tidalRevision && play==_playRevision && _current?.Id==song.Id && !_link.Connected;
        if(!Current())return;
        Track? info=null;
        if(catalog.CanSearchCatalog)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(Life);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try{info=await catalog.TrackInfo(song.Id,timeout.Token);}
            catch(Exception e) when(e is HttpRequestException or HumanError or OperationCanceledException or System.Text.Json.JsonException){}
        }
        if(!Current())return;
        if(info?.Id!=song.Id || (!info.SpatialOnly && !info.Unavailable))
        {
            // 502 can mean a transport/decoder problem. It is not a market ban.
            Notify(Loc.T(status==HttpStatusCode.BadGateway?"ServerAudioUnavailable":"FullPlaybackUnavailableForThisTrack"));
            return;
        }

        _confirmedUnavailable[song.Id]=(info.SpatialOnly?long.MaxValue:Environment.TickCount64+5*60_000,info.SpatialOnly);
        _availabilityRevision++;
        if(info.SpatialOnly)Store.Tracks[song.Id]=info;
        _djMixTracks.RemoveAll(t=>t.Id==song.Id);
        _homeLibraryKey=null;
        DiscardUnavailableQueueItems();
        InvalidateSearchCatalog();
        RefreshSidebar();
        if(_page==Page.Playlist && _activeList is {} active && _readingPlaylist==null)
            DrawList(active);
        else if(_page==Page.Library && !SearchBox.IsKeyboardFocused)LibraryPage();
        else if(_page==Page.Stations)StationsPage();
        else if(_page==Page.Artist && _artistView is {} view)DrawArtist(view);
        else if(_page==Page.Queue)QueuePage();
        else if(_page==Page.History)HistoryPage();
        else if(_page==Page.Home){ShowShelf();RefreshHomeMix();}
        Notify(Loc.T(info.SpatialOnly?"DjSpatialOnly":"DjUnavailable"));
    }

    // Only the playback copy is pruned. The source playlist, IDs, pagination
    // offsets and user favourites stay intact so a new market can restore them.
    private void DiscardUnavailableQueueItems()
    {
        int removedBefore=0;
        for(int i=0;i<_queue.Count && i<=_queueIndex;i++)if(!IsTrackAvailable(_queue[i]))removedBefore++;
        _queueIndex-=removedBefore;
        _queue.RemoveAll(t=>!IsTrackAvailable(t));
        _originalOrder.RemoveAll(t=>!IsTrackAvailable(t));
        if(_current!=null && !IsTrackAvailable(_current))
        {
            _queueIndex=Math.Min(_queueIndex+1,_queue.Count-1);
            _current=_queueIndex>=0?_queue[_queueIndex]:null;
            _resumePoint=null;
            _failedSelection=false;
            NowPlaying(true);
        }
    }
}
