using System.Text.Json.Nodes;

namespace Truestep.Record.Browser;

/// <summary>Who started the host: the browser's main process (found by walking the host's parent processes) and the
/// calling extension (the origin the browser passes as the first argument).</summary>
public sealed record HostIdentity(string? BrowserExe, int? BrowserPid, string? ExtensionId);

/// <summary>
/// The native host's work (docs/browser.md): relays event batches from the extension (stdio) to the recorder (pipe)
/// and the recorder's policy back. While no recorder listens, event batches are dropped and counted, the extension is
/// told that there is no recorder (an empty policy: it observes nothing), and the host retries the pipe.
/// Only known message types are relayed, and every relayed message is rebuilt from known fields: the host never
/// passes through anything else, and nothing it sends asks the extension to act.
/// </summary>
public sealed class HostRelay(Stream fromBrowser, Stream toBrowser, Func<CancellationToken, Task<Stream?>> connectRecorder, HostIdentity identity, Action<string>? log = null)
{
    /// <summary>Most events relayed from one batch.</summary>
    public const int MaxEventsPerBatch = 100;

    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Largest message sent to the recorder (a batch above it is split).</summary>
    public int MaxOutgoingBytes { get; init; } = Framing.MaxMessageBytes;
    /// <summary>How long to wait for the extension's hello (browser name) before connecting without it.</summary>
    public TimeSpan HelloWait { get; init; } = TimeSpan.FromSeconds(2);
    public string Version { get; init; } = "1";

    private readonly SemaphoreSlim _browserWrite = new(1, 1), _recorderWrite = new(1, 1);
    private readonly TaskCompletionSource _hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Stream? _recorder;
    private string? _extensionVersion, _browserFromExtension;
    private long _dropped, _relayed;

    /// <summary>Events dropped because no recorder was listening.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);
    public long Relayed => Interlocked.Read(ref _relayed);
    public bool RecorderConnected => _recorder != null;

