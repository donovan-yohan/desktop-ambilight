using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DrawingColor = System.Drawing.Color;

namespace DesktopAmbient;

internal static class AmbientTheme
{
    public static readonly DrawingColor Background = DrawingColor.FromArgb(17, 20, 26);
    public static readonly DrawingColor Panel = DrawingColor.FromArgb(25, 30, 39);
    public static readonly DrawingColor Input = DrawingColor.FromArgb(32, 39, 51);
    public static readonly DrawingColor Text = DrawingColor.FromArgb(230, 237, 248);
    public static readonly DrawingColor Muted = DrawingColor.FromArgb(165, 179, 200);
    internal static readonly DrawingColor Border = DrawingColor.FromArgb(58, 71, 91);
    internal static readonly DrawingColor Accent = DrawingColor.FromArgb(151, 218, 236);

    internal static ContextMenuStrip Menu() => new()
    {
        BackColor = Panel,
        ForeColor = Text,
        Renderer = new ToolStripProfessionalRenderer(new MenuColours()) { RoundedEdges = false },
        ShowImageMargin = false
    };

    private sealed class MenuColours : ProfessionalColorTable
    {
        public override DrawingColor ToolStripDropDownBackground => Panel;
        public override DrawingColor MenuBorder => Border;
        public override DrawingColor MenuItemBorder => Border;
        public override DrawingColor MenuItemSelected => Input;
    }

    public static void Button(Button button, bool primary = false)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.UseVisualStyleBackColor = false;
        button.BackColor = primary ? Accent : Input;
        button.ForeColor = primary ? Background : Text;
        button.FlatAppearance.BorderColor = primary ? Accent : Border;
        button.FlatAppearance.MouseOverBackColor = primary ? DrawingColor.FromArgb(186, 232, 244) : Border;
        button.Padding = new Padding(8, 2, 8, 2);
        button.Cursor = Cursors.Hand;
    }

    public static void Field(Control control)
    {
        control.BackColor = Input;
        control.ForeColor = Text;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint handle, int attribute, ref int value, int size);

    public static void DarkTitleBar(nint handle)
    {
        var enabled = 1;
        _ = DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
    }
}

internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "DesktopAmbient";
    private const string RamTask = @"\Desktop Ambient RAM";
    internal static string Command => $"\"{Environment.ProcessPath}\" --startup";

    internal static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryStartWithRam()
    {
        if (OpenRgbOutput.IsElevated()) return false;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("/Run");
        start.ArgumentList.Add("/TN");
        start.ArgumentList.Add(RamTask);
        try
        {
            using var process = Process.Start(start);
            return process is not null && process.WaitForExit(5000) && process.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }
    }

    internal static void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            key.SetValue(Name, Command, RegistryValueKind.String);
        }
        else if (IsEnabled())
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}

internal sealed class AmbientSettingsDialog : Form
{
    private readonly CheckBox windows = new() { Text = "Start with Windows", AutoSize = true };
    private readonly CheckBox lights = new() { Text = "Start lights when the app opens", AutoSize = true };
    private readonly CheckBox tray = new() { Text = "Open in the tray at sign-in", AutoSize = true };
    private readonly CheckBox shutdown = new() { Text = "Turn off lights when Windows shuts down", AutoSize = true };
    private readonly NumericUpDown ramRed = RamGain("Colour", "red"), ramGreen = RamGain("Colour", "green"), ramBlue = RamGain("Colour", "blue");
    private readonly NumericUpDown whiteRed = RamGain("White and gray", "red", 300), whiteGreen = RamGain("White and gray", "green", 300),
        whiteBlue = RamGain("White and gray", "blue", 300);
    internal event Action<RamCalibration>? RamCalibrationChanged;
    internal bool WithWindows => windows.Checked;
    internal bool WithLights => lights.Checked;
    internal bool InTray => tray.Checked;
    internal bool TurnOffLightsOnShutdown => shutdown.Checked;
    internal RamCalibration RamCalibration => new(
        new((int)ramRed.Value, (int)ramGreen.Value, (int)ramBlue.Value),
        new((int)whiteRed.Value, (int)whiteGreen.Value, (int)whiteBlue.Value));

