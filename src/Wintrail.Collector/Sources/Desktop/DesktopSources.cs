using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Desktop.Os;

namespace Wintrail.Collector.Sources.Desktop;

/// <summary>The desktop sources of one recording, sharing one <see cref="DesktopContext"/> (refs, value policy,
/// responsiveness, UIA subscriptions). The context is also the element catalog for elements.json.</summary>
public static class DesktopSources
{
    public static IReadOnlyList<ISource> Create(DesktopContext context) =>
    [
        new UiaSource(context),          // first: the WinEvent source asks it for window subscriptions
        new WinEventSource(context),
        new MsaaSource(context),
        new InputSource(context),
        new ClipboardSource(context),
        new SessionSource(context),
        new ResponsivenessSource(context),
        new FileSystemSource(context.Options, context.Clock),
    ];
}
