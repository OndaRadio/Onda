using System.Text.Json;
using RadioMixer.Models;

namespace RadioMixer.Services;

internal static class CatalogAvailability
{
    // Track.Parse has already unwrapped catalog album and playlist entries.
    // Only an explicit refusal applies to this recording in the current
    // catalogue. Neither flag says why playback is unavailable.
    internal static bool IsUnavailable(JsonElement track) =>
        track.Get("allowStreaming").ValueKind == JsonValueKind.False ||
        track.Get("streamReady").ValueKind == JsonValueKind.False;

    // Rendition compatibility is independent of the catalogue's permissions.
    // A stereo option, a future mode or missing metadata must remain eligible.
    internal static bool IsSpatialOnly(JsonElement track)
    {
        var modes = track.Get("audioModes");
        if (modes.ValueKind != JsonValueKind.Array || modes.GetArrayLength() == 0) return false;
        foreach (var mode in modes.EnumerateArray())
        {
            if (mode.ValueKind != JsonValueKind.String ||
                !(mode.ValueEquals("DOLBY_ATMOS"u8) || mode.ValueEquals("SONY_360RA"u8))) return false;
        }
        return true;
    }
}
