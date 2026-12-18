using System.Runtime.InteropServices;
using System.Text.Json;

namespace RadioMixer.Services;

// Only the worker owns a connection. Reading READY is sufficient for SET_ACTIVITY.
// Never request a Discord token, retain the READY user object or log the frames.
internal interface IDiscordIpc : IDisposable
{
    bool Connect(ref int slot);
    bool Send(byte[] frame);
    bool Poll();
}

internal sealed class DiscordIpc : IDiscordIpc
{
    private const string Library = "Onda.Discord.dll";
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    private byte[]? _input;
    private IntPtr _handle;

    internal static void VerifyInstallation()
    {
        var module = NativeLibrary.Load(Library, typeof(DiscordIpc).Assembly, Search);
        try
        {
            foreach (var symbol in new[] { nameof(OndaDiscordOpenFrom), nameof(OndaDiscordRead),
                nameof(OndaDiscordWrite), nameof(OndaDiscordClose) })
                _ = NativeLibrary.GetExport(module, symbol);
        }
        finally { NativeLibrary.Free(module); }
    }

    public bool Connect(ref int slot)
    {
        if (_handle != IntPtr.Zero) throw new InvalidOperationException();
        _handle = OndaDiscordOpenFrom(DiscordActivity.ClientId, 500, ref slot);
        if (_handle == IntPtr.Zero) return false;
        if (Read(2500) == Response.Ready) return true;
        // A Discord instance can accept the pipe during startup without
        // completing the handshake. Give the next running client a chance.
        slot = (slot + 1) % 10;
        return false;
    }

    public bool Send(byte[] frame) =>
        _handle != IntPtr.Zero && OndaDiscordWrite(_handle, frame, frame.Length, 400) == 1;

    // Drain replies and let the native transport answer PINGs between updates.
    public bool Poll()
    {
        for (int i = 0; i < 8; ++i)
        {
            var response = Read(0);
            if (response == Response.Error) return false;
            if (response == Response.Empty) break;
        }
        return true;
    }

    private enum Response { Empty, Ready, Other, Error }
    private Response Read(int timeout)
    {
        _input ??= new byte[65536];
        int n = OndaDiscordRead(_handle, _input, _input.Length, timeout);
        if (n <= 0) return n == 0 ? Response.Empty : Response.Error;
        try
        {
            using var json = JsonDocument.Parse(_input.AsMemory(0, n));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Response.Error;
            if (!root.TryGetProperty("evt", out var evt) || evt.ValueKind != JsonValueKind.String)
                return Response.Other;
            return evt.GetString() switch
            {
                "READY" => Response.Ready,
                "ERROR" => Response.Error,
                _ => Response.Other
            };
        }
        catch (JsonException) { return Response.Error; }
        finally { Array.Clear(_input, 0, n); }
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        OndaDiscordClose(_handle);
        _handle = IntPtr.Zero;
    }

    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr OndaDiscordOpenFrom([MarshalAs(UnmanagedType.LPUTF8Str)] string clientId, int timeoutMs, ref int slot);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int OndaDiscordRead(IntPtr handle, [Out] byte[] buffer, int capacity, int timeoutMs);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int OndaDiscordWrite(IntPtr handle, byte[] json, int size, int timeoutMs);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern void OndaDiscordClose(IntPtr handle);
}
