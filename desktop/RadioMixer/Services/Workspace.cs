using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace RadioMixer.Services;

internal sealed record StationSource(string PlaylistId,string Profile,string TidalProfile,bool IsPublic,bool CustomTitle=false)
{
    // Reconcile against ONDA after restoring a local TIDAL cache. Don't store
    // market restrictions, track names or a copy of the import report.
    public bool CheckPlaybackCatalog {get;init;}
}
internal sealed record SpotifyStationSource(string PlaylistId,string Profile,string SpotifyProfile,bool IsPublic,bool CustomTitle=false);
internal sealed record AppleMusicStationSource(string Storefront,string PlaylistId,string Url,string Profile,bool CustomTitle=false,string LastModified="",string LastSourceHash="");
internal sealed record AppleMusicAccountLink(string Storefront,string PlaylistId,string Url,string Profile,string TargetProvider,string TargetPlaylistId,string TargetAccountKey,string LastModified="",string LastSourceHash="");
internal sealed record DetectedPortal(string Name,string ExePath,string Folder,string ModsDir,bool LoaderInstalled,bool IsRunning);

// A sidebar playlist group (local or synced from Spotify/TIDAL). Keys use the same provider/account identity as pins.
// Never remove a member just because a provider is offline or still loading.
internal sealed record PlaylistFolder(string Id,string Owner,string Name,bool Collapsed,string[] Keys,string? Source=null)
{
    internal const int MaxNameLength=64;
    internal const int MaxFolders=512;

    internal static string? SanitizeSource(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw))return null;
        string trimmed=raw.Trim();
        if(trimmed.Length>128 || trimmed.Any(char.IsControl))return null;
        if(trimmed.StartsWith("tidal:",StringComparison.Ordinal))
        {
            string id=trimmed[6..].Trim();
            return id.Length>0 ? "tidal:"+id.ToLowerInvariant() : null;
        }
        if(trimmed.StartsWith("spotify:",StringComparison.Ordinal))
        {
            string id=trimmed[8..].Trim();
            return id.Length>0 ? "spotify:"+id : null;
        }
        return null;
    }

    internal static List<PlaylistFolder> Sanitize(List<PlaylistFolder>? raw)
    {
        if(raw is not {Count:>0})return [];
        var result=new List<PlaylistFolder>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        var sources=new HashSet<(string Owner,string Source)>();
        var members=new HashSet<(string Owner,string Key)>();
        foreach(var folder in raw)
        {
            if(result.Count>=MaxFolders)break;
            string trimmedName=folder?.Name?.Trim()??"";
            if(folder==null || !Guid.TryParseExact(folder.Id,"N",out _) ||
               !Workspace.IsValidPlaylistOrderKey(folder.Owner) || trimmedName.Length==0 ||
               trimmedName.Length>MaxNameLength || trimmedName.Any(char.IsControl) || !ids.Add(folder.Id))continue;
            string? source=SanitizeSource(folder.Source);
            if(source!=null && !sources.Add((folder.Owner,source)))continue;
            var keys=new List<string>();
            foreach(var key in folder.Keys??[])
            {
                if(members.Count>=Workspace.MaxPlaylistOrderEntries)break;
                if(Workspace.IsValidPlaylistOrderKey(key) && members.Add((folder.Owner,key)))keys.Add(key);
            }
            result.Add(folder with {Name=trimmedName,Keys=keys.ToArray(),Source=source});
        }
        return result;
    }

    // Replace only the explicitly selected memberships. Other accounts, pins
    // and playlists absent from the current library keep their original slots.
    internal static List<PlaylistFolder> Move(List<PlaylistFolder> folders,string owner,
        IReadOnlySet<string> keys,string? destination)
    {
        if(destination!=null && !folders.Any(f=>f.Owner==owner && f.Id==destination))return folders;
        return folders.Select(folder=>
        {
            if(folder.Owner!=owner)return folder;
            if(folder.Id==destination)return folder with {Keys=folder.Keys.Union(keys,StringComparer.Ordinal).ToArray()};
            if(!folder.Keys.Any(keys.Contains))return folder;
            return folder with {Keys=folder.Keys.Where(key=>!keys.Contains(key)).ToArray()};
        }).ToList();
    }
}

internal sealed class Preferences
{
    // Empty follows the Windows display language. This stays in local settings.
    public string UiLanguage {get;set;} = "";
    // Older settings omit this field and keep the original music + game experience.
    // Only a new installation starts with a pending (null) choice.
    public bool? GameIntegration {get;set;} = true;
    // Absent in older settings. Keep the existing music / game choice on upgrade.
    public bool LocalOnly {get;set;}
    // Null leaves the sidebar responsive until the user picks a size.
    public bool? CollapsedLibrary {get;set;}
    public bool? ShowNowPlaying {get;set;}
    public bool MiniAlwaysOnTop {get;set;}
    public string AudioOutputId {get;set;} = "";
    public Dictionary<string,int> PlaylistPins {get;set;} = [];
    public Dictionary<string,int> SidebarPlaylistOrder {get;set;} = [];
    public List<PlaylistFolder> PlaylistFolders {get;set;} = [];
    public HashSet<string> RemoteFolderPinMigratedOwners {get;set;} = [];
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string,JsonElement>? ExtensionData {get;set;}
    public string GamePath {get;set;} = "";
    public string VodkaModsPath {get;set;} = "";
    public string PrimaryStation {get;set;} = "";
    public string Community {get;set;} = Endpoints.Existing;
    public string CustomServerUrl {get;set;} = "";
    public bool AutoUpdate {get;set;} = true;
    public bool DiscordPresence {get;set;} = true;
    public double PreviewVolume {get;set;} = .5;
    public bool Shuffle {get;set;}
    public int DjRotation {get;set;}
    public bool CompactAnimations {get;set;}
    public bool BrowseTidal {get;set;}
    public bool PendingPersonalLogout {get;set;}
    public bool PersonalStationsInitialized {get;set;}
    public string LastMode {get;set;} = "";
    public string PersonalKey {get;set;} = "";
    public string PersonalLast {get;set;} = "";
    public List<Track> Favorites {get;set;} = [];
    public List<Track> Played {get;set;} = [];
    public List<Station> CommunityStations {get;set;} = [];
    public List<Station> PersonalStations {get;set;} = [];
    public List<Station> DisabledStations {get;set;} = [];
    public Dictionary<string,string> TidalMirrors {get;set;} = [];
    public Dictionary<string,string> SpotifyMirrors {get;set;} = [];
    public Dictionary<string,StationSource> StationSources {get;set;} = [];
    public Dictionary<string,SpotifyStationSource> SpotifySources {get;set;} = [];
    public Dictionary<string,AppleMusicStationSource> AppleMusicSources {get;set;} = [];
    public Dictionary<string,AppleMusicAccountLink> AppleMusicAccountLinks {get;set;} = [];
    public Dictionary<long,string> TrackCovers {get;set;} = [];
    public string LastCleanupVersion {get;set;} = "";
}

internal sealed class TidalLibraryCache
{
    public int Version {get;set;} = 1;
    public string LibraryKey {get;set;} = "";
    public DateTimeOffset SavedUtc {get;set;}
    public bool FavoritesComplete {get;set;}
    public int FavoritesTotal {get;set;}
    public int FavoritesReportedTotal {get;set;}
    public List<Track> FavoriteTracks {get;set;} = [];
    public List<long> FavoriteIds {get;set;} = [];
    public List<Mix> Playlists {get;set;} = [];
    public List<string> HydratedIds {get;set;} = [];
    public List<string> CustomCoverIds {get;set;} = [];
    public List<string> ZeroReportedIds {get;set;} = [];
    public Dictionary<string,int> ReportedTotals {get;set;} = new(StringComparer.OrdinalIgnoreCase);
}

internal static class Endpoints
{
#if RADIO_MIXER_PUBLIC_BUILD
    private static string _configuredOrigin = "";
    public static string Existing
    {
        get
        {
            string configured = Volatile.Read(ref _configuredOrigin);
            if (configured.Length > 0) return configured;
            return NormalizeBaseOrigin(Environment.GetEnvironmentVariable("ONDA_API_URL"));
        }
    }
    public static string Protected => Existing is { Length: > 0 } origin ? origin + "/desktop" : "";
    public static readonly string Personal = DesktopProfile.Origin;
    internal static bool AllowLoopbackForTests = true;
    internal static string[]? TestMediaCdnSuffixes;

    internal static IReadOnlyList<string> MediaCdnSuffixes =>
        TestMediaCdnSuffixes ?? ParseCdnSuffixes(Environment.GetEnvironmentVariable("ONDA_MEDIA_CDN_SUFFIXES"));

    internal static void SetCustomServer(string? raw) =>
        Volatile.Write(ref _configuredOrigin, NormalizeBaseOrigin(raw));

    internal static string NormalizeBaseOrigin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim().TrimEnd('/');
        if (trimmed.Length == 0 || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return "";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return "";
        if (uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return "";
        if (uri.AbsolutePath is not ("/" or "/desktop")) return "";
        string authority = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return CommunityAllowed(authority) ? authority : "";
    }

    public static bool CommunityAllowed(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        if (uri.AbsolutePath is not ("/" or "/desktop")) return false;
        if (value != uri.GetLeftPart(UriPartial.Path).TrimEnd('/')) return false;
        if (uri.Scheme == "https" && uri.HostNameType == UriHostNameType.Dns && uri.Port is >= 1 and <= 65535)
            return true;
        if (uri.Scheme == "http" && uri.Host == "127.0.0.1" &&
            uri.Port is >= 1024 and <= 65535 and not (18126 or 18128))
            return true;
        return false;
    }
#else
    private static string ReadAssemblyMetadata(string key) =>
        typeof(Endpoints).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.Ordinal))
            ?.Value?.Trim().TrimEnd('/') ?? "";

    public static readonly string Existing = ReadAssemblyMetadata("RadioMixer.ApiOrigin");
    public static readonly string Protected = Existing.Length > 0 ? Existing + "/desktop" : "";
    public static readonly string SiteOrigin = ReadAssemblyMetadata("RadioMixer.SiteOrigin");
    public static readonly string Personal = DesktopProfile.Origin;
    internal static string[]? TestMediaCdnSuffixes;
    private static readonly string[] BuiltInMediaCdnSuffixes = DecodeMediaCdnSuffixes(ReadAssemblyMetadata("RadioMixer.MediaCdn"));

    internal static IReadOnlyList<string> MediaCdnSuffixes => TestMediaCdnSuffixes ?? BuiltInMediaCdnSuffixes;

    private static string[] DecodeMediaCdnSuffixes(string encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return [];
        try
        {
            byte[] raw = Convert.FromBase64String(encoded.Trim());
            for (int i = 0; i < raw.Length; i++) raw[i] ^= 0x5A;
            string decoded = System.Text.Encoding.ASCII.GetString(raw);
            return ParseCdnSuffixes(decoded);
        }
        catch (FormatException)
        {
            return [];
        }
    }
#if DEBUG
    internal static bool AllowLoopbackForTests = true;
#else
    internal static bool AllowLoopbackForTests;
#endif
    public static bool CommunityAllowed(string value) =>
        (Existing.Length > 0 && (value == Existing || value == Protected)) ||
        AllowLoopbackForTests &&
        Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.Scheme=="http" && uri.Host=="127.0.0.1" &&
        uri.Port>=1024 && uri.Port is not (18126 or 18128) && uri.UserInfo=="" && uri.Query=="" && uri.Fragment=="" &&
        (uri.AbsolutePath=="/" || uri.AbsolutePath=="/desktop") && value == uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
#endif

    private static string[] ParseCdnSuffixes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var list = new List<string>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string s = part.ToLowerInvariant();
            if (s.Length is < 4 or > 128 || s[0] != '.' || s.EndsWith('.') || s.Contains("..", StringComparison.Ordinal))
                continue;
            bool ok = true;
            foreach (char c in s)
            {
                if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-')) { ok = false; break; }
            }
            if (ok && !list.Contains(s, StringComparer.OrdinalIgnoreCase)) list.Add(s);
        }
        return [.. list];
    }
}

