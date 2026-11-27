using System.Text;
using System.Text.Json;
using DrawingColor = System.Drawing.Color;

namespace DesktopAmbient;

internal static class Verification
{
    public static int Run(string[] args, string root)
    {
        var report = new Dictionary<string, object>();
        var path = Path.Combine(root, "verification", args[0].TrimStart('-') + ".json");
        try
        {
            if (args[0] == "--verify")
            {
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
                var blockAdjustments = new ColourAdjustments(1.1f, .8f, 1, Contrast: 1.12f, Vibrance: .3f);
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
            else if (args[0] == "--import-check")
            {
                var imported = AmbientLayout.Import();
                report["activeChainCounts"] = imported.Groups.Where(g => g.Zone.StartsWith("ARGB_V2_")).GroupBy(g => g.Zone).ToDictionary(g => g.Key, g => g.Sum(c => c.Points.Length));
                report["missingPlacements"] = imported.Groups.Where(g => g.Position is null).Select(g => g.Name).ToArray();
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
    private static void VerifyShutdownSettings(string root)
    {
        var layout = JsonSerializer.Deserialize<AmbientLayout>("""{"StartLightsOnOpen":true}""")!;
        Require(!layout.TurnOffLightsOnShutdown, "Existing layouts must keep holding the last colour by default.");
        using (var dialog = new AmbientSettingsDialog(layout))
            Require(!dialog.TurnOffLightsOnShutdown, "Settings must show the stored shutdown preference.");

        var path = Path.Combine(root, "verification", Path.GetRandomFileName());
        try
        {
            layout.TurnOffLightsOnShutdown = true;
            layout.Save(path);
            var saved = JsonSerializer.Deserialize<AmbientLayout>(File.ReadAllText(path))!;
            using var dialog = new AmbientSettingsDialog(saved);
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
