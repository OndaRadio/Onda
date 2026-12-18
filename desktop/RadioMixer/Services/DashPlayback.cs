using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using NAudio.Wave;

namespace RadioMixer.Services;

internal interface IPlaybackTransfer : IDisposable
{
    long Received { get; }
    CancellationToken Token { get; }
    void Cancel();
    Task Finish(Task completion);
}

/// Manages direct-CDN (no Authorization header) or optional proxy-fallback DASH segment downloads.
internal sealed class DashTransfer : IPlaybackTransfer
{
    private readonly HttpClient _cdnHttp;
    private readonly HttpClient _apiHttp;
    private string _grantToken;
    private readonly long _maxBytes;
    private readonly Func<bool>? _stillOwner;
    private readonly Func<string, CancellationToken, Task<string>>? _refreshGrant;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly CancellationTokenSource _stop;
    private long _received;
    private int _disposed;
    private int _stopDisposed;

    public CancellationToken Token { get; }
    public long Received => Interlocked.Read(ref _received);

    internal DashTransfer(HttpClient cdnHttp, HttpClient apiHttp, string grantToken, long maxBytes,
        CancellationToken ct, Func<bool>? stillOwner,
        Func<string, CancellationToken, Task<string>>? refreshGrant = null)
    {
        _cdnHttp = cdnHttp;
        _apiHttp = apiHttp;
        _grantToken = grantToken;
        _maxBytes = maxBytes;
        _stillOwner = stillOwner;
        _refreshGrant = refreshGrant;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Token = _stop.Token;
    }

    private async Task<string?> RefreshGrantAsync(string expiredToken, CancellationToken ct)
    {
        if (_refreshGrant == null) return null;
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string current = Volatile.Read(ref _grantToken);
            if (!string.Equals(current, expiredToken, StringComparison.Ordinal) && current.Length > 0)
                return current;
            string fresh = await _refreshGrant(expiredToken, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(fresh)) return null;
            Volatile.Write(ref _grantToken, fresh);
            return fresh;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    internal void CheckAccount()
    {
        if (_stillOwner?.Invoke() == false)
            throw new HumanError(Loc.T("ProfileChangedSelectTrack"));
    }

    internal async Task<byte[]> FetchSegmentAsync(Uri url, bool requiresGrant, CancellationToken ct)
    {
        Token.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();
        CheckAccount();
        bool refreshedGrant = false;
        for (int attempt = 0; attempt < 2;)
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(Token, ct);
            step.CancelAfter(TimeSpan.FromSeconds(18));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            // CRITICAL: NEVER send Authorization: Bearer to external direct-CDN hosts.
            string grantToken = Volatile.Read(ref _grantToken);
            if (requiresGrant && grantToken.Length > 0)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grantToken);
            var client = requiresGrant ? _apiHttp : _cdnHttp;
            try
            {
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, step.Token).ConfigureAwait(false);
                if (requiresGrant && resp.StatusCode == HttpStatusCode.Unauthorized && !refreshedGrant && _refreshGrant != null)
                {
                    refreshedGrant = true;
                    string? next = await RefreshGrantAsync(grantToken, step.Token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(next)) continue;
                }
                if (resp.StatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError && attempt == 0)
                {
                    attempt++;
                    await Task.Delay(120, step.Token).ConfigureAwait(false);
                    continue;
                }
                resp.EnsureSuccessStatusCode();
                long remaining = _maxBytes - Interlocked.Read(ref _received);
                if (remaining <= 0) throw new InvalidDataException(Loc.T("FlacStreamTooLarge"));
                if (resp.Content.Headers.ContentLength > remaining)
                    throw new InvalidDataException(Loc.T("FlacStreamTooLarge"));
                int cap = (int)Math.Min(remaining, 32 * 1024 * 1024);
                await resp.Content.LoadIntoBufferAsync(cap, step.Token).ConfigureAwait(false);
                var data = await resp.Content.ReadAsByteArrayAsync(step.Token).ConfigureAwait(false);
                if (data.Length == 0 || Interlocked.Add(ref _received, data.Length) > _maxBytes)
                    throw new InvalidDataException(Loc.T("IncompleteOrOversizedStream"));
                CheckAccount();
                return data;
            }
            catch (HttpRequestException) when (attempt == 0 && !Token.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                attempt++;
                await Task.Delay(120, Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (step.IsCancellationRequested && !Token.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (attempt == 0) { attempt++; continue; }
                throw new TimeoutException(Loc.T("TransferInterrupted"));
            }
        }
        throw new InvalidDataException(Loc.T("AudioTransferIncomplete"));
    }

