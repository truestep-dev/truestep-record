using Truestep.Record.Browser;
using Truestep.Record.Collector.Recording;

namespace Truestep.Record.Cli;

/// <summary><c>truestep-record browser install | uninstall | status</c>: the native-messaging host registration for Chrome and
/// Edge (current user, no administrator rights; docs/browser.md#install).</summary>
internal static class BrowserCommand
{
    public static int Run(RecordingStore store, Args a)
    {
        var sub = a.Positional.FirstOrDefault() ?? throw new ArgumentException("browser needs install, uninstall or status");
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("truestep-record browser registers the native host in the Windows registry; it runs on Windows only.");
            return 2;
        }
        var registry = new CurrentUserHostRegistry();
        var dir = ManifestDir(store);
        switch (sub)
        {
            case "install":
            {
                var host = Path.GetFullPath(a.Option("--host") ?? Path.Combine(AppContext.BaseDirectory, HostInstall.HostExeName));
                if (!File.Exists(host)) Console.Error.WriteLine($"warning: {host} does not exist (build src/Truestep.Record.BrowserHost, or pass --host)");
                var ids = a.All("--extension-id").ToList();
                if (a.Flag("--dev")) ids.Add(HostInstall.DevExtensionId); // the unpacked development extension (fixed key)
                if (ids.Count == 0)
                    throw new ArgumentException("browser install needs --dev (the unpacked extension from browser-extension/dist) or --extension-id <id>");
                var path = HostInstall.Install(registry, dir, host, ids);
                Console.WriteLine($"installed {HostInstall.HostName} for Chrome and Edge -> {path}");
                Console.WriteLine($"host: {host}");
                Console.WriteLine($"extensions: {string.Join(", ", ids.Distinct())}");
                Console.WriteLine("next: load browser-extension/dist as an unpacked extension, allow web sites with `truestep-record record --allow-domain …`");
                Console.WriteLine("      (or the tray settings), then press Grant access in the extension's options page.");
                return 0;
            }
            case "uninstall":
                HostInstall.Uninstall(registry, dir);
                Console.WriteLine($"removed {HostInstall.HostName} for Chrome and Edge");
                return 0;
            case "status":
            {
                foreach (var line in HostInstall.Status(registry)) Console.WriteLine(line);
                bool listening = BrowserPipe.ProbeAsync(BrowserPipe.NameForCurrentUser(), TimeSpan.FromMilliseconds(1000), CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine(listening ? "recorder: listening for the browser extension" : "recorder: not running (the extension observes nothing)");
                return 0;
            }
            default:
                throw new ArgumentException($"unknown browser command: {sub}");
        }
    }

    /// <summary><c>&lt;data dir&gt;\browser</c>: kept by <c>purge</c> (it holds no recorded data).</summary>
    internal static string ManifestDir(RecordingStore store) => HostInstall.ManifestDirFor(store.Root);
}
