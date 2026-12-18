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
internal sealed record Release(
    string Product, string Version, long Issued, long Expires, Artifact Launcher, Artifact? Plugin,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Personal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Injector = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Loader = null,
    int SchemaVersion = Release.CurrentSchemaVersion,
    int MinSchemaVersion = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Attest = null)
{
    internal const int CurrentSchemaVersion = 1;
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
    internal const int MaxManifestBytes = 8192;

    internal static bool IsLegacyApp(string? name) =>
        string.Equals(name, LegacyAppName, StringComparison.OrdinalIgnoreCase);

    internal static bool IsLauncher(string? name) =>
        IsLegacyApp(name) || string.Equals(name, AppName, StringComparison.OrdinalIgnoreCase);

    internal static bool IsIncompatibleSchema(Exception ex) =>
        ex is InvalidDataException && string.Equals(ex.Message, IncompatibleSchemaMessage, StringComparison.Ordinal);

    internal Version Validate(DateTimeOffset now)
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
        Launcher.Validate(256 * 1024 * 1024);
        Attest?.Validate(16 * 1024 * 1024);
        Plugin?.Validate(32 * 1024 * 1024);
        Personal?.Validate(192 * 1024 * 1024);
        Injector?.Validate(16 * 1024 * 1024);
        Loader?.Validate(16 * 1024 * 1024);
        return version;
    }
}

// Authenticate the exact bytes that are parsed. No URL, filename or executable argument comes from the manifest.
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
        release.Validate(now);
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
[JsonSerializable(typeof(Release)), JsonSerializable(typeof(SignedRelease)), JsonSerializable(typeof(UpdateTransaction))]
internal partial class ReleaseJson : JsonSerializerContext;

internal sealed class UpdateChannel
{
    internal Uri Root { get; }
    private readonly byte[] _subjectPublicKey;

    internal UpdateChannel(string url, string key)
        : this(ParseProductionRoot(url), Convert.FromBase64String(key)) { }

    private UpdateChannel(Uri root, byte[] subjectPublicKey)
    {
        Root = root;
        _subjectPublicKey = (byte[])subjectPublicKey.Clone();
        using var verifier = OpenVerifier();
    }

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
    internal static UpdateChannel CreateLoopbackForTests(string url, string key) =>
        new(ParseLoopbackTestRoot(url), Convert.FromBase64String(key));

    internal UpdateChannel WithLoopbackRootForTests(string url) =>
        new(ParseLoopbackTestRoot(url), _subjectPublicKey);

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
