using System.Drawing.Imaging;

namespace DesktopAmbient;

internal static class MappingPreviewVerification
{
    private static readonly Size Portrait = new(682, 2560);
    private static readonly Color RedBand = Color.FromArgb(221, 54, 73);
    private static readonly Color GreenBand = Color.FromArgb(38, 166, 109);
    private static readonly Color BlueBand = Color.FromArgb(54, 104, 206);

    internal static void Run(string root)
    {
        VerifyGeometry();
        VerifyNativeGestures();
        VerifyNativePortrait(root);
    }

    private static void VerifyNativeGestures()
    {
        using var preview = new MappingPreview { ClientSize = new(900, 840) };
        var origin = new Position(55, 40, 20, 10, 72, 1);
        var group = new LightGroup { Zone = "Main", Width = 10, Height = 8, Position = origin, Points = [new(1, 4)], WireMap = [0] };
        var outside = new LightGroup { Zone = "Off canvas", Width = 1, Height = 1, Position = new(-65, 80, 1, 1),
            Points = [new(0, 0)], WireMap = [0] };
        var layout = new AmbientLayout { Groups = [group, outside] };
        var originalOutside = outside.Position;
        var frame = PortraitFixture();
        preview.ShowFrame(frame, Portrait, layout.Groups, null, [], false);
        var planBefore = layout.Compile().Plans.Single(p => p.Zone == group.Zone);
        var outputBefore = AmbientLayout.Sample(frame, planBefore);
        Check(!outputBefore[0].IsEmpty && outputBefore[0].ToArgb() != Color.Black.ToArgb(), "transport comparison uses a lit sample");

        var paused = 0;
        var commits = 0;
        var selections = new List<LightGroup>();
        preview.GroupSelected += selections.Add;
        preview.PlacementChanged += (g, p) => { paused++; g.Position = p; };
        preview.PlacementCommitted += () => commits++;

        var anchor = new Point(464, 310);
        var atCursor = preview.Transform.ToLogical(anchor);
        Check(preview.ZoomWheel(anchor, 120), "wheel is handled over the canvas");
        Near(atCursor, preview.Transform.ToLogical(anchor), "WinForms cursor zoom is anchored");
        var zoomed = preview.Transform.Image;
        Check(!preview.ZoomWheel(new Point(anchor.X, preview.ClientSize.Height - 1), -120) &&
            preview.Transform.Image == zoomed, "wheel outside the canvas does not change zoom");
        preview.ShowFrame(frame, Portrait, layout.Groups, null, [], true);
        Check(zoomed == preview.Transform.Image, "presenting another frame does not refit or pan the view");
        preview.ZoomIn();
        preview.ZoomOut();
        preview.ClientSize = new(940, 820);
        preview.Fit();
        var fit = preview.Transform.Image;
        Drag(preview, MouseButtons.Middle, At(preview, 155, 80), new(46, -24));
        Near(new PointF(fit.X + 46, fit.Y - 24), preview.Transform.Image.Location, "middle pans even over a placement");
        preview.Fit();
        Drag(preview, MouseButtons.Left, new(30, 50), new(26, 37));
        Near(new PointF(fit.X + 26, fit.Y + 37), preview.Transform.Image.Location, "empty-space left drag pans");
        preview.Fit();

        Drag(preview, MouseButtons.Left, At(preview, 155, 80), Point.Empty);
        Check(selections.SequenceEqual([group]), "click selects the placement under the actual portrait transform");
        Check(paused == 0 && commits == 0, "navigation and selection emit no edit or commit");
        var planAfter = layout.Compile().Plans.Single(p => p.Zone == group.Zone);
        Check(group.Position == origin && outside.Position == originalOutside && planBefore.Points.SequenceEqual(planAfter.Points) &&
            planBefore.Brightness.SequenceEqual(planAfter.Brightness) && planBefore.Blackout == planAfter.Blackout &&
            outputBefore.SequenceEqual(AmbientLayout.Sample(frame, planAfter)), "navigation leaves the real LED plan and RGB unchanged");

        var rightGrip = At(preview, 255, 80);
        Drag(preview, MouseButtons.Left, rightGrip, new(16, 23));
        var resized = group.Position!;
        Near(200 + 16 * 320f / fit.Width, group.Bounds.Width, "right grip changes only the horizontal size");
        Check(resized == origin with { ScaleX = resized.ScaleX } && paused == 1 && commits == 1,
            "one distinct right-grip edit emits one change and one commit");

        var far = new PointF(group.Bounds.Right, group.Bounds.Bottom);
        Drag(preview, MouseButtons.Left, At(preview, 55, 40), new(12, 16));
        Near(new PointF(55 + 12 * 320f / fit.Width, 40 + 16 * 200f / fit.Height), group.Bounds.Location,
            "corner grip changes both axes using their own scale");
        Near(far, new(group.Bounds.Right, group.Bounds.Bottom), "corner drag keeps the opposite corner fixed");

        preview.ShowFrame(null, Portrait, layout.Groups, group, [], false);
        var previous = group.Position!;
        var body = At(preview, previous.X + group.Bounds.Width / 2, previous.Y + group.Bounds.Height / 2);
        Drag(preview, MouseButtons.Left, body, new(-15, 24));
        var moved = group.Position!;
        Near(new PointF(previous.X - 15 * 320f / fit.Width, previous.Y + 24 * 200f / fit.Height), group.Bounds.Location,
            "body drag still moves the placement with no source frame");
        Check(moved == previous with { X = moved.X, Y = moved.Y } && paused == 3 && commits == 3,
            "moving retains both dimensions, brightness and rotation");
        Drag(preview, MouseButtons.Left, At(preview, -64.5f, 80.5f), Point.Empty);
        Check(selections.SequenceEqual([group, outside]) && paused == 3 && commits == 3,
            "one-unit off-canvas placement remains selectable without an edit");
    }

