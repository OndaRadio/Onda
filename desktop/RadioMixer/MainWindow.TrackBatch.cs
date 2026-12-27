using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private bool CanDropTracks(Mix mix)
    {
        if(_shutting || !Editable(mix) || SamePlaylist(_activeList,mix))return false;
        if(mix.Kind==ListKind.Personal)
            return _tidal is {SignedIn:true,UsesV2:false,WriteEnabled:true} tidal &&
                mix.Owned==true && !_playlistWrites.Contains((tidal,mix.Id));
        if(mix.Kind==ListKind.SpotifyPlaylist)
            return CanEditSpotifyPlaylist(mix) && !_spotifyPlaylistWrites.Contains(mix.Id);
        return mix.Kind==ListKind.Mixer && !_playlistWrites.Contains((_api,mix.Id));
    }

    private void ChooseBatchPlaylist(List<Track> songs)
    {
        if(songs.Any(t=>t.IsLocal)){EnqueueLocalSelection(songs);return;}
        var header=V();
        var rows=V();
        var scroll=Scroll(rows);
        scroll.MaxHeight=300;
        Modal(Loc.F("AddSelectedTracks",Format.Count(songs.Count)),V(header,scroll));
        PlaylistSourceTabs(header,null,kind=>
        {
            scroll.MinHeight=scroll.ActualHeight;
            rows.Children.Clear();
            scroll.ScrollToHome();
            FillBatchPlaylists(rows,songs,kind);
        });
    }

    private void FillBatchPlaylists(StackPanel rows,List<Track> songs,ListKind kind)
    {
        var revision=(_profileRevision,_tidalRevision,_spotifyRevision);
        foreach(var mix in PlaylistDestinations(kind).Where(CanDropTracks))
        {
            var row=GridOf("48 * 22");
            CollectionArt(mix,36).Put(row).HorizontalAlignment=HorizontalAlignment.Left;
            V(Text(mix.Title,13.5,"Text",600),Text(Format.Count(DisplayTrackCount(mix)),12,"Muted").Spaced(0,2)).Put(row,1)
                .VerticalAlignment=VerticalAlignment.Center;
            Icon("plus",17,"Muted").Put(row,2);
            var button=ButtonOf(row,()=>
            {
                if(!rows.IsVisible || !row.IsVisible || !CanDropTracks(mix))return;
                EndDialog();
                if(revision==(_profileRevision,_tidalRevision,_spotifyRevision))Run(()=>AddTrackBatch(mix,songs));
            },mix.Title);
            button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            button.Padding=new Thickness(7,0,8,0);
            button.Height=50;
            button.Put(rows);
        }
        if(rows.Children.Count==0)Paragraph(Loc.T("NoWritablePlaylists")).Put(rows);
    }

    // Spotify rows can be dragged as soon as the playlist appears, before
    // background matching has filled their local catalog IDs. Spotify writes
    // use the original URI and never need this step.
    private async Task<List<Track>?> CatalogPlaylistTracks(List<Track> songs)
    {
        var unresolved=songs.Where(t=>t.Id<=0).Select(SpotifyInfoFromRow)
            .OfType<SpotifyTrackInfo>().DistinctBy(t=>t.Uri).ToList();
        var matches=new Dictionary<string,Track>(StringComparer.Ordinal);
        if(unresolved.Count>0)
        {
            var api=_api;
            var revision=(_profileRevision,_tidalRevision,_spotifyRevision);
            if(api.CanSearchCatalog)
            {
                var matching=_spotifyMatcher.ResolveBatchToTidalDetailedAsync(unresolved,api,null,Life);
                if(!matching.IsCompleted)Notify(unresolved.Count==1 ? Loc.T("Checking") :
                    Loc.F("SpotifyResolvingToast",unresolved.Count));
                var (results,errors)=await matching;
                if(_shutting || api!=_api || revision!=(_profileRevision,_tidalRevision,_spotifyRevision))return null;
                if(errors>0){Notify(Loc.T("SpotifyCatalogTransientError"));return null;}
                for(int i=0;i<results.Count;i++)
                    if(results[i] is {Id:>0} track && IsTrackAvailable(track))matches[unresolved[i].Uri]=track;
            }
            else
            {
                foreach(var sp in unresolved)
                    if(_spotifyMatcher.TryGetCachedTidalMatch(sp,out var track) && track is {Id:>0} && IsTrackAvailable(track))
                        matches[sp.Uri]=track;
            }
            if(matches.Count>0)ApplyResolvedSpotifyTracks(matches,true);
        }
        var ready=new List<Track>(songs.Count);
        foreach(var song in songs)
        {
            if(song.Id>0 && IsTrackAvailable(song))ready.Add(song);
            else if(song.Id<=0 && song.SpotifyUri is {} uri && matches.TryGetValue(uri,out var track))ready.Add(track);
        }
        if(ready.Count>0)return ready;
        Notify(Loc.T(songs.Count==1?"NotAvailableOnOnda":"SpotifyStationNoMatchedTracks"));
        return null;
    }

    private async Task AddTrackBatch(Mix destination,List<Track> songs)
    {
        if(songs.Any(t=>t.IsLocal)){Notify(Loc.T("LocalOnDevice"));return;}
        if(destination.Kind==ListKind.SpotifyPlaylist){await AddTrackBatchToSpotifyAsync(destination,songs);return;}
        if(OwnedPlaylist(destination) is not {} list || !CanDropTracks(list))return;
        bool personal=list.Kind==ListKind.Personal;
        var provider=personal?_tidal!:_api;
        var revision=(_profileRevision,_tidalRevision);
        bool Current()=>!_shutting && revision==(_profileRevision,_tidalRevision) &&
            ReferenceEquals(provider,personal?_tidal:_api) && provider.SignedIn &&
            OwnedPlaylist(list) is {} owner && (!personal || owner.Owned==true);
        var key=(provider,list.Id);
        if(!_playlistWrites.Add(key))return;
        _refreshPlaylistRow?.Invoke(list);
        Mix? final=null;
        bool writing=false;
        try
        {
            int unavailable=0;
            if(songs.Any(t=>t.Id<=0 || !IsTrackAvailable(t)))
            {
                var ready=await CatalogPlaylistTracks(songs);
                if(!Current() || ready==null)return;
                unavailable=songs.Count-ready.Count;
                songs=ready;
            }
            var full=await ReadSourceAsync(list,Life);
            if(!Current())return;
            var ids=full.Tracks.Select(t=>t.Id).ToHashSet();
            var missing=songs.Where(t=>IsTrackAvailable(t) && t.Id>0 && ids.Add(t.Id)).ToList();
            if(missing.Count==0)
            {
                RememberPlaylist(full);
                Notify(unavailable>0 ? Loc.F("CatalogBatchPartial",Format.Count(0),list.Title,unavailable)
                    : Loc.F("SelectionAlreadySaved",list.Title));
                return;
            }
            if(!personal && ids.Count>10000)throw new HumanError(Loc.T("PlaylistTooLarge"));
            writing=true;
            var result=full;
            int sent=0;
            foreach(var batch in missing.Chunk(MixerApi.MaxPlaylistWriteBatch))
            {
                if(!Current())return;
                if(personal)await provider.AppendTidalTracks(list.Id,batch,Life);
                else result=await provider.AddTracksBatch(list.Id,batch,Life);
                if(!Current())return;
                sent+=batch.Length;
                if(sent<missing.Count)Notify(Loc.F("SyncedOfTracks",sent,missing.Count));
            }
            if(personal)result=await ReadSourceAsync(list,Life);
            if(!Current())return;
            var verified=result.Tracks.Select(t=>t.Id).ToHashSet();
            if(!SamePlaylist(result,list) || result.Tracks.Count<result.Total || missing.Any(t=>!verified.Contains(t.Id)))
                throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            if(personal)
            {
                if(_tidalReportedTotals.TryGetValue(result.Id,out int prevRep) && prevRep>0)
                    _tidalReportedTotals[result.Id]=Math.Max(result.Tracks.Count,prevRep+missing.Count);
                else if(result.Tracks.Count>0 && !_tidalZeroReportedIds.Contains(result.Id))
                    _tidalReportedTotals[result.Id]=result.Tracks.Count;
                if(_tidalLatestProviderTotals.TryGetValue(result.Id,out int prevLatest) && prevLatest>0)
                    _tidalLatestProviderTotals[result.Id]=Math.Max(result.Tracks.Count,prevLatest+missing.Count);
            }
            RememberPlaylist(result);
            final=result;
            if(_page==Page.Playlist && SamePlaylist(_activeList,result))
            {
                CancelView();
                _activeList=result;
                DrawList(result);
            }
            if(GameIntegrationEnabled && !personal)
            {
                if(OnWheel(result.Id))PresentStation(result);
                else ShowStations();
            }
            if(_page==Page.Library)LibraryPage();
            Notify(unavailable>0 ? Loc.F("CatalogBatchPartial",Format.Count(missing.Count),result.Title,unavailable)
                : Loc.F("BatchSaved",Format.Count(missing.Count),result.Title));
        }
        catch(Exception) when(writing && Current())
        {
            if(personal)
            {
                _tidalHydratedIds.Remove(list.Id);
                if(GameIntegrationEnabled)QueueMirrorCheck(list.Id);
                _lastTidalSyncUtc=DateTimeOffset.MinValue;
                SaveTidalCacheSoon();
            }
            // Only report confirmed contents. A retry rereads the destination
            // and skips any preceding batch that the provider already accepted.
            try
            {
                var reread=await ReadSourceAsync(list,Life);
                if(Current()){RememberPlaylist(reread);final=reread;}
            }
            catch(Exception) when(!_shutting){}
            if(Current())Notify(Loc.F("BatchIncomplete",list.Title));
        }
        finally
        {
            _playlistWrites.Remove(key);
            _refreshPlaylistRow?.Invoke(list);
        }
        if(GameIntegrationEnabled && personal && final!=null && Current())
        {
            foreach(string sid in FindAllMirroredMixerPlaylistIds(final.Id))
                _stationChecks.Remove(sid);
            await AutoSyncMirroredStationAsync(final.Id,final.Title,final.Tracks);
        }
    }
}
