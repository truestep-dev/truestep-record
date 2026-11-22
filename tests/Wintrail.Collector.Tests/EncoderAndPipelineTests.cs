using System.Text.Json.Nodes;
using System.Threading.Channels;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Recording;
using Xunit;

namespace Wintrail.Collector.Tests;

public class EncoderAndPipelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(3172, "SampleOrderApp.exe", "Order entry", "Wpf");

    private static FusedEvent F(RawEvent e, int count = 1) => new(e, [e.Source], count);

    [Fact]
    public void EncodedEventsValidateAgainstTheSchemaAndParseWithTheFSharpTypes()
    {
        var enc = new EventEncoder("rec-20261201-090000-abcd");
        var events = new[]
        {
            F(new RawEvent(SourceNames.Input, T0, "click", new RawSubject("Element") { Ref = "e6", TopLevelRef = "w7", ControlType = "Button", Name = "Save", Path = "/Button[@AutomationId='btnSave']" })
              { App = App, Payload = new JsonObject { ["kind"] = "Input" } }),
            F(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(20), "invoke", new RawSubject("Element") { Ref = "e6", ControlType = "Button", Name = "Save" })
              { App = App, Payload = new JsonObject { ["kind"] = "Element", ["frameworkId"] = "WPF" } }),
            F(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(140), "dialog_open", new RawSubject("Dialog") { Ref = "d1", Name = "Confirm", ClassName = "#32770" })
              { App = App, Payload = new JsonObject { ["kind"] = "Dialog", ["title"] = "Confirm", ["buttons"] = new JsonArray("Yes", "No"), ["text"] = new JsonArray("Save?"),
                  ["owner"] = new JsonObject { ["pid"] = 3172, ["exe"] = "SampleOrderApp.exe" }, ["modal"] = true } }),
            F(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(900), "value_change", new RawSubject("Element") { Ref = "e12" })
              { App = App, Before = RawValue.EmptyValue, After = new RawValue.Masked("string", 4, "hmac:0011223344556677"), PartialReason = "uia_timeout" }, count: 3),
            F(new RawEvent(SourceNames.Session, T0.AddSeconds(60), "session_lock", new RawSubject("Session"))
              { Payload = new JsonObject { ["kind"] = "Session", ["sessionId"] = 1 } }),
            F(new RawEvent(SourceNames.FileSystem, T0.AddSeconds(60.5), "file_changed", new RawSubject("File") { Path = @"~\a.txt" })),
        };
        var lines = events.Select(enc.Encode).ToList();
        foreach (var o in lines)
            Assert.True(Repo.SchemaErrors(o) is { Count: 0 }, o.ToJsonString() + "\n" + string.Join("\n", Repo.SchemaErrors(o)));

        var parsed = Wintrail.Schema.Json.parseJsonl(lines.Select(l => l.ToJsonString()));
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], parsed.Select(e => e.seq));
        Assert.Null(parsed[0].causedBy);               // an input has no cause
        Assert.Equal(1L, parsed[1].causedBy!.Value);   // invoke on the clicked button
        Assert.Equal(1L, parsed[2].causedBy!.Value);   // star shape: the dialog points at the click, not at the invoke
        Assert.Equal(1L, parsed[3].causedBy!.Value);
        Assert.Null(parsed[4].causedBy);               // a minute later: not caused by the click
        Assert.Equal(3, parsed[3].count!.Value);
        Assert.True(parsed[3].partial!.Value);

        string? Conf(int i) => (string?)lines[i]["causeConfidence"];
        Assert.Null(Conf(0));
        Assert.Equal("sameElement", Conf(1));
        Assert.Equal("sameProcess", Conf(2));
        Assert.Equal("sameProcess", Conf(3));
        Assert.Null(Conf(4));
        Assert.Equal(["user", "user", "user", "user", "system", "system"], lines.Select(l => (string?)l["actor"]));
        Assert.Equal("w7", (string?)lines[0]["subject"]!["topLevelRef"]);
        foreach (var e in parsed)
            Assert.Equal(Wintrail.Schema.ActorModule.ofEvent(e), e.actor); // encoder and the F# derivation agree
    }

    [Fact]
    public void CausalityRequiresTheSameProcess()
    {
        var enc = new EventEncoder("rec-x");
        enc.Encode(F(new RawEvent(SourceNames.Input, T0, "click", new RawSubject("Element")) { App = App }));
        var other = enc.Encode(F(new RawEvent(SourceNames.WinEvent, T0.AddMilliseconds(100), "window_show", new RawSubject("Window")) { App = new RawApp(999, "other.exe") }));
        Assert.Null(other["causedBy"]);
        Assert.Null(other["causeConfidence"]);
        Assert.Equal("app", (string?)other["actor"]);   // an application's own doing

        var system = enc.Encode(F(new RawEvent(SourceNames.Recorder, T0.AddSeconds(5), "recording_state", new RawSubject("Recording"))));
        Assert.Null(system["causedBy"]);
        Assert.Equal("system", (string?)system["actor"]);
    }

    [Theory]
    [InlineData("source_health", "Source")]
    [InlineData("recording_state", "Recording")]
    [InlineData("values_on", "Recording")]
    [InlineData("values_off", "Recording")]
    [InlineData("mark", "Recording")]
    public void TheRecordersBookkeepingNeverGetsACause(string verb, string kind)
    {
        var enc = new EventEncoder("rec-x");
        enc.Encode(F(new RawEvent(SourceNames.Input, T0, "click", new RawSubject("Element")) { App = App }));
        var e = enc.Encode(F(new RawEvent(SourceNames.Recorder, T0.AddMilliseconds(200), verb, new RawSubject(kind) { Name = "Clipboard" })));
        Assert.Null(e["causedBy"]);
        Assert.Null(e["causeConfidence"]);
    }

    [Fact]
    public void UnknownProcessGivesTimeWindowOnlyConfidence()
    {
        var enc = new EventEncoder("rec-x");
        enc.Encode(F(new RawEvent(SourceNames.Input, T0, "shortcut", new RawSubject("Element")) { App = App }));
        var clip = enc.Encode(F(new RawEvent(SourceNames.Clipboard, T0.AddMilliseconds(30), "clipboard_update", new RawSubject("Clipboard"))));
        Assert.Equal(1L, (long)clip["causedBy"]!);
        Assert.Equal("timeWindowOnly", (string?)clip["causeConfidence"]);
        Assert.Null(clip["actor"]);                        // no app, no same-process cause: unknown
    }

    [Fact]
    public async Task PipelineWritesSchemaValidJsonlAndAppliesPrivacyRules()
    {
        var now = T0;
        var src = new ScriptedSource(
        [
            new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element") { Ref = "e1" }) { App = App },
            new RawEvent(SourceNames.Uia, T0.AddMilliseconds(10), "focus", new RawSubject("Element") { Ref = "e9" }) { App = new RawApp(1, "secret.exe") },
            new RawEvent(SourceNames.Uia, T0.AddMilliseconds(20), "value_change", new RawSubject("Element") { Ref = "e1" }) { App = App, After = new RawValue.Plain("ACME") },
        ]);
        var sw = new StringWriter();
        using var writer = new JsonlWriter(sw);
        var pipeline = new RecordingPipeline([src], new PipelineOptions
        {
            RecordingId = "rec-test",
            Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "SampleOrderApp.exe" }, HashKey = new byte[32] },
            Clock = () => now = now.AddMilliseconds(100),
        }, writer);
        await pipeline.RunUntilAsync(src.Written); // stopped once everything is in: the stop flushes what is held

        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var nodes = lines.Select(l => JsonNode.Parse(l)!).ToList();
        foreach (var n in nodes) Assert.Empty(Repo.SchemaErrors(n));
        var verbs = nodes.Select(n => (string)n["verb"]!).ToList();
        Assert.Equal("recording_state", verbs[0]);
        Assert.Equal("recording_state", verbs[^1]);
        Assert.Contains("source_health", verbs);
        Assert.DoesNotContain(lines, l => l.Contains("secret.exe"));
        Assert.DoesNotContain(lines, l => l.Contains("ACME"));
        var change = nodes.Single(n => (string)n["verb"]! == "value_change");
        Assert.Equal("Masked", (string?)change["after"]!["kind"]);
        Assert.Equal(nodes.Select((_, i) => (long)i + 1), nodes.Select(n => (long)n["seq"]!));
    }

    /// <summary>A paste in the middle of typing in one field: the pasted change is its own event caused by the paste
    /// (lineage links it), and neither the typing before nor after it swallows it.</summary>
    [Fact]
    public async Task APasteInsideATypingBurstKeepsItsOwnEventAndLineage()
    {
        var now = T0;
        var field = new RawSubject("Element") { Ref = "e1", ControlType = "Edit", AutomationId = "txtCustomer" };
        RawEvent Typed(int ms, string before, string after) =>
            new(SourceNames.Uia, T0.AddMilliseconds(ms), "value_change", field) { App = App, Before = new RawValue.Plain(before), After = new RawValue.Plain(after) };
        RawEvent Input(int ms, string verb, string? keys) =>
            new(SourceNames.Input, T0.AddMilliseconds(ms), verb, field) { App = App, Payload = DesktopInput(keys) };
        var src = new ScriptedSource(
        [
            Input(0, "key", null), Typed(10, "", "a"), Typed(400, "a", "ab"),
            Typed(905, "ab", "abACME-42"),            // the paste's effect, reported before the hook's paste (attributed late)
            Input(900, "paste", "Ctrl+V"),
            Input(1200, "key", null), Typed(1210, "abACME-42", "abACME-42x"), Typed(1500, "abACME-42x", "abACME-42xy"),
        ]);
        var sw = new StringWriter();
        using (var writer = new JsonlWriter(sw))
        {
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "SampleOrderApp.exe" }, HashKey = new byte[32] },
                Clock = () => now = now.AddMilliseconds(100),
            }, writer).RunUntilAsync(src.Written);
        }
        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var nodes = lines.Select(l => JsonNode.Parse(l)!).ToList();
        var changes = nodes.Where(n => (string)n["verb"]! == "value_change").ToList();
        Assert.Equal(3, changes.Count);                                   // typing, the paste's change, typing
        var paste = nodes.Single(n => (string)n["verb"]! == "paste");
        var pasted = changes[1];
        Assert.Equal((long)paste["seq"]!, (long)pasted["causedBy"]!);
        Assert.Equal(9, (int)pasted["after"]!["len"]!);                 // "abACME-42" (masked outside the value window)
        var lineage = Wintrail.Render.Lineage.LineageQuery.Run(lines, null!, (long)pasted["seq"]!, null!, "en", false);
        Assert.True(lineage.Ok, lineage.Text);
        Assert.Contains("paste", lineage.Text, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual((long)paste["seq"]!, (long?)changes[2]["causedBy"]);
    }

    private static JsonObject DesktopInput(string? keys) =>
        keys == null ? new JsonObject { ["kind"] = "Input" } : new JsonObject { ["kind"] = "Input", ["keys"] = keys };

    [Fact]
    public async Task MarksAreWrittenAsSchemaValidUserEventsAndDroppedWhilePaused()
    {
        var now = T0;
        bool paused = false;
        var sw = new StringWriter();
        using var jsonl = new JsonlWriter(sw);
        var writer = new WatchedSink(jsonl);
        var pipeline = new RecordingPipeline([new ScriptedSource([])], new PipelineOptions
        {
            RecordingId = "rec-test",
            Privacy = new PrivacyOptions(),
            IsPaused = () => Volatile.Read(ref paused),
            Clock = () => now = now.AddMilliseconds(400),
        }, writer);
        await pipeline.RunUntilAsync(Script());
        async Task Script()
        {
            pipeline.Mark("invoice 1 done");
            await writer.WhenWritten(WatchedSink.Verb("mark"));
            Volatile.Write(ref paused, true);
            await writer.WhenWritten(WatchedSink.State("Paused"));
            pipeline.Mark("while paused");
            await writer.AfterTicks(2); // marks are taken on every tick: this one has been taken (and dropped)
        }

        var nodes = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        foreach (var n in nodes) Assert.Empty(Repo.SchemaErrors(n));
        var mark = Assert.Single(nodes, n => (string)n["verb"]! == "mark");
        Assert.Equal("invoice 1 done", (string?)mark["payload"]!["label"]);
        Assert.Equal("user", (string?)mark["actor"]);
        Assert.DoesNotContain("while paused", sw.ToString());
    }
}

