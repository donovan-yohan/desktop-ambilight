namespace DesktopAmbient;

internal sealed class ProfilesDialog : Form
{
    private readonly ProfileStore store;
    private readonly AmbientLayout snapshot;
    private readonly ListBox profiles = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, IntegralHeight = false,
        AccessibleName = "Saved profiles", TabIndex = 1
    };
    private readonly TextBox profileName = new()
    {
        Dock = DockStyle.Fill, AccessibleName = "New profile name", TabIndex = 3,
        AccessibleDescription = "Use 1–64 ASCII letters, digits, spaces, hyphens or underscores. Start and end with a letter or digit."
    };
    private readonly Button load = ActionButton("&Load", 0, primary: true);
    private readonly Button saveAs = ActionButton("&Save As…", 1);
    private readonly Button replace = ActionButton("&Replace…", 2);
    private readonly Label status = new()
    {
        Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = AmbientTheme.Muted,
        AccessibleName = "Profile status", Text = "Load a saved profile or save the current layout under a new name."
    };

    internal AmbientLayout? SelectedLayout { get; private set; }

    internal ProfilesDialog(ProfileStore store, AmbientLayout snapshot)
    {
        this.store = store;
        this.snapshot = snapshot;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Profiles";
        ClientSize = new Size(475, 345);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MaximizeBox = MinimizeBox = false;
        BackColor = AmbientTheme.Background;
        ForeColor = AmbientTheme.Text;
        Font = new Font("Segoe UI", 10);
        HandleCreated += (_, _) => AmbientTheme.DarkTitleBar(Handle);
        AmbientTheme.Field(profiles);
        AmbientTheme.Field(profileName);

        var close = ActionButton("&Close", 3);
        close.DialogResult = DialogResult.Cancel;
        var actions = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            WrapContents = false, TabIndex = 4, Margin = new Padding(0, 6, 0, 6)
        };
        actions.Controls.AddRange([load, saveAs, replace, close]);
        var fields = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = AmbientTheme.Panel, Padding = new Padding(14),
            ColumnCount = 1, RowCount = 6
        };
        fields.RowStyles.Add(new(SizeType.AutoSize));
        fields.RowStyles.Add(new(SizeType.Percent, 100));
        fields.RowStyles.Add(new(SizeType.AutoSize));
        fields.RowStyles.Add(new(SizeType.AutoSize));
        fields.RowStyles.Add(new(SizeType.AutoSize));
        fields.RowStyles.Add(new(SizeType.Absolute, 47));
        fields.Controls.Add(new Label { Text = "Saved &profiles", AutoSize = true, TabIndex = 0 }, 0, 0);
        fields.Controls.Add(profiles, 0, 1);
        fields.Controls.Add(new Label { Text = "New profile &name", AutoSize = true, TabIndex = 2 }, 0, 2);
        fields.Controls.Add(profileName, 0, 3);
        fields.Controls.Add(actions, 0, 4);
        fields.Controls.Add(status, 0, 5);
        Controls.Add(fields);

        AcceptButton = load;
        CancelButton = close;
        profileName.Enter += (_, _) => AcceptButton = saveAs;
        profileName.Leave += (_, _) => AcceptButton = load;
        profileName.TextChanged += (_, _) => UpdateButtons();
        profiles.SelectedIndexChanged += (_, _) => UpdateButtons();
        profiles.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && profiles.IndexFromPoint(e.Location) >= 0) LoadSelected();
        };
        load.Click += (_, _) => LoadSelected();
        saveAs.Click += (_, _) => SaveAs();
        replace.Click += (_, _) => ReplaceSelected();
        Run(RefreshProfiles);
        UpdateButtons();
        Shown += (_, _) => { if (profiles.Items.Count == 0) profileName.Focus(); else profiles.Focus(); };
        ResumeLayout();
    }

    private void UpdateButtons()
    {
        load.Enabled = replace.Enabled = profiles.SelectedItem is string;
        saveAs.Enabled = profileName.TextLength != 0;
    }

    private void LoadSelected()
    {
        if (profiles.SelectedItem is not string name) return;
        Run(() =>
        {
            SelectedLayout = store.Load(name);
            DialogResult = DialogResult.OK;
        });
    }

    private void SaveAs()
    {
        var name = profileName.Text;
        Run(() =>
        {
            store.Save(name, snapshot);
            RefreshProfiles(name);
            profileName.Clear();
            status.Text = $"Saved ‘{name}’.";
        });
    }

    private void ReplaceSelected()
    {
        if (profiles.SelectedItem is not string name ||
            MessageBox.Show(this, $"Replace ‘{name}’ with the current layout?", "Replace profile",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        Run(() =>
        {
            store.Save(name, snapshot, replace: true);
            RefreshProfiles(name);
            status.Text = $"Replaced ‘{name}’.";
        });
    }

    private void RefreshProfiles() => RefreshProfiles(null);

    private void RefreshProfiles(string? select)
    {
        var names = store.List();
        profiles.BeginUpdate();
        try
        {
            profiles.Items.Clear();
            profiles.Items.AddRange(names);
            if (names.Length > 0) profiles.SelectedIndex = select is null ? 0 : Math.Max(0, Array.IndexOf(names, select));
        }
        finally { profiles.EndUpdate(); }
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) when (ProfileStore.IsExpectedFailure(error)) { status.Text = error.Message; }
    }

    private static Button ActionButton(string text, int tabIndex, bool primary = false)
    {
        var button = new Button { Text = text, TabIndex = tabIndex, AutoSize = true, MinimumSize = new Size(72, 32) };
        AmbientTheme.Button(button, primary);
        return button;
    }
}
