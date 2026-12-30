using System.Runtime.InteropServices;

namespace RadioMixer.Services;

internal enum MediaSessionButton
{
    Play = 0,
    Pause = 1,
    Stop = 2,
    Next = 6,
    Previous = 7
}

internal enum MediaSessionPlaybackStatus
{
    Closed = 0,
    Changing = 1,
    Stopped = 2,
    Playing = 3,
    Paused = 4
}

/// Zero-dependency Windows System Media Transport Controls (SMTC) integration
/// over WinRT COM ABI. Registers ONDA as an active Windows multimedia session
/// so Windows Quick Settings, Lock Screen, Bluetooth AVRCP headsets, and
/// companion apps such as Sony Sound Connect display track metadata/artwork
/// and control playback without hijacking global VK_MEDIA hotkeys.
internal sealed class WindowsMediaSession : IDisposable
{
    private const string SmtcClassName = "Windows.Media.SystemMediaTransportControls";
    private const string TimelineClassName = "Windows.Media.SystemMediaTransportControlsTimelineProperties";
    private const string StreamRefClassName = "Windows.Storage.Streams.RandomAccessStreamReference";

    private static readonly Guid IidUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IidAgileObject = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
    private static readonly Guid IidSmtcInterop = new("ddb0472d-c911-4a1f-86d9-dc3d71a95f5a");
    private static readonly Guid IidSmtc = new("99fa3ff4-1742-42a6-902e-087d41f965ec");
    private static readonly Guid IidSmtc2 = new("ea98d2f6-7f3c-4af2-a586-72889808efb1");
    private static readonly Guid IidMusicProps2 = new("00368462-97d3-44b9-b00f-008afcefaf18");
    private static readonly Guid IidTimelineProps = new("5125316a-c3a2-475b-8507-93534dc88f15");
    private static readonly Guid IidButtonPressedHandler = new("0557e996-7b23-5bae-aa81-ea0d671143a4");
    private static readonly Guid IidPositionChangeHandler = new("44e34f15-bdc0-50a7-ace4-39e91fb753f1");
    private static readonly Guid IidRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");
    private static readonly Guid IidRandomAccessStreamRefStatics = new("857309dc-3fbf-4e7d-986f-ef3b1a07a964");

