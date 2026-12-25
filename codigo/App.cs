using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

[assembly: AssemblyTitle("AutoClicker")]
[assembly: AssemblyProduct("AutoClicker")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace AutoClicker
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (var mutex = new Mutex(true, "AutoClickerLocal", out first))
            {
                if (!first)
                {
                    MessageBox.Show("O AutoClicker já está aberto.", "AutoClicker");
                    return;
                }
                Native.EnablePreciseTimers();
                Window w;
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"))
                    w = (Window)XamlReader.Load(s);
                var app = new Application();
                var c = new Controller(w);
                app.Run(w);
                GC.KeepAlive(c);
            }
        }
    }

    internal enum Mode { Idle, Clicking, Recording, Playing, Picking, Binding }

    internal sealed class Controller
    {
        static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");
        // Sempre em Documentos, para as gravações continuarem lá se o .exe mudar de lugar.
        static readonly string Dir = Environment.GetEnvironmentVariable("AUTOCLICKER_DADOS")
            ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoClicker");
        static readonly string MacroDir = System.IO.Path.Combine(Dir, "gravacoes");
        static readonly string ConfigPath = System.IO.Path.Combine(Dir, "config.txt");
        static readonly string[] KeyLabels = { "Clicar", "Gravar", "Reproduzir" };

        readonly Window win;
        readonly TextBox min, sec, ms, count, macroName, pauseSec, pauseMs, mCount;
        readonly TextBlock rate, pointText, info, empty, status;
        readonly RadioButton tabClick, tabMacro, posFixed, times, mTimes;
        readonly Button click, record, play, pick, rename, delete;
        readonly Button[] keyButtons = new Button[3];
        readonly CheckBox top;
        readonly ListBox list;
        readonly Canvas preview;
        readonly Ellipse dot;
        readonly DispatcherTimer timer;

        readonly Key[] keys = { Key.F6, Key.F7, Key.F8 };
        readonly bool[] keyOk = new bool[3];
        IntPtr hwnd;
        Mode mode = Mode.Idle;
        Job job;
        Recorder recorder;
        Macro current;
        POINT? point;
        int bindingIndex;
        bool loadingList;
        string savedMacro; // última gravação usada
        IntPtr pickHook;
        Native.HookProc pickProc;
        bool swallowUp;

        T F<T>(string name) where T : class
        {
            var o = win.FindName(name) as T;
            if (o == null) throw new InvalidOperationException("Controle ausente: " + name);
            return o;
        }

        Brush Res(string k) { return (Brush)win.Resources[k]; }

        public Controller(Window w)
        {
            win = w;
            min = F<TextBox>("Min"); sec = F<TextBox>("Sec"); ms = F<TextBox>("Ms"); count = F<TextBox>("Count");
            macroName = F<TextBox>("MacroName"); pauseSec = F<TextBox>("PauseSec"); pauseMs = F<TextBox>("PauseMs");
            mCount = F<TextBox>("MCount");
            rate = F<TextBlock>("Rate"); pointText = F<TextBlock>("PointText"); info = F<TextBlock>("Info");
            empty = F<TextBlock>("Empty"); status = F<TextBlock>("Status");
            tabClick = F<RadioButton>("TabClick"); tabMacro = F<RadioButton>("TabMacro"); posFixed = F<RadioButton>("PosFixed");
            times = F<RadioButton>("Times"); mTimes = F<RadioButton>("MTimes");
            click = F<Button>("Click"); record = F<Button>("Record"); play = F<Button>("Play"); pick = F<Button>("Pick");
            rename = F<Button>("Rename"); delete = F<Button>("Delete");
            for (int i = 0; i < 3; i++) keyButtons[i] = F<Button>("Key" + i);
            top = F<CheckBox>("Top"); list = F<ListBox>("List"); preview = F<Canvas>("Preview"); dot = F<Ellipse>("Dot");

            string moveError = MoveOldData();
            LoadConfig();

            foreach (var t in new[] { min, sec, ms, count, pauseSec, pauseMs, mCount }) Numeric(t);
            foreach (var t in new[] { min, sec, ms }) t.TextChanged += delegate { ShowRate(); };
            F<RadioButton>("Dbl").Checked += delegate { ShowRate(); };
            F<RadioButton>("Single").Checked += delegate { ShowRate(); };

            tabClick.Checked += delegate { ShowTab(); };
            tabMacro.Checked += delegate { ShowTab(); };
            posFixed.Checked += delegate { ShowOptions(); };
            posFixed.Unchecked += delegate { ShowOptions(); };
            times.Checked += delegate { ShowOptions(); };
            times.Unchecked += delegate { ShowOptions(); };
            mTimes.Checked += delegate { ShowOptions(); };
            mTimes.Unchecked += delegate { ShowOptions(); };
            top.Click += delegate { win.Topmost = top.IsChecked == true; };

            click.Click += delegate { Toggle(0); };
            record.Click += delegate { Toggle(1); };
            play.Click += delegate { Toggle(2); };
            pick.Click += delegate { if (mode == Mode.Picking) EndPick(null); else BeginPick(); };
            rename.Click += delegate { RenameMacro(); };
            macroName.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) RenameMacro(); };
            delete.Click += delegate { DeleteMacro(); };
            F<Button>("Import").Click += delegate { ImportMacros(); };
            F<Button>("Export").Click += delegate { ExportMacro(); };
            F<Button>("Folder").Click += delegate { OpenFolder(); };
            list.SelectionChanged += delegate { if (!loadingList) SelectMacro(); };
            for (int i = 0; i < 3; i++) { int n = i; keyButtons[i].Click += delegate { BeginBind(n); }; }
            win.PreviewKeyDown += OnKey;

            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += delegate { ShowProgress(); };

            win.SourceInitialized += delegate
            {
                hwnd = new WindowInteropHelper(win).Handle;
                HwndSource.FromHwnd(hwnd).AddHook(WndProc);
                int on = 1;
                Native.DwmSetWindowAttribute(hwnd, 20, ref on, 4);
                RegisterKeys();
            };
            win.Closing += delegate
            {
                if (job != null) job.StopAndWait();
                if (mode == Mode.Recording) recorder.Stop();
                if (mode == Mode.Picking) EndPick(null);
                SaveConfig();
            };

            win.Topmost = top.IsChecked == true;
            ShowTab();
            ShowOptions();
            ShowRate();
            ShowPoint();
            LoadList(savedMacro);
            Refresh();
            if (moveError != null) Say(moveError, "Rec");
        }

        // ---------- começar e parar ----------

        void Toggle(int action)
        {
            // Com algo rodando, qualquer atalho para tudo.
            if (mode != Mode.Idle) { StopAll(); return; }
            if (!keyOk[action])
            {
                Say(keys[action] + " já está em uso por outro programa. Clique em \"" + KeyLabels[action]
                    + "\" ao lado de Atalhos e escolha outra tecla.", "Rec");
                return;
            }
            if (action == 0) StartClicking();
            else if (action == 1) StartRecording();
            else StartPlaying();
        }

        void StopAll()
        {
            switch (mode)
            {
                case Mode.Clicking:
                case Mode.Playing: job.Stop(); break;
                case Mode.Recording: FinishRecording(); break;
                case Mode.Picking: EndPick(null); break;
                case Mode.Binding: EndBind(); break;
            }
        }

        void StartClicking()
        {
            long us = IntervalUs();
            if (us < 1000) { Say("Coloque pelo menos 1 milissegundo entre os cliques.", "Rec"); return; }
            if (posFixed.IsChecked == true && !point.HasValue) { Say("Escolha primeiro o ponto onde clicar.", "Rec"); return; }
            int limit = times.IsChecked == true ? Num(count) : 0;
            if (times.IsChecked == true && limit < 1) { Say("Coloque quantos cliques você quer.", "Rec"); return; }
            RunJob(new ClickJob
            {
                IntervalUs = us,
                Button = F<RadioButton>("BtnR").IsChecked == true ? MouseBtn.Right
                    : F<RadioButton>("BtnM").IsChecked == true ? MouseBtn.Middle : MouseBtn.Left,
                Double = F<RadioButton>("Dbl").IsChecked == true,
                Limit = limit,
                Target = posFixed.IsChecked == true ? point : null
            }, Mode.Clicking);
        }

        void StartPlaying()
        {
            if (current == null || current.Events.Count == 0)
            {
                tabMacro.IsChecked = true;
                Say("Grave um movimento primeiro: aperte " + keys[1] + ".", "Rec");
                return;
            }
            int limit = mTimes.IsChecked == true ? Num(mCount) : 0;
            if (mTimes.IsChecked == true && limit < 1) { Say("Coloque quantas repetições você quer.", "Rec"); return; }
            RunJob(new PlayJob
            {
                Macro = current,
                Limit = limit,
                Speed = F<RadioButton>("Sp05").IsChecked == true ? 0.5 : F<RadioButton>("Sp15").IsChecked == true ? 1.5
                    : F<RadioButton>("Sp2").IsChecked == true ? 2 : 1,
                PauseUs = (Num(pauseSec) * 1000L + Num(pauseMs)) * 1000L
            }, Mode.Playing);
        }

        void RunJob(Job j, Mode m)
        {
            job = j;
            j.Finished += delegate
            {
                win.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (job != j) return;
                    string done = m == Mode.Clicking ? Plural(j.Count, "clique feito", "cliques feitos")
                        : Plural(j.Count, "repetição completa", "repetições completas");
                    job = null;
                    SetMode(Mode.Idle);
                    Say("Parado. " + done + ".", "Line");
                }));
            };
            SetMode(m);
            j.Start();
        }

        void StartRecording()
        {
            tabMacro.IsChecked = true;
            recorder = new Recorder();
            if (!recorder.Start()) { Say("O Windows não deixou gravar o mouse. Feche e abra o aplicativo.", "Rec"); return; }
            SetMode(Mode.Recording);
        }

        void FinishRecording()
        {
            var m = recorder.Stop();
            SetMode(Mode.Idle);
            if (m.Events.Count == 0) { Say("Nada foi gravado: o mouse não se mexeu fora deste aplicativo.", "Rec"); return; }
            try
            {
                int n = 1;
                while (File.Exists(PathOf("Gravação " + n))) n++;
                m.Name = "Gravação " + n;
                Directory.CreateDirectory(MacroDir);
                m.Save(PathOf(m.Name));
                LoadList(m.Name);
                macroName.Focus();
                macroName.SelectAll();
                Say("Salvo como \"" + m.Name + "\". Se quiser, troque o nome acima e aperte Salvar nome. " + keys[2] + " reproduz.", "Line");
            }
            catch (Exception ex)
            {
                current = m; // ainda dá para reproduzir nesta sessão
                ShowMacro();
                Say("Gravado, mas ainda não salvo: " + ex.Message + " Aperte Salvar nome para tentar de novo.", "Rec");
            }
        }

        void SetMode(Mode m)
        {
            mode = m;
            if (m == Mode.Clicking || m == Mode.Playing || m == Mode.Recording) timer.Start(); else timer.Stop();
            Refresh();
            ShowProgress();
        }

        // ---------- textos da tela ----------

        void Say(string text, string color) { status.Text = text; dot.Fill = Res(color); }

        void Refresh()
        {
            bool idle = mode == Mode.Idle;
            click.Content = (mode == Mode.Clicking ? "Parar" : "Começar a clicar") + "  (" + keys[0] + ")";
            record.Content = (mode == Mode.Recording ? "Parar" : "Gravar") + "  (" + keys[1] + ")";
            play.Content = (mode == Mode.Playing ? "Parar" : "Reproduzir") + "  (" + keys[2] + ")";
            click.IsEnabled = idle || mode == Mode.Clicking;
            record.IsEnabled = idle || mode == Mode.Recording;
            play.IsEnabled = mode == Mode.Playing || (idle && current != null);
            pick.Content = mode == Mode.Picking ? "Cancelar" : "Escolher ponto";
            pick.IsEnabled = idle || mode == Mode.Picking;
            list.IsEnabled = F<Button>("Import").IsEnabled = idle;
            F<Button>("Export").IsEnabled = idle && current != null;
            rename.IsEnabled = delete.IsEnabled = macroName.IsEnabled = idle && current != null;
            for (int i = 0; i < 3; i++)
            {
                keyButtons[i].Content = mode == Mode.Binding && bindingIndex == i ? "Aperte a tecla…" : KeyLabels[i] + " " + keys[i];
                keyButtons[i].Foreground = keyOk[i] || hwnd == IntPtr.Zero ? Res("Ink") : Res("Rec");
                keyButtons[i].IsEnabled = idle || (mode == Mode.Binding && bindingIndex == i);
            }
            empty.Text = "Aperte " + keys[1] + ", faça o movimento no jogo (por exemplo, segurar o botão direito e arrastar) e aperte "
                + keys[1] + " de novo.";
        }

        void ShowProgress()
        {
            if (mode == Mode.Clicking)
                Say("Clicando: " + Plural(job.Count, "clique", "cliques") + ". " + keys[0] + " para.", "Go");
            else if (mode == Mode.Playing)
                Say("Reproduzindo: " + Plural(job.Count, "repetição completa", "repetições completas") + ". " + keys[2] + " para.", "Go");
            else if (mode == Mode.Recording)
                Say("Gravando há " + recorder.Seconds.ToString("0.0", Br) + " s. " + keys[1] + " termina.", "Rec");
        }

        static string Plural(int n, string one, string many) { return n.ToString("N0", Br) + " " + (n == 1 ? one : many); }

        void ShowTab()
        {
            bool c = tabClick.IsChecked == true;
            F<StackPanel>("PanelClick").Visibility = c ? Visibility.Visible : Visibility.Collapsed;
            F<StackPanel>("PanelMacro").Visibility = c ? Visibility.Collapsed : Visibility.Visible;
        }

        void ShowOptions()
        {
            F<DockPanel>("FixedRow").Visibility = posFixed.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            count.IsEnabled = times.IsChecked == true;
            mCount.IsEnabled = mTimes.IsChecked == true;
        }

        void ShowRate()
        {
            long us = IntervalUs();
            if (us < 1000) { rate.Text = "Coloque pelo menos 1 milissegundo"; rate.Foreground = Res("Rec"); return; }
            rate.Foreground = Res("Ink");
            double perSec = 1e6 / us;
            string what = F<RadioButton>("Dbl").IsChecked == true ? "clique duplo" : "clique";
            if (perSec >= 1)
                rate.Text = (perSec > 200 ? "Até " : "Cerca de ") + perSec.ToString("0.#", Br) + " " + (perSec < 1.05 ? what : what == "clique" ? "cliques" : "cliques duplos") + " por segundo"
                    + (perSec > 200 ? ", se o PC acompanhar" : "");
            else
                rate.Text = "Um " + what + " a cada " + (us / 1e6).ToString("0.###", Br) + " segundos";
        }

        void ShowPoint()
        {
            pointText.Text = point.HasValue ? "Ponto: " + point.Value.X + " × " + point.Value.Y : "Nenhum ponto escolhido";
        }

        // ---------- números ----------

        static int Num(TextBox t) { int v; return int.TryParse(t.Text, NumberStyles.None, CultureInfo.InvariantCulture, out v) ? v : 0; }

        long IntervalUs() { return ((Num(min) * 60L + Num(sec)) * 1000L + Num(ms)) * 1000L; }

        static bool Digits(string s) { foreach (char c in s) if (c < '0' || c > '9') return false; return true; }

        static void Numeric(TextBox t)
        {
            t.PreviewTextInput += delegate(object s, TextCompositionEventArgs e) { e.Handled = !Digits(e.Text); };
            t.PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Space) e.Handled = true; };
            DataObject.AddPastingHandler(t, delegate(object s, DataObjectPastingEventArgs e)
            {
                var txt = e.DataObject.GetData(DataFormats.UnicodeText) as string;
                if (txt == null || !Digits(txt)) e.CancelCommand();
            });
            t.GotKeyboardFocus += delegate { t.Dispatcher.BeginInvoke(new Action(t.SelectAll), DispatcherPriority.Input); };
            t.LostKeyboardFocus += delegate { if (t.Text.Length == 0) t.Text = "0"; };
        }

        // ---------- escolher ponto na tela ----------

        void BeginPick()
        {
            pickProc = PickCallback;
            swallowUp = false;
            pickHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, pickProc, Native.GetModuleHandle(null), 0);
            if (pickHook == IntPtr.Zero) { Say("O Windows não deixou capturar o ponto.", "Rec"); return; }
            SetMode(Mode.Picking);
            Say("Clique na tela, no lugar onde os cliques devem acontecer.", "Go");
        }

        IntPtr PickCallback(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                int msg = (int)w;
                if (msg == Native.WM_LBUTTONDOWN)
                {
                    POINT p;
                    Native.GetCursorPos(out p);
                    if (!Native.IsOverOwnWindow(p))
                    {
                        point = p;
                        swallowUp = true;
                        return new IntPtr(1); // o jogo não recebe este clique
                    }
                }
                else if (msg == Native.WM_LBUTTONUP && swallowUp)
                {
                    win.Dispatcher.BeginInvoke(new Action(delegate { EndPick(point); }));
                    return new IntPtr(1);
                }
            }
            return Native.CallNextHookEx(pickHook, code, w, l);
        }

        void EndPick(POINT? p)
        {
            if (mode != Mode.Picking) return;
            Native.UnhookWindowsHookEx(pickHook);
            SetMode(Mode.Idle);
            ShowPoint();
            Say(p.HasValue ? "Ponto escolhido. Aperte " + keys[0] + " para começar." : "Parado", "Line");
        }

        // ---------- atalhos ----------

        void RegisterKeys()
        {
            string bad = "";
            for (int i = 0; i < 3; i++)
            {
                Native.UnregisterHotKey(hwnd, i + 1);
                keyOk[i] = Native.RegisterHotKey(hwnd, i + 1, 0x4000, (uint)KeyInterop.VirtualKeyFromKey(keys[i]));
                if (!keyOk[i]) bad += (bad == "" ? "" : ", ") + keys[i];
            }
            Refresh();
            if (bad != "") Say("Em uso por outro programa: " + bad + ". Clique no atalho abaixo para trocar.", "Rec");
        }

        void BeginBind(int i)
        {
            if (mode == Mode.Binding) { EndBind(); return; }
            for (int k = 0; k < 3; k++) Native.UnregisterHotKey(hwnd, k + 1);
            bindingIndex = i;
            SetMode(Mode.Binding);
            Say("Aperte a nova tecla para \"" + KeyLabels[i] + "\". Esc cancela.", "Go");
        }

        void EndBind()
        {
            SetMode(Mode.Idle);
            Say("Parado", "Line");
            RegisterKeys();
        }

        static bool Allowed(Key k)
        {
            return (k >= Key.F1 && k <= Key.F11) || (k >= Key.NumPad0 && k <= Key.Divide) || k == Key.Insert || k == Key.Home
                || k == Key.End || k == Key.PageUp || k == Key.PageDown || k == Key.Pause || k == Key.Scroll;
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            if (mode != Mode.Binding) return;
            e.Handled = true;
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (k == Key.Escape) { EndBind(); return; }
            if (!Allowed(k)) { Say("Use F1 a F11, o teclado numérico, Insert, Home, End, Page Up, Page Down ou Pause.", "Rec"); return; }
            int other = Array.IndexOf(keys, k);
            if (other >= 0 && other != bindingIndex) { Say(k + " já é o atalho de \"" + KeyLabels[other] + "\". Escolha outra.", "Rec"); return; }
            keys[bindingIndex] = k;
            EndBind();
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == Native.WM_HOTKEY) { handled = true; Toggle((int)w - 1); }
            return IntPtr.Zero;
        }

        // ---------- gravações ----------

        static string PathOf(string name) { return System.IO.Path.Combine(MacroDir, name + ".macro"); }

        void LoadList(string select)
        {
            loadingList = true;
            list.Items.Clear();
            if (Directory.Exists(MacroDir))
            {
                var files = new List<FileInfo>(new DirectoryInfo(MacroDir).GetFiles("*.macro"));
                files.Sort(delegate(FileInfo a, FileInfo b) { return b.CreationTimeUtc.CompareTo(a.CreationTimeUtc); });
                foreach (var f in files) list.Items.Add(System.IO.Path.GetFileNameWithoutExtension(f.Name));
            }
            if (select != null && list.Items.Contains(select)) list.SelectedItem = select;
            else if (list.Items.Count > 0) list.SelectedIndex = 0;
            loadingList = false;
            SelectMacro();
        }

        void SelectMacro()
        {
            current = null;
            var name = list.SelectedItem as string;
            if (name != null)
            {
                list.ScrollIntoView(name);
                try { current = Macro.Load(PathOf(name)); }
                catch (Exception ex) { Say("Não foi possível abrir \"" + name + "\": " + ex.Message, "Rec"); }
            }
            ShowMacro();
            Refresh();
        }

        void RenameMacro()
        {
            if (current == null || mode != Mode.Idle) return;
            string name = macroName.Text.Trim();
            bool onDisk = File.Exists(PathOf(current.Name));
            if (onDisk && name == current.Name) { Say("\"" + name + "\" já está salva.", "Line"); return; }
            if (name.Length == 0 || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            {
                Say("O nome não pode ficar vazio nem usar \\ / : * ? \" < > |", "Rec");
                return;
            }
            try
            {
                // Mudar só maiúsculas/minúsculas é o mesmo arquivo para o Windows.
                if (File.Exists(PathOf(name)) && !(onDisk && string.Equals(name, current.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    Say("Já existe uma gravação com esse nome.", "Rec");
                    return;
                }
                Directory.CreateDirectory(MacroDir);
                if (onDisk) File.Move(PathOf(current.Name), PathOf(name)); else current.Save(PathOf(name));
                LoadList(name);
                Say("Salva como \"" + name + "\".", "Line");
            }
            catch (Exception ex) { Say("Não foi possível salvar: " + ex.Message, "Rec"); }
        }

        void DeleteMacro()
        {
            if (current == null) return;
            if (MessageBox.Show(win, "Excluir \"" + current.Name + "\"? Não dá para desfazer.", "Excluir gravação",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try
            {
                File.Delete(PathOf(current.Name));
                LoadList(null);
                Say("Gravação excluída.", "Line");
            }
            catch (Exception ex) { Say("Não foi possível excluir: " + ex.Message, "Rec"); }
        }

        static string FreeName(string name)
        {
            string free = name;
            for (int n = 2; File.Exists(PathOf(free)); n++) free = name + " (" + n + ")";
            return free;
        }

        void ImportMacros()
        {
            var d = new Microsoft.Win32.OpenFileDialog { Title = "Importar gravações", Filter = "Gravações do AutoClicker|*.macro", Multiselect = true };
            if (d.ShowDialog(win) != true || mode != Mode.Idle) return;
            string last = null, error = null;
            int ok = 0;
            foreach (var file in d.FileNames)
            {
                try
                {
                    var m = Macro.Load(file); // recusa arquivos que não são gravações
                    Directory.CreateDirectory(MacroDir);
                    last = FreeName(m.Name);
                    m.Save(PathOf(last));
                    ok++;
                }
                catch (Exception ex) { error = "Não foi possível importar \"" + System.IO.Path.GetFileName(file) + "\": " + ex.Message; }
            }
            if (ok > 0) LoadList(last);
            if (error != null) Say(error, "Rec");
            else Say(Plural(ok, "gravação importada", "gravações importadas") + ".", "Line");
        }

        void ExportMacro()
        {
            var m = current;
            if (m == null) return;
            var d = new Microsoft.Win32.SaveFileDialog { Title = "Salvar cópia da gravação", Filter = "Gravações do AutoClicker|*.macro", FileName = m.Name + ".macro" };
            if (d.ShowDialog(win) != true) return;
            try { m.Save(d.FileName); Say("Cópia salva em " + d.FileName, "Line"); }
            catch (Exception ex) { Say("Não foi possível salvar a cópia: " + ex.Message, "Rec"); }
        }

        void OpenFolder()
        {
            try
            {
                Directory.CreateDirectory(MacroDir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + MacroDir + "\"");
            }
            catch (Exception ex) { Say("Não foi possível abrir a pasta: " + ex.Message, "Rec"); }
        }

        /// <summary>A versão 1.0 guardava tudo ao lado do .exe. Traz para Documentos sem sobrescrever nada.</summary>
        static string MoveOldData()
        {
            string old = AppDomain.CurrentDomain.BaseDirectory, oldMacros = System.IO.Path.Combine(old, "gravacoes");
            if (string.Equals(System.IO.Path.GetFullPath(old).TrimEnd('\\'), System.IO.Path.GetFullPath(Dir).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                if (Directory.Exists(oldMacros))
                {
                    Directory.CreateDirectory(MacroDir);
                    foreach (var f in Directory.GetFiles(oldMacros, "*.macro"))
                        File.Move(f, PathOf(FreeName(System.IO.Path.GetFileNameWithoutExtension(f))));
                    if (Directory.GetFileSystemEntries(oldMacros).Length == 0) Directory.Delete(oldMacros);
                }
                string oldConfig = System.IO.Path.Combine(old, "config.txt");
                if (!File.Exists(ConfigPath) && File.Exists(oldConfig) && File.ReadAllText(oldConfig).StartsWith("Min="))
                {
                    Directory.CreateDirectory(Dir);
                    File.Move(oldConfig, ConfigPath);
                }
                return null;
            }
            catch (Exception ex) { return "Não foi possível trazer as gravações antigas: " + ex.Message; }
        }

        /// <summary>Desenha o caminho gravado: cinza com o botão solto, colorido com o botão pressionado.</summary>
        void ShowMacro()
        {
            preview.Children.Clear();
            empty.Visibility = current == null ? Visibility.Visible : Visibility.Collapsed;
            macroName.Text = current == null ? "" : current.Name;
            if (current == null) { info.Text = " "; return; }

            var runs = new List<KeyValuePair<bool, List<Point>>>();
            var clicks = new List<Point>();
            var cur = new Point();
            bool has = false;
            int held = 0, clickCount = 0, drags = 0;
            double travel = 0;
            foreach (var e in current.Events)
            {
                if (e.Kind == EvKind.Wheel || e.Kind == EvKind.HWheel) continue;
                var p = e.Kind == EvKind.Rel ? new Point(cur.X + e.X, cur.Y + e.Y) : e.Locked ? cur : new Point(e.X, e.Y);
                if (!has && e.Kind != EvKind.Rel) p = new Point(e.X, e.Y);
                if (has && held > 0) travel += (p - cur).Length;
                if (runs.Count == 0) runs.Add(new KeyValuePair<bool, List<Point>>(false, new List<Point>()));
                runs[runs.Count - 1].Value.Add(p);
                cur = p;
                has = true;
                if (e.Kind == EvKind.Down || e.Kind == EvKind.Up)
                {
                    if (e.Kind == EvKind.Down) { held++; clicks.Add(p); travel = 0; }
                    else { held--; if (travel > 12) drags++; else clickCount++; }
                    runs.Add(new KeyValuePair<bool, List<Point>>(held > 0, new List<Point> { p }));
                }
            }

            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (var r in runs)
                foreach (var p in r.Value)
                {
                    x0 = Math.Min(x0, p.X); x1 = Math.Max(x1, p.X);
                    y0 = Math.Min(y0, p.Y); y1 = Math.Max(y1, p.Y);
                }
            const double W = 412, H = 126;
            double k = Math.Min(1, Math.Min(W / Math.Max(1, x1 - x0), H / Math.Max(1, y1 - y0)));
            double ox = (W - (x1 - x0) * k) / 2 - x0 * k, oy = (H - (y1 - y0) * k) / 2 - y0 * k;

            foreach (var r in runs)
            {
                var line = new Polyline
                {
                    Stroke = Res(r.Key ? "Go" : "Muted"), StrokeThickness = r.Key ? 2.5 : 1.2,
                    StrokeLineJoin = PenLineJoin.Round, Opacity = r.Key ? 1 : 0.6
                };
                foreach (var p in r.Value) line.Points.Add(new Point(p.X * k + ox, p.Y * k + oy));
                preview.Children.Add(line);
            }
            foreach (var c in clicks)
            {
                var d = new Ellipse { Width = 8, Height = 8, Fill = Res("Go") };
                Canvas.SetLeft(d, c.X * k + ox - 4);
                Canvas.SetTop(d, c.Y * k + oy - 4);
                preview.Children.Add(d);
            }
            info.Text = current.Seconds.ToString("0.0", Br) + " s, " + Plural(clickCount, "clique", "cliques") + ", "
                + Plural(drags, "arraste", "arrastes");
        }

        // ---------- configurações ----------

        static readonly string[] SavedText = { "Min", "Sec", "Ms", "Count", "PauseSec", "PauseMs", "MCount" };
        static readonly string[] SavedToggle = { "TabClick", "TabMacro", "BtnL", "BtnR", "BtnM", "Single", "Dbl", "PosCursor", "PosFixed",
            "Forever", "Times", "MForever", "MTimes", "Sp05", "Sp1", "Sp15", "Sp2", "Top" };

        void SaveConfig()
        {
            var lines = new List<string>();
            foreach (var n in SavedText) lines.Add(n + "=" + F<TextBox>(n).Text);
            foreach (var n in SavedToggle) lines.Add(n + "=" + (F<ToggleButton>(n).IsChecked == true ? "1" : "0"));
            for (int i = 0; i < 3; i++) lines.Add("Key" + i + "=" + keys[i]);
            if (point.HasValue) lines.Add("Point=" + point.Value.X + "," + point.Value.Y);
            if (current != null) lines.Add("Macro=" + current.Name);
            try { Directory.CreateDirectory(Dir); File.WriteAllLines(ConfigPath, lines); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void LoadConfig()
        {
            if (!File.Exists(ConfigPath)) return;
            string[] lines;
            try { lines = File.ReadAllLines(ConfigPath); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            var saved = (Key[])keys.Clone();
            foreach (var line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string n = line.Substring(0, eq), v = line.Substring(eq + 1);
                if (Array.IndexOf(SavedText, n) >= 0) { if (v.Length > 0 && Digits(v)) F<TextBox>(n).Text = v; }
                else if (Array.IndexOf(SavedToggle, n) >= 0)
                {
                    // Grupos de opção se desmarcam sozinhos; só a caixa "Top" precisa do 0.
                    if (v == "1" || n == "Top") F<ToggleButton>(n).IsChecked = v == "1";
                }
                else if (n == "Macro") savedMacro = v;
                else if (n == "Point")
                {
                    var f = v.Split(',');
                    int x, y;
                    if (f.Length == 2 && int.TryParse(f[0], out x) && int.TryParse(f[1], out y)) point = new POINT { X = x, Y = y };
                }
                else if (n.Length == 4 && n.StartsWith("Key") && n[3] >= '0' && n[3] <= '2')
                {
                    Key k;
                    int i = n[3] - '0';
                    if (Enum.TryParse(v, out k) && Allowed(k)) saved[i] = k;
                }
            }
            if (saved[0] != saved[1] && saved[1] != saved[2] && saved[0] != saved[2]) saved.CopyTo(keys, 0);
        }
    }
}
