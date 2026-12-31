using System.Runtime.InteropServices;

namespace InterfaceSync.Desktop;

/// <summary>
/// Windows: when the computer shuts down, restarts or signs out, Windows asks every program first. If settings the
/// game wrote as it closed haven't been uploaded yet, this holds the shutdown while they upload,
/// and the minute the cloud app gets to send them on, with "Uploading your WoW settings…" on Windows' "closing apps" screen. Windows lets the player "Shut down anyway",
/// and gives up waiting on its own after a while, so it can never keep the computer on.
/// A hidden top-level window of its own receives the question, so it works with no window open.
/// </summary>
internal sealed class ShutdownGuard
{
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;

    private readonly Func<bool> _uploadDue;
    private readonly Func<bool> _finishUploads;
    private readonly string _reason;
    private readonly Action<string> _log;
    private readonly WndProc _proc;    // kept alive: Windows calls it
    private IntPtr _hwnd;

    private ShutdownGuard(Func<bool> uploadDue, Func<bool> finishUploads, string reason, Action<string> log)
    {
        _uploadDue = uploadDue;
        _finishUploads = finishUploads;
        _reason = reason;
        _log = log;
        _proc = Proc;
    }

    /// <summary>Starts listening (on the UI thread, whose message loop delivers the question). Null off Windows.</summary>
    public static ShutdownGuard? Start(Func<bool> uploadDue, Func<bool> finishUploads, string reason, Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var guard = new ShutdownGuard(uploadDue, finishUploads, reason, log);
        try
        {
            var cls = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(guard._proc),
                hInstance = GetModuleHandle(null),
                lpszClassName = "InterfaceSyncShutdownGuard",
            };
            RegisterClassEx(ref cls);
            // A top-level (not message-only) window: only those are asked about shutting down. Never shown.
            guard._hwnd = CreateWindowEx(0, cls.lpszClassName, "Interface Sync", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, cls.hInstance, IntPtr.Zero);
            if (guard._hwnd == IntPtr.Zero) { log($"Couldn't watch for shutdown (error {Marshal.GetLastWin32Error()})."); return null; }
            // Be asked before other programs, so the cloud app is still running when the settings land in its folder.
            SetProcessShutdownParameters(0x3FF, 0);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ExternalException)
        {
            log($"Couldn't watch for shutdown: {e.Message}");
            return null;
        }
        return guard;
    }

    private IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_QUERYENDSESSION)
        {
            try
            {
                if (!_uploadDue()) _log("Windows is shutting down. Nothing was waiting to upload.");
                else
                {
                    _log("Windows is shutting down with settings that may not be in the cloud yet: finishing that first.");
                    ShutdownBlockReasonCreate(hwnd, _reason);
                    try { _log(_finishUploads() ? "Uploaded before shutdown." : "Couldn't upload everything before shutdown; it's uploaded when the computer starts again."); }
                    finally { ShutdownBlockReasonDestroy(hwnd); }
                }
            }
            catch (Exception e) { _log($"Upload before shutdown failed: {e.Message}"); }
            return 1;   // never refuse: Windows goes ahead once this returns
        }
        if (msg == WM_ENDSESSION) return IntPtr.Zero;
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX cls);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr hwnd, string reason);

    [DllImport("user32.dll")]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessShutdownParameters(uint level, uint flags);
}
