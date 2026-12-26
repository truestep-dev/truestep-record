using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Excel;
using Xunit;

namespace Truestep.Record.Collector.Tests;

public class DispIdContractTests
{
    private static Dictionary<int, string> ExcelTypelib() => AppEventIds.Names.ToDictionary(kv => kv.Key, kv => kv.Value);

    [Fact]
    public void MatchingTypelibHasNoProblems() =>
        Assert.Empty(AppEventIds.VerifySubscribed(ExcelTypelib(), AppEventIds.Names.Keys));

    [Fact]
    public void MovedDispIdOfASubscribedEventIsAProblem()
    {
        var tl = ExcelTypelib();
        tl.Remove(AppEventIds.SheetChange);
        tl[AppEventIds.SheetChange + 0x1000] = "SheetChange";
        var problems = AppEventIds.VerifySubscribed(tl, new[] { AppEventIds.SheetChange, AppEventIds.WorkbookAfterSave });
        Assert.Equal(new[] { "SheetChange: ours=0x61C typelib=0x161C" }, problems);
    }

    [Fact]
    public void MissingEventIsAProblem_UnsubscribedMismatchIsNot()
    {
        var tl = ExcelTypelib();
        tl.Remove(AppEventIds.WorkbookAfterSave);
        Assert.Equal(new[] { "WorkbookAfterSave: missing in typelib" },
            AppEventIds.VerifySubscribed(tl, new[] { AppEventIds.WorkbookAfterSave }));
        Assert.Empty(AppEventIds.VerifySubscribed(tl, new[] { AppEventIds.SheetChange }));
    }
}

public class ExcelValueTests
{
    [Fact]
    public void CellValuesBecomeTypedPlainValuesForThePrivacyFilter()
    {
        Assert.Equal(RawValue.EmptyValue, ExcelAttachment.ToRawValue(null));
        Assert.Equal(new RawValue.Plain("12.5", "number"), ExcelAttachment.ToRawValue(12.5));
        Assert.Equal(new RawValue.Plain("TRUE", "bool"), ExcelAttachment.ToRawValue(true));
        Assert.Equal(new RawValue.Plain("-2146826246", "error"), ExcelAttachment.ToRawValue(-2146826246));
        Assert.Equal(new RawValue.Plain("abc"), ExcelAttachment.ToRawValue("abc"));
    }
}

public class QueuedEventTests
{
    private sealed class Fake(string name) { public override string ToString() => name; }

    [Fact]
    public void QueuedEventOwnsItsComArgumentsAndHandlersOnlyBorrow()
    {
        var sheet = new Fake("Sheet1");
        var mark = Truestep.Record.Com.ComLeakTracker.Mark();
        var ev = new QueuedEvent(new object?[] { Truestep.Record.Com.Com.CreateOwner<object>(sheet), true });
        Assert.Same(sheet, ev.Obj(0).Value);
        Assert.Equal(true, ev.Scalar(1));
        Assert.Null(ev.Scalar(0));
        Assert.True(ev.Obj(1).IsNull);
        ev.Dispose();
        ev.Dispose();
        Truestep.Record.Com.ComLeakTracker.AssertNoLeaks(mark);
    }
}

public class ExcelSourceWindowsTests
{
    /// <summary>Smoke test on a real Windows desktop: starts discovery and stops cleanly (Excel need not be running).</summary>
    [WindowsFact]
    public async Task StartsAndStopsWithoutLeaks()
    {
        var src = new ExcelSource(new ExcelSourceOptions { PollInterval = TimeSpan.FromMilliseconds(200) });
        var ch = System.Threading.Channels.Channel.CreateUnbounded<RawEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await src.RunAsync(ch.Writer, cts.Token);
        Assert.Equal(0, Truestep.Record.Com.ComLeakTracker.ReleaseErrors);
    }
}

/// <summary>M5 (review): Excel was attached and read even when EXCEL.EXE was not allowed or on the value deny list.</summary>
public class ExcelPrivacyGateTests
{
    private static bool Allow(string exe, params string[] allowed) =>
        new PrivacyOptions { AllowedApps = new(allowed, StringComparer.OrdinalIgnoreCase) }.AllowsApp(exe);

    [Fact]
    public void ExcelIsAttachedOnlyWhenAllowedAndReadOnlyWhenValuesMayBeRead()
    {
        var notAllowed = ExcelSourceOptions.ForPrivacy(e => Allow(e, "notepad.exe"), true, [], _ => { });
        Assert.False(notAllowed.Enabled);
        var allowed = ExcelSourceOptions.ForPrivacy(e => Allow(e, "excel.exe"), true, ["OUTLOOK.EXE"], _ => { });
        Assert.True(allowed.Enabled);
        Assert.True(allowed.ReadValues);
        Assert.False(ExcelSourceOptions.ForPrivacy(e => Allow(e, "*"), true, ["excel.exe"], _ => { }).ReadValues);  // deny list
        Assert.False(ExcelSourceOptions.ForPrivacy(e => Allow(e, "*"), false, [], _ => { }).ReadValues);
    }

    [Fact]
    public async Task ANotAllowedExcelSourceSaysUnavailableWithoutLookingForExcel()
    {
        var src = new ExcelSource(new ExcelSourceOptions { Enabled = false });
        await src.RunAsync(System.Threading.Channels.Channel.CreateUnbounded<RawEvent>().Writer, CancellationToken.None);
        Assert.Equal(HealthState.Unavailable, src.Health.State);
        Assert.Equal(0, src.AttachedNow);                                                    // per instance, not static
        Assert.Equal(0, new ExcelSource(new ExcelSourceOptions()).AttachedNow);
    }
}

/// <summary>Found in a Windows recording: the Com source went Degraded from RPC_E_CALL_REJECTED while Excel showed a modal dialog.</summary>
public class ExcelBusyTests
{
    [Fact]
    public void BusyRefusalsAreCountedWithoutDegrading()
    {
        Assert.True(ExcelBusy.IsBusy(unchecked((int)0x80010001)));   // RPC_E_CALL_REJECTED
        Assert.True(ExcelBusy.IsBusy(unchecked((int)0x8001010A)));   // RPC_E_SERVERCALL_RETRYLATER
        Assert.True(ExcelBusy.IsBusy(unchecked((int)0x800AC472)));   // VBA_E_IGNORE (cell in edit mode)
        Assert.False(ExcelBusy.IsBusy(unchecked((int)0x80020009)));  // DISP_E_EXCEPTION: a real fault
        var h = new SourceHealth();
        h.RecordBusy();
        h.RecordBusy();
        Assert.Equal((HealthState.Healthy, 2L, 0L), (h.State, h.Busy, h.Errors));
        h.RecordError("WorkbookBeforeSave: 0x80020009");
        Assert.Equal(HealthState.Degraded, h.State);
    }
}
