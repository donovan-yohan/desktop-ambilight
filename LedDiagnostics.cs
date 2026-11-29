using SdkColor = OpenRGB.NET.Color;

namespace DesktopAmbient;

internal sealed record LedDiagnosticTarget(string Label, int DeviceIndex, int FirstLed, int LedCount)
{
    public override string ToString() => $"{Label}  ·  {LedCount} LED{(LedCount == 1 ? "" : "s")}";
}

internal sealed class LedDiagnosticSession(
    IReadOnlyDictionary<int, SdkColor[]> original,
    Action<IReadOnlyDictionary<int, SdkColor[]>, bool> write)
{
    private sealed record Effect(LedDiagnosticTarget Target, long StartedAt, int? Led, SdkColor Colour);
    private Effect? effect;
    private int phase = -1;
    internal bool Active => effect is not null || RestorePending;
    internal bool RestorePending { get; private set; }

    internal void Identify(LedDiagnosticTarget target, long now) =>
        Start(target, now, null, new SdkColor(128, 128, 128));

    internal void TestLed(LedDiagnosticTarget target, int wirePosition, SdkColor colour, long now)
    {
        if (wirePosition < 1 || wirePosition > target.LedCount)
            throw new ArgumentOutOfRangeException(nameof(wirePosition));
        Start(target, now, wirePosition - 1, colour);
    }

    private void Start(LedDiagnosticTarget target, long now, int? led, SdkColor colour)
    {
        if (RestorePending) throw new InvalidOperationException("Restore the previous colours before starting another test.");
        if (!original.TryGetValue(target.DeviceIndex, out var frame) || target.FirstLed < 0 ||
            target.LedCount < 1 || target.LedCount > frame.Length - target.FirstLed)
            throw new ArgumentOutOfRangeException(nameof(target));
        effect = new(target, now, led, colour);
        phase = -1;
        Tick(now);
    }

    internal void Tick(long now)
    {
        if (effect is not { } active) return;
        var elapsed = Math.Max(0, now - active.StartedAt);
        var identify = active.Led is null;
        if (elapsed >= (identify ? 3000 : 10_000))
        {
            Stop();
            return;
        }
        // A quarter-second pulse at each whole second. Skip any phase already sent.
        var next = identify ? (int)(elapsed / 1000) * 2 + (elapsed % 1000 < 250 ? 0 : 1) : 0;
        if (phase == next) return;
        var frame = original.ToDictionary(entry => entry.Key, entry => new SdkColor[entry.Value.Length]);
        if (next % 2 == 0)
            frame[active.Target.DeviceIndex].AsSpan(active.Target.FirstLed + (active.Led ?? 0),
                identify ? active.Target.LedCount : 1).Fill(active.Colour);
        write(frame, false);
        phase = next;
    }

    internal void Stop()
    {
        if (!Active) return;
        effect = null;
        phase = -1;
        RestorePending = true;
        write(original, true);
        RestorePending = false;
    }
}