    /// <summary>Runs until the browser closes stdin (the extension disconnected) or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await ToBrowser(BrowserPolicy.Off.ToJson(), cts.Token).ConfigureAwait(false);
        await ToBrowser(Status(), cts.Token).ConfigureAwait(false);
        var recorderLoop = Task.Run(() => RecorderLoopAsync(cts.Token), CancellationToken.None);
        try
        {
            await BrowserLoopAsync(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            try { await recorderLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            if (_recorder is { } r) await r.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task BrowserLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            JsonObject? m;
            try { m = await Framing.ReadAsync(fromBrowser, ct).ConfigureAwait(false); }
            catch (InvalidDataException ex) { log?.Invoke($"browser: {ex.Message}"); return; }
            catch (IOException) { return; }
            if (m == null) return; // the browser closed the port
            switch (Framing.TypeOf(m))
            {
                case "hello":
                    _extensionVersion = Str(m["version"], 32);
                    _browserFromExtension = Str(m["browser"], 32) is "msedge.exe" or "chrome.exe" ? Str(m["browser"], 32) : null;
                    _hello.TrySetResult();
                    break;
                case "events" when m["events"] is JsonArray events:
                    await RelayEvents(events, ct).ConfigureAwait(false);
                    break;
                case "status":
                    if (_recorder != null)
                        await ToRecorder(new JsonObject { ["type"] = "status", ["dropped"] = Num(m["dropped"]), ["hostDropped"] = Dropped, ["ai"] = AiHealth(m["ai"]) }, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task RelayEvents(JsonArray events, CancellationToken ct)
    {
        var batch = events.Take(MaxEventsPerBatch).OfType<JsonObject>().ToList();
        long dropped = events.Count - batch.Count;
        if (_recorder == null)
        {
            await CountDropped(events.Count, ct).ConfigureAwait(false);
            return;
        }
        var (sent, tooLarge, failed) = await SendSplit(batch, ct).ConfigureAwait(false);
        Interlocked.Add(ref _relayed, sent);
        await CountDropped(dropped + tooLarge + failed, ct).ConfigureAwait(false);
    }

    /// <summary>Sends a batch; one that would exceed the frame limit is split in halves, and a single event that alone
    /// exceeds it is dropped (counted). Never throws for size.</summary>
    private async Task<(int sent, int tooLarge, int failed)> SendSplit(IReadOnlyList<JsonObject> items, CancellationToken ct)
    {
        if (items.Count == 0) return (0, 0, 0);
        var m = new JsonObject { ["type"] = "events", ["events"] = new JsonArray(items.Select(i => (JsonNode?)i.DeepClone()).ToArray()) };
        if (Framing.Encode(m).Length > MaxOutgoingBytes)
        {
            if (items.Count == 1) return (0, 1, 0);
            int half = items.Count / 2;
            var a = await SendSplit(items.Take(half).ToList(), ct).ConfigureAwait(false);
            var b = await SendSplit(items.Skip(half).ToList(), ct).ConfigureAwait(false);
            return (a.sent + b.sent, a.tooLarge + b.tooLarge, a.failed + b.failed);
        }
        return await ToRecorder(m, ct).ConfigureAwait(false) ? (items.Count, 0, 0) : (0, 0, items.Count);
    }

    private async Task CountDropped(long n, CancellationToken ct)
    {
        if (n <= 0) return;
        long before = Interlocked.Read(ref _dropped);
        Interlocked.Add(ref _dropped, n);
        if (before == 0 || before / 100 != Dropped / 100) await ToBrowser(Status(), ct).ConfigureAwait(false);
    }

    private async Task RecorderLoopAsync(CancellationToken ct)
    {
        await Task.WhenAny(_hello.Task, Task.Delay(HelloWait, ct)).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            Stream? s = null;
            try { s = await connectRecorder(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException) { log?.Invoke($"recorder: {ex.Message}"); }
            if (s == null)
            {
                await Task.Delay(RetryInterval, ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                await Framing.WriteAsync(s, Hello(), ct).ConfigureAwait(false);
                _recorder = s;
                await ToBrowser(Status(), ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested)
                {
                    var m = await Framing.ReadAsync(s, ct).ConfigureAwait(false);
                    if (m == null) break;
                    if (BrowserPolicy.FromJson(m) is { } policy) await ToBrowser(policy.ToJson(), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
            {
                log?.Invoke($"recorder: {ex.Message}");
            }
            _recorder = null;
            await s.DisposeAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) break;
            await ToBrowser(BrowserPolicy.Off.ToJson(), ct).ConfigureAwait(false);
            await ToBrowser(Status(), ct).ConfigureAwait(false);
            await Task.Delay(RetryInterval, ct).ConfigureAwait(false);
        }
    }

    private JsonObject Hello() => new()
    {
        ["type"] = "hello",
        ["browser"] = identity.BrowserExe ?? _browserFromExtension,
        ["pid"] = identity.BrowserPid,
        ["extensionId"] = identity.ExtensionId,
        ["extensionVersion"] = _extensionVersion,
        ["hostVersion"] = Version,
    };

    private JsonObject Status() => new()
    {
        ["type"] = "status",
        ["host"] = Version,
        ["recorder"] = _recorder != null,
        ["dropped"] = Dropped,
    };

    private async Task ToBrowser(JsonObject m, CancellationToken ct)
    {
        await _browserWrite.WaitAsync(ct).ConfigureAwait(false);
        try { await Framing.WriteAsync(toBrowser, m, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { } // the browser went away; the read loop ends
        finally { _browserWrite.Release(); }
    }

    /// <summary>False when the recorder could not be written to (it went away; the recorder loop notices).</summary>
    private async Task<bool> ToRecorder(JsonObject m, CancellationToken ct)
    {
        var s = _recorder;
        if (s == null) return false;
        await _recorderWrite.WaitAsync(ct).ConfigureAwait(false);
        try { await Framing.WriteAsync(s, m, ct).ConfigureAwait(false); return true; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException) { return false; }
        finally { _recorderWrite.Release(); }
    }

    /// <summary>States an AI-chat site adapter reports (docs/browser.md#ai-chats).</summary>
    public static readonly IReadOnlySet<string> AiStates = new HashSet<string> { "ok", "unrecognised", "partial" };

    /// <summary>The extension's AI adapter health, rebuilt: at most 8 sites (host names), each a known state.</summary>
    public static JsonObject? AiHealth(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var r = new JsonObject();
        foreach (var (site, state) in o.Take(8))
            if (DomainList.Normalize(site) is { } host && !host.StartsWith('*') && Str(state, 16) is { } st && AiStates.Contains(st))
                r[host] = st;
        return r.Count == 0 ? null : r;
    }

    private static string? Str(JsonNode? n, int max) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? (s.Length > max ? s[..max] : s) : null;

    private static long Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
}
