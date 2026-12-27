using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.FSharp.Collections;
using Truestep.Record.Schema;
using Xunit;

namespace Truestep.Record.Store.Tests;

public class StoreRoundTripTests
{
    private const string Id = Repo.SampleId;

    [Fact]
    public void AppendedEventsReadBackByteForByte()
    {
        using var root = new TempRoot();
        var lines = Repo.SampleLines();
        var rows = lines.Select(EventRow.Parse).ToList();
        using (var s = root.Open())
        {
            Assert.Equal(53, s.Append(Id, rows));
            Assert.Equal(0, s.Append(Id, rows)); // a seq that is stored already is skipped
        }

        var reader = root.Reader();
        var all = reader.ReadEvents(Id);
        Assert.Equal(lines, all.Lines);
        Assert.Equal(0, all.Unreadable);
        Assert.Equal(lines.Skip(30), reader.ReadEvents(Id, afterSeq: 30).Lines);
        Assert.Equal(53, reader.LastSeq(Id));
        Assert.True(reader.Exists(Id));
        Assert.False(reader.Exists("rec-nope"));
        Assert.Empty(reader.ReadEvents("rec-nope").Lines);

        var info = Assert.Single(reader.List());
        Assert.Equal((Id, "store", 53L), (info.Id, info.Origin, info.Events));
        Assert.Equal(TimeSpan.FromHours(9), info.First!.Value.Offset); // the event's own offset, not the machine's
        Assert.Equal("2026-12-01 09:00 .. 10:05", $"{info.First:yyyy-MM-dd HH:mm} .. {info.Last:HH:mm}");
        Assert.True(info.Bytes > lines.Sum(l => l.Length)); // ciphertext + nonce + tag per row
    }

    [Fact]
    public void QueryColumnsAreClearTextButNoScreenTextIsOnDisk()
    {
        using var root = new TempRoot();
        using (var s = root.Open()) s.Append(Id, Repo.SampleLines().Select(EventRow.Parse).ToList());

        using (var db = root.Raw())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", cmd.ExecuteScalar());
            cmd.CommandText = "PRAGMA auto_vacuum";
            Assert.Equal(2L, cmd.ExecuteScalar()); // incremental
            cmd.CommandText = "SELECT verb, actor, app_exe, subject_ref, caused_by, t FROM events WHERE recording_id = $r AND seq = 3";
            cmd.Parameters.AddWithValue("$r", Id);
            using var rd = cmd.ExecuteReader();
            Assert.True(rd.Read());
            Assert.Equal(("foreground", "app", "EXCEL.EXE", "w3"), (rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.GetString(3)));
            Assert.True(rd.IsDBNull(4));
            Assert.Equal(DateTimeOffset.Parse("2026-12-01T09:00:01.2+09:00", CultureInfo.InvariantCulture).ToUnixTimeMilliseconds(), rd.GetInt64(5));
        }

        // window titles, file paths and dialog texts only exist inside the encrypted body
        foreach (var file in Directory.GetFiles(root.Path))
        {
            var bytes = File.ReadAllBytes(file);
            foreach (var secret in new[] { "invoice-2026-12", "Do you want to save" })
                Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0, $"{secret} in clear text in {Path.GetFileName(file)}");
        }
    }

    [Fact]
    public void ElementTableRoundTrip()
    {
        using var root = new TempRoot();
        var table = Json.deserialize<ElementTable>(Repo.SampleElements());
        using (var s = root.Open())
        {
            s.Append(Id, Repo.SampleLines().Select(EventRow.Parse).ToList());
            var rows = table.elements.Select(e => new ElementRow(e.@ref, e.firstSeq, e.lastSeq, Json.serialize(e))).ToList();
            s.SaveElements(Id, rows, DateTimeOffset.Now);
            s.SaveElements(Id, rows, DateTimeOffset.Now); // replaces, never duplicates
        }
        var json = root.Reader().ReadElementsJson(Id);
        Assert.NotNull(json);
        Assert.Equal(table, Json.deserialize<ElementTable>(json!));
        Assert.Null(root.Reader().ReadElementsJson("rec-nope"));
    }

    [Fact]
    public void TheWriterBatchesUntilCommitAndMarksTheRecordingStopped()
    {
        using var root = new TempRoot();
        var lines = Repo.SampleLines();
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
        var logs = new List<string>();
        var reader = root.Reader();
        using (var w = StoreWriter.Open(root.Path, root.Keys, Id, new StoreWriterOptions { MaxBatch = 10, Clock = () => now, Log = logs.Add }))
        {
            foreach (var l in lines.Take(5)) w.Add(l);
            Assert.Empty(reader.ReadEvents(Id).Lines);    // buffered on the writer thread, nothing written yet
            w.Commit();
            Assert.Equal(5, reader.ReadEvents(Id).Lines.Count);
            foreach (var l in lines.Skip(5).Take(10)) w.Add(l);
            Assert.Equal(15, reader.ReadEvents(Id).Lines.Count); // a full batch is committed without waiting for the tick
            w.Add("{\"not\":\"an event\"}");
            Assert.Equal(1, w.Dropped);
            foreach (var l in lines.Skip(15)) w.Add(l);
            Assert.Null(reader.List().Single().StoppedAt);
        }
        Assert.Equal(lines, reader.ReadEvents(Id).Lines);
        Assert.NotNull(reader.List().Single().StoppedAt);
        Assert.Contains(logs, l => l.Contains("not stored", StringComparison.Ordinal));
    }
}

