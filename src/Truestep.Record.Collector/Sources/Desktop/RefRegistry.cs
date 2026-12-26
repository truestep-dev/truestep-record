using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>
/// Recording-local refs shared by every desktop source, so that a click (input hook), the invoke it caused (UIA event)
/// and a focus change (WinEvent) about the same element carry the same <c>subject.ref</c> (which is what the encoder's
/// <c>sameElement</c> confidence compares):
/// <list type="bullet">
/// <item>top-level windows → <c>w1</c>, <c>w2</c> …; dialogs → <c>d1</c>, <c>d2</c> … (a window that turns out to be a
/// dialog gets a <c>d</c> ref from then on);</item>
/// <item>elements → <c>e1</c>, <c>e2</c> … by process + UIA RuntimeId (else by the descriptive fields);</item>
/// <item>descriptors (name, control type, path, top level) for elements.json.</item>
/// </list>
/// Thread-safe: hook threads, the UIA worker and UIA callback threads all use it.
/// </summary>
public sealed class RefRegistry : IElementCatalog
{
    private readonly Lock _lock = new();
    private readonly Dictionary<long, string> _windows = [];
    private readonly HashSet<string> _openDialogs = [];
    private readonly Dictionary<string, string> _elements = [];
    private LruCache<string, ElementDescription>? _descriptions;
    private readonly Dictionary<string, long> _elementTop = [];
    private readonly Dictionary<string, string> _renderedPaths = [];
    private readonly List<(DateTimeOffset t, FocusFact f)> _focus = [];
    private int _w, _d, _e, _a;
    private readonly Dictionary<string, string> _aiTurns = [];
    public const int FocusHistory = 64;

    /// <summary>Upper bound on remembered elements (a very long recording starts new refs after this; old refs stay valid in the file).</summary>
    public int MaxElements { get; init; } = 100_000;

    /// <summary>Upper bound on remembered element descriptors (least recently used evicted first). The element table
    /// saves an entry within a flush interval of its event, so evicting an old descriptor never loses a written ref.</summary>
    public int MaxDescriptions { get; init; } = 50_000;

    /// <summary>Descriptors currently remembered (at most <see cref="MaxDescriptions"/>).</summary>
    public int DescriptionCount { get { lock (_lock) return Descriptions.Count; } }

    private LruCache<string, ElementDescription> Descriptions => _descriptions ??= new(MaxDescriptions);

    /// <summary>The <c>a…</c> ref of one AI-chat turn, by an identity the source chooses (e.g. the browser probe:
    /// conversation hash + turn index). Created on first use; the same identity gives the same ref for the recording.</summary>
    public string AiTurn(string identity)
    {
        lock (_lock)
        {
            if (_aiTurns.TryGetValue(identity, out var r)) return r;
            if (_aiTurns.Count > 10_000) _aiTurns.Clear();
            return _aiTurns[identity] = $"a{++_a}";
        }
    }

    /// <summary>The ref of a top-level window or dialog (created on first use).</summary>
    public string TopLevel(long hwnd, bool dialog = false)
    {
        lock (_lock)
        {
            if (_windows.TryGetValue(hwnd, out var r) && (!dialog || r[0] == 'd')) return r;
            r = dialog ? $"d{++_d}" : $"w{++_w}";
            _windows[hwnd] = r;
            return r;
        }
    }

    /// <summary>The ref of a top-level window whose class is known: a <c>#32770</c> window is a dialog from its first
    /// event on (foreground, focus inside it, show), so all of them use the same <c>d</c> ref.</summary>
    public string TopLevel(long hwnd, string? className) => TopLevel(hwnd, WinEventMap.IsDialogClass(className) || IsDialog(hwnd));

    /// <summary>The ref already assigned to <paramref name="hwnd"/>, or null.</summary>
    public string? PeekTopLevel(long hwnd) { lock (_lock) return _windows.GetValueOrDefault(hwnd); }

    public bool IsDialog(long hwnd) { lock (_lock) return _windows.TryGetValue(hwnd, out var r) && r[0] == 'd'; }

    /// <summary>Forgets a destroyed window (window handles are reused), and which elements lived in it. Its ref stays
    /// known to <see cref="RecentTopLevel"/> for a while (an input in it may be attributed after it closed).</summary>
    public void Forget(long hwnd)
    {
        lock (_lock)
        {
            if (_windows.Remove(hwnd, out var r))
            {
                _forgotten.Enqueue((hwnd, r));
                while (_forgotten.Count > RecentlyForgotten) _forgotten.Dequeue();
            }
            foreach (var k in _elementTop.Where(kv => kv.Value == hwnd).Select(kv => kv.Key).ToList()) _elementTop.Remove(k);
        }
    }

    private readonly Queue<(long hwnd, string r)> _forgotten = new();
    private const int RecentlyForgotten = 32;

