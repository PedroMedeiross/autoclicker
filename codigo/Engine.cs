using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;

namespace AutoClicker
{
    /// <summary>Tarefa em segundo plano que pode ser parada a qualquer momento.</summary>
    internal abstract class Job
    {
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        protected readonly MouseSender Mouse = new MouseSender();
        int count;

        public int Count { get { return count; } }
        public event Action Finished;

        protected ManualResetEvent StopSignal { get { return stop; } }
        protected void Tick() { Interlocked.Increment(ref count); }
        protected abstract void Run();

        public void Start()
        {
            var t = new Thread(delegate()
            {
                try { Run(); }
                finally
                {
                    // Nunca deixar um botão preso depois de parar.
                    Mouse.ReleaseAll();
                    var f = Finished;
                    if (f != null) f();
                }
            });
            t.IsBackground = true;
            t.Priority = ThreadPriority.AboveNormal;
            worker = t;
            t.Start();
        }

        Thread worker;
        public void Stop() { stop.Set(); }
        public void StopAndWait() { stop.Set(); if (worker != null) worker.Join(1000); }
    }

    internal sealed class ClickJob : Job
    {
        public long IntervalUs = 100000;
        public MouseBtn Button = MouseBtn.Left;
        public bool Double;
        public int Limit; // 0 = até parar
        public POINT? Target;

        protected override void Run()
        {
            long interval = Math.Max(1000, IntervalUs);
            long step = Math.Min(15000, interval / (Double ? 5 : 2));
            int b = (int)Button;
            long next = Clock.NowUs;
            while (Clock.WaitUntil(next, StopSignal))
            {
                POINT p;
                Native.GetCursorPos(out p);
                if (Target.HasValue)
                {
                    if (p.X != Target.Value.X || p.Y != Target.Value.Y) Mouse.MoveTo(Target.Value.X, Target.Value.Y);
                    p = Target.Value;
                }
                // Não clicar no próprio aplicativo (senão ele apertaria os próprios botões).
                if (!Native.IsOverOwnWindow(p))
                {
                    for (int i = 0; i < (Double ? 2 : 1); i++)
                    {
                        if (i > 0 && !Clock.WaitUntil(Clock.NowUs + step, StopSignal)) return;
                        Mouse.Down(b);
                        bool go = Clock.WaitUntil(Clock.NowUs + step, StopSignal);
                        Mouse.Up(b);
                        if (!go) return;
                    }
                    Tick();
                    if (Limit > 0 && Count >= Limit) return;
                }
                next += interval;
                long now = Clock.NowUs;
                if (next < now - interval) next = now; // atrasou: não disparar rajada
            }
        }
    }

    internal enum EvKind { Move = 0, Rel = 1, Down = 2, Up = 3, Wheel = 4, HWheel = 5 }

    internal struct MacroEvent
    {
        public long T;        // microssegundos desde o começo
        public EvKind Kind;
        public int D;         // botão ou giro da roda
        public int X, Y;      // posição na tela, ou deslocamento quando Kind == Rel
        public bool Locked;   // o jogo estava prendendo o cursor (câmera 3D)
    }

    internal sealed class Macro
    {
        public string Name = "";
        public List<MacroEvent> Events = new List<MacroEvent>();

        public double Seconds { get { return Events.Count == 0 ? 0 : Events[Events.Count - 1].T / 1e6; } }

