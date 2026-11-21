using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Wintrail.Browser;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Desktop;

namespace Wintrail.Collector.Sources.Browser;

/// <summary>Accepts connections from native hosts (one per browser connection).</summary>
public interface IBrowserListener
{
    Task<Stream> AcceptAsync(CancellationToken ct);
}

/// <summary>
/// The per-user named pipe (<see cref="BrowserPipe"/>). The first instance is created with FirstPipeInstance (a
/// second recorder of the same user cannot share the name), and the next instance is created before a connected one
/// is handed out, so the name never lapses while the recorder runs. On Windows, a client whose process image is not
/// the installed host (<see cref="VerifyClientImage"/>) is disconnected.
/// </summary>
public sealed class PipeBrowserListener(string name) : IBrowserListener
{
    public string Name { get; } = name;

    /// <summary>Windows: the client's executable path → accept? Null = no check.</summary>
    public Func<string?, bool>? VerifyClientImage { get; init; }

    private System.IO.Pipes.NamedPipeServerStream? _next;
    private long _rejected;

    /// <summary>Connections refused because the client was not the installed host.</summary>
    public long Rejected => Interlocked.Read(ref _rejected);

    public async Task<Stream> AcceptAsync(CancellationToken ct)
    {
        while (true)
        {
            var server = _next ?? BrowserPipe.CreateServer(Name, first: true);
            _next = null;
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            _next = BrowserPipe.CreateServer(Name); // while `server` still holds the name
            if (OperatingSystem.IsWindows() && VerifyClientImage != null && !VerifyClientImage(PipeClient.ImageOf(server)))
            {
                Interlocked.Increment(ref _rejected);
                await server.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            return server;
        }
    }
}

public sealed class BrowserSourceOptions
{
    /// <summary>Web sites the user allowed (<c>--allow-domain</c>). Empty: the source runs (the extension learns that
    /// a recorder is there) but nothing is observed.</summary>
    public required DomainList Domains { get; init; }
    public IValuePermission? Values { get; init; }
    /// <summary>Browsers (exe names) on the value deny list: no content names even in the value window (the privacy
    /// filter also drops their page text).</summary>
    public IReadOnlySet<string>? ValueDenyApps { get; init; }
    /// <summary>Observe JS dialogs through the main-world wrapper (<c>--browser-dialogs</c>).</summary>
    public bool Dialogs { get; init; }
    public Func<bool> IsPaused { get; init; } = static () => false;
    public required RefRegistry Refs { get; init; }
    public required IBrowserListener Listener { get; init; }
    public Func<DateTimeOffset> Clock { get; init; } = static () => DateTimeOffset.Now;
    public TimeSpan PolicyPoll { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>The installed host (read again per connection): a host whose hello names an extension the manifest does
    /// not allow is refused. Null = no check (tests); a function returning null = not installed: every host is refused.</summary>
    public Func<InstalledHost?>? Installed { get; init; }
    public Action<string> Log { get; init; } = static _ => { };
}

/// <summary>
/// The recorder's end of the browser probe (docs/browser.md): listens on the per-user pipe, sends each connected host
/// the policy (allowed domains, value window, pause, JS dialogs) on connect and on every change, and turns the event
/// batches it receives into raw events for the pipeline. It never sends anything that makes the extension act.
/// </summary>
public sealed class BrowserSource(BrowserSourceOptions options) : ISource
{
    public string Name => SourceNames.Browser;
    public SourceHealth Health { get; } = new();

    private readonly BrowserEventMap _map = new(options.Refs, options.Domains, options.Clock, options.Values, options.ValueDenyApps);
    private readonly ConcurrentDictionary<Connection, byte> _connections = new();
    private volatile BrowserPolicy _policy = BrowserPolicy.Off;
    private long _events, _browserDropped, _hostDropped, _channelFull, _refusedHosts;

    private sealed class Connection(Stream stream, BrowserClient client)
    {
        public Stream Stream { get; } = stream;
        public BrowserClient Client { get; } = client;
        public SemaphoreSlim Write { get; } = new(1, 1);
    }

    /// <summary>The policy as the recorder states it now.</summary>
    public BrowserPolicy CurrentPolicy()
    {
        var now = options.Clock();
        bool values = options.Values?.IsActive(now) == true && options.Values.ExpiresAt is { } until && until > now;
        return new BrowserPolicy
        {
            Recorder = true,
            Paused = options.IsPaused(),
            Domains = options.Domains.Entries,
            Values = values,
            ValuesUntil = values ? options.Values!.ExpiresAt : null,
            Dialogs = options.Dialogs,
        };
    }

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        _policy = CurrentPolicy();
        UpdateHealth();
        EventHandler changed = (_, _) => _ = BroadcastIfChanged(ct);
        if (options.Values != null) options.Values.Changed += changed;
        try
        {
            var poll = PollPolicy(ct);
            var handlers = new List<Task>();
            while (!ct.IsCancellationRequested)
            {
                Stream s;
                try { s = await options.Listener.AcceptAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // e.g. another user's or another data directory's recorder owns the pipe name
                    Health.State = HealthState.Unavailable;
                    Health.RecordError($"browser pipe in use or not available (another recorder of this user?): {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    continue;
                }
                handlers.RemoveAll(t => t.IsCompleted);
                handlers.Add(Task.Run(() => Serve(s, output, ct), CancellationToken.None));
            }
            await Task.WhenAll([.. handlers, poll]).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (options.Values != null) options.Values.Changed -= changed;
        }
    }

