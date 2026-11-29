using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopAmbient;

internal static class WindowCaptureVerification
{
    internal static void VerifyMatching()
    {
        var identity = new WindowSourceIdentity(@"C:\Tools\Lamp\Lamp.exe", "LampCanvas", "Evening Study");
        var original = new WindowTarget(101, 1001, identity);
        var relaunched = new WindowTarget(202, 2002, identity with { Executable = @"c:\tools\lamp\LAMP.EXE" });
        var otherCopy = new WindowTarget(303, 3003, identity with { Executable = @"D:\Other\Lamp.exe" });
        var otherClass = new WindowTarget(404, 4004, identity with { WindowClass = "lampcanvas" });
        var otherTitle = new WindowTarget(505, 1001, identity with { Title = "evening study" });
        var siblingDocument = new WindowTarget(606, 1001, identity with { Title = "Evening Study (copy)" });
        var missingPath = new WindowTarget(707, 1001, identity with { Executable = "" });

        Require(WindowCapture.Match(identity, [otherCopy, otherClass, otherTitle, siblingDocument, missingPath, relaunched]) == relaunched,
            "A unique exact match must survive a relaunch and executable path casing changes only.");
        Require(WindowCapture.Match(identity, [otherCopy, otherClass, otherTitle, siblingDocument, missingPath]) is null,
            "A same-name executable, sibling document, changed class/title or unidentified process must not match.");
        var basename = identity with { Executable = "Lamp.exe" };
        Require(WindowCapture.Match(basename, [original]) is null &&
            WindowCapture.Match(basename, [original with { Identity = basename }]) is null,
            "An executable basename must never be an eligible identity.");
        var networked = original with { Identity = identity with { Executable = @"\\server\share\Lamp.exe" } };
        Require(WindowCapture.Match(networked.Identity, [networked]) == networked,
            "A full UNC executable path must still match exactly.");
        Require(WindowCapture.Match(identity, [original, relaunched]) is null && WindowCapture.Match(identity, [relaunched, original]) is null,
            "An ambiguous identity must not resolve in either enumeration order.");
        Require(WindowCapture.Match(identity, []) is null, "A late-starting target must have no match until it appears.");
        Require(WindowCapture.Match(missingPath.Identity, [missingPath]) is null,
            "A window without an executable identity must not match even another empty identity.");
        Require(WindowCapture.Match(identity, [original with { ProcessId = Environment.ProcessId }]) is null &&
            WindowCapture.Match(identity, [original with { Handle = 0 }]) is null &&
            WindowCapture.Match(identity, [original with { ProcessId = 0 }]) is null,
            "Invalid handle/PID records and Desktop Ambient's own windows must not match.");
    }