        public void Save(string path)
        {
            var sb = new StringBuilder("AUTOCLICKER-MACRO 1\r\n");
            foreach (var e in Events)
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4} {5}\r\n",
                    e.T, (int)e.Kind, e.D, e.X, e.Y, e.Locked ? 1 : 0);
            File.WriteAllText(path, sb.ToString());
        }

        public static Macro Load(string path)
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length == 0 || lines[0] != "AUTOCLICKER-MACRO 1") throw new FormatException("Arquivo de gravação inválido.");
            var m = new Macro { Name = Path.GetFileNameWithoutExtension(path) };
            var ci = CultureInfo.InvariantCulture;
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                var f = lines[i].Split(' ');
                if (f.Length != 6) throw new FormatException("Linha " + (i + 1) + " inválida.");
                var e = new MacroEvent
                {
                    T = long.Parse(f[0], ci), Kind = (EvKind)int.Parse(f[1], ci), D = int.Parse(f[2], ci),
                    X = int.Parse(f[3], ci), Y = int.Parse(f[4], ci), Locked = f[5] == "1"
                };
                if ((e.Kind == EvKind.Down || e.Kind == EvKind.Up) && (e.D < 0 || e.D > 4))
                    throw new FormatException("Linha " + (i + 1) + " inválida.");
                m.Events.Add(e);
            }
            return m;
        }
    }

    internal sealed class PlayJob : Job
    {
        public Macro Macro;
        public double Speed = 1;
        public int Limit;
        public long PauseUs;

        protected override void Run()
        {
            var skipped = new bool[5];
            while (true)
            {
                long start = Clock.NowUs;
                foreach (var e in Macro.Events)
                {
                    if (!Clock.WaitUntil(start + (long)(e.T / Speed), StopSignal)) return;
                    switch (e.Kind)
                    {
                        case EvKind.Move: Mouse.MoveTo(e.X, e.Y); break;
                        case EvKind.Rel: Mouse.MoveBy(e.X, e.Y); break;
                        case EvKind.Down:
                            if (!e.Locked) Mouse.MoveTo(e.X, e.Y);
                            POINT p;
                            Native.GetCursorPos(out p);
                            skipped[e.D] = Native.IsOverOwnWindow(p);
                            if (!skipped[e.D]) Mouse.Down(e.D);
                            break;
                        case EvKind.Up:
                            if (skipped[e.D]) break;
                            if (!e.Locked) Mouse.MoveTo(e.X, e.Y);
                            Mouse.Up(e.D);
                            break;
                        case EvKind.Wheel: Mouse.Wheel(e.D, false); break;
                        case EvKind.HWheel: Mouse.Wheel(e.D, true); break;
                    }
                }
                Mouse.ReleaseAll();
                Tick();
                if (Limit > 0 && Count >= Limit) return;
                // No mínimo 10 ms entre repetições para uma gravação curtíssima não travar o PC.
                if (!Clock.WaitUntil(Clock.NowUs + Math.Max(10000, PauseUs), StopSignal)) return;
            }
        }
    }

    /// <summary>
    /// Grava o mouse por dois caminhos ao mesmo tempo: a posição na tela e o movimento
    /// físico do aparelho. Jogos 3D prendem o cursor ao girar a câmera; nesses trechos a
    /// posição na tela não diz nada, então vale o movimento físico.
    /// </summary>
    internal sealed class Recorder
    {
        struct Raw
        {
            public MacroEvent E;
            public int BeforeX, BeforeY;
            public bool Mismatch, Injected;
        }

        readonly List<Raw> items = new List<Raw>();
        readonly bool[] down = new bool[5];
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        Thread thread;
        Dispatcher dispatcher;
        IntPtr hook;
        Native.HookProc proc; // referência viva para o coletor de lixo
        POINT lastPt;
        bool hasLast, failed;
        long startUs;

        public double Seconds { get { return (Clock.NowUs - startUs) / 1e6; } }

        public bool Start()
        {
            startUs = Clock.NowUs;
            thread = new Thread(ThreadMain);
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Start();
            ready.WaitOne();
            return !failed;
        }

        public Macro Stop()
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            thread.Join();
            return new Macro { Events = Build() };
        }

        void ThreadMain()
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            var prm = new HwndSourceParameters("AutoClickerRecorder") { ParentWindow = new IntPtr(-3), WindowStyle = 0 };
            using (var src = new HwndSource(prm))
            {
                src.AddHook(WndProc);
                RegisterRaw(0x100, src.Handle); // RIDEV_INPUTSINK: recebe mesmo com o jogo em foco
                proc = HookCallback;
                hook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, proc, Native.GetModuleHandle(null), 0);
                failed = hook == IntPtr.Zero;
                ready.Set();
                if (failed) return;
                Dispatcher.Run();
                Native.UnhookWindowsHookEx(hook);
                RegisterRaw(1, IntPtr.Zero); // RIDEV_REMOVE
            }
        }

        static void RegisterRaw(uint flags, IntPtr hwnd)
        {
            var d = new[] { new Native.RAWINPUTDEVICE { usUsagePage = 1, usUsage = 2, dwFlags = flags, hwndTarget = hwnd } };
            Native.RegisterRawInputDevices(d, 1, (uint)Marshal.SizeOf(typeof(Native.RAWINPUTDEVICE)));
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == Native.WM_INPUT)
            {
                Native.RAWINPUTMOUSE r;
                uint size = (uint)Marshal.SizeOf(typeof(Native.RAWINPUTMOUSE));
                uint got = Native.GetRawInputData(l, 0x10000003, out r, ref size,
                    (uint)Marshal.SizeOf(typeof(Native.RAWINPUTHEADER)));
                if (got != uint.MaxValue && r.header.dwType == 0 && (r.mouse.usFlags & 1) == 0
                    && (r.mouse.lLastX != 0 || r.mouse.lLastY != 0))
                    Add(EvKind.Rel, 0, r.mouse.lLastX, r.mouse.lLastY, new POINT(), false, false);
            }
            return IntPtr.Zero;
        }

        void Add(EvKind k, int d, int x, int y, POINT before, bool mismatch, bool injected)
        {
            items.Add(new Raw
            {
                E = new MacroEvent { T = Clock.NowUs - startUs, Kind = k, D = d, X = x, Y = y },
                BeforeX = before.X, BeforeY = before.Y, Mismatch = mismatch, Injected = injected
            });
        }

        IntPtr HookCallback(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                var m = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(Native.MSLLHOOKSTRUCT));
                Handle((int)w, m);
            }
            return Native.CallNextHookEx(hook, code, w, l);
        }

        void Handle(int msg, Native.MSLLHOOKSTRUCT m)
        {
            POINT before;
            Native.GetCursorPos(out before);
            bool injected = (m.flags & 1) != 0;
            int hi = (short)(m.mouseData >> 16);
            bool anyDown = Array.IndexOf(down, true) >= 0;

            switch (msg)
            {
                case Native.WM_MOUSEMOVE:
                    // Com o cursor livre, a posição atual é a do último evento. Se não for,
                    // alguém (o jogo) puxou o cursor de volta.
                    bool moved = m.pt.X != before.X || m.pt.Y != before.Y;
                    bool mismatch = hasLast && moved && (before.X != lastPt.X || before.Y != lastPt.Y)
                        && Native.MonitorFromPoint(lastPt, 0) != IntPtr.Zero;
                    lastPt = m.pt;
                    hasLast = true;
                    if (anyDown || !Native.IsOverOwnWindow(m.pt))
                        Add(EvKind.Move, 0, m.pt.X, m.pt.Y, before, mismatch, injected);
                    break;
                case Native.WM_LBUTTONDOWN: Press(0, m.pt); break;
                case Native.WM_RBUTTONDOWN: Press(1, m.pt); break;
                case Native.WM_MBUTTONDOWN: Press(2, m.pt); break;
                case Native.WM_XBUTTONDOWN: Press(hi == 1 ? 3 : 4, m.pt); break;
                case Native.WM_LBUTTONUP: Release(0, m.pt); break;
                case Native.WM_RBUTTONUP: Release(1, m.pt); break;
                case Native.WM_MBUTTONUP: Release(2, m.pt); break;
                case Native.WM_XBUTTONUP: Release(hi == 1 ? 3 : 4, m.pt); break;
                case Native.WM_MOUSEWHEEL:
                case Native.WM_MOUSEHWHEEL:
                    if (!Native.IsOverOwnWindow(m.pt))
                        Add(msg == Native.WM_MOUSEWHEEL ? EvKind.Wheel : EvKind.HWheel, hi, m.pt.X, m.pt.Y, before, false, injected);
                    break;
            }
        }

        void Press(int b, POINT p)
        {
            if (Native.IsOverOwnWindow(p)) return;
            down[b] = true;
            Add(EvKind.Down, b, p.X, p.Y, p, false, false);
        }

        void Release(int b, POINT p)
        {
            if (!down[b]) return; // apertado antes de gravar, ou em cima deste aplicativo
            down[b] = false;
            Add(EvKind.Up, b, p.X, p.Y, p, false, false);
        }

        List<MacroEvent> Build()
        {
            // Se o mouse de verdade se moveu, movimentos sintéticos são do jogo recentralizando.
            bool real = items.Exists(delegate(Raw r) { return r.E.Kind == EvKind.Move && !r.Injected; });
            if (real) items.RemoveAll(delegate(Raw r) { return r.E.Kind == EvKind.Move && r.Injected; });

            var locked = FindLocked();
            var result = new List<MacroEvent>();
            for (int i = 0; i < items.Count; i++)
            {
                var e = items[i].E;
                e.Locked = locked[i];
                if (e.Kind == EvKind.Rel && !e.Locked) continue;
                if (e.Kind == EvKind.Move && e.Locked) continue;

                // Mouses de 1000 Hz geram pontos demais: juntar em passos de 4 ms.
                int last = result.Count - 1;
                if (last > 0 && result[last].Kind == e.Kind && result[last - 1].Kind == e.Kind
                    && (e.Kind == EvKind.Move || e.Kind == EvKind.Rel) && e.T - result[last - 1].T < 4000)
                {
                    if (e.Kind == EvKind.Rel) { e.X += result[last].X; e.Y += result[last].Y; }
                    result[last] = e;
                }
                else result.Add(e);
            }

            for (int b = 0; b < 5; b++)
                if (down[b])
                {
                    POINT p;
                    Native.GetCursorPos(out p);
                    result.Add(new MacroEvent
                    {
                        T = Clock.NowUs - startUs, Kind = EvKind.Up, D = b, X = p.X, Y = p.Y, Locked = true
                    });
                }

            if (result.Count > 0)
            {
                long t0 = result[0].T;
                for (int i = 0; i < result.Count; i++) { var e = result[i]; e.T -= t0; result[i] = e; }
            }
            return result;
        }

        /// <summary>Decide, trecho a trecho, onde o cursor estava preso pelo jogo.</summary>
        bool[] FindLocked()
        {
            var locked = new bool[items.Count];
            int from = 0;
            bool carry = false;
            for (int i = 0; i <= items.Count; i++)
            {
                bool edge = i == items.Count || items[i].E.Kind == EvKind.Down || items[i].E.Kind == EvKind.Up;
                if (!edge) continue;
                carry = MarkSegment(from, i, locked, carry);
                if (i < items.Count) locked[i] = carry;
                from = i + 1;
            }
            return locked;
        }

        bool MarkSegment(int from, int to, bool[] locked, bool carry)
        {
            var moves = new List<int>();
            bool hasRel = false;
            for (int i = from; i < to; i++)
            {
                if (items[i].E.Kind == EvKind.Move) moves.Add(i);
                else if (items[i].E.Kind == EvKind.Rel) hasRel = true;
            }
            if (moves.Count == 0)
            {
                for (int i = from; i < to; i++) locked[i] = carry;
                return carry;
            }

            var state = new bool[moves.Count];
            for (int k = 0; k < moves.Count; k++)
            {
                int a = Math.Max(0, k - 4), b = Math.Min(moves.Count - 1, k + 4), hits = 0;
                for (int j = a; j <= b; j++) if (items[moves[j]].Mismatch) hits++;
                state[k] = hits * 2 > b - a + 1;
            }

            int m = 0;
            for (int i = from; i < to; i++)
            {
                while (m < moves.Count - 1 && moves[m] < i) m++;
                locked[i] = state[m];
                if (!hasRel && locked[i] && items[i].E.Kind == EvKind.Move)
                {
                    // Aparelho sem movimento físico relativo (ex.: mesa digitalizadora).
                    var r = items[i];
                    r.E.Kind = EvKind.Rel;
                    r.E.X -= r.BeforeX;
                    r.E.Y -= r.BeforeY;
                    items[i] = r;
                }
            }
            return state[state.Length - 1];
        }
    }
}
