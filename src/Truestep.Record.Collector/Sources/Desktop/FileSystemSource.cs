using System.Threading.Channels;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>Which file-system notifications are worth an event.</summary>
public static class FileRules
{
    /// <summary>Office lock files (~$…), temp files and partial downloads.</summary>
    public static bool IsTemporary(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return name.StartsWith("~$", StringComparison.Ordinal)
               || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
               || (name.StartsWith('~') && name.EndsWith(".TMP", StringComparison.OrdinalIgnoreCase))
               || IsOfficeTempName(name);
    }

    /// <summary>Office saves through a temp file named with 8 hex digits and no extension ("8FA87100"), then renames it
    /// to the real name.</summary>
    private static bool IsOfficeTempName(string name) =>
        name.Length == 8 && name.All(char.IsAsciiHexDigit);

    /// <summary>
    /// Temporary files are not reported, except a rename to a real name (a finished download: x.crdownload → x.pdf;
    /// Office saving through a temp file). Changes of directories are not reported (they follow every change inside).
    /// </summary>
    public static bool Report(string verb, string path, string? oldPath, bool isDirectory) => verb switch
    {
        "file_renamed" => !IsTemporary(path),
        "file_changed" => !isDirectory && !IsTemporary(path),
        _ => !IsTemporary(path),
    };

    public static RawEvent Event(DateTimeOffset t, string verb, string path, string? oldPath, long? size) =>
        new(SourceNames.FileSystem, t, verb, new RawSubject("File") { Name = Path.GetFileName(path), Path = path })
        {
            Payload = DesktopEvents.FilePayload(oldPath, size),
        };
}

/// <summary>
/// File created / changed / deleted / renamed in the folders the user allowed (<c>--folder</c>), with
/// <c>FileSystemWatcher</c> (thread-pool callbacks that only enqueue). Works on any platform. Repeated changes of one
/// file are coalesced by the fusion stage.
/// </summary>
public sealed class FileSystemSource(DesktopOptions options, Func<DateTimeOffset>? clock = null) : ISource
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.Now);
    public string Name => SourceNames.FileSystem;
    public SourceHealth Health { get; } = new();
    private long _overflows, _events;

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        var folders = options.Folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (folders.Count == 0)
        {
            // no folder chosen = turned off by the user; chosen folders that do not exist = cannot see
            Health.State = options.Folders.Count == 0 ? HealthState.Disabled : HealthState.Unavailable;
            Health.Detail = options.Folders.Count == 0 ? "no folder allowed (--folder)" : "allowed folders not found";
            return;
        }
        var watchers = new List<FileSystemWatcher>();
        try
        {
            foreach (var d in folders)
            {
                var w = new FileSystemWatcher(d)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                watchers.Add(w);
                w.Created += (_, e) => On(output, "file_created", e.FullPath, null);
                w.Changed += (_, e) => On(output, "file_changed", e.FullPath, null);
                w.Deleted += (_, e) => On(output, "file_deleted", e.FullPath, null);
                w.Renamed += (_, e) => On(output, "file_renamed", e.FullPath, e.OldFullPath);
                w.Error += (_, e) =>
                {
                    Interlocked.Increment(ref _overflows);
                    Health.RecordError($"{e.GetException().GetType().Name} (events lost; buffer overflow?)");
                };
                w.EnableRaisingEvents = true;
            }
            Health.Detail = $"watching {folders.Count} folder(s)";
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            foreach (var w in watchers) { w.EnableRaisingEvents = false; w.Dispose(); }
            Health.Detail = $"events={Interlocked.Read(ref _events)} overflows={Interlocked.Read(ref _overflows)}";
        }
    }

    private void On(ChannelWriter<RawEvent> output, string verb, string path, string? oldPath)
    {
        try
        {
            bool dir = Directory.Exists(path);
            if (!FileRules.Report(verb, path, oldPath, dir)) return;
            long? size = null;
            if (!dir && verb != "file_deleted")
            {
                var fi = new FileInfo(path);
                if (fi.Exists) size = fi.Length;
            }
            var t = _clock();
            Health.LastEventAt = t;
            Interlocked.Increment(ref _events);
            output.TryWrite(FileRules.Event(t, verb, path, oldPath, size));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Health.RecordError(ex.Message); }
    }
}
