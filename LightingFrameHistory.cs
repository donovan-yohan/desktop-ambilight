using DrawingColor = System.Drawing.Color;

namespace DesktopAmbient;

internal sealed class LightingFrameHistory
{
    private readonly Dictionary<(string Device, string Zone), DrawingColor[]> previous = [];

    internal void Clear() => previous.Clear();
    internal void Remove((string Device, string Zone) key) => previous.Remove(key);

    internal DrawingColor[] Sample(Bitmap source, ZonePlan zone, ColourAdjustments adjustments, float smoothing, bool lampBlackout) =>
        lampBlackout ? Blackout(zone) : Remember(zone, AmbientLayout.Sample(source, zone, adjustments), smoothing);

    internal DrawingColor[] Blackout(ZonePlan zone)
    {
        // Source-requested black is an output override, not a sample to smooth from on resume.
        Clear();
        return Enumerable.Repeat(DrawingColor.Black, zone.Points.Length).ToArray();
    }

    internal DrawingColor[] Remember(ZonePlan zone, DrawingColor[] colors, float smoothing)
    {
        var key = (zone.Device, zone.Zone);
        if (!zone.Blackout && previous.TryGetValue(key, out var prior) && prior.Length == colors.Length)
        {
            byte Mix(byte a, byte b) => (byte)MathF.Round(a * smoothing + b * (1 - smoothing));
            for (var i = 0; i < colors.Length; i++)
                colors[i] = DrawingColor.FromArgb(Mix(prior[i].R, colors[i].R), Mix(prior[i].G, colors[i].G), Mix(prior[i].B, colors[i].B));
        }
        previous[key] = colors;
        return colors;
    }
}
