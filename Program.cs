using System.Diagnostics;
using System.Runtime.InteropServices;
using DrawingColor = System.Drawing.Color;

namespace DesktopAmbient;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern int SetProcessShutdownParameters(uint level, uint flags);

    public static string Root { get; private set; } = "";
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(Root, "DesktopAmbient.csproj")))
        {
            var parent = Directory.GetParent(Root.TrimEnd(Path.DirectorySeparatorChar));
            if (parent is null) throw new InvalidOperationException("Could not locate Desktop Ambient folder.");
            Root = parent.FullName;
        }
        Directory.CreateDirectory(Path.Combine(Root, "verification"));
        if (args is ["--wait-for", var parentId] && int.TryParse(parentId, out var id))
        {
            try { using var parent = Process.GetProcessById(id); if (!parent.WaitForExit(5000)) return 1; }
            catch (ArgumentException) { }
            args = [];
        }
        var testOnOpen = args is ["--identify-cosmiq"];
        var identifyOneOnOpen = args is ["--identify-cosmiq-led"];
        var startOnOpen = testOnOpen || identifyOneOnOpen || args is ["--start"];
        var login = args is ["--startup"];
        if (args.Length > 0 && !startOnOpen && !login) return Verification.Run(args, Root);
        if (login && StartupRegistration.TryStartWithRam()) return 0;
        using var mutex = new Mutex(true, @"Local\Donovan.DesktopAmbient", out var acquired);
        if (!acquired)
        {
            if (!login) MessageBox.Show("Desktop Ambient is already running.");
            return 1;
        }
        try
        {
            // Send the last frame before Windows closes OpenRGB at the default priority (0x280).
            _ = SetProcessShutdownParameters(0x300, 0);
            using var form = new AmbientForm(Root);
            form.Shown += async (_, _) =>
            {
                if (login && form.StartInTrayAtLogin) form.WindowState = FormWindowState.Minimized;
                if (!startOnOpen && !form.StartLightsOnOpen) return;
                await form.StartLights();
                if (testOnOpen) form.StartCosmiqTest();
                if (identifyOneOnOpen) form.StartCosmiqTest(singleLed: true);
            };
            Application.Run(form);
            return 0;
        }
        catch (Exception error) { MessageBox.Show(error.Message, "Desktop Ambient"); return 1; }
    }
}

