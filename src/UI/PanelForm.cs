using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Threading.Tasks;
using ForgeTaxTrainer.Core;
using ForgeTaxTrainer.Game;

namespace ForgeTaxTrainer.UI
{
    /// <summary>
    /// Hidden top-level tool window that owns both RegisterHotKey and a low-level keyboard hook
    /// (WH_KEYBOARD_LL) so F2 keeps working when the panel is hidden, when another app
    /// holds the hotkey, or when modifier keys are pressed in-game.
    /// </summary>
    internal sealed class HotkeyWindow : NativeWindow
    {
        private const int WM_HOTKEY = 0x0312;
        private const int WM_APP_HOTKEY = 0x8001;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private int _id = 1;
        private uint _targetVk;
        private bool _regOk;
        private bool _rawOk;
        private bool _hookKeyDown;
        private bool _rawKeyDown;
        private IntPtr _hook;
        private readonly Native.LowLevelKeyboardProc _hookProc;

        public Action<string> OnHotkey;
        public Func<bool> IsSuspended;
        public bool LastRegisterOk;
        public int LastError;
        public bool RegOk => _regOk;
        public bool RawOk => _rawOk;
        public bool HookActive => _hook != IntPtr.Zero;

        public HotkeyWindow()
        {
            CreateHandle(new CreateParams
            {
                Caption = "ForgeTaxHotkeyHost",
                Style = 0,
                ExStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                X = 0, Y = 0, Width = 0, Height = 0
            });
            _hookProc = HookCallback;
            _hook = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _hookProc, Native.GetModuleHandleW(null), 0);
            var rid = new[]
            {
                new Native.RAWINPUTDEVICE
                {
                    usUsagePage = 0x01, // Generic Desktop
                    usUsage = 0x06,     // Keyboard
                    dwFlags = Native.RIDEV_INPUTSINK,
                    hwndTarget = Handle
                }
            };
            _rawOk = Native.RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<Native.RAWINPUTDEVICE>());
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _targetVk != 0 && !(IsSuspended?.Invoke() ?? false))
            {
                int msg = wParam.ToInt32();
                if (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN)
                {
                    var kb = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
                    if (kb.vkCode == _targetVk)
                    {
                        if (!_hookKeyDown)
                        {
                            _hookKeyDown = true;
                            Native.PostMessage(Handle, WM_APP_HOTKEY, IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                }
                else if (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP)
                {
                    var kb = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
                    if (kb.vkCode == _targetVk) _hookKeyDown = false;
                }
            }
            return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        public bool Register(uint vk)
        {
            _targetVk = vk;
            _hookKeyDown = false;
            _rawKeyDown = false;
            int next = _id == 1 ? 2 : 1;
            bool ok = Native.RegisterHotKey(Handle, next, 0x4000, vk);
            LastError = ok ? 0 : Marshal.GetLastWin32Error();
            if (ok)
            {
                if (_regOk) Native.UnregisterHotKey(Handle, _id);
                _id = next;
                _regOk = true;
            }
            LastRegisterOk = ok || HookActive || RawOk;
            return LastRegisterOk;
        }

        public void Release()
        {
            if (_hook != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
            if (_regOk)
            {
                Native.UnregisterHotKey(Handle, _id);
                _regOk = false;
            }
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        private void HandleRawInput(IntPtr lParam)
        {
            if (_targetVk == 0 || (IsSuspended?.Invoke() ?? false)) return;
            uint size = (uint)Marshal.SizeOf<Native.RAWINPUT_KB>();
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                uint res = Native.GetRawInputData(lParam, Native.RID_INPUT, buf, ref size, (uint)Marshal.SizeOf<Native.RAWINPUTHEADER>());
                if (res == uint.MaxValue || res < Marshal.SizeOf<Native.RAWINPUT_KB>()) return;
                var raw = Marshal.PtrToStructure<Native.RAWINPUT_KB>(buf);
                if (raw.header.dwType != Native.RIM_TYPEKEYBOARD) return;
                if (raw.keyboard.VKey != _targetVk) return;
                bool isUp = (raw.keyboard.Flags & Native.RI_KEY_BREAK) != 0;
                if (!isUp)
                {
                    if (!_rawKeyDown)
                    {
                        _rawKeyDown = true;
                        OnHotkey?.Invoke("raw_input");
                    }
                }
                else
                {
                    _rawKeyDown = false;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && _regOk && m.WParam.ToInt32() == _id)
            {
                OnHotkey?.Invoke("wm_hotkey");
                return;
            }
            if (m.Msg == WM_APP_HOTKEY)
            {
                OnHotkey?.Invoke("ll_hook");
                return;
            }
            if (m.Msg == Native.WM_INPUT)
            {
                HandleRawInput(m.LParam);
            }
            base.WndProc(ref m);
        }
    }

    /// <summary>
    /// Compact draggable floating button shown when the panel is hidden,
    /// so the user can always reopen the panel with one click even if OS/AV blocks F2.
    /// </summary>
    internal sealed class MiniPillForm : Form
    {
        private bool _dragging;
        private Point _dragStartScreen;
        private Point _dragStartLoc;
        private bool _moved;
        public Action OnReopen;

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00000080 | 0x08000000; // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                return cp;
            }
        }

        public MiniPillForm(ContextMenuStrip menu)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(76, 28);
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            BackColor = Theme.Bg;
            Opacity = 0.92;
            Cursor = Cursors.Hand;
            ContextMenuStrip = menu;
            var wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - 10, wa.Top + wa.Height / 2 - Height / 2);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            Theme.FillRound(g, r, 13, Theme.Accent);
            Theme.DrawRound(g, r, 13, Color.FromArgb(255, 210, 175), 1.4f);
            Theme.DrawText(g, "FT · F2", Theme.SmallFont, Color.White, new Rectangle(0, 0, Width, Height), ContentAlignment.MiddleCenter);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                _moved = false;
                _dragStartScreen = Cursor.Position;
                _dragStartLoc = Location;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging)
            {
                int dx = Cursor.Position.X - _dragStartScreen.X;
                int dy = Cursor.Position.Y - _dragStartScreen.Y;
                if (Math.Abs(dx) > 4 || Math.Abs(dy) > 4) _moved = true;
                if (_moved) Location = new Point(_dragStartLoc.X + dx, _dragStartLoc.Y + dy);
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && _dragging)
            {
                _dragging = false;
                if (!_moved) OnReopen?.Invoke();
            }
            base.OnMouseUp(e);
        }
    }

    internal sealed partial class PanelForm : Form
    {
        private const int HeaderH = 40;
        private const int TabsH = 36;
        private const int Pad = 14;

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        private readonly LiveSession _live = new LiveSession();
        private SaveSlot _save;
        private readonly Timer _timer = new Timer();
        private int _tab;
        private readonly string[] _tabs = { "本局", "存档", "速度", "扫描" };
        private readonly Panel[] _pages = new Panel[4];

        // hotkey: default F2, changeable by clicking the footer, persisted next to the exe
        private HotkeyWindow _hotkeyWnd;
        private uint _hotkeyVk = (uint)Keys.F2;
        private bool _captureHotkey;
        private string _hotkeyError = "";
        private static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "ForgeTaxTrainer.cfg");

        // save page
        private Label _savePathLabel, _saveStatus;
        

        // live page
        private Label _liveStatus, _tsAddrLabel;
        private UiSlider _tsSlider;
        private UiToggle _tsFreeze;
        private ListBox _freezeList;

        // scan page
        private ListBox _scanList;
        private Label _scanStatus;
        private UiInput _scanValue, _writeValue;
        private ScanType _scanType = ScanType.Float;
        private List<long> _scanResults = new List<long>();

        private readonly System.Threading.EventWaitHandle _showSignal;
        private readonly NotifyIcon _tray;
        private readonly ContextMenuStrip _trayMenu = new();
        private readonly Icon _appIcon;
        private readonly MiniPillForm _pill;
        private bool _pillEnabled = true;
        private bool _autoAttach = true;
        private bool _allowExit;
        private bool _hideTipShown;
        private bool _pollKeyDown;
        private long _lastHotkeyMs;
        private int _logLines;
        private Point? _lastNormalLocation;
        private IntPtr _gameWindow;
        private ForgeRun _run;
        private bool _connecting;
        private readonly Dictionary<RunField,UiInput> _saveInputs = new();
        private readonly Dictionary<RunField,string> _original = new();
        private static string LogPath => Path.Combine(AppContext.BaseDirectory, "trainer.log");

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

        private static Icon CreateAppIcon()
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                Theme.FillRound(g, new Rectangle(1, 1, 29, 29), 7, Theme.Accent);
                Theme.DrawRound(g, new Rectangle(1, 1, 29, 29), 7, Color.FromArgb(255, 188, 140), 1.5f);
                using var f = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
                Theme.DrawText(g, "FT", f, Color.White, new Rectangle(0, 1, 32, 30), ContentAlignment.MiddleCenter);
            }
            IntPtr hIcon = bmp.GetHicon();
            try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
            finally { DestroyIcon(hIcon); }
        }

        private void Log(string msg)
        {
            if (_logLines >= 250) return;
            _logLines++;
            try
            {
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
            }
            catch { }
        }

        public PanelForm(int startTab, System.Threading.EventWaitHandle showSignal)
        {
            _showSignal = showSignal;
            try { File.WriteAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " start pid=" + Environment.ProcessId + Environment.NewLine); } catch { }
            Text = "ForgeTax 修改器 1.1";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(480, Math.Min(640, Screen.FromPoint(Cursor.Position).WorkingArea.Height - 16));
            BackColor = Theme.Bg;
            DoubleBuffered = true;
            TopMost = true;
            ShowInTaskbar = true;
            KeyPreview = true;
            Opacity = 0.98;

            _appIcon = CreateAppIcon();
            Icon = _appIcon;

            LoadConfig();
            BuildUI();
            _trayMenu.Items.Add("显示 / 隐藏面板", null, (_, _) => TogglePanel("tray_menu"));
            var pillToggle = new ToolStripMenuItem("隐藏时显示悬浮球") { Checked = true, CheckOnClick = true };
            pillToggle.CheckedChanged += (_, _) =>
            {
                _pillEnabled = pillToggle.Checked;
                if (!_pillEnabled) _pill.Hide();
                else if (!Visible) _pill.Show();
            };
            _trayMenu.Items.Add(pillToggle);
            _trayMenu.Items.Add("退出修改器", null, (_, _) => { _allowExit = true; Close(); });
            _tray = new NotifyIcon { Icon = _appIcon, Text = "ForgeTax 修改器（按 F2 呼出）", Visible = true, ContextMenuStrip = _trayMenu };
            _tray.MouseClick += (_, me) => { if (me.Button == MouseButtons.Left) ShowPanel("tray_click"); };
            _tray.DoubleClick += (_, _) => ShowPanel("tray_dbl");
            _pill = new MiniPillForm(_trayMenu) { OnReopen = () => ShowPanel("pill") };

            // Flush stale GetAsyncKeyState bit before polling starts.
            Native.GetAsyncKeyState((int)_hotkeyVk);
            _timer.Interval = 30;
            _timer.Tick += OnTick;
            _timer.Start();

            LoadSave(true);

            if (startTab >= 0 && startTab < _pages.Length)
            {
                _tab = startTab;
                for (int i = 0; i < _pages.Length; i++) _pages[i].Visible = i == _tab;
            }
        }

        private void TryRoundCorners()
        {
            try
            {
                int pref = 2;
                DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
            }
            catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_hotkeyWnd == null)
            {
                _hotkeyWnd = new HotkeyWindow
                {
                    OnHotkey = TriggerHotkey,
                    IsSuspended = () => _captureHotkey
                };
                ApplyHotkey();
                Log($"shown vk={KeyName(_hotkeyVk)} regOk={_hotkeyWnd.RegOk} regErr={_hotkeyWnd.LastError} hook={_hotkeyWnd.HookActive} raw={_hotkeyWnd.RawOk} tray={_tray.Visible}");
            }
            TryRoundCorners();
            var wa = Screen.FromControl(this).WorkingArea;
            if (Bottom > wa.Bottom) Top = Math.Max(wa.Top + 8, wa.Bottom - Height - 8);
            if (Right > wa.Right) Left = Math.Max(wa.Left + 8, wa.Right - Width - 8);
            if (Top < wa.Top + 8) Top = wa.Top + 8;
            _lastNormalLocation = Location;
        }

        protected override void OnLocationChanged(EventArgs e)
        {
            base.OnLocationChanged(e);
            if (Visible && WindowState == FormWindowState.Normal && Left > -10000 && Top > -10000)
                _lastNormalLocation = Location;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing && !_allowExit)
            {
                e.Cancel = true;
                HidePanel(true);
                return;
            }
            Log("exit reason=" + e.CloseReason);
            _timer.Stop();
            _pill?.Close();
            _pill?.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _trayMenu.Dispose();
            _appIcon?.Dispose();
            _timer.Dispose();
            _hotkeyWnd?.Release();
            _live.Dispose();
            base.OnFormClosing(e);
        }

        // ---------------- hotkey ----------------

        private static string KeyName(uint vk)
        {
            try { return ((Keys)vk).ToString(); } catch { return "0x" + vk.ToString("X2"); }
        }

        private static uint ParseKey(string s)
        {
            if (Enum.TryParse(s, true, out Keys k) && k != Keys.None) return (uint)k;
            return (uint)Keys.F2;
        }

        private void ApplyHotkey()
        {
            if (_hotkeyWnd == null) return;
            bool ok = _hotkeyWnd.Register(_hotkeyVk);
            _hotkeyError = ok
                ? ""
                : "已被占用，双击 EXE 可显示";
            if (_tray != null) _tray.Text = "ForgeTax 修改器（按 " + KeyName(_hotkeyVk) + " 呼出）";
            Invalidate();
        }

        private void LoadConfig()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return;
                foreach (var line in File.ReadAllLines(ConfigPath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (line.Substring(0, eq).Trim() == "hotkey")
                        _hotkeyVk = ParseKey(line.Substring(eq + 1).Trim());
                }
            }
            catch { }
        }

        private void SaveConfig()
        {
            try { File.WriteAllText(ConfigPath, "hotkey=" + KeyName(_hotkeyVk) + Environment.NewLine); }
            catch { }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (_captureHotkey)
            {
                if (e.KeyCode == Keys.Escape) { _captureHotkey = false; Invalidate(); return; }
                if (e.KeyCode == Keys.ControlKey || e.KeyCode == Keys.ShiftKey || e.KeyCode == Keys.Menu) return;
                e.SuppressKeyPress = true;
                uint proposed = (uint)e.KeyCode;
                if ((proposed < (uint)Keys.F1 || proposed > (uint)Keys.F24) && e.KeyCode != Keys.Insert && e.KeyCode != Keys.Home && e.KeyCode != Keys.End)
                { _hotkeyError = "请选功能键、Insert、Home 或 End"; Invalidate(); return; }
                _captureHotkey = false;
                if (proposed == _hotkeyVk && _hotkeyWnd.LastRegisterOk) _hotkeyError = "";
                else if (_hotkeyWnd.Register(proposed))
                {
                    _hotkeyVk = proposed;
                    _hotkeyError = "";
                    _pollKeyDown = true;
                    _lastHotkeyMs = Environment.TickCount64;
                    Native.GetAsyncKeyState((int)_hotkeyVk);
                    if (_tray != null) _tray.Text = "ForgeTax 修改器（按 " + KeyName(_hotkeyVk) + " 呼出）";
                    SaveConfig();
                }
                else _hotkeyError = "所选键已占用，请选另一个";
                Invalidate();
                return;
            }
            base.OnKeyDown(e);
        }

        private void TriggerHotkey(string source)
        {
            long now = Environment.TickCount64;
            if (now - _lastHotkeyMs < 300) return;
            _lastHotkeyMs = now;
            TogglePanel(source);
        }

        private void TogglePanel(string source = "manual")
        {
            if (_captureHotkey) { _captureHotkey = false; Invalidate(); return; }
            var foreground = Native.GetForegroundWindow();
            Native.GetWindowThreadProcessId(foreground, out int pid);
            string fgName = "";
            if (pid != 0 && pid != Environment.ProcessId)
            {
                try
                {
                    using var active = Process.GetProcessById(pid);
                    fgName = active.ProcessName;
                    if (string.Equals(fgName, "ForgeTax", StringComparison.OrdinalIgnoreCase))
                        _gameWindow = foreground;
                }
                catch (ArgumentException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            bool activeNow = Visible && WindowState != FormWindowState.Minimized && (ContainsFocus || foreground == Handle);
            Log($"toggle src={source} vis={Visible} winVis={Native.IsWindowVisible(Handle)} state={WindowState} focus={ContainsFocus} fgSelf={foreground == Handle} fg={fgName} -> {(activeNow ? "HIDE" : "SHOW")}");
            if (activeNow)
            {
                HidePanel(false);
            }
            else ShowPanel(source);
        }

        private void HidePanel(bool showTip)
        {
            if (Visible && WindowState == FormWindowState.Normal && Left > -10000 && Top > -10000)
                _lastNormalLocation = Location;
            Hide();
            if (_pillEnabled)
            {
                _pill.Show();
                Native.SetWindowPos(_pill.Handle, (IntPtr)(-1), 0, 0, 0, 0, Native.NOMOVE | Native.NOSIZE | Native.NOACTIVATE | Native.SHOWWINDOW);
            }
            Log($"hide showTip={showTip} vis={Visible} winVis={Native.IsWindowVisible(Handle)}");
            if (!showTip)
            {
                if (_gameWindow == IntPtr.Zero && _live.Pm != null)
                {
                    try { using var game = Process.GetProcessById(_live.Pm.Pid); _gameWindow = game.MainWindowHandle; }
                    catch (ArgumentException) { }
                }
                if (_gameWindow != IntPtr.Zero) Native.SetForegroundWindow(_gameWindow);
            }
            else if (!_hideTipShown)
            {
                _hideTipShown = true;
                try
                {
                    _tray.ShowBalloonTip(2500, "ForgeTax 修改器",
                        "已隐藏到后台，按 " + KeyName(_hotkeyVk) + " 可重新打开；右键托盘图标可退出。",
                        ToolTipIcon.Info);
                }
                catch { }
            }
        }

        private void ShowPanel(string source = "show")
        {
            _pill?.Hide();
            if (WindowState == FormWindowState.Minimized)
            {
                Native.ShowWindow(Handle, Native.SW_RESTORE);
                WindowState = FormWindowState.Normal;
            }
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            var pos = _lastNormalLocation ?? Location;
            Location = new Point(
                Math.Clamp(pos.X, area.Left, Math.Max(area.Left, area.Right - Width)),
                Math.Clamp(pos.Y, area.Top, Math.Max(area.Top, area.Bottom - Height)));
            Show();
            Native.ShowWindow(Handle, Native.SW_SHOW);
            TopMost = false;
            TopMost = true;
            Native.SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, Native.NOMOVE | Native.NOSIZE | Native.SHOWWINDOW);
            BringToFront();

            IntPtr fg = Native.GetForegroundWindow();
            uint fgThread = fg != IntPtr.Zero ? (uint)Native.GetWindowThreadProcessId(fg, out _) : 0;
            uint curThread = Native.GetCurrentThreadId();
            bool attached = false;
            if (fgThread != 0 && fgThread != curThread)
                attached = Native.AttachThreadInput(fgThread, curThread, true);
            try
            {
                Native.BringWindowToTop(Handle);
                Native.SetForegroundWindow(Handle);
                Activate();
            }
            finally
            {
                if (attached) Native.AttachThreadInput(fgThread, curThread, false);
            }

            if (Native.GetForegroundWindow() != Handle)
            {
                Native.keybd_event(Native.VK_MENU, 0, Native.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
                Native.keybd_event(Native.VK_MENU, 0, Native.KEYEVENTF_EXTENDEDKEY | Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
                Native.SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, Native.NOMOVE | Native.NOSIZE | Native.SHOWWINDOW);
                Native.BringWindowToTop(Handle);
                Native.SetForegroundWindow(Handle);
                Activate();
            }
            Log($"show src={source} vis={Visible} winVis={Native.IsWindowVisible(Handle)} fgSelf={Native.GetForegroundWindow() == Handle} loc={Location}");
        }

        // ---------------- layout ----------------

        private void BuildUI()
        {
            for (int i = 0; i < _pages.Length; i++)
            {
                _pages[i] = new Panel
                {
                    BackColor = Theme.Bg, AutoScroll = true,
                    Bounds = new Rectangle(0, HeaderH + TabsH, ClientSize.Width, ClientSize.Height - HeaderH - TabsH - 26)
                };
                Controls.Add(_pages[i]);
                _pages[i].Visible = i == 0;
            }
            BuildRunPage();
            BuildSavePage();
            BuildLivePage();
            BuildScanPage();
        }

        private static UiButton Btn(Control parent, string text, int x, int y, int w, bool accent = false, EventHandler onClick = null)
        {
            var b = new UiButton(text, accent) { Location = new Point(x, y), Width = w };
            if (onClick != null) b.Clicked += onClick;
            parent.Controls.Add(b);
            return b;
        }

        private static Label Lbl(Control parent, string text, int x, int y, int w, int h, Font f = null, Color? c = null)
        {
            var l = new Label
            {
                Text = text,
                Bounds = new Rectangle(x, y, w, h),
                Font = f ?? Theme.Font,
                ForeColor = c ?? Theme.Dim,
                BackColor = Color.Transparent,
                AutoEllipsis = true
            };
            parent.Controls.Add(l);
            return l;
        }

        private void BuildSavePage()
        {
            var p = _pages[1];
            Lbl(p, "当前存档", Pad, 8, 120, 20, Theme.SmallFont);
            _savePathLabel = Lbl(p, "-", Pad, 26, ClientSize.Width - Pad * 2, 18, Theme.SmallFont, Theme.Text);

            Btn(p, "重新读取", Pad, 50, 88, false, (s, e) => LoadSave(true));
            Btn(p, "备份", Pad + 96, 50, 74, false, (s, e) => DoBackup());
            Btn(p, "打开目录", Pad + 178, 50, 88, false, (s, e) => OpenSaveDir());

            int y = 92;
            int w = ClientSize.Width - 2 * Pad - SystemInformation.VerticalScrollBarWidth;
            Btn(p, "写入已改项目", Pad, y, w, true, (s, e) => WriteSave());
            _saveStatus = Lbl(p, "", Pad, y+36, w, 35, Theme.SmallFont, Theme.Dim);
            Lbl(p, "本页修改磁盘存档，退出游戏后使用。游戏运行时请用“本局”页。", Pad, y+74, w, 30, Theme.SmallFont);
            y += 106;
            foreach (var f in ForgeRun.Fields.Where(f => f.SaveKey != null))
            {
                var input = new UiInput(f.Label, w) { Location = new Point(Pad, y) };
                _saveInputs.Add(f, input);
                p.Controls.Add(input);
                y += 36;
            }
        }

        private void BuildLivePage()
        {
            var p = _pages[2];
            _liveStatus = Lbl(p, "未附加", Pad, 8, ClientSize.Width - Pad * 2, 20, Theme.Font, Theme.Warn);
            Btn(p, "附加游戏", Pad, 32, 96, true, (s, e) => { _autoAttach = true; _live.Attach(); RefreshLive(); });
            Btn(p, "分离", Pad + 104, 32, 70, false, (s, e) => { _autoAttach = false; Disconnect(); });
            Btn(p, "定位游戏速度", Pad + 182, 32, 150, false, async (s, e) => await LocateTimeScale());
            Btn(p, "恢复 1×", Pad + 340, 32, 88, false, (_, _) =>
            {
                if (!_live.ApplyTimeScale(1)) { _tsAddrLabel.Text = "请先定位游戏速度"; return; }
                _live.TimeScaleFreeze = _tsFreeze.Checked = false;
                _tsSlider.Value = _live.WantedTimeScale = 1;
                _tsSlider.Invalidate();
                _tsFreeze.Invalidate();
            });

            _tsSlider = new UiSlider(0.1, 5.0, 1.0) { Location = new Point(Pad, 74), Width = ClientSize.Width - Pad * 2 };
            _tsSlider.Text = "游戏速度 timeScale";
            _tsSlider.Suffix = "x";
            _tsSlider.Decimals = 2;
            _tsSlider.Enabled = false;
            _tsSlider.ValueChanged += (s, e) =>
            {
                _live.WantedTimeScale = _tsSlider.Value;
                _live.ApplyTimeScale(_tsSlider.Value);
            };
            p.Controls.Add(_tsSlider);

            _tsFreeze = new UiToggle("锁定速度（防止被游戏改回）", false) { Location = new Point(Pad, 126), Width = ClientSize.Width - Pad * 2 };
            _tsFreeze.Changed += (s, e) => { _live.TimeScaleFreeze = _tsFreeze.Checked; };
            _tsFreeze.Enabled = false;
            p.Controls.Add(_tsFreeze);

            _tsAddrLabel = Lbl(p, "timeScale 地址：未定位", Pad, 158, ClientSize.Width - Pad * 2, 18, Theme.SmallFont);

            Lbl(p, "冻结列表", Pad, 184, 200, 20, Theme.SmallFont);
            _freezeList = new ListBox
            {
                Location = new Point(Pad, 204),
                Size = new Size(ClientSize.Width - Pad * 2, 130),
                BackColor = Theme.Panel,
                ForeColor = Theme.Text,
                BorderStyle = BorderStyle.None,
                Font = Theme.SmallFont
            };
            p.Controls.Add(_freezeList);
            Btn(p, "刷新", Pad, 342, 70, false, (s, e) => RefreshFreezes());
            Btn(p, "移除选中", Pad + 78, 342, 88, false, (s, e) => RemoveFreeze());
            Btn(p, "全部关闭", Pad + 174, 342, 88, false, (s, e) => ClearFreezes());
            Lbl(p, "冻结项每 60ms 回写一次，用于无冷却 / 无限耐久这类会被游戏反复覆盖的数值。",
                Pad, 376, ClientSize.Width - Pad * 2, 32, Theme.SmallFont, Color.FromArgb(120, 126, 142));
        }

        private void BuildScanPage()
        {
            var p = _pages[3];
            Lbl(p, "先扫初值，回游戏让数值变化后再扫新值，逐次缩小范围。", Pad, 6, ClientSize.Width - Pad * 2, 20, Theme.SmallFont);
            _scanValue = new UiInput("数值", ClientSize.Width - Pad * 2) { Location = new Point(Pad, 28) };
            p.Controls.Add(_scanValue);

            var typeOrder = new[] { ScanType.Float, ScanType.Int, ScanType.Double };
            var typeNames = new[] { "float", "int", "double" };
            var typeBtns = new UiButton[3];
            int bx = Pad;
            for (int ti = 0; ti < 3; ti++)
            {
                var type = typeOrder[ti];
                var b = Btn(p, typeNames[ti], bx, 66, 62, type == _scanType);
                b.Clicked += (s, e) =>
                {
                    if (_scanType != type) { _scanResults.Clear(); _scanList?.Items.Clear(); _scanStatus.Text = "类型已更换，请重新首次扫描"; }
                    _scanType = type;
                    for (int k = 0; k < typeBtns.Length; k++) typeBtns[k].Accent = typeOrder[k] == type;
                    foreach (Control c in p.Controls) c.Invalidate();
                };
                typeBtns[ti] = b;
                bx += 68;
            }

            Btn(p, "首次扫描", Pad, 102, 96, true, async (s, e) => await DoScan(true));
            Btn(p, "再次扫描", Pad + 104, 102, 96, false, async (s, e) => await DoScan(false));
            Btn(p, "重置", Pad + 208, 102, 60, false, (s, e) => { _scanResults.Clear(); _scanList.Items.Clear(); _scanStatus.Text = "已重置"; });

            _scanStatus = Lbl(p, "", Pad, 138, ClientSize.Width - Pad * 2, 18, Theme.SmallFont, Theme.Warn);
            _scanList = new ListBox
            {
                Location = new Point(Pad, 158),
                Size = new Size(ClientSize.Width - Pad * 2, 150),
                BackColor = Theme.Panel,
                ForeColor = Theme.Text,
                BorderStyle = BorderStyle.None,
                Font = Theme.MonoFont
            };
            p.Controls.Add(_scanList);

            _writeValue = new UiInput("写入值", 200) { Location = new Point(Pad, 318) };
            p.Controls.Add(_writeValue);
            Btn(p, "写入选中", Pad + 208, 318, 90, true, (s, e) => WriteSelected());
            Btn(p, "冻结选中", Pad + 306, 318, 90, false, (s, e) => FreezeSelected());
            Lbl(p, "扫描覆盖可读写内存，几 GB 提交量约 1-3 秒。找不到就把类型换成 int / double 再试。",
                Pad, 352, ClientSize.Width - Pad * 2, 32, Theme.SmallFont, Color.FromArgb(120, 126, 142));
        }

        // ---------------- painting ----------------

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Bg);

            using (var b = new SolidBrush(Color.FromArgb(22, 25, 32)))
                g.FillRectangle(b, 0, 0, Width, HeaderH);
            Theme.DrawText(g, "ForgeTax 修改器", Theme.TitleFont, Theme.Text, new Rectangle(Pad, 0, 160, HeaderH));
            Theme.DrawText(g, "v1.1", Theme.SmallFont, Color.FromArgb(110, 116, 132), new Rectangle(Pad + 152, 1, 44, HeaderH));

            bool on = _live.Attached;
            var dot = new Rectangle(Width - 170, HeaderH / 2 - 4, 8, 8);
            using (var b = new SolidBrush(on ? Theme.Ok : Color.FromArgb(120, 126, 142)))
                g.FillEllipse(b, dot);
            Theme.DrawText(g, on ? "已找到游戏" : "等待游戏", Theme.SmallFont, on ? Theme.Ok : Theme.Dim,
                new Rectangle(Width - 158, 0, 68, HeaderH));

            var closeR = new Rectangle(Width - 36, 12, 18, 18);
            Theme.DrawText(g, "X", Theme.Font, Theme.Dim, closeR, ContentAlignment.MiddleCenter);
            var minR = new Rectangle(Width - 66, 12, 18, 18);
            Theme.DrawText(g, "-", Theme.Font, Theme.Dim, minR, ContentAlignment.MiddleCenter);

            using (var b = new SolidBrush(Theme.Bg))
                g.FillRectangle(b, 0, HeaderH, Width, TabsH);
            int tw = Width / _tabs.Length;
            for (int i = 0; i < _tabs.Length; i++)
            {
                var r = new Rectangle(i * tw, HeaderH, tw, TabsH);
                bool sel = i == _tab;
                Theme.DrawText(g, _tabs[i], sel ? Theme.TitleFont : Theme.Font, sel ? Theme.Accent : Theme.Dim, r, ContentAlignment.MiddleCenter);
                if (sel)
                {
                    using (var b = new SolidBrush(Theme.Accent))
                        g.FillRectangle(b, r.X + tw / 2 - 14, HeaderH + TabsH - 3, 28, 2);
                }
            }
            using (var pen = new Pen(Theme.Line, 1))
            {
                g.DrawLine(pen, 0, HeaderH, Width, HeaderH);
                g.DrawLine(pen, 0, HeaderH + TabsH, Width, HeaderH + TabsH);
            }

            string footer = _captureHotkey
                ? "请按下新的呼出热键…（Esc 取消）"
                : (_hotkeyError.Length > 0 ? _hotkeyError + " · 点此换键" : KeyName(_hotkeyVk) + " 显示 / 隐藏   ·   点此换键   ·   × 隐藏到托盘（右键退出）");
            Theme.DrawText(g, footer, Theme.SmallFont,
                _captureHotkey ? Theme.Accent : Color.FromArgb(104, 110, 126),
                new Rectangle(Pad, Height - 24, Width - Pad * 2, 20));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Y < HeaderH)
            {
                if (e.X >= Width - 42 && e.X <= Width - 14) { HidePanel(true); return; }
                if (e.X >= Width - 72 && e.X <= Width - 44)
                {
                    if (WindowState == FormWindowState.Normal && Left > -10000 && Top > -10000)
                        _lastNormalLocation = Location;
                    WindowState = FormWindowState.Minimized;
                    return;
                }
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
                return;
            }
            if (e.Y >= Height - 30)
            {
                _captureHotkey = true;
                _hotkeyError = "";
                Activate();
                Invalidate();
                return;
            }
            if (e.Y >= HeaderH && e.Y < HeaderH + TabsH)
            {
                int idx = e.X / (Width / _tabs.Length);
                if (idx >= 0 && idx < _tabs.Length)
                {
                    _tab = idx;
                    for (int i = 0; i < _pages.Length; i++) _pages[i].Visible = i == _tab;
                    Invalidate();
                }
            }
            base.OnMouseDown(e);
        }

        // ---------------- runtime ----------------

        private int _tick;
        private void OnTick(object sender, EventArgs e)
        {
            _tick++;
            if (_showSignal.WaitOne(0)) ShowPanel("ipc");

            // 3rd independent hotkey layer: direct kernel key state poll (immune to hook/RegisterHotKey drops).
            if (!_captureHotkey && _hotkeyVk != 0 && _tick > 3)
            {
                short ks = Native.GetAsyncKeyState((int)_hotkeyVk);
                bool down = (ks & 0x8000) != 0;
                bool pressed = (ks & 0x0001) != 0;
                if ((down || pressed) && !_pollKeyDown)
                {
                    _pollKeyDown = down;
                    TriggerHotkey("poll");
                }
                else if (!down)
                {
                    _pollKeyDown = false;
                }
            }

            if (_tick % 32 == 0)
            {
                if (_live.Attached && !_live.ProcessRunning()) Disconnect();
                if (_autoAttach && !_live.Attached)
                {
                    if (_live.Attach())
                    {
                        Log("attach ok pid=" + _live.Pm.Pid + " proc=" + _live.Pm.ProcessName);
                        RefreshLive();
                        OnGameAttached();
                    }
                    else if (!string.IsNullOrEmpty(_live.LastError) && _live.LastError.Contains("权限不足"))
                    {
                        RefreshLive();
                        if (_runStatus != null && _run == null && !_connecting)
                            _runStatus.Text = _live.LastError;
                    }
                }
                RefreshRun();
            }
            if (_tick % 2 == 0) _live.Tick();

            if (_tick % 10 == 0)
            {
                Invalidate(new Rectangle(0, 0, Width, HeaderH));
                if (_live.Attached && _live.TimeScaleAddr != 0 && _tsAddrLabel != null)
                {
                    float cur = _live.ReadFloat(_live.TimeScaleAddr);
                    _tsAddrLabel.Text = "timeScale 地址：0x" + _live.TimeScaleAddr.ToString("X8") + "   当前 "
                        + cur.ToString("F2") + "x   (" + _live.TimeScaleNote + ")";
                }
            }
        }

        private void RefreshLive()
        {
            if (_liveStatus == null) return;
            _liveStatus.Text = _live.Attached
                ? "已附加：ForgeTax.exe (pid " + _live.Pm.Pid + ")"
                : "未附加" + (string.IsNullOrEmpty(_live.LastError) ? "" : " — " + _live.LastError);
            _liveStatus.ForeColor = _live.Attached ? Theme.Ok : Theme.Warn;
            RefreshFreezes();
            Invalidate();
        }

        private void RefreshFreezes()
        {
            if (_freezeList == null) return;
            _freezeList.Items.Clear();
            foreach (var f in _live.Freezes) _freezeList.Items.Add(f.Describe());
        }

        private void RemoveFreeze()
        {
            int i = _freezeList.SelectedIndex;
            if (i >= 0 && i < _live.Freezes.Count) { _live.Freezes.RemoveAt(i); RefreshFreezes(); }
        }

        private void ClearFreezes()
        {
            _live.Freezes.Clear();
            _live.TimeScaleFreeze = _tsFreeze.Checked = false;
            _tsFreeze.Invalidate();
            RefreshFreezes();
        }

        private bool _locatingSpeed;
        private async Task LocateTimeScale()
        {
            if (_locatingSpeed) return;
            if (!_live.Attached && !_live.Attach()) { _tsAddrLabel.Text = _live.LastError; return; }
            var session = _live.Pm;
            _locatingSpeed = true;
            _live.TimeScaleAddr = 0;
            _live.TimeScaleFreeze = _tsFreeze.Checked = false;
            _tsSlider.Enabled = _tsFreeze.Enabled = false;
            _tsFreeze.Invalidate();
            _tsAddrLabel.Text = "正在检查游戏速度…";
            try
            {
                var candidate = await Task.Run(() =>
                {
                    using var reader = ProcessMemory.Open(session.Pid, false);
                    return LiveSession.FindSpeedCandidate(reader);
                });
                if (_live.Pm != session || IsDisposed) return;
                _live.TimeScaleAddr = candidate.Address;
                _live.TimeManagerSlot = candidate.Slot;
                _live.TimeScaleNote = candidate.Note;
                if (candidate.Address != 0)
                {
                    _tsSlider.Value = _live.ReadFloat(candidate.Address);
                    _tsSlider.Invalidate();
                }
                _tsAddrLabel.Text = candidate.Note;
                _tsFreeze.Enabled = _tsSlider.Enabled = candidate.Address != 0;
            }
            catch (Exception ex) { if (!IsDisposed && _live.Pm == session) _tsAddrLabel.Text = ex.Message; }
            finally { _locatingSpeed = false; }
        }

        // ---------------- save page actions ----------------

        private void LoadSave(bool showStatus)
        {
            try
            {
                _save = SaveEditor.Load();
                _savePathLabel.Text = _save.Path + (_save.ChecksumOk ? "" : "   [校验不匹配]");
                foreach (var pair in _saveInputs)
                {
                    string value = Fmt(_save, pair.Key.SaveKey, "R");
                    _original[pair.Key] = pair.Value.Value = value;
                    pair.Value.Enabled = value.Length > 0 && _save.ChecksumOk;
                }
                if (showStatus)
                    _saveStatus.Text = "已读取：" + _save.Modified.ToString("MM-dd HH:mm:ss") + "   校验" + (_save.ChecksumOk ? "通过" : "失败");
                _saveStatus.ForeColor = _save.ChecksumOk ? Theme.Dim : Theme.Bad;
            }
            catch (Exception ex)
            {
                _save = null;
                _saveStatus.Text = "读取失败：" + ex.Message;
                _saveStatus.ForeColor = Theme.Bad;
            }
        }

        private static string Fmt(SaveSlot s, string path, string fmt)
        {
            var n = SaveEditor.GetNumber(s.PayloadNode, path);
            return n.HasValue ? n.Value.ToString(fmt, CultureInfo.InvariantCulture) : "";
        }

        private void DoBackup()
        {
            try
            {
                if (_save == null) throw new InvalidOperationException("请先读取存档");
                string bak = SaveEditor.Backup(_save.Path);
                _saveStatus.Text = "已备份：" + Path.GetFileName(bak);
                _saveStatus.ForeColor = Theme.Ok;
            }
            catch (Exception ex) { _saveStatus.Text = "备份失败：" + ex.Message; _saveStatus.ForeColor = Theme.Bad; }
        }

        private void OpenSaveDir()
        {
            try
            {
                string dir = _save == null ? SaveEditor.FindSaveDir() : Path.GetDirectoryName(_save.Path);
                if (dir == null) throw new DirectoryNotFoundException("尚未创建游戏存档目录");
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
            catch (Exception ex) { _saveStatus.Text = ex.Message; }
        }

        private void WriteSave()
        {
            try
            {
                if (_save == null) throw new InvalidOperationException("请先读取存档。");
                var games = Process.GetProcessesByName("ForgeTax");
                foreach (var g in games) g.Dispose();
                if (games.Length > 0) throw new InvalidOperationException("游戏正在运行，请切换到“本局”修改。");
                var fresh = SaveEditor.Load(_save.Path);
                if (!fresh.ChecksumOk || fresh.Checksum != _save.Checksum)
                    throw new InvalidOperationException("存档已变化或校验失败，请重新读取。");
                string payload = fresh.Payload;
                int changed = 0;
                foreach (var (field, input) in _saveInputs)
                {
                    string text = input.Value.Trim();
                    if (!input.Enabled || text == _original[field]) continue;
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                        || !double.IsFinite(v) || v < field.Minimum || v > 1000000000 || (!field.Decimal && v != Math.Truncate(v)))
                        throw new ArgumentException(field.Label + "输入无效，请检查范围和小数。");
                    if (v == SaveEditor.GetNumber(fresh.PayloadNode, field.SaveKey)) continue;
                    payload = SaveEditor.PatchField(payload, field.SaveKey, v.ToString("R", CultureInfo.InvariantCulture));
                    changed++;
                }
                if (changed == 0) { _saveStatus.Text = "没有变化，未写入"; return; }
                string bak = SaveEditor.Commit(fresh, payload);
                var verify = SaveEditor.Load(fresh.Path);
                _saveStatus.Text = verify.ChecksumOk
                    ? "已写入 " + changed + " 项，校验通过。备份：" + Path.GetFileName(bak)
                    : "写入后校验失败！已保留备份：" + Path.GetFileName(bak);
                _saveStatus.ForeColor = verify.ChecksumOk ? Theme.Ok : Theme.Bad;
                LoadSave(false);
            }
            catch (Exception ex)
            {
                _saveStatus.Text = "写入失败：" + ex.Message;
                _saveStatus.ForeColor = Theme.Bad;
            }
        }

        // ---------------- scan page actions ----------------

        private bool _scanning;
        private async Task DoScan(bool first)
        {
            if (_scanning) return;
            var page = _pages[3];
            try
            {
                if (!_live.Attached && !_live.Attach()) { _scanStatus.Text = string.IsNullOrEmpty(_live.LastError) ? "未附加游戏进程" : _live.LastError; return; }
                double v = double.Parse(_scanValue.Value.Trim(), CultureInfo.InvariantCulture);
                object val = _scanType == ScanType.Int ? (object)(int)Math.Round(v)
                    : (_scanType == ScanType.Double ? (object)v : (object)(float)v);
                var sw = Stopwatch.StartNew();
                var session = _live.Pm;
                var type = _scanType;
                var previous = first ? null : _scanResults.ToArray();
                _scanning = true;
                page.Enabled = false;
                _scanList.Items.Clear();
                _scanResults.Clear();
                _scanStatus.Text = "扫描中，可按热键返回游戏。";
                var results = await Task.Run(() =>
                {
                    using var reader = ProcessMemory.Open(session.Pid, false);
                    return first ? Scanner.Scan(reader, type, val, null, true, 200000) : Scanner.Refine(reader, previous, type, val);
                });
                if (IsDisposed || _live.Pm != session) return;
                _scanResults = results;
                sw.Stop();
                _scanStatus.Text = (first ? "首次" : "再次") + "扫描 " + val + " 命中 " + _scanResults.Count + " 个（" + sw.ElapsedMilliseconds + "ms）";
                if (_scanResults.Count == 200000) _scanStatus.Text = "已达 20 万结果上限，仅保留部分候选；建议用较少见的初值。";
                _scanList.BeginUpdate();
                _scanList.Items.Clear();
                foreach (var a in _scanResults.Take(300)) _scanList.Items.Add("0x" + a.ToString("X12"));
                _scanList.EndUpdate();
            }
            catch (Exception ex) { if (!IsDisposed) _scanStatus.Text = "扫描失败：" + ex.Message; }
            finally { _scanning = false; if (!IsDisposed) page.Enabled = true; }
        }

        private void WriteSelected()
        {
            try
            {
                if (_scanList.SelectedIndex < 0) { _scanStatus.Text = "先在列表里选一个地址"; return; }
                long addr = _scanResults[_scanList.SelectedIndex];
                double v = double.Parse(_writeValue.Value.Trim(), CultureInfo.InvariantCulture);
                bool ok = _scanType == ScanType.Int ? _live.Pm.WriteInt(addr, (int)Math.Round(v))
                    : (_scanType == ScanType.Double ? _live.Pm.WriteDouble(addr, v) : _live.Pm.WriteFloat(addr, (float)v));
                _scanStatus.Text = ok ? ("已写入 0x" + addr.ToString("X")) : "写入失败";
            }
            catch (Exception ex) { _scanStatus.Text = "写入失败：" + ex.Message; }
        }

        private void FreezeSelected()
        {
            try
            {
                if (_scanList.SelectedIndex < 0) { _scanStatus.Text = "先在列表里选一个地址"; return; }
                long addr = _scanResults[_scanList.SelectedIndex];
                double v = double.Parse(_writeValue.Value.Trim(), CultureInfo.InvariantCulture);
                _live.Freezes.Add(new FreezeEntry { Address = addr, Type = _scanType, Value = v });
                RefreshFreezes();
                _scanStatus.Text = "已加入冻结：0x" + addr.ToString("X") + " = " + v;
            }
            catch (Exception ex) { _scanStatus.Text = "冻结失败：" + ex.Message; }
        }
    }
}
