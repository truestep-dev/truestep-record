using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Truestep.Record.Browser;

/// <summary>The registry keys the browsers read native-messaging host manifests from (HKCU, default value = manifest path).</summary>
public interface IHostRegistry
{
    string? Get(string subKey);
    void Set(string subKey, string manifestPath);
    void Delete(string subKey);
}

[SupportedOSPlatform("windows")]
public sealed class CurrentUserHostRegistry : IHostRegistry
{
    public string? Get(string subKey)
    {
        using var k = Registry.CurrentUser.OpenSubKey(subKey);
        return k?.GetValue(null) as string;
    }

    public void Set(string subKey, string manifestPath)
    {
        using var k = Registry.CurrentUser.CreateSubKey(subKey, writable: true);
        k.SetValue(null, manifestPath, RegistryValueKind.String);
    }

    public void Delete(string subKey) => Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
}

/// <summary>What an installed host manifest says.</summary>
public sealed record InstalledHost(string ManifestPath, string? HostPath, IReadOnlyList<string> ExtensionIds, IReadOnlyList<string>? OtherHostPaths = null)
{
    /// <summary>Every host executable the registered manifests name.</summary>
    public IEnumerable<string> HostPaths => (HostPath is { } p ? [p] : Array.Empty<string>()).Concat(OtherHostPaths ?? []);
}

/// <summary>Installs the native-messaging host for Chrome and Edge for the current user (docs/browser.md#install).</summary>
public static class HostInstall
{
    public const string HostName = "com.truestep.record.browser";
    public const string ManifestFileName = HostName + ".json";
    public const string HostExeName = "truestep-record-browser-host.exe";

    /// <summary>Public key in browser-extension/manifest.json ("key"): it fixes the id of the unpacked extension.</summary>
    public const string DevPublicKey =
        "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAtofM1ED4FiOPVNTI5L02Az2H39E/GKnRVd7jj2R1zi6YPrjUgqVS6vKE5Hcu/bvaTraDiIr39ZrZ8cmsVfXPNfF+g4M/fyGJyZEjuLLCtlWBW6cycU6BvJGwgde+sp32M6/NPmRniROydaDyURCBOmiJS7WMzsDSZ7XzAQ6nlaqgMqT9/Nc8sl/VKKtPWhaa+oqbUbtx1n4rlKfhqI0Mtn4I8MH+n7cY9CSa36Jutiq36wRZjljlT7rwGWhKFelBYIwJeBjDgPlzq2OL5hWiluvXi4g10bdRmqQSrLoSltEe5ZCm3rRFBEUoVjbBn95+FlzF7t+aJzAU8BmIN24gCQIDAQAB";

    /// <summary>The id of the development extension (<see cref="ExtensionIdOf"/> of <see cref="DevPublicKey"/>).</summary>
    public const string DevExtensionId = "ckcakckinlmhlnhmdoeehhnlnoifjmap";

