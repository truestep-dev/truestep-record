using System.Text.Json.Nodes;
using System.Threading.Channels;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Collector.Sources.Desktop;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>The user's time-boxed value permission (values.json): file state, pipeline edges, privacy filter, policy.</summary>
public sealed class ValuePermissionTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(1, "app.exe");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "truestep-record-values-" + Guid.NewGuid().ToString("N"));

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
        Assert.Equal(8, w.Id.Length);
        Assert.Equal(w, p.Read(T0.AddMinutes(1)));
        Assert.Null(p.Read(T0.AddMinutes(15)));                       // expired
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Start(0, T0));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Start(ValuePermission.MaxMinutes + 1, T0));
        File.WriteAllText(p.FilePath!, "{not json");
        Assert.Null(p.Read(T0));                                      // damaged = off
        File.WriteAllText(p.FilePath!, $"{{\"id\":\"x\",\"startedAt\":\"{T0:o}\",\"until\":\"{T0.AddDays(1):o}\"}}");
        Assert.Equal(T0.AddMinutes(60), p.Read(T0)!.Until);          // trusted for 60 min from its start at most
        Assert.Null(p.Read(T0.AddMinutes(61)));
        File.WriteAllText(p.FilePath!, $"{{\"id\":\"y\",\"startedAt\":\"{T0.AddMinutes(-90):o}\",\"until\":\"{T0.AddMinutes(30):o}\"}}");
        Assert.Null(p.Read(T0));                                      // started more than 60 min ago
        p.Start(5, T0);
        p.End(T0.AddMinutes(1));
        Assert.Null(p.Read(T0.AddMinutes(2)));
        Assert.True(File.Exists(p.FilePath));                        // never deleted: a tombstone
        var tomb = p.ReadState()!;
        Assert.True(tomb.Ended);
        Assert.Equal(T0.AddMinutes(1), tomb.EndedAt);
        p.Stop();                                                     // twice is fine
    }

    /// <summary>The IValuePermission contract shared with the browser source (same cases as its tests).</summary>
    [Fact]
    public void InMemoryWindowFollowsTheInterface()
    {
        var w = new ValuePermission();
        int changed = 0;
        w.Changed += (_, _) => changed++;
        Assert.False(w.IsActive(T0));
        Assert.Null(w.ExpiresAt);
        Assert.Null(w.FilePath);
        w.Grant(TimeSpan.FromMinutes(15), T0);
        Assert.True(w.IsActive(T0.AddMinutes(14)));
        Assert.False(w.IsActive(T0.AddMinutes(15)));
        Assert.False(w.IsActive(T0.AddSeconds(-1)));
        Assert.Equal(T0.AddMinutes(15), w.ExpiresAt);
        w.End(T0.AddMinutes(1));
        Assert.False(w.IsActive(T0.AddMinutes(2)));
        Assert.True(w.IsActive(T0.AddSeconds(30)));    // event time decides
        Assert.Equal(2, changed);
        Assert.Null(w.Read(T0));
    }

    [Fact]
    public void AnotherProcessesWindowIsFollowedBySync()
    {
        var recorder = new ValuePermission(_root);
        var cli = new ValuePermission(_root);           // `truestep-record values --for 5` in another process
        cli.Start(5, T0);
        Assert.False(recorder.IsActive(T0.AddSeconds(1)));
        recorder.Sync(T0.AddSeconds(1));
        Assert.True(recorder.IsActive(T0.AddSeconds(1)));
        Assert.Equal(T0.AddMinutes(5), recorder.ExpiresAt);
        cli.End(T0.AddSeconds(2));                     // `truestep-record values --stop`: its stop time is the end
        recorder.Sync(T0.AddSeconds(4));
        Assert.False(recorder.IsActive(T0.AddSeconds(3)));
        Assert.True(recorder.IsActive(T0.AddSeconds(1.5)));
    }

    /// <summary>Review major 1: an ended window never comes back — not from a stale file, a failed tombstone write or a
    /// window granted before a lock that the poll had not seen yet.</summary>
    [Fact]
    public void AnEndedWindowIsNeverAdoptedAgain()
    {
        var recorder = new ValuePermission(_root);
        var cli = new ValuePermission(_root);
        var w = cli.Start(5, T0);
        recorder.Sync(T0.AddSeconds(1));
        Assert.True(recorder.IsActive(T0.AddSeconds(1)));
        recorder.End(T0.AddSeconds(2));                                // lock
        // the same window written back (a stale writer, or the tombstone could not be written)
        File.WriteAllText(recorder.FilePath!, $"{{\"id\":\"{w.Id}\",\"state\":\"open\",\"startedAt\":\"{T0:o}\",\"until\":\"{T0.AddMinutes(5):o}\"}}");
        recorder.Sync(T0.AddSeconds(3));
        Assert.False(recorder.IsActive(T0.AddSeconds(3)));

        // granted before a lock, seen by the poll only after it: dead
        var late = new ValuePermission(_root);
        var other = new ValuePermission(_root);
        other.Start(5, T0.AddSeconds(10));
        late.End(T0.AddSeconds(11));                                    // the lock reaches the recorder first
        late.Sync(T0.AddSeconds(12));
        Assert.False(late.IsActive(T0.AddSeconds(12)));
        // a new grant after the lock is adopted
        other.Start(5, T0.AddSeconds(20));
        late.Sync(T0.AddSeconds(21));
        Assert.True(late.IsActive(T0.AddSeconds(21)));
    }

    [Fact]
    public void ACrashLeftoverIsNotHonouredByCapturesWithoutARunningRecorder()
    {
        var store = new RecordingStore(_root);
        new ValuePermission(_root).Start(5, DateTimeOffset.Now);       // written by a recorder that died
        Assert.NotNull(store.Values.Read(DateTimeOffset.Now));
        Assert.False(store.ValuesOnForCapture(DateTimeOffset.Now));     // no recorder holds the lock
        store.Values.Start(5, DateTimeOffset.Now);                     // granted in this process
        Assert.True(store.ValuesOnForCapture(DateTimeOffset.Now));
    }

    /// <summary>a tombstone that cannot be written is reported, the window stays ended here, captures
    /// do not honour it, and the recorder's poll writes the tombstone once it can.</summary>
    [Fact]
    public void AFailedTombstoneIsReportedAndRetried()
    {
        var p = new ValuePermission(_root);
        var w = p.Start(5, DateTimeOffset.Now);
        if (OperatingSystem.IsWindows()) return; // a read-only directory is how the write is made to fail (Unix)
        var dir = Path.GetDirectoryName(p.FilePath!)!;
        var mode = File.GetUnixFileMode(dir);
        bool written;
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute); // the tombstone cannot be written
        try { written = p.End(DateTimeOffset.Now); }
        finally { File.SetUnixFileMode(dir, mode); }
        Assert.False(written);
        Assert.True(p.EndedHere(w.Id));
        Assert.NotNull(p.Read(DateTimeOffset.Now));                    // the file still says open...
        var store = new RecordingStore(_root);
        Assert.False(store.ValuesOnForCapture(DateTimeOffset.Now));     // ...but nobody honours it
        p.Sync(DateTimeOffset.Now);                                     // the retry writes the tombstone
        Assert.True(p.ReadState()!.Ended);
    }

    [Fact]
    public async Task AnEndAfterAGrantWins()
    {
        var p = new ValuePermission(_root);
        var grant = Task.Run(() => { for (int i = 0; i < 50; i++) p.Start(5, DateTimeOffset.Now); });
        await grant;
        p.End(DateTimeOffset.Now);
        Assert.False(p.IsActive(DateTimeOffset.Now.AddSeconds(1)));
        Assert.True(p.ReadState()!.Ended);
    }

    [Fact]
    public void AFailedWriteOpensNothing()
    {
        var blocked = Path.Combine(_root, "file-not-dir");
        Directory.CreateDirectory(_root);
        File.WriteAllText(blocked, "x");
        var p = new ValuePermission(blocked);                          // its directory is a file: values.json cannot be written
        Assert.ThrowsAny<IOException>(() => p.Start(5, T0));
        Assert.False(p.IsActive(T0.AddSeconds(1)));
    }

    /// <summary>Inside the value window order / invoice numbers stay; cards, My Numbers and e-mail addresses do not.</summary>
    [Theory]
    [InlineData("注文番号 20261201-0042 / 請求書 1234567890", "注文番号 20261201-0042 / 請求書 1234567890")]
    [InlineData("card 4111 1111 1111 1111 ok", "card [card] ok")]
    [InlineData("4111-1111-1111-1111", "[card]")]
    [InlineData("ID 00 123456789018", "ID 00 [my-number]")]
    [InlineData("4111 1111 1111 1111 12/28", "[card] 12/28")]    // expiry kept: the card is a whole group run
    [InlineData("4111-1111-1111-1111 123", "[card] 123")]        // CVC kept
    [InlineData("Order 20261201004212345", "Order 20261201004212345")] // one token, not Luhn-valid: kept
    [InlineData("4111111111111111 0000", "[card] 0000")]
    [InlineData("MyNumber 123456789018", "MyNumber [my-number]")]
    [InlineData("1234 5678 9018", "[my-number]")]
    [InlineData("123456789012", "123456789012")]                  // wrong check digit
    [InlineData("tel 03-1234-5678 mail a.b@example.co.jp", "tel 03-1234-5678 mail [email]")]
    // on the way to an address
    [InlineData("MyNumber [my-number] sato@e", "MyNumber [my-number] [email]")]
    [InlineData("mail sato@", "mail [email]")]
    [InlineData("to sato@example.", "to [email]")]
    [InlineData("react@18.3.1", "react@18.3.1")]                    // a package version
    [InlineData("3@100円", "3@100円")]                              // a count and a price
    [InlineData("a@", "a@")]                                        // one character before "@"
    // digit groups that are no card or My Number (no valid check digit) stay: dates, years, amounts, order numbers
    [InlineData("2026 1122 0000", "2026 1122 0000")]
    [InlineData("FY 2023 2024 2025", "FY 2023 2024 2025")]
    [InlineData("1000 2000 4000", "1000 2000 4000")]
    [InlineData("1000 2000 3000", "[my-number]")]                   // valid check digit by chance (about 1 in 11): masked
    [InlineData("INV-2026-0042-0001", "INV-2026-0042-0001")]
    [InlineData("4111 1111", "4111 1111")]                          // a card's first 8 digits: kept (see privacy.md)
    public void ValueTextMasksOnlyCardsMyNumbersAndEmails(string input, string expected) =>
        Assert.Equal(expected, PrivacyFilter.RedactValue(input));

    /// <summary>A card number with other digits around it (expiry, CVC, a number before it) is still masked: every
    /// Luhn-valid 13-19 digit part of a digit run is. Neighbouring digits may be masked with it (privacy first).</summary>
    [Theory]
    [InlineData("4111 1111 1111 1111 12/28")]
    [InlineData("4111-1111-1111-1111 123")]
    [InlineData("No. 7 4111111111111111")]
    [InlineData("Karte 4111111111111111 0000 gültig")]
    [InlineData("5500 0000 0000 0004 / 0425 / 737")]
    [InlineData("98765 378282246310005")]
    public void CardNumbersNextToOtherDigitsAreMasked(string input)
    {
        var shown = PrivacyFilter.RedactValue(input);
        Assert.Contains("[card]", shown);
        var digits = string.Concat(shown.Where(char.IsAsciiDigit));
        foreach (var card in new[] { "4111111111111111", "5500000000000004", "378282246310005" })
            Assert.DoesNotContain(card, digits);
        Assert.DoesNotContain("1111 1111", shown);
    }

    [Fact]
    public void WindowValuesUseTheValueRuleAndEverythingElseTheLabelRule()
    {
        var w = new ValuePermission();
        w.Grant(TimeSpan.FromMinutes(5), T0);
        var f = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["*"], StringComparer.OrdinalIgnoreCase), ValuePermission = w, MaxTextLength = 200 });
        FusedEvent Ev(DateTimeOffset t, string text, string name = "Order 1234567890") => new(
            new RawEvent(SourceNames.Uia, t, "value_change", new RawSubject("Element") { Ref = "e1", Name = name }) { App = App, After = new RawValue.Plain(text) },
            [SourceNames.Uia], 1);
        var inside = f.Apply(Ev(T0.AddMinutes(1), "1234567890 / 4111 1111 1111 1111"))!.Event;
        Assert.Equal(new RawValue.Plain("1234567890 / [card]"), inside.After);
        Assert.Equal("Order [number]", inside.Subject.Name);          // labels keep the label rule
        Assert.IsType<RawValue.Masked>(f.Apply(Ev(T0.AddMinutes(6), "1234567890"))!.Event.After); // outside: masked
        var valueApp = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["*"], StringComparer.OrdinalIgnoreCase), ValueApps = new(["app.exe"], StringComparer.OrdinalIgnoreCase) });
        Assert.Equal(new RawValue.Plain("[number]"), valueApp.Apply(Ev(T0, "1234567890"))!.Event.After); // --allow-values: as before
        Assert.Equal(new string('x', 200) + "…", ((RawValue.Plain)f.Apply(Ev(T0.AddMinutes(1), new string('x', 300)))!.Event.After!).Text);
    }

    /// <summary>window-only data is flagged for the store; a browser on the value deny list gets no page text
    /// and no content names even in the window.</summary>
    [Fact]
    public void WindowDataIsFlaggedAndValueDeniedBrowsersGetNoPageText()
    {
        var w = new ValuePermission();
        w.Grant(TimeSpan.FromMinutes(5), T0);
        PrivacyFilter Filter(params string[] deny) => new(new PrivacyOptions
        {
            AllowedApps = new(["*"], StringComparer.OrdinalIgnoreCase),
            AllowedDomains = new Truestep.Record.Browser.DomainList(["orders.example.com"]),
            ValuePermission = w,
            ValueDenyApps = new(["OUTLOOK.EXE", .. deny], StringComparer.OrdinalIgnoreCase),
        });
        FusedEvent Page(string exe) => new(
            new RawEvent(SourceNames.Browser, T0.AddMinutes(1), "alert_show", new RawSubject("Element") { Ref = "e9", Url = "https://orders.example.com/orders" })
            { App = new RawApp(1, exe), After = new RawValue.Plain("上限を超えています") }, [SourceNames.Browser], 1);
        var f = Filter();
        Assert.Equal(new RawValue.Plain("上限を超えています"), f.Apply(Page("msedge.exe"))!.Event.After);
        Assert.True(f.LastHadWindowData);
        var denied = Filter("msedge.exe");
        Assert.Equal(RawValue.NotReadValue, denied.Apply(Page("msedge.exe"))!.Event.After);
        Assert.False(denied.LastHadWindowData);
        Assert.Equal(new RawValue.Plain("上限を超えています"), denied.Apply(Page("chrome.exe"))!.Event.After); // only the denied browser

        // desktop: a typed value in the window is flagged; a label is not
        FusedEvent Typed(RawValue v) => new(new RawEvent(SourceNames.Uia, T0.AddMinutes(1), "value_change", new RawSubject("Element") { Ref = "e1" }) { App = App, After = v }, [SourceNames.Uia], 1);
        f.Apply(Typed(new RawValue.Plain("1200")));
        Assert.True(f.LastHadWindowData);
        f.Apply(Typed(new RawValue.Label("on")));
        Assert.False(f.LastHadWindowData);
        Assert.IsType<RawValue.Masked>(Filter("app.exe").Apply(Typed(new RawValue.Plain("1200")))!.Event.After); // value-denied app
    }

    /// <summary>Prune-minors 1: the probe kept content names (window on when it mapped), the window is closed at the
    /// event's time when the filter sees it: the names are dropped, and the event is still flagged (element table).</summary>
    [Fact]
    public void ContentNamesMappedInTheWindowAreDroppedWhenItHasEndedByEventTime()
    {
        var w = new ValuePermission();
        w.Grant(TimeSpan.FromMinutes(5), T0);
        var f = new PrivacyFilter(new PrivacyOptions
        {
            AllowedApps = new(["*"], StringComparer.OrdinalIgnoreCase),
            AllowedDomains = new Truestep.Record.Browser.DomainList(["orders.example.com"]),
            ValuePermission = w,
        });
        FusedEvent Click(DateTimeOffset t) => new(
            new RawEvent(SourceNames.Browser, t, "click", new RawSubject("Element")
            {
                Ref = "e7", Name = "Yamada Taro", Path = "/Row[@Name='ACME']/Hyperlink[@Name='Yamada Taro']", Url = "https://orders.example.com/orders",
                HasContentNames = true, LabelOnlyName = null, LabelOnlyPath = "/Row/Hyperlink",
            }) { App = new RawApp(1, "msedge.exe") }, [SourceNames.Browser], 1);
        var inside = f.Apply(Click(T0.AddMinutes(1)))!.Event;
        Assert.Equal("Yamada Taro", inside.Subject.Name);
        Assert.True(f.LastHadWindowData);
        var after = f.Apply(Click(T0.AddMinutes(6)))!.Event;               // the window ended before this event
        Assert.Null(after.Subject.Name);
        Assert.Equal("/Row/Hyperlink", after.Subject.Path);
        Assert.True(f.LastHadWindowData);                                  // flagged: the element entry may hold the names
    }

    /// <summary>Browsers: the desktop sources never read values there — not the address bar (full URLs with query
    /// strings), not web content (a card number field) — even in the value window; password first, as everywhere.</summary>
    [Fact]
    public void DesktopSourcesNeverReadValuesInBrowsers()
    {
        var policy = new ValuePolicy(readValues: false, null, () => true);  // the value window is on
        var omnibox = new ElementInfo { ControlTypeId = UiaIds.EditType, AutomationId = "view_1017", FrameworkId = "Views", HasValue = true };
        var cardField = new ElementInfo { ControlTypeId = UiaIds.EditType, AutomationId = "cc-number", FrameworkId = "Chrome", HasValue = true };
        var pin = new ElementInfo { ControlTypeId = UiaIds.EditType, FrameworkId = "Chrome", HasValue = true, IsPassword = true };
        foreach (var exe in new[] { @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "chrome.exe", "FIREFOX.EXE" })
        {
            Assert.Equal("browser", policy.DenyReason(omnibox, exe));
            Assert.Equal("browser", policy.DenyReason(cardField, exe));
            Assert.Equal("password", policy.DenyReason(pin, exe));
        }
        Assert.Null(policy.DenyReason(cardField, "SampleOrderApp.exe"));    // an ordinary application in the window

        // and a value a desktop source reported for a browser anyway is not kept as text by the filter
        var w = new ValuePermission();
        w.Grant(TimeSpan.FromMinutes(5), T0);
        var f = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["*"], StringComparer.OrdinalIgnoreCase), ValuePermission = w });
        var url = new FusedEvent(new RawEvent(SourceNames.Uia, T0.AddMinutes(1), "value_change", new RawSubject("Element") { Ref = "e1", ControlType = "Edit", AutomationId = "view_1017" })
            { App = new RawApp(1, "msedge.exe"), After = new RawValue.Plain("localhost:8765/orders/48213#/orders/123?x=1") }, [SourceNames.Uia], 1);
        var after = f.Apply(url)!.Event.After;
        Assert.IsType<RawValue.Masked>(after);
        Assert.False(f.LastHadWindowData);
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

    private static RawEvent Typed(double s, string text) =>
        new(SourceNames.Uia, T0.AddSeconds(s), "value_change", new RawSubject("Element") { Ref = "e1", ControlType = "Edit" }) { App = App, After = new RawValue.Plain(text) };

    private static readonly Func<JsonObject, bool> ValuesOn = WatchedSink.Verb("values_on");

    /// <summary>Records <paramref name="events"/> and stops once they are all in and <paramref name="until"/> (given the
    /// sink, to wait for what the pipeline wrote) has completed; by default once the value window was opened.</summary>
    private Task<List<JsonNode>> Run(ValuePermission permission, params RawEvent[] events) =>
        Run(permission, sink => sink.WhenWritten(ValuesOn), events);

    private static async Task<List<JsonNode>> Run(ValuePermission permission, Func<WatchedSink, Task> until, params RawEvent[] events)
    {
        var now = T0;
        var sw = new StringWriter();
        var src = new ScriptedSource(events);
        using (var jsonl = new JsonlWriter(sw))
        {
            var writer = new WatchedSink(jsonl);
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-x",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = permission },
                Clock = () => now = now.AddMilliseconds(200),
                Tick = ValueSettleTests.FastTick,
                Values = permission,
            }, writer).RunUntilAsync(Task.WhenAll(src.Written, until(writer)));
        }
        return sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
    }

    private static string? AfterText(JsonNode e) => e["after"] is JsonObject a && (string?)a["kind"] == "Text" ? (string?)a["text"] : null;

    [Fact]
    public async Task ValuesAreTextOnlyInsideTheWindowAndALockEndsIt()
    {
        var permission = new ValuePermission(_root);
        permission.Start(5, T0.AddSeconds(0.5));
        var lockEvent = new RawEvent(SourceNames.Session, T0.AddSeconds(3.5), "session_lock", new RawSubject("Session"))
        { Payload = new JsonObject { ["kind"] = "Session" } };
        // stopped once the lock has ended the window (while recording, not by the stop)
        var events = await Run(permission, sink => sink.WhenWritten(WatchedSink.Verb("values_off")),
            Typed(0.2, "before"), Typed(0.6, "inside"), Typed(3.0, "late"), lockEvent, Typed(4.5, "after"));
        var verbs = events.Select(e => (string)e["verb"]!).ToList();
        int on = verbs.IndexOf("values_on"), off = verbs.IndexOf("values_off");
        Assert.True(on >= 0 && off > on, string.Join(",", verbs));
        var typed = events.Where(e => (string)e["verb"]! == "value_change").ToList();
        // "inside" settled (nothing followed within 1.5 s); "late" was not settled when the lock came: not read
        Assert.Equal([null, "inside", null, null], typed.Select(AfterText));
        Assert.Equal("NotRead", (string?)typed[2]["after"]);
        Assert.Equal("Masked", (string)typed[3]["after"]!["kind"]!);
        Assert.Equal("session", (string)events[off]["payload"]!["reason"]!);
        Assert.Equal(T0.AddSeconds(0.5), DateTimeOffset.Parse((string)events[off]["payload"]!["since"]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(permission.Read(T0.AddSeconds(3)));               // the lock deleted the file
        Assert.False(permission.IsActive(T0.AddSeconds(3.6)));        // ended at the lock
        Assert.True(permission.IsActive(T0.AddSeconds(3.4)));
        // the markers carry the window's own times
        Assert.Equal(T0.AddSeconds(0.5), DateTimeOffset.Parse((string)events[on]["t"]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(T0.AddSeconds(3.5), DateTimeOffset.Parse((string)events[off]["t"]!, System.Globalization.CultureInfo.InvariantCulture));
        // every event is valid against the schema (new verbs, Recording payload)
        foreach (var e in events) Assert.Empty(Repo.SchemaErrors(e));
    }

    /// <summary>Review major 2: a renewal gets its own values_on, and the old window's values_off is placed where the
    /// new one starts; both carry the window id as subject.ref.</summary>
    [Fact]
    public async Task ARenewalIsVisibleAndItsMarkersArePairedById()
    {
        var permission = new ValuePermission(_root);
        var first = permission.Start(5, T0.AddSeconds(0.5));
        var events = await Run(permission, async sink =>
        {
            await sink.WhenWritten(ValuesOn);                                                // the first window is seen
            new ValuePermission(_root).Grant(TimeSpan.FromMinutes(10), T0.AddSeconds(1)); // `truestep-record values --for 10`
            await sink.WhenWritten(ValuesOn, count: 2);                                      // and the renewal
        }, Typed(0.2, "x"));
        var markers = events.Where(e => ((string)e["verb"]!).StartsWith("values_", StringComparison.Ordinal)).ToList();
        Assert.Equal(["values_on", "values_off", "values_on", "values_off"], markers.Select(e => (string)e["verb"]!));
        Assert.Equal("v-" + first.Id, (string)markers[0]["subject"]!["ref"]!);
        Assert.Equal((string)markers[0]["subject"]!["ref"]!, (string)markers[1]["subject"]!["ref"]!);
        Assert.NotEqual((string)markers[0]["subject"]!["ref"]!, (string)markers[2]["subject"]!["ref"]!);
        Assert.Equal("restarted", (string)markers[1]["payload"]!["reason"]!);
        var t = (JsonNode e) => DateTimeOffset.Parse((string)e["t"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(t(markers[1]) <= t(markers[2]));                    // the old window ends where the new one starts
    }

    [Fact]
    public async Task APermissionLeftWhenTheRecordingStopsIsEnded()
    {
        var permission = new ValuePermission(_root);
        permission.Start(5, T0);
        int changes = 0;
        permission.Changed += (_, _) => changes++;
        var events = await Run(permission, Typed(0.2, "x"));
        Assert.Contains(events, e => (string)e["verb"]! == "values_off" && (string)e["payload"]!["reason"]! == "recording stopped");
        Assert.True(permission.ReadState()!.Ended);                     // a tombstone, never a deleted file
        Assert.True(changes >= 1);
        Assert.Null(permission.Current(T0.AddMinutes(1)));
    }
}
