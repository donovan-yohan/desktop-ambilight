using Microsoft.Win32.SafeHandles;
using SharpGen.Runtime;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using WinRT.Interop;
using D3DBox = Vortice.Mathematics.Box;
using D3DDriverType = Vortice.Direct3D.DriverType;
using D3DFeatureLevel = Vortice.Direct3D.FeatureLevel;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace DesktopAmbient;

public sealed record WindowSourceIdentity(string Executable, string WindowClass, string Title);
internal sealed record WindowTarget(nint Handle, int ProcessId, WindowSourceIdentity Identity);

// The owner polls and disposes on the opening WinForms thread. WGC's free-threaded
// pool has no UI callback; lifetime callbacks only publish an irreversible lost flag.
internal sealed class WindowCapture : IDisposable
{
    internal static WindowTarget? Match(WindowSourceIdentity identity, IReadOnlyList<WindowTarget> available)
    {
        if (!HasIdentity(identity)) return null;
        WindowTarget? match = null;
        foreach (var target in available)
        {
            if (target.Handle == 0 || target.ProcessId <= 0 || target.ProcessId == Environment.ProcessId ||
                target.Identity is not { } candidate || !SameIdentity(identity, candidate)) continue;
            if (match is not null) return null;
            match = target;
        }
        return match;
    }

    private static bool HasIdentity(WindowSourceIdentity? identity) => identity is not null &&
        IsFullExecutablePath(identity.Executable) && !string.IsNullOrWhiteSpace(identity.WindowClass) &&
        !string.IsNullOrWhiteSpace(identity.Title);

    // Check the Windows root syntax without normalizing a persisted value or depending
    // on the current working directory. Actual candidates come from the process handle.
    private static bool IsFullExecutablePath(string? path) => path is { Length: >= 4 } && !path.Contains('\0') &&
        !IsSeparator(path[^1]) && ((char.IsAsciiLetter(path[0]) && path[1] == ':' && IsSeparator(path[2])) ||
        (IsSeparator(path[0]) && IsSeparator(path[1]) && !IsSeparator(path[2]) && path[2..].Any(IsSeparator)));

    private static bool IsSeparator(char value) => value is '\\' or '/';

    private static bool SameIdentity(WindowSourceIdentity a, WindowSourceIdentity b) =>
        string.Equals(a.Executable, b.Executable, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.WindowClass, b.WindowClass, StringComparison.Ordinal) &&
        string.Equals(a.Title, b.Title, StringComparison.Ordinal);

    private const int PoolBuffers = 2;
    private const int MaxPixels = 4096 * 2160;
    private const int MaxSide = 8192;
    private const int Width = AmbientLayout.CanvasWidth, Height = AmbientLayout.CanvasHeight;
    private const int SubmissionIntervalMs = 33;
    private const int DxgiStillDrawing = unchecked((int)0x887a000a);
    private const Format TextureFormat = Format.B8G8R8A8_UNorm;
    private const DirectXPixelFormat CaptureFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;

    private readonly WindowTarget target;
    private readonly uint targetThread;
    private readonly SafeProcessHandle sourceProcess;
    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly Native.WinEventProc lifetimeCallback;
    private nint lifetimeHook;
    private int lost;
    private bool disposed, readPending;
    private long submittedAt = -SubmissionIntervalMs;
    private Size extent;
    private GraphicsCaptureItem? item;
    private GraphicsCaptureSession? session;
    private Direct3D11CaptureFramePool? pool;
    private IDirect3DDevice? winrtDevice;
    private ID3D11Device? device;
    private ID3D11DeviceContext? context;
    private ID2D1DeviceContext? drawing;
    private ID3D11Texture2D? scaled, staging, input;
    private ID2D1Bitmap1? scaledBitmap, inputBitmap;