    public static readonly IReadOnlyList<(string Browser, string SubKey)> RegistryKeys =
    [
        ("Chrome", @"Software\Google\Chrome\NativeMessagingHosts\" + HostName),
        ("Edge", @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName),
    ];

    /// <summary>The extension id the browser derives from a manifest "key": the first 128 bits of SHA-256 of the
    /// public key (DER), each hex digit written as a letter a–p.</summary>
    public static string ExtensionIdOf(string publicKeyBase64)
    {
        var hash = SHA256.HashData(Convert.FromBase64String(publicKeyBase64));
        var sb = new StringBuilder(32);
        foreach (var b in hash.AsSpan(0, 16)) sb.Append((char)('a' + (b >> 4))).Append((char)('a' + (b & 0xF)));
        return sb.ToString();
    }

    public static bool IsExtensionId(string id) => id.Length == 32 && id.All(c => c is >= 'a' and <= 'p');

    /// <summary>The host manifest: only the listed extensions may start the host.</summary>
    public static JsonObject Manifest(string hostPath, IEnumerable<string> extensionIds) => new()
    {
        ["name"] = HostName,
        ["description"] = "Truestep Record browser probe: relays privacy-filtered page events to the local truestep-record recorder",
        ["path"] = hostPath,
        ["type"] = "stdio",
        ["allowed_origins"] = new JsonArray(extensionIds.Distinct().Select(id => (JsonNode?)JsonValue.Create($"chrome-extension://{id}/")).ToArray()),
    };

    /// <summary>Writes the manifest into <paramref name="manifestDir"/> and points both browsers' keys at it.</summary>
    public static string Install(IHostRegistry registry, string manifestDir, string hostPath, IReadOnlyList<string> extensionIds)
    {
        foreach (var id in extensionIds)
            if (!IsExtensionId(id)) throw new ArgumentException($"not an extension id: {id}");
        if (!Path.IsPathFullyQualified(hostPath)) throw new ArgumentException($"the host path must be absolute: {hostPath}");
        Directory.CreateDirectory(manifestDir);
        var path = Path.Combine(manifestDir, ManifestFileName);
        File.WriteAllText(path, Manifest(hostPath, extensionIds).ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        foreach (var (_, key) in RegistryKeys) registry.Set(key, path);
        return path;
    }

    public static void Uninstall(IHostRegistry registry, string manifestDir)
    {
        foreach (var (_, key) in RegistryKeys) registry.Delete(key);
        var path = Path.Combine(manifestDir, ManifestFileName);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary><c>&lt;data dir&gt;\browser</c>: where <c>truestep-record browser install</c> writes the manifest and the recorder
    /// reads it back (kept by <c>purge</c>: it holds no recorded data).</summary>
    public static string ManifestDirFor(string dataDir) => Path.Combine(dataDir, "browser");

    /// <summary>The installed host as its manifest states it: the host executable and the extension ids allowed to
    /// start it. Null when the manifest is missing or unreadable.</summary>
    public static InstalledHost? ReadManifest(string manifestPath)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(manifestPath)) is not JsonObject m) return null;
            var host = m["path"] is JsonValue p && p.TryGetValue<string>(out var s) ? s : null;
            var ids = m["allowed_origins"] is JsonArray a
                ? a.Select(o => o is JsonValue v && v.TryGetValue<string>(out var origin) ? ExtensionIdOfOrigin(origin) : null).OfType<string>().ToList()
                : [];
            return new InstalledHost(manifestPath, host, ids);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>"chrome-extension://abc…/" → "abc…"; null when it is not an extension origin.</summary>
    public static string? ExtensionIdOfOrigin(string? origin)
    {
        const string prefix = "chrome-extension://";
        if (origin == null || !origin.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var id = origin[prefix.Length..].TrimEnd('/');
        return IsExtensionId(id) ? id : null;
    }

    /// <summary>The extension ids every registered manifest (Chrome, Edge) allows: what the host accepts as its caller.</summary>
    public static IReadOnlySet<string> RegisteredExtensionIds(IHostRegistry registry) =>
        RegistryKeys.Select(k => registry.Get(k.SubKey)).OfType<string>().Select(ReadManifest).OfType<InstalledHost>()
            .SelectMany(h => h.ExtensionIds).ToHashSet(StringComparer.Ordinal);

    /// <summary>The installed host as the browsers find it: the manifest the registry points at (Edge first, then Chrome
    /// — what the host itself checks), else the one in <paramref name="dataDir"/>'s <c>browser</c> folder. When the
    /// registry names a manifest, it wins: the recorder must check the same host and extension ids the browser runs.
    /// When Chrome and Edge point at different manifests, the result is their union (extension ids and host paths), as
    /// the host accepts a caller allowed by either.</summary>
    public static InstalledHost? FindInstalled(IHostRegistry? registry, string dataDir)
    {
        var found = registry == null ? [] : RegistryKeys.Reverse().Select(k => registry.Get(k.SubKey)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(ReadManifest).OfType<InstalledHost>().ToList();
        if (found.Count == 0) return ReadManifest(Path.Combine(ManifestDirFor(dataDir), ManifestFileName));
        var first = found[0];
        return first with
        {
            ExtensionIds = found.SelectMany(h => h.ExtensionIds).Distinct(StringComparer.Ordinal).ToList(),
            OtherHostPaths = found.Skip(1).Select(h => h.HostPath).OfType<string>().ToList(),
        };
    }

    /// <summary>Two paths name the same file (full paths, case-insensitive as on Windows).</summary>
    public static bool IsSameFile(string? a, string? b) =>
        a != null && b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>One line per browser and one for the manifest: what is registered and where it points.</summary>
    public static IReadOnlyList<string> Status(IHostRegistry registry)
    {
        var lines = new List<string>();
        foreach (var (browser, key) in RegistryKeys)
        {
            var manifest = registry.Get(key);
            if (manifest == null) { lines.Add($"{browser}: not installed"); continue; }
            if (!File.Exists(manifest)) { lines.Add($"{browser}: registered, but {manifest} is missing"); continue; }
            try
            {
                var m = JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject;
                var host = m?["path"]?.GetValue<string>();
                var origins = m?["allowed_origins"] is JsonArray a ? string.Join(", ", a.Select(x => x?.GetValue<string>())) : "";
                lines.Add($"{browser}: {manifest} -> {host}{(host != null && !File.Exists(host) ? " (missing!)" : "")}; allowed: {origins}");
            }
            catch (JsonException ex) { lines.Add($"{browser}: {manifest} is not valid JSON ({ex.Message})"); }
        }
        return lines;
    }
}