    public void Cancel()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task Finish(Task completion)
    {
        await completion.ConfigureAwait(false);
        Token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        Cancel();
        if (Interlocked.Exchange(ref _stopDisposed, 1) == 0)
        {
            _stop.Dispose();
            _refreshGate.Dispose();
        }
    }
}

/// Streams a direct-CDN DASH FLAC track (dfLa header + mdat segment payloads) into ProgressiveFlacReader.
internal sealed class DashFlacStream : Stream
{
    private readonly DashTransfer _transfer;
    private readonly DashTrackPlan _plan;
    private byte[]? _current;
    private int _offset;
    private int _nextIndex;
    private Task<byte[]>? _prefetch;

    internal DashFlacStream(DashTransfer transfer, DashTrackPlan plan, byte[] flacHeader)
    {
        _transfer = transfer;
        _plan = plan;
        _current = flacHeader;
        if (plan.SegmentCount > 0)
            _prefetch = FetchDecodedSegmentAsync(0, transfer.Token);
    }

    private async Task<byte[]> FetchDecodedSegmentAsync(int index, CancellationToken ct)
    {
        var raw = await _transfer.FetchSegmentAsync(_plan.SegmentUrl(index), _plan.MediaRequiresGrant, ct).ConfigureAwait(false);
        try
        {
            return DashManifest.ExtractMdatPayloads(raw) ?? throw new InvalidDataException(Loc.T("DamagedFlacStream"));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _transfer.Token.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length == 0) return 0;

        while (true)
        {
            if (_current != null && _offset < _current.Length)
            {
                int n = Math.Min(buffer.Length, _current.Length - _offset);
                _current.AsSpan(_offset, n).CopyTo(buffer.Span);
                _offset += n;
                if (_offset >= _current.Length)
                {
                    CryptographicOperations.ZeroMemory(_current);
                    _current = null;
                    _offset = 0;
                }
                return n;
            }

            if (_nextIndex >= _plan.SegmentCount) return 0;

            var inflight = _prefetch ?? FetchDecodedSegmentAsync(_nextIndex, _transfer.Token);
            _prefetch = null;
            _nextIndex++;
            _prefetch = _nextIndex < _plan.SegmentCount
                ? FetchDecodedSegmentAsync(_nextIndex, _transfer.Token)
                : null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_transfer.Token, cancellationToken);
            try
            {
                _current = await inflight.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch
            {
                CleanupPrefetch(inflight);
                if (_prefetch != null)
                {
                    CleanupPrefetch(_prefetch);
                    _prefetch = null;
                }
                throw;
            }
            _offset = 0;
        }
    }

