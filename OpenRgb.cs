using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Principal;
using OpenRGB.NET;
using SdkColor = OpenRGB.NET.Color;
using DrawingColor = System.Drawing.Color;

namespace DesktopAmbient;

public sealed class OpenRgbOutput : IDisposable
{
    private const int Port = 6743;
    private readonly OpenRgbClient client;
    private readonly Process? ownedServer;
    private readonly record struct Binding(int DeviceIndex, int ZoneIndex, int Count, string Identity, int Offset);
    private Dictionary<(string Device, string Zone), Binding> bindings = [];
    private Dictionary<int, SdkColor[]> deviceFrames = [];
    private readonly HashSet<int> dirtyDeviceFrames = [];
    private readonly Dictionary<(string Device, string Zone), SdkColor[]> lastZoneFrames = [];
    private Dictionary<(string Device, string Zone), bool[]> masterCoverage = [];
    public Device[] Devices { get; private set; }
    internal bool HasBoundZones => bindings.Count != 0;
    internal bool MasterOutputSuspended { get; private set; }

    internal OpenRgbOutput(OpenRgbClient client, Process? ownedServer, bool diagnosticsOnly)
    {
        this.client = client; this.ownedServer = ownedServer;
        Devices = client.GetAllControllerData();
        if (diagnosticsOnly && Devices.Length == 0)
            throw new InvalidOperationException("OpenRGB has not detected any lights yet.");
        if (!diagnosticsOnly && !Devices.Any(device => device.Name == "X870E AORUS PRO ICE"))
            throw new InvalidOperationException("OpenRGB is still looking for the motherboard.");
    }
    public static string? CompetingWriter()
    {
        foreach (var name in new[] { "SignalRgb", "GCC", "RGBFusion", "ControlCenter" })
        {
            var processes = Process.GetProcessesByName(name);
            var present = processes.Length > 0;
            foreach (var process in processes) process.Dispose();
            if (present) return name;
        }
        return null;
    }
    public static OpenRgbOutput Connect(string root, bool diagnosticsOnly = false)
    {
        if (CompetingWriter() is { } conflict) throw new InvalidOperationException($"Close {conflict} before starting lights.");
        Process? server = null;
        try
        {
            using var socket = new TcpClient();
            if (!socket.ConnectAsync("127.0.0.1", Port).Wait(200)) throw new SocketException();
        }
        catch (Exception error) when (error is SocketException or AggregateException)
        {
            var executable = Path.Combine(root, "vendor", "OpenRGB", "OpenRGB Windows 64-bit", "OpenRGB.exe");
            var config = Path.Combine(root, "vendor", "openrgb-config");
            if (!File.Exists(executable)) throw new FileNotFoundException("Portable OpenRGB is missing.", executable);
            Directory.CreateDirectory(config);
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(executable)! };
            foreach (var argument in new[] { "--server", "--server-host", "127.0.0.1", "--server-port", Port.ToString(), "--noautoconnect", "--config", config }) start.ArgumentList.Add(argument);
            server = Process.Start(start) ?? throw new InvalidOperationException("Could not start OpenRGB.");
        }
        Exception? last = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            OpenRgbClient? connection = null;
            try
            {
                connection = new OpenRgbClient("127.0.0.1", Port, "Desktop Ambient", true, 2000);
                var output = new OpenRgbOutput(connection, server, diagnosticsOnly);
                if (!diagnosticsOnly && IsElevated() && attempt < 20 &&
                    !output.Devices.Any(device => device.Name == "ENE DRAM"))
                    throw new InvalidOperationException("OpenRGB is still looking for RAM.");
                return output;
            }
            catch (Exception error) { connection?.Dispose(); last = error; Thread.Sleep(150); }
        }
        if (server is { HasExited: false }) server.Kill();
        server?.Dispose();
        throw new InvalidOperationException($"Could not connect to OpenRGB. {last?.Message}", last);
    }

    internal static OpenRgbOutput ReadExistingDiagnostics()
    {
        var connection = new OpenRgbClient("127.0.0.1", Port, "Desktop Ambient read-only inventory", true, 1000);
        try { return new OpenRgbOutput(connection, null, diagnosticsOnly: true); }
        catch { connection.Dispose(); throw; }
    }

    private static string Identity(Device device) => string.Join('|', device.Name, device.Serial, device.Location);
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private Device? FindDevice(string name)
    {
        if (!name.StartsWith("I2CBUS:", StringComparison.Ordinal))
            return Devices.SingleOrDefault(device => device.Name == name);
        if (!int.TryParse(name.AsSpan("I2CBUS:".Length), out var address)) return null;
        var matches = Devices.Where(device => device.Name == "ENE DRAM" &&
            device.Location.EndsWith($", address 0x{address:X2}", StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public int ConfigureRam(AmbientLayout layout)
    {
        var detected = 0;
        foreach (var group in layout.Groups.Where(group => group.Zone == "RAM"))
        {
            var device = FindDevice(group.Device);
            if (device?.Zones is not [var zone] || zone.LedCount == 0 ||
                !device.Modes.Any(mode => mode.Name == "Direct")) continue;
            var ledCount = checked((int)zone.LedCount);
            group.Height = ledCount;
            group.Points = Enumerable.Range(0, ledCount).Select(index => new SamplePoint(0, ledCount - 1 - index)).ToArray();
            group.WireMap = Enumerable.Range(0, ledCount).ToArray();
            detected++;
        }
        return detected;
    }

    public List<ZonePlan> Bind(IReadOnlyList<ZonePlan> plans, bool preserveModes = false)
    {
        var activeDevices = preserveModes ? bindings.Values.Select(binding => binding.Identity).ToHashSet() : [];
        if (MasterOutputSuspended) activeDevices.IntersectWith(Devices.Where(IsDiagnosticDevice).Select(Identity));
        // A failed resize/discovery/mode check must not erase the last committed output scope.
        var nextBindings = new Dictionary<(string Device, string Zone), Binding>();
        var nextCoverage = new Dictionary<(string Device, string Zone), bool[]>();
        var nextFrames = new Dictionary<int, SdkColor[]>();
        var bound = new List<ZonePlan>();
        foreach (var plan in plans)
        {
            var device = FindDevice(plan.Device);
            if (plan.Zone == "RAM" && (device?.Zones is not [var ramZone] || ramZone.LedCount != plan.Points.Length ||
                !device.Modes.Any(mode => mode.Name == "Direct"))) continue;
            if (device is null && plan.Blackout) continue;
            if (device is null) throw new InvalidOperationException($"Device not detected: {plan.Device}.");
            var zone = plan.Zone == "RAM" ? device.Zones[0] : device.Zones.SingleOrDefault(z => z.Name == plan.Zone);
            if (zone is null && plan.Blackout) continue;
            if (zone is null) throw new InvalidOperationException($"Zone not detected: {plan.Zone}.");
            var count = plan.Points.Length;
            if (plan.Blackout && zone.LedCount > 0 && zone.LedCount != count)
                count = checked((int)zone.LedCount);
            if (zone.LedCount != count)
            {
                if (count < zone.LedsMin || count > zone.LedsMax)
                {
                    if (plan.Blackout) continue;
                    throw new InvalidOperationException($"{plan.Zone} does not support {count} LEDs.");
                }
                client.ResizeZone(device.Index, zone.Index, count);
                Devices = client.GetAllControllerData();
                device = Devices.Single(d => d.Name == plan.Device);
                zone = device.Zones.Single(z => z.Name == plan.Zone);
            }
            if (zone.LedCount != count) throw new InvalidOperationException($"{plan.Zone} resize was not accepted.");
            bound.Add(count == plan.Points.Length ? plan : plan with { Points = new SamplePoint?[count], Brightness = new float[count] });
        }
        if (bound.Count == 0) return bound;
        foreach (var plan in bound)
        {
            // Later header resizes can shift the LED offsets of already processed zones.
            var device = FindDevice(plan.Device)!;
            var zone = plan.Zone == "RAM" ? device.Zones[0] : device.Zones.Single(z => z.Name == plan.Zone);
            var offset = device.Zones.TakeWhile(candidate => candidate.Index != zone.Index).Sum(candidate => checked((int)candidate.LedCount));
            nextBindings.Add((plan.Device, plan.Zone), new(device.Index, zone.Index, plan.Points.Length, Identity(device), offset));
            nextCoverage.Add((plan.Device, plan.Zone), plan.Points.Select(point => plan.Blackout || point is not null).ToArray());
        }
        foreach (var device in Devices.Where(device => nextBindings.Values.Any(binding => binding.DeviceIndex == device.Index)))
        {
            // The motherboard driver applies all onboard LED changes together for a device update.
            if (device.Name is not ("X870E AORUS PRO ICE" or "ENE DRAM" or "Gigabyte AORUS GeForce RTX 5090 MASTER ICE")) continue;
            nextFrames.Add(device.Index, device.Colors.ToArray());
        }
        foreach (var (index, identity) in nextBindings.Values.Select(b => (b.DeviceIndex, b.Identity)).Distinct())
            if (!activeDevices.Contains(identity)) client.SetCustomMode(index);
        ValidateInventory(nextBindings);
        bindings = nextBindings;
        masterCoverage = nextCoverage;
        deviceFrames = nextFrames;
        dirtyDeviceFrames.Clear();
        dirtyDeviceFrames.UnionWith(deviceFrames.Keys);
        lastZoneFrames.Clear();
        return bound;
    }
    internal (List<ZonePlan>? Plans, string? Rejection) BindOrHold(IReadOnlyList<ZonePlan> plans, bool preserveModes)
    {
        try
        {
            var next = Bind(plans, preserveModes);
            if (next.Count == 0) throw new InvalidOperationException("No configured lights were detected.");
            return (next, null);
        }
        catch (Exception error) when (HasBoundZones)
        {
            // Keep the committed scope for an explicit, revalidated Off. Do not send normal frames
            // or diagnostics against obsolete offsets if this attempt partially changed hardware.
            MasterOutputSuspended = true;
            return (null, error.Message);
        }
    }

    public void ValidateInventory() => ValidateInventory(bindings);

    private void ValidateInventory(Dictionary<(string Device, string Zone), Binding> targets)
    {
        var current = client.GetAllControllerData();
        foreach (var binding in targets)
        {
            var b = binding.Value;
            var device = current.SingleOrDefault(d => d.Index == b.DeviceIndex && Identity(d) == b.Identity);
            if (device is null || !device.Zones.Any(z => z.Index == b.ZoneIndex &&
                (binding.Key.Zone == "RAM" || z.Name == binding.Key.Zone) && z.LedCount == b.Count))
                throw new InvalidOperationException("Lighting devices changed. Stop and start again to reconnect.");
        }
    }

    internal (List<LedDiagnosticTarget> Targets, int Skipped, LedDiagnosticSession Session) PrepareDiagnostics(AmbientLayout layout)
    {
        if (MasterOutputSuspended) throw new InvalidOperationException("Turn on lights before starting a lighting test.");
        var detected = client.GetAllControllerData();
        var eligible = detected.Where(IsDiagnosticDevice).ToDictionary(device => device.Index);
        var targets = new List<LedDiagnosticTarget>();
        foreach (var device in eligible.Values)
        {
            var uniqueName = detected.Count(candidate => candidate.Name == device.Name) == 1;
            var name = uniqueName ? device.Name : $"{device.Name}  (#{device.Index + 1})";
            targets.Add(new(name + " / All LEDs", device.Index, 0, device.Leds.Length));
            if (device.Zones.Sum(zone => (long)zone.LedCount) != device.Leds.Length) continue;
            var offset = 0;
            foreach (var zone in device.Zones)
            {
                var count = checked((int)zone.LedCount);
                if (count == 0) continue;
                if (count != device.Leds.Length)
                    targets.Add(new($"{name} / {zone.Name}", device.Index, offset, count));
                var parts = layout.Groups.Where(group => group.Device == device.Name && group.Zone == zone.Name).ToArray();
                if (uniqueName && parts.Length > 1 && parts.Sum(group => group.Points.Length) == count)
                {
                    var partOffset = offset;
                    for (var i = 0; i < parts.Length; i++)
                    {
                        var part = parts[i];
                        targets.Add(new($"{zone.Name} / {part.Name} ({i + 1})", device.Index, partOffset, part.Points.Length));
                        partOffset += part.Points.Length;
                    }
                }
                offset += count;
            }
        }

        var original = eligible.ToDictionary(entry => entry.Key, entry => entry.Value.Colors.ToArray());
        var touched = new HashSet<int>();
        return (targets, detected.Length - eligible.Count, new LedDiagnosticSession(original, Write));

        static bool Matches(Device? found, Device expected) => found is not null && IsDiagnosticDevice(found) &&
            found.Index == expected.Index && Identity(found) == Identity(expected) &&
            found.ActiveModeIndex == expected.ActiveModeIndex && found.Leds.Length == expected.Leds.Length &&
            found.Zones.Select(z => (z.Name, z.LedCount)).SequenceEqual(expected.Zones.Select(z => (z.Name, z.LedCount))) &&
            found.Leds.Select(l => l.Name).SequenceEqual(expected.Leds.Select(l => l.Name));

        void Write(IReadOnlyDictionary<int, SdkColor[]> frame, bool restoring)
        {
            if (MasterOutputSuspended) throw new InvalidOperationException("The lighting test no longer owns output.");
            if (restoring && touched.Count == 0) return;
            if (CompetingWriter() is { } conflict)
                throw new InvalidOperationException($"{conflict} is active. Diagnostics will not write over another RGB app.");
            var current = client.GetAllControllerData().ToDictionary(device => device.Index);
            var required = restoring ? touched.ToArray() : eligible.Keys.ToArray();
            var safe = required.Where(index => Matches(current.GetValueOrDefault(index), eligible[index])).ToArray();
            if (!restoring && safe.Length != required.Length)
                throw new InvalidOperationException("Lighting inventory or mode changed. Reopen diagnostics to refresh the list.");
            foreach (var index in safe)
            {
                if (!restoring) touched.Add(index);
                client.UpdateLeds(index, frame[index]);
            }
            if (!restoring) return;
            var after = client.GetAllControllerData().ToDictionary(device => device.Index);
            foreach (var index in safe)
                if (Matches(after.GetValueOrDefault(index), eligible[index]) && after[index].Colors.SequenceEqual(frame[index]))
                    touched.Remove(index);
            if (touched.Count != 0)
                throw new InvalidOperationException("Could not confirm all previous colours in OpenRGB.");
        }
    }

    private static bool IsDiagnosticDevice(Device device) => device.Leds.Length > 0 &&
        device.Colors.Length == device.Leds.Length && device.ActiveModeIndex >= 0 && device.ActiveModeIndex < device.Modes.Length &&
        (device.ActiveMode.Name is "Direct" or "Custom") && device.ActiveMode.ColorMode == ColorMode.PerLed;

    internal void RefreshAfterMasterOff() => Devices = client.GetAllControllerData();
    internal void ResumeMasterOutput() => MasterOutputSuspended = false;

    internal void BlackoutForMasterOff()
    {
        MasterOutputSuspended = true;
        if (!HasBoundZones) return; // Never discover, bind, resize or switch modes just to turn lights off.
        if (CompetingWriter() is { } conflict)
            throw new InvalidOperationException($"{conflict} is active. Desktop Ambient will not write over another RGB app.");
        var deadline = Environment.TickCount64 + 2500;
        CheckDeadline();
        var current = client.GetAllControllerData().ToDictionary(d => d.Index);
        var writes = masterCoverage.Where(entry => entry.Value.Contains(true)).Select(entry =>
        {
            var bound = bindings[entry.Key];
            var device = current.GetValueOrDefault(bound.DeviceIndex);
            if (!Matches(device, entry.Key))
                throw new InvalidOperationException("Lighting inventory or mode changed. Start lights again to reconnect.");
            return (entry.Key, bound.DeviceIndex, bound.ZoneIndex, bound.Offset, Coverage: entry.Value);
        }).ToArray(); // Check every target before writing any.
        // Controller-data reads drain prior SDK requests for each controller. That matters for single-LED
        // updates, which OpenRGB 1.1 handles inline rather than enqueuing behind full-device requests.
        foreach (var write in writes)
        {
            CheckDeadline();
            if (Array.TrueForAll(write.Coverage, managed => managed))
            {
                client.UpdateZoneLeds(write.DeviceIndex, write.ZoneIndex, new SdkColor[write.Coverage.Length]);
                continue;
            }
            for (var i = 0; i < write.Coverage.Length; i++)
            {
                if (!write.Coverage[i]) continue;
                CheckDeadline();
                client.UpdateSingleLed(write.DeviceIndex, write.Offset + i, default);
            }
        }
        // Scoped driver calls complete before the following controller read, not before an electrical acknowledgement.
        // Pending full-device driver calls use the same mutable server colour buffer under the device/access locks.
        foreach (var group in writes.GroupBy(write => write.DeviceIndex))
        {
            CheckDeadline();
            var device = client.GetControllerData(group.Key);
            foreach (var write in group)
            {
                if (!Matches(device, write.Key) ||
                    write.Coverage.Where((managed, index) => managed && !IsBlack(device.Colors[write.Offset + index])).Any())
                    throw new InvalidOperationException("OpenRGB did not report black on all managed LEDs.");
            }
        }
        CheckDeadline();

        void CheckDeadline()
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("OpenRGB blackout timed out.");
        }

        static bool IsBlack(SdkColor color) => color.R == 0 && color.G == 0 && color.B == 0;

        bool Matches(Device? device, (string Device, string Zone) key)
        {
            var bound = bindings[key];
            return device is not null && Identity(device) == bound.Identity && IsDiagnosticDevice(device) &&
                device.Zones.Sum(candidate => (long)candidate.LedCount) == device.Colors.Length &&
                device.Zones.Any(z => z.Index == bound.ZoneIndex && (key.Zone == "RAM" || z.Name == key.Zone) && z.LedCount == bound.Count) &&
                device.Zones.TakeWhile(z => z.Index != bound.ZoneIndex).Sum(z => (long)z.LedCount) == bound.Offset;
        }
    }

    internal void BlackoutForShutdown(long deadline)
    {
        if (bindings.Count == 0 || Environment.TickCount64 >= deadline || CompetingWriter() is not null) return;
        ValidateInventory();

        // Update only bound zones. OpenRGB may have newer colours for unmapped LEDs on the same device.
        foreach (var binding in bindings.Values)
        {
            if (Environment.TickCount64 >= deadline) return;
            client.UpdateZoneLeds(binding.DeviceIndex, binding.ZoneIndex, new SdkColor[binding.Count]);
        }

        // OpenRGB 1.1 handles zone writes synchronously in the same queue as controller reads.
        // A read waits for the driver's update call to return, not for a physical LED acknowledgement.
        foreach (var index in bindings.Values.Select(binding => binding.DeviceIndex).Distinct())
        {
            if (Environment.TickCount64 >= deadline) return;
            _ = client.GetControllerData(index);
        }
    }
    public void WriteFrame(IReadOnlyList<ZonePlan> zones, IReadOnlyDictionary<(string Device, string Zone), DrawingColor[]> colors,
        RamCalibration ramCalibration)
    {
        if (MasterOutputSuspended) return;
        foreach (var zone in zones)
        {
            var key = (zone.Device, zone.Zone);
            var bound = bindings[key];
            var next = colors[key];
            if (next.Length != bound.Count) throw new InvalidOperationException("LED count changed.");
            if (deviceFrames.TryGetValue(bound.DeviceIndex, out var deviceFrame))
            {
                var balanceRam = zone.Zone == "RAM" && !ramCalibration.IsNeutral;
                for (var i = 0; i < next.Length; i++)
                {
                    var color = balanceRam ? ramCalibration.Apply(next[i]) : next[i];
                    var lastColor = deviceFrame[bound.Offset + i];
                    if (color.R == lastColor.R && color.G == lastColor.G && color.B == lastColor.B) continue;
                    deviceFrame[bound.Offset + i] = new SdkColor(color.R, color.G, color.B);
                    dirtyDeviceFrames.Add(bound.DeviceIndex);
                }
                continue;
            }
            if (lastZoneFrames.TryGetValue(key, out var last) && SameColors(next, last)) continue;
            var frame = next.Select(color => new SdkColor(color.R, color.G, color.B)).ToArray();
            client.UpdateZoneLeds(bound.DeviceIndex, bound.ZoneIndex, frame);
            lastZoneFrames[key] = frame;
        }
        foreach (var device in dirtyDeviceFrames)
            client.UpdateLeds(device, deviceFrames[device]);
        dirtyDeviceFrames.Clear();
    }

    private static bool SameColors(DrawingColor[] next, SdkColor[] last)
    {
        for (var i = 0; i < next.Length; i++)
            if (next[i].R != last[i].R || next[i].G != last[i].G || next[i].B != last[i].B) return false;
        return true;
    }
    public object Inventory(bool includeColors = false) => Devices.Select(d => new {
        d.Name, d.Description, d.Serial, d.Location, d.Version,
        Zones = d.Zones.Select(z => new { z.Name, z.LedCount, z.LedsMin, z.LedsMax }),
        Colors = includeColors ? d.Colors.Select(color => $"{color.R:X2}{color.G:X2}{color.B:X2}").ToArray() : null
    });
    public void Dispose() => Disconnect(stopOwnedServer: true);

    // Windows is already shutting down. Don't kill OpenRGB before it can finish its hardware writes.
    internal void ReleaseForWindowsShutdown() => Disconnect(stopOwnedServer: false);

    private void Disconnect(bool stopOwnedServer)
    {
        client.Dispose();
        if (stopOwnedServer && ownedServer is { HasExited: false }) ownedServer.Kill();
        ownedServer?.Dispose();
    }
}