internal sealed class AmbientForm : Form
{
    private readonly string root, configPath;
    private readonly AmbientLayout layout;
    private readonly Button monitorButton = new() { Text = "Choose a display  ▾", TextAlign = ContentAlignment.MiddleLeft };
    private DesktopMonitor? selectedMonitor;
    private readonly Button start = new() { Text = "Start lights" };
    private readonly Button stop = new() { Text = "Stop", Enabled = false };
    private readonly Button cosmiqTest = new() { Text = "Identify Cosmiq", Enabled = false };
    private static readonly DrawingColor[] CosmiqPattern = Enumerable.Range(0, 3).SelectMany(_ => new[]
    {
        DrawingColor.Red, DrawingColor.Lime, DrawingColor.Yellow, DrawingColor.Magenta,
        DrawingColor.Cyan, DrawingColor.Black, DrawingColor.Blue, DrawingColor.White
    }).ToArray();
    private readonly PictureBox preview = new() { Dock = DockStyle.Fill, BackColor = DrawingColor.Black };
    private readonly ListBox groups = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "Choose a monitor to preview. Lights are stopped." };
    private readonly Label details = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly NumberField x = new("X", -320, 640, 1), y = new("Y", -200, 400, 1),
        width = new("Width", 1, 640, 1), height = new("Height", 1, 400, 1);
    private readonly CheckBox enabled = new() { Text = "Use this zone", AutoSize = true };
    private readonly Button rotate = new() { Text = "Rotate 90°", Dock = DockStyle.Fill, Enabled = false };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 100 };
    private readonly System.Windows.Forms.Timer saveSettings = new() { Interval = 300 };
    private readonly ToolTip colourTips = new();
    private readonly NotifyIcon tray = new() { Icon = SystemIcons.Application, Text = "Desktop Ambient", Visible = true };
    private OpenRgbOutput? backend;
    private RamCalibration? ramCalibrationPreview;
    private List<ZonePlan> plans = [];
    private readonly Dictionary<(string Device, string Zone), DrawingColor[]> previous = [];
    private bool running, editing, connecting;
    private long cosmiqTestEndsAt;
    private bool cosmiqSingleLed;
    private int cosmiqLedIndex;
    private readonly DrawingColor[] cosmiqSingleLedFrame = new DrawingColor[CosmiqPattern.Length];
    private string liveStatus = "";
    private int skippedZones;
    private long nextInventoryCheck;
    private LightGroup? draggedGroup;
    private Position? dragOrigin;
    private Point dragStart;
    private bool dragMoved;
    internal bool StartLightsOnOpen => layout.StartLightsOnOpen;
    internal bool StartInTrayAtLogin => layout.StartInTrayAtLogin;
    private LightGroup? Selected => groups.SelectedItem as LightGroup;
    public AmbientForm(string root)
    {
        this.root = root; configPath = Path.Combine(root, "layout.json");
        layout = AmbientLayout.Load(configPath);
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Desktop Ambient"; Size = new Size(1150, 770); MinimumSize = new Size(950, 680);
        StartPosition = FormStartPosition.CenterScreen; Font = new Font("Segoe UI", 10);
        BackColor = AmbientTheme.Background; ForeColor = AmbientTheme.Text;
        HandleCreated += (_, _) => AmbientTheme.DarkTitleBar(Handle);
        AmbientTheme.Field(groups);
        foreach (var button in new[] { monitorButton, start, stop, cosmiqTest, rotate }) AmbientTheme.Button(button, button == start);
        var main = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 14, 18, 12), ColumnCount = 2, RowCount = 4 };
        main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); main.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 302));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 50)); main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 79));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
        var toolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10), RowCount = 1, GrowStyle = TableLayoutPanelGrowStyle.AddColumns
        };
        toolbar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var displays = ScreenCapture.Monitors();
        var monitorMenu = AmbientTheme.Menu();
        foreach (var monitor in displays)
            monitorMenu.Items.Add(monitor.ToString(), null, (_, _) => ChooseMonitor(monitor));
        monitorButton.Click += (_, _) => monitorMenu.Show(monitorButton, new Point(0, monitorButton.Height));
        var fps = new NumberField("Capture FPS", 1, 30) { Value = layout.CaptureFps };
        var settingsButton = new Button { Text = "Settings" };
        AmbientTheme.Button(settingsButton);
        settingsButton.Click += (_, _) => ShowSettings();
        AddToolbarControl(monitorButton, 240);
        AddToolbarControl(start, 104);
        AddToolbarControl(stop, 60);
        AddToolbarControl(new Label { Text = "FPS", TextAlign = ContentAlignment.MiddleRight, ForeColor = AmbientTheme.Muted }, 37);
        AddToolbarControl(fps, 50);
        AddToolbarControl(cosmiqTest, 140);
        AddToolbarControl(settingsButton, 88);
        colourTips.SetToolTip(fps, "Target desktop capture rate and light updates per second.");
        fps.ValueChanged += (_, _) =>
        {
            layout.CaptureFps = (int)fps.Value;
            SetCaptureInterval();
            RefreshLiveStatus();
            QueueSettingsSave();
        };
        cosmiqTest.Click += (_, _) =>
        {
            if (cosmiqTestEndsAt == 0) StartCosmiqTest();
            else EndCosmiqTest();
        };
        if (layout.Groups.Any(group => group.Zone == "RAM") && !OpenRgbOutput.IsElevated())
        {
            var enableRam = new Button { Text = "Enable RAM" };
            AmbientTheme.Button(enableRam);
            enableRam.Padding = new Padding(4, 2, 4, 2);
            enableRam.Click += (_, _) => RestartForRam();
            AddToolbarControl(enableRam, 110);
        }
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        toolbar.ColumnCount++;
        main.Controls.Add(toolbar, 0, 0); main.SetColumnSpan(toolbar, 2);
        main.Controls.Add(preview, 0, 1);
        var list = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, RowCount = 4, BackColor = AmbientTheme.Panel,
            Padding = new Padding(12, 10, 12, 8), Margin = new Padding(10, 3, 0, 3)
        };
        list.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
        list.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        list.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
        list.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
        list.Controls.Add(new Label { Text = "Light positions", AutoSize = true, Font = new Font(Font, FontStyle.Bold) }, 0, 0);
        list.Controls.Add(groups, 0, 1);
        main.Controls.Add(list, 1, 1);
        var coordinates = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 2,
            Margin = new Padding(0, 6, 0, 6) };
        coordinates.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        coordinates.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        for (var pair = 0; pair < 2; pair++)
        {
            coordinates.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 54));
            coordinates.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        }
        AddCoordinate("X", x, 0, 0); AddCoordinate("Y", y, 2, 0);
        AddCoordinate("Width", width, 0, 1); AddCoordinate("Height", height, 2, 1);
        list.Controls.Add(coordinates, 0, 2);
        var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        actions.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        actions.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var place = new Button { Text = "Place light", Dock = DockStyle.Fill };
        AmbientTheme.Button(place);
        place.Margin = new Padding(0, 0, 4, 0);
        rotate.Margin = new Padding(4, 0, 0, 0);
        enabled.Anchor = AnchorStyles.Left;
        actions.Controls.Add(place, 0, 0);
        actions.Controls.Add(rotate, 1, 0);
        actions.Controls.Add(enabled, 0, 1);
        actions.SetColumnSpan(enabled, 2);
        list.Controls.Add(actions, 0, 3);
        var colours = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = AmbientTheme.Panel, ColumnCount = 5, RowCount = 2,
            Padding = new Padding(12, 9, 12, 5), Margin = new Padding(0, 8, 0, 0) };
        colours.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        colours.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (var column = 0; column < colours.ColumnCount; column++)
            colours.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        AddColourSlider(0, "Brightness", 0, 200, layout.Brightness, value => layout.Brightness = value,
            "Adjust the overall light output.");
        AddColourSlider(1, "Contrast", -100, 100, layout.Contrast, value => layout.Contrast = value,
            "Increase the difference between light and dark colours.");
        AddColourSlider(2, "Vibrance", -100, 100, layout.Vibrance, value => layout.Vibrance = value,
            "Boost muted colours more than already saturated colours.");
        AddColourSlider(3, "Saturation", -100, 100, layout.Saturation, value => layout.Saturation = value,
            "Change the strength of all colours.");
        var blockSizes = AmbientLayout.PixelBlockSizes;
        AddColourSlider(4, "Pixel blocks", 0, blockSizes.Length - 1, Array.IndexOf(blockSizes, layout.PixelBlockSize),
            value => layout.PixelBlockSize = blockSizes[value],
            "Average square blocks of the captured image. Move right for larger blocks.",
            value => value == 0 ? "Off" : $"{blockSizes[value]} px");
        main.Controls.Add(colours, 0, 2); main.SetColumnSpan(colours, 2);
        status.ForeColor = AmbientTheme.Muted;
        details.ForeColor = AmbientTheme.Muted;
        main.Controls.Add(status, 0, 3); main.Controls.Add(details, 1, 3);
        Controls.Add(main);
        saveSettings.Tick += (_, _) => { saveSettings.Stop(); layout.Save(configPath); };

        void AddToolbarControl(Control control, int width)
        {
            var column = toolbar.ColumnCount++;
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width + 6));
            control.Dock = DockStyle.Fill;
            control.Margin = new Padding(0, 0, 6, 0);
            toolbar.Controls.Add(control, column, 0);
        }

        void ChooseMonitor(DesktopMonitor monitor)
        {
            if (selectedMonitor == monitor) return;
            selectedMonitor = monitor;
            monitorButton.Text = $"{monitor}  ▾";
            Pause();
            previous.Clear();
            layout.Monitor = monitor.Id;
            layout.Save(configPath);
        }

        void AddCoordinate(string label, NumberField input, int column, int row)
        {
            coordinates.Controls.Add(new Label { Text = label, ForeColor = AmbientTheme.Muted, Anchor = AnchorStyles.Left,
                AutoSize = true, Margin = new Padding(0, 0, 1, 0) }, column, row);
            input.Dock = DockStyle.Fill;
            input.Margin = column == 0 ? new Padding(0, 3, 12, 3) : new Padding(0, 3, 0, 3);
            coordinates.Controls.Add(input, column + 1, row);
        }

        void AddColourSlider(int column, string name, int minimum, int maximum, int initial,
            Action<int> save, string tip, Func<int, string>? format = null)
        {
            format ??= value => $"{value}%";
            var label = new Label { Dock = DockStyle.Fill, Text = $"{name}  {format(initial)}", ForeColor = AmbientTheme.Text };
            var slider = new TrackBar
            {
                Dock = DockStyle.Fill,
                Minimum = minimum,
                Maximum = maximum,
                Value = initial,
                TickStyle = TickStyle.None,
                BackColor = AmbientTheme.Panel,
                AccessibleName = name,
                SmallChange = 1,
                LargeChange = maximum > 15 ? 10 : 1
            };
            colourTips.SetToolTip(slider, tip);
            slider.ValueChanged += (_, _) =>
            {
                save(slider.Value);
                label.Text = $"{name}  {format(slider.Value)}";
                previous.Clear();
                QueueSettingsSave();
            };
            colours.Controls.Add(label, column, 0);
            colours.Controls.Add(slider, column, 1);
        }
        foreach (var group in layout.Groups) groups.Items.Add(group);
        groups.SelectedIndexChanged += (_, _) => ShowSelection();
        place.Click += (_, _) => PlaceSelection();
        rotate.Click += (_, _) =>
        {
            if (Selected is not { Position: { } position } selected) return;
            Pause();
            selected.Position = position with { QuarterTurns = (position.QuarterTurns + 1) % 4 };
            layout.Save(configPath);
            ShowSelection();
        };
        enabled.CheckedChanged += (_, _) => UpdateZoneEnabled();
        colourTips.SetToolTip(enabled, "Uncheck to turn off the entire zone while lights are running.");
        foreach (var number in new[] { x, y, width, height }) number.ValueChanged += (_, _) => EditPosition();
        start.Click += async (_, _) => await StartLights(); stop.Click += (_, _) => Pause();
        preview.MouseDown += (_, e) => SelectPreviewLight(e);
        preview.MouseMove += (_, e) => DragPreviewLight(e.Location);
        preview.MouseUp += (_, _) => EndPreviewDrag();
        preview.MouseCaptureChanged += (_, _) => { if (!preview.Capture) EndPreviewDrag(); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
        menu.Items.Add("Stop lights", null, (_, _) => Pause()); menu.Items.Add("Exit", null, (_, _) => Close());
        tray.ContextMenuStrip = menu; tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) Hide(); };
        FormClosed += (_, _) =>
        {
            running = false;
            timer.Dispose(); saveSettings.Dispose();
            backend?.Dispose();
            preview.Image?.Dispose(); tray.Dispose(); colourTips.Dispose(); monitorMenu.Dispose();
            layout.Save(configPath);
        };
        SetCaptureInterval();
        timer.Tick += (_, _) => RenderFrame(); timer.Start();
        if (displays.FirstOrDefault(monitor => monitor.Id == layout.Monitor) is { } savedMonitor)
            ChooseMonitor(savedMonitor);
        if (groups.Items.Count > 0) groups.SelectedIndex = 0;
        details.Text = "Items marked [place me] need manual placement.";
        layout.Save(configPath);
        ResumeLayout(performLayout: true);
    }

    internal static bool ShouldBlackoutOnSessionEnd(bool enabled, nint confirmed, nint flags)
    {
        const long logoff = 0x80000000, closeApp = 0x1;
        return enabled && confirmed != 0 && ((long)flags & (logoff | closeApp)) == 0;
    }

    protected override void WndProc(ref Message message)
    {
        const int endSession = 0x0016;
        if (message.Msg == endSession && backend is { } output &&
            ShouldBlackoutOnSessionEnd(layout.TurnOffLightsOnShutdown, message.WParam, message.LParam))
        {
            // Transfer the connection before waiting. No more screen frames or concurrent disposal.
            running = false;
            backend = null;
            const int budgetMs = 1500;
            var deadline = Environment.TickCount64 + budgetMs;
            var blackout = Task.Run(() =>
            {
                try
                {
                    try { output.BlackoutForShutdown(deadline); }
                    finally { output.ReleaseForWindowsShutdown(); }
                }
                catch (Exception error) { Trace.TraceWarning("Could not turn off lights at shutdown: {0}", error.Message); }
            });
            if (!blackout.Wait(budgetMs)) Trace.TraceWarning("Turning off lights at shutdown timed out.");
        }
        base.WndProc(ref message);
    }

    private void ShowSelection()
    {
        editing = true;
        rotate.Enabled = Selected?.Position is not null;
        colourTips.SetToolTip(rotate, $"Current rotation: {(Selected?.Position?.QuarterTurns ?? 0) * 90}°.");
        if (Selected is { } group)
        {
            enabled.Checked = layout.Groups.Where(member => member.Device == group.Device && member.Zone == group.Zone)
                .All(member => member.Enabled);
            var p = group.Position; x.Value = Math.Clamp((decimal)(p?.X ?? 0), x.Minimum, x.Maximum); y.Value = Math.Clamp((decimal)(p?.Y ?? 0), y.Minimum, y.Maximum);
            width.Value = Math.Clamp((decimal)(p is null ? 48 : group.Bounds.Width), width.Minimum, width.Maximum);
            height.Value = Math.Clamp((decimal)(p is null ? 40 : group.Bounds.Height), height.Minimum, height.Maximum);
        }
        editing = false;
    }
    private void UpdateZoneEnabled()
    {
        if (editing || Selected is not { } selected) return;
        foreach (var group in layout.Groups.Where(group => group.Device == selected.Device && group.Zone == selected.Zone))
            group.Enabled = enabled.Checked;
        layout.Save(configPath);
        previous.Remove((selected.Device, selected.Zone));
        if (!running || backend is null) return;
        try
        {
            BindLightingLayout(backend, preserveModes: true);
            RefreshLiveStatus();
        }
        catch (Exception error) { StopAfterLightingError(error); }
    }
    private void EditPosition()
    {
        if (editing || Selected is not { Position: { } position } group) return;
        Pause();
        group.Position = position with { X = (float)x.Value, Y = (float)y.Value, ScaleX = (float)width.Value / group.Width, ScaleY = (float)height.Value / group.Height };
        layout.Save(configPath);
    }
    private void PlaceSelection()
    {
        if (Selected is not { } group) return;
        Pause(); group.Position ??= new(136, 80, 48f / group.Width, 40f / group.Height);
        var index = groups.SelectedIndex; groups.Items[index] = group; groups.SelectedIndex = index;
        layout.Save(configPath); ShowSelection();
        status.Text = "Drag the selected rectangle on the preview, or edit X / Y / Width / Height.";
    }
    private void Pause(string? reason = null)
    {
        running = false; stop.Enabled = false; start.Enabled = !connecting;
        EndCosmiqTest();
        cosmiqTest.Enabled = false;
        if (reason is not null) status.Text = reason;
        else status.Text = "Lights stopped. Preview continues; last colour is held.";
    }
    private void ShowSettings()
    {
        using var dialog = new AmbientSettingsDialog(layout);
        dialog.RamCalibrationChanged += balance => ramCalibrationPreview = balance;
        DialogResult result;
        try { result = dialog.ShowDialog(this); }
        finally { ramCalibrationPreview = null; }
        if (result != DialogResult.OK) return;
        try
        {
            StartupRegistration.SetEnabled(dialog.WithWindows);
            layout.StartLightsOnOpen = dialog.WithLights;
            layout.StartInTrayAtLogin = dialog.InTray;
            layout.TurnOffLightsOnShutdown = dialog.TurnOffLightsOnShutdown;
            layout.RamBalance = dialog.RamCalibration.Colour;
            layout.RamWhiteBalance = dialog.RamCalibration.White;
            layout.Save(configPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show(this, error.Message, "Could not save settings", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void QueueSettingsSave()
    {
        saveSettings.Stop();
        saveSettings.Start();
    }

    private void SetCaptureInterval() => timer.Interval = (int)Math.Round(1000d / layout.CaptureFps);

    private void RefreshLiveStatus()
    {
        if (!running) return;
        var mapped = plans.Sum(plan => plan.Points.Count(point => point is not null));
        var off = plans.Count(plan => plan.Blackout);
        var unplaced = plans.Where(plan => !plan.Blackout).Sum(plan => plan.Points.Length) - mapped;
        liveStatus = $"{mapped} LEDs · target {layout.CaptureFps} FPS" +
            (off > 0 ? $" · {off} zones off" : "") +
            (unplaced > 0 ? $" · {unplaced} unplaced LEDs off" : "") +
            (skippedZones > 0 ? $" · {skippedZones} zones skipped" : "");
        if (cosmiqTestEndsAt == 0) status.Text = liveStatus;
    }

    private void RestartForRam()
    {
        if (connecting) return;
        try
        {
            var launch = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = $"--wait-for {Environment.ProcessId}",
                WorkingDirectory = root
            };
            using var process = Process.Start(launch);
            if (process is not null) Close();
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            status.Text = error.NativeErrorCode == 1223 ? "Administrator prompt cancelled. Other lights are still available." : error.Message;
        }
    }

    internal async Task StartLights()
    {
        if (selectedMonitor is null) { status.Text = "Choose the monitor shown in preview first."; return; }
        if (layout.Compile().Plans.Count == 0) { status.Text = "Place at least one complete lighting zone first."; return; }
        connecting = true; start.Enabled = false;
        status.Text = "Connecting to local lighting controller...";
        try
        {
            if (OpenRgbOutput.CompetingWriter() is { } conflict) throw new InvalidOperationException($"Close {conflict} before starting lights.");
            if (backend is null) backend = await Task.Run(() => OpenRgbOutput.Connect(root));
            var ramCount = backend.ConfigureRam(layout);
            BindLightingLayout(backend);
            if (ramCount > 0)
            {
                layout.Save(configPath);
                ShowSelection();
            }
            details.Text = ramCount > 0 ? $"RAM sticks detected: {ramCount}." :
                OpenRgbOutput.IsElevated() ? "RAM not detected. Check that PawnIO is installed." : "Click Enable RAM to give OpenRGB access to the RAM lights.";
            previous.Clear();
            running = true;
            stop.Enabled = true;
            nextInventoryCheck = 0;
            RefreshLiveStatus();
        }
        catch (Exception error) { StopAfterLightingError(error); }
        finally { connecting = false; start.Enabled = !running; }
    }

    private void BindLightingLayout(OpenRgbOutput output, bool preserveModes = false)
    {
        var compiled = layout.Compile();
        plans = output.Bind(compiled.Plans, preserveModes);
        if (plans.Count == 0) throw new InvalidOperationException("No configured lights were detected.");
        skippedZones = compiled.Excluded.Count + compiled.Plans.Count - plans.Count;
        cosmiqTest.Enabled = plans.Any(plan => !plan.Blackout && plan.Zone == "ARGB_V2_3" &&
            plan.Points.Length == CosmiqPattern.Length);
        if (!cosmiqTest.Enabled) EndCosmiqTest();
    }

    private void StopAfterLightingError(Exception error)
    {
        Pause(error.Message);
        backend?.Dispose();
        backend = null;
    }
    internal void StartCosmiqTest(bool singleLed = false)
    {
        if (!running || !cosmiqTest.Enabled) return;
        cosmiqSingleLed = singleLed;
        cosmiqLedIndex = 0;
        cosmiqTestEndsAt = singleLed ? long.MaxValue : Environment.TickCount64 + 180_000;
        cosmiqTest.Text = "End Cosmiq test";
        status.Text = "Cosmiq identification is live. Other lights still follow the screen.";
    }

    private void EndCosmiqTest()
    {
        cosmiqTestEndsAt = 0;
        cosmiqTest.Text = "Identify Cosmiq";
        if (running) status.Text = liveStatus;
    }

    private DrawingColor[] ReadCosmiqTestFrame()
    {
        if (!cosmiqSingleLed) return CosmiqPattern;
        var path = Path.Combine(root, "verification", "cosmiq-led.txt");
        if (File.Exists(path) && int.TryParse(File.ReadAllText(path), out var index) &&
            index >= 1 && index <= cosmiqSingleLedFrame.Length && index != cosmiqLedIndex)
        {
            cosmiqLedIndex = index;
            Array.Fill(cosmiqSingleLedFrame, DrawingColor.Black);
            cosmiqSingleLedFrame[index - 1] = DrawingColor.Red;
            status.Text = $"Identifying Cosmiq wire position {index} of {cosmiqSingleLedFrame.Length}.";
        }
        return cosmiqSingleLedFrame;
    }

    private Rectangle ImageBounds()
    {
        var ratio = Math.Min(preview.Width / 320f, preview.Height / 200f);
        return new((int)((preview.Width - 320 * ratio) / 2), (int)((preview.Height - 200 * ratio) / 2), (int)(320 * ratio), (int)(200 * ratio));
    }
    private PointF CanvasPoint(Point point)
    {
        var b = ImageBounds(); return new((point.X - b.X) * 320f / b.Width, (point.Y - b.Y) * 200f / b.Height);
    }
    private void SelectPreviewLight(MouseEventArgs mouse)
    {
        var image = ImageBounds();
        if (mouse.Button != MouseButtons.Left || selectedMonitor is null || !image.Contains(mouse.Location)) return;
        var point = CanvasPoint(mouse.Location);
        var edgeTolerance = 5f * AmbientLayout.CanvasWidth / image.Width;
        var selected = layout.Groups.Where(group => group.Position is not null && group.Bounds.Contains(point))
            .OrderBy(group => DistanceFromEdge(group.Bounds, point) > edgeTolerance)
            .ThenBy(group => group.Bounds.Width * group.Bounds.Height)
            .FirstOrDefault();
        if (selected is null) return;
        groups.SelectedItem = selected;
        if (groups.SelectedIndex < groups.TopIndex ||
            groups.SelectedIndex >= groups.TopIndex + Math.Max(1, groups.ClientSize.Height / groups.ItemHeight))
            groups.TopIndex = groups.SelectedIndex;
        draggedGroup = selected;
        dragOrigin = selected.Position;
        dragStart = mouse.Location;
        dragMoved = false;
        preview.Capture = true;
    }

    private static float DistanceFromEdge(RectangleF bounds, PointF point) =>
        Math.Min(Math.Min(point.X - bounds.Left, bounds.Right - point.X),
                 Math.Min(point.Y - bounds.Top, bounds.Bottom - point.Y));

    private void DragPreviewLight(Point location)
    {
        if (draggedGroup is null || dragOrigin is not { } origin) return;
        if (!dragMoved)
        {
            var size = SystemInformation.DragSize;
            if (Math.Abs(location.X - dragStart.X) < size.Width / 2 &&
                Math.Abs(location.Y - dragStart.Y) < size.Height / 2) return;
            dragMoved = true;
            Pause();
        }
        var startPoint = CanvasPoint(dragStart);
        var point = CanvasPoint(location);
        draggedGroup.Position = origin with {
            X = Math.Clamp(origin.X + point.X - startPoint.X, 0, 319),
            Y = Math.Clamp(origin.Y + point.Y - startPoint.Y, 0, 199)
        };
        ShowSelection();
    }

    private void EndPreviewDrag()
    {
        draggedGroup = null;
        dragOrigin = null;
        var moved = dragMoved;
        dragMoved = false;
        if (preview.Capture) preview.Capture = false;
        if (moved) layout.Save(configPath);
    }

    private void RenderFrame()
    {
        if (selectedMonitor is not { } monitor || (!Visible && !running)) return;
        try
        {
            using var frame = ScreenCapture.Capture(monitor);
            using var blocks = layout.PixelBlockSize > 1 ? AmbientLayout.AveragePixelBlocks(frame, layout.PixelBlockSize) : null;
            var source = blocks ?? frame;
            var active = running ? plans : layout.Compile().Plans;
            var sampled = new Dictionary<(string Device, string Zone), DrawingColor[]>();
            var adjustments = layout.Adjustments;
            var smoothing = MathF.Pow(layout.Smoothing / 100f, 10f / layout.CaptureFps);
            foreach (var zone in active)
            {
                var key = (zone.Device, zone.Zone);
                var colors = AmbientLayout.Sample(source, zone, adjustments);
                if (!zone.Blackout && previous.TryGetValue(key, out var old) && old.Length == colors.Length)
                    for (var i = 0; i < colors.Length; i++)
                    {
                        byte Mix(byte a, byte b) => (byte)MathF.Round(a * smoothing + b * (1 - smoothing));
                        colors[i] = DrawingColor.FromArgb(Mix(old[i].R, colors[i].R), Mix(old[i].G, colors[i].G), Mix(old[i].B, colors[i].B));
                    }
                previous[key] = colors;
                sampled[key] = colors;
            }
            if (running && backend is not null)
            {
                if (cosmiqTestEndsAt > 0)
                {
                    if (Environment.TickCount64 >= cosmiqTestEndsAt) EndCosmiqTest();
                    else
                    {
                        var zone = plans.Single(plan => plan.Zone == "ARGB_V2_3");
                        sampled[(zone.Device, zone.Zone)] = ReadCosmiqTestFrame();
                    }
                }
                var now = Environment.TickCount64;
                if (now >= nextInventoryCheck)
                {
                    nextInventoryCheck = now + 1000;
                    if (OpenRgbOutput.CompetingWriter() is { } conflict) throw new InvalidOperationException($"Paused because {conflict} started.");
                    backend.ValidateInventory();
                }
                backend.WriteFrame(plans, sampled, ramCalibrationPreview ?? layout.RamCalibration);
            }
            if (!Visible) return;
            AmbientLayout.ApplyPreviewColours(source, adjustments);
            var surface = new Bitmap(Math.Max(1, preview.Width), Math.Max(1, preview.Height));
            using (var graphics = Graphics.FromImage(surface))
            {
                graphics.Clear(DrawingColor.Black);
                var b = ImageBounds();
                if (blocks is not null)
                {
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                    graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                }
                graphics.DrawImage(source, b);
                graphics.TranslateTransform(b.X, b.Y); graphics.ScaleTransform(b.Width / 320f, b.Height / 200f);
                foreach (var group in layout.Groups.Where(g => g.Position is not null))
                {
                    using var pen = new Pen(group == Selected ? DrawingColor.White : DrawingColor.FromArgb(170, 70, 190, 230), group == Selected ? 1 : .5f);
                    var bounds = group.Bounds; graphics.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width, bounds.Height);
                }
                foreach (var zone in active)
                {
                    var colors = sampled[(zone.Device, zone.Zone)];
                    for (var i = 0; i < zone.Points.Length; i++)
                    {
                        if (zone.Points[i] is not { } p) continue;
                        using var brush = new SolidBrush(colors[i]);
                        graphics.FillEllipse(brush, p.X - 1.3f, p.Y - 1.3f, 2.6f, 2.6f);
                    }
                }
            }
            var oldImage = preview.Image; preview.Image = surface; oldImage?.Dispose();
        }
        catch (Exception error) { StopAfterLightingError(error); }
    }
}
