namespace Truestep.Record.Tray;

public enum TrayIconKind
{
    /// <summary>Red dot: recording.</summary>
    Recording,
    /// <summary>Grey with pause bars: paused (events are discarded).</summary>
    Paused,
    /// <summary>Red dot with a white ring: recording, and typed values are recorded (time-boxed permission).</summary>
    RecordingValues,
    /// <summary>Amber warning: a source cannot see, or the recorder failed.</summary>
    Error,
    /// <summary>Grey ring: not recording (no consent, stopped, another recorder runs).</summary>
    Idle,
}

/// <summary>What the tray app knows at one moment (polled every couple of seconds).</summary>
public sealed record TrayInputs
{
    public RecorderPhase Phase { get; init; }
    public bool MayRecord { get; init; }
    public bool Paused { get; init; }
    public DateTimeOffset? PausedUntil { get; init; }
    public long EventsToday { get; init; }
    public long Bytes { get; init; }
    /// <summary>Sources that are unavailable or stopped.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];
    public string? Error { get; init; }
    /// <summary>End of the time-boxed value permission while it is on.</summary>
    public DateTimeOffset? ValuesUntil { get; init; }
    public DateTimeOffset Now { get; init; } = DateTimeOffset.Now;
    /// <summary>Rows of the observation quality report of the recording stopped last (null or 0 = nothing to check).</summary>
    public int? QualityToCheck { get; init; }
}

/// <summary>The icon, tooltip and menu item states derived from <see cref="TrayInputs"/> (pure; the WinForms layer only
/// copies these onto the controls).</summary>
public sealed record TrayMenuState
{
    /// <summary>Windows limits a notify icon's tooltip to 127 characters.</summary>
    public const int MaxTooltip = 127;

    public required TrayIconKind Icon { get; init; }
    public required string Tooltip { get; init; }
    public required string StatusLine { get; init; }
    public required string TodayLine { get; init; }
    /// <summary>Why the icon shows an error (sources that cannot see, or the failure), or null.</summary>
    public string? ProblemLine { get; init; }
    public bool CanPause { get; init; }
    public bool CanResume { get; init; }
    public bool CanMark { get; init; }
    /// <summary>Clicking the status line restarts the recorder (after a failure, or when another recorder went away).</summary>
    public bool CanRetry { get; init; }
    /// <summary>"Recording typed values (n min left)" while the value permission is on, else null.</summary>
    public string? ValuesLine { get; init; }
    public bool CanStartValues { get; init; }
    public bool CanStopValues { get; init; }
    /// <summary>"Stop recording" while a recording runs (also while paused).</summary>
    public bool CanStop { get; init; }
    /// <summary>"Start recording" after the user stopped it (the recording was agreed to).</summary>
    public bool CanStart { get; init; }
    /// <summary>"Observation quality: n to check — open" after a stopped recording had rows, else null.</summary>
    public string? QualityLine { get; init; }

    public static TrayMenuState From(TrayInputs i, TrayText t)
    {
        bool running = i.Phase == RecorderPhase.Running;
        bool paused = running && i.Paused;
        string status = i.Phase switch
        {
            RecorderPhase.Running when paused => i.PausedUntil is { } until ? t.PausedUntil(until) : t.Paused,
            RecorderPhase.Running => t.Recording,
            RecorderPhase.Busy => t.NotRecordingBusy,
            RecorderPhase.Failed => t.NotRecordingFailed,
            _ when !i.MayRecord => t.NotRecordingNoConsent,
            _ => t.Stopped,
        };
        string? problem = i.Phase == RecorderPhase.Failed ? i.Error
            : running && i.Problems.Count > 0 ? t.SourcesUnavailable(string.Join(", ", i.Problems))
            : null;
        string? valuesLine = running && !paused && i.ValuesUntil is { } vu && vu > i.Now
            ? t.ValuesActive((int)Math.Ceiling((vu - i.Now).TotalMinutes)) : null;
        var icon = i.Phase switch
        {
            RecorderPhase.Failed => TrayIconKind.Error,
            RecorderPhase.Running when paused => TrayIconKind.Paused,
            RecorderPhase.Running when i.Problems.Count > 0 => TrayIconKind.Error,
            RecorderPhase.Running when valuesLine != null => TrayIconKind.RecordingValues,
            RecorderPhase.Running => TrayIconKind.Recording,
            _ => TrayIconKind.Idle,
        };
        var today = t.TodayLine(i.EventsToday, TrayText.Size(i.Bytes));
        var tooltip = $"{t.AppTitle}: {status}\n{today}";
        if (valuesLine != null) tooltip = $"{t.AppTitle}: {status}\n{valuesLine}\n{today}";
        if (problem != null) tooltip += "\n" + problem;
        return new TrayMenuState
        {
            Icon = icon,
            Tooltip = tooltip.Length <= MaxTooltip ? tooltip : tooltip[..(MaxTooltip - 1)] + "…",
            StatusLine = status,
            TodayLine = today,
            ProblemLine = problem,
            CanPause = running && !paused,
            CanResume = running && paused,
            CanMark = running && !paused,
            CanRetry = i.MayRecord && i.Phase is RecorderPhase.Failed or RecorderPhase.Busy,
            ValuesLine = valuesLine,
            CanStartValues = running && !paused,
            CanStopValues = valuesLine != null,
            CanStop = running,
            CanStart = i.MayRecord && i.Phase == RecorderPhase.Stopped,
            QualityLine = i.QualityToCheck is > 0 and var n ? t.QualityMenu(n) : null,
        };
    }
}
