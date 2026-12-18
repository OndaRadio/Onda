using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using NAudio.Wave;

namespace RadioMixer.Services;

/// One continuous native FLAC. The caller owns the HTTP stream until Completion.
/// Only the producer reads it. WASAPI uses an index of complete, verified frames.
internal sealed class ProgressiveFlacReader : WaveStream
{
    private const int HeaderSize = 42, PacketSize = HeaderSize + 1024 * 1024;
    private const long MaxBytes = PlaybackBuffer.DashFlacSizeLimit;
    private const int PageSize = 65536;
    private readonly record struct Frame(long FirstSample, long Offset);
    private readonly object _gate = new();
    private readonly object _stopGate = new();
    private readonly List<Frame> _index = [];
    private readonly List<byte[]> _pages = [];
    private readonly byte[] _packet = new byte[PacketSize];
    private readonly float[] _pcm;
    private readonly CancellationTokenSource _stop;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _declared, _estimate;
    private long _available, _stored, _position;
    private int _decoded = -1;
    private long _bytes;
    private bool _ended, _disposed, _stopDisposed;
    private ExceptionDispatchInfo? _error;

    internal int SourceBits { get; }
    internal long Bytes => Interlocked.Read(ref _bytes);
    internal Task Completion { get; private set; } = Task.CompletedTask;
    public override WaveFormat WaveFormat { get; }
    public override bool CanSeek { get { lock (_gate) return !_disposed; } }
    public override long Length
    {
        get
        {
            lock (_gate) return (long)(_ended ? _available : Math.Max(_available, _estimate)) * WaveFormat.BlockAlign;
        }
    }

    private static InvalidDataException Invalid() => new(Loc.T("DamagedFlacStream"));
    private static InvalidDataException Limit() => new(Loc.T("FlacStreamTooLarge"));

