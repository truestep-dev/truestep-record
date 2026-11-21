using System.Threading.Channels;
using Wintrail.Collector.Pipeline;

namespace Wintrail.Collector.Sources;

/// <summary>
/// Placeholder for a source whose implementation is being validated in a separate Windows prototype. It reports
/// itself as <see cref="HealthState.Unavailable"/> so recordings say "not observed" instead of "nothing happened".
/// </summary>
/// <remarks>
/// TODO(port): the WinEvent / UIA / MSAA / clipboard / file / session / IME prototype is being re-tested (it now adds
/// UIA event subscriptions, which WPF text boxes need: they raise no WinEvents for focus/value changes). Its code will
/// be ported here once that retest finishes. Contract to keep when porting:
///   * hooks and callbacks only enqueue (WinEvent/shell/session/clipboard on one message-loop thread);
///   * UIA runs off the hook thread (MTA worker) with per-call timeouts; timeouts produce partial events;
///   * no full tree walks on the event path; back off when the target's UI thread is slow (responsiveness ping);
///   * values are not read unless enabled, and never for known-dangerous controls (e.g. auto-complete fields);
///   * mouse: button presses only, no movement.
/// </remarks>
public sealed class PendingSource(string name, string description) : ISource
{
    public string Name { get; } = name;
    public string Description { get; } = description;
    public SourceHealth Health { get; } = new() { State = HealthState.Unavailable, Detail = "not implemented yet (pending port)" };

    public Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The sources still to be ported, in planned order.</summary>
    public static IReadOnlyList<ISource> All() =>
    [
        new PendingSource(SourceNames.WinEvent, "window show/hide/foreground, dialogs, menus (SetWinEventHook)"),
        new PendingSource(SourceNames.Uia, "focus, value/name changes, structure changes, dialog contents (UI Automation)"),
        new PendingSource(SourceNames.Msaa, "names/values in legacy Win32/VB6/Delphi apps (IAccessible)"),
        new PendingSource(SourceNames.Clipboard, "clipboard updates: formats, length, keyed hash"),
        new PendingSource(SourceNames.FileSystem, "file create/change/delete/rename in allowed folders"),
        new PendingSource(SourceNames.Session, "lock/unlock, remote connect/disconnect, sleep/resume"),
        new PendingSource(SourceNames.Input, "click/key/paste facts (never key contents)"),
    ];
}
