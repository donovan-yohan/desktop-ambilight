using System.Drawing.Drawing2D;

namespace DesktopAmbient;

internal readonly record struct MappingDot(PointF Point, Color Color);

internal sealed class MappingPreview : Control, IMessageFilter
{
    private const int MouseWheelMessage = 0x020A;
    private const int WheelDelta = 120;
    private static readonly MappingEdges[] Grips =
    [
        MappingEdges.Top | MappingEdges.Left, MappingEdges.Top, MappingEdges.Top | MappingEdges.Right,
        MappingEdges.Left, MappingEdges.Right,
        MappingEdges.Bottom | MappingEdges.Left, MappingEdges.Bottom, MappingEdges.Bottom | MappingEdges.Right
    ];
    private static readonly Color Ink = Color.FromArgb(215, 12, 17, 25);
    private readonly MappingViewport viewport = new();
    private Bitmap? frame;
    private IReadOnlyList<LightGroup> groups = [];
    private IReadOnlyList<MappingDot> dots = [];
    private LightGroup? selected;
    private bool pixelBlocks;
    private MouseButtons dragButton;
    private Point dragPoint;
    private PlacementDrag? drag;

    internal event Action<LightGroup>? GroupSelected;
    // The owner applies the proposed position and may pause live output before changing the layout.
    internal event Action<LightGroup, Position>? PlacementChanged;
    internal event Action? PlacementCommitted;

