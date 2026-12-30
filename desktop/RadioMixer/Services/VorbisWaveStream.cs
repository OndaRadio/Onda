using System.Runtime.InteropServices;
using NAudio.Wave;
using NVorbis;

namespace RadioMixer.Services;

/// NVorbis counts frames per channel. WaveStream positions and lengths are PCM bytes.
/// PlaybackBuffer owns the validated file and closes it after the decoder.
internal sealed class VorbisWaveStream : WaveStream
{
    private readonly object _gate = new();
    private readonly Stream _source;
    private readonly int _pageFrames;
    private VorbisReader _decoder;
    private long _position;
    private volatile bool _disposed;

    public override WaveFormat WaveFormat { get; }
    public override long Length { get; }
    public override bool CanSeek => !_disposed;

    internal VorbisWaveStream(Stream source)
    {
        _source = source;
        // The Vorbis identification packet is alone in the Ogg BOS page.
        // A page can end at most 255 packets, each yielding at most half a long block.
        Span<byte> header = stackalloc byte[58];
        source.ReadExactly(header);
        source.Position = 0;
        int exponent = header[26] == 1 && header[27] == 30 && header[28..35].SequenceEqual("\x01vorbis"u8)
            ? Math.Clamp(header[56] >> 4, 6, 13) : 13;
        _pageFrames = 255 * (1 << (exponent - 1));
        _decoder = new VorbisReader(source, closeOnDispose: false);
        try
        {
            if (_decoder.Channels is < 1 or > 2 || _decoder.SampleRate is < 8000 or > 192000)
                throw new InvalidDataException();
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_decoder.SampleRate, _decoder.Channels);
            Length = checked(_decoder.TotalSamples * WaveFormat.BlockAlign);
        }
        catch { _decoder.Dispose(); throw; }
    }

    public override long Position
    {
        get { lock (_gate) return _position; }
        set
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                long frame = Math.Clamp(value, 0, Length) / WaveFormat.BlockAlign;
                long aligned = frame * WaveFormat.BlockAlign;
                if (aligned == _position) return;
                if (aligned < Length) SeekFrame(frame);
                _position = aligned;
            }
        }
    }

    private void SeekFrame(long frame)
    {
        // NVorbis 0.10.5 can misplace a direct seek in the first page or reject
        // a padded final page. Decode through those boundaries from an earlier frame.
        long start = Math.Min(frame, Length / WaveFormat.BlockAlign - _pageFrames - 1);
        if (start <= _pageFrames) start = 0;
        long current = _position / WaveFormat.BlockAlign;
        if (start <= current && current <= frame) start = current;
        else if (start == 0)
        {
            _decoder.Dispose();
            _source.Position = 0;
            _decoder = new VorbisReader(_source, closeOnDispose: false);
        }
        else _decoder.SamplePosition = start;
        if (frame == start) return;
        Span<float> scratch = stackalloc float[2048];
        long skip = (frame - start) * WaveFormat.Channels;
        while (skip > 0)
        {
            int read = _decoder.ReadSamples(scratch[..(int)Math.Min(skip, scratch.Length)]);
            if (read == 0) throw new InvalidDataException();
            skip -= read;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        lock (_gate)
        {
            if (_disposed) return 0;
            int bytes = (int)Math.Min(count, Length - _position);
            bytes -= bytes % WaveFormat.BlockAlign;
            if (bytes == 0) return 0;
            var target = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, bytes));
            int written = _decoder.ReadSamples(target) * sizeof(float);
            _position += written;
            return written;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                if (!_disposed) { _disposed = true; _decoder.Dispose(); }
            }
        }
        base.Dispose(disposing);
    }
}