    private static Point At(MappingPreview preview, float x, float y) => Point.Round(preview.Transform.ToScreen(new PointF(x, y)));

    private static void Drag(MappingPreview preview, MouseButtons button, Point start, Point delta)
    {
        Check(preview.BeginPointerGesture(button, start), "pointer starts inside the workspace");
        var end = new Point(start.X + delta.X, start.Y + delta.Y);
        preview.TrackPointer(end);
        preview.TrackPointer(end); // Repeated coordinates must not emit an extra edit.
        preview.EndPointerGesture(button, end);
    }

    private static void VerifyNativePortrait(string root)
    {
        using var preview = new MappingPreview { ClientSize = new(640, 560) };
        var group = new LightGroup { Width = 10, Height = 8, Position = new(63, 48, 14, 10.75f, 72, 3) };
        var lower = new LightGroup { Width = 8, Height = 8, Position = new(226, 146, 8, 4), Enabled = false };
        var dot = new MappingDot(new(173, 90), Color.FromArgb(250, 232, 120));
        preview.ShowFrame(PortraitFixture(), Portrait, [group, lower], group, [dot], false);
        preview.Fit();

        using var screenshot = Draw(preview);
        var transform = preview.Transform;
        Near(682f / 2560, transform.Image.Width / transform.Image.Height, "WinForms uses the native aspect");
        Check(transform.Image.Height > screenshot.Height / 2 && transform.Image.Width < screenshot.Width / 3,
            "source fills a tall, narrow region");
        foreach (var (y, color) in new[] { (23, RedBand), (85, GreenBand), (174, BlueBand) })
        {
            var pixel = transform.ToScreen(new PointF(45, y));
            PixelIs(screenshot, pixel, color, "unclipped portrait color band");
            PixelIs(screenshot, new(transform.Image.Left - 30, pixel.Y), AmbientTheme.Background,
                "letterbox space remains dark beside every band");
        }
        PixelIs(screenshot, transform.ToScreen(dot.Point), dot.Color, "LED marker lands on the portrait mapping");
        PixelIs(screenshot, transform.ToScreen(new PointF(133, 134)), AmbientTheme.Text,
            "bottom resize handle is visible in the correct place");

        preview.ShowFrame(null, Portrait, [group, lower], group, [], false);
        using var empty = Draw(preview);
        PixelIs(empty, transform.ToScreen(new PointF(45, 85)), AmbientTheme.Panel, "missing frames draw a dark canvas");
        PixelIs(empty, transform.ToScreen(new PointF(133, 134)), AmbientTheme.Text,
            "missing frames retain placement handles");

        var directory = Path.Combine(root, "verification");
        Directory.CreateDirectory(directory);
        screenshot.Save(Path.Combine(directory, "mapping-preview-portrait.png"), ImageFormat.Png);
    }

