using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    // Older ONDA lists may have no source at all. A similar title (even
    // with an identical cover) is useful only for ordering the picker.
    private bool CanLinkStation(string id)=>!_shutting && OnWheel(id) && OwnRadioList(id) &&
        !IsRadioCopy(id) && !_playlistWrites.Contains((_api,id)) && AccountKey(_api).Length>0;

    private bool AvailableStationSource(Mix source)=>OwnedPlaylist(source)!=null && RadioIdFor(source)==null &&
        (source.Kind switch
        {
            ListKind.Personal=>_tidal is {SignedIn:true,UsesV2:false} tidal && AccountKey(tidal).Length>0 &&
                Guid.TryParseExact(source.Id,"D",out _) && !_playlistWrites.Contains((tidal,source.Id)),
            ListKind.SpotifyPlaylist=>SpotifyLinked && SpotifyAccountKey().Length>0 &&
                IsValidSpotifyBase62Id(source.Id) && !_spotifyPlaylistWrites.Contains(source.Id),
            _=>false
        });

    private void StationSourceAction(List<(string,string,Action)> items,string id)
    {
        if(!GameIntegrationEnabled)return;
        if(AppleMusicSourceOf(id) is {} amSrc)
        {
            items.Add(("refresh-cw",Loc.T("SyncFromAppleMusic"),()=>Run(()=>PollLinkedAppleMusicStationAsync(id,amSrc,Life,force:true))));
            items.Add(("external-link",Loc.T("OpenInAppleMusic"),()=>Safe(()=>OpenValidatedAppleMusicUrl(amSrc.Url))));
            return;
        }
        if(LinkedPlaylist(id) is {} linked && RadioIdFor(linked)==id)
        {
            bool spotify=linked.Kind is ListKind.SpotifyFavorites or ListKind.SpotifyPlaylist;
            items.Add(("refresh-cw",Loc.T(spotify?"SyncFromSpotify":"SyncFromTidal"),()=>
            {
                if(!OnWheel(id) || LinkedPlaylist(id) is not {} current || !SamePlaylist(current,linked) || RadioIdFor(current)!=id)return;
                if(spotify)MirrorSpotifyListToRadio(current,true);
                else MirrorTidalListToRadio(current,true);
            }));
        }
        else if(CanLinkStation(id) && AccountPlaylists().Any(AvailableStationSource))
            items.Add(("link-2",Loc.T("LinkStationPlaylist"),()=>ChooseStationSource(id)));
    }

    private void ChooseStationSource(string id)
    {
        if(!CanLinkStation(id))return;
        var title=_library.FirstOrDefault(m=>m.Id==id)?.Title??StationTitle(id);
        var choices=V();
        foreach(var mix in AccountPlaylists().Where(AvailableStationSource).DistinctBy(m=>(m.Kind,m.Id))
            .OrderByDescending(m=>string.Equals(m.Title,title,StringComparison.OrdinalIgnoreCase)))
        {
            string provider=mix.Kind==ListKind.SpotifyPlaylist?"Spotify":"TIDAL";
            string detail=provider+"  ·  "+Format.Count(DisplayTrackCount(mix));
            var row=GridOf("50 * 24");
            CollectionArt(mix,38).Put(row).HorizontalAlignment=HorizontalAlignment.Left;
            V(Text(PlaylistLabel(mix),13.5,"Text",600),Text(detail,12,"Muted").Spaced(0,2))
                .Put(row,1).VerticalAlignment=VerticalAlignment.Center;
            Icon("chevron-right",16,"Muted").Put(row,2);
            var button=ButtonOf(row,()=>{EndDialog();ReviewStationLink(id,mix);},PlaylistLabel(mix)+"\n"+detail);
            button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            button.Padding=new Thickness(7,0,5,0);
            button.Height=52;
            button.Put(choices);
        }
        if(choices.Children.Count==0){Notify(Loc.T("ChoosePlaylist"));return;}
        var scroll=Scroll(choices);
        scroll.MaxHeight=6*52;
        Modal(Loc.T("LinkStationPlaylist"),V(Text(title,15,"Text",600),scroll.Spaced(0,14)));
    }

    private sealed record LinkSnapshot(Mix Source,StationImport Report,SpotifyPlaylistInfo? Info=null,List<SpotifyTrackInfo>? Raw=null)
    {
        public List<Track> Songs=>Report.Songs;
    }

    private async Task<LinkSnapshot> ReadLinkSource(Mix source,CancellationToken ct,TextBlock progress)
    {
        if(source.Kind==ListKind.Personal)
        {
            var (full,report)=await ReadTidalStationImport(source,ct,progress);
            return new(full,report);
        }
        if(_spotifyClient is not {} client)throw new HumanError(Loc.T("LinkSpotifyAccountFirst"));
        var api=_api;
        var (info,raw)=await client.GetPlaylistTracksAsync(source.Id,ct);
        if(info.Id!=source.Id || !ReferenceEquals(client,_spotifyClient) || !ReferenceEquals(api,_api))
            throw new HumanError(Loc.T("LinkStationChanged"));
        var (matched,errors)=await _spotifyMatcher.ResolveBatchToTidalDetailedAsync(raw,api,null,ct);
        if(errors>0)throw new HumanError(Loc.T("SpotifyCatalogTransientError"));
        return new(source with {Title=info.Name},StationImport.FromSpotify(raw,matched),info,raw);
    }

    private void ReviewStationLink(string id,Mix source)
    {
        if(!GameIntegrationEnabled)return;
        var token=GameIntegrationToken;
        var rev=(_profileRevision,_tidalRevision,_spotifyRevision);
        var account=(AccountKey(_api),AccountKey(_tidal),SpotifyAccountKey());
        bool Current()=>!token.IsCancellationRequested && rev==(_profileRevision,_tidalRevision,_spotifyRevision) &&
            account==(AccountKey(_api),AccountKey(_tidal),SpotifyAccountKey()) &&
            CanLinkStation(id) && AvailableStationSource(source);
        if(!Current()){Notify(Loc.T("LinkStationChanged"));return;}
        var progress=Paragraph(Loc.T("ReadingPlaylist"),14,"Muted");
        StationOperation(Loc.T("LinkStationPlaylist"),PlaylistLabel(source),progress,async(ct,valid)=>
        {
            var preview=await ReadLinkSource(source,ct,progress);
            if(!valid() || !Current())return;
            if(preview.Songs.Count==0)
            {
                if(!preview.Report.HasSkipped)throw new HumanError(Loc.T("EmptyPlaylist"));
                ShowImportResult(PlaylistLabel(preview.Source),preview.Report,"");
                return;
            }
            if(preview.Songs.Count>10000)throw new HumanError(Loc.T("StationTooLarge"));
            var station=await _api.MixerList(id,ct);
            if(!valid() || !Current())return;
            if(station.Tracks.Count!=station.Total)throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            var old=station.Tracks.Select(t=>t.Id).ToHashSet();
            var next=preview.Songs.Select(t=>t.Id).ToHashSet();
            string service=preview.Info==null?"TIDAL":"Spotify";
            string text=Loc.F("LinkStationPreview",station.Title,preview.Source.Title,service)+"\n\n"+
                Format.Count(station.Total)+"  →  "+Format.Count(preview.Songs.Count)+"\n"+
                Loc.F("LinkStationChanges",next.Except(old).Count(),old.Except(next).Count());
            Confirm(Loc.T("LinkStationPlaylist"),text,Loc.T("Sync"),()=>
            {
                if(token.IsCancellationRequested || !GameIntegrationEnabled)return;
                if(!Current()){Notify(Loc.T("LinkStationChanged"));return;}
                CommitStationLink(station,preview,Current);
            });
        });
    }

    private void CommitStationLink(Mix before,LinkSnapshot preview,Func<bool> current)
    {
        if(!GameIntegrationEnabled)return;
        var token=GameIntegrationToken;
        var progress=Paragraph(Loc.T("ReadingPlaylist"),14,"Muted");
        StationOperation(Loc.T("LinkStationPlaylist"),before.Title,progress,async(ct,valid)=>
        {
            var source=preview.Source;
            string id=before.Id;
            var api=_api;
            var fresh=await ReadLinkSource(source,ct,progress);
            if(!valid())return;
            if(!current() || fresh.Source.Title!=source.Title ||
               !fresh.Songs.Select(t=>t.Id).SequenceEqual(preview.Songs.Select(t=>t.Id)))
                throw new HumanError(Loc.T("LinkStationChanged"));
            await _mirrorWriter.WaitAsync(ct);
            try
            {
                if(!valid() || !current())return;
                var existing=await api.MixerList(id,ct);
                if(!valid())return;
                if(!current() || existing.Title!=before.Title || existing.Total!=before.Total ||
                   !existing.Tracks.Select(t=>t.Id).SequenceEqual(before.Tracks.Select(t=>t.Id)))
                    throw new HumanError(Loc.T("LinkStationChanged"));

                // Persist the confirmed link before the first batch. On a
                // storage failure nothing in the old station has been changed.
                bool spotify=fresh.Info!=null;
                try
                {
                    if(spotify)BindSpotifySource(id,source.Id,false,customTitle:true);
                    else BindSource(id,fresh.Source,customTitle:true);
                }
                catch
                {
                    var p=Store.Prefs;
                    p.SpotifySources.Remove(id);
                    p.StationSources.Remove(id);
                    if(p.TidalMirrors.GetValueOrDefault(source.Id)==id)p.TidalMirrors.Remove(source.Id);
                    if(p.SpotifyMirrors.GetValueOrDefault(source.Id)==id)p.SpotifyMirrors.Remove(source.Id);
                    throw;
                }
                if(fresh.Info is {} info && fresh.Raw is {} raw)
                {
                    ApplyHydratedSpotifyPlaylist(info,raw,false,triggerMirrorSync:false);
                    UpdateSpotifyDealerWatchedPlaylists();
                    SaveSpotifyCacheSoon();
                }
                else ApplyHydratedTidalPlaylist(fresh.Source,true,syncRadio:false);
                progress.Text=Loc.F("SyncingItem",Format.Count(fresh.Songs.Count));
                try
                {
                    var saved=await UpdateStationTracks(api,existing,fresh.Songs,ct,(sent,total)=>
                    {
                        if(total>MixerApi.MaxPlaylistWriteBatch)
                            Dispatcher.InvokeAsync(()=>{if(valid())progress.Text=Loc.F("SyncedOfTracks",sent,total);});
                    });
                    if(!valid() || RadioIdFor(source)!=id || !OnWheel(id))return;
                    var hashes=spotify?_lastSpotifyMirroredHash:_lastMirroredHash;
                    hashes[source.Id]=MirrorFingerprint(fresh.Source.Title,fresh.Songs);
                    _stationChecks[id]=DateTimeOffset.UtcNow;
                    PresentStation(saved);
                    ShowImportResult(PlaylistLabel(saved),fresh.Report,Loc.F("SyncedWithTheRadio",PlaylistLabel(saved),Format.Count(saved.Total)));
                }
                catch
                {
                    if(!token.IsCancellationRequested && !_shutting && RadioIdFor(source)==id)
                    {
                        if(spotify)ScheduleSpotifyMirrorRetry(source.Id,resetAttempts:true);
                        else QueueMirrorCheck(source.Id);
                        // A multi-page write might have stopped after the
                        // first batch. Show only a confirmed server response.
                        try
                        {
                            var actual=await api.MixerList(id,token);
                            if(!token.IsCancellationRequested && !_shutting && ReferenceEquals(api,_api) && RadioIdFor(source)==id && OnWheel(id))
                                PresentStation(actual);
                        }
                        catch(Exception){/* Scheduled reconciliation will read again. */}
                    }
                    throw;
                }
            }
            finally{_mirrorWriter.Release();}
        });
    }

    private static async Task<Mix> UpdateStationTracks(MixerApi api,Mix existing,List<Track> songs,CancellationToken ct,
        Action<int,int>? onProgress=null)
    {
        ct.ThrowIfCancellationRequested();
        var ids=songs.Select(t=>t.Id).ToHashSet();
        if(existing.Tracks.Select(t=>t.Id).SequenceEqual(songs.Select(t=>t.Id)))return existing;
        // A one-track correction should not rewrite a long playlist in batches.
        if(existing.Total==songs.Count+1 && existing.Tracks.FirstOrDefault(t=>!ids.Contains(t.Id)) is {} removed &&
           existing.Tracks.Where(t=>t.Id!=removed.Id).Select(t=>t.Id).SequenceEqual(songs.Select(t=>t.Id)))
        {
            var saved=await api.Change(existing.Id,null,removed,true,ct);
            if(saved.Id==existing.Id && saved.Total==songs.Count && saved.Tracks.Select(t=>t.Id).SequenceEqual(songs.Select(t=>t.Id)))return saved;
            throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        }
        return await api.SaveStationCopy(existing.Id,existing.Title,songs,ct,onProgress);
    }
}