    internal MappingPreview()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.Opaque | ControlStyles.ResizeRedraw | ControlStyles.UserMouse, true);
        // Panning must not commit another editor's pending text through a focus change.
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        BackColor = AmbientTheme.Background;
        AccessibleName = "Light mapping preview";
        AccessibleDescription = "Scroll to zoom. Drag the background or use the middle button to pan. " +
            "Drag a placement to move it, or its handles to resize.";
    }

    // The caller transfers ownership of the current frame, including any reduced pixel-block bitmap.
    internal void ShowFrame(Bitmap? image, Size nativeSize, IReadOnlyList<LightGroup> groups,
        LightGroup? selected, IReadOnlyList<MappingDot> dots, bool pixelBlocks)
    {
        if (IsDisposed || Disposing)
        {
            image?.Dispose();
            return;
        }
        var prior = frame;
        frame = image;
        if (!ReferenceEquals(prior, image)) prior?.Dispose();
        viewport.NativeSize = nativeSize.Width > 0 && nativeSize.Height > 0 ? nativeSize : image?.Size ?? Size.Empty;
        this.groups = groups;
        this.dots = dots;
        this.pixelBlocks = pixelBlocks;
        SetSelection(selected);
    }

    internal void SetSelection(LightGroup? selected)
    {
        this.selected = selected;
        Invalidate();
    }

    internal void Fit()
    {
        viewport.Fit();
        Invalidate();
    }

    internal void ZoomIn() => ZoomFromCenter(1);
    internal void ZoomOut() => ZoomFromCenter(-1);

    private void ZoomFromCenter(double steps)
    {
        UpdateViewport();
        ZoomAt(viewport.ViewCenter, steps);
    }

    private void ZoomAt(PointF point, double steps)
    {
        if (dragButton != MouseButtons.None || viewport.ViewBounds.Width <= 0 || viewport.ViewBounds.Height <= 0) return;
        viewport.ZoomAt(point, steps);
        Invalidate();
    }

    internal MappingTransform Transform
    {
        get
        {
            UpdateViewport();
            return viewport.Transform;
        }
    }

    private void UpdateViewport()
    {
        viewport.ViewBounds = new(0, 0, ClientSize.Width, Math.Max(0, ClientSize.Height - LogicalToDeviceUnits(28)));
        viewport.FitInset = LogicalToDeviceUnits(12);
    }

    internal bool ZoomWheel(Point at, int delta)
    {
        UpdateViewport();
        if (!viewport.ViewBounds.Contains(at)) return false;
        ZoomAt(at, delta / (double)WheelDelta);
        return true;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (ZoomWheel(e.Location, e.Delta) && e is HandledMouseEventArgs handled) handled.Handled = true;
        base.OnMouseWheel(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Application.AddMessageFilter(this);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Application.RemoveMessageFilter(this);
        base.OnHandleDestroyed(e);
    }

    bool IMessageFilter.PreFilterMessage(ref Message message)
    {
        // When Windows routes the wheel to focus instead of hover, listen only within our own form.
        if (message.Msg != MouseWheelMessage || !IsHandleCreated || message.HWnd == Handle || !Enabled || !Visible ||
            FindForm() is not { } owner || !ReferenceEquals(FromChildHandle(message.HWnd)?.FindForm(), owner)) return false;

        var packed = message.LParam.ToInt64();
        var screen = new Point(unchecked((short)packed), unchecked((short)(packed >> 16)));
        var delta = unchecked((short)(message.WParam.ToInt64() >> 16));
        return ZoomWheel(PointToClient(screen), delta);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (BeginPointerGesture(e.Button, e.Location)) Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        TrackPointer(e.Location);
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == dragButton)
        {
            try { EndPointerGesture(e.Button, e.Location); }
            finally { Capture = false; }
        }
        base.OnMouseUp(e);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) FinishPointerGesture();
        base.OnMouseCaptureChanged(e);
    }

    // Keep native capture outside the gesture logic so a headless verification can exercise the same edit path.
    internal bool BeginPointerGesture(MouseButtons button, Point at)
    {
        var transform = Transform;
        if (dragButton != MouseButtons.None || button is not (MouseButtons.Left or MouseButtons.Middle) ||
            !viewport.ViewBounds.Contains(at)) return false;

        dragButton = button;
        dragPoint = at;
        if (button == MouseButtons.Left)
        {
            var (group, edges) = HitTest(at, transform);
            if (group?.Position is { } origin)
            {
                drag = new(group, origin, edges, transform);
                Cursor = EditCursor(edges);
                if (!ReferenceEquals(selected, group))
                {
                    SetSelection(group);
                    GroupSelected?.Invoke(group);
                }
                return true;
            }
        }
        Cursor = Cursors.SizeAll;
        return true;
    }

    internal void TrackPointer(Point at)
    {
        var delta = new PointF(at.X - dragPoint.X, at.Y - dragPoint.Y);
        if (drag is { } edit)
        {
            var threshold = LogicalToDeviceUnits(3);
            if (!edit.Changed && MathF.Abs(delta.X) < threshold && MathF.Abs(delta.Y) < threshold) return;
            var group = edit.Group;
            var position = MappingPlacement.Apply(edit.Origin, new(group.Width, group.Height), edit.Edges,
                edit.Transform.ToLogicalDelta(delta));
            if (position == edit.Last) return;
            edit.Last = position;
            edit.Changed = true;
            PlacementChanged?.Invoke(group, position);
            Invalidate();
        }
        else if (dragButton != MouseButtons.None)
        {
            if (dragPoint == at) return;
            UpdateViewport();
            viewport.Pan(delta);
            dragPoint = at;
            Invalidate();
        }
        else
        {
            var (group, edges) = HitTest(at, Transform);
            Cursor = group is not null ? EditCursor(edges) :
                viewport.ViewBounds.Contains(at) ? Cursors.Hand : Cursors.Default;
        }
    }

    internal void EndPointerGesture(MouseButtons button, Point at)
    {
        if (dragButton == MouseButtons.None || button != dragButton) return;
        TrackPointer(at);
        FinishPointerGesture();
    }

    private void FinishPointerGesture()
    {
        var changed = drag?.Changed == true;
        drag = null;
        dragButton = MouseButtons.None;
        if (changed) PlacementCommitted?.Invoke();
    }

    private (LightGroup? Group, MappingEdges Edges) HitTest(Point at, MappingTransform transform)
    {
        if (!viewport.ViewBounds.Contains(at)) return default;
        if (selected is not null)
        {
            var bounds = PlacementBounds(selected, transform);
            if (!bounds.IsEmpty)
            {
                var rail = GripRail(bounds);
                var radius = GripHitRadius;
                foreach (var edges in Grips)
                {
                    var grip = GripPoint(rail, edges);
                    if (MathF.Abs(at.X - grip.X) <= radius && MathF.Abs(at.Y - grip.Y) <= radius) return (selected, edges);
                }
            }
        }

        LightGroup? hit = null;
        var smallest = float.PositiveInfinity;
        var minimum = LogicalToDeviceUnits(7);
        // Prefer smaller nested placements; on a tie, prefer the last painted group.
        foreach (var group in groups)
        {
            var bounds = PlacementBounds(group, transform);
            if (bounds.IsEmpty) continue;
            var target = RectangleF.Inflate(bounds, MathF.Max(0, (minimum - bounds.Width) / 2),
                MathF.Max(0, (minimum - bounds.Height) / 2));
            var area = bounds.Width * bounds.Height;
            if (area > smallest || !target.Contains(at)) continue;
            hit = group;
            smallest = area;
        }
        return (hit, MappingEdges.None);
    }

    private static Cursor EditCursor(MappingEdges edges) => edges switch
    {
        MappingEdges.Left or MappingEdges.Right => Cursors.SizeWE,
        MappingEdges.Top or MappingEdges.Bottom => Cursors.SizeNS,
        MappingEdges.Top | MappingEdges.Left or MappingEdges.Bottom | MappingEdges.Right => Cursors.SizeNWSE,
        MappingEdges.Top | MappingEdges.Right or MappingEdges.Bottom | MappingEdges.Left => Cursors.SizeNESW,
        _ => Cursors.SizeAll
    };

    private sealed class PlacementDrag(LightGroup group, Position origin, MappingEdges edges, MappingTransform transform)
    {
        internal LightGroup Group { get; } = group;
        internal Position Origin { get; } = origin;
        internal MappingEdges Edges { get; } = edges;
        internal MappingTransform Transform { get; } = transform;
        internal Position Last { get; set; } = origin;
        internal bool Changed { get; set; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            frame?.Dispose();
            frame = null;
        }
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        var transform = Transform;
        var workspace = viewport.ViewBounds;
        if (workspace.Width > 0 && workspace.Height > 0)
        {
            var state = g.Save();
            g.SetClip(workspace, CombineMode.Intersect);
            PaintFrame(g, transform.Image, workspace);
            PaintGuides(g, transform, workspace);
            g.Restore(state);
        }
        PaintFooter(g, workspace.Bottom);
        base.OnPaint(e);
    }

    private void PaintFrame(Graphics g, RectangleF bounds, Rectangle workspace)
    {
        if (!bounds.IntersectsWith(workspace)) return;
        using var panel = new SolidBrush(AmbientTheme.Panel);
        g.FillRectangle(panel, bounds);
        if (frame is not null)
        {
            g.InterpolationMode = pixelBlocks ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(frame, bounds, new RectangleF(0, 0, frame.Width, frame.Height), GraphicsUnit.Pixel);
            g.PixelOffsetMode = PixelOffsetMode.Default;
        }
        using var border = new Pen(AmbientTheme.Border);
        Stroke(g, border, bounds);
    }

    private void PaintGuides(Graphics g, MappingTransform transform, Rectangle workspace)
    {
        var line = LogicalToDeviceUnits(1);
        using var shadow = new Pen(Ink, line + 2);
        using var guide = new Pen(Color.FromArgb(210, AmbientTheme.Accent), line);
        using var muted = new Pen(Color.FromArgb(190, AmbientTheme.Muted), line) { DashStyle = DashStyle.Dash };
        foreach (var group in groups)
        {
            if (ReferenceEquals(group, selected)) continue;
            var bounds = PlacementBounds(group, transform);
            if (!bounds.IntersectsWith(workspace)) continue;
            Stroke(g, shadow, bounds);
            Stroke(g, group.Enabled ? guide : muted, bounds);
        }

        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var halo = new SolidBrush(Ink);
        using var led = new SolidBrush(Color.White);
        var radius = LogicalToDeviceUnits(5) / 2f;
        var surround = radius + line;
        foreach (var dot in dots)
        {
            var p = transform.ToScreen(dot.Point);
            var outer = new RectangleF(p.X - surround, p.Y - surround, 2 * surround, 2 * surround);
            if (!outer.IntersectsWith(workspace)) continue;
            g.FillEllipse(halo, outer);
            led.Color = dot.Color;
            g.FillEllipse(led, p.X - radius, p.Y - radius, 2 * radius, 2 * radius);
        }
        g.SmoothingMode = SmoothingMode.None;

        if (selected is null) return;
        var active = PlacementBounds(selected, transform);
        if (active.IsEmpty) return;
        var rail = GripRail(active);
        if (!rail.IntersectsWith(workspace)) return;
        using var outline = new Pen(AmbientTheme.Text, line);
        Stroke(g, shadow, active);
        Stroke(g, outline, active);
        if (rail != active) Stroke(g, muted, rail);

        using var handle = new SolidBrush(AmbientTheme.Text);
        var width = LogicalToDeviceUnits(7);
        foreach (var grip in Grips)
        {
            var p = GripPoint(rail, grip);
            var half = width / 2f;
            g.FillRectangle(halo, p.X - half - line, p.Y - half - line, width + 2 * line, width + 2 * line);
            g.FillRectangle(handle, p.X - half, p.Y - half, width, width);
        }
    }

    private void PaintFooter(Graphics g, int top)
    {
        var pad = LogicalToDeviceUnits(10);
        var label = new Rectangle(pad, top, ClientSize.Width - 2 * pad, ClientSize.Height - top);
        if (label.Width <= 0 || label.Height <= 0) return;
        using var divider = new Pen(AmbientTheme.Border);
        g.DrawLine(divider, 0, top, ClientSize.Width, top);
        var size = viewport.NativeSize;
        var source = size.IsEmpty ? "No source" : $"{size.Width} × {size.Height}";
        var mode = frame is null ? "  ·  No frame" : "";
        TextRenderer.DrawText(g, $"{source}  ·  {viewport.Zoom:P0} of fit{mode}", Font, label, AmbientTheme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static RectangleF PlacementBounds(LightGroup group, MappingTransform transform)
    {
        var bounds = transform.ToScreen(group.Bounds);
        return bounds.Width > 0 && bounds.Height > 0 && float.IsFinite(bounds.Left) && float.IsFinite(bounds.Top) &&
            float.IsFinite(bounds.Right) && float.IsFinite(bounds.Bottom) ? bounds : RectangleF.Empty;
    }

    private int GripHitRadius => LogicalToDeviceUnits(6);

    private RectangleF GripRail(RectangleF bounds)
    {
        // Separate the eight hit targets for narrow groups, including single LEDs on a portrait display.
        var minimum = 4 * (GripHitRadius + 1);
        return RectangleF.Inflate(bounds, MathF.Max(0, (minimum - bounds.Width) / 2),
            MathF.Max(0, (minimum - bounds.Height) / 2));
    }

    private static PointF GripPoint(RectangleF rail, MappingEdges edges) => new(
        (edges & MappingEdges.Left) != 0 ? rail.Left : (edges & MappingEdges.Right) != 0 ? rail.Right : rail.Left + rail.Width / 2,
        (edges & MappingEdges.Top) != 0 ? rail.Top : (edges & MappingEdges.Bottom) != 0 ? rail.Bottom : rail.Top + rail.Height / 2);

    private static void Stroke(Graphics g, Pen pen, RectangleF r) => g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
}

// The bitmap may be a 320 × 200 sampling grid or even smaller after pixel blocking.
// Only the native source size decides the image's shape on screen.
internal sealed class MappingViewport
{
    internal static readonly Size LogicalSize = new(AmbientLayout.CanvasWidth, AmbientLayout.CanvasHeight);
    private static readonly PointF LogicalCenter = new(LogicalSize.Width / 2f, LogicalSize.Height / 2f);
    private PointF center = LogicalCenter;

    internal Rectangle ViewBounds { get; set; }
    internal int FitInset { get; set; }
    internal Size NativeSize { get; set; }
    internal float Zoom { get; private set; } = 1;
    internal PointF ViewCenter => new(ViewBounds.Left + ViewBounds.Width / 2f, ViewBounds.Top + ViewBounds.Height / 2f);

    internal MappingTransform Transform
    {
        get
        {
            var native = NativeSize.Width > 0 && NativeSize.Height > 0 ? NativeSize : LogicalSize;
            var availableWidth = Math.Max(1, ViewBounds.Width - FitInset * 2);
            var availableHeight = Math.Max(1, ViewBounds.Height - FitInset * 2);
            var scale = MathF.Min((float)availableWidth / native.Width, (float)availableHeight / native.Height) * Zoom;
            var width = native.Width * scale;
            var height = native.Height * scale;
            var x = ViewCenter.X - center.X * (width / LogicalSize.Width);
            var y = ViewCenter.Y - center.Y * (height / LogicalSize.Height);
            return new(new(x, y, width, height));
        }
    }

    internal void ZoomAt(PointF anchor, double steps)
    {
        var next = (float)Math.Clamp(Zoom * Math.Pow(1.25, steps), .125, 32);
        if (next == Zoom) return;
        var logical = Transform.ToLogical(anchor);
        Zoom = next;
        var offset = Transform.ToLogicalDelta(new(anchor.X - ViewCenter.X, anchor.Y - ViewCenter.Y));
        center = new(logical.X - offset.X, logical.Y - offset.Y);
    }

    internal void Pan(PointF screenDelta)
    {
        var delta = Transform.ToLogicalDelta(screenDelta);
        center = new(center.X - delta.X, center.Y - delta.Y);
    }

    internal void Fit()
    {
        center = LogicalCenter;
        Zoom = 1;
    }
}

internal readonly record struct MappingTransform(RectangleF Image)
{
    private float ScaleX => Image.Width / AmbientLayout.CanvasWidth;
    private float ScaleY => Image.Height / AmbientLayout.CanvasHeight;

    internal PointF ToScreen(PointF point) => new(Image.X + point.X * ScaleX, Image.Y + point.Y * ScaleY);
    internal RectangleF ToScreen(RectangleF bounds) => new(ToScreen(bounds.Location),
        new(bounds.Width * ScaleX, bounds.Height * ScaleY));
    internal PointF ToLogical(PointF point) => ToLogicalDelta(new(point.X - Image.X, point.Y - Image.Y));
    internal PointF ToLogicalDelta(PointF delta) => new(delta.X / ScaleX, delta.Y / ScaleY);
}

[Flags]
internal enum MappingEdges
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8
}

