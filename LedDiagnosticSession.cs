using SdkColor = OpenRGB.NET.Color;

namespace DesktopAmbient;

internal sealed record LedDiagnosticTarget(string Label, int DeviceIndex, int FirstLed, int LedCount)
{
    public override string ToString() => $"{Label}  ·  {LedCount} LED{(LedCount == 1 ? "" : "s")}";
}

internal sealed class LedDiagnosticSession(
    IReadOnlyDictionary<int, SdkColor[]> original,
    Action<IReadOnlyDictionary<int, SdkColor[]>, bool> write)
{
    private sealed record Effect(LedDiagnosticTarget Target, long StartedAt, int? Led, SdkColor Colour);
    private Effect? effect;
    private int phase = -1;
    internal bool Active => !Retired && (effect is not null || RestorePending);
    internal bool Retired { get; private set; }
    internal bool RestorePending { get; private set; }

    internal void Identify(LedDiagnosticTarget target, long now) =>
        Start(target, now, null, new SdkColor(128, 128, 128));

    internal void TestLed(LedDiagnosticTarget target, int wirePosition, SdkColor colour, long now)
    {
        if (wirePosition < 1 || wirePosition > target.LedCount)
            throw new ArgumentOutOfRangeException(nameof(wirePosition));
        Start(target, now, wirePosition - 1, colour);
    }

    private void Start(LedDiagnosticTarget target, long now, int? led, SdkColor colour)
    {
        if (Retired) return;
        if (RestorePending) throw new InvalidOperationException("Restore the previous colours before starting another test.");
        if (!original.TryGetValue(target.DeviceIndex, out var frame) || target.FirstLed < 0 ||
            target.LedCount < 1 || target.LedCount > frame.Length - target.FirstLed)
            throw new ArgumentOutOfRangeException(nameof(target));
        effect = new(target, now, led, colour);
        phase = -1;
        Tick(now);
    }

    internal void Tick(long now)
    {
        if (Retired || effect is not { } active) return;
        var elapsed = Math.Max(0, now - active.StartedAt);
        var identify = active.Led is null;
        if (elapsed >= (identify ? 3000 : 10_000))
        {
            Stop();
            return;
        }
        // A quarter-second pulse at each whole second. Skip any phase already sent.
        var next = identify ? (int)(elapsed / 1000) * 2 + (elapsed % 1000 < 250 ? 0 : 1) : 0;
        if (phase == next) return;
        var frame = original.ToDictionary(entry => entry.Key, entry => new SdkColor[entry.Value.Length]);
        if (next % 2 == 0)
            frame[active.Target.DeviceIndex].AsSpan(active.Target.FirstLed + (active.Led ?? 0),
                identify ? active.Target.LedCount : 1).Fill(active.Colour);
        write(frame, false);
        phase = next;
    }

    internal void Stop()
    {
        if (!Active) return;
        effect = null;
        phase = -1;
        RestorePending = true;
        write(original, true);
        RestorePending = false;
    }

    internal void RestoreAndRetire()
    {
        try { Stop(); }
        finally { Retired = true; }
    }
}
