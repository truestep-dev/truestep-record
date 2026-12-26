using Truestep.Record.Collector.Sources.Desktop.Os;

namespace Truestep.Record.Tray;

/// <summary>
/// "Ask an AI…": goal, kind of request and minutes in; a context pack out, with per-section / per-item checkboxes to
/// leave things out, an editable text and Copy. The logic is <see cref="ContextAssistant"/>; this is only the window.
/// The window to read (when "include the window in front" is checked) is the one that was in front when the tray
/// menu opened — by now this dialog is in front.
/// </summary>
internal sealed class ContextForm : TrayDialog
{
    private readonly TrayText _t;
    private readonly ContextAssistant _assistant;
    private readonly CaptureTarget? _target;
    private readonly Action<string> _log;
    private readonly TextBox _goal, _result;
    private readonly ComboBox _template, _minutes;
    private readonly CheckBox _capture;
    private readonly Label _captureInfo, _status;
    private readonly CheckedListBox _items;
    private readonly Button _generate, _copy;
    private readonly List<string> _itemIds = [];
    private readonly ContextExclusions _exclusions = new();
    private bool _filling;
    private ContextOutcome? _outcome;
    private bool _busy;

    public ContextForm(TrayText t, ContextAssistant assistant, CaptureTarget? target, Action<string> log) : base(t.ContextTitle)
    {
        _t = t;
        _assistant = assistant;
        _target = target;
        _log = log;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        ClientSize = new Size(860, 680);
        MinimumSize = new Size(640, 480);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 4, AutoSize = true };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        Label L(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 8, 6, 2) };

        _goal = new TextBox { Dock = DockStyle.Fill, MaxLength = 500 };
        _template = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        foreach (var (_, title) in ContextAssistant.Templates(t.Language)) _template.Items.Add(title);
        _template.SelectedIndex = 0;
        _minutes = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80 };
        foreach (var m in ContextAssistant.MinuteChoices) _minutes.Items.Add(m);
        _minutes.SelectedItem = 15;
        _capture = new CheckBox { Text = t.ContextCapture, AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        _captureInfo = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 2, 0, 4) };
        _capture.CheckedChanged += (_, _) => ShowCaptureInfo();
        ShowCaptureInfo();

        var goalLabel = L(t.ContextGoal);
        top.Controls.Add(goalLabel); top.SetColumnSpan(goalLabel, 4);
        top.Controls.Add(_goal); top.SetColumnSpan(_goal, 4);
        top.Controls.Add(L(t.ContextTemplate)); top.Controls.Add(_template);
        top.Controls.Add(L(t.ContextMinutes)); top.Controls.Add(_minutes);
        top.Controls.Add(_capture); top.SetColumnSpan(_capture, 4);
        top.Controls.Add(_captureInfo); top.SetColumnSpan(_captureInfo, 4);

        _items = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, HorizontalScrollbar = true };
        _items.ItemCheck += (_, e) => { if (!_filling && e.Index < _itemIds.Count) _exclusions.Set(_itemIds[e.Index], e.NewValue == CheckState.Unchecked); };
        _result = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, AcceptsReturn = true, AcceptsTab = false, Font = new Font(FontFamily.GenericMonospace, Font.Size) };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 300 };
        var itemsPanel = new Panel { Dock = DockStyle.Fill };
        itemsPanel.Controls.Add(_items);
        itemsPanel.Controls.Add(new Label { Text = t.ContextItems, Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 4, 0, 4) });
        split.Panel1.Controls.Add(itemsPanel);
        split.Panel2.Controls.Add(_result);

        _status = new Label { AutoSize = true, Dock = DockStyle.Bottom, ForeColor = SystemColors.GrayText, Padding = new Padding(0, 4, 0, 0) };
        _generate = new Button { Text = t.ContextGenerate };
        _copy = new Button { Text = t.ContextCopy, Enabled = false };
        var close = new Button { Text = t.ContextClose, DialogResult = DialogResult.Cancel };
        _generate.Click += async (_, _) => await Generate();
        _copy.Click += (_, _) => Copy();

        Controls.Add(split);
        Controls.Add(top);
        Controls.Add(_status);
        Controls.Add(Buttons(close, _copy, _generate));
        AcceptButton = null; // Enter in the goal box must not copy anything
        CancelButton = close;
        Shown += (_, _) => _goal.Focus();
    }

    private void ShowCaptureInfo()
    {
        var target = _target == null ? _t.ContextNoTarget : _t.ContextTarget(_target.Exe, _target.Title);
        var values = _assistant.ValuesOn(DateTimeOffset.Now) ? _t.ContextValuesOn : _t.ContextValuesOff;
        _captureInfo.Text = _capture.Checked ? target + "\r\n" + values : target;
    }

    private ContextChoice Choice() => new()
    {
        Goal = _goal.Text.Trim(),
        Template = ContextAssistant.Templates(_t.Language)[Math.Max(0, _template.SelectedIndex)].Id,
        Minutes = _minutes.SelectedItem is int m ? m : 15,
        Lang = _t.Language,
        Exclude = _exclusions.Ids.ToList(), // carried forward by id across Create again
    };

    private async Task Generate()
    {
        if (_busy) return;
        _busy = true;
        _generate.Enabled = _copy.Enabled = false;
        try
        {
            var choice = Choice();
            var now = DateTimeOffset.Now;
            // read again on every Create: the window may have changed, and values follow the permission as it is now
            var captured = _capture.Checked ? await Task.Run(() => _assistant.Capture(_target, now)) : null;
            var outcome = await Task.Run(() => _assistant.Build(choice, captured, now));
            if (outcome == null)
            {
                _status.Text = _t.ContextNoRecording;
                return;
            }
            _outcome = outcome;
            FillItems(outcome, choice.Exclude);
            _result.Text = outcome.Pack.Markdown.Replace("\n", "\r\n");
            _status.Text = captured?.Failure is { } why ? _t.ContextCaptureFailed(why) : "";
            ShowCaptureInfo();
            _generate.Text = _t.ContextRegenerate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _log($"context: {ex.Message}");
            _status.Text = _t.Failed(ex.Message);
        }
        finally
        {
            _busy = false;
            _generate.Enabled = true;
            _copy.Enabled = _outcome != null;
        }
    }

    /// <summary>One row per section that can be left out, then its items (indented); unchecked = excluded.</summary>
    private void FillItems(ContextOutcome outcome, IReadOnlyCollection<string> excluded)
    {
        _filling = true;
        _items.BeginUpdate();
        _items.Items.Clear();
        _itemIds.Clear();
        foreach (var section in outcome.Pack.Items.Where(i => i.Removable).GroupBy(i => (i.Section, i.SectionTitle)))
        {
            _itemIds.Add(section.Key.Section);
            _items.Items.Add("■ " + section.Key.SectionTitle, !excluded.Contains(section.Key.Section));
            foreach (var item in section)
            {
                _itemIds.Add(item.Id);
                var text = item.Text.Length > 120 ? item.Text[..120] + "…" : item.Text;
                _items.Items.Add("    " + (item.Inferred ? "(?) " : "") + text, !excluded.Contains(item.Id));
            }
        }
        _items.EndUpdate();
        _filling = false;
    }

    private void Copy()
    {
        if (_outcome == null) return;
        var text = _result.Text;
        // kept out of Windows clipboard history and cloud clipboard (other clipboard tools still see it; the recorder
        // in this process never records it)
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, text.Length > 0 ? text : " ");
        foreach (var format in ContextAssistant.PrivateClipboardFormats)
            data.SetData(format, new MemoryStream(new byte[4])); // DWORD 0
        Clipboard.SetDataObject(data, copy: true);
        _status.Text = _t.ContextCopied;
        try { _assistant.Record(_outcome, text, DateTimeOffset.Now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _log($"context feedback: {ex.Message}"); // feedback is best effort; the copy already happened
        }
    }
}
