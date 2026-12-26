using System.IO.Pipes;
using Windows.Win32;
using Truestep.Record.Collector.Sources.Desktop.Os;

namespace Truestep.Record.Collector.Sources.Browser;

/// <summary>Who is at the other end of the browser pipe (Windows).</summary>
internal static class PipeClient
{
    /// <summary>The executable path of the connected client process, or null.</summary>
    public static string? ImageOf(NamedPipeServerStream server)
    {
        if (!OperatingSystem.IsWindows()) return null;
        return PInvoke.GetNamedPipeClientProcessId(server.SafePipeHandle, out uint pid) ? Processes.ExeNow((int)pid) : null;
    }
}
