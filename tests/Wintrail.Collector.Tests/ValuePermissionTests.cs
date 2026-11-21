using System.Text.Json.Nodes;
using System.Threading.Channels;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Recording;
using Wintrail.Collector.Sources.Desktop;
using Xunit;

namespace Wintrail.Collector.Tests;

/// <summary>The user's time-boxed value permission (values.json): file state, pipeline edges, privacy filter, policy.</summary>
public sealed class ValuePermissionTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(1, "app.exe");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintrail-values-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void StartReadStopAndFailClosed()
    {
        var p = new ValuePermission(_root);
        Assert.Null(p.Read(T0));
        var w = p.Start(15, T0);
        Assert.Equal(T0.AddMinutes(15), w.Until);
        Assert.Equal(w, p.Read(T0.AddMinutes(1)));
        Assert.Null(p.Read(T0.AddMinutes(15)));                       // expired
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Start(0, T0));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Start(ValuePermission.MaxMinutes + 1, T0));
        File.WriteAllText(p.FilePath, "{not json");
        Assert.Null(p.Read(T0));                                      // damaged = off
        File.WriteAllText(p.FilePath, $"{{\"startedAt\":\"{T0:o}\",\"until\":\"{T0.AddDays(1):o}\"}}");
        Assert.Null(p.Read(T0));                                      // longer than allowed = off
        p.Start(5, T0);
        p.Stop();
        Assert.Null(p.Read(T0));
        p.Stop();                                                     // twice is fine
    }

    [Fact]
    public void PauseAndPurgeEndThePermission()
    {
        var store = new RecordingStore(_root);
        store.Values.Start(5, DateTimeOffset.Now);
        store.SetPaused(false);
        Assert.NotNull(store.Values.Read(DateTimeOffset.Now));
        store.SetPaused(true);
        Assert.Null(store.Values.Read(DateTimeOffset.Now));
    }

    [Fact]
    public void PolicyReadsValuesOnlyWhilePermittedAndNeverAgainstTheRules()
    {
        bool on = false;
        var policy = new ValuePolicy(readValues: false, null, () => on);
        Assert.Equal("off", policy.DenyReason(false, "app.exe", UiaIds.EditType, null));
        on = true;
        Assert.Null(policy.DenyReason(false, "app.exe", UiaIds.EditType, null));
        Assert.Equal("password", policy.DenyReason(true, "app.exe", UiaIds.EditType, null));
        Assert.Equal("deny-app", policy.DenyReason(false, @"C:\x\OUTLOOK.EXE", UiaIds.EditType, null));
        Assert.Equal("combobox", policy.DenyReason(false, "app.exe", UiaIds.ComboBoxType, null));
        Assert.Equal("dropdown-open", policy.DenyReason(false, "app.exe", UiaIds.EditType, 1));
        var excel = Sources.Excel.ExcelSourceOptions.ForPrivacy(_ => true, false, ["EXCEL.EXE"], _ => { }, null, () => true);
        Assert.False(excel.TemporaryValues());                        // Excel on the deny list: never
    }

    private sealed class Script(params RawEvent[] events) : ISource
    {
        public string Name => SourceNames.Uia;
        public SourceHealth Health { get; } = new();
        public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            foreach (var e in events) await output.WriteAsync(e, ct);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    private static RawEvent Typed(double s, string text) =>
        new(SourceNames.Uia, T0.AddSeconds(s), "value_change", new RawSubject("Element") { Ref = "e1", ControlType = "Edit" }) { App = App, After = new RawValue.Plain(text) };

    private async Task<List<JsonNode>> Run(ValuePermission permission, params RawEvent[] events)
    {
        var now = T0;
        var sw = new StringWriter();
        using (var writer = new JsonlWriter(sw))
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
            await new RecordingPipeline([new Script(events)], new PipelineOptions
            {
                RecordingId = "rec-x",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuesAllowedAt = permission.AllowsAt },
                Clock = () => now = now.AddMilliseconds(200),
                Values = permission,
            }, writer).RunAsync(cts.Token);
        return sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
    }

    private static string? AfterText(JsonNode e) => (string?)e["after"]?["kind"] == "Text" ? (string?)e["after"]!["text"] : null;

    [Fact]
    public async Task ValuesAreTextOnlyInsideTheWindowAndALockEndsIt()
    {
        var permission = new ValuePermission(_root);
        permission.Start(5, T0.AddSeconds(0.5));
        var lockEvent = new RawEvent(SourceNames.Session, T0.AddSeconds(1.5), "session_lock", new RawSubject("Session"))
        { Payload = new JsonObject { ["kind"] = "Session" } };
        var events = await Run(permission, Typed(0.2, "before"), Typed(1.0, "inside"), lockEvent, Typed(2.5, "after"));
        var verbs = events.Select(e => (string)e["verb"]!).ToList();
        int on = verbs.IndexOf("values_on"), off = verbs.IndexOf("values_off");
        Assert.True(on >= 0 && off > on, string.Join(",", verbs));
        var typed = events.Where(e => (string)e["verb"]! == "value_change").ToList();
        Assert.Equal([null, "inside", null], typed.Select(AfterText));
        Assert.Equal("Masked", (string)typed[2]["after"]!["kind"]!);
        Assert.Equal("session", (string)events[off]["payload"]!["reason"]!);
        Assert.Null(permission.Read(T0.AddSeconds(3)));               // the lock deleted the file
        Assert.Null(permission.Active);
        // every event is valid against the schema (new verbs, Recording payload)
        foreach (var e in events) Assert.Empty(Repo.SchemaErrors(e));
    }

    [Fact]
    public async Task APermissionLeftWhenTheRecordingStopsIsEnded()
    {
        var permission = new ValuePermission(_root);
        permission.Start(5, T0);
        var changes = new List<ValueWindow?>();
        permission.Changed += (_, w) => changes.Add(w);
        var events = await Run(permission, Typed(0.2, "x"));
        Assert.Contains(events, e => (string)e["verb"]! == "values_off" && (string)e["payload"]!["reason"]! == "recording stopped");
        Assert.False(File.Exists(permission.FilePath));
        Assert.NotNull(changes.First());
        Assert.Null(changes.Last());
    }
}