    private async Task PollPolicy(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(options.PolicyPoll, ct).ConfigureAwait(false);
                await BroadcastIfChanged(ct).ConfigureAwait(false);
                UpdateHealth();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task BroadcastIfChanged(CancellationToken ct)
    {
        var p = CurrentPolicy();
        if (p.SameAs(_policy)) return;
        _policy = p;
        foreach (var c in _connections.Keys) await Send(c, p.ToJson(), ct).ConfigureAwait(false);
    }

    private async Task Serve(Stream s, ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        Connection? c = null;
        try
        {
            JsonObject? hello;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(options.HelloTimeout);
                hello = await Framing.ReadAsync(s, timeout.Token).ConfigureAwait(false);
            }
            if (hello == null || Framing.TypeOf(hello) != "hello") return;
            if (!ExtensionAllowed(hello)) { Interlocked.Increment(ref _refusedHosts); return; }
            c = new Connection(s, ClientOf(hello));
            _connections[c] = 0;
            UpdateHealth();
            await Send(c, _policy.ToJson(), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                var m = await Framing.ReadAsync(s, ct).ConfigureAwait(false);
                if (m == null) break;
                switch (Framing.TypeOf(m))
                {
                    case "events" when m["events"] is JsonArray events:
                        foreach (var e in events.Take(HostRelay.MaxEventsPerBatch))
                            if (e is JsonObject o && _map.Map(o, c.Client) is { } raw)
                            {
                                Health.LastEventAt = raw.Time;
                                Interlocked.Increment(ref _events);
                                if (!output.TryWrite(raw)) Interlocked.Increment(ref _channelFull);
                            }
                        break;
                    case "status":
                        Interlocked.Exchange(ref _browserDropped, Long(m["dropped"]));
                        Interlocked.Exchange(ref _hostDropped, Long(m["hostDropped"]));
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            options.Log($"browser connection: {ex.Message}");
        }
        finally
        {
            if (c != null) _connections.TryRemove(c, out _);
            await s.DisposeAsync().ConfigureAwait(false);
            UpdateHealth();
        }
    }

    /// <summary>The hello names an extension the installed manifest allows (no check without <see cref="BrowserSourceOptions.Installed"/>).</summary>
    private bool ExtensionAllowed(JsonObject hello)
    {
        if (options.Installed == null) return true;
        var id = hello["extensionId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return id != null && options.Installed() is { } host && host.ExtensionIds.Contains(id);
    }

    private static BrowserClient ClientOf(JsonObject hello)
    {
        var exe = hello["browser"] is JsonValue b && b.TryGetValue<string>(out var x) && x is "msedge.exe" or "chrome.exe" ? x : "browser.exe";
        int pid = hello["pid"] is JsonValue p && p.TryGetValue<int>(out var n) && n > 0 ? n : 0;
        return new BrowserClient(exe, pid);
    }

    private async Task Send(Connection c, JsonObject m, CancellationToken ct)
    {
        await c.Write.WaitAsync(ct).ConfigureAwait(false);
        try { await Framing.WriteAsync(c.Stream, m, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        finally { c.Write.Release(); }
    }

    private void UpdateHealth()
    {
        if (Health.State is HealthState.Stopped) return;
        if (Health.State != HealthState.Unavailable || !_connections.IsEmpty)
            Health.State = options.Domains.IsEmpty ? HealthState.Disabled : HealthState.Healthy;
        var browsers = string.Join(",", _connections.Keys.Select(c => c.Client.Exe).Distinct());
        Health.Detail = options.Domains.IsEmpty
            ? "no web site allowed (--allow-domain)"
            : $"{_connections.Count} browser connection(s){(browsers.Length > 0 ? " (" + browsers + ")" : "")}; {Interlocked.Read(ref _events)} events, "
              + $"{_map.Rejected} rejected, {Interlocked.Read(ref _refusedHosts) + ((options.Listener as PipeBrowserListener)?.Rejected ?? 0)} hosts refused, dropped: {Interlocked.Read(ref _browserDropped)} in the browser, {Interlocked.Read(ref _hostDropped)} in the host, "
              + $"{Interlocked.Read(ref _channelFull)} channel full";
    }

    private static long Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) && l >= 0 ? l : 0;
}
