using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace DesktopAmbient;

// CLF2 adds the emitted scene extent to CLF1's timestamp and normalized RGB grid.
internal sealed class CornerLampFeed : IDisposable
{
    internal const int Port = 47973, MaxAgeMs = 1500;
    private const int Width = 64, Height = 40, LegacyHeaderSize = 12, HeaderSize = 20, FutureToleranceMs = 250;
    private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly byte[] datagram = new byte[65535];
    private readonly byte[] rgb = new byte[Width * Height * 3];
    private readonly byte[] row = new byte[AmbientLayout.CanvasWidth * 3];
    private long latestTimestamp, latestArrival;
    private Size latestExtent;
    private bool latestBlackout;

    internal CornerLampFeed(int port = Port)
    {
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.ReceiveBufferSize = 32 * 1024;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            socket.Blocking = false;
        }
        catch { socket.Dispose(); throw; }
    }

    internal int BoundPort => ((IPEndPoint)socket.LocalEndPoint!).Port;
    internal bool IsBlackout => latestTimestamp != 0 && latestBlackout;

    internal Bitmap? Capture() => Capture(out _);

    internal Bitmap? Capture(out Size sourceExtent)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var monotonicNow = Environment.TickCount64;
        bool Fresh(long stamp) => stamp >= now - MaxAgeMs && stamp <= now + FutureToleranceMs;
        if (!Fresh(latestTimestamp) || monotonicNow - latestArrival > MaxAgeMs) latestTimestamp = 0;
        EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
        // Drain queued frames, but never let a local sender monopolize the UI timer.
        for (var i = 0; i < 32 && socket.Poll(0, SelectMode.SelectRead); i++)
        {
            int size;
            try { size = socket.ReceiveFrom(datagram, ref sender); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.WouldBlock) { break; }
            if (sender is not IPEndPoint { Address: var address } || !IPAddress.Loopback.Equals(address)) continue;
            var header = datagram.AsSpan(0, 4);
            var extent = Size.Empty;
            int offset;
            if (size == HeaderSize + rgb.Length && header.SequenceEqual("CLF2"u8))
            {
                var width = BinaryPrimitives.ReadUInt32LittleEndian(datagram.AsSpan(12, 4));
                var height = BinaryPrimitives.ReadUInt32LittleEndian(datagram.AsSpan(16, 4));
                if (width is 0 or > 32768 || height is 0 or > 32768) continue;
                extent = new((int)width, (int)height);
                offset = HeaderSize;
            }
            else if (size == LegacyHeaderSize + rgb.Length && header.SequenceEqual("CLF1"u8)) offset = LegacyHeaderSize;
            else continue;
            var timestamp = BinaryPrimitives.ReadInt64LittleEndian(datagram.AsSpan(4, 8));
            if (timestamp <= latestTimestamp || !Fresh(timestamp)) continue;
            datagram.AsSpan(offset, rgb.Length).CopyTo(rgb);
            // Corner Lamp's Off frame is all-zero CLF2. Preserve exact black through the output sampler.
            latestBlackout = offset == HeaderSize && !rgb.AsSpan().ContainsAnyExcept((byte)0);
            latestTimestamp = timestamp;
            latestArrival = monotonicNow;
            latestExtent = extent;
        }
        sourceExtent = latestTimestamp == 0 ? Size.Empty : latestExtent;
        return latestTimestamp == 0 ? null : CreateCanvas();
    }

    private Bitmap CreateCanvas()
    {
        const int width = AmbientLayout.CanvasWidth, height = AmbientLayout.CanvasHeight;
        var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        try
        {
            var bits = result.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, result.PixelFormat);
            try
            {
                for (var y = 0; y < height; y++)
                {
                    var first = y * Height / height * Width;
                    for (var x = 0; x < width; x++)
                    {
                        var source = (first + x * Width / width) * 3;
                        var dest = x * 3;
                        row[dest] = rgb[source + 2]; row[dest + 1] = rgb[source + 1]; row[dest + 2] = rgb[source];
                    }
                    Marshal.Copy(row, 0, bits.Scan0 + y * bits.Stride, row.Length);
                }
            }
            finally { result.UnlockBits(bits); }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public void Dispose() => socket.Dispose();
}
