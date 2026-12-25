using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AutoClicker
{
    public enum MouseBtn { Left = 0, Right = 1, Middle = 2, X1 = 3, X2 = 4 }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public MOUSEINPUT mi; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData, flags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICE
        {
            public ushort usUsagePage, usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTHEADER
        {
            public uint dwType, dwSize;
            public IntPtr hDevice, wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWMOUSE
        {
            public uint usFlags; // 16 bits + alinhamento
            public uint ulButtons, ulRawButtons;
            public int lLastX, lLastY;
            public uint ulExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTMOUSE { public RAWINPUTHEADER header; public RAWMOUSE mouse; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POWER_THROTTLING { public uint Version, ControlMask, StateMask; }

        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] d, uint n, uint size);
        [DllImport("user32.dll")]
        public static extern uint GetRawInputData(IntPtr h, uint cmd, out RAWINPUTMOUSE data, ref uint size, uint headerSize);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        public static extern bool SetProcessInformation(IntPtr h, int cls, ref POWER_THROTTLING info, uint size);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);

        public const int WH_MOUSE_LL = 14;
        public const int WM_INPUT = 0x00FF, WM_HOTKEY = 0x0312;
        public const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202,
            WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205, WM_MBUTTONDOWN = 0x207, WM_MBUTTONUP = 0x208,
            WM_MOUSEWHEEL = 0x20A, WM_XBUTTONDOWN = 0x20B, WM_XBUTTONUP = 0x20C, WM_MOUSEHWHEEL = 0x20E;

        static readonly uint OwnPid = (uint)Process.GetCurrentProcess().Id;

        /// <summary>O ponto está sobre uma janela deste próprio aplicativo?</summary>
        public static bool IsOverOwnWindow(POINT p)
        {
            IntPtr h = WindowFromPoint(p);
            if (h == IntPtr.Zero) return false;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            return pid == OwnPid;
        }

        /// <summary>
        /// Temporizador de 1 ms, inclusive com a janela coberta pelo jogo
        /// (o Windows 11 reduz a precisão de janelas escondidas por padrão).
        /// </summary>
        public static void EnablePreciseTimers()
        {
            timeBeginPeriod(1);
            try
            {
                var s = new POWER_THROTTLING { Version = 1, ControlMask = 4, StateMask = 0 };
                SetProcessInformation(GetCurrentProcess(), 4, ref s, (uint)Marshal.SizeOf(s));
            }
            catch (EntryPointNotFoundException) { }
        }
    }

    internal static class Clock
    {
        public static long NowUs
        {
            get { return (long)(Stopwatch.GetTimestamp() * (1000000.0 / Stopwatch.Frequency)); }
        }

        /// <summary>Espera até o instante pedido. Devolve false se mandaram parar.</summary>
        public static bool WaitUntil(long targetUs, ManualResetEvent stop)
        {
            while (true)
            {
                long left = targetUs - NowUs;
                if (left <= 0) return !stop.WaitOne(0);
                if (left > 3000)
                {
                    int ms = (int)Math.Min((left - 2000) / 1000, 60000);
                    if (stop.WaitOne(Math.Max(1, ms))) return false;
                }
                else if (stop.WaitOne(0)) return false;
                else Thread.Sleep(0);
            }
        }
    }

    /// <summary>Envia eventos de mouse ao Windows e lembra quais botões estão pressionados.</summary>
    internal sealed class MouseSender
    {
        const uint MOVE = 1, ABSOLUTE = 0x8000, VIRTUALDESK = 0x4000;
        static readonly uint[] DownFlag = { 0x0002, 0x0008, 0x0020, 0x0080, 0x0080 };
        static readonly uint[] UpFlag = { 0x0004, 0x0010, 0x0040, 0x0100, 0x0100 };
        readonly bool[] held = new bool[5];

        static void Send(uint flags, int dx, int dy, uint data)
        {
            var i = new Native.INPUT[1];
            i[0].mi.dx = dx;
            i[0].mi.dy = dy;
            i[0].mi.dwFlags = flags;
            i[0].mi.mouseData = data;
            Native.SendInput(1, i, Marshal.SizeOf(typeof(Native.INPUT)));
        }

        static int Normalize(int px, int origin, int size)
        {
            return (int)Math.Ceiling((px - origin) * 65536.0 / size);
        }

        public void MoveTo(int x, int y)
        {
            int vx = Native.GetSystemMetrics(76), vy = Native.GetSystemMetrics(77);
            int vw = Native.GetSystemMetrics(78), vh = Native.GetSystemMetrics(79);
            x = Math.Max(vx, Math.Min(vx + vw - 1, x));
            y = Math.Max(vy, Math.Min(vy + vh - 1, y));
            Send(MOVE | ABSOLUTE | VIRTUALDESK, Normalize(x, vx, vw), Normalize(y, vy, vh), 0);
        }

        public void MoveBy(int dx, int dy) { Send(MOVE, dx, dy, 0); }

        static uint XData(int b) { return b == 3 ? 1u : b == 4 ? 2u : 0u; }

        public void Down(int b) { held[b] = true; Send(DownFlag[b], 0, 0, XData(b)); }

        public void Up(int b)
        {
            if (!held[b]) return;
            held[b] = false;
            Send(UpFlag[b], 0, 0, XData(b));
        }

        public void Wheel(int delta, bool horizontal)
        {
            Send(horizontal ? 0x1000u : 0x0800u, 0, 0, unchecked((uint)delta));
        }

        public void ReleaseAll() { for (int b = 0; b < 5; b++) Up(b); }
    }
}