    private WindowCapture(WindowTarget target, uint thread, SafeProcessHandle sourceProcess)
    {
        this.target = target;
        targetThread = thread;
        this.sourceProcess = sourceProcess;
        lifetimeCallback = WindowChanged;
    }

    internal static WindowTarget[] Candidates()
    {
        var candidates = new List<WindowTarget>();
        if (!Native.EnumWindows((hwnd, _) =>
        {
            var thread = Native.GetWindowThreadProcessId(hwnd, out int pid);
            if (thread == 0 || !ReadWindow(hwnd, pid, thread, out var windowClass, out var title)) return true;
            using var process = Native.OpenProcess(Native.SourceAccess, false, pid);
            var executable = QueryExecutable(process);
            if (executable is not null && !IsShellHost(executable) &&
                ReadWindow(hwnd, pid, thread, out var confirmedClass, out var confirmedTitle) &&
                windowClass == confirmedClass && title == confirmedTitle && ProcessIsLive(process))
                candidates.Add(new WindowTarget(hwnd, pid, new WindowSourceIdentity(executable, windowClass, title)));
            return true;
        }, 0)) return [];
        return candidates.OrderBy(candidate => candidate.Identity.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Identity.Executable, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static WindowCapture Open(WindowTarget target)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || !GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Window capture requires Windows 10 version 2004 or later with Windows Graphics Capture support.");
        var thread = Native.GetWindowThreadProcessId(target.Handle, out _);
        if (!HasIdentity(target.Identity) || !ReadWindow(target.Handle, target.ProcessId, thread, out _, out _))
            throw new InvalidOperationException("The selected application window is no longer eligible for capture.");
        var capture = new WindowCapture(target, thread, Native.OpenProcess(Native.SourceAccess, false, target.ProcessId));
        try
        {
            var executable = QueryExecutable(capture.sourceProcess);
            if (executable is null || IsShellHost(executable) ||
                !string.Equals(executable, target.Identity.Executable, StringComparison.OrdinalIgnoreCase) ||
                !capture.CheckLive()) throw new InvalidOperationException("The selected window no longer has the saved application identity.");
            capture.Start();
            return capture;
        }
        catch (SharpGenException error)
        {
            capture.Dispose();
            throw new InvalidOperationException("Could not start hardware-accelerated window capture.", error);
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows10.0.19041.0")]
    private void Start()
    {
        lifetimeHook = Native.SetWinEventHook(Native.EventDestroy, Native.EventHide, 0, lifetimeCallback,
            (uint)target.ProcessId, targetThread, 0 /* WINEVENT_OUTOFCONTEXT */);
        if (lifetimeHook == 0) throw new InvalidOperationException("Could not monitor the selected window's lifetime.");
        if (!CheckLive()) throw new InvalidOperationException("The selected window changed before capture could start.");

        item = CreateForWindow(target.Handle);
        item.Closed += ItemClosed;
        var initialSize = item.Size;
        extent = new Size(initialSize.Width, initialSize.Height);
        CheckExtent(extent);
        device = D3D11.D3D11CreateDevice(D3DDriverType.Hardware, DeviceCreationFlags.BgraSupport,
            D3DFeatureLevel.Level_11_1, D3DFeatureLevel.Level_11_0);
        context = device.ImmediateContext;
        using (var multithread = context.QueryInterface<ID3D11Multithread>())
            _ = multithread.SetMultithreadProtected(true);
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        winrtDevice = WrapDevice(dxgi);
        using var factory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
        using var drawDevice = factory.CreateDevice(dxgi);
        drawing = drawDevice.CreateDeviceContext(DeviceContextOptions.None);
        drawing.UnitMode = UnitMode.Pixels;
        drawing.PrimitiveBlend = PrimitiveBlend.Copy;
        var samplingSize = new Size(Width, Height);
        scaled = CreateTexture(samplingSize, BindFlags.RenderTarget, ResourceUsage.Default, CpuAccessFlags.None);
        scaledBitmap = BitmapFor(scaled, BitmapOptions.Target | BitmapOptions.CannotDraw);
        drawing.Target = scaledBitmap;
        staging = CreateTexture(samplingSize, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);

        pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, CaptureFormat, PoolBuffers, ToPlatformSize(extent));
        session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) &&
            ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IncludeSecondaryWindows"))
            session.IncludeSecondaryWindows = false;
        if (!CheckLive()) throw new InvalidOperationException("The selected window changed before capture could start.");
        session.StartCapture();
    }

    internal Bitmap? TryCapture(out Size sourceSize)
    {
        CheckOwnerThread();
        sourceSize = Size.Empty;
        if (!CheckLive()) return null;
        Bitmap? ready = null;
        try
        {
            if (readPending) ready = TryReadSmallTexture();
            if (!readPending && Environment.TickCount64 - submittedAt >= SubmissionIntervalMs)
            {
                Size? resize = null;
                using (var frame = TakeLatestFrame())
                {
                    if (frame is not null)
                    {
                        if (!CheckLive()) return null;
                        var content = frame.ContentSize;
                        var size = new Size(content.Width, content.Height);
                        if (size.Width <= 0 || size.Height <= 0) { Lose(); return null; }
                        if (size != extent) resize = size;
                        else Submit(frame);
                    }
                }
                if (resize is { } newSize)
                {
                    // WGC can return clipped or undefined pixels until every borrowed
                    // frame is closed and the pool is recreated for the new ContentSize.
                    CheckExtent(newSize);
                    ReleaseInputTexture();
                    pool!.Recreate(winrtDevice!, CaptureFormat, PoolBuffers, ToPlatformSize(newSize));
                    extent = newSize;
                    return null;
                }
            }
            if (ready is null || !CheckLive()) return null;
            sourceSize = extent;
            var result = ready;
            ready = null;
            return result;
        }
        catch (Exception error) when (error is COMException or SharpGenException or ObjectDisposedException)
        {
            if (!CheckLive()) return null;
            Lose();
            throw new InvalidOperationException($"Windows Graphics Capture stopped ({error.HResult:X8}).", error);
        }
        catch (InvalidOperationException)
        {
            Lose();
            throw;
        }
        finally { ready?.Dispose(); }
    }

    internal bool IsLost => Volatile.Read(ref lost) != 0;

    private bool CheckLive()
    {
        if (IsLost) return false;
        if (!ProcessIsLive(sourceProcess) || !ReadWindow(target.Handle, target.ProcessId, targetThread, out var windowClass, out var title) ||
            windowClass != target.Identity.WindowClass || title != target.Identity.Title) Lose();
        return !IsLost;
    }

    private void Lose() => Interlocked.Exchange(ref lost, 1);
    private void ItemClosed(GraphicsCaptureItem sender, object args) => Lose();

    private void WindowChanged(nint hook, uint kind, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if ((kind is Native.EventDestroy or Native.EventHide) && hwnd == target.Handle && idObject == 0 && idChild == 0) Lose();
    }

    private Direct3D11CaptureFrame? TakeLatestFrame()
    {
        var latest = pool!.TryGetNextFrame();
        if (latest is null) return null;
        try
        {
            for (int i = 1; i < PoolBuffers; i++)
            {
                var next = pool.TryGetNextFrame();
                if (next is null) break;
                var old = latest;
                latest = next;
                old.Dispose();
            }
            return latest;
        }
        catch { latest.Dispose(); throw; }
    }

    private void Submit(Direct3D11CaptureFrame frame)
    {
        using var texture = GetTexture(frame.Surface);
        var description = texture.Description;
        if (description.Width < extent.Width || description.Height < extent.Height || description.Format != TextureFormat ||
            description.SampleDescription.Count != 1)
        {
            Lose();
            throw new InvalidOperationException("WGC did not supply the complete expected capture surface.");
        }
        if (input is null)
        {
            input = CreateTexture(extent, BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None);
            inputBitmap = BitmapFor(input, BitmapOptions.None);
        }
        // Never require CPU access to the full-sized source or rely on the WGC
        // surface having a shader binding. Only this GPU copy uses ContentSize.
        context!.CopySubresourceRegion(input, 0, 0, 0, 0, texture, 0, new D3DBox(0, 0, 0, extent.Width, extent.Height, 1));
        drawing!.BeginDraw();
        drawing.DrawBitmap(inputBitmap!, new RawRectF(0, 0, Width, Height), 1f, InterpolationMode.HighQualityCubic,
            new RawRectF(0, 0, extent.Width, extent.Height), null);
        drawing.EndDraw().CheckError();
        context.CopyResource(staging!, scaled!);
        context.Flush(); // submit, not wait; a later poll maps with DO_NOT_WAIT
        readPending = true;
        submittedAt = Environment.TickCount64;
    }

    private Bitmap? TryReadSmallTexture()
    {
        var mapped = context!.Map(staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out var data);
        if (mapped.Code == DxgiStillDrawing)
        {
            if (Environment.TickCount64 - submittedAt < 1500) return null;
            Lose();
            throw new InvalidOperationException("The window capture GPU readback stopped completing.");
        }
        mapped.CheckError();
        readPending = false;
        try { return CopyRgb(data); }
        finally { context.Unmap(staging!, 0); }
    }

    private static unsafe Bitmap CopyRgb(MappedSubresource source)
    {
        if (source.DataPointer == 0 || source.RowPitch < Width * 4)
            throw new InvalidOperationException("Invalid GPU readback stride.");
        var bitmap = new Bitmap(Width, Height, DrawingPixelFormat.Format32bppArgb);
        try
        {
            var destination = bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, DrawingPixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < Height; y++)
                {
                    var row = new ReadOnlySpan<uint>((void*)(source.DataPointer + y * (int)source.RowPitch), Width);
                    var rgb = new Span<uint>((void*)(destination.Scan0 + y * destination.Stride), Width);
                    for (int x = 0; x < Width; x++) rgb[x] = row[x] | 0xff000000u;
                }
            }
            finally { bitmap.UnlockBits(destination); }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private void CheckExtent(Size size)
    {
        if (size.Width > 0 && size.Height > 0 && size.Width <= MaxSide && size.Height <= MaxSide &&
            (long)size.Width * size.Height <= MaxPixels) return;
        Lose();
        throw new InvalidOperationException("Window capture is limited to 8,847,360 pixels and 8,192 pixels on either side.");
    }

    private static SizeInt32 ToPlatformSize(Size size) => new() { Width = size.Width, Height = size.Height };

    private ID3D11Texture2D CreateTexture(Size size, BindFlags bind, ResourceUsage usage, CpuAccessFlags cpu) =>
        device!.CreateTexture2D(TextureFormat, (uint)size.Width, (uint)size.Height,
            bindFlags: bind, usage: usage, cpuAccessFlags: cpu);

    private ID2D1Bitmap1 BitmapFor(ID3D11Texture2D texture, BitmapOptions flags)
    {
        using var surface = texture.QueryInterface<IDXGISurface>();
        return drawing!.CreateBitmapFromDxgiSurface(surface,
            new BitmapProperties1(new Vortice.DCommon.PixelFormat(TextureFormat, Vortice.DCommon.AlphaMode.Ignore), 96, 96, flags));
    }

    private void ReleaseInputTexture()
    {
        inputBitmap?.Dispose(); inputBitmap = null;
        input?.Dispose(); input = null;
    }

    private void CheckOwnerThread()
    {
        if (ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Window capture must be polled and disposed on its opening thread.");
    }

    public void Dispose()
    {
        CheckOwnerThread();
        if (disposed) return;
        disposed = true;
        Lose();
        if (lifetimeHook != 0) _ = Native.UnhookWinEvent(lifetimeHook);
        if (item is not null) CloseWinRt(() => item.Closed -= ItemClosed);
        if (session is not null) CloseWinRt(session.Dispose);
        if (pool is not null) CloseWinRt(pool.Dispose);
        if (winrtDevice is not null) CloseWinRt(winrtDevice.Dispose);
        drawing?.Dispose();
        ReleaseInputTexture();
        scaledBitmap?.Dispose();
        scaled?.Dispose();
        staging?.Dispose();
        context?.Dispose();
        device?.Dispose();
        sourceProcess.Dispose();
    }

    private static void CloseWinRt(Action close)
    {
        try { close(); }
        catch (Exception error) when (error is COMException or ObjectDisposedException) { }
    }

    private static bool ReadWindow(nint hwnd, int pid, uint thread, out string windowClass, out string title)
    {
        windowClass = title = "";
        if (hwnd == 0 || thread == 0 || pid <= 0 || pid == Environment.ProcessId ||
            hwnd == Native.GetShellWindow() || hwnd == Native.GetDesktopWindow() ||
            Native.GetWindowThreadProcessId(hwnd, out int actualPid) != thread || actualPid != pid ||
            !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd) || Native.GetAncestor(hwnd, 2 /* GA_ROOT */) != hwnd ||
            Native.GetWindow(hwnd, 4 /* GW_OWNER */) != 0 ||
            Native.DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) != 0 || cloaked != 0 ||
            (Native.GetWindowDisplayAffinity(hwnd, out uint affinity) && affinity != 0)) return false;
        int style = Native.GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */);
        if ((style == 0 && Marshal.GetLastPInvokeError() != 0) ||
            (style & (0x00000080 /* WS_EX_TOOLWINDOW */ | 0x08000000 /* WS_EX_NOACTIVATE */)) != 0) return false;