public class RecordingStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintrail-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public void PauseFlagAndPurge()
    {
        var store = new RecordingStore(_root);
        Assert.False(store.IsPaused());
        store.SetPaused(true);
        Assert.True(store.IsPaused());

        var id = RecordingStore.NewRecordingId(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        Assert.Matches("^rec-20261201-090000-[0-9a-f]{4}$", id);
        Directory.CreateDirectory(Wintrail.Store.StoreLayout.LegacyRecordingDir(_root, id));
        File.WriteAllText(Wintrail.Store.StoreLayout.LegacyEventsFile(_root, id), "{}\n");
        var key = store.GetOrCreateHashKey();
        Assert.Equal(key, store.GetOrCreateHashKey());
        Assert.Equal([id], store.List());

        Assert.Equal(1, store.Purge());
        Assert.Empty(store.List());
        Assert.False(File.Exists(store.KeyFile));   // purge also forgets the hash key: old hashes become unlinkable
        Assert.True(store.IsPaused());              // ... but deleting data never resumes recording
        Assert.True(new RecordingStore(_root).IsPaused());
        store.SetPaused(false);
        store.Purge();
        Assert.False(File.Exists(store.ControlFile)); // not paused: the flag goes with everything else
        Assert.False(store.IsPaused());
    }

    [Fact]
    public void PurgeKeepsATimedPauseAndItsEnd()
    {
        var store = new RecordingStore(_root);
        var until = DateTimeOffset.Now.AddMinutes(15);
        store.SetPaused(true, until);
        File.WriteAllText(store.TrayLogFile, "x\n");
        store.Purge();
        Assert.Equal(until, new RecordingStore(_root).PausedUntil());
        Assert.False(File.Exists(store.TrayLogFile));  // the pause is kept, the log still goes
        File.WriteAllText(store.ControlFile, "{damaged");
        store.Purge();                                // unreadable → kept as paused, rewritten as a valid flag
        Assert.True(new RecordingStore(_root).IsPaused());
        Assert.Equal(until, new RecordingStore(_root).PausedUntil());
    }

    [Fact]
    public void PurgeOfEverythingDeletesTheTrayLogAndItsRotations()
    {
        var store = new RecordingStore(_root);
        Directory.CreateDirectory(_root);
        File.WriteAllText(store.TrayLogFile, "x\n");
        File.WriteAllText(store.TrayLogFile + ".1", "x\n");
        File.WriteAllText(Path.Combine(_root, "tray-settings.json"), "{}");
        store.Purge();
        Assert.False(File.Exists(store.TrayLogFile));
        Assert.False(File.Exists(store.TrayLogFile + ".1"));
        Assert.True(File.Exists(Path.Combine(_root, "tray-settings.json"))); // settings are not data
    }

    [Fact]
    public void TimedPauseEndsByItself()
    {
        var store = new RecordingStore(_root);
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
        store.SetPaused(true, now.AddMinutes(15));
        Assert.Equal(now.AddMinutes(15), store.PausedUntil());
        Assert.True(store.IsPaused(now.AddMinutes(14)));
        Assert.False(store.IsPaused(now.AddMinutes(15)));
        store.SetPaused(true);
        Assert.Null(store.PausedUntil());
        Assert.True(store.IsPaused(now.AddYears(1)));
        store.SetPaused(false);
        Assert.False(store.IsPaused(now));
    }

    [Fact]
    public void AnUnreadablePauseFlagKeepsTheLastStateAndFailsClosed()
    {
        var logs = new List<string>();
        var store = new RecordingStore(_root) { Log = logs.Add };
        store.SetPaused(true);
        Assert.True(store.IsPaused());
        File.WriteAllText(store.ControlFile, "{\"paused\":tr");          // damaged / half written by someone else
        Assert.True(store.IsPaused());                                  // was paused → stays paused
        Assert.True(store.IsPaused());
        Assert.Single(logs);                                            // logged once per run of failures
        Assert.True(new RecordingStore(_root).IsPaused());              // nothing known → paused, never resumed

        store.SetPaused(false);
        Assert.False(store.IsPaused());
        Assert.Equal(2, logs.Count);                                    // "readable again"
        File.WriteAllText(store.ControlFile, "[]");
        Assert.False(store.IsPaused());                                 // was running → keeps running
        Assert.Equal(3, logs.Count);
    }

    [Fact]
    public void SettingThePauseFlagLeavesNoTemporaryFiles()
    {
        var store = new RecordingStore(_root);
        for (int i = 0; i < 20; i++) store.SetPaused(i % 2 == 0, i % 3 == 0 ? DateTimeOffset.Now.AddHours(1) : null);
        Assert.Equal(["control.json"], Directory.GetFiles(_root).Select(Path.GetFileName));
        Assert.False(store.IsPaused());
    }

    [Fact]
    public async Task ConcurrentPauseWritesNeverReadAsResumed()
    {
        var writer = new RecordingStore(_root);
        writer.SetPaused(true);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var t = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { writer.SetPaused(true, DateTimeOffset.Now.AddHours(1)); writer.SetPaused(true); }
                catch (IOException) { } // Windows: the reader may hold the file for a moment
                catch (UnauthorizedAccessException) { }
            }
        });
        var reader = new RecordingStore(_root);
        while (!stop.IsCancellationRequested) Assert.True(reader.IsPaused());
        await t;
    }

    [Fact]
    public void OneRecorderPerDataDirectory()
    {
        Assert.False(RecorderLock.IsHeld(_root));
        using (var first = RecorderLock.TryAcquire(_root))
        {
            Assert.NotNull(first);
            Assert.Null(RecorderLock.TryAcquire(_root));
            Assert.True(RecorderLock.IsHeld(_root));
        }
        Assert.False(RecorderLock.IsHeld(_root));
        using var again = RecorderLock.TryAcquire(_root);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task ProbingNeverMakesAStartingRecorderBusy()
    {
        Directory.CreateDirectory(_root);
        using var stop = new CancellationTokenSource();
        long probes = 0, heldSeen = 0;
        var prober = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (RecorderLock.IsHeld(_root)) heldSeen++;
                probes++;
            }
        });
        try
        {
            for (int i = 0; i < 300; i++)
            {
                using var l = RecorderLock.TryAcquire(_root);
                Assert.NotNull(l);                                      // a probe is never mistaken for a recorder
                Assert.True(RecorderLock.IsHeld(_root));
                Assert.Null(RecorderLock.TryAcquire(_root));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await prober;
        }
        Assert.True(probes > 300, $"{probes} probes");
        Assert.True(heldSeen > 0);
        Assert.False(RecorderLock.IsHeld(_root));
    }
}