    internal AmbientSettingsDialog(AmbientLayout layout, LightingShortcut shortcut, string? shortcutError,
        Func<LightingShortcut, string?> saveShortcut)
    {
        Text = "Settings";
        ClientSize = new Size(438, 565);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = AmbientTheme.Background;
        ForeColor = AmbientTheme.Text;
        Font = new Font("Segoe UI", 10);
        HandleCreated += (_, _) => AmbientTheme.DarkTitleBar(Handle);

        windows.Checked = StartupRegistration.IsEnabled();
        lights.Checked = layout.StartLightsOnOpen;
        tray.Checked = layout.StartInTrayAtLogin;
        shutdown.Checked = layout.TurnOffLightsOnShutdown;
        tray.Enabled = windows.Checked;
        windows.CheckedChanged += (_, _) => tray.Enabled = windows.Checked;
        var fields = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(20, 18, 20, 0)
        };
        fields.Controls.AddRange([windows, lights, tray, shutdown, new Label {
            Text = "Use Enable RAM if RAM lighting is unavailable after sign-in.",
            ForeColor = AmbientTheme.Muted, AutoSize = true, MaximumSize = new Size(382, 0),
            Margin = new Padding(3, 13, 0, 0)
        }]);
        fields.Controls.Add(new Label { Text = "RAM colour balance", AutoSize = true, Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(3, 18, 0, 4) });
        AddGains("Colour", ramRed, ramGreen, ramBlue, layout.RamCalibration.Colour);
        AddGains("White and gray", whiteRed, whiteGreen, whiteBlue, layout.RamCalibration.White);
        fields.Controls.Add(new Label { Text = "100% leaves a channel unscaled. Changes preview live on both sticks.",
            ForeColor = AmbientTheme.Muted, AutoSize = true, MaximumSize = new Size(382, 0) });
        var hotkey = new CheckBox { Text = "Use a global shortcut to toggle lights", AutoSize = true,
            Checked = shortcut.Enabled, Margin = new Padding(3, 15, 0, 4) };
        var chord = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Enabled = hotkey.Checked };
        var modifiers = new[] { ("Ctrl", HotkeyModifiers.Control), ("Alt", HotkeyModifiers.Alt),
            ("Shift", HotkeyModifiers.Shift), ("Win", HotkeyModifiers.Windows) };
        var switches = modifiers.Select(modifier => new CheckBox { Text = modifier.Item1,
            AutoSize = true, Checked = shortcut.Modifiers.HasFlag(modifier.Item2) }).ToArray();
        chord.Controls.AddRange(switches);
        var keys = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 65, AccessibleName = "Shortcut key" };
        AmbientTheme.Field(keys);
        var keyCodes = Enumerable.Range('A', 26).Concat(Enumerable.Range('0', 10)).Concat(Enumerable.Range(0x70, 11)).ToArray();
        keys.Items.AddRange(keyCodes.Select(key => (object)(key >= 0x70 ? $"F{key - 0x6F}" : ((char)key).ToString())).ToArray());
        keys.SelectedIndex = Array.IndexOf(keyCodes, (int)shortcut.Key);
        chord.Controls.Add(keys);
        var shortcutHelp = new Label { Text = shortcutError ?? "Choose a key with Ctrl, Alt, or Win.",
            ForeColor = shortcutError is null ? AmbientTheme.Muted : DrawingColor.Salmon,
            AutoSize = true, MaximumSize = new Size(382, 0), AccessibleName = "Shortcut status" };
        hotkey.CheckedChanged += (_, _) => chord.Enabled = hotkey.Checked;
        fields.Controls.AddRange([hotkey, chord, shortcutHelp]);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 60, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(12, 6, 12, 6) };
        var save = new Button { Text = "Save", AutoSize = true };
        save.Click += (_, _) =>
        {
            var mask = modifiers.Where((_, index) => switches[index].Checked)
                .Aggregate((HotkeyModifiers)0, (flags, modifier) => flags | modifier.Item2);
            var requested = new LightingShortcut(hotkey.Checked, mask, (uint)keyCodes[keys.SelectedIndex]);
            if (!requested.Enabled && !requested.IsValid) requested = LightingShortcut.Default;
            var error = requested == shortcut && shortcutError is null ? null : saveShortcut(requested);
            if (error is null) DialogResult = DialogResult.OK;
            else { shortcutHelp.Text = error; shortcutHelp.ForeColor = DrawingColor.Salmon; }
        };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        AmbientTheme.Button(save, primary: true);
        AmbientTheme.Button(cancel);
        buttons.Controls.AddRange([save, cancel]);
        Controls.Add(fields);
        Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = cancel;

        void AddGains(string label, NumericUpDown red, NumericUpDown green, NumericUpDown blue, RamColourBalance initial)
        {
            fields.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = AmbientTheme.Muted });
            var gains = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            AddGain("Red %", red, initial.Red);
            AddGain("Green %", green, initial.Green);
            AddGain("Blue %", blue, initial.Blue);
            fields.Controls.Add(gains);

            void AddGain(string channel, NumericUpDown input, int value)
            {
                input.Value = value;
                input.ValueChanged += (_, _) => RamCalibrationChanged?.Invoke(RamCalibration);
                gains.Controls.Add(new Label { Text = channel, AutoSize = true, Margin = new Padding(3, 7, 2, 0) });
                gains.Controls.Add(input);
            }
        }
    }

    private static NumericUpDown RamGain(string range, string channel, int maximum = 200)
    {
        var input = new NumericUpDown { Minimum = 0, Maximum = maximum, Width = 60, AccessibleName = $"RAM {range} {channel} percent" };
        AmbientTheme.Field(input);
        return input;
    }
}