    private const int MediaPlaybackTypeMusic = 1;
    private const uint BsosDefault = 0;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, ref Guid iid, out nint factory);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoActivateInstance(nint activatableClassId, out nint instance);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out nint hstring);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint hstring);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shlwapi.dll", ExactSpelling = true)]
    private static extern nint SHCreateMemStream(byte[] pInit, uint cbInit);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int CreateRandomAccessStreamOverStream(nint stream, uint options, ref Guid riid, out nint ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceFn(nint self, ref Guid riid, out nint ppv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfacePtrFn(nint self, nint riidPtr, out nint ppv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint AddRefFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InvokeEventFn(nint self, nint sender, nint args);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetForWindowFn(nint self, nint appWindow, ref Guid riid, out nint smtc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutIntFn(nint self, int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutByteFn(nint self, byte value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutDoubleFn(nint self, double value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutLongFn(nint self, long value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutPtrFn(nint self, nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPtrFn(nint self, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIntFn(nint self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetLongFn(nint self, out long value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NoArgFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AddEventFn(nint self, nint handler, out long token);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RemoveEventFn(nint self, long token);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateFromStreamFn(nint self, nint stream, out nint streamRef);

    // Safe, ref-counted WinRT ITypedEventHandler + IAgileObject COM object.
    // Keeps itself pinned via GCHandle until the last COM Release() drops count to 0.
    private sealed class AgileEventHandler
    {
        private readonly Guid _iid;
        private readonly QueryInterfacePtrFn _qi;
        private readonly AddRefFn _addRef;
        private readonly ReleaseFn _release;
        private readonly InvokeEventFn _invoke;
        private Action<nint, nint>? _callback;
        private GCHandle _pin;
        private nint _vtable;
        private nint _comObject;
        private int _refCount = 1;
        private int _ownerReleased;

        internal nint ComPointer => _comObject;

        internal AgileEventHandler(Guid iid, Action<nint, nint> callback)
        {
            _iid = iid;
            _callback = callback;
            _qi = QueryInterfaceImpl;
            _addRef = AddRefImpl;
            _release = ReleaseImpl;
            _invoke = InvokeImpl;
            _pin = GCHandle.Alloc(this);
            _vtable = Marshal.AllocHGlobal(4 * IntPtr.Size);
            _comObject = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(_vtable, 0 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_qi));
            Marshal.WriteIntPtr(_vtable, 1 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_addRef));
            Marshal.WriteIntPtr(_vtable, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_release));
            Marshal.WriteIntPtr(_vtable, 3 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_invoke));
            Marshal.WriteIntPtr(_comObject, 0, _vtable);
        }

        internal void Detach()
        {
            Interlocked.Exchange(ref _callback, null);
            if (Interlocked.Exchange(ref _ownerReleased, 1) == 0)
                ReleaseImpl(_comObject);
        }

        private int QueryInterfaceImpl(nint self, nint riidPtr, out nint ppv)
        {
            if (riidPtr == 0)
            {
                ppv = 0;
                return unchecked((int)0x80004003); // E_POINTER
            }
            Guid requested = Marshal.PtrToStructure<Guid>(riidPtr);
            if (requested == IidUnknown || requested == _iid || requested == IidAgileObject)
            {
                Interlocked.Increment(ref _refCount);
                ppv = self;
                return 0;
            }
            ppv = 0;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        private uint AddRefImpl(nint self) => (uint)Interlocked.Increment(ref _refCount);

        private uint ReleaseImpl(nint self)
        {
            int remaining = Interlocked.Decrement(ref _refCount);
            if (remaining == 0)
            {
                nint obj = Interlocked.Exchange(ref _comObject, 0);
                nint vt = Interlocked.Exchange(ref _vtable, 0);
                if (obj != 0) Marshal.FreeHGlobal(obj);
                if (vt != 0) Marshal.FreeHGlobal(vt);
                GCHandle pin = _pin;
                if (pin.IsAllocated)
                {
                    _pin = default;
                    ThreadPool.UnsafeQueueUserWorkItem(static state =>
                    {
                        var handle = (GCHandle)state!;
                        if (handle.IsAllocated) handle.Free();
                    }, pin);
                }
            }
            return (uint)Math.Max(0, remaining);
        }

        private int InvokeImpl(nint self, nint sender, nint args)
        {
            try
            {
                Volatile.Read(ref _callback)?.Invoke(sender, args);
            }
            catch
            {
                // Never propagate managed exceptions across a WinRT ABI boundary.
            }
            return 0;
        }
    }

    private nint _smtc;
    private nint _smtc2;
    private nint _updater;
    private nint _timelineProps;
    private nint _streamRefStatics;
    private AgileEventHandler? _buttonHandler;
    private AgileEventHandler? _positionHandler;
    private long _buttonToken;
    private long _positionToken;
    private bool _hasButtonToken;
    private bool _hasPositionToken;
    private bool _disposed;

    private (bool Enabled, MediaSessionPlaybackStatus Status, bool Play, bool Pause, bool Stop, bool Prev, bool Next)? _lastState;
    private (string Title, string Artist, string Album)? _lastMetadata;
    private (long PositionMs, long DurationMs, bool CanSeek, bool IsPlaying, long TickMs)? _lastTimeline;

    internal bool IsAvailable => !_disposed && _smtc != 0;
    internal event Action<MediaSessionButton>? ButtonPressed;
    internal event Action<long>? SeekRequested;

    private WindowsMediaSession(nint smtc, nint smtc2, nint updater, nint timelineProps, nint streamRefStatics)
    {
        _smtc = smtc;
        _smtc2 = smtc2;
        _updater = updater;
        _timelineProps = timelineProps;
        _streamRefStatics = streamRefStatics;

        _buttonHandler = new AgileEventHandler(IidButtonPressedHandler, OnButtonPressedNative);
        if (Vtbl<AddEventFn>(_smtc, 32)(_smtc, _buttonHandler.ComPointer, out _buttonToken) >= 0)
            _hasButtonToken = true;

        if (_smtc2 != 0)
        {
            _positionHandler = new AgileEventHandler(IidPositionChangeHandler, OnPositionChangeNative);
            if (Vtbl<AddEventFn>(_smtc2, 13)(_smtc2, _positionHandler.ComPointer, out _positionToken) >= 0)
                _hasPositionToken = true;
        }
    }

    internal static WindowsMediaSession? TryCreate(nint hwnd)
    {
        if (hwnd == 0) return null;
        nint interop = 0, smtc = 0, smtc2 = 0, updater = 0, timeline = 0, streamRefStatics = 0;
        try
        {
            interop = GetActivationFactory(SmtcClassName, IidSmtcInterop);
            if (interop == 0) return null;

            Guid smtcIid = IidSmtc;
            int hr = Vtbl<GetForWindowFn>(interop, 6)(interop, hwnd, ref smtcIid, out smtc);
            if (hr < 0 || smtc == 0) return null;

            hr = Vtbl<GetPtrFn>(smtc, 8)(smtc, out updater);
            if (hr < 0 || updater == 0)
            {
                SafeRelease(ref smtc);
                return null;
            }

            smtc2 = QueryInterface(smtc, IidSmtc2);
            if (smtc2 != 0)
            {
                nint rawTimeline = ActivateInstance(TimelineClassName);
                if (rawTimeline != 0)
                {
                    timeline = QueryInterface(rawTimeline, IidTimelineProps);
                    SafeRelease(ref rawTimeline);
                }
            }

            streamRefStatics = GetActivationFactory(StreamRefClassName, IidRandomAccessStreamRefStatics);

            var session = new WindowsMediaSession(smtc, smtc2, updater, timeline, streamRefStatics);
            smtc = smtc2 = updater = timeline = streamRefStatics = 0;
            return session;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException or SEHException)
        {
            return null;
        }
        finally
        {
            SafeRelease(ref streamRefStatics);
            SafeRelease(ref timeline);
            SafeRelease(ref updater);
            SafeRelease(ref smtc2);
            SafeRelease(ref smtc);
            SafeRelease(ref interop);
        }
    }

    private void OnButtonPressedNative(nint sender, nint args)
    {
        if (_disposed || args == 0) return;
        if (Vtbl<GetIntFn>(args, 6)(args, out int rawButton) < 0) return;
        MediaSessionButton? mapped = rawButton switch
        {
            0 => MediaSessionButton.Play,
            1 => MediaSessionButton.Pause,
            2 => MediaSessionButton.Stop,
            6 => MediaSessionButton.Next,
            7 => MediaSessionButton.Previous,
            _ => null
        };
        if (mapped.HasValue) ButtonPressed?.Invoke(mapped.Value);
    }

    private void OnPositionChangeNative(nint sender, nint args)
    {
        if (_disposed || args == 0) return;
        if (Vtbl<GetLongFn>(args, 6)(args, out long ticks) < 0) return;
        long ms = Math.Max(0, ticks / TimeSpan.TicksPerMillisecond);
        SeekRequested?.Invoke(ms);
    }

    internal void UpdateState(bool enabled, MediaSessionPlaybackStatus status,
        bool canPlay, bool canPause, bool canStop, bool canPrevious, bool canNext)
    {
        if (_disposed || _smtc == 0) return;
        var next = (enabled, status, canPlay, canPause, canStop, canPrevious, canNext);
        if (_lastState == next) return;
        _lastState = next;
        try
        {
            Vtbl<PutByteFn>(_smtc, 11)(_smtc, enabled ? (byte)1 : (byte)0);
            Vtbl<PutByteFn>(_smtc, 13)(_smtc, canPlay ? (byte)1 : (byte)0);
            Vtbl<PutByteFn>(_smtc, 17)(_smtc, canPause ? (byte)1 : (byte)0);
            Vtbl<PutByteFn>(_smtc, 15)(_smtc, canStop ? (byte)1 : (byte)0);
            Vtbl<PutByteFn>(_smtc, 25)(_smtc, canPrevious ? (byte)1 : (byte)0);
            Vtbl<PutByteFn>(_smtc, 27)(_smtc, canNext ? (byte)1 : (byte)0);
            Vtbl<PutIntFn>(_smtc, 7)(_smtc, (int)status);
            if (_smtc2 != 0 && status is MediaSessionPlaybackStatus.Playing or MediaSessionPlaybackStatus.Paused)
                Vtbl<PutDoubleFn>(_smtc2, 11)(_smtc2, status == MediaSessionPlaybackStatus.Playing ? 1.0 : 0.0);
        }
        catch (COMException) { }
    }

    internal void UpdateMetadata(string title, string artist, string album, bool clearThumbnail = false)
    {
        if (_disposed || _updater == 0) return;
        string cleanTitle = title ?? "";
        string cleanArtist = artist ?? "";
        string cleanAlbum = album ?? "";
        var key = (cleanTitle, cleanArtist, cleanAlbum);
        if (!clearThumbnail && _lastMetadata == key) return;
        _lastMetadata = key;

        nint musicProps = 0, musicProps2 = 0;
        try
        {
            if (Vtbl<PutIntFn>(_updater, 7)(_updater, MediaPlaybackTypeMusic) < 0) return;
            if (Vtbl<GetPtrFn>(_updater, 12)(_updater, out musicProps) < 0 || musicProps == 0) return;

            SetHStringProperty(musicProps, 7, cleanTitle);
            SetHStringProperty(musicProps, 11, cleanArtist);
            SetHStringProperty(musicProps, 9, cleanArtist);

            musicProps2 = QueryInterface(musicProps, IidMusicProps2);
            if (musicProps2 != 0)
                SetHStringProperty(musicProps2, 7, cleanAlbum);

            if (clearThumbnail)
                Vtbl<PutPtrFn>(_updater, 11)(_updater, 0);

            Vtbl<NoArgFn>(_updater, 17)(_updater);
        }
        catch (COMException) { }
        finally
        {
            SafeRelease(ref musicProps2);
            SafeRelease(ref musicProps);
        }
    }

    internal void UpdateThumbnail(byte[]? imageBytes)
    {
        if (_disposed || _updater == 0) return;
        if (imageBytes is not { Length: >= 8 } || _streamRefStatics == 0)
        {
            try
            {
                Vtbl<PutPtrFn>(_updater, 11)(_updater, 0);
                Vtbl<NoArgFn>(_updater, 17)(_updater);
            }
            catch (COMException) { }
            return;
        }

        nint iStream = 0, ras = 0, streamRef = 0;
        try
        {
            iStream = SHCreateMemStream(imageBytes, (uint)imageBytes.Length);
            if (iStream == 0) return;

            Guid rasIid = IidRandomAccessStream;
            if (CreateRandomAccessStreamOverStream(iStream, BsosDefault, ref rasIid, out ras) < 0 || ras == 0)
                return;

            if (Vtbl<CreateFromStreamFn>(_streamRefStatics, 8)(_streamRefStatics, ras, out streamRef) < 0 || streamRef == 0)
                return;

            Vtbl<PutPtrFn>(_updater, 11)(_updater, streamRef);
            Vtbl<NoArgFn>(_updater, 17)(_updater);
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException) { }
        finally
        {
            SafeRelease(ref streamRef);
            SafeRelease(ref ras);
            SafeRelease(ref iStream);
        }
    }

    internal void UpdateTimeline(long positionMs, long durationMs, bool canSeek, bool isPlaying, bool force = false)
    {
        if (_disposed || _smtc2 == 0 || _timelineProps == 0 || durationMs <= 0) return;
        long clampedPos = Math.Clamp(positionMs, 0, durationMs);
        long now = Environment.TickCount64;
        if (!force && _lastTimeline is { } prev &&
            prev.DurationMs == durationMs &&
            prev.CanSeek == canSeek &&
            prev.IsPlaying == isPlaying)
        {
            if (!isPlaying)
            {
                if (Math.Abs(clampedPos - prev.PositionMs) < 500) return;
            }
            else if (now - prev.TickMs < 4000)
            {
                long expectedPos = prev.PositionMs + (now - prev.TickMs);
                if (Math.Abs(clampedPos - expectedPos) < 1500 && Math.Abs(clampedPos - prev.PositionMs) < 4500)
                    return;
            }
        }
        _lastTimeline = (clampedPos, durationMs, canSeek, isPlaying, now);
        try
        {
            long endTicks = durationMs * TimeSpan.TicksPerMillisecond;
            long posTicks = clampedPos * TimeSpan.TicksPerMillisecond;
            Vtbl<PutLongFn>(_timelineProps, 7)(_timelineProps, 0);
            Vtbl<PutLongFn>(_timelineProps, 9)(_timelineProps, endTicks);
            Vtbl<PutLongFn>(_timelineProps, 11)(_timelineProps, 0);
            Vtbl<PutLongFn>(_timelineProps, 13)(_timelineProps, canSeek ? endTicks : 0);
            Vtbl<PutLongFn>(_timelineProps, 15)(_timelineProps, posTicks);
            Vtbl<PutPtrFn>(_smtc2, 12)(_smtc2, _timelineProps);
        }
        catch (COMException) { }
    }

    internal void Clear()
    {
        if (_disposed || _smtc == 0) return;
        _lastMetadata = null;
        _lastTimeline = null;
        UpdateState(false, MediaSessionPlaybackStatus.Closed, false, false, false, false, false);
        if (_updater != 0)
        {
            try
            {
                Vtbl<NoArgFn>(_updater, 16)(_updater);
                Vtbl<NoArgFn>(_updater, 17)(_updater);
            }
            catch (COMException) { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Clear();
        _disposed = true;
        if (_hasButtonToken && _smtc != 0)
        {
            _hasButtonToken = false;
            try { Vtbl<RemoveEventFn>(_smtc, 33)(_smtc, _buttonToken); } catch (COMException) { }
        }
        if (_hasPositionToken && _smtc2 != 0)
        {
            _hasPositionToken = false;
            try { Vtbl<RemoveEventFn>(_smtc2, 14)(_smtc2, _positionToken); } catch (COMException) { }
        }
        _buttonHandler?.Detach();
        _buttonHandler = null;
        _positionHandler?.Detach();
        _positionHandler = null;
        SafeRelease(ref _streamRefStatics);
        SafeRelease(ref _timelineProps);
        SafeRelease(ref _updater);
        SafeRelease(ref _smtc2);
        SafeRelease(ref _smtc);
    }

    private static T Vtbl<T>(nint comPtr, int slot) where T : Delegate
    {
        nint vtbl = Marshal.ReadIntPtr(comPtr);
        nint fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    private static nint QueryInterface(nint comPtr, Guid iid)
    {
        if (comPtr == 0) return 0;
        int hr = Vtbl<QueryInterfaceFn>(comPtr, 0)(comPtr, ref iid, out nint result);
        return hr >= 0 ? result : 0;
    }

    private static void SafeRelease(ref nint ptr)
    {
        nint value = ptr;
        ptr = 0;
        if (value == 0) return;
        try { Vtbl<ReleaseFn>(value, 2)(value); } catch (COMException) { }
    }

    private static nint GetActivationFactory(string className, Guid iid)
    {
        nint hs = CreateHString(className);
        if (hs == 0) return 0;
        try
        {
            int hr = RoGetActivationFactory(hs, ref iid, out nint factory);
            return hr >= 0 ? factory : 0;
        }
        finally
        {
            WindowsDeleteString(hs);
        }
    }

    private static nint ActivateInstance(string className)
    {
        nint hs = CreateHString(className);
        if (hs == 0) return 0;
        try
        {
            int hr = RoActivateInstance(hs, out nint instance);
            return hr >= 0 ? instance : 0;
        }
        finally
        {
            WindowsDeleteString(hs);
        }
    }

    private static nint CreateHString(string value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        return WindowsCreateString(value, (uint)value.Length, out nint hs) >= 0 ? hs : 0;
    }

    private static void SetHStringProperty(nint comPtr, int slot, string value)
    {
        nint hs = CreateHString(value);
        try
        {
            Vtbl<PutPtrFn>(comPtr, slot)(comPtr, hs);
        }
        finally
        {
            if (hs != 0) WindowsDeleteString(hs);
        }
    }
}