    /// <summary>The ref of a top-level window or dialog that is known or was forgotten (destroyed) recently, else null:
    /// a click in a message box can be attributed after the box closed (its window is destroyed by then).</summary>
    public string? RecentTopLevel(long hwnd)
    {
        lock (_lock)
        {
            if (_windows.TryGetValue(hwnd, out var r)) return r;
            foreach (var (h, fr) in _forgotten.Reverse()) if (h == hwnd) return fr;
            return null;
        }
    }

    private readonly Dictionary<(int pid, long hwnd), string> _hwndRuntimeIds = [];

    /// <summary>The UIA RuntimeId last seen for the element that is a window of its own (a Win32 control), or null: an
    /// input attributed from window facts alone (the control is gone) then gets the element's ref.</summary>
    public string? RuntimeIdOf(int pid, long hwnd) { lock (_lock) return _hwndRuntimeIds.GetValueOrDefault((pid, hwnd)); }

    /// <summary>Remembers the top-level window an element was reliably seen in (from its own window handle, a per-window
    /// UIA subscription, the WinEvent's window, or the window under the pointer).</summary>
    public void NoteTopLevel(string elementRef, long hwnd)
    {
        if (hwnd == 0) return;
        lock (_lock)
        {
            if (_elementTop.Count > MaxElements) _elementTop.Clear();
            _elementTop[elementRef] = hwnd;
        }
    }

    /// <summary>
    /// The top-level window of an element event: the <paramref name="reliable"/> one when the event names it (and it is
    /// remembered), else the window the element was last reliably seen in (if it still exists), else
    /// <paramref name="fallback"/> (the foreground window of the same process, which can be a closing dialog).
    /// </summary>
    public long ResolveTopLevel(string elementRef, long reliable, long fallback, Func<long, bool> exists)
    {
        if (reliable != 0) { NoteTopLevel(elementRef, reliable); return reliable; }
        var known = KnownTopLevel(elementRef);
        return known != 0 && exists(known) ? known : fallback;
    }

    /// <summary>The top-level window an element was last reliably seen in, or 0. Used for UIA focus events, which carry
    /// no window: the foreground window at callback time can be a dialog that is just closing.</summary>
    public long KnownTopLevel(string elementRef) { lock (_lock) return _elementTop.GetValueOrDefault(elementRef); }

    /// <summary>Marks a dialog open; returns false when it already was (dialog_open is reported by several WinEvents).</summary>
    public bool DialogOpened(string dialogRef) { lock (_lock) return _openDialogs.Add(dialogRef); }

    public bool IsDialogOpen(string dialogRef) { lock (_lock) return _openDialogs.Contains(dialogRef); }

    private readonly Dictionary<string, (DateTimeOffset at, string? title)> _dialogOpen = [];
    private readonly HashSet<string> _modal = [];

    /// <summary>Records when a dialog_open was written and with which title (to recognise the dialog building itself).</summary>
    public void NoteDialogOpen(string dialogRef, DateTimeOffset at, string? title)
    {
        lock (_lock)
        {
            if (_dialogOpen.Count > 1000) _dialogOpen.Clear();
            _dialogOpen[dialogRef] = (at, title);
        }
    }

    public (DateTimeOffset at, string? title)? DialogOpenInfo(string dialogRef) { lock (_lock) return _dialogOpen.TryGetValue(dialogRef, out var v) ? v : null; }

    /// <summary>Modal is sticky per dialog: its owner is disabled a few ms after the dialog shows and enabled again
    /// before it hides, so every event of the dialog reports what was seen at any point.</summary>
    public bool Modal(string dialogRef, bool? seenNow)
    {
        lock (_lock)
        {
            if (seenNow == true) _modal.Add(dialogRef);
            return _modal.Contains(dialogRef);
        }
    }

    /// <summary>Marks a dialog closed; returns false when it was not open (so dialog_close is reported once).</summary>
    public bool DialogClosed(string dialogRef) { lock (_lock) return _openDialogs.Remove(dialogRef); }

    /// <summary>The ref of an element; records / refreshes its descriptor.</summary>
    public string Element(ElementInfo info, ElementDescription? description = null)
    {
        var id = info.Identity;
        lock (_lock)
        {
            if (info.NativeHwnd != 0 && info.RuntimeId != null)
            {
                if (_hwndRuntimeIds.Count >= 10_000) _hwndRuntimeIds.Clear();
                _hwndRuntimeIds[(info.Pid, info.NativeHwnd)] = info.RuntimeId;
            }
            if (!_elements.TryGetValue(id, out var r))
            {
                if (_elements.Count >= MaxElements) _elements.Clear();
                r = $"e{++_e}";
                _elements[id] = r;
            }
            if (description != null)
            {
                // keep a path learned earlier (events from UIA subscriptions carry no path)
                var old = Descriptions.GetValueOrDefault(r);
                if (Descriptions.Set(r, description.Path == null && old?.Path != null ? description with { Path = old.Path, WebContent = old.WebContent, InFrame = old.InFrame, WebRootName = old.WebRootName } : description, out var evicted))
                    _renderedPaths.Remove(evicted);
            }
            return r;
        }
    }

