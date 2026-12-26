using Truestep.Record.Browser;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Browser;
using Truestep.Record.Collector.Sources.Desktop;
using Truestep.Record.Collector.Sources.Excel;
using Truestep.Record.Store;

namespace Truestep.Record.Collector.Recording;

/// <summary>What one recording records (the options of <c>truestep-record record</c>; the tray app fills it from its settings).</summary>
public sealed record RecorderConfig
{
    /// <summary>Executables whose events are recorded (<c>--allow</c>; "*" = all). Empty = only recorder/session/health events.</summary>
    public IReadOnlyList<string> AllowedApps { get; init; } = [];
    /// <summary>Executables whose values may be kept as text (<c>--allow-values</c>).</summary>
    public IReadOnlyList<string> ValueApps { get; init; } = [];
    /// <summary>Folders for file events (<c>--folder</c>); made absolute.</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];
    public bool ReadValues { get; init; }
    /// <summary>Applications whose values are never read, in addition to OUTLOOK.EXE (<c>--value-deny</c>).</summary>
    public IReadOnlyList<string> ValueDenyApps { get; init; } = [];
    public IReadOnlyList<string> UiaStructureApps { get; init; } = [];
    /// <summary>Hash clipboard text (<c>--clipboard-text</c>). Off by default: formats only.</summary>
    public bool ClipboardText { get; init; }
    public bool ElementPaths { get; init; } = true;
    /// <summary>Keep value/name changes of application chrome (status bars, ribbons) that are filtered as noise (<c>--keep-chrome-changes</c>).</summary>
    public bool KeepChromeChanges { get; init; }
    public RetentionPolicy Retention { get; init; } = RetentionPolicy.Default;
    /// <summary>Web sites the browser probe records (<c>--allow-domain</c>; docs/browser.md). Empty = none.</summary>
    public IReadOnlyList<string> AllowedDomains { get; init; } = [];
    /// <summary>Observe JS dialogs in allowed pages through the extension's main-world wrapper (<c>--browser-dialogs</c>).</summary>
    public bool BrowserDialogs { get; init; }
    /// <summary>Observe screen captures, capture / OCR tools and the clipboard history for lineage (docs/lineage.md).
    /// On by default; <c>--no-capture-lineage</c> turns it off.</summary>
    public bool CaptureLineage { get; init; } = true;
    /// <summary>The time-boxed value permission (the tray's "record input values for n minutes"). Null = the data
    /// directory's own (<see cref="RecordingStore.Values"/>, <c>values.json</c>, which <c>truestep-record values</c> reaches):
    /// the desktop, Excel and browser sources and the privacy filter all use it.</summary>
    public IValuePermission? ValuePermission { get; init; }
    /// <summary>Open the value permission for this many minutes when recording starts (<c>--values-for</c>; 0 = off,
    /// the default). A window left from before is always ended first.</summary>
    public int ValuesForMinutes { get; init; }
    /// <summary>Clear the pause flag when the recording starts (the CLI does; the tray app keeps a pause across restarts).</summary>
    public bool ResumeOnStart { get; init; } = true;
}

/// <summary>
/// One running recording: the sources, the pipeline and the store sink, composed the same way for <c>truestep-record record</c>
/// and the tray app. Holds the <see cref="RecorderLock"/> of the data directory until disposed. Windows only.
/// </summary>
public sealed class Recorder : IDisposable
{
    private readonly RecorderLock _lock;
    private readonly StoreEventSink _sink;
    private readonly RecordingPipeline _pipeline;

    public string Id { get; }
    public RecordingStore Store { get; }
    public IReadOnlyList<ISource> Sources { get; }
    /// <summary>The AI chat tab titles the browser extension reported to this recording (in memory only): an on-demand
    /// capture in the same process replaces them like the recorder does.</summary>
    public Sources.Lineage.AiTabTitles? AiTitles { get; private set; }

    /// <summary>Events committed to the store by this recording.</summary>
    public long Written => _sink.Written;

    private Recorder(RecorderLock @lock, Func<StoreWriter> openWriter, Func<StoreEventSink, PipelineOptions> options, string id, RecordingStore store, IReadOnlyList<ISource> sources)
    {
        _lock = @lock;
        _sink = new StoreEventSink(openWriter());
        _pipeline = new RecordingPipeline(sources, options(_sink), _sink);
        Id = id;
        Store = store;
        Sources = sources;
    }

