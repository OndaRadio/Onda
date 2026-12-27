using RadioMixer.Services.Spotify;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private bool CanCloneToTidal(Mix source)
    {
        if(_api is not {SignedIn:true,Personal:false,UsesV2:false} ||
           _tidal is not {SignedIn:true,UsesV2:false,WriteEnabled:true})return false;
        if(source.Kind==ListKind.PublicPlaylist)
            return _api.CanSearchCatalog && Guid.TryParseExact(source.Id,"D",out var pubGuid) && pubGuid!=Guid.Empty &&
                !_tidalLibrary.Any(m=>m.Id==source.Id && m.Owned==true);
        if(source.Kind==ListKind.Personal)
            return source.Owned==false && Guid.TryParseExact(source.Id,"D",out var persGuid) && persGuid!=Guid.Empty;
        if(source.Kind!=ListKind.Mixer || !Format.MixerId(source.Id))return false;
        return SourceOf(source.Id) switch
        {
            {IsPublic:true} pub=>!_tidalLibrary.Any(m=>m.Id==pub.PlaylistId && m.Owned==true),
            {IsPublic:false}=>LinkedPlaylist(source.Id) is {Kind:ListKind.Personal,Owned:false},
            _=>!(_tidalLoading && !Store.Prefs.StationSources.ContainsKey(source.Id) && Store.Prefs.TidalMirrors.ContainsValue(source.Id))
        };
    }

    private bool CanCloneToSpotify(Mix source)
    {
        if(_api is not {SignedIn:true,Personal:false,UsesV2:false} || !SpotifyLinked)return false;
        if(source.Kind==ListKind.SpotifyPlaylist)
            return IsValidSpotifyBase62Id(source.Id) && source.Owned==false &&
                !_spotifyLibrary.Any(m=>m.Id==source.Id && m.Owned==true);
        if(source.Kind==ListKind.PublicPlaylist)
            return _api.CanSearchCatalog && Guid.TryParseExact(source.Id,"D",out var pubGuid) && pubGuid!=Guid.Empty;
        if(source.Kind!=ListKind.Mixer || !Format.MixerId(source.Id))return false;
        return SpotifySourceOf(source.Id) switch
        {
            {IsPublic:true} pub=>!_spotifyLibrary.Any(m=>m.Id==pub.PlaylistId && m.Owned==true),
            {IsPublic:false}=>LinkedSpotifyPlaylist(source.Id) is {Kind:ListKind.SpotifyPlaylist,Owned:false},
            _=>!(_spotifyLoading && !Store.Prefs.SpotifySources.ContainsKey(source.Id) && Store.Prefs.SpotifyMirrors.ContainsValue(source.Id))
        };
    }

    private bool CanClone(Mix source)=>CanCloneToTidal(source) || CanCloneToSpotify(source);

    private Mix RadioEntry(string id)=>id==LocalStationId ? LocalStationMix() : _stationData.GetValueOrDefault(id) ??
        _library.FirstOrDefault(m=>m.Id==id) ?? new Mix(id,StationTitle(id),"",0,[]);

    private void CloneAction(List<(string,string,Action)> menu,Mix source)
    {
        if(CanClone(source))menu.Add(("copy",Loc.T("ClonePlaylist"),()=>ClonePlaylist(source)));
    }

    private void ClonePlaylist(Mix source)
    {
        if(CanCloneToTidal(source))
        {
            ClonePlaylistToTidal(source);
            return;
        }
        if(CanCloneToSpotify(source))
            ClonePlaylistToSpotify(source);
    }

    private void ClonePlaylistToTidal(Mix source)
    {
        if(!CanCloneToTidal(source))return;
        var id=source.Kind==ListKind.Mixer?source.Id:RadioIdFor(source);
        var station=id!=null && OnWheel(id)?id:null;
        if(station!=null && Store.InvalidConfig){Notify(Store.Warning??Loc.T("InvalidConfiguration"));return;}
        var revision=(_profileRevision,_tidalRevision);
        string hint=Loc.F(station==null?"CloneLibraryHint":"CloneStationHint",_tidal!.User!.Name);
        Prompt(Loc.T("ClonePlaylist"),hint,Format.SafeTitle(PlaylistLabel(source),120),Loc.T("ClonePlaylist"),title=>
        {
            if(revision!=(_profileRevision,_tidalRevision) || !CanCloneToTidal(source))return;
            var progress=Paragraph(Loc.T("ReadingPlaylist"),14,"Muted");
            StationOperation(Loc.T("ClonePlaylist"),title,progress,
                (ct,valid)=>ClonePlaylistAsync(source,title,station,ct,valid,text=>progress.Text=text),requiresStation:station!=null);
        });
    }

    private void ClonePlaylistToSpotify(Mix source)
    {
        if(!CanCloneToSpotify(source))return;
        var id=source.Kind==ListKind.Mixer?source.Id:RadioIdFor(source);
        var station=id!=null && OnWheel(id)?id:null;
        if(station!=null && Store.InvalidConfig){Notify(Store.Warning??Loc.T("InvalidConfiguration"));return;}
        var revision=(_profileRevision,_spotifyRevision);
        string hint=Loc.F(station==null?"CloneSpotifyLibraryHint":"CloneSpotifyStationHint",SpotifyDisplayName);
        Prompt(Loc.T("ClonePlaylist"),hint,Format.SafeTitle(PlaylistLabel(source),120),Loc.T("ClonePlaylist"),title=>
        {
            if(revision!=(_profileRevision,_spotifyRevision) || !CanCloneToSpotify(source))return;
            var progress=Paragraph(Loc.T("ReadingPlaylist"),14,"Muted");
            StationOperation(Loc.T("ClonePlaylist"),title,progress,
                (ct,valid)=>CloneToSpotifyAsync(source,title,station,ct,valid,text=>progress.Text=text),requiresStation:station!=null);
        });
    }

    private async Task ClonePlaylistAsync(Mix source,string title,string? station,CancellationToken ct,
        Func<bool> valid,Action<string> progress)
    {
        if(station!=null && !GameIntegrationEnabled || !CanCloneToTidal(source) || _tidal is not {} tidal || !valid())return;
        var api=_api;
        var original=station==null?null:SourceOf(station);
        if(station!=null && (!OnWheel(station) || (source.Kind==ListKind.Mixer?source.Id:RadioIdFor(source))!=station))
            throw new HumanError(Loc.T("StationNotConfigured"));
        bool Current()=>valid() && ReferenceEquals(api,_api) && ReferenceEquals(tidal,_tidal) && tidal.SignedIn &&
            (station==null || OnWheel(station) && SourceOf(station)==original);
        // A public radio ID or cross-provider station is read directly from ONDA.
        // A followed TIDAL station uses its latest catalogue contents, including edits made since the last poll.
        var linked=station!=null && LinkedPlaylist(station) is {} l &&
            (l.Kind==ListKind.Personal || (l.Kind==ListKind.PublicPlaylist && _api.CanSearchCatalog)) ? l : null;
        var full=await ReadSourceAsync(linked??source,ct);
        if(!Current())return;
        var tracks=RadioSongs(full.Tracks);
        if(tracks.Count==0)
            throw new HumanError(Loc.T((linked??source).Kind is ListKind.Personal or ListKind.PublicPlaylist?"ThisTidalPlaylistIsEmpty":"EmptyPlaylistNotice"));
        if(station!=null && tracks.Count>10000)throw new HumanError(Loc.T("StationTooLarge"));
        progress(Loc.F("SyncingItem",Format.Count(tracks.Count)));
        // Create once, then append in explicit batches. Never pass a large
        // initial list to an older helper that truncates at 500 entries.
        var created=await tidal.CreateTidalPlaylist(title,null,ct);
        if(!Current())return;
        if(!Guid.TryParseExact(created.Id,"D",out var guid) || guid==Guid.Empty || created.Id==full.Id ||
           created.Owned==false || _tidalLibrary.Any(m=>m.Id==created.Id))
            throw new HumanError(Loc.T("UnrecognizedTidalPlaylist"));
        created=created with {Owned=true};
        _tidalLibrary.Insert(0,created);
        _playlistWrites.Add((tidal,created.Id));
        bool copied=false;
        try
        {
            foreach(var batch in tracks.Chunk(100))
            {
                ct.ThrowIfCancellationRequested();
                if(!Current())return;
                await tidal.AppendTidalTracks(created.Id,batch,ct);
                if(!Current())return;
                created.Tracks.AddRange(batch);
                progress(Loc.F("SyncedOfTracks",created.Tracks.Count,tracks.Count));
            }
            var verified=await ReadSourceAsync(created,ct);
            if(!Current())return;
            if(!verified.Tracks.Select(t=>t.Id).SequenceEqual(tracks.Select(t=>t.Id)))
                throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            var covers=ExtractCovers(verified.Tracks);
            var ready=verified with {Owned=true,Covers=covers,Cover=covers.FirstOrDefault()??verified.Cover};
            if(_tidalLibrary.All(m=>m.Id!=ready.Id))_tidalLibrary.Insert(0,ready);
            if(ready.Tracks.Count>0)
            {
                _tidalReportedTotals[ready.Id]=ready.Tracks.Count;
                _tidalLatestProviderTotals[ready.Id]=ready.Tracks.Count;
            }
            RememberPlaylist(ready);
            copied=true;
            if(station!=null)
            {
                progress(Loc.T("SavingToRadioStation"));
                await _mirrorWriter.WaitAsync(ct);
                try
                {
                    if(!Current())return;
                    var songs=RadioSongs(ready.Tracks);
                    if(songs.Count==0)throw new HumanError(Loc.T("ThisTidalPlaylistIsEmpty"));
                    // Never write to the original owner's ID. The new station
                    // replaces exactly one slot, even when all 16 are occupied.
                    var saved=await api.SaveStationCopy(null,title,songs,ct,(sent,total)=>
                    {
                        if(total>MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(()=>{if(Current())progress(Loc.F("SyncedOfTracks",sent,total));});
                    });
                    if(!Current())return;
                    if(saved.Id==station || _library.Any(m=>m.Id==saved.Id))
                        throw new HumanError(Loc.T("UnrecognizedPlaylist"));
                    _library.Insert(0,saved);
                    BindSource(saved.Id,ready);
                    ReplaceStationSlot(station,saved.Id);
                    _lastMirroredHash[ready.Id]=MirrorFingerprint(title,songs);
                    PresentStation(saved);
                    if(_page==Page.Playlist && (_activeList?.Id==station ||
                        (_activeList?.Kind is ListKind.Personal or ListKind.PublicPlaylist && _activeList.Id==source.Id)))
                        OpenList(ready,false);
                }
                finally{_mirrorWriter.Release();}
            }
            RefreshSidebar();
            if(_page==Page.Library)LibraryPage();
            Notify(Loc.F(station==null?"TidalPlaylistCreated":"StationCloned",ready.Title)+
                (station!=null && _link.Connected?" "+Loc.T("RestartForStations"):""));
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception) when(Current())
        {
            throw new HumanError(Loc.F(station==null?"CloneLibraryIncomplete":copied?"CloneStationFailed":"CloneIncomplete",title));
        }
        finally
        {
            _playlistWrites.Remove((tidal,created.Id));
            if(!copied && ReferenceEquals(_tidal,tidal) && !_shutting)
            {
                _tidalHydratedIds.Remove(created.Id);
                _lastTidalSyncUtc=DateTimeOffset.MinValue;
                RefreshSidebar();
                SaveTidalCacheSoon();
                if(ct.IsCancellationRequested)Notify(Loc.F(station==null || !GameIntegrationEnabled?"CloneLibraryIncomplete":"CloneIncomplete",title));
            }
        }
    }

    private async Task CloneToSpotifyAsync(Mix source,string title,string? station,CancellationToken ct,
        Func<bool> valid,Action<string> progress)
    {
        if(station!=null && !GameIntegrationEnabled || !CanCloneToSpotify(source) || _spotifyClient is not {} client || !valid())return;
        var api=_api;
        var originalSource=station==null?null:SourceOf(station);
        var originalSpotifySource=station==null?null:SpotifySourceOf(station);
        if(station!=null && (!OnWheel(station) || (source.Kind==ListKind.Mixer?source.Id:RadioIdFor(source))!=station))
            throw new HumanError(Loc.T("StationNotConfigured"));
        bool Current()=>valid() && ReferenceEquals(api,_api) && ReferenceEquals(client,_spotifyClient) && SpotifyLinked &&
            (station==null || (OnWheel(station) && SourceOf(station)==originalSource && SpotifySourceOf(station)==originalSpotifySource));

        var linked=station!=null && LinkedPlaylist(station) is {} l &&
            (l.Kind==ListKind.SpotifyPlaylist || (l.Kind==ListKind.PublicPlaylist && _api.CanSearchCatalog)) ? l : null;
        var effective=linked??source;
        List<string> targetUris;
        List<Track>? preMatchedTidalSongs=null;
        int skippedNotOnSpotify=0;
        string? sourceSpotifyId=null;

        SpotifyPlaylistInfo created;
        try
        {
            if(effective.Kind==ListKind.SpotifyPlaylist && IsValidSpotifyBase62Id(effective.Id))
            {
                sourceSpotifyId=effective.Id;
                var (_,rawTracks)=await client.GetPlaylistTracksAsync(effective.Id,ct,(n,tot)=>
                    Dispatcher.InvokeAsync(()=>{if(Current())progress(Loc.F("SpotifyReadingProgress",n,tot));}));
                if(!Current())return;
                targetUris=rawTracks.Select(t=>t.Uri).Where(u=>!string.IsNullOrEmpty(u)).ToList();
                if(targetUris.Count==0)throw new HumanError(Loc.T("ThisSpotifyPlaylistIsEmpty"));
                if(station!=null && targetUris.Count>10000)throw new HumanError(Loc.T("StationTooLarge"));
            }
            else
            {
                var full=await ReadSourceAsync(effective,ct);
                if(!Current())return;
                var tracks=RadioSongs(full.Tracks);
                if(tracks.Count==0)throw new HumanError(Loc.T("EmptyPlaylistNotice"));
                if(station!=null && tracks.Count>10000)throw new HumanError(Loc.T("StationTooLarge"));

                long lastTick=0;
                var (resolved,transientErrors)=await _spotifyMatcher.ResolveBatchToSpotifyDetailedAsync(tracks,client,(done,total,_)=>
                {
                    long now=Environment.TickCount64;
                    if(done==total || now-lastTick>=120)
                    {
                        lastTick=now;
                        Dispatcher.InvokeAsync(()=>{if(Current())progress(Loc.F("SpotifyFindingTracks",done,total));});
                    }
                },ct);
                if(!Current())return;
                SaveSpotifyCacheSoon();
                if(transientErrors>0)throw new HumanError(Loc.T("SpotifyCatalogTransientError"));

                targetUris=[];
                var matchedTidal=new List<Track>(tracks.Count);
                for(int i=0;i<tracks.Count && i<resolved.Count;i++)
                {
                    if(resolved[i] is {Uri.Length:>0} sp)
                    {
                        targetUris.Add(sp.Uri);
                        matchedTidal.Add(tracks[i]);
                    }
                }
                skippedNotOnSpotify=tracks.Count-targetUris.Count;
                if(targetUris.Count==0)throw new HumanError(Loc.T("SpotifyCloneNoMatchedTracks"));
                preMatchedTidalSongs=RadioSongs(matchedTidal);
            }

            progress(Loc.F("SyncingItem",Format.Count(targetUris.Count)));
            created=await client.CreatePlaylistAsync(title,"",null,ct);
        }
        catch(SpotifyAuthException ex) when(ex.RequiresReauth)
        {
            OnSpotifySessionExpired();
            return;
        }
        if(!Current())return;
        if(!IsValidSpotifyBase62Id(created.Id) || string.Equals(created.Id,sourceSpotifyId,StringComparison.Ordinal) ||
           !created.CanEditItems || _spotifyPlaylists.Any(p=>p.Id==created.Id))
            throw new HumanError(Loc.T("UnrecognizedSpotifyPlaylist"));

        int spRev=_spotifyRevision;
        _spotifyPlaylistWrites.Add(created.Id);
        bool copied=false;
        try
        {
            int appended=0;
            foreach(var batch in targetUris.Chunk(100))
            {
                ct.ThrowIfCancellationRequested();
                if(!Current())return;
                await client.AddTracksToPlaylistAsync(created.Id,batch,ct);
                if(!Current())return;
                appended+=batch.Length;
                progress(Loc.F("SyncedOfTracks",appended,targetUris.Count));
            }

            var (verifiedInfo,verifiedRaw)=await client.GetPlaylistTracksAsync(created.Id,ct);
            if(!Current())return;
            if(verifiedRaw.Count<targetUris.Count)
                throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));

            verifiedInfo=verifiedInfo with {CanEditItems=true};
            ApplyHydratedSpotifyPlaylist(verifiedInfo,verifiedRaw,updateOpenView:false);
            var ready=_spotifyLibrary.FirstOrDefault(m=>m.Id==verifiedInfo.Id) ?? BuildSpotifyMix(verifiedInfo,verifiedRaw);
            copied=true;

            if(station!=null)
            {
                List<Track> radioSongs;
                if(preMatchedTidalSongs is {Count:>0})
                {
                    radioSongs=preMatchedTidalSongs;
                }
                else
                {
                    long lastTick=0;
                    var matched=await _spotifyMatcher.ResolveBatchToTidalAsync(verifiedRaw,api,(done,total,_)=>
                    {
                        long now=Environment.TickCount64;
                        if(done==total || now-lastTick>=120)
                        {
                            lastTick=now;
                            Dispatcher.InvokeAsync(()=>{if(Current())progress(Loc.F("SpotifyResolvingTracks",done,total));});
                        }
                    },ct);
                    if(!Current())return;
                    radioSongs=RadioSongs(matched.OfType<Track>());
                    SaveSpotifyCacheSoon();
                }

                if(radioSongs.Count==0)throw new HumanError(Loc.T("SpotifyStationNoMatchedTracks"));
                progress(Loc.T("SavingToRadioStation"));
                await _mirrorWriter.WaitAsync(ct);
                try
                {
                    if(!Current())return;
                    // Never write to the original owner's ID. The new station
                    // replaces exactly one slot, even when all 16 are occupied.
                    var saved=await api.SaveStationCopy(null,title,radioSongs,ct,(sent,total)=>
                    {
                        if(total>MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(()=>{if(Current())progress(Loc.F("SyncedOfTracks",sent,total));});
                    });
                    if(!Current())return;
                    if(saved.Id==station || _library.Any(m=>m.Id==saved.Id))
                        throw new HumanError(Loc.T("UnrecognizedPlaylist"));
                    _library.Insert(0,saved);
                    BindSpotifySource(saved.Id,verifiedInfo.Id,isPublic:false);
                    ReplaceStationSlot(station,saved.Id);
                    _lastSpotifyMirroredHash[verifiedInfo.Id]=MirrorFingerprint(title,radioSongs);
                    PresentStation(saved);
                    if(_page==Page.Playlist && (_activeList?.Id==station ||
                        (_activeList?.Kind is ListKind.SpotifyPlaylist or ListKind.PublicPlaylist && _activeList.Id==source.Id)))
                        OpenList(ready,false);
                }
                finally{_mirrorWriter.Release();}
            }

            RefreshSidebar();
            if(_page==Page.Library)LibraryPage();
            string notice=Loc.F(station==null?"SpotifyPlaylistCreated":"StationCloned",ready.Title);
            if(skippedNotOnSpotify>0)notice+=Loc.F("SpotifyCloneSkippedNote",skippedNotOnSpotify);
            if(station!=null && _link.Connected)notice+=" "+Loc.T("RestartForStations");
            Notify(notice);
        }
        catch(SpotifyAuthException ex) when(ex.RequiresReauth){OnSpotifySessionExpired();}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception) when(Current())
        {
            throw new HumanError(Loc.F(station==null?"CloneSpotifyLibraryIncomplete":copied?"CloneSpotifyStationFailed":"CloneSpotifyIncomplete",title));
        }
        finally
        {
            if(spRev==_spotifyRevision && ReferenceEquals(_spotifyClient,client))
            {
                _spotifyPlaylistWrites.Remove(created.Id);
                if(copied)
                {
                    _pendingSpotifyPlaylistIds.Remove(created.Id);
                }
                else if(!_shutting)
                {
                    _spotifyHydratedIds.Remove(created.Id);
                    _lastSpotifySyncUtc=DateTimeOffset.MinValue;
                    RefreshSidebar();
                    SaveSpotifyCacheSoon();
                    if(ct.IsCancellationRequested)Notify(Loc.F(station==null || !GameIntegrationEnabled?"CloneSpotifyLibraryIncomplete":"CloneSpotifyIncomplete",title));
                }
                DrainPendingSpotifyDealerWork(spRev);
            }
        }
    }

    private void ReplaceStationSlot(string previous,string next)
    {
        if(Store.IsStationDisabled(previous))
        {
            int index=Store.Prefs.DisabledStations.FindIndex(station=>station.Id==previous);
            Store.Prefs.DisabledStations[index]=Store.Prefs.DisabledStations[index] with {Id=next};
            Store.SavePreferences();
            return;
        }
        var stations=Store.Stations.ToList();
        int slot=stations.FindIndex(station=>station.Id==previous);
        if(slot<0)throw new HumanError(Loc.T("StationNotConfigured"));
        bool wasDefault=Store.LastStation==previous;
        stations[slot]=stations[slot] with {Id=next};
        Store.SaveConfig(stations:stations);
        if(wasDefault)Store.SetLastStation(next);
    }
}
