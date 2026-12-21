using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private const int ShelfGap=18, ShelfLabels=48;
    private int _offset,_shelfSlots=7,_shelfColumns=7,_stationCapacity=4;
    private string? _shelfKey;
    private List<Track> _djMixTracks=[];
    private string? _playedKey;
    private string? _stationKey;
    // A public playlist can have the same title as an old favorites mirror.
    // Localize only the reserved source or an account-verified radio copy.
    private string StationLabel(string id,string title) =>
        id=="favorites" || (string.Equals(title,Mix.FavoritesMirrorTitle,StringComparison.OrdinalIgnoreCase) &&
            FindMirroredMixerPlaylistId("favorites")==id) ? Loc.T("TidalFavorites") :
        id==SpotifyFavoritesId || (string.Equals(title,SpotifyFavoritesMirrorTitle,StringComparison.OrdinalIgnoreCase) &&
            FindMirroredSpotifyMixerId(SpotifyFavoritesId)==id) ? Loc.T("SpotifyFavorites") : title;
    private string PlaylistLabel(Mix mix) => mix.Kind switch
    {
        ListKind.Favorites => Loc.T("TidalFavorites"),
        ListKind.Personal when mix.Id=="favorites" => Loc.T("TidalFavorites"),
        ListKind.SpotifyFavorites => Loc.T("SpotifyFavorites"),
        ListKind.Radio when mix.Id=="DJ_MIXER" => RecommendationTitle,
        ListKind.Mixer => StationLabel(mix.Id,mix.Title),
        _ => mix.Title
    };
    private void RefreshFavoriteLabels()
    {
        // The ONDA library and companion profiles can finish restoring in any order.
        if(!_ready || _shutting || !GameIntegrationEnabled)return;
        string? tid=FindMirroredMixerPlaylistId("favorites") ?? (Store.Prefs.TidalMirrors.TryGetValue("favorites",out var tLegacy)?tLegacy:null);
        string? sid=FindMirroredSpotifyMixerId(SpotifyFavoritesId) ?? (Store.Prefs.SpotifyMirrors.TryGetValue(SpotifyFavoritesId,out var sLegacy)?sLegacy:null);
        if(tid==null && sid==null)return;
        ShowStations();
        if(_page==Page.Stations)StationsPage();
        if((tid!=null && (_link.Current?.StationId==tid || Store.LastStation==tid)) ||
           (sid!=null && (_link.Current?.StationId==sid || Store.LastStation==sid)))NowPlaying(true);
    }
    private string StationTitle(string id)
    {
        if(id=="DJ_MIXER")return Store.MainStation;
        if(_stationData.TryGetValue(id,out var m))return PlaylistLabel(m);
        if(id=="favorites")return Loc.T("TidalFavorites");
        if(id==SpotifyFavoritesId)return Loc.T("SpotifyFavorites");
        var n=Store.Stations.FindIndex(p=>p.Id==id);
        return n<0?Store.MainStation:Loc.T("StationPlaylistPrefix")+(n+1);
    }
    private void RefitHome()
    {
        ShowShelf();
        RefreshHomeMix();
    }
    private void LibraryClick(object sender,RoutedEventArgs e)=>OpenRecommendations();
    private void OpenRecommendations()=>Run(()=>OpenDynamicDjMixAsync(false));
    private void RefreshMixClick(object sender,RoutedEventArgs e)=>Run(()=>LoadDjMixAsync(true));
    private void SetHomeLinks()
    {
        OpenLibrary.Content=H(Text(Loc.T("ShowAll"),13,"Muted",600),Icon(Loc.Direction==FlowDirection.RightToLeft?"chevron-left":"chevron-right",15,"Muted").Spaced(4));
        _homeLibraryKey=null;
    }

    private const int StationRowHeight=50;
    private readonly List<TrackItem> _homeMixRows=[];
    private (List<Track> Mix,int Count,int Rows,int Columns,bool Wide,bool Loading,bool Failed,bool Linked,bool Ready,string Language)? _homeLibraryKey;

    private void RefreshHomeMix()
    {
        if(!_ready || _shutting || _page!=Page.Home || Body.ActualWidth<100 || _mini)return;
        double remaining=Body.ActualHeight-ShelfHeading.Height.Value-ShelfHeight.Height.Value
            -HomeGap.Height.Value-HeroBand.Height.Value-MixHeading.Height.Value;
        int rows=Math.Clamp((int)Math.Floor(remaining/RecommendationRow.RowHeight),0,36);
        double width=Body.ActualWidth-StationGap.Width.Value-StationColumn.Width.Value;
        int columns=width>=RecommendationRow.TwoColumnWidth?2:1;
        bool wide=width>=550;
        bool loading=_restoringProfile || _mixRequest!=null || (!_isolated && !_djMixFailed && _djMixTracks.Count==0 && CanRecommend);
        var key=(_djMixTracks,_djMixTracks.Count,rows,columns,wide,loading,_djMixFailed,CanFavorite,CanRecommend,Loc.Code);
        if(_homeLibraryKey==key)return;
        _homeLibraryKey=key;
        _homeMixRows.Clear();
        HomePlaylists.Content=null;
        if(rows==0 || !CanRecommend && !_restoringProfile)
        {
            HomeLibrary.Visibility=Visibility.Collapsed;
            return;
        }
        HomeLibrary.Visibility=Visibility.Visible;
        var icon=Icon(loading?"loader":"refresh-cw",16,"Muted");
        RefreshRecommendations.Content=wide?H(icon,Text(Loc.T("Refresh"),13,"Muted",600).Spaced(7)):icon;
        RefreshRecommendations.IsEnabled=!loading;
        OpenLibrary.Visibility=_djMixTracks.Count>0?Visibility.Visible:Visibility.Collapsed;
        if(_djMixTracks.Count==0)
        {
            var message=Paragraph(Loc.T(loading?"LoadingRecommendations":"RecommendationsUnavailable"),14);
            message.VerticalAlignment=VerticalAlignment.Top;
            HomePlaylists.Content=message.Spaced(0,6);
            return;
        }
        var grid=new Grid();
        int count=Math.Min(rows*columns,_djMixTracks.Count);
        for(int c=0;c<columns;c++)grid.ColumnDefinitions.Add(new ColumnDefinition());
        for(int i=0;i<count;i++)
        {
            if(i%columns==0)grid.RowDefinitions.Add(new RowDefinition{Height=new GridLength(RecommendationRow.RowHeight)});
            var song=_djMixTracks[i];
            var item=new TrackItem(song,i+1,song.Id==_current?.Id,IsSaved(song),CanFavorite);
            _homeMixRows.Add(item);
            int col=i%columns;
            new RecommendationRow {DataContext=item}.Spaced(col==0?0:14,0,col==columns-1?0:14).Put(grid,col,i/columns);
        }
        HomePlaylists.Content=grid;
    }

    internal void PlayRecommendation(Track song)
    {
        if(_page==Page.Home && _djMixTracks.Contains(song))StartFrom(song,_djMixTracks);
        else if(_page==Page.Playlist && _activeList is {Id:"DJ_MIXER",Kind:ListKind.Radio})FromList(song);
    }

    private void FitShelf(int count)
    {
        // Fit to the central viewport, even while the old fixed rows still
        // contribute their previous desired height during a window resize.
        double width=Body.ActualWidth,height=Body.ActualHeight;
        if(width<100||height<100)return;
        bool shortView=height<520;
        ShelfName.FontSize=shortView?22:26;
        ShelfHeading.Height=new GridLength(shortView?40:48);
        HomeGap.Height=new GridLength(height<460?10:shortView?14:height<680?22:34);
        double target=shortView?133:height<680?158:176;
        int fit=(int)Math.Ceiling((width+ShelfGap)/(target+ShelfGap));
        int max=Math.Max(1,(int)Math.Floor((width+ShelfGap)/(98+ShelfGap)));
        _shelfSlots=_shelfColumns=Math.Clamp(fit,1,max);
        double square=(width+ShelfGap)/_shelfColumns-ShelfGap;
        var empty=count==0;
        ShelfHeight.Height=new GridLength(empty?94:Math.Round(square)+ShelfLabels);
        bool hideShelf=empty && (_restoringProfile || CanRecommend);
        ShelfTop.Visibility=Shelf.Visibility=hideShelf?Visibility.Collapsed:Visibility.Visible;
        if(hideShelf)ShelfHeight.Height=ShelfHeading.Height=HomeGap.Height=new GridLength(0);
        var lower=empty?height:height-ShelfHeading.Height.Value-ShelfHeight.Height.Value-HomeGap.Height.Value;
        bool stations=GameIntegrationEnabled && width>=860 && lower>=StationHeading.Height.Value+StationRowHeight*2;
        Grid.SetColumnSpan(ShelfTop,empty?1:3);
        Grid.SetColumnSpan(Shelf,empty?1:3);
        Grid.SetRow(StationPane,empty?0:3);
        Grid.SetRowSpan(StationPane,empty?5:2);
        StationPane.Visibility=stations?Visibility.Visible:Visibility.Collapsed;
        StationColumn.Width=new GridLength(stations?Math.Round(Math.Clamp(width*.27,252,330)):0);
        StationGap.Width=new GridLength(stations?(width<1050?30:54):0);
        int capacity=Math.Clamp((int)((lower-StationHeading.Height.Value)/StationRowHeight),1,17);
        if(GameIntegrationEnabled && _stationCapacity!=capacity){_stationCapacity=capacity;ShowStations();}
        FitHeading();
    }

    private (bool Compact,string Language)? _clearStyle;
    private void FitHeading()
    {
        double width=Body.ActualWidth-StationGap.Width.Value-StationColumn.Width.Value;
        if(width<=0)return;
        // Keep the transfer controls accessible. Otherwise the right pane
        // already shows this song, and a new library has no current song yet.
        bool show=GameIntegrationEnabled && (_awaitingGame!=null || HeroClearQueue.Visibility==Visibility.Visible) ||
            NowPanel.Visibility!=Visibility.Visible && (_current!=null || GameIntegrationEnabled && _link.Connected);
        var height=Body.ActualHeight;
        Hero.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        HeroBand.Height=new GridLength(!show?0:height<486 && _current!=null?62:height<520?84:94);
        MixHeading.Height=new GridLength(!show?40:height<460?38:height<520?43:height<680?52:60);
        MixHeader.VerticalAlignment=show?VerticalAlignment.Center:VerticalAlignment.Top;
        MixHeader.Margin=new Thickness(0,!show?-4:height<460?4:8,0,0);
        if(!show)return;
        bool narrow=width<710;
        bool low=HeroBand.Height.Value<80;
        double art=low?56:narrow?70:HeroBand.Height.Value-6;
        HeroCover.Width=HeroCover.Height=art;
        Hero.ColumnDefinitions[1].MaxWidth=470;
        HeroArtist.Visibility=low?Visibility.Collapsed:Visibility.Visible;
        HeroData.Margin=new Thickness(narrow?12:17,0,narrow?10:20,0);
        HeroStatus.MaxWidth=narrow?124:220;
        HeroStation.Visibility=narrow || low?Visibility.Collapsed:Visibility.Visible;
        HeroCompactArtist.Visibility=low?Visibility.Visible:Visibility.Collapsed;
        HeroTitle.FontSize=low?18:narrow?20:23;
        HeroTitle.Margin=new Thickness(0,low?1:4,0,0);
        HeroAlbum.Margin=new Thickness(0,low?1:4,0,0);
        HeroArtist.FontSize=narrow?13:14;
        HeroPlay.Padding=new Thickness(narrow?12:18,0,narrow?12:18,0);
        if(!GameIntegrationEnabled)return;
        bool compact=width<845;
        if(_clearStyle==(compact,Loc.Code))return;
        _clearStyle=(compact,Loc.Code);
        HeroClearQueue.Width=compact?36:double.NaN;
        HeroClearQueue.Padding=new Thickness(compact?0:12,0,compact?0:12,0);
        HeroClearQueue.Content=compact?Icon("radio",16,"Text"):
            H(Icon("radio",15,"Text").Spaced(0,0,7),Text(Loc.T("BackToMix"),12.5,"Text",600));
    }
    private string? _stationsRenderKey;
    private bool _lastRenderedCanFavorite;
    private void ShowStations()
    {
        if(!_ready)return;
        RefreshSidebar();
        if(!GameIntegrationEnabled)
        {
            // A mode change can happen on another page, without a Home resize.
            StationPane.Visibility=HeroClearQueue.Visibility=Visibility.Collapsed;
            StationColumn.Width=StationGap.Width=new GridLength(0);
            if(StationRows.Children.Count!=0)StationRows.Children.Clear();
            if(StationRows.RowDefinitions.Count!=0)StationRows.RowDefinitions.Clear();
            _stationsRenderKey=_stationKey=null;
            _clearStyle=null;
            HeroClearQueue.Content=null;
            HeroClearQueue.ToolTip=null;
            return;
        }
        HeroClearQueue.ToolTip=Loc.F("ReturnToTheDjMixerDynamicMix",Store.MainStation);
        var ids=Store.Stations.Select(s=>s.Id).Prepend("DJ_MIXER").ToList();
        string active=_link.Current is {Tuned:true,StationId.Length:>0} st?st.StationId:Store.LastStation;
        _stationKey=active;
        bool tuned=_link.Current is {Tuned:true};
        var maxRows=_stationCapacity;
        if(ids.Count>maxRows && !ids.Take(maxRows).Contains(active) && ids.Contains(active))
        {ids.Remove(active);ids.Insert(maxRows-1,active);}
        int rows=Math.Min(maxRows,ids.Count);
        var sb=new System.Text.StringBuilder(256);
        sb.Append(Loc.Code).Append('|').Append(Store.IsPersonal).Append('|').Append(Store.MainStation)
          .Append('|').Append(active).Append('|').Append(tuned).Append('|').Append(maxRows).Append('|').Append(ids.Count);
        for(int i=0;i<rows;i++)
        {
            string key=ids[i];
            bool dj=key=="DJ_MIXER";
            Mix? mix=_stationData.GetValueOrDefault(key);
            string detail=dj?Loc.T("DynamicMix"):mix!=null ? Format.Count(DisplayTrackCount(mix)):Store.IsPersonal?"TIDAL":"ONDA";
            string title=StationTitle(key);
            sb.Append('\n').Append(key).Append('|').Append(title).Append('|').Append(detail);
            if(!dj && mix!=null)
            {
                sb.Append('|').Append(Format.CoverKey(mix.Cover));
                int shownCovers=0;
                var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var rawCover in (mix.Covers??[]).Concat(mix.Tracks.Take(24).Select(t=>t.Cover)))
                {
                    string ck=Format.CoverKey(rawCover);
                    if(ck.Length>0 && seen.Add(ck))
                    {
                        sb.Append(',').Append(ck);
                        if(++shownCovers>=4)break;
                    }
                }
            }
        }
        string renderKey=sb.ToString();
        if(_stationsRenderKey==renderKey && StationRows.Children.Count>0)return;
        _stationsRenderKey=renderKey;
        StationRows.Children.Clear();StationRows.RowDefinitions.Clear();
        for(int i=0;i<Math.Min(maxRows,ids.Count+1);i++)StationRows.RowDefinitions.Add(new RowDefinition{Height=new GridLength(StationRowHeight)});
        for(int i=0;i<rows;i++)
        {
            string key=ids[i];
            bool dj=key=="DJ_MIXER";bool selected=active==key;
            Mix? mix=_stationData.GetValueOrDefault(key);
            var row=GridOf("* 34").Put(StationRows,0,i);
            var interior=GridOf("46 * auto");
            if(dj)
            {
                var art=Card(Logo(23,"Text"),2,"Input").SizeTo(40,40);
                art.HorizontalAlignment=HorizontalAlignment.Left;art.VerticalAlignment=VerticalAlignment.Center;art.Put(interior);
            }
            else
            {
                var art=MixArt(mix,40);
                art.HorizontalAlignment=HorizontalAlignment.Left;art.VerticalAlignment=VerticalAlignment.Center;art.Put(interior);
            }
            var detail=dj?Loc.T("DynamicMix"):mix!=null ? Format.Count(DisplayTrackCount(mix)):Store.IsPersonal?"TIDAL":"ONDA";
            var title=StationTitle(key);
            var name=Text(title,14,"Text",600);
            var info=V(name,Text(detail,12.5,"Muted",450).Spaced(0,2));info.VerticalAlignment=VerticalAlignment.Center;
            info.Spaced(5,0,8).Put(interior,1);
            if(selected)
            {
                var badge=tuned?Icon("audio-lines",18,"Signal"):Icon("check",17,"Signal");
                badge.Tip(tuned?Loc.T("OnAir"):Loc.T("StartupStation")).Spaced(0,0,9).Put(interior,2);
            }
            var b=ButtonOf(interior,()=>OpenStation(key),Loc.T("OpenPrefix")+title);
            b.HorizontalContentAlignment=HorizontalAlignment.Stretch;b.Padding=new Thickness(0,0,2,0);
            b.MouseRightButtonUp+=(_,e)=>{e.Handled=true;StationMenu(AtCursor(b),key);};
            b.Put(row);
            var ellipsis=IconButton("ellipsis",Loc.T("OptionsFor")+title,null,19,30);
            ellipsis.Click+=(_,_)=>StationMenu(ellipsis,key);
            ellipsis.Put(row,1);
        }
        if(ids.Count<maxRows)
        {
            var b=ButtonOf(H(Icon("plus",18,"Muted"),Text(Loc.T("AddStation"),13,"Muted",550).Spaced(10)),AddStationDialog);
            b.Padding=new Thickness(11,10,9,10);b.HorizontalContentAlignment=HorizontalAlignment.Left;
            b.VerticalAlignment=VerticalAlignment.Center;b.Put(StationRows,0,rows);
        }
    }
    private static FrameworkElement MixArt(Mix? mix,double size)
    {
        string explicitCover=Format.CoverKey(mix?.Cover);
        string[] ids=(mix?.Covers??[]).Concat(mix?.Tracks.Take(24).Select(t=>t.Cover)??[])
            .Where(s=>Format.CoverKey(s)!="").Select(Format.CoverKey).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
        // Preserve a dedicated custom cover (e.g. uploaded playlist artwork) when it isn't just derived from track covers.
        if(explicitCover.Length>0 && (mix?.Covers==null || mix.Covers.Length==0) && !ids.Contains(explicitCover,StringComparer.OrdinalIgnoreCase))
            return new AlbumArt(explicitCover,size,2,size>202);
        if(ids.Length!=4)
        {
            string single=explicitCover.Length>0 ? explicitCover : ids.FirstOrDefault()??"";
            return new AlbumArt(single,size,2,size>202);
        }
        var g=GridOf("* *","* *").SizeTo(size,size);
        g.Clip=new RectangleGeometry(new Rect(0,0,size,size),2,2);
        for(int i=0;i<4;i++) new AlbumArt(ids[i],0,0).Put(g,i%2,i/2);
        return g;
    }
    private void OpenStation(string key)
    {
        if(!GameIntegrationEnabled)return;
        if(key=="DJ_MIXER")
        {
            OpenRecommendations();
            return;
        }
        // Edits go to the actual TIDAL source. The radio copy is an output,
        // never the user's editing surface.
        var mix=LinkedPlaylist(key)??RadioEntry(key);
        OpenList(mix,true);
    }

    private const int MaxDjShownHistory = 300;
    private const int MaxDjUsedPlaylists = 48;
    private readonly List<Track> _djShownHistory = [];
    private readonly List<string> _djUsedPlaylists = [];
    private int _djMoodDeckSeed = System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue);

    private string[] DjMoodQueries()
    {
        var configured=Store.Config["mood_queries"] as System.Text.Json.Nodes.JsonArray;
        return DjProgramme.ShuffledBlock(configured?.Select(x=>x?.ToString()??"")??[],Store.Prefs.DjRotation,_djMoodDeckSeed);
    }

    private long[] DjSeedTrackIds()
    {
        if(Store.Config["seed_track_ids"] is System.Text.Json.Nodes.JsonArray arr)
        {
            var custom=arr.Select(i=>long.TryParse(i?.ToString(),out var n)?n:0).Where(n=>n>0).Distinct().ToArray();
            if(custom.Length>0)return custom;
        }
        return [88105789,503917379,269902758,121210884,134858527,93686137,107852147,45144513,102111393];
    }

    private CancellationTokenSource? _mixRequest;
    private Task _mixTask=Task.CompletedTask;
    private bool _djMixFailed;
    private bool CanRecommend=>_api.CanSearchCatalog && !Store.InvalidConfig && (!Store.RequiresProfile || _api.SignedIn);
    private int ChangeProfile(bool clearTidalCache=false)
    {
        EndSidebarDrag();
        // Stop the previous library immediately. A Google logout must not
        // unlink the saved provider account or leave its sync worker running.
        if(_spotifyConnecting || _tidalConnecting)EndDialog();
        if(_spotifySession!=null || _spotifyClient!=null || _spotifySessionActive)
        {
            ++_spotifyRevision;
            ShutdownSpotify(flushCache:false);
            ResetSpotifySessionState();
        }
        if(_tidal!=null || clearTidalCache)ResetTidalSessionState(clearDiskCache:clearTidalCache);
        _stationChecks.Clear();
        _stationRepairs.Clear();
        _publicRevisions.Clear();
        _lastMirroredHash.Clear();
        _lastSpotifyMirroredHash.Clear();
        _restoringProfile=false;
        _mixRequest?.Cancel();
        _mixRequest=null;
        _djMixFailed=false;
        _djMixTracks=[];
        _djShownHistory.Clear();
        _djUsedPlaylists.Clear();
        _djMoodDeckSeed=System.Security.Cryptography.RandomNumberGenerator.GetInt32(1,int.MaxValue);
        _homeLibraryKey=null;
        _stationsRenderKey=null;
        _prewarmFailCooldownUntil.Clear();
        _preResolveCooldownUntil.Clear();
        _confirmedUnavailable.Clear();
        _availabilityRevision++;
        int revision=++_profileRevision;
        ClearRecentShuffleHistory();
        return revision;
    }

    private string RecommendationTitle=>GameIntegrationEnabled?Store.MainStation:Loc.T("RecommendedTracks");
    private Mix CurrentDjMix()=>new("DJ_MIXER",RecommendationTitle,_djMixTracks.FirstOrDefault()?.Cover??"",
        _djMixTracks.Count,[.._djMixTracks],ListKind.Radio,Loc.T("DynamicMixMoodsAndRecommendations"));

    private Task OpenDynamicDjMixAsync(bool forceRefresh)
    {
        if(!CanRecommend){Account();return Task.CompletedTask;}
        var task=LoadDjMixAsync(forceRefresh);
        if(!forceRefresh || _page!=Page.Playlist || _activeList is not { Id:"DJ_MIXER",Kind:ListKind.Radio })
            OpenList(CurrentDjMix(),false);
        else if(_mixRequest!=null)DrawList(_activeList);
        return task;
    }

    // One selection per profile, shared by Home and the full ONDA Radio view.
    // Leaving either page never cancels the other view's request.
    private Task LoadDjMixAsync(bool forceRefresh)
    {
        if(_mixRequest!=null)return _mixTask;
        if(!CanRecommend || _shutting || _isolated && !_api.InjectedTransport ||
            !forceRefresh && _djMixTracks.Count>0)return Task.CompletedTask;
        _mixRequest=CancellationTokenSource.CreateLinkedTokenSource(Life);
        _djMixFailed=false;
        RefreshHomeMix();
        return _mixTask=GenerateDjMixAsync(_api,_mixRequest);
    }

    private async Task GenerateDjMixAsync(MixerApi api,CancellationTokenSource request)
    {
        // A slow optional mood must not keep an otherwise usable batch waiting
        // for multiple sequential HTTP timeouts. Keep successful responses.
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        var token=budget.Token;
        try
        {
            var moods=DjMoodQueries();
            int turn=Store.Prefs.DjRotation;
            var recentPlaylists=_djUsedPlaylists.ToArray();
            var pickedPlaylists=new List<string>(4);
            var pool=await DjProgramme.FetchAsync(api,moods,DjSeedTrackIds(),turn,token,recentPlaylists,pickedPlaylists);
            request.Token.ThrowIfCancellationRequested();
            if(_mixRequest!=request || !ReferenceEquals(_api,api))return;
            ObserveCatalogTracks(pool.SelectMany(batch=>batch));
            foreach(var batch in pool)batch.RemoveAll(t=>!IsTrackAvailable(t));
            var recent=Store.History.Take(100).ToArray();
            var previous=_djMixTracks.Concat(_djShownHistory).DistinctBy(t=>t.Id).Take(MaxDjShownHistory).ToArray();
            var chosen=await Task.Run(()=>DjProgramme.Sequence(pool,recent,previous),request.Token);
            if(_mixRequest!=request || !ReferenceEquals(_api,api) || _shutting)return;
            // Keep the new programme in the normal local preferences. A second
            // launch advances even when the previous session played no songs.
            Store.Prefs.DjRotation=turn is <0 or >=1_000_000?0:turn+1;
            if(!_isolated)SaveSoon();
            if(chosen.Count==0){_djMixFailed=true;return;}
            foreach(var pid in pickedPlaylists)
            {
                _djUsedPlaylists.RemoveAll(x=>string.Equals(x,pid,StringComparison.OrdinalIgnoreCase));
                _djUsedPlaylists.Add(pid);
                while(_djUsedPlaylists.Count>MaxDjUsedPlaylists)_djUsedPlaylists.RemoveAt(0);
            }
            var shownIds=chosen.Select(t=>t.Id).ToHashSet();
            _djShownHistory.RemoveAll(t=>shownIds.Contains(t.Id));
            _djShownHistory.InsertRange(0,chosen);
            if(_djShownHistory.Count>MaxDjShownHistory)
                _djShownHistory.RemoveRange(MaxDjShownHistory,_djShownHistory.Count-MaxDjShownHistory);
            _djMixTracks=chosen;
            foreach(var t in chosen)Store.Tracks[t.Id]=t;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(_mixRequest==request)_djMixFailed=true;
            System.Diagnostics.Debug.WriteLine("ONDA Radio: "+ex.GetType().Name);
        }
        finally
        {
            request.Dispose();
            if(_mixRequest==request)
            {
                _mixRequest=null;
                if(!_shutting && ReferenceEquals(api,_api))
                {
                    RefreshHomeMix();
                    if(_page==Page.Playlist && _activeList is {Id:"DJ_MIXER",Kind:ListKind.Radio})
                    {
                        _activeList=CurrentDjMix();
                        DrawList(_activeList);
                    }
                    if(_djMixFailed && _djMixTracks.Count!=0)Notify(Loc.T("RefreshRecommendationsFailed"));
                }
            }
        }
    }
    private List<Track> ShelfSource(bool fit=false)
    {
        var source=Store.History.Where(IsTrackAvailable).ToList();
        if(fit)FitShelf(source.Count);
        return source.Where(x=>x.Id!=_current?.Id || source.Count<_shelfSlots+1).ToList();
    }
    private void ShowShelf()
    {
        if(!_ready||_page!=Page.Home||_shutting)return;
        var source=ShelfSource(fit:true);
        string heading=source.Count==0?Loc.T(_current==null?"ChooseYourFirstTrack":"SearchTracksArtistsOrPlaylists"):
            Loc.T("RecentlyPlayed");
        int max=Math.Max(0,source.Count-_shelfSlots);
        _offset=Math.Clamp(_offset,0,max);
        string shelfSig=$"{heading}|{_offset}|{_shelfSlots}|{_shelfColumns}|{source.Count}|" +
            string.Join(";",source.Skip(_offset).Take(_shelfSlots).Select(t=>$"{t.Id}:{t.Cover}:{t.Title}:{t.Artist}"));
        if(_shelfKey==shelfSig && Shelf.Children.Count>0)return;
        _shelfKey=shelfSig;
        Shelf.Children.Clear();Shelf.ColumnDefinitions.Clear();Shelf.RowDefinitions.Clear();ShelfNav.Children.Clear();
        ShelfName.Text=heading;
        if(source.Count>0)
        {
            var all=ButtonOf(Text(Loc.T("ShowAll"),13,"Muted",600),()=>Navigate(Page.History));
            all.Spaced(0,0,10).Put(ShelfNav);
            if(max>0)
            {
                bool rtl=Loc.Direction==FlowDirection.RightToLeft;
                var prev=IconButton(rtl?"chevron-right":"chevron-left",Loc.T("PreviousTracks"),()=>{_offset-=_shelfSlots;ShowShelf();},17,30);
                var next=IconButton(rtl?"chevron-left":"chevron-right",Loc.T("MoreTracks"),()=>{_offset+=_shelfSlots;ShowShelf();},17,30);
                prev.IsEnabled=_offset>0;next.IsEnabled=_offset<max;prev.Put(ShelfNav);next.Spaced(2).Put(ShelfNav);
            }
        }
        else
        {
            var search=ActionButton(Loc.T("Search"),()=>SearchBox.Focus(),"search","Text");
            search.HorizontalAlignment=HorizontalAlignment.Left;
            search.MinWidth=116;
            var help=Paragraph(Loc.T("EmptyHomeMessage"),14);
            help.MaxHeight=45;
            V(help,search.Spaced(0,14)).Put(Shelf);
            return;
        }
        for(int i=0;i<_shelfColumns;i++)
        {
            if(i>0)Shelf.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(ShelfGap)});
            Shelf.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        }
        for(int i=0;i<_shelfSlots/_shelfColumns;i++)
        {
            if(i>0)Shelf.RowDefinitions.Add(new RowDefinition{Height=new GridLength(ShelfGap)});
            Shelf.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
        }
        for(int i=0;i<_shelfSlots && i+_offset<source.Count;i++)
        {
            var t=source[i+_offset];
            var g=GridOf("*","* 28 20");
            var cover=new AlbumArt(t.Cover,0,2);cover.Put(g);
            var play=Card(PlayIcon(false,13,"Base"),20,"Text").SizeTo(36,36);
            play.HorizontalAlignment=HorizontalAlignment.Right;play.VerticalAlignment=VerticalAlignment.Bottom;
            play.Margin=new Thickness(0,0,10,10);play.Opacity=0;play.Put(g);
            var overflow=IconButton("ellipsis",Loc.T("TrackOptions"),null,16,27);
            overflow.Background=BrushFor("#D21A1B1E");overflow.HorizontalAlignment=HorizontalAlignment.Right;
            overflow.VerticalAlignment=VerticalAlignment.Top;overflow.Opacity=0;overflow.Spaced(0,7,7).Put(g);
            overflow.Click+=(_,e)=>{e.Handled=true;TrackMenu(overflow,t);};
            var title=Text(t.Title,14,"Text",620);title.Spaced(0,6).Put(g,0,1);
            var artist=Text(t.Artist,13,"Muted",470);artist.Put(g,0,2);
            var b=ButtonOf(g,()=>StartFrom(t,source),t.Title+" · "+t.Artist,"Plain");
            b.VerticalContentAlignment=VerticalAlignment.Stretch;b.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            void Cues()=>play.Opacity=overflow.Opacity=b.IsMouseOver || b.IsKeyboardFocusWithin && GetKeyboardCues(b)?1:0;
            b.MouseEnter+=(_,_)=>Cues();
            b.MouseLeave+=(_,_)=>Cues();
            b.IsKeyboardFocusWithinChanged+=(_,_)=>Cues();
            b.PreviewMouseRightButtonUp+=(_,e)=>{e.Handled=true;TrackMenu(AtCursor(b),t);};
            b.Put(Shelf,i%_shelfColumns*2,i/_shelfColumns*2);
        }
    }

    private void NowPlaying(bool force=false)
    {
        if(!_ready||_shutting)return;
        UpdateMediaKeys();
        UpdateDiscordPresence();
        RenderNowPlaying(force,_player.Open?_player.Quality:null,_player.IsPlaying);
    }

    // A paused decoder still owns the source. A closed decoder has no source,
    // even if the selected track advertises a quality in the catalog.
    private void RenderNowPlaying(bool force,string? desktopQuality,bool desktopPlaying)
    {
        var live=GameIntegrationEnabled?_link.Current:null;
        bool transferring=GameIntegrationEnabled && _awaitingGame!=null;
        bool liveLoading=live is {Tuned:true,Id:0};
        var song=liveLoading ? null : _current;
        var online=live is {Tuned:true,Id:>0} && live.Id==song?.Id && (!live.RequiresAuth || live.Authorized && _api.SignedIn);
        var desktopOpen=live==null && _loadingAudio==null && _resolvingSpotifyAudio==null && desktopQuality!=null && song!=null;
        bool pausedAtBookmark=HasResumePoint && _loadingAudio==null && _resolvingSpotifyAudio==null;
        var waiting=_loadingAudio!=null || _resolvingSpotifyAudio!=null || live is {Buffering:true};
        var listening=online?!live!.Paused:desktopOpen && desktopPlaying;
        UpdateAudioControls();
        bool declined=_audioNote is {Game:false} note && note.Id==song?.Id;
        var outputQuality=online && !waiting?Format.AudioQuality(live!.Codec.Length>0?live.Codec:live.Quality,live.SampleRate,live.BitDepth,live.Bandwidth):
            desktopOpen?desktopQuality!:"";
        var status=transferring?Loc.T("WaitingForGame"):waiting?Loc.T("LoadingState"):online ? live!.Paused?Loc.T("Paused"):Loc.T("OnAirState"):desktopOpen? desktopPlaying?Loc.T("PlayingState"):Loc.T("Paused"):
            pausedAtBookmark?Loc.T("Paused"):live!=null?(live.RequiresAuth && !live.Authorized?Loc.T("SignInRequired"):Loc.T("RadioConnected")):
            song==null?"ONDA":declined?Loc.T("PlaybackFailed"):
            Store.History.Any(t=>t.Id==song.Id)?Loc.T("LastPlayed"):GameIntegrationEnabled?Loc.T("FromTheRadioState"):Loc.T("Ready").ToUpper(Loc.Culture);
        if(_audioSummary!=null && _audioSummary.Text!=AudioSummary)_audioSummary.Text=AudioSummary;
        var station=live?.Station is {Length:>0} current ? StationLabel(live.StationId,current) :
            TidalLinked && SpotifyLinked ? "TIDAL · Spotify · ONDA" :
            TidalLinked ? "TIDAL · ONDA" :
            SpotifyLinked ? "Spotify · ONDA" :
            _api.SignedIn ? "ONDA" :
            GameIntegrationEnabled && Store.History.Any(t=>t.Id==song?.Id)?StationTitle(Store.LastStation):"";
        var infoKey=$"{GameIntegrationEnabled}|{song?.Id}|{song?.Title}|{song?.Artist}|{song?.Cover}|{song?.Album}|{song?.AlbumId}|{song?.Seconds}|{status}|{station}|{live?.Quality}|{live?.SampleRate}|{live?.BitDepth}|{outputQuality}|{listening}|{live?.ManualQueue}|{_api.Personal}|{_api.SignedIn}|{TidalLinked}|{SpotifyLinked}|{_resolvingSpotifyAudio!=null}";
        if(force||_playedKey!=infoKey)
        {
            _playedKey=infoKey;
            HighlightPlaying();
            HeroStatus.Text=status;HeroStatusIcon.Content=Icon(listening?"audio-lines":waiting?"loader":GameIntegrationEnabled?"radio":"headphones",17,listening?"Signal":"Muted");
            HeroStation.Text=station.Length>0?" /   "+station:"";
            MetadataLinks.Title(HeroTitle,song,liveLoading && station.Length>0?station:GameIntegrationEnabled?Store.MainStation:"ONDA",ShowCurrentTrack);
            MetadataLinks.Artists(HeroArtist,song,liveLoading?Loc.T("LoadingTrack"):Store.IsPersonal?Loc.T("PersonalTidal"):"ONDA",ShowArtist);
            MetadataLinks.Artists(HeroCompactArtist,song,"",ShowArtist);
            string info=song==null?Loc.T(liveLoading?"TuningInGameRadio":GameIntegrationEnabled?"ChooseATrackOrStation":"FindATrack"):
                string.Join("  ·  ",new[]{outputQuality,song.Seconds>0?song.Length:""}.Where(s=>!string.IsNullOrEmpty(s)));
            MetadataLinks.Album(HeroAlbum,song,info,ShowTrackAlbum);
            HeroCover.Cover=song?.Cover??"";
            FooterCover.Cover=song?.Cover??"";
            if(_mini)MiniCover.Cover=song?.Cover??"";
            string fallback=liveLoading && station.Length>0?station:"ONDA";
            string? hint=live is {Tuned:false}?Loc.T("TuneStationHint"):(_loadingAudio!=null || _resolvingSpotifyAudio!=null)?Loc.T("StartingStream"):
                liveLoading?Loc.T("LoadingTrack"):null;
            MetadataLinks.Title(FooterTitle,song,fallback,ShowCurrentTrack);
            MetadataLinks.Title(MiniTitle,song,fallback,ShowCurrentTrack);
            MetadataLinks.Artists(FooterDetail,hint==null?song:null,hint??Loc.T("NothingPlaying"),ShowArtist);
            MetadataLinks.Artists(MiniDetail,hint==null?song:null,hint??Loc.T("NothingPlaying"),ShowArtist);
            FooterQuality.Text=outputQuality;
            FooterQuality.ToolTip=outputQuality;
            FooterQuality.Visibility=outputQuality.Length>0?Visibility.Visible:Visibility.Collapsed;
            string action=transferring?Loc.T("CancelTransfer"):waiting && (_loadingAudio!=null || _resolvingSpotifyAudio!=null)?Loc.T("Cancel"):listening?Loc.T("Pause"):desktopOpen||online||pausedAtBookmark?Loc.T("Resume"):live!=null?Loc.T("PlayInGame"):
                song==null?Loc.T("FindATrack"):PlayCaption;
            bool cancel=_loadingAudio!=null || _resolvingSpotifyAudio!=null || transferring;
            HeroPlay.Content=H((cancel?Icon("x",16,"Base"):PlayIcon(listening,14,"Base")).Spaced(1,0,10),Text(action,13.3,"Base",700));
            HeroPlay.ToolTip=action;
            AutomationProperties.SetName(HeroPlay,action);
            _playButton.Content=cancel?Icon("x",19,"Base"):PlayIcon(listening,17,"Base");
            AutomationProperties.SetName(_playButton,action);
            _playButton.ToolTip=action+Loc.T("SpaceShortcut");
            _repeatButton.Tip(Loc.T("RepeatTrack"));
            if(_mini)RefreshMini(action,listening,cancel);
            bool canFav=CanFavorite;
            if(canFav!=_lastRenderedCanFavorite){_lastRenderedCanFavorite=canFav;UpdateFavoriteIcon();}
            else UpdateCurrentFavoriteIcon();
            HeroClearQueue.Visibility=live is {Tuned:true,StationId:"DJ_MIXER",ManualQueue:true}?Visibility.Visible:Visibility.Collapsed;
            FitHeading();
            RefreshSidebar();
            AddTrackButton.IsEnabled=HeroHeart.IsEnabled=FooterHeart.IsEnabled=HeroMore.IsEnabled=song!=null;
            Progress.IsHitTestVisible=CanScrubDesktop;
            Progress.Focusable=Progress.IsHitTestVisible;
            Progress.Cursor=Progress.IsHitTestVisible?Cursors.Hand:Cursors.Arrow;
        }
        RenderGameStatus();
        TickClock();
    }
}

