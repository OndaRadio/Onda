using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RadioMixer.Services;

/// Multi-field relevance engine for catalog and local search.
/// Handles accent/punctuation/symbol folding, "Artist Title" and "Title Artist"
/// queries, strict numeric boundaries ("Veleno 6" != "Veleno 69"), popularity
/// tie-breaking, and user-intent-aware demotion of karaoke/tribute/type-beat/
/// slowed/cover noise.
internal static partial class SearchRanking
{
    internal readonly record struct Score(int Tier, int TieScore);

    internal sealed class QueryContext
    {
        internal string Raw { get; }
        internal string Norm { get; }
        internal string Compact { get; }
        internal string[] Tokens { get; }
        internal HashSet<string> RequestedModifiers { get; }

        internal QueryContext(string raw)
        {
            Raw = raw?.Trim() ?? "";
            Norm = Normalize(Raw);
            Compact = StripSpaces(Norm);
            Tokens = Norm.Length == 0 ? [] : Norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            RequestedModifiers = ExtractRequestedModifiers(Norm);
        }

        internal bool WantsModifier(string modifier) => RequestedModifiers.Contains(modifier);
    }

    private static readonly (string Key, string[] Patterns)[] HeavySpamRules =
    [
        ("karaoke", ["karaoke"]),
        ("typebeat", ["type beat", "typebeat", "free beat", "instrumental beat"]),
        ("tribute", ["tribute to", "tribute band", "originally performed", "made famous by", "made famous", "in the style of", "soundalike"]),
        ("backing", ["backing track", "playback version", "minus one"]),
        ("ringtone", ["ringtone"]),
        ("lullaby", ["lullaby", "music box"]),
        ("8d", ["8d audio", "16d audio", "3d audio", "8d"]),
        ("cover", ["piano cover", "guitar cover", "violin cover", "vocal cover", "acoustic cover", "remix cover", "cover version", "cover band", "lofi cover", "lo fi cover"]),
        ("kidzbop", ["kidz bop", "chipmunk"]),
        ("bassboost", ["bass boosted"])
    ];

    private static readonly (string Key, string[] Patterns)[] VariantTagRules =
    [
        ("slowed", ["slowed", "slowed reverb", "slowed and reverb", "chopped", "screwed"]),
        ("spedup", ["sped up", "speed up", "nightcore"]),
        ("instrumental", ["instrumental"]),
        ("acapella", ["acapella", "a cappella"]),
        ("live", ["live", "unplugged", "in concert", "live at", "live from"]),
        ("acoustic", ["acoustic", "stripped"]),
        ("remix", ["remix", "rmx", "vip", "bootleg", "mashup", "club mix", "dub mix", "dub"]),
        ("extended", ["extended", "extended mix", "extended version"]),
        ("demo", ["demo", "commentary"]),
        ("orchestral", ["orchestral", "symphonic", "piano version"]),
        ("rebass", ["rebass", "re bass"]),
        ("cover", ["cover"]),
        ("karaoke", ["karaoke"]),
        ("tribute", ["tribute"]),
        ("8d", ["8d"])
    ];

    private static readonly (string Key, string[] QueryTriggers)[] UserIntentTriggers =
    [
        ("karaoke", ["karaoke"]),
        ("typebeat", ["type beat", "typebeat", "beat", "beats"]),
        ("tribute", ["tribute"]),
        ("backing", ["backing", "playback"]),
        ("ringtone", ["ringtone"]),
        ("lullaby", ["lullaby", "music box"]),
        ("8d", ["8d", "16d", "3d"]),
        ("cover", ["cover", "piano", "guitar", "violin"]),
        ("kidzbop", ["kidz bop", "chipmunk"]),
        ("bassboost", ["bass", "boosted", "rebass"]),
        ("slowed", ["slowed", "slow", "reverb", "chopped", "screwed"]),
        ("spedup", ["sped", "speed", "nightcore"]),
        ("instrumental", ["instrumental", "inst"]),
        ("acapella", ["acapella", "cappella"]),
        ("live", ["live", "unplugged", "concert"]),
        ("acoustic", ["acoustic", "stripped"]),
        ("remix", ["remix", "rmx", "vip", "bootleg", "mashup", "dub", "mix"]),
        ("extended", ["extended"]),
        ("demo", ["demo", "commentary"]),
        ("orchestral", ["orchestral", "symphonic", "piano"]),
        ("rebass", ["rebass", "re bass", "bass"])
    ];

