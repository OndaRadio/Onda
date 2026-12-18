using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RadioMixer.Personal;

// One authorized, sequential radio stream in memory. Whole-file links and encrypted manifests are unsupported.
internal sealed class DashPlan
{
    internal required string Key { get; init; }
    internal required string LocalManifest { get; init; }
    internal required double[] SegmentStarts { get; init; }
    internal required Uri Initialization { get; init; }
    internal required string MediaTemplate { get; init; }
    internal required int StartNumber { get; init; }
    internal required string[] MediaHosts { get; init; }
    internal int SampleRate { get; init; }
    internal int Bandwidth { get; init; }
    internal string Codec { get; init; } = "";
    internal double Duration { get; init; }

    private static LocalFailure Invalid() => new(415, "unsupported_stream");

    private static Uri Media(string value, string[] allowed)
    {
        if (value.Length > 4096 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || value.Contains('\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != "https" || !url.IsDefaultPort ||
            url.UserInfo.Length != 0 || url.Fragment.Length != 0 || !allowed.Contains(url.IdnHost, StringComparer.OrdinalIgnoreCase))
            throw Invalid();
        return url;
    }

    internal Uri Resolve(int index)
    {
        if (index == 0) return Initialization;
        if (index < 0 || index > SegmentStarts.Length) throw Invalid();
        return Media(MediaTemplate.Replace("$Number$", (StartNumber + index - 1).ToString(CultureInfo.InvariantCulture)), MediaHosts);
    }

    private static int IntAttr(XElement node, string key, int fallback = 0)
    {
        if (node.Attribute(key) is not { } attr) return fallback;
        if (!int.TryParse(attr.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int result)) throw Invalid();
        return result;
    }

    private static string AuthorizedAudioHost(string value, string[] allowed)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var host) || host.HostNameType != UriHostNameType.Dns)
            throw Invalid();
        string idn = host.IdnHost;
        if (allowed.Length > 0)
        {
            if (!allowed.Contains(idn, StringComparer.OrdinalIgnoreCase)) throw Invalid();
            return idn;
        }
        foreach (string suffix in ClientSettings.MediaCdnSuffixes)
        {
            if (idn.Length > suffix.Length && idn.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return idn;
        }
        throw Invalid();
    }

    internal static DashPlan Parse(JsonElement data, string[] hosts, string[]? personalFormats=null)
    {
        bool personalV2=personalFormats!=null;
        if (!data.Text("manifestMimeType").Equals("application/dash+xml", StringComparison.OrdinalIgnoreCase) ||
            (!personalV2 && hosts.Length == 0) || data.Text("manifest").Length is 0 or > 700000)
            throw Invalid();
        using var buffer = new MemoryStream(Convert.FromBase64String(data.Text("manifest")));
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 524288
        });
        var root = XElement.Load(reader);
        if (root.Name.LocalName != "MPD" || (string?)root.Attribute("type") == "dynamic" ||
            root.Descendants().Any(n => n.Name.LocalName.Equals("ContentProtection", StringComparison.OrdinalIgnoreCase)))
            throw Invalid();
        // DASH permits the audio metadata to be common to an entire AdaptationSet.
        static XElement? Group(XElement n) => n.Parent?.Name.LocalName=="AdaptationSet"?n.Parent:null;
        static string Codec(XElement n) =>
            ((string?)n.Attribute("codecs") ?? (string?)Group(n)?.Attribute("codecs") ?? "").ToLowerInvariant();
        static int Frequency(XElement n) => n.Attribute("audioSamplingRate")!=null ? IntAttr(n,"audioSamplingRate") :
            Group(n) is {} parent ? IntAttr(parent,"audioSamplingRate") : 0;
        bool Eligible(string codec) => codec switch
        {
            "flac" => personalFormats==null || personalFormats.Contains("FLAC") || personalFormats.Contains("FLAC_HIRES"),
            "mp4a.40.2" => personalFormats==null || personalFormats.Contains("AACLC"),
            "mp4a.40.5" or "mp4a.40.29" => personalFormats==null || personalFormats.Contains("HEAACV1"),
            _ => false
        };
        var representation = root.Descendants().Where(n => n.Name.LocalName == "Representation")
            .Select(n => (Node: n, Codec: Codec(n)))
            .Where(x => Eligible(x.Codec))
            .OrderByDescending(x => x.Codec == "flac").ThenByDescending(x => Frequency(x.Node))
            .ThenByDescending(x => IntAttr(x.Node,"bandwidth"))
            .FirstOrDefault();
        if (representation.Node == null) throw Invalid();
        var rep = representation.Node;
        int sampleRate=Frequency(rep);
        if(sampleRate<=0 && !personalV2)sampleRate=data.Number("sampleRate");
        var template = rep.Elements().Concat(rep.Parent?.Elements() ?? []).FirstOrDefault(n => n.Name.LocalName == "SegmentTemplate")
            ?? throw Invalid();
        string initialization = (string?)template.Attribute("initialization") ?? "";
        string media = (string?)template.Attribute("media") ?? "";
        string repId = (string?)rep.Attribute("id") ?? "";
        if (Regex.IsMatch(repId, @"\A[A-Za-z0-9._-]{1,120}\z"))
        {
            initialization = initialization.Replace("$RepresentationID$", repId);
            media = media.Replace("$RepresentationID$", repId);
        }
        if (media.Split("$Number$").Length != 2 || initialization.Contains('$') ||
            media.Replace("$Number$", "").Contains('$')) throw Invalid();
        if(personalV2)hosts=[AuthorizedAudioHost(initialization, hosts),AuthorizedAudioHost(media.Replace("$Number$","1"), hosts)];
        var init = Media(initialization, hosts);
        int first = IntAttr(template, "startNumber", 1);
        int timescale = IntAttr(template, "timescale", 1);
        if (first > 1000000000 || timescale is < 1 or > 10000000) throw Invalid();
        var starts = new List<double>();
        var timeline = new XElement("SegmentTimeline");
        long ticks = 0;
        void Add(int duration, int repeat)
        {
            if (duration < 1 || duration / (double)timescale > 30 || repeat is < 0 or > 8191 ||
                starts.Count + repeat + 1 > 8192) throw Invalid();
            timeline.Add(new XElement("S", new XAttribute("d", duration), new XAttribute("r", repeat)));
            for (int i = 0; i <= repeat; ++i)
            {
                starts.Add(ticks / (double)timescale);
                ticks += duration;
            }
        }
        foreach (var entry in template.Descendants().Where(n => n.Name.LocalName == "S"))
            Add(IntAttr(entry, "d"), IntAttr(entry, "r"));
        if (starts.Count == 0)
        {
            int duration = IntAttr(template, "duration");
            if (duration < 1) throw Invalid();
            double seconds = XmlConvert.ToTimeSpan((string?)root.Attribute("mediaPresentationDuration") ?? "PT0S").TotalSeconds;
            if (seconds is <= 0 or > 14400) throw Invalid();
            Add(duration, checked((int)Math.Ceiling(seconds * timescale / duration)) - 1);
        }
        if (ticks / (double)timescale > 14400 || starts.Count < 2) throw Invalid();
        string key = PersonalAccount.RandomId();
        string local = ClientSettings.LocalOrigin + "/radio/audio/" + key + "/";
        // Build a fresh MPD. No remote URLs, credentials or provider attributes are copied through.
        var mpd = new XElement("MPD", new XAttribute("type", "static"),
            new XAttribute("mediaPresentationDuration", $"PT{(ticks / (double)timescale).ToString("0.###", CultureInfo.InvariantCulture)}S"),
            new XElement("Period", new XElement("AdaptationSet", new XAttribute("mimeType", "audio/mp4"),
                new XElement("Representation", new XAttribute("id", "1"), new XAttribute("codecs", representation.Codec),
                    sampleRate>0?new XAttribute("audioSamplingRate", sampleRate):null,
                    new XAttribute("bandwidth", IntAttr(rep, "bandwidth")),
                    new XElement("SegmentTemplate", new XAttribute("initialization", local + "0"),
                        new XAttribute("media", local + "$Number$"), new XAttribute("startNumber", 1),
                        new XAttribute("timescale", timescale), timeline)))));
        var plan = new DashPlan
        {
            Key = key, Initialization = init, MediaTemplate = media, StartNumber = first, MediaHosts = hosts,
            SampleRate = sampleRate,
            Bandwidth = IntAttr(rep,"bandwidth"), Codec = representation.Codec, Duration = ticks/(double)timescale,
            SegmentStarts = starts.ToArray(),
            LocalManifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(mpd.ToString(SaveOptions.DisableFormatting)))
        };
        plan.Resolve(1);
        return plan;
    }
}

