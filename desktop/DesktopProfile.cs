namespace RadioMixer;

// Keep the trial separate from an already running installation. The .NET host,
// the WPF player and the native components are built with the same profile.
internal static class DesktopProfile
{
#if RADIO_MIXER_PRIVATE_PROFILE && RADIO_MIXER_DEVICE_LOGIN
    internal static bool DeviceLogin => true;
#else
    internal static bool DeviceLogin => false;
#endif
#if RADIO_MIXER_PRIVATE_PROFILE
    internal static bool IsPrivate => true;
    internal const int Port = 18128;
    internal const string PlaybackPipe = "RadioMixer.Playback.v1.Private";
    internal static string PersonalFolder => DeviceLogin ? "Personal-Private-Device" : "Personal-Private";
#else
    internal static bool IsPrivate => false;
    internal const int Port = 18126;
    internal const string PlaybackPipe = "RadioMixer.Playback.v1";
    internal const string PersonalFolder = "Personal";
#endif
    internal static readonly string Host = "127.0.0.1:" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal static readonly string Origin = "http://" + Host;
}
