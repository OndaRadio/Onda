using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private async Task RemoveCatalogSelectionAsync(Mix list,List<Track> songs)
    {
        if(_shutting || !EditableSelection(list) || list.Kind is not (ListKind.Mixer or ListKind.Personal) ||
            songs.Count==0)return;
        bool personal=list.Kind==ListKind.Personal;
        var provider=personal?_tidal!:_api;
        var revision=(_profileRevision,_tidalRevision);
        bool Current()=>!_shutting && revision==(_profileRevision,_tidalRevision) &&
            ReferenceEquals(provider,personal?_tidal:_api) && provider.SignedIn &&
            OwnedPlaylist(list) is {} owner && Editable(owner);
        var key=(provider,list.Id);
        if(!Current() || !_playlistWrites.Add(key))return;
        _refreshPlaylistRow?.Invoke(list);
        bool attempted=false,verified=false;
        Mix? final=null;
        try
        {
            var before=await ReadPlaylistForEdit(list,provider,Life,forceRefresh:true);
            if(!Current())return;
            // These APIs delete by recording ID. Never rewrite a whole
            // playlist, or guess which occurrence to delete when ambiguous.
            var ids=songs.Select(t=>t.Id).ToHashSet();
            var counts=before.Tracks.CountBy(t=>t.Id).ToDictionary();
            if(ids.Count==songs.Count && ids.All(id=>id>0 && counts.GetValueOrDefault(id)==1))
            {
                try
                {
                    if(songs.Count>5)Notify(Loc.T("Saving"));
                    foreach(var song in songs)
                    {
                        if(!Current())return;
                        attempted=true;
                        if(personal)await provider.RemoveTidalPlaylistTrack(list.Id,song.Id,Life);
                        else await provider.Change(list.Id,null,song,true,Life);
                    }
                }
                catch(Exception) when(attempted && Current())
                {
                    // A timed-out DELETE can still have committed. Verify
                    // the result once, without resending the request.
                }
            }
            if(!Current())return;
            var result=attempted?await ReadPlaylistForEdit(list,provider,Life,forceRefresh:true):before;
            if(!Current())return;
            final=result;
            var remaining=result.Tracks.Select(t=>t.Id).ToHashSet();
            int removed=ids.Count(id=>counts.ContainsKey(id) && !remaining.Contains(id));
            verified=attempted && removed==songs.Count &&
                before.Tracks.Where(t=>!ids.Contains(t.Id)).Select(t=>t.Id)
                    .SequenceEqual(result.Tracks.Select(t=>t.Id));
            if(personal && removed>0)
            {
                int n=result.Tracks.Count;
                if(_tidalReportedTotals.TryGetValue(list.Id,out int reported) && reported>0)
                    _tidalReportedTotals[list.Id]=Math.Max(n,reported-removed);
                if(_tidalLatestProviderTotals.TryGetValue(list.Id,out int latest) && latest>0)
                    _tidalLatestProviderTotals[list.Id]=Math.Max(n,latest-removed);
            }
            RememberPlaylist(result);
            if(_page==Page.Playlist && SamePlaylist(_activeList,result))
            {
                CancelView();
                _activeList=result;
                DrawList(result);
            }
            if(!personal)
            {
                if(GameIntegrationEnabled && OnWheel(result.Id))PresentStation(result);
                else ShowStations();
            }
            if(_page==Page.Library)LibraryPage();
        }
        catch(Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("ONDA playlist removal: "+ex.GetType().Name);
            if(personal && attempted && Current())
            {
                _tidalHydratedIds.Remove(list.Id);
                QueueMirrorCheck(list.Id);
                _lastTidalSyncUtc=DateTimeOffset.MinValue;
                SaveTidalCacheSoon();
            }
        }
        finally
        {
            _playlistWrites.Remove(key);
            _refreshPlaylistRow?.Invoke(list);
            if(Current())Notify(verified?Loc.F("RemovedSelected",Format.Count(songs.Count),list.Title)
                :Loc.F("SelectionRemovalIncomplete",list.Title));
        }
        if(GameIntegrationEnabled && personal && attempted && final!=null && Current())
        {
            foreach(string sid in FindAllMirroredMixerPlaylistIds(final.Id))
                _stationChecks.Remove(sid);
            var token=GameIntegrationToken;
            try{await AutoSyncMirroredStationAsync(final.Id,final.Title,final.Tracks);}
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
        }
    }
}
