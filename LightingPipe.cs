using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace DesktopAmbient;

// Only the in-session UI owner can dispatch commands. No TCP listener and no window-message IPC.
internal sealed class LightingPipe : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource shutdown = new();

    private static (SecurityIdentifier User, uint Session, string Name) Address()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var user = identity.User ?? throw new InvalidOperationException("No Windows user SID.");
        var session = (uint)process.SessionId;
        return (user, session, $"Donovan.DesktopAmbient.lights.v1.{session}.{user.Value}");
    }

    internal LightingPipe(Func<LightingCommand, CancellationToken, Task<LightingReply>> dispatch)
    {
        var (user, session, name) = Address();
        pipe = CreateLocalPipe(name, user);
        var token = shutdown.Token;
        _ = Task.Run(() => Serve(session, dispatch, token));
    }

    private async Task Serve(uint session, Func<LightingCommand, CancellationToken, Task<LightingReply>> dispatch,
        CancellationToken shutdownToken)
    {
        var data = new byte[1];
        while (!shutdownToken.IsCancellationRequested)
        {
            try { await pipe.WaitForConnectionAsync(shutdownToken).ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { return; }
            catch (IOException error) when (error.HResult == unchecked((int)0x800700E8)) // ERROR_NO_DATA
            {
                // A client opened and closed before ConnectNamedPipe accepted it. The managed pipe has
                // not entered Connected, so its Disconnect() guard can't reset this native instance.
                try { if (!shutdownToken.IsCancellationRequested && DisconnectNamedPipe(pipe.SafePipeHandle)) continue; }
                catch (ObjectDisposedException) when (shutdownToken.IsCancellationRequested) { return; }
                if (!shutdownToken.IsCancellationRequested)
                    Trace.TraceWarning("Lighting control listener could not reset after an early client disconnect.");
                return;
            }
            catch (IOException error) { Trace.TraceWarning("Lighting control listener stopped: {0}", error.Message); return; }
            try
            {
                // Kernel-reported identity, never data supplied by the caller. The DACL admits only our SID.
                if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var peerSession) || peerSession != session) continue;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var token = deadline.Token;
                if (await pipe.ReadAsync(data.AsMemory(), token).ConfigureAwait(false) != 1) continue;
                var reply = LightingProtocol.IsCommand(data[0])
                    ? await dispatch((LightingCommand)data[0], token).ConfigureAwait(false)
                    : LightingReply.Invalid;
                data[0] = (byte)reply;
                await pipe.WriteAsync(data.AsMemory(), token).ConfigureAwait(false);
                // DisconnectNamedPipe discards unread bytes; let the client read and close first.
                _ = await pipe.ReadAsync(data.AsMemory(), token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                try { pipe.Disconnect(); }
                catch (Exception error) when (error is IOException or InvalidOperationException) { }
            }
        }
    }

    internal static int RunCli(string[] args)
    {
        if (LightingProtocol.Parse(args) is not { } command)
        {
            Console.Error.WriteLine("Usage: --lights on|off|status|toggle");
            return 2;
        }
        var requestSent = false;
        try
        {
            var (user, session, name) = Address();
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            pipe.Connect(2000);
            if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var peerSession) || peerSession != session ||
                !user.Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            {
                Console.Error.WriteLine("Desktop Ambient control endpoint did not match this Windows user and session.");
                return 3;
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var data = new[] { (byte)command };
            requestSent = true; // Even a failed send may have reached the UI owner.
            pipe.WriteAsync(data.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult();
            if (pipe.ReadAsync(data.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult() != 1)
                throw new IOException("No command acknowledgement.");
            var (text, code) = LightingProtocol.Describe((LightingReply)data[0]);
            Console.WriteLine(text);
            return code;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or
            OperationCanceledException or Win32Exception or System.Security.SecurityException)
        {
            Console.Error.WriteLine(requestSent
                ? "No acknowledgement. The command may have run; query status (do not blindly retry toggle)."
                : "No reachable Desktop Ambient controls in this Windows user and session.");
            return 3;
        }
    }

    public void Dispose()
    {
        shutdown.Cancel();
        pipe.Dispose();
        shutdown.Dispose();
    }

    private static NamedPipeServerStream CreateLocalPipe(string name, SecurityIdentifier user)
    {
        const uint duplex = 3, overlapped = 0x40000000, firstInstance = 0x00080000, rejectRemote = 8;
        // Exact user SID only; explicit medium integrity permits a normal same-user CLI to reach an elevated app.
        // Never accept a lower-integrity client just because the username matches.
        var sddl = $"O:{user.Value}D:P(A;;GA;;;{user.Value})S:(ML;;NW;;;ME)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var handle = CreateNamedPipe(@"\\.\pipe\" + name, duplex | overlapped | firstInstance, rejectRemote, 1, 64, 64, 0, ref security);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            try { return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { _ = LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { internal int Length; internal nint Descriptor; internal int Inherit; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out nint descriptor, out uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, uint instances,
        uint outputSize, uint inputSize, uint defaultTimeout, ref SecurityAttributes security);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DisconnectNamedPipe(SafePipeHandle pipe);
}
