using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Wintrail.Render;
using Wintrail.Collector.Recording;

namespace Wintrail.Cli;

/// <summary><c>wintrail report quality</c>: the observation quality report (docs/quality.md), optionally followed by an
/// external command that gets the recording id.</summary>
internal static class ReportCommand
{
    public const string Usage = """
          wintrail report quality [--recording <id>] [--lang ja|en] [--json] [--then <program>] [--then-arg <arg>]...
                                      observation quality of a recording (default: the latest): inputs on elements without
                                      an automation id, name or path, inputs with no observed effect, effects attributed by
                                      time only, spans with partial events or an unhealthy source, a summary per app.
                                      --then runs <program> afterwards with the --then-args and the recording id as
                                      arguments (no shell; environment WINTRAIL_HOME and WINTRAIL_RECORDING). docs/quality.md
        """;

    public static int Run(RecordingStore store, Args a) => Run(store, a, Console.Out);

    internal static int Run(RecordingStore store, Args a, TextWriter output)
    {
        var what = a.Positional.FirstOrDefault() ?? throw new ArgumentException("report needs a kind: wintrail report quality");
        if (what != "quality") throw new ArgumentException($"unknown report: {what} (quality)");
        var lang = a.Option("--lang") ?? (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? "ja" : "en");
        var id = a.Option("--recording") ?? a.Positional.Skip(1).FirstOrDefault() ?? store.Latest()
            ?? throw new ArgumentException($"no recording under {store.Root}");
        if (!store.Reader.Exists(id)) throw new ArgumentException($"no such recording: {id}");
        var events = store.Reader.ReadEvents(id);
        Quality.QualityResult result;
        try { result = Quality.QualityReport.Build(id, events.Lines, store.Reader.ReadElementsJson(id), lang, events.Unreadable); }
        catch (ArgumentException ex) { throw new ArgumentException($"report: {ex.Message}", ex); }
        output.WriteLine(a.Flag("--json") ? result.Json : result.Text);
        if (a.Option("--then") is not { } program) return 0;
        output.Flush();
        return RunThen(ThenStartInfo(program, a.All("--then-arg"), id, store.Root));
    }

    /// <summary>The hook's process: <paramref name="program"/> with the fixed arguments, then the recording id, each as its
    /// own argv entry (<see cref="ProcessStartInfo.ArgumentList"/>; no shell, nothing is interpolated). Standard streams
    /// are inherited.</summary>
    internal static ProcessStartInfo ThenStartInfo(string program, IEnumerable<string> args, string recordingId, string home)
    {
        var psi = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add(recordingId);
        psi.Environment["WINTRAIL_HOME"] = home;
        psi.Environment["WINTRAIL_RECORDING"] = recordingId;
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
            Console.Error.WriteLine($"wintrail: --then {psi.FileName} could not be started ({ex.Message})");
            return 1;
        }
    }
}