internal static class MappingPlacement
{
    internal static Position Apply(Position origin, Size cells, MappingEdges edges, PointF delta)
    {
        // These are the editor field bounds; neither axis constrains the other.
        if (edges == MappingEdges.None)
            return origin with
            {
                X = delta.X == 0 ? origin.X : Math.Clamp(origin.X + delta.X, -320, 640),
                Y = delta.Y == 0 ? origin.Y : Math.Clamp(origin.Y + delta.Y, -200, 400)
            };

        var (x, sx) = (origin.X, origin.ScaleX);
        var (y, sy) = (origin.Y, origin.ScaleY);
        if ((edges & (MappingEdges.Left | MappingEdges.Right)) != 0)
            (x, sx) = ResizeAxis(x, sx, cells.Width, delta.X, (edges & MappingEdges.Left) != 0, -320, 640, 640);
        if ((edges & (MappingEdges.Top | MappingEdges.Bottom)) != 0)
            (y, sy) = ResizeAxis(y, sy, cells.Height, delta.Y, (edges & MappingEdges.Top) != 0, -200, 400, 400);
        return origin with { X = x, Y = y, ScaleX = sx, ScaleY = sy };
    }

    private static (float Origin, float Scale) ResizeAxis(float origin, float scale, int cells, float delta,
        bool leading, float minOrigin, float maxOrigin, float maxSize)
    {
        if (delta == 0) return (origin, scale);
        var length = cells * scale;
        if (!leading) return (origin, Math.Clamp(length + delta, 1, maxSize) / cells);

        var fixedEdge = origin + length;
        var min = MathF.Max(minOrigin, fixedEdge - maxSize);
        var max = MathF.Min(maxOrigin, fixedEdge - 1);
        // An imported placement may already be outside the editor's range. Preserve the opposite edge
        // whenever possible; otherwise bring the edited axis into range without touching the other axis.
        var next = min <= max ? Math.Clamp(origin + delta, min, max) : Math.Clamp(origin + delta, minOrigin, maxOrigin);
        return (next, Math.Clamp(fixedEdge - next, 1, maxSize) / cells);
    }
}