    private static Bitmap PortraitFixture()
    {
        var frame = new Bitmap(AmbientLayout.CanvasWidth, AmbientLayout.CanvasHeight);
        using var graphics = Graphics.FromImage(frame);
        graphics.Clear(RedBand);
        using var brush = new SolidBrush(GreenBand);
        graphics.FillRectangle(brush, 0, 66, frame.Width, 67);
        brush.Color = BlueBand;
        graphics.FillRectangle(brush, 0, 133, frame.Width, frame.Height - 133);
        return frame;
    }

    private static Bitmap Draw(MappingPreview preview)
    {
        var bitmap = new Bitmap(preview.Width, preview.Height, PixelFormat.Format24bppRgb);
        preview.DrawToBitmap(bitmap, new(Point.Empty, preview.Size));
        return bitmap;
    }

    private static void PixelIs(Bitmap bitmap, PointF at, Color expected, string message)
    {
        var p = Point.Round(at);
        var actual = bitmap.GetPixel(p.X, p.Y);
        Check(actual.A == 255 && Math.Abs(actual.R - expected.R) <= 8 && Math.Abs(actual.G - expected.G) <= 8 &&
            Math.Abs(actual.B - expected.B) <= 8, $"{message} at {p}: expected {expected}, got {actual}");
    }

    internal static void VerifyGeometry()
    {
        VerifyPortraitTransform();
        VerifyNavigation();
        VerifyIndependentResize();
        VerifyPlacementLimits();
    }

    private static MappingViewport PortraitView() => new()
    {
        ViewBounds = new(0, 0, 600, 490), FitInset = 12, NativeSize = Portrait
    };

    private static void VerifyPortraitTransform()
    {
        var transform = PortraitView().Transform;
        Near(466, transform.Image.Height, "portrait fits the available height");
        Near(682f / 2560, transform.Image.Width / transform.Image.Height, "native image aspect ratio");
        Near(new PointF(300, 245), transform.ToScreen(new PointF(160, 100)), "logical canvas is centered");
        Near(transform.Image.Location, transform.ToScreen(PointF.Empty), "logical origin is the source's top left");
        Near(new PointF(transform.Image.Right, transform.Image.Bottom), transform.ToScreen(new PointF(320, 200)),
            "logical far corner maps to the source's bottom right");
        foreach (var logical in new PointF[] { new(96.25f, 144.5f), new(-77, 235), new(637, -198) })
            Near(logical, transform.ToLogical(transform.ToScreen(logical)), "independent-axis round trip");
    }

    private static void VerifyNavigation()
    {
        var view = PortraitView();
        var initial = view.Transform.Image;
        var anchor = new PointF(322, 147);
        var logicalAnchor = view.Transform.ToLogical(anchor);
        view.ZoomAt(anchor, 1);
        Check(view.Transform.Image.Height > initial.Height, "wheel zoom grows the image");
        Near(logicalAnchor, view.Transform.ToLogical(anchor), "cursor-anchored zoom in");
        view.ZoomAt(anchor, -1);
        Near(logicalAnchor, view.Transform.ToLogical(anchor), "cursor-anchored zoom out");
        Near(initial.Size.Height, view.Transform.Image.Height, "reciprocal zoom returns to fit scale");

        view.Pan(new(30, -44));
        Near(new PointF(initial.X + 30, initial.Y - 44), view.Transform.Image.Location, "pan is in screen pixels");
        var center = view.Transform.ToLogical(view.ViewCenter);
        view.ViewBounds = new(13, 27, 780, 570);
        Near(center, view.Transform.ToLogical(view.ViewCenter), "resize preserves the logical view center");
        view.ZoomAt(anchor, 1000);
        var capped = view.Zoom;
        view.ZoomAt(anchor, 1);
        Check(float.IsFinite(capped) && capped == view.Zoom, "zoom stops at a finite maximum");
        view.ZoomAt(anchor, -1000);
        Check(view.Zoom > 0, "zoom cannot collapse the transform");
        view.Fit();
        Near(1, view.Zoom, "Fit resets zoom");
        Near(new PointF(160, 100), view.Transform.ToLogical(view.ViewCenter), "Fit recenters the logical canvas");
    }

