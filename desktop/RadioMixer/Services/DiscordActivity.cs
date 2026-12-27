using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Services;

internal sealed record DiscordTrack(long Id, string Title, string Artist, string Album, string Cover,
    double PositionSeconds, double DurationSeconds);

internal static class DiscordActivity
{
    internal const string ClientId = "1582319521799082076";
#if RADIO_MIXER_PUBLIC_BUILD
    internal const string Logo = "";
#else
    internal static readonly string Logo = Endpoints.SiteOrigin.Length > 0
        ? Endpoints.SiteOrigin + "/assets/onda-1024-8cfeb86eebac.png"
        : "";
#endif

    // Raw desktop RPC v1 uses Unix seconds, like the original DiscordRpc.js.
    // The pair of timestamps lets Discord advance the bar without per-second updates.
    internal static byte[] Frame(DiscordTrack? track, DateTimeOffset now)
    {
        object? activity = null;
        // Keep the signed ID only for change detection. Local files use the
        // negative even namespace, distinct from unresolved provider tracks.
        if (track is { DurationSeconds: > 0, PositionSeconds: >= 0 } &&
            (track.Id > 0 || Track.IsLocalId(track.Id)) &&
            track.DurationSeconds <= long.MaxValue / 1000d && track.PositionSeconds < track.DurationSeconds)
        {
            string title = Display(track.Title), artist = Display(track.Artist), album = Display(track.Album);
            if (title.Length > 0 && artist.Length > 0)
            {
                var assets = new Dictionary<string, string>();
                // No local paths, account URLs or third-party catalog URLs.
                if (track.Id > 0 && Guid.TryParseExact(track.Cover, "D", out var id) && id != Guid.Empty &&
                    Endpoints.Protected is { Length: > 0 } coverBase)
                {
                    assets["large_image"] = $"{coverBase}/media/cover/{id:D}?size=640";
                }
                else if (!string.IsNullOrEmpty(Logo)) assets["large_image"] = Logo;
                if (album.Length != 0 && !album.Equals(title, StringComparison.OrdinalIgnoreCase))
                    assets["large_text"] = album;

                long start = now.ToUnixTimeSeconds() - (long)track.PositionSeconds;
                long end = start + (long)Math.Ceiling(track.DurationSeconds);
                activity = new
                {
                    type = 2,
                    // Use the registered app name ONDA in the member list. The card
                    // itself shows the current title and artist.
                    status_display_type = 0,
                    details = title,
                    state = artist,
                    timestamps = new { start, end },
                    assets,
                    instance = false
                };
            }
        }
        // Explicit null clears this process's activity on pause, stop and exit.
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            cmd = "SET_ACTIVITY",
            args = new { pid = Environment.ProcessId, activity },
            nonce = Guid.NewGuid().ToString("N")
        });
    }

    private static string Display(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var text = new StringBuilder(128);
        bool spacer = false;
        foreach (var rune in raw.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                spacer = text.Length != 0;
                continue;
            }
            if (text.Length + rune.Utf16SequenceLength + (spacer ? 1 : 0) > 128) break;
            if (spacer) text.Append(' ');
            text.Append(rune);
            spacer = false;
        }
        return text.ToString();
    }
}
