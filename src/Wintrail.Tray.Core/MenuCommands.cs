namespace Wintrail.Tray;

/// <summary>
/// How the tray's menu items run their commands: after the click has returned, not inside it.
/// <para>
/// A command that opens a modal window (<c>ShowDialog</c>, a message box) runs a nested message loop until the window
/// closes. When the click came through UI Automation (a screen reader, an automation tool: <c>InvokePattern.Invoke</c>
/// on the menu item), WinForms calls the click handler inside that Invoke, so the Invoke would not return until the
/// dialog closed, and while the tray's UI thread is nested inside it every further UI Automation call into the tray's
/// windows waits for timeouts (seconds per call). UI Automation expects Invoke to return at once; posting the command
/// to the UI thread's queue makes it so.
/// </para>
/// </summary>
public static class MenuCommands
{
    /// <summary>A click handler that posts <paramref name="command"/> to the current synchronization context (the UI
    /// thread's queue) and returns; without one (no message loop) it runs the command directly.</summary>
    public static EventHandler Deferred(EventHandler command) => (sender, e) =>
    {
        if (SynchronizationContext.Current is { } ui && ui.GetType() != typeof(SynchronizationContext))
            ui.Post(_ => command(sender, e), null);
        else command(sender, e);
    };
}
