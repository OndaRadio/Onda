using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RadioMixer.Updates;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record Artifact(long Bytes, string Sha256)
{
    internal static Artifact Measure(Stream source) =>
        new(source.Length, Convert.ToHexString(SHA256.HashData(source)));

    internal void Validate(long maximum)
    {
        if (Bytes <= 0 || Bytes > maximum || Sha256 is not { Length: 64 } ||
            !Sha256.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("Impronta del pacchetto non valida.");
    }

    internal void Verify(Stream source)
    {
        if (source.Length != Bytes || this != Measure(source))
            throw new InvalidDataException("Il pacchetto non corrisponde alla firma.");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record ReleasePackage(string Url, string Sha256, long Size)
{
    internal const long MaxPackageBytes = 256L * 1024 * 1024;
    internal const string GitHubReleasesPrefix = "https://github.com/OndaRadio/Onda/releases/download/";
    private const string GitHubReleasesPathPrefix = "/OndaRadio/Onda/releases/download/";

    internal void Validate(UpdateChannel? channel = null)
    {
        if (Size <= 0 || Size > MaxPackageBytes ||
            Sha256 is not { Length: 64 } || !Sha256.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("Impronta del pacchetto non valida.");
        ValidatePackageUri(Url, channel);
    }

    internal static Uri ValidatePackageUri(string url, UpdateChannel? channel = null)
    {
        if (string.IsNullOrWhiteSpace(url) || HasUnsafeRawPath(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new InvalidDataException("Indirizzo del pacchetto non valido.");
        if (uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || HasUnsafePath(uri))
            throw new InvalidDataException("Indirizzo del pacchetto non valido.");
        if (IsTrustedGitHubPackageUri(uri))
            return uri;
        if (channel != null && IsUnderChannelRoot(uri, channel))
            return uri;
        throw new InvalidDataException("Origine del pacchetto non consentita.");
    }

    internal static bool IsTrustedGitHubPackageUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
            HasUnsafeRawPath(uri.OriginalString) || HasUnsafePath(uri))
            return false;

        string path = uri.AbsolutePath;
        if (!path.StartsWith(GitHubReleasesPathPrefix, StringComparison.Ordinal) ||
            !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return false;

        string tail = path[GitHubReleasesPathPrefix.Length..];
        int slash = tail.IndexOf('/');
        return slash > 0 && slash < tail.Length - 1 && tail.IndexOf('/', slash + 1) < 0;
    }

    internal static bool IsUnderChannelRoot(Uri uri, UpdateChannel channel)
    {
        if (!uri.IsAbsoluteUri || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
            HasUnsafeRawPath(uri.OriginalString) || HasUnsafePath(uri))
            return false;
        if (channel.IsLoopbackForTests)
        {
            return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip) &&
                uri.Port == channel.Root.Port &&
                channel.Root.IsBaseOf(uri) &&
                uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            uri.IsDefaultPort &&
            string.Equals(uri.Host, channel.Root.Host, StringComparison.OrdinalIgnoreCase) &&
            channel.Root.IsBaseOf(uri) &&
            uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAllowedRedirectTarget(Uri target, UpdateChannel channel, string? rawLocation = null)
    {
        if (rawLocation != null && HasUnsafeRawPath(rawLocation))
            return false;
        if (!target.IsAbsoluteUri || target.UserInfo != "" || target.Fragment != "" ||
            HasUnsafeRawPath(target.OriginalString) || HasUnsafePath(target))
            return false;

        if (channel.IsLoopbackForTests &&
            string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            IPAddress.TryParse(target.Host, out var ip) && IPAddress.IsLoopback(ip) &&
            target.Port > 0 &&
            channel.IsAllowedLoopbackRedirectPort(target.Port))
            return true;

        if (!string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !target.IsDefaultPort ||
            target.HostNameType != UriHostNameType.Dns ||
            target.IsLoopback)
            return false;

        string host = target.Host;
        if (string.Equals(host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
            return target.AbsolutePath.StartsWith(GitHubReleasesPathPrefix, StringComparison.Ordinal);

        return false;
    }

    // Inspect raw URI path BEFORE System.Uri canonicalizes /../, /./, //, or \.
    internal static bool HasUnsafeRawPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        foreach (char c in raw)
        {
            if (char.IsControl(c)) return true;
        }
        int end = raw.IndexOfAny(['?', '#']);
        string beforeQuery = end >= 0 ? raw[..end] : raw;
        if (beforeQuery.Contains('\\')) return true;

        string rawPath;
        int schemeIdx = beforeQuery.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            int slashIdx = beforeQuery.IndexOf('/', schemeIdx + 3);
            rawPath = slashIdx >= 0 ? beforeQuery[slashIdx..] : "";
        }
        else if (beforeQuery.StartsWith("//", StringComparison.Ordinal))
        {
            int slashIdx = beforeQuery.IndexOf('/', 2);
            rawPath = slashIdx >= 0 ? beforeQuery[slashIdx..] : "";
        }
        else
        {
            rawPath = beforeQuery;
        }

        if (rawPath.Contains("//", StringComparison.Ordinal) ||
            rawPath.Contains("%2e", StringComparison.OrdinalIgnoreCase) ||
            rawPath.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            rawPath.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (string segment in rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..") return true;
        }
        return false;
    }

    private static bool HasUnsafePath(Uri uri)
    {
        string escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        if (escapedPath.Contains('\\') ||
            escapedPath.Contains("//", StringComparison.Ordinal) ||
            escapedPath.Contains("%2e", StringComparison.OrdinalIgnoreCase) ||
            escapedPath.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            escapedPath.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (string segment in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..") return true;
        }
        return false;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record Release(
    string Product, string Version, long Issued, long Expires, Artifact Launcher, Artifact? Plugin,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Personal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Injector = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Loader = null,
    int SchemaVersion = 1,
    int MinSchemaVersion = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Attest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReleasePackage? Package = null)
{
    internal const int CurrentSchemaVersion = 2;
    internal const long NoExpiry = 0;
    internal const long MinIssuedUnix = 1_704_067_200; // 2024-01-01T00:00:00Z
    internal const long MaxFutureSkewSeconds = 300;
    internal const long MaxExplicitLifetimeSeconds = 3650L * 86400L; // 10 years when explicit expiry is set
    internal const string InvalidSchemaMessage = "Formato del manifest non valido.";
    internal const string IncompatibleSchemaMessage = "Aggiornamento incompatibile: scarica manualmente la nuova versione di ONDA.";
    internal const string ProductId = "RadioMixer.Desktop/stable/win-x64/v1";
    internal const string AppName = "ONDA.exe";
    internal const string AttestName = "Onda.Attest.dll";
    internal const string PersonalName = "ONDA.Personal.exe";
    internal const string PluginName = "RadioPlugin.dll";
    internal const string InjectorName = "RadioInjector.exe";
    internal const string LoaderName = "OndaRadioLoader.dll";
    // The v1 feed, staging and recovery paths must stay readable by existing installations.
    internal const string LegacyAppName = "RadioMixer.exe";
    internal const string LegacyPersonalName = "RadioMixer.Personal.exe";
    internal const string Manifest = "latest.json";
    internal const string ManifestV2 = "latest-v2.json";
    internal const int MaxManifestBytes = 8192;
    internal const long MaxLauncherBytes = 256L * 1024 * 1024;
    internal const long MaxAttestBytes = 16L * 1024 * 1024;
    internal const long MaxPluginBytes = 32L * 1024 * 1024;
    internal const long MaxPersonalBytes = 192L * 1024 * 1024;
    internal const long MaxInjectorBytes = 16L * 1024 * 1024;
    internal const long MaxLoaderBytes = 16L * 1024 * 1024;

    internal static bool IsLegacyApp(string? name) =>
        string.Equals(name, LegacyAppName, StringComparison.OrdinalIgnoreCase);

    internal static bool IsLauncher(string? name) =>
        IsLegacyApp(name) || string.Equals(name, AppName, StringComparison.OrdinalIgnoreCase);

    internal static bool IsIncompatibleSchema(Exception ex) =>
        ex is InvalidDataException && string.Equals(ex.Message, IncompatibleSchemaMessage, StringComparison.Ordinal);

    internal Version Validate(DateTimeOffset now, UpdateChannel? channel = null)
    {
        if (Product != ProductId)
            throw new InvalidDataException("Versione o periodo di validità non accettati.");
        if (SchemaVersion < 1 || MinSchemaVersion < 1 || MinSchemaVersion > SchemaVersion)
            throw new InvalidDataException(InvalidSchemaMessage);
        if (MinSchemaVersion > CurrentSchemaVersion)
            throw new InvalidDataException(IncompatibleSchemaMessage);
        long nowUnix = now.ToUnixTimeSeconds();
        bool invalidExpiry = Expires < 0 ||
            (Expires > 0 && (Expires <= nowUnix || Expires <= Issued || Expires > Issued + MaxExplicitLifetimeSeconds));
        if (!System.Version.TryParse(Version, out var version) ||
            version.Revision < 0 || version.ToString(4) != Version ||
            Math.Max(Math.Max(version.Major, version.Minor), Math.Max(version.Build, version.Revision)) > 65535 ||
            Issued < MinIssuedUnix || Issued > nowUnix + MaxFutureSkewSeconds ||
            invalidExpiry ||
            Launcher is null)
            throw new InvalidDataException("Versione o periodo di validità non accettati.");
        if (MinSchemaVersion >= 2 && Package is null)
            throw new InvalidDataException(InvalidSchemaMessage);
        Launcher.Validate(MaxLauncherBytes);
        Attest?.Validate(MaxAttestBytes);
        Plugin?.Validate(MaxPluginBytes);
        Personal?.Validate(MaxPersonalBytes);
        Injector?.Validate(MaxInjectorBytes);
        Loader?.Validate(MaxLoaderBytes);
        Package?.Validate(channel);
        return version;
    }
}

// Authenticate the exact bytes that are parsed. Package URLs are cryptographically signed and origin-pinned.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SignedRelease(byte[] Payload, byte[] Signature)
{
    private const DSASignatureFormat Format = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    internal static byte[] Sign(Release release, ECDsa signer)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(release, ReleaseJson.Default.Release);
        var envelope = new SignedRelease(payload, signer.SignData(payload, HashAlgorithmName.SHA256, Format));
        return JsonSerializer.SerializeToUtf8Bytes(envelope, ReleaseJson.Default.SignedRelease);
    }

    internal static Release Verify(byte[] data, UpdateChannel channel, DateTimeOffset now)
    {
        if (data.Length > Release.MaxManifestBytes) throw new InvalidDataException();
        var envelope = JsonSerializer.Deserialize(data, ReleaseJson.Default.SignedRelease);
        using var verifier = channel.OpenVerifier();
        if (envelope is not { Payload.Length: > 0, Signature.Length: 64 } ||
            !verifier.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256, Format))
            throw new InvalidDataException("Firma del manifest non valida.");
        var release = JsonSerializer.Deserialize(envelope.Payload, ReleaseJson.Default.Release)
            ?? throw new InvalidDataException();
        release.Validate(now, channel);
        return release;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UpdateTransaction(
    Artifact OriginalApp,
    Artifact? OriginalPlugin,
    Artifact? OriginalPersonal,
    Artifact? OriginalInjector,
    Artifact? OriginalLoader,
    bool CreatedInjector,
    bool CreatedLoader,
    Artifact? OriginalAttest = null,
    bool CreatedAttest = false);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Release)), JsonSerializable(typeof(ReleasePackage)), JsonSerializable(typeof(SignedRelease)), JsonSerializable(typeof(UpdateTransaction))]
internal partial class ReleaseJson : JsonSerializerContext;

internal sealed class UpdateChannel
{
    internal Uri Root { get; }
    internal bool IsLoopbackForTests { get; }
    private readonly byte[] _subjectPublicKey;
    private readonly int[] _allowedLoopbackRedirectPorts;

    internal UpdateChannel(string url, string key)
        : this(ParseProductionRoot(url), Convert.FromBase64String(key), isLoopbackForTests: false, Array.Empty<int>()) { }

    private UpdateChannel(Uri root, byte[] subjectPublicKey, bool isLoopbackForTests, int[] allowedLoopbackRedirectPorts)
    {
        Root = root;
        IsLoopbackForTests = isLoopbackForTests;
        _subjectPublicKey = (byte[])subjectPublicKey.Clone();
        _allowedLoopbackRedirectPorts = allowedLoopbackRedirectPorts.Length == 0
            ? Array.Empty<int>()
            : (int[])allowedLoopbackRedirectPorts.Clone();
        using var verifier = OpenVerifier();
    }

    internal bool IsAllowedLoopbackRedirectPort(int port) =>
        IsLoopbackForTests && (_allowedLoopbackRedirectPorts.Length == 0
            ? port == Root.Port
            : Array.IndexOf(_allowedLoopbackRedirectPorts, port) >= 0);

    private static Uri ParseProductionRoot(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var root) || root.Scheme != Uri.UriSchemeHttps ||
            !root.IsDefaultPort || root.IsLoopback || root.HostNameType != UriHostNameType.Dns ||
            root.UserInfo != "" || root.Query != "" || root.Fragment != "" || !root.AbsolutePath.EndsWith('/'))
            throw new InvalidDataException("Indirizzo del canale non valido.");
        return root;
    }

    private static Uri ParseLoopbackTestRoot(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var root) || root.Scheme != Uri.UriSchemeHttp ||
            !IPAddress.TryParse(root.Host, out var ip) || !IPAddress.IsLoopback(ip) ||
            root.Port <= 0 || root.UserInfo != "" || root.Query != "" || root.Fragment != "" ||
            !root.AbsolutePath.EndsWith('/'))
            throw new InvalidDataException("Indirizzo del canale non valido.");
        return root;
    }

    // Internal test-only factories for isolated loopback HTTP integration tests.
    // Production UpdateChannel(string, string) and Embedded() never permit HTTP or loopback URLs.
    internal static UpdateChannel CreateLoopbackForTests(string url, string key, params int[] allowedRedirectPorts) =>
        new(ParseLoopbackTestRoot(url), Convert.FromBase64String(key), isLoopbackForTests: true, allowedRedirectPorts);

    internal UpdateChannel WithLoopbackRootForTests(string url, params int[] allowedRedirectPorts) =>
        new(ParseLoopbackTestRoot(url), _subjectPublicKey, isLoopbackForTests: true, allowedRedirectPorts);

    internal ECDsa OpenVerifier()
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(_subjectPublicKey, out int used);
            if (used != _subjectPublicKey.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
                throw new InvalidDataException("Chiave pubblica P-256 richiesta.");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    internal static UpdateChannel? Embedded()
    {
        var metadata = typeof(UpdateChannel).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        string? Read(string key) => metadata.FirstOrDefault(x => x.Key == key)?.Value;
        var url = Read("RadioMixer.UpdateFeed");
        var key = Read("RadioMixer.UpdateKey");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key)) return null;
        try { return new(url, key); }
        catch (Exception ex) when (ex is FormatException or CryptographicException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }
}
