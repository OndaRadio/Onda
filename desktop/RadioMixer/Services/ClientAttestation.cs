using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioMixer.Services;

internal sealed record AttestationInfo(
    string BuildId,
    string ClientVersion,
    string Jkt,
    string RawJson,
    bool HostVerified = true);

internal sealed class ClientVersionRevokedException(string message, string? minVersion = null) : HumanError(message)
{
    internal string? MinVersion { get; } = minVersion;
}

internal enum AttestationUnavailableReason
{
    None,
    NotSupported,
    MissingLibrary,
    UnsafePath,
    LoadFailed,
    HostMismatch
}

internal interface IClientAttestation
{
    bool IsAvailable { get; }
    AttestationUnavailableReason UnavailableReason => IsAvailable ? AttestationUnavailableReason.None : AttestationUnavailableReason.NotSupported;
    bool TryGetInfo(out AttestationInfo info);
    string SignChallengeJson(string nonce, long timestampUnix);
    string CreateDpopProof(string method, string htu, string? accessToken = null, string? dpopNonce = null, long? iatUnix = null);
}

internal static class ClientAttestation
{
    internal static IClientAttestation Default =>
#if RADIO_MIXER_PUBLIC_BUILD
        NoOpClientAttestation.Instance;
#else
        NativeClientAttestation.Instance;
#endif

    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string ComputeAth(string accessToken)
    {
        if (string.IsNullOrEmpty(accessToken))
            throw new ArgumentException("Access token is required to compute ath.", nameof(accessToken));
        byte[] utf8 = Encoding.UTF8.GetBytes(accessToken);
        try
        {
            byte[] hash = SHA256.HashData(utf8);
            try { return Base64Url(hash); }
            finally { CryptographicOperations.ZeroMemory(hash); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }
    }

    internal static AttestationInfo ParseInfoJson(string json)
    {
        string buildId = "";
        string clientVersion = "";
        string jkt = "";
        bool hostVerified = false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                buildId = root.Str("keyId", root.Str("buildId", root.Str("build_id")));
                clientVersion = root.Str("clientVersion", root.Str("client_version", root.Str("version")));
                jkt = root.Str("jkt", root.Str("thumbprint"));
                hostVerified = root.Yes("hostVerified");
            }
        }
        catch (JsonException) { }
        return new AttestationInfo(buildId, clientVersion, jkt, json, hostVerified);
    }
}

internal sealed class NoOpClientAttestation : IClientAttestation
{
    internal static readonly NoOpClientAttestation Instance = new();
    private NoOpClientAttestation() { }

    public bool IsAvailable => false;

    public bool TryGetInfo(out AttestationInfo info)
    {
        info = new("", "", "", "", HostVerified: false);
        return false;
    }

    public string SignChallengeJson(string nonce, long timestampUnix) =>
        throw new NotSupportedException("Client attestation is unavailable in this build.");

    public string CreateDpopProof(string method, string htu, string? accessToken = null, string? dpopNonce = null, long? iatUnix = null) =>
        throw new NotSupportedException("Client attestation is unavailable in this build.");
}

#if !RADIO_MIXER_PUBLIC_BUILD
internal sealed class NativeClientAttestation : IClientAttestation
{
    private const string LibraryName = "Onda.Attest.dll";
    private const uint LoadLibrarySearchApplicationDir = 0x00000200u;
    private const uint LoadLibrarySearchSystem32 = 0x00000800u;
    private const int HostVerificationFailed = -10;
    private const int DefaultBufferCap = 16384;
    private const int MaxBufferCap = 65536;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInfoFn(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? keySlot,
        [Out] byte[] outBuf,
        int outCap,
        out int outLen);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SignChallengeFn(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string nonce,
        long timestampUnix,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? keySlot,
        [Out] byte[] outBuf,
        int outCap,
        out int outLen);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SignDpopFn(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string method,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string htu,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? ath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dpopNonce,
        long iatUnix,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? keySlot,
        [Out] byte[] outBuf,
        int outCap,
        out int outLen);

    private sealed class LoadedNative
    {
        public IntPtr Handle;
        public GetInfoFn? GetInfo;
        public SignChallengeFn? SignChallenge;
        public SignDpopFn? SignDpop;
        public AttestationInfo? Info;
        public volatile bool Available;
        public volatile int Reason;
    }

