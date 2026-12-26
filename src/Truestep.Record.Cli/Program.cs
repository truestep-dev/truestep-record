using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Store;

namespace Truestep.Record.Cli;

public static class Program
{
    internal const string Usage = """
        truestep-record — record your own Windows work as semantic events (local only; no screenshots, no keystroke contents)

        Usage:
          truestep-record record [--allow <exe,...>] [--allow-values <exe,...>] [--folder <dir>]... [--read-values] [--duration <s>]
                          [--value-deny <exe,...>] [--uia-structure <exe,...>] [--clipboard-text] [--no-paths] [--keep-chrome-changes]
                          [--retain-days <n>] [--max-size-mb <n>] [--value-retain-days <n>] [--values-for <min>]
                          [--allow-domain <host,...>] [--browser-dialogs] [--no-capture-lineage]
                                      start a recording (Windows). Nothing is recorded from an application unless allowed.
                                      --values-for: record typed values as text for <min> minutes (see `truestep-record values`).
                                      --allow-domain: web sites the browser extension records (docs/browser.md).
                                      --no-capture-lineage: do not observe screen captures, capture / OCR tools and the
                                      clipboard history (docs/lineage.md).
                                      Retention runs at start and daily: events older than --retain-days (default 30) and,
                                      beyond --max-size-mb (default 1024), the oldest events are deleted (0 = no limit).
          truestep-record status             recordings, size, paused or not
          truestep-record pause | resume     pause/resume the running recording (events are discarded while paused)
          truestep-record values [--for <min> | --stop]
                                      time-boxed permission for the running recorder to record typed values as text in the
                                      allowed applications (1-60 min; ends early on --stop, pause, lock, sign-out or stop).
                                      Without options: show whether it is on. Never for password fields or --value-deny apps.
          truestep-record view [<id>] [--since <seq>] [--budget <tokens>] [--ascii]
                                      print the timeline as text (what Claude sees through MCP)
          truestep-record export [<id>] --out <file> [--format jsonl|ocel|xes] [--elements <file>] [--case window|day] [--include-recorder]
                                      export a recording: jsonl (default) writes its events as stored (--elements: also
                                      its element table as JSON); ocel = OCEL 2.0 JSON and xes = IEEE 1849 XES for process
                                      mining (--case: XES trace per window stint or day; --include-recorder: keep
                                      recording_state / source_health). See docs/export.md.
          truestep-record purge [<id>] --yes delete one recording, or everything incl. the data key and the hash key
          truestep-record prune [--retain-days <n>] [--max-size-mb <n>]
                                      apply retention now
          truestep-record migrate [--keep]   import recordings\<id>\events.jsonl (older versions) into the store, then delete them
          truestep-record mcp [args]         run the MCP server (truestep-record-mcp) on stdio
          truestep-record browser install|uninstall|status [--host <exe>] [--dev] [--extension-id <id>]...
                                      register the browser extension's native host for Chrome and Edge (current user)
        """ + "\n" + ContextCommand.Usage + "\n" + LineageCommand.Usage + "\n" + ReportCommand.Usage + "\n" + """
          truestep-record feedback           what you left out or edited in context packs (kept locally, encrypted; docs/context.md)

        Options:
          --home <dir>                data directory (default: $TRUESTEP_RECORD_HOME or %LOCALAPPDATA%\truestep-record)
          --version, -V               print the version and exit (also after a command)
        """;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var a = Args.Parse(args);
            if (a.Flag("--version")) return PrintVersion();
            var store = new RecordingStore(a.Option("--home") ?? RecordingStore.DefaultRoot());
            return a.Command switch
            {
                "record" => Record(store, a),
                "status" => Status(store),
                "pause" => SetPaused(store, true),
                "resume" => SetPaused(store, false),
                "values" => Values(store, a),
                "view" => View(store, a),
                "export" => Export(store, a),
                "purge" => Purge(store, a),
                "prune" => Prune(store, a),
                "migrate" => Migrate(store, a),
                "mcp" => Mcp(a.Rest),
                "context" => ContextCommand.Run(store, a),
                "lineage" => LineageCommand.Run(store, a),
                "report" => ReportCommand.Run(store, a),
                "feedback" => Feedback(store),
                "browser" => BrowserCommand.Run(store, a),
                null or "help" or "-h" or "--help" => Help(),
                "--version" or "-V" => PrintVersion(),
                _ => throw new ArgumentException($"unknown command: {a.Command}"),
            };
        }
        catch (ReportCommand.RefusedArgumentException ex)
        {
            Console.Error.WriteLine($"truestep-record: {ex.Message}"); // the reason only: the command line was understood
            return 2;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        catch (StoreKeyException ex)
        {
            Console.Error.WriteLine($"truestep-record: {ex.Message}");
            return 1;
        }
        catch (SqliteException ex)
        {
            Console.Error.WriteLine($"truestep-record: the store could not be used ({ex.Message}). Is it damaged, or is the disk full?");
            return 1;
        }
        catch (CryptographicException ex)
        {
            Console.Error.WriteLine($"truestep-record: the data key could not be used ({ex.Message}).");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"truestep-record: {ex.Message}");
            return 1;
        }
    }

    private static int Help() { Console.WriteLine(Usage); return 0; }

    private static int PrintVersion() { Console.WriteLine($"truestep-record {Version}"); return 0; }

    /// <summary>The assembly's informational version (the release version, with the source revision when the build
    /// added one), else its assembly version.</summary>
    internal static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown";

    private static int Feedback(RecordingStore store)
    {
        var r = FeedbackLog.Read(store.Root, store.Keys);
        if (r.Lines.Count == 0) Console.WriteLine("no context-pack feedback stored");
        foreach (var l in r.Lines) Console.WriteLine(l);
        if (r.Unreadable > 0) Console.Error.WriteLine($"warning: {r.Unreadable} entries could not be read");
        return 0;
    }

    private static int Record(RecordingStore store, Args a)
    {
        long? duration = a.Option("--duration") != null ? Whole(a, "--duration", 0, min: 1, max: 40 * 24 * 3600) : null; // CancelAfter: < 49.7 days
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("truestep-record record runs on Windows only (the other commands work anywhere).");
            return 2;
        }
        var allow = a.List("--allow");
        if (allow.Count == 0)
            Console.Error.WriteLine("note: no application allowed (--allow EXCEL.EXE,...): only recording/session/health events will be written.");
        var config = new RecorderConfig
        {
            AllowedApps = allow,
            ValueApps = a.List("--allow-values"),
            Folders = a.All("--folder").ToList(),
            ReadValues = a.Flag("--read-values"),
            ValueDenyApps = a.List("--value-deny"),
            UiaStructureApps = a.List("--uia-structure"),
            ClipboardText = a.Flag("--clipboard-text"), // opt-in; --no-clipboard-text (the old default's opt-out) is accepted and ignored
            ElementPaths = !a.Flag("--no-paths"),
            KeepChromeChanges = a.Flag("--keep-chrome-changes") || a.Flag("--office-command-bars"), // old name kept as an alias
            Retention = Retention(a),
            ValuesForMinutes = (int)Whole(a, "--values-for", 0, max: Truestep.Record.Collector.Pipeline.ValuePermission.MaxMinutes),
            AllowedDomains = a.List("--allow-domain"),
            BrowserDialogs = a.Flag("--browser-dialogs"),
            CaptureLineage = !a.Flag("--no-capture-lineage"),
        };
        void Log(string m) => Console.Error.WriteLine($"[truestep-record] {m}");
        using var recorder = Recorder.TryOpen(store, config, Log);
        if (recorder == null)
        {
            Console.Error.WriteLine($"truestep-record: another recorder (`truestep-record record` or the tray app) is already recording into {store.Root}. Stop it first.");
            return 1;
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        if (duration is { } d) cts.CancelAfter(TimeSpan.FromSeconds(d));
        Log($"recording {recorder.Id} -> {store.DatabaseFile}  (Ctrl+C to stop; `truestep-record pause` to pause)");
        recorder.RunAsync(cts.Token).GetAwaiter().GetResult();
        return 0;
    }

    /// <summary><c>--retain-days</c> / <c>--max-size-mb</c> (defaults: <see cref="RetentionPolicy.Default"/>; 0 = no limit).</summary>
    internal static RetentionPolicy Retention(Args a) => new(
        RetainDays: (int)Whole(a, "--retain-days", RetentionPolicy.Default.RetainDays),
        MaxBytes: Whole(a, "--max-size-mb", RetentionPolicy.Default.MaxBytes / (1024 * 1024)) * 1024 * 1024,
        ValueRetainDays: (int)Whole(a, "--value-retain-days", RetentionPolicy.Default.ValueRetainDays));

    /// <summary>A whole-number option from <paramref name="min"/> to <paramref name="max"/>, or <paramref name="fallback"/>
    /// when absent. Anything else is a usage error (exit 2).</summary>
    internal static long Whole(Args a, string name, long fallback, long min = 0, long max = int.MaxValue) =>
        a.Option(name) is not { } v ? fallback
        : long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n
        : throw new ArgumentException($"{name} needs a whole number >= {min}{(max < long.MaxValue ? $" and <= {max}" : "")} (got '{v}')");

    private static int Status(RecordingStore store)
    {
        Console.WriteLine($"home: {store.Root}");
        Console.WriteLine($"paused: {(store.IsPaused() ? "yes" : "no")}");
        if (File.Exists(store.DatabaseFile))
        {
            long bytes = StoreLayout.DatabaseFiles(store.Root).Select(f => new FileInfo(f)).Where(f => f.Exists).Sum(f => f.Length);
            Console.WriteLine($"store: {store.DatabaseFile}  {bytes / 1024.0:0.0} KB  (data key: {store.Keys.Kind})");
        }
        var recordings = store.Reader.List();
        if (recordings.Count == 0) { Console.WriteLine("recordings: none"); return 0; }
        Console.WriteLine("recordings:");
        foreach (var r in recordings)
        {
            var span = r.First is { } f && r.Last is { } l ? $"  {f:yyyy-MM-dd HH:mm} .. {l:yyyy-MM-dd HH:mm}" : "";
            var legacy = r.Origin == "jsonl" ? "  (events.jsonl; `truestep-record migrate` imports it)" : "";
            Console.WriteLine($"  {r.Id}  {r.Events} events  {r.Bytes / 1024.0:0.0} KB{span}{legacy}");
        }
        return 0;
    }

    private static int Values(RecordingStore store, Args a)
    {
        var now = DateTimeOffset.Now;
        if (a.Flag("--stop"))
        {
            if (!store.Values.Stop())
            {
                Console.Error.WriteLine($"truestep-record: could not write {store.Values.FilePath}; value recording may still be on until it expires");
                return 1;
            }
            Console.WriteLine("value recording: off");
            return 0;
        }
        if (a.Option("--for") != null)
        {
            int minutes = (int)Whole(a, "--for", 0, min: 1, max: Truestep.Record.Collector.Pipeline.ValuePermission.MaxMinutes);
            if (!RecorderLock.IsHeld(store.Root))
            {
                Console.Error.WriteLine("no recorder is running (it would end the permission when it starts). Start one with `truestep-record record --values-for <min>`.");
                return 1;
            }
            if (store.IsPaused())
            {
                Console.Error.WriteLine("the recording is paused; resume it first.");
                return 1;
            }
            var w = store.Values.Start(minutes, now);
            Console.WriteLine($"value recording: on until {w.Until:HH:mm} ({minutes} min). Typed values in the allowed applications are recorded as text; `truestep-record values --stop` ends it.");
            return 0;
        }
        var cur = RecorderLock.IsHeld(store.Root) ? store.Values.Read(now) : null; // a crash leftover is not on
        Console.WriteLine(cur is { } c ? $"value recording: on until {c.Until:HH:mm} ({Math.Ceiling(c.Remaining(now).TotalMinutes)} min left)" : "value recording: off");
        return 0;
    }

    private static int SetPaused(RecordingStore store, bool paused)
    {
        store.SetPaused(paused);
        Console.WriteLine(paused ? "paused (events are discarded until `truestep-record resume`)" : "resumed");
        return 0;
    }

    private static string ResolveId(RecordingStore store, Args a)
    {
        var id = a.Positional.FirstOrDefault() ?? store.Latest() ?? throw new ArgumentException($"no recording under {store.Root}");
        return store.Reader.Exists(id) ? id : throw new ArgumentException($"no such recording: {id}");
    }

    private static int View(RecordingStore store, Args a)
    {
        long since = Whole(a, "--since", 0, max: long.MaxValue);
        int budget = (int)Whole(a, "--budget", 0);
        var id = ResolveId(store, a);
        var events = store.Reader.ReadEvents(id, since);
        var text = Truestep.Record.Render.TextFormat.TextFormatter.RenderJsonl(events.Lines, budget);
        Console.WriteLine(a.Flag("--ascii") ? AsciiSymbols(text) : text);
        WarnUnreadable(events);
        return 0;
    }

    /// <summary>`view --ascii`: the renderer's own symbols as ASCII, for consoles that do not decode UTF-8 (Windows
    /// PowerShell 5.1 reading a pipe). Recorded text (titles, names) is left as it is.</summary>
    internal static string AsciiSymbols(string text) => text
        .Replace("→", "->", StringComparison.Ordinal).Replace("…", "...", StringComparison.Ordinal)
        .Replace("—", "-", StringComparison.Ordinal).Replace("×", "x", StringComparison.Ordinal);

    private static int Export(RecordingStore store, Args a)
    {
        var id = ResolveId(store, a);
        var outPath = a.Option("--out") ?? throw new ArgumentException("export needs --out <file>");
        var format = a.Option("--format") ?? "jsonl";
        var events = store.Reader.ReadEvents(id);
        if (format == "jsonl")
        {
            WriteJsonl(outPath, events.Lines);
            if (a.Option("--elements") is { } elementsPath)
            {
                if (store.Reader.ReadElementsJson(id) is { } json)
                {
                    File.WriteAllText(elementsPath, json);
                    Console.WriteLine($"element table -> {elementsPath}");
                }
                else Console.Error.WriteLine($"{id} has no element table");
            }
        }
        else
        {
            if (a.Option("--elements") != null) throw new ArgumentException("--elements applies to --format jsonl only (OCEL includes the element table)");
            var text = Truestep.Record.Export.Exporter.Export(
                events.Lines, store.Reader.ReadElementsJson(id), format, a.Option("--case") ?? "window", a.Flag("--include-recorder"));
            File.WriteAllText(outPath, text, new UTF8Encoding(false));
        }
        Console.WriteLine($"exported {id} -> {outPath} ({format}, {events.Lines.Count} events)");
        WarnUnreadable(events);
        return 0;
    }

    /// <summary>One event per line, UTF-8 without BOM, '\n' line ends on every platform.</summary>
    internal static void WriteJsonl(string path, IEnumerable<string> lines)
    {
        using var w = new StreamWriter(path, append: false, new UTF8Encoding(false));
        foreach (var l in lines)
        {
            w.Write(l);
            w.Write('\n');
        }
    }

    private static void WarnUnreadable(RecordingLines r)
    {
        if (r.Unreadable > 0)
            Console.Error.WriteLine($"warning: {r.Unreadable} stored events could not be read (modified, or encrypted with another key) and were left out");
    }

    private static int Purge(RecordingStore store, Args a)
    {
        var id = a.Positional.FirstOrDefault();
        if (!a.Flag("--yes"))
        {
            Console.Error.WriteLine(id == null
                ? $"this deletes ALL recordings, the data key and the hash key under {store.Root}. Re-run with --yes."
                : $"this deletes recording {id}. Re-run with --yes.");
            return 1;
        }
        int n;
        try { n = store.Purge(id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"cannot delete the store ({ex.Message}). Is `truestep-record record` running? Stop it first.");
            return 1;
        }
        Console.WriteLine($"deleted {n} recording(s)");
        return 0;
    }

    private static int Prune(RecordingStore store, Args a)
    {
        var policy = Retention(a);
        // the --allow-values list of the recordings is not known here: the legacy marker pass is left to the recorder
        var r = StoreAdmin.Prune(store.Root, store.Keys, policy with { AllowValuesApps = null }, DateTimeOffset.Now);
        Console.WriteLine($"deleted {r.EventsDeleted} events and {r.RecordingsDeleted + r.LegacyRecordingsDeleted} recording(s) "
            + $"(keep {policy.RetainDays} days, max {policy.MaxBytes / (1024 * 1024)} MB; 0 = no limit); store: {r.BytesAfter / 1024.0:0.0} KB in use");
        return 0;
    }

    private static int Migrate(RecordingStore store, Args a)
    {
        var imported = StoreAdmin.Migrate(store.Root, store.Keys, keepFiles: a.Flag("--keep"), log: m => Console.Error.WriteLine(m));
        if (imported.Count == 0) { Console.WriteLine("nothing to migrate"); return 0; }
        foreach (var i in imported)
            Console.WriteLine($"  {i.Id}: {i.Events} events imported{(i.Skipped > 0 ? $", {i.Skipped} lines skipped" : "")}, JSONL {(i.DirectoryDeleted ? "deleted" : "kept")}");
        return imported.Any(i => i.Skipped > 0) ? 1 : 0;
    }

    private static int Mcp(string[] args)
    {
        var dir = AppContext.BaseDirectory;
        var exe = Path.Combine(dir, OperatingSystem.IsWindows() ? "truestep-record-mcp.exe" : "truestep-record-mcp");
        var dll = Path.Combine(dir, "truestep-record-mcp.dll");
        ProcessStartInfo psi;
        if (File.Exists(exe)) psi = new ProcessStartInfo(exe);
        else if (File.Exists(dll)) { psi = new ProcessStartInfo("dotnet"); psi.ArgumentList.Add(dll); }
        else { Console.Error.WriteLine($"truestep-record-mcp not found next to {dir}; build src/Truestep.Record.Mcp or run it directly."); return 2; }
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.UseShellExecute = false; // stdio is inherited: the MCP client talks to the server directly
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode;
    }
}

