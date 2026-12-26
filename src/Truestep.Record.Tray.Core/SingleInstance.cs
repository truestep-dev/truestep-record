using System.Security.Cryptography;
using System.Text;

namespace Truestep.Record.Tray;

/// <summary>
/// One tray app per data directory and session. The first instance owns a mutex and listens on a named event; a second
/// instance sets that event (the first one shows "already running" as a balloon) and exits at once with code 0 — no
/// window of its own, so nothing is left on screen when it exits.
/// </summary>
public static class SingleInstance
{
    public enum Action
    {
        /// <summary>This is the first instance: run.</summary>
        Run,
        /// <summary>The running instance was told to show "already running": exit 0 now.</summary>
        ExitSignalled,
        /// <summary>The running instance could not be reached (still starting): exit 0 now, silently.</summary>
        ExitQuietly,
    }

    public static Action Decide(bool ownsMutex, bool signalled) =>
        ownsMutex ? Action.Run : signalled ? Action.ExitSignalled : Action.ExitQuietly;

    /// <summary>Session-local names derived from the data directory (case-insensitive, like Windows paths).</summary>
    public static (string mutex, string showEvent) Names(string root)
    {
        var full = root.TrimEnd('\\', '/').ToUpperInvariant();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16];
        return ($@"Local\truestep-record-tray-{hash}", $@"Local\truestep-record-tray-{hash}-show");
    }

    /// <summary>Second instance: asks the running one to show itself. False when it is not listening (yet).</summary>
    public static bool Signal(string showEvent)
    {
        try
        {
            using var e = EventWaitHandle.OpenExisting(showEvent);
            return e.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return false; }
    }

    /// <summary>
    /// First instance: calls <paramref name="onSignal"/> (on a background thread) every time a second instance starts,
    /// until the returned listener is disposed.
    /// </summary>
    public static IDisposable Listen(string showEvent, Action<int>? onSignal = null, System.Action? onShow = null)
    {
        var e = new EventWaitHandle(false, EventResetMode.AutoReset, showEvent);
        var stop = new ManualResetEvent(false);
        int count = 0;
        var t = new Thread(() =>
        {
            var handles = new WaitHandle[] { stop, e };
            while (WaitHandle.WaitAny(handles) == 1)
            {
                count++;
                onSignal?.Invoke(count);
                onShow?.Invoke();
            }
        }) { IsBackground = true, Name = "truestep-record-tray-instance" };
        t.Start();
        return new Listener(e, stop, t);
    }

    private sealed class Listener(EventWaitHandle e, ManualResetEvent stop, Thread t) : IDisposable
    {
        public void Dispose()
        {
            stop.Set();
            t.Join(TimeSpan.FromSeconds(2));
            e.Dispose();
            stop.Dispose();
        }
    }
}
