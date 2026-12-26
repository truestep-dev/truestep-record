namespace Truestep.Record.Tray;

/// <summary>
/// How the tray's menu items (and buttons that open a window) run their commands: after the click has returned, not
/// inside it.
/// <para>
/// A command that opens a modal window (<c>ShowDialog</c>, a message box) runs a nested message loop until the window
/// closes. When the click came through UI Automation (a screen reader, an automation tool: <c>InvokePattern.Invoke</c>
/// on the menu item), WinForms calls the click handler inside that Invoke, so the Invoke would not return until the
/// dialog closed, and while the tray's UI thread is nested inside it every further UI Automation call into the tray's
/// windows waits for timeouts (seconds per call). UI Automation expects Invoke to return at once; posting the command
/// to the UI thread's queue makes it so.
/// </para>
/// <para>
/// A posted command no longer has the menu's protection that a disabled item cannot be clicked: two clicks posted in
/// one turn (Delete all data, then Exit) would otherwise run the second inside the first one's confirmation box. So
/// the command runs only if <c>mayRun</c> still says so when its turn comes (the item still enabled, the app not
/// exiting).
/// </para>
/// </summary>
public static class MenuCommands
{
    /// <summary>A click handler that posts <paramref name="command"/> to the current synchronization context (the UI
    /// thread's queue) and returns; without one (no message loop) it runs the command directly. Either way the command
    /// runs only if <paramref name="mayRun"/> (checked when it runs) is true.</summary>
    public static EventHandler Deferred(EventHandler command, Func<bool>? mayRun = null) => (sender, e) =>
    {
        void Run() { if (mayRun?.Invoke() ?? true) command(sender, e); }
        if (SynchronizationContext.Current is { } ui && ui.GetType() != typeof(SynchronizationContext))
            ui.Post(_ => Run(), null);
        else Run();
    };
}
