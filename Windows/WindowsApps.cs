using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Reelback;

internal static class WindowsApps
{
    public static RunningApp? CurrentWindow(RunningApp? previous)
    {
        var window = GetForegroundWindow();
        if (window == 0 || GetWindowThreadProcessId(window, out int pid) == 0) return null;
        // Opening the library or tray menu shouldn't replace the replay.
        if (pid == Environment.ProcessId || window == FindWindowW("Shell_TrayWnd", null))
        {
            if (previous == null || !OwnsWindow(previous)) return null;
            window = (nint)previous.Window;
            pid = previous.Pid;
        }
        if (window == GetShellWindow() || Area(window) == 0) return null;
        if (previous?.Window == window && previous.Pid == pid) return previous;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return new(process.ProcessName, pid, window);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null; // Process exited or is inaccessible.
        }
    }

    private static long Area(nint window)
    {
        const int owner = 4, exStyle = -20, toolWindow = 0x80, noActivate = 0x08000000, cloaked = 14;
        if (!IsWindowVisible(window) || IsIconic(window) || GetWindow(window, owner) != 0
            || (GetWindowLongW(window, exStyle) & (toolWindow | noActivate)) != 0
            || DwmGetWindowAttribute(window, cloaked, out int hidden, sizeof(int)) == 0 && hidden != 0
            || GetWindowDisplayAffinity(window, out int affinity) && affinity != 0) return 0;
        var (width, height) = ClientSize(window);
        return width < 2 || height < 2 ? 0 : (long)width * height;
    }

    public static RunningApp[] List(string[]? audioNames = null)
    {
        // One process snapshot gives us both the executable names (never window
        // titles) and the parents of browser/Electron audio helper processes.
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
        if (snapshot.IsInvalid || !Process32FirstW(snapshot, ref entry)) return [];
        var processes = new Dictionary<int, (string Name, int Parent)>();
        do
        {
            if (entry.Pid > 0 && entry.Pid != Environment.ProcessId)
                processes[entry.Pid] = (Path.GetFileNameWithoutExtension(entry.FileName), entry.Parent);
        } while (Process32NextW(snapshot, ref entry));

        var windows = new Dictionary<int, (long Handle, long Area)>();
        nint shell = GetShellWindow();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out int pid);
            if (!processes.ContainsKey(pid) || window == shell) return true;
            long area = Area(window);
            if (area == 0) return true;
            // Don't switch between equal-sized windows when the z-order changes.
            if (!windows.TryGetValue(pid, out var best) || area > best.Area || area == best.Area && window < best.Handle)
                windows[pid] = (window, area);
            return true;
        }, 0);

        // Only the picker needs a list of render sessions. During capture we
        // already know the names, even for a tray app that hasn't played yet.
        var candidates = audioNames == null ? WindowsAudio.Renderers() : processes
            .Where(p => audioNames.Contains(p.Value.Name, StringComparer.OrdinalIgnoreCase)).Select(p => p.Key);
        foreach (int pid in candidates)
        {
            if (!processes.TryGetValue(pid, out var process)) continue;
            // The loopback client includes descendants. Follow same-name parents
            // only, never an unrelated launcher. Guard against recycled PIDs.
            int root = pid;
            for (int i = 0; i < processes.Count && !windows.ContainsKey(root)
                && processes.TryGetValue(process.Parent, out var parent)
                && string.Equals(parent.Name, process.Name, StringComparison.OrdinalIgnoreCase); i++)
            {
                root = process.Parent;
                process = parent;
            }
            windows.TryAdd(root, default); // An audio source with no capturable window.
        }
        return windows.Select(pair => new RunningApp(processes[pair.Key].Name, pair.Key, pair.Value.Handle))
            .OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase).ThenBy(app => app.Pid).ToArray();
    }

    public static bool OwnsWindow(RunningApp app) => app.Window > 0 &&
        GetWindowThreadProcessId((nint)app.Window, out int owner) != 0 && owner == app.Pid;

    // gfxcapture captures the client area, without the window decorations.
    public static (int Width, int Height) ClientSize(nint window) =>
        GetClientRect(window, out var rect) ? (rect.Right, rect.Bottom) : default;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size, Usage, Pid;
        public nint Heap;
        public int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private delegate bool WindowCallback(nint window, nint parameter);
    [DllImport("kernel32.dll")] private static extern SafeFileHandle CreateToolhelp32Snapshot(int flags, int pid);
    [DllImport("kernel32.dll")] private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string className, string? name);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint window, out int affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
