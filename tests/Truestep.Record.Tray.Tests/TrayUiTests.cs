using System.Drawing;
using Xunit;

namespace Truestep.Record.Tray.Tests;

/// <summary>Found on a real machine: a UI Automation Invoke of "Ask an AI…" did not return while the dialog it opened
/// was up, and every further UIA call into the tray took seconds; at 640×480 the dialog's buttons were under the
/// taskbar.</summary>
public class TrayUiTests
{
    /// <summary>Collects posted callbacks instead of running them (a UI thread's queue).</summary>
    private sealed class QueueContext : SynchronizationContext
    {
        public readonly List<(SendOrPostCallback cb, object? state)> Posted = [];
        public override void Post(SendOrPostCallback d, object? state) => Posted.Add((d, state));
    }

    [Fact]
    public void MenuCommandsRunAfterTheClickReturned()
    {
        var previous = SynchronizationContext.Current;
        var queue = new QueueContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(queue);
            object? seenSender = null;
            int runs = 0;
            var handler = MenuCommands.Deferred((s, _) => { runs++; seenSender = s; });
            handler("item", EventArgs.Empty);
            Assert.Equal(0, runs);              // the click (a UIA Invoke) returns before the command runs
            Assert.Single(queue.Posted);
            queue.Posted[0].cb(queue.Posted[0].state);
            Assert.Equal(1, runs);
            Assert.Equal("item", seenSender);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    /// <summary>Delete all data, then Exit, posted in one turn: when Exit's turn comes the purge has disabled it (or
    /// the app is exiting), so it does not run inside the purge's confirmation box.</summary>
    [Fact]
    public void APostedCommandRunsOnlyIfItMayStillRun()
    {
        var previous = SynchronizationContext.Current;
        var queue = new QueueContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(queue);
            bool exitEnabled = true;
            var ran = new List<string>();
            var purge = MenuCommands.Deferred((_, _) => { ran.Add("purge"); exitEnabled = false; }, () => true);
            var exit = MenuCommands.Deferred((_, _) => ran.Add("exit"), () => exitEnabled);
            purge(null, EventArgs.Empty);
            exit(null, EventArgs.Empty);        // clicked while it was still enabled
            Assert.Empty(ran);
            foreach (var (cb, state) in queue.Posted.ToList()) cb(state);
            Assert.Equal(["purge"], ran);       // checked when it runs, not when it was clicked

            SynchronizationContext.SetSynchronizationContext(null);
            MenuCommands.Deferred((_, _) => ran.Add("direct"), () => false)(null, EventArgs.Empty);
            Assert.Equal(["purge"], ran);       // also without a message loop
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Fact]
    public void WithoutAMessageLoopTheCommandRunsAtOnce()
    {
        var previous = SynchronizationContext.Current;
        try
        {
            int runs = 0;
            SynchronizationContext.SetSynchronizationContext(null);
            MenuCommands.Deferred((_, _) => runs++)(null, EventArgs.Empty);
            // the base context would run it on the thread pool, not on the UI thread: run it here instead
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            MenuCommands.Deferred((_, _) => runs++)(null, EventArgs.Empty);
            Assert.Equal(2, runs);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Fact]
    public void DialogsFitTheWorkingArea()
    {
        // 640×480 with a 40 px taskbar at the bottom: the Ask-an-AI dialog (660×500 at its minimum size) was cut off
        var area = new Rectangle(0, 0, 640, 440);
        var (bounds, min) = TrayLayout.Fit(new Rectangle(-10, -10, 660, 500), new Size(660, 500), area);
        Assert.Equal(new Rectangle(0, 0, 640, 440), bounds);
        Assert.Equal(new Size(640, 440), min);
        Assert.True(area.Contains(bounds));

        // a dialog that fits keeps its size and place
        var big = new Rectangle(0, 0, 1920, 1040);
        var settings = new Rectangle(660, 190, 600, 660);
        Assert.Equal((settings, new Size(400, 300)), TrayLayout.Fit(settings, new Size(400, 300), big));

        // too tall only: shortened in place when the shortened window lies inside the working area
        var (tall, _) = TrayLayout.Fit(new Rectangle(100, 0, 600, 900), Size.Empty, new Rectangle(0, 0, 1024, 728));
        Assert.Equal(new Rectangle(100, 0, 600, 728), tall);

        // a secondary screen left of the primary one (negative coordinates), taskbar on top
        var left = new Rectangle(-1280, 40, 1280, 984);
        var (moved, _) = TrayLayout.Fit(new Rectangle(-200, 500, 860, 680), new Size(640, 480), left);
        Assert.True(left.Contains(moved));
        Assert.Equal(new Size(860, 680), moved.Size);
    }
}
