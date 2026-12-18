using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RadioMixer.Services;

internal sealed record DashTrackPlan(
    Uri InitUrl,
    bool InitRequiresGrant,
    string MediaTemplate,
    bool MediaRequiresGrant,
    bool IsFlac,
    string CodecName,
    int SampleRate,
    int BitDepth,
    int Bandwidth,
    int StartNumber,
    int SegmentCount,
    long DurationMs,
    string AllowedProxyOrigin)
{
    internal Uri SegmentUrl(int index)
    {
        if (index < 0 || index >= SegmentCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        string raw = DashManifest.FormatSegmentUrl(MediaTemplate, StartNumber + index);
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            !DashManifest.ValidateMediaUrl(uri, AllowedProxyOrigin, out bool needsGrant) ||
            needsGrant != MediaRequiresGrant)
            throw new HumanError(Loc.T("UnsupportedAudioStreamFormat"));
        return uri;
    }
}

/// Strict DRM-free DASH MPD parser, CDN host allowlist validator, and ISO BMFF helpers.
internal static class DashManifest
{
    private const int MaxManifestChars = 700_000;
    private const int MaxSegments = 5000;

    internal static bool IsDirectCdnUrl(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return false;
        string host = uri.Host;
        if (host.Length == 0 || host[0] is '.' or '-' || host.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (char c in host)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-'))
                return false;
        }
        var suffixes = Endpoints.MediaCdnSuffixes;
        for (int i = 0; i < suffixes.Count; i++)
        {
            string suffix = suffixes[i];
            if (host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsAllowedProxyUrl(Uri uri, string allowedProxyOrigin)
    {
        if (string.IsNullOrEmpty(allowedProxyOrigin) || !uri.IsAbsoluteUri ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return false;
        string prefix = allowedProxyOrigin.TrimEnd('/') + "/radio/audio/";
        return uri.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal);
    }

    internal static bool ValidateMediaUrl(Uri uri, string allowedProxyOrigin, out bool requiresGrant)
    {
        if (IsDirectCdnUrl(uri))
        {
            requiresGrant = false;
            return true;
        }
        if (IsAllowedProxyUrl(uri, allowedProxyOrigin))
        {
            requiresGrant = true;
            return true;
        }
        requiresGrant = false;
        return false;
    }

    internal static string FormatSegmentUrl(string template, int segmentNumber)
    {
        int start = template.IndexOf("$Number", StringComparison.Ordinal);
        if (start < 0) return template;
        int end = template.IndexOf('$', start + 1);
        if (end < 0) return template;
        string token = template[start..(end + 1)];
        string formatted;
        if (token == "$Number$")
        {
            formatted = segmentNumber.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            int pct = token.IndexOf('%');
            int width = 0;
            if (pct >= 0)
            {
                var m = Regex.Match(token[(pct + 1)..], @"\A0?(\d{1,2})[du]\$\z");
                if (m.Success) width = Math.Clamp(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), 0, 12);
            }
            formatted = width > 0
                ? segmentNumber.ToString("D" + width.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                : segmentNumber.ToString(CultureInfo.InvariantCulture);
        }
        return string.Concat(template.AsSpan(0, start), formatted, template.AsSpan(end + 1));
    }

    internal static DashTrackPlan Parse(string xml, string allowedProxyOrigin, int reportedRate, int reportedBits, long fallbackDurationMs)
    {
        if (string.IsNullOrWhiteSpace(xml) || xml.Length > MaxManifestChars)
            throw new HumanError(Loc.T("UnrecognizedFullTrack"));

        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxManifestChars,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true
            };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            doc = XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            throw new HumanError(Loc.T("UnrecognizedFullTrack"));
        }

        var root = doc.Root;
        if (root == null || !root.Name.LocalName.Equals("MPD", StringComparison.Ordinal))
            throw new HumanError(Loc.T("UnrecognizedFullTrack"));

        if (root.Descendants().Any(e => e.Name.LocalName.Equals("ContentProtection", StringComparison.OrdinalIgnoreCase)))
            throw new HumanError(Loc.T("UnsupportedAudioStreamFormat"));

        long mpdDurationMs = 0;
        if (root.Attribute("mediaPresentationDuration")?.Value is { Length: > 1 } rawDur)
        {
            try
            {
                double ms = XmlConvert.ToTimeSpan(rawDur).TotalMilliseconds;
                if (double.IsFinite(ms) && ms > 0 && ms <= PlaybackBuffer.FullSecondsLimit * 1000d)
                    mpdDurationMs = (long)Math.Round(ms);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException) { }
        }

        DashTrackPlan? best = null;
        int bestTier = 0;
        long bestScore = -1;

        foreach (var rep in root.Descendants().Where(e => e.Name.LocalName.Equals("Representation", StringComparison.Ordinal)))
        {
            var parentSet = rep.Parent is { Name.LocalName: "AdaptationSet" } set ? set : null;
            string codecs = (rep.Attribute("codecs")?.Value ?? parentSet?.Attribute("codecs")?.Value ?? "").Trim();
            string lower = codecs.ToLowerInvariant();
            bool isFlac;
            int tier;
            string codecName;
            if (lower.Contains("flac", StringComparison.Ordinal))
            {
                isFlac = true;
                tier = 2;
                codecName = "FLAC";
            }
            else if (lower.Contains("mp4a", StringComparison.Ordinal))
            {
                isFlac = false;
                tier = 1;
                codecName = lower.Contains("mp4a.40.5", StringComparison.Ordinal) || lower.Contains("mp4a.40.29", StringComparison.Ordinal)
                    ? "HE-AAC"
                    : lower.Contains("mp4a.40.2", StringComparison.Ordinal) ? "AAC-LC" : "AAC";
            }
            else continue;

            int sr = ParseInt(rep.Attribute("audioSamplingRate")?.Value ?? parentSet?.Attribute("audioSamplingRate")?.Value, reportedRate);
            int bw = ParseInt(rep.Attribute("bandwidth")?.Value, 0);
            if (bw < 0) bw = 0;

            var tpl = rep.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("SegmentTemplate", StringComparison.Ordinal))
                ?? parentSet?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("SegmentTemplate", StringComparison.Ordinal));
            if (tpl == null) continue;

            string initRaw = (tpl.Attribute("initialization")?.Value ?? "").Trim();
            string mediaRaw = (tpl.Attribute("media")?.Value ?? "").Trim();
            if (initRaw.Length == 0 || mediaRaw.Length == 0) continue;
            if (!Uri.TryCreate(initRaw, UriKind.Absolute, out var initUri) ||
                !ValidateMediaUrl(initUri, allowedProxyOrigin, out bool initNeedsGrant))
                continue;

            int startNumber = Math.Max(0, ParseInt(tpl.Attribute("startNumber")?.Value, 1));
            long timescale = Math.Max(0, ParseLong(tpl.Attribute("timescale")?.Value, 0));
            long constDuration = Math.Max(0, ParseLong(tpl.Attribute("duration")?.Value, 0));

            int segCount = 0;
            long timelineDurationMs = 0;
            var timeline = tpl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("SegmentTimeline", StringComparison.Ordinal));
            if (timeline != null)
            {
                long count = 0;
                long totalTicks = 0;
                bool valid = true;
                foreach (var s in timeline.Elements().Where(e => e.Name.LocalName.Equals("S", StringComparison.Ordinal)))
                {
                    long d = ParseLong(s.Attribute("d")?.Value, -1);
                    long r = ParseLong(s.Attribute("r")?.Value, 0);
                    if (r < 0 || r > MaxSegments || d < 0) { valid = false; break; }
                    long repeat = r + 1;
                    count += repeat;
                    if (count > MaxSegments) { valid = false; break; }
                    if (d > 0) totalTicks = checked(totalTicks + d * repeat);
                }
                if (!valid || count <= 0) continue;
                segCount = (int)count;
                if (timescale > 0 && totalTicks > 0)
                    timelineDurationMs = (long)Math.Round(totalTicks * 1000.0 / timescale);
            }
            else if (timescale > 0 && constDuration > 0 && mpdDurationMs > 0)
            {
                double segMs = constDuration * 1000.0 / timescale;
                long est = (long)Math.Ceiling(mpdDurationMs / segMs);
                if (est is <= 0 or > MaxSegments) continue;
                segCount = (int)est;
            }
            else continue;

