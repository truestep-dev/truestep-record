using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Truestep.Record.Browser;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Desktop;

namespace Truestep.Record.Collector.Sources.Browser;

/// <summary>Accepts connections from native hosts (one per browser connection).</summary>
public interface IBrowserListener
{
    Task<Stream> AcceptAsync(CancellationToken ct);
}

/// <summary>
/// The per-user named pipe (<see cref="BrowserPipe"/>). The first instance is created with FirstPipeInstance (a
/// second recorder of the same user cannot share the name), and the next instance is created before a connected one
/// is handed out, so the name never lapses while the recorder runs. Who the client is, is checked by the source
/// (<see cref="BrowserSourceOptions.VerifyClient"/>) once it said what it wants (a status probe is answered, not refused).
/// </summary>
public sealed class PipeBrowserListener(string name) : IBrowserListener
{
    public string Name { get; } = name;

    private System.IO.Pipes.NamedPipeServerStream? _next;

    public async Task<Stream> AcceptAsync(CancellationToken ct)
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
        return server;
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
    /// <summary>The key for the AI-chat hashes (<see cref="AiHash.DeriveKey"/> of the installation key), sent to the
    /// extension in the policy. Null: no hashes (prompt, conversation and attachment-name hashes are left out).</summary>
    public byte[]? AiHashKey { get; init; }
    /// <summary>Raw titles of AI-chat tabs, in memory only (the privacy filter recognises browser windows showing them;
    /// docs/lineage.md). Cleared when no extension is connected. Null = not kept.</summary>
    public Lineage.AiTabTitles? AiTitles { get; init; }
    public Func<bool> IsPaused { get; init; } = static () => false;
    public required RefRegistry Refs { get; init; }
    public required IBrowserListener Listener { get; init; }
    public Func<DateTimeOffset> Clock { get; init; } = static () => DateTimeOffset.Now;
    public TimeSpan PolicyPoll { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>The installed host (read again per connection): a host whose hello names an extension the manifest does
    /// not allow is refused. Null = no check (tests); a function returning null = not installed: every host is refused.</summary>
    public Func<InstalledHost?>? Installed { get; init; }
    /// <summary>Is the connected client the installed host (Windows: the pipe client's process image)? Checked after the
    /// first message; a status probe (<c>{"type":"probe"}</c>, e.g. <c>truestep-record browser status</c>) is only answered
    /// and never counted as refused. Null = no check.</summary>
    public Func<Stream, bool>? VerifyClient { get; init; }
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

    private readonly BrowserEventMap _map = new(options.Refs, options.Domains, options.Clock, options.Values, options.ValueDenyApps, hashKeyed: options.AiHashKey != null) { AiTitles = options.AiTitles };
    /// <summary>AI-chat adapter health per site, as the extensions last reported it ("ok", "unrecognised", "partial").</summary>
    private readonly ConcurrentDictionary<string, string> _ai = new();
    private readonly ConcurrentDictionary<Connection, byte> _connections = new();
    private volatile BrowserPolicy _policy = BrowserPolicy.Off;
    private long _events, _browserDropped, _hostDropped, _channelFull, _refusedHosts;

    private sealed class Connection(Stream stream, BrowserClient client, DateTimeOffset started)
    {
        public Stream Stream { get; } = stream;
        public BrowserClient Client { get; } = client;
        public DateTimeOffset Started { get; } = started;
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
            HashKey = options.AiHashKey,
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

    private readonly SemaphoreSlim _broadcast = new(1, 1);

    /// <summary>Sends the policy when it changed. Serialized: the poll and the value window's Changed event must not both
    /// send the same change (hosts would get duplicates, and an older policy after a newer one).</summary>
    private async Task BroadcastIfChanged(CancellationToken ct)
    {
        await _broadcast.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var p = CurrentPolicy();
            if (p.SameAs(_policy)) return;
            _policy = p;
            foreach (var c in _connections.Keys) await Send(c, p.ToJson(), ct).ConfigureAwait(false);
        }
        finally { _broadcast.Release(); }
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
            if (hello != null && Framing.TypeOf(hello) == "probe")
            {
                // `truestep-record browser status`: "a recorder listens" is all it learns
                await Framing.WriteAsync(s, new JsonObject { ["type"] = "probe", ["recorder"] = true }, ct).ConfigureAwait(false);
                return;
            }
            if (hello == null || Framing.TypeOf(hello) != "hello") return;
            if ((options.VerifyClient != null && !options.VerifyClient(s)) || !ExtensionAllowed(hello))
            {
                Interlocked.Increment(ref _refusedHosts);
                return;
            }
            c = new Connection(s, ClientOf(hello), options.Clock());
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
                                if (raw.App is { } pa && raw.Subject.Url is { } pu && Uri.TryCreate(pu, UriKind.Absolute, out var pageUri))
                                    _lastHost[pa.Pid] = pageUri.Host.ToLowerInvariant(); // the page the user last acted in
                                if (!output.TryWrite(raw)) Interlocked.Increment(ref _channelFull);
                            }
                        break;
                    case "status":
                        Interlocked.Exchange(ref _browserDropped, Long(m["dropped"]));
                        Interlocked.Exchange(ref _hostDropped, Long(m["hostDropped"]));
                        if (HostRelay.AiHealth(m["ai"]) is { } ai)
                        {
                            foreach (var (site, state) in ai) _ai[site] = state!.GetValue<string>();
                            UpdateHealth();
                        }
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
            if (c != null)
            {
                lock (_connectionHistoryLock)
                {
                    var now = options.Clock();
                    PruneDisconnected(now);
                    var client = c.Client;
                    var key = (client.Pid, client.Pid == 0 ? client.Exe : "");
                    if (!_dropped.TryGetValue(key, out var history)) _dropped[key] = history = [];
                    history.Add((client, c.Started, now));
                    NoteDisconnectExpiry(now);
                    _connections.TryRemove(c, out _);
                }
            }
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

    /// <summary>A browser host of this browser process is connected (its page reports can still arrive).</summary>
    public bool HasConnection(int pid) => pid > 0 && _connections.Keys.Any(c => c.Client.Pid == pid);

    private readonly Lock _connectionHistoryLock = new();
    private readonly Dictionary<(int Pid, string Exe), List<(BrowserClient Client, DateTimeOffset Start, DateTimeOffset End)>> _dropped = [];

    private DateTimeOffset? _nextDisconnectExpiry;

    private void NoteDisconnectExpiry(DateTimeOffset end)
    {
        var expires = end + PrivacyOptions.TableGrace;
        if (_nextDisconnectExpiry == null || expires < _nextDisconnectExpiry) _nextDisconnectExpiry = expires;
    }

    // Caller holds the connection history lock.
    private void PruneDisconnected(DateTimeOffset now)
    {
        if (_nextDisconnectExpiry == null || now <= _nextDisconnectExpiry) return;
        _nextDisconnectExpiry = null;
        foreach (var (key, history) in _dropped)
        {
            history.RemoveAll(c => now - c.End > PrivacyOptions.TableGrace);
            if (history.Count == 0) _dropped.Remove(key);
            else foreach (var connection in history) NoteDisconnectExpiry(connection.End);
        }
    }

    /// <summary>The title store of a known browser process, including recently disconnected clients.</summary>
    public string? TitleClientExe(int pid)
    {
        if (pid <= 0) return null;
        lock (_connectionHistoryLock)
        {
            PruneDisconnected(options.Clock());
            var current = _connections.Keys.Where(c => c.Client.Pid == pid).MaxBy(c => c.Started);
            if (current != null) return current.Client.Exe;
            return _dropped.TryGetValue((pid, ""), out var history) ? history[^1].Client.Exe : null;
        }
    }

    /// <summary>Whether the browser was connected at the given time (now by default), including the grace period
    /// following each disconnect.</summary>
    public bool ConnectedWithin(int pid, string exe, TimeSpan grace, DateTimeOffset? time = null)
    {
        var name = Path.GetFileName(exe.Replace('\\', '/'));
        lock (_connectionHistoryLock)
        {
            var now = options.Clock();
            PruneDisconnected(now);
            var at = time ?? now;
            if (_connections.Keys.Any(c => Matches(c.Client, pid, name) && c.Started <= at)) return true;
            bool Covered(List<(BrowserClient Client, DateTimeOffset Start, DateTimeOffset End)> history) =>
                history.Exists(c => Matches(c.Client, pid, name) && c.Start <= at && at - c.End <= grace);
            return pid == 0
                ? _dropped.Values.Any(Covered)
                : (_dropped.TryGetValue((pid, ""), out var byPid) && Covered(byPid))
                    || (_dropped.TryGetValue((0, TitleStoreExe(name).ToLowerInvariant()), out var byExe) && Covered(byExe));
        }
    }

    /// <summary>Matches the process first, then the reported executable when either pid is unknown.</summary>
    public bool HasConnection(int pid, string exe)
    {
        var name = Path.GetFileName(exe.Replace('\\', '/'));
        return _connections.Keys.Any(c => Matches(c.Client, pid, name));
    }

    private static bool Matches(BrowserClient client, int pid, string exe) =>
        pid > 0 && client.Pid == pid
        || (pid == 0 || client.Pid == 0) && string.Equals(client.Exe, TitleStoreExe(exe), StringComparison.OrdinalIgnoreCase);

    internal static string TitleStoreExe(string exe) =>
        exe.ToLowerInvariant() is "brave.exe" or "vivaldi.exe" or "opera.exe" or "chromium.exe" or "arc.exe" ? "chrome.exe" : exe;

    private readonly ConcurrentDictionary<int, string> _lastHost = new();

    /// <summary>True when the page last reported by browser <paramref name="pid"/> is on a site whose AI-chat adapter
    /// works ("ok"): only then a hook copy waits for the page's copy (which names the answer's turn).</summary>
    public bool HasActiveAiPage(int pid) =>
        HasConnection(pid) && _lastHost.TryGetValue(pid, out var host) && _ai.TryGetValue(host, out var state) && state == "ok";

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
              + $"{_map.Rejected} rejected, {Interlocked.Read(ref _refusedHosts)} hosts refused, dropped: {Interlocked.Read(ref _browserDropped)} in the browser, {Interlocked.Read(ref _hostDropped)} in the host, "
              + $"{Interlocked.Read(ref _channelFull)} channel full"
              + AiDetail();
    }

    /// <summary>"; ai adapter: chatgpt.com unrecognised" for the sites whose page the extension's adapter could not
    /// understand (it then records no AI facts there; the ordinary page events continue).</summary>
    private string AiDetail()
    {
        var bad = _ai.Where(kv => kv.Value != "ok").OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} {kv.Value}").ToList();
        return bad.Count == 0 ? "" : "; ai adapter: " + string.Join(", ", bad);
    }

    private static long Long(JsonNode? n)
 => n is JsonValue v && v.TryGetValue<long>(out var l) && l >= 0 ? l : 0;
}