internal sealed class Workspace
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 30,
        ReadCommentHandling=JsonCommentHandling.Skip,
        AllowTrailingCommas=true,
        Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    internal static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        MaxDepth = 30,
        Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly object _tidalCacheGate = new();
    private readonly object _spotifyCacheGate = new();
    private readonly object _spotifySessionGate = new();
    private static readonly byte[] SpotifySessionEntropy = Encoding.UTF8.GetBytes("ONDA.SpotifySession.v1");
    public string TidalCacheFile => Path.Combine(Storage,"tidal-cache.json");
    public string SpotifyUserFile => Path.Combine(Storage,"spotify-session.bin");
    public string SpotifyCacheFile => Path.Combine(Storage,"spotify-cache.json");
    public string Folder {get;}
    public string Storage {get;}
    public string DataDir {get;}
    private readonly bool _usesDefaultStorage;
    public bool PrivateProfile {get;}
    public Preferences Prefs {get;}
    public JsonObject Config {get; private set;}
    public bool InvalidConfig {get; private set;}
    public string Origin {get; private set;}
    // The consent for a personal library does not authorize an in-game audio source.
    // Keep the installed radio configuration intact while viewing that library.
    private List<Station>? _radioStations;
    private string? _libraryIdentity;
    public bool LibraryOnly => _radioStations!=null;
    public ProfileMode Mode => LibraryOnly || Origin == Endpoints.Personal ? ProfileMode.Personal : ProfileMode.Community;
    private const string RegistrySubKey = @"Software\RadioMixer";
    public string RadioFile => Path.Combine(DataDir,"RadioPlugin.json");
    public string LastFile => Path.Combine(DataDir,"RadioLastStation.txt");
    public string PrefsFile => Path.Combine(Storage,"settings.json");
    public string PlaybackFile(string origin,string userId) =>
        Path.Combine(Storage,"playback-"+Fingerprint(origin+"\n"+userId)+".json");
    public string PluginFile => Path.Combine(Folder,"RadioPlugin.dll");
    public string LoaderSourceFile => Path.Combine(Folder,"OndaRadioLoader.dll");
    public string InjectorFile => Path.Combine(Folder,"RadioInjector.exe");
    public bool LoaderBundled => File.Exists(LoaderSourceFile) && File.Exists(PluginFile);
    public bool InjectorBundled => File.Exists(InjectorFile);
    public string GameFile => Prefs.GamePath;
    public const string DefaultStationName = "ONDA Radio";
    public string MainStation => Get("station_name","") is {Length:>0} name ? name : DefaultStationName;
    public Dictionary<string,Mix> Snapshot {get;} = new(StringComparer.Ordinal);
    public Dictionary<long,Track> Tracks {get;} = [];
    public List<Station> Stations {get;} = [];
    // This reserved wheel slot must never be treated as a remote playlist ID.
    internal const string LocalStationId = "local_files";
    private static bool IsWheelId(string? id,bool personal) => id == LocalStationId || Format.ValidId(id,personal);
    public List<Track> History {get;} = [];
    public string LastStation {get;private set;} = "DJ_MIXER";
    private bool _lastStationExplicit;
    private readonly string? _warningKey;
    public string? Warning => _warningKey==null?null:Loc.T(_warningKey);
    public bool IsPersonal => Mode==ProfileMode.Personal;
    // The existing website can handle profiles even before the protected radio is published.
    // A site session must never be treated as a playback grant, or sent to the desktop gateway.
    public bool SiteProfile => Endpoints.Protected.Length > 0 && Prefs.Community==Endpoints.Protected && Get("launcher_profile","")=="site";
    public string AccountOrigin => SiteProfile ? Endpoints.Existing : Prefs.Community;
    public string ClientOrigin => IsPersonal ? Endpoints.Personal : AccountOrigin;
    public bool RequiresProfile => IsPersonal || Origin.Length==0 || Origin!=Endpoints.Existing || Get("launcher_auth",false);
    public string UserFile => Path.Combine(Storage,"google-"+Fingerprint(AccountOrigin)+".bin");
    private byte[]? _lastHash;
    private static string Fingerprint(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];

    internal static string DefaultStoragePath(bool privateProfile)
    {
        string localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OndaRadio");
        return privateProfile ? Path.Combine(localRoot, "Private") : localRoot;
    }

    internal static string SingleInstanceMutexName(bool privateProfile, string? storageOverride = null)
    {
        string resolved = string.IsNullOrWhiteSpace(storageOverride)
            ? DefaultStoragePath(privateProfile)
            : storageOverride;
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved)).ToUpperInvariant();
        string profileTag = privateProfile ? "private" : "standard";
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileTag + "|" + normalized)))[..16];
        return "ONDA.Profile." + (privateProfile ? "Private." : "") + hash;
    }

    internal static void AssertNoReparseAncestors(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new IOException("Invalid path.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Network paths are not allowed.");
        string? root = Path.GetPathRoot(full);
        string? current = full;
        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(current, root, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(current + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new IOException("Reparse points are not allowed.");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            current = Path.GetDirectoryName(current);
        }
    }

    public Workspace(string folder, string? storage = null, bool privateProfile = false)
    {
        PrivateProfile = DesktopProfile.IsPrivate || privateProfile;
        Folder = Path.GetFullPath(folder);
        bool defaultStorage = storage == null;
        _usesDefaultStorage = defaultStorage;
        Storage = Path.GetFullPath(storage ?? DefaultStoragePath(PrivateProfile));
        DataDir = defaultStorage ? Storage : Folder;
        AssertNoReparseAncestors(Folder);
        AssertNoReparseAncestors(Storage);
        AssertNoReparseAncestors(DataDir);
        Directory.CreateDirectory(Storage);
        if (defaultStorage) MigrateLegacyStorage(Folder, Storage, PrivateProfile);
        Prefs = TryRead<Preferences>(PrefsFile, 16_000_000) ?? new Preferences
        {
            GameIntegration = PrivateProfile || File.Exists(LastFile) ? true : null
        };
        if(PrivateProfile)Prefs.AutoUpdate=false;
#if RADIO_MIXER_PUBLIC_BUILD
        Prefs.CustomServerUrl ??= "";
        Endpoints.SetCustomServer(Prefs.CustomServerUrl);
#endif
        Prefs.Favorites ??= []; Prefs.Played ??= [];
        Prefs.PlaylistPins = SanitizePlaylistOrder(Prefs.PlaylistPins);
        Prefs.SidebarPlaylistOrder = SanitizePlaylistOrder(Prefs.SidebarPlaylistOrder);
        Prefs.PlaylistFolders = PlaylistFolder.Sanitize(Prefs.PlaylistFolders);
        if(string.IsNullOrWhiteSpace(Prefs.AudioOutputId) || Prefs.AudioOutputId.Length>1024 ||
           Prefs.AudioOutputId.Any(char.IsControl))Prefs.AudioOutputId="";
        Prefs.CommunityStations ??= []; Prefs.PersonalStations ??= [];
        Prefs.DisabledStations ??= [];
        Prefs.TidalMirrors ??= [];
        Prefs.SpotifyMirrors ??= [];
        Prefs.StationSources ??= [];
        Prefs.SpotifySources ??= [];
        Prefs.AppleMusicSources ??= [];
        Prefs.AppleMusicAccountLinks ??= [];
        Prefs.TrackCovers ??= [];
        Prefs.LastCleanupVersion = SanitizeCleanupVersion(Prefs.LastCleanupVersion);
        Prefs.PreviewVolume = VolumeScale.Sanitize(Prefs.PreviewVolume, .5);
        if (!Endpoints.CommunityAllowed(Prefs.Community ?? "")) Prefs.Community = Endpoints.Existing;
        // The ZIP ships a template so extracting an upgrade cannot replace an existing radio
        // configuration. The plugin and the user still see the usual RadioPlugin.json.
        var defaults=Path.Combine(Folder,"RadioPlugin.defaults.json");
        if(!File.Exists(RadioFile) && File.Exists(defaults) && (PrivateProfile || Endpoints.Protected.Length>0))
        {
            AssertNoReparseAncestors(defaults);
            AssertNoReparseAncestors(RadioFile);
            var sample=TryRead<JsonObject>(defaults,1024*1024);
            if(sample==null || sample["api_base_url"]?.ToString()!=(PrivateProfile?Endpoints.Personal:Endpoints.Protected) ||
               sample["launcher_auth"] is not JsonValue auth || !auth.TryGetValue<bool>(out var enabled) || !enabled ||
               sample["launcher_profile"]?.ToString()!=(PrivateProfile?"personal":"site") || sample["custom_playlists"] is not JsonArray {Count:0})
                throw new HumanError(Loc.T("InvalidRadioTemplate"));
            var temp=RadioFile+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(sample,Json));
                File.Move(temp,RadioFile,false);
            }
            finally {if(File.Exists(temp))File.Delete(temp);}
        }
        var cfg = TryRead<JsonObject>(RadioFile, 1024*1024);
        InvalidConfig = cfg == null && File.Exists(RadioFile);
        Config = cfg ?? new JsonObject();
        // Update the former stock label without changing the saved station ID or custom names.
        if (Get("station_name","")=="DJ MIXER") Config["station_name"]=DefaultStationName;
        if (InvalidConfig) _warningKey = "RadioConfigUnreadable";
        if (cfg != null) _lastHash = SHA256.HashData(File.ReadAllBytes(RadioFile));
        var origin = Get("api_base_url",Prefs.Community ?? Endpoints.Existing).TrimEnd('/');
        if(PrivateProfile && (origin!=Endpoints.Personal || !Get("launcher_auth",false) || Get("launcher_profile","")!="personal"))
            throw new HumanError(Loc.T("UsePersonalConfig"));
#if RADIO_MIXER_PUBLIC_BUILD
        if (origin.Length > 0 && origin != Endpoints.Personal && !Endpoints.CommunityAllowed(origin))
        {
            InvalidConfig = true;
            _warningKey = "ConfigDomainMismatch";
            origin = Endpoints.Existing;
        }
#else
        if (origin != Endpoints.Personal && !Endpoints.CommunityAllowed(origin))
        {
            InvalidConfig = true;
            _warningKey = "ConfigDomainMismatch";
            origin = Endpoints.Existing;
        }
