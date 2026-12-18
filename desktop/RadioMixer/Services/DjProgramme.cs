using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioMixer.Services;

/// Builds a catalog radio programme, separate from the user's playlist shuffle.
internal static class DjProgramme
{
    private static readonly Lazy<string[]> Defaults = new(() =>
    {
        using var stream=typeof(DjProgramme).Assembly.GetManifestResourceStream("RadioMixer.DefaultStation.json")!;
        using var json=JsonDocument.Parse(stream);
        return json.RootElement.GetProperty("mood_queries").EnumerateArray().Select(v=>v.GetString()!).ToArray();
    });

    internal static string[] Block(IEnumerable<string> configured,int turn)
    {
        var terms=configured.Select(q=>q.Trim()).Where(q=>q.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(terms.Length==0)terms=Defaults.Value;
        int offset=(int)(Math.Max(0,turn)*4L%terms.Length);
        return Enumerable.Range(0,Math.Min(4,terms.Length)).Select(i=>terms[(offset+i)%terms.Length]).ToArray();
    }

    private static readonly Regex Punctuation=new(@"[^\p{L}\p{N}]+",RegexOptions.CultureInvariant);
    private static readonly Regex Variant=new(
        @"(?:\s*[\[(]|\s+-\s+|\s+(?=feat\.?\s|ft\.?\s))(?:[^\])]*\b(?:remaster(?:ed)?|radio edit|single version|album version|feat|ft|remix|extended mix|original mix|deluxe|edit|version)\b).*",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
    private static string Words(string text)=>Punctuation.Replace(text.ToLowerInvariant()," ").Trim();
    private static string Artist(Track t)=>Words(t.Credits is {Length:>0} ? t.Credits[0].Name : t.Artist.Split(", ",2)[0]);
    internal static string RecordingKey(Track t)=>Artist(t)+"|"+Words(Variant.Replace(t.Title,""));
    private static bool Imitation(string label)
    {
        string s=" "+Words(label)+" ";
        return s.Contains(" karaoke ") || s.Contains(" tribute to ") || s.Contains(" cover band ") ||
            s.Contains(" cover version ") || s.Contains(" in the style of ") || s.Contains(" originally performed ") ||
            s.Contains(" soundalike ") || s.Contains(" backing track ") || s.Contains(" sped up ") ||
            s.Contains(" slowed ") || s.Contains(" nightcore ") || s.Contains(" 8d audio ");
    }

    internal static Mix? PickPlaylist(string query,List<Mix> lists,HashSet<string> used)
    {
        var words=Words(query).Split(' ',StringSplitOptions.RemoveEmptyEntries);
        int Score(Mix list,int rank)
        {
            string title=Words(list.Title);
            string full=" "+title+" ";
            int matches=words.Count(w=>full.Contains(" "+w+" ") || (w.Length==3 && w.EndsWith('s') && full.Contains(" 19"+w+" ")));
            int count=list.Total switch { >= 15=>10, >0 and <5=>-16, _=>0 };
            int editorial=(list.IsEditorial || list.Curator.Equals("ONDA",StringComparison.OrdinalIgnoreCase))?14:0;
            int duplicateCut=full.Contains(" clean ") || full.Contains(" commentary ")?12:0;
            return 15*matches + (title==Words(query)?35:0) + count + editorial - 2*rank - duplicateCut;
        }
        // Never pick a placeholder mix or a spatial-only collection just
        // because it was in the first few search hits.
        return lists.Select((list,rank)=>(list,rank)).Where(x=>!used.Contains(x.list.Id) && !x.list.SpatialOnly &&
                !Imitation(x.list.Title) && !Words(x.list.Title).Contains("dolby atmos") &&
                !Words(x.list.Title).Contains("360 reality audio") && !Words(x.list.Title).EndsWith(" videos"))
            .OrderByDescending(x=>Score(x.list,x.rank)).Select(x=>x.list).FirstOrDefault();
    }

    private static bool Eligible(Track t)=>t.Id>0 && !t.SpatialOnly && !t.Unavailable &&
        (t.Seconds==0 || t.Seconds is >=90 and <=450) && t.Title.Trim().Length!=0 &&
        !Imitation(t.Title) && !Imitation(t.Artist) && !Imitation(t.Album);

    private sealed record Choice(Track Song,string Artist,string Key,int Source,int Rank,int Weight);

    private static int BeatDistance(int a,int b)
    {
        if(a<=0||b<=0)return 0;
        return Math.Min(Math.Abs(a-b),Math.Min(Math.Abs(a*2-b),Math.Abs(a-b*2)));
    }

    // Sources 0..3 follow the four adjacent moods. Sources 4 and 5 are
    // related tracks seeded from the first and third playlists respectively.
    internal static List<Track> Sequence(IReadOnlyList<List<Track>> sources,IEnumerable<Track> recent,
        IEnumerable<Track> previous,int limit=60,IReadOnlyList<Track>? queue=null)
    {
        var history=recent.Take(25).ToList();
        var heard=history.Select(t=>t.Id).ToHashSet();
        var oldKeys=history.Select(RecordingKey).ToHashSet();
        var oldMix=previous.Take(60).Select(t=>t.Id).ToHashSet();
        var excluded=queue?.Select(t=>t.Id).ToHashSet()??[];
        var excludedKeys=queue?.Select(RecordingKey).ToHashSet()??[];
        var pool=new List<Choice>();
        for(int source=0;source<sources.Count;source++)
        {
            int rank=0;
            foreach(var t in sources[source])
            {
                int position=rank++;
                if(!Eligible(t) || excluded.Contains(t.Id))continue;
                string key=RecordingKey(t);
                if(excludedKeys.Contains(key))continue;
                // The catalog may omit popularity (or return 0). Preserve editorial
                // order for those rows instead of treating them as failures.
                int pop=t.Popularity==0 ? 46 : t.Popularity;
                int weight=pop-Math.Min(position,40)/5+(source<4?5:0);
                if(oldMix.Contains(t.Id))weight-=25;
                pool.Add(new(t,Artist(t),key,source,position,weight));
            }
        }
        var fresh=pool.Where(x=>!heard.Contains(x.Song.Id) && !oldKeys.Contains(x.Key)).ToList();
        if(queue!=null || fresh.Select(x=>x.Key).Distinct().Take(20).Count()>=20)pool=fresh;
        else pool=fresh.Concat(pool.Except(fresh).Select(x=>x with{Weight=x.Weight-45})).ToList();
        var distinct=pool.OrderByDescending(x=>x.Weight).ThenBy(x=>x.Rank)
            .DistinctBy(x=>x.Song.Id).DistinctBy(x=>x.Key).ToList();
        if(distinct.Count==0 || limit<=0)return [];
        // Skip low-ranked filler when the catalogue has enough stronger music.
        int wanted=Math.Min(limit,distinct.Count);
        foreach(int floor in new[]{65,55,45,30})
        {
            if(distinct.Count(x=>x.Song.Popularity>=floor)<wanted)continue;
            distinct.RemoveAll(x=>x.Song.Popularity<floor);
            break;
        }
        var last=(queue!=null ? queue.TakeLast(8) : history.Take(8).Reverse()).Select(Artist).ToList();
        int bpm=queue?.LastOrDefault()?.Bpm??0;
        var counts=new Dictionary<string,int>();
        var output=new List<Track>(wanted);
        while(output.Count<wanted)
        {
            int slot=output.Count;
            int section=slot*4/wanted;
            int goal=slot%5==4 ? 4+section/2 : section;
            int Score(Choice x)
            {
                int fit=x.Source==goal?30 : x.Source==section?14 :
                    x.Source<4 && Math.Abs(x.Source-section)==1?5:0;
                int gap=x.Artist.Length==0 ? -1 : last.LastIndexOf(x.Artist);
                int repeat=gap<0?0:100+gap*15;
                int plays=counts.GetValueOrDefault(x.Artist);
                int overplayed=plays>=2?75:plays*8;
                int blend=bpm==0||x.Song.Bpm==0?0:Math.Clamp(9-BeatDistance(bpm,x.Song.Bpm),-8,9);
                return x.Weight+fit+blend-repeat-overplayed;
            }
            var next=distinct.MaxBy(Score)!;
            output.Add(next.Song);
            distinct.Remove(next);
            last.Add(next.Artist);
            if(last.Count>8)last.RemoveAt(0);
            if(next.Artist.Length>0)counts[next.Artist]=1+counts.GetValueOrDefault(next.Artist);
            bpm=next.Song.Bpm;
        }
        return output;
    }

    internal static async Task<List<Track>[]> FetchAsync(MixerApi api,string[] terms,long[] seeds,int turn,CancellationToken ct)
    {
        List<Track>[] sources=[[],[],[],[],[],[]];
        if(!api.CanSearchCatalog)return sources;
        var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static async Task<List<T>> Sample<T>(Func<Task<List<T>>> read)
        {
            try{return await read().ConfigureAwait(false);}
            catch(Exception e) when(e is HttpRequestException or HumanError or OperationCanceledException or JsonException){return [];}
        }
        // Two parallel calls at most. A slow search must leave time for
        // seed recommendations even on a cold start.
        async Task Pair(int first,int second,int milliseconds)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(milliseconds);
            var positions=new[]{first,second}.Where(i=>i<terms.Length).ToArray();
            var options=await Task.WhenAll(positions.Select(i=>Sample(()=>api.SearchLists(terms[i],false,timeout.Token)))).ConfigureAwait(false);
            var reads=new List<Task>();
            async Task Load(int i,Mix list)
            {
                sources[i]=await Sample(()=>api.FirstTracks(list,timeout.Token)).ConfigureAwait(false);
            }
            for(int j=0;j<positions.Length;j++)
            {
                int i=positions[j];
                if(PickPlaylist(terms[i],options[j],used) is not {} pick)continue;
                used.Add(pick.Id);
                reads.Add(Load(i,pick));
            }
            await Task.WhenAll(reads).ConfigureAwait(false);
        }

        await Pair(0,2,4000).ConfigureAwait(false);
        using var related=CancellationTokenSource.CreateLinkedTokenSource(ct);
        related.CancelAfter(3500);
        var selected=new HashSet<long>();
        async Task Similar(int index)
        {
            var seed=sources[index*2].Where(Eligible).OrderByDescending(t=>t.Popularity)
                .Select(t=>t.Id).Concat(Enumerable.Range(0,seeds.Length)
                    .Select(n=>seeds[(int)((2L*Math.Max(0,turn)+index+n)%seeds.Length)]))
                .FirstOrDefault(id=>id>0 && selected.Add(id));
            if(seed>0)sources[4+index]=await Sample(()=>api.Recommendations(seed,related.Token)).ConfigureAwait(false);
        }
        await Task.WhenAll(Similar(0),Similar(1)).ConfigureAwait(false);
        await Pair(1,3,4000).ConfigureAwait(false);
        return sources;
    }
}
