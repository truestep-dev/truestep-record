using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Wintrail.Browser;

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

/// <summary>Installs the native-messaging host for Chrome and Edge for the current user (docs/browser.md#install).</summary>
public static class HostInstall
{
    public const string HostName = "com.wintrail.browser";
    public const string ManifestFileName = HostName + ".json";
    public const string HostExeName = "wintrail-browser-host.exe";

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
        ["description"] = "wintrail browser probe: relays privacy-filtered page events to the local wintrail recorder",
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