    private ProgressiveFlacReader(byte[] header, long durationMs, long metadata, CancellationToken ct)
    {
        ulong info = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(18));
        int rate = (int)(info >> 44), channels = 1 + (int)((info >> 41) & 7);
        SourceBits = 1 + (int)((info >> 36) & 31);
        long total = (long)(info & 0xFFFFFFFFF);
        if (rate is < 8000 or > 192000 || channels > 2 || SourceBits is not (16 or 24))
            throw new InvalidDataException(Loc.T("FlacFormatRequirements"));
        if (total > (long)PlaybackBuffer.FullSecondsLimit * rate ||
            durationMs < 0 || durationMs > PlaybackBuffer.FullSecondsLimit * 1000L) throw Limit();
        _declared = total;
        _estimate = total != 0 ? _declared : durationMs * rate / 1000L;
        _bytes = metadata;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        _pcm = new float[ushort.MaxValue * channels];
        // Make STREAMINFO the only metadata in each temporary one-frame packet.
        // It must not advertise the duration or checksum of the original song.
        header[4] = 0x80;
        header[21] &= 0xf0;
        header.AsSpan(22).Clear();
        header.CopyTo(_packet, 0);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
    }

    internal static async Task<ProgressiveFlacReader> OpenAsync(Stream source, long durationMs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        var header = new byte[HeaderSize];
        var scratch = new byte[32768];
        long consumed = HeaderSize;
        try
        {
            await source.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            if (!header.AsSpan(0, 4).SequenceEqual("fLaC"u8) || (header[4] & 127) != 0 ||
                header[5] != 0 || header[6] != 0 || header[7] != 34) throw Invalid();
            bool more = header[4] < 128;
            for (int block = 0; more; block++)
            {
                await source.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                if (block >= 4096 || (scratch[0] & 127) is 0 or 127) throw Invalid();
                more = scratch[0] < 128;
                int size = BinaryPrimitives.ReadInt32BigEndian(scratch) & 0xffffff;
                consumed += 4 + size;
                if (consumed >= MaxBytes) throw Limit();
                while (size > 0)
                {
                    int take = Math.Min(size, scratch.Length);
                    await source.ReadExactlyAsync(scratch.AsMemory(0, take), ct).ConfigureAwait(false);
                    size -= take;
                }
            }
        }
        catch (EndOfStreamException) { throw Invalid(); }
        finally { Array.Clear(scratch); }
        ct.ThrowIfCancellationRequested();
        var packet = new byte[PacketSize];
        var reader = new ProgressiveFlacReader(header, durationMs, consumed, ct);
        reader._packet.AsSpan(0, HeaderSize).CopyTo(packet);
        var token = reader._stop.Token;
        reader.Completion = Task.Run(() => reader.Receive(source, scratch, packet, token));
        try
        {
            await reader._ready.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return reader;
        }
        catch
        {
            reader.Dispose();
            try { await reader.Completion.ConfigureAwait(false); } catch { }
            throw;
        }
    }

    // CRC16 of a complete FLAC frame, including its trailing checksum, is zero.
    // A coincidental zero in a subframe is only a candidate, never a boundary
    // until dr_flac has successfully decoded the frame and verified its index.
    private static readonly ushort[] Crc = Enumerable.Range(0, 256).Select(value =>
    {
        int n = value << 8;
        for (int bit = 0; bit < 8; bit++) n = (n << 1) ^ ((n & 0x8000) == 0 ? 0 : 0x8005);
        return (ushort)n;
    }).ToArray();

    private async Task Receive(Stream source, byte[] input, byte[] packet, CancellationToken ct)
    {
        int used = HeaderSize, ordinal = 0;
        long first = 0;
        ushort crc = 0;
        try
        {
            while (true)
            {
                int size = await source.ReadAsync(input.AsMemory(), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (size == 0) break;
                if (Interlocked.Add(ref _bytes, size) > MaxBytes) throw Limit();
                for (int i = 0; i < size; i++)
                {
                    byte b = input[i];
                    if (used == packet.Length || (used == HeaderSize && b != 0xff) ||
                        (used == HeaderSize + 1 && (b & 0xfe) != 0xf8)) throw Invalid();
                    packet[used++] = b;
                    crc = (ushort)((crc << 8) ^ Crc[(crc >> 8) ^ b]);
                    if (crc != 0 || used < HeaderSize + 8 || i + 1 < size && input[i + 1] != 0xff) continue;
                    int samples = OwnerFlacReader.DecodeFrame(packet, used, ordinal, first, null, 0);
                    if (samples == 0) continue;
                    if (samples < 0 || _declared > 0 && first + samples > _declared) throw Invalid();
                    if (first + samples > (long)WaveFormat.SampleRate * PlaybackBuffer.FullSecondsLimit || ordinal >= 4_000_000) throw Limit();
                    Publish(packet.AsSpan(HeaderSize, used - HeaderSize), first, samples, ct);
                    first += samples;
                    ordinal++;
                    used = HeaderSize;
                    // Yield once even if the body is already in a local HTTP buffer.
                    if (first >= WaveFormat.SampleRate / 5 && _ready.TrySetResult()) await Task.Yield();
                }
            }
            if (used != HeaderSize || first == 0 || _declared != 0 && first != _declared) throw Invalid();
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                _ended = true;
                _position = Math.Min(_position, _available);
            }
            _ready.TrySetResult();
        }
        catch (Exception ex)
        {
            lock (_gate) _error = ExceptionDispatchInfo.Capture(ex);
            if (ex is OperationCanceledException) _ready.TrySetCanceled(ct);
            else _ready.TrySetException(ex);
            throw;
        }
        finally
        {
            Array.Clear(packet);
            Array.Clear(input);
            lock (_stopGate)
            {
                _stopDisposed = true;
                _stop.Dispose();
            }
        }
    }

    private void Publish(ReadOnlySpan<byte> data, long first, int samples, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed) throw new OperationCanceledException(ct);
            _index.Add(new(first, _stored));
            while (!data.IsEmpty)
            {
                int offset = (int)(_stored % PageSize);
                if (offset == 0) _pages.Add(new byte[PageSize]);
                int n = Math.Min(PageSize - offset, data.Length);
                data[..n].CopyTo(_pages[^1].AsSpan(offset));
                data = data[n..];
                _stored += n;
            }
            _available = first + samples;
        }
    }

    // Decode at most one frame into the PCM cache, even after a far seek.
    private int DecodeAtPosition()
    {
        int low = 0, high = _index.Count;
        while (low + 1 < high)
        {
            int mid = (low + high) / 2;
            if (_index[mid].FirstSample <= _position) low = mid;
            else high = mid;
        }
        var frame = _index[low];
        var end = high == _index.Count ? new Frame(_available, _stored) : _index[high];
        if (_decoded != low)
        {
            int used = HeaderSize;
            for (long pos = frame.Offset; pos < end.Offset;)
            {
                int offset = (int)(pos % PageSize);
                int n = (int)Math.Min(PageSize - offset, end.Offset - pos);
                Buffer.BlockCopy(_pages[(int)(pos / PageSize)], offset, _packet, used, n);
                used += n;
                pos += n;
            }
            if (OwnerFlacReader.DecodeFrame(_packet, used, low, frame.FirstSample, _pcm, _pcm.Length)
                != end.FirstSample - frame.FirstSample) throw Invalid();
            _decoded = low;
        }
        return (int)(end.FirstSample - _position);
    }

    public override long Position
    {
        get { lock (_gate) return _position * WaveFormat.BlockAlign; }
        set
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                long max = _ended ? _available : _declared != 0 ? _declared : (long)WaveFormat.SampleRate * PlaybackBuffer.FullSecondsLimit;
                _position = Math.Clamp(value / WaveFormat.BlockAlign, 0, max);
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        lock (_gate)
        {
            if (_disposed) return 0;
            _error?.Throw();
            int align = WaveFormat.BlockAlign;
            count -= count % align;
            int written = 0;
            while (written < count && _position < _available)
            {
                int samples = Math.Min(DecodeAtPosition(), (count - written) / align);
                int start = (int)((_position - _index[_decoded].FirstSample) * align);
                Buffer.BlockCopy(_pcm, start, buffer, offset + written, samples * align);
                _position += samples;
                written += samples * align;
            }
            if (written == count || _ended) return written;
            // WASAPI must not wait on HTTP or interpret a short buffer as EOF.
            Array.Clear(buffer, offset + written, count - written);
            return count;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var page in _pages) Array.Clear(page);
                _pages.Clear();
                _index.Clear();
                _index.TrimExcess();
                Array.Clear(_packet);
                Array.Clear(_pcm);
            }
            lock (_stopGate)
            {
                if (!_stopDisposed)
                {
                    try { _stop.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }
        base.Dispose(disposing);
    }
}
