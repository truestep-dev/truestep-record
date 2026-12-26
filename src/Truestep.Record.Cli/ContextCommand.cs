using System.Globalization;
using Microsoft.FSharp.Core;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Collector.Sources.Desktop.Os;
using Truestep.Record.Render;
using Truestep.Record.Store;

namespace Truestep.Record.Cli;

/// <summary><c>truestep-record context</c>: the context pack (docs/context.md) for the user's goal, printed (and copied).</summary>
internal static class ContextCommand
{
    public const string Usage = """
          truestep-record context [--goal <text>] [--template howto|error|improve] [--minutes <n>] [--lang ja|en] [--recording <id>]
                           [--exclude <id,...>] [--budget <tokens>] [--copy] [--capture-foreground] [--items]
                                      a Markdown prompt with your recent work (what is in front, what happened in the last
                                      --minutes, what could not be seen) to paste into an AI chat. --items lists the item
                                      ids for --exclude. --capture-foreground also reads the structure of the window behind
                                      this terminal (allowed applications only; typed values only while `truestep-record values`
                                      is on). --copy puts the pack on the clipboard (Windows).
        """;

    public static int Run(RecordingStore store, Args a)
    {
        var now = DateTimeOffset.Now;
        var template = a.Option("--template") ?? "howto";
        var lang = a.Option("--lang") ?? (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? "ja" : "en");
        int minutes = (int)Program.Whole(a, "--minutes", 15, min: 1, max: 7 * 24 * 60);
        int budget = (int)Program.Whole(a, "--budget", 4000);
        var id = a.Option("--recording") ?? a.Positional.FirstOrDefault() ?? store.Latest() ?? throw new ArgumentException($"no recording under {store.Root}");
        if (!store.Reader.Exists(id)) throw new ArgumentException($"no such recording: {id}");
        var events = store.Reader.ReadEvents(id);
        var exclude = a.List("--exclude");
        var request = new Context.PackRequest
        {
            Goal = a.Option("--goal") ?? "",
            Template = template,
            Lang = lang,
            Minutes = minutes,
            Exclude = exclude,
            Budget = budget,
            Now = now,
            Unreadable = events.Unreadable,
            IdKey = store.ContextIdKey(),
        };
        string capture = "none";
        if (a.Flag("--capture-foreground"))
        {
            var result = Capture(store, a, events.Lines, now);
            request.Capture = FSharpOption<Context.ForegroundCapture>.Some(ToPack(result));
            capture = result.Failure != null ? "none" : result.ValuesIncluded ? "values" : "structure";
            Console.Error.WriteLine(result.Failure is { } why
                ? $"foreground window not read: {why}"
                : $"read {result.Target!.Exe} \"{result.Target.Title}\": {result.Nodes.Count} elements{(result.Truncated ? " (cut off)" : "")}, typed values {(result.ValuesIncluded ? "included (value recording is on)" : "not included")}");
        }
        Context.PackResult pack;
        try { pack = Context.ContextPack.Build(events.Lines, store.Reader.ReadElementsJson(id), request); }
        catch (ArgumentException ex) { throw new ArgumentException($"context: {ex.Message}", ex); }

        if (a.Flag("--items"))
        {
            foreach (var item in pack.Items)
                Console.WriteLine($"{item.Id,-34} {item.Section,-7} {item.Text}");
            return 0;
        }
        Console.WriteLine(pack.Markdown);
        if (a.Flag("--copy"))
            Console.Error.WriteLine(ClipboardText.TrySet(pack.Markdown.Replace("\n", "\r\n")) ? "copied to the clipboard" : "could not copy to the clipboard");
        if (pack.Excluded.Length > 0)
        {
            // what the user left out (ids only) is kept locally, encrypted, to improve the defaults (docs/context.md)
            try
            {
                FeedbackLog.Add(store.Root, store.Keys, new ContextFeedback
                {
                    At = now, RecordingId = id, Template = template, Lang = lang, Minutes = minutes, Excluded = pack.Excluded,
                    GeneratedChars = pack.Markdown.Length, FinalChars = pack.Markdown.Length, Capture = capture,
                    Goal = request.Goal.Length > 0 ? request.Goal : null, Origin = "cli",
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }
        }
        return 0;
    }

    /// <summary>Applications whose windows may be read: --allow, else the running recorder's list
    /// (<see cref="RecorderPolicy"/>), else those the recording holds events of (they were allowed when recorded).
    /// Never-recorded applications stay excluded either way.</summary>
    internal static HashSet<string> AllowedApps(Args a, IEnumerable<string> lines, string? root = null)
    {
        var allow = a.List("--allow");
        if (allow.Count > 0) return new(allow, StringComparer.OrdinalIgnoreCase);
        if (root != null && RecorderPolicy.LoadIfRunning(root) is { AllowedApps.Count: > 0 } policy) return new(policy.AllowedApps, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines)
        {
            try { if (EventRow.Parse(l).AppExe is { } exe) seen.Add(exe); }
            catch (FormatException) { }
        }
        return seen;
    }

    private static CaptureResult Capture(RecordingStore store, Args a, IEnumerable<string> lines, DateTimeOffset now)
    {
        if (!OperatingSystem.IsWindows()) return CaptureResult.Failed("not-windows");
        var privacy = new PrivacyOptions { AllowedApps = AllowedApps(a, lines, store.Root) };
        // the terminal running this command is in front: read the window behind it
        var target = ForegroundCapture.FindTarget(Environment.ProcessId, ForegroundCapture.CurrentForeground());
        if (target == null) return CaptureResult.Failed("no-window");
        target = ForegroundCapture.FromHandle(target.Hwnd, privacy) ?? target;
        return ForegroundCapture.Capture(target, new CaptureOptions
        {
            Privacy = privacy,
            ValueDenyApps = RecorderPolicy.ValueDenyFor(store.Root, a.List("--value-deny")),
            Values = store.ValuesOnForCapture(now),
        });
    }

    internal static Context.ForegroundCapture ToPack(CaptureResult r) =>
        r.Failure is { } why || r.Target == null
            ? Context.ForegroundCapture.Failed(r.Failure ?? "no-window")
            : Context.ForegroundCapture.Create(r.Target.Exe, r.Target.Title,
                r.Nodes.Select(n => Context.CapturedElement.Create(n.Depth, n.ControlType, n.Name, n.AutomationId, n.Value, n.Withheld, n.Count)),
                r.Truncated, r.ValuesIncluded);
}
