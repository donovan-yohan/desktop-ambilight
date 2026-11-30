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
        if (args is ["--lights", ..]) return LightingPipe.RunCli(args[1..]);
        Root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(Root, "DesktopAmbient.csproj")))
        {
            var parent = Directory.GetParent(Root.TrimEnd(Path.DirectorySeparatorChar));
            if (parent is null) throw new InvalidOperationException("Could not locate Desktop Ambient folder.");
            Root = parent.FullName;
        }
        if (args is ["--profiles", ..]) return ProfileStore.RunCli(Root, args[1..]);
        ApplicationConfiguration.Initialize();
        Directory.CreateDirectory(Path.Combine(Root, "verification"));
        if (args is ["--wait-for", var parentId] && int.TryParse(parentId, out var id))
        {
            try { using var parent = Process.GetProcessById(id); if (!parent.WaitForExit(5000)) return 1; }
            catch (ArgumentException) { }
            args = [];
        }
        var testOnOpen = args is ["--identify-cosmiq"];
        var identifyOneOnOpen = args is ["--identify-cosmiq-led"];
        var profile = args is ["--profile", _] or ["--profile", _, "--start"] ? args[1] : null;
        if (args is ["--profile", ..] && profile is null)
        {
            Console.Error.WriteLine("Usage: --profile NAME [--start]");
            return 2;
        }
        var startOnOpen = testOnOpen || identifyOneOnOpen || args is ["--start"] or ["--profile", _, "--start"];
        var login = args is ["--startup"];
        if (args.Length > 0 && !startOnOpen && !login && profile is null) return Verification.Run(args, Root);
        if (login && StartupRegistration.TryStartWithRam()) return 0;
        using var mutex = new Mutex(true, @"Local\Donovan.DesktopAmbient", out var acquired);
        if (!acquired)
        {
            if (!login) MessageBox.Show("Desktop Ambient is already running.");
            return 1;
        }
        try
        {
            using var workingLayout = ProfileStore.LockWorkingLayout(Root);
            // Send the last frame before Windows closes OpenRGB at the default priority (0x280).
            _ = SetProcessShutdownParameters(0x300, 0);
            var selected = profile is null ? null : new ProfileStore(Root).Load(profile);
            using var form = new AmbientForm(Root, selected);
            form.Shown += (_, _) =>
            {
                if (login && form.StartInTrayAtLogin) form.WindowState = FormWindowState.Minimized;
                if (startOnOpen || form.StartLightsOnOpen) form.RequestLights(testOnOpen, identifyOneOnOpen);
                form.StartLightingControls();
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
    private AmbientLayout layout;
    private CaptureSession captureSource;
    private readonly ProfileStore profileStore;
    private readonly Button monitorButton = new() { Text = "Choose a source  ▾", TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private bool sourceWaiting;
    private readonly Button start = new() { Text = "Start lights" };
    private readonly Button stop = new() { Text = "Stop", Enabled = false };
    private readonly Button diagnosticsButton = new() { Text = "Diagnostics  ▾" };
    private readonly ToolStripMenuItem cosmiqTest = new() { Text = "Identify Cosmiq", Enabled = false };
    private static readonly DrawingColor[] CosmiqPattern = Enumerable.Range(0, 3).SelectMany(_ => new[]
    {
        DrawingColor.Red, DrawingColor.Lime, DrawingColor.Yellow, DrawingColor.Magenta,
        DrawingColor.Cyan, DrawingColor.Black, DrawingColor.Blue, DrawingColor.White
    }).ToArray();
    private readonly MappingPreview preview = new() { Dock = DockStyle.Fill };
    private Bitmap? lastPreviewFrame;
    private readonly NumberField fps = new("Capture FPS", 1, 30);
    private readonly List<Action> loadSliders = [];
    private readonly ListBox groups = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "Choose a source to preview. Lights are stopped." };
    private readonly Label details = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly NumberField x = new("X", -320, 640, 1), y = new("Y", -200, 400, 1),
        width = new("Width", 1, 640, 1), height = new("Height", 1, 400, 1);
    private readonly CheckBox enabled = new() { Text = "Use this zone", AutoSize = true };
    private readonly Button rotate = new() { Text = "Rotate 90°", Dock = DockStyle.Fill, Enabled = false };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 100 };
    private readonly System.Windows.Forms.Timer saveSettings = new() { Interval = 300 };
    private readonly ToolTip colourTips = new();
    private readonly Icon appIcon = new(typeof(AmbientForm), "ambilight.ico");
    private readonly NotifyIcon tray = new() { Text = "Desktop Ambient" };
    private readonly LightingIntent lighting = new();
    private readonly LightingHotkey hotkey = new();
    private LightingShortcut shortcut = LightingShortcut.Default;
    private LightingPipe? lightingPipe;
    private string? shortcutError, blackoutError, diagnosticRestoreError;
    private bool lostLightingBindings, lightingControlsStarted;
    private OpenRgbOutput? backend;
    private LedDiagnosticsDialog? diagnosticsDialog;
    private bool diagnosticsOpen, closing;
    private RamCalibration? ramCalibrationPreview;
    private List<ZonePlan> plans = [];
    private readonly Dictionary<(string Device, string Zone), DrawingColor[]> previous = [];
    private bool running, editing, connecting, loadingProfile;
    private bool identifyOnConnect, singleLedOnConnect;
    private long cosmiqTestEndsAt;
    private bool cosmiqSingleLed;
    private int cosmiqLedIndex;
    private readonly DrawingColor[] cosmiqSingleLedFrame = new DrawingColor[CosmiqPattern.Length];
    private string liveStatus = "";
    private int skippedZones;
    private long nextInventoryCheck;

    internal bool StartLightsOnOpen => layout.StartLightsOnOpen;
    internal bool StartInTrayAtLogin => layout.StartInTrayAtLogin;
    private LightGroup? Selected => groups.SelectedItem as LightGroup;
    public AmbientForm(string root, AmbientLayout? initialLayout = null)
    {
        this.root = root; configPath = Path.Combine(root, "layout.json");
        profileStore = new(root);
        layout = initialLayout ?? AmbientLayout.Load(configPath);
        if (initialLayout is not null) profileStore.PreserveWorkingLifecycle(layout);
        captureSource = new(layout);
        try { shortcut = LightingShortcutSettings.Load(); }
        catch (Exception error) when (IsSettingsError(error)) { shortcutError = error.Message; }
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Desktop Ambient"; Size = new Size(1150, 770); MinimumSize = new Size(950, 680);
        Icon = appIcon;
        StartPosition = FormStartPosition.CenterScreen; Font = new Font("Segoe UI", 10);
        BackColor = AmbientTheme.Background; ForeColor = AmbientTheme.Text;
        HandleCreated += (_, _) => AmbientTheme.DarkTitleBar(Handle);
        HandleCreated += (_, _) => RegisterSavedShortcut();
        HandleDestroyed += (_, _) => hotkey.Release();
        AmbientTheme.Field(groups);
        foreach (var button in new[] { monitorButton, start, stop, diagnosticsButton, rotate }) AmbientTheme.Button(button, button == start);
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
        var monitorMenu = AmbientTheme.Menu();
        monitorButton.Click += (_, _) =>
        {
            foreach (ToolStripItem old in monitorMenu.Items.Cast<ToolStripItem>().ToArray()) old.Dispose();
            monitorMenu.Items.Add("Choose a window…", null, (_, _) => SelectWindow());
            monitorMenu.Items.Add("Corner Lamp (app only)", null, (_, _) => SelectFeed());
            monitorMenu.Items.Add(new ToolStripSeparator());
            foreach (var monitor in ScreenCapture.Monitors())
                monitorMenu.Items.Add(monitor.ToString(), null, (_, _) => SelectDisplay(monitor));
            monitorMenu.Show(monitorButton, new Point(0, monitorButton.Height));
        };
        fps.Value = layout.CaptureFps;
        var settingsButton = new Button { Text = "Settings ▾", AccessibleName = "Settings" };
        var profilesButton = new Button { Text = "Profiles" };
        AmbientTheme.Button(settingsButton);
        // Keep the chevron on the same line and center the painted ink in the flat button.
        settingsButton.Padding = new Padding(2, 0, 2, 4);
        AmbientTheme.Button(profilesButton);
        var settingsMenu = AmbientTheme.Menu();
        settingsMenu.Items.Add("App settings…", null, (_, _) => ShowSettings());
        var enableRam = settingsMenu.Items.Add("Enable RAM…", null, (_, _) => RestartForRam());
        var canEnableRam = !OpenRgbOutput.IsElevated();
        settingsMenu.Opening += (_, _) => enableRam.Visible = canEnableRam && layout.Groups.Any(group => group.Zone == "RAM");
        settingsButton.Click += (_, _) => settingsMenu.Show(settingsButton, new Point(0, settingsButton.Height));
        profilesButton.Click += (_, _) => ShowProfiles();
        AddToolbarControl(monitorButton, 220);
        AddToolbarControl(start, 104);
        AddToolbarControl(stop, 60);
        AddToolbarControl(new Label { Text = "FPS", TextAlign = ContentAlignment.MiddleRight, ForeColor = AmbientTheme.Muted }, 37);
        AddToolbarControl(fps, 50);
        AddToolbarControl(diagnosticsButton, 125);
        AddToolbarControl(profilesButton, 89);
        AddToolbarControl(settingsButton, 88);
        colourTips.SetToolTip(fps, "Target source sampling and light updates per second.");
        fps.ValueChanged += (_, _) =>
        {
            if (loadingProfile) return;
            layout.CaptureFps = (int)fps.Value;
            SetCaptureInterval();
            RefreshLiveStatus();
            QueueSettingsSave();
        };
        var diagnosticsMenu = AmbientTheme.Menu();
        var identify = diagnosticsMenu.Items.Add("Identify devices and test LEDs…", null, async (_, _) => await ShowDiagnostics());
        diagnosticsMenu.Opening += (_, _) => identify.Enabled = !lighting.Off && backend?.MasterOutputSuspended != true;
        diagnosticsMenu.Items.Add(cosmiqTest);
        diagnosticsButton.Click += (_, _) => diagnosticsMenu.Show(diagnosticsButton, new Point(0, diagnosticsButton.Height));
        cosmiqTest.Click += (_, _) =>
        {
            if (cosmiqTestEndsAt == 0) StartCosmiqTest();
            else EndCosmiqTest();
        };
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        toolbar.ColumnCount++;
        main.Controls.Add(toolbar, 0, 0); main.SetColumnSpan(toolbar, 2);
        var editor = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        editor.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        editor.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var viewBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = AmbientTheme.Panel, Margin = Padding.Empty };
        viewBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        viewBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        viewBar.Controls.Add(new Label { Text = "Mapping preview", AutoEllipsis = true, Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(9, 0, 0, 0) }, 0, 0);
        var viewActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0, 2, 4, 0) };
        AddViewButton("−", "Zoom out", preview.ZoomOut);
        AddViewButton("Fit", "Fit entire source", preview.Fit);
        AddViewButton("+", "Zoom in", preview.ZoomIn);
        viewBar.Controls.Add(viewActions, 1, 0);
        editor.Controls.Add(viewBar, 0, 0);
        editor.Controls.Add(preview, 0, 1);
        main.Controls.Add(editor, 0, 1);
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
        var colours = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = AmbientTheme.Panel, ColumnCount = 6, RowCount = 2,
            Padding = new Padding(12, 9, 12, 5), Margin = new Padding(0, 8, 0, 0) };
        colours.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        colours.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (var column = 0; column < colours.ColumnCount; column++)
            colours.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / colours.ColumnCount));
        AddColourSlider(0, "Brightness", 0, 200, () => layout.Brightness, value => layout.Brightness = value,
            "Adjust the overall light output.");
        AddColourSlider(1, "Contrast", -100, 100, () => layout.Contrast, value => layout.Contrast = value,
            "Increase the difference between light and dark colours.");
        AddColourSlider(2, "Vibrance", -100, 100, () => layout.Vibrance, value => layout.Vibrance = value,
            "Boost muted colours more than already saturated colours.");
        AddColourSlider(3, "Saturation", -100, 100, () => layout.Saturation, value => layout.Saturation = value,
            "Change the strength of all colours.");
        AddColourSlider(4, "Hue shift", -180, 180, () => layout.HueShiftDegrees, value => layout.HueShiftDegrees = value,
            "Rotate the preview and light colours. Set to 0° for no shift.", value => $"{value:+0;-0;0}°");
        var blockSizes = AmbientLayout.PixelBlockSizes;
        AddColourSlider(5, "Pixel blocks", 0, blockSizes.Length - 1, () => Array.IndexOf(blockSizes, layout.PixelBlockSize),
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

        void AddViewButton(string text, string accessibleName, Action click)
        {
            var button = new Button { Text = text, AccessibleName = accessibleName, Size = new Size(43, 30), Margin = new Padding(2) };
            AmbientTheme.Button(button);
            button.Padding = Padding.Empty;
            colourTips.SetToolTip(button, accessibleName);
            button.Click += (_, _) => click();
            viewActions.Controls.Add(button);
        }

        void AddCoordinate(string label, NumberField input, int column, int row)
        {
            coordinates.Controls.Add(new Label { Text = label, ForeColor = AmbientTheme.Muted, Anchor = AnchorStyles.Left,
                AutoSize = true, Margin = new Padding(0, 0, 1, 0) }, column, row);
            input.Dock = DockStyle.Fill;
            input.Margin = column == 0 ? new Padding(0, 3, 12, 3) : new Padding(0, 3, 0, 3);
            coordinates.Controls.Add(input, column + 1, row);
        }

        void AddColourSlider(int column, string name, int minimum, int maximum, Func<int> getValue,
            Action<int> save, string tip, Func<int, string>? format = null)
        {
            var initial = getValue();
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
                label.Text = $"{name}  {format(slider.Value)}";
                if (loadingProfile) return;
                save(slider.Value);
                previous.Clear();
                RedrawLastPreview();
                QueueSettingsSave();
            };
            colours.Controls.Add(label, column, 0);
            colours.Controls.Add(slider, column, 1);
            loadSliders.Add(() => slider.Value = getValue());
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
            RedrawLastPreview();
        };
        enabled.CheckedChanged += (_, _) => UpdateZoneEnabled();
        colourTips.SetToolTip(enabled, "Uncheck to turn off the entire zone while lights are running.");
        x.ValueChanged += (_, _) => EditPosition((_, position) => position with { X = (float)x.Value });
        y.ValueChanged += (_, _) => EditPosition((_, position) => position with { Y = (float)y.Value });
        width.ValueChanged += (_, _) => EditPosition((group, position) => position with { ScaleX = (float)width.Value / group.Width });
        height.ValueChanged += (_, _) => EditPosition((group, position) => position with { ScaleY = (float)height.Value / group.Height });
        start.Click += (_, _) => DispatchLightingCommand(LightingCommand.On); stop.Click += (_, _) => Pause();
        preview.GroupSelected += SelectPreviewGroup;
        preview.PlacementChanged += (group, position) =>
        {
            if (group.Position == position) return;
            if (lighting.Armed || running) Pause();
            group.Position = position;
            previous.Clear();
            ShowSelection();
            RedrawLastPreview();
        };
        preview.PlacementCommitted += () => layout.Save(configPath);
        var menu = AmbientTheme.Menu();
        menu.Items.Add("Open", null, (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
        var turnOn = menu.Items.Add("Turn lights on", null, (_, _) => DispatchLightingCommand(LightingCommand.On));
        var turnOff = menu.Items.Add("Turn lights off", null, (_, _) => DispatchLightingCommand(LightingCommand.Off));
        var hold = menu.Items.Add("Stop (hold last colour)", null, (_, _) => Pause());
        menu.Opening += (_, _) =>
        {
            turnOn.Enabled = !lighting.Armed;
            turnOff.Enabled = !lighting.Off || blackoutError is not null;
            hold.Enabled = lighting.Armed;
        };
        menu.Items.Add("Exit", null, (_, _) => Close());
        tray.ContextMenuStrip = menu; tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
        tray.Icon = appIcon;
        tray.Visible = true;
        UpdateTrayLighting();
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) Hide(); };
        VisibleChanged += (_, _) => { if (!Visible && !lighting.Armed) captureSource.Suspend(); };
        FormClosed += (_, _) =>
        {
            closing = true;
            CloseLightingControls();
            running = false;
            diagnosticsDialog?.StopTest();
            timer.Dispose(); saveSettings.Dispose();
            captureSource.Dispose();
            lastPreviewFrame?.Dispose();
            backend?.Dispose();
            backend = null;
            colourTips.Dispose(); monitorMenu.Dispose(); diagnosticsMenu.Dispose(); settingsMenu.Dispose(); menu.Dispose();
            layout.Save(configPath);
        };
        SetCaptureInterval();
        timer.Tick += (_, _) => RenderFrame(); timer.Start();
        RefreshSourceLabel();
        if (groups.Items.Count > 0) groups.SelectedIndex = 0;
        ClearPreview();
        details.Text = "Wheel to zoom · Drag empty space to pan";
        layout.Save(configPath);
        ResumeLayout(performLayout: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { CloseLightingControls(); tray.Dispose(); }
        base.Dispose(disposing);
        if (disposing) appIcon.Dispose();
    }

    internal void StartLightingControls()
    {
        lightingControlsStarted = true;
        RegisterSavedShortcut();
        if (shortcutError is not null)
            tray.ShowBalloonTip(3500, "Lighting shortcut unavailable", shortcutError, ToolTipIcon.Warning);
        try { lightingPipe = new LightingPipe(QueueLightingCommand); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            tray.ShowBalloonTip(3500, "Script controls unavailable", error.Message, ToolTipIcon.Warning);
        }
    }

    private void CloseLightingControls()
    {
        lightingPipe?.Dispose();
        lightingPipe = null;
        hotkey.Release();
    }

    private Task<LightingReply> QueueLightingCommand(LightingCommand command, CancellationToken cancel)
    {
        var reply = new TaskCompletionSource<LightingReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BeginInvoke(() =>
            {
                if (cancel.IsCancellationRequested) { reply.TrySetCanceled(cancel); return; }
                reply.TrySetResult(DispatchLightingCommand(command));
            });
        }
        catch (InvalidOperationException) { reply.TrySetResult(LightingReply.Unavailable); }
        return reply.Task.WaitAsync(cancel);
    }

    private LightingReply CurrentLightingReply => lighting.Off
        ? blackoutError is null ? LightingReply.Off : LightingReply.BlackoutUnconfirmed
        : lighting.Armed ? LightingReply.On : LightingReply.Stopped;

    private LightingReply DispatchLightingCommand(LightingCommand command)
    {
        if (closing) return LightingReply.Unavailable;
        if (command == LightingCommand.Status) return CurrentLightingReply;
        if (command == LightingCommand.Toggle) command = lighting.Armed ? LightingCommand.Off : LightingCommand.On;
        if (command == LightingCommand.On)
        {
            RequestLights(explicitOn: true);
            return lighting.Armed ? LightingReply.On : LightingReply.Unavailable;
        }
        if (command != LightingCommand.Off) return LightingReply.Invalid;

        // Retire asynchronous admission first, then retire any exclusive direct test before writing black.
        if (lighting.Off && blackoutError is null) return LightingReply.Off;
        lighting.TurnOff();
        diagnosticRestoreError ??= diagnosticsDialog?.RetireForMasterOff();
        Pause(retireDiagnostics: false);
        previous.Clear();
        try
        {
            if (lostLightingBindings) throw new InvalidOperationException("The previous OpenRGB connection was lost.");
            backend?.BlackoutForMasterOff();
            if (diagnosticRestoreError is not null) throw new InvalidOperationException(diagnosticRestoreError);
            blackoutError = null;
        }
        catch (Exception error) { blackoutError = error.Message; }
        status.Text = blackoutError is null ? "Lights off. Preview continues." :
            $"Lights are blocked, but blackout could not be confirmed: {blackoutError}";
        UpdateTrayLighting();
        if (blackoutError is not null && !Visible)
            tray.ShowBalloonTip(3500, "Blackout could not be confirmed", blackoutError, ToolTipIcon.Warning);
        return CurrentLightingReply;
    }

    private void UpdateTrayLighting() => tray.Text = CurrentLightingReply switch
    {
        LightingReply.On => "Desktop Ambient · lights on",
        LightingReply.Off => "Desktop Ambient · lights off",
        LightingReply.BlackoutUnconfirmed => "Desktop Ambient · blackout unconfirmed",
        _ => "Desktop Ambient · lights stopped"
    };

    private static bool IsSettingsError(Exception error) => error is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private void RegisterSavedShortcut()
    {
        if (closing || !lightingControlsStarted || !shortcut.Enabled) return;
        try { hotkey.Apply(Handle, shortcut); shortcutError = null; }
        catch (System.ComponentModel.Win32Exception error) { shortcutError = error.Message; }
    }

    private string? SaveShortcut(LightingShortcut requested)
    {
        try
        {
            hotkey.Apply(Handle, requested, () => LightingShortcutSettings.Save(requested));
            shortcut = requested;
            shortcutError = null;
            return null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or ArgumentException || IsSettingsError(error))
        {
            return error.Message;
        }
    }

    internal static bool ShouldBlackoutOnSessionEnd(bool enabled, nint confirmed, nint flags)
    {
        const long logoff = 0x80000000, closeApp = 0x1;
        return enabled && confirmed != 0 && ((long)flags & (logoff | closeApp)) == 0;
    }

    protected override void WndProc(ref Message message)
    {
        const int endSession = 0x0016;
        if (message.Msg == LightingHotkey.MessageId && hotkey.Matches(message.HWnd, message.WParam, message.LParam))
        {
            _ = DispatchLightingCommand(LightingCommand.Toggle);
            return;
        }
        if (message.Msg == endSession && message.WParam != 0)
        {
            closing = true;
            CloseLightingControls();
        }
        if (message.Msg == endSession && backend is { } output &&
            ShouldBlackoutOnSessionEnd(layout.TurnOffLightsOnShutdown, message.WParam, message.LParam))
        {
            // Transfer the connection before waiting. No more screen frames or concurrent disposal.
            lighting.Stop();
            running = false;
            var restoreDiagnostics = diagnosticsDialog?.SuspendForShutdown();
            backend = null;
            const int budgetMs = 1500;
            var deadline = Environment.TickCount64 + budgetMs;
            var blackout = Task.Run(() =>
            {
                try
                {
                    try
                    {
                        try { restoreDiagnostics?.Invoke(); }
                        catch (Exception error) { Trace.TraceWarning("Could not restore diagnostics at shutdown: {0}", error.Message); }
                        output.BlackoutForShutdown(deadline);
                    }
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
            var p = group.Position;
            x.ShowLayoutValue(p?.X ?? 0); y.ShowLayoutValue(p?.Y ?? 0);
            width.ShowLayoutValue(p is null ? 48 : group.Bounds.Width);
            height.ShowLayoutValue(p is null ? 40 : group.Bounds.Height);
        }
        preview.SetSelection(Selected);
        editing = false;
    }
    private void UpdateZoneEnabled()
    {
        if (editing || Selected is not { } selected) return;
        foreach (var group in layout.Groups.Where(group => group.Device == selected.Device && group.Zone == selected.Zone))
            group.Enabled = enabled.Checked;
        layout.Save(configPath);
        previous.Remove((selected.Device, selected.Zone));
        RedrawLastPreview();
        if (!running || backend is null) return;
        try
        {
            BindLightingLayout(backend, preserveModes: true);
            RefreshLiveStatus();
        }
        catch (Exception error) { StopAfterLightingError(error); }
    }
    private void EditPosition(Func<LightGroup, Position, Position> change)
    {
        if (editing || Selected is not { Position: { } position } group) return;
        var adjusted = change(group, position);
        if (adjusted == position) return;
        Pause();
        group.Position = adjusted;
        layout.Save(configPath);
        RedrawLastPreview();
    }
    private void PlaceSelection()
    {
        if (Selected is not { } group) return;
        Pause(); group.Position ??= new(136, 80, 48f / group.Width, 40f / group.Height);
        var index = groups.SelectedIndex; groups.Items[index] = group; groups.SelectedIndex = index;
        layout.Save(configPath); ShowSelection();
        RedrawLastPreview();
        status.Text = "Drag the selected rectangle on the preview, or edit X / Y / Width / Height.";
    }
    private void Pause(string? reason = null, bool retireDiagnostics = true)
    {
        if (retireDiagnostics) diagnosticsDialog?.StopTest();
        lighting.Stop();
        running = false; stop.Enabled = false; start.Enabled = !connecting;
        identifyOnConnect = singleLedOnConnect = false;
        if (!Visible) captureSource.Suspend();
        EndCosmiqTest();
        cosmiqTest.Enabled = false;
        if (reason is not null) status.Text = reason;
        else status.Text = lighting.Off ? "Lights off. Preview continues." : "Lights stopped. Preview continues; last colour is held.";
        UpdateTrayLighting();
    }
    private async Task ShowDiagnostics()
    {
        if (closing || connecting || diagnosticsOpen || lighting.Off || backend?.MasterOutputSuspended == true) return;
        var revision = lighting.Revision;
        diagnosticsOpen = true;
        diagnosticsButton.Enabled = false;
        EndCosmiqTest();
        OpenRgbOutput? temporary = null;
        try
        {
            if (OpenRgbOutput.CompetingWriter() is { } conflict)
                throw new InvalidOperationException($"Close {conflict} before testing lights.");
            if (backend is null)
            {
                var connection = await Task.Run(() => OpenRgbOutput.Connect(root, diagnosticsOnly: true));
                if (closing || !lighting.Admits(revision)) { connection.Dispose(); return; }
                backend = temporary = connection;
            }
            var (targets, skipped, session) = backend.PrepareDiagnostics(layout);
            if (targets.Count == 0)
                throw new InvalidOperationException("No lights report addressable LEDs in Direct mode. Start your mapped lights to enter Direct mode and try again.");
            using var dialog = new LedDiagnosticsDialog(targets, skipped, session);
            diagnosticsDialog = dialog;
            try { dialog.ShowDialog(this); }
            finally { diagnosticsDialog = null; }
            if (!closing && lighting.Admits(revision) && dialog.Failure is { } failure) Pause(failure);
        }
        catch (Exception error)
        {
            if (!closing && lighting.Admits(revision)) MessageBox.Show(this, error.Message, "Light diagnostics", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (temporary is not null && ReferenceEquals(backend, temporary))
            {
                backend = null;
                temporary.Dispose();
            }
            diagnosticsOpen = false;
            if (!closing) diagnosticsButton.Enabled = true;
            nextInventoryCheck = 0;
        }
    }

    private void SelectPreviewGroup(LightGroup group)
    {
        groups.SelectedItem = group;
        var index = groups.SelectedIndex;
        if (index >= 0 && (index < groups.TopIndex || index >= groups.TopIndex + Math.Max(1, groups.ClientSize.Height / groups.ItemHeight)))
            groups.TopIndex = index;
    }

    private void SelectWindow()
    {
        try
        {
            var windows = WindowCapture.Candidates();
            if (windows.Length == 0)
            {
                MessageBox.Show(this, "Open or restore the app window you want to capture, then try again.", "Choose a window");
                return;
            }
            using var picker = new WindowPicker(windows);
            if (picker.ShowDialog(this) == DialogResult.OK && picker.Selection is { } target)
                SwitchSource(false, window: target);
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "Choose a window", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private void SelectFeed() => SwitchSource(true);
    private void SelectDisplay(DesktopMonitor monitor) => SwitchSource(false, display: monitor);

    private void SwitchSource(bool useFeed, DesktopMonitor? display = null, WindowTarget? window = null)
    {
        if (connecting || closing) return;
        var previousSource = (layout.UseCornerLampFeed, layout.WindowSource, layout.Monitor, layout.MonitorHardwareId);
        layout.UseCornerLampFeed = useFeed;
        layout.WindowSource = window?.Identity;
        if (display is not null)
        {
            layout.Monitor = display.Id;
            layout.MonitorHardwareId = display.HardwareId;
        }
        try { layout.Save(configPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            (layout.UseCornerLampFeed, layout.WindowSource, layout.Monitor, layout.MonitorHardwareId) = previousSource;
            MessageBox.Show(this, error.Message, "Could not save the source", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        ResetCapture(window, display);
    }

    private void ResetCapture(WindowTarget? window = null, DesktopMonitor? monitor = null)
    {
        Pause();
        previous.Clear();
        captureSource.Dispose();
        captureSource = new(layout, window, monitor);
        sourceWaiting = false;
        ClearPreview();
        preview.Fit();
        RefreshSourceLabel();
    }

    private void ShowProfiles()
    {
        if (connecting || closing) return;
        try
        {
            using var dialog = new ProfilesDialog(profileStore, layout);
            dialog.ShowDialog(this);
            if (dialog.SelectedLayout is { } loaded) ApplyProfile(loaded);
        }
        catch (Exception error) when (ProfileStore.IsExpectedFailure(error))
        {
            MessageBox.Show(this, error.Message, "Layout profiles", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal void ApplyProfile(AmbientLayout loaded)
    {
        profileStore.PreserveWorkingLifecycle(loaded);
        loaded.Save(configPath);
        saveSettings.Stop();
        layout = loaded;
        loadingProfile = true;
        try
        {
            fps.Value = layout.CaptureFps;
            foreach (var load in loadSliders) load();
            groups.BeginUpdate();
            try
            {
                groups.Items.Clear();
                foreach (var group in layout.Groups) groups.Items.Add(group);
                if (groups.Items.Count > 0) groups.SelectedIndex = 0;
            }
            finally { groups.EndUpdate(); }
        }
        finally { loadingProfile = false; }
        SetCaptureInterval();
        ResetCapture();
        ShowSelection();
        status.Text = "Profile loaded. Start lights when you’re ready.";
    }

    private void ShowSettings()
    {
        using var dialog = new AmbientSettingsDialog(layout, shortcut, shortcutError, SaveShortcut);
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
        catch (Exception error) when (IsSettingsError(error))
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

    private void RefreshSourceLabel()
    {
        var label = $"{captureSource.Caption}  ▾";
        if (monitorButton.Text == label) return;
        monitorButton.Text = label;
        colourTips.SetToolTip(monitorButton, captureSource.Caption);
    }

    private void ClearPreview()
    {
        lastPreviewFrame?.Dispose();
        lastPreviewFrame = null;
        preview.ShowFrame(null, captureSource.Extent, layout.Groups, Selected, [], pixelBlocks: false);
    }

    private void RedrawLastPreview()
    {
        if (lastPreviewFrame is null) { preview.Invalidate(); return; }
        // A static or disconnected window can still be mapped without writing another LED frame.
        using var blocks = layout.PixelBlockSize > 1 ? AmbientLayout.AveragePixelBlocks(lastPreviewFrame, layout.PixelBlockSize) : null;
        var image = blocks ?? lastPreviewFrame;
        var active = layout.Compile().Plans;
        var adjustments = layout.Adjustments;
        var colors = active.ToDictionary(zone => (zone.Device, zone.Zone), zone => AmbientLayout.Sample(image, zone, adjustments));
        DrawPreview(image, active, colors, blocks is not null);
    }

    private void DrawPreview(Bitmap source, IReadOnlyList<ZonePlan> active,
        IReadOnlyDictionary<(string Device, string Zone), DrawingColor[]> sampled, bool pixelBlocks)
    {
        var image = new Bitmap(source);
        try
        {
            AmbientLayout.ApplyPreviewColours(image, layout.Adjustments);
            var dots = new List<MappingDot>();
            foreach (var zone in active)
            {
                var colors = sampled[(zone.Device, zone.Zone)];
                for (var i = 0; i < zone.Points.Length; i++)
                    if (zone.Points[i] is { } p) dots.Add(new(new PointF(p.X, p.Y), colors[i]));
            }
            preview.ShowFrame(image, captureSource.Extent, layout.Groups, Selected, dots, pixelBlocks);
        }
        catch { image.Dispose(); throw; }
    }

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
        if (cosmiqTestEndsAt == 0 && !sourceWaiting) status.Text = liveStatus;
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

    internal void RequestLights(bool identify = false, bool identifyOne = false, bool explicitOn = false)
    {
        if (closing || (!explicitOn && (lighting.Off || diagnosticsOpen || connecting)) || running || lighting.Armed) return;
        if (captureSource.Kind == SourceKind.None) { status.Text = "Choose a display, window, or the Corner Lamp feed first."; return; }
        if (layout.Compile().Plans.Count == 0) { status.Text = "Place at least one complete lighting zone first."; return; }
        if (!lighting.Arm(explicitOn)) return;
        if (explicitOn) blackoutError = diagnosticRestoreError = null;
        identifyOnConnect = identify;
        singleLedOnConnect = identifyOne;
        start.Enabled = false;
        stop.Enabled = true;
        status.Text = "Waiting for a source frame before starting lights…";
        UpdateTrayLighting();
    }

    private async Task ConnectLights()
    {
        if (!lighting.Armed || closing || diagnosticsOpen || connecting || running || backend is not null) return;
        var revision = lighting.Revision;
        connecting = true; start.Enabled = false;
        diagnosticsButton.Enabled = false;
        monitorButton.Enabled = false;
        status.Text = "Connecting to local lighting controller...";
        try
        {
            if (OpenRgbOutput.CompetingWriter() is { } conflict) throw new InvalidOperationException($"Close {conflict} before starting lights.");
            var connection = await Task.Run(() => OpenRgbOutput.Connect(root));
            if (closing || !lighting.Admits(revision) || !lighting.Armed) { connection.Dispose(); return; }
            backend = connection;
            // The frame that started this connection may no longer be valid. Only RenderFrame can bind.
            status.Text = "Waiting for a source frame before starting lights…";
        }
        catch (Exception error) { if (!closing && lighting.Admits(revision)) StopAfterLightingError(error); }
        finally
        {
            connecting = false;
            if (!closing) { start.Enabled = !lighting.Armed && !running; diagnosticsButton.Enabled = monitorButton.Enabled = true; }
        }
    }

    private void StartLightsFromFrame(OpenRgbOutput output)
    {
        if (!lighting.Armed || lighting.Off) return;
        if (OpenRgbOutput.CompetingWriter() is { } conflict) throw new InvalidOperationException($"Close {conflict} before starting lights.");
        var resuming = output.MasterOutputSuspended;
        if (resuming) output.RefreshAfterMasterOff();
        var ramCount = output.ConfigureRam(layout);
        BindLightingLayout(output, preserveModes: resuming);
        output.ResumeMasterOutput();
        lostLightingBindings = false;
        if (ramCount > 0)
        {
            layout.Save(configPath);
            ShowSelection();
        }
        details.Text = ramCount > 0 ? $"RAM sticks detected: {ramCount}." :
            OpenRgbOutput.IsElevated() ? "RAM not detected. Check that PawnIO is installed." : "Settings → Enable RAM gives OpenRGB access.";
        previous.Clear();
        running = true;
        stop.Enabled = true;
        nextInventoryCheck = 0;
        RefreshLiveStatus();
        if (identifyOnConnect || singleLedOnConnect) StartCosmiqTest(singleLedOnConnect);
        identifyOnConnect = singleLedOnConnect = false;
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
        if (lighting.Off) return; // A preview error must not lose the retained blackout connection.
        lostLightingBindings |= backend?.HasBoundZones == true;
        Pause(error.Message);
        backend?.Dispose();
        backend = null;
    }
    internal void StartCosmiqTest(bool singleLed = false)
    {
        if (lighting.Off || !running || !cosmiqTest.Enabled) return;
        cosmiqSingleLed = singleLed;
        cosmiqLedIndex = 0;
        cosmiqTestEndsAt = singleLed ? long.MaxValue : Environment.TickCount64 + 180_000;
        cosmiqTest.Text = "End Cosmiq test";
        status.Text = "Cosmiq identification is live. Other lights still follow the selected source.";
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

    internal static DrawingColor[] SampleLightingZone(Bitmap source, ZonePlan zone, ColourAdjustments adjustments,
        float smoothing, DrawingColor[]? prior, bool lampBlackout)
    {
        if (lampBlackout) return Enumerable.Repeat(DrawingColor.Black, zone.Points.Length).ToArray();
        var colors = AmbientLayout.Sample(source, zone, adjustments);
        if (!zone.Blackout && prior is not null && prior.Length == colors.Length)
        {
            byte Mix(byte a, byte b) => (byte)MathF.Round(a * smoothing + b * (1 - smoothing));
            for (var i = 0; i < colors.Length; i++)
                colors[i] = DrawingColor.FromArgb(Mix(prior[i].R, colors[i].R), Mix(prior[i].G, colors[i].G), Mix(prior[i].B, colors[i].B));
        }
        return colors;
    }

    private void RenderFrame()
    {
        if (closing || diagnosticsOpen || (!Visible && !lighting.Armed) || captureSource.Kind == SourceKind.None) return;
        try
        {
            var now = Environment.TickCount64;
            using var frame = captureSource.Capture(now);
            if (frame is null)
            {
                if (captureSource.Waiting is { } description)
                {
                    sourceWaiting = true;
                    if (!connecting && !lighting.Off)
                        status.Text = $"{description} Last light colours are held.";
                }
                // No RGB writes or entry into Direct mode without a frame from the selected source.
                return;
            }
            RefreshSourceLabel();
            if (sourceWaiting)
            {
                sourceWaiting = false;
                if (running) RefreshLiveStatus();
                else if (!lighting.Armed && !lighting.Off) status.Text = "Source connected. Lights are stopped.";
            }
            if (!lighting.Off && lighting.Armed && !running && !connecting)
            {
                if (backend is { } connected) StartLightsFromFrame(connected);
                else _ = ConnectLights();
            }
            using var blocks = layout.PixelBlockSize > 1 ? AmbientLayout.AveragePixelBlocks(frame, layout.PixelBlockSize) : null;
            var source = blocks ?? frame;
            var active = running ? plans : layout.Compile().Plans;
            var sampled = new Dictionary<(string Device, string Zone), DrawingColor[]>();
            var adjustments = layout.Adjustments;
            var smoothing = MathF.Pow(layout.Smoothing / 100f, 10f / layout.CaptureFps);
            var lampBlackout = captureSource.IsLampBlackout;
            foreach (var zone in active)
            {
                var key = (zone.Device, zone.Zone);
                previous.TryGetValue(key, out var priorColours);
                var colors = SampleLightingZone(source, zone, adjustments, smoothing, priorColours, lampBlackout);
                previous[key] = colors;
                sampled[key] = colors;
            }
            if (!lighting.Off && running && backend is not null)
            {
                if (!lampBlackout && cosmiqTestEndsAt > 0)
                {
                    if (Environment.TickCount64 >= cosmiqTestEndsAt) EndCosmiqTest();
                    else
                    {
                        var zone = plans.Single(plan => plan.Zone == "ARGB_V2_3");
                        sampled[(zone.Device, zone.Zone)] = ReadCosmiqTestFrame();
                    }
                }
                if (now >= nextInventoryCheck)
                {
                    nextInventoryCheck = now + 1000;
                    if (OpenRgbOutput.CompetingWriter() is { } conflict) throw new InvalidOperationException($"Paused because {conflict} started.");
                    backend.ValidateInventory();
                }
                backend.WriteFrame(plans, sampled, ramCalibrationPreview ?? layout.RamCalibration);
            }
            if (!Visible) return;
            var prior = lastPreviewFrame;
            lastPreviewFrame = new Bitmap(frame);
            prior?.Dispose();
            DrawPreview(source, active, sampled, pixelBlocks: blocks is not null);
        }
        catch (Exception error) { StopAfterLightingError(error); }
    }
}
