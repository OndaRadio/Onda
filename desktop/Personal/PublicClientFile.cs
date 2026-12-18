using System.Security;
using System.Text.Json;

namespace RadioMixer.Personal;

// Only an application's public device configuration. No broker address, credential or account can be set here.
internal static class PublicClientFile
{
    private const int MaxBytes = 8192;
    private static readonly ClientSettings Invalid = new("", "", [], null) { InvalidPublicFile = true };

    internal static ClientSettings ForCurrentUser() => Load(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ClientSettings.Embedded());

    // The test suite supplies a private fixture root. Production always uses the Windows known folder above.
    internal static ClientSettings Load(string localAppData, ClientSettings embedded)
    {
        try
        {
            if (!Path.IsPathFullyQualified(localAppData)) return Invalid;
            string directory = Path.Combine(localAppData, "OndaRadio");
            string path = Path.Combine(directory, "TidalClient.json");
            if (!File.Exists(path))
            {
                string legacyDir = Path.Combine(localAppData, "RadioMixer");
                string legacyPath = Path.Combine(legacyDir, "TidalClient.json");
                if (File.Exists(legacyPath))
                {
                    directory = legacyDir;
                    path = legacyPath;
                }
            }
            const FileAttributes blocked = FileAttributes.ReparsePoint | FileAttributes.Device;
            if ((File.GetAttributes(directory) & (blocked | FileAttributes.Directory)) != FileAttributes.Directory ||
                (File.GetAttributes(path) & (blocked | FileAttributes.Directory)) != 0) return Invalid;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is < 2 or > MaxBytes) return Invalid;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            ReadOnlyMemory<byte> json = bytes;
            if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 3
            });
            return Parse(document.RootElement);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return embedded; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException or
            ArgumentException or NotSupportedException or InvalidOperationException) { return Invalid; }
    }

    private static ClientSettings Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return Invalid;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root.EnumerateObject())
            if (item.Name is not ("clientId" or "scopes" or "mediaHosts") || !fields.Add(item.Name)) return Invalid;
        if (fields.Count != 3 || root.Get("clientId").ValueKind != JsonValueKind.String ||
            root.Get("scopes").ValueKind != JsonValueKind.String || root.Get("mediaHosts").ValueKind != JsonValueKind.Array)
            return Invalid;
        string id = root.Text("clientId");
        if (id.Length is < 3 or > 128 || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) return Invalid;

        string scopeText = root.Text("scopes");
        var scopes = scopeText.Split(' ');
        if (scopes.Length is < 1 or > 6 || scopes.Distinct(StringComparer.Ordinal).Count() != scopes.Length ||
            scopes.Any(s => s is not ("r_usr" or "user.read" or "collection.read" or "playlists.read" or
                "search.read" or "entitlements.read"))) return Invalid;

        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in root.Get("mediaHosts").EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || hosts.Count >= 32) return Invalid;
            string host = value.Text();
            if (host.Length is < 11 or > 240 || !host.EndsWith(".tidal.com", StringComparison.OrdinalIgnoreCase) ||
                host.Split('.').Any(label => label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-' ||
                    label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) ||
                host.ToLowerInvariant() is "www.tidal.com" or "link.tidal.com" or "listen.tidal.com" or
                    "developer.tidal.com" or "account.tidal.com" or "accounts.tidal.com" or "resources.tidal.com" ||
                !hosts.Add(host)) return Invalid;
        }
        var accepted = ClientSettings.CleanHosts(hosts);
        return accepted.Length != hosts.Count ? Invalid : new ClientSettings(id, scopeText, accepted, null);
    }
}