            string firstSegRaw = FormatSegmentUrl(mediaRaw, startNumber);
            string lastSegRaw = FormatSegmentUrl(mediaRaw, startNumber + segCount - 1);
            if (!Uri.TryCreate(firstSegRaw, UriKind.Absolute, out var firstUri) ||
                !ValidateMediaUrl(firstUri, allowedProxyOrigin, out bool mediaNeedsGrant) ||
                !Uri.TryCreate(lastSegRaw, UriKind.Absolute, out var lastUri) ||
                !ValidateMediaUrl(lastUri, allowedProxyOrigin, out bool lastNeedsGrant) ||
                mediaNeedsGrant != lastNeedsGrant)
                continue;

            long durationMs = timelineDurationMs > 0 ? timelineDurationMs : mpdDurationMs > 0 ? mpdDurationMs : fallbackDurationMs;
            if (durationMs < 0 || durationMs > PlaybackBuffer.FullSecondsLimit * 1000L)
                durationMs = Math.Clamp(fallbackDurationMs, 0, PlaybackBuffer.FullSecondsLimit * 1000L);

            long score = ((long)Math.Max(0, sr) << 32) | (uint)Math.Max(0, bw);
            if (best == null || tier > bestTier || (tier == bestTier && score > bestScore))
            {
                bestTier = tier;
                bestScore = score;
                best = new DashTrackPlan(
                    initUri, initNeedsGrant, mediaRaw, mediaNeedsGrant, isFlac, codecName,
                    sr > 0 ? sr : reportedRate, reportedBits, bw, startNumber, segCount, durationMs, allowedProxyOrigin);
            }
        }

        return best ?? throw new HumanError(Loc.T("UnsupportedAudioStreamFormat"));
    }

    private static int ParseInt(string? raw, int fallback) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static long ParseLong(string? raw, long fallback) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : fallback;

    private static bool TryNextBox(ReadOnlySpan<byte> data, ref int pos, out ReadOnlySpan<byte> type4, out int payloadStart, out int boxEnd)
    {
        type4 = default;
        payloadStart = boxEnd = 0;
        if (pos + 8 > data.Length) return false;
        ulong sz = BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);
        int hdr = 8;
        if (sz == 1)
        {
            if (pos + 16 > data.Length) return false;
            sz = BinaryPrimitives.ReadUInt64BigEndian(data[(pos + 8)..]);
            hdr = 16;
        }
        else if (sz == 0)
        {
            sz = (ulong)(data.Length - pos);
        }
        if (sz < (ulong)hdr || sz > (ulong)(data.Length - pos)) return false;
        type4 = data.Slice(pos + 4, 4);
        payloadStart = pos + hdr;
        boxEnd = pos + (int)sz;
        pos = boxEnd;
        return true;
    }

    private static bool TryFindBox(ReadOnlySpan<byte> data, ReadOnlySpan<byte> target, out int payloadStart, out int boxEnd)
    {
        int pos = 0;
        while (TryNextBox(data, ref pos, out var type, out int pStart, out int bEnd))
        {
            if (type.SequenceEqual(target))
            {
                payloadStart = pStart;
                boxEnd = bEnd;
                return true;
            }
        }
        payloadStart = boxEnd = 0;
        return false;
    }

    /// Extracts moov -> trak -> mdia -> minf -> stbl -> stsd -> fLaC -> dfLa as a native "fLaC" metadata header.
    internal static byte[]? ExtractDfLaAsFlacHeader(ReadOnlySpan<byte> init)
    {
        if (init.Length < 32) return null;
        if (!TryFindBox(init, "moov"u8, out int moovS, out int moovE)) return null;
        var moov = init[moovS..moovE];
        int pos = 0;
        while (TryNextBox(moov, ref pos, out var type, out int trakS, out int trakE))
        {
            if (!type.SequenceEqual("trak"u8)) continue;
            var trak = moov[trakS..trakE];
            if (!TryFindBox(trak, "mdia"u8, out int mdiaS, out int mdiaE)) continue;
            var mdia = trak[mdiaS..mdiaE];
            if (!TryFindBox(mdia, "minf"u8, out int minfS, out int minfE)) continue;
            var minf = mdia[minfS..minfE];
            if (!TryFindBox(minf, "stbl"u8, out int stblS, out int stblE)) continue;
            var stbl = minf[stblS..stblE];
            if (!TryFindBox(stbl, "stsd"u8, out int stsdS, out int stsdE) || stsdS + 8 > stsdE) continue;
            var stsdEntries = stbl[(stsdS + 8)..stsdE];
            if (!TryFindBox(stsdEntries, "fLaC"u8, out int flacS, out int flacE) || flacS + 28 > flacE) continue;
            var flacChildren = stsdEntries[(flacS + 28)..flacE];
            if (!TryFindBox(flacChildren, "dfLa"u8, out int dflaS, out int dflaE) || dflaS + 4 + 38 > dflaE) continue;
            var meta = flacChildren[(dflaS + 4)..dflaE];
            // Validate STREAMINFO first block (type 0, length 34) and mark final block with isLast bit if omitted.
            if ((meta[0] & 0x7f) != 0 || meta[1] != 0 || meta[2] != 0 || meta[3] != 34) return null;
            var header = new byte[4 + meta.Length];
            "fLaC"u8.CopyTo(header);
            meta.CopyTo(header.AsSpan(4));
            int blockPos = 4;
            int lastBlockPos = 4;
            while (blockPos + 4 <= header.Length)
            {
                lastBlockPos = blockPos;
                int blockLen = (header[blockPos + 1] << 16) | (header[blockPos + 2] << 8) | header[blockPos + 3];
                bool isLast = (header[blockPos] & 0x80) != 0;
                blockPos += 4 + blockLen;
                if (blockPos > header.Length) return null;
                if (isLast) break;
            }
            if (blockPos == header.Length) header[lastBlockPos] |= 0x80;
            return header;
        }
        return null;
    }

    internal static byte[]? ExtractMdatPayloads(ReadOnlySpan<byte> seg)
    {
        if (seg.Length < 8) return null;
        int total = 0;
        int pos = 0;
        while (TryNextBox(seg, ref pos, out var type, out int pStart, out int bEnd))
            if (type.SequenceEqual("mdat"u8)) total += bEnd - pStart;
        if (total <= 0) return null;
        var result = new byte[total];
        int written = 0;
        pos = 0;
        while (TryNextBox(seg, ref pos, out var type, out int pStart, out int bEnd))
        {
            if (!type.SequenceEqual("mdat"u8)) continue;
            int len = bEnd - pStart;
            seg.Slice(pStart, len).CopyTo(result.AsSpan(written));
            written += len;
        }
        return result;
    }

    internal static int ExtractTrexDefaultSampleSize(ReadOnlySpan<byte> init)
    {
        if (init.Length < 32) return 0;
        if (!TryFindBox(init, "moov"u8, out int moovS, out int moovE)) return 0;
        var moov = init[moovS..moovE];
        if (!TryFindBox(moov, "mvex"u8, out int mvexS, out int mvexE)) return 0;
        var mvex = moov[mvexS..mvexE];
        if (!TryFindBox(mvex, "trex"u8, out int trexS, out int trexE) || trexS + 20 > trexE) return 0;
        uint sz = BinaryPrimitives.ReadUInt32BigEndian(mvex[(trexS + 16)..]);
        return sz <= int.MaxValue ? (int)sz : 0;
    }

    internal static int[]? ExtractFragmentSampleSizes(ReadOnlySpan<byte> seg, int trexDefaultSampleSize)
    {
        if (seg.Length < 16) return null;
        var sizes = new List<int>(256);
        int topPos = 0;
        while (TryNextBox(seg, ref topPos, out var topType, out int moofS, out int moofE))
        {
            if (!topType.SequenceEqual("moof"u8)) continue;
            var moof = seg[moofS..moofE];
            int moofPos = 0;
            while (TryNextBox(moof, ref moofPos, out var childType, out int trafS, out int trafE))
            {
                if (!childType.SequenceEqual("traf"u8)) continue;
                var traf = moof[trafS..trafE];
                int defaultSize = trexDefaultSampleSize;
                if (TryFindBox(traf, "tfhd"u8, out int tfhdS, out int tfhdE) && tfhdS + 8 <= tfhdE)
                {
                    uint flags = BinaryPrimitives.ReadUInt32BigEndian(traf[tfhdS..]) & 0x00FFFFFFu;
                    int p = tfhdS + 8;
                    if ((flags & 0x000001u) != 0) p += 8;
                    if ((flags & 0x000002u) != 0) p += 4;
                    if ((flags & 0x000008u) != 0) p += 4;
                    if ((flags & 0x000010u) != 0 && p + 4 <= tfhdE)
                    {
                        uint v = BinaryPrimitives.ReadUInt32BigEndian(traf[p..]);
                        if (v <= int.MaxValue) defaultSize = (int)v;
                    }
                }
                int trafPos = 0;
                while (TryNextBox(traf, ref trafPos, out var tType, out int trunS, out int trunE))
                {
                    if (!tType.SequenceEqual("trun"u8) || trunS + 8 > trunE) continue;
                    uint flags = BinaryPrimitives.ReadUInt32BigEndian(traf[trunS..]) & 0x00FFFFFFu;
                    uint count = BinaryPrimitives.ReadUInt32BigEndian(traf[(trunS + 4)..]);
                    if (count == 0 || count > 100_000) continue;
                    int p = trunS + 8;
                    if ((flags & 0x000001u) != 0) p += 4;
                    if ((flags & 0x000004u) != 0) p += 4;
                    if (p > trunE) continue;
                    bool hasDur = (flags & 0x000100u) != 0;
                    bool hasSize = (flags & 0x000200u) != 0;
                    bool hasFlags = (flags & 0x000400u) != 0;
                    bool hasCto = (flags & 0x000800u) != 0;
                    for (uint i = 0; i < count; i++)
                    {
                        if (hasDur) { if (p + 4 > trunE) break; p += 4; }
                        int sz = defaultSize;
                        if (hasSize)
                        {
                            if (p + 4 > trunE) break;
                            uint v = BinaryPrimitives.ReadUInt32BigEndian(traf[p..]);
                            if (v > int.MaxValue) return null;
                            sz = (int)v;
                            p += 4;
                        }
                        if (hasFlags) { if (p + 4 > trunE) break; p += 4; }
                        if (hasCto) { if (p + 4 > trunE) break; p += 4; }
                        sizes.Add(sz);
                    }
                }
            }
        }
        return sizes.Count > 0 ? sizes.ToArray() : null;
    }
}
