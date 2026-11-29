namespace DesktopAmbient;

internal sealed class WindowPicker : Form
{
    private readonly ListBox windows = new() { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "Available application windows" };
    private readonly WindowTarget[] targets;
    internal WindowTarget? Selection => windows.SelectedIndex >= 0 ? targets[windows.SelectedIndex] : null;

    internal WindowPicker(WindowTarget[] targets)
    {
        this.targets = targets;
        Text = "Choose a window";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(580, 375);
        MinimumSize = new Size(490, 320);
        ShowInTaskbar = false;
        MinimizeBox = false;
        BackColor = AmbientTheme.Background;
        ForeColor = AmbientTheme.Text;
        HandleCreated += (_, _) => AmbientTheme.DarkTitleBar(Handle);
        AmbientTheme.Field(windows);
        foreach (var target in targets)
            windows.Items.Add($"{target.Identity.Title}  —  {Path.GetFileName(target.Identity.Executable)}");
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(14) };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        page.Controls.Add(new Label {
            Dock = DockStyle.Fill,
            Text = "Pick the window that should drive the lights. Reconnect uses this exact app and window title, and waits if there is more than one match."
        }, 0, 0);
        page.Controls.Add(windows, 0, 1);
        var okay = new Button { Text = "Use window", AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        AmbientTheme.Button(okay, primary: true);
        AmbientTheme.Button(cancel);
        windows.SelectedIndexChanged += (_, _) => okay.Enabled = Selection is not null;
        windows.DoubleClick += (_, _) => { if (Selection is not null) DialogResult = DialogResult.OK; };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 5, 0, 0) };
        actions.Controls.Add(cancel);
        actions.Controls.Add(okay);
        page.Controls.Add(actions, 0, 2);
        Controls.Add(page);
        AcceptButton = okay;
        CancelButton = cancel;
    }
}
