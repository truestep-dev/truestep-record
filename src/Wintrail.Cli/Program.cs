using System.Diagnostics;
using System.Text;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Recording;
using Wintrail.Collector.Sources.Desktop;
using Wintrail.Collector.Sources.Excel;

namespace Wintrail.Cli;

public static class Program
{
    internal const string Usage = """
        wintrail — record your own Windows work as semantic events (local only; no screenshots, no keystroke contents)

        Usage:
          wintrail record [--allow <exe,...>] [--allow-values <exe,...>] [--folder <dir>]... [--read-values] [--duration <s>]
                          [--value-deny <exe,...>] [--uia-structure <exe,...>] [--no-clipboard-text] [--no-paths] [--office-command-bars]
                                      start a recording (Windows). Nothing is recorded from an application unless allowed.
          wintrail status             recordings, size, paused or not
          wintrail pause | resume     pause/resume the running recording (events are discarded while paused)
          wintrail view [<id>] [--since <seq>] [--budget <tokens>]
                                      print the timeline as text (what Claude sees through MCP)
          wintrail export [<id>] --out <file> [--format jsonl|ocel|xes] [--case window|day] [--include-recorder]
                                      export a recording: jsonl (default) copies its events; ocel = OCEL 2.0 JSON and
                                      xes = IEEE 1849 XES for process mining (--case: XES trace per window stint or day;
                                      --include-recorder: keep recording_state / source_health). See docs/export.md.
          wintrail purge [<id>] --yes delete one recording, or everything incl. the hash key
          wintrail mcp [args]         run the MCP server (wintrail-mcp) on stdio

        Options:
          --home <dir>                data directory (default: $WINTRAIL_HOME or %LOCALAPPDATA%\wintrail)
        """;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var a = Args.Parse(args);
            var store = new RecordingStore(a.Option("--home") ?? RecordingStore.DefaultRoot());
            return a.Command switch
            {
                "record" => Record(store, a),
                "status" => Status(store),
                "pause" => SetPaused(store, true),
                "resume" => SetPaused(store, false),
                "view" => View(store, a),
                "export" => Export(store, a),
                "purge" => Purge(store, a),
                "mcp" => Mcp(a.Rest),
                null or "help" or "-h" or "--help" => Help(),
                _ => throw new ArgumentException($"unknown command: {a.Command}"),
            };
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }
    }

    private static int Help() { Console.WriteLine(Usage); return 0; }

    private static int Record(RecordingStore store, Args a)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("wintrail record runs on Windows only (the other commands work anywhere).");
            return 2;
        }
        var allow = a.List("--allow");
        if (allow.Count == 0)
            Console.Error.WriteLine("note: no application allowed (--allow EXCEL.EXE,...): only recording/session/health events will be written.");
        var privacy = new PrivacyOptions
        {
            AllowedApps = new(allow, StringComparer.OrdinalIgnoreCase),
            ValueApps = new(a.List("--allow-values"), StringComparer.OrdinalIgnoreCase),
            AllowedFolders = a.All("--folder").Select(Path.GetFullPath).ToList(),
            HashKey = store.GetOrCreateHashKey(),
        };
        var id = RecordingStore.NewRecordingId(DateTimeOffset.Now);
        void Log(string m) => Console.Error.WriteLine($"[wintrail] {m}");
        var privacyFilter = new PrivacyFilter(privacy); // the keyed HMAC for clipboard text
        var denyValues = new HashSet<string>(["OUTLOOK.EXE", .. a.List("--value-deny")], StringComparer.OrdinalIgnoreCase);
        var desktop = new DesktopContext(new DesktopOptions
        {
            ReadValues = a.Flag("--read-values"),
            ValueDenyApps = denyValues,
            IsAppAllowed = privacy.AllowsApp,
            UiaStructureApps = new(a.List("--uia-structure"), StringComparer.OrdinalIgnoreCase),
            ClipboardText = !a.Flag("--no-clipboard-text"),
            ElementPaths = !a.Flag("--no-paths"),
            OfficeCommandBars = a.Flag("--office-command-bars"),
            Folders = privacy.AllowedFolders,
            Hash = privacyFilter.Hash,
            Log = Log,
        });
        var sources = new List<ISource>
        {
            new ExcelSource(new ExcelSourceOptions { ReadValues = a.Flag("--read-values"), Log = Log }),
        };
        sources.AddRange(DesktopSources.Create(desktop));

        store.SetPaused(false);
        using var writer = JsonlWriter.OpenFile(store.EventsFile(id));
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        if (a.Option("--duration") is { } d) cts.CancelAfter(TimeSpan.FromSeconds(int.Parse(d, System.Globalization.CultureInfo.InvariantCulture)));
        Log($"recording {id} -> {store.EventsFile(id)}  (Ctrl+C to stop; `wintrail pause` to pause)");
        var pipeline = new RecordingPipeline(sources, new PipelineOptions
        {
            RecordingId = id,
            Privacy = privacy,
            IsPaused = store.IsPaused,
            Elements = desktop.Refs,
            ElementsFile = store.ElementsFile(id),
            Log = Log,
        }, writer);
        pipeline.RunAsync(cts.Token).GetAwaiter().GetResult();
        return 0;
    }

    private static int Status(RecordingStore store)
    {
        Console.WriteLine($"home: {store.Root}");
        Console.WriteLine($"paused: {(store.IsPaused() ? "yes" : "no")}");
        var ids = store.List();
        if (ids.Count == 0) { Console.WriteLine("recordings: none"); return 0; }
        Console.WriteLine("recordings:");
        foreach (var id in ids)
        {
            var f = new FileInfo(store.EventsFile(id));
            long lines = f.Exists ? File.ReadLines(f.FullName).LongCount() : 0;
            Console.WriteLine($"  {id}  {lines} events  {(f.Exists ? f.Length / 1024.0 : 0):0.0} KB");
        }
        return 0;
    }

    private static int SetPaused(RecordingStore store, bool paused)
    {
        store.SetPaused(paused);
        Console.WriteLine(paused ? "paused (events are discarded until `wintrail resume`)" : "resumed");
        return 0;
    }

    private static string ResolveId(RecordingStore store, Args a) =>
        a.Positional.FirstOrDefault() ?? store.Latest() ?? throw new ArgumentException($"no recording under {store.RecordingsDir}");

    private static int View(RecordingStore store, Args a)
    {
        var id = ResolveId(store, a);
        var file = store.EventsFile(id);
        if (!File.Exists(file)) throw new ArgumentException($"no such recording: {id}");
        long since = long.Parse(a.Option("--since") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        int budget = int.Parse(a.Option("--budget") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        var lines = ReadShared(file).Where(l => since == 0 || SeqOf(l) > since);
        Console.WriteLine(Wintrail.Render.TextFormat.TextFormatter.RenderJsonl(lines, budget));
        return 0;
    }

    private static int Export(RecordingStore store, Args a)
    {
        var id = ResolveId(store, a);
        var outPath = a.Option("--out") ?? throw new ArgumentException("export needs --out <file>");
        var format = a.Option("--format") ?? "jsonl";
        var file = store.EventsFile(id);
        if (!File.Exists(file)) throw new ArgumentException($"no such recording: {id}");
        if (format == "jsonl")
        {
            File.WriteAllLines(outPath, ReadShared(file));
        }
        else
        {
            var elementsFile = store.ElementsFile(id);
            var elements = File.Exists(elementsFile) ? File.ReadAllText(elementsFile) : null;
            var text = Wintrail.Export.Exporter.Export(
                ReadShared(file), elements, format, a.Option("--case") ?? "window", a.Flag("--include-recorder"));
            File.WriteAllText(outPath, text, new UTF8Encoding(false));
        }
        Console.WriteLine($"exported {id} -> {outPath} ({format})");
        return 0;
    }

    private static int Purge(RecordingStore store, Args a)
    {
        var id = a.Positional.FirstOrDefault();
        if (!a.Flag("--yes"))
        {
            Console.Error.WriteLine(id == null
                ? $"this deletes ALL recordings and the hash key under {store.Root}. Re-run with --yes."
                : $"this deletes recording {id}. Re-run with --yes.");
            return 1;
        }
        int n = store.Purge(id);
        Console.WriteLine($"deleted {n} recording(s)");
        return 0;
    }

    private static int Mcp(string[] args)
    {
        var dir = AppContext.BaseDirectory;
        var exe = Path.Combine(dir, OperatingSystem.IsWindows() ? "wintrail-mcp.exe" : "wintrail-mcp");
        var dll = Path.Combine(dir, "wintrail-mcp.dll");
        ProcessStartInfo psi;
        if (File.Exists(exe)) psi = new ProcessStartInfo(exe);
        else if (File.Exists(dll)) { psi = new ProcessStartInfo("dotnet"); psi.ArgumentList.Add(dll); }
        else { Console.Error.WriteLine($"wintrail-mcp not found next to {dir}; build src/Wintrail.Mcp or run it directly."); return 2; }
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.UseShellExecute = false; // stdio is inherited: the MCP client talks to the server directly
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode;
    }

    private static IEnumerable<string> ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        var text = r.ReadToEnd();
        int end = text.LastIndexOf('\n'); // ignore a half-written last line
        return end < 0 ? [] : text[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static long SeqOf(string line)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(line);
        return doc.RootElement.GetProperty("seq").GetInt64();
    }
}

/// <summary>Minimal argument parser: a command, positionals, --flags and --options with values (repeatable, any order).
/// Everything after `mcp` is passed to the MCP server unchanged; a --home given before `mcp` is forwarded too.</summary>
internal sealed class Args
{
    private static readonly HashSet<string> Flags = ["--read-values", "--yes", "--no-clipboard-text", "--no-paths", "--office-command-bars", "--include-recorder"];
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