        var klass = new StringBuilder(512);
        int classLength = Native.GetClassName(hwnd, klass, klass.Capacity);
        int length = Native.GetWindowTextLength(hwnd);
        if (classLength <= 0 || classLength >= klass.Capacity - 1 || length <= 0 || length > 32767) return false;
        var caption = new StringBuilder(length + 2);
        int count = Native.GetWindowText(hwnd, caption, caption.Capacity);
        if (count <= 0 || count >= caption.Capacity - 1 ||
            Native.GetWindowThreadProcessId(hwnd, out actualPid) != thread || actualPid != pid) return false;
        windowClass = klass.ToString();
        title = caption.ToString();
        return !string.IsNullOrWhiteSpace(title) && windowClass is not (
            "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "WorkerW" or "Progman" or "MultitaskingViewFrame" or "ApplicationFrameWindow");
    }

    private static bool ProcessIsLive(SafeProcessHandle process) =>
        !process.IsInvalid && Native.WaitForSingleObject(process, 0) == 258 /* WAIT_TIMEOUT */;

    private static string? QueryExecutable(SafeProcessHandle process)
    {
        if (!ProcessIsLive(process)) return null;
        var path = new StringBuilder(1024);
        int capacity = path.Capacity;
        if (!Native.QueryFullProcessImageName(process, 0, path, ref capacity))
        {
            if (Marshal.GetLastWin32Error() != 122 /* ERROR_INSUFFICIENT_BUFFER */) return null;
            path = new StringBuilder(32768);
            capacity = path.Capacity;
            if (!Native.QueryFullProcessImageName(process, 0, path, ref capacity)) return null;
        }
        var executable = path.ToString();
        return IsFullExecutablePath(executable) && Path.IsPathFullyQualified(executable) && ProcessIsLive(process) ? executable : null;
    }

