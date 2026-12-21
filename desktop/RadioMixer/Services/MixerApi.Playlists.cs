using System.Text.Json;

namespace RadioMixer.Services;

internal sealed partial class MixerApi
{
    internal static bool PublicPlaylistId(string input,out string id)
    {
        id="";
        string candidate=input.Trim();
        if(Uri.TryCreate(candidate,UriKind.Absolute,out var link))
        {
            if(link.Scheme!="https" || link.Host is not ("tidal.com" or "www.tidal.com" or "listen.tidal.com" or "m.tidal.com")
               || link.UserInfo.Length!=0 || !link.IsDefaultPort)return false;
            var parts=link.AbsolutePath.Split('/',StringSplitOptions.RemoveEmptyEntries);
            if(parts is not (["playlist",_] or ["browse","playlist",_]))return false;
            candidate=parts[^1];
        }
        if(!Guid.TryParseExact(candidate,"D",out var guid) || guid==Guid.Empty)return false;
        id=guid.ToString("D");
        return true;
    }

    // Public links are identifiers, never request destinations. The catalog returns
    // metadata alongside the items, including videos that count towards offset.
    internal async Task<Mix> PublicPlaylist(string id,CancellationToken ct,bool metadataOnly=false,
        List<Track>? occurrences=null)
    {
        if(!CanSearchCatalog || Personal || !Guid.TryParseExact(id,"D",out var uuid) || uuid==Guid.Empty)
            throw new HumanError(Loc.T("UnrecognizedTidalPlaylist"));
        int limit=metadataOnly?1:100;
        Mix? source=null;
        int expected=-1;
        var seen=new HashSet<long>();
        var tracks=new List<Track>();
        for(int offset=0;;)
        {
            var raw=await Call($"/playlist/?id={uuid:D}&limit={limit}&offset={offset}",ct).ConfigureAwait(false);
            var doc=raw.Get("data").Or(raw);
            var metadata=doc.Get("playlist");
            var list=Mix.Parse(metadata,ListKind.PublicPlaylist);
            var rows=doc.Get("items");
            int count=metadata.Num("numberOfTracks",-1);
            int videos=metadata.Num("numberOfVideos",0);
            if(!Guid.TryParseExact(list.Id,"D",out var actual) || actual!=uuid ||
                rows.ValueKind!=JsonValueKind.Array || count<0 || videos<0 || count>50000 || videos>50000 ||
                doc.Num("offset",offset)!=offset || list.SpatialOnly)
                throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            if(metadataOnly)return list;
            if(source==null){source=list;expected=count+videos;}
            if(expected!=count+videos || source.Revision!=list.Revision || source.Title!=list.Title ||
                rows.GetArrayLength()>limit || offset+rows.GetArrayLength()>expected ||
                rows.GetArrayLength()==0 && offset<expected)
                throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
            foreach(var row in rows.EnumerateArray())
            {
                if(row.Str("type").Equals("VIDEO",StringComparison.OrdinalIgnoreCase) ||
                   row.Get("item").Str("type").Equals("VIDEO",StringComparison.OrdinalIgnoreCase))continue;
                if(Track.Parse(row) is not {} track)
                    throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
                occurrences?.Add(track);
                if(seen.Add(track.Id))tracks.Add(track);
            }
            offset+=rows.GetArrayLength();
            if(offset==expected)break;
        }
        return source with {Tracks=tracks, Total=tracks.Count};
    }

    private async Task<JsonElement> CallPlaylistWriteWithRetryAsync(
        string path,HttpMethod method,object body,CancellationToken ct)
    {
        for(int attempt=0;;attempt++)
        {
            try
            {
                return await Call(path,ct,method,body).ConfigureAwait(false);
            }
            catch(PageBackoff pause) when(attempt<6 && pause.StatusCode==System.Net.HttpStatusCode.TooManyRequests && pause.Seconds<=60)
            {
                var delay=TimeSpan.FromSeconds(Math.Clamp(pause.Seconds,1,15));
                if(BatchRetryDelay is {} customDelay)
                    await customDelay(delay,ct).ConfigureAwait(false);
                else
                    await Task.Delay(delay,ct).ConfigureAwait(false);
            }
        }
    }

