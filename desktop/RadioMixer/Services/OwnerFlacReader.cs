using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NAudio.Wave;

namespace RadioMixer.Services;

/// One complete FLAC owned by PlaybackBuffer. The source stays pinned until
/// dr_flac closes, and the caller can then clear the original bytes.
internal sealed class OwnerFlacReader : WaveStream
{
    private const string Dll = "RadioMixer.Streaming.dll";
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)]
    private static extern IntPtr RM_FlacOpen(IntPtr data, int count, out int rate, out int channels,
        out int bits, out long frames, out int error);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)]
    private static extern int RM_FlacRead(Decoder decoder, [Out] float[] pcm, int frames);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)]
    private static extern int RM_FlacSeek(Decoder decoder, long frame);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true)]
    private static extern void RM_FlacClose(IntPtr decoder);
    // No persistent native borrow here: a progressive packet is pinned only
    // for the duration of this call. A null output validates without copying.
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Dll, ExactSpelling = true, EntryPoint = "RM_FlacFrame")]
    internal static extern int DecodeFrame(byte[] packet, int count, int ordinal, long firstSample,
        [Out] float[]? samples, int capacity);

    private sealed class Decoder : SafeHandleZeroOrMinusOneIsInvalid
    {
        private GCHandle _pin;

        internal Decoder(byte[] bytes, int count, out int rate, out int channels, out int bits, out long frames)
            : base(true)
        {
            _pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                SetHandle(RM_FlacOpen(_pin.AddrOfPinnedObject(), count, out rate, out channels,
                    out bits, out frames, out int error));
                if (IsInvalid) throw new InvalidDataException(error switch
                {
                    2 => Loc.T("UnsupportedFlacFormat"),
                    3 => Loc.T("DamagedFlacTrack"),
                    4 => Loc.T("FlacTrackTooLarge"),
                    _ => Loc.T("InvalidFlacData")
                });
            }
            finally
            {
                if (IsInvalid) _pin.Free();
            }
        }

        protected override bool ReleaseHandle()
        {
            RM_FlacClose(handle);
            _pin.Free();
            return true;
        }
    }

    private readonly object _gate = new();
    private readonly Decoder _decoder;
    private readonly float[] _pcm = new float[4096 * 2];
    private long _position;
    internal int SourceBits { get; }
    public override WaveFormat WaveFormat { get; }
    public override long Length { get; }
    public override bool CanSeek => !_decoder.IsClosed;

    internal static OwnerFlacReader Open(byte[] bytes, int count)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (count <= 0 || count > bytes.Length)
            throw new InvalidDataException(Loc.T("InvalidFlacTrackSize"));
        var decoder = new Decoder(bytes, count, out int rate, out int channels, out int bits, out long frames);
        try { return new OwnerFlacReader(decoder, rate, channels, bits, frames); }
        catch { decoder.Dispose(); throw; }
    }

    private OwnerFlacReader(Decoder decoder, int rate, int channels, int bits, long frames)
    {
        _decoder = decoder;
        SourceBits = bits;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        Length = checked(frames * WaveFormat.BlockAlign);
    }

    // WaveStream positions are PCM bytes. A seek may arrive from the UI
    // during a WASAPI read, so move the native and managed cursors together.
    public override long Position
    {
        get { lock (_gate) return _position; }
        set
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_decoder.IsClosed, this);
                var frame = Math.Clamp(value, 0, Length) / WaveFormat.BlockAlign;
                var aligned = frame * WaveFormat.BlockAlign;
                if (aligned == _position) return;
                if (aligned < Length && RM_FlacSeek(_decoder, frame) == 0)
                    throw new InvalidDataException(Loc.T("FlacSeekFailed"));
                _position = aligned;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        lock (_gate)
        {
            if (_decoder.IsClosed) return 0;
            var align = WaveFormat.BlockAlign;
            var remaining = (int)Math.Min(count, Length - _position) / align;
            var written = 0;
            while (remaining > 0)
            {
                int frames = Math.Min(4096, remaining);
                if (RM_FlacRead(_decoder, _pcm, frames) != frames)
                    throw new InvalidDataException(Loc.T("DamagedFlacTrack"));
                int bytes = frames * align;
                Buffer.BlockCopy(_pcm, 0, buffer, offset + written, bytes);
                written += bytes;
                _position += bytes;
                remaining -= frames;
            }
            return written;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                _decoder.Dispose();
                Array.Clear(_pcm);
            }
        }
        base.Dispose(disposing);
    }
}
