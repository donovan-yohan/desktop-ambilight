using System.Runtime.InteropServices;

namespace DesktopAmbient;

public sealed record DesktopMonitor(string Id, Rectangle Bounds, bool Primary, string? HardwareId = null)
{
    public override string ToString() => $"{Id.Replace(@"\\.\", "")}  {Bounds.Width} x {Bounds.Height}" + (Primary ? "  (primary)" : "");
}
public static class ScreenCapture
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint State;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string InterfaceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice result, uint flags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(nint destination, int x, int y, int width, int height, nint source, int sx, int sy, int sw, int sh, uint operation);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint hdc, int mode);
    public static DesktopMonitor[] Monitors() => Screen.AllScreens.Select(s =>
        new DesktopMonitor(s.DeviceName, s.Bounds, s.Primary, MonitorInterface(s.DeviceName))).ToArray();

    internal static DesktopMonitor? FindDisplay(IReadOnlyList<DesktopMonitor> available, string? id, string? hardwareId)
    {
        var matches = available.Where(display => hardwareId is not null
            ? string.Equals(display.HardwareId, hardwareId, StringComparison.OrdinalIgnoreCase)
            : id is not null && string.Equals(display.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches is [var unique] ? unique : null;
    }

    private static string? MonitorInterface(string device)
    {
        const uint getDeviceInterfaceName = 1, active = 1;
        string? identity = null;
        for (uint index = 0; index < 32; index++)
        {
            var found = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(device, index, ref found, getDeviceInterfaceName)) break;
            if ((found.State & active) == 0 || string.IsNullOrWhiteSpace(found.InterfaceId)) continue;
            if (identity is not null && !string.Equals(identity, found.InterfaceId, StringComparison.OrdinalIgnoreCase)) return null;
            identity = found.InterfaceId;
        }
        return identity;
    }
    public static Bitmap Capture(DesktopMonitor monitor)
    {
        var current = FindDisplay(Monitors(), monitor.Id, monitor.HardwareId);
        if (current is null || current.Id != monitor.Id || current.Bounds != monitor.Bounds)
            throw new InvalidOperationException("Selected display changed.");
        var image = new Bitmap(AmbientLayout.CanvasWidth, AmbientLayout.CanvasHeight);
        using var graphics = Graphics.FromImage(image);
        var destination = graphics.GetHdc(); var source = GetDC(0);
        try
        {
            if (source == 0) throw new InvalidOperationException("Desktop capture is unavailable.");
            SetStretchBltMode(destination, 4);
            var b = monitor.Bounds;
            if (!StretchBlt(destination, 0, 0, image.Width, image.Height, source, b.X, b.Y, b.Width, b.Height, 0x40CC0020))
                throw new InvalidOperationException("Desktop capture failed.");
        }
        catch { image.Dispose(); throw; }
        finally { if (source != 0) ReleaseDC(0, source); graphics.ReleaseHdc(destination); }
        return image;
    }
}
