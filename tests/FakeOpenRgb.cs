using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenRGB.NET;

// Scoped SDK protocol double. It models packet order and controller colour data, not drivers or physical LEDs.
internal sealed class FakeOpenRgb : IDisposable
{
    internal const string Motherboard = "X870E AORUS PRO ICE";
    private static readonly string[][] Zones = [["Mapped", "Sibling", "Disabled"], ["Unmanaged"]];
    private static readonly int[][] Sizes = [[2, 1, 1], [1]];
    private readonly uint[][] colors = [[0x112233, 0x445566, 0x778899, 0xABCDEF], [0xA0A0A0]];
    private readonly List<CommandId> packets = [];
    private readonly object sync = new();
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task serve;
    private bool dropNextSingleWrite;
    private string boardSerial = "original-serial";
    internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    internal int Count { get { lock (sync) return packets.Count; } }
    internal uint[] Colors(int device) { lock (sync) return colors[device].ToArray(); }
    internal void Seed(int device, int index, uint color) { lock (sync) colors[device][index] = color; }
    internal CommandId[] PacketsSince(int index) { lock (sync) return packets.Skip(index).ToArray(); }
    internal void ChangeControllerIdentity() { lock (sync) boardSerial = "replacement-serial"; }
    internal void DropNextSingleWrite() { lock (sync) dropNextSingleWrite = true; }

    internal FakeOpenRgb()
    {
        listener.Start();
        serve = Task.Run(Serve);
    }

    private async Task Serve()
    {
        using var client = await listener.AcceptTcpClientAsync(stop.Token);
        using var stream = client.GetStream();
        var header = new byte[16];
        while (await stream.ReadAsync(header.AsMemory(0, 1), stop.Token) != 0)
        {
            await stream.ReadExactlyAsync(header.AsMemory(1), stop.Token);
            if (!header.AsSpan(0, 4).SequenceEqual("ORGB"u8)) throw new InvalidDataException("Wrong SDK signature");
            var device = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            var command = (CommandId)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            var bytes = new byte[BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12))];
            await stream.ReadExactlyAsync(bytes, stop.Token);
            byte[]? reply;
            lock (sync)
            {
                packets.Add(command);
                reply = command switch
                {
                    CommandId.RequestProtocolVersion => [4, 0, 0, 0],
                    CommandId.RequestControllerCount => [2, 0, 0, 0],
                    CommandId.RequestControllerData => Controller(device),
                    CommandId.SetClientName or CommandId.SetCustomMode => null,
                    CommandId.UpdateLeds => Apply(device, bytes, false),
                    CommandId.UpdateZoneLeds => Apply(device, bytes, true),
                    CommandId.UpdateSingleLed => ApplySingle(device, bytes),
                    _ => throw new InvalidDataException($"Unexpected SDK command {command}")
                };
            }
            if (reply is not null)
            {
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), reply.Length);
                await stream.WriteAsync(header, stop.Token);
                await stream.WriteAsync(reply, stop.Token);
            }
        }
    }

    private byte[]? Apply(int device, byte[] bytes, bool zoneWrite)
    {
        var zone = zoneWrite ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) : 0;
        var offset = zoneWrite ? Sizes[device].Take(zone).Sum() : 0;
        var pos = zoneWrite ? 8 : 4;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(pos));
        if (count != (zoneWrite ? Sizes[device][zone] : colors[device].Length) || bytes.Length != pos + 2 + count * 4)
            throw new InvalidDataException("Incorrect fixture SDK write length");
        for (var i = 0; i < count; i++)
            colors[device][offset + i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 2 + i * 4)) & 0xFFFFFF;
        return null;
    }

    private byte[]? ApplySingle(int device, byte[] bytes)
    {
        if (bytes.Length != 8) throw new InvalidDataException("Incorrect fixture SDK single-LED length");
        if (dropNextSingleWrite) { dropNextSingleWrite = false; return null; }
        var led = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        colors[device][led] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) & 0xFFFFFF;
        return null;
    }

    private byte[] Controller(int device)
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write(0u); // Patched to the total byte length.
        writer.Write(0); // Motherboard device type.
        String(device == 0 ? Motherboard : "Independent RGB");
        String("Fixture vendor"); String("Fixture"); String("1"); String(device == 0 ? boardSerial : "independent"); String("fixture");
        writer.Write((ushort)1); writer.Write(0); // One mode, active index zero.
        String("Direct");
        for (var i = 0; i < 11; i++) writer.Write(0u);
        writer.Write((uint)ColorMode.PerLed);
        writer.Write((ushort)0); // No mode colors.
        writer.Write((ushort)Zones[device].Length);
        for (var i = 0; i < Zones[device].Length; i++)
        {
            String(Zones[device][i]); writer.Write(0u);
            for (var field = 0; field < 3; field++) writer.Write((uint)Sizes[device][i]);
            writer.Write((ushort)0); writer.Write((ushort)0); // No matrix and no segments.
        }
        writer.Write((ushort)colors[device].Length);
        for (var i = 0; i < colors[device].Length; i++) { String($"LED {i}"); writer.Write((uint)i); }
        writer.Write((ushort)colors[device].Length);
        foreach (var color in colors[device]) writer.Write(color);
        var result = memory.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(result, result.Length);
        return result;

        void String(string value)
        {
            writer.Write((ushort)(value.Length + 1));
            writer.Write(Encoding.ASCII.GetBytes(value));
            writer.Write((byte)0);
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        try { serve.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Dispose(); }
    }
}
