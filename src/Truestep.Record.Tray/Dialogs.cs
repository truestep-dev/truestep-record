namespace Truestep.Record.Tray;

/// <summary>Common look of the tray app's own small windows.</summary>
internal abstract class TrayDialog : Form
{
    protected TrayDialog(string title)
    {
        Text = title;
        Font = SystemFonts.MessageBoxFont ?? Font;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true; // started from the tray: without a taskbar button the dialog is easy to lose
        StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(12);
        Icon = TrayIcons.Get(TrayIconKind.Recording);
        Shown += (_, _) => Activate(); // our own dialog, opened from the tray menu: bring it to the front
    }

    /// <summary>After scaling: the window fits the working area (the screen minus the taskbar), so its buttons — docked
    /// at the bottom — are always on screen, even at 640×480; the content areas scroll or shrink instead.</summary>
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e); // scales and centres the window
        var fit = TrayLayout.Fit(Bounds, MinimumSize, Screen.FromRectangle(Bounds).WorkingArea);
        MinimumSize = fit.MinimumSize;
        Bounds = fit.Bounds;
    }

    protected static FlowLayoutPanel Buttons(params Button[] buttons)
    {
        var p = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
        foreach (var b in buttons)
        {
            b.AutoSize = true;
            b.MinimumSize = new Size(96, 30);
            p.Controls.Add(b);
        }
        return p;
    }
}

/// <summary>First run: what is and is not recorded. Yes = agreed; anything else = nothing is recorded.</summary>
internal sealed class ConsentForm : TrayDialog
{
    public ConsentForm(TrayText t, IReadOnlyList<string> allowedApps, bool readValues, IReadOnlyList<string> valueApps) : base(t.ConsentTitle)
    {
        ClientSize = new Size(640, 470);
        var body = new TextBox
        {
            Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, TabStop = false,
            Text = t.ConsentBody(allowedApps, readValues, valueApps), BackColor = SystemColors.Window,
        };
        var agree = new Button { Text = t.ConsentAgree, DialogResult = DialogResult.Yes };
        var decline = new Button { Text = t.ConsentDecline, DialogResult = DialogResult.No };
        Controls.Add(body);
        Controls.Add(Buttons(agree, decline));
        AcceptButton = null;      // Enter must not agree by accident
        CancelButton = decline;
        TopMost = true;           // first-run dialog of a tray app: make sure it is seen
        Shown += (_, _) => decline.Focus();
    }
}

/// <summary>A one-line text prompt (the label of a mark).</summary>
internal sealed class InputForm : TrayDialog
{
    private readonly TextBox _input;

    public string Value => _input.Text.Trim();

    public InputForm(string title, string prompt, TrayText t, int maxLength) : base(title)
    {
        ClientSize = new Size(440, 130);
        var label = new Label { Text = prompt, Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 6) };
        _input = new TextBox { Dock = DockStyle.Top, MaxLength = maxLength };
        var ok = new Button { Text = t.Ok, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = t.Cancel, DialogResult = DialogResult.Cancel };
        Controls.Add(_input);
        Controls.Add(label);
        Controls.Add(Buttons(cancel, ok));
        AcceptButton = ok;
        CancelButton = cancel;
        TopMost = true;
    }
}

/// <summary>Allowed apps, value reading, retention and folders; written to tray-settings.json.</summary>
internal sealed class SettingsForm : TrayDialog
{
    private readonly TextBox _apps, _valueApps, _folders, _domains;
    private readonly CheckBox _readValues, _browserDialogs, _captureLineage;
    private readonly NumericUpDown _retainDays, _maxSize;
    private readonly TraySettings _original;

    public SettingsForm(TrayText t, TraySettings s) : base(t.SettingsTitle)
    {
        _original = s;
        ClientSize = new Size(600, 660);
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));

        Label L(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 10, 0, 2) };
        void Row(Control c, int span = 2) { grid.Controls.Add(c); grid.SetColumnSpan(c, span); }

        _apps = new TextBox { Multiline = true, Height = 70, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, Text = string.Join(", ", s.AllowedApps) };
        _readValues = new CheckBox { Text = t.SettingsReadValues, AutoSize = true, Checked = s.ReadValues, Margin = new Padding(0, 10, 0, 2) };
        _valueApps = new TextBox { Dock = DockStyle.Fill, Text = string.Join(", ", s.ValueApps), Enabled = s.ReadValues };
        _readValues.CheckedChanged += (_, _) => _valueApps.Enabled = _readValues.Checked;
        _retainDays = new NumericUpDown { Minimum = 0, Maximum = 3650, Value = Math.Clamp(s.RetainDays, 0, 3650), Width = 100 };
        _maxSize = new NumericUpDown { Minimum = 0, Maximum = 1024 * 1024, Value = Math.Clamp(s.MaxSizeMb, 0, 1024 * 1024), Width = 100, Increment = 100 };
        _folders = new TextBox { Multiline = true, Height = 70, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, Text = string.Join("\r\n", s.Folders) };
        _domains = new TextBox { Multiline = true, Height = 50, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, Text = string.Join("\r\n", s.AllowedDomains) };
        _browserDialogs = new CheckBox { Text = t.SettingsBrowserDialogs, AutoSize = true, Checked = s.BrowserDialogs, Margin = new Padding(0, 4, 0, 2) };
        _captureLineage = new CheckBox { Text = t.SettingsCaptureLineage, AutoSize = true, Checked = s.CaptureLineage, Margin = new Padding(0, 4, 0, 2) };
        var addFolder = new Button { Text = "…", AutoSize = true, Anchor = AnchorStyles.Right };
        // posted: the folder dialog is modal and must not run inside a UI Automation Invoke of the button
        addFolder.Click += MenuCommands.Deferred((_, _) =>
        {
            using var dlg = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = t.SettingsFolders };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                _folders.AppendText((_folders.TextLength > 0 && !_folders.Text.EndsWith('\n') ? "\r\n" : "") + dlg.SelectedPath + "\r\n");
        }, () => !IsDisposed && Visible);

        Row(L(t.SettingsAllowedApps));
        Row(_apps);
        Row(_readValues);
        Row(L(t.SettingsValueApps));
        Row(_valueApps);
        grid.Controls.Add(L(t.SettingsRetainDays)); grid.Controls.Add(_retainDays);
        grid.Controls.Add(L(t.SettingsMaxSize)); grid.Controls.Add(_maxSize);
        grid.Controls.Add(L(t.SettingsFolders)); grid.Controls.Add(addFolder);
        Row(_folders);
        Row(L(t.SettingsAllowedDomains));
        Row(_domains);
        Row(_browserDialogs);
        Row(_captureLineage);
        Row(new Label { Text = t.SettingsListHint, AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 10, 0, 0) });

        var ok = new Button { Text = t.Ok, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = t.Cancel, DialogResult = DialogResult.Cancel };
        Controls.Add(grid);
        Controls.Add(Buttons(cancel, ok));
        AcceptButton = null; // Enter adds lines in the multi-line boxes
        CancelButton = cancel;
    }

    public TraySettings Result => (_original with
    {
        AllowedApps = TraySettings.SplitList(_apps.Text),
        ReadValues = _readValues.Checked,
        ValueApps = TraySettings.SplitList(_valueApps.Text),
        RetainDays = (int)_retainDays.Value,
        MaxSizeMb = (int)_maxSize.Value,
        Folders = _folders.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList(),
        AllowedDomains = TraySettings.SplitList(_domains.Text),
        BrowserDialogs = _browserDialogs.Checked,
        CaptureLineage = _captureLineage.Checked,
    }).Normalize();
}