    private static bool IsShellHost(string path)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(windows) || !path.StartsWith(Path.TrimEndingDirectorySeparator(windows) + '\\', StringComparison.OrdinalIgnoreCase)) return false;
        return Path.GetFileName(path).ToUpperInvariant() is "APPLICATIONFRAMEHOST.EXE" or "SHELLEXPERIENCEHOST.EXE" or
            "STARTMENUEXPERIENCEHOST.EXE" or "SEARCHHOST.EXE" or "SEARCHAPP.EXE" or "LOCKAPP.EXE" or "TEXTINPUTHOST.EXE";
    }

    private static unsafe GraphicsCaptureItem CreateForWindow(nint hwnd)
    {
        // IGraphicsCaptureItemInterop is IUnknown-based, not a projected WinRT interface.
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem",
            new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"));
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"); // IGraphicsCaptureItem
        var self = factory.ThisPtr;
        var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)self)[3];
        nint raw = 0;
        try
        {
            Marshal.ThrowExceptionForHR(create(self, hwnd, &iid, &raw));
            return GraphicsCaptureItem.FromAbi(raw) ?? throw new InvalidOperationException("WGC did not create a window capture item.");
        }
        finally { if (raw != 0) Marshal.Release(raw); }
    }

    private static IDirect3DDevice WrapDevice(IDXGIDevice device)
    {
        nint raw = 0;
        try
        {
            Marshal.ThrowExceptionForHR(Native.CreateDirect3D11DeviceFromDXGIDevice(device.NativePointer, out raw));
            return MarshalInterface<IDirect3DDevice>.FromAbi(raw) ?? throw new InvalidOperationException("WGC did not create a Direct3D device.");
        }
        finally { if (raw != 0) Marshal.Release(raw); }
    }

    private static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        using var reference = MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
        var iid = typeof(IDirect3DDxgiInterfaceAccess).GUID;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(reference.ThisPtr, ref iid, out var accessPointer));
        using var access = new IDirect3DDxgiInterfaceAccess(accessPointer);
        return access.GetInterface<ID3D11Texture2D>() ?? throw new InvalidOperationException("WGC returned an empty Direct3D surface.");
    }

    private static class Native
    {
        internal const uint SourceAccess = 0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */ | 0x100000 /* SYNCHRONIZE */;
        internal const uint EventDestroy = 0x8001, EventHide = 0x8003;
        [return: MarshalAs(UnmanagedType.Bool)] internal delegate bool EnumWindowProc(nint window, nint parameter);
        internal delegate void WinEventProc(nint hook, uint kind, nint window, int idObject, int idChild, uint thread, uint time);

        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EnumWindows(EnumWindowProc callback, nint parameter);
        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(nint window, out int processId);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindowVisible(nint window);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsIconic(nint window);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
        [DllImport("user32.dll")] internal static extern nint GetAncestor(nint window, uint flags);
        [DllImport("user32.dll")] internal static extern nint GetWindow(nint window, uint command);
        [DllImport("user32.dll")] internal static extern nint GetDesktopWindow();
        [DllImport("user32.dll")] internal static extern nint GetShellWindow();
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", ExactSpelling = true, SetLastError = true)]
        internal static extern int GetWindowLong(nint window, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW", ExactSpelling = true)]
        internal static extern int GetClassName(nint window, StringBuilder className, int maxChars);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextLengthW", ExactSpelling = true)]
        internal static extern int GetWindowTextLength(nint window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW", ExactSpelling = true)]
        internal static extern int GetWindowText(nint window, StringBuilder title, int maxChars);
        [DllImport("user32.dll")]
        internal static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint module, WinEventProc callback,
            uint processId, uint threadId, uint flags);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UnhookWinEvent(nint hook);
        [DllImport("dwmapi.dll")]
        internal static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int bytes);
        [DllImport("kernel32.dll")]
        internal static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
        [DllImport("kernel32.dll")]
        internal static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeoutMilliseconds);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int chars);
        [DllImport("d3d11.dll", ExactSpelling = true)]
        internal static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint winrtDevice);
    }
}