public class RetentionTests
{
    private static readonly DateTimeOffset Sample = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));

    private static List<EventRow> Rows(DateTimeOffset? at = null) =>
        Repo.SampleLines().Select(EventRow.Parse).Select(r => at is { } t ? r with { T = t.AddSeconds(r.Seq) } : r).ToList();

    [Fact]
    public void OldEventsAndTheirRecordingsArePrunedButTheActiveRecordingIsKept()
    {
        using var root = new TempRoot();
        var now = Sample.AddDays(31);
        using var s = root.Open();
        s.Append("rec-old", Rows());
        s.SaveElements("rec-old", [new ElementRow("e1", 1, 2, "{}")], Sample);
        s.EndRecording("rec-old", Sample.AddHours(1));
        s.Append("rec-new", Rows(now.AddDays(-1)));
        s.BeginRecording("rec-active", now.AddDays(-40)); // the recorder's own recording, no events yet

        var r = s.Prune(new RetentionPolicy(RetainDays: 30, MaxBytes: 0), now, keepRecordingId: "rec-active");
        Assert.Equal(53, r.EventsDeleted);
        Assert.Equal(1, r.RecordingsDeleted);
        Assert.Equal(["rec-active", "rec-new"], s.Recordings().Select(x => x.Id));
        Assert.Empty(s.ReadElements("rec-old").Lines);
        Assert.Equal(53, s.ReadEvents("rec-new").Lines.Count);
    }

    /// <summary>Value-bearing events inside a value permission window (values_on .. values_off) are kept for
    /// ValueRetainDays only; the markers and everything outside the window stay.</summary>
    [Fact]
    public void ValuesRecordedDuringAPermissionHaveAShorterRetention()
    {
        using var root = new TempRoot();
        using var s = root.Open();
        LegacyUntil(root, Sample.AddDays(1)); // these rows were written before the has_values flag existed
        var rows = Rows().Select(r => r.Seq switch
        {
            11 => r with { Verb = "values_on", SubjectRef = "v-a" },
            21 => r with { Verb = "values_off", SubjectRef = "v-a" },
            _ => r,
        }).ToList();
        s.Append("rec-v", rows);
        Assert.Equal(0, s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(6)).EventsDeleted);
        var r = s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(8));
        Assert.Equal(1, r.EventsDeleted); // seq 20 (a value as text); not 13 (masked) or 14 (not read), not 5-7, 38-40 (outside)
        var left = s.ReadEvents("rec-v").Lines.Select(EventRow.Parse).Select(x => x.Seq).ToHashSet();
        Assert.Contains(13L, left);
        Assert.Contains(14L, left);
        Assert.DoesNotContain(20L, left);
        Assert.Contains(11L, left);
        Assert.Contains(5L, left);
        Assert.Contains(38L, left);
        Assert.Equal(0, s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 0), Sample.AddDays(9)).EventsDeleted);
    }

    /// <summary>Review major 2: a renewal writes the old window's values_off after the new values_on; windows are paired
    /// by id, so the values of the new window still get the short retention.</summary>
    [Fact]
    public void ARenewedWindowIsPairedByIdAndACrashLeftoverCountsForAnHour()
    {
        using var root = new TempRoot();
        using var s = root.Open();
        LegacyUntil(root, Sample.AddDays(1));
        s.Append("rec-r", Rows().Select(r => r.Seq switch
        {
            11 => r with { Verb = "values_on", SubjectRef = "v-a" },
            12 => r with { Verb = "values_on", SubjectRef = "v-b" },   // renewal granted
            17 => r with { Verb = "values_off", SubjectRef = "v-a" },  // the old window's end, written later
            25 => r with { Verb = "values_off", SubjectRef = "v-b" },
            _ => r,
        }).ToList());
        s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(8));
        var left = s.ReadEvents("rec-r").Lines.Select(EventRow.Parse).Select(x => x.Seq).ToHashSet();
        Assert.DoesNotContain(20L, left);                              // inside v-b, after v-a's late off
        Assert.Contains(13L, left);                                    // masked: not window data
        Assert.Contains(38L, left);                                    // outside both
        Assert.Contains(17L, left);                                    // markers stay

        s.Append("rec-c", Rows().Select(r => r.Seq == 11 ? r with { Verb = "values_on", SubjectRef = "v-c" } : r).ToList());
        s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(8));
        var crashed = s.ReadEvents("rec-c").Lines.Select(EventRow.Parse).Select(x => x.Seq).ToHashSet();
        Assert.DoesNotContain(45L, crashed);                           // no values_off: up to 60 min after the on
        Assert.Contains(11L, crashed);
        Assert.Contains(5L, crashed);
    }

    /// <summary>when a window's values_on is gone, its values_off still bounds it with the start it
    /// carries (payload.since).</summary>
    [Fact]
    public void AnOffWhoseOnWasPrunedStillBoundsItsWindow()
    {
        using var root = new TempRoot();
        using var s = root.Open();
        LegacyUntil(root, Sample.AddDays(1));
        var rows = Rows();
        var start = rows.First(r => r.Seq == 12).T;
        var since = start.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        s.Append("rec-o", rows.Select(r => r.Seq == 21
            ? r with { Verb = "values_off", SubjectRef = "v-z", Json = "{\"payload\":{\"kind\":\"Recording\",\"state\":\"Stopped\",\"reason\":\"expired\",\"since\":\"" + since + "\"}}" }
            : r).ToList());
        s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(8));
        var left = s.ReadEvents("rec-o").Lines.Select(l => EventRow.TrySeq(l) ?? 21).ToHashSet();
        Assert.DoesNotContain(20L, left);
        Assert.Contains(5L, left);
        Assert.Contains(38L, left);
    }

    /// <summary>everything kept only because of the value window — browser alerts, validation and dialog
    /// texts, content names, element names — goes after the value retention: value-only verbs are deleted, other events
    /// and element entries are redacted in place.</summary>
    [Fact]
    public void WindowDataIsRedactedOrDeletedAfterTheValueRetention()
    {
        using var root = new TempRoot();
        using var s = root.Open();
        string Ev(long seq, string verb, string rest) =>
            "{\"schemaVersion\":\"0.2\",\"seq\":" + seq + ",\"t\":\"2026-12-01T09:00:0" + seq + "+09:00\",\"session\":\"rec-w\",\"source\":[\"Browser\"],"
            + "\"app\":{\"pid\":1,\"exe\":\"msedge.exe\"}," + rest + ",\"verb\":\"" + verb + "\"}";
        var rows = new[]
        {
            EventRow.Parse(Ev(1, "value_change", "\"subject\":{\"kind\":\"Element\",\"ref\":\"e1\",\"name\":\"金額\"},\"after\":{\"kind\":\"Text\",\"text\":\"128000\"}")) with { HasValues = true },
            EventRow.Parse(Ev(2, "alert_show", "\"subject\":{\"kind\":\"Element\",\"ref\":\"e2\"},\"after\":{\"kind\":\"Text\",\"text\":\"上限を超えています\"}")) with { HasValues = true },
            EventRow.Parse(Ev(3, "click", "\"subject\":{\"kind\":\"Element\",\"ref\":\"e3\",\"name\":\"山田様の注文\",\"path\":\"/Group/Hyperlink[@Name='山田様の注文']\"}")) with { HasValues = true },
            EventRow.Parse(Ev(4, "dialog_open", "\"subject\":{\"kind\":\"Dialog\",\"ref\":\"d1\",\"name\":\"confirm\"},\"payload\":{\"kind\":\"Dialog\",\"title\":\"confirm\",\"buttons\":[\"OK\"],\"text\":[\"注文 42 を削除しますか\"]}")) with { HasValues = true },
            EventRow.Parse(Ev(5, "click", "\"subject\":{\"kind\":\"Element\",\"ref\":\"e4\",\"name\":\"保存\"}")),
        };
        s.Append("rec-w", rows);
        s.SaveElements("rec-w", [new ElementRow("e3", 3, 3, "{\"ref\":\"e3\",\"descriptor\":{\"name\":\"山田様の注文\",\"path\":[{\"controlType\":\"Hyperlink\",\"name\":\"山田様の注文\"}],\"topLevel\":{\"exe\":\"msedge.exe\"}}}") { HasValues = true },
                                new ElementRow("e4", 5, 5, "{\"ref\":\"e4\",\"descriptor\":{\"name\":\"保存\",\"topLevel\":{\"exe\":\"msedge.exe\"}}}")], Sample);
        Assert.Equal(0, s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(6)).EventsDeleted);
        var r = s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(8));
        Assert.Equal(1, r.EventsDeleted);                               // the value change
        var text = string.Join("\n", s.ReadEvents("rec-w").Lines);
        foreach (var gone in new[] { "128000", "上限を超えています", "山田様の注文", "注文 42" }) Assert.DoesNotContain(gone, text);
        Assert.Contains("\"alert_show\"", text);                        // the facts stay
        Assert.Contains("保存", text);                                   // unflagged rows are untouched
        var names = s.ReadElements("rec-w").Lines.Select(l => System.Text.Json.Nodes.JsonNode.Parse(l)!)
            .ToDictionary(n => (string)n["ref"]!, n => (string?)n["descriptor"]!["name"]);
        Assert.Null(names["e3"]);
        Assert.Equal("保存", names["e4"]);
        using var raw = root.Raw();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM events WHERE has_values = 1";
        Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
    }

    /// <summary>Pretends the store got the has_values flag at <paramref name="at"/>: older rows are "legacy".</summary>
    private static void LegacyUntil(TempRoot root, DateTimeOffset at)
    {
        using var raw = root.Raw();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "UPDATE meta SET value = $v WHERE key = 'values_flag_since'";
        cmd.Parameters.AddWithValue("$v", at.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    /// <summary>Prune-minors 6: the marker pass is for rows written before the flag existed only, and never takes
    /// masked values or values of --allow-values applications.</summary>
    [Fact]
    public void TheMarkerPassSparesNewRowsMaskedValuesAndAllowValuesApps()
    {
        using var root = new TempRoot();
        using var s = root.Open();
        var rows = Rows().Select(r => r.Seq switch
        {
            11 => r with { Verb = "values_on", SubjectRef = "v-a" },
            21 => r with { Verb = "values_off", SubjectRef = "v-a" },
            _ => r,
        }).ToList();
        LegacyUntil(root, Sample.AddDays(-1)); // pin the flag before Sample instead of relying on the real clock
        s.Append("rec-n", rows);
        // written after the flag existed: untouched by the marker pass
        Assert.Equal(0, s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(8)).EventsDeleted);
        LegacyUntil(root, Sample.AddDays(1));
        var allow = new RetentionPolicy(30, 0, ValueRetainDays: 7) { AllowValuesApps = "SampleOrderApp.exe" };
        Assert.Equal(0, s.Prune(allow, Sample.AddDays(8)).EventsDeleted); // #20 is SampleOrderApp's: kept
        Assert.Equal(1, s.Prune(new RetentionPolicy(30, 0, ValueRetainDays: 7), Sample.AddDays(8)).EventsDeleted);
    }

    /// <summary>Prune-minors 5: a second open (another process) after the column exists changes nothing.</summary>
    [Fact]
    public void TheFlagMigrationIsIdempotent()
    {
        using var root = new TempRoot();
        string? first;
        using (var s = root.Open()) first = Meta(root);
        using (var again = root.Open()) Assert.Equal(first, Meta(root));
        static string? Meta(TempRoot r)
        {
            using var raw = r.Raw();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key = 'values_flag_since'";
            return cmd.ExecuteScalar() as string;
        }
        Assert.NotNull(first);
    }

    [Fact]
    public void FeedbackIsEncryptedReadBackAndPrunedWithTheEvents()
    {
        using var root = new TempRoot();
        Assert.Empty(FeedbackLog.Read(root.Path, root.Keys).Lines);
        var entry = new ContextFeedback
        {
            At = Sample, Template = "error", Lang = "ja", Minutes = 15, Excluded = ["apps", "recent.12"], Edited = true,
            GeneratedChars = 1000, FinalChars = 900, SectionsEdited = ["recent"], Goal = "秘密のゴール",
        };
        FeedbackLog.Add(root.Path, root.Keys, entry);
        var lines = FeedbackLog.Read(root.Path, root.Keys).Lines;
        var json = System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(lines))!;
        Assert.Equal("秘密のゴール", (string)json["goal"]!);
        Assert.Equal(2, json["excluded"]!.AsArray().Count);
        using (var raw = root.Raw())
        using (var cmd = raw.CreateCommand())
        {
            cmd.CommandText = "SELECT body FROM feedback";
            var body = (byte[])cmd.ExecuteScalar()!;
            Assert.DoesNotContain("recent.12", System.Text.Encoding.UTF8.GetString(body)); // encrypted at rest
        }
        using (var s = root.Open()) s.Prune(new RetentionPolicy(30, 0), Sample.AddDays(31));
        Assert.Empty(FeedbackLog.Read(root.Path, root.Keys).Lines);
    }

    [Fact]
    public void StatsCountEventsSinceAPointInTimeWithoutTheKey()
    {
        using var root = new TempRoot();
        Assert.Equal(new StoreStats(0, 0), StoreStats.Read(root.Path, root.Keys, Sample));
        using (var s = root.Open())
        {
            s.Append("rec-a", Rows(Sample.AddDays(-1)));
            s.Append("rec-b", Rows(Sample));
        }
        var stats = StoreStats.Read(root.Path, root.Keys, Sample);
        Assert.Equal(53, stats.EventsSince);
        Assert.True(stats.Bytes > 0);
        Assert.Equal(106, StoreStats.Read(root.Path, root.Keys, Sample.AddDays(-2)).EventsSince);
    }

    [Fact]
    public void ElementsWhoseEventsWerePrunedGoToo()
    {
        using var root = new TempRoot();
        var now = Sample.AddDays(31);
        using var s = root.Open();
        var rows = Rows();
        s.Append("rec-x", [.. rows.Take(10), .. rows.Skip(10).Select(r => r with { T = now })]); // seq 1-10 are old
        s.SaveElements("rec-x", [new ElementRow("e1", 2, 5, "{}"), new ElementRow("e2", 4, 20, "{}")], Sample);
        s.Prune(new RetentionPolicy(30, 0), now);
        Assert.Equal(43, s.ReadEvents("rec-x").Lines.Count);
        Assert.Single(s.ReadElements("rec-x").Lines); // e2 still has events after seq 10
    }

    [Fact]
    public void TheSizeCapDeletesTheOldestEventsFirst()
    {
        using var root = new TempRoot();
        using var s = root.Open();
        var padding = new string('x', 1000);
        var rows = Enumerable.Range(1, 4000)
            .Select(i => new EventRow(i, Sample.AddSeconds(i), "key", "user", "EXCEL.EXE", "e1", null, $"{{\"seq\":{i},\"pad\":\"{padding}\"}}"))
            .ToList();
        foreach (var chunk in rows.Chunk(500)) s.Append("rec-big", chunk);
        long cap = 1024 * 1024;
        Assert.True(s.UsedBytes() > 3 * cap);

        var r = s.Prune(new RetentionPolicy(RetainDays: 0, MaxBytes: cap), Sample.AddDays(1));
        Assert.True(r.BytesAfter <= cap, $"{r.BytesAfter} > {cap}");
        Assert.True(r.EventsDeleted > 2000);
        var left = s.ReadEvents("rec-big").Lines.Select(l => EventRow.TrySeq(l)!.Value).ToList();
        Assert.Equal(4000, left[^1]);                           // the newest survive
        Assert.Equal(Enumerable.Range((int)left[0], left.Count).Select(i => (long)i), left); // a contiguous tail
        Assert.True(new FileInfo(StoreLayout.Database(root.Path)).Length < 3 * cap); // freed pages returned (incremental vacuum)
    }

    [Fact]
    public void LegacyRecordingsArePrunedByFileAge()
    {
        using var root = new TempRoot();
        root.WriteLegacy("rec-a", Repo.SampleLines());
        root.WriteLegacy("rec-b", Repo.SampleLines());
        var old = DateTime.UtcNow.AddDays(-40);
        foreach (var f in Directory.GetFiles(StoreLayout.LegacyRecordingDir(root.Path, "rec-a"))) File.SetLastWriteTimeUtc(f, old);

        var r = StoreAdmin.Prune(root.Path, root.Keys, new RetentionPolicy(30, 0), DateTimeOffset.Now);
        Assert.Equal(1, r.LegacyRecordingsDeleted);
        Assert.Equal(["rec-b"], root.Reader().List().Select(x => x.Id));
    }

    [Fact]
    public void TheWriterPrunesWhenItOpensAndThenDaily()
    {
        using var root = new TempRoot();
        using (var s = root.Open())
        {
            s.Append("rec-old", Rows());
            s.EndRecording("rec-old", Sample.AddHours(1));
        }
        var now = Sample.AddDays(29.9);
        using var w = StoreWriter.Open(root.Path, root.Keys, "rec-now", new StoreWriterOptions { Retention = new(30, 0), Clock = () => now });
        Assert.Contains("rec-old", root.Reader().List().Select(x => x.Id));
        now = now.AddHours(12);   // past 30 days, but the last prune was less than a day ago
        w.Commit();
        Assert.Contains("rec-old", root.Reader().List().Select(x => x.Id));
        now = now.AddHours(12);   // a day after the first prune
        w.Commit();
        Assert.Equal(["rec-now"], root.Reader().List().Select(x => x.Id));
    }
}

