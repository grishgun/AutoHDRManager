using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AutoHDRManager.Core;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AutoHDRManager.Windows.Tests")]
namespace AutoHDRManager.Windows;

// VLC 3.0 Windows input protocol: src/win32/specific.c and modules/control/win_msg.c.
// The retained process handle owns the session. No lookup by executable name or global VLC mutex.
internal sealed class VlcSession : IVideoProcess
{
    private readonly Process process;
    private nint receiver;
    public ProcessIdentity Identity { get; }
    public bool HasExited => process.HasExited;
    public void Dispose() => process.Dispose();

    public VlcSession(Process started)
    {
        process = started;
        try
        {
            _ = process.Handle;
            Identity = new(process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc());
            if (HasExited) throw Unavailable();
        }
        catch { process.Dispose(); throw; }
    }

    private static IOException Unavailable() => new("VideoVlcReplaceFailed");
    private bool Owns(nint window) => window != 0 && GetWindowThreadProcessId(window, out int pid) != 0 &&
        pid == Identity.Pid && !HasExited;

    private static string ClassName(nint window)
    {
        var name = new StringBuilder(128);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    internal static nint SelectReceiver(IEnumerable<(nint Hwnd, int Pid, string Title)> candidates, int pid)
    {
        nint found = 0;
        foreach (var window in candidates)
        {
            if (window.Pid != pid || !window.Title.StartsWith("VLC ipc 3.0.", StringComparison.Ordinal)) continue;
            if (found != 0) throw Unavailable();
            found = window.Hwnd;
        }
        return found;
    }

    private nint FindReceiver()
    {
        var candidates = new List<(nint, int, string)>();
        if (!EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out int pid);
            if (pid == Identity.Pid && ClassName(window).Equals("Static", StringComparison.OrdinalIgnoreCase))
            {
                var name = new StringBuilder(64);
                GetWindowText(window, name, name.Capacity);
                candidates.Add((window, pid, name.ToString()));
            }
            return true;
        }, 0)) throw Unavailable();
        return SelectReceiver(candidates, Identity.Pid);
    }

    private bool HasVideoOutput()
    {
        bool found = false;
        bool Check(nint window, nint state)
        {
            found = Owns(window) && ClassName(window).StartsWith("VLC video ", StringComparison.Ordinal);
            return !found;
        }
        // Fullscreen output can be reparented outside the main window.
        if (!EnumWindows((window, _) =>
        {
            if (!Owns(window)) return true;
            if (Check(window, 0)) EnumChildWindows(window, Check, 0);
            return !found;
        }, 0) && !found) throw Unavailable();
        return found;
    }

    public async Task PrepareReplacementAsync(bool resetOutput, CancellationToken token)
    {
        // The IPC window may appear before the Qt window and command-line playlist are ready.
        var timer = Stopwatch.StartNew();
        nint main;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (HasExited || timer.Elapsed >= TimeSpan.FromSeconds(5)) throw Unavailable();
            process.Refresh();
            main = process.MainWindowHandle;
            receiver = FindReceiver();
            if (Owns(receiver) && Owns(main) && ClassName(main) == "Qt5QWindowIcon") break;
            await Task.Delay(50, token).ConfigureAwait(false);
        }
        if (!resetOutput) return;

        // VLC can reuse a 10-bit SDR swap chain for PQ at the same resolution. Stop playback
        // on this Qt window only, and let its old output detach before changing Windows HDR.
        const uint WM_APPCOMMAND = 0x0319;
        const int MEDIA_STOP = 13;
        if (!Owns(main) || SendMessageTimeout(main, WM_APPCOMMAND, main, MEDIA_STOP << 16, SendFlags, 1500, out var handled) == 0 || handled == 0)
            throw Unavailable();
        timer.Restart();
        do
        {
            await Task.Delay(50, token).ConfigureAwait(false);
            if (!Owns(main) || !Owns(receiver) || timer.Elapsed >= TimeSpan.FromSeconds(3)) throw Unavailable();
        } while (HasVideoOutput());
    }

    internal static byte[] Packet(string path, int wordSize)
    {
        if (wordSize is not (4 or 8)) throw Unavailable();
        byte[] file = Encoding.UTF8.GetBytes(VideoPath.Validate(path));
        var data = new byte[8 + wordSize + file.Length + 1];
        BinaryPrimitives.WriteInt32LittleEndian(data, 1); // argc = 1, enqueue = 0 (play immediately)
        // The size_t field includes the final NUL. High bytes on 64-bit targets are zero.
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), file.Length + 1);
        file.CopyTo(data, 8 + wordSize);
        return data;
    }

    public unsafe void Replace(string path)
    {
        if (!Owns(receiver) || receiver != FindReceiver() ||
            !IsWow64Process2(process.Handle, out ushort machine, out ushort native)) throw Unavailable();
        var size = (machine == 0 ? native : machine) switch
        {
            0x014c => 4, // x86
            0x8664 or 0xaa64 => 8, // x64 / ARM64
            _ => throw Unavailable()
        };
        byte[] packet = Packet(path, size);
        fixed (byte* bytes = packet)
        {
            var data = new CopyData { Size = packet.Length, Bytes = (nint)bytes };
            const uint WM_COPYDATA = 0x004a;
            // VLC returns DefWindowProc's result, so check delivery, not the message result.
            if (!Owns(receiver) || SendMessageTimeout(receiver, WM_COPYDATA, 0, (nint)(&data), SendFlags, 1500, out _) == 0 || HasExited)
                throw Unavailable();
        }
    }

    private const uint SendFlags = 0x23; // SMTO_BLOCK | SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT
    [StructLayout(LayoutKind.Sequential)] private struct CopyData { public nuint Tag; public int Size; public nint Bytes; }
    private delegate bool WindowCallback(nint window, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint state);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, WindowCallback callback, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nuint result);
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process2(nint process, out ushort machine, out ushort native);
}