    /// <summary>Records the element's path; <paramref name="web"/>: the path is page-relative (web content in a browser,
    /// rebased onto the page's Document; docs/event-schema.md#element-paths), null = window-relative.</summary>
    public void SetPath(string elementRef, IReadOnlyList<PathStepInfo> path, WebRoot? web = null)
    {
        lock (_lock)
            if (Descriptions.TryGetValue(elementRef, out var d))
            {
                Descriptions.Set(elementRef, d with { Path = path, WebContent = web != null, InFrame = web?.InFrame == true, WebRootName = web?.Name }, out _);
                _renderedPaths.Remove(elementRef);
            }
    }

    /// <summary>The page an element of web content lives in (null: not web content, or not known).</summary>
    public WebRoot? WebRootOf(string elementRef)
    {
        lock (_lock) return Descriptions.TryGetValue(elementRef, out var d) && d.WebContent ? new WebRoot(d.InFrame, d.WebRootName) : null;
    }

    /// <summary>The element is web content of a browser (its path is page-relative).</summary>
    public bool IsWebContent(string elementRef) { lock (_lock) return Descriptions.TryGetValue(elementRef, out var d) && d.WebContent; }

    /// <summary>The rendered <c>subject.path</c> of an element, when known.</summary>
    public string? PathOf(string elementRef)
    {
        lock (_lock)
        {
            // rendered once per element: this runs in UIA callbacks
            if (_renderedPaths.TryGetValue(elementRef, out var p)) return p;
            if (!Descriptions.TryGetValue(elementRef, out var d) || d.Path == null) return null;
            if (_renderedPaths.Count > MaxElements) _renderedPaths.Clear();
            return _renderedPaths[elementRef] = PathStepInfo.Render(d.Path);
        }
    }

    public bool HasPath(string elementRef) { lock (_lock) return Descriptions.TryGetValue(elementRef, out var d) && d.Path != null; }

    public ElementDescription? Describe(string localRef) { lock (_lock) return Descriptions.GetValueOrDefault(localRef); }

    /// <summary>Records a focus change at the time it happened (out-of-order reports are inserted in time order).</summary>
    public void SetFocus(DateTimeOffset t, FocusFact focus)
    {
        lock (_lock)
        {
            int i = _focus.Count;
            while (i > 0 && _focus[i - 1].t > t) i--;
            _focus.Insert(i, (t, focus));
            if (_focus.Count > FocusHistory) _focus.RemoveAt(0);
        }
    }

    /// <summary>The element that had the keyboard focus at <paramref name="t"/>: the last focus change at or before it.
    /// Keys are attributed with this, not with the focus at processing time (which may already be a dialog the key opened).</summary>
    public FocusFact? FocusAt(DateTimeOffset t)
    {
        lock (_lock)
        {
            for (int i = _focus.Count - 1; i >= 0; i--)
                if (_focus[i].t <= t) return _focus[i].f;
            return null;
        }
    }

    /// <summary>The latest focus change.</summary>
    public FocusFact? Focus { get { lock (_lock) return _focus.Count == 0 ? null : _focus[^1].f; } }
}

/// <summary>The focused element: subject and app, as the focus event reported them.</summary>
public sealed record FocusFact(int Pid, RawSubject Subject, RawApp? App);

/// <summary>
/// Filters UIA property-changed events that are not user-visible changes. WPF raises them whenever it creates or refreshes
/// an automation peer (popup opened, row added, first focus): dropped are (1) the same value as last seen for this
/// element and property, (2) a first value that is the default ("" / enabled / unselected), (3) a first value within
/// <c>grace</c> of the element's own <c>child_added</c>. Value changes are not filtered here. Thread-safe.
/// </summary>
public sealed class PropertyChangeTracker(TimeSpan? childAddedGrace = null)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string?> _last = [];
    private readonly Dictionary<string, DateTimeOffset> _childAdded = [];
    private readonly TimeSpan _grace = childAddedGrace ?? TimeSpan.FromSeconds(1);
    public long Dropped { get; private set; }

    /// <summary>True when the change should be reported; <paramref name="before"/> is the previous label, if known.</summary>
    public bool Accept(string elementRef, int propertyId, string? label, DateTimeOffset t, out string? before)
    {
        var k = elementRef + "|" + propertyId;
        lock (_lock)
        {
            bool known = _last.TryGetValue(k, out before);
            if (_last.Count > 50_000) _last.Clear();
            _last[k] = label;
            bool drop = known
                ? before == label
                : UiaEventMap.IsDefault(propertyId, label)
                  || (_childAdded.TryGetValue(elementRef, out var at) && t - at < _grace);
            if (drop) Dropped++;
            return !drop;
        }
    }

    public void ChildAdded(string elementRef, DateTimeOffset t)
    {
        lock (_lock)
        {
            if (_childAdded.Count > 20_000) _childAdded.Clear();
            _childAdded[elementRef] = t;
        }
    }
}