public class EncryptionTests
{
    [Fact]
    public void CipherRoundTripAndTamperDetection()
    {
        using var c = new RowCipher(RandomNumberGenerator.GetBytes(32));
        const string text = "{\"title\":\"請求書 invoice-2026-12.xlsx\"}";
        var blob = c.Encrypt(text, "event/rec-1/7");
        Assert.Equal(text, c.Decrypt(blob, "event/rec-1/7"));
        Assert.NotEqual(blob, c.Encrypt(text, "event/rec-1/7")); // a fresh nonce per row

        for (int i = 0; i < blob.Length; i++) // any modified byte: version, nonce, tag or ciphertext
        {
            var bad = (byte[])blob.Clone();
            bad[i] ^= 0x01;
            Assert.ThrowsAny<CryptographicException>(() => c.Decrypt(bad, "event/rec-1/7"));
        }
        Assert.ThrowsAny<CryptographicException>(() => c.Decrypt(blob, "event/rec-1/8"));  // moved to another row
        Assert.ThrowsAny<CryptographicException>(() => c.Decrypt(blob[..^1], "event/rec-1/7")); // truncated
        using var other = new RowCipher(RandomNumberGenerator.GetBytes(32));
        Assert.ThrowsAny<CryptographicException>(() => other.Decrypt(blob, "event/rec-1/7"));
    }

