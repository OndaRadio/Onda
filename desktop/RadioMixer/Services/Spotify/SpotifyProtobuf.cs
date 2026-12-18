using System.Buffers.Binary;
using System.Text;

namespace RadioMixer.Services.Spotify;

/// Decoded batch result for spotify.extendedmetadata.BatchedExtensionResponse (TRACK_V4).
internal sealed record BatchedTrackMetadataResult(
    Dictionary<string, SpotifyTrackInfo> Tracks,
    Dictionary<string, string> CanonicalRedirects,
    HashSet<string> TransientFailedUris,
    bool HasProviderTransientError = false);

/// Zero-dependency Protobuf wire codec for Spotify 2026 desktop endpoints:
/// - ClientTokenRequest / ClientTokenResponse (spotify.clienttoken.http.v0 + connectivity.proto)
/// - BatchedEntityRequest / BatchedExtensionResponse + spotify.metadata.Track (extended_metadata.proto + metadata.proto)
/// - Collection WriteRequest (spotify.collection.proto.v2 / collection2v2.proto)
internal static class SpotifyProtobuf
{
    private const string Base62Alphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";

    internal const int ExtensionKindTrackV4 = 10;
    private const int MaxResponsePayloadBytes = 16 * 1024 * 1024;
    private const int MaxEntriesPerArray = 500;
    private const int MaxImagesPerAlbum = 32;
    private const int MaxArtistsPerTrack = 8;
    private const int MaxStringFieldBytes = 65_536;
    private const ulong MaxProtoFieldNumber = 0x1FFF_FFFFUL;

    internal static string GidToBase62(ReadOnlySpan<byte> gid)
    {
        if (gid.Length != 16) return "";
        UInt128 value = BinaryPrimitives.ReadUInt128BigEndian(gid);
        Span<char> chars = stackalloc char[22];
        for (int i = 21; i >= 0; i--)
        {
            chars[i] = Base62Alphabet[(int)(value % 62)];
            value /= 62;
        }
        return new string(chars);
    }

