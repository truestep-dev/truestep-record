using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Truestep.Record.Browser;

namespace Truestep.Record.BrowserHost;

/// <summary>
/// Started by Chrome / Edge with the caller's origin (<c>chrome-extension://&lt;id&gt;/</c>) as the first argument; talks
/// native messaging on stdin / stdout until the extension disconnects. Writes nothing else to stdout. Diagnostics go to
/// stderr (the browser's log when it runs with logging enabled).
/// </summary>
public static partial class Program
{
    public static async Task<int> Main(string[] args)
    {
        var extensionId = HostInstall.ExtensionIdOfOrigin(args.FirstOrDefault());
        if (OperatingSystem.IsWindows())
        {
            // the browser already enforces allowed_origins; check again against what `truestep-record browser install` registered
            var allowed = HostInstall.RegisteredExtensionIds(new CurrentUserHostRegistry());
            if (extensionId == null || !allowed.Contains(extensionId))
            {
                Console.Error.WriteLine($"[truestep-record-browser-host] caller {args.FirstOrDefault()} is not a registered extension; exiting");
                return 1;
            }
        }
        var (exe, pid) = FindBrowser();
        var identity = new HostIdentity(exe, pid, extensionId);
        var pipe = BrowserPipe.NameForCurrentUser();
        await using var stdin = Console.OpenStandardInput();
        await using var stdout = Console.OpenStandardOutput();
        var relay = new HostRelay(stdin, stdout, ct => BrowserPipe.TryConnectAsync(pipe, TimeSpan.FromSeconds(1), ct), identity,
            m => Console.Error.WriteLine($"[truestep-record-browser-host] {m}"))
        {
            Version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1",
        };
        try { await relay.RunAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        return 0;
    }

    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase) { "chrome.exe", "msedge.exe" };

    /// <summary>The browser's main process: the nearest ancestor that is chrome.exe / msedge.exe (the browser may start
    /// the host through cmd.exe). (null, null) when not found; the recorder then uses the extension's own guess.</summary>
    private static (string? exe, int? pid) FindBrowser()
    {
        if (!OperatingSystem.IsWindows()) return (null, null);
        try
        {
            int pid = Environment.ProcessId;
            for (int depth = 0; depth < 4; depth++)
            {
                pid = ParentOf(pid);
                if (pid <= 0) break;
                using var p = Process.GetProcessById(pid);
                var name = p.ProcessName + ".exe";
                if (Browsers.Contains(name)) return (name.ToLowerInvariant() == "msedge.exe" ? "msedge.exe" : "chrome.exe", pid);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"[truestep-record-browser-host] browser process not found: {ex.Message}");
        }
        return (null, null);
    }

    [SupportedOSPlatform("windows")]
    private static int ParentOf(int pid)
    {
        using var p = Process.GetProcessById(pid);
        int status = NtQueryInformationProcess(p.Handle, 0, out var info, Marshal.SizeOf<ProcessBasicInformation>(), out _);
        return status == 0 ? (int)info.InheritedFromUniqueProcessId : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [LibraryImport("ntdll.dll")]
    [SupportedOSPlatform("windows")]
    private static partial int NtQueryInformationProcess(nint processHandle, int processInformationClass, out ProcessBasicInformation info, int length, out int returnLength);
}