    [Fact]
    public void TamperedOrSwappedRowsAreCountedNotReturned()
    {
        using var root = new TempRoot();
        using (var s = root.Open()) s.Append(Repo.SampleId, Repo.SampleLines().Select(EventRow.Parse).ToList());
        using (var db = root.Raw())
        {
            byte[] Body(long seq)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT body FROM events WHERE seq = $s";
                cmd.Parameters.AddWithValue("$s", seq);
                return (byte[])cmd.ExecuteScalar()!;
            }
            void Set(long seq, byte[] body)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE events SET body = $b WHERE seq = $s";
                cmd.Parameters.AddWithValue("$b", body);
                cmd.Parameters.AddWithValue("$s", seq);
                cmd.ExecuteNonQuery();
            }
            var five = Body(5);
            five[40] ^= 0x20;
            Set(5, five);
            var (ten, eleven) = (Body(10), Body(11));
            Set(10, eleven);
            Set(11, ten);
        }
        var r = root.Reader().ReadEvents(Repo.SampleId);
        Assert.Equal(3, r.Unreadable);
        Assert.Equal(50, r.Lines.Count);
        Assert.DoesNotContain(r.Lines, l => EventRow.TrySeq(l) is 5 or 10 or 11);
    }

    [Fact]
    public void AMissingOrForeignKeyFailsLoudlyButListingStillWorks()
    {
        using var root = new TempRoot();
        using (var s = root.Open()) s.Append(Repo.SampleId, Repo.SampleLines().Select(EventRow.Parse).ToList());
        var reader = root.Reader();

        File.Delete(root.Keys.KeyFile);
        Assert.Contains("missing", Assert.Throws<StoreKeyException>(() => reader.ReadEvents(Repo.SampleId)).Message, StringComparison.Ordinal);
        Assert.Equal(53, reader.List().Single().Events); // status needs no key
        Assert.Throws<StoreKeyException>(() => StoreWriter.Open(root.Path, root.Keys, "rec-2").Dispose()); // never silently re-keyed

        File.WriteAllBytes(root.Keys.KeyFile, RandomNumberGenerator.GetBytes(32));
        Assert.Contains("does not belong", Assert.Throws<StoreKeyException>(() => reader.ReadEvents(Repo.SampleId)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultProviderIsDpapiOnWindowsAndTheLabelledTestProviderElsewhere()
    {
        using var root = new TempRoot();
        var p = DataKeys.ForRoot(root.Path);
        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<DpapiKeyProvider>(p);
            Assert.Equal("dpapi-currentuser", p.Kind);
        }
        else
        {
            Assert.IsType<InsecureTestKeyProvider>(p);
            Assert.Equal("insecure-test", p.Kind);
            Assert.EndsWith("data.key.insecure-test", p.KeyFile, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AStoreKeyedByAnotherProviderSaysSo()
    {
        using var root = new TempRoot();
        using (var s = root.Open()) s.Append(Repo.SampleId, Repo.SampleLines().Select(EventRow.Parse).ToList());
        var other = new InsecureTestKeyProvider(Path.Combine(root.Path, "elsewhere.key")); // stands in for the other platform's file
        var ex = Assert.Throws<StoreKeyException>(() => new RecordingReader(root.Path, other).ReadEvents(Repo.SampleId));
        Assert.Contains("missing", ex.Message, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void DpapiProtectsTheKeyFileAndRoundTrips()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TempRoot();
        var p = new DpapiKeyProvider(Path.Combine(root.Path, "data.key"));
        Assert.Null(p.Load());
        var key = p.Create();
        Assert.Equal(key, p.Load());
        Assert.True(File.ReadAllBytes(p.KeyFile).AsSpan().IndexOf(key) < 0); // the file holds the DPAPI blob, not the key

        using (var s = EventStore.OpenOrCreate(root.Path, p)) s.Append(Repo.SampleId, Repo.SampleLines().Select(EventRow.Parse).ToList());
        Assert.Equal(Repo.SampleLines(), new RecordingReader(root.Path, p).ReadEvents(Repo.SampleId).Lines);
    }
}

public class LegacyAndAdminTests
{
    private const string Legacy = "rec-20261130-080000-0001";
    private const string Stored = Repo.SampleId;

    [Fact]
    public void LegacyAndStoredRecordingsAreReadThroughOneReader()
    {
        using var root = new TempRoot();
        var lines = Repo.SampleLines();
        root.WriteLegacy(Legacy, lines, Repo.SampleElements());
        File.AppendAllText(StoreLayout.LegacyEventsFile(root.Path, Legacy), "{\"schemaVersion\":\"0.2\",\"seq\":54,"); // being appended
        using (var s = root.Open()) s.Append(Stored, lines.Select(EventRow.Parse).ToList());

        var reader = root.Reader();
        Assert.Equal([(Legacy, "jsonl", 53L), (Stored, "store", 53L)], reader.List().Select(r => (r.Id, r.Origin, r.Events)));
        Assert.Equal(Stored, reader.Latest());
        Assert.Equal([Legacy, Stored], reader.Ids());
        Assert.Equal(lines, reader.ReadEvents(Legacy).Lines);  // the half-written line is not returned
        Assert.Equal(lines.Skip(50), reader.ReadEvents(Legacy, 50).Lines);
        Assert.Equal(53, reader.LastSeq(Legacy));
        Assert.Equal(Repo.SampleElements(), reader.ReadElementsJson(Legacy));
        Assert.Equal("2026-12-01 09:00", $"{reader.List()[0].First:yyyy-MM-dd HH:mm}");
    }

    [Fact]
    public void MigrateImportsTheJsonlAndDeletesIt()
    {
        using var root = new TempRoot();
        root.WriteLegacy(Stored, Repo.SampleLines(), Repo.SampleElements());

        var imported = Assert.Single(StoreAdmin.Migrate(root.Path, root.Keys, keepFiles: false));
        Assert.Equal(new StoreAdmin.Imported(Stored, 53, 0, true), imported);
        Assert.False(Directory.Exists(StoreLayout.LegacyRecordingDir(root.Path, Stored)));
        var reader = root.Reader();
        Assert.Equal("store", reader.List().Single().Origin);
        Assert.NotNull(reader.List().Single().StoppedAt);
        Assert.Equal(Repo.SampleLines(), reader.ReadEvents(Stored).Lines);
        Assert.Equal(Json.deserialize<ElementTable>(Repo.SampleElements()), Json.deserialize<ElementTable>(reader.ReadElementsJson(Stored)!));
        Assert.Empty(StoreAdmin.Migrate(root.Path, root.Keys, keepFiles: false));
    }

    [Fact]
    public void MigrateKeepsADirectoryWithLinesItCouldNotImport()
    {
        using var root = new TempRoot();
        root.WriteLegacy(Stored, [.. Repo.SampleLines(), "not json"]);
        var imported = Assert.Single(StoreAdmin.Migrate(root.Path, root.Keys, keepFiles: false));
        Assert.Equal((53, 1, false), (imported.Events, imported.Skipped, imported.DirectoryDeleted));
        Assert.True(Directory.Exists(StoreLayout.LegacyRecordingDir(root.Path, Stored)));
        Assert.Equal("store", root.Reader().List().Single().Origin); // a recording in both is read from the store
        // importing again is idempotent
        Assert.Equal(0, Assert.Single(StoreAdmin.Migrate(root.Path, root.Keys, keepFiles: true)).Events);
    }

    [Fact]
    public void DeleteOneAndDeleteAll()
    {
        using var root = new TempRoot();
        root.WriteLegacy(Legacy, Repo.SampleLines());
        using (var s = root.Open()) s.Append(Stored, Repo.SampleLines().Select(EventRow.Parse).ToList());
        Assert.True(File.Exists(root.Keys.KeyFile));

        Assert.True(StoreAdmin.Delete(root.Path, root.Keys, Stored));
        Assert.False(StoreAdmin.Delete(root.Path, root.Keys, Stored));
        Assert.Equal([Legacy], root.Reader().List().Select(r => r.Id));

        using (var s = root.Open()) s.Append(Stored, Repo.SampleLines().Select(EventRow.Parse).ToList());
        Assert.Equal(2, StoreAdmin.DeleteAll(root.Path, root.Keys));
        Assert.Empty(root.Reader().List());
        Assert.All(StoreLayout.DatabaseFiles(root.Path), f => Assert.False(File.Exists(f)));
        Assert.False(File.Exists(root.Keys.KeyFile));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:x")]
    public void RecordingIdsNeverLeaveTheDataDirectory(string id)
    {
        using var root = new TempRoot();
        Assert.False(LegacyRecordings.IsValidId(id));
        Assert.False(StoreAdmin.Delete(root.Path, root.Keys, id));
        Assert.True(Directory.Exists(root.Path));
    }
}
