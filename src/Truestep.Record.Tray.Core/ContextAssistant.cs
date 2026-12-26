using Microsoft.FSharp.Core;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Collector.Sources.Desktop.Os;
using Truestep.Record.Render;
using Truestep.Record.Store;

namespace Truestep.Record.Tray;

/// <summary>What the user chose in the "Ask an AI" dialog.</summary>
public sealed record ContextChoice
{
    public string Goal { get; init; } = "";
    public string Template { get; init; } = "howto";
    public int Minutes { get; init; } = 15;
    public string Lang { get; init; } = "ja";
    /// <summary>Item / section ids the user unchecked.</summary>
    public IReadOnlyCollection<string> Exclude { get; init; } = [];
    public int Budget { get; init; } = 4000;
}

/// <summary>The items the user left out, kept across *Create again*: ids are stable while the period slides or grows
/// (docs/context.md), so an exclusion keeps applying to the same item or group.</summary>
public sealed class ContextExclusions
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    public IReadOnlyCollection<string> Ids => _ids;
    public bool IsExcluded(string id) => _ids.Contains(id);
    public void Set(string id, bool excluded)
    {
        if (excluded) _ids.Add(id);
        else _ids.Remove(id);
    }
}

/// <summary>A built pack plus what it was built from (for the feedback entry).</summary>
public sealed record ContextOutcome(Context.PackResult Pack, string RecordingId, ContextChoice Choice, string Capture, string? CaptureNote);

/// <summary>
/// The logic behind the tray's "Ask an AI…" dialog (docs/context.md), kept out of WinForms so it is tested anywhere:
/// building the pack from the latest recording, the optional foreground capture (the window that was in front when
/// the menu opened; typed values only while the value permission is on), and the feedback entry kept when the user
/// edited the text or left items out.
/// </summary>
public sealed class ContextAssistant(RecordingStore store, Func<TraySettings> settings)
{
    public static IReadOnlyList<int> MinuteChoices { get; } = [5, 15, 30, 60];

    /// <summary>Clipboard formats set to DWORD 0 with the copied pack: not in clipboard history, not synced to the cloud.</summary>
    public static IReadOnlyList<string> PrivateClipboardFormats { get; } = ["CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    /// <summary>Template ids with their titles in <paramref name="lang"/>.</summary>
    public static IReadOnlyList<(string Id, string Title)> Templates(string lang) =>
        Context.ContextPack.TemplateIds.Select(id => (id, Context.ContextPack.TemplateTitle(id, lang))).ToList();

    /// <summary>The running recording's AI chat tab titles (in memory): a capture of a browser window replaces them with
    /// the site's name. Null = only titles naming an AI product.</summary>
    public Func<Truestep.Record.Collector.Sources.Lineage.AiTabTitles?>? AiTitles { get; init; }

    /// <summary>Whether a foreground capture now would include typed values (the value permission is on).</summary>
    public bool ValuesOn(DateTimeOffset now) => store.ValuesOnForCapture(now);

    /// <summary>Reads the target window (Windows; elsewhere a "not-windows" failure). Allowed applications are those of
    /// the tray settings; never-recorded applications are refused.</summary>
    public CaptureResult Capture(CaptureTarget? target, DateTimeOffset now)
    {
        if (target == null) return CaptureResult.Failed("no-window");
        var s = settings();
        var privacy = new PrivacyOptions { AllowedApps = new(s.AllowedApps, StringComparer.OrdinalIgnoreCase), AiTabTitles = AiTitles?.Invoke() };
        return ForegroundCapture.Capture(target, new CaptureOptions
        {
            Privacy = privacy,
            ValueDenyApps = RecorderPolicy.ValueDenyFor(store.Root), // the recorder's list: Outlook and any added
            Values = ValuesOn(now),
        });
    }

    /// <summary>Builds the pack from the latest recording; null when nothing has been recorded yet.</summary>
    public ContextOutcome? Build(ContextChoice choice, CaptureResult? capture, DateTimeOffset now)
    {
        var id = store.Latest();
        if (id == null) return null;
        var events = store.Reader.ReadEvents(id);
        var request = new Context.PackRequest
        {
            Goal = choice.Goal,
            Template = choice.Template,
            Lang = choice.Lang,
            Minutes = choice.Minutes,
            Exclude = choice.Exclude,
            Budget = choice.Budget,
            Now = now,
            Unreadable = events.Unreadable,
            IdKey = store.ContextIdKey(),
        };
        string kind = "none";
        if (capture != null)
        {
            request.Capture = FSharpOption<Context.ForegroundCapture>.Some(ToPack(capture));
            kind = capture.Failure != null ? "none" : capture.ValuesIncluded ? "values" : "structure";
        }
        var pack = Context.ContextPack.Build(events.Lines, store.Reader.ReadElementsJson(id), request);
        return new ContextOutcome(pack, id, choice, kind, capture?.Failure);
    }

    /// <summary>The feedback entry for a copy of <paramref name="finalText"/>: null when the user neither edited the
    /// text nor left anything out. Holds ids, counts and section names only — never the pack's text.</summary>
    public static ContextFeedback? Feedback(ContextOutcome o, string finalText, DateTimeOffset now)
    {
        var edit = o.Pack.Edit(finalText.Replace("\r\n", "\n"));
        var f = new ContextFeedback
        {
            At = now,
            RecordingId = o.RecordingId,
            Template = o.Choice.Template,
            Lang = o.Choice.Lang,
            Minutes = o.Choice.Minutes,
            Excluded = o.Pack.Excluded,
            Edited = edit.edited,
            GeneratedChars = edit.generatedChars,
            FinalChars = edit.finalChars,
            SectionsEdited = edit.sectionsEdited.ToList(),
            Capture = o.Capture,
            Goal = o.Choice.Goal.Length > 0 ? o.Choice.Goal : null,
            Origin = "tray",
        };
        return f.HasChanges ? f : null;
    }

    /// <summary>Stores <see cref="Feedback"/> when there is any (best effort: a failure never blocks the copy).</summary>
    public string? Record(ContextOutcome o, string finalText, DateTimeOffset now)
    {
        if (Feedback(o, finalText, now) is not { } f) return null;
        return FeedbackLog.Add(store.Root, store.Keys, f);
    }

    internal static Context.ForegroundCapture ToPack(CaptureResult r) =>
        r.Failure != null || r.Target == null
            ? Context.ForegroundCapture.Failed(r.Failure ?? "no-window")
            : Context.ForegroundCapture.Create(r.Target.Exe, r.Target.Title,
                r.Nodes.Select(n => Context.CapturedElement.Create(n.Depth, n.ControlType, n.Name, n.AutomationId, n.Value, n.Withheld, n.Count)),
                r.Truncated, r.ValuesIncluded);
}