    /// <summary>Composes a recording and opens the store for it (nothing runs until <see cref="RunAsync"/>). Returns
    /// null when another recorder (<c>truestep-record record</c> or the tray app) holds the data directory.</summary>
    public static Recorder? TryOpen(RecordingStore store, RecorderConfig config, Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("recording runs on Windows only");
        var @lock = RecorderLock.TryAcquire(store.Root);
        if (@lock == null) return null;
        try
        {
            IValuePermission permission = config.ValuePermission ?? store.Values;
            var denyValues = new HashSet<string>(["OUTLOOK.EXE", .. config.ValueDenyApps], StringComparer.OrdinalIgnoreCase);
            BrowserSource? browserRef = null;
            var aiTitles = new Sources.Lineage.AiTabTitles(clientExe: pid => browserRef?.TitleClientExe(pid)); // in memory only
            var privacy = new PrivacyOptions
            {
                ValueDenyApps = denyValues,
                AllowedApps = new(config.AllowedApps, StringComparer.OrdinalIgnoreCase),
                ValueApps = new(config.ValueApps, StringComparer.OrdinalIgnoreCase),
                AllowedFolders = config.Folders.Select(Path.GetFullPath).ToList(),
                HashKey = store.GetOrCreateHashKey(),
                AllowedDomains = new DomainList(config.AllowedDomains),
                ValuePermission = permission,
                AiTabTitles = aiTitles,
                // set once the browser source exists (below): titles the extension has not reported are the browser's name
                BrowserConnected = (exe, pid, grace, time) => browserRef?.ConnectedWithin(pid, exe, grace, time) == true,
            };
            var id = RecordingStore.NewRecordingId(DateTimeOffset.Now);
            var privacyFilter = new PrivacyFilter(privacy); // the keyed HMAC for clipboard text
            var desktop = new DesktopContext(new DesktopOptions
            {
                ReadValues = config.ReadValues,
                TemporaryValues = () => permission.IsActive(DateTimeOffset.Now),
                ValueDenyApps = denyValues,
                IsAppAllowed = privacy.AllowsApp,
                UiaStructureApps = new(config.UiaStructureApps, StringComparer.OrdinalIgnoreCase),
                ClipboardText = config.ClipboardText,
                ElementPaths = config.ElementPaths,
                KeepChromeChanges = config.KeepChromeChanges,
                Folders = privacy.AllowedFolders,
                Hash = privacyFilter.Hash,
                AiHashKey = privacy.HashKey is { } aiKey ? AiHash.DeriveKey(aiKey) : null,
                ObserveCaptures = config.CaptureLineage,
                IsPaused = store.IsPaused,
                Log = log,
            });
            var sources = new List<ISource>
            {
                new ExcelSource(ExcelSourceOptions.ForPrivacy(privacy.AllowsApp, config.ReadValues, denyValues, log, () => desktop.IsPaused, () => permission.IsActive(DateTimeOffset.Now))),
            };
            sources.AddRange(DesktopSources.Create(desktop));
            // the host and the extension ids `truestep-record browser install` registered: the manifest the browsers' registry
            // keys point at (what the browser actually starts), else the one in this data directory
            InstalledHost? Installed() => HostInstall.FindInstalled(OperatingSystem.IsWindows() ? new CurrentUserHostRegistry() : null, store.Root);
            var browser = new BrowserSource(new BrowserSourceOptions
            {
                Domains = privacy.AllowedDomains,
                Values = permission,
                ValueDenyApps = denyValues,
                Dialogs = config.BrowserDialogs,
                AiHashKey = privacy.HashKey is { } installKey ? AiHash.DeriveKey(installKey) : null,
                AiTitles = aiTitles,
                IsPaused = store.IsPaused,
                Refs = desktop.Refs,
                Listener = new PipeBrowserListener(BrowserPipe.NameForCurrentUser()),
                // Windows: the pipe client must be a host executable the installed manifests name
                VerifyClient = s => !OperatingSystem.IsWindows() || (s is System.IO.Pipes.NamedPipeServerStream pipe
                    && PipeClient.ImageOf(pipe) is { } image && Installed()?.HostPaths.Any(p => HostInstall.IsSameFile(image, p)) == true),
                Installed = Installed,
                Log = log,
            });
            sources.Add(browser);
            browserRef = browser;

            store.Log ??= log;
            // the lists captures for context packs follow (docs/context.md): the same as this recording's
            try { new RecorderPolicy(config.AllowedApps, [.. denyValues]).Save(store.Root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"recorder policy not saved: {ex.Message}"); }
            if (config.ResumeOnStart) store.SetPaused(false);
            if (permission is ValuePermission owned)
            {
                owned.Stop(); // a value permission never survives a restart
                if (config.ValuesForMinutes > 0) owned.Start(config.ValuesForMinutes, DateTimeOffset.Now);
            }
            if (store.Keys is InsecureTestKeyProvider)
                log($"WARNING: the data key is NOT protected ({store.Keys.Kind}, {store.Keys.KeyFile}); for tests only");
            PipelineOptions Options(StoreEventSink sink) => new()
            {
                RecordingId = id,
                Privacy = privacy,
                IsPaused = store.IsPaused,
                PausedSince = store.PausedSince,
                Values = permission,
                Elements = desktop.Refs,
                SaveElements = sink.SaveElements,
                // a hook click in a browser with a connected host waits for the page's report of the same click
                WaitForPage = e => e.App is { Pid: > 0 } a && browser.HasConnection(a.Pid),
                // a hook copy waits for the page's copy only on an AI chat page with a working adapter
                WaitForPageCopy = e => e.App is { Pid: > 0 } a && browser.HasActiveAiPage(a.Pid),
                // a desktop event in a browser window waits (up to 3 s) for the page's title: an AI chat's title is
                // recognised before the event is written (docs/lineage.md#ai-chat-titles)
                WaitForTitle = e => e.App is { Title: { } title } a && Truestep.Record.Collector.Sources.Desktop.ValuePolicy.IsBrowser(a.Exe)
                    && browser.ConnectedWithin(a.Pid, a.Exe, PrivacyOptions.EventGrace, e.Time)
                    && aiTitles.AwaitsTitle(a.Exe, e.Subject.Kind is "Window" or "Dialog" ? e.Subject.Ref : e.Subject.TopLevelRef, title, TimeSpan.FromSeconds(3), a.Pid),
                // replay facts: where the recording is made, and each application's version (docs/event-schema.md#replay-facts)
                Environment = OperatingSystem.IsWindows() ? Truestep.Record.Collector.Sources.Desktop.Os.ReplayOs.Environment : null,
                AppVersion = OperatingSystem.IsWindows() ? Truestep.Record.Collector.Sources.Desktop.Os.ReplayOs.AppVersion : null,
                Log = log,
                Monotonic = System.Diagnostics.Stopwatch.StartNew() is var sw ? () => sw.Elapsed : null,
            };
            var recorder = new Recorder(@lock, () => store.OpenWriter(id, new StoreWriterOptions { Retention = config.Retention with { AllowValuesApps = string.Join(",", config.ValueApps) }, Log = log }), Options, id, store, sources);
            recorder.AiTitles = aiTitles;
            @lock = null; // owned by the recorder
            return recorder;
        }
        finally
        {
            @lock?.Dispose();
        }
    }

    /// <summary>Records until <paramref name="ct"/> is cancelled, then writes the final events.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try { await _pipeline.RunAsync(ct).ConfigureAwait(false); }
        finally { RecorderPolicy.Delete(Store.Root); } // stale once this recorder stops
    }

    /// <inheritdoc cref="RecordingPipeline.Mark"/>
    public void Mark(string label) => _pipeline.Mark(label);

    /// <summary>Name of the store's entry in <see cref="Health"/>.</summary>
    public const string StoreHealthName = "Store";

    /// <summary>Health of every source, then of the store (the tray app shows an error state when a source is
    /// unavailable or stopped, or the store cannot be written).</summary>
    public IReadOnlyList<(string Source, HealthState State, string? Detail)> Health() =>
        [.. Sources.Select(s => (s.Name, s.Health.State, s.Health.Detail)), (StoreHealthName, _sink.Health.State, _sink.Health.Detail)];

    public void Dispose()
    {
        _sink.Dispose();
        _lock.Dispose();
    }
}
