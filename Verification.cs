using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DrawingColor = System.Drawing.Color;
using SdkColor = OpenRGB.NET.Color;

namespace DesktopAmbient;

internal static class Verification
{
    public static int Run(string[] args, string root)
    {
        try { return ProfileStore.WithVerificationWriter(root, args[0], () => RunCore(args, root)); }
        catch (Exception error) when (ProfileStore.IsExpectedFailure(error))
        {
            Console.Error.WriteLine($"Verification: {error.Message}");
            return 1;
        }
    }

    private static int RunCore(string[] args, string root)
    {
        var report = new Dictionary<string, object>();
        var path = Path.Combine(root, "verification", args[0].TrimStart('-') + ".json");
        try
        {
            if (args[0] == "--verify")
            {
                VerifyLedDiagnostics();
                report["ledDiagnostics"] = true;
                VerifyCornerLampFeed();
                report["cornerLampFeed"] = true;
                VerifyCornerLampBlackout();
                report["cornerLampBlackout"] = true;
                VerifyCaptureSelection();
                report["captureSelectionAndReconnect"] = true;
                WindowCaptureVerification.VerifyMatching();
                report["windowIdentityMatching"] = true;
                MappingPreviewVerification.Run(root);
                report["portraitMappingEditor"] = true;
                ProfileVerification.Run(root);
                report["layoutProfiles"] = true;
                VerifyProfileLifecycle(root);
                report["profileLoadPreservesLifecycle"] = true;
                using (var field = new NumberField("Placement", -320, 640, 1))
                {
                    field.ShowLayoutValue(1e30f);
                    Require(field.Value == 640, "A large finite persisted position must clamp before decimal conversion.");
                    field.ShowLayoutValue(-1e30f);
                    Require(field.Value == -320, "A large negative position must clamp at the lower bound.");
                    field.ShowLayoutValue(16.5f);
                    Require(field.Value == 16.5m, "Normal fractional placements must not change.");
                }
                report["largePlacementDisplay"] = true;
                VerifyShutdownSettings(root);
                report["shutdownSettings"] = true;
                using var image = new Bitmap(320, 200);
                using (var graphics = Graphics.FromImage(image))
                { graphics.Clear(DrawingColor.Red); graphics.FillRectangle(Brushes.Lime, 160, 0, 160, 100); graphics.FillRectangle(Brushes.Blue, 0, 100, 160, 100); graphics.FillRectangle(Brushes.White, 160, 100, 160, 100); }
                var fixture = new AmbientLayout { Groups = [new LightGroup { Id = "fixture", Name = "fixture", Zone = "test", Width = 2, Height = 2, Position = new(0, 0, 160, 100), Points = [new(0, 0), new(1, 0), new(0, 1), new(1, 1)], WireMap = [3, 2, 1, 0] }] };
                fixture.Validate();
                var colors = AmbientLayout.Sample(image, fixture.Compile().Plans.Single()).Select(c => c.ToArgb()).ToArray();
                var expected = new[] { DrawingColor.White, DrawingColor.Blue, DrawingColor.Lime, DrawingColor.Red }.Select(c => c.ToArgb()).ToArray();
                Require(colors.SequenceEqual(expected), "Wire order or screen geometry is incorrect.");
                report["wireOrder"] = colors.Select(c => c.ToString("X8")).ToArray();
                var mapped = fixture.Groups.Single();
                mapped.Position = mapped.Position! with { QuarterTurns = 1 };
                var rotated = AmbientLayout.Sample(image, fixture.Compile().Plans.Single()).Select(color => color.ToArgb());
                var expectedRotated = new[] { DrawingColor.Blue, DrawingColor.Red, DrawingColor.White, DrawingColor.Lime }.Select(color => color.ToArgb());
                Require(rotated.SequenceEqual(expectedRotated), "A 90-degree turn must rotate samples without shifting wire order.");
                report["quarterTurn"] = true;
                mapped.Position = mapped.Position with { QuarterTurns = 0 };
                fixture.Groups.Insert(0, new LightGroup { Id = "missing", Name = "missing", Zone = "test", Width = 1, Height = 1, Points = [new(0, 0)], WireMap = [0] });
                var partialColors = AmbientLayout.Sample(image, fixture.Compile().Plans.Single()).Select(color => color.ToArgb());
                Require(partialColors.SequenceEqual(expected.Prepend(DrawingColor.Black.ToArgb())), "An unplaced light must remain dark without shifting downstream LEDs.");
                report["partialChainKeepsWireOrder"] = true;
                foreach (var group in fixture.Groups) group.Enabled = false;
                var disabledZone = fixture.Compile().Plans.Single();
                Require(disabledZone.Blackout && AmbientLayout.Sample(image, disabledZone)
                    .Select(color => color.ToArgb()).SequenceEqual(Enumerable.Repeat(DrawingColor.Black.ToArgb(), 5)),
                    "A disabled zone must send black to every LED on its header, including unplaced LEDs.");
                foreach (var group in fixture.Groups) group.Enabled = true;
                Require(AmbientLayout.Sample(image, fixture.Compile().Plans.Single()).Select(color => color.ToArgb())
                    .SequenceEqual(expected.Prepend(DrawingColor.Black.ToArgb())),
                    "Re-enabling a zone must restore its existing screen mapping.");
                report["disabledZoneBlackout"] = true;
                using var swatches = new Bitmap(4, 1);
                swatches.SetPixel(0, 0, DrawingColor.FromArgb(64, 64, 64));
                swatches.SetPixel(1, 0, DrawingColor.FromArgb(192, 192, 192));
                swatches.SetPixel(2, 0, DrawingColor.FromArgb(150, 100, 50));
                swatches.SetPixel(3, 0, DrawingColor.Red);
                var swatchPlan = new ZonePlan("fixture", "test", [new(40, 100), new(120, 100), new(200, 100), new(280, 100)],
                    [1, 1, 1, 1]);
                var contrast = AmbientLayout.Sample(swatches, swatchPlan, new ColourAdjustments(1, 1, 1, Contrast: 2));
                Require(contrast[0].ToArgb() == DrawingColor.Black.ToArgb() &&
                    contrast[1].ToArgb() == DrawingColor.White.ToArgb(), "Contrast must separate dark and light samples.");
                var vibrant = AmbientLayout.Sample(swatches, swatchPlan, new ColourAdjustments(1, 1, 1, Vibrance: 1));
                Require(vibrant[2].ToArgb() == DrawingColor.FromArgb(176, 96, 15).ToArgb() &&
                    vibrant[3].ToArgb() == DrawingColor.Red.ToArgb(), "Vibrance must boost muted colours more than saturated colours.");
                var brighter = AmbientLayout.Sample(swatches, swatchPlan, new ColourAdjustments(2, 1, 1));
                Require(brighter[0].ToArgb() == DrawingColor.FromArgb(128, 128, 128).ToArgb(), "Brightness above 100% must lift a dark sample.");
                report["colourControls"] = true;
                var shift = new ColourAdjustments(1, 1, 1, HueShiftDegrees: 120);
                var shifted = AmbientLayout.Sample(swatches, swatchPlan, shift);
                Require(shifted[3].ToArgb() == DrawingColor.Lime.ToArgb(), "Hue rotation must change red to green at +120°.");
                Require(shifted[2].ToArgb() == DrawingColor.FromArgb(50, 150, 100).ToArgb() &&
                    shifted[0].ToArgb() == swatches.GetPixel(0, 0).ToArgb() && shifted[1].ToArgb() == swatches.GetPixel(1, 0).ToArgb(),
                    "Hue must keep channel range and leave neutral swatches unchanged.");
                Require((shift with { HueShiftDegrees = -120 }).Apply(255, 0, 0).ToArgb() == DrawingColor.Blue.ToArgb() &&
                    (shift with { HueShiftDegrees = -60 }).Apply(255, 0, 0).ToArgb() == DrawingColor.Magenta.ToArgb() &&
                    (shift with { HueShiftDegrees = 60 }).Apply(255, 0, 0).ToArgb() == DrawingColor.Yellow.ToArgb(),
                    "Signed hue rotation must traverse both sides of the red wrap.");
                Require((shift with { HueShiftDegrees = 180 }).Apply(255, 0, 0).ToArgb() == DrawingColor.Cyan.ToArgb() &&
                    (shift with { HueShiftDegrees = -180 }).Apply(255, 0, 0).ToArgb() == DrawingColor.Cyan.ToArgb() &&
                    (shift with { HueShiftDegrees = 0 }).Apply(150, 100, 50).ToArgb() == swatches.GetPixel(2, 0).ToArgb(),
                    "Both ends of the hue slider must meet at the same colour; zero is neutral.");
                report["hueRotation"] = true;
                var ramCalibration = new RamColourBalance(100, 53, 118);
                var warmPink = DrawingColor.FromArgb(255, 152, 217);
                Require(ramCalibration.Apply(warmPink).ToArgb() == DrawingColor.FromArgb(255, 81, 255).ToArgb() &&
                    ramCalibration.Apply(DrawingColor.Black).ToArgb() == DrawingColor.Black.ToArgb() &&
                    RamColourBalance.Neutral.Apply(warmPink).ToArgb() == warmPink.ToArgb(),
                    "RAM gains must compensate the measured swatch, preserve blackout and leave neutral output unchanged.");
                report["ramColourBalance"] = true;
                var ramWhiteCalibration = new RamCalibration(ramCalibration, new(54, 25, 100));
                Require(ramWhiteCalibration.Apply(DrawingColor.White).ToArgb() == DrawingColor.FromArgb(138, 64, 255).ToArgb() &&
                    ramWhiteCalibration.Apply(DrawingColor.Gray).ToArgb() == DrawingColor.FromArgb(69, 32, 128).ToArgb() &&
                    ramWhiteCalibration.Apply(warmPink).ToArgb() == ramCalibration.Apply(warmPink).ToArgb() &&
                    ramWhiteCalibration.Apply(DrawingColor.Black).ToArgb() == DrawingColor.Black.ToArgb(),
                    "Neutral pixels must use RAM white balance while saturated colours keep their colour calibration.");
                report["ramWhiteBalance"] = true;
                var blueBoost = new RamCalibration(ramCalibration, new(100, 100, 235));
                Require(blueBoost.Apply(DrawingColor.White).ToArgb() == DrawingColor.FromArgb(109, 109, 255).ToArgb() &&
                    blueBoost.Apply(DrawingColor.FromArgb(64, 64, 64)).ToArgb() == DrawingColor.FromArgb(64, 64, 150).ToArgb(),
                    "RAM white balance must preserve the boosted blue ratio above the channel ceiling and keep headroom for dim gray.");
                report["ramWhiteHeadroom"] = true;
                using var preview = new Bitmap(swatches);
                AmbientLayout.ApplyPreviewColours(preview, new ColourAdjustments(1, 1, 1, Vibrance: 1));
                Require(preview.GetPixel(2, 0).ToArgb() == vibrant[2].ToArgb(),
                    "The preview image must apply the same colour controls as the LED samples.");
                report["previewColourControls"] = true;
                using var blockFixture = new Bitmap(4, 2);
                using (var graphics = Graphics.FromImage(blockFixture)) graphics.Clear(DrawingColor.FromArgb(13, 117, 211));
                blockFixture.SetPixel(0, 0, DrawingColor.Red);
                blockFixture.SetPixel(1, 0, DrawingColor.Blue);
                blockFixture.SetPixel(0, 1, DrawingColor.White);
                blockFixture.SetPixel(1, 1, DrawingColor.Black);
                using var blocks = AmbientLayout.AveragePixelBlocks(blockFixture, 2);
                var blockColors = AmbientLayout.Sample(blocks, swatchPlan);
                var expectedBlocks = new[] { 0xFF804080u, 0xFF804080u, 0xFF0D75D3u, 0xFF0D75D3u };
                Require(blocks.Width == 2 && blocks.Height == 1 &&
                    blockColors.Select(color => unchecked((uint)color.ToArgb())).SequenceEqual(expectedBlocks),
                    "LEDs in each block must use the average of all its pixels, preserving a solid block's RGB values.");
                var blockAdjustments = new ColourAdjustments(1.1f, .8f, 1, Contrast: 1.12f, Vibrance: .3f, HueShiftDegrees: 47);
                var litBlocks = AmbientLayout.Sample(blocks, swatchPlan, blockAdjustments);
                AmbientLayout.ApplyPreviewColours(blocks, blockAdjustments);
                Require(blocks.GetPixel(0, 0).ToArgb() == litBlocks[0].ToArgb() &&
                    blocks.GetPixel(1, 0).ToArgb() == litBlocks[2].ToArgb(),
                    "Preview blocks must show the same adjusted colours used by the lights.");
                report["pixelBlockAverages"] = true;
                var raw = Encoding.Unicode.GetBytes("@Variant(\0{\"x\":20,\"y\":60,\"scale\":{\"x\":12,\"y\":3.5},\"brightness\":100,\"rotation\":0,\"flipped\":false})");
                var decoded = AmbientLayout.DecodePlacement(raw);
                Require(decoded is { X: 20, Y: 60, ScaleX: 12, ScaleY: 3.5f }, "Qt placement import failed.");
                report["placementDecoded"] = decoded!;
            }
            else if (args is ["--lamp-feed-test", var lamp])
            {
                using var receiver = new CornerLampFeed(0);
                var launch = new ProcessStartInfo(Path.GetFullPath(lamp)) { UseShellExecute = false, CreateNoWindow = true };
                launch.ArgumentList.Add("--feed-test");
                launch.ArgumentList.Add(receiver.BoundPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using var child = Process.Start(launch) ?? throw new InvalidOperationException("Could not start native Corner Lamp.");
                var samples = new HashSet<string>();
                var clock = Stopwatch.StartNew();
                var extent = Size.Empty;
                while (clock.ElapsedMilliseconds < 12_000 && !child.HasExited)
                {
                    using var image = receiver.Capture(out var reportedSize);
                    if (image is not null)
                    {
                        extent = reportedSize;
                        samples.Add(string.Join(',', Enumerable.Range(0, 16).Select(i =>
                            image.GetPixel(75 + i % 4 * 55, 30 + i / 4 * 47).ToArgb().ToString("X8"))));
                    }
                    Thread.Sleep(50);
                }
                if (!child.HasExited) { child.Kill(); child.WaitForExit(2000); }
                Require(child.ExitCode == 0, $"Native Corner Lamp headless publisher exited with {child.ExitCode}.");
                Require(samples.Count >= 2, "Expected at least two distinct native lamp images through production sampling.");
                Thread.Sleep(CornerLampFeed.MaxAgeMs + 100);
                using var stale = receiver.Capture();
                Require(stale is null, "Stopped app publisher must not fall back to desktop capture.");
                report["distinctLampImageSamples"] = samples.Count;
                report["heldOnDisconnect"] = true;
                report["sourceExtent"] = new { extent.Width, extent.Height };
            }
            else if (args[0] == "--import-check")
            {
                var imported = AmbientLayout.Import();
                report["activeChainCounts"] = imported.Groups.Where(g => g.Zone.StartsWith("ARGB_V2_")).GroupBy(g => g.Zone).ToDictionary(g => g.Key, g => g.Sum(c => c.Points.Length));
                report["missingPlacements"] = imported.Groups.Where(g => g.Position is null).Select(g => g.Name).ToArray();
            }
            else if (args is ["--diagnostic-inventory"])
            {
                using var backend = OpenRgbOutput.ReadExistingDiagnostics();
                var pathToLayout = Path.Combine(root, "layout.json");
                var layout = File.Exists(pathToLayout) ? AmbientLayout.Load(pathToLayout) : new AmbientLayout();
                var (targets, skipped, _) = backend.PrepareDiagnostics(layout);
                report["detectedControllers"] = backend.Devices.Select(device => new {
                    device.Name, LedCount = device.Leds.Length,
                    Mode = device.ActiveModeIndex >= 0 && device.ActiveModeIndex < device.Modes.Length ? device.ActiveMode.Name : null
                }).ToArray();
                report["targets"] = targets.Select(target => new { target.Label, target.LedCount }).ToArray();
                report["skippedControllers"] = skipped;
            }
            else if (args[0] == "--inventory")
            {
                using var backend = OpenRgbOutput.Connect(root);
                report["inventory"] = backend.Inventory(includeColors: true);
            }
            else if (args[0] == "--cosmiq-sample")
            {
                var layout = AmbientLayout.Load(Path.Combine(root, "layout.json"));
                var zone = layout.Compile().Plans.Single(plan => plan.Zone == "ARGB_V2_3");
                Require(zone.Points.Length == 24, "Expected three eight-LED fans on header 3.");
                var monitor = ScreenCapture.Monitors().Single(display => display.Id == layout.Monitor);
                using var frame = ScreenCapture.Capture(monitor);
                var samples = AmbientLayout.Sample(frame, zone);
                using var blocks = layout.PixelBlockSize > 1 ? AmbientLayout.AveragePixelBlocks(frame, layout.PixelBlockSize) : null;
                var adjusted = AmbientLayout.Sample(blocks ?? frame, zone, layout.Adjustments);
                report["samples"] = zone.Points.Select((point, index) => new {
                    point,
                    Color = samples[index].ToArgb().ToString("X8"),
                    Adjusted = adjusted[index].ToArgb().ToString("X8")
                });
            }
            else if (args[0] is "--backend-probe" or "--gpu-test")
            {
                using var backend = OpenRgbOutput.Connect(root);
                report["inventory"] = backend.Inventory();
                var layout = AmbientLayout.Load(Path.Combine(root, "layout.json"));
                report["ramDetected"] = backend.ConfigureRam(layout);
                var compiled = layout.Compile();
                var requested = args[0] == "--gpu-test"
                    ? compiled.Plans.Where(plan => !plan.Blackout && plan.Zone.StartsWith("GPU zone ", StringComparison.Ordinal)).OrderBy(plan => plan.Zone).ToArray()
                    : compiled.Plans.ToArray();
                var bound = backend.Bind(requested);
                report["boundInventory"] = backend.Inventory();
                report["boundZones"] = bound.Select(p => new { p.Device, p.Zone, Count = p.Points.Length });
                report["excluded"] = compiled.Excluded;
                if (args[0] == "--gpu-test")
                {
                    Require(bound.Count == 5, "The GPU check requires five enabled and placed zones.");
                    DrawingColor[] palette = [DrawingColor.Red, DrawingColor.Lime, DrawingColor.Blue, DrawingColor.Yellow, DrawingColor.Magenta];
                    var colors = bound.Select((plan, index) => (plan, color: palette[index]))
                        .ToDictionary(item => (item.plan.Device, item.plan.Zone), item => new[] { item.color });
                    backend.WriteFrame(bound, colors, layout.RamCalibration);
                    report["sentColors"] = bound.Select(plan => new { plan.Zone, Color = colors[(plan.Device, plan.Zone)][0].Name });
                }
            }
            else if (args is ["--window-capture-test"])
            {
                WindowCaptureVerification.CheckSignedIn();
                report["selectedWindowIgnoresSeparateOverlay"] = true;
            }
            else if (args[0] == "--capture-test")
            {
                var monitor = ScreenCapture.Monitors().First(m => m.Primary);
                using var form = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(monitor.Bounds.X + 200, monitor.Bounds.Y + 200, 640, 400), TopMost = true };
                form.Paint += (_, e) => { e.Graphics.FillRectangle(Brushes.Red, 0, 0, 320, 200); e.Graphics.FillRectangle(Brushes.Lime, 320, 0, 320, 200); e.Graphics.FillRectangle(Brushes.Blue, 0, 200, 320, 200); e.Graphics.FillRectangle(Brushes.White, 320, 200, 320, 200); };
                form.Show(); form.Refresh(); Application.DoEvents(); Thread.Sleep(200);
                using var image = ScreenCapture.Capture(monitor);
                var colors = new List<int>();
                foreach (var point in new[] { new Point(160, 100), new Point(480, 100), new Point(160, 300), new Point(480, 300) })
                {
                    var px = (form.Left + point.X - monitor.Bounds.X) * 320 / monitor.Bounds.Width;
                    var py = (form.Top + point.Y - monitor.Bounds.Y) * 200 / monitor.Bounds.Height;
                    colors.Add(image.GetPixel(px, py).ToArgb());
                }
                var expected = new[] { DrawingColor.Red, DrawingColor.Lime, DrawingColor.Blue, DrawingColor.White }.Select(c => c.ToArgb());
                Require(colors.SequenceEqual(expected), "Real desktop capture did not match the visible colour grid.");
                report["capturedGrid"] = colors.Select(c => c.ToString("X8")).ToArray();
                form.Close();
            }
            else if (args[0] == "--capture-once")
            {
                var monitor = ScreenCapture.Monitors().First(m => m.Primary);
                using var image = ScreenCapture.Capture(monitor); image.Save(Path.Combine(root, "verification", "capture.png"));
                report["monitor"] = monitor;
            }
            else throw new ArgumentException("Unknown verification command.");
            report["monitors"] = ScreenCapture.Monitors(); report["success"] = true;
            File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception error)
        {
            report["success"] = false; report["error"] = error.ToString();
            File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })); return 1;
        }
    }
    private static void VerifyProfileLifecycle(string root)
    {
        var fixture = Path.Combine(root, "verification", $"profile-launch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        try
        {
            var path = Path.Combine(fixture, "layout.json");
            new AmbientLayout { StartInTrayAtLogin = true, TurnOffLightsOnShutdown = true }.Save(path);
            var profiles = new ProfileStore(fixture);
            profiles.Save("Portrait", new AmbientLayout { StartLightsOnOpen = true, UseCornerLampFeed = true, Brightness = 73 });
            profiles.Save("Display", new AmbientLayout { StartLightsOnOpen = true, Monitor = @"\\.\DISPLAY5", Brightness = 92 });
            using var form = new AmbientForm(fixture, profiles.Load("Portrait"));
            _ = form.Handle;
            try
            {
                var applied = AmbientLayout.LoadSnapshot(path);
                Require(!form.StartLightsOnOpen && form.StartInTrayAtLogin && !applied.StartLightsOnOpen &&
                    applied.StartInTrayAtLogin && applied.TurnOffLightsOnShutdown && applied.UseCornerLampFeed && applied.Brightness == 73,
                    "Launching a saved layout must apply its source and colours without changing startup or shutdown behaviour.");
                form.ApplyProfile(profiles.Load("Display"));
                applied = AmbientLayout.LoadSnapshot(path);
                Require(!form.StartLightsOnOpen && form.StartInTrayAtLogin && !applied.StartLightsOnOpen &&
                    applied.StartInTrayAtLogin && applied.TurnOffLightsOnShutdown && !applied.UseCornerLampFeed &&
                    applied.Monitor == @"\\.\DISPLAY5" && applied.Brightness == 92 && profiles.Load("Display").StartLightsOnOpen,
                    "Loading a preset in the editor must preserve the working lifecycle options and leave its saved snapshot unchanged.");
            }
            finally { form.Close(); }
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }

    private static void VerifyCornerLampFeed()
    {
        using var receiver = new CornerLampFeed(0);
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var endpoint = new IPEndPoint(IPAddress.Loopback, receiver.BoundPort);
        var packet = new byte[12 + 64 * 40 * 3];
        "CLF1"u8.CopyTo(packet);
        var swatches = new[] { DrawingColor.Red, DrawingColor.Lime, DrawingColor.Blue, DrawingColor.FromArgb(141, 33, 211) };
        for (var y = 0; y < 40; y++)
        for (var x = 0; x < 64; x++)
        {
            var at = 12 + (y * 64 + x) * 3;
            var colour = swatches[(y >= 20 ? 2 : 0) + (x >= 32 ? 1 : 0)];
            packet[at] = colour.R; packet[at + 1] = colour.G; packet[at + 2] = colour.B;
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(4), now - 10_000);
        sender.SendTo(packet, endpoint);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(4), now + 10_000);
        sender.SendTo(packet, endpoint);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(4), now);
        sender.SendTo(packet.AsSpan(0, packet.Length - 1), SocketFlags.None, endpoint);
        packet[0] = (byte)'X';
        sender.SendTo(packet, endpoint);
        Thread.Sleep(30);
        using (var rejected = receiver.Capture()) Require(rejected is null, "Invalid or stale app frames must be rejected.");
        packet[0] = (byte)'C';
        sender.SendTo(packet, endpoint);
        Bitmap? valid = null;
        Require(SpinWait.SpinUntil(() => (valid = receiver.Capture()) is not null, 500), "No fresh lamp frame on loopback.");
        using (valid)
        {
            var layout = new ZonePlan("feed", "sample",
                [new(80, 50), new(240, 50), new(80, 150), new(240, 150)], [1, 1, 1, 1]);
            Require(AmbientLayout.Sample(valid!, layout).Select(c => c.ToArgb()).SequenceEqual(swatches.Select(c => c.ToArgb())),
                "App frames must reach the existing LED sampler top-first and in RGB order.");
            using var blocks = AmbientLayout.AveragePixelBlocks(valid!, 5);
            AmbientLayout.ApplyPreviewColours(blocks, new(1, 1, 1));
            Require(AmbientLayout.Sample(blocks, layout).Select(c => c.ToArgb()).SequenceEqual(swatches.Select(c => c.ToArgb())),
                "The app feed must work with the existing preview and pixel-block controls.");
        }
        Thread.Sleep(CornerLampFeed.MaxAgeMs + 100);
        using var expired = receiver.Capture();
        Require(expired is null, "The client must stop presenting an expired lamp frame.");
        var portrait = new byte[packet.Length + 8];
        "CLF2"u8.CopyTo(portrait);
        BinaryPrimitives.WriteInt64LittleEndian(portrait.AsSpan(4), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt32LittleEndian(portrait.AsSpan(12), 682);
        packet.AsSpan(12).CopyTo(portrait.AsSpan(20));
        sender.SendTo(portrait, endpoint);
        Thread.Sleep(30);
        using (var badSize = receiver.Capture(out _))
            Require(badSize is null, "A zero source dimension must not be accepted.");
        BinaryPrimitives.WriteInt32LittleEndian(portrait.AsSpan(16), 2560);
        sender.SendTo(portrait, endpoint);
        Size extent = default;
        valid = null;
        Require(SpinWait.SpinUntil(() => (valid = receiver.Capture(out extent)) is not null, 500), "No portrait app frame arrived.");
        using (valid)
        {
            Require(extent == new Size(682, 2560), "The preview must receive the original portrait extent.");
            Require(valid!.Size == new Size(320, 200) && valid.GetPixel(250, 150).ToArgb() == swatches[3].ToArgb(),
                "Native aspect metadata must not move LED sample coordinates or change their RGB.");
        }
        Require(!JsonSerializer.Deserialize<AmbientLayout>("{}")!.UseCornerLampFeed &&
            JsonSerializer.Deserialize<AmbientLayout>(JsonSerializer.Serialize(new AmbientLayout { UseCornerLampFeed = true }))!.UseCornerLampFeed,
            "Old layouts must keep desktop capture, and the app source must survive save and reload.");
    }

    private static void VerifyCornerLampBlackout()
    {
        using var receiver = new CornerLampFeed(0);
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var endpoint = new IPEndPoint(IPAddress.Loopback, receiver.BoundPort);
        var packet = new byte[20 + 64 * 40 * 3];
        "CLF2"u8.CopyTo(packet);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(12), 682);
        var zone = new ZonePlan("feed", "sample", [new(80, 50)], [1]);
        var adjustments = new ColourAdjustments(1.25f, .25f, 1);
        var history = new LightingFrameHistory();
        const float smoothing = .95f;
        long stamp = 0;
        var heightMarker = 2560;

        Bitmap Send(byte value)
        {
            Require(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > stamp, 500), "Feed test clock did not advance.");
            stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(4), stamp);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16), ++heightMarker);
            packet.AsSpan(20).Fill(value);
            sender.SendTo(packet, endpoint);
            Bitmap? image = null;
            Require(SpinWait.SpinUntil(() =>
            {
                image = receiver.Capture(out var extent);
                if (image is not null && extent.Height == heightMarker && image.GetPixel(80, 50).R == value) return true;
                image?.Dispose();
                return false;
            }, 500), "Expected frame did not arrive from the loopback source.");
            return image!;
        }

        using (var bright = Send(240))
        {
            Require(!receiver.IsBlackout && history.Sample(bright, zone, adjustments, smoothing, receiver.IsBlackout)
                .Single().R > 100, "A real bright frame must seed the colour history before blackout.");
        }
        for (var i = 0; i < 2; i++)
        {
            using var black = Send(0);
            Require(receiver.IsBlackout, "A fresh exact-black CLF2 frame must mark lamp blackout.");
            Require(history.Sample(black, zone, adjustments, smoothing, receiver.IsBlackout).Single().ToArgb() == DrawingColor.Black.ToArgb(),
                "Lamp Off must bypass adjustments and smoothing without publishing black history.");
        }
        using var resumed = Send(6);
        var expected = AmbientLayout.Sample(resumed, zone, adjustments).Single();
        Require(!receiver.IsBlackout && expected.R > 0 && expected.R < 10 &&
            history.Sample(resumed, zone, adjustments, smoothing, receiver.IsBlackout).Single().ToArgb() == expected.ToArgb(),
            "First dim colour must resume at its sampled value, not fade from black or a stale pre-blackout frame.");
        using var next = Send(200);
        var blended = history.Sample(next, zone, adjustments, smoothing, receiver.IsBlackout).Single();
        Require(!receiver.IsBlackout && blended.R > expected.R && blended.R < AmbientLayout.Sample(next, zone, adjustments).Single().R,
            "Ordinary smoothing must resume after the first colour frame.");
    }

    private static void VerifyCaptureSelection()
    {
        var retry = new CaptureBackoff();
        var now = 10_000L;
        Require(retry.Ready(now), "The first connection must not wait.");
        foreach (var delay in new[] { 500, 1000, 2000, 4000, 8000, 15_000, 15_000 })
        {
            retry.Failed(now);
            Require(!retry.Ready(now + delay - 1) && retry.Ready(now + delay), "Reconnect attempts must back off to a bounded delay.");
            now += delay;
        }
        retry.Reset();
        Require(retry.Ready(now), "A good frame must reset the retry budget.");
        retry.Failed(now);
        Require(retry.Ready(now + 500), "A new outage must start at the short delay after recovery.");

        var original = new AmbientLayout { Monitor = @"\\.\DISPLAY1", WindowSource = new(@"C:\Demo\Lamp.exe", "Demo", "Lamp") };
        var saved = JsonSerializer.Deserialize<AmbientLayout>(JsonSerializer.Serialize(original))!;
        saved.Validate();
        Require(saved.WindowSource == original.WindowSource && CaptureSession.KindOf(saved) == SourceKind.Window,
            "A saved window source must stay exclusive even if it remembers a prior display.");
        saved.UseCornerLampFeed = true;
        try { saved.Validate(); throw new InvalidOperationException("Two unrelated capture sources were accepted."); }
        catch (InvalidDataException) { }
        saved.WindowSource = null;
        Require(CaptureSession.KindOf(saved) == SourceKind.AppFeed, "An app feed must not fall back to the remembered display.");

        var ultrawide = new DesktopMonitor(@"\\.\DISPLAY1", new(0, 0, 3440, 1440), true, "monitor-A");
        var hyte = new DesktopMonitor(@"\\.\DISPLAY4", new(3440, 0, 682, 2560), false, "monitor-B");
        Require(ScreenCapture.FindDisplay([ultrawide, hyte], ultrawide.Id, "monitor-B") == hyte,
            "A remembered monitor must follow the same device, not its old Windows display number.");
        Require(ScreenCapture.FindDisplay([ultrawide], ultrawide.Id, "monitor-B") is null,
            "An unavailable device must never silently capture the monitor which inherited its display number.");
        Require(ScreenCapture.FindDisplay([ultrawide, hyte], hyte.Id, null) == hyte,
            "Older display layouts must keep working without a device ID.");
    }

    private static void VerifyLedDiagnostics()
    {
        var restored = false;
        Dictionary<int, SdkColor[]>? current = null;
        var writes = 0;
        var original = new Dictionary<int, SdkColor[]>
        {
            [2] = [new(1, 2, 3), new(4, 5, 6)],
            [7] = [new(7, 8, 9), new(10, 11, 12), new(13, 14, 15), new(16, 17, 18)]
        };
        var target = new LedDiagnosticTarget("middle of chain", 7, 1, 2);
        var test = new LedDiagnosticSession(original, (frame, restore) =>
        {
            writes++;
            restored = restore;
            current = frame.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray());
        });
        static bool Black(SdkColor color) => color.R == 0 && color.G == 0 && color.B == 0;
        void RequireDark() => Require(current!.Values.SelectMany(colors => colors).All(Black),
            "There must be no lights between identify pulses.");
        void RequireOriginal() => Require(restored && current!.All(entry =>
            entry.Value.SequenceEqual(original[entry.Key])), "Diagnostics must restore the captured frame exactly.");

        for (var pulse = 0; pulse < 3; pulse++)
        {
            var on = 100 + 1000 * pulse;
            if (pulse == 0) test.Identify(target, on); else test.Tick(on);
            Require(!restored && current![2].All(Black) && Black(current[7][0]) && Black(current[7][3]) &&
                current[7].Skip(1).Take(2).All(color => color.R > 0 && color.R == color.G && color.G == color.B),
                "Only the requested LED range may flash, once per second.");
            var onWrites = writes;
            test.Tick(on + 249);
            Require(writes == onWrites, "The same identify phase must not be sent twice.");
            test.Tick(on + 250);
            RequireDark();
        }
        test.Tick(3099);
        RequireDark();
        test.Tick(3100);
        RequireOriginal();
        Require(!test.Active && writes == 7, "Identify must finish at three seconds after six transitions and a restore.");

        var blue = new SdkColor(0, 0, 128);
        test.TestLed(target, 2, blue, 4000);
        Require(!restored && current![2].All(Black) && current[7].Where((_, index) => index != 2).All(Black) &&
            current[7][2].Equals(blue), "One-based LED positions must respect the selected range's wire offset.");
        try { test.TestLed(target, 3, blue, 4001); throw new InvalidOperationException("Beyond-range LED accepted."); }
        catch (ArgumentOutOfRangeException) { }
        test.Stop();
        RequireOriginal();
        test.TestLed(target, 1, blue, 5000);
        test.Tick(15_000);
        RequireOriginal();
        Require(!test.Active, "An unattended LED test must time out.");

        var restoreAttempts = 0;
        var testWrites = 0;
        var retry = new LedDiagnosticSession(original, (frame, restore) =>
        {
            if (!restore) { testWrites++; return; }
            if (++restoreAttempts == 1) throw new IOException("Simulated OpenRGB readback failure.");
            Require(frame.All(entry => entry.Value.SequenceEqual(original[entry.Key])),
                "A retry must use the same saved colours.");
        });
        retry.Identify(target, 0);
        try { retry.Tick(3000); throw new InvalidOperationException("Expected restoration to fail."); }
        catch (IOException) { }
        Require(retry.Active && retry.RestorePending, "A failed restoration must remain retryable.");
        retry.Tick(4000);
        Require(restoreAttempts == 1 && testWrites == 1, "A failed restoration must not replay a pulse or hammer the server.");
        retry.Stop();
        Require(restoreAttempts == 2 && !retry.Active && !retry.RestorePending, "Stop must retry and clear only confirmed restoration.");
    }

    private static void VerifyShutdownSettings(string root)
    {
        var layout = JsonSerializer.Deserialize<AmbientLayout>("""{"StartLightsOnOpen":true}""")!;
        Require(!layout.TurnOffLightsOnShutdown, "Existing layouts must keep holding the last colour by default.");
        using (var dialog = new AmbientSettingsDialog(layout, LightingShortcut.Default, null, _ => null))
            Require(!dialog.TurnOffLightsOnShutdown, "Settings must show the stored shutdown preference.");

        var path = Path.Combine(root, "verification", Path.GetRandomFileName());
        try
        {
            layout.TurnOffLightsOnShutdown = true;
            layout.Save(path);
            var saved = JsonSerializer.Deserialize<AmbientLayout>(File.ReadAllText(path))!;
            using var dialog = new AmbientSettingsDialog(saved, LightingShortcut.Default, null, _ => null);
            Require(saved.StartLightsOnOpen && dialog.TurnOffLightsOnShutdown,
                "Shutdown preference and startup lighting must survive save and reload independently.");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }

        Require(AmbientForm.ShouldBlackoutOnSessionEnd(true, 1, 0) &&
            AmbientForm.ShouldBlackoutOnSessionEnd(true, 1, 0x40000000),
            "A confirmed shutdown or restart must blackout when enabled.");
        Require(!AmbientForm.ShouldBlackoutOnSessionEnd(false, 1, 0) &&
            !AmbientForm.ShouldBlackoutOnSessionEnd(true, 0, 0) &&
            !AmbientForm.ShouldBlackoutOnSessionEnd(true, 1, unchecked((int)0xC0000000)) &&
            !AmbientForm.ShouldBlackoutOnSessionEnd(true, 1, 0x40000001),
            "Opt-out, cancelled shutdown, sign-out, and Restart Manager must not trigger a shutdown blackout.");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