internal sealed class LedDiagnosticsDialog : Form
{
    private readonly LedDiagnosticSession session;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 40 };
    private readonly ComboBox targets = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill,
        AccessibleName = "Detected light", MaxDropDownItems = 16, IntegralHeight = false };
    private readonly NumericUpDown position = new() { Minimum = 1, Value = 1, Width = 68, AccessibleName = "LED wire position" };
    private readonly Label status = new() { Text = "Ready. Selecting a light does not change its colour.", Dock = DockStyle.Fill };
    private readonly Button stop = new() { Text = "Stop & restore", AutoSize = true, Enabled = false };
    private bool closingForShutdown;
    private Control[] testControls = [];
    internal string? Failure { get; private set; }

    internal LedDiagnosticsDialog(IReadOnlyList<LedDiagnosticTarget> items, int skipped, LedDiagnosticSession session)
    {
        this.session = session;
        Text = "Light diagnostics";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        ClientSize = new(550, 272);
        AutoScaleDimensions = new(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = AmbientTheme.Background;
        ForeColor = AmbientTheme.Text;
        HandleCreated += (_, _) => AmbientTheme.DarkTitleBar(Handle);
        AmbientTheme.Field(targets);
        AmbientTheme.Field(position);
        status.ForeColor = AmbientTheme.Muted;

        var content = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(18), ColumnCount = 1, RowCount = 6 };
        content.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var height in new[] { 49, 35, 40, 40, 37 }) content.RowStyles.Add(new(SizeType.Absolute, height));
        content.RowStyles.Add(new(SizeType.Percent, 100));
        var summary = "Tests temporarily turn off the other lights in this list and restore their previous colours.";
        if (skipped > 0) summary += $" {skipped} other controller(s) are not in a supported Direct mode and are left alone.";
        content.Controls.Add(new Label { Text = summary, Dock = DockStyle.Fill }, 0, 0);
        targets.Items.AddRange(items.Cast<object>().ToArray());
        content.Controls.Add(targets, 0, 1);
        var identify = Button("Identify · 3 flashes", () => Run(test => test.Identify(Selected, Environment.TickCount64),
            "Identifying the selected light…"), primary: true);
        content.Controls.Add(Row(identify, stop), 0, 2);
        stop.Click += (_, _) => StopTest();
        var rgb = new[] { ("Red", new SdkColor(128, 0, 0)), ("Green", new SdkColor(0, 128, 0)),
            ("Blue", new SdkColor(0, 0, 128)), ("White", new SdkColor(128, 128, 128)) };
        var ledRow = Row(new Label { Text = "LED #", AutoSize = true, Margin = new(0, 8, 4, 0) }, position);
        foreach (var (label, colour) in rgb)
            ledRow.Controls.Add(Button(label, () => Run(test => test.TestLed(Selected, (int)position.Value, colour,
                Environment.TickCount64), $"Testing LED {position.Value} in {label.ToLowerInvariant()} for up to 10 seconds.")));
        testControls = [targets, identify, ledRow];
        content.Controls.Add(ledRow, 0, 3);
        content.Controls.Add(status, 0, 4);
        var done = Button("Done", Close);
        content.Controls.Add(Row(done), 0, 5);
        CancelButton = done;
        Controls.Add(content);
        AmbientTheme.Button(stop);
        targets.SelectedIndexChanged += (_, _) =>
        {
            StopTest();
            position.Maximum = Selected.LedCount;
            position.Value = 1;
        };
        targets.SelectedIndex = 0;
        timer.Tick += (_, _) =>
        {
            Run(test => test.Tick(Environment.TickCount64));
            if (!session.Active && Failure is null) status.Text = "Test finished. Previous colours restored.";
        };
    }

    private LedDiagnosticTarget Selected => (LedDiagnosticTarget)targets.SelectedItem!;

    private void Run(Action<LedDiagnosticSession> operation, string? label = null)
    {
        try
        {
            operation(session);
            if (label is not null && Failure is null) status.Text = label;
        }
        catch (Exception error)
        {
            try { if (!session.RestorePending) session.Stop(); }
            catch (Exception restore) { error = new InvalidOperationException($"{error.Message} Restore: {restore.Message}", error); }
            Failure = error.Message;
            status.Text = session.RestorePending ? "Could not restore all previous colours. Use Stop & restore to retry." : Failure;
        }
        foreach (var control in testControls) control.Enabled = Failure is null && !session.RestorePending;
        stop.Enabled = session.Active;
        timer.Enabled = session.Active && !session.RestorePending;
    }

    internal void StopTest()
    {
        if (closingForShutdown || !session.Active) return;
        Run(test =>
        {
            test.Stop();
            Failure = null;
        }, "Previous colours restored.");
    }

    internal Action? SuspendForShutdown()
    {
        closingForShutdown = true;
        timer.Stop();
        return session.Active ? session.Stop : null;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason != CloseReason.WindowsShutDown) StopTest();
        if (e.CloseReason == CloseReason.UserClosing && !closingForShutdown && session.RestorePending)
            e.Cancel = MessageBox.Show(this, "Some lights may still show the test colours. Close without confirming restoration?",
                "Light diagnostics", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }

    private static Button Button(string text, Action click, bool primary = false)
    {
        var button = new Button { Text = text, AutoSize = true };
        AmbientTheme.Button(button, primary);
        button.Click += (_, _) => click();
        return button;
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }
}