    internal static readonly NativeClientAttestation Instance = new();
    private readonly Lazy<LoadedNative> _state;

    private NativeClientAttestation()
    {
        _state = new Lazy<LoadedNative>(LoadAndProbe, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public bool IsAvailable => _state.Value.Available;
    public AttestationUnavailableReason UnavailableReason => _state.Value.Available
        ? AttestationUnavailableReason.None
        : (AttestationUnavailableReason)_state.Value.Reason;

    public bool TryGetInfo(out AttestationInfo info)
    {
        var state = _state.Value;
        if (!state.Available || state.Info is not { } cached)
        {
            info = new("", "", "", "", HostVerified: false);
            return false;
        }
        info = cached;
        return true;
    }

    public string SignChallengeJson(string nonce, long timestampUnix)
    {
        if (string.IsNullOrWhiteSpace(nonce))
            throw new ArgumentException("Attestation challenge nonce is required.", nameof(nonce));
        var state = _state.Value;
        if (!state.Available || state.SignChallenge is not { } fn)
            throw new InvalidOperationException("Native client attestation is unavailable.");

        string json = InvokeUtf8(state, (buf, cap, out len) => fn(nonce, timestampUnix, null, buf, cap, out len), "OndaAttest_SignChallenge");
        return json;
    }

    public string CreateDpopProof(string method, string htu, string? accessToken = null, string? dpopNonce = null, long? iatUnix = null)
    {
        if (string.IsNullOrWhiteSpace(method))
            throw new ArgumentException("HTTP method is required.", nameof(method));
        if (string.IsNullOrWhiteSpace(htu))
            throw new ArgumentException("Canonical htu URI is required.", nameof(htu));
        var state = _state.Value;
        if (!state.Available || state.SignDpop is not { } fn)
            throw new InvalidOperationException("Native client attestation is unavailable.");

        string normalizedMethod = method.Trim().ToUpperInvariant();
        string? ath = string.IsNullOrEmpty(accessToken) ? null : ClientAttestation.ComputeAth(accessToken);
        string? nonce = string.IsNullOrEmpty(dpopNonce) ? null : dpopNonce;
        long iat = iatUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        return InvokeUtf8(state, (buf, cap, out len) => fn(normalizedMethod, htu, ath, nonce, iat, null, buf, cap, out len), "OndaAttest_SignDpop");
    }

    private delegate int NativeCall(byte[] outBuf, int outCap, out int outLen);

    private static string InvokeUtf8(LoadedNative state, NativeCall call, string operation)
    {
        int cap = DefaultBufferCap;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            byte[] buf = new byte[cap];
            try
            {
                int rc = call(buf, buf.Length, out int outLen);
                if (rc == HostVerificationFailed)
                {
                    state.Available = false;
                    state.Reason = (int)AttestationUnavailableReason.HostMismatch;
                    throw new InvalidOperationException($"{operation} rejected host integrity ({rc}).");
                }
                if (rc != 0)
                {
                    if (attempt == 0 && outLen > cap && outLen <= MaxBufferCap)
                    {
                        cap = outLen;
                        continue;
                    }
                    throw new InvalidOperationException($"{operation} failed with status {rc}.");
                }
                if (outLen <= 0 || outLen > buf.Length)
                    throw new InvalidOperationException($"{operation} returned invalid output length {outLen}.");
                while (outLen > 0 && buf[outLen - 1] == 0) outLen--;
                if (outLen == 0)
                    throw new InvalidOperationException($"{operation} returned empty payload.");
                return Encoding.UTF8.GetString(buf, 0, outLen);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buf);
            }
        }
        throw new InvalidOperationException($"{operation} exceeded buffer limit.");
    }

