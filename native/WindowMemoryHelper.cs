// DSH Window Memory helper: tracks and restores the geometry of the DSH desktop main window.
// Built for .NET Framework 4.x csc (C# 5). No third-party dependencies.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal static class WindowMemoryHelper
{
    private const int SW_RESTORE = 9;
    private const int SW_SHOWMAXIMIZED = 3;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int MIN_WIDTH = 520;
    private const int MIN_HEIGHT = 600;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT wp);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int width, int height, bool repaint);
    [DllImport("kernel32.dll")]
    private static extern int GetLastError();
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder exe, ref uint size);

    private sealed class WindowState
    {
        public int X, Y, W, H;
        public bool Maximized;
        public bool Minimized;

        public WindowState Copy()
        {
            WindowState c = new WindowState();
            c.X = X; c.Y = Y; c.W = W; c.H = H;
            c.Maximized = Maximized; c.Minimized = Minimized;
            return c;
        }
    }

    private static long currentHwnd = 0;

    private static long NowMs()
    {
        return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
    }

    private static string IsoNow()
    {
        return DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
    }

    private static void Emit(string eventName, WindowState s, string extra)
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"event\":\"");
            sb.Append(eventName);
            sb.Append("\",\"at\":\"");
            sb.Append(IsoNow());
            sb.Append("\"");
            if (s != null)
            {
                sb.Append(",\"x\":").Append(s.X.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"y\":").Append(s.Y.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"width\":").Append(s.W.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"height\":").Append(s.H.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"maximized\":").Append(s.Maximized ? "true" : "false");
            }
            if (currentHwnd > 0) sb.Append(",\"hwnd\":").Append(currentHwnd.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(extra)) sb.Append(",\"detail\":\"").Append(extra.Replace("\\", "/").Replace("\"", "'")).Append("\"");
            sb.Append("}\n");
            Console.Out.Write(sb.ToString());
            Console.Out.Flush();
        }
        catch (Exception)
        {
            // stdout closed: parent is gone; the main loop notices the missing parent too.
        }
    }

    private static bool ParentAlive(int parentPid)
    {
        if (parentPid <= 0) return true;
        // An access-denied result does not mean the parent exited; only a definitively
        // missing process or a confirmed exit should end the watcher. Otherwise a
        // lower-integrity/sandboxed host would make the helper quit immediately.
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)parentPid);
        if (h != IntPtr.Zero) { CloseHandle(h); return true; }
        int openError = Marshal.GetLastWin32Error();
        try
        {
            using (Process p = Process.GetProcessById(parentPid))
            {
                if (p.HasExited) return false;
                return true;
            }
        }
        catch (ArgumentException)
        {
            return false; // PID does not exist: parent gone
        }
        catch (Exception)
        {
            return openError != 1168;
        }
    }

    private static string ProcessPath(uint pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            StringBuilder sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(h, 0, sb, ref size)) return sb.ToString();
            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private sealed class FoundWindow
    {
        public IntPtr Hwnd;
        public int Score;
        public long Area;
    }

    private static FoundWindow FindTarget(string processName)
    {
        FoundWindow best = null;
        EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
        {
            if (!IsWindowVisible(hwnd)) return true;
            StringBuilder cls = new StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            if (!string.Equals(cls.ToString(), "Chrome_WidgetWin_1", StringComparison.Ordinal)) return true;

            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            string image = ProcessPath(pid);
            if (image == null) return true;
            string exeName;
            try { exeName = Path.GetFileName(image); } catch (Exception) { return true; }
            if (!string.Equals(exeName, processName, StringComparison.OrdinalIgnoreCase)) return true;

            RECT r;
            if (!GetWindowRect(hwnd, out r)) return true;
            long area = (long)(r.Right - r.Left) * (long)(r.Bottom - r.Top);
            if (area < 5000) return true;

            StringBuilder title = new StringBuilder(512);
            GetWindowText(hwnd, title, title.Capacity);
            string t = title.ToString();
            int score = 0;
            if (t.Length > 0) score += 1;
            if (t.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) >= 0) score += 2;

            if (best == null || score > best.Score || (score == best.Score && area > best.Area))
            {
                FoundWindow f = new FoundWindow();
                f.Hwnd = hwnd;
                f.Score = score;
                f.Area = area;
                best = f;
            }
            return true;
        }, IntPtr.Zero);
        return best;
    }

    private static WindowState ReadWindow(IntPtr hwnd)
    {
        WindowState s = new WindowState();
        if (IsIconic(hwnd))
        {
            s.Minimized = true;
            return s;
        }
        WINDOWPLACEMENT wp = new WINDOWPLACEMENT();
        wp.length = Marshal.SizeOf(typeof(WINDOWPLACEMENT));
        bool placed = GetWindowPlacement(hwnd, ref wp);
        if (IsZoomed(hwnd) && placed)
        {
            s.X = wp.rcNormalPosition.Left;
            s.Y = wp.rcNormalPosition.Top;
            s.W = wp.rcNormalPosition.Right - wp.rcNormalPosition.Left;
            s.H = wp.rcNormalPosition.Bottom - wp.rcNormalPosition.Top;
            s.Maximized = true;
            return s;
        }
        RECT r;
        if (!GetWindowRect(hwnd, out r)) return null;
        s.X = r.Left;
        s.Y = r.Top;
        s.W = r.Right - r.Left;
        s.H = r.Bottom - r.Top;
        s.Maximized = false;
        return s;
    }

    private static bool SameState(WindowState a, WindowState b)
    {
        if (a == null || b == null) return false;
        return a.X == b.X && a.Y == b.Y && a.W == b.W && a.H == b.H && a.Maximized == b.Maximized;
    }

    private static string Serialize(WindowState s, string processName)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"version\":1,\"process\":\"");
        sb.Append(processName.Replace("\\", "\\\\").Replace("\"", "\\\""));
        sb.Append("\",\"x\":").Append(s.X.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"y\":").Append(s.Y.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"width\":").Append(s.W.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"height\":").Append(s.H.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"maximized\":").Append(s.Maximized ? "true" : "false");
        sb.Append(",\"updatedAt\":\"").Append(IsoNow()).Append("\"}");
        return sb.ToString();
    }

    private static string JsonString(string json, string key)
    {
        Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static int? JsonInt(string json, string key)
    {
        Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(-?\\d+)");
        if (!m.Success) return null;
        int value;
        if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return null;
        return value;
    }

    private static bool? JsonBool(string json, string key)
    {
        Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(true|false)");
        if (!m.Success) return null;
        return m.Groups[1].Value == "true";
    }

    private static WindowState LoadState(string path, string processName)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            string json = File.ReadAllText(path, Encoding.UTF8);
            string savedProcess = JsonString(json, "process");
            if (savedProcess != null && !string.Equals(savedProcess, processName, StringComparison.OrdinalIgnoreCase)) return null;
            int? x = JsonInt(json, "x"), y = JsonInt(json, "y"), w = JsonInt(json, "width"), h = JsonInt(json, "height");
            bool? max = JsonBool(json, "maximized");
            if (!x.HasValue || !y.HasValue || !w.HasValue || !h.HasValue) return null;
            if (w.Value < 100 || h.Value < 100 || w.Value > 100000 || h.Value > 100000) return null;
            if (Math.Abs((long)x.Value) > 100000 || Math.Abs((long)y.Value) > 100000) return null;
            WindowState s = new WindowState();
            s.X = x.Value; s.Y = y.Value; s.W = w.Value; s.H = h.Value;
            s.Maximized = max.HasValue && max.Value;
            return s;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void SaveState(string path, WindowState s, string processName)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + "." + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + ".tmp";
            File.WriteAllText(tmp, Serialize(s, processName), new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception)
            {
                File.Copy(tmp, path, true);
                try { File.Delete(tmp); } catch (Exception) { }
            }
        }
        catch (Exception ex)
        {
            Emit("save-error", s, ex.GetType().Name);
        }
    }

    // Keep a restored window on screen even after a display was removed or the scaling changed.
    private static WindowState Clamp(WindowState source)
    {
        WindowState s = source.Copy();
        s.Minimized = false;
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw <= 0) vw = 1024;
        if (vh <= 0) vh = 768;
        int minW = Math.Min(MIN_WIDTH, vw);
        int minH = Math.Min(MIN_HEIGHT, vh);
        s.W = Math.Max(minW, Math.Min(s.W, vw));
        s.H = Math.Max(minH, Math.Min(s.H, vh));
        const int visibleX = 120;
        const int visibleY = 60;
        if (s.X + s.W < vx + visibleX) s.X = vx;
        if (s.X > vx + vw - visibleX) s.X = vx + vw - s.W;
        if (s.Y + s.H < vy + visibleY) s.Y = vy;
        if (s.Y > vy + vh - visibleY) s.Y = vy + vh - s.H;
        return s;
    }

    private static bool Apply(IntPtr hwnd, WindowState target)
    {
        bool zoomed = IsZoomed(hwnd);
        bool iconic = IsIconic(hwnd);
        if (iconic)
        {
            ShowWindow(hwnd, SW_RESTORE);
        }
        else if (zoomed && !target.Maximized)
        {
            ShowWindow(hwnd, SW_RESTORE);
        }
        bool ok = SetWindowPos(hwnd, IntPtr.Zero, target.X, target.Y, target.W, target.H, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        if (!ok)
        {
            int err1 = GetLastError();
            bool ok2 = MoveWindow(hwnd, target.X, target.Y, target.W, target.H, true);
            if (!ok2) Emit("restore-error", target, "SetWindowPos=" + err1.ToString(CultureInfo.InvariantCulture) + ",MoveWindow=" + GetLastError().ToString(CultureInfo.InvariantCulture));
            ok = ok2;
        }
        if (target.Maximized)
        {
            ShowWindow(hwnd, SW_SHOWMAXIMIZED);
        }
        if (!ok)
        {
            // Win32 can report failure even when the requested geometry is already in place.
            WindowState now = ReadWindow(hwnd);
            if (now != null && Math.Abs(now.X - target.X) <= 2 && Math.Abs(now.Y - target.Y) <= 2 && Math.Abs(now.W - target.W) <= 2 && Math.Abs(now.H - target.H) <= 2) return true;
        }
        return ok;
    }

    private static void ConfigureDpi()
    {
        // Use system DPI awareness; the per-monitor-v2 context is rejected on some hosts when
        // invoked from a lower-integrity helper, and may leave SetWindowPos/MoveWindow failing.
        try { SetProcessDPIAware(); } catch (Exception) { }
    }

    private static int PrintCurrent(string processName)
    {
        ConfigureDpi();
        FoundWindow f = FindTarget(processName);
        if (f == null)
        {
            Console.Out.Write("{\"found\":false}\n");
            return 2;
        }
        WindowState s = ReadWindow(f.Hwnd);
        string json = Serialize(s, processName);
        string info = json.Insert(1, "\"found\":true,\"hwnd\":" + f.Hwnd.ToInt64().ToString(CultureInfo.InvariantCulture) + ",");
        Console.Out.Write(info);
        Console.Out.Write("\n");
        return 0;
    }

    private static bool TryParseState(string json, out WindowState state)
    {
        state = null;
        if (string.IsNullOrEmpty(json)) return false;
        int? x = JsonInt(json, "x"), y = JsonInt(json, "y"), w = JsonInt(json, "width"), h = JsonInt(json, "height");
        bool? max = JsonBool(json, "maximized");
        if (!x.HasValue || !y.HasValue || !w.HasValue || !h.HasValue) return false;
        if (w.Value < 100 || h.Value < 100 || w.Value > 100000 || h.Value > 100000) return false;
        if (Math.Abs((long)x.Value) > 100000 || Math.Abs((long)y.Value) > 100000) return false;
        WindowState s = new WindowState();
        s.X = x.Value; s.Y = y.Value; s.W = w.Value; s.H = h.Value;
        s.Maximized = max.HasValue && max.Value;
        return true;
    }

    // The helper observes geometry and applies the restore requested by the host on attach.
    // All state-file I/O is done by the Node host over stdout JSON lines.
    private static int Watch(string processName, WindowState desired, int pollMs, int debounceMs, int parentPid)
    {
        ConfigureDpi();
        if (desired != null) desired = Clamp(desired);
        WindowState lastObserved = null;
        WindowState lastSaved = null;
        WindowState pending = null;
        long lastChangeMs = 0;
        bool tracking = false;
        bool attached = false;
        IntPtr activeHwnd = IntPtr.Zero;

        while (true)
        {
            if (!ParentAlive(parentPid)) break;

            FoundWindow found = FindTarget(processName);
            if (found == null)
            {
                if (tracking)
                {
                    tracking = false;
                    attached = false;
                    activeHwnd = IntPtr.Zero;
                    lastObserved = null;
                    pending = null;
                    Emit("detached", null, null);
                }
                Thread.Sleep(pollMs);
                continue;
            }

            if (!tracking || activeHwnd != found.Hwnd)
            {
                tracking = true;
                activeHwnd = found.Hwnd;
                currentHwnd = found.Hwnd.ToInt64();
                attached = false;
            }

            if (!attached)
            {
                // The window may still be created at its default geometry; only adopt once it is visible
                // and has a usable rectangle. Minimized windows are left alone until restored.
                if (IsIconic(found.Hwnd)) { Thread.Sleep(pollMs); continue; }
                WindowState current = ReadWindow(found.Hwnd);
                if (current == null || current.W < 200 || current.H < 200) { Thread.Sleep(pollMs); continue; }

                if (desired != null)
                {
                    bool applied = Apply(found.Hwnd, desired);
                    WindowState after = ReadWindow(found.Hwnd);
                    if (after == null || after.Minimized) { Thread.Sleep(pollMs); continue; }
                    attached = true;
                    lastObserved = after.Copy();
                    lastSaved = after.Copy();
                    pending = null;
                    lastChangeMs = NowMs();
                    Emit(applied ? "restored" : "restore-failed", after, null);
                    desired = null; // restore only once per attached window
                }
                else
                {
                    attached = true;
                    lastObserved = current.Copy();
                    lastSaved = current.Copy();
                    pending = null;
                    lastChangeMs = NowMs();
                    Emit("adopted", current, null);
                }
                Thread.Sleep(pollMs);
                continue;
            }

            WindowState observed = ReadWindow(found.Hwnd);
            if (observed == null || observed.Minimized)
            {
                // Minimizing must not overwrite the last meaningful geometry.
                Thread.Sleep(pollMs);
                continue;
            }
            if (!SameState(observed, lastObserved))
            {
                lastObserved = observed.Copy();
                lastChangeMs = NowMs();
            }
            if (!SameState(lastObserved, lastSaved) && NowMs() - lastChangeMs >= debounceMs)
            {
                pending = lastObserved.Copy();
                lastSaved = pending.Copy();
                Emit("saved", pending, null);
            }
            Thread.Sleep(pollMs);
        }
        Emit("exiting", null, null);
        return 0;
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0) { Console.Error.WriteLine("usage: dsh-desktop-kit-window-helper watch --process <exe name> [--restore <json>] | get --process <exe name>"); return 2; }
            string mode = args[0];
            Dictionary<string, string> opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--")) continue;
                string key = args[i].Substring(2);
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) { opts[key] = args[i + 1]; i++; }
                else opts[key] = "true";
            }
            string processName = "DeepSeek Harness.exe";
            string v;
            if (opts.TryGetValue("process", out v) && !string.IsNullOrEmpty(v)) processName = v;

            if (mode == "get") return PrintCurrent(processName);

            if (mode == "watch")
            {
                int pollMs = 400, debounceMs = 500, parentPid = 0;
                int rx = 0, ry = 0, rw = 0, rh = 0; bool rmax = false; bool hasRestore = false;
                string sx, sy, sw, sh;
                if (opts.TryGetValue("restore-x", out sx) && opts.TryGetValue("restore-y", out sy) && opts.TryGetValue("restore-width", out sw) && opts.TryGetValue("restore-height", out sh))
                {
                    if (int.TryParse(sx, NumberStyles.Integer, CultureInfo.InvariantCulture, out rx) &&
                        int.TryParse(sy, NumberStyles.Integer, CultureInfo.InvariantCulture, out ry) &&
                        int.TryParse(sw, NumberStyles.Integer, CultureInfo.InvariantCulture, out rw) &&
                        int.TryParse(sh, NumberStyles.Integer, CultureInfo.InvariantCulture, out rh) && rw >= 100 && rh >= 100)
                    {
                        hasRestore = true;
                        string rm;
                        if (opts.TryGetValue("restore-maximized", out rm)) rmax = rm == "1" || rm == "true";
                    }
                }
                if (opts.TryGetValue("poll", out v)) int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out pollMs);
                if (opts.TryGetValue("debounce", out v)) int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out debounceMs);
                if (opts.TryGetValue("parent-pid", out v)) int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out parentPid);
                if (pollMs < 50) pollMs = 50; if (pollMs > 60000) pollMs = 60000;
                if (debounceMs < 50) debounceMs = 50; if (debounceMs > 60000) debounceMs = 60000;
                WindowState desired = null;
                if (hasRestore)
                {
                    desired = new WindowState();
                    desired.X = rx; desired.Y = ry; desired.W = rw; desired.H = rh; desired.Maximized = rmax;
                }
                return Watch(processName, desired, pollMs, debounceMs, parentPid);
            }
            Console.Error.WriteLine("unknown mode: " + mode);
            return 2;
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine(ex.ToString()); } catch (Exception) { }
            return 1;
        }
    }
}
