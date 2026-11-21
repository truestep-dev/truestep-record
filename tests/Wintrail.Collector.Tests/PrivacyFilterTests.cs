using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Xunit;

namespace Wintrail.Collector.Tests;

public class PrivacyFilterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    private static PrivacyOptions Opts(params string[] apps) => new()
    {
        AllowedApps = new(apps, StringComparer.OrdinalIgnoreCase),
        HashKey = Key,
        UserProfile = @"C:\Users\someone",
        AllowedFolders = [@"C:\Users\someone\Documents"],
    };

    private static FusedEvent F(RawEvent e) => new(e, [e.Source], 1);

    private static RawEvent ValueChange(string exe, RawValue after) =>
        new(SourceNames.Uia, T0, "value_change", new RawSubject("Element") { Ref = "e1" }) { App = new RawApp(1, @"C:\Program Files\App\" + exe), After = after };

    [Fact]
    public void NothingIsRecordedByDefault()
    {
        var p = new PrivacyFilter(new PrivacyOptions { HashKey = Key });
        Assert.Null(p.Apply(F(ValueChange("EXCEL.EXE", RawValue.NotReadValue))));
        Assert.Equal(1, p.Dropped);
    }

    [Fact]
    public void AllowedAppIsRecordedWithExeFileNameOnly()
    {
        var p = new PrivacyFilter(Opts("excel.exe"));
        var r = p.Apply(F(ValueChange("EXCEL.EXE", RawValue.NotReadValue)));
        Assert.Equal("EXCEL.EXE", r!.Event.App!.Exe);
    }

    [Fact]
    public void DeniedAppsWinOverWildcard()
    {
        var p = new PrivacyFilter(Opts("*"));
        Assert.Null(p.Apply(F(ValueChange("KeePass.exe", RawValue.NotReadValue))));
        Assert.NotNull(p.Apply(F(ValueChange("notepad.exe", RawValue.NotReadValue))));
    }

    [Fact]
    public void ReadValuesAreMaskedWithAKeyedHash()
    {
        var p = new PrivacyFilter(Opts("app.exe"));
        var a = (RawValue.Masked)p.Apply(F(ValueChange("app.exe", new RawValue.Plain("ACME Corp."))))!.Event.After!;
        var b = (RawValue.Masked)p.Apply(F(ValueChange("app.exe", new RawValue.Plain("ACME Corp."))))!.Event.After!;
        Assert.Equal(10, a.Length);
        Assert.Matches("^hmac:[0-9a-f]{16}$", a.Hash!);
        Assert.Equal(a.Hash, b.Hash); // equal values can be matched (copy here == paste there) without content

        var other = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "app.exe" }, HashKey = new byte[32] });
        var c = (RawValue.Masked)other.Apply(F(ValueChange("app.exe", new RawValue.Plain("ACME Corp."))))!.Event.After!;
        Assert.NotEqual(a.Hash, c.Hash); // different installation key, unlinkable
    }

    [Fact]
    public void PasswordsAreNeverHashedOrShown()
    {
        var opts = Opts("app.exe");
        opts.ValueApps.Add("app.exe");
        var p = new PrivacyFilter(opts);
        var v = p.Apply(F(ValueChange("app.exe", new RawValue.Plain("hunter2", IsPassword: true))))!.Event.After;
        var m = Assert.IsType<RawValue.Masked>(v);
        Assert.Null(m.Hash);
    }

    [Fact]
    public void ValueAllowlistedAppsKeepTextButPatternsAreRedacted()
    {
        var opts = Opts("app.exe");
        opts.ValueApps.Add("app.exe");
        var p = new PrivacyFilter(opts);
        var v = p.Apply(F(ValueChange("app.exe", new RawValue.Plain("call 03-1234-5678 or mail a.b@example.com"))))!.Event.After;
        Assert.Equal(new RawValue.Plain("call [number] or mail [email]"), v);
    }

    [Fact]
    public void ProfileDirectoryBecomesTildeAndFilesOutsideAllowedFoldersAreDropped()
    {
        var p = new PrivacyFilter(Opts());
        var inside = new RawEvent(SourceNames.FileSystem, T0, "file_changed", new RawSubject("File") { Path = @"C:\Users\someone\Documents\a.xlsx" });
        var outside = inside with { Subject = new RawSubject("File") { Path = @"C:\Users\someone\Desktop\b.xlsx" } };
        Assert.Equal(@"~\Documents\a.xlsx", p.Apply(F(inside))!.Event.Subject.Path);
        Assert.Null(p.Apply(F(outside)));
    }

    [Fact]
    public void UrlsLoseQueryAndFragment()
    {
        var p = new PrivacyFilter(Opts("msedge.exe"));
        var e = new RawEvent(SourceNames.Browser, T0, "navigate", new RawSubject("Element") { Url = "https://portal.example.com/orders?id=123&token=abc#top" })
        { App = new RawApp(1, "msedge.exe") };
        Assert.Equal("https://portal.example.com/orders", p.Apply(F(e))!.Event.Subject.Url);
    }

    [Fact]
    public void DialogTextsAreRedactedAndCapped()
    {
        var opts = Opts("app.exe");
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = opts.AllowedApps, MaxTextLength = 20 });
        var e = new RawEvent(SourceNames.Uia, T0, "dialog_open", new RawSubject("Dialog"))
        {
            App = new RawApp(1, "app.exe"),
            Payload = new JsonObject { ["kind"] = "Dialog", ["buttons"] = new JsonArray("OK"), ["text"] = new JsonArray("Sent to someone@example.com successfully, all done"),
                ["title"] = "Mail to a.b@example.com", ["owner"] = new JsonObject { ["pid"] = 1, ["exe"] = @"C:\Program Files\App\app.exe", ["title"] = "Main" } },
        };
        var payload = p.Apply(F(e))!.Event.Payload!;
        Assert.Equal("Sent to [email] succ…", (string?)payload["text"]!.AsArray()[0]);
        Assert.Equal("Mail to [email]", (string?)payload["title"]);
        Assert.Equal("app.exe", (string?)payload["owner"]!["exe"]);
    }

    [Fact]
    public void RecorderAndSessionEventsNeedNoApp()
    {
        var p = new PrivacyFilter(new PrivacyOptions());
        Assert.NotNull(p.Apply(F(new RawEvent(SourceNames.Session, T0, "session_lock", new RawSubject("Session")))));
        Assert.NotNull(p.Apply(F(new RawEvent(SourceNames.Recorder, T0, "mark", new RawSubject("Recording")))));
        Assert.Null(p.Apply(F(new RawEvent(SourceNames.Clipboard, T0, "clipboard_update", new RawSubject("Clipboard")))));
    }
}