    private static bool HasReparseOrDevice(string path, bool requireFile)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            var attrs = File.GetAttributes(full);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return true;
            if (requireFile && (attrs & FileAttributes.Directory) != 0) return true;
            if (!requireFile && (attrs & FileAttributes.Directory) == 0) return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static bool HasUnsafeAncestors(string dirPath)
    {
        try
        {
            Workspace.AssertNoReparseAncestors(dirPath);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static LoadedNative LoadAndProbe()
    {
        var state = new LoadedNative { Reason = (int)AttestationUnavailableReason.LoadFailed };
        try
        {
            string baseDir = AppContext.BaseDirectory;
            if (string.IsNullOrWhiteSpace(baseDir)) { state.Reason = (int)AttestationUnavailableReason.UnsafePath; return state; }
            baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir));
            if (HasUnsafeAncestors(baseDir) || HasReparseOrDevice(baseDir, requireFile: false))
            {
                state.Reason = (int)AttestationUnavailableReason.UnsafePath;
                return state;
            }

            string dllPath = Path.Combine(baseDir, LibraryName);
            if (!File.Exists(dllPath))
            {
                state.Reason = (int)AttestationUnavailableReason.MissingLibrary;
                return state;
            }
            if (HasReparseOrDevice(dllPath, requireFile: true))
            {
                state.Reason = (int)AttestationUnavailableReason.UnsafePath;
                return state;
            }

            // Load strictly from the verified AppContext.BaseDirectory full path.
            // First try LOAD_LIBRARY_SEARCH_APPLICATION_DIR; if an OS crypto DLL in System32
            // (e.g., ncrypt.dll/bcrypt.dll) is statically imported, allow System32 only as dependency search dir.
            IntPtr handle = LoadLibraryExW(dllPath, IntPtr.Zero, LoadLibrarySearchApplicationDir);
            if (handle == IntPtr.Zero)
                handle = LoadLibraryExW(dllPath, IntPtr.Zero, LoadLibrarySearchApplicationDir | LoadLibrarySearchSystem32);
            if (handle == IntPtr.Zero)
            {
                state.Reason = (int)AttestationUnavailableReason.LoadFailed;
                return state;
            }

            if (!NativeLibrary.TryGetExport(handle, "OndaAttest_GetInfo", out IntPtr getInfoPtr) ||
                !NativeLibrary.TryGetExport(handle, "OndaAttest_SignChallenge", out IntPtr signChallengePtr) ||
                !NativeLibrary.TryGetExport(handle, "OndaAttest_SignDpop", out IntPtr signDpopPtr))
            {
                state.Reason = (int)AttestationUnavailableReason.LoadFailed;
                NativeLibrary.Free(handle);
                return state;
            }

            state.Handle = handle;
            state.GetInfo = Marshal.GetDelegateForFunctionPointer<GetInfoFn>(getInfoPtr);
            state.SignChallenge = Marshal.GetDelegateForFunctionPointer<SignChallengeFn>(signChallengePtr);
            state.SignDpop = Marshal.GetDelegateForFunctionPointer<SignDpopFn>(signDpopPtr);

            // Probe host integrity and key availability immediately (fail-closed on -10 or any error).
            byte[] buf = new byte[DefaultBufferCap];
            try
            {
                int rc = state.GetInfo(null, buf, buf.Length, out int outLen);
                if (rc != 0 || outLen <= 0 || outLen > buf.Length)
                {
                    state.Reason = (int)(rc == HostVerificationFailed ? AttestationUnavailableReason.HostMismatch : AttestationUnavailableReason.LoadFailed);
                    state.Handle = IntPtr.Zero;
                    state.GetInfo = null;
                    state.SignChallenge = null;
                    state.SignDpop = null;
                    NativeLibrary.Free(handle);
                    return state;
                }
                while (outLen > 0 && buf[outLen - 1] == 0) outLen--;
                if (outLen == 0)
                {
                    state.Reason = (int)AttestationUnavailableReason.LoadFailed;
                    state.Handle = IntPtr.Zero;
                    NativeLibrary.Free(handle);
                    return state;
                }
                string json = Encoding.UTF8.GetString(buf, 0, outLen);
                var parsed = ClientAttestation.ParseInfoJson(json);
                if (!parsed.HostVerified || string.IsNullOrEmpty(parsed.Jkt))
                {
                    state.Reason = (int)AttestationUnavailableReason.HostMismatch;
                    state.Handle = IntPtr.Zero;
                    state.GetInfo = null;
                    state.SignChallenge = null;
                    state.SignDpop = null;
                    NativeLibrary.Free(handle);
                    return state;
                }
                state.Info = parsed;
                state.Reason = (int)AttestationUnavailableReason.None;
                state.Available = true;
                return state;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buf);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (state.Handle != IntPtr.Zero)
            {
                try { NativeLibrary.Free(state.Handle); } catch { }
                state.Handle = IntPtr.Zero;
            }
            state.Available = false;
            return state;
        }
    }
}
#endif
