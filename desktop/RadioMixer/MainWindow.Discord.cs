namespace RadioMixer;

public partial class MainWindow
{
    private void UpdateDiscordPresence()
    {
        if (_discordPresence is not { } rpc) return;
        if (!Store.Prefs.DiscordPresence || _shutting || _awaitingGame != null)
        {
            rpc.Update(null);
            return;
        }

        var track = DiscordNowPlaying();
        if (track == null && WaitingForDiscordTrack()) rpc.HoldForNextTrack();
        else rpc.Update(track);
    }

    private bool CanShareRadio(PlayState live) =>
        live.Tuned && !live.Paused && (!live.RequiresAuth || live.Authorized && _api.SignedIn) &&
        (live.FailedId == 0 || live.Id > 0 && live.FailedId != live.Id && live.FailedId != live.PendingId);

    private bool WaitingForDiscordTrack()
    {
        if (_link.Current is { } live)
            return CanShareRadio(live) && (live.Buffering || live.PendingId > 0 || live.Id == 0 || live.Id != _current?.Id);

        // The last audible track may still be playing during Spotify matching.
        // Never publish the selected row until its audio actually starts.
        return _loadingAudio != null || _player.IsFinishing ||
            (!_player.Open && (_resolvingSpotifyAudio != null || _playRequest != null ||
                _waitingForFirstPage is { IsCancellationRequested: false }));
    }

    private DiscordTrack? DiscordNowPlaying()
    {
        // The player can display the last selection even with no audio source.
        if (_shutting || _awaitingGame != null || _loadingAudio != null || _current is not { Id: > 0 } song)
            return null;

        string title = song.Title, artist = song.Artist, cover = song.Cover;
        long positionMs, durationMs;
        if (_link.Current is { } live)
        {
            // A station change may leave the previous track visible until the next poll.
            if (!CanShareRadio(live) || live.Buffering || live.PendingId > 0 || live.Id != song.Id)
                return null;

            if (!string.IsNullOrWhiteSpace(live.Title)) title = live.Title;
            else if (title == Loc.T("OnAirTrack")) return null;
            if (!string.IsNullOrWhiteSpace(live.Artist)) artist = live.Artist;
            if (live.Cover != cover && Guid.TryParseExact(live.Cover, "D", out var slug) && slug != Guid.Empty)
                cover = live.Cover;
            positionMs = live.PositionMs;
            durationMs = live.DurationMs;
        }
        else
        {
            if (!_player.Open || !_player.IsPlaying) return null;
            // Use the decoder clock even while the user is previewing a seek.
            positionMs = _player.Position;
            durationMs = _player.Duration;
        }

        if (durationMs <= 0) durationMs = song.Seconds * 1000L;
        if (durationMs <= 0 || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
            return null;

        return new DiscordTrack(song.Id, title, artist, song.Album, cover,
            Math.Clamp(positionMs, 0, durationMs) / 1000d, durationMs / 1000d);
    }
}
