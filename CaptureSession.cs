using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace DesktopAmbient;

internal enum SourceKind { None, Display, Window, AppFeed }

internal sealed class CaptureBackoff
{
    private long due = long.MinValue;
    private int failures;

    internal bool Ready(long now) => now >= due;

    internal void Failed(long now)
    {
        due = now + Math.Min(15_000L, 500L << failures);
        failures = Math.Min(failures + 1, 5);
    }

    internal void Reset()
    {
        failures = 0;
        due = long.MinValue;
    }
}

// Owns one selected source. Loss retires its session, never selects another source kind.
internal sealed class CaptureSession : IDisposable
{
    private readonly AmbientLayout settings;
    private readonly CaptureBackoff retry = new();
    private WindowTarget? explicitlySelected;
    private WindowCapture? window;
    private DesktopMonitor? display;
    private CornerLampFeed? feed;
    private long openedAt, lastWindowFrame;
    private bool firstFrameSeen;
    internal Size Extent { get; private set; }
    internal string? Waiting { get; private set; }
    internal SourceKind Kind { get; }
    internal bool IsLampBlackout => feed?.IsBlackout == true;

    internal CaptureSession(AmbientLayout settings, WindowTarget? selection = null, DesktopMonitor? monitor = null)
    {
        this.settings = settings;
        explicitlySelected = selection;
        Kind = KindOf(settings);
        display = monitor;
        Extent = monitor?.Bounds.Size ?? Size.Empty;
    }

    internal static SourceKind KindOf(AmbientLayout settings) => settings.WindowSource is not null ? SourceKind.Window :
        settings.UseCornerLampFeed ? SourceKind.AppFeed : settings.Monitor is not null || settings.MonitorHardwareId is not null
            ? SourceKind.Display : SourceKind.None;

    internal string Caption => Kind switch
    {
        SourceKind.Window => settings.WindowSource!.Title,
        SourceKind.AppFeed => "Corner Lamp only",
        SourceKind.Display => display?.ToString() ?? (settings.Monitor?.Replace(@"\\.\", "") ?? "Remembered display"),
        _ => "Choose a source"
    };

    internal Bitmap? Capture(long now)
    {
        try
        {
            var frame = Kind switch
            {
                SourceKind.Window => CaptureWindow(now),
                SourceKind.AppFeed => CaptureAppFeed(now),
                SourceKind.Display => CaptureDisplay(now),
                _ => null
            };
            if (frame is not null)
            {
                retry.Reset();
                Waiting = null;
            }
            return frame;
        }
        catch (Exception error) when (error is Win32Exception or COMException or InvalidOperationException or
            SocketException or NotSupportedException or UnauthorizedAccessException)
        {
            ReleaseInput();
            retry.Failed(now);
            Waiting = $"{Caption}: {error.Message} Retrying.";
            return null;
        }
    }

    private Bitmap? CaptureWindow(long now)
    {
        if (window?.IsLost == true)
        {
            ReleaseInput();
            Waiting = $"Waiting for “{Caption}” to return.";
        }
        if (window is null)
        {
            if (!retry.Ready(now)) return null;
            var match = explicitlySelected ?? WindowCapture.Match(settings.WindowSource!, WindowCapture.Candidates());
            explicitlySelected = null;
            if (match is null)
            {
                retry.Failed(now);
                Waiting = $"Waiting for a unique match for “{Caption}”.";
                return null;
            }
            window = WindowCapture.Open(match);
            openedAt = now;
            Waiting = $"Waiting for the first frame from “{Caption}”.";
        }
        var bitmap = window.TryCapture(out var size);
        if (bitmap is not null)
        {
            firstFrameSeen = true;
            lastWindowFrame = now;
            Extent = size;
            return bitmap;
        }
        if (window.IsLost || (!firstFrameSeen && now - openedAt >= 4000))
        {
            ReleaseInput();
            retry.Failed(now);
            Waiting = $"No capture from “{Caption}”. Retrying the same window.";
        }
        else if (firstFrameSeen && now - lastWindowFrame >= 2000)
        {
            // An unchanged app may simply not present another frame; keep its session open.
            Waiting = $"No new frame from “{Caption}”.";
        }
        return null;
    }

    private Bitmap? CaptureDisplay(long now)
    {
        if (display is null)
        {
            if (!retry.Ready(now)) return null;
            display = ScreenCapture.FindDisplay(ScreenCapture.Monitors(), settings.Monitor, settings.MonitorHardwareId);
            if (display is null)
            {
                retry.Failed(now);
                Waiting = "Waiting for the saved display.";
                return null;
            }
        }
        var bitmap = ScreenCapture.Capture(display);
        Extent = display.Bounds.Size;
        return bitmap;
    }

    private Bitmap? CaptureAppFeed(long now)
    {
        if (feed is null)
        {
            if (!retry.Ready(now)) return null;
            feed = new CornerLampFeed();
        }
        var bitmap = feed.Capture(out var extent);
        if (bitmap is not null) Extent = extent;
        else Waiting = "Waiting for the Corner Lamp lighting feed.";
        return bitmap;
    }

    internal void Suspend()
    {
        ReleaseInput();
        retry.Reset();
    }

    private void ReleaseInput()
    {
        window?.Dispose();
        window = null;
        firstFrameSeen = false;
        feed?.Dispose();
        feed = null;
        display = null;
    }

    public void Dispose() => ReleaseInput();
}