    // Start a disposable process so the check exercises the exact production policies,
    // including rejection of this process's windows; there is no test bypass in Open.
    internal static void CheckSignedIn()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Native window capture can only be checked on Windows.");
        using var self = Process.GetCurrentProcess();
        Require(self.SessionId != 0 && Environment.UserInteractive,
            "Window capture verification needs an unlocked, signed-in Windows desktop; Session 0 cannot verify it.");
        Require(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041),
            "Window capture verification needs Windows 10 version 2004 or later.");
        Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA,
            "Window capture verification must run on the Windows Forms STA thread.");

        var nonce = Guid.NewGuid().ToString("N");
        var title = $"Desktop Ambient WGC test {nonce}";
        var signalName = $@"Local\DesktopAmbientWgcTest-{nonce}";
        using var advance = new EventWaitHandle(false, EventResetMode.AutoReset, signalName);
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        Require(File.Exists(powershell), "The synthetic-window check needs the in-box Windows PowerShell executable.");
        var launch = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-STA", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(FixtureScript)) }) launch.ArgumentList.Add(argument);
        launch.Environment["DESKTOP_AMBIENT_WGC_TEST_TITLE"] = title;
        launch.Environment["DESKTOP_AMBIENT_WGC_TEST_EVENT"] = signalName;
        using var child = Process.Start(launch) ?? throw new InvalidOperationException("Could not start the synthetic target.");
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            WindowTarget? target = null;
            Until(() => (target = WindowCapture.Candidates().SingleOrDefault(candidate =>
                    candidate.ProcessId == child.Id && candidate.Identity.Title == title)) is not null,
                "The synthetic target did not appear as an eligible window. Keep Windows signed in and unlocked.", child);
            var fixture = target!;
            Require(WindowCapture.Match(fixture.Identity, WindowCapture.Candidates()) == fixture,
                "The synthetic target must resolve uniquely through production discovery and matching.");
            var bounds = BoundsOf(fixture.Handle);
            Until(() => VisibleAtSamplePoints(fixture.Handle, bounds), "The synthetic target must be visible before showing the overlay.", child);

            using var capture = WindowCapture.Open(fixture);
            var baseline = AwaitPattern(capture, bounds.Size, Color.Orange, child);
            using var overlay = new BrightOverlay
            {
                Bounds = Rectangle.FromLTRB(bounds.Left + bounds.Width / 8, bounds.Top + bounds.Height / 8,
                    bounds.Right - bounds.Width / 8, bounds.Bottom - bounds.Height / 8),
            };
            overlay.Show();
            Require(SetWindowPos(overlay.Handle, -1 /* HWND_TOPMOST */, 0, 0, 0, 0, 0x0013 /* NOMOVE|NOSIZE|NOACTIVATE */),
                "Could not place the synthetic overlay above the target without activating it.");
            overlay.Refresh();
            Application.DoEvents();
            Marshal.ThrowExceptionForHR(DwmFlush());
            Until(() => VisibleAtSamplePoints(overlay.Handle, bounds),
                "The synthetic magenta window must actually cover all four source sample points.", child);
            Require(!WindowCapture.Candidates().Any(candidate => candidate.Handle == overlay.Handle),
                "Desktop Ambient's own overlay window must not be an eligible source.");
            advance.Set();  // New cyan centre proves this frame was painted while the overlay was present.
            var covered = AwaitPattern(capture, bounds.Size, Color.Cyan, child);
            Require(VisibleAtSamplePoints(overlay.Handle, bounds) && baseline.SequenceEqual(covered),
                "A separate bright overlay changed the target-only light samples.");
            overlay.Hide();

            advance.Set();
            var resized = bounds;
            Until(() => (resized = BoundsOf(fixture.Handle)).Size != bounds.Size,
                "The synthetic window did not resize.", child);
            _ = AwaitPattern(capture, resized.Size, Color.Gold, child);

            advance.Set();
            Until(() => IsIconic(fixture.Handle), "The synthetic window did not minimize.", child);
            using var minimized = capture.TryCapture(out var minimizedSize);
            Require(minimized is null && minimizedSize.IsEmpty && capture.IsLost &&
                WindowCapture.Match(fixture.Identity, WindowCapture.Candidates()) is null,
                "Minimizing must retire the live capture and make the source ineligible, without RGB fallback.");

            advance.Set();
            WindowTarget? restored = null;
            Until(() => (restored = WindowCapture.Match(fixture.Identity, WindowCapture.Candidates())) is not null,
                "The synthetic window did not become eligible after restore.", child);
            Require(restored!.ProcessId == child.Id, "The restored fixture must be the synthetic process.");
            using var reopened = WindowCapture.Open(restored);
            _ = AwaitPattern(reopened, BoundsOf(restored.Handle).Size, Color.Gold, child);
            advance.Set();
            Until(() => !IsWindow(restored.Handle), "The synthetic window did not close.", child);
            using var closed = reopened.TryCapture(out var closedSize);
            Require(!child.HasExited && closed is null && closedSize.IsEmpty && reopened.IsLost &&
                WindowCapture.Match(fixture.Identity, WindowCapture.Candidates()) is null,
                "Closing the window must retire capture even while its process is still running, without RGB fallback.");
            advance.Set();
            Require(child.WaitForExit(5000) && child.ExitCode == 0, "The synthetic window process did not exit cleanly.");
        }
        catch (InvalidOperationException error) when (child.HasExited && errors.IsCompletedSuccessfully && errors.Result.Length != 0)
        {
            throw new InvalidOperationException($"{error.Message} Fixture error: {errors.Result.Trim()}", error);
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) when (child.HasExited) { }
                _ = child.WaitForExit(5000);
            }
        }
    }

    private static readonly SamplePoint[] SamplePoints = [new(80, 50), new(240, 50), new(80, 150), new(240, 150), new(160, 100)];
    private static readonly Color[] Quadrants = [Color.Red, Color.Lime, Color.Blue, Color.White];

    private static int[] AwaitPattern(WindowCapture capture, Size extent, Color centre, Process child)
    {
        var plan = new ZonePlan("fixture", "synthetic window", SamplePoints.Select(point => (SamplePoint?)point).ToArray(), [1, 1, 1, 1, 1]);
        int[]? samples = null;
        var observed = "no frame";
        Until(() =>
        {
            Require(!capture.IsLost, "The capture stopped while the synthetic source was still visible.");
            using var frame = capture.TryCapture(out var sourceSize);
            if (frame is null) return false;
            Require(frame.Size == new Size(AmbientLayout.CanvasWidth, AmbientLayout.CanvasHeight),
                "The capture must return a 320×200 sampling bitmap.");
            var colours = AmbientLayout.Sample(frame, plan);
            observed = $"{sourceSize.Width}×{sourceSize.Height}; {string.Join(", ", colours.Select(c => c.ToArgb().ToString("X8")))}";
            if (sourceSize != extent || !colours.Zip(Quadrants.Append(centre)).All(pair => Near(pair.First, pair.Second))) return false;
            samples = colours.Take(4).Select(colour => colour.ToArgb()).ToArray();
            return true;
        }, () => $"Expected a fresh synthetic {extent.Width}×{extent.Height} frame with {centre.Name} centre; observed {observed}.", child);
        return samples!;
    }

    private static bool Near(Color actual, Color expected) => Math.Abs(actual.R - expected.R) <= 8 &&
        Math.Abs(actual.G - expected.G) <= 8 && Math.Abs(actual.B - expected.B) <= 8;

    private static void Until(Func<bool> test, string error, Process child) => Until(test, () => error, child);

    private static void Until(Func<bool> test, Func<string> error, Process child)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Application.DoEvents();
            if (test()) return;
            if (child.HasExited) throw new InvalidOperationException($"The synthetic window process exited with code {child.ExitCode}. {error()}");
            Thread.Sleep(15);
        } while (clock.Elapsed < TimeSpan.FromSeconds(6));
        throw new InvalidOperationException(error());
    }

    private static bool VisibleAtSamplePoints(nint window, Rectangle bounds) => SamplePoints.Take(4).All(p =>
        WindowFromPoint(new Point(bounds.Left + (int)(p.X * bounds.Width / AmbientLayout.CanvasWidth),
            bounds.Top + (int)(p.Y * bounds.Height / AmbientLayout.CanvasHeight))) == window);

    private static Rectangle BoundsOf(nint window)
    {
        Require(DwmGetWindowAttribute(window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var rect, Marshal.SizeOf<NativeRect>()) == 0,
            "Could not read the synthetic window's physical frame bounds.");
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private sealed class BrightOverlay : Form
    {
        internal BrightOverlay()
        {
            Text = "Synthetic magenta overlay";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Magenta;
        }

        protected override bool ShowWithoutActivation => true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out NativeRect bounds, int size);
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private const string FixtureScript = """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing
        [System.Windows.Forms.Application]::SetUnhandledExceptionMode('ThrowException')
        $signal = [System.Threading.EventWaitHandle]::OpenExisting($env:DESKTOP_AMBIENT_WGC_TEST_EVENT)
        $script:stage = 0
        $script:pulse = 0
        $fixture = [System.Windows.Forms.Form]::new()
        $fixture.Text = $env:DESKTOP_AMBIENT_WGC_TEST_TITLE
        $fixture.FormBorderStyle = 'None'
        $fixture.AutoScaleMode = 'None'
        $fixture.StartPosition = 'Manual'
        $area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
        $fixture.Location = [System.Drawing.Point]::new(($area.Left + 24), ($area.Top + 24))
        $fixture.Size = [System.Drawing.Size]::new(480, 300)
        $fixture.TopMost = $true
        $fixture.Add_Paint({ param($sender, $eventArgs)
            $w = $sender.ClientSize.Width
            $h = $sender.ClientSize.Height
            $x = $w -shr 1
            $y = $h -shr 1
            $g = $eventArgs.Graphics
            $g.FillRectangle([System.Drawing.Brushes]::Red, 0, 0, $x, $y)
            $g.FillRectangle([System.Drawing.Brushes]::Lime, $x, 0, ($w - $x), $y)
            $g.FillRectangle([System.Drawing.Brushes]::Blue, 0, $y, $x, ($h - $y))
            $g.FillRectangle([System.Drawing.Brushes]::White, $x, $y, ($w - $x), ($h - $y))
            $marker = if ($script:stage -ge 2) { [System.Drawing.Brushes]::Gold }
                elseif ($script:stage -eq 1) { [System.Drawing.Brushes]::Cyan }
                else { [System.Drawing.Brushes]::Orange }
            $g.FillRectangle($marker, ($x - 24), ($y - 24), 48, 48)
            if ($script:pulse -eq 0) { $g.FillRectangle([System.Drawing.Brushes]::Gray, 4, 4, 8, 8) }
        })
        $timer = [System.Windows.Forms.Timer]::new()
        $timer.Interval = 80
        $timer.Add_Tick({
            if (!$signal.WaitOne(0)) {
                if ($script:stage -ne 3) {
                    $script:pulse = 1 - $script:pulse
                    $fixture.Invalidate([System.Drawing.Rectangle]::new(4, 4, 8, 8))
                }
                return
            }
            ++$script:stage
            switch ($script:stage) {
                1 { $fixture.Refresh() }
                2 { $fixture.Size = [System.Drawing.Size]::new(560, 350); $fixture.Refresh() }
                3 { $fixture.WindowState = 'Minimized' }
                4 { $fixture.WindowState = 'Normal'; $fixture.Refresh() }
                5 { $fixture.Close() }
            }
        })
        try {
            $timer.Start()
            [System.Windows.Forms.Application]::Run($fixture)
            if ($script:stage -eq 5) { [void]$signal.WaitOne(8000) }
        }
        finally { $timer.Dispose(); $fixture.Dispose(); $signal.Dispose() }
        """;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
