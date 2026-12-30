using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    // Keep complete catalog pages across tabs and Back, but
    // recalculate visible rows with the current library and availability rules.
    private sealed class SearchCatalog(string term,MixerApi api,int profile,int tidal)
    {
        private readonly string? _user=api.User?.Id;
        public string Term=>term;
        public MixerApi Api=>api;
        public SearchPage<Track>? Tracks;
        public SearchPage<SearchArtist>? Artists;
        public SearchPage<Mix>? Albums,Playlists;
        public int[] TrackBatchEnds=[],AlbumBatchEnds=[],ArtistBatchEnds=[],PlaylistBatchEnds=[];
        public bool TracksFull,AlbumsFull,ArtistsFull,PlaylistsFull;
        public long CheckedAlbumId;
        public Mix? ParentAlbum;
        // Appending replaces a SearchPage and its item list. A shallow copy
        // keeps a later append from growing a saved catalog beyond its budget.
        public SearchCatalog Snapshot()=>(SearchCatalog)MemberwiseClone();
        public bool Matches(MainWindow window)=>ReferenceEquals(api,window._api) && _user==api.User?.Id &&
            profile==window._profileRevision && tidal==window._tidalRevision && term==window._term;
        public bool Loaded(string group)=>group switch {
            "Brani"=>Tracks!=null,"Album"=>Albums!=null,"Artisti"=>Artists!=null,_=>Playlists!=null};
        public bool More(string group)=>group switch {
            "Brani"=>Tracks?.HasMore==true,"Album"=>Albums?.HasMore==true,
            "Artisti"=>Artists?.HasMore==true,"Playlist"=>Playlists?.HasMore==true,_=>false};
        public bool FullInitial(string group)=>group switch {
            "Brani"=>TracksFull,"Album"=>AlbumsFull,"Artisti"=>ArtistsFull,_=>PlaylistsFull};
        public void MarkFullInitial(string group)
        {
            switch(group)
            {
                case "Brani": TracksFull=true; break;
                case "Album": AlbumsFull=true; break;
                case "Artisti": ArtistsFull=true; break;
                default: PlaylistsFull=true; break;
            }
        }
        public static int[] AppendEnd(int[] ends,int totalCount)=>
            totalCount>0 && (ends.Length==0 || ends[^1]<totalCount) ? [..ends,totalCount] : ends;
    }

    private readonly record struct LocalMatch(Track Song,bool Album);

    private sealed class SearchSession(SearchCatalog data,CancellationToken token)
    {
        public SearchCatalog Data=>data;
        public CancellationToken Token=>token;
        public readonly HashSet<string> Busy=[],Failed=[];
        public List<LocalMatch> Local=[];
        public bool Preparing=true,RedrawPending;
        public string? RenderedType;
        public ListBox? RenderedList;
        public Grid? FooterHost;
        public readonly HashSet<string> RenderedRowIds=new(StringComparer.Ordinal);
        public readonly HashSet<long> RenderedTrackIds=[];
        public readonly Dictionary<string,int> AutoFillCount=new(StringComparer.Ordinal);
        public readonly Dictionary<string,int> EmptyBatches=new(StringComparer.Ordinal);
        public int RenderGeneration;
        public bool Current(MainWindow window)=>!token.IsCancellationRequested && !window._shutting &&
            window._page==Page.Search && ReferenceEquals(window._searchBody?.Tag,this) && data.Matches(window);
    }

    private SearchCatalog? _searchCatalog;
    private readonly List<SearchCatalog> _recentSearches=[];

    // Keep only completed remote pages, including their raw paging cursors.
    // Never retain the local index, a view, or one result list per history entry.
    private void RememberSearchCatalog()
    {
        if(_searchCatalog is not {} data || !data.Matches(this) || data.Term.Length==0)return;
        _recentSearches.RemoveAll(c=>c.Term==data.Term);
        int rows=(data.Tracks?.Items.Count??0)+(data.Albums?.Items.Count??0)+
            (data.Artists?.Items.Count??0)+(data.Playlists?.Items.Count??0);
        if(rows is 0 or >1000)return;
        _recentSearches.Add(data.Snapshot());
        if(_recentSearches.Count>3)_recentSearches.RemoveAt(0);
    }

    private void InvalidateSearchCatalog()
    {
        _typing?.Cancel();
        _searchCatalog=null;
        _recentSearches.Clear();
        _searchTracks=[];
        _searchPage=0;
        if(_ready && !_shutting && _page==Page.Search)Lookup();
    }

    private void SearchNow()
    {
        if(_page!=Page.Search || _searchBody is not {} host)return;
        _typing?.Cancel();_typing?.Dispose();
        _typing=CancellationTokenSource.CreateLinkedTokenSource(PageToken());
        if(_searchCatalog?.Matches(this)!=true)
            _searchCatalog=(_restoringPage?.Page==Page.Search?_recentSearches.Find(c=>c.Matches(this))?.Snapshot():null)
                ??new(_term,_api,_profileRevision,_tidalRevision);
        var session=new SearchSession(_searchCatalog,_typing.Token);
        host.Tag=session;
        _trackList=null;_visibleTracks=[];_searchTracks=[];_searchPage=0;
        var term=session.Data.Term;
        if(term.Length==0)
        {
            session.Preparing=false;
            DrawSearch(session,reset:true);
            return;
        }

        // Snapshot the mutable index on the dispatcher. Filtering a large
        // collection must not stall typing, playback, or a category switch.
        DrawSearch(session,reset:true);
        var restored=_restoringPage;
        var query=SearchRanking.Prepare(term);
        Run(async()=>
        {
            if(term.Length>=2 && restored==null)await Task.Delay(130,session.Token);
            if(!session.Current(this))return;
            Track[] songs;
            if(_localTracks.Count==0)
                songs=Store.Tracks.Values.ToArray();
            else
            {
                var combined=new List<Track>(Store.Tracks.Count+_localTracks.Count);
                var ids=new HashSet<long>();
                foreach(var t in Store.Tracks.Values)
                    if(ids.Add(t.Id))combined.Add(t);
                foreach(var t in _localTracks)
                    if(!t.Unavailable && ids.Add(t.Id))combined.Add(t);
                songs=combined.ToArray();
            }
            var matches=await Task.Run(()=>
            {
                var list=new List<LocalMatch>();
                foreach(var song in songs)
                {
                    session.Token.ThrowIfCancellationRequested();
                    if(SearchRanking.MatchesTrackQuery(song,query))
                        list.Add(new(song,SearchRanking.MatchesAlbumField(song,query)));
                    if(list.Count==50000)break;
                }
                return list;
            },session.Token);
            if(!session.Current(this))return;
            session.Local=matches;
            if(term.Length>=2 && restored==null && !session.Data.Loaded(PrimaryGroup()))
            {
                if(matches.Count!=0 || _searchType is "Top" or "Playlist")DrawSearch(session);
                await Task.Delay(120,session.Token);
            }
            if(!session.Current(this))return;
            session.Preparing=false;
            RequestSearch(session);
            DrawSearch(session);
            if(restored!=null && restored.Category==_searchType)RestorePosition(restored);
        },true);
    }

    private bool CanSearchOnline=>_api.CanSearchCatalog && !Store.InvalidConfig &&
        (!Store.RequiresProfile || _api.SignedIn);
    private string PrimaryGroup()=>_searchType=="Top" || (_searchType=="Artisti" && !_api.CanSearchArtists)
        ?"Brani":_searchType;
    private string[] SearchGroups()=>_searchType=="Album"?["Album","Brani"]:_searchType!="Top"?[PrimaryGroup()]:_api.CanSearchArtists?
        ["Brani","Album","Playlist","Artisti"]:["Brani","Album","Playlist"];

    private int VisibleCountForGroup(SearchSession session,string group) => group switch
    {
        "Brani" => session.Data.Tracks?.Items.Count(IsTrackAvailable) ?? 0,
        "Album" => session.Data.Albums?.Items.Count(m=>!m.SpatialOnly && !m.Unavailable) ?? 0,
        "Playlist" => session.Data.Playlists?.Items.Count(m=>!m.SpatialOnly) ?? 0,
        "Artisti" => session.Data.Artists?.Items.Count ?? 0,
        _ => 0
    };

    private void RequestSearch(SearchSession session,bool retry=false,bool more=false)
    {
        if(!session.Current(this) || session.Preparing || session.Data.Term.Length<2 || !CanSearchOnline)return;
        string primary=PrimaryGroup();
        foreach(string group in SearchGroups())
        {
            if(group!="Playlist" && MixerApi.PublicPlaylistId(session.Data.Term,out _))continue;
            if(session.Busy.Contains(group))continue;
            if(more && group!=primary)continue;
            if(retry && !session.Failed.Contains(group))continue;
            bool loaded=session.Data.Loaded(group);
            bool topUp=!retry && !more && group==primary && loaded && !session.Data.FullInitial(group) &&
                session.Data.More(group) && !session.Failed.Contains(group);
            if(!retry && !more && !topUp && (loaded || session.Failed.Contains(group)))continue;
            if(more && !session.Data.More(group))continue;

            bool append=more || topUp || (retry && loaded && session.Data.More(group));
            int target;
            int maxPages;
            if(group==primary)
            {
                if(topUp)
                {
                    int visible=VisibleCountForGroup(session,group);
                    target=Math.Max(MixerApi.SearchPageSize,MixerApi.SearchBatchTarget-visible);
                    maxPages=4;
                }
                else
                {
                    target=MixerApi.SearchBatchTarget;
                    maxPages=4;
                }
            }
            else
            {
                // Keep secondary groups fast on Top/Album (1 HTTP page), then top up
                // smoothly to a full 48-item batch when that tab becomes active.
                target=MixerApi.SearchPageSize;
                maxPages=1;
            }
            session.Failed.Remove(group);
            session.Busy.Add(group);
            if(append)UpdateSearchFooter(session);
            Run(()=>SearchGroup(session,group,append,target,maxPages));
        }
        CheckParentAlbum(session);
    }

    private void CheckParentAlbum(SearchSession session)
    {
        var data=session.Data;
        if(_searchType!="Album" || !session.Current(this) || data.Api.Origin!=Endpoints.Existing ||
            data.Tracks==null || data.Albums==null || data.CheckedAlbumId!=0)return;
        var song=data.Tracks.Items.Where(t=>IsTrackAvailable(t) && t.AlbumId>0 &&
                SearchRanking.IsExactTitleMatch(t.Title,data.Term)).OrderByDescending(t=>t.Popularity).FirstOrDefault();
        if(song==null)return;
        data.CheckedAlbumId=song.AlbumId;
        if(data.Albums.Items.Any(m=>m.Id==song.AlbumId.ToString()))return;
        // At most one extra metadata request, only on the Album tab. An
        // unconfirmed parent never replaces or delays normal search hits.
        Run(async()=>
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            Mix? album;
            try{album=await data.Api.AlbumSummary(song.AlbumId,timeout.Token);}
            catch(Exception e) when(ArtistCatalog.Unavailable(e)){return;}
            if(!session.Current(this) || album==null || !IsTrackAvailable(song))return;
            data.ParentAlbum=album;
            if(_searchType=="Album")DrawSearch(session);
        },true);
    }

    private async Task SearchGroup(SearchSession session,string group,bool append,int targetCount,int maxPages)
    {
        var data=session.Data;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(maxPages>1?16:10));
        var token=limit.Token;
        var hardCancel=session.Token;
        async Task Read<T>(SearchPage<T>? old,Func<int,Task<SearchPage<T>>> fetch,Action<SearchPage<T>> set,Action<int> recordBatch)
        {
            // NextOffset counts raw catalogue entries, including hidden releases
            // and repeated IDs. Never derive it from the visible row count.
            var page=await fetch(old?.NextOffset??0);
            if(!session.Current(this))return;
            if(page.Items is List<Track> songs)ObserveCatalogTracks(songs);
            var merged=old==null?page:page with {Items=[..old.Items,..page.Items]};
            set(merged);
            recordBatch(merged.Items.Count);
            if(targetCount>=MixerApi.SearchBatchTarget || !merged.HasMore || maxPages>1)
                data.MarkFullInitial(group);
        }

        try
        {
            switch(group)
            {
                case "Brani":
                {
                    var seen=data.Tracks?.Items.Select(t=>t.Id).ToHashSet();
                    await Read(data.Tracks,
                        offset=>data.Api.SearchTracksBatch(data.Term,token,offset,targetCount,
                            static t=>!t.SpatialOnly && !t.Unavailable,seen,hardCancel,maxPages),
                        p=>data.Tracks=p,
                        n=>data.TrackBatchEnds=SearchCatalog.AppendEnd(data.TrackBatchEnds,n));
                    break;
                }
                case "Artisti":
                {
                    var seen=data.Artists?.Items.Select(a=>a.Credit.Id).ToHashSet();
                    await Read(data.Artists,
                        offset=>data.Api.SearchArtistsBatch(data.Term,token,offset,targetCount,
                            null,seen,hardCancel,maxPages),
                        p=>data.Artists=p,
                        n=>data.ArtistBatchEnds=SearchCatalog.AppendEnd(data.ArtistBatchEnds,n));
                    break;
                }
                case "Album":
                {
                    var seen=data.Albums?.Items.Select(m=>m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    await Read(data.Albums,
                        offset=>data.Api.SearchListsBatch(data.Term,true,token,offset,targetCount,
                            static m=>!m.SpatialOnly && !m.Unavailable,seen,hardCancel,maxPages),
                        p=>data.Albums=p,
                        n=>data.AlbumBatchEnds=SearchCatalog.AppendEnd(data.AlbumBatchEnds,n));
                    break;
                }
                case "Playlist":
                    if(MixerApi.PublicPlaylistId(data.Term,out var id))
                    {
                        var direct=await data.Api.PublicPlaylist(id,token,metadataOnly:true);
                        if(session.Current(this))
                        {
                            data.Playlists=new([direct],1,false,1);
                            data.PlaylistBatchEnds=SearchCatalog.AppendEnd(data.PlaylistBatchEnds,1);
                            data.MarkFullInitial(group);
                        }
                    }
                    else
                    {
                        var seen=data.Playlists?.Items.Select(m=>m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        await Read(data.Playlists,
                            offset=>data.Api.SearchListsBatch(data.Term,false,token,offset,targetCount,
                                static m=>!m.SpatialOnly,seen,hardCancel,maxPages),
                            p=>data.Playlists=p,
                            n=>data.PlaylistBatchEnds=SearchCatalog.AppendEnd(data.PlaylistBatchEnds,n));
                    }
                    break;
            }
        }
        catch(Exception ex) when(ArtistCatalog.Unavailable(ex))
        {
            if(session.Current(this))session.Failed.Add(group);
        }
        finally
        {
            session.Busy.Remove(group);
            if(group is "Brani" or "Album")CheckParentAlbum(session);
            if(session.Current(this) && SearchGroups().Contains(group))
            {
                bool inPlace=append && group==PrimaryGroup() &&
                    session.RenderedType==_searchType && session.RenderedList!=null &&
                    ReferenceEquals(session.RenderedList,SearchList());
                if(inPlace)
                {
                    _=Dispatcher.InvokeAsync(()=>
                    {
                        if(session.Current(this))AppendSearchResults(session,group);
                    },System.Windows.Threading.DispatcherPriority.Background);
                }
                else if(!session.RedrawPending)
                {
                    int redrawVersion=session.RenderGeneration;
                    session.RedrawPending=true;
                    _=Dispatcher.InvokeAsync(()=>
                    {
                        session.RedrawPending=false;
                        if(session.Current(this) && redrawVersion==session.RenderGeneration)DrawSearch(session);
                    },System.Windows.Threading.DispatcherPriority.Background);
                }
            }
        }
    }

    private static int BatchOf(int index,int[] ends)
    {
        for(int i=0;i<ends.Length;i++)
            if(index<ends[i])return i;
        return ends.Length;
    }

    private IEnumerable<LocalMatch> AvailableMatches(SearchSession session)
    {
        // A prior library snapshot may predate the current catalog availability
        // flags. Do not let it restore the same ID as a song or as an album.
        var hidden=session.Data.Tracks?.Items.Where(t=>!IsTrackAvailable(t)).Select(t=>t.Id).ToHashSet();
        return session.Local.Where(m=>hidden?.Contains(m.Song.Id)!=true && IsTrackAvailable(m.Song));
    }

    private List<Track> SearchSongs(SearchSession session)
    {
        var data=session.Data;
        if(data.Term.Length==0)
        {
            IEnumerable<Track> initial=!_api.CanSearchCatalog?Store.Tracks.Values:
                Store.History.Count>0?Store.History:_djMixTracks;
            return initial.Where(IsTrackAvailable).DistinctBy(t=>t.Id).Take(50000).ToList();
        }
        var query=SearchRanking.Prepare(data.Term);
        var raw=data.Tracks?.Items??[];
        var ends=data.TrackBatchEnds;
        var seen=new HashSet<long>();
        var list=new List<(Track Song,int Batch,int Index)>(raw.Count+session.Local.Count);
        for(int i=0;i<raw.Count;i++)
        {
            var t=raw[i];
            if(!IsTrackAvailable(t) || !seen.Add(t.Id))continue;
            list.Add((t,BatchOf(i,ends),i));
        }
        int localIndex=raw.Count;
        foreach(var local in AvailableMatches(session))
        {
            if(!seen.Add(local.Song.Id))continue;
            list.Add((local.Song,0,localIndex++));
        }
        return SearchRanking.RankTracks(query,list);
    }

    private List<SearchResult> SearchRows(SearchSession session,List<Track> songs)
    {
        var data=session.Data;
        string term=data.Term;
        bool blank=term.Length==0;
        var query=SearchRanking.Prepare(term);

        List<(SearchResult Row,int Batch,SearchRanking.Score Score,int Index)> Albums()
        {
            var remote=data.Albums?.Items??[];
            var ends=data.AlbumBatchEnds;
            var hidden=remote.Where(m=>m.SpatialOnly || m.Unavailable).Select(m=>m.Id).ToHashSet(StringComparer.Ordinal);
            var seen=new HashSet<string>(StringComparer.Ordinal);
            var list=new List<(SearchResult,int,SearchRanking.Score,int)>(remote.Count+4);
            int idx=0;
            if(data.ParentAlbum is {} parent && !parent.SpatialOnly && !parent.Unavailable && seen.Add(parent.Id))
                list.Add((new SearchResult(Collection:parent),0,SearchRanking.ScoreAlbum(query,parent,data.CheckedAlbumId,idx),idx++));
            for(int i=0;i<remote.Count;i++)
            {
                var m=remote[i];
                if(m.SpatialOnly || m.Unavailable || !seen.Add(m.Id))continue;
                list.Add((new SearchResult(Collection:m),BatchOf(i,ends),SearchRanking.ScoreAlbum(query,m,data.CheckedAlbumId,idx),idx++));
            }
            var matches=blank?Store.Tracks.Values.Where(IsTrackAvailable):
                AvailableMatches(session).Where(m=>m.Album).Select(m=>m.Song);
            foreach(var m in LocalAlbums(matches))
            {
                if(hidden.Contains(m.Id) || !seen.Add(m.Id))continue;
                list.Add((new SearchResult(Collection:m),0,SearchRanking.ScoreAlbum(query,m,data.CheckedAlbumId,idx),idx++));
            }
            return list;
        }
        List<(SearchResult Row,int Batch,SearchRanking.Score Score,int Index)> Playlists()
        {
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list=new List<(SearchResult,int,SearchRanking.Score,int)>();
            int idx=0;
            foreach(var m in AccountPlaylists())
            {
                var score=SearchRanking.ScorePlaylist(query,m,idx);
                if(score.Tier<3 && seen.Add(m.Id))
                    list.Add((new SearchResult(Collection:m),0,score,idx++));
            }
            var remote=data.Playlists?.Items??[];
            var ends=data.PlaylistBatchEnds;
            for(int i=0;i<remote.Count;i++)
            {
                var m=remote[i];
                if(m.SpatialOnly || !seen.Add(m.Id))continue;
                list.Add((new SearchResult(Collection:m),BatchOf(i,ends),SearchRanking.ScorePlaylist(query,m,idx),idx++));
            }
            return list;
        }
        List<(SearchResult Row,int Batch,SearchRanking.Score Score,int Index)> Artists()
        {
            if(data.Artists?.Items is {Count:>0} artists)
            {
                var ends=data.ArtistBatchEnds;
                var seen=new HashSet<long>();
                var list=new List<(SearchResult,int,SearchRanking.Score,int)>(artists.Count);
                int idx=0;
                for(int i=0;i<artists.Count;i++)
                {
                    var a=artists[i];
                    if(!seen.Add(a.Credit.Id))continue;
                    list.Add((new SearchResult(Artist:a),BatchOf(i,ends),SearchRanking.ScoreArtist(query,a,idx),idx++));
                }
                return list;
            }
            var seenKeys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var derived=new List<(SearchResult,int,SearchRanking.Score,int)>();
            int dIdx=0;
            foreach(var t in songs)
            {
                foreach(var a in t.Artists())
                {
                    var candidate=new SearchArtist(a,"");
                    var score=SearchRanking.ScoreArtist(query,candidate,dIdx);
                    if(score.Tier>=3)continue;
                    string key=a.Id>0?a.Id.ToString():a.Name;
                    if(seenKeys.Add(key))derived.Add((new SearchResult(Artist:candidate,Seed:t),0,score,dIdx++));
                }
            }
            return derived;
        }
        static List<(SearchResult Row,SearchRanking.Score Score)> OrderedScored(
            IEnumerable<(SearchResult Row,int Batch,SearchRanking.Score Score,int Index)> rows)=>
            rows.OrderBy(r=>r.Batch).ThenBy(r=>r.Score.Tier).ThenByDescending(r=>r.Score.TieScore).ThenBy(r=>r.Index)
                .Select(r=>(r.Row,r.Score)).ToList();

        if(_searchType=="Album")return OrderedScored(Albums()).Select(x=>x.Row).ToList();
        if(_searchType=="Playlist")return OrderedScored(Playlists()).Select(x=>x.Row).ToList();
        if(_searchType=="Artisti")return OrderedScored(Artists()).Select(x=>x.Row).ToList();
        if(blank)return songs.Take(100).Select(t=>new SearchResult(Track:t)).ToList();

        var orderedArtists=OrderedScored(Artists());
        var orderedAlbums=OrderedScored(Albums());
        var orderedPlaylists=OrderedScored(Playlists());

        bool hasStrongExactArtistHits=songs.Take(24).Any(s=>s.Popularity>=40 && SearchRanking.IsExactArtistOnTrack(query,s));
        var scoredSongs=songs.Select((t,i)=>(Row:new SearchResult(Track:t),
            Score:SearchRanking.ScoreTrack(query,t,i,hasStrongExactArtistHits))).ToList();

        // If the query is an exact artist name (e.g. "The Weeknd", "Bastille"),
        // elevate the exact Artist card to #1 ahead of same-name tracks or hits.
        bool artistHero=orderedArtists.Count>0 && orderedArtists[0].Score.Tier==0 &&
            (scoredSongs.Count==0 || scoredSongs[0].Score.Tier>0 ||
             (scoredSongs[0].Row.Track is {} topSong &&
              (SearchRanking.IsExactArtistOnTrack(query,topSong) || topSong.Popularity<25)));

        var ranked=new List<(SearchResult Row,int Tier,int Order)>();
        var included=new HashSet<string>(StringComparer.Ordinal);
        void Add(IEnumerable<(SearchResult Row,SearchRanking.Score Score)> group,int cap,int start,int stride)
        {
            int rank=start;
            foreach(var (row,score) in group.Take(cap))
            {
                if(!included.Add(row.Id))continue;
                ranked.Add((row,score.Tier,rank));
                rank+=stride;
            }
        }
        if(artistHero)
        {
            // Keep the exact artist card at #1 and interleave their songs, albums,
            // and same-name playlists together so user playlists named after the
            // artist never bury the artist's actual tracks.
            Add(orderedArtists,8,0,9);
            Add(scoredSongs,24,1,3);
            Add(orderedAlbums.Select(x=>(x.Row,x.Score with {Tier=Math.Max(x.Score.Tier,1)})),10,5,7);
            Add(orderedPlaylists.Select(x=>(x.Row,x.Score with {Tier=Math.Max(x.Score.Tier,1)})),10,8,5);
        }
        else
        {
            Add(scoredSongs,24,0,3);
            Add(orderedArtists,8,4,9);
            Add(orderedAlbums,10,5,7);
            Add(orderedPlaylists,10,7,5);
        }
        var result=ranked.OrderBy(r=>r.Tier).ThenBy(r=>r.Order).Select(r=>r.Row).ToList();
        foreach(var (row,_) in scoredSongs)
            if(included.Add(row.Id))result.Add(row);
        return result;
    }
}
