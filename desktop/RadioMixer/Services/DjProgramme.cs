using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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

    internal static string[] DefaultMoodQueries => [..Defaults.Value];

    // Previous stock mood_queries presets so existing users automatically receive
    // the expanded curated pool while hand-edited mood_queries stay untouched.
    private static readonly string[][] LegacyDefaultMoodPresets =
    [
        [
            "top hits", "pop hits", "rap hits", "hip hop classics", "r&b hits", "dance hits",
            "house party", "latin hits", "reggaeton", "afrobeats", "80s hits", "90s hits",
            "2000s hits", "2010s hits", "rock classics", "indie pop", "electronic dance",
            "deep house", "disco funk", "soul classics", "trap hits", "italian hits",
            "rap italiano", "club bangers", "summer hits", "night drive", "chill vibes",
            "workout hits", "reggae classics", "alternative rock", "nu disco", "miami vibes"
        ],
        [
            "top hits", "pop hits", "dance pop", "dance hits",
            "2010s hits", "2010s pop", "2010s dance", "2010s EDM",
            "DJ hits", "house hits", "house classics", "dance classics",
            "2000s dance", "italo disco", "eurodance", "1990s dance",
            "90s hits", "90s pop", "80s pop", "80s hits",
            "1980s dance", "disco classics", "funk classics", "soul classics",
            "r&b classics", "90s r&b", "90s hip hop", "hip hop classics",
            "2000s hip hop", "2000s r&b", "2000s pop", "2000s hits",
            "2010s r&b", "r&b hits", "2010s hip hop", "hip hop hits",
            "rap hits", "hip hop party hits", "2000s rap italiano", "rap italiano",
            "italian hits", "pop italiano", "tormentoni estivi", "summer hits 2010s",
            "summer hits", "latin hits", "latin pop", "reggaeton hits",
            "reggaeton classics", "latin party", "bachata hits", "salsa hits",
            "reggae classics", "dancehall hits", "afrobeats hits", "afropop hits",
            "tropical house hits", "dance party hits", "dance anthems", "party bangers",
            "pop rock hits", "rock hits", "rock classics", "80s rock",
            "90s rock", "alternative rock classics", "2000s rock", "pop punk",
            "indie hits", "indie party hits", "pop party hits", "viral hits"
        ]
    ];

    internal static bool IsLegacyDefaultMoodQueries(IEnumerable<string>? configured)
    {
        if(configured==null)return false;
        var cleaned=configured.Select(q=>(q??"").Trim()).Where(q=>q.Length>0).ToArray();
        foreach(var preset in LegacyDefaultMoodPresets)
        {
            if(cleaned.Length!=preset.Length)continue;
            bool match=true;
            for(int i=0;i<preset.Length;i++)
            {
                if(!string.Equals(cleaned[i],preset[i],StringComparison.OrdinalIgnoreCase))
                {
                    match=false;
                    break;
                }
            }
            if(match)return true;
        }
        return false;
    }

    internal static bool TryUpgradeLegacyMoodQueries(JsonObject config)
    {
        if(config["mood_queries"] is not JsonArray arr)return false;
        var existing=arr.Select(x=>x?.ToString()??"").ToArray();
        if(!IsLegacyDefaultMoodQueries(existing))return false;
        var upgraded=new JsonArray();
        foreach(var query in Defaults.Value)upgraded.Add(query);
        config["mood_queries"]=upgraded;
        return true;
    }

    internal static string[] ResolveMoodQueries(IEnumerable<string>? configured)
    {
        if(configured==null)return Defaults.Value;
        var raw=configured.Select(q=>(q??"").Trim()).Where(q=>q.Length>0).ToArray();
        if(raw.Length==0 || IsLegacyDefaultMoodQueries(raw))return Defaults.Value;
        return raw.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string[] Block(IEnumerable<string> configured,int turn)
    {
        var terms=ResolveMoodQueries(configured);
        int blockSize=Math.Min(4,terms.Length);
        int offset=(int)(Math.Max(0,turn)*(long)blockSize%terms.Length);
        return Enumerable.Range(0,blockSize).Select(i=>terms[(offset+i)%terms.Length]).ToArray();
    }

    // Randomized non-repeating shuffled deck across the mood_queries pool.
    // Every full cycle visits every query once before reshuffling, with
    // boundary protection so consecutive refreshes never repeat the same queries.
    internal static string[] ShuffledBlock(IEnumerable<string> configured,int turn,int deckSeed)
    {
        var terms=ResolveMoodQueries(configured);
        int n=terms.Length;
        int blockSize=Math.Min(4,n);
        if(deckSeed==0 || n<=1)return Block(terms,turn);
        int safeTurn=Math.Max(0,turn);
        if(n>=blockSize*4)
        {
            // Partition the shuffled pool into two disjoint halves (>= 2*blockSize each)
            // so adjacent turns never overlap even when straddling cycle boundaries, in O(N).
            var basePerm=RawCycleShuffle(n,deckSeed,-1);
            int half=n/2;
            long baseSlot=(long)safeTurn*blockSize;
            var result=new string[blockSize];
            long cachedCycle=-1;
            int[]? cachedDeck=null;
            for(int i=0;i<blockSize;i++)
            {
                long slot=baseSlot+i;
                long cycle=slot/n;
                int pos=(int)(slot%n);
                if(cycle!=cachedCycle)
                {
                    cachedCycle=cycle;
                    cachedDeck=BuildSplitHalfDeck(basePerm,half,deckSeed,cycle);
                }
                result[i]=terms[cachedDeck![pos]];
            }
            return result;
        }
        return SmallShuffledBlock(terms,safeTurn,deckSeed,blockSize);
    }

    private static ulong SplitMix64(ref ulong state)
    {
        state+=0x9E3779B97F4A7C15UL;
        ulong z=state;
        z=(z^(z>>30))*0xBF58476D1CE4E5B9UL;
        z=(z^(z>>27))*0x94D049BB133111EBUL;
        return z^(z>>31);
    }

    private static int[] RawCycleShuffle(int count,int deckSeed,long cycle)
    {
        var deck=new int[count];
        for(int i=0;i<count;i++)deck[i]=i;
        ulong state=((ulong)(uint)deckSeed<<32)^(ulong)cycle^0x517CC1B727220A95UL;
        for(int i=count-1;i>0;i--)
        {
            int j=(int)(SplitMix64(ref state)%(ulong)(i+1));
            (deck[i],deck[j])=(deck[j],deck[i]);
        }
        return deck;
    }

    private static int[] BuildSplitHalfDeck(int[] basePerm,int half,int deckSeed,long cycle)
    {
        int n=basePerm.Length;
        var deck=new int[n];
        Array.Copy(basePerm,deck,n);
        ulong s0=((ulong)(uint)deckSeed<<32)^((ulong)cycle*2UL)^0x517CC1B727220A95UL;
        for(int i=half-1;i>0;i--)
        {
            int j=(int)(SplitMix64(ref s0)%(ulong)(i+1));
            (deck[i],deck[j])=(deck[j],deck[i]);
        }
        ulong s1=((ulong)(uint)deckSeed<<32)^((ulong)cycle*2UL+1UL)^0x9E3779B97F4A7C15UL;
        int secondLen=n-half;
        for(int i=secondLen-1;i>0;i--)
        {
            int j=(int)(SplitMix64(ref s1)%(ulong)(i+1));
            (deck[half+i],deck[half+j])=(deck[half+j],deck[half+i]);
        }
        return deck;
    }

    private static string[] SmallShuffledBlock(string[] terms,int turn,int deckSeed,int blockSize)
    {
        int n=terms.Length;
        int steps=turn%(n*8);
        ulong rngState=((ulong)(uint)deckSeed<<32)^0xD1B54A32D192ED03UL;
        var deck=new int[n];
        int cursor=n;
        var prevTurn=new int[blockSize];
        int prevLen=0;
        var curTurn=new int[blockSize];

        void Refill(int carriedLen)
        {
            for(int i=0;i<n;i++)deck[i]=i;
            for(int i=n-1;i>0;i--)
            {
                int j=(int)(SplitMix64(ref rngState)%(ulong)(i+1));
                (deck[i],deck[j])=(deck[j],deck[i]);
            }
            // Keep items from prevTurn + carried prefix out of the remainder of curTurn,
            // and keep carried prefix items out of the next full block after curTurn.
            int needNow=blockSize-carriedLen;
            var forbiddenNow=new HashSet<int>();
            for(int i=0;i<prevLen;i++)forbiddenNow.Add(prevTurn[i]);
            for(int i=0;i<carriedLen;i++)forbiddenNow.Add(curTurn[i]);
            for(int front=0;front<needNow && front<n;front++)
            {
                if(!forbiddenNow.Contains(deck[front]))continue;
                for(int cand=needNow;cand<n;cand++)
                {
                    if(!forbiddenNow.Contains(deck[cand]))
                    {
                        (deck[front],deck[cand])=(deck[cand],deck[front]);
                        break;
                    }
                }
            }
            if(carriedLen>0 && needNow+blockSize<n)
            {
                var carriedSet=new HashSet<int>();
                for(int i=0;i<carriedLen;i++)carriedSet.Add(curTurn[i]);
                for(int slot=needNow;slot<needNow+blockSize && slot<n;slot++)
                {
                    if(!carriedSet.Contains(deck[slot]))continue;
                    for(int cand=needNow+blockSize;cand<n;cand++)
                    {
                        if(!carriedSet.Contains(deck[cand]))
                        {
                            (deck[slot],deck[cand])=(deck[cand],deck[slot]);
                            break;
                        }
                    }
                }
            }
            cursor=0;
        }

        for(int step=0;step<=steps;step++)
        {
            int filled=0;
            while(filled<blockSize)
            {
                if(cursor>=n)Refill(filled);
                curTurn[filled++]=deck[cursor++];
            }
            Array.Copy(curTurn,prevTurn,blockSize);
            prevLen=blockSize;
        }
        var output=new string[blockSize];
        for(int i=0;i<blockSize;i++)output[i]=terms[curTurn[i]];
        return output;
    }

    private static readonly HashSet<string> EditionTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "explicit", "clean", "remaster", "remastered", "remastering",
        "album", "single", "radio", "edit", "version", "edition",
        "original", "standard", "deluxe", "super", "bonus", "track",
        "mono", "stereo", "dolby", "atmos", "sony", "360", "reality", "audio",
        "master", "mqa", "hi", "res", "hires", "lossless",
        "anniversary", "reissue", "special", "digital", "expanded", "complete",
        "explicitly", "censored", "uncensored", "cut", "greatest", "hits",
        "compilation", "collection", "soundtrack", "ost", "motion", "picture",
        "the", "of", "from", "film", "movie", "series"
    };

    private static readonly HashSet<string> EditionCues = new(StringComparer.OrdinalIgnoreCase)
    {
        "explicit", "clean", "remaster", "remastered", "remastering",
        "album", "single", "radio", "edit", "version", "edition",
        "original", "standard", "deluxe", "bonus", "mono", "stereo",
        "dolby", "atmos", "360", "master", "mqa", "hires", "lossless",
        "anniversary", "reissue", "greatest", "soundtrack", "ost"
    };

    private static readonly HashSet<string> DistinctVersionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "live", "unplugged", "mtv", "acoustic", "remix", "remixes", "demo", "demos",
        "instrumental", "extended", "dub", "club", "vip", "session", "sessions",
        "outtake", "outtakes", "alternate", "alt", "rehearsal", "boombox",
        "orchestral", "symphonic", "piano", "stripped", "cover", "karaoke",
        "rework", "mashup", "medley", "acapella", "slowed", "reverb", "sped",
        "mix", "bootleg", "soundcheck", "bbc", "peel", "concert", "tour",
        "nightcore", "8d"
    };

    private enum TagKind { Empty, Feature, EditionOnly, DistinctVersion, TitleContent }

    internal static string Words(string? text)
    {
        if(string.IsNullOrWhiteSpace(text))return "";
        string decomposed=text.Normalize(NormalizationForm.FormD);
        var sb=new StringBuilder(decomposed.Length);
        bool prevSpace=true;
        foreach(char c in decomposed)
        {
            if(CharUnicodeInfo.GetUnicodeCategory(c)==UnicodeCategory.NonSpacingMark)continue;
            if(c is '\'' or '\u2019' or '\u2018' or '`' or '\u02BB' or '\u02BC')continue;
            switch(c)
            {
                case '\u00DF': sb.Append("ss"); prevSpace=false; continue;
                case '\u00C6': case '\u00E6': sb.Append("ae"); prevSpace=false; continue;
                case '\u0152': case '\u0153': sb.Append("oe"); prevSpace=false; continue;
                case '\u00D8': case '\u00F8': sb.Append('o'); prevSpace=false; continue;
                case '\u0141': case '\u0142': sb.Append('l'); prevSpace=false; continue;
                case '\u00D0': case '\u00F0': case '\u0110': case '\u0111': sb.Append('d'); prevSpace=false; continue;
            }
            if(char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                prevSpace=false;
            }
            else if(!prevSpace)
            {
                sb.Append(' ');
                prevSpace=true;
            }
        }
        while(sb.Length>0 && sb[^1]==' ')sb.Length--;
        return sb.ToString();
    }

    private static bool IsYearOrOrdinal(string word)
    {
        if(word.Length==4 &&
           ((word[0]=='1' && word[1]=='9') || (word[0]=='2' && word[1]=='0')) &&
           char.IsAsciiDigit(word[2]) && char.IsAsciiDigit(word[3]))
            return true;
        if(word.Length is >=3 and <=5 &&
           (word.EndsWith("th",StringComparison.Ordinal) ||
            word.EndsWith("st",StringComparison.Ordinal) ||
            word.EndsWith("nd",StringComparison.Ordinal) ||
            word.EndsWith("rd",StringComparison.Ordinal)))
        {
            for(int i=0;i<word.Length-2;i++)
                if(!char.IsAsciiDigit(word[i]))return false;
            return true;
        }
        return false;
    }

    private static bool IsPureEditionWords(string[] words)
    {
        if(words.Length==0)return false;
        if(words.Length==1 && words[0].Length==4 && IsYearOrOrdinal(words[0]))return true;
        if(words.Length==2 && words[1]=="mix" &&
           words[0] is "original" or "album" or "radio" or "stereo" or "mono" or "master" or "remastered")
            return true;
        if(words[0]=="from" && words.Length>=2)
        {
            if(words[1] is "the" or "original")return true;
            foreach(var w in words)
                if(w is "soundtrack" or "ost" or "motion" or "picture" or "film" or "movie" or "series" or "album")
                    return true;
        }
        bool hasCue=false;
        foreach(var w in words)
        {
            if(EditionCues.Contains(w))hasCue=true;
            else if(!EditionTokens.Contains(w) && !IsYearOrOrdinal(w))return false;
        }
        return hasCue;
    }

    private static TagKind ClassifyTag(string rawTag,out string cleanedVersion)
    {
        cleanedVersion="";
        string norm=Words(rawTag);
        if(norm.Length==0)return TagKind.Empty;
        var words=norm.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if(words.Length==0)return TagKind.Empty;
        if(words[0] is "feat" or "ft" or "featuring" or "with")return TagKind.Feature;
        if(IsPureEditionWords(words))return TagKind.EditionOnly;

        var parts=rawTag.Split(['/','|'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var keptParts=new List<string>(parts.Length);
        bool sawDistinct=false;
        foreach(var part in parts)
        {
            string partNorm=Words(part);
            if(partNorm.Length==0)continue;
            var partWords=partNorm.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if(partWords.Length==0)continue;
            if(partWords[0] is "feat" or "ft" or "featuring" or "with")continue;
            if(IsPureEditionWords(partWords))continue;
            foreach(var pw in partWords)
            {
                if(DistinctVersionWords.Contains(pw)){sawDistinct=true;break;}
            }
            keptParts.Add(partNorm);
        }
        if(keptParts.Count==0)return TagKind.EditionOnly;
        if(sawDistinct)
        {
            cleanedVersion=string.Join(" ",keptParts);
            return TagKind.DistinctVersion;
        }
        return TagKind.TitleContent;
    }

    private static string CollapseSpaces(string raw)
    {
        var sb=new StringBuilder(raw.Length);
        bool prevSpace=true;
        foreach(char c in raw)
        {
            if(char.IsWhiteSpace(c))
            {
                if(!prevSpace){sb.Append(' ');prevSpace=true;}
            }
            else
            {
                sb.Append(c);
                prevSpace=false;
            }
        }
        while(sb.Length>0 && sb[^1]==' ')sb.Length--;
        return sb.ToString();
    }

    internal static (string BaseTitle,string DistinctVersion,bool IsAlternateCut) ParseTitleKey(string? rawTitle)
    {
        string input=(rawTitle??"").Replace('\u2013','-').Replace('\u2014','-').Trim();
        var distinctParts=new List<string>();
        void AddDistinct(string part)
        {
            if(string.IsNullOrEmpty(part))return;
            for(int i=0;i<distinctParts.Count;i++)
            {
                if(distinctParts[i]==part || distinctParts[i].Contains(part,StringComparison.Ordinal))return;
                if(part.Contains(distinctParts[i],StringComparison.Ordinal)){distinctParts[i]=part;return;}
            }
            distinctParts.Add(part);
        }

        // 1. Inspect (...) and [...] first so nested combos like "Song - Radio Edit (feat. X)"
        //    and "Song (feat. X) [2011 Remaster]" normalize cleanly.
        var rebuilt=new StringBuilder(input.Length);
        int pos=0;
        while(pos<input.Length)
        {
            char c=input[pos];
            if(c is '(' or '[')
            {
                char close=c=='('?')':']';
                int depth=1;
                int j=pos+1;
                while(j<input.Length && depth>0)
                {
                    if(input[j]==c)depth++;
                    else if(input[j]==close)depth--;
                    j++;
                }
                if(depth==0)
                {
                    string inner=input[(pos+1)..(j-1)];
                    var kind=ClassifyTag(inner,out string cleaned);
                    if(kind==TagKind.DistinctVersion)AddDistinct(cleaned);
                    else if(kind==TagKind.TitleContent)rebuilt.Append(' ').Append(inner).Append(' ');
                    pos=j;
                    continue;
                }
            }
            rebuilt.Append(c);
            pos++;
        }

        string title=CollapseSpaces(rebuilt.ToString()).TrimEnd(' ','-');

        // 2. Iteratively strip trailing " - ..." suffixes.
        while(true)
        {
            int dash=title.LastIndexOf(" - ",StringComparison.Ordinal);
            if(dash<=0)break;
            string suffix=title[(dash+3)..].Trim();
            var kind=ClassifyTag(suffix,out string cleaned);
            if(kind is TagKind.Feature or TagKind.EditionOnly or TagKind.Empty)
            {
                title=title[..dash].TrimEnd();
            }
            else if(kind==TagKind.DistinctVersion)
            {
                AddDistinct(cleaned);
                title=title[..dash].TrimEnd();
            }
            else break;
        }

        string baseNorm=Words(title);
        foreach(string featTok in new[]{" feat "," ft "," featuring "})
        {
            int idx=baseNorm.IndexOf(featTok,StringComparison.Ordinal);
            if(idx>0)baseNorm=baseNorm[..idx].TrimEnd();
        }
        if(baseNorm.Length==0)baseNorm=Words(rawTitle);
        string distinctVersion=distinctParts.Count>0 ? string.Join(" ",distinctParts) : "";
        return (baseNorm,distinctVersion,distinctVersion.Length>0);
    }

    private static readonly string[] ArtistSeparators =
    [
        ", ", ",", ";", " featuring ", " feat. ", " feat ", " ft. ", " ft ",
        " with ", " vs. ", " vs ", " & ", " x ", " \u00D7 ", " / "
    ];

    private static readonly string[] CreditFeatureSeparators =
    [
        " featuring ", " feat. ", " feat ", " ft. ", " ft "
    ];

    private static bool IsGenericArtist(string normArtist) =>
        normArtist.Length==0 || normArtist is "various artists" or "unknown artist" or "various" or "unknown";

    internal static string[] ExtractArtists(Track t)
    {
        var list=new List<string>(4);
        void AddParts(string raw,string[] separators)
        {
            if(string.IsNullOrWhiteSpace(raw))return;
            foreach(var seg in raw.Split(separators,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                string norm=Words(seg);
                if(norm.Length>0 && !list.Contains(norm,StringComparer.Ordinal))list.Add(norm);
            }
        }
        if(t.Credits is {Length:>0})
        {
            foreach(var c in t.Credits)AddParts(c.Name,CreditFeatureSeparators);
        }
        if(list.Count==0)AddParts(t.Artist,ArtistSeparators);
        return [..list];
    }

    private static string Artist(Track t)
    {
        var all=ExtractArtists(t);
        return all.Length>0 ? all[0] : "";
    }

    // Collapses editions, reissues, remasters, (feat.) and alternate cuts of the same song
    // so two versions of the same song never appear together in Recommended Tracks.
    internal static string RecordingKey(Track t)=>Artist(t)+"|"+ParseTitleKey(t.Title).BaseTitle;

    // Collapses edition/reissue/remaster/feat duplicates while preserving genuinely distinct
    // cuts (Acoustic / Live / Remix) when distinguishing editions.
    internal static string EditionKey(Track t)
    {
        var parsed=ParseTitleKey(t.Title);
        return parsed.DistinctVersion.Length>0
            ? Artist(t)+"|"+parsed.BaseTitle+"|"+parsed.DistinctVersion
            : Artist(t)+"|"+parsed.BaseTitle;
    }

    private sealed class SongTracker
    {
        private readonly HashSet<long> _ids=[];
        private readonly HashSet<string> _isrcs=new(StringComparer.Ordinal);
        private readonly HashSet<string> _keys=new(StringComparer.Ordinal);
        private readonly Dictionary<string,HashSet<string>> _artistsByTitle=new(StringComparer.Ordinal);

        public void Add(Track t)
        {
            var parsed=ParseTitleKey(t.Title);
            var artists=ExtractArtists(t);
            string primary=artists.Length>0 ? artists[0] : "";
            string key=primary+"|"+parsed.BaseTitle;
            Add(t,key,parsed.BaseTitle,artists);
        }

        public void Add(Track t,string key,string baseTitle,string[] artists)
        {
            if(t.Id>0)_ids.Add(t.Id);
            if(t.NormalizedIsrc.Length>0)_isrcs.Add(t.NormalizedIsrc);
            if(baseTitle.Length>0)
            {
                _keys.Add(key);
                if(!_artistsByTitle.TryGetValue(baseTitle,out var bucket))
                {
                    bucket=new HashSet<string>(StringComparer.Ordinal);
                    _artistsByTitle[baseTitle]=bucket;
                }
                foreach(var a in artists)
                    if(!IsGenericArtist(a))bucket.Add(a);
            }
        }

        public bool Contains(Track t,string key,string baseTitle,string[] artists)
        {
            if(t.Id>0 && _ids.Contains(t.Id))return true;
            if(t.NormalizedIsrc.Length>0 && _isrcs.Contains(t.NormalizedIsrc))return true;
            if(baseTitle.Length>0)
            {
                if(_keys.Contains(key))return true;
                if(_artistsByTitle.TryGetValue(baseTitle,out var bucket))
                {
                    foreach(var a in artists)
                        if(!IsGenericArtist(a) && bucket.Contains(a))return true;
                }
            }
            return false;
        }
    }

    private static int QualityRank(string? quality) => (quality??"").ToUpperInvariant() switch
    {
        "HI_RES_LOSSLESS" or "HIRES_LOSSLESS" or "HI_RES" => 3,
        "LOSSLESS" => 2,
        "HIGH" => 1,
        _ => 0
    };

    private static bool Imitation(string label)
    {
        string s=" "+Words(label)+" ";
        return s.Contains(" karaoke ") || s.Contains(" tribute to ") || s.Contains(" cover band ") ||
            s.Contains(" cover version ") || s.Contains(" in the style of ") || s.Contains(" originally performed ") ||
            s.Contains(" soundalike ") || s.Contains(" backing track ") || s.Contains(" sped up ") ||
            s.Contains(" slowed ") || s.Contains(" nightcore ") || s.Contains(" 8d audio ");
    }

    internal static Mix? PickPlaylist(string query,List<Mix> lists,HashSet<string> used,IReadOnlySet<string>? recent=null)
    {
        var words=Words(query).Split(' ',StringSplitOptions.RemoveEmptyEntries);
        int Score(Mix list,int rank)
        {
            string title=Words(list.Title);
            string full=" "+title+" ";
            int matches=words.Count(w=>full.Contains(" "+w+" ") ||
                (w.Length==3 && w.EndsWith('s') && full.Contains(" 19"+w+" ")) ||
                (w.Length==5 && w.EndsWith('s') && w.StartsWith("20",StringComparison.Ordinal) && full.Contains(" "+w[2..]+" ")));
            int count=list.Total switch { >= 15=>10, >0 and <5=>-16, _=>0 };
            int editorial=(list.IsEditorial || list.Curator.Equals("ONDA",StringComparison.OrdinalIgnoreCase))?14:0;
            int duplicateCut=full.Contains(" clean ") || full.Contains(" commentary ")?12:0;
            return 15*matches + (title==Words(query)?35:0) + count + editorial - 2*rank - duplicateCut;
        }
        // Never pick a placeholder mix or a spatial-only collection just
        // because it was in the first few search hits. Across refreshes,
        // prefer playlists not in recent while falling back cleanly when
        // only previously used playlists exist.
        var eligible=lists.Select((list,rank)=>(list,rank)).Where(x=>!used.Contains(x.list.Id) && !x.list.SpatialOnly &&
                !Imitation(x.list.Title) && !Words(x.list.Title).Contains("dolby atmos") &&
                !Words(x.list.Title).Contains("360 reality audio") && !Words(x.list.Title).EndsWith(" videos"))
            .OrderByDescending(x=>Score(x.list,x.rank)).Select(x=>x.list).ToList();
        if(eligible.Count==0)return null;
        if(recent is {Count:>0})
        {
            var fresh=eligible.FirstOrDefault(x=>!recent.Contains(x.Id));
            if(fresh!=null)return fresh;
        }
        return eligible[0];
    }

    private static bool Eligible(Track t)=>t.Id>0 && !t.SpatialOnly && !t.Unavailable &&
        (t.Seconds==0 || t.Seconds is >=90 and <=450) && t.Title.Trim().Length!=0 &&
        !Imitation(t.Title) && !Imitation(t.Artist) && !Imitation(t.Album);

    private sealed record Choice(Track Song,string Artist,string[] Artists,string BaseTitle,string Key,
        bool IsAlternateCut,int Source,int Rank,int Weight,int PrevRecency);

    private static int BeatDistance(int a,int b)
    {
        if(a<=0||b<=0)return 0;
        return Math.Min(Math.Abs(a-b),Math.Min(Math.Abs(a*2-b),Math.Abs(a-b*2)));
    }

    // Sources 0..3 follow the four mood queries. Sources 4 and 5 are
    // related tracks seeded from the first and third playlists respectively.
    internal static List<Track> Sequence(IReadOnlyList<List<Track>> sources,IEnumerable<Track> recent,
        IEnumerable<Track> previous,int limit=60,IReadOnlyList<Track>? queue=null)
    {
        if(limit<=0)return [];
        var history=recent.Take(100).ToList();
        var heard=new SongTracker();
        foreach(var t in history)heard.Add(t);

        // Track previously shown Recommended sets (up to 300 tracks, newest first)
        // by ID, ISRC, RecordingKey and collaborator-overlap so refreshes stay genuinely fresh.
        var prevList=previous.Take(300).ToList();
        var prevTracker=new SongTracker();
        var prevIdAge=new Dictionary<long,int>();
        var prevKeyAge=new Dictionary<string,int>(StringComparer.Ordinal);
        var prevIsrcAge=new Dictionary<string,int>(StringComparer.Ordinal);
        for(int idx=0;idx<prevList.Count;idx++)
        {
            var pt=prevList[idx];
            var pp=ParseTitleKey(pt.Title);
            var pa=ExtractArtists(pt);
            string pk=(pa.Length>0?pa[0]:"")+"|"+pp.BaseTitle;
            prevTracker.Add(pt,pk,pp.BaseTitle,pa);
            prevIdAge.TryAdd(pt.Id,idx);
            if(pp.BaseTitle.Length>0)prevKeyAge.TryAdd(pk,idx);
            if(pt.NormalizedIsrc.Length>0)prevIsrcAge.TryAdd(pt.NormalizedIsrc,idx);
        }

        var excluded=new SongTracker();
        if(queue!=null)
            foreach(var qt in queue)excluded.Add(qt);

        var pool=new List<Choice>();
        for(int source=0;source<sources.Count;source++)
        {
            int rank=0;
            foreach(var t in sources[source])
            {
                int position=rank++;
                if(!Eligible(t))continue;
                var parsed=ParseTitleKey(t.Title);
                var artists=ExtractArtists(t);
                string primary=artists.Length>0 ? artists[0] : "";
                string key=primary+"|"+parsed.BaseTitle;
                if(excluded.Contains(t,key,parsed.BaseTitle,artists))continue;
                // The catalog may omit popularity (or return 0). Preserve editorial
                // order for those rows instead of treating them as failures.
                int pop=t.Popularity==0 ? 46 : t.Popularity;
                int weight=pop-Math.Min(position,40)/5+(source<4?5:0)-(parsed.IsAlternateCut?10:0);
                int prevAge=-1;
                if(prevTracker.Contains(t,key,parsed.BaseTitle,artists))
                {
                    if(!prevIdAge.TryGetValue(t.Id,out prevAge) &&
                       (t.NormalizedIsrc.Length==0 || !prevIsrcAge.TryGetValue(t.NormalizedIsrc,out prevAge)) &&
                       !prevKeyAge.TryGetValue(key,out prevAge))
                        prevAge=0;
                }
                pool.Add(new(t,primary,artists,parsed.BaseTitle,key,parsed.IsAlternateCut,source,position,weight,prevAge));
            }
        }
        if(pool.Count==0)return [];

        // Deduplicate candidates across ID, ISRC, RecordingKey and collaborator-order overlap,
        // keeping the strongest canonical studio version for every song.
        var deduped=new List<Choice>(pool.Count);
        var seenPool=new SongTracker();
        foreach(var cand in pool
            .OrderByDescending(x=>x.Weight)
            .ThenBy(x=>x.IsAlternateCut?1:0)
            .ThenByDescending(x=>QualityRank(x.Song.Quality))
            .ThenByDescending(x=>x.Song.Explicit?1:0)
            .ThenBy(x=>x.Rank))
        {
            if(seenPool.Contains(cand.Song,cand.Key,cand.BaseTitle,cand.Artists))continue;
            seenPool.Add(cand.Song,cand.Key,cand.BaseTitle,cand.Artists);
            deduped.Add(cand);
        }

        // 3-tier freshness partitioning:
        //   Tier 0 (fresh):       never played recently AND never shown in recent refreshes
        //   Tier 1 (shownBefore): not played recently, shown in an earlier refresh (oldest first)
        //   Tier 2 (heardBefore): recently played
        var fresh=new List<Choice>(deduped.Count);
        var shownBefore=new List<Choice>();
        var heardBefore=new List<Choice>();
        foreach(var x in deduped)
        {
            if(heard.Contains(x.Song,x.Key,x.BaseTitle,x.Artists))
                heardBefore.Add(x with {Weight=x.Weight-180});
            else if(x.PrevRecency>=0)
                shownBefore.Add(x with {Weight=x.Weight-120});
            else
                fresh.Add(x);
        }

        List<Choice> distinct;
        if(queue!=null)
        {
            distinct=fresh;
        }
        else if(fresh.Count>=limit)
        {
            distinct=fresh;
            // Skip low-ranked filler only within fresh tracks so repeated tracks never displace fresh ones.
            foreach(int floor in new[]{65,55,45,30})
            {
                if(distinct.Count(x=>x.Song.Popularity>=floor)<limit)continue;
                distinct.RemoveAll(x=>x.Song.Popularity<floor);
                break;
            }
        }
        else
        {
            // Keep ALL fresh tracks first; backfill from least-recently-shown tracks if needed,
            // and only touch recently played tracks when fewer than min(limit, 20) songs remain.
            distinct=new List<Choice>(fresh);
            if(distinct.Count<limit && shownBefore.Count>0)
            {
                int need=limit-distinct.Count;
                distinct.AddRange(shownBefore.OrderByDescending(x=>x.PrevRecency).ThenByDescending(x=>x.Weight).Take(need));
            }
            if(distinct.Count<Math.Min(limit,20) && heardBefore.Count>0)
            {
                int need=limit-distinct.Count;
                distinct.AddRange(heardBefore.OrderByDescending(x=>x.Weight).Take(need));
            }
        }

        if(distinct.Count==0)return [];
        int wanted=Math.Min(limit,distinct.Count);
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

    internal static async Task<List<Track>[]> FetchAsync(MixerApi api,string[] terms,long[] seeds,int turn,CancellationToken ct,
        IReadOnlyCollection<string>? recentPlaylists=null,List<string>? usedPlaylistsOut=null)
    {
        List<Track>[] sources=[[],[],[],[],[],[]];
        if(!api.CanSearchCatalog)return sources;
        var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recentSet=recentPlaylists is {Count:>0}
            ? new HashSet<string>(recentPlaylists,StringComparer.OrdinalIgnoreCase)
            : null;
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
                if(PickPlaylist(terms[i],options[j],used,recentSet) is not {} pick)continue;
                used.Add(pick.Id);
                usedPlaylistsOut?.Add(pick.Id);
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
