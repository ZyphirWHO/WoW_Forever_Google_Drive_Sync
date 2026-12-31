using System.Diagnostics;
using System.Runtime.InteropServices;

namespace InterfaceSync.Desktop;

/// <summary>What the watch needs to know about one running program.</summary>
internal interface IGameProbe
{
    bool HasEnded(int pid);

    /// <summary>Whether it has a window on screen (also minimised); null where that can't be told.</summary>
    bool? HasWindow(int pid);
}

/// <summary>
/// While the game runs, looks a few times a second (cheaply) whether its window or program is gone. The game's window
/// closes first and its program can take seconds more to save, so this notices a quit well before the regular check.
/// </summary>
internal sealed class GameCloseWatch(IGameProbe probe, Action<bool> closing, Action ended)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    /// <summary>The game can replace its window (changing graphics settings), so a gap this short means nothing.</summary>
    internal static readonly TimeSpan WindowGap = TimeSpan.FromMilliseconds(500);

    private readonly object _lock = new();
    private readonly HashSet<int> _sawWindow = [];
    private List<int> _pids = [];
    private DateTime? _goneSince;
    private bool _closing;

    public bool Watching { get { lock (_lock) return _pids.Count > 0; } }

    /// <summary>After each regular check: the game programs running now. None: nothing to watch.</summary>
    public void Track(IReadOnlyList<int> pids)
    {
        bool tell;
        lock (_lock)
        {
            _pids = [.. pids];
            _sawWindow.IntersectWith(pids);
            tell = _pids.Count == 0 && _closing;
            if (_pids.Count == 0) { _goneSince = null; _closing = false; }
        }
        if (tell) closing(false);
    }

    public void Step(DateTime now)
    {
        bool? tell = null, over = null;
        lock (_lock)
        {
            if (_pids.Count == 0) return;
            var alive = _pids.Where(p => !probe.HasEnded(p)).ToList();
            bool gone = true;
            foreach (var pid in alive)
            {
                var window = probe.HasWindow(pid);
                if (window == true) _sawWindow.Add(pid);
                if (window != false || !_sawWindow.Contains(pid)) gone = false;   // still starting, or can't be told
            }
            if (alive.Count == 0) { over = true; _pids = []; }
            _goneSince = gone ? _goneSince ?? now : null;
            bool isClosing = alive.Count == 0 || (_goneSince is { } since && now - since >= WindowGap);
            if (isClosing != _closing) tell = _closing = isClosing;
        }
        if (tell is { } t) closing(t);
        if (over == true) ended();
    }
}

internal sealed class GameProbe : IGameProbe
{
    private readonly Dictionary<int, IntPtr> _windows = [];

    public bool HasEnded(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return false; }
        catch (ArgumentException) { return true; }
        catch (Exception) { return false; }   // can't be told: the regular check decides
    }

    public bool? HasWindow(int pid)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (_windows.TryGetValue(pid, out var known) && IsMainWindow(known, pid)) return true;
        _windows.Remove(pid);
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsMainWindow(hwnd, pid)) return true;
            found = hwnd;
            return false;
        }, IntPtr.Zero);
        if (found == IntPtr.Zero) return false;
        _windows[pid] = found;
        return true;
    }

    private static bool IsMainWindow(IntPtr hwnd, int pid) =>
        GetWindowThreadProcessId(hwnd, out var owner) != 0 && owner == (uint)pid && IsWindowVisible(hwnd) && GetWindow(hwnd, GwOwner) == IntPtr.Zero;

    private const uint GwOwner = 4;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
}
