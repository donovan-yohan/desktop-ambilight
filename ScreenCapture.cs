using System.Runtime.InteropServices;

namespace DesktopAmbient;

public sealed record DesktopMonitor(string Id, Rectangle Bounds, bool Primary)
{
    public override string ToString() => $"{Id.Replace(@"\\.\", "")}  {Bounds.Width} x {Bounds.Height}" + (Primary ? "  (primary)" : "");
}
public static class ScreenCapture
{
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(nint destination, int x, int y, int width, int height, nint source, int sx, int sy, int sw, int sh, uint operation);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint hdc, int mode);
    public static DesktopMonitor[] Monitors() => Screen.AllScreens.Select(s => new DesktopMonitor(s.DeviceName, s.Bounds, s.Primary)).ToArray();
    public static Bitmap Capture(DesktopMonitor monitor)
    {
        if (!Monitors().Any(m => m.Id == monitor.Id && m.Bounds == monitor.Bounds)) throw new InvalidOperationException("Selected display changed. Choose it again.");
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
