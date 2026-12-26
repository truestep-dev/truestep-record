using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Truestep.Record.Render;
using Truestep.Record.Collector.Recording;

namespace Truestep.Record.Cli;

/// <summary><c>truestep-record report quality</c>: the observation quality report (docs/quality.md), optionally followed by an
/// external command that gets the recording id.</summary>
internal static class ReportCommand
{
    public const string Usage = """
          truestep-record report quality [--recording <id>] [--lang ja|en] [--json] [--then <program>] [--then-arg <arg>]...
                                      observation quality of a recording (default: the latest): inputs on elements without
                                      an automation id, name or path, inputs with no observed effect, effects attributed by
                                      time only, spans with partial events or an unhealthy source, a summary per app.
                                      --then runs <program> (an absolute path, or a name found on PATH; on Windows an
                                      .exe, never .bat / .cmd / .ps1) afterwards with the --then-args and the recording id
                                      as arguments (no shell; environment TRUESTEP_RECORD_HOME and TRUESTEP_RECORD_RECORDING). docs/quality.md
        """;

    public static int Run(RecordingStore store, Args a) => Run(store, a, Console.Out);

    internal static int Run(RecordingStore store, Args a, TextWriter output)
    {
        var what = a.Positional.FirstOrDefault() ?? throw new ArgumentException("report needs a kind: truestep-record report quality");
        if (what != "quality") throw new ArgumentException($"unknown report: {what} (quality)");
        var program = a.Option("--then") is { } then ? ResolveProgram(then) : null; // refused before anything is read or printed
        var lang = a.Option("--lang") ?? (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? "ja" : "en");
        var id = a.Option("--recording") ?? a.Positional.Skip(1).FirstOrDefault() ?? store.Latest()
            ?? throw new ArgumentException($"no recording under {store.Root}");
        if (!store.Reader.Exists(id)) throw new ArgumentException($"no such recording: {id}");
        var events = store.Reader.ReadEvents(id);
        Quality.QualityResult result;
        try { result = Quality.QualityReport.Build(id, events.Lines, store.Reader.ReadElementsJson(id), lang, events.Unreadable); }
        catch (ArgumentException ex) { throw new ArgumentException($"report: {ex.Message}", ex); }
        output.WriteLine(a.Flag("--json") ? result.Json : result.Text);
        if (program == null) return 0;
        output.Flush();
        return RunThen(ThenStartInfo(program, a.All("--then-arg"), id, store.Root));
    }

    /// <summary>Script types that Windows runs through an interpreter (cmd.exe, PowerShell, Windows Script Host), which
    /// parses the arguments again: refused everywhere.</summary>
    private static readonly HashSet<string> Scripts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msc", ".lnk", ".url", ".hta", ".scr", ".pif",
    };

    /// <summary>A well-formed option whose value was refused (a --then program that is not allowed): only the reason
    /// is printed, not the whole usage.</summary>
    internal sealed class RefusedArgumentException(string message) : ArgumentException(message);

    /// <summary>The full path of the --then program: an absolute path as given, or a bare name looked up in
    /// <paramref name="pathEnv"/> (PATH; on Windows with ".exe" added when the name has no extension). Relative paths,
    /// missing files and scripts (.bat, .cmd, .ps1, ...; on Windows anything but .exe) are usage errors.</summary>
    internal static string ResolveProgram(string program, string? pathEnv = null, bool? windows = null)
    {
        bool win = windows ?? OperatingSystem.IsWindows();
        string? full = null;
        if (Path.IsPathFullyQualified(program)) full = program;
        else if (program.Length == 0 || program.IndexOfAny(['/', '\\']) >= 0)
            throw new RefusedArgumentException($"--then needs an absolute path or a program name on PATH, not a relative path ({program})");
        else
        {
            var name = win && Path.GetExtension(program).Length == 0 ? program + ".exe" : program;
            foreach (var dir in (pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Path.IsPathFullyQualified(dir)) continue; // never the current directory
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) { full = candidate; break; }
            }
            if (full == null) throw new RefusedArgumentException($"--then: {program} was not found on PATH");
        }
        if (!File.Exists(full)) throw new RefusedArgumentException($"--then: {full} does not exist");
        var ext = Path.GetExtension(full);
        if (Scripts.Contains(ext) || (win && !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new RefusedArgumentException($"--then runs programs only{(win ? " (.exe)" : "")}, not scripts such as .bat, .cmd or .ps1, whose interpreter would parse the arguments again ({full})");
        return full;
    }

    /// <summary>The hook's process: <paramref name="program"/> with the fixed arguments, then the recording id, each as its
    /// own argv entry (<see cref="ProcessStartInfo.ArgumentList"/>; no shell, nothing is interpolated). Standard streams
    /// are inherited.</summary>
    internal static ProcessStartInfo ThenStartInfo(string program, IEnumerable<string> args, string recordingId, string home)
    {
        var psi = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add(recordingId);
        psi.Environment["TRUESTEP_RECORD_HOME"] = home;
        psi.Environment["TRUESTEP_RECORD_RECORDING"] = recordingId;
        return psi;
    }

    /// <summary>Runs the hook and returns its exit code (1 when it cannot be started).</summary>
    private static int RunThen(ProcessStartInfo psi)
    {
        try
        {
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception ex)
        {
            Console.Error.WriteLine($"truestep-record: --then {psi.FileName} could not be started ({ex.Message})");
            return 1;
        }
    }
}