/// <summary>Minimal argument parser: a command, positionals, --flags and --options with values (repeatable, any order).
/// Everything after `mcp` is passed to the MCP server unchanged; a --home given before `mcp` is forwarded too.</summary>
internal sealed class Args
{
    private static readonly HashSet<string> Flags = ["--read-values", "--yes", "--keep", "--no-clipboard-text", "--clipboard-text", "--no-paths", "--keep-chrome-changes", "--office-command-bars", "--include-recorder", "--ascii", "--stop", "--copy", "--capture-foreground", "--items", "--browser-dialogs", "--dev", "--json", "--no-capture-lineage"];
    private readonly List<(string key, string? value)> _opts = [];

    public string? Command { get; private set; }
    public List<string> Positional { get; } = [];
    public string[] Rest { get; private set; } = [];

    public static Args Parse(string[] argv)
    {
        var a = new Args();
        for (int i = 0; i < argv.Length; i++)
        {
            var s = argv[i];
            if (s is "--version" or "-V")
            {
                // a command of its own, also after another command ("truestep-record record --version" prints the version)
                if (a.Command == null) a.Command = s;
                else a._opts.Add(("--version", null));
                continue;
            }
            if (s.StartsWith("--", StringComparison.Ordinal) && s != "--help")
            {
                if (Flags.Contains(s)) { a._opts.Add((s, null)); continue; }
                if (i + 1 >= argv.Length) throw new ArgumentException($"missing value for {s}");
                a._opts.Add((s, argv[++i]));
            }
            else if (a.Command == null)
            {
                a.Command = s;
                if (s == "mcp")
                {
                    var rest = argv[(i + 1)..].ToList();
                    if (a.Option("--home") is { } home && !rest.Contains("--home")) rest.InsertRange(0, ["--home", home]);
                    a.Rest = rest.ToArray();
                    break;
                }
            }
            else a.Positional.Add(s);
        }
        return a;
    }

    public bool Flag(string name) => _opts.Any(o => o.key == name);
    public string? Option(string name) => _opts.LastOrDefault(o => o.key == name).value;
    public IEnumerable<string> All(string name) => _opts.Where(o => o.key == name && o.value != null).Select(o => o.value!);
    public List<string> List(string name) =>
        All(name).SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
}