internal sealed record PlaybackResult(long TrackId, string Code);

// A consent change detaches this instance. A late reply can only reach the old instance,
// and a slower request within a session cannot overwrite a more recent selection.
internal sealed class PlaybackAttempts
{
    private readonly object _gate = new();
    private long _latest;
    private PlaybackResult _last = new(0, "");

    internal long Begin() { lock (_gate) return ++_latest; }
    internal PlaybackResult Read() { lock (_gate) return _last; }

    internal bool Complete(long attempt, long id, string code, Action? confirm = null)
    {
        lock (_gate)
        {
            if (attempt != _latest) return false;
            confirm?.Invoke();
            _last = new(id, code);
            return true;
        }
    }
}

internal sealed class RadioStream(PersonalAccount account, Catalog catalog, HttpClient http)
{
    private readonly SemaphoreSlim _stream = new(1, 1);
    private DashPlan? _plan;
    private CancellationToken _lifetime;
    private long _start;
    private int _next;
    private int _retries;

    internal PlaybackResult PlaybackStatus() =>
        account.PlaybackAttempts?.Read() ?? throw new LocalFailure(403, "personal_v2_only");

    internal async Task<object> TuneAsync(long id, string quality, CancellationToken token)
    {
        var attempts = account.PlaybackAttempts;
        long sequence = attempts?.Begin() ?? 0;
        try { return await TuneCoreAsync(id, quality, attempts, sequence, token); }
        catch (Exception ex)
        {
            // Mirror the local API's fixed error codes. Never retain error text or HTTP bodies.
            if (!token.IsCancellationRequested)
                attempts?.Complete(sequence, id, ex is LocalFailure failure ? failure.Code : "service_unavailable");
            throw;
        }
    }

