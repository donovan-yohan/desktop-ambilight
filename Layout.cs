using Microsoft.Win32;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DrawingColor = System.Drawing.Color;

namespace DesktopAmbient;

public sealed record Position(float X, float Y, float ScaleX, float ScaleY, float Brightness = 100, int QuarterTurns = 0);
public sealed record SamplePoint(float X, float Y);
public sealed class LightGroup
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Device { get; set; } = "X870E AORUS PRO ICE";
    public string Zone { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public SamplePoint[] Points { get; set; } = [];
    public int[] WireMap { get; set; } = [];
    public Position? Position { get; set; }
    public bool Enabled { get; set; } = true;
    public override string ToString() => Name + (Position is null ? "  [place me]" : "");
    public RectangleF Bounds => Position is { } p ? new(p.X, p.Y, Width * p.ScaleX, Height * p.ScaleY) : RectangleF.Empty;
}
public sealed record ZonePlan(string Device, string Zone, SamplePoint?[] Points, float[] Brightness, bool Blackout = false);
public readonly record struct RamColourBalance(int Red, int Green, int Blue)
{
    public static RamColourBalance Neutral => new(100, 100, 100);
    internal bool IsValid(int maximum) => Red >= 0 && Red <= maximum &&
        Green >= 0 && Green <= maximum && Blue >= 0 && Blue <= maximum;
    internal DrawingColor Apply(DrawingColor color) => DrawingColor.FromArgb(
        Scale(color.R, Red), Scale(color.G, Green), Scale(color.B, Blue));

    internal DrawingColor ApplyWithHeadroom(DrawingColor color)
    {
        var red = color.R * Red;
        var green = color.G * Green;
        var blue = color.B * Blue;
        var peak = Math.Max(byte.MaxValue * 100, Math.Max(red, Math.Max(green, blue)));
        return DrawingColor.FromArgb(ScaleToByte(red), ScaleToByte(green), ScaleToByte(blue));

        int ScaleToByte(int value) => (value * byte.MaxValue + peak / 2) / peak;
    }

    private static int Scale(byte channel, int gain) => Math.Min(255, (channel * gain + 50) / 100);
}

public readonly record struct RamCalibration(RamColourBalance Colour, RamColourBalance White)
{
    internal bool IsNeutral => Colour == RamColourBalance.Neutral && White == RamColourBalance.Neutral;

    internal DrawingColor Apply(DrawingColor color)
    {
        var adjusted = Colour.Apply(color);
        var max = Math.Max(color.R, Math.Max(color.G, color.B));
        if (max == 0) return adjusted;
        var min = Math.Min(color.R, Math.Min(color.G, color.B));
        // Fade the white balance out as colours become more saturated.
        var whiteWeight = 1f - (max - min) / (max * .30f);
        if (whiteWeight <= 0) return adjusted;

        var neutral = White.ApplyWithHeadroom(color);
        return DrawingColor.FromArgb(
            Blend(adjusted.R, neutral.R, whiteWeight),
            Blend(adjusted.G, neutral.G, whiteWeight),
            Blend(adjusted.B, neutral.B, whiteWeight));
    }

    private static int Blend(byte colour, byte white, float whiteWeight) =>
        (int)MathF.Round(colour + (white - colour) * whiteWeight);
}

