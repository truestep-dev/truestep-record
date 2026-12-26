namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>Options shared by the desktop sources (WinEvent, UIA, MSAA, input, clipboard, session, ping, files).</summary>
public sealed class DesktopOptions
{
    /// <summary>Read field values (ValuePattern / accValue / values carried by UIA events). Off by default; even when on,
    /// never for password fields, <see cref="ValueDenyApps"/>, combo boxes or controls whose dropdown is open.</summary>
    public bool ReadValues { get; init; }

    /// <summary>True while the user's time-boxed value permission is on (<see cref="Recording.ValuePermission"/>):
    /// values are read as with <see cref="ReadValues"/>, under the same never-read rules.</summary>
    public Func<bool>? TemporaryValues { get; init; }

    /// <summary>Applications whose values are never read (reading Outlook's recipient box accepted an auto-complete
    /// suggestion in screenpipe #3121).</summary>
    public HashSet<string> ValueDenyApps { get; init; } = new(StringComparer.OrdinalIgnoreCase) { "OUTLOOK.EXE" };

    /// <summary>Applications whose events are recorded (the privacy filter decides; sources use it to avoid touching
    /// other applications with UI Automation at all). Null = every application.</summary>
    public Func<string, bool>? IsAppAllowed { get; init; }

    /// <summary>Per-call UI Automation timeout; on timeout the worker thread is replaced and the event is partial.</summary>
    public TimeSpan UiaTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Timeout for identifying the clicked element (shorter: the click must reach the pipeline before its effects).</summary>
    public TimeSpan ClickUiaTimeout { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Frameworks (UIA FrameworkId / AppTech) whose top-level windows get UIA event subscriptions.</summary>
    public HashSet<string> UiaEventTechs { get; init; } = new(StringComparer.OrdinalIgnoreCase) { "Wpf", "Uwp", "Chromium" };

    /// <summary>Applications (exe file names) whose windows also get StructureChanged subscriptions (noisy; opt-in).</summary>
    public HashSet<string> UiaStructureApps { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>UIA events per process per second (burst = 2x); beyond this they are dropped and counted.</summary>
    public int UiaEventRate { get; init; } = 50;

    /// <summary>Record WinEvent name changes of Chromium windows (very noisy: more than half of all raw events in a
    /// measured Notepad / Excel / Edge session). Off by default.</summary>
    public bool ChromiumNameChanges { get; init; }

    /// <summary>Record value and name changes of application chrome (Office Ribbon / command bars, status bars). Off by
    /// default: they follow the selection, the caret and the document, not the user's input there.</summary>
    public bool KeepChromeChanges { get; init; }

    /// <summary>Compute element paths (parent navigation, element-scope cache requests only, once per element).</summary>
    public bool ElementPaths { get; init; } = true;

    /// <summary>Responsiveness ping of the foreground window (0 = off).</summary>
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan PingTimeout { get; init; } = TimeSpan.FromMilliseconds(200);
    /// <summary>A ping at least this slow marks the application slow: UIA queries to it are skipped for <see cref="SlowBackoff"/>.</summary>
    public TimeSpan SlowThreshold { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan SlowBackoff { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Read clipboard text to record its length and keyed hash (formats are always recorded). Off by default:
    /// reading text makes render-on-demand owners render it. Even when on, never for Office owners, opted-out content
    /// (CanIncludeInClipboardHistory / CanUploadToCloudClipboard = 0) or text over 1 MB.</summary>
    public bool ClipboardText { get; init; }

    /// <summary>Whether the recording is paused (sources skip their reads: UIA enrichment, values, clipboard).</summary>
    public Func<bool>? IsPaused { get; init; }

    /// <summary>Folders watched for file events (the privacy filter's allowed folders).</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];

    /// <summary>Keyed hash for clipboard text (the privacy filter's HMAC). Null = no hash.</summary>
    public Func<string, string?>? Hash { get; init; }

    /// <summary>The AI-chat hash key (<c>AiHash.DeriveKey</c> of the installation key; the browser extension gets the
    /// same key): prompt and conversation hashes of desktop AI apps. Null = no hashes.</summary>
    public byte[]? AiHashKey { get; init; }

    /// <summary>Observe screen captures and the clipboard of capture / OCR tools and of the clipboard history
    /// (docs/lineage.md): the tool, the region, the windows under it, the bitmap's clipboard number — never pixels.
    /// On by default; these tools need not be in the allow list (their clipboard is recorded as formats and number only).</summary>
    public bool ObserveCaptures { get; init; } = true;

    /// <summary>Count <c>uniqueness</c> of clicked elements (docs/event-schema.md#replay-facts): a few UIA FindAll
    /// queries under the clicked element's window (or page) per click, on the click worker, bounded by
    /// <see cref="UniquenessTimeout"/>. On by default.</summary>
    public bool CountUniqueness { get; init; } = true;
    public TimeSpan UniquenessTimeout { get; init; } = TimeSpan.FromMilliseconds(150);
    /// <summary>Elements the bounded uniqueness walk reads at most (a third of it in applications with heavy providers).</summary>
    public int UniquenessMaxNodes { get; init; } = 120;
    /// <summary>After a counting timeout, the application is not counted again for this long.</summary>
    public TimeSpan UniquenessBackoff { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Poll the cursor shape for <c>busy_start</c> / <c>busy_end</c> (wait / app-starting cursor over the
    /// foreground application for at least 300 ms). 0 = off.</summary>
    public TimeSpan BusyPoll { get; init; } = TimeSpan.FromMilliseconds(100);

    public Action<string> Log { get; init; } = static _ => { };
}