    internal async Task<Mix> CreateBatchedAsync(
        string name,IReadOnlyList<Track>? tracks,CancellationToken ct,Action<int,int>? onProgress=null)
    {
        RequireMixer();
        if(tracks==null || tracks.Count<=MaxPlaylistWriteBatch)
        {
            var single=await CallPlaylistWriteWithRetryAsync(
                "/radio/playlists",HttpMethod.Post,
                new{name,tracks=tracks?.Select(x=>x.Payload()).ToArray()},ct).ConfigureAwait(false);
            var mix=Mix.Parse(single.Get("data"));
            if(tracks is {Count:>0})onProgress?.Invoke(tracks.Count,tracks.Count);
            return mix;
        }
        if(tracks.Count>10000)throw new HumanError(Loc.T("PlaylistTooLarge"));

        var firstBatch=new object[MaxPlaylistWriteBatch];
        for(int i=0;i<MaxPlaylistWriteBatch;i++)firstBatch[i]=tracks[i].Payload();
        var initial=await CallPlaylistWriteWithRetryAsync(
            "/radio/playlists",HttpMethod.Post,new{name,tracks=firstBatch},ct).ConfigureAwait(false);
        var saved=Mix.Parse(initial.Get("data"));
        if(!Format.MixerId(saved.Id))throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        onProgress?.Invoke(MaxPlaylistWriteBatch,tracks.Count);

        try
        {
            for(int offset=MaxPlaylistWriteBatch;offset<tracks.Count;offset+=MaxPlaylistWriteBatch)
            {
                ct.ThrowIfCancellationRequested();
                int take=Math.Min(MaxPlaylistWriteBatch,tracks.Count-offset);
                var batch=new object[take];
                for(int i=0;i<take;i++)batch[i]=tracks[offset+i].Payload();
                var appended=await CallPlaylistWriteWithRetryAsync(
                    "/radio/playlists/"+saved.Id+"/tracks",HttpMethod.Post,
                    new{tracks=batch},ct).ConfigureAwait(false);
                saved=Mix.Parse(appended.Get("data"));
                onProgress?.Invoke(offset+take,tracks.Count);
            }
            return saved;
        }
        catch
        {
            try
            {
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await Delete(saved.Id,cleanup.Token).ConfigureAwait(false);
            }
            catch{}
            throw;
        }
    }

    // A mirror is a single, complete snapshot. Both backends cap playlist write
    // payloads at 100 tracks per request, so larger snapshots write the first
    // batch with POST/PATCH and append remaining chunks via /tracks.
    internal async Task<Mix> SaveStationCopy(
        string? stationId,string title,IReadOnlyList<Track> tracks,CancellationToken ct,
        Action<int,int>? onProgress=null)
    {
        RequireMixer();
        if(stationId!=null && !Format.MixerId(stationId))throw new HumanError(Loc.T("InvalidPlaylistId"));
        var unique=tracks.Where(t=>t.Id>0).DistinctBy(t=>t.Id).ToList();
        if(unique.Count>10000)throw new HumanError(Loc.T("PlaylistTooLarge"));
        title=Format.SafeTitle(title,120);

        Mix saved;
        if(stationId==null)
        {
            saved=await CreateBatchedAsync(title,unique,ct,onProgress).ConfigureAwait(false);
        }
        else
        {
            int firstCount=Math.Min(unique.Count,MaxPlaylistWriteBatch);
            var firstBatch=new object[firstCount];
            for(int i=0;i<firstCount;i++)firstBatch[i]=unique[i].Payload();
            var patched=await CallPlaylistWriteWithRetryAsync(
                "/radio/playlists/"+stationId,HttpMethod.Patch,
                new{name=title,tracks=firstBatch},ct).ConfigureAwait(false);
            saved=Mix.Parse(patched.Get("data"));
            onProgress?.Invoke(firstCount,unique.Count);

            for(int offset=firstCount;offset<unique.Count;offset+=MaxPlaylistWriteBatch)
            {
                ct.ThrowIfCancellationRequested();
                int take=Math.Min(MaxPlaylistWriteBatch,unique.Count-offset);
                var batch=new object[take];
                for(int i=0;i<take;i++)batch[i]=unique[offset+i].Payload();
                var appended=await CallPlaylistWriteWithRetryAsync(
                    "/radio/playlists/"+stationId+"/tracks",HttpMethod.Post,
                    new{tracks=batch},ct).ConfigureAwait(false);
                saved=Mix.Parse(appended.Get("data"));
                onProgress?.Invoke(offset+take,unique.Count);
            }
        }

        if(!Format.MixerId(saved.Id) || stationId!=null && stationId!=saved.Id ||
            saved.Total!=unique.Count || !saved.Tracks.Select(t=>t.Id).SequenceEqual(unique.Select(t=>t.Id)))
            throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        return saved;
    }

    internal async Task AppendTidalTracks(string playlistId,IReadOnlyList<Track> batch,CancellationToken ct)
    {
        if(!Personal || !SignedIn || UsesV2 || !WriteEnabled || !Guid.TryParseExact(playlistId,"D",out var uuid) ||
           uuid==Guid.Empty || batch.Count is 0 or >100 || batch.Any(t=>t.Id<=0))
            throw new HumanError(Loc.T("LinkTidalForPlaylistEdits"));
        JsonElement reply;
        var ids=batch.Select(t=>t.Id).Distinct().ToArray();
        for(int attempt=0;;attempt++)
        {
            try
            {
                reply=await Call($"/personal/playlists/{uuid:D}/tracks",ct,HttpMethod.Post,
                    new {trackIds=ids}).ConfigureAwait(false);
                break;
            }
            catch(PageBackoff pause) when(attempt<2 && pause.StatusCode==System.Net.HttpStatusCode.TooManyRequests && pause.Seconds<=60)
            {
                await Task.Delay(TimeSpan.FromSeconds(pause.Seconds),ct).ConfigureAwait(false);
            }
        }
        if(!reply.Yes("ok") || !Guid.TryParse(reply.Str("playlistId"),out var value) || value!=uuid)
            throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
    }
}