#endif
        if (cfg != null && !InvalidConfig && !PrivateProfile && File.Exists(RadioFile) &&
            DjProgramme.TryUpgradeLegacyMoodQueries(Config))
        {
            try
            {
                var upgradedBytes = JsonSerializer.SerializeToUtf8Bytes(Config, Json);
                AtomicWrite(RadioFile, upgradedBytes, backup: false);
                _lastHash = SHA256.HashData(upgradedBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        bool migratedFromPersonal = false;
        if(!PrivateProfile && origin == Endpoints.Personal)
        {
            // Unified mode: audio & radio always run via ONDA; TIDAL connects as a companion library.
            migratedFromPersonal = true;
            origin = Endpoints.CommunityAllowed(Prefs.Community ?? "") ? Prefs.Community! : Endpoints.Protected;
            Prefs.BrowseTidal = false;
        }
        Origin=origin;
        if (!IsPersonal) Prefs.Community=origin;
        if (Config["custom_playlists"] is JsonArray arr)
        {
            foreach (var pl in arr.OfType<JsonObject>())
            {
                var id=pl["id"]?.ToString()??"";
                if (IsWheelId(id, IsPersonal) && Stations.Count < 16 && Stations.All(s=>s.Id!=id))
                    Stations.Add(new Station(id,!string.Equals(pl["shuffle"]?.ToString(),"false",StringComparison.OrdinalIgnoreCase)));
            }
            // An empty wheel is a valid choice, including after disabling the last station.
            // Only a legacy personal config needs the previous community wheel restored.
            if (migratedFromPersonal && Stations.Count == 0)
                Stations.AddRange(RestorePresets(Prefs.CommunityStations, personal: false));
            else if (Stations.Count!=arr.Count && origin == Get("api_base_url",origin).TrimEnd('/'))
            { InvalidConfig=true; _warningKey = "CheckStationIds"; }
        }
        else if(Config.ContainsKey("custom_playlists"))
        {
            InvalidConfig=true;_warningKey = "InvalidStationFormat";
        }
        else if(Get("custom_playlist_id","").Trim() is { Length:>0 } legacy)
        {
            if(IsWheelId(legacy,IsPersonal))Stations.Add(new Station(legacy,Get("custom_playlist_shuffle",true)));
            else {InvalidConfig=true;_warningKey = "CheckPreviousStation";}
        }
        if (!InvalidConfig) ReconcileStations();
        if(Prefs.BrowseTidal && PrivateProfile && !InvalidConfig)
        {
            _radioStations=Stations.ToList();
            Stations.Clear();
        }
        else Prefs.BrowseTidal=false;
        RefreshLast();
        if (migratedFromPersonal && !InvalidConfig && Origin.Length > 0 && File.Exists(RadioFile))
        {
            try
            {
                SaveConfig(stations: Stations.ToList(), endpoint: Origin);
                if (File.Exists(LastFile))
                {
                    string lastRaw = TryReadLastStationFile(out _) ?? "";
                    if (lastRaw != "DJ_MIXER" && !Stations.Any(s => s.Id == lastRaw))
                        SetLastStation(ResolveFallbackStation(preferEnabledStation: true), updatePrimary: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HumanError) { }
        }
        LoadLibrary();
    }

    private string? TryReadLastStationFile(out bool ioError)
    {
        ioError = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(LastFile)) return null;
                using var fs = new FileStream(LastFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length <= 0 || fs.Length >= 256) return null;
                using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string key = (reader.ReadLine() ?? "").Trim();
                return key.Length > 0 ? key : null;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ioError = true;
                if (attempt < 2) Thread.Sleep(15);
            }
        }
        return null;
    }

    private string ResolveFallbackStation(bool preferEnabledStation)
    {
        if (LibraryOnly) return "DJ_MIXER";
        string primary = IsPersonal ? Prefs.PersonalLast : Prefs.PrimaryStation;
        if (!string.IsNullOrEmpty(primary))
        {
            if (primary == "DJ_MIXER") return "DJ_MIXER";
            if (Stations.Any(s => s.Id == primary)) return primary;
        }
        if (!IsPersonal && !string.IsNullOrEmpty(Prefs.LastMode))
        {
            if (Prefs.LastMode == "DJ_MIXER" && !preferEnabledStation) return "DJ_MIXER";
            if (Stations.Any(s => s.Id == Prefs.LastMode)) return Prefs.LastMode;
        }
        if (preferEnabledStation && Stations.Count > 0)
            return Stations[0].Id;
        return "DJ_MIXER";
    }

    public string PreferredGameStation()
    {
        if (LibraryOnly) return "DJ_MIXER";
        if (LastStation == "DJ_MIXER")
        {
            if (_lastStationExplicit || Stations.Count == 0) return "DJ_MIXER";
            return ResolveFallbackStation(preferEnabledStation: true);
        }
        if (!string.IsNullOrEmpty(LastStation) && Stations.Any(s => s.Id == LastStation))
            return LastStation;
        return ResolveFallbackStation(preferEnabledStation: true);
    }

    internal void NoteActiveGameStation(string? stationId)
    {
        if (LibraryOnly || string.IsNullOrWhiteSpace(stationId)) return;
        if (stationId == "DJ_MIXER" || Stations.Any(s => s.Id == stationId))
        {
            LastStation = stationId;
            _lastStationExplicit = true;
        }
    }

    public void RefreshLast()
    {
        if (LibraryOnly) { LastStation = "DJ_MIXER"; _lastStationExplicit = false; return; }
        string? key = TryReadLastStationFile(out bool ioError);
        if (key != null)
        {
            if (key == "DJ_MIXER" || Stations.Any(s => s.Id == key))
            {
                LastStation = key;
                _lastStationExplicit = true;
                return;
            }
            LastStation = ResolveFallbackStation(preferEnabledStation: true);
            _lastStationExplicit = false;
            return;
        }
        if (ioError && (LastStation == "DJ_MIXER" || Stations.Any(s => s.Id == LastStation)))
            return;
        string primary = IsPersonal ? Prefs.PersonalLast : Prefs.PrimaryStation;
        _lastStationExplicit = primary == "DJ_MIXER";
        LastStation = ResolveFallbackStation(preferEnabledStation: false);
    }

    private void LoadLibrary()
    {
        Snapshot.Clear(); Tracks.Clear(); History.Clear();
        if (IsPersonal) return;
        foreach (var item in Prefs.Favorites.Concat(Prefs.Played).Where(t=>t is {Id:>0}))
            Tracks.TryAdd(item.Id,item);
        if (!IsPersonal)
        {
            var local = TryRead<Mix[]>(Path.Combine(DataDir,"RadioLibrary.local.json"),32_000_000);
            if (local != null) foreach(var mix in local)
            {
                if (mix?.Tracks==null || !Format.MixerId(mix.Id) || !Stations.Any(s=>s.Id==mix.Id)) continue;
                Snapshot[mix.Id]=mix;
                foreach(var t in mix.Tracks.Where(t=>t is {Id:>0})) Tracks[t.Id]=t;
            }
        }
        HashSet<long> seen = [];
        foreach (var item in Prefs.Played.Where(t=>t is {Id:>0}))
            if (seen.Add(item.Id)) History.Add(item);
        var ids = Stations.Select(s=>s.Id).Where(id=>id!=LocalStationId).Prepend("DJ_MIXER").OrderByDescending(x=>x==LastStation).ToArray();
        foreach (var id in ids)
        {
            var file = Path.Combine(DataDir, id=="DJ_MIXER" ? "RadioHistory.txt" : $"RadioHistory_{id}.txt");
            if (!File.Exists(file) || new FileInfo(file).Length>4_000_000) continue;
            try
            {
                foreach (var line in File.ReadLines(file).TakeLast(300).Reverse())
                {
                    if (line.Length>1024) continue;
                    var words = line.Split('|',2);
                    if (words.Length!=2 || !long.TryParse(words[0], out var tid) || tid<=0 || !seen.Add(tid)) continue;
                    var pair = words[1].Split("::",2);
                    if (pair.Length!=2) continue;
                    string savedCover=Prefs.TrackCovers.GetValueOrDefault(tid)??"";
                    Track track=Tracks.GetValueOrDefault(tid)?? new(tid,Format.Capitalize(pair[1]),Format.Capitalize(pair[0]),"",savedCover);
                    if(track.Cover.Length==0 && savedCover.Length>0) track=track with { Cover=savedCover };
                    History.Add(track); Tracks[tid]=track;
                }
            }
            catch(IOException) { }
        }
    }

    public void Remember(Track track)
    {
        if(Tracks.TryGetValue(track.Id,out var existing) && existing.Cover.Length>0 && track.Cover.Length==0)
            track=track with
            {
                Cover=existing.Cover,
                Album=track.Album.Length>0 ? track.Album : existing.Album,
                Seconds=track.Seconds>0 ? track.Seconds : existing.Seconds,
                AlbumId=track.AlbumId>0 ? track.AlbumId : existing.AlbumId,
                Quality=track.Quality.Length>0 ? track.Quality : existing.Quality
            };
        Tracks[track.Id]=track;
        History.RemoveAll(x=>x.Id==track.Id);
        History.Insert(0, track);
        if (!IsPersonal)
        {
            Prefs.Played.RemoveAll(x=>x.Id==track.Id);
            Prefs.Played.Insert(0,track);
            Prefs.Played = Prefs.Played.Take(200).ToList();
        }
    }

    public void ClearPersonalActivity()
    {
        if(!IsPersonal)return;
        Snapshot.Clear(); Tracks.Clear(); History.Clear();
        _libraryIdentity=null;
    }

    public T Get<T>(string key,T fallback) =>
        Config[key] is JsonValue prop && prop.TryGetValue<T>(out var value) ? value : fallback;
    public static T? TryRead<T>(string file, long maxSize) where T:class
    {
        try
        {
            AssertNoReparseAncestors(file);
            if (!File.Exists(file)) return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > maxSize) return null;
            return JsonSerializer.Deserialize<T>(stream, Json);
        }
        catch(Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException) { }
        return null;
    }
    private static readonly object[] AtomicWriteGates = Enumerable.Range(0, 32).Select(_ => new object()).ToArray();

    public static void AtomicWrite(string file, byte[] bytes, bool backup=false, bool durable=true)
    {
        string fullTarget = Path.GetFullPath(file);
        string? parentDir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(parentDir)) AssertNoReparseAncestors(parentDir);
        AssertNoReparseAncestors(fullTarget);
        if (backup) AssertNoReparseAncestors(fullTarget + ".previous");
        string temp = "";
        try
        {
            const int maxCreateAttempts = 4;
            for (int i = 0; ; i++)
            {
                string candidate = fullTarget + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    using var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    temp = candidate;
                    stream.Write(bytes);
                    if (durable) stream.Flush(true);
                    break;
                }
                catch (IOException) when (i < maxCreateAttempts - 1 && temp.Length == 0 && File.Exists(candidate))
                {
                    // Extremely unlikely 8-hex-char suffix collision; retry with a fresh unique suffix.
                }
            }

            object gate = AtomicWriteGates[(StringComparer.OrdinalIgnoreCase.GetHashCode(fullTarget) & 0x7FFFFFFF) % AtomicWriteGates.Length];
            lock (gate)
            {
                const int fastYieldAttempts = 64;
                const int burstSleepAttempts = 128;
                const int maxReplaceAttempts = 160;
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (backup && File.Exists(fullTarget))
                        {
                            try
                            {
                                File.Replace(temp, fullTarget, fullTarget + ".previous", ignoreMetadataErrors: true);
                            }
                            catch (FileNotFoundException) when (File.Exists(temp))
                            {
                                File.Move(temp, fullTarget, overwrite: true);
                            }
                        }
                        else
                        {
                            File.Move(temp, fullTarget, overwrite: true);
                        }
                        StorageMaintenance.NotifyFileWritten(fullTarget);
                        return;
                    }
                    catch (Exception ex) when (attempt < maxReplaceAttempts && (ex is IOException or UnauthorizedAccessException))
                    {
                        if (!File.Exists(temp)) return;
                        if (attempt <= fastYieldAttempts)
                        {
                            Thread.SpinWait(64);
                            Thread.Yield();
                        }
                        else if (attempt <= burstSleepAttempts)
                        {
                            if ((attempt - fastYieldAttempts) % 8 == 0) Thread.Sleep(1);
                            else { Thread.SpinWait(64); Thread.Yield(); }
                        }
                        else
                        {
                            int tail = attempt - burstSleepAttempts;
                            if (tail % 4 == 0) Thread.Sleep(Math.Min(50, (tail / 4) * 8));
                            else { Thread.SpinWait(64); Thread.Yield(); }
                        }
                    }
                }
            }
        }
        finally
        {
            try
            {
                if (temp.Length > 0 && File.Exists(temp)) File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private const long MaxLibraryCacheBytes = 96_000_000;
    internal const string MigrationSentinelFile = ".migrated-v1";
    private const string MigrationPendingSourcesFile = ".migrated-v1.pending";

    private static void MigrateLegacyStorage(string installFolder, string targetStorage, bool privateProfile)
    {
        string legacyRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioMixer");
        MigrateLegacyStorage(installFolder, targetStorage, privateProfile, legacyRoot, ReadRegistryPluginPath);
    }

    internal static void MigrateLegacyStorage(
        string installFolder,
        string targetStorage,
        bool privateProfile,
        string legacyRoot,
        Func<string>? readRegistryPluginPath = null,
        Func<string, bool>? isDriveAvailable = null)
    {
        try
        {
            if (!SafeDirectoryExists(targetStorage)) return;
            string? targetParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetStorage)));
            if (!string.IsNullOrEmpty(targetParent) && IsReparseFile(targetParent)) return;
            string sentinelPath = Path.Combine(targetStorage, MigrationSentinelFile);
            if (File.Exists(sentinelPath) && !IsReparseFile(sentinelPath)) return;

            bool allCopiedCleanly = true;

            bool IsDriveOffline(string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                try
                {
                    string trimmed = path.Trim().Trim('"');
                    if (trimmed.Length < 3 || !Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
                        return false;
                    string full = Path.GetFullPath(trimmed);
                    string? root = Path.GetPathRoot(full);
                    if (string.IsNullOrEmpty(root) || root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\')
                        return false;
                    return !(isDriveAvailable ?? Directory.Exists)(root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return false;
                }
            }

            void CopyIfMissing(string src, string dst, long maxBytes = MaxLibraryCacheBytes)
            {
                try
                {
                    if (!File.Exists(src) || IsReparseFile(src) || File.Exists(dst) || Directory.Exists(dst) || IsReparseFile(dst)) return;
                    using (var probe = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (probe.Length > maxBytes) return;
                    }
                    File.Copy(src, dst, overwrite: false);
                    try
                    {
                        var attrs = File.GetAttributes(dst);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(dst, attrs & ~FileAttributes.ReadOnly);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    if (!File.Exists(dst)) allCopiedCleanly = false;
                }
            }

            static bool IsAllowedLegacyProfileFile(string name, out long cap)
            {
                cap = 0;
                if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)) { cap = 16_000_000; return true; }
                if (name.Equals("tidal-cache.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("spotify-cache.json", StringComparison.OrdinalIgnoreCase)) { cap = MaxLibraryCacheBytes; return true; }
                if (name.Equals("spotify-session.bin", StringComparison.OrdinalIgnoreCase)) { cap = 64_000; return true; }
                if (System.Text.RegularExpressions.Regex.IsMatch(name, @"\Agoogle-[0-9A-Fa-f]{16}\.bin\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                { cap = 64_000; return true; }
                if (System.Text.RegularExpressions.Regex.IsMatch(name, @"\Aplayback-[0-9A-Fa-f]{16}\.json\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                { cap = 32_000_000; return true; }
                return false;
            }

            static bool IsAllowedArtworkFile(string name)
            {
                string ext = Path.GetExtension(name);
                return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
            }

            static string NormalizeLocalDir(string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return "";
                try
                {
                    string trimmed = path.Trim().Trim('"');
                    if (trimmed.Length < 3 || !Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
                        return "";
                    string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
                    if (full.Length < 2 || !char.IsAsciiLetter(full[0]) || full[1] != ':') return "";
                    return full;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return ""; }
            }

            static string ResolveInstallDirFromPluginTarget(string? rawTarget)
            {
                if (string.IsNullOrWhiteSpace(rawTarget)) return "";
                try
                {
                    string trimmed = rawTarget.Trim().Trim('"');
                    if (trimmed.Length < 3 || !Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
                        return "";
                    string full = Path.GetFullPath(trimmed);
                    if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\') return "";
                    string? dir = Path.GetExtension(full).Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                                  Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                                  File.Exists(full)
                        ? Path.GetDirectoryName(full)
                        : full;
                    return NormalizeLocalDir(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return ""; }
            }

            static bool HasLegacyPluginData(string dir)
            {
                if (!SafeDirectoryExists(dir)) return false;
                if (File.Exists(Path.Combine(dir, "RadioPlugin.json")) ||
                    File.Exists(Path.Combine(dir, "RadioLastStation.txt")) ||
                    File.Exists(Path.Combine(dir, "RadioLibrary.local.json")))
                    return true;
                try { return Directory.EnumerateFiles(dir, "RadioHistory*.txt").Any(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
            }

            void CopyPluginDataFromFolder(string sourceDir, string destDir)
            {
                CopyIfMissing(Path.Combine(sourceDir, "RadioPlugin.json"), Path.Combine(destDir, "RadioPlugin.json"));
                CopyIfMissing(Path.Combine(sourceDir, "RadioLastStation.txt"), Path.Combine(destDir, "RadioLastStation.txt"));
                CopyIfMissing(Path.Combine(sourceDir, "RadioLibrary.local.json"), Path.Combine(destDir, "RadioLibrary.local.json"));
                try
                {
                    foreach (var hist in Directory.EnumerateFiles(sourceDir, "RadioHistory*.txt"))
                        CopyIfMissing(hist, Path.Combine(destDir, Path.GetFileName(hist)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    allCopiedCleanly = false;
                }
            }

            string installNorm = NormalizeLocalDir(installFolder);
            string targetNorm = NormalizeLocalDir(targetStorage);
            string regPrevDir = !privateProfile
                ? ResolveInstallDirFromPluginTarget((readRegistryPluginPath ?? ReadRegistryPluginPath)())
                : "";

            // 1) Migrate legacy profile data (Google/Spotify sessions, settings, caches, artwork) from %LOCALAPPDATA%\RadioMixer\<hash>
            if (SafeDirectoryExists(legacyRoot))
            {
                static bool HasProfileFiles(string dir)
                {
                    if (!SafeDirectoryExists(dir)) return false;
                    try
                    {
                        return File.Exists(Path.Combine(dir, "settings.json")) ||
                               Directory.EnumerateFiles(dir, "google-*.bin").Any() ||
                               File.Exists(Path.Combine(dir, "spotify-session.bin"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        return false;
                    }
                }

                string? FindExactLegacyDir(string candidateFolder)
                {
                    if (string.IsNullOrWhiteSpace(candidateFolder)) return null;
                    string prefix = privateProfile ? "Private-" : "";
                    string trimmed = Path.TrimEndingDirectorySeparator(candidateFolder);
                    string withSlash = trimmed.EndsWith(Path.DirectorySeparatorChar)
                        ? trimmed
                        : trimmed + Path.DirectorySeparatorChar;
                    foreach (string probe in new[] { candidateFolder, withSlash, trimmed }.Distinct(StringComparer.Ordinal))
                    {
                        string dir = Path.Combine(legacyRoot, prefix + Fingerprint(probe.ToUpperInvariant()));
                        if (HasProfileFiles(dir)) return dir;
                    }
                    return null;
                }

                string? sourceDir = FindExactLegacyDir(installFolder);
                if (sourceDir == null && !string.IsNullOrEmpty(regPrevDir) &&
                    !string.Equals(regPrevDir, installNorm, StringComparison.OrdinalIgnoreCase))
                {
                    sourceDir = FindExactLegacyDir(regPrevDir);
                }
                if (sourceDir == null)
                {
                    // If the user moved the executable folder before upgrading, recover the most recent matching profile.
                    sourceDir = Directory.EnumerateDirectories(legacyRoot)
                        .Where(d =>
                        {
                            string name = Path.GetFileName(d);
                            if (name.Equals("Personal", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals("Personal-Private", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals("Personal-Private-Device", StringComparison.OrdinalIgnoreCase))
                                return false;
                            bool isPrivDir = name.StartsWith("Private-", StringComparison.OrdinalIgnoreCase);
                            if (isPrivDir != privateProfile) return false;
                            return HasProfileFiles(d);
                        })
                        .OrderByDescending(d =>
                        {
                            try
                            {
                                var files = Directory.EnumerateFiles(d);
                                return files.Any() ? files.Max(File.GetLastWriteTimeUtc) : DateTime.MinValue;
                            }
                            catch { return DateTime.MinValue; }
                        })
                        .FirstOrDefault();
                }

                if (sourceDir != null)
                {
                    foreach (var file in Directory.EnumerateFiles(sourceDir))
                    {
                        string name = Path.GetFileName(file);
                        if (!IsAllowedLegacyProfileFile(name, out long cap)) continue;
                        CopyIfMissing(file, Path.Combine(targetStorage, name), cap);
                    }
                    string oldArt = Path.Combine(sourceDir, "artwork");
                    string newArt = Path.Combine(targetStorage, "artwork");
                    if (SafeDirectoryExists(oldArt) && !Path.Exists(newArt))
                    {
                        Directory.CreateDirectory(newArt);
                        if (SafeDirectoryExists(newArt))
                        {
                            foreach (var img in Directory.EnumerateFiles(oldArt))
                            {
                                string imgName = Path.GetFileName(img);
                                if (!IsAllowedArtworkFile(imgName)) continue;
                                CopyIfMissing(img, Path.Combine(newArt, imgName), 8_000_000);
                            }
                        }
                    }
                }
            }

            // 2) Migrate legacy plugin data files from install folder into %LOCALAPPDATA%\OndaRadio
            if (SafeDirectoryExists(installFolder) && !string.Equals(installNorm, targetNorm, StringComparison.OrdinalIgnoreCase))
            {
                CopyPluginDataFromFolder(installFolder, targetStorage);
            }

            bool deferredOfflineDrive = false;
            List<string> offlineCandidates = [];
            string pendingPath = Path.Combine(targetStorage, MigrationPendingSourcesFile);

            // 3) If upgraded by extracting into a brand-new folder, recover plugin data from the previous install folder.
            if (!privateProfile)
            {
                List<string> candidates = [];
                void AddCandidate(string dir)
                {
                    if (string.IsNullOrEmpty(dir)) return;
                    if (string.Equals(dir, installNorm, StringComparison.OrdinalIgnoreCase)) return;
                    if (string.Equals(dir, targetNorm, StringComparison.OrdinalIgnoreCase)) return;
                    if (!candidates.Contains(dir, StringComparer.OrdinalIgnoreCase))
                        candidates.Add(dir);
                }

                // Restore deferred offline install folders remembered from an earlier startup
                // (so RegisterPluginPath updating registry/RadioPluginPath.txt cannot lose them).
                if (File.Exists(pendingPath) && !IsReparseFile(pendingPath))
                {
                    try
                    {
                        if (new FileInfo(pendingPath).Length <= 4096)
                        {
                            foreach (var raw in File.ReadLines(pendingPath, Encoding.UTF8))
                                AddCandidate(NormalizeLocalDir(raw));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
                }

                AddCandidate(regPrevDir);

                bool offlinePointerDrive = false;
                var migratedPrefs = TryRead<Preferences>(Path.Combine(targetStorage, "settings.json"), 16_000_000);
                if (migratedPrefs != null)
                {
                    if (IsDriveOffline(migratedPrefs.VodkaModsPath))
                    {
                        offlinePointerDrive = true;
                    }
                    else if (SafeDirectoryExists(migratedPrefs.VodkaModsPath))
                    {
                        string pathFile = Path.Combine(migratedPrefs.VodkaModsPath, "RadioPluginPath.txt");
                        if (!IsReparseFile(pathFile))
                            AddCandidate(ResolveInstallDirFromPluginTarget(ReadConfiguredPluginTarget(pathFile)));
                    }
                    if (IsDriveOffline(migratedPrefs.GamePath))
                    {
                        offlinePointerDrive = true;
                    }
                    else if (GameSelected(migratedPrefs.GamePath))
                    {
                        string? gameDir = Path.GetDirectoryName(migratedPrefs.GamePath);
                        if (!string.IsNullOrEmpty(gameDir))
                        {
                            foreach (string sub in new[] { "mods", "plugins", "asi" })
                            {
                                string subDir = Path.Combine(gameDir, sub);
                                if (!SafeDirectoryExists(subDir)) continue;
                                string pathFile = Path.Combine(subDir, "RadioPluginPath.txt");
                                if (!IsReparseFile(pathFile))
                                    AddCandidate(ResolveInstallDirFromPluginTarget(ReadConfiguredPluginTarget(pathFile)));
                            }
                        }
                    }
                }

                bool migratedFromPrevInstall = false;
                foreach (string prevDir in candidates)
                {
                    if (IsDriveOffline(prevDir))
                    {
                        deferredOfflineDrive = true;
                        if (!offlineCandidates.Contains(prevDir, StringComparer.OrdinalIgnoreCase))
                            offlineCandidates.Add(prevDir);
                        continue;
                    }
                    if (!SafeDirectoryExists(prevDir) || !HasLegacyPluginData(prevDir)) continue;
                    CopyPluginDataFromFolder(prevDir, targetStorage);
                    migratedFromPrevInstall = true;
                    break;
                }

                if (offlinePointerDrive && !migratedFromPrevInstall)
                    deferredOfflineDrive = true;
            }

            if (allCopiedCleanly && !deferredOfflineDrive && !Directory.Exists(sentinelPath) && !IsReparseFile(sentinelPath))
            {
                AtomicWrite(sentinelPath, "v1\n"u8.ToArray(), backup: false, durable: true);
                try
                {
                    if (File.Exists(pendingPath) && !IsReparseFile(pendingPath))
                        File.Delete(pendingPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            else if (deferredOfflineDrive && offlineCandidates.Count > 0 && !Directory.Exists(pendingPath) && !IsReparseFile(pendingPath))
            {
                AtomicWrite(pendingPath, new UTF8Encoding(false).GetBytes(string.Join("\n", offlineCandidates) + "\n"), backup: false, durable: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    internal const int MaxPlaylistOrderEntries = 4096;
    internal const int MaxPlaylistOrderKeyLength = 256;
    internal const int MaxCleanupVersionLength = 64;

    internal static bool IsValidPlaylistOrderKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) &&
        key.Length <= MaxPlaylistOrderKeyLength &&
        !key.Any(char.IsControl);

    internal static Dictionary<string, int> SanitizePlaylistOrder(
        Dictionary<string, int>? raw,
        IReadOnlySet<string>? preserveKeys = null)
    {
        var clean = new Dictionary<string, int>(StringComparer.Ordinal);
        if (raw is not { Count: > 0 }) return clean;
        var valid = raw
            .Where(pair => IsValidPlaylistOrderKey(pair.Key) && pair.Value is >= 0 and < int.MaxValue)
            .OrderBy(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .ToList();
        if (valid.Count > MaxPlaylistOrderEntries && preserveKeys is { Count: > 0 })
        {
            int toDrop = valid.Count - MaxPlaylistOrderEntries;
            var dropped = new HashSet<int>();
            for (int i = valid.Count - 1; i >= 0 && dropped.Count < toDrop; i--)
                if (!preserveKeys.Contains(valid[i].Key)) dropped.Add(i);
            for (int i = valid.Count - 1; i >= 0 && dropped.Count < toDrop; i--)
                dropped.Add(i);
            for (int i = 0; i < valid.Count; i++)
                if (!dropped.Contains(i)) clean.TryAdd(valid[i].Key, clean.Count);
            return clean;
        }
        foreach (var pair in valid)
        {
            if (clean.Count >= MaxPlaylistOrderEntries) break;
            clean.TryAdd(pair.Key, clean.Count);
        }
        return clean;
    }

    internal static string SanitizeCleanupVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (trimmed.Length > MaxCleanupVersionLength || trimmed.Any(char.IsControl))
            return "";
        return trimmed;
    }

    private readonly object _prefsWriteGate = new();
    private long _prefsWriteGen;

    internal void SanitizePreferenceBounds()
    {
        Prefs.PlaylistPins = SanitizePlaylistOrder(Prefs.PlaylistPins);
        Prefs.SidebarPlaylistOrder = SanitizePlaylistOrder(Prefs.SidebarPlaylistOrder);
        Prefs.PlaylistFolders = PlaylistFolder.Sanitize(Prefs.PlaylistFolders);
        Prefs.RemoteFolderPinMigratedOwners ??= [];
        Prefs.LastCleanupVersion = SanitizeCleanupVersion(Prefs.LastCleanupVersion);
        Prefs.PreviewVolume = VolumeScale.Sanitize(Prefs.PreviewVolume, .5);
    }

    public void SavePreferences()
    {
        lock(_prefsWriteGate)
        {
            SanitizePreferenceBounds();
            _prefsWriteGen++;
            AtomicWrite(PrefsFile, JsonSerializer.SerializeToUtf8Bytes(Prefs, Json));
        }
    }

    internal void SavePreferencesAsync(Action<Exception>? onSerializeError = null)
    {
        byte[] bytes;
        long gen;
        lock(_prefsWriteGate)
        {
            try
            {
                SanitizePreferenceBounds();
                bytes = JsonSerializer.SerializeToUtf8Bytes(Prefs, Json);
                gen = ++_prefsWriteGen;
            }
            catch(Exception ex) { onSerializeError?.Invoke(ex); return; }
        }
        string target = PrefsFile;
        _ = Task.Run(() =>
        {
            lock(_prefsWriteGate)
            {
                if(gen != _prefsWriteGen) return;
                try { AtomicWrite(target, bytes); }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
            }
        });
    }
    public TidalLibraryCache? ReadTidalCache(string libraryKey)
    {
        if(string.IsNullOrWhiteSpace(libraryKey))return null;
        try
        {
            lock(_tidalCacheGate)
            {
                var cache=TryRead<TidalLibraryCache>(TidalCacheFile,MaxLibraryCacheBytes);
                if(cache is not { Version: 1 } || !string.Equals(cache.LibraryKey,libraryKey,StringComparison.Ordinal))
                    return null;
                cache.FavoriteTracks ??= [];
                cache.FavoriteIds ??= [];
                cache.Playlists ??= [];
                cache.HydratedIds ??= [];
                cache.CustomCoverIds ??= [];
                cache.ZeroReportedIds ??= [];
                cache.ReportedTotals = cache.ReportedTotals is { Count: > 0 }
                    ? new Dictionary<string,int>(cache.ReportedTotals, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
                return cache;
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){ return null; }
    }
    public void SaveTidalCache(TidalLibraryCache cache)
    {
        if(string.IsNullOrWhiteSpace(cache.LibraryKey))return;
        try
        {
            var bytes=JsonSerializer.SerializeToUtf8Bytes(cache,CompactJson);
            if(bytes.Length>MaxLibraryCacheBytes)return;
            lock(_tidalCacheGate) AtomicWrite(TidalCacheFile,bytes);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){}
    }
    public void ClearTidalCache()
    {
        try
        {
            lock(_tidalCacheGate)
            {
                if(File.Exists(TidalCacheFile)) File.Delete(TidalCacheFile);
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
    }
    public SpotifyLibraryCache? LoadSpotifyCache(string? username = null)
    {
        if(PrivateProfile)return null;
        try
        {
            lock(_spotifyCacheGate)
            {
                var cache=TryRead<SpotifyLibraryCache>(SpotifyCacheFile,MaxLibraryCacheBytes);
                if(cache is not { Version: 1 })return null;
                if(!string.IsNullOrWhiteSpace(username) &&
                   !string.IsNullOrWhiteSpace(cache.Username) &&
                   !string.Equals(cache.Username,username,StringComparison.OrdinalIgnoreCase))
                    return null;
                cache.Username ??= "";
                cache.LikedSyncToken ??= "";
                cache.LikedTracks ??= [];
                cache.LikedUris ??= [];
                cache.Playlists ??= [];
                cache.PlaylistTracks = cache.PlaylistTracks == null ? new(StringComparer.Ordinal) : new(cache.PlaylistTracks,StringComparer.Ordinal);
                cache.PlaylistRevisions = cache.PlaylistRevisions == null ? new(StringComparer.Ordinal) : new(cache.PlaylistRevisions,StringComparer.Ordinal);
                cache.SpotifyToTidal = cache.SpotifyToTidal == null ? new(StringComparer.Ordinal) : new(cache.SpotifyToTidal,StringComparer.Ordinal);
                cache.TidalToSpotifyUri ??= [];
                cache.TidalToSpotifyTrack ??= [];
                cache.IsrcToTidal = cache.IsrcToTidal == null ? new(StringComparer.OrdinalIgnoreCase) : new(cache.IsrcToTidal,StringComparer.OrdinalIgnoreCase);
                cache.IsrcToSpotify = cache.IsrcToSpotify == null ? new(StringComparer.OrdinalIgnoreCase) : new(cache.IsrcToSpotify,StringComparer.OrdinalIgnoreCase);
                cache.TidalMisses = cache.TidalMisses == null ? new(StringComparer.Ordinal) : new(cache.TidalMisses,StringComparer.Ordinal);
                cache.SpotifyMisses = cache.SpotifyMisses == null ? new(StringComparer.Ordinal) : new(cache.SpotifyMisses,StringComparer.Ordinal);
                return cache;
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){ return null; }
    }
    public void SaveSpotifyCache(SpotifyLibraryCache cache)
    {
        if(PrivateProfile || cache==null)return;
        try
        {
            cache.SavedUtc=DateTimeOffset.UtcNow;
            var bytes=JsonSerializer.SerializeToUtf8Bytes(cache,CompactJson);
            if(bytes.Length>MaxLibraryCacheBytes)return;
            lock(_spotifyCacheGate) AtomicWrite(SpotifyCacheFile,bytes);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){}
    }
    public void ClearSpotifyCache()
    {
        try
        {
            lock(_spotifyCacheGate)
            {
                if(File.Exists(SpotifyCacheFile)) File.Delete(SpotifyCacheFile);
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
    }
    public void SaveSpotifySession(SpotifyStoredSession session)
    {
        if(PrivateProfile)throw new HumanError(Loc.T("PersonalProfileOnly"));
        if(session is not { RefreshToken.Length: > 0, DeviceId.Length: > 0 })
            throw new ArgumentException("Invalid Spotify session payload.",nameof(session));
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(session,CompactJson);
        try
        {
            byte[] cipher=ProtectedData.Protect(plain,SpotifySessionEntropy,DataProtectionScope.CurrentUser);
            lock(_spotifySessionGate) AtomicWrite(SpotifyUserFile,cipher);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    private static byte[]? ReadBoundedBytes(string path, int maxBytes)
    {
        AssertNoReparseAncestors(path);
        if (!File.Exists(path)) return null;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length <= 0 || fs.Length > maxBytes) return null;
        int initial = (int)Math.Min(fs.Length, maxBytes);
        using var ms = new MemoryStream(initial);
        byte[] chunk = new byte[Math.Min(initial, 8192)];
        try
        {
            int total = 0;
            while (true)
            {
                int n = fs.Read(chunk, 0, chunk.Length);
                if (n == 0) break;
                total += n;
                if (total > maxBytes) return null;
                ms.Write(chunk, 0, n);
            }
            return total > 0 ? ms.ToArray() : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);
            if (ms.TryGetBuffer(out var seg))
                CryptographicOperations.ZeroMemory(seg);
        }
    }

    private void PurgeLegacySessionFiles(string pattern)
    {
        if (!_usesDefaultStorage) return;
        try
        {
            string legacyRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioMixer");
            if (!SafeDirectoryExists(legacyRoot)) return;
            AssertNoReparseAncestors(legacyRoot);
            foreach (var dir in Directory.EnumerateDirectories(legacyRoot))
            {
                if (!SafeDirectoryExists(dir)) continue;
                string name = Path.GetFileName(dir);
                if (name.StartsWith("Personal", StringComparison.OrdinalIgnoreCase)) continue;
                bool isPriv = name.StartsWith("Private-", StringComparison.OrdinalIgnoreCase);
                if (isPriv != PrivateProfile) continue;
                foreach (var file in Directory.EnumerateFiles(dir, pattern))
                {
                    try
                    {
                        if (!IsReparseFile(file)) File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    public SpotifyStoredSession? ReadSpotifySession()
    {
        if(PrivateProfile)return null;
        lock(_spotifySessionGate)
        {
            try
            {
                byte[]? cipher = ReadBoundedBytes(SpotifyUserFile, 64000);
                if (cipher == null) return null;
                byte[] plain=ProtectedData.Unprotect(cipher,SpotifySessionEntropy,DataProtectionScope.CurrentUser);
                try
                {
                    var session=JsonSerializer.Deserialize<SpotifyStoredSession>(plain,CompactJson);
                    return session is { RefreshToken.Length: > 0, DeviceId.Length: > 0 } ? session : null;
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException){ return null; }
        }
    }
    public void ForgetSpotifySession()
    {
        try
        {
            lock(_spotifySessionGate)
            {
                if(File.Exists(SpotifyUserFile) && !IsReparseFile(SpotifyUserFile)) File.Delete(SpotifyUserFile);
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
        PurgeLegacySessionFiles("spotify-session.bin");
    }
    public void SaveConfig(Action<JsonObject>? changes = null, List<Station>? stations=null, string? endpoint=null)
    {
        if (InvalidConfig) throw new HumanError(Warning??Loc.T("InvalidConfiguration"));
        if(LibraryOnly)throw new HumanError(Loc.T("AuthorizeTidalRadio"));
        if (_lastHash==null ? File.Exists(RadioFile) : !File.Exists(RadioFile) || !SHA256.HashData(File.ReadAllBytes(RadioFile)).SequenceEqual(_lastHash))
            throw new HumanError(Loc.T("ConfigChangedOnDisk"));
        var copy=Config.DeepClone().AsObject();
        var newStations=stations??Stations;
        if (newStations.Count>16 || newStations.Any(x=>!IsWheelId(x.Id,(endpoint??Origin)==Endpoints.Personal)) || newStations.DistinctBy(x=>x.Id).Count()!=newStations.Count)
            throw new HumanError(Loc.T("StationIdLimit"));
        var target = endpoint??Origin;
        if (target!=Endpoints.Personal && !Endpoints.CommunityAllowed(target)) throw new HumanError(Loc.T("DomainNotAllowed"));
        copy["station_name"] ??= MainStation;
        copy["api_base_url"]=target;
        copy["launcher_auth"] = target != Endpoints.Existing || (target == Origin && Get("launcher_auth",false));
        JsonArray playlists=[];
        foreach (var station in newStations)
            playlists.Add(new JsonObject{["id"]=station.Id,["shuffle"]=station.Shuffle});
        copy["custom_playlists"]=playlists;
        copy.Remove("custom_playlist_id");copy.Remove("custom_playlist_shuffle");
        changes?.Invoke(copy);
        if(PrivateProfile && (target!=Endpoints.Personal || copy["api_base_url"]?.ToString()!=Endpoints.Personal ||
            copy["launcher_auth"] is not JsonValue auth || !auth.TryGetValue<bool>(out var enabled) || !enabled ||
            copy["launcher_profile"]?.ToString()!="personal"))
            throw new HumanError(Loc.T("PersonalRadioOnly"));
        var bytes=JsonSerializer.SerializeToUtf8Bytes(copy,Json);
        AtomicWrite(RadioFile,bytes,true);
        _lastHash=SHA256.HashData(bytes); Config=copy; Origin=target;
        if(!IsPersonal)Prefs.Community=target;
        if (stations != null && !ReferenceEquals(Stations,stations)) {Stations.Clear(); Stations.AddRange(stations);}
        ReconcileStations();
        if (LastStation!="DJ_MIXER" && !Stations.Any(s=>s.Id==LastStation))
            SetLastStation(ResolveFallbackStation(preferEnabledStation: true), updatePrimary: false);
    }

    private List<Station> RestorePresets(IEnumerable<Station> presets, bool personal)
    {
        // A saved profile is only a snapshot. Never re-enable a station from it.
        var seen = Prefs.DisabledStations.OfType<Station>().Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        return presets.Where(s => s != null && IsWheelId(s.Id, personal) && seen.Add(s.Id)).Take(16).ToList();
    }

    private void ReconcileStations()
    {
        // Explicit game slots win over old preferences. Preserve the order and
        // shuffle flag of the first remaining disabled entry for each station ID.
        var seen = Stations.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        Prefs.DisabledStations.RemoveAll(s => s == null || string.IsNullOrEmpty(s.Id) || !seen.Add(s.Id));
        if (!IsPersonal && Config["custom_playlists"] is JsonArray)
            Prefs.CommunityStations = Stations.ToList();
    }

    public bool IsStationDisabled(string id) => Prefs.DisabledStations.Any(s => s.Id == id);
    public void SetStationEnabled(string id, bool enabled)
    {
        if (enabled)
        {
            var found = Prefs.DisabledStations.FirstOrDefault(s => s.Id == id);
            if (found == null) return;
            if (Stations.Count >= 16) throw new HumanError(Loc.T("ActiveStationLimit"));
            SaveConfig(stations: [..Stations, found]);
        }
        else
        {
            var found = Stations.FirstOrDefault(s => s.Id == id);
            if (found == null) return;
            SaveConfig(stations: Stations.Where(s => s.Id != id).ToList());
            Prefs.DisabledStations.Add(found);
        }
        SavePreferences();
    }
    public void RemoveDisabledStation(string id)
    {
        if (Prefs.DisabledStations.RemoveAll(s => s.Id == id) > 0) SavePreferences();
    }
    public void SetDisabledStationShuffle(string id, bool shuffle)
    {
        int idx = Prefs.DisabledStations.FindIndex(s => s.Id == id);
        if (idx < 0) return;
        Prefs.DisabledStations[idx] = Prefs.DisabledStations[idx] with { Shuffle = shuffle };
        SavePreferences();
    }
    public void SetLastStation(string id) => SetLastStation(id, updatePrimary: true);

    internal void SetLastStation(string id, bool updatePrimary)
    {
        if(LibraryOnly)throw new HumanError(Loc.T("AuthorizeStationEdits"));
        if(id!="DJ_MIXER" && !Stations.Any(s=>s.Id==id)) throw new HumanError(Loc.T("StationNotConfigured"));
        AtomicWrite(LastFile,Encoding.UTF8.GetBytes(id+Environment.NewLine));
        LastStation=id;
        _lastStationExplicit=updatePrimary || id!="DJ_MIXER";
        if(updatePrimary)
        {
            bool changed=false;
            if(IsPersonal)
            {
                if(Prefs.PersonalLast!=id){Prefs.PersonalLast=id;changed=true;}
            }
            else
            {
                if(Prefs.PrimaryStation!=id){Prefs.PrimaryStation=id;changed=true;}
                if(Prefs.LastMode!=id){Prefs.LastMode=id;changed=true;}
            }
            if(changed)
            {
                try{SavePreferences();}
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
            }
        }
    }
    public bool BindPersonalLibrary(string key,bool libraryOnly=false)
    {
        if(string.IsNullOrWhiteSpace(key))throw new HumanError(Loc.T("InvalidTidalProfile"));
        if(libraryOnly)
        {
            if(_libraryIdentity==key && LibraryOnly)return false;
            _libraryIdentity=key;
            if(LibraryOnly)LoadLibrary();
            return true;
        }
        if(Prefs.PersonalKey==key)return false;
        // On a change of identity the hidden presets still belong to the previous listener.
        // Restore them only to remove them from the radio file before binding the new listener.
        if(PrivateProfile && LibraryOnly)SwitchMode(ProfileMode.Personal);
        if(IsPersonal && !LibraryOnly && Stations.Count>0)SaveConfig(stations:[]);
        Prefs.PersonalKey=key;Prefs.PersonalLast="";Prefs.PersonalStations=[];Prefs.PersonalStationsInitialized=false;
        SavePreferences();
        if(IsPersonal)LoadLibrary();
        return true;
    }

    public void SwitchMode(ProfileMode mode,bool libraryOnly=false)
    {
        if(PrivateProfile && mode!=ProfileMode.Personal)throw new HumanError(Loc.T("PersonalProfileOnly"));
        if(libraryOnly && mode!=ProfileMode.Personal)throw new ArgumentException(nameof(libraryOnly));
        if(libraryOnly==LibraryOnly && mode==Mode)return;
        if(_radioStations!=null)
        {
            Prefs.BrowseTidal=false;
            SavePreferences();
            Stations.Clear();Stations.AddRange(_radioStations);
            _radioStations=null;_libraryIdentity=null;
            RefreshLast();LoadLibrary();
        }
        if(libraryOnly)
        {
            if(!PrivateProfile && Origin==Endpoints.Personal)SwitchMode(ProfileMode.Community);
            Prefs.BrowseTidal=true;
            SavePreferences();
            _radioStations=Stations.ToList();
            Stations.Clear();
            RefreshLast();LoadLibrary();
            return;
        }
        if (mode==Mode) return;
        var existing=Stations.ToList();
        if (mode==ProfileMode.Personal)
        {
            Prefs.CommunityStations=existing; Prefs.Community=Origin; Prefs.LastMode=LastStation;
            SavePreferences();
            SaveConfig(stations:RestorePresets(Prefs.PersonalStations, personal: true),endpoint:Endpoints.Personal);
            if(Stations.Any(s=>s.Id==Prefs.PersonalLast)) SetLastStation(Prefs.PersonalLast, updatePrimary: false);
        }
        else
        {
            Prefs.PersonalStations=existing; Prefs.PersonalLast=LastStation;
            SavePreferences(); SaveConfig(stations:RestorePresets(Prefs.CommunityStations, personal: false),endpoint:Prefs.Community);
            string restoreCommunity = Stations.Any(s=>s.Id==Prefs.LastMode) ? Prefs.LastMode :
                Stations.Any(s=>s.Id==Prefs.PrimaryStation) ? Prefs.PrimaryStation : "";
            if(restoreCommunity.Length>0) SetLastStation(restoreCommunity, updatePrimary: false);
        }
        RefreshLast(); LoadLibrary();
    }

#if RADIO_MIXER_PUBLIC_BUILD
    public string SetCustomServerUrl(string rawUrl)
    {
        string normalized = Endpoints.NormalizeBaseOrigin(rawUrl);
        if (string.IsNullOrEmpty(normalized))
            throw new HumanError(Loc.T("InvalidBackendServerUrl"));
        Endpoints.SetCustomServer(normalized);
        Prefs.CustomServerUrl = normalized;
        Prefs.Community = normalized;
        if (!IsPersonal)
        {
            Origin = normalized;
            if (!InvalidConfig && File.Exists(RadioFile))
            {
                try { SaveConfig(endpoint: normalized); }
                catch (HumanError) { }
            }
        }
        SavePreferences();
        return normalized;
    }
#endif

    public void SaveSession(UserSession login)
    {
        if (string.IsNullOrEmpty(AccountOrigin)) throw new HumanError(Loc.T("ConfigureBackendServerFirst"));
        if(PrivateProfile || login.Endpoint!=AccountOrigin) throw new HumanError(Loc.T("GoogleProfileServerMismatch"));
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(login);
        try { AtomicWrite(UserFile,ProtectedData.Protect(plain,Encoding.UTF8.GetBytes(AccountOrigin),DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public UserSession? ReadSession()
    {
        if (PrivateProfile || InvalidConfig || string.IsNullOrEmpty(AccountOrigin)) return null;
        try
        {
            byte[]? cipher = ReadBoundedBytes(UserFile, 64000);
            if (cipher == null) return null;
            byte[] plain=ProtectedData.Unprotect(cipher,Encoding.UTF8.GetBytes(AccountOrigin),DataProtectionScope.CurrentUser);
            try
            {
                var user=JsonSerializer.Deserialize<UserSession>(plain);
                return user is { Token.Length:>0, User.Id.Length:>0 } && user.Endpoint==AccountOrigin ? user : null;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException) { return null; }
    }

    public void ForgetSession()
    {
        if (File.Exists(UserFile) && !IsReparseFile(UserFile)) File.Delete(UserFile);
        PurgeLegacySessionFiles("google-*.bin");
    }
    public static bool GameSelected(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            return Path.IsPathFullyQualified(path)
                && !path.StartsWith(@"\\",StringComparison.Ordinal)
                && Path.GetExtension(path).Equals(".exe",StringComparison.OrdinalIgnoreCase)
                && !string.Equals(path,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase)
                && File.Exists(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static bool SafeDirectoryExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            if (!Directory.Exists(path)) return false;
            var attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    private static bool IsReparseFile(string path)
    {
        try { return Path.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return true; }
    }

    public bool HasMissingSavedModsPath => !string.IsNullOrWhiteSpace(Prefs.VodkaModsPath) && !SafeDirectoryExists(Prefs.VodkaModsPath);

    public void RegisterPluginPath()
    {
        if (PrivateProfile || (!Prefs.LocalOnly && Prefs.GameIntegration == false) || !File.Exists(PluginFile)) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistrySubKey);
            key?.SetValue("PluginPath", PluginFile, RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }

        if (!SafeDirectoryExists(Prefs.VodkaModsPath)) return;
        try
        {
            string installedLoader = Path.Combine(Prefs.VodkaModsPath, "OndaRadioLoader.dll");
            if (!File.Exists(installedLoader) || IsReparseFile(installedLoader)) return;
            string pathFile = Path.Combine(Prefs.VodkaModsPath, "RadioPluginPath.txt");
            if (!IsReparseFile(pathFile))
            {
                string currentTarget = ReadConfiguredPluginTarget(pathFile);
                if (!string.Equals(currentTarget, PluginFile, StringComparison.OrdinalIgnoreCase))
                    AtomicWrite(pathFile, new UTF8Encoding(false).GetBytes(PluginFile + Environment.NewLine));
            }

            if (File.Exists(LoaderSourceFile) && !IsReparseFile(LoaderSourceFile) && !SameFile(LoaderSourceFile, installedLoader))
            {
                AssertNoReparseAncestors(LoaderSourceFile);
                AtomicWrite(installedLoader, File.ReadAllBytes(LoaderSourceFile));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    private static bool HasLarpExecutableInDir(string dir) =>
        File.Exists(Path.Combine(dir, "larp.exe")) ||
        File.Exists(Path.Combine(dir, "larp-znver5.exe")) ||
        File.Exists(Path.Combine(dir, "larp-alderlake.exe")) ||
        File.Exists(Path.Combine(dir, "Native-VI.exe"));

    private static bool HasLarpRootMarkers(string dir) =>
        HasLarpExecutableInDir(dir) ||
        File.Exists(Path.Combine(dir, "larp-launcher.exe")) ||
        File.Exists(Path.Combine(dir, "larpcity-launcher.exe")) ||
        File.Exists(Path.Combine(dir, "lmb.toml")) ||
        File.Exists(Path.Combine(dir, "larp-manifest.json"));

    private static bool IsLarpInstallDir(string dir, out string larpRoot)
    {
        larpRoot = dir;
        string leaf = Path.GetFileName(dir);
        if (leaf.Equals("bin", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent) && (HasLarpRootMarkers(parent) || HasLarpExecutableInDir(dir)))
            {
                larpRoot = Path.TrimEndingDirectorySeparator(parent);
                return true;
            }
        }
        if (HasLarpRootMarkers(dir) || HasLarpExecutableInDir(Path.Combine(dir, "bin")))
        {
            larpRoot = dir;
            return true;
        }
        return false;
    }

    private static bool HasTequilaRootMarkers(string dir) =>
        File.Exists(Path.Combine(dir, "tequila.exe")) ||
        File.Exists(Path.Combine(dir, "tequila-launcher.exe")) ||
        File.Exists(Path.Combine(dir, "native", "tequila-native.exe"));

    private static bool IsTequilaInstallDir(string dir, out string tequilaRoot)
    {
        tequilaRoot = dir;
        string leaf = Path.GetFileName(dir);
        if (leaf.Equals("native", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent) &&
                (HasTequilaRootMarkers(parent) || File.Exists(Path.Combine(dir, "tequila-native.exe"))))
            {
                tequilaRoot = Path.TrimEndingDirectorySeparator(parent);
                return true;
            }
        }
        if (HasTequilaRootMarkers(dir))
        {
            tequilaRoot = dir;
            return true;
        }
        return false;
    }

    public bool HasAutoLoadFolderHint(string selectedPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(selectedPath) || !Path.IsPathFullyQualified(selectedPath) ||
                selectedPath.StartsWith(@"\\", StringComparison.Ordinal))
                return false;

            string dir = File.Exists(selectedPath)
                ? (Path.GetDirectoryName(selectedPath) ?? "")
                : selectedPath;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));

            string leaf = Path.GetFileName(dir);
            if (leaf.Equals("mods", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("asi", StringComparison.OrdinalIgnoreCase))
                return true;

            if (Directory.Exists(Path.Combine(dir, "mods")) ||
                Directory.Exists(Path.Combine(dir, "plugins")) ||
                Directory.Exists(Path.Combine(dir, "asi")))
                return true;

            // Tequila, Vodka, PascalVODKA, Vodka Continued, LARP (LMB / LarpCity), VIctory Suspect and Coroq auto-load mods/ even when the mods folder is created during installation.
            if (IsTequilaInstallDir(dir, out _) ||
                File.Exists(Path.Combine(dir, "vodka.exe")) ||
                File.Exists(Path.Combine(dir, "vodka-avx1.exe")) ||
                File.Exists(Path.Combine(dir, "vodka-continued.exe")) ||
                File.Exists(Path.Combine(dir, "victory-suspect.exe")) ||
                File.Exists(Path.Combine(dir, "suspect.exe")) ||
                File.Exists(Path.Combine(dir, "coroq-engine.exe")) ||
                File.Exists(Path.Combine(dir, "bin", "victory-suspect.exe")) ||
                File.Exists(Path.Combine(dir, "bin", "coroq-engine.exe")) ||
                IsLarpInstallDir(dir, out _))
                return true;

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public string ResolveVodkaModsFolder(string selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath) || !Path.IsPathFullyQualified(selectedPath) ||
            selectedPath.StartsWith(@"\\", StringComparison.Ordinal))
            throw new HumanError(Loc.T("ChooseLocalProjectFolder"));

        string dir = File.Exists(selectedPath)
            ? (Path.GetDirectoryName(selectedPath) ?? throw new HumanError(Loc.T("InvalidPath")))
            : selectedPath;
        dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (!Directory.Exists(dir)) throw new HumanError(Loc.T("SelectedFolderMissing"));

        string leaf = Path.GetFileName(dir);
        string modsDir;
        if (leaf.Equals("mods", StringComparison.OrdinalIgnoreCase))
        {
            modsDir = dir;
        }
        else if (leaf.Equals("plugins", StringComparison.OrdinalIgnoreCase) &&
                 Path.GetDirectoryName(dir) is { Length: > 0 } pluginsParent &&
                 (IsLarpInstallDir(Path.TrimEndingDirectorySeparator(pluginsParent), out string portalRootFromPlugins) ||
                  IsTequilaInstallDir(Path.TrimEndingDirectorySeparator(pluginsParent), out portalRootFromPlugins)))
        {
            // VISE plugins\ / bin\plugins\ only loads .asi plugins, never native .dll mods; route to <root>\mods\.
            modsDir = Path.Combine(portalRootFromPlugins, "mods");
        }
        else if (leaf.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
                 leaf.Equals("asi", StringComparison.OrdinalIgnoreCase))
        {
            modsDir = dir;
        }
        else if (IsTequilaInstallDir(dir, out string tequilaRoot))
        {
            // Tequila Classic (<root>\tequila.exe) and Native (<root>\native\tequila-native.exe) both load <root>\mods\,
            // avoiding VISE's .asi-only <root>\plugins\ folder.
            modsDir = Path.Combine(tequilaRoot, "mods");
        }
        else if (IsLarpInstallDir(dir, out string larpRoot))
        {
            // LarpCity (bin\larp.exe), LMB v0.8 hosted (bin\larp*.exe) and LMB v0.9+ native (<root>\larp.exe)
            // all auto-load <root>\mods\, avoiding VISE's .asi-only bin\plugins\ and surviving v0.8 -> v0.9 upgrades.
            modsDir = Path.Combine(larpRoot, "mods");
        }
        else if (Directory.Exists(Path.Combine(dir, "mods")))
        {
            modsDir = Path.Combine(dir, "mods");
        }
        else if (Directory.Exists(Path.Combine(dir, "plugins")))
        {
            modsDir = Path.Combine(dir, "plugins");
        }
        else if (Directory.Exists(Path.Combine(dir, "asi")))
        {
            modsDir = Path.Combine(dir, "asi");
        }
        else if (Directory.EnumerateFiles(dir, "*.exe").Any())
        {
            modsDir = Path.Combine(dir, "mods");
        }
        else
        {
            modsDir = dir;
        }
        modsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsDir));

        string selfFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
        if (modsDir.Equals(selfFolder, StringComparison.OrdinalIgnoreCase))
            throw new HumanError(Loc.T("ChooseEmulatorFolder"));
        return modsDir;
    }

    internal static string SuggestFavoritesStationTitle(string baseTitle, string? accountHint, IEnumerable<string> existingTitles)
    {
        string cleanBase = string.IsNullOrWhiteSpace(baseTitle) ? "Favorites" : baseTitle.Trim();
        var used = new HashSet<string>(
            existingTitles.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()),
            StringComparer.OrdinalIgnoreCase);

        string cleanHint = (accountHint ?? "").Trim();
        if (cleanHint.Length > 0 &&
            cleanHint.Length <= 32 &&
            !cleanHint.Contains('@') &&
            !string.Equals(cleanHint, "TIDAL", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(cleanHint, "Spotify", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(cleanHint, cleanBase, StringComparison.OrdinalIgnoreCase))
        {
            string withHint = $"{cleanBase} ({cleanHint})";
            if (!used.Contains(withHint)) return withHint;
            for (int n = 2; n <= 99; n++)
            {
                string numberedHint = $"{cleanBase} ({cleanHint} {n})";
                if (!used.Contains(numberedHint)) return numberedHint;
            }
        }

        for (int n = 2; n <= 99; n++)
        {
            string numbered = $"{cleanBase} ({n})";
            if (!used.Contains(numbered)) return numbered;
        }
        return $"{cleanBase} ({DateTime.Now:HHmm})";
    }

    internal static string FormatExplorerFolderArgument(string folder)
    {
        string full = Path.GetFullPath(folder);
        string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return trimmed + Path.DirectorySeparatorChar;
        return trimmed;
    }

    public void OpenPluginFolder()
    {
        try
        {
            string target = FormatExplorerFolderArgument(Folder);
            var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = false
            };
            psi.ArgumentList.Add(target);
            Process.Start(psi)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new HumanError(Loc.T("OpenFolderFailed"));
        }
    }

    internal static readonly string[] KnownPortalExecutables =
    [
        "tequila.exe", "tequila-native.exe", "vodka.exe", "vodka-avx1.exe", "vodka-continued.exe", "larp.exe", "larp-znver5.exe", "larp-alderlake.exe", "Native-VI.exe", "darner.exe",
        "victory.exe", "victory-suspect.exe", "suspect.exe",
        "xcl.exe", "foxhound.exe", "kelvaroq.exe", "coroq-engine.exe",
        "game_scarlett_master.exe"
    ];

    internal static string PortalDisplayName(string exePathOrName)
    {
        string stem = Path.GetFileNameWithoutExtension(exePathOrName);
        string lower = stem.ToLowerInvariant();
        if (lower is "vodka" or "vodka-avx1")
        {
            try
            {
                string? dir = Path.GetDirectoryName(exePathOrName);
                if (!string.IsNullOrEmpty(dir) && Path.IsPathFullyQualified(dir) &&
                    File.Exists(Path.Combine(dir, "Run-Pascal.cmd")))
                    return "PascalVODKA";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        if (lower is "larp" or "larp-znver5" or "larp-alderlake" or "native-vi")
        {
            try
            {
                string? dir = Path.GetDirectoryName(exePathOrName);
                if (!string.IsNullOrEmpty(dir) && Path.IsPathFullyQualified(dir))
                {
                    string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dir));
                    bool check(string name) => File.Exists(Path.Combine(dir, name)) ||
                        (!string.IsNullOrEmpty(parent) && File.Exists(Path.Combine(parent, name)));
                    if (check("lmb.toml") || check("larp-launcher.exe") || check("larp_hal.dll") || check("larp-manifest.json"))
                    {
                        return lower switch
                        {
                            "larp-znver5" => "Larp More Better (Zen 5)",
                            "larp-alderlake" => "Larp More Better (Alder Lake)",
                            _ => "Larp More Better"
                        };
                    }
                    if (check("larpcity-launcher.exe"))
                        return "LarpCity";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return lower switch
        {
            "tequila" => "Tequila",
            "tequila-native" => "Tequila Native",
            "vodka" => "Vodka",
            "vodka-avx1" => "PascalVODKA (AVX1)",
            "vodka-continued" => "Vodka Continued",
            "larp" => "LARP",
            "larp-znver5" => "Larp More Better (Zen 5)",
            "larp-alderlake" => "Larp More Better (Alder Lake)",
            "native-vi" => "Larp More Better",
            "darner" => "Darner",
            "victory" => "Victory",
            "victory-suspect" or "suspect" => "VIctory Suspect",
            "xcl" => "XCL",
            "foxhound" => "Foxhound",
            "kelvaroq" => "Kelvaroq",
            "coroq-engine" => "Coroq",
            "game_scarlett_master" => "Scarlett",
            _ => string.IsNullOrWhiteSpace(stem) ? "Portal" : stem
        };
    }

    internal static string? TryFindPortalExecutable(string? selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(selectedPath) || selectedPath.StartsWith(@"\\", StringComparison.Ordinal))
                return null;
            string full = Path.GetFullPath(selectedPath);
            if (File.Exists(full) && Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(full);
                if (!RadioLink.IsNonGameLauncher(stem) && RadioLink.IsGameHost(stem) && !IsReparseFile(full))
                    return full;
                full = Path.GetDirectoryName(full) ?? "";
            }
            if (!SafeDirectoryExists(full)) return null;
            full = Path.TrimEndingDirectorySeparator(full);

            static string? FindInDir(string d)
            {
                if (!SafeDirectoryExists(d)) return null;
                foreach (string exe in KnownPortalExecutables)
                {
                    string candidate = Path.Combine(d, exe);
                    if (File.Exists(candidate) && !IsReparseFile(candidate))
                        return candidate;
                }
                return null;
            }

            if (FindInDir(full) is { } direct) return direct;
            if (FindInDir(Path.Combine(full, "bin")) is { } binExe) return binExe;
            string leaf = Path.GetFileName(full);
            if (leaf.Equals("mods", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("asi", StringComparison.OrdinalIgnoreCase))
            {
                string? parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent))
                {
                    if (FindInDir(parent) is { } parentExe) return parentExe;
                    if (FindInDir(Path.Combine(parent, "bin")) is { } parentBinExe) return parentBinExe;
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public bool RememberDetectedPortal(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        try
        {
            if (!GameSelected(exePath) || IsReparseFile(exePath)) return false;
            string full = Path.GetFullPath(exePath);
            string stem = Path.GetFileNameWithoutExtension(full);
            if (RadioLink.IsNonGameLauncher(stem)) return false;
            if (!RadioLink.IsLocalFixedOrRemovableDrive(full) || RadioLink.HasReparsePointInPath(full) ||
                RadioLink.IsUntrustedHostLocation(full, Folder))
                return false;

            bool changed = false;
            if (!string.Equals(Prefs.GamePath, full, StringComparison.OrdinalIgnoreCase))
            {
                Prefs.GamePath = full;
                changed = true;
            }

            string? portalDir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(portalDir) &&
                (string.IsNullOrWhiteSpace(Prefs.VodkaModsPath) || !SafeDirectoryExists(Prefs.VodkaModsPath)))
            {
                List<string> candidateDirs = [];
                if (IsLarpInstallDir(portalDir, out string larpRoot))
                    candidateDirs.Add(Path.Combine(larpRoot, "mods"));
                if (IsTequilaInstallDir(portalDir, out string tequilaRoot))
                    candidateDirs.Add(Path.Combine(tequilaRoot, "mods"));
                foreach (string sub in new[] { "mods", "plugins", "asi" })
                    candidateDirs.Add(Path.Combine(portalDir, sub));
                foreach (string candidate in candidateDirs)
                {
                    if (SafeDirectoryExists(candidate) && IsLoaderInstalledAt(candidate))
                    {
                        Prefs.VodkaModsPath = candidate;
                        changed = true;
                        break;
                    }
                }
            }
            return changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private bool IsLoaderInstalledAt(string modsDir)
    {
        if (!SafeDirectoryExists(modsDir)) return false;
        string loaderPath = Path.Combine(modsDir, "OndaRadioLoader.dll");
        if (!File.Exists(loaderPath) || IsReparseFile(loaderPath)) return false;
        string target = ReadConfiguredPluginTarget(Path.Combine(modsDir, "RadioPluginPath.txt"));
        if (target.Length > 0 && !string.Equals(target, PluginFile, StringComparison.OrdinalIgnoreCase))
            return false;
        if (target.Length == 0 && !string.Equals(ReadRegistryPluginPath(), PluginFile, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    public List<DetectedPortal> DiscoverPortals(string? runningHostExePath = null)
    {
        List<DetectedPortal> results = [];
        HashSet<string> seenPortalDirs = new(StringComparer.OrdinalIgnoreCase);
        string selfFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
        string? normRunning = null;
        if (!string.IsNullOrWhiteSpace(runningHostExePath) && GameSelected(runningHostExePath))
        {
            try { normRunning = Path.GetFullPath(runningHostExePath); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }

        void TryAddFolder(string? rawDir, bool isRunningHint = false)
        {
            if (string.IsNullOrWhiteSpace(rawDir)) return;
            try
            {
                if (!SafeDirectoryExists(rawDir)) return;
                string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawDir));
                if (dir.Equals(selfFolder, StringComparison.OrdinalIgnoreCase)) return;
                string? exePath = TryFindPortalExecutable(dir);
                if (exePath == null) return;
                string? exeDir = Path.GetDirectoryName(exePath);
                if (string.IsNullOrEmpty(exeDir)) return;
                exeDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(exeDir));
                if (exeDir.Equals(selfFolder, StringComparison.OrdinalIgnoreCase)) return;
                if (!seenPortalDirs.Add(exeDir)) return;
                string modsDir = ResolveVodkaModsFolder(exeDir);
                bool installed = IsLoaderInstalledAt(modsDir);
                bool running = isRunningHint ||
                    (normRunning != null && string.Equals(normRunning, exePath, StringComparison.OrdinalIgnoreCase));
                results.Add(new DetectedPortal(PortalDisplayName(exePath), exePath, exeDir, modsDir, installed, running));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or HumanError) { }
        }

        if (normRunning != null)
            TryAddFolder(Path.GetDirectoryName(normRunning), isRunningHint: true);

        if (GameSelected(Prefs.GamePath))
            TryAddFolder(Path.GetDirectoryName(Prefs.GamePath));

        if (SafeDirectoryExists(Prefs.VodkaModsPath))
        {
            TryAddFolder(Prefs.VodkaModsPath);
            TryAddFolder(Path.GetDirectoryName(Prefs.VodkaModsPath));
        }

        HashSet<string> rootsToScan = new(StringComparer.OrdinalIgnoreCase);
        void AddParentRoot(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)));
                if (!string.IsNullOrEmpty(parent) && SafeDirectoryExists(parent))
                    rootsToScan.Add(parent);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        if (normRunning != null) AddParentRoot(Path.GetDirectoryName(normRunning));
        if (GameSelected(Prefs.GamePath)) AddParentRoot(Path.GetDirectoryName(Prefs.GamePath));
        if (SafeDirectoryExists(Prefs.VodkaModsPath)) AddParentRoot(Path.GetDirectoryName(Prefs.VodkaModsPath));

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
        {
            string downloads = Path.Combine(userProfile, "Downloads");
            if (SafeDirectoryExists(downloads)) rootsToScan.Add(downloads);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (SafeDirectoryExists(desktop)) rootsToScan.Add(desktop);
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            TryAddFolder(Path.Combine(localAppData, "VODKA"));
            TryAddFolder(Path.Combine(localAppData, "PascalVODKA"));
            TryAddFolder(Path.Combine(localAppData, "Vodka Continued"));
            TryAddFolder(Path.Combine(localAppData, "larp"));
            TryAddFolder(Path.Combine(localAppData, "LarpMoreBetter"));
            TryAddFolder(Path.Combine(localAppData, "LarpCity"));
            string suspectRoot = Path.Combine(localAppData, "VIctorySuspect");
            TryAddFolder(suspectRoot);
            string suspectEngines = Path.Combine(suspectRoot, "engines");
            if (SafeDirectoryExists(suspectEngines)) rootsToScan.Add(suspectEngines);
            TryAddFolder(Path.Combine(localAppData, "Coroq"));
            TryAddFolder(Path.Combine(localAppData, "Programs", "Coroq"));
        }
        foreach (string regPath in new[] { @"Software\Vodka Continued", @"Software\VODKA" })
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(regPath);
                if (key?.GetValue("InstallDir") is string installDir && !string.IsNullOrWhiteSpace(installDir))
                    TryAddFolder(installDir.Trim().Trim('"'));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(programFiles))
            TryAddFolder(Path.Combine(programFiles, "Coroq"));

        int dirsVisited = 0;
        const int maxDirsVisited = 180;
        foreach (string root in rootsToScan)
        {
            if (dirsVisited >= maxDirsVisited) break;
            try
            {
                foreach (string child in Directory.EnumerateDirectories(root))
                {
                    if (++dirsVisited > maxDirsVisited) break;
                    if (!SafeDirectoryExists(child)) continue;
                    TryAddFolder(child);
                    try
                    {
                        foreach (string grand in Directory.EnumerateDirectories(child))
                        {
                            if (++dirsVisited > maxDirsVisited) break;
                            string leaf = Path.GetFileName(grand);
                            if (leaf.Contains("tequila", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("vodka", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("pascal", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("larp", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("lmb", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("native-vi", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("darner", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("suspect", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("victory", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("coroq", StringComparison.OrdinalIgnoreCase) ||
                                leaf.Contains("scarlett", StringComparison.OrdinalIgnoreCase))
                            {
                                TryAddFolder(grand);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }

        return results
            .OrderByDescending(p => p.IsRunning)
            .ThenByDescending(p => p.Name.Equals("Tequila", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => p.LoaderInstalled)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool IsVodkaInstalled(out string modsDir)
    {
        modsDir = "";
        string candidate = Prefs.VodkaModsPath;
        if (!SafeDirectoryExists(candidate)) candidate = "";
        if (string.IsNullOrWhiteSpace(candidate) && GameSelected(Prefs.GamePath))
        {
            string? gameDir = Path.GetDirectoryName(Prefs.GamePath);
            if (!string.IsNullOrEmpty(gameDir))
            {
                List<string> candidateDirs = [];
                if (IsLarpInstallDir(gameDir, out string larpRoot))
                    candidateDirs.Add(Path.Combine(larpRoot, "mods"));
                if (IsTequilaInstallDir(gameDir, out string tequilaRoot))
                    candidateDirs.Add(Path.Combine(tequilaRoot, "mods"));
                foreach (string sub in new[] { "mods", "plugins", "asi" })
                    candidateDirs.Add(Path.Combine(gameDir, sub));
                foreach (string autoMods in candidateDirs)
                {
                    if (SafeDirectoryExists(autoMods) && File.Exists(Path.Combine(autoMods, "OndaRadioLoader.dll")))
                    {
                        candidate = autoMods;
                        break;
                    }
                }
            }
        }
        if (!IsLoaderInstalledAt(candidate)) return false;

        modsDir = candidate;
        return true;
    }

    public string InstallToVodka(string selectedPath)
    {
        if (!LoaderBundled)
            throw new HumanError(Loc.T("MissingPluginFiles"));
        string modsDir = ResolveVodkaModsFolder(selectedPath);
        string selfFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
        try
        {
            AssertNoReparseAncestors(modsDir);
            AssertNoReparseAncestors(LoaderSourceFile);
            Directory.CreateDirectory(modsDir);
            if (!SafeDirectoryExists(modsDir))
                throw new HumanError(Loc.T("ModsFolderWriteDenied"));
            if (!modsDir.Equals(selfFolder, StringComparison.OrdinalIgnoreCase))
            {
                string stalePlugin = Path.Combine(modsDir, "RadioPlugin.dll");
                if (File.Exists(stalePlugin) && !IsReparseFile(stalePlugin))
                {
                    try { File.Delete(stalePlugin); }
                    catch (IOException) { throw new HumanError(Loc.T("CloseGameForDuplicatePlugin")); }
                }
            }
            string loaderDest = Path.Combine(modsDir, "OndaRadioLoader.dll");
            if (IsReparseFile(LoaderSourceFile) || IsReparseFile(loaderDest))
                throw new HumanError(Loc.T("ModsFolderWriteDenied"));
            AtomicWrite(loaderDest, File.ReadAllBytes(LoaderSourceFile), backup: false, durable: true);
            string pathFile = Path.Combine(modsDir, "RadioPluginPath.txt");
            if (IsReparseFile(pathFile))
                throw new HumanError(Loc.T("ModsFolderWriteDenied"));
            AtomicWrite(pathFile, new UTF8Encoding(false).GetBytes(PluginFile + Environment.NewLine));
        }
        catch (HumanError) { throw; }
        catch (IOException)
        {
            throw new HumanError(Loc.T("PluginUpdateFailed"));
        }
        catch (UnauthorizedAccessException)
        {
            throw new HumanError(Loc.T("ModsFolderWriteDenied"));
        }
        Prefs.VodkaModsPath = modsDir;
        string? detectedExe = TryFindPortalExecutable(selectedPath) ?? TryFindPortalExecutable(modsDir);
        if (!string.IsNullOrEmpty(detectedExe) && GameSelected(detectedExe))
            Prefs.GamePath = detectedExe;
        SavePreferences();
        RegisterPluginPath();
        return modsDir;
    }

    public void UninstallFromVodka()
    {
        string modsDir = Prefs.VodkaModsPath;
        if (!SafeDirectoryExists(modsDir) && IsVodkaInstalled(out var detected))
            modsDir = detected;
        if (SafeDirectoryExists(modsDir))
        {
            try
            {
                string loaderDest = Path.Combine(modsDir, "OndaRadioLoader.dll");
                string pathFile = Path.Combine(modsDir, "RadioPluginPath.txt");
                if (File.Exists(loaderDest) && !IsReparseFile(loaderDest)) File.Delete(loaderDest);
                if (File.Exists(pathFile) && !IsReparseFile(pathFile)) File.Delete(pathFile);
            }
            catch (IOException)
            {
                throw new HumanError(Loc.T("CloseGameForRemoval"));
            }
            catch (UnauthorizedAccessException)
            {
                throw new HumanError(Loc.T("ModsFolderRemovalDenied"));
            }
        }
        Prefs.VodkaModsPath = "";
        SavePreferences();
    }

    private static string ReadConfiguredPluginTarget(string pathFile)
    {
        try
        {
            AssertNoReparseAncestors(pathFile);
            if (!File.Exists(pathFile) || new FileInfo(pathFile).Length > 4096) return "";
            foreach (var raw in File.ReadLines(pathFile, Encoding.UTF8))
            {
                string line = raw.Trim().Trim('"');
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (!Path.IsPathFullyQualified(line) || line.StartsWith(@"\\", StringComparison.Ordinal)) return "";
                return Path.GetFullPath(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return "";
    }

    private static string ReadRegistryPluginPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistrySubKey);
            if (key?.GetValue("PluginPath") is string s && !string.IsNullOrWhiteSpace(s))
            {
                string trimmed = s.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
                    return "";
                return Path.GetFullPath(trimmed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException) { }
        return "";
    }

    private static bool SameFile(string a, string b)
    {
        try
        {
            var ia = new FileInfo(a);
            var ib = new FileInfo(b);
            if (!ia.Exists || !ib.Exists || ia.Length != ib.Length) return false;
            using var sa = File.OpenRead(a);
            using var sb = File.OpenRead(b);
            return SHA256.HashData(sa).SequenceEqual(SHA256.HashData(sb));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