    internal static byte[]? Base62ToGid(string? base62)
    {
        if (string.IsNullOrEmpty(base62) || base62.Length != 22) return null;
        UInt128 value = 0;
        for (int i = 0; i < 22; i++)
        {
            char c = base62[i];
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'z' => c - 'a' + 10,
                >= 'A' and <= 'Z' => c - 'A' + 36,
                _ => -1
            };
            if (digit < 0) return null;
            if (value > (UInt128.MaxValue - (uint)digit) / 62) return null;
            value = value * 62 + (uint)digit;
        }
        byte[] raw = new byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(raw, value);
        return raw;
    }

    internal static int DecodeZigZag32(ulong raw)
    {
        uint v = (uint)raw;
        return (int)((v >> 1) ^ (uint)-(int)(v & 1));
    }

    /// Encodes spotify.clienttoken.http.v0.ClientTokenRequest with Win32 desktop platform data.
    /// Wire tags verified against librespot protocol/proto/spotify/clienttoken/v0/clienttoken_http.proto
    /// and protocol/proto/connectivity.proto.
    internal static byte[] EncodeClientTokenRequest(
        string clientVersion,
        string clientId,
        string deviceId,
        int osVersion = 10,
        int osBuild = 22631)
    {
        // NativeDesktopWindowsData (connectivity.proto)
        using var win = new ProtoWriter();
        win.WriteInt32(1, osVersion);          // os_version
        win.WriteInt32(3, osBuild);            // os_build
        win.WriteInt32(4, 2);                  // platform_id = Win32NT (2)
        win.WriteInt32(6, 9);                  // unknown_value_6 = 9
        win.WriteInt32(7, 34404);              // image_file_machine = AMD64 (0x8664)
        win.WriteInt32(8, 34404);              // pe_machine = AMD64 (0x8664)
        win.WriteBool(10, true);               // unknown_value_10 = true

        // PlatformSpecificData -> desktop_windows (field 4)
        using var platform = new ProtoWriter();
        platform.WriteMessage(4, win.ToSpan());

        // ConnectivitySdkData
        using var sdk = new ProtoWriter();
        sdk.WriteMessage(1, platform.ToSpan()); // platform_specific_data
        sdk.WriteString(2, deviceId);           // device_id

        // ClientDataRequest
        using var clientData = new ProtoWriter();
        clientData.WriteString(1, clientVersion); // client_version
        clientData.WriteString(2, clientId);      // client_id
        clientData.WriteMessage(3, sdk.ToSpan()); // connectivity_sdk_data

        // ClientTokenRequest
        using var root = new ProtoWriter();
        root.WriteInt32(1, 1);                      // request_type = REQUEST_CLIENT_DATA_REQUEST (1)
        root.WriteMessage(2, clientData.ToSpan());  // client_data
        return root.ToArray();
    }

    internal static (string Token, int ExpiresAfterSeconds, int RefreshAfterSeconds)? DecodeClientTokenResponse(ReadOnlySpan<byte> payload)
    {
        int responseType = 0;
        ReadOnlySpan<byte> grantedBytes = default;
        var reader = new ProtoReader(payload);
        while (reader.TryReadTag(out int field, out int wire))
        {
            if (field == 1 && wire == 0)
            {
                if (!reader.TryReadVarint(out ulong v)) return null;
                responseType = (int)v;
            }
            else if (field == 2 && wire == 2)
            {
                if (!reader.TryReadLengthDelimited(out grantedBytes)) return null;
            }
            else if (!reader.TrySkip(wire))
            {
                return null;
            }
        }
        if (responseType != 1 || grantedBytes.IsEmpty) return null;

        string token = "";
        int expires = 0;
        int refresh = 0;
        var g = new ProtoReader(grantedBytes);
        while (g.TryReadTag(out int field, out int wire))
        {
            if (field == 1 && wire == 2)
            {
                if (!g.TryReadString(out token)) return null;
            }
            else if (field == 2 && wire == 0)
            {
                if (!g.TryReadVarint(out ulong v)) return null;
                expires = (int)Math.Min(v, int.MaxValue);
            }
            else if (field == 3 && wire == 0)
            {
                if (!g.TryReadVarint(out ulong v)) return null;
                refresh = (int)Math.Min(v, int.MaxValue);
            }
            else if (!g.TrySkip(wire))
            {
                return null;
            }
        }
        return token.Length > 0 ? (token, expires, refresh) : null;
    }

    /// Encodes spotify.extendedmetadata.BatchedEntityRequest requesting TRACK_V4 (10) for each track URI.
    internal static byte[] EncodeBatchedTrackMetadataRequest(IEnumerable<string> trackUris)
    {
        // Pre-build reusable ExtensionQuery { extension_kind = TRACK_V4 (10) }
        using var queryWriter = new ProtoWriter();
        queryWriter.WriteInt32(1, ExtensionKindTrackV4);
        ReadOnlySpan<byte> queryBytes = queryWriter.ToSpan();

        using var root = new ProtoWriter();
        using var entityWriter = new ProtoWriter();
        foreach (string raw in trackUris)
        {
            string uri = NormalizeTrackUri(raw);
            if (uri.Length == 0) continue;
            entityWriter.Reset();
            entityWriter.WriteString(1, uri);          // entity_uri
            entityWriter.WriteMessage(2, queryBytes);  // query
            root.WriteMessage(2, entityWriter.ToSpan()); // repeated entity_request
        }
        return root.ToArray();
    }

    internal static bool IsTransientStatusCode(int statusCode) =>
        statusCode == 408 || statusCode == 429 || statusCode >= 500;

    /// Decodes spotify.extendedmetadata.BatchedExtensionResponse into a URI-keyed dictionary of SpotifyTrackInfo.
    internal static Dictionary<string, SpotifyTrackInfo> DecodeBatchedTrackMetadataResponse(ReadOnlySpan<byte> payload) =>
        DecodeBatchedTrackMetadata(payload).Tracks;

    /// Decodes spotify.extendedmetadata.BatchedExtensionResponse into a URI-keyed dictionary of SpotifyTrackInfo,
    /// also collecting any canonical_uri redirects (field 36) for relinked/metadata-hidden tracks.
    internal static Dictionary<string, SpotifyTrackInfo> DecodeBatchedTrackMetadataResponse(
        ReadOnlySpan<byte> payload,
        out Dictionary<string, string> canonicalRedirects)
    {
        var decoded = DecodeBatchedTrackMetadata(payload);
        canonicalRedirects = decoded.CanonicalRedirects;
        return decoded.Tracks;
    }

    /// Decodes spotify.extendedmetadata.BatchedExtensionResponse into tracks, canonical_uri redirects,
    /// and transient per-item failures (408/429/5xx).
    internal static Dictionary<string, SpotifyTrackInfo> DecodeBatchedTrackMetadataResponse(
        ReadOnlySpan<byte> payload,
        out Dictionary<string, string> canonicalRedirects,
        out HashSet<string> transientFailedUris)
    {
        var decoded = DecodeBatchedTrackMetadata(payload);
        canonicalRedirects = decoded.CanonicalRedirects;
        transientFailedUris = decoded.TransientFailedUris;
        return decoded.Tracks;
    }

    /// Decodes spotify.extendedmetadata.BatchedExtensionResponse into a structured batch result distinguishing
    /// resolved tracks, canonical_uri redirects, permanent item errors (skipped), and transient item/provider errors (408/429/5xx).
    internal static BatchedTrackMetadataResult DecodeBatchedTrackMetadata(ReadOnlySpan<byte> payload)
    {
        var results = new Dictionary<string, SpotifyTrackInfo>(StringComparer.Ordinal);
        var canonicalRedirects = new Dictionary<string, string>(StringComparer.Ordinal);
        var transientFailedUris = new HashSet<string>(StringComparer.Ordinal);
        bool hasProviderTransientError = false;

        if (payload.Length > MaxResponsePayloadBytes)
            return new BatchedTrackMetadataResult(results, canonicalRedirects, transientFailedUris, HasProviderTransientError: true);

        var root = new ProtoReader(payload);
        while (root.TryReadTag(out int field, out int wire))
        {
            if (field == 2 && wire == 2) // repeated EntityExtensionDataArray extended_metadata
            {
                if (!root.TryReadLengthDelimited(out var arrayBytes))
                {
                    hasProviderTransientError = true;
                    break;
                }
                if (!DecodeExtensionDataArray(arrayBytes, results, canonicalRedirects, transientFailedUris))
                    hasProviderTransientError = true;
            }
            else if (!root.TrySkip(wire))
            {
                hasProviderTransientError = true;
                break;
            }
        }
        if (root.HasError)
            hasProviderTransientError = true;

        return new BatchedTrackMetadataResult(results, canonicalRedirects, transientFailedUris, hasProviderTransientError);
    }

    private static bool DecodeExtensionDataArray(
        ReadOnlySpan<byte> bytes,
        Dictionary<string, SpotifyTrackInfo> results,
        Dictionary<string, string> canonicalRedirects,
        HashSet<string> transientFailedUris)
    {
        int extensionKind = 0;
        int providerErrorStatus = 0;
        var entries = new List<(int Offset, int Length)>();

        // First scan to check array header, extension_kind, and capture EntityExtensionData slices
        var scan = new ProtoReader(bytes);
        while (scan.TryReadTag(out int field, out int wire))
        {
            if (field == 1 && wire == 2) // EntityExtensionDataArrayHeader header
            {
                if (!scan.TryReadLengthDelimited(out var headerBytes)) return false;
                var h = new ProtoReader(headerBytes);
                while (h.TryReadTag(out int hf, out int hw))
                {
                    if (hf == 1 && hw == 0) // int32 provider_error_status
                    {
                        if (!h.TryReadVarint(out ulong pes)) return false;
                        providerErrorStatus = (int)pes;
                    }
                    else if (!h.TrySkip(hw))
                    {
                        return false;
                    }
                }
                if (h.HasError) return false;
            }
            else if (field == 2 && wire == 0) // extension_kind
            {
                if (!scan.TryReadVarint(out ulong v)) return false;
                extensionKind = (int)v;
            }
            else if (field == 3 && wire == 2) // repeated EntityExtensionData extension_data
            {
                if (!scan.TryReadLengthDelimitedSpan(out int offset, out int length)) return false;
                if (entries.Count < MaxEntriesPerArray)
                    entries.Add((offset, length));
            }
            else if (!scan.TrySkip(wire))
            {
                return false;
            }
        }
        if (scan.HasError) return false;

        if (extensionKind != ExtensionKindTrackV4) return true;

        bool ok = !IsTransientStatusCode(providerErrorStatus);

        foreach (var (offset, length) in entries)
        {
            var entry = DecodeEntityExtensionData(
                bytes.Slice(offset, length),
                out string originalUri,
                out string canonicalUri,
                out bool isTransientError);

            if (isTransientError)
            {
                if (originalUri.Length > 0)
                {
                    if (!results.ContainsKey(originalUri) && transientFailedUris.Count < MaxEntriesPerArray)
                    {
                        canonicalRedirects.Remove(originalUri);
                        transientFailedUris.Add(originalUri);
                    }
                }
                else
                {
                    ok = false;
                }
                continue;
            }

            if (entry != null && entry.Uri.Length > 0)
            {
                string keyUri = originalUri.Length > 0 ? originalUri : entry.Uri;
                if (!string.Equals(keyUri, entry.Uri, StringComparison.Ordinal))
                {
                    string keyId = Format.ParseSpotifyTrackId(keyUri);
                    if (keyId.Length == 22)
                        entry = entry with { Uri = keyUri, Id = keyId };
                }
                results[entry.Uri] = entry;
                canonicalRedirects.Remove(entry.Uri);
                transientFailedUris.Remove(entry.Uri);
            }
            else if (originalUri.Length > 0 && canonicalUri.Length > 0 &&
                     !string.Equals(originalUri, canonicalUri, StringComparison.Ordinal) &&
                     !results.ContainsKey(originalUri) &&
                     canonicalRedirects.Count < MaxEntriesPerArray)
            {
                transientFailedUris.Remove(originalUri);
                canonicalRedirects[originalUri] = canonicalUri;
            }
        }

        return ok;
    }

    private static SpotifyTrackInfo? DecodeEntityExtensionData(
        ReadOnlySpan<byte> bytes,
        out string originalUri,
        out string canonicalRedirectUri,
        out bool isTransientError)
    {
        originalUri = "";
        canonicalRedirectUri = "";
        isTransientError = false;
        int statusCode = 0;
        string entityUri = "";
        ReadOnlySpan<byte> anyBytes = default;

        var reader = new ProtoReader(bytes);
        while (reader.TryReadTag(out int field, out int wire))
        {
            if (field == 1 && wire == 2) // EntityExtensionDataHeader header
            {
                if (!reader.TryReadLengthDelimited(out var headerBytes))
                {
                    isTransientError = true;
                    return null;
                }
                var h = new ProtoReader(headerBytes);
                while (h.TryReadTag(out int hf, out int hw))
                {
                    if (hf == 1 && hw == 0)
                    {
                        if (!h.TryReadVarint(out ulong sc)) break;
                        statusCode = (int)sc;
                    }
                    else if (!h.TrySkip(hw)) break;
                }
                if (h.HasError)
                {
                    isTransientError = true;
                    return null;
                }
            }
            else if (field == 2 && wire == 2) // entity_uri
            {
                if (!reader.TryReadString(out entityUri))
                {
                    isTransientError = true;
                    return null;
                }
            }
            else if (field == 3 && wire == 2) // google.protobuf.Any extension_data
            {
                if (!reader.TryReadLengthDelimited(out anyBytes))
                {
                    isTransientError = true;
                    return null;
                }
            }
            else if (!reader.TrySkip(wire))
            {
                isTransientError = true;
                return null;
            }
        }

        originalUri = NormalizeTrackUri(entityUri);
        if (reader.HasError)
        {
            isTransientError = true;
            return null;
        }
        if (IsTransientStatusCode(statusCode))
        {
            isTransientError = true;
            return null;
        }
        if (statusCode >= 400 || anyBytes.IsEmpty) return null;

        // Unwrap google.protobuf.Any { string type_url = 1; bytes value = 2; }
        ReadOnlySpan<byte> trackPayload = default;
        var any = new ProtoReader(anyBytes);
        while (any.TryReadTag(out int af, out int aw))
        {
            if (af == 2 && aw == 2)
            {
                if (!any.TryReadLengthDelimited(out trackPayload)) return null;
            }
            else if (!any.TrySkip(aw))
            {
                return null;
            }
        }

        if (trackPayload.IsEmpty) return null;
        var decoded = DecodeTrackMetadataCore(trackPayload, originalUri.Length > 0 ? originalUri : entityUri, out string trackUri, out string canonicalUri);
        if (originalUri.Length == 0 && trackUri.Length > 0)
            originalUri = trackUri;
        if (decoded == null && originalUri.Length > 0 && canonicalUri.Length > 0 &&
            !string.Equals(originalUri, canonicalUri, StringComparison.Ordinal))
        {
            canonicalRedirectUri = canonicalUri;
        }
        return decoded;
    }

    /// Decodes a spotify.metadata.Track message (metadata.proto).
    internal static SpotifyTrackInfo? DecodeTrackMetadata(ReadOnlySpan<byte> trackBytes, string? fallbackUri = null) =>
        DecodeTrackMetadataCore(trackBytes, fallbackUri, out _, out _);

    private static SpotifyTrackInfo? DecodeTrackMetadataCore(
        ReadOnlySpan<byte> trackBytes,
        string? fallbackUri,
        out string trackUri,
        out string canonicalUri)
    {
        trackUri = "";
        canonicalUri = "";
        string id = "";
        string name = "";
        string albumName = "";
        string coverUrl = "";
        var artists = new List<string>(4);
        var roleArtists = new List<string>(4);
        int durationMs = 0;
        bool isExplicit = false;
        bool isMetadataHidden = false;
        string? isrc = null;
        string? altIsrc = null;

        var reader = new ProtoReader(trackBytes);
        while (reader.TryReadTag(out int field, out int wire))
        {
            switch (field)
            {
                case 1 when wire == 2: // bytes gid
                    if (!reader.TryReadLengthDelimited(out var gidBytes)) return null;
                    if (gidBytes.Length == 16) id = GidToBase62(gidBytes);
                    break;
                case 2 when wire == 2: // string name
                    if (!reader.TryReadString(out name)) return null;
                    break;
                case 3 when wire == 2: // Album album
                    if (!reader.TryReadLengthDelimited(out var albumBytes)) return null;
                    DecodeAlbum(albumBytes, out albumName, out coverUrl);
                    break;
                case 4 when wire == 2: // repeated Artist artist
                    if (!reader.TryReadLengthDelimited(out var artistBytes)) return null;
                    if (artists.Count < MaxArtistsPerTrack)
                    {
                        var artistName = DecodeArtistName(artistBytes);
                        if (artistName.Length > 0 && !artists.Contains(artistName, StringComparer.Ordinal))
                            artists.Add(artistName);
                    }
                    break;
                case 7 when wire == 0: // sint32 duration (ms, ZigZag encoded)
                    if (!reader.TryReadVarint(out ulong rawDur)) return null;
                    durationMs = Math.Max(0, DecodeZigZag32(rawDur));
                    break;
                case 9 when wire == 0: // bool explicit
                    if (!reader.TryReadVarint(out ulong rawExp)) return null;
                    isExplicit = rawExp != 0;
                    break;
                case 10 when wire == 2: // repeated ExternalId external_id
                    if (!reader.TryReadLengthDelimited(out var extBytes)) return null;
                    var foundIsrc = DecodeExternalIdIsrc(extBytes);
                    if (foundIsrc != null && isrc == null) isrc = foundIsrc;
                    break;
                case 13 when wire == 2: // repeated Track alternative (fallback ISRC only)
                    if (!reader.TryReadLengthDelimited(out var altBytes)) return null;
                    if (isrc == null && altIsrc == null)
                        altIsrc = ExtractTrackIsrcOnly(altBytes);
                    break;
                case 32 when wire == 2: // repeated ArtistWithRole artist_with_role
                    if (!reader.TryReadLengthDelimited(out var awrBytes)) return null;
                    if (roleArtists.Count < MaxArtistsPerTrack)
                    {
                        var roleName = DecodeArtistWithRoleName(awrBytes);
                        if (roleName.Length > 0 && !roleArtists.Contains(roleName, StringComparer.Ordinal))
                            roleArtists.Add(roleName);
                    }
                    break;
                case 34 when wire == 0: // bool is_metadata_hidden
                    if (!reader.TryReadVarint(out ulong rawHidden)) return null;
                    isMetadataHidden = rawHidden != 0;
                    break;
                case 36 when wire == 2: // string canonical_uri (relinked track target)
                    if (!reader.TryReadString(out var rawCanonical)) return null;
                    string normCanonical = NormalizeTrackUri(rawCanonical);
                    if (normCanonical.Length > 0) canonicalUri = normCanonical;
                    break;
                default:
                    if (!reader.TrySkip(wire)) return null;
                    break;
            }
        }

        if (id.Length == 0 && !string.IsNullOrWhiteSpace(fallbackUri))
            id = Format.ParseSpotifyTrackId(fallbackUri);
        if (id.Length == 0) return null;

        string uri = "spotify:track:" + id;
        trackUri = uri;
        var finalArtists = artists.Count > 0 ? artists : roleArtists;
        string artistDisplay = finalArtists.Count > 0 ? string.Join(", ", finalArtists.Take(8)) : "";
        string safeTitle = Format.SafeTitle(name, 300);

        // Relinked / country-restricted stub: metadata is hidden or empty, pointing to canonical_uri.
        if (safeTitle.Length == 0 ||
            (isMetadataHidden && canonicalUri.Length > 0 && !string.Equals(canonicalUri, uri, StringComparison.Ordinal)))
            return null;

        return new SpotifyTrackInfo(
            Uri: uri,
            Id: id,
            Title: safeTitle,
            Artist: Format.SafeTitle(artistDisplay, 320),
            Album: Format.SafeTitle(albumName, 300),
            DurationMs: durationMs,
            Isrc: isrc ?? altIsrc,
            CoverUrl: coverUrl,
            Explicit: isExplicit,
            Artists: finalArtists.Count > 0 ? finalArtists.Take(8).ToArray() : null);
    }

    private static void DecodeAlbum(ReadOnlySpan<byte> albumBytes, out string albumName, out string coverUrl)
    {
        albumName = "";
        coverUrl = "";
        var images = new List<(string FileHex, int SizeEnum, int Width)>(4);

        var reader = new ProtoReader(albumBytes);
        while (reader.TryReadTag(out int field, out int wire))
        {
            if (field == 2 && wire == 2) // name
            {
                if (!reader.TryReadString(out albumName)) break;
            }
            else if (field == 9 && wire == 2) // repeated Image cover
            {
                if (!reader.TryReadLengthDelimited(out var imgBytes)) break;
                if (images.Count < MaxImagesPerAlbum && DecodeImage(imgBytes) is { } img) images.Add(img);
            }
            else if (field == 17 && wire == 2) // ImageGroup cover_group
            {
                if (!reader.TryReadLengthDelimited(out var groupBytes)) break;
                var g = new ProtoReader(groupBytes);
                while (g.TryReadTag(out int gf, out int gw))
                {
                    if (gf == 1 && gw == 2)
                    {
                        if (!g.TryReadLengthDelimited(out var imgBytes)) break;
                        if (images.Count < MaxImagesPerAlbum && DecodeImage(imgBytes) is { } img) images.Add(img);
                    }
                    else if (!g.TrySkip(gw)) break;
                }
            }
            else if (!reader.TrySkip(wire))
            {
                break;
            }
        }

        if (images.Count > 0)
        {
            // Prefer 640px (LARGE=2) or 300px (DEFAULT=0) over 64px (SMALL=1) for crisp UI sleeves.
            var best = images
                .OrderByDescending(i => i.SizeEnum == 2 || i.Width is >= 600 and <= 700 ? 4 :
                                        i.SizeEnum == 0 || i.Width is >= 280 and <= 360 ? 3 :
                                        i.Width >= 200 ? 2 :
                                        i.SizeEnum == 3 ? 1 : 0)
                .ThenByDescending(i => i.Width)
                .First();
            coverUrl = Format.SpotifyCoverUrl("https://i.scdn.co/image/" + best.FileHex);
        }
    }

    private static (string FileHex, int SizeEnum, int Width)? DecodeImage(ReadOnlySpan<byte> imgBytes)
    {
        string fileHex = "";
        int sizeEnum = 0;
        int width = 0;
        var reader = new ProtoReader(imgBytes);
        while (reader.TryReadTag(out int field, out int wire))
        {
            if (field == 1 && wire == 2) // bytes file_id
            {
                if (!reader.TryReadLengthDelimited(out var fileId)) return null;
                if (fileId.Length is >= 8 and <= 64)
                    fileHex = Convert.ToHexString(fileId).ToLowerInvariant();
            }
            else if (field == 2 && wire == 0) // Size size
            {
                if (!reader.TryReadVarint(out ulong v)) return null;
                sizeEnum = (int)v;
            }
            else if (field == 3 && wire == 0) // sint32 width
            {
                if (!reader.TryReadVarint(out ulong v)) return null;
                width = Math.Max(0, DecodeZigZag32(v));
            }
            else if (!reader.TrySkip(wire))
            {
                return null;
            }
        }
        return fileHex.Length > 0 ? (fileHex, sizeEnum, width) : null;
    }

    private static string DecodeArtistName(ReadOnlySpan<byte> artistBytes)
    {
        var reader = new ProtoReader(artistBytes);
        while (reader.TryReadTag(out int field, out int wire))
        {
            if (field == 2 && wire == 2)
            {
                return reader.TryReadString(out var name) ? Format.SafeTitle(name, 200) : "";
            }
            if (!reader.TrySkip(wire)) break;
        }
        return "";
    }

    private static string DecodeArtistWithRoleName(ReadOnlySpan<byte> bytes)
    {
        string name = "";
        int role = 0;
        var reader = new ProtoReader(bytes);
        while (reader.TryReadTag(out int field, out int wire))
        {
            if (field == 2 && wire == 2)
            {
                if (!reader.TryReadString(out name)) return "";
            }
            else if (field == 3 && wire == 0)
            {
                if (!reader.TryReadVarint(out ulong r)) return "";
                role = (int)r;
            }
            else if (!reader.TrySkip(wire)) return "";
        }
        // Keep main (1), featured (2), remixer (3), or unknown (0) credits
        return role is 0 or 1 or 2 or 3 ? Format.SafeTitle(name, 200) : "";
    }

    private static string? DecodeExternalIdIsrc(ReadOnlySpan<byte> extBytes)
    {
        string type = "";
        string value = "";
        var reader = new ProtoReader(extBytes);
        while (reader.TryReadTag(out int field, out int wire))
        {
            if (field == 1 && wire == 2)
            {
                if (!reader.TryReadString(out type)) return null;
            }
            else if (field == 2 && wire == 2)
            {
                if (!reader.TryReadString(out value)) return null;
            }
            else if (!reader.TrySkip(wire)) return null;
        }
        if (!string.Equals(type, "isrc", StringComparison.OrdinalIgnoreCase)) return null;
        string normalized = Format.NormalizeIsrc(value);
        return normalized.Length > 0 ? normalized : null;
    }

    private static string? ExtractTrackIsrcOnly(ReadOnlySpan<byte> trackBytes)
    {
        var reader = new ProtoReader(trackBytes);
        while (reader.TryReadTag(out int field, out int wire))
        {
            if (field == 10 && wire == 2)
            {
                if (!reader.TryReadLengthDelimited(out var extBytes)) return null;
                var found = DecodeExternalIdIsrc(extBytes);
                if (found != null) return found;
            }
            else if (!reader.TrySkip(wire)) return null;
        }
        return null;
    }

    /// Encodes spotify.collection.proto.v2.WriteRequest (collection2v2.proto).
    internal static byte[] EncodeCollectionWriteRequest(
        string username,
        string set,
        IReadOnlyList<(string Uri, int AddedAtUnixSec, bool IsRemoved)> items,
        string clientUpdateId)
    {
        using var root = new ProtoWriter();
        root.WriteString(1, username);
        root.WriteString(2, set);
        using var itemWriter = new ProtoWriter();
        foreach (var item in items)
        {
            itemWriter.Reset();
            itemWriter.WriteString(1, item.Uri);
            if (item.AddedAtUnixSec > 0) itemWriter.WriteInt32(2, item.AddedAtUnixSec);
            if (item.IsRemoved) itemWriter.WriteBool(3, true);
            root.WriteMessage(3, itemWriter.ToSpan());
        }
        if (!string.IsNullOrEmpty(clientUpdateId))
            root.WriteString(4, clientUpdateId);
        return root.ToArray();
    }

    internal static string NormalizeTrackUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string id = Format.ParseSpotifyTrackId(raw);
        if (id.Length == 22) return "spotify:track:" + id;
        string trimmed = raw.Trim();
        if (trimmed.Length == 22 && Base62ToGid(trimmed) != null) return "spotify:track:" + trimmed;
        return "";
    }

    private sealed class ProtoWriter : IDisposable
    {
        private readonly MemoryStream _stream = new(256);

        public void Reset() => _stream.SetLength(0);

        public ReadOnlySpan<byte> ToSpan() =>
            _stream.TryGetBuffer(out var segment) ? segment.AsSpan() : _stream.ToArray();

        public byte[] ToArray() => _stream.ToArray();

        public void WriteVarint(int fieldNumber, ulong value)
        {
            WriteRawVarint((ulong)((fieldNumber << 3) | 0));
            WriteRawVarint(value);
        }

        public void WriteInt32(int fieldNumber, int value) =>
            WriteVarint(fieldNumber, unchecked((ulong)(long)value));

        public void WriteBool(int fieldNumber, bool value) =>
            WriteVarint(fieldNumber, value ? 1UL : 0UL);

        public void WriteString(int fieldNumber, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            WriteMessage(fieldNumber, utf8);
        }

        public void WriteMessage(int fieldNumber, ReadOnlySpan<byte> payload)
        {
            WriteRawVarint((ulong)((fieldNumber << 3) | 2));
            WriteRawVarint((ulong)payload.Length);
            _stream.Write(payload);
        }

        private void WriteRawVarint(ulong value)
        {
            while (value >= 0x80)
            {
                _stream.WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }
            _stream.WriteByte((byte)value);
        }

        public void Dispose() => _stream.Dispose();
    }

    private ref struct ProtoReader(ReadOnlySpan<byte> buffer)
    {
        private readonly ReadOnlySpan<byte> _buffer = buffer;
        private int _pos = 0;
        private bool _error = false;

        public bool HasError => _error;

        public bool TryReadTag(out int fieldNumber, out int wireType)
        {
            fieldNumber = 0;
            wireType = 0;
            if (_pos >= _buffer.Length) return false;
            if (!TryReadVarint(out ulong tag) || tag == 0)
            {
                _error = true;
                return false;
            }
            ulong rawField = tag >> 3;
            if (rawField == 0 || rawField > MaxProtoFieldNumber)
            {
                _error = true;
                return false;
            }
            fieldNumber = (int)rawField;
            wireType = (int)(tag & 0x07);
            return true;
        }

        public bool TryReadVarint(out ulong value)
        {
            value = 0;
            int shift = 0;
            while (_pos < _buffer.Length && shift < 64)
            {
                byte b = _buffer[_pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
            }
            _error = true;
            return false;
        }

        public bool TryReadLengthDelimited(out ReadOnlySpan<byte> slice)
        {
            slice = default;
            if (!TryReadLengthDelimitedSpan(out int offset, out int length)) return false;
            slice = _buffer.Slice(offset, length);
            return true;
        }

        public bool TryReadLengthDelimitedSpan(out int offset, out int length)
        {
            offset = 0;
            length = 0;
            if (!TryReadVarint(out ulong rawLen) || rawLen > (ulong)(_buffer.Length - _pos))
            {
                _error = true;
                return false;
            }
            offset = _pos;
            length = (int)rawLen;
            _pos += length;
            return true;
        }

        public bool TryReadString(out string value)
        {
            value = "";
            if (!TryReadLengthDelimited(out var bytes)) return false;
            if (bytes.Length > MaxStringFieldBytes)
            {
                _error = true;
                return false;
            }
            value = Encoding.UTF8.GetString(bytes);
            return true;
        }

        public bool TrySkip(int wireType)
        {
            switch (wireType)
            {
                case 0: // varint
                    return TryReadVarint(out _);
                case 1: // 64-bit
                    if (_buffer.Length - _pos < 8)
                    {
                        _error = true;
                        return false;
                    }
                    _pos += 8;
                    return true;
                case 2: // length-delimited
                    return TryReadLengthDelimitedSpan(out _, out _);
                case 5: // 32-bit
                    if (_buffer.Length - _pos < 4)
                    {
                        _error = true;
                        return false;
                    }
                    _pos += 4;
                    return true;
                default:
                    _error = true;
                    return false;
            }
        }
    }
}
