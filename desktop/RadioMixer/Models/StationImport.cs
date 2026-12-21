namespace RadioMixer.Models;

// Keep the source identity of each occurrence only for the lifetime of the
// import. The station still receives one playable track per catalog ID.
internal sealed record SkippedSong(int Position, string Title, string Artist, string Cover, int? KeptPosition)
{
    public string Number => Position.ToString(Loc.Culture);
    public string Reference => KeptPosition switch
    {
        null => "",
        0 => Loc.T("ImportAlreadyPresent"),
        int first => Loc.F("ImportDuplicateOf", first)
    };
    public string Description => string.Join("\n", new[] { Title, Artist, Reference }.Where(s => s.Length > 0));
}

internal sealed class StationImport
{
    internal List<Track> Songs { get; } = [];
    internal List<SkippedSong> Unavailable { get; } = [];
    internal List<SkippedSong> Duplicates { get; } = [];
    internal int Total => Songs.Count + Unavailable.Count + Duplicates.Count;
    internal bool HasSkipped => Unavailable.Count + Duplicates.Count > 0;

    internal static bool Playable(Track? song) => song is { Id: > 0, SpatialOnly: false, Unavailable: false };

    internal static StationImport FromTidal(IReadOnlyList<Track> occurrences) =>
        Build(occurrences, null, null);

    internal static StationImport FromSpotify(IReadOnlyList<SpotifyTrackInfo> original,
        IReadOnlyList<Track?> matches, IEnumerable<long>? destination = null)
    {
        // The resolver returns one slot per input, including a null for a
        // confirmed miss. Dropping nulls here would shift all following names.
        if (original.Count != matches.Count) throw new HumanError(Loc.T("PlaylistCheckIncompleteTryAgain"));
        return Build(matches, original, destination);
    }

    private static StationImport Build(IReadOnlyList<Track?> tracks, IReadOnlyList<SpotifyTrackInfo>? original,
        IEnumerable<long>? destination)
    {
        var result = new StationImport();
        var kept = new Dictionary<long, int>();
        if (destination != null)
            foreach (long id in destination) kept.TryAdd(id, 0);

        for (int i = 0; i < tracks.Count; i++)
        {
            var song = tracks[i];
            bool playable = Playable(song);
            if (playable && kept.TryAdd(song!.Id, i + 1))
            {
                result.Songs.Add(song);
                continue;
            }

            var source = original?[i];
            string title = !string.IsNullOrWhiteSpace(source?.Title) ? source.Title : song?.Title ?? "";
            string artist = !string.IsNullOrWhiteSpace(source?.Artist) ? source.Artist : song?.Artist ?? "";
            string art = Format.CoverKey(source?.CoverUrl);
            var skipped = new SkippedSong(i + 1,
                string.IsNullOrWhiteSpace(title) ? Loc.F("FallbackTrackName", i + 1) : title,
                artist, art.Length > 0 ? art : song?.Cover ?? "", playable ? kept[song!.Id] : null);
            (playable ? result.Duplicates : result.Unavailable).Add(skipped);
        }
        return result;
    }
}