    [GeneratedRegex(@"\s*(?:[\(\[](?:feat\.?|ft\.?|featuring|with)\b[^\)\]]*[\)\]]|(?:feat\.?|ft\.?|featuring)\s+[^-\(\[\|]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FeatRegex();

    [GeneratedRegex(@"\s*(?:[\(\[](?:\d{4}\s+)?(?:remaster(?:ed)?(?:\s+\d{4})?|single\s+version|album\s+version|explicit(?:\s+version)?|clean(?:\s+version)?|original\s+(?:mix|version)|bonus\s+track|radio\s+edit)[\)\]]|-\s*(?:\d{4}\s+)?remaster(?:ed)?(?:\s+\d{4})?.*$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BenignSuffixRegex();

    [GeneratedRegex(@"[\(\[]([^\)\]]+)[\)\]]", RegexOptions.CultureInvariant)]
    private static partial Regex BracketTagRegex();

    internal static QueryContext Prepare(string? term) => new(term ?? "");

    internal static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string decomposed = raw.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length + 8);
        bool lastSpace = true;

        void AppendSpace()
        {
            if (!lastSpace)
            {
                sb.Append(' ');
                lastSpace = true;
            }
        }

        for (int i = 0; i < decomposed.Length; i++)
        {
            char c = decomposed[i];
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;

            // Remove apostrophes/backticks without splitting words ("don't" -> "dont").
            if (c is '\'' or '\u2019' or '\u2018' or '`' or '\u00B4')
                continue;

            // Normalize '&' to " and " so "Gin & Juice" and "Gin and Juice" match identically.
            if (c == '&')
            {
                AppendSpace();
                sb.Append("and ");
                lastSpace = true;
                continue;
            }

            // Fold stylistic '$' adjacent to letters ("$uicideboy$" -> "suicideboys", "A$AP" -> "asap").
            if (c == '$')
            {
                bool prevLetter = i > 0 && char.IsLetter(decomposed[i - 1]);
                bool nextLetter = i + 1 < decomposed.Length && char.IsLetter(decomposed[i + 1]);
                if (prevLetter || nextLetter)
                {
                    sb.Append('s');
                    lastSpace = false;
                    continue;
                }
            }

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                lastSpace = false;
            }
            else
            {
                AppendSpace();
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    private static string StripSpaces(string normalized)
    {
        if (normalized.IndexOf(' ') < 0) return normalized;
        var sb = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
            if (c != ' ') sb.Append(c);
        return sb.ToString();
    }

    private static string[] SplitTokens(string normalized) =>
        normalized.Length == 0 ? [] : normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static HashSet<string> ExtractRequestedModifiers(string normQuery)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (normQuery.Length == 0) return set;
        foreach (var (key, triggers) in UserIntentTriggers)
        {
            foreach (var t in triggers)
            {
                if (ContainsPhrase(normQuery, t))
                {
                    set.Add(key);
                    break;
                }
            }
        }
        return set;
    }

    internal static string ExtractBaseTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        string stripped = FeatRegex().Replace(title, " ");
        stripped = BenignSuffixRegex().Replace(stripped, " ").Trim();
        return stripped.Length > 0 ? stripped : title.Trim();
    }

    internal static bool IsExactTitleMatch(string? title, string? term)
    {
        var q = Prepare(term);
        if (q.Norm.Length == 0) return true;
        string normTitle = Normalize(title);
        return normTitle == q.Norm || (q.Compact.Length >= 4 && StripSpaces(normTitle) == q.Compact);
    }

    internal static bool IsPrefixRespectingNumbers(string haystack, string needle)
    {
        if (needle.Length == 0) return true;
        if (!haystack.StartsWith(needle, StringComparison.Ordinal)) return false;
        if (char.IsDigit(needle[^1]) && haystack.Length > needle.Length && char.IsDigit(haystack[needle.Length]))
            return false;
        return true;
    }

    internal static bool ContainsRespectingNumbers(string haystack, string needle)
    {
        if (needle.Length == 0) return true;
        int start = 0;
        while (start <= haystack.Length - needle.Length)
        {
            int idx = haystack.IndexOf(needle, start, StringComparison.Ordinal);
            if (idx < 0) return false;
            bool leftDigitClash = char.IsDigit(needle[0]) && idx > 0 && char.IsDigit(haystack[idx - 1]);
            bool rightDigitClash = char.IsDigit(needle[^1]) && idx + needle.Length < haystack.Length &&
                char.IsDigit(haystack[idx + needle.Length]);
            if (!leftDigitClash && !rightDigitClash) return true;
            start = idx + 1;
        }
        return false;
    }

    private static bool ContainsPhrase(string haystack, string phrase)
    {
        if (haystack.Length < phrase.Length || phrase.Length == 0) return false;
        int start = 0;
        while (start <= haystack.Length - phrase.Length)
        {
            int idx = haystack.IndexOf(phrase, start, StringComparison.Ordinal);
            if (idx < 0) return false;
            bool leftOk = idx == 0 || haystack[idx - 1] == ' ';
            int end = idx + phrase.Length;
            bool rightOk = end == haystack.Length || haystack[end] == ' ';
            if (leftOk && rightOk) return true;
            start = idx + 1;
        }
        return false;
    }

    /// 0 = no match, 1 = prefix match (number-safe), 2 = exact token match.
    private static int TokenMatchQuality(string[] fieldTokens, string queryToken)
    {
        int best = 0;
        foreach (var ft in fieldTokens)
        {
            if (ft == queryToken) return 2;
            if (queryToken.Length >= 2 && IsPrefixRespectingNumbers(ft, queryToken))
                best = 1;
        }
        return best;
    }

    private static bool TokenMatchesAnySubstring(string fieldNorm, string queryToken) =>
        queryToken.Length >= 3 && ContainsRespectingNumbers(fieldNorm, queryToken);

    internal static bool MatchesTrackQuery(Track track, QueryContext q)
    {
        if (q.Tokens.Length == 0) return true;
        string normTitle = Normalize(track.Title);
        string normArtist = Normalize(track.Artist);
        string normAlbum = Normalize(track.Album);
        string normVersion = Normalize(track.Version);
        foreach (var token in q.Tokens)
        {
            if (ContainsRespectingNumbers(normTitle, token) ||
                ContainsRespectingNumbers(normArtist, token) ||
                ContainsRespectingNumbers(normAlbum, token) ||
                (normVersion.Length > 0 && ContainsRespectingNumbers(normVersion, token)))
                continue;
            return false;
        }
        return true;
    }

    internal static bool MatchesAlbumField(Track track, QueryContext q)
    {
        if (track.AlbumId <= 0 || q.Norm.Length == 0) return false;
        string normAlbum = Normalize(track.Album);
        string normArtist = Normalize(track.Artist);
        return ContainsRespectingNumbers(normAlbum, q.Norm) || ContainsRespectingNumbers(normArtist, q.Norm);
    }

    private static string ExtractVariantText(string rawTitle, string rawVersion)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(rawVersion))
        {
            sb.Append(Normalize(rawVersion));
        }
        foreach (Match m in BracketTagRegex().Matches(rawTitle))
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(Normalize(m.Groups[1].Value));
        }
        int dash = rawTitle.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && dash + 3 < rawTitle.Length)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(Normalize(rawTitle[(dash + 3)..]));
        }
        return sb.ToString();
    }

    internal static int ClassifyVersionPenalty(QueryContext q, string rawTitle, string rawVersion, string rawArtist, string rawAlbum)
    {
        string normTitle = Normalize(rawTitle);
        string normArtist = Normalize(rawArtist);
        string normAlbum = Normalize(rawAlbum);
        string variantText = ExtractVariantText(rawTitle, rawVersion);

        // 1. Heavy spam/imitation detection across title, version, artist, album.
        foreach (var (key, patterns) in HeavySpamRules)
        {
            if (q.WantsModifier(key)) continue;
            foreach (var p in patterns)
            {
                if (ContainsPhrase(normTitle, p) ||
                    ContainsPhrase(variantText, p) ||
                    ContainsPhrase(normArtist, p) ||
                    ContainsPhrase(normAlbum, p))
                    return 2;
            }
        }

        // Single-word karaoke/tribute anywhere in artist or album is always imitation spam.
        if (!q.WantsModifier("karaoke") && (ContainsPhrase(normArtist, "karaoke") || ContainsPhrase(normAlbum, "karaoke")))
            return 2;
        if (!q.WantsModifier("tribute") && (ContainsPhrase(normArtist, "tribute") || ContainsPhrase(normAlbum, "tribute")))
            return 2;

        // 2. Alternate version markers ONLY in explicit version field or bracketed/dashed suffix
        //    (avoids penalizing real titles like "Live Forever" or "Cover Me Up").
        if (variantText.Length > 0)
        {
            foreach (var (key, patterns) in VariantTagRules)
            {
                if (q.WantsModifier(key)) continue;
                foreach (var p in patterns)
                {
                    if (ContainsPhrase(variantText, p))
                        return key is "karaoke" or "tribute" ? 2 : 1;
                }
            }
        }

        return 0;
    }

    internal static bool IsExactArtistOnTrack(QueryContext q, Track track)
    {
        if (q.Norm.Length == 0) return false;
        string normArtist = Normalize(track.Artist);
        if (normArtist == q.Norm || (q.Compact.Length >= 4 && StripSpaces(normArtist) == q.Compact))
            return true;
        foreach (var a in track.Artists())
        {
            string c = Normalize(a.Name);
            if (c == q.Norm || (q.Compact.Length >= 4 && StripSpaces(c) == q.Compact))
                return true;
        }
        return false;
    }

    internal static Score ScoreTrack(QueryContext q, Track track, int providerIndex, bool hasStrongExactArtistHits = false)
    {
        if (q.Norm.Length == 0) return new(0, track.Popularity * 20 - providerIndex);

        string normTitle = Normalize(track.Title);
        string normBase = Normalize(ExtractBaseTitle(track.Title));
        string normArtist = Normalize(track.Artist);
        string normAlbum = Normalize(track.Album);
        string normVersion = Normalize(track.Version);
        string[] titleTokens = SplitTokens(normTitle);
        string[] baseTitleTokens = normBase == normTitle ? titleTokens : SplitTokens(normBase);
        string[] versionTokens = SplitTokens(normVersion);
        string[] artistTokens = SplitTokens(normArtist);
        string[] albumTokens = SplitTokens(normAlbum);

        var creditNorms = new List<string>(4);
        foreach (var a in track.Artists())
        {
            string cn = Normalize(a.Name);
            if (cn.Length > 0 && !creditNorms.Contains(cn)) creditNorms.Add(cn);
        }

        int penalty = ClassifyVersionPenalty(q, track.Title, track.Version, track.Artist, track.Album);
        int pop = Math.Clamp(track.Popularity, 0, 100);
        int orderNudge = Math.Max(0, 60 - providerIndex) * 4;

        bool exactRawTitle = normTitle == q.Norm || (q.Compact.Length >= 4 && StripSpaces(normTitle) == q.Compact);
        bool exactBaseTitle = exactRawTitle || normBase == q.Norm || (q.Compact.Length >= 4 && StripSpaces(normBase) == q.Compact);
        bool exactLeadArtist = creditNorms.Count > 0 &&
            (creditNorms[0] == q.Norm || (q.Compact.Length >= 4 && StripSpaces(creditNorms[0]) == q.Compact));
        bool exactAnyArtist = exactLeadArtist || normArtist == q.Norm ||
            creditNorms.Any(c => c == q.Norm || (q.Compact.Length >= 4 && StripSpaces(c) == q.Compact));

        bool exactArtistTitle = false;
        if (!exactBaseTitle && q.Tokens.Length >= 2)
        {
            bool CheckPair(string a, string t) =>
                a.Length > 0 && t.Length > 0 &&
                (q.Norm == a + " " + t || q.Norm == t + " " + a ||
                 (q.Compact.Length >= 6 && (q.Compact == StripSpaces(a) + StripSpaces(t) || q.Compact == StripSpaces(t) + StripSpaces(a))));

            if (CheckPair(normArtist, normBase) || CheckPair(normArtist, normTitle))
                exactArtistTitle = true;
            else
            {
                foreach (var c in creditNorms)
                {
                    if (CheckPair(c, normBase) || CheckPair(c, normTitle))
                    {
                        exactArtistTitle = true;
                        break;
                    }
                }
            }
        }

        int titleExactHits = 0, titlePrefixHits = 0, artistHits = 0, anyHits = 0;
        int titleOrVersionHits = 0;
        bool allInTitle = true, allInArtist = true, allInTitleArtist = true, allInAny = true;
        foreach (var qt in q.Tokens)
        {
            int tq = TokenMatchQuality(titleTokens, qt);
            int vq = versionTokens.Length > 0 ? TokenMatchQuality(versionTokens, qt) : 0;
            int aq = TokenMatchQuality(artistTokens, qt);
            int alq = TokenMatchQuality(albumTokens, qt);

            int bestTitle = Math.Max(tq, vq);
            if (tq == 2) titleExactHits++;
            else if (tq == 1) titlePrefixHits++;
            if (bestTitle > 0) titleOrVersionHits++;
            if (aq > 0) artistHits++;

            if (bestTitle == 0) allInTitle = false;
            if (aq == 0) allInArtist = false;
            if (bestTitle == 0 && aq == 0) allInTitleArtist = false;

            bool matchedAny = bestTitle > 0 || aq > 0 || alq > 0 ||
                TokenMatchesAnySubstring(normTitle, qt) ||
                TokenMatchesAnySubstring(normArtist, qt) ||
                TokenMatchesAnySubstring(normAlbum, qt);
            if (matchedAny) anyHits++;
            else allInAny = false;
        }

        bool titlePrefix = IsPrefixRespectingNumbers(normTitle, q.Norm) || IsPrefixRespectingNumbers(normBase, q.Norm);
        bool artistPrefix = IsPrefixRespectingNumbers(normArtist, q.Norm) ||
            creditNorms.Any(c => IsPrefixRespectingNumbers(c, q.Norm));
        bool titleSubstring = q.Norm.Length >= 3 && ContainsRespectingNumbers(normTitle, q.Norm);

        // Did the query cover every word of the song's base title while also naming its artist?
        bool fullBaseTitleCovered = baseTitleTokens.Length > 0 &&
            baseTitleTokens.All(bt => q.Tokens.Any(qt => bt == qt || (qt.Length >= 2 && IsPrefixRespectingNumbers(bt, qt))));
        bool fullLeadArtistCovered = creditNorms.Count > 0 &&
            SplitTokens(creditNorms[0]).All(at => q.Tokens.Any(qt => at == qt || (qt.Length >= 2 && IsPrefixRespectingNumbers(at, qt))));

        int baseTier;
        int tieScore;

        if (exactArtistTitle)
        {
            baseTier = 0;
            tieScore = 10_000 + pop * 45 + (exactRawTitle ? 150 : 0) + (string.IsNullOrEmpty(track.Version) ? 100 : 0) + orderNudge;
        }
        else if (exactBaseTitle)
        {
            // When searching an artist name (e.g. "The Weeknd"), do not let an obscure
            // low-popularity track titled "The Weeknd" by a stranger outrank the real artist's hits.
            bool lowPopCollision = hasStrongExactArtistHits && !exactAnyArtist && pop < 20;
            baseTier = lowPopCollision ? 2 : 0;
            tieScore = 8_500 + pop * 45 + (exactRawTitle ? 300 : 0) + (exactAnyArtist ? 200 : 0) +
                (string.IsNullOrEmpty(track.Version) ? 120 : 0) + orderNudge;
        }
        else if (allInTitleArtist && titleOrVersionHits > 0 && artistHits > 0)
        {
            // Strong multi-word "Artist Title" / "Title Artist" match (e.g. "evil pimp gangsta", "sfera rockstar").
            baseTier = (fullBaseTitleCovered && fullLeadArtistCovered) ? 0 : 1;
            tieScore = 7_500 + (fullBaseTitleCovered ? 900 : 0) + (fullLeadArtistCovered ? 700 : 0) +
                titleExactHits * 160 + pop * 40 + (string.IsNullOrEmpty(track.Version) ? 100 : 0) + orderNudge;
        }
        else if (exactAnyArtist)
        {
            // Exact artist search: surface the artist's most popular official songs first.
            baseTier = 1;
            tieScore = 6_800 + pop * 50 + (exactLeadArtist ? 400 : 0) +
                (string.IsNullOrEmpty(track.Version) ? 120 : 0) + orderNudge;
        }
        else if (titlePrefix || allInTitle)
        {
            baseTier = 1;
            tieScore = 5_500 + (titlePrefix ? 600 : 0) + titleExactHits * 150 + titlePrefixHits * 80 +
                pop * 35 + (string.IsNullOrEmpty(track.Version) ? 100 : 0) + orderNudge;
        }
        else if (allInArtist || artistPrefix)
        {
            baseTier = 2;
            tieScore = 4_500 + (artistPrefix ? 500 : 0) + pop * 40 +
                (string.IsNullOrEmpty(track.Version) ? 80 : 0) + orderNudge;
        }
        else if (allInAny)
        {
            baseTier = 2;
            tieScore = 3_800 + titleOrVersionHits * 120 + artistHits * 100 + pop * 30 + orderNudge;
        }
        else if (titleSubstring)
        {
            baseTier = 2;
            tieScore = 3_200 + pop * 30 + orderNudge;
        }
        else
        {
            baseTier = 3;
            tieScore = anyHits * 350 + pop * 25 + orderNudge;
        }

        // Apply version/spam penalty while preserving ordering within penalized buckets.
        int finalTier = penalty switch
        {
            2 => baseTier <= 1 ? 5 : 6,
            1 => baseTier switch { 0 => 1, 1 => 2, _ => 4 },
            _ => baseTier
        };
        if (penalty == 1) tieScore -= 2_000;
        else if (penalty == 2) tieScore -= 5_000;

        return new(finalTier, tieScore);
    }

    internal static Score ScoreArtist(QueryContext q, SearchArtist artist, int providerIndex)
    {
        if (q.Norm.Length == 0) return new(0, artist.Popularity * 20 - providerIndex);
        string norm = Normalize(artist.Credit.Name);
        int pop = Math.Clamp(artist.Popularity, 0, 100);
        int orderNudge = Math.Max(0, 40 - providerIndex) * 5;

        bool spamArtist =
            (!q.WantsModifier("karaoke") && ContainsPhrase(norm, "karaoke")) ||
            (!q.WantsModifier("tribute") && ContainsPhrase(norm, "tribute")) ||
            (!q.WantsModifier("lullaby") && ContainsPhrase(norm, "lullaby")) ||
            (!q.WantsModifier("ringtone") && ContainsPhrase(norm, "ringtone")) ||
            (!q.WantsModifier("typebeat") && ContainsPhrase(norm, "type beat"));
        if (spamArtist) return new(5, pop * 10 + orderNudge);

        if (norm == q.Norm || (q.Compact.Length >= 4 && StripSpaces(norm) == q.Compact))
            return new(0, 10_000 + pop * 55 + orderNudge);

        if (IsPrefixRespectingNumbers(norm, q.Norm))
            return new(1, 7_500 + pop * 45 + orderNudge);

        string[] tokens = SplitTokens(norm);
        if (q.Tokens.Length > 0 && q.Tokens.All(qt => TokenMatchQuality(tokens, qt) > 0))
            return new(1, 6_500 + pop * 40 + orderNudge);

        // Query starts with this artist name ("evil pimp gangsta music" -> artist "Evil Pimp").
        if (norm.Length >= 3 && IsPrefixRespectingNumbers(q.Norm, norm + " "))
            return new(2, 5_500 + pop * 40 + orderNudge);

        if (q.Norm.Length >= 3 && ContainsRespectingNumbers(norm, q.Norm))
            return new(2, 4_000 + pop * 35 + orderNudge);

        int hits = q.Tokens.Count(qt => TokenMatchQuality(tokens, qt) > 0);
        return new(hits > 0 ? 3 : 4, hits * 400 + pop * 30 + orderNudge);
    }

    internal static Score ScoreAlbum(QueryContext q, Mix album, long checkedAlbumId, int providerIndex)
    {
        if (q.Norm.Length == 0) return new(0, album.Popularity * 20 - providerIndex);

        string normTitle = Normalize(album.Title);
        string normBase = Normalize(ExtractBaseTitle(album.Title));
        string artistName = album.AlbumArtist?.Name ?? album.Description;
        string normArtist = Normalize(artistName);
        int pop = Math.Clamp(album.Popularity, 0, 100);
        int orderNudge = Math.Max(0, 40 - providerIndex) * 5;
        int penalty = ClassifyVersionPenalty(q, album.Title, "", artistName, album.Title);

        bool isParent = checkedAlbumId > 0 && album.Id == checkedAlbumId.ToString(CultureInfo.InvariantCulture);
        bool exactTitle = normTitle == q.Norm || normBase == q.Norm ||
            (q.Compact.Length >= 4 && StripSpaces(normTitle) == q.Compact);
        bool exactArtist = normArtist.Length > 0 &&
            (normArtist == q.Norm || (q.Compact.Length >= 4 && StripSpaces(normArtist) == q.Compact));
        bool exactArtistTitle = normArtist.Length > 0 && normBase.Length > 0 &&
            (q.Norm == normArtist + " " + normBase || q.Norm == normBase + " " + normArtist ||
             q.Norm == normArtist + " " + normTitle || q.Norm == normTitle + " " + normArtist);

        string[] titleTokens = SplitTokens(normTitle);
        string[] artistTokens = SplitTokens(normArtist);
        int titleHits = 0, artistHits = 0;
        bool allTitle = true, allTitleArtist = true;
        foreach (var qt in q.Tokens)
        {
            int tq = TokenMatchQuality(titleTokens, qt);
            int aq = TokenMatchQuality(artistTokens, qt);
            if (tq > 0) titleHits++;
            if (aq > 0) artistHits++;
            if (tq == 0) allTitle = false;
            if (tq == 0 && aq == 0) allTitleArtist = false;
        }

        int baseTier;
        int tieScore;
        if (isParent)
        {
            baseTier = exactTitle ? 0 : 1;
            tieScore = 9_200 + pop * 40 + orderNudge;
        }
        else if (exactArtistTitle || exactTitle)
        {
            baseTier = 0;
            tieScore = (exactArtistTitle ? 9_500 : 8_800) + pop * 40 + orderNudge;
        }
        else if (allTitleArtist && titleHits > 0 && artistHits > 0)
        {
            baseTier = 1;
            tieScore = 7_200 + pop * 35 + orderNudge;
        }
        else if (exactArtist)
        {
            baseTier = 1;
            tieScore = 6_600 + pop * 45 + orderNudge;
        }
        else if (IsPrefixRespectingNumbers(normTitle, q.Norm) || allTitle)
        {
            baseTier = 1;
            tieScore = 5_800 + pop * 35 + orderNudge;
        }
        else if (normArtist.Length > 0 && IsPrefixRespectingNumbers(normArtist, q.Norm))
        {
            baseTier = 2;
            tieScore = 4_600 + pop * 35 + orderNudge;
        }
        else if (q.Norm.Length >= 3 && ContainsRespectingNumbers(normTitle, q.Norm))
        {
            baseTier = 2;
            tieScore = 3_800 + pop * 30 + orderNudge;
        }
        else if (normTitle.Length >= 3 && IsPrefixRespectingNumbers(q.Norm, normTitle + " "))
        {
            baseTier = 2;
            tieScore = 3_400 + pop * 30 + orderNudge;
        }
        else
        {
            baseTier = 3;
            tieScore = (titleHits + artistHits) * 300 + pop * 25 + orderNudge;
        }

        if (isParent) return new(baseTier, tieScore);
        int finalTier = penalty switch
        {
            2 => 5,
            1 => baseTier == 0 ? 1 : baseTier + 1,
            _ => baseTier
        };
        return new(finalTier, tieScore - penalty * 1_500);
    }

    internal static Score ScorePlaylist(QueryContext q, Mix playlist, int providerIndex)
    {
        if (q.Norm.Length == 0) return new(0, -providerIndex);
        string norm = Normalize(playlist.Title);
        int orderNudge = Math.Max(0, 60 - providerIndex) * 5;
        int editorialBoost = playlist.IsEditorial ? 250 : 0;

        if (norm == q.Norm || (q.Compact.Length >= 4 && StripSpaces(norm) == q.Compact))
            return new(0, 9_000 + editorialBoost + orderNudge);

        if (IsPrefixRespectingNumbers(norm, q.Norm))
            return new(1, 7_000 + editorialBoost + orderNudge);

        string[] tokens = SplitTokens(norm);
        bool allTokens = q.Tokens.Length > 0 && q.Tokens.All(qt => TokenMatchQuality(tokens, qt) > 0);
        if (allTokens)
            return new(1, 6_200 + editorialBoost + orderNudge);

        if (q.Norm.Length >= 3 && ContainsRespectingNumbers(norm, q.Norm))
        {
            // Keep curated/public playlists matching the wording near top in provider order.
            int tier = playlist.Kind == ListKind.PublicPlaylist ? 1 : 2;
            return new(tier, 5_000 + editorialBoost + orderNudge);
        }

        if (norm.Length >= 3 && IsPrefixRespectingNumbers(q.Norm, norm + " "))
            return new(2, 3_500 + editorialBoost + orderNudge);

        return new(3, editorialBoost + orderNudge);
    }

    /// Sort helper for catalog + local track lists while respecting batch boundaries
    /// so infinite scroll never reshuffles already-scrolled pages.
    internal static List<Track> RankTracks(QueryContext q, IReadOnlyList<(Track Song, int Batch, int Index)> items)
    {
        if (items.Count <= 1) return items.Select(x => x.Song).ToList();

        bool hasStrongExactArtistHits = false;
        if (q.Norm.Length >= 2)
        {
            foreach (var item in items)
            {
                if (item.Batch == 0 && item.Song.Popularity >= 40 && IsExactArtistOnTrack(q, item.Song))
                {
                    hasStrongExactArtistHits = true;
                    break;
                }
            }
        }

        var scored = new (Track Song, int Batch, Score Score, int Index)[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            scored[i] = (entry.Song, entry.Batch, ScoreTrack(q, entry.Song, entry.Index, hasStrongExactArtistHits), entry.Index);
        }

        Array.Sort(scored, static (a, b) =>
        {
            int c = a.Batch.CompareTo(b.Batch);
            if (c != 0) return c;
            c = a.Score.Tier.CompareTo(b.Score.Tier);
            if (c != 0) return c;
            c = b.Score.TieScore.CompareTo(a.Score.TieScore);
            if (c != 0) return c;
            return a.Index.CompareTo(b.Index);
        });

        var result = new List<Track>(scored.Length);
        for (int i = 0; i < scored.Length; i++) result.Add(scored[i].Song);
        return result;
    }
}
