using System.IO.Pipes;
using System.Security.Principal;

namespace Wintrail.Browser;

/// <summary>
/// The local pipe between the native host and the recorder: <c>\\.\pipe\wintrail-browser-&lt;user SID&gt;</c>. Both ends
/// use <see cref="PipeOptions.CurrentUserOnly"/>: the server's ACL admits only the current user, and the client refuses
/// a server created by another user (pipe-name squatting). Under .NET on Linux / macOS this is a Unix domain socket with
/// the same checks, which is what the tests use.
/// </summary>
public static class BrowserPipe
{
    public const string Prefix = "wintrail-browser-";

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

    /// <summary>A server end that waits for one client (the recorder creates one per connection).</summary>
    public static NamedPipeServerStream CreateServer(string name) =>
        new(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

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
