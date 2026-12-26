using System.IO.Pipes;
using System.Security.Principal;

namespace Truestep.Record.Browser;

/// <summary>
/// The local pipe between the native host and the recorder: <c>\\.\pipe\truestep-record-browser-&lt;user SID&gt;</c>. Both ends
/// use <see cref="PipeOptions.CurrentUserOnly"/>: the server's ACL admits only the current user, and the client refuses
/// a server created by another user (pipe-name squatting). Under .NET on Linux / macOS this is a Unix domain socket with
/// the same checks, which is what the tests use.
/// </summary>
public static class BrowserPipe
{
    public const string Prefix = "truestep-record-browser-";

    /// <summary>The pipe name of the current user.</summary>
    public static string NameForCurrentUser()
    {
        if (OperatingSystem.IsWindows())
        {
            using var id = WindowsIdentity.GetCurrent();
            return Prefix + (id.User?.Value ?? Environment.UserName);
        }
        return Prefix + Environment.UserName;
    }

    /// <summary>A server end that waits for one client (the recorder creates one per connection). <paramref name="first"/>:
    /// the recorder's first instance, created with <see cref="PipeOptions.FirstPipeInstance"/> — it fails (IOException /
    /// UnauthorizedAccessException) when the name exists already, so a second recorder of the same user (another data
    /// directory) cannot share the pipe and receive half of the browser's connections.</summary>
    public static NamedPipeServerStream CreateServer(string name, bool first = false) =>
        new(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    /// <summary>Asks whether a recorder listens (<c>truestep-record browser status</c>): sends <c>{"type":"probe"}</c>, which the
    /// recorder answers without treating the caller as a (refused) host.</summary>
    public static async Task<bool> ProbeAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        await using var s = await TryConnectAsync(name, timeout, ct).ConfigureAwait(false);
        if (s == null) return false;
        try
        {
            await Framing.WriteAsync(s, new System.Text.Json.Nodes.JsonObject { ["type"] = "probe" }, ct).ConfigureAwait(false);
            var reply = await Framing.ReadAsync(s, ct).WaitAsync(timeout, ct).ConfigureAwait(false);
            return reply != null && Framing.TypeOf(reply) == "probe";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException) { return false; }
    }

    /// <summary>Connects to the recorder; null when no recorder listens (within <paramref name="timeout"/>).</summary>
    public static async Task<Stream?> TryConnectAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync(timeout, ct).ConfigureAwait(false);
            var connected = client;
            client = null;
            return connected;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (client != null) await client.DisposeAsync().ConfigureAwait(false);
        }
    }
}