public readonly record struct ColourAdjustments(float Brightness, float Saturation, float Lift,
    float Contrast = 1, float Vibrance = 0, int HueShiftDegrees = 0)
{
    internal DrawingColor Apply(byte red, byte green, byte blue, float lightBrightness = 1)
    {
        float low = Math.Min(red, Math.Min(green, blue));
        float high = Math.Max(red, Math.Max(green, blue));
        var range = high - low;
        float r = red, g = green, b = blue;
        if (HueShiftDegrees != 0 && range > 0)
        {
            // Rotate the HSV hue (in sixth-turns) without changing the RGB minimum or maximum.
            var hue = high == red ? (g - b) / range
                : high == green ? 2 + (b - r) / range : 4 + (r - g) / range;
            hue += (HueShiftDegrees % 360) / 60f;
            hue %= 6f;
            if (hue < 0) hue += 6f;
            var sector = (int)hue;
            var fraction = hue - sector;
            var rising = low + range * fraction;
            var falling = high - range * fraction;
            (r, g, b) = sector switch
            {
                1 => (falling, high, low), 2 => (low, high, rising), 3 => (low, falling, high),
                4 => (rising, low, high), 5 => (high, low, falling), _ => (high, rising, low)
            };
        }
        var gray = .2126f * r + .7152f * g + .0722f * b;
        var saturation = Saturation * (1 + Vibrance * (1 - range / 255f));
        var settings = this;
        byte Channel(float value)
        {
            var saturated = gray + (value - gray) * saturation;
            var contrasted = 127.5f + (saturated - 127.5f) * settings.Contrast;
            return (byte)Math.Clamp(MathF.Round(contrasted * settings.Brightness * lightBrightness * settings.Lift), 0, 255);
        }
        return DrawingColor.FromArgb(Channel(r), Channel(g), Channel(b));
    }
}
public sealed class AmbientLayout
{
    public List<LightGroup> Groups { get; set; } = [];
    public string? Monitor { get; set; }
    public string? MonitorHardwareId { get; set; }
    public bool UseCornerLampFeed { get; set; }
    public WindowSourceIdentity? WindowSource { get; set; }
    public int Brightness { get; set; } = 100;
    public int Saturation { get; set; } = 61;
    public int Lift { get; set; } = 29;
    public int Contrast { get; set; }
    public int Vibrance { get; set; }
    public int HueShiftDegrees { get; set; }
    public int PixelBlockSize { get; set; } = 1;
    public int Smoothing { get; set; } = 50;
    public int CaptureFps { get; set; } = 10;
    public RamColourBalance RamBalance { get; set; } = RamColourBalance.Neutral;
    public RamColourBalance? RamWhiteBalance { get; set; }
    public bool StartLightsOnOpen { get; set; }
    public bool StartInTrayAtLogin { get; set; }
    public bool TurnOffLightsOnShutdown { get; set; }
    public List<string> Notes { get; set; } = [];
    public const int CanvasWidth = 320, CanvasHeight = 200;
    // Exact divisors of both capture dimensions keep every preview block the same size.
    internal static readonly int[] PixelBlockSizes = [1, 2, 4, 5, 8, 10, 20, 40];
    private const string RegistryRoot = @"Software\WhirlwindFX\SignalRgb";

    internal ColourAdjustments Adjustments => new(
        Brightness / 100f, 1 + Saturation / 100f, 1 + Lift / 100f,
        1 + Contrast / 100f, Vibrance / 100f, HueShiftDegrees);
    internal RamCalibration RamCalibration => new(RamBalance, RamWhiteBalance ?? RamBalance);

    public static AmbientLayout Load(string path) => File.Exists(path) ? LoadSnapshot(path) : Import();

    internal static AmbientLayout LoadSnapshot(string path)
    {
        var value = JsonSerializer.Deserialize<AmbientLayout>(File.ReadAllText(path)) ?? throw new InvalidDataException("Layout file is empty.");
        value.Validate();
        return value;
    }

