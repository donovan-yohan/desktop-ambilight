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
    private readonly Dictionary<(string Device, string Zone), (int DeviceIndex, int ZoneIndex, int Count, string Identity, int Offset)> bindings = [];
    private readonly Dictionary<int, SdkColor[]> deviceFrames = [];
    private readonly HashSet<int> dirtyDeviceFrames = [];
    private readonly Dictionary<(string Device, string Zone), SdkColor[]> lastZoneFrames = [];
    public Device[] Devices { get; private set; }

    private OpenRgbOutput(OpenRgbClient client, Process? ownedServer)
    {
        this.client = client; this.ownedServer = ownedServer;
        Devices = client.GetAllControllerData();
        if (!Devices.Any(device => device.Name == "X870E AORUS PRO ICE"))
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
    public static OpenRgbOutput Connect(string root)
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
                var output = new OpenRgbOutput(connection, server);
                if (IsElevated() && attempt < 20 &&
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
        bindings.Clear();
        deviceFrames.Clear();
        dirtyDeviceFrames.Clear();
        lastZoneFrames.Clear();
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
        foreach (var plan in bound)
        {
            // Later header resizes can shift the LED offsets of already processed zones.
            var device = FindDevice(plan.Device)!;
            var zone = plan.Zone == "RAM" ? device.Zones[0] : device.Zones.Single(z => z.Name == plan.Zone);
            var offset = device.Zones.TakeWhile(candidate => candidate.Index != zone.Index).Sum(candidate => checked((int)candidate.LedCount));
            bindings.Add((plan.Device, plan.Zone), (device.Index, zone.Index, plan.Points.Length, Identity(device), offset));
        }
        foreach (var device in Devices.Where(device => bindings.Values.Any(binding => binding.DeviceIndex == device.Index)))
        {
            // The motherboard driver applies all onboard LED changes together for a device update.
            if (device.Name is not ("X870E AORUS PRO ICE" or "ENE DRAM" or "Gigabyte AORUS GeForce RTX 5090 MASTER ICE")) continue;
            deviceFrames.Add(device.Index, device.Colors.ToArray());
            dirtyDeviceFrames.Add(device.Index);
        }
        foreach (var (index, identity) in bindings.Values.Select(b => (b.DeviceIndex, b.Identity)).Distinct())
            if (!activeDevices.Contains(identity)) client.SetCustomMode(index);
        ValidateInventory();
        return bound;
    }
    public void ValidateInventory()
    {
        var current = client.GetAllControllerData();
        foreach (var binding in bindings)
        {
            var b = binding.Value;
            var device = current.SingleOrDefault(d => d.Index == b.DeviceIndex && Identity(d) == b.Identity);
            if (device is null || !device.Zones.Any(z => z.Index == b.ZoneIndex &&
                (binding.Key.Zone == "RAM" || z.Name == binding.Key.Zone) && z.LedCount == b.Count))
                throw new InvalidOperationException("Lighting devices changed. Stop and start again to reconnect.");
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
