using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Truestep.Record.Store.Tests;

/// <summary>A store that cannot be written (disk full, locked, key trouble) must not flood the log or stall the
/// recorder: events stay buffered, writes back off exponentially, and the writer reports itself degraded.</summary>
public class StoreWriterFailureTests
{
    private const string Id = Repo.SampleId;

    public static TheoryData<string> Failures => ["sqlite", "io", "crypto", "access"];

    private static Exception Failure(string kind) => kind switch
    {
        "sqlite" => new SqliteException("database or disk is full", 13),
        "io" => new IOException("disk full"),
        "crypto" => new CryptographicException("key unavailable"),
        _ => new UnauthorizedAccessException("denied"),
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void FailingWritesBackOffLogRarelyAndRecover(string kind)
    {
        using var root = new TempRoot();
        var lines = Repo.SampleLines().ToList();
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
        var logs = new List<string>();
        bool failing = false;
        int attempts = 0;
        var options = new StoreWriterOptions
        {
            Clock = () => now, Log = logs.Add, RetryDelay = TimeSpan.FromSeconds(1), MaxRetryDelay = TimeSpan.FromSeconds(60),
            FailureLogInterval = TimeSpan.FromMinutes(5),
            BeforeWrite = () => { attempts++; if (failing) throw Failure(kind); },
        };
        var reader = root.Reader();
        using (var w = StoreWriter.Open(root.Path, root.Keys, Id, options))
        {
            failing = true;
            attempts = 0;
            // an hour of ticks (4 a second) while the disk is failing
            int i = 0;
            for (int tick = 0; tick < 4 * 3600; tick++, now = now.AddMilliseconds(250))
            {
                if (tick % 300 == 0 && i < lines.Count) w.Add(lines[i++]);
                w.Commit();
            }
            Assert.True(w.Degraded);
            Assert.NotNull(w.LastError);
            Assert.InRange(attempts, 60, 75);       // 1, 2, 4 … 60 s apart: ~65 attempts, not 14 400
            Assert.InRange(logs.Count, 12, 14);     // one line per 5 minutes, not one per tick
            Assert.Contains("more failures since the last report", logs[^1], StringComparison.Ordinal);
            Assert.Empty(reader.ReadEvents(Id).Lines);

            failing = false;
            now = now.AddMinutes(2);
            w.Commit();
            Assert.False(w.Degraded);
            Assert.Null(w.LastError);
            Assert.Contains(logs, l => l.Contains("writing again", StringComparison.Ordinal));
            Assert.Equal(lines.Take(i), reader.ReadEvents(Id).Lines); // nothing lost
        }
    }

    [Fact]
    public void BufferedEventsBeyondTheCapAreDroppedOldestFirst()
    {
        using var root = new TempRoot();
        var lines = Repo.SampleLines().ToList();
        bool failing = true;
        var w = StoreWriter.Open(root.Path, root.Keys, Id, new StoreWriterOptions
        {
            MaxBuffered = 10, RetryDelay = TimeSpan.Zero, BeforeWrite = () => { if (failing) throw new IOException("disk full"); },
        });
        foreach (var l in lines.Take(25)) w.Add(l);
        w.Commit();
        Assert.Equal(15, w.Dropped);
        failing = false;
        w.Dispose();
        Assert.Equal(lines.Skip(15).Take(10), root.Reader().ReadEvents(Id).Lines);
    }
}
