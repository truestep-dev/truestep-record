using Microsoft.Data.Sqlite;
using Xunit;

namespace Truestep.Record.Store.Tests;

/// <summary>A [Fact] that only runs on Windows (skipped elsewhere, e.g. on Linux CI).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "requires Windows";
    }
}

internal static class Repo
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "global.json"))) return d.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    public const string SampleId = "rec-20261201-090000-7f3a";
    public static string[] SampleLines() => File.ReadAllLines(Path.Combine(Root, "samples", "events-sample.jsonl"));
    public static string SampleElements() => File.ReadAllText(Path.Combine(Root, "samples", "elements-sample.json"));
}

/// <summary>A temporary data directory with the (unprotected) test key provider, which behaves the same on every OS.</summary>
public sealed class TempRoot : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "truestep-record-store-test-" + Guid.NewGuid().ToString("N"));
    public IDataKeyProvider Keys { get; }

    public TempRoot()
    {
        Directory.CreateDirectory(Path);
        Keys = new InsecureTestKeyProvider(System.IO.Path.Combine(Path, InsecureTestKeyProvider.FileName));
    }

    public EventStore Open() => EventStore.OpenOrCreate(Path, Keys);
    public RecordingReader Reader() => new(Path, Keys);

    /// <summary>A plain connection for looking at (or tampering with) the database behind the store's back.</summary>
    public SqliteConnection Raw()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = StoreLayout.Database(Path), Pooling = false }.ToString());
        c.Open();
        return c;
    }

    public void WriteLegacy(string id, IEnumerable<string> lines, string? elements = null)
    {
        Directory.CreateDirectory(StoreLayout.LegacyRecordingDir(Path, id));
        File.WriteAllText(StoreLayout.LegacyEventsFile(Path, id), string.Concat(lines.Select(l => l + "\n")));
        if (elements != null) File.WriteAllText(StoreLayout.LegacyElementsFile(Path, id), elements);
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }
}