    private void ImportRamPlacements()
    {
        using var layouts = Registry.CurrentUser.OpenSubKey(RegistryRoot + @"\layouts");
        using var saved = layouts?.OpenSubKey(layouts.GetValue("currentLayout")?.ToString() ?? "default");
        foreach (var address in new[] { 0x71, 0x73 })
        {
            var id = $"I2CBUS:{address}";
            if (Groups.Any(group => group.Id == id)) continue;
            var position = DecodePlacement(saved?.GetValue(id));
            if (position is null) continue;
            Groups.Add(new LightGroup {
                Id = id, Name = $"RAM · 0x{address:X2}", Device = id, Zone = "RAM",
                Width = 1, Height = 1, Points = [new(0, 0)], WireMap = [0], Position = position
            });
        }
        Notes.RemoveAll(note => note.StartsWith("RAM is unavailable", StringComparison.Ordinal));
    }
    public void Save(string path)
    {
        Validate();
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
    public void Validate()
    {
        if (Monitor is not null && !ValidSourceField(Monitor, 128) ||
            MonitorHardwareId is not null && !ValidSourceField(MonitorHardwareId, 4096))
            throw new InvalidDataException("Invalid display identity.");
        if (WindowSource is { } window && (UseCornerLampFeed || !ValidSourceField(window.Executable, 32767) ||
            !Path.IsPathFullyQualified(window.Executable) || !ValidSourceField(window.WindowClass, 256) ||
            !ValidSourceField(window.Title, 32767)))
            throw new InvalidDataException("A window source needs one full executable path, window class, and exact title, without the app-feed option.");
        if (Groups is null || Notes is null) throw new InvalidDataException("Groups and Notes cannot be null.");
        foreach (var group in Groups)
        {
            if (group is null || group.Points is null || group.WireMap is null)
                throw new InvalidDataException("Light groups must have points and a wire map.");
            if (group.Width < 1 || group.Height < 1 || group.Points.Length == 0 || group.Points.Length != group.WireMap.Length ||
                !group.WireMap.Order().SequenceEqual(Enumerable.Range(0, group.Points.Length)) ||
                group.Points.Any(p => p is null || !float.IsFinite(p.X) || !float.IsFinite(p.Y)))
                throw new InvalidDataException($"Invalid LED geometry for {group.Name}.");
            if (group.Position is { } p && (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.ScaleX) || !float.IsFinite(p.ScaleY) || p.ScaleX <= 0 || p.ScaleY <= 0 || p.Brightness is < 0 or > 100 || p.QuarterTurns is < 0 or > 3))
                throw new InvalidDataException($"Invalid placement for {group.Name}.");
        }
        if (Brightness is < 0 or > 200 || Saturation is < -100 or > 100 || Lift is < 0 or > 100 ||
            Contrast is < -100 or > 100 || Vibrance is < -100 or > 100 ||
            HueShiftDegrees is < -180 or > 180 || Smoothing is < 0 or > 95)
            throw new InvalidDataException("Colour settings are out of range.");
        if (!PixelBlockSizes.Contains(PixelBlockSize)) throw new InvalidDataException("Unsupported pixel block size.");
        if (CaptureFps is < 1 or > 30) throw new InvalidDataException("Capture FPS must be between 1 and 30.");
        if (!RamBalance.IsValid(200) || (RamWhiteBalance is { } whiteBalance && !whiteBalance.IsValid(300)))
            throw new InvalidDataException("RAM gains must be between 0% and 200% for colour, or 0% and 300% for white and gray.");
    }
    private static bool ValidSourceField(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Contains('\0');

    public static Position? DecodePlacement(object? raw)
    {
        if (raw is not byte[] bytes) return null;
        var text = Encoding.Unicode.GetString(bytes);
        var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
        if (start < 0 || end < start) return null;
        using var document = JsonDocument.Parse(text[start..(end + 1)]);
        var item = document.RootElement;
        if (item.GetProperty("rotation").GetSingle() != 0 || item.GetProperty("flipped").GetBoolean()) return null;
        var scale = item.GetProperty("scale");
        return new(item.GetProperty("x").GetSingle(), item.GetProperty("y").GetSingle(), scale.GetProperty("x").GetSingle(), scale.GetProperty("y").GetSingle(), item.GetProperty("brightness").GetSingle());
    }
    public static AmbientLayout Import()
    {
        using var root = Registry.CurrentUser.OpenSubKey(RegistryRoot) ?? throw new InvalidOperationException("No saved SignalRGB settings found.");
        using var layouts = root.OpenSubKey("layouts")!;
        using var saved = layouts.OpenSubKey(layouts.GetValue("currentLayout")?.ToString() ?? "default")!;
        using var devices = root.OpenSubKey("devices")!;
        var boardId = devices.GetSubKeyNames().Single(id => id.StartsWith("048d:5711:", StringComparison.OrdinalIgnoreCase));
        using var board = devices.OpenSubKey(boardId)!;
        var result = new AmbientLayout();
        for (var channel = 1; channel <= 3; channel++)
        {
            using var chain = JsonDocument.Parse(board.GetValue($"5v ARGB Header {channel}")?.ToString() ?? "[]");
            foreach (var item in chain.RootElement.EnumerateArray())
            {
                var id = item.GetProperty("ComponentId").GetString()!;
                result.Groups.Add(new LightGroup {
                    Id = id, Name = item.GetProperty("DisplayName").GetString()!, Zone = $"ARGB_V2_{channel}",
                    Width = item.GetProperty("Width").GetInt32(), Height = item.GetProperty("Height").GetInt32(),
                    Points = item.GetProperty("LedCoordinates").EnumerateArray().Select(p => new SamplePoint(p[0].GetSingle(), p[1].GetSingle())).ToArray(),
                    WireMap = item.GetProperty("LedMapping").EnumerateArray().Select(p => p.GetInt32()).ToArray(),
                    Position = DecodePlacement(saved.GetValue(id))
                });
            }
        }
        foreach (var (source, target, count) in new[] { ("Back IO", "I/O Cover", 8), ("South Bridge", "Chipset Accent", 4), ("12v Header Bottom", "LED_C", 1) })
            result.Groups.Add(new LightGroup {
                Id = boardId + ":" + source, Name = source, Zone = target, Width = 3, Height = 3,
                Points = Enumerable.Repeat(new SamplePoint(1, 1), count).ToArray(), WireMap = Enumerable.Range(0, count).ToArray(),
                Position = DecodePlacement(saved.GetValue(boardId + ":" + source))
            });
        for (var zone = 1; zone <= 5; zone++) result.Groups.Add(new LightGroup {
            Id = "gpu:" + zone, Name = "GPU light " + zone, Device = "Gigabyte AORUS GeForce RTX 5090 MASTER ICE", Zone = "GPU zone " + zone,
            Width = 3, Height = 3, Points = [new(1, 1)], WireMap = [0]
        });
        result.ImportRamPlacements();
        result.Notes.Add("Imported geometry uses LED cell centres. Colours approximate Screen Ambience, including saved saturation and brightness.");
        using var effect = root.OpenSubKey(@"effects\Screen Ambience.html");
        result.Saturation = Convert.ToInt32(effect?.GetValue("saturation") ?? 61);
        result.Lift = Convert.ToInt32(effect?.GetValue("brightness") ?? 29);
        result.Contrast = Math.Clamp(Convert.ToInt32(effect?.GetValue("contrast") ?? 0), -100, 100);
        result.Validate();
        return result;
    }
    public (List<ZonePlan> Plans, List<string> Excluded) Compile()
    {
        var plans = new List<ZonePlan>(); var excluded = new List<string>();
        foreach (var zone in Groups.GroupBy(g => (g.Device, g.Zone)))
        {
            if (zone.Any(g => !g.Enabled))
            {
                var count = zone.Sum(g => g.Points.Length);
                plans.Add(new(zone.Key.Device, zone.Key.Zone, new SamplePoint?[count], new float[count], Blackout: true));
                continue;
            }
            if (zone.All(g => g.Position is null))
            {
                excluded.Add(zone.Key.Zone + ": needs placement");
                continue;
            }
            var points = new List<SamplePoint?>();
            var brightness = new List<float>();
            foreach (var group in zone)
            {
                var wirePoints = new SamplePoint?[group.Points.Length];
                if (group.Position is not { } p)
                {
                    points.AddRange(wirePoints);
                    brightness.AddRange(Enumerable.Repeat(0f, wirePoints.Length));
                    continue;
                }
                for (var i = 0; i < group.Points.Length; i++)
                {
                    var point = group.Points[i];
                    if (p.QuarterTurns == 0)
                    {
                        wirePoints[group.WireMap[i]] = new(p.X + (point.X + 0.5f) * p.ScaleX, p.Y + (point.Y + 0.5f) * p.ScaleY);
                        continue;
                    }
                    var u = (point.X + 0.5f) / group.Width;
                    var v = (point.Y + 0.5f) / group.Height;
                    var (rotatedX, rotatedY) = p.QuarterTurns switch
                    {
                        1 => (1 - v, u),
                        2 => (1 - u, 1 - v),
                        _ => (v, 1 - u)
                    };
                    wirePoints[group.WireMap[i]] = new(p.X + rotatedX * group.Width * p.ScaleX,
                        p.Y + rotatedY * group.Height * p.ScaleY);
                }
                points.AddRange(wirePoints);
                brightness.AddRange(Enumerable.Repeat(p.Brightness / 100, wirePoints.Length));
            }
            plans.Add(new(zone.Key.Device, zone.Key.Zone, points.ToArray(), brightness.ToArray()));
        }
        return (plans, excluded);
    }
    public static DrawingColor[] Sample(Bitmap frame, ZonePlan zone) => Sample(frame, zone, new ColourAdjustments(1, 1, 1));

    public static DrawingColor[] Sample(Bitmap frame, ZonePlan zone, ColourAdjustments settings)
    {
        var result = new DrawingColor[zone.Points.Length];
        for (var i = 0; i < result.Length; i++)
        {
            if (zone.Points[i] is not { } p)
            {
                result[i] = DrawingColor.Black;
                continue;
            }
            var x = Math.Clamp((int)(p.X * frame.Width / CanvasWidth), 0, frame.Width - 1);
            var y = Math.Clamp((int)(p.Y * frame.Height / CanvasHeight), 0, frame.Height - 1);
            var color = frame.GetPixel(x, y);
            result[i] = settings.Apply(color.R, color.G, color.B, zone.Brightness[i]);
        }
        return result;
    }

    internal static Bitmap AveragePixelBlocks(Bitmap frame, int size)
    {
        var reduced = new Bitmap(frame.Width / size, frame.Height / size, PixelFormat.Format32bppArgb);
        try
        {
            var source = frame.LockBits(new Rectangle(0, 0, frame.Width, frame.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { WriteAveragedBlocks(source, reduced, size); }
            finally { frame.UnlockBits(source); }
            return reduced;
        }
        catch
        {
            reduced.Dispose();
            throw;
        }
    }

    private static void WriteAveragedBlocks(BitmapData source, Bitmap reduced, int size)
    {
        var band = new int[source.Width * size];
        var row = new int[reduced.Width];
        var area = size * size;
        var destination = reduced.LockBits(new Rectangle(0, 0, reduced.Width, reduced.Height),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < reduced.Height; y++)
            {
                for (var dy = 0; dy < size; dy++)
                    Marshal.Copy(source.Scan0 + (y * size + dy) * source.Stride, band, dy * source.Width, source.Width);
                for (var x = 0; x < reduced.Width; x++)
                {
                    int red = 0, green = 0, blue = 0;
                    for (var dy = 0; dy < size; dy++)
                    {
                        var start = dy * source.Width + x * size;
                        for (var i = start; i < start + size; i++)
                        {
                            var pixel = band[i];
                            red += (pixel >> 16) & 255;
                            green += (pixel >> 8) & 255;
                            blue += pixel & 255;
                        }
                    }
                    row[x] = DrawingColor.FromArgb((red + area / 2) / area,
                        (green + area / 2) / area, (blue + area / 2) / area).ToArgb();
                }
                Marshal.Copy(row, 0, destination.Scan0 + y * destination.Stride, row.Length);
            }
        }
        finally { reduced.UnlockBits(destination); }
    }

    internal static void ApplyPreviewColours(Bitmap frame, ColourAdjustments settings)
    {
        var row = new byte[frame.Width * 4];
        var bitmap = frame.LockBits(new Rectangle(0, 0, frame.Width, frame.Height),
            ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < frame.Height; y++)
            {
                var address = bitmap.Scan0 + y * bitmap.Stride;
                Marshal.Copy(address, row, 0, row.Length);
                for (var offset = 0; offset < row.Length; offset += 4)
                {
                    var color = settings.Apply(row[offset + 2], row[offset + 1], row[offset]);
                    row[offset] = color.B;
                    row[offset + 1] = color.G;
                    row[offset + 2] = color.R;
                    row[offset + 3] = 255;
                }
                Marshal.Copy(row, 0, address, row.Length);
            }
        }
        finally { frame.UnlockBits(bitmap); }
    }

}