    private static void VerifyIndependentResize()
    {
        var origin = new Position(20, 30, 5, 4, 72, 3);
        var cells = new Size(10, 12);
        var right = MappingPlacement.Apply(origin, cells, MappingEdges.Right, new(17, -93));
        Near(67, right.ScaleX * cells.Width, "right grip changes width");
        Check(right == origin with { ScaleX = right.ScaleX }, "right grip leaves every other field alone");
        var bottom = MappingPlacement.Apply(origin, cells, MappingEdges.Bottom, new(27, -17));
        Near(31, bottom.ScaleY * cells.Height, "bottom grip changes height");
        Check(bottom == origin with { ScaleY = bottom.ScaleY }, "bottom grip leaves every other field alone");
        var corner = MappingPlacement.Apply(origin, cells, MappingEdges.Left | MappingEdges.Top, new(21, 25));
        Near(new PointF(41, 55), new(corner.X, corner.Y), "top-left grip changes both coordinates");
        Near(70, corner.X + corner.ScaleX * cells.Width, "left grip anchors right edge");
        Near(78, corner.Y + corner.ScaleY * cells.Height, "top grip anchors bottom edge");
        Check(corner.Brightness == origin.Brightness && corner.QuarterTurns == origin.QuarterTurns,
            "resize retains brightness and rotation");

        var image = PortraitView().Transform;
        var delta = image.ToLogicalDelta(new(15, -10));
        var moved = MappingPlacement.Apply(origin, cells, MappingEdges.None, delta);
        Near(origin.X + 15 * 320f / image.Image.Width, moved.X, "move uses horizontal logical scale");
        Near(origin.Y - 10 * 200f / 466, moved.Y, "move uses vertical logical scale");
        Check(moved == origin with { X = moved.X, Y = moved.Y }, "move leaves dimensions, brightness and rotation alone");
    }

    private static void VerifyPlacementLimits()
    {
        var origin = new Position(20, 30, 50, 48, 72, 3);
        var move = MappingPlacement.Apply(origin, new(1, 1), MappingEdges.None, new(-1200, 1200));
        Check(move == origin with { X = -320, Y = 400 }, "negative X and high Y use the field limits");
        move = MappingPlacement.Apply(origin, new(1, 1), MappingEdges.None, new(1200, -1200));
        Check(move == origin with { X = 640, Y = -200 }, "high X and negative Y use the field limits");
        var opposite = MappingEdges.Right | MappingEdges.Bottom;
        var minimum = MappingPlacement.Apply(origin, new(1, 1), opposite, new(-1200, -1200));
        Check(minimum == origin with { ScaleX = 1, ScaleY = 1 }, "dragging through a leading edge cannot invert a group");
        var maximum = MappingPlacement.Apply(origin, new(1, 1), opposite, new(1200, 1200));
        Check(maximum == origin with { ScaleX = 640, ScaleY = 400 }, "width and height clamp independently");
        var anchored = MappingPlacement.Apply(origin, new(1, 1), MappingEdges.Left | MappingEdges.Top, new(-1200, -1200));
        Check(anchored == origin with { X = -320, Y = -200, ScaleX = 390, ScaleY = 278 },
            "leading-edge resize intersects the coordinate and size limits while holding the far edges");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Mapping preview: {message}.");
    }

    private static void Near(PointF expected, PointF actual, string message)
    {
        Near(expected.X, actual.X, message + " (X)");
        Near(expected.Y, actual.Y, message + " (Y)");
    }

    private static void Near(float expected, float actual, string message)
    {
        if (!float.IsFinite(actual) || MathF.Abs(expected - actual) > .001f)
            throw new InvalidOperationException($"Mapping preview: {message}; expected {expected}, got {actual}.");
    }
}