    private static void CleanupPrefetch(Task<byte[]> task)
    {
        _ = task.ContinueWith(static t =>
        {
            if (t.IsCompletedSuccessfully) CryptographicOperations.ZeroMemory(t.Result);
            else _ = t.Exception;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_current != null)
            {
                CryptographicOperations.ZeroMemory(_current);
                _current = null;
            }
            if (_prefetch != null)
            {
                CleanupPrefetch(_prefetch);
                _prefetch = null;
            }
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => !_transfer.Token.IsCancellationRequested;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _transfer.Received; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// Progressive, seekable direct-CDN DASH fMP4 AAC-LC / HE-AAC WaveStream backed by CLSID_CMSAACDecMFT.
internal sealed class ProgressiveDashAacReader : WaveStream
{
    private const string Dll = "RadioMixer.Streaming.dll";
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)]
    private static extern IntPtr RM_AacOpen(byte[] initBytes, int initSize, int hintSampleRate,
        out int outRate, out int outChannels, out int outHeAac);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)]
    private static extern int RM_AacDecode(NativeHandle handle, byte[]? frame, int frameSize,
        [Out] float[] dst, int maxFloats, out int outRate, out int outChannels);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)]
    private static extern int RM_AacFlush(NativeHandle handle);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)]
    private static extern void RM_AacClose(IntPtr handle);

    private sealed class NativeHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal NativeHandle(IntPtr ptr) : base(true) => SetHandle(ptr);
        protected override bool ReleaseHandle() { RM_AacClose(handle); return true; }
    }

    private readonly object _dataGate = new(), _readGate = new();
    private readonly DashTransfer _transfer;
    private readonly DashTrackPlan _plan;
    private readonly int _trexDefaultSize;
    private readonly NativeHandle _decoder;
    private readonly List<byte[]> _frames = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly float[] _pcm = new float[16384];
    private int _pcmStart, _pcmEnd;
    private int _decodedFrameIndex;
    private long _positionSamples, _estimatedSamples;
    private int _samplesPerFrame;
    private bool _seekPending, _drained, _ended, _disposed;
    private ExceptionDispatchInfo? _error;

    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal bool IsHeAac { get; private set; }
    public override WaveFormat WaveFormat { get; }
    public override bool CanSeek => !_disposed;

    public override long Length
    {
        get
        {
            lock (_dataGate)
            {
                long availSamples = (long)_frames.Count * _samplesPerFrame;
                long total = _ended ? availSamples : Math.Max(availSamples, _estimatedSamples);
                return total * WaveFormat.BlockAlign;
            }
        }
    }

    public override long Position
    {
        get
        {
            lock (_readGate)
            {
                lock (_dataGate)
                {
                    if (_ended)
                    {
                        long totalSamples = (long)_frames.Count * _samplesPerFrame;
                        if (_positionSamples > totalSamples) _positionSamples = totalSamples;
                    }
                }
                return _positionSamples * WaveFormat.BlockAlign;
            }
        }
        set
        {
            lock (_readGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                long maxSamples = Length / WaveFormat.BlockAlign;
                long target = Math.Clamp(value / WaveFormat.BlockAlign, 0, maxSamples);
                if (target == _positionSamples && !_seekPending) return;
                _positionSamples = target;
                _seekPending = true;
                _drained = false;
                _pcmStart = _pcmEnd = 0;
            }
        }
    }

    private ProgressiveDashAacReader(DashTransfer transfer, DashTrackPlan plan, int trexDefaultSize,
        NativeHandle decoder, int rate, int channels, int samplesPerFrame, bool heAac)
    {
        _transfer = transfer;
        _plan = plan;
        _trexDefaultSize = trexDefaultSize;
        _decoder = decoder;
        _samplesPerFrame = samplesPerFrame;
        IsHeAac = heAac;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        _estimatedSamples = plan.DurationMs > 0 ? Math.Max(samplesPerFrame, plan.DurationMs * rate / 1000L) : 0;
    }

    internal static async Task<ProgressiveDashAacReader> OpenAsync(DashTransfer transfer, DashTrackPlan plan,
        byte[] initBytes, CancellationToken ct)
    {
        int trexDefault = DashManifest.ExtractTrexDefaultSampleSize(initBytes);
        IntPtr rawPtr = RM_AacOpen(initBytes, initBytes.Length, plan.SampleRate, out int rate, out int channels, out int heFlag);
        if (rawPtr == IntPtr.Zero)
            throw new HumanError(Loc.T("UnsupportedAudioStreamFormat"));

        var handle = new NativeHandle(rawPtr);
        ProgressiveDashAacReader? reader = null;
        try
        {
            if (rate is < 8000 or > 192000 || channels is < 1 or > 2)
                throw new HumanError(Loc.T("UnsupportedAudioStreamFormat"));
            // Fetch the very first media segment synchronously so we can probe exact post-SBR
            // sample rate, channel count and samples-per-frame (1024 vs 2048 for HE-AAC).
            var firstFrames = await FetchSegmentFramesAsync(transfer, plan, 0, trexDefault, ct).ConfigureAwait(false);
            if (firstFrames.Count == 0) throw new InvalidDataException(Loc.T("AacProgressiveStartUnavailable"));

            var probeBuf = new float[16384];
            int samplesPerFrame = heFlag != 0 ? 2048 : 1024;
            int outRate = rate, outChannels = channels;
            try
            {
                for (int i = 0; i < Math.Min(firstFrames.Count, 4); i++)
                {
                    int got = RM_AacDecode(handle, firstFrames[i], firstFrames[i].Length, probeBuf, probeBuf.Length, out int r, out int ch);
                    if (got < 0) throw new InvalidDataException(Loc.T("AacProgressiveStartUnavailable"));
                    if (got > 0 && ch is >= 1 and <= 2 && r is >= 8000 and <= 192000)
                    {
                        outRate = r;
                        outChannels = ch;
                        int spf = got / ch;
                        if (spf is >= 256 and <= 4096) samplesPerFrame = spf;
                        if (spf >= 2048) heFlag = 1;
                        break;
                    }
                }
                if (RM_AacFlush(handle) == 0)
                    throw new InvalidDataException(Loc.T("AacProgressiveStartUnavailable"));
            }
            finally { Array.Clear(probeBuf); }

            reader = new ProgressiveDashAacReader(transfer, plan, trexDefault, handle, outRate, outChannels,
                samplesPerFrame, heFlag != 0 || plan.CodecName.Equals("HE-AAC", StringComparison.OrdinalIgnoreCase));
            lock (reader._dataGate)
            {
                reader._frames.AddRange(firstFrames);
                if (plan.SegmentCount == 1) reader._ended = true;
            }
            reader._ready.TrySetResult();
            reader.Completion = plan.SegmentCount > 1
                ? Task.Run(() => reader.ReceiveRemainingAsync(transfer.Token))
                : Task.CompletedTask;
            return reader;
        }
        catch
        {
            if (reader != null) reader.Dispose();
            else handle.Dispose();
            throw;
        }
    }

    private static async Task<List<byte[]>> FetchSegmentFramesAsync(DashTransfer transfer, DashTrackPlan plan,
        int index, int trexDefault, CancellationToken ct)
    {
        var raw = await transfer.FetchSegmentAsync(plan.SegmentUrl(index), plan.MediaRequiresGrant, ct).ConfigureAwait(false);
        try
        {
            var sizes = DashManifest.ExtractFragmentSampleSizes(raw, trexDefault);
            var mdat = DashManifest.ExtractMdatPayloads(raw);
            if (sizes == null || mdat == null) throw new InvalidDataException(Loc.T("AacProgressiveStartUnavailable"));
            var frames = new List<byte[]>(sizes.Length);
            int off = 0;
            foreach (int sz in sizes)
            {
                if (sz <= 0) continue;
                if (off + sz > mdat.Length) throw new InvalidDataException(Loc.T("AacProgressiveStartUnavailable"));
                var unit = new byte[sz];
                Buffer.BlockCopy(mdat, off, unit, 0, sz);
                frames.Add(unit);
                off += sz;
            }
            CryptographicOperations.ZeroMemory(mdat);
            return frames;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    private async Task ReceiveRemainingAsync(CancellationToken ct)
    {
        try
        {
            for (int i = 1; i < _plan.SegmentCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var frames = await FetchSegmentFramesAsync(_transfer, _plan, i, _trexDefaultSize, ct).ConfigureAwait(false);
                lock (_dataGate)
                {
                    if (_disposed)
                    {
                        foreach (var f in frames) CryptographicOperations.ZeroMemory(f);
                        throw new OperationCanceledException(ct);
                    }
                    _frames.AddRange(frames);
                }
            }
            lock (_dataGate)
            {
                _ended = true;
            }
        }
        catch (Exception ex)
        {
            lock (_dataGate) _error = ExceptionDispatchInfo.Capture(ex);
            throw;
        }
    }

    private bool DecodeNextFrame(byte[]? unit)
    {
        int got = RM_AacDecode(_decoder, unit, unit?.Length ?? 0, _pcm, _pcm.Length, out _, out _);
        if (got < 0) throw new InvalidDataException(Loc.T("AacProgressiveStartUnavailable"));
        _pcmStart = 0;
        _pcmEnd = got;
        return got > 0;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        lock (_readGate)
        {
            if (_disposed || count == 0) return 0;
            int align = WaveFormat.BlockAlign;
            int ch = WaveFormat.Channels;
            count -= count % align;
            if (count == 0) return 0;

            int written = 0;
            while (written < count)
            {
                int available;
                bool ended;
                lock (_dataGate)
                {
                    _error?.Throw();
                    available = _frames.Count;
                    ended = _ended;
                }
                if (ended)
                {
                    long totalSamples = (long)available * _samplesPerFrame;
                    if (_positionSamples > totalSamples) _positionSamples = totalSamples;
                }

                if (_seekPending)
                {
                    int targetFrame = (int)(_positionSamples / _samplesPerFrame);
                    int skipSamples = (int)(_positionSamples % _samplesPerFrame);
                    if (targetFrame >= available)
                    {
                        if (ended) return written;
                        break; // Wait for CDN segments without blocking WASAPI
                    }
                    if (RM_AacFlush(_decoder) == 0)
                        throw new InvalidDataException(Loc.T("AacProgressiveStartUnavailable"));
                    int prerollStart = Math.Max(0, targetFrame - 2);
                    for (int p = prerollStart; p < targetFrame; p++)
                    {
                        byte[] frameData;
                        lock (_dataGate) frameData = _frames[p];
                        DecodeNextFrame(frameData);
                    }
                    _pcmStart = _pcmEnd = 0;
                    _decodedFrameIndex = targetFrame;
                    _drained = false;
                    // Decode target frame (and subsequent if MFT holds 1 priming frame) then trim sub-frame offset.
                    while (_decodedFrameIndex < available && _pcmEnd == 0)
                    {
                        byte[] frameData;
                        lock (_dataGate) frameData = _frames[_decodedFrameIndex++];
                        DecodeNextFrame(frameData);
                    }
                    int skipFloats = Math.Min(skipSamples * ch, _pcmEnd);
                    _pcmStart = skipFloats;
                    _seekPending = false;
                }

                if (_pcmStart < _pcmEnd)
                {
                    int availFloats = _pcmEnd - _pcmStart;
                    int wantFloats = (count - written) / sizeof(float);
                    int takeFloats = Math.Min(availFloats, wantFloats);
                    takeFloats -= takeFloats % ch;
                    if (takeFloats > 0)
                    {
                        Buffer.BlockCopy(_pcm, _pcmStart * sizeof(float), buffer, offset + written, takeFloats * sizeof(float));
                        _pcmStart += takeFloats;
                        written += takeFloats * sizeof(float);
                        _positionSamples += takeFloats / ch;
                        continue;
                    }
                }

                if (_decodedFrameIndex < available)
                {
                    byte[] frameData;
                    lock (_dataGate) frameData = _frames[_decodedFrameIndex++];
                    DecodeNextFrame(frameData);
                    continue;
                }

                if (ended)
                {
                    if (!_drained)
                    {
                        _drained = true;
                        if (DecodeNextFrame(null)) continue;
                    }
                    return written;
                }
                break; // Still downloading from CDN; emit silence for remainder without advancing _positionSamples
            }

            if (written < count)
                Array.Clear(buffer, offset + written, count - written);
            return count;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _transfer.Cancel();
            lock (_readGate)
            {
                if (_disposed) return;
                _disposed = true;
                _decoder.Dispose();
                Array.Clear(_pcm);
                lock (_dataGate)
                {
                    foreach (var f in _frames) CryptographicOperations.ZeroMemory(f);
                    _frames.Clear();
                    _frames.TrimExcess();
                }
            }
        }
        base.Dispose(disposing);
    }
}