    private async Task<object> TuneCoreAsync(long id, string quality, PlaybackAttempts? attempts, long sequence, CancellationToken token)
    {
        var lifetime = account.Lifetime;
        using var session=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime);
        token=session.Token;
        int bitDepth=0, sampleRate=0;
        ActiveLogin? confirmed = null;
        DashPlan plan;
        try
        {
            if(account.LibraryOnly)
            {
                var accepted=await PersonalPlayback.RequestAsync(account,http,id,quality,token);
                token.ThrowIfCancellationRequested();
                plan=accepted.Plan;
                confirmed=accepted.Login;
                sampleRate=plan.SampleRate;
                quality=plan.Codec=="flac"?(sampleRate>48000?"HI_RES_LOSSLESS":"LOSSLESS"):
                    plan.Codec=="mp4a.40.2"?"HIGH":"LOW";
            }
            else
            {
                var data=await catalog.Playback(id,quality,token);
                if(data.Id("trackId") is >0 and var returned && returned!=id)throw new LocalFailure(502,"track_mismatch");
                if(data.Text("assetPresentation") is not ("" or "FULL") || data.Text("trackPresentation") is not ("" or "FULL"))
                    throw new LocalFailure(403,"personal_not_authorized");
                bitDepth=data.Number("bitDepth");sampleRate=data.Number("sampleRate");
                plan=DashPlan.Parse(data,account.MediaHosts);
            }
        }
        catch (Exception ex) when (ex is FormatException or XmlException or OverflowException or InvalidOperationException)
        { throw new LocalFailure(415, "unsupported_stream"); }
        await _stream.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (confirmed != null && (attempts == null || !ReferenceEquals(account.PlaybackAttempts, attempts) ||
                !attempts.Complete(sequence, id, "full", () => account.ConfirmFull(confirmed))))
                throw new LocalFailure(409, "out_of_sequence");
            _plan = plan;
            _lifetime = lifetime;
            _next = _retries = 0;
            _start = Environment.TickCount64;
        }
        finally { _stream.Release(); }
        return new { data = new { trackId = id, audioQuality = quality, manifestMimeType = "application/dash+xml",
            manifest = plan.LocalManifest, bitDepth, sampleRate, codec=plan.Codec, bandwidth=plan.Bandwidth,
            durationMs=(long)Math.Round(plan.Duration*1000), trackPresentation="FULL" } };
    }

    internal async Task<byte[]> SegmentAsync(string key, int index, CancellationToken token)
    {
        if (!_stream.Wait(0)) throw new LocalFailure(429, "busy");
        try
        {
            if (_plan == null || _lifetime.IsCancellationRequested || !PersonalAccount.Matches(_plan.Key, key))
                throw new LocalFailure(404, "inactive_stream");
            if (index < 0 || index > _plan.SegmentStarts.Length || index != _next && !(index == _next - 1 && _retries == 0))
                throw new LocalFailure(409, "out_of_sequence");
            if (index > 0 && _plan.SegmentStarts[index - 1] > (Environment.TickCount64 - _start) / 1000d + 24d)
                throw new LocalFailure(429, "buffer_full");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var request = new HttpRequestMessage(HttpMethod.Get, _plan.Resolve(index));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if ((int)response.StatusCode != 200 || response.Content.Headers.ContentType?.MediaType is not
                ("audio/mp4" or "video/mp4" or "application/octet-stream" or "application/mp4" or
                "audio/iso.segment" or "video/iso.segment"))
                throw new LocalFailure(502, "segment_unavailable");
            var bytes = await Web.ReadAsync(response, 16 * 1024 * 1024, timeout.Token);
            if (bytes.Length == 0) throw new LocalFailure(502, "segment_unavailable");
            timeout.Token.ThrowIfCancellationRequested();
            if (index == _next) { _next++; _retries = 0; }
            else _retries++;
            return bytes;
        }
        finally { _stream.Release(); }
    }
}
