using System.Globalization;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Render;

namespace Truestep.Record.Cli;

/// <summary><c>truestep-record lineage</c>: where a value came from (docs/lineage.md), from the recording only.</summary>
internal static class LineageCommand
{
    public const string Usage = """
          truestep-record lineage (--excel "Book!Sheet!B3" | --seq <n> | --ref <eNN>) [--lang ja|en] [--json] [--recording <id>]
                                      where a value came from: the paste, the copy, the AI answer and prompt, the screen
                                      capture... each step marked certain / inferred / unknown (docs/lineage.md).
        """;

    public static int Run(RecordingStore store, Args a)
    {
        var lang = a.Option("--lang") ?? (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? "ja" : "en");
        var id = a.Option("--recording") ?? a.Positional.FirstOrDefault() ?? store.Latest() ?? throw new ArgumentException($"no recording under {store.Root}");
        if (!store.Reader.Exists(id)) throw new ArgumentException($"no such recording: {id}");
        long? seq = a.Option("--seq") != null ? Program.Whole(a, "--seq", 0, min: 1, max: long.MaxValue) : null;
        var excel = a.Option("--excel");
        var element = a.Option("--ref");
        if (new[] { excel != null, seq != null, element != null }.Count(x => x) != 1)
            throw new ArgumentException("lineage: give exactly one of --excel, --seq, --ref");
        var events = store.Reader.ReadEvents(id);
        var result = Lineage.LineageQuery.Run(events.Lines, excel, seq, element, lang, a.Flag("--json"));
        if (!result.Ok)
        {
            Console.Error.WriteLine($"lineage: {result.Text}");
            return 1;
        }
        Console.WriteLine(result.Text.TrimEnd());
        if (events.Unreadable > 0) Console.Error.WriteLine($"warning: {events.Unreadable} stored events could not be read");
        return 0;
    }
}
