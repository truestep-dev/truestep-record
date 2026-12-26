using System.Diagnostics;
using Microsoft.Win32;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Collector.Sources.Desktop.Os;
using Truestep.Record.Store;

namespace Truestep.Record.Tray;

/// <summary>
/// The notification-area icon and its menu. Runs the recorder in this process (<see cref="RecorderController"/>), polls
/// its state every 2 s and the store's numbers every 10 s (off the UI thread). Only this app's own windows are shown or
/// focused; nothing here touches the observed applications.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private static readonly TimeSpan StatsInterval = TimeSpan.FromSeconds(10);
    private const int MaxMarkLength = 100;

    private readonly TrayText _t;
    private readonly RecordingStore _store;
    private readonly TraySettingsStore _settingsStore;
    private readonly TrayLog _log;
    private readonly StartupRegistration _startup;
    private readonly RecorderController _recorder;
    private volatile Truestep.Record.Collector.Sources.Lineage.AiTabTitles? _aiTitles;

    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _status, _today, _problem, _pause, _resume, _pause15, _mark, _timeline, _export, _settingsItem, _startAtSignIn, _purge, _exit;
    private readonly ToolStripMenuItem _values, _valuesStop, _askAi, _startStop, _quality;
    private readonly ContextAssistant _context;
    /// <summary>The window in front when the menu opened (the one "Ask an AI" reads; by then its dialog is in front).</summary>
    private CaptureTarget? _contextTarget;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly TrayTempFiles _temp = TrayTempFiles.Default();

    private TraySettings _settings;
    private StoreStats _stats = new(0, 0);
    private DateTimeOffset _statsAt = DateTimeOffset.MinValue;
    private int _statsBusy;
    private TrayIconKind? _shownIcon;
    private volatile bool _busy; // a long action (purge, restart, export) is running
    private volatile bool _exiting;
    /// <summary>The observation quality report of the recording the user stopped last, when it had rows.</summary>
    private QualityNotice? _qualityNotice;
    /// <summary>The balloon on screen is the quality notice (a click opens the report).</summary>
    private bool _balloonIsQuality;

    /// <summary>The running tray app (for the single-instance signal, which arrives on a background thread).</summary>
    internal static volatile TrayApp? Current;
    private readonly SynchronizationContext? _ui;

    /// <summary>A second instance was started: say so with a balloon (thread-safe).</summary>
    internal void ShowAlreadyRunning()
    {
        if (_exiting) return;
        _ui?.Post(_ => { if (!_exiting) Balloon(4000, _t.AlreadyRunning(_store.Root), ToolTipIcon.Info); }, null);
    }

    public TrayApp(TrayText text, RecordingStore store, TraySettingsStore settingsStore, TrayLog log, StartupRegistration startup)
    {
        _t = text;
        _store = store;
        _settingsStore = settingsStore;
        _log = log;
        _startup = startup;
        _settings = settingsStore.Load();
        _recorder = new RecorderController(Open, log.Write);

        _status = new ToolStripMenuItem { Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold) };
        _status.Click += MenuCommands.Deferred(async (_, _) => { if (_status.Tag is true) await Run(async () => await _recorder.RestartAsync()); }, () => !_exiting);
        _today = new ToolStripMenuItem { Enabled = false };
        _problem = new ToolStripMenuItem { Enabled = false, Visible = false };
        // Pause and stopping the value window reduce what is recorded: they take effect inside the click (never
        // posted), so once the click returned nothing more is recorded. They open no window.
        _pause = ImmediateItem(_t.Pause, (_, _) => SetPaused(true, null));
        _pause15 = ImmediateItem(_t.Pause15, (_, _) => SetPaused(true, DateTimeOffset.Now.AddMinutes(15)));
        _resume = ImmediateItem(_t.Resume, (_, _) => SetPaused(false, null));
        _mark = Item(_t.Mark, (_, _) => Mark());
        _timeline = Item(_t.OpenTimeline, async (_, _) => await OpenTimeline());
        _export = new ToolStripMenuItem(_t.Export);
        _export.DropDownItems.Add(new ToolStripMenuItem(_t.NoRecordings) { Enabled = false });
        _export.DropDownOpening += (_, _) => FillExportMenu();
        _settingsItem = Item(_t.Settings, async (_, _) => await EditSettings());
        _startAtSignIn = Item(_t.StartAtSignIn, (_, _) => ToggleStartup());
        _purge = Item(_t.PurgeAll, async (_, _) => await PurgeAll());
        _exit = Item(_t.Exit, async (_, _) => await ExitAsync());
        _values = new ToolStripMenuItem(_t.ValuesMenu);
        foreach (var minutes in Truestep.Record.Collector.Pipeline.ValuePermission.MinuteChoices)
            _values.DropDownItems.Add(Item(_t.ValuesFor(minutes), (_, _) => StartValues(minutes)));
        _valuesStop = ImmediateItem(_t.ValuesStop, (_, _) => StopValues());
        _values.DropDownItems.Add(new ToolStripSeparator());
        _values.DropDownItems.Add(_valuesStop);
        _context = new ContextAssistant(_store, () => _settingsStore.Load()) { AiTitles = () => _aiTitles };
        _askAi = Item(_t.AskAi, (_, _) => AskAi());
        _startStop = Item(_t.StopRecording, async (_, _) => await StartOrStop());
        _quality = new ToolStripMenuItem { Visible = false };
        _quality.Click += MenuCommands.Deferred(async (_, _) => await OpenQuality(), () => !_exiting && _quality.Visible);

        _menu = new ContextMenuStrip();
        foreach (var group in new ToolStripItem[][]
        {
            [_status, _today, _problem],
            [_startStop, _pause, _pause15, _resume, _mark, _values],
            [_quality, _timeline, _export, _askAi],
            [_settingsItem, _startAtSignIn, _purge],
            [_exit],
        })
        {
            if (_menu.Items.Count > 0) _menu.Items.Add(new ToolStripSeparator());
            foreach (var item in group) _menu.Items.Add(item);
        }
        _menu.Opening += (_, _) => { RememberContextTarget(); RefreshStats(force: true); UpdateUi(); };

        _icon = new NotifyIcon { ContextMenuStrip = _menu, Visible = true };
        _ui = SynchronizationContext.Current; // WinForms' context, installed by the first control
        _icon.DoubleClick += async (_, _) => await OpenTimeline();
        _icon.BalloonTipClicked += async (_, _) => { if (_balloonIsQuality) await OpenQuality(); };

        _timer = new System.Windows.Forms.Timer { Interval = 2000 };
        _timer.Tick += (_, _) => { RefreshStats(force: false); UpdateUi(); };
        _timer.Start();

        SystemEvents.SessionEnded += OnSessionEnded;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        DeleteTempFiles(); // left over from a crash or a killed process
        _recorder.Start();
        RefreshStats(force: true);
        UpdateUi();
    }

    private IRecordingSession? Open()
    {
        var settings = _settingsStore.Load(); // settings are applied whenever recording (re)starts
        if (!settings.MayRecord) throw new InvalidOperationException("recording was not agreed to");
        if (Recorder.TryOpen(_store, settings.ToRecorderConfig(), _log.Write) is not { } r) return null;
        _aiTitles = r.AiTitles; // the capture of "Ask an AI" replaces the AI chat titles this recording knows
        return new RecorderSession(r);
    }

    /// <summary>A menu item whose command runs after the click returned (<see cref="MenuCommands.Deferred"/>: a dialog
    /// opened from a UI Automation Invoke must not keep that Invoke waiting), and only if, by then, the app is not
    /// exiting and the item (and the item it is under) is still enabled.</summary>
    private ToolStripMenuItem Item(string text, EventHandler onClick)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += MenuCommands.Deferred(onClick, () => !_exiting && item.Enabled && (item.OwnerItem?.Enabled ?? true));
        return item;
    }

    /// <summary>A menu item whose command runs inside the click (privacy-reducing commands that open no window).</summary>
    private static ToolStripMenuItem ImmediateItem(string text, EventHandler onClick)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += onClick;
        return item;
    }

    // ---- state ----------------------------------------------------------------------------------------------------

    private void RefreshStats(bool force)
    {
        if (!force && DateTimeOffset.Now - _statsAt < StatsInterval) return;
        if (Interlocked.Exchange(ref _statsBusy, 1) == 1) return;
        _statsAt = DateTimeOffset.Now;
        var since = TrayData.StartOfDay(DateTimeOffset.Now);
        _ = Task.Run(() =>
        {
            try { _stats = StoreStats.Read(_store.Root, _store.Keys, since); }
            catch (Exception ex) { _log.Write($"stats: {ex.Message}"); }
            finally { Volatile.Write(ref _statsBusy, 0); }
        });
    }

    private void UpdateUi()
    {
        if (_exiting)
        {
            foreach (ToolStripItem item in _menu.Items) item.Enabled = false; // nothing posted runs any more either
            return;
        }
        var state = TrayMenuState.From(new TrayInputs
        {
            Phase = _recorder.Phase,
            MayRecord = _settings.MayRecord,
            Paused = _store.IsPaused(),
            PausedUntil = _store.PausedUntil(),
            EventsToday = _stats.EventsSince,
            Bytes = _stats.Bytes,
            Problems = _recorder.Problems(),
            Error = _recorder.Error,
            ValuesUntil = _store.Values.Current(DateTimeOffset.Now)?.Until, // the state the recorder acts on
            Now = DateTimeOffset.Now,
            QualityToCheck = _qualityNotice?.Count,
        }, _t);

        if (_shownIcon != state.Icon)
        {
            if (state.Icon == TrayIconKind.Error && _shownIcon != null)
                Balloon(5000, state.ProblemLine ?? state.StatusLine, ToolTipIcon.Warning);
            _icon.Icon = TrayIcons.Get(state.Icon);
            _shownIcon = state.Icon;
        }
        _icon.Text = state.Tooltip;
        _status.Text = state.StatusLine;
        _status.Tag = state.CanRetry && !_busy;
        _today.Text = state.TodayLine;
        _problem.Text = state.ProblemLine ?? "";
        _problem.Visible = state.ProblemLine != null;
        _pause.Enabled = state.CanPause && !_busy;
        _pause15.Enabled = state.CanPause && !_busy;
        _resume.Enabled = state.CanResume && !_busy;
        _mark.Enabled = state.CanMark && !_busy;
        _values.Text = state.ValuesLine ?? _t.ValuesMenu;
        _values.Enabled = (state.CanStartValues || state.CanStopValues) && !_busy;
        _valuesStop.Enabled = state.CanStopValues;
        _startStop.Text = state.CanStop ? _t.StopRecording : _t.StartRecording;
        _startStop.Enabled = (state.CanStop || state.CanStart) && !_busy;
        _quality.Text = state.QualityLine ?? "";
        _quality.Visible = state.QualityLine != null;
        _settingsItem.Enabled = _purge.Enabled = _exit.Enabled = !_busy;
        try { _startAtSignIn.Checked = _startup.IsEnabled; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { _startAtSignIn.Enabled = false; }
    }

    /// <summary>Runs a long action with the menu's state-changing items disabled; errors are shown, not thrown.</summary>
    private async Task Run(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        UpdateUi();
        try { await action(); }
        catch (Exception ex)
        {
            _log.Write($"action failed: {ex}");
            MessageBox.Show(_t.Failed(ex.Message), _t.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _busy = false;
            RefreshStats(force: true);
            UpdateUi();
        }
    }

    /// <summary>Shows a balloon; <paramref name="quality"/> = it is the quality notice, so a click opens the report.</summary>
    private void Balloon(int ms, string text, ToolTipIcon icon, bool quality = false)
    {
        _balloonIsQuality = quality;
        _icon.ShowBalloonTip(ms, _t.AppTitle, text, icon);
    }

    // ---- actions --------------------------------------------------------------------------------------------------

    /// <summary>"Stop recording": stops it, then checks its observation quality (docs/quality.md) and, when there is
    /// something to check, says so with a balloon and a menu item that open the report. "Start recording" starts a new
    /// recording.</summary>
    private Task StartOrStop() => Run(async () =>
    {
        if (_recorder.Phase != RecorderPhase.Running)
        {
            _qualityNotice = null;
            _recorder.Start();
            return;
        }
        var id = _recorder.RecordingId;
        await _recorder.StopAsync();
        _log.Write("recording stopped by the user");
        if (id == null) return;
        var lang = _t.Language;
        QualityNotice? notice;
        try { notice = await Task.Run(() => TrayQuality.Check(_store.Reader, id, lang)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Write($"quality report: {ex.Message}");
            return;
        }
        _qualityNotice = notice;
        if (notice != null) Balloon(8000, _t.QualityBalloon(notice.Count), ToolTipIcon.Info, quality: true);
    });

    /// <summary>Opens the quality report as a text file (written to %TEMP%\truestep-record like the timeline, deleted on exit
    /// and purge).</summary>
    private Task OpenQuality() => Run(async () =>
    {
        if (_exiting || _qualityNotice is not { } notice) return;
        var path = await Task.Run(() => TrayQuality.Write(_temp, notice));
        if (_exiting) { DeleteTempFiles(); return; } // signing out meanwhile: never leave the names behind
        using var _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    });


    private void SetPaused(bool paused, DateTimeOffset? until)
    {
        _store.SetPaused(paused, until);
        _log.Write(paused ? until is { } u ? $"paused until {u:HH:mm}" : "paused" : "resumed");
        UpdateUi();
    }

    private void StartValues(int minutes)
    {
        if (_store.IsPaused() || _recorder.Phase != RecorderPhase.Running) return;
        Truestep.Record.Collector.Pipeline.ValueWindow w;
        try { w = _store.Values.Start(minutes, DateTimeOffset.Now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write($"value recording not started: {ex.Message}");
            MessageBox.Show(_t.Failed(ex.Message), _t.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _log.Write($"value recording on until {w.Until:HH:mm}");
        Balloon(5000, _t.ValuesStarted, ToolTipIcon.Info);
        UpdateUi();
    }

    /// <summary>The owner ends the value window on lock, disconnect and sleep (the recorder does too, from its session
    /// events; ending twice is harmless).</summary>
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            _store.Values.Stop();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) _store.Values.Stop();
    }

    private void StopValues()
    {
        _store.Values.Stop();
        _log.Write("value recording stopped");
        UpdateUi();
    }

    private void RememberContextTarget()
    {
        try { _contextTarget = ForegroundCapture.FindTarget(Environment.ProcessId, privacy: new PrivacyOptions { AiTabTitles = _aiTitles }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { _contextTarget = null; }
    }

    private void AskAi()
    {
        using var dlg = new ContextForm(_t, _context, _contextTarget, _log.Write);
        dlg.ShowDialog();
    }

    private void Mark()
    {
        using var dlg = new InputForm(_t.AppTitle, _t.MarkPrompt, _t, MaxMarkLength);
        if (dlg.ShowDialog() != DialogResult.OK || dlg.Value.Length == 0) return;
        if (!_recorder.Mark(dlg.Value))
            MessageBox.Show(_t.Failed(_t.NotRecordingFailed), _t.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private Task OpenTimeline() => Run(async () =>
    {
        var now = DateTimeOffset.Now;
        var text = await Task.Run(() => TrayData.TodayTimeline(_store.Reader, now,
            lines => Truestep.Record.Render.TextFormat.TextFormatter.RenderJsonl(lines, 0)));
        if (text == null)
        {
            MessageBox.Show(_t.NothingToday, _t.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // A plain-text copy of today's events: kept in %TEMP%\truestep-record, replaced on every open, deleted on exit and purge.
        var path = _temp.TimelineFile(now);
        await File.WriteAllTextAsync(path, text.Replace("\n", "\r\n"), new System.Text.UTF8Encoding(true));
        using var _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    });

    private void FillExportMenu()
    {
        _export.DropDownItems.Clear();
        IReadOnlyList<string> ids;
        try { ids = TrayData.RecentRecordings(_store.Reader); }
        catch (Exception ex) { _log.Write($"export list: {ex.Message}"); ids = []; }
        if (ids.Count == 0)
        {
            _export.DropDownItems.Add(new ToolStripMenuItem(_t.NoRecordings) { Enabled = false });
            return;
        }
        var current = _recorder.RecordingId;
        foreach (var id in ids)
        {
            var item = new ToolStripMenuItem(id == current ? $"{id}  ●" : id);
            item.Click += MenuCommands.Deferred(async (_, _) => await Export(id), () => !_exiting && _export.Enabled);
            _export.DropDownItems.Add(item);
        }
    }

    private Task Export(string id) => Run(async () =>
    {
        using var dlg = new SaveFileDialog
        {
            Title = $"{_t.Export}: {id}",
            FileName = id + ".jsonl",
            Filter = "JSON Lines (*.jsonl)|*.jsonl|OCEL 2.0 JSON (*.ocel.json)|*.ocel.json|XES (*.xes)|*.xes",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            OverwritePrompt = true,
            AddExtension = true,
        };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        var format = dlg.FilterIndex switch { 2 => ExportFormat.Ocel, 3 => ExportFormat.Xes, _ => ExportFormat.Jsonl };
        var path = dlg.FileName;
        if (!path.EndsWith(TrayData.Extension(format), StringComparison.OrdinalIgnoreCase))
            path = Path.ChangeExtension(path, null) + TrayData.Extension(format);
        int n = await Task.Run(() => TrayData.Export(_store.Reader, id, format, path));
        _log.Write($"exported {id} ({format}, {n} events)");
        Balloon(4000, _t.Exported(path), ToolTipIcon.Info);
    });

    private Task EditSettings() => Run(async () =>
    {
        var current = _settingsStore.Load();
        using var dlg = new SettingsForm(_t, current);
        if (dlg.ShowDialog() != DialogResult.OK) return;
        var updated = dlg.Result;
        if (updated == current) return;
        _settingsStore.Save(updated);
        _settings = updated;
        _log.Write("settings saved");
        if (_recorder.Phase == RecorderPhase.Running
            && MessageBox.Show(_t.SettingsRestartNow, _t.AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            await _recorder.RestartAsync();
    });

    private void ToggleStartup()
    {
        try { _startup.Set(!_startup.IsEnabled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show(_t.Failed(ex.Message), _t.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        UpdateUi();
    }

    private Task PurgeAll() => Run(async () =>
    {
        if (MessageBox.Show(_t.PurgeConfirm, _t.AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        bool wasRunning = _recorder.Phase == RecorderPhase.Running;
        await _recorder.StopAsync(); // the store can only be deleted while nothing holds it open
        try
        {
            int n = await Task.Run(() => _store.Purge());
            _qualityNotice = null;
            DeleteTempFiles();
            _log.Write($"purged {n} recording(s)");
            MessageBox.Show(_t.Purged(n), _t.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write($"purge failed: {ex.Message}");
            MessageBox.Show(_t.PurgeFailed(ex.Message), _t.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (wasRunning) _recorder.Start(); // a fresh recording with new keys (only if it was recording before)
        }
    });

    private void DeleteTempFiles()
    {
        if (_temp.Clean() is { } error) _log.Write($"temp files: {error}");
    }

    private async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        UpdateUi();
        _timer.Stop();
        _icon.Visible = false;
        await _recorder.StopAsync();
        DeleteTempFiles();
        _log.Write("exit");
        ExitThread();
    }

    private void OnSessionEnded(object? sender, SessionEndedEventArgs e)
    {
        // Sign-out / shutdown: write the final events now; the process may be ended right after this handler.
        _exiting = true;
        _log.Write($"session ending ({e.Reason})");
        _recorder.StopAsync().Wait(TimeSpan.FromSeconds(5));
        DeleteTempFiles(); // the timeline and quality files hold titles and names: never leave them behind
        // an action writing a file may still be running (it checks _exiting after writing); delete again once it ended
        var waited = Stopwatch.StartNew();
        while (_busy && waited.Elapsed < TimeSpan.FromSeconds(3)) Thread.Sleep(50);
        DeleteTempFiles();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.SessionEnded -= OnSessionEnded;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _timer.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            _recorder.Dispose();
        }
        base.Dispose(disposing);
    }
}
