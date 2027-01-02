// 브라우저 창: 탭, 이동, 북마크·기록, 찾기, 보안(캡처 방지·감지), 설정, 업데이트 확인

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace YDBrowser
{
    // 탭 하나 = 웹 화면 하나
    class Tab
    {
        public WebView2 View = NewView();
        public StartPage Start;  // 새 탭 화면 (내 바로가기). 사이트를 열 때까지 웹 화면을 덮는다
        public string Title = "새 탭";
        public Image Icon;
        public bool Loading;
        public string Pending;   // 화면 준비 전에 요청된 주소, 그 뒤에는 마지막 주소 (웹 엔진이 죽었을 때 다시 연다)
        public Task Ready;
        public Tab Opener;       // 이 탭을 연 탭 (페이지가 연 창일 때)
        public readonly List<double> Crashes = new List<double>();
        public readonly bool Private;   // 시크릿 탭: 주소를 기록·탭 저장·로그 어디에도 남기지 않는다
        public bool Pinned;      // 고정 탭: 늘 탭 줄 맨 앞에 모여 있다
        public Tab Mate;         // 화면 분할로 나란히 보는 탭 (서로 가리킨다)
        public bool Muted;       // 소리 끔 (웹 엔진이 죽어 화면을 새로 만들어도 이어진다)
        public readonly HashSet<string> AdFilters = new HashSet<string>();   // 엔진에 알려 달라고 한 광고 주소
        public bool AskFiles;    // 파일을 고르려 할 때 먼저 물어보는 중 (AI 사이트)
        public bool AskingHttp, DeniedHttp;   // http 로 가도 되는지 묻는 중 / 마지막 답이 '취소' (페이지가 되풀이해 보내도 창이 끝없이 뜨지 않게)
        public readonly HashSet<string> Held = new HashSet<string>();   // 이동을 취소한 주소 (광고 틀, 묻고 있는 http). 취소해도 요청은 나가므로 BlockRequests 가 막는다
        public double LastUsed;  // 마지막으로 보였거나 소리·다운로드가 있던 때 (MainForm.clock 초)

        public Tab(bool isPrivate = false)
        {
            Private = isPrivate;
            if (isPrivate) Title = "새 시크릿 탭";
        }

        public static WebView2 NewView() { return new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.White }; }

        public CoreWebView2 Core { get { return View.CoreWebView2; } }

        public bool Asleep { get { return Is(c => c.IsSuspended); } }
        public bool Playing { get { return Is(c => c.IsDocumentPlayingAudio); } }   // 소리가 나는 중 (음소거해도 true)
        public bool FullScreen { get { return Is(c => c.ContainsFullScreenElement); } }   // 동영상 등을 전체 화면으로 켬

        bool Is(Func<CoreWebView2, bool> what)
        {
            try { return Core != null && what(Core); }
            catch (Exception) { return false; }   // 탭이 이미 닫혔거나 웹 엔진이 꺼짐
        }

        public string Url
        {
            get
            {
                try { return Core != null ? Core.Source : (Pending ?? ""); }
                catch (Exception) { return Pending ?? ""; }   // 탭이 이미 닫힘
            }
        }
    }

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookExW(int id, HookProc proc, IntPtr mod, uint thread);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int n, IntPtr wp, IntPtr lp);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32.dll")] public static extern int GetMessageW(out MSG m, IntPtr hwnd, uint min, uint max);
        public delegate IntPtr HookProc(int n, IntPtr wp, IntPtr lp);
        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

        // 사용자가 ⋮ 메뉴에서 캡처 방지를 껐는지. 저장하지 않으므로 시작할 때는 항상 켜짐
        public static bool ProtectOn = true;

        // 창을 캡처에서 빼거나(0x11, Windows 10 2004 이상), 안 되면 캡처 화면을 검게(0x01). 결과 설명, 실패면 null
        public static string ProtectWindow(IntPtr hwnd)
        {
#if NOPROTECT
            return "시험용 빌드 - 보호 꺼짐";   // 화면 확인용 임시 빌드에서만 (build.ps1 은 이 기호를 쓰지 않음)
#endif
            try
            {
                if (!ProtectOn) return SetWindowDisplayAffinity(hwnd, 0) ? "캡처 방지 꺼짐" : null;
                if (SetWindowDisplayAffinity(hwnd, 0x11)) return "창을 캡처에서 제외";
                if (SetWindowDisplayAffinity(hwnd, 0x01)) return "캡처 화면을 검게 처리";
            }
            catch (Exception) { }
            return null;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO { public uint cbSize, dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

        // 이 컴퓨터의 키보드·마우스를 마지막으로 쓴 뒤 지난 시간(초)
        public static double IdleSeconds()
        {
            var i = new LASTINPUTINFO { cbSize = 8 };
            return GetLastInputInfo(ref i) ? ((uint)Environment.TickCount - i.dwTime) / 1000.0 : 0;
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int what, ref int value, int size);

        public static void DarkTitle(IntPtr hwnd, bool dark)
        {
            int on = dark ? 1 : 0;
            try { DwmSetWindowAttribute(hwnd, 20, ref on, 4); }   // DWMWA_USE_IMMERSIVE_DARK_MODE. 예전 Windows 에서는 무시된다
            catch (Exception) { }
        }

        // Windows 설정의 '앱 모드'가 어둡게인지
        public static bool WindowsDark()
        {
            try { return (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) as int? ?? 1) == 0; }
            catch (Exception) { return false; }
        }

        [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint format);

        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, EnumProc p, IntPtr l);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern bool EndDialog(IntPtr h, IntPtr result);

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr h, uint msg, IntPtr wp, IntPtr lp);

        // 그 프로세스가 따로 띄운 창(권한 묻기, 화면 속 화면 등)을 닫는다. 숨기면 다시 보일 때 내용이 비어 나온다
        public static void CloseWindows(uint pid)
        {
            EnumWindows((h, l) =>
            {
                uint p;
                GetWindowThreadProcessId(h, out p);
                if (p == pid && IsWindowVisible(h)) PostMessageW(h, 0x10, IntPtr.Zero, IntPtr.Zero);   // WM_CLOSE
                return true;
            }, IntPtr.Zero);
        }

        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr h, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc p, uint pid, uint thread, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint what);
        [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int index);
        [DllImport("user32.dll")] static extern int GetWindowTextLengthW(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
        static WinEventProc keepPip;   // 대리자가 GC 로 사라지지 않게
        static IntPtr pipHook;

        // 웹 엔진(pid)이 '화면 속 화면' 창을 띄우면 바로 숨기고 닫는다. 다른 프로세스의 창이라 캡처 방지를 걸 수 없다
        // 권한·메뉴·목록 등 다른 창은 주인 창(owner)이 있고, 웹 알림은 제목이 비어 있으며, 웹 화면은 자식 창이고 '항상 위'가 아니다. 웹 화면을 잘못 닫으면 웹 엔진이 꺼진다
        public static void WatchPip(uint pid, Func<bool> block)
        {
            if (pipHook != IntPtr.Zero) UnhookWinEvent(pipHook);
            keepPip = (hook, ev, h, obj, child, thread, time) =>
            {
                if (obj != 0 || child != 0 || GetAncestor(h, 2) != h || GetWindow(h, 4) != IntPtr.Zero || (GetWindowLongW(h, -20) & 8) == 0) return;   // GA_ROOT, GW_OWNER, WS_EX_TOPMOST
                var s = new StringBuilder(32);
                GetClassNameW(h, s, s.Capacity);
                if (s.ToString() != "Chrome_WidgetWin_1" || GetWindowTextLengthW(h) == 0 || !block()) return;
                ShowWindowAsync(h, 0);
                PostMessageW(h, 0x10, IntPtr.Zero, IntPtr.Zero);   // WM_CLOSE
            };
            pipHook = SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, keepPip, pid, 0, 0);   // EVENT_OBJECT_SHOW
        }

        // 떠 있는 메시지 상자를 모두 '취소'로 닫는다 (예/아니요만 있는 상자는 닫기 메시지로 안 닫힌다)
        public static void CancelMessageBoxes()
        {
            EnumThreadWindows(GetCurrentThreadId(), (h, l) =>
            {
                if (IsSystemBox(h)) EndDialog(h, (IntPtr)2);   // IDCANCEL
                return true;
            }, IntPtr.Zero);
        }

        static bool IsSystemBox(IntPtr h) { return HasClass(h, "#32770"); }

        static bool HasClass(IntPtr h, string name)
        {
            var s = new StringBuilder(16);
            GetClassNameW(h, s, s.Capacity);
            return s.ToString() == name;
        }

        static HookProc keepBox;   // 대리자가 GC 로 사라지지 않게
        static WinEventProc keepList;
        static IntPtr boxHook, listHook;

        // Windows 가 만드는 상자(메시지 상자, 파일 열기·저장)에도 캡처 방지를 건다. 이 스레드에서 뜨는 것만 온다
        public static void GuardBoxes()
        {
            keepBox = (n, wp, lp) =>
            {
                if (n == 5 && IsSystemBox(wp)) ProtectWindow(wp);   // HCBT_ACTIVATE: 창을 만든 뒤, 보이기 전
                return CallNextHookEx(IntPtr.Zero, n, wp, lp);
            };
            boxHook = SetWindowsHookExW(5, keepBox, IntPtr.Zero, GetCurrentThreadId());   // WH_CBT
            // 콤보 상자에서 펼친 목록도 별도 창이다. 활성화되지 않고, 만들 때는 걸리지 않아서 보일 때 건다
            keepList = (hook, ev, h, obj, child, thread, time) => { if (obj == 0 && HasClass(h, "ComboLBox")) ProtectWindow(h); };
            listHook = SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, keepList, (uint)Process.GetCurrentProcess().Id, GetCurrentThreadId(), 0);   // EVENT_OBJECT_SHOW
        }

        public static void UnguardBoxes()
        {
            UnhookWindowsHookEx(boxHook);
            UnhookWinEvent(listHook);
        }

        public static bool OurWindowInFront()
        {
            uint pid;
            GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            return pid == (uint)Process.GetCurrentProcess().Id;
        }

        static HookProc keep;   // 대리자가 GC 로 사라지지 않게
        static IntPtr keyHook;
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);

        // 프로그램을 끝내기 직전에 부른다. 끝나는 중에 감시 함수가 불리면 오류(c0020001)로 꺼진다
        public static void StopWatching()
        {
            UnhookWinEvent(pipHook);
            UnhookWindowsHookEx(keyHook);
        }

        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        static bool f11Down;
        static uint f11Last;

        // F11 을 새로 누른 것인지 (누르고 있으면 반복해서 오므로 처음 한 번만 true)
        // 떼는 신호를 놓쳐도 F11 이 먹통이 되지 않게, 1.5초 넘게 조용했으면 새로 누른 것으로 본다
        public static bool FreshF11(bool down, uint now)
        {
            bool fresh = down && (!f11Down || now - f11Last > 1500);
            f11Down = down;
            f11Last = now;
            return fresh;
        }

        static bool NoModifiers() { return new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.All(k => GetAsyncKeyState(k) >= 0); }

        // PrintScreen·F11 감지: 웹 화면(다른 프로세스)에 포커스가 있어도 알 수 있게 키보드 훅을 따로 스레드에서 돌린다
        public static void WatchKeys(Action onPress, IntPtr main, Action onF11)
        {
            var th = new Thread(() =>
            {
                keep = (n, wp, lp) =>
                {
                    // PrintScreen 은 누를 때가 아니라 뗄 때만 오는 경우가 있어 둘 다 본다 (0x2C = VK_SNAPSHOT)
                    if (n == 0 && Marshal.ReadInt32(lp) == 0x2C)
                        try { onPress(); } catch (Exception) { }
                    // F11: 원격 화면이 키를 가져가 전체 화면을 못 끝내는 일이 없게 먼저 받고, 웹 화면으로는 보내지 않는다
                    if (n == 0 && Marshal.ReadInt32(lp) == 0x7A && GetForegroundWindow() == main && NoModifiers())
                    {
                        bool down = (int)wp == 0x100 || (int)wp == 0x104;   // WM_KEYDOWN, WM_SYSKEYDOWN
                        if (FreshF11(down, (uint)Environment.TickCount))
                            try { onF11(); } catch (Exception) { }
                        return (IntPtr)1;
                    }
                    return CallNextHookEx(IntPtr.Zero, n, wp, lp);
                };
                keyHook = SetWindowsHookExW(13, keep, GetModuleHandleW(null), 0);
                if (keyHook == IntPtr.Zero) return;
                MSG m;
                while (GetMessageW(out m, IntPtr.Zero, 0, 0) > 0) { }
            });
            th.IsBackground = true;
            th.Start();
        }
    }

    // 메뉴는 별도 창이라 캡처 방지를 따로 적용한다 (북마크 등이 보이므로). 켜고 끈 상태를 따라가게 열 때마다
    class ProtectedMenu : ContextMenuStrip
    {
        public static ProtectedMenu Last;   // 마지막에 연 메뉴 (잠글 때 닫는다)

        protected override void OnOpening(System.ComponentModel.CancelEventArgs e)
        {
            base.OnOpening(e);
            if (Ui.Dark) Renderer = new DarkMenu();
            else RenderMode = ToolStripRenderMode.ManagerRenderMode;
            ForeColor = Ui.Dark ? Ui.T("#202124") : Color.Empty;
            Native.ProtectWindow(Handle);
            Last = this;
        }
    }

    // 모든 대화 상자도 캡처 방지를 적용한다 (북마크·방문 기록 목록이 보이므로)
    class Dialog : Form
    {
        public Dialog(string title)
        {
            Text = title;
            Font = Ui.Font;
            BackColor = Ui.T("#ffffff");
            ForeColor = Ui.T("#202124");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.ProtectWindow(Handle);
            Native.DarkTitle(Handle, Ui.Dark);
        }

        protected override void OnLoad(EventArgs e)
        {
            if (Ui.Dark) Ui.Darken(this);
            base.OnLoad(e);
        }
    }

    // 메시지 상자. 어두운 화면에서는 Windows 의 상자를 어둡게 할 수 없어 같은 일을 하는 창을 대신 띄운다
    static class MessageBox
    {
        public static DialogResult Show(string text, string title, MessageBoxButtons buttons = MessageBoxButtons.OK, MessageBoxIcon icon = MessageBoxIcon.None)
        {
            return System.Windows.Forms.MessageBox.Show(text, title, buttons, icon);
        }

        public static DialogResult Show(IWin32Window owner, string text, string title, MessageBoxButtons buttons = MessageBoxButtons.OK, MessageBoxIcon icon = MessageBoxIcon.None,
            MessageBoxDefaultButton first = MessageBoxDefaultButton.Button1)
        {
            if (!Ui.Dark) return System.Windows.Forms.MessageBox.Show(owner, text, title, buttons, icon, first);
            using (var d = new Dialog(title) { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Ui.S(10)) })
            {
                var g = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
                var sign = icon == MessageBoxIcon.Warning ? SystemIcons.Warning : icon == MessageBoxIcon.Error ? SystemIcons.Error : icon == MessageBoxIcon.Question ? SystemIcons.Question : SystemIcons.Information;
                if (icon != MessageBoxIcon.None) g.Controls.Add(new PictureBox { Image = sign.ToBitmap(), SizeMode = PictureBoxSizeMode.AutoSize, Margin = new Padding(Ui.S(6)) });
                var body = new Label { Text = text, AutoSize = true, MaximumSize = new Size(Ui.S(440), 0), UseMnemonic = false, Margin = new Padding(Ui.S(6), Ui.S(8), Ui.S(6), Ui.S(12)) };
                g.Controls.Add(body);
                if (icon == MessageBoxIcon.None) g.SetColumnSpan(body, 2);
                var row = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right };
                Action<string, DialogResult> add = (name, result) => row.Controls.Add(new Button { Text = name, DialogResult = result, AutoSize = true });
                if (buttons == MessageBoxButtons.YesNo) { add("예(&Y)", DialogResult.Yes); add("아니요(&N)", DialogResult.No); }
                else add("확인", DialogResult.OK);
                if (buttons == MessageBoxButtons.OKCancel) add("취소", DialogResult.Cancel);
                g.Controls.Add(row);
                g.SetColumnSpan(row, 2);
                d.Controls.Add(g);
                var chosen = (Button)row.Controls[first == MessageBoxDefaultButton.Button2 ? 1 : 0];
                d.AcceptButton = chosen;
                if (buttons != MessageBoxButtons.YesNo) d.CancelButton = (Button)row.Controls[row.Controls.Count - 1];   // Esc
                d.ActiveControl = chosen;
                if (icon == MessageBoxIcon.Warning) System.Media.SystemSounds.Exclamation.Play();
                else if (icon == MessageBoxIcon.Error) System.Media.SystemSounds.Hand.Play();
                else if (icon != MessageBoxIcon.None) System.Media.SystemSounds.Asterisk.Play();
                return d.ShowDialog(owner);
            }
        }
    }

    class MainForm : Form
    {
        readonly string settingsFile, dataFile, logFile;
        public Dictionary<string, object> Settings;
        List<Dictionary<string, object>> bookmarks = new List<Dictionary<string, object>>();
        List<Dictionary<string, object>> shortcuts = new List<Dictionary<string, object>>();   // 새 탭의 내 바로가기 (title, url)
        List<Dictionary<string, object>> history = new List<Dictionary<string, object>>();
        Dictionary<string, object> session = new Dictionary<string, object>();
        string startupNotice;
        bool dataLocked, settingsLocked;   // 시작할 때 못 읽은 파일은 이번 실행 동안 덮어쓰지 않는다
        readonly List<double> engineCrashes = new List<double>();
        bool restarting, updating, clearing, updateWaiting;   // updateWaiting: 새 버전 안내가 잠금이 풀리기를 기다리는 중
        bool locked, startPending, askingPaste, askingHttp, askingFile;   // startPending: 잠긴 채 시작해서 아직 탭을 열지 않음
        int pinFails;
        uint pipPid;   // 화면 속 화면을 지켜보는 웹 엔진의 프로세스 번호
        bool engineReady;   // Windows 가 새 웹 엔진을 깔았다. 다시 시작해야 쓴다
        readonly HashSet<string> httpAllowed = new HashSet<string>();   // 암호화 안 된 사이트 중 이번 실행 동안 열기로 한 곳
        double pinWaitUntil, lastIdleCheck, nextUpdateCheck, nextEngineAsk;
        readonly System.Windows.Forms.Timer lockTimer = new System.Windows.Forms.Timer { Interval = 250 };   // 잠긴 동안만: 새로 뜬 엔진 창을 닫는다
        public string UpdateStage;   // 창이 닫힌 뒤 바꿔 넣을 새 버전 폴더 (Program.Main 이 처리)
        public bool RestartMe;       // 창이 닫힌 뒤 프로그램을 다시 켠다
        public bool ReopenTabs;      // 다시 켜진 것이면 '시작할 때' 설정과 상관없이 보던 탭을 연다
        public uint EnginePid { get { return pipPid; } }
        string savedTabs, saveError;
        readonly List<KeyValuePair<object, CoreWebView2DownloadOperation>> downloads = new List<KeyValuePair<object, CoreWebView2DownloadOperation>>();   // (시작한 웹 화면, 다운로드)
        bool plainWarned, inactiveCover, findActive;
        HashSet<string> detected = new HashSet<string>();
        string captureCoverText = "";
        readonly List<string> closedTabs = new List<string>();
        readonly List<Tab> tabs = new List<Tab>();
        Tab current;
        Task<CoreWebView2Environment> env;
        double lastCaptureKey;
        readonly Stopwatch clock = Stopwatch.StartNew();

        // 화면 부품
        readonly Panel page = new Panel { Dock = DockStyle.Fill };
        readonly Panel webHost = new Panel { Dock = DockStyle.Fill };
        readonly Panel divider = new Panel { Visible = false, Cursor = Cursors.VSplit };   // 화면 분할의 가운데 막대
        readonly System.Windows.Forms.Timer splitTimer = new System.Windows.Forms.Timer { Interval = 100 };   // 화면 분할 동안만: 누른 쪽을 지금 탭으로
        double splitAt = 0.5;
        readonly TabStrip strip = new TabStrip { Dock = DockStyle.Top };
        readonly Panel toolbar = new Panel { Dock = DockStyle.Top };
        readonly FlowLayoutPanel bmBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        readonly ProgressBarLine progress = new ProgressBarLine { Dock = DockStyle.Top };
        readonly Panel findBar = new Panel { Dock = DockStyle.Bottom, Visible = false };
        readonly TextBox findInput = new TextBox { Font = new Font("Malgun Gothic", 10f) };
        readonly Label findCount = new Label { AutoSize = true };
        readonly Label status = new Label { Dock = DockStyle.Bottom, Visible = false, AutoSize = false, TextAlign = ContentAlignment.MiddleLeft };
        readonly System.Windows.Forms.Timer statusTimer = new System.Windows.Forms.Timer();
        readonly Label cover = new Label { Dock = DockStyle.Fill, Visible = false, BackColor = Ui.Hex("#202124"), ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Malgun Gothic", 14f) };
        readonly Panel lockPanel = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Ui.Hex("#202124") };
        readonly TextBox lockBox = new TextBox { UseSystemPasswordChar = true, Font = new Font("Malgun Gothic", 14f), TextAlign = HorizontalAlignment.Center, AccessibleName = "PIN" };
        readonly Label lockNote = new Label { AutoSize = false, ForeColor = Ui.Hex("#f28b82"), TextAlign = ContentAlignment.MiddleCenter };
        readonly Panel logPanel = new Panel { Dock = DockStyle.Right, Visible = false };
        readonly Splitter logSplit = new Splitter { Dock = DockStyle.Right, Visible = false };
        readonly Label logHead = new Label { Text = "Security Logs", Dock = DockStyle.Top, Height = Ui.S(26), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(Ui.S(6), 0, 0, 0) };
        readonly TextBox logView = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9f) };
        readonly ListBox suggest = new ListBox { Visible = false, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
        readonly List<string> suggestUrls = new List<string>();
        readonly Label exitFull = new Label { Visible = false, AutoSize = true, BackColor = Ui.Hex("#202124"), ForeColor = Color.White,
            Cursor = Cursors.Hand, Text = "✕ 전체 화면 끝내기 (F11)" };
        readonly System.Windows.Forms.Timer fullTimer = new System.Windows.Forms.Timer { Interval = 200 };
        double fullSince;
        Omnibox omni;
        IconButton backBtn, fwdBtn, reloadBtn;
        ToolStripMenuItem bmBarItem, logItem, protectItem, splitItem, adItem;
        Dictionary<string, double> zooms = new Dictionary<string, double>();   // 사이트(호스트)별 화면 크기. 원래 크기(1)는 적지 않는다
        readonly Dictionary<string, double> zoomPrivate = new Dictionary<string, double>();   // 시크릿 탭에서 바꾼 크기 (파일에 적지 않는다)
        Dictionary<string, object> icons = new Dictionary<string, object>();   // 새 탭 단추의 사이트 아이콘: 사이트 이름 → PNG(base64). 바로가기·자주 간 사이트 것만
        readonly HashSet<string> iconSeen = new HashSet<string>();   // 이번 실행에서 아이콘을 남긴 사이트
        readonly HashSet<string> zoomUnsaved = new HashSet<string>();   // 방문 기록 저장을 끈 동안 생긴 사이트 (파일에 적지 않는다)
        readonly HashSet<string> adAllowPrivate = new HashSet<string>();   // 시크릿 탭에서 광고를 허용한 사이트 (파일에 적지 않는다)
        readonly Label protectBand = new Label { Dock = DockStyle.Top, Visible = false, BackColor = Ui.Hex("#d93025"), ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand, Text = "⚠ 캡처 방지가 꺼져 있습니다. 이 화면이 캡처될 수 있습니다. (여기를 누르면 다시 켜집니다)" };

        // dir: 데이터 파일 폴더 (자체 시험에서만 다른 폴더)
        public MainForm(string dir = null)
        {
            settingsFile = Path.Combine(dir ?? App.BaseDir, "settings.json");
            dataFile = Path.Combine(dir ?? App.BaseDir, "browser_data.json");
            logFile = Path.Combine(dir ?? App.BaseDir, "security.log");
            Text = App.Name + " - 보안 모드";
            Font = Ui.Font;
            Size = new Size(Ui.S(1200), Ui.S(900));
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }
            Settings = Core.LoadSettings(settingsFile, () => settingsLocked = true);
            LoadData();
            if (settingsLocked) startupNotice = (startupNotice != null ? startupNotice + "\n\n" : "") + "설정 파일이 잠겨 있어 기본 설정으로 시작합니다. 원래 설정을 지키기 위해 이번에는 설정을 저장하지 않습니다.\n\n정해 둔 화면 잠금(PIN)과 붙여넣기 경고의 지정 단어도 이번에는 적용되지 않습니다. 잠시 뒤 프로그램을 다시 시작하세요.";
            strip.Tabs = tabs;

            // 화면: 크롬처럼 [탭 줄] [주소 줄] [북마크바] [진행 표시] [웹 화면] [찾기 줄] [알림 줄]
            page.Controls.Add(webHost);
            webHost.Controls.Add(divider);
            webHost.Resize += (s, e) => { if (current != null && current.Mate != null) Arrange(); };
            webHost.Paint += (s, e) =>   // 분할 중이면 지금 탭(주소창이 가리키는 쪽) 위에 파란 줄. 하나만 보일 때는 웹 화면에 덮여 안 보인다
            {
                if (current != null) using (var b = new SolidBrush(Ui.T("#1a73e8"))) e.Graphics.FillRectangle(b, current.View.Left, 0, current.View.Width, current.View.Top);
            };
            splitTimer.Tick += (s, e) => FollowFocus();
            divider.MouseMove += (s, e) =>
            {
                if (e.Button != MouseButtons.Left || webHost.Width == 0) return;
                splitAt = Math.Min(0.8, Math.Max(0.2, (double)(divider.Left + e.X) / webHost.Width));
                Arrange();
            };
            page.Controls.Add(progress);
            page.Controls.Add(bmBar);
            page.Controls.Add(BuildToolbar());
            page.Controls.Add(strip);
            page.Controls.Add(BuildFindBar());
            page.Controls.Add(status);
            status.Height = Ui.S(24);
            status.Padding = new Padding(Ui.S(8), 0, 0, 0);
            statusTimer.Tick += (s, e) => { statusTimer.Stop(); status.Visible = false; ResetStatusColor(); };
            bmBar.Padding = new Padding(Ui.S(8), Ui.S(1), Ui.S(8), Ui.S(3));

            var logClose = new IconButton("✕", "로그 창 닫기", 22, 8f) { Dock = DockStyle.Right };
            logClose.Click += (s, e) => ToggleLogWindow();
            logHead.Controls.Add(logClose);
            logPanel.Controls.Add(logView);
            logPanel.Controls.Add(logHead);
            logPanel.Width = Ui.S(380);

            Controls.Add(page);
            Controls.Add(logSplit);
            Controls.Add(logPanel);
            Controls.Add(cover);
            Controls.Add(BuildLockPanel());
            cover.Click += (s, e) => { if (captureCoverText != "") OpenSettings(); };   // 메뉴까지 가려져 설정을 열 길이 없다
            protectBand.Height = Ui.S(28);
            protectBand.Click += (s, e) => SetProtection(true);
            Controls.Add(protectBand);
            exitFull.Padding = new Padding(Ui.S(14), Ui.S(8), Ui.S(14), Ui.S(8));
            exitFull.Click += (s, e) => { if (fullscreen) ToggleFullscreen(); };
            fullTimer.Tick += (s, e) => ShowExitFull();
            Controls.Add(exitFull);
            Controls.Add(suggest);
            suggest.BringToFront();

            strip.Selected += i => Select(tabs[i]);
            strip.CloseRequested += CloseTab;
            strip.NewRequested += () => NewTab(null);
            strip.MenuRequested += ShowTabMenu;
            strip.Moved += (a, b) =>
            {
                var t = tabs[a];
                tabs.RemoveAt(a);
                tabs.Insert(b, t);
                TabsMoved();
            };
            suggest.MouseClick += (s, e) => ChooseSuggestion();
            ApplyTheme();
            RefreshBookmarkBar();
            RestoreWindowBounds();
        }

        // 밝은 화면·어두운 화면. 웹 페이지의 색은 ApplyProfile 이 사이트에 알린다 (어두운 화면을 만들어 둔 사이트만 바뀐다)
        void ApplyTheme()
        {
            Ui.Dark = S("theme") == "dark" || (S("theme") == "auto" && Native.WindowsDark());
            foreach (var c in new Control[] { this, webHost, toolbar, bmBar, findBar, findInput, logPanel, logView, suggest }) c.BackColor = Ui.T("#ffffff");
            foreach (var c in new Control[] { findInput, suggest, logHead }) c.ForeColor = Ui.T("#202124");
            divider.BackColor = logSplit.BackColor = progress.BackColor = Ui.T("#dadce0");
            findCount.ForeColor = Ui.T("#5f6368");
            logView.ForeColor = Ui.T("#2c3e50");
            logHead.BackColor = Ui.T("#f1f3f4");
            if (!statusTimer.Enabled) ResetStatusColor();
            omni.Restyle();
            RefreshStarts();
            if (IsHandleCreated) Native.DarkTitle(Handle, Ui.Dark);
            Invalidate(true);
        }

        // ---------- 데이터 저장/불러오기 ----------
        static List<Dictionary<string, object>> Items(Dictionary<string, object> d, string key, params string[] need)
        {
            object v;
            var list = new List<Dictionary<string, object>>();
            if (d.TryGetValue(key, out v) && v is object[])
                foreach (var o in (object[])v)
                {
                    var item = o as Dictionary<string, object>;
                    if (item != null && need.All(k => item.ContainsKey(k) && item[k] is string)) list.Add(item);
                }
            return list;
        }

        void LoadData()
        {
            if (!File.Exists(dataFile)) return;
            try
            {
                var d = Core.LoadStore(dataFile);
                bookmarks = Items(d, "bookmarks", "url", "title");
                shortcuts = Items(d, "shortcuts", "url", "title");
                history = Items(d, "history", "url", "time");
                object s;
                if (d.TryGetValue("icons", out s) && s is Dictionary<string, object>) icons = (Dictionary<string, object>)s;
                if (d.TryGetValue("zoom", out s)) zooms = Core.ReadZooms(s);
                session = d.TryGetValue("session", out s) && s is Dictionary<string, object> ? (Dictionary<string, object>)s : new Dictionary<string, object>();
            }
            catch (Exception e)
            {
                if (Core.IsLocked(e))
                {
                    dataLocked = true;
                    startupNotice = "북마크·방문 기록 파일이 잠겨 있어 읽지 못했습니다. 원래 파일을 지키기 위해 이번에는 북마크와 기록을 저장하지 않습니다. 잠시 뒤 프로그램을 다시 시작하세요.";
                    return;
                }
                // 깨졌거나 풀 수 없는 파일은 덮어쓰지 않고 따로 보관
                string backup = dataFile + ".broken_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                try { File.Move(dataFile, backup); }
                catch (Exception)
                {
                    dataLocked = true;
                    startupNotice = "저장 파일을 읽지 못했고 따로 보관하지도 못했습니다. 원래 파일을 지키기 위해 이번에는 북마크와 기록을 저장하지 않습니다.";
                    return;
                }
                startupNotice = "저장 파일을 읽지 못해 " + Path.GetFileName(backup) + " 로 보관하고 새로 시작합니다. (다른 Windows 계정·PC에서 만든 파일이면 열 수 없습니다)";
            }
        }

        // 파일에 저장했으면 true
        public bool SaveData()
        {
            if (dataLocked) return false;
            if (history.Count > Core.MaxHistory) history = history.Skip(history.Count - Core.MaxHistory).ToList();
            var data = new Dictionary<string, object> { { "bookmarks", bookmarks }, { "shortcuts", shortcuts }, { "icons", icons }, { "history", history }, { "session", session },
                { "zoom", zooms.Where(z => !zoomUnsaved.Contains(z.Key)).ToDictionary(z => z.Key, z => z.Value) } };
            bool encrypted;
            try { encrypted = Core.DumpStore(dataFile, data); }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                if (e.Message != saveError) AddLog("⚠️ 저장 실패: " + e.Message);   // 5초마다 다시 시도하므로 같은 실패는 한 번만 적는다
                saveError = e.Message;
                return false;
            }
            saveError = null;
            if (!encrypted && !plainWarned)
            {
                plainWarned = true;
                AddLog("⚠️ 암호화에 실패해 평문으로 저장했습니다");
            }
            return true;
        }

        // 파일에 저장했으면 true
        bool SaveAppSettings()
        {
            if (settingsLocked) { AddLog("⚠️ 설정을 저장하지 않음 (시작할 때 설정 파일을 읽지 못함)"); return false; }
            try { Core.SaveSettings(settingsFile, Settings); return true; }
            catch (IOException e) { AddLog("⚠️ 설정 저장 실패: " + e.Message); }
            catch (UnauthorizedAccessException e) { AddLog("⚠️ 설정 저장 실패: " + e.Message); }
            return false;
        }

        string S(string key) { return (string)Settings[key]; }
        bool B(string key) { return (bool)Settings[key]; }

        // ---------- 화면 구성 ----------
        Control BuildToolbar()
        {
            toolbar.Height = Ui.S(48);
            backBtn = new IconButton("←", "뒤로 (Alt+←)", 32, 13f);
            fwdBtn = new IconButton("→", "앞으로 (Alt+→)", 32, 13f);
            reloadBtn = new IconButton("⟳", "새로고침 (F5)", 32, 13f);
            backBtn.Click += (s, e) => GoBack();
            fwdBtn.Click += (s, e) => GoForward();
            reloadBtn.Click += (s, e) => ReloadOrStop();
            omni = new Omnibox();
            omni.Box.KeyDown += OnUrlKeyDown;
            omni.Box.TextChanged += (s, e) => { if (omni.Box.Focused) RefreshSuggestions(); };
            omni.Box.GotFocus += (s, e) => BeginInvoke((Action)(() => omni.Box.SelectAll()));
            omni.Box.LostFocus += (s, e) => BeginInvoke((Action)(() => { if (!suggest.Focused) suggest.Visible = false; }));
            omni.Star.Click += (s, e) => ToggleBookmark();
            var menuBtn = new IconButton("⋮", "메뉴", 32, 15f);
            var menu = BuildMenu();
            menuBtn.Click += (s, e) => menu.Show(menuBtn, new Point(menuBtn.Width - menu.Width, menuBtn.Height));
            toolbar.Controls.AddRange(new Control[] { backBtn, fwdBtn, reloadBtn, omni, menuBtn });
            toolbar.Layout += (s, e) =>
            {
                int y = (toolbar.Height - backBtn.Height) / 2, x = Ui.S(8);
                foreach (var b in new[] { backBtn, fwdBtn, reloadBtn }) { b.Location = new Point(x, y); x += b.Width + Ui.S(4); }
                menuBtn.Location = new Point(toolbar.Width - menuBtn.Width - Ui.S(8), y);
                omni.SetBounds(x + Ui.S(4), (toolbar.Height - omni.Height) / 2, menuBtn.Left - x - Ui.S(10), omni.Height);
            };
            return toolbar;
        }

        ContextMenuStrip BuildMenu()
        {
            var m = new ProtectedMenu { Font = Ui.Font, ShowCheckMargin = true, ShowImageMargin = false };
            Func<string, string, Action, ToolStripMenuItem> add = (text, keys, act) =>
            {
                var item = new ToolStripMenuItem(text) { ShortcutKeyDisplayString = keys };
                item.Click += (s, e) => act();
                m.Items.Add(item);
                return item;
            };
            add("새 탭", "Ctrl+T", () => NewTab(null));
            add("새 시크릿 탭", "Ctrl+Shift+N", () => NewTab(null, isPrivate: true));
            splitItem = add("화면 분할", "", () => ToggleSplit(current));
            add("열린 탭 찾기…", "Ctrl+Shift+A", FindTab);
            m.Opening += (s, e) => splitItem.Checked = current != null && current.Mate != null;
            m.Items.Add(new ToolStripSeparator());
            add("북마크 목록", "", ShowBookmarks);
            add("북마크 가져오기…", "", ImportBookmarks);
            add("내 바로가기에 더하기…", "", AddPageShortcut);
            add("백업 만들기…", "", MakeBackup);
            add("백업 불러오기…", "", RestoreBackup);
            bmBarItem = add("북마크바 표시", "Ctrl+Shift+B", ToggleBookmarkBar);
            bmBarItem.Checked = B("show_bookmark_bar");
            add("방문 기록", "Ctrl+H", ShowHistory);
            add("닫은 탭 다시 열기", "Ctrl+Shift+T", ReopenClosedTab);
            add("다운로드 목록", "Ctrl+J", ShowDownloads);
            add("인터넷 사용 기록 삭제…", "Ctrl+Shift+Del", ClearBrowsingData);
            add("사이트 권한…", "", ShowPermissions);
            adItem = add("이 사이트의 광고 차단", "", ToggleAds);
            m.Opening += (s, e) =>
            {
                adItem.Enabled = B("adblock") && current != null && Core.HostOf(current.Url) != "";
                adItem.Checked = adItem.Enabled && !Core.HostIn(current.Url, AdAllow(current));
            };
            m.Items.Add(new ToolStripSeparator());
            add("페이지에서 찾기", "Ctrl+F", ShowFindBar);
            add("확대", "Ctrl++", () => Zoom(0.1));
            add("축소", "Ctrl+-", () => Zoom(-0.1));
            add("원래 크기", "Ctrl+0", () => Zoom(0));
            add("전체 화면", "F11", ToggleFullscreen);
            m.Items.Add(new ToolStripSeparator());
            add("화면 잠금", "Ctrl+Alt+L", LockNow);
            protectItem = add("캡처 방지", "", ToggleProtection);
            protectItem.Checked = true;
            logItem = add("보안 로그", "", ToggleLogWindow);
            add("설정", "", OpenSettings);
            return m;
        }

        Control BuildFindBar()
        {
            findBar.Height = Ui.S(44);
            findBar.Paint += (s, e) => { using (var p = new Pen(Ui.T("#dadce0"))) e.Graphics.DrawLine(p, 0, 0, findBar.Width, 0); };
            findInput.TextChanged += (s, e) => FindText(findInput.Text, false, true);
            findInput.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { FindText(findInput.Text, e.Shift, false); e.SuppressKeyPress = true; }
            };
            var up = new IconButton("▲", "이전 찾기 (Shift+F3)", 30, 9f);
            var down = new IconButton("▼", "다음 찾기 (F3)", 30, 9f);
            var close = new IconButton("✕", "닫기 (Esc)", 30, 9f);
            up.Click += (s, e) => FindText(findInput.Text, true, false);
            down.Click += (s, e) => FindText(findInput.Text, false, false);
            close.Click += (s, e) => HideFindBar();
            findBar.Controls.AddRange(new Control[] { findInput, findCount, up, down, close });
            findBar.Layout += (s, e) =>
            {
                int y = (findBar.Height - up.Height) / 2;
                close.Location = new Point(findBar.Width - close.Width - Ui.S(10), y);
                down.Location = new Point(close.Left - down.Width - Ui.S(4), y);
                up.Location = new Point(down.Left - up.Width - Ui.S(4), y);
                findCount.Location = new Point(up.Left - findCount.Width - Ui.S(10), (findBar.Height - findCount.Height) / 2);
                findInput.SetBounds(Ui.S(10), (findBar.Height - findInput.Height) / 2, Math.Max(50, findCount.Left - Ui.S(20)), findInput.Height);
            };
            return findBar;
        }

        void RefreshBookmarkBar()
        {
            bmBar.SuspendLayout();
            foreach (Control c in bmBar.Controls.Cast<Control>().ToList()) c.Dispose();
            bmBar.Controls.Clear();
            if (!B("show_bookmark_bar") || bookmarks.Count == 0)
            {
                bmBar.Visible = false;
                bmBar.ResumeLayout();
                return;
            }
            // 폴더는 그 안의 첫 북마크 자리에 단추 하나로
            var entries = bookmarks.GroupBy(b => FolderOf(b) != "" ? (object)FolderOf(b) : b).ToList();
            foreach (var entry in entries.Take(Core.BookmarkBarMax))
            {
                string folder = entry.Key as string;
                if (folder != null)
                {
                    var items = entry.ToList();
                    var fb = MakeBmButton("📁 " + Core.Shorten(folder, 18), folder + " (" + items.Count + "개)");
                    fb.Click += (s, e) => ShowFolderMenu(fb, items);
                    bmBar.Controls.Add(fb);
                    continue;
                }
                var b0 = entry.First();
                string title = (string)b0["title"];
                var btn = MakeBmButton(Core.Shorten(title, 18), title + "\n" + b0["url"]);
                btn.MouseUp += (s, e) =>
                {
                    if (e.Button == MouseButtons.Left) OpenBookmark(b0, false);
                    else if (e.Button == MouseButtons.Middle) OpenBookmark(b0, true);
                    else if (e.Button == MouseButtons.Right) BookmarkMenu(btn, b0, e.Location);
                };
                bmBar.Controls.Add(btn);
            }
            if (entries.Count > Core.BookmarkBarMax)
            {
                var more = MakeBmButton("»", "북마크 전체 보기");
                more.Click += (s, e) => ShowBookmarks();
                bmBar.Controls.Add(more);
            }
            bmBar.Visible = !fullscreen;
            bmBar.ResumeLayout();
        }

        IconButton MakeBmButton(string text, string tip)
        {
            var b = new IconButton(text, tip, 26, 9f) { Round = false, Fore = "#3c4043", Font = Ui.Font, Margin = new Padding(Ui.S(1)) };
            b.Width = TextRenderer.MeasureText(text, Ui.Font).Width + Ui.S(16);
            return b;
        }

        void OpenBookmark(Dictionary<string, object> bm, bool newTab)
        {
            if (newTab) NewTab((string)bm["url"], isPrivate: current != null && current.Private);
            else if (current != null) Navigate(current, (string)bm["url"]);
        }

        void ShowFolderMenu(Control btn, List<Dictionary<string, object>> items)
        {
            var m = new ProtectedMenu { Font = Ui.Font, ShowImageMargin = false };
            foreach (var bm in items.Take(Core.FolderMenuMax))
            {
                var b0 = bm;
                var item = new ToolStripMenuItem(Core.Shorten((string)bm["title"], 50).Replace("&", "&&"));
                item.MouseUp += (s, e) =>   // 가운데 버튼은 새 탭 (북마크바 단추와 같음)
                {
                    if (e.Button != MouseButtons.Middle) return;
                    m.Close();
                    OpenBookmark(b0, true);
                };
                item.Click += (s, e) => OpenBookmark(b0, false);
                m.Items.Add(item);
            }
            if (items.Count > Core.FolderMenuMax) m.Items.Add("전체 보기 (" + items.Count + "개)…", null, (s, e) => ShowListDialog("북마크 목록", false, FolderOf(items[0])));
            m.Show(btn, new Point(0, btn.Height));
        }

        void BookmarkMenu(Control btn, Dictionary<string, object> bm, Point pos)
        {
            var m = new ProtectedMenu { Font = Ui.Font };
            m.Items.Add("열기", null, (s, e) => OpenBookmark(bm, false));
            m.Items.Add("새 탭에서 열기", null, (s, e) => OpenBookmark(bm, true));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("이름·폴더 바꾸기…", null, (s, e) => EditBookmarks(this, new List<Dictionary<string, object>> { bm }));
            m.Items.Add("삭제", null, (s, e) => RemoveBookmarkUrl((string)bm["url"]));
            m.Show(btn, pos);
        }

        void ResetStatusColor()
        {
            status.BackColor = Ui.T("#f1f3f4");
            status.ForeColor = Ui.T("#3c4043");
        }

        // 크롬처럼 평소에는 숨기고, 알림이 있을 때만 잠깐 보인다
        void ShowMessage(string text, int ms)
        {
            ResetStatusColor();
            status.Text = text;
            status.Visible = true;
            statusTimer.Stop();
            statusTimer.Interval = ms;
            statusTimer.Start();
        }

        void FlashAlert(string text, int ms = 7000)
        {
            ShowMessage(text, ms);
            status.BackColor = Ui.Hex("#d93025");
            status.ForeColor = Color.White;
        }

        // ---------- 주소창 추천 ----------
        // 북마크(제목 - 주소) 먼저, 그다음 최근 방문 기록(중복 제외). 입력한 글자가 들어 있는 것만 최대 8개
        void RefreshSuggestions()
        {
            string q = omni.Box.Text.Trim();
            suggest.Items.Clear();
            suggestUrls.Clear();
            if (q != "")
            {
                var seen = new HashSet<string>();
                var entries = new List<string[]>();
                foreach (var b in Enumerable.Reverse(bookmarks))
                {
                    entries.Add(new[] { b["title"] + " - " + b["url"], (string)b["url"] });
                    seen.Add((string)b["url"]);
                }
                foreach (var h in Enumerable.Reverse(history.Skip(Math.Max(0, history.Count - Core.SuggestHistoryMax))))
                    if (seen.Add((string)h["url"])) entries.Add(new[] { (string)h["url"], (string)h["url"] });
                foreach (var e in entries.Where(e => e[0].IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).Take(8))
                {
                    suggest.Items.Add(e[0]);
                    suggestUrls.Add(e[1]);
                }
            }
            if (suggest.Items.Count == 0) { suggest.Visible = false; return; }
            var p = PointToClient(omni.PointToScreen(new Point(Ui.S(10), omni.Height)));
            suggest.SetBounds(p.X, p.Y, omni.Width - Ui.S(20), suggest.ItemHeight * suggest.Items.Count + 4);
            suggest.Visible = true;
            suggest.BringToFront();
        }

        void ChooseSuggestion()
        {
            int i = suggest.SelectedIndex;
            suggest.Visible = false;
            if (i < 0 || i >= suggestUrls.Count) return;
            omni.Box.Text = suggestUrls[i];
            NavigateToUrl();
        }

        void OnUrlKeyDown(object sender, KeyEventArgs e)
        {
            if (suggest.Visible && (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up))
            {
                int n = suggest.Items.Count, i = suggest.SelectedIndex + (e.KeyCode == Keys.Down ? 1 : -1);
                suggest.SelectedIndex = i < 0 ? -1 : Math.Min(i, n - 1);
                e.Handled = e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Enter)
            {
                e.Handled = e.SuppressKeyPress = true;
                if (suggest.Visible && suggest.SelectedIndex >= 0) ChooseSuggestion();
                else NavigateToUrl();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.Handled = e.SuppressKeyPress = true;
                suggest.Visible = false;
                if (current != null) ShowUrl(current.Url);
            }
        }

        // ---------- 웹 엔진 ----------
        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            AddLog("브라우저 시작 (v" + App.Version + ")");
            if (S("lock_pin") != "") Lock("시작");   // 껐다 켜서 잠금을 푸는 일이 없게
            if (startupNotice != null) AddLog("⚠️ " + startupNotice);
            Native.DarkTitle(Handle, Ui.Dark);
            string mode = Native.ProtectWindow(Handle);
            ShowProtection(mode != null);
            if (mode != null) AddLog("화면 캡처 방지 적용됨 (" + mode + ")");
            else
            {
                AddLog("⚠️ 화면 캡처 방지 적용 실패 - 보호되지 않은 상태입니다");
                MessageBox.Show(this, "화면 캡처 방지를 적용하지 못했습니다.\n이 상태에서는 화면이 캡처될 수 있습니다.", "보안 경고",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (startupNotice != null) MessageBox.Show(this, startupNotice, App.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Native.WatchKeys(() =>
            {
                if (Native.OurWindowInFront()) BeginInvoke((Action)OnCaptureKey);
            }, Handle, () => BeginInvoke((Action)(() => { if (!locked) ToggleFullscreen(); })));
            var timer = new System.Windows.Forms.Timer { Interval = Core.CaptureCheckMs };
            timer.Tick += (s, ev) => { CheckIdle(); CheckCaptureTools(); SaveTabs(); SleepTabs(); DailyUpdateCheck(); AskEngineRestart(); };
            timer.Start();
            CheckCaptureTools();
            lockTimer.Tick += (s, ev) => CloseEngineWindows();
            try
            {
                var options = new CoreWebView2EnvironmentOptions { Language = "ko" };
                env = CoreWebView2Environment.CreateAsync(null, Path.Combine(App.BaseDir, "WebView2Data"), options);
                (await env).NewBrowserVersionAvailable += (s, ev) => OnNewEngine();
            }
            catch (Exception ex)
            {
                Core.LogError(ex);
                MessageBox.Show(this, "웹 화면 엔진(Microsoft Edge WebView2 런타임)을 시작하지 못했습니다.\n\n" +
                    "Windows 10/11 에는 보통 들어 있습니다. 없으면 Microsoft 에서 'WebView2 런타임'을 설치하세요.\n\n" + ex.Message,
                    App.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }
            if (locked) startPending = true;
            else OpenStartTabs();
        }

        async Task InitTab(Tab t)
        {
            var e = await env;
            var options = e.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = t.Private;
            await t.View.EnsureCoreWebView2Async(e, options);
            var c = t.Core;
            var view = t.View;
            c.ProcessFailed += (s, a) => { if (t.View == view) OnProcessFailed(t, a.ProcessFailedKind); };
            // 웹 화면에서 누른 단축키는 창(ProcessCmdKey)이 아니라 여기로만 온다. 엔진이 답을 기다리는 중이라 실행은 뒤로 미룬다
            view.KeyDown += (s, a) =>
            {
                if (PageKeys.Contains(a.KeyData)) return;
                Action act = KeyAction(a.KeyData, t);
                if (act == null) return;
                a.Handled = true;
                BeginInvoke((Action)(() =>
                {
                    if (locked) return;
                    FollowFocus();
                    act();
                }));
            };
            view.ZoomFactorChanged += (s, a) =>   // Ctrl+휠. 프로그램이 바꾼 크기로는 오지 않는다
            {
                if (t.View == view && Math.Abs(view.ZoomFactor - ZoomOf(t)) > 0.001) SetZoom(t, view.ZoomFactor);
            };
            var st = c.Settings;
            st.AreDevToolsEnabled = false;                // 개발자 도구(F12) 막기
            st.AreBrowserAcceleratorKeysEnabled = false;  // 엔진 자체 단축키(저장·인쇄·소스 보기 등) 끄기 — 필요한 단축키는 이 창이 처리
            st.IsPasswordAutosaveEnabled = !t.Private;    // 저장할지는 로그인할 때마다 엔진이 묻는다
            st.IsGeneralAutofillEnabled = !t.Private;
            st.IsStatusBarEnabled = true;
            c.SourceChanged += (s, a) => OnUrlChanged(t);
            c.DocumentTitleChanged += (s, a) => OnTitleChanged(t);
            c.HistoryChanged += (s, a) => { if (t == current) UpdateNavButtons(); };
            c.IsMuted = t.Muted;
            c.IsDocumentPlayingAudioChanged += (s, a) => strip.Invalidate();
            t.AskFiles = false;   // 웹 엔진이 죽어 새로 만든 화면이면 다시 가로채게
            if (pipPid != c.BrowserProcessId) Native.WatchPip(pipPid = c.BrowserProcessId, BlockPip);   // 웹 엔진이 새로 시작되면 번호가 바뀐다
            c.NavigationStarting += (s, a) =>
            {
                t.Held.Clear();
                string host = B("http_warning") ? Core.PlainHttpHost(a.Uri) : "";
                if (host != "" && !httpAllowed.Contains(host))
                {
                    a.Cancel = true;
                    t.Held.Add(a.Uri.Split('#')[0]);
                    if (t.AskingHttp || (t.DeniedHttp && !a.IsUserInitiated))
                    {
                        ShowMessage("🚫 암호화되지 않은 사이트로 이동하는 것을 막았습니다: " + Core.ShortHost(host), 5000);
                        return;
                    }
                    t.AskingHttp = true;
                    bool posted = a.RequestHeaders.Contains("Content-Type");   // 적은 내용을 보내는 이동은 다시 열어도 내용이 빠진다
                    string url = a.Uri;
                    BeginInvoke((Action)(() => AskHttp(t, url, host, posted)));
                    return;
                }
                if (a.IsUserInitiated) t.DeniedHttp = false;
                OnLoadProgress(t, 15);
            };
            c.DOMContentLoaded += (s, a) => { if (B("file_warning") && IsAiSite(t)) c.ExecuteScriptAsync(DropScript); };
            c.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened").DevToolsProtocolEventReceived += (s, a) => BeginInvoke((Action)(() => AskFile(t, a.ParameterObjectAsJson)));
            BlockRequests(t, c, e);
            c.ContentLoading += (s, a) => OnLoadProgress(t, 60);
            c.NavigationCompleted += (s, a) => OnLoadProgress(t, 100);
            c.FaviconChanged += async (s, a) =>
            {
                string at = Core.SiteKey(c.Source);
                try
                {
                    using (var stream = await c.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png))
                    using (var ms = new MemoryStream())   // 엔진이 주는 흐름은 길이·되감기가 안 될 수 있어 먼저 복사
                    {
                        if (stream != null) stream.CopyTo(ms);
                        if (ms.Length == 0) t.Icon = null;
                        else { ms.Position = 0; using (var img = Image.FromStream(ms)) t.Icon = new Bitmap(img); }
                    }
                }
                catch (Exception) { t.Icon = null; }
                strip.Invalidate();
                if (tabs.Contains(t) && t.Core == c && at == Core.SiteKey(c.Source) && RememberIcon(t, null)) { SaveData(); RefreshStarts(); }   // 받는 사이에 다른 사이트로 갔으면 남기지 않는다
            };
            c.NewWindowRequested += (s, a) => OnNewWindow(t, a);
            // 페이지가 스스로 닫는 창 (로그인 창 등). 이벤트 안에서 바로 없애지 않고 뒤로 미룬다
            c.WindowCloseRequested += (s, a) => BeginInvoke((Action)(() => CloseToOpener(t)));
            c.DownloadStarting += OnDownloadStarting;
            c.SaveAsUIShowing += (s, a) =>   // 페이지 저장(Ctrl+S, 우클릭)은 다운로드 이벤트를 거치지 않는다
            {
                if (B("downloads")) return;
                a.Cancel = true;
                ShowMessage("🚫 설정에서 다운로드를 꺼 두어 저장할 수 없습니다.", 5000);
            };
            // v2.2 까지는 권한을 모두 거부했고 그 기록이 프로필에 남아 다시 묻지 않는다 → 한 번만 지운다
            if (!t.Private && !B("permissions_reset"))
            {
                await ResetPermissions(c.Profile, true);
                if (!B("permissions_reset")) { Settings["permissions_reset"] = true; SaveAppSettings(); }   // 탭 여러 개가 함께 열려도 한 번만 저장
            }
            ApplyProfile(c.Profile);
            // 원격 데스크톱의 클립보드는 묻지 않고 허용
            await c.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.ClipboardRead, Core.RemoteDesktopOrigin, CoreWebView2PermissionState.Allow);
            c.PermissionRequested += (s, a) =>
            {
                if (a.PermissionKind == CoreWebView2PermissionKind.ClipboardRead && Core.IsRemoteDesktop(a.Uri))
                {
                    a.State = CoreWebView2PermissionState.Allow;   // 원격 컴퓨터와 복사·붙여넣기
                    return;
                }
                // 카메라·마이크·위치 등은 엔진이 사이트마다 사용자에게 묻고, 고른 답을 기억한다
                string host;
                try { host = new Uri(a.Uri).Host; } catch (UriFormatException) { host = a.Uri; }
                AddLog("권한 요청: " + PermissionName(a.PermissionKind) + " (" + LogSite(t, host) + ")" + (locked ? " - 잠겨 있어 이번만 거부" : ""));
                if (!locked) return;
                a.State = CoreWebView2PermissionState.Deny;   // PIN 없이 '허용'을 누를 수 없게 묻지 않는다
                a.SavesInProfile = false;
            };
            // 잠긴 동안 알림 내용이 화면에 뜨지 않게. 서비스 워커가 보낸 알림은 이 이벤트가 오지 않아 lockTimer 가 닫는다 (0.5초쯤 보일 수 있음)
            c.NotificationReceived += (s, a) => { if (locked) a.Handled = true; };
            c.ScreenCaptureStarting += (s, a) =>
            {
                a.Cancel = true;   // 웹 페이지의 화면 공유·녹화
                AddLog("⚠️ 화면 공유 차단");
                ShowMessage("🚫 웹 페이지의 화면 공유를 차단했습니다.", 5000);
            };
            c.ContextMenuRequested += (s, a) =>
            {
                // 캡처와, 캡처 방지가 안 걸리는 별도 창으로 뜨는 개발자 도구는 뺀다
                var drop = new HashSet<string> { "inspectElement", "webCapture" };
                if (B("block_pip")) drop.UnionWith(new[] { "pictureInPciture", "pictureInPicture" });   // 앞의 것은 엔진의 오타
                for (int i = a.MenuItems.Count - 1; i >= 0; i--) if (drop.Contains(a.MenuItems[i].Name)) a.MenuItems.RemoveAt(i);   // Remove(item) 은 아무것도 빼지 않는다
                if ((B("paste_warning") || B("file_warning")) && IsAiSite(t)) GuardPasteMenu(t, e, a.MenuItems);
            };
            c.Find.MatchCountChanged += (s, a) => { if (t == current) UpdateFindCount(); };
            c.Find.ActiveMatchIndexChanged += (s, a) => { if (t == current) UpdateFindCount(); };
            c.ContainsFullScreenElementChanged += (s, a) =>   // 동영상 전체 화면
            {
                SetFullscreen(c.ContainsFullScreenElement);
                Arrange();
            };
            if (t.Pending != null) Go(t, t.Pending);
        }

        void Go(Tab t, string url)
        {
            try { t.Core.Navigate(url); }
            catch (ArgumentException) { ShowMessage("열 수 없는 주소입니다: " + url, 4000); }
        }

        void Navigate(Tab t, string url)
        {
            if (t.Core != null) Go(t, url);
            else t.Pending = url;
        }

        // ---------- 탭 ----------
        Tab NewTab(string url, bool switchTo = true, bool load = true, int index = -1, bool isPrivate = false)
        {
            if (tabs.Count >= Core.MaxTabs)
            {
                ShowMessage("탭은 최대 " + Core.MaxTabs + "개까지 열 수 있습니다.", 3000);
                return null;
            }
            var t = new Tab(isPrivate);
            if (load) t.Pending = url;
            if (load && url == null)
            {
                webHost.Controls.Add(t.Start = new StartPage { Visible = false });
                t.Start.MouseDown += (s, e) => ClickStart(t);
                FillStart(t);
            }
            tabs.Insert(index < 0 || index > tabs.Count ? tabs.Count : Math.Max(index, tabs.Count(x => x.Pinned)), t);
            StartView(t);
            if (switchTo || current == null) Select(t);
            else strip.Invalidate();
            return t;
        }

        void StartView(Tab t)
        {
            webHost.Controls.Add(t.View);
            t.View.Visible = false;
            t.LastUsed = clock.Elapsed.TotalSeconds;
            t.Ready = InitTab(t);
            t.Ready.ContinueWith(r => { if (r.Exception != null) Core.LogError(r.Exception); }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        // 1분 안에 네 번째로 멈췄는지 (다시 열기를 끝없이 되풀이하지 않게)
        public static bool TooManyCrashes(List<double> times, double now)
        {
            times.RemoveAll(x => now - x > 60);
            times.Add(now);
            return times.Count > 3;
        }

        void OnProcessFailed(Tab t, CoreWebView2ProcessFailedKind kind)
        {
            if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                if (restarting || IsDisposed) return;   // 탭마다 한 번씩 오므로 처음 것만
                restarting = true;
                BeginInvoke((Action)RestartViews);
            }
            else if (kind == CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                bool stop = TooManyCrashes(t.Crashes, clock.Elapsed.TotalSeconds);
                AddLog("⚠️ 페이지가 멈춤" + (stop ? " (반복되어 다시 열지 않음)" : " - 다시 불러옴"));
                if (stop) ShowMessage("페이지가 계속 멈춥니다. 새로고침(F5)을 누르면 다시 불러옵니다.", 7000);
                else BeginInvoke((Action)(() => { if (tabs.Contains(t) && !restarting) t.Core.Reload(); }));
            }
        }

        // 웹 엔진 전체가 꺼지면 웹 화면은 다시 쓸 수 없다 → 탭마다 새로 만들고 보던 주소를 다시 연다
        void RestartViews()
        {
            restarting = false;
            bool stop = TooManyCrashes(engineCrashes, clock.Elapsed.TotalSeconds);
            AddLog("⚠️ 웹 엔진이 꺼져 다시 시작함" + (stop ? " (반복되어 페이지는 열지 않음)" : ""));
            findActive = false;
            foreach (var t in tabs.ToList())
            {
                if (stop)
                {
                    RememberClosed(t);
                    t.Pending = null;
                }
                var old = t.View;
                t.View = Tab.NewView();
                t.Loading = false;
                webHost.Controls.Remove(old);
                old.Dispose();
                StartView(t);
            }
            Select(current);
            ShowMessage(stop ? "웹 엔진이 계속 꺼져 빈 화면으로 열었습니다. Ctrl+Shift+T로 보던 페이지를 다시 열 수 있습니다."
                : "웹 엔진이 꺼져 페이지를 다시 열었습니다.", 7000);
        }

        // 페이지가 새 창을 요구할 때 (target=_blank, window.open) 현재 탭 바로 오른쪽에 새 탭으로 연다
        async void OnNewWindow(Tab opener, CoreWebView2NewWindowRequestedEventArgs e)
        {
            if (!e.IsUserInitiated)   // 누르지 않았는데 저절로 뜨는 창
            {
                e.Handled = true;
                Uri u;
                string host = Uri.TryCreate(e.Uri, UriKind.Absolute, out u) ? u.Host : "";
                AddLog("⚠️ 팝업 차단: " + LogSite(opener, host));
                ShowMessage("🚫 저절로 열리는 팝업을 차단했습니다: " + host, 5000);
                return;
            }
            var deferral = e.GetDeferral();
            Tab t = null;
            try
            {
                t = NewTab(null, true, false, tabs.IndexOf(current) + 1, opener.Private);
                if (t == null) { e.Handled = true; return; }
                t.Opener = opener;
                await t.Ready;
                e.NewWindow = t.Core;
            }
            catch (Exception ex)
            {
                Core.LogError(ex);
                e.Handled = true;
                CloseTab(tabs.IndexOf(t));   // 빈 탭을 남기지 않는다
            }
            finally { deferral.Complete(); }
        }

        void Select(Tab t)
        {
            if (t == null) return;
            var old = current;
            if (old != null && old.Private && !t.Private) findInput.Text = "";   // 시크릿 탭에서 찾던 글자를 남기지 않는다
            if (findActive && old != null && old != t && old.Mate == t && old.Core != null) old.Core.Find.Stop();   // 옆에 계속 보이는 화면에 찾기 표시를 남기지 않는다
            current = t;
            Arrange();
            strip.Current = tabs.IndexOf(t);
            strip.Invalidate();
            ShowUrl(t.Url);
            OnTitleChanged(t);
            progress.Value = 0;
            UpdateReloadButton();
            UpdateNavButtons();
            if (findBar.Visible) FindText(findInput.Text, false, true);
            if (locked) return;
            if (t.Start != null)
            {
                if (!t.Start.ContainsFocus) FocusUrlBar();   // 새 탭은 바로 주소나 찾을 말을 칠 수 있게
            }
            else if ((!omni.Box.Focused || (old != null && old.Start != null)) && t.Url != "" && !t.View.ContainsFocus) t.View.Focus();
        }

        // ---------- 새 탭 화면 (내 바로가기) ----------
        void RefreshStarts() { foreach (var t in tabs.Where(t => t.Start != null)) FillStart(t); }

        void FillStart(Tab t)
        {
            var p = t.Start;
            bool focus = p.ContainsFocus;
            p.SuspendLayout();
            p.Tip.RemoveAll();
            foreach (Control c in p.Controls.Cast<Control>().ToList()) c.Dispose();
            p.BackColor = Ui.T("#ffffff");
            Ui.SetWindowTheme(p.Handle, Ui.Dark ? "DarkMode_Explorer" : null, null);   // 스크롤 막대
            Action<string, float, string> label = (text, size, color) =>
            {
                var l = new Label { Text = text, AutoSize = true, Font = new Font("Malgun Gothic", size), ForeColor = Ui.T(color), Margin = new Padding(Ui.S(8), Ui.S(4), Ui.S(8), Ui.S(4)) };
                l.MouseDown += (s, e) => ClickStart(t);
                p.Controls.Add(l);
            };
            Func<string, string, Tile> tile = (title, url) =>
            {
                var b = new Tile(title, url, SavedIcon(url));
                var m = new ProtectedMenu { Font = Ui.Font, ShowImageMargin = false };
                p.Tip.SetToolTip(b, title + "\n" + url);
                b.Click += (s, e) => { Navigate(t, url); t.View.Focus(); };
                b.MouseUp += (s, e) => { if (e.Button == MouseButtons.Middle) NewTab(url, isPrivate: t.Private); };
                m.Items.Add("새 탭에서 열기", null, (s, e) => NewTab(url, isPrivate: t.Private));
                b.ContextMenuStrip = m;
                p.Controls.Add(b);
                return b;
            };
            label("내 바로가기", 13f, "#202124");
            label("＋를 눌러 사이트를 더하고, 단추를 우클릭하면 바꾸거나 지울 수 있습니다.", 9f, "#5f6368");
            foreach (var x in shortcuts)
            {
                var item = x;
                var b = tile((string)x["title"], (string)x["url"]);
                var m = b.ContextMenuStrip;
                int at = shortcuts.IndexOf(item);
                DragTile(p, b, item);
                m.Items.Add("이름·주소 바꾸기…", null, (s, e) => EditShortcut(item, (string)item["title"], (string)item["url"]));
                m.Items.Add("바로가기 삭제", null, (s, e) =>
                {
                    shortcuts.Remove(item);
                    ShortcutsChanged("바로가기를 삭제했습니다.");
                });
                m.Items.Add("앞으로 옮기기", null, (s, e) => MoveShortcut(item, at - 1)).Enabled = at > 0;
                m.Items.Add("뒤로 옮기기", null, (s, e) => MoveShortcut(item, at + 1)).Enabled = at < shortcuts.Count - 1;
            }
            var add = new Tile("바로가기 더하기", "", null);
            add.Click += (s, e) => BeginInvoke((Action)(() => EditShortcut(null, "", "")));   // 단추를 새로 만들므로 누른 일이 끝난 뒤에
            p.Controls.Add(add);
            var often = t.Private ? new List<string>() : Core.OftenSites(history.Select(h => (string)h["url"]), shortcuts.Select(x => (string)x["url"]));
            if (often.Count > 0) label("자주 간 사이트", 11f, "#202124");
            foreach (string site in often)
            {
                string url = site, name = site.Substring(site.IndexOf("//") + 2);
                if (name.StartsWith("www.")) name = name.Substring(4);
                tile(name, url).ContextMenuStrip.Items.Add("내 바로가기에 더하기…", null, (s, e) => EditShortcut(null, name, url));
            }
            p.ResumeLayout();
            if (focus) add.Focus();
        }

        // 새 탭 화면의 빈 곳을 누름: 화면 분할의 옆 탭이면 고른다. 지금 탭이면 주소창에 쓰던 글을 지우지 않는다
        void ClickStart(Tab t)
        {
            if (t != current) Select(t);
            else suggest.Visible = false;
        }

        // 지금 탭에 글을 칠 수 있게 한다. 새 탭 화면이면 가려진 웹 화면 대신 주소창
        void FocusTab()
        {
            if (current.Start != null) FocusUrlBar();
            else current.View.Focus();
        }

        // 바로가기 단추를 끌어 다른 바로가기 위에 놓으면 그 자리로 간다
        void DragTile(StartPage p, Tile b, Dictionary<string, object> item)
        {
            Rectangle still = Rectangle.Empty;
            bool dragged = false;
            b.MouseDown += (s, e) =>
            {
                var d = SystemInformation.DragSize;
                still = e.Button == MouseButtons.Left ? new Rectangle(e.X - d.Width / 2, e.Y - d.Height / 2, d.Width, d.Height) : Rectangle.Empty;
                dragged = false;
            };
            b.MouseMove += (s, e) =>
            {
                if (dragged || still.IsEmpty || still.Contains(e.Location)) return;   // still 은 왼쪽 단추를 누른 동안만 있다
                dragged = true;
                b.Cursor = Cursors.SizeAll;
            };
            b.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                still = Rectangle.Empty;
                if (!dragged) return;
                dragged = false;
                b.Cursor = Cursors.Default;
                var to = p.GetChildAtPoint(p.PointToClient(b.PointToScreen(e.Location))) as Tile;
                if (to == null || to.Item == null) return;
                var target = to.Item;
                BeginInvoke((Action)(() => MoveShortcut(item, shortcuts.IndexOf(target))));   // 단추를 새로 만들므로 누른 일이 끝난 뒤에
            };
            b.Item = item;
        }

        void MoveShortcut(Dictionary<string, object> item, int to)
        {
            int from = shortcuts.IndexOf(item);
            if (from < 0 || to < 0 || to >= shortcuts.Count || to == from) return;
            shortcuts.RemoveAt(from);
            shortcuts.Insert(to, item);
            ShortcutsChanged("바로가기 순서를 바꿨습니다.");
        }

        // 새 탭 단추에 있는 사이트의 이름들
        HashSet<string> TileSites()
        {
            var mine = shortcuts.Select(x => (string)x["url"]).ToList();
            return new HashSet<string>(mine.Concat(Core.OftenSites(history.Select(h => (string)h["url"]), mine)).Select(Core.SiteKey));
        }

        // 열어 본 탭의 아이콘을 단추용으로 남긴다 (따로 받아 오지 않는다). 새로 남겼으면 true
        bool RememberIcon(Tab t, HashSet<string> sites)
        {
            if (t.Private || !B("save_history") || t.Icon == null) return false;
            string key = Core.SiteKey(t.Url);
            // 알림 숫자처럼 계속 바뀌는 아이콘은 실행마다 한 번만 새로 남긴다
            if (key == "" || (icons.ContainsKey(key) && iconSeen.Contains(key)) || !(sites ?? TileSites()).Contains(key)) return false;
            string png;
            using (var small = new Bitmap(t.Icon, 32, 32))
            using (var ms = new MemoryStream())
            {
                small.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                png = Convert.ToBase64String(ms.ToArray());
            }
            iconSeen.Add(key);
            object old;
            if (icons.TryGetValue(key, out old) && png.Equals(old)) return false;
            icons[key] = png;
            return true;
        }

        Bitmap SavedIcon(string url)
        {
            object png;
            if (!icons.TryGetValue(Core.SiteKey(url), out png)) return null;
            try
            {
                using (var ms = new MemoryStream(Convert.FromBase64String(png as string ?? "")))
                using (var img = Image.FromStream(ms)) return new Bitmap(img);
            }
            catch (Exception e)
            {
                if (!(e is FormatException || e is ArgumentException)) throw;
                return null;   // 깨진 값이면 첫 글자로
            }
        }

        void ShortcutsChanged(string done)
        {
            var keep = TileSites();
            foreach (var t in tabs) RememberIcon(t, keep);   // 지금 열어 둔 사이트를 더한 경우
            foreach (string key in icons.Keys.Where(k => !keep.Contains(k)).ToList()) icons.Remove(key);
            bool saved = SaveData();
            RefreshStarts();
            ShowMessage(done + (saved ? "" : NotSaved), 3000);
        }

        void AddPageShortcut()
        {
            if (current == null) return;
            bool blank = IsBlank(current);
            EditShortcut(null, blank ? "" : current.Title, blank ? "" : current.Url);
        }

        // 바로가기를 더하거나(old 가 null) 바꾼다
        void EditShortcut(Dictionary<string, object> old, string name, string url)
        {
            string title = old == null ? "바로가기 더하기" : "바로가기 바꾸기";
            using (var d = new Dialog(title) { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Ui.S(10)) })
            {
                var g = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill };
                Func<string, string, TextBox> row = (label, text) =>
                {
                    var box = new TextBox { Text = text, Width = Ui.S(320), AccessibleName = label };
                    g.Controls.Add(new Label { Text = label + ":", AutoSize = true, Anchor = AnchorStyles.Left });
                    g.Controls.Add(box);
                    return box;
                };
                var site = row("주소", url);
                var call = row("이름", name);
                var hint = new Label { Text = "주소는 naver.com처럼 적으면 됩니다. 이름을 비우면 사이트 이름을 씁니다.", AutoSize = true, ForeColor = Ui.Sub };
                g.Controls.Add(hint);
                g.SetColumnSpan(hint, 2);
                var ok = new Button { Text = "확인", AutoSize = true };
                var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true };
                ok.Click += (s, e) =>
                {
                    url = Core.AddressOf(site.Text);
                    string wrong = url == "" ? "사이트 주소를 적어 주세요. (예: naver.com)" : shortcuts.Any(x => x != old && (string)x["url"] == url) ? "이미 내 바로가기에 있는 주소입니다." : null;
                    if (wrong != null) MessageBox.Show(d, wrong, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    else d.DialogResult = DialogResult.OK;
                };
                var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
                buttons.Controls.Add(cancel);
                buttons.Controls.Add(ok);
                g.Controls.Add(buttons);
                g.SetColumnSpan(buttons, 2);
                d.Controls.Add(g);
                d.AcceptButton = ok;
                d.CancelButton = cancel;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                name = call.Text.Trim();
            }
            if (name == "") name = Core.SiteName(url) != "" ? Core.SiteName(url) : url;
            if (old == null) shortcuts.Add(new Dictionary<string, object> { { "title", name }, { "url", url } });
            else { old["title"] = name; old["url"] = url; }
            ShortcutsChanged(old == null ? "내 바로가기에 더했습니다. 새 탭을 열면 보입니다." : "바로가기를 바꿨습니다.");
        }

        // 사이트가 열리면 새 탭 화면을 걷는다
        void CloseStart(Tab t)
        {
            if (t == current && !locked && (t.Start.ContainsFocus || (omni.Box.Focused && omni.Box.Text.Trim() == ""))) t.View.Focus();   // 북마크를 눌러 연 때: 주소창에 주소가 보이고 페이지에 바로 칠 수 있게
            t.Start.Dispose();
            t.Start = null;
        }

        // 화면에 보이는 탭인지 (지금 탭과, 화면 분할이면 옆 탭)
        bool IsShown(Tab t) { return t == current || (t.Mate != null && t.Mate == current); }

        Tab FullPage() { return tabs.FirstOrDefault(t => IsShown(t) && t.FullScreen); }

        // 지금 탭(화면 분할이면 둘 다)을 보이고 나머지는 숨긴다. 왼쪽은 탭 줄에서 앞에 있는 탭
        void Arrange()
        {
            if (current == null) return;
            var full = FullPage();
            var panes = full != null ? new List<Tab> { full } : tabs.Where(IsShown).ToList();
            bool two = panes.Count == 2;
            divider.Visible = splitTimer.Enabled = two;
            if (two)
            {
                int w = webHost.Width, line = Ui.S(3), gap = Ui.S(6), x = (int)(w * splitAt), h = Math.Max(0, webHost.Height - line);
                foreach (var t in panes) t.View.Dock = DockStyle.None;
                panes[0].View.SetBounds(0, line, x, h);
                divider.SetBounds(x, 0, gap, webHost.Height);
                panes[1].View.SetBounds(x + gap, line, Math.Max(0, w - x - gap), h);
            }
            else panes[0].View.Dock = DockStyle.Fill;
            foreach (var t in panes)
            {
                t.View.Visible = true;
                t.View.BringToFront();
                if (t.Start == null) continue;
                t.Start.Dock = t.View.Dock;
                t.Start.Bounds = t.View.Bounds;
                t.Start.Visible = true;
                t.Start.BringToFront();
            }
            foreach (var t in tabs.Except(panes))
            {
                // 포커스가 있는 채로 숨기면 창이 다음 화면의 첫 입력칸으로 포커스를 넘겨, 보던 페이지가 맨 위로 올라간다
                if (!locked && HasFocus(t)) current.View.Focus();
                t.View.Visible = false;
                if (t.Start != null) t.Start.Visible = false;
            }
            webHost.Invalidate();
        }

        // 화면 분할에서 옆 화면을 눌렀으면 그 탭이 지금 탭이 된다 (눌러서 포커스가 옮겨 간 것은 웹 화면이 알려 주지 않아 직접 본다)
        void FollowFocus()
        {
            if (!locked && current != null && current.Mate != null && HasFocus(current.Mate)) Select(current.Mate);
        }

        static bool HasFocus(Tab t) { return t.View.ContainsFocus || (t.Start != null && t.Start.ContainsFocus); }

        // 화면 분할을 끝내거나, t 를 지금 탭과 나란히 놓는다 (t 가 지금 탭이면 새 탭과)
        void ToggleSplit(Tab t)
        {
            if (t == null) return;
            if (t.Mate != null)
            {
                EndSplit(t);
                Select(current);
                return;
            }
            var a = current;
            if (t == a) t = NewTab(null, false, true, tabs.IndexOf(a) + 1, a.Private);
            if (t == null) return;
            EndSplit(a);
            a.Mate = t;
            t.Mate = a;
            Select(t);
        }

        static void EndSplit(Tab t)
        {
            if (t.Mate != null) t.Mate.Mate = null;
            t.Mate = null;
        }

        void TogglePin(Tab t)
        {
            t.Pinned = !t.Pinned;
            tabs.Remove(t);
            tabs.Insert(tabs.Count(x => x.Pinned), t);   // 고정하면 고정 탭의 맨 뒤, 풀면 바로 그다음
            TabsMoved();
        }

        void TabsMoved()
        {
            strip.Current = tabs.IndexOf(current);
            strip.Invalidate();
            Arrange();
        }

        // 오래 보지 않은 탭을 재워 메모리와 CPU 를 아낀다. 쓰던 글과 스크롤은 그대로이고, 탭을 누르면 엔진이 깨운다
        async void SleepTabs()
        {
            double now = clock.Elapsed.TotalSeconds, limit = int.Parse(S("tab_sleep_minutes")) * 60;
            foreach (var t in tabs.ToList())
            {
                try
                {
                    if (!tabs.Contains(t) || t.Core == null) continue;
                    if (limit == 0 || IsShown(t) || t.Pinned || Core.IsRemoteDesktop(t.Url) || t.Core.IsDocumentPlayingAudio || downloads.Any(x => x.Key == t.Core && IsGoing(x.Value)))
                        t.LastUsed = now;
                    if (now - t.LastUsed < limit || t.Asleep || limit == 0) continue;
                    t.LastUsed = now;   // 엔진이 지금은 안 된다고 하면 같은 시간이 지난 뒤에 다시
                    await t.Core.TrySuspendAsync();
                    strip.Invalidate();
                }
                catch (Exception) { }   // 그새 탭이 닫혔거나 다시 보임
            }
        }

        void CloseTab(int index)
        {
            if (index < 0 || index >= tabs.Count) return;
            var t = tabs[index];
            if (tabs.Count == 1)
            {
                if (!t.Private && !t.Pinned) { Navigate(t, S("home_url")); return; }
                NewTab(S("home_url"));   // 시크릿 탭은 정말 닫아야 쿠키가 지워지고, 고정 탭은 시작 페이지로 바뀐 채 고정되지 않게
            }
            CloseView(t);
        }

        // 페이지가 연 탭을 닫고, 보고 있었으면 연 탭으로 돌아간다
        void CloseToOpener(Tab t)
        {
            if (t == current && tabs.Contains(t.Opener)) Select(t.Opener);
            CloseTab(tabs.IndexOf(t));
        }

        // 탭을 닫고, 나중에 다시 열 수 있게 주소를 기억한다
        void CloseView(Tab t)
        {
            int i = tabs.IndexOf(t);
            if (i < 0) return;
            RememberClosed(t);
            tabs.RemoveAt(i);
            if (!tabs.Any(x => x.Private)) zoomPrivate.Clear();
            var mate = t.Mate;
            EndSplit(t);
            if (t == current) Select(mate ?? tabs[Math.Min(i, tabs.Count - 1)]);
            else Arrange();
            webHost.Controls.Remove(t.View);
            t.View.Dispose();
            if (t.Start != null) t.Start.Dispose();
            strip.Current = tabs.IndexOf(current);
            strip.Invalidate();
        }

        void RememberClosed(Tab t) { RememberClosed(t, Address(t)); }

        void RememberClosed(Tab t, string url)
        {
            if (t.Private || url == "" || url == "about:blank") return;
            closedTabs.Add(url);
            if (closedTabs.Count > Core.ClosedTabsMax) closedTabs.RemoveAt(0);
        }

        void ReopenClosedTab()
        {
            if (closedTabs.Count == 0) { ShowMessage("다시 열 수 있는 탭이 없습니다.", 2500); return; }
            string url = closedTabs[closedTabs.Count - 1];
            closedTabs.RemoveAt(closedTabs.Count - 1);
            NewTab(url);
        }

        // 탭 우클릭 메뉴 (구성과 순서는 Chromium 의 탭 메뉴를 따름)
        void ShowTabMenu(int index, Point screen)
        {
            var t = tabs[index];
            var m = new ProtectedMenu { Font = Ui.Font };
            m.Items.Add("오른쪽에 새 탭", null, (s, e) => NewTab(null, true, true, index + 1));
            m.Items.Add("URL 복사", null, (s, e) => { if (t.Url != "") Clipboard.SetText(t.Url); });
            m.Items.Add("새로고침", null, (s, e) => Reload(t));
            m.Items.Add(t.Pinned ? "탭 고정 해제" : "탭 고정", null, (s, e) => TogglePin(t)).Enabled = !t.Private;   // 시크릿 탭은 저장하지 않으므로 고정도 없다
            m.Items.Add(t.Mate != null ? "화면 분할 끝내기" : t == current ? "화면 분할 (새 탭과 나란히)" : "지금 탭과 나란히 보기", null, (s, e) => ToggleSplit(t));
            m.Items.Add("탭 복제", null, (s, e) => NewTab(t.Url, true, true, tabs.IndexOf(t) + 1, t.Private)).Enabled = t.Url != "" && t.Url != "about:blank";
            m.Items.Add(t.Muted ? "음소거 해제" : "탭 음소거", null, (s, e) => ToggleMute(t));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("탭 닫기", null, (s, e) => CloseTab(tabs.IndexOf(t)));
            m.Items.Add("다른 탭 닫기", null, (s, e) => { foreach (var x in tabs.Where(x => x != t && !x.Pinned).ToList()) CloseView(x); }).Enabled = tabs.Any(x => x != t && !x.Pinned);
            m.Items.Add("오른쪽 탭 닫기", null, (s, e) => { foreach (var x in tabs.Skip(tabs.IndexOf(t) + 1).Where(x => !x.Pinned).ToList()) CloseView(x); }).Enabled = tabs.Skip(index + 1).Any(x => !x.Pinned);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("닫은 탭 다시 열기", null, (s, e) => ReopenClosedTab()).Enabled = closedTabs.Count > 0;
            m.Show(screen);
        }

        void ToggleMute(Tab t)
        {
            t.Muted = !t.Muted;
            if (t.Core != null) t.Core.IsMuted = t.Muted;
            strip.Invalidate();
        }

        void SwitchTab(int step)
        {
            if (tabs.Count > 0) Select(tabs[((tabs.IndexOf(current) + step) % tabs.Count + tabs.Count) % tabs.Count]);
        }

        // Ctrl+1~8: 그 번호의 탭, Ctrl+9: 마지막 탭 (크롬과 같음)
        void SelectTabNumber(int n)
        {
            if (tabs.Count > 0) Select(tabs[n == 9 ? tabs.Count - 1 : Math.Min(n - 1, tabs.Count - 1)]);
        }

        void MoveCurrent(int step)
        {
            int i = tabs.IndexOf(current), j = i + step;
            if (i < 0 || j < 0 || j >= tabs.Count || tabs[j].Pinned != current.Pinned) return;
            tabs.RemoveAt(i);
            tabs.Insert(j, current);
            TabsMoved();
        }

        bool fullscreen;
        FormWindowState beforeFull;

        void ToggleFullscreen()
        {
            // 웹 페이지가 켠 전체 화면이면 페이지 쪽도 같이 끝낸다 (안 그러면 페이지는 전체 화면인 줄 안다)
            var full = fullscreen ? FullPage() : null;
            if (full != null) full.Core.ExecuteScriptAsync("document.exitFullscreen()");
            SetFullscreen(!fullscreen);
        }

        // 전체 화면 끝내기 버튼: 시작하고 3초 동안, 그 뒤에는 마우스를 화면 맨 위로 올렸을 때 보인다
        // 웹 화면 위의 마우스 움직임은 이 창에 오지 않아서 위치를 주기적으로 본다
        void ShowExitFull()
        {
            var p = PointToClient(Cursor.Position);
            bool near = ClientRectangle.Contains(p) && p.Y < (exitFull.Visible ? exitFull.Bottom + Ui.S(10) : Ui.S(4));
            bool show = fullscreen && (near || clock.Elapsed.TotalSeconds - fullSince < 3);
            if (show == exitFull.Visible) return;
            exitFull.Location = new Point((ClientSize.Width - exitFull.Width) / 2, protectBand.Visible ? protectBand.Height : 0);
            exitFull.Visible = show;
            if (show) exitFull.BringToFront();
        }

        void SetFullscreen(bool on)
        {
            if (on == fullscreen) return;
            fullscreen = on;
            strip.Visible = toolbar.Visible = !on;
            bmBar.Visible = !on && B("show_bookmark_bar") && bookmarks.Count > 0;
            if (on)
            {
                beforeFull = WindowState;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Normal;   // 최대화 상태에서 바로 바꾸면 작업 표시줄이 남는다
                WindowState = FormWindowState.Maximized;
            }
            else
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                WindowState = beforeFull;
            }
            fullSince = clock.Elapsed.TotalSeconds;
            fullTimer.Enabled = on;
            ShowExitFull();
        }

        void GoHome() { if (current != null) Navigate(current, S("home_url")); }

        // Ctrl+Shift+R, Ctrl+F5: 캐시를 무시하고 새로고침
        async void HardReload()
        {
            if (current == null || current.Core == null) return;
            try { await current.Core.CallDevToolsProtocolMethodAsync("Page.reload", "{\"ignoreCache\":true}"); }
            catch (Exception) { current.Core.Reload(); }
        }

        // 일반 탭의 프로필(쿠키·권한 등)에 일을 시킨다. 시크릿 탭만 열려 있으면 보이지 않는 화면을 잠깐 만든다
        async Task UseProfile(Func<CoreWebView2Profile, Task> work)
        {
            var t = tabs.FirstOrDefault(x => !x.Private && x.Core != null);
            if (t != null) { await work(t.Core.Profile); return; }
            using (var v = new WebView2 { Visible = false })
            {
                webHost.Controls.Add(v);
                await v.EnsureCoreWebView2Async(await env);
                await work(v.CoreWebView2.Profile);
            }
        }

        void ApplyProfile(CoreWebView2Profile p)
        {
            p.PreferredColorScheme = (CoreWebView2PreferredColorScheme)Enum.Parse(typeof(CoreWebView2PreferredColorScheme), S("theme"), true);
            p.PreferredTrackingPreventionLevel = (CoreWebView2TrackingPreventionLevel)Enum.Parse(typeof(CoreWebView2TrackingPreventionLevel), S("tracking_prevention"), true);
        }

        // 프로필에 기억된 사이트 권한을 지워 다시 묻게 한다
        static async Task ResetPermissions(CoreWebView2Profile p, bool deniedOnly)
        {
            foreach (var x in await p.GetNonDefaultPermissionSettingsAsync())
                if (!deniedOnly || x.PermissionState == CoreWebView2PermissionState.Deny)
                    await p.SetPermissionStateAsync(x.PermissionKind, x.PermissionOrigin, CoreWebView2PermissionState.Default);
        }

        // Ctrl+Shift+Delete: 방문 기록, 캐시, 쿠키를 삭제. 저장한 비밀번호 등은 따로 물어본다
        async void ClearBrowsingData()
        {
            bool all, logs;
            using (var d = new Dialog("인터넷 사용 기록 삭제") { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Ui.S(10)) })
            {
                var g = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
                var secrets = new CheckBox { Text = "저장한 비밀번호, 자동 완성, 사이트 권한(카메라·마이크 등)도 삭제", AutoSize = true };
                var log = new CheckBox { Text = "보안 로그도 삭제 (사이트 이름과 내려받은 파일 이름이 적혀 있습니다)", AutoSize = true };
                var ok = new Button { Text = "삭제", DialogResult = DialogResult.OK, AutoSize = true };
                var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true };
                var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right };
                buttons.Controls.AddRange(new Control[] { cancel, ok });
                g.Controls.AddRange(new Control[] { new Label { Text = "방문 기록, 캐시, 쿠키(로그인 정보), 사이트별 화면 크기를 모두 삭제합니다.\n북마크, 내 바로가기, 설정은 유지됩니다.", AutoSize = true, Margin = new Padding(Ui.S(3), Ui.S(3), Ui.S(3), Ui.S(10)) }, secrets, log, buttons });
                d.Controls.Add(g);
                d.AcceptButton = ok;
                d.CancelButton = cancel;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                all = secrets.Checked;
                logs = log.Checked;
            }
            clearing = true;
            try { await ClearData(all, logs); }
            finally { clearing = false; }
        }

        async Task ClearData(bool all, bool logs)
        {
            history.Clear();
            icons.Clear();   // 사이트 이름이 남는다
            RefreshStarts();   // '자주 간 사이트'
            closedTabs.Clear();
            zooms.Clear();   // 사이트 이름이 남는다
            zoomPrivate.Clear();
            foreach (var t in tabs) ApplyZoom(t);
            var failed = new List<string>();
            if (logs)
            {
                logView.Clear();
                if (!Core.DeleteLogs(logFile)) failed.Add("보안 로그");
            }
            if (!SaveData()) failed.Add("방문 기록");
            try
            {
                Func<CoreWebView2Profile, Task> work = async p =>
                {
                    if (all)
                    {
                        await p.ClearBrowsingDataAsync();
                        await ResetPermissions(p, false);
                    }
                    else await p.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllSite | CoreWebView2BrowsingDataKinds.DiskCache
                        | CoreWebView2BrowsingDataKinds.BrowsingHistory | CoreWebView2BrowsingDataKinds.DownloadHistory);
                };
                await UseProfile(work);
                var hidden = tabs.FirstOrDefault(x => x.Private && x.Core != null);   // 시크릿 탭들은 프로필 하나를 같이 쓴다
                if (hidden != null) await work(hidden.Core.Profile);
            }
            catch (Exception ex)
            {
                failed.Add(all ? "캐시·쿠키·비밀번호·권한" : "캐시·쿠키");
                AddLog("⚠️ 캐시·쿠키 삭제 실패: " + ex.Message);
            }
            if (failed.Count > 0)
            {
                AddLog("⚠️ 인터넷 사용 기록을 다 지우지 못함: " + string.Join(", ", failed));
                FlashAlert("지우지 못한 것이 있습니다: " + string.Join(", ", failed) + ". 프로그램을 다시 시작한 뒤 한 번 더 삭제하세요.", 10000);
                return;
            }
            AddLog("인터넷 사용 기록 삭제 (방문 기록, 캐시, 쿠키, 사이트별 화면 크기" + (all ? ", 비밀번호, 자동 완성, 권한" : "") + (logs ? ", 지난 보안 로그" : "") + ")");
            ShowMessage("인터넷 사용 기록을 삭제했습니다.", 3000);
        }

        void OpenStartTabs()
        {
            var urls = new List<string>();
            object o;
            int pinned = 0;
            bool last = ReopenTabs || S("start_mode") == "last";
            if (session.TryGetValue("tabs", out o) && o is object[])
            {
                urls = ((object[])o).OfType<string>().Where(u => u != "").Take(Core.MaxTabs).ToList();
                if (session.TryGetValue("pinned", out o) && o is int) pinned = Math.Min((int)o, urls.Count);
                if (!last) urls = urls.Take(Math.Min(pinned, Core.MaxTabs - 1)).ToList();   // 고정 탭은 '시작 페이지'로 시작해도 연다
            }
            if (!last || urls.Count == 0) urls.Add(S("home_url"));
            for (int i = 0; i < urls.Count; i++) NewTab(urls[i], false).Pinned = i < pinned;
            Select(tabs[last ? 0 : tabs.Count - 1]);
        }

        // ---------- 페이지 이벤트 ----------
        void OnUrlChanged(Tab t)
        {
            string url = t.Url;
            if (url != "" && url != "about:blank")
            {
                t.Pending = url;
                if (t.Start != null) CloseStart(t);
            }
            GuardFiles(t);
            ApplyZoom(t);
            if (t == current)
            {
                if (!omni.Box.Focused) ShowUrl(url);
                else UpdateStar(url);
                UpdateNavButtons();
            }
            if (t.Private || url == "" || url == "about:blank" || !B("save_history")) return;
            if (history.Count == 0 || (string)history[history.Count - 1]["url"] != url)
            {
                history.Add(new Dictionary<string, object> { { "url", url }, { "time", Core.Now() } });
                SaveData();
            }
        }

        void ShowUrl(string url)
        {
            omni.Box.Text = url == "about:blank" ? "" : url;
            var icon = Core.SecurityIcon(url);
            omni.SetSecurity(icon[0], icon[1]);
            UpdateStar(url);
        }

        bool IsBookmarked(string url) { return bookmarks.Any(b => (string)b["url"] == url); }

        void UpdateStar(string url)
        {
            bool marked = IsBookmarked(url);
            omni.Star.Text = marked ? "★" : "☆";
            omni.Star.Fore = marked ? "#1a73e8" : "#5f6368";
            omni.Star.Tip = marked ? "북마크 삭제 (Ctrl+D)" : "이 페이지를 북마크 (Ctrl+D)";
            omni.Star.Invalidate();
        }

        void UpdateNavButtons()
        {
            var c = current != null ? current.Core : null;
            backBtn.Enabled = c != null && c.CanGoBack;
            fwdBtn.Enabled = c != null && c.CanGoForward;
        }

        void UpdateReloadButton()
        {
            bool loading = current != null && current.Loading;
            reloadBtn.Text = loading ? "✕" : "⟳";
            reloadBtn.Tip = loading ? "로드 중지" : "새로고침 (F5)";
        }

        void OnTitleChanged(Tab t)
        {
            string title = "";
            try { if (t.Core != null && t.Start == null) title = t.Core.DocumentTitle; } catch (Exception) { }
            t.Title = title != "" ? title : t.Private ? "새 시크릿 탭" : "새 탭";   // 길면 탭 줄이 알아서 줄여서 보여준다
            if (title != "" && !t.Private && B("save_history"))   // 제목으로 찾을 수 있게 방문 기록에도 적는다 (파일에는 다음 저장 때)
            {
                string url = t.Url;
                var visit = history.FindLast(h => (string)h["url"] == url);
                if (visit != null) visit["title"] = Core.Shorten(title, 200);
            }
            strip.Invalidate();
            if (t == current && !locked) Text = (title != "" ? title + " - " : "") + App.Name + (t.Private ? " (시크릿)" : title != "" ? "" : " - 보안 모드");
        }

        void OnLoadProgress(Tab t, int percent)
        {
            t.Loading = percent < 100;
            if (t != current) return;
            progress.Value = percent < 100 ? percent : 0;
            UpdateReloadButton();
            if (percent >= 100) UpdateNavButtons();
        }

        void OnDownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            string name = Path.GetFileName(e.ResultFilePath);
            // 다운로드 주소로 연 빈 탭: 주소를 남겨 두면 탭을 복원할 때마다 다시 내려받는다
            var from = tabs.FirstOrDefault(t => t.Core == sender);
            if (from != null && from.Url == "about:blank") from.Pending = null;
            string logName = from != null ? LogSite(from, name) : name;
            if (B("downloads"))
            {
                AddLog("다운로드: " + logName);
                downloads.Add(new KeyValuePair<object, CoreWebView2DownloadOperation>(sender, e.DownloadOperation));
                return;
            }
            e.Cancel = true;
            AddLog("⚠️ 다운로드 차단: " + logName);
            ShowMessage("🚫 다운로드가 차단되었습니다: " + name, 5000);
        }

        // 아직 끝나지 않은 다운로드 수 (사용자가 일시 중지한 것 포함)
        int ActiveDownloads()
        {
            return downloads.Count(x =>
            {
                var d = x.Value;
                try
                {
                    bool going = IsGoing(d);
                    if (!going || tabs.Any(t => t.Core == x.Key)) return going;
                    // 시작한 탭을 닫아도 다운로드는 계속되지만 상태가 더는 바뀌지 않는다 → 엔진이 아직 파일을 쓰고 있는지로 본다
                    // 크기가 다 찼으면 끝난 파일을 다른 프로그램이 연 것 (전체 크기를 모르면 0 이라 진행 중으로 본다)
                    return InUse(d.ResultFilePath) && (ulong)new FileInfo(d.ResultFilePath).Length != (d.TotalBytesToReceive ?? 0);
                }
                catch (Exception) { return false; }   // 웹 엔진이 꺼져 사라진 다운로드
            });
        }

        static bool IsGoing(CoreWebView2DownloadOperation d)
        {
            return d.State == CoreWebView2DownloadState.InProgress
                || (d.State == CoreWebView2DownloadState.Interrupted && d.InterruptReason == CoreWebView2DownloadInterruptReason.UserPaused);
        }

        static bool InUse(string path)
        {
            try { using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) return false; }
            catch (Exception e) { return Core.IsLocked(e); }
        }

        void ShowDownloads()
        {
            if (current == null || current.Core == null) return;
            if (current.Core.IsDefaultDownloadDialogOpen) current.Core.CloseDefaultDownloadDialog();
            else current.Core.OpenDefaultDownloadDialog();
        }

        // ---------- 이동 ----------
        void GoBack() { if (current != null && current.Core != null && current.Core.CanGoBack) current.Core.GoBack(); }
        void GoForward() { if (current != null && current.Core != null && current.Core.CanGoForward) current.Core.GoForward(); }
        void ReloadPage() { if (current != null) Reload(current); }

        void Reload(Tab t)
        {
            if (t.Core == null) return;
            if (t.Url == "about:blank" && t.Pending != null) Go(t, t.Pending);   // http 를 열지 않기로 한 고정 탭
            else t.Core.Reload();
        }

        // 불러오는 중이면 중지, 아니면 새로고침 (크롬의 ⟳ / ✕ 버튼)
        void ReloadOrStop()
        {
            if (current == null || current.Core == null) return;
            if (current.Loading) current.Core.Stop();
            else Reload(current);
        }

        void PrintPage() { if (current != null && current.Core != null) current.Core.ShowPrintUI(CoreWebView2PrintDialogKind.Browser); }

        async void SavePage()
        {
            if (current == null || current.Core == null) return;
            await current.Core.ShowSaveAsUIAsync();
        }

        void ViewSource()
        {
            if (current != null && (current.Url.StartsWith("http://") || current.Url.StartsWith("https://")))
                NewTab("view-source:" + current.Url, true, true, tabs.IndexOf(current) + 1, current.Private);
        }

        void FocusUrlBar()
        {
            omni.Box.Focus();
            omni.Box.SelectAll();
        }

        // 핵심: 주소면 이동, 아니면 검색
        void NavigateToUrl()
        {
            string text = omni.Box.Text.Trim();
            suggest.Visible = false;
            if (text == "" || current == null) return;
            Navigate(current, Core.ResolveInput(text, S("search_engine")));
            current.View.Focus();
        }

        // ---------- 찾기 / 확대·축소 ----------
        void ShowFindBar()
        {
            findBar.Visible = true;
            findInput.Focus();
            findInput.SelectAll();
            if (findInput.Text != "") FindText(findInput.Text, false, true);
        }

        void HideFindBar()
        {
            findBar.Visible = false;
            findCount.Text = "";
            if (current != null && current.Core != null && findActive) current.Core.Find.Stop();   // 강조 표시 지우기
            findActive = false;
            if (current != null) FocusTab();
        }

        async void FindText(string text, bool backward, bool restart)
        {
            if (current == null || current.Core == null) return;
            var c = current.Core;
            try
            {
                if (text == "")
                {
                    if (findActive) c.Find.Stop();
                    findActive = false;
                    findCount.Text = "";
                    return;
                }
                if (restart || !findActive)
                {
                    var o = (await env).CreateFindOptions();
                    o.FindTerm = text;
                    o.SuppressDefaultFindDialog = true;
                    o.ShouldHighlightAllMatches = true;
                    findActive = true;
                    await c.Find.StartAsync(o);
                    if (backward) c.Find.FindPrevious();
                }
                else if (backward) c.Find.FindPrevious();
                else c.Find.FindNext();
                UpdateFindCount();
            }
            catch (Exception ex) { Core.LogError(ex); }
        }

        void UpdateFindCount()
        {
            if (!findActive || current == null || current.Core == null) return;
            int n = current.Core.Find.MatchCount, i = current.Core.Find.ActiveMatchIndex;   // 1부터 센다
            findCount.Text = n > 0 ? i + "/" + n : "없음";
            findBar.PerformLayout();
        }

        // F3, Ctrl+G: 다음 찾기 / Shift+F3, Ctrl+Shift+G: 이전 찾기
        void FindAgain(bool backward)
        {
            if (!findBar.Visible) ShowFindBar();
            else if (findInput.Text != "") FindText(findInput.Text, backward, false);
        }

        void Zoom(double delta)
        {
            if (current == null || current.Core == null) return;
            SetZoom(current, delta == 0 ? 1.0 : Math.Min(Core.ZoomMax, Math.Max(Core.ZoomMin, current.View.ZoomFactor + delta)));
        }

        // 이 탭의 사이트를 볼 크기. 웹 주소가 아니면 지금 크기 그대로
        double ZoomOf(Tab t)
        {
            string host = Core.HostOf(t.Url);
            double z;
            if (host == "") return t.View.ZoomFactor;
            return (t.Private && zoomPrivate.TryGetValue(host, out z)) || zooms.TryGetValue(host, out z) ? z : 1.0;
        }

        // 크기를 바꾸고 사이트별로 기억한다. 같은 사이트의 다른 탭도 함께 바뀐다
        void SetZoom(Tab t, double f)
        {
            f = Math.Round(f, 2);
            string host = Core.HostOf(t.Url);
            t.View.ZoomFactor = f;   // 휠로 바꾼 크기도 다시 정해야 한다. 안 그러면 페이지를 옮길 때 엔진이 되돌린다
            if (host != "" && t.Private) zoomPrivate[host] = f;
            else if (host != "")
            {
                if (B("save_history")) zoomUnsaved.Remove(host);
                else if (!zooms.ContainsKey(host)) zoomUnsaved.Add(host);
                if (f == 1.0) zooms.Remove(host);
                else zooms[host] = f;
                SaveData();
            }
            foreach (var x in tabs) ApplyZoom(x);
            ShowMessage("화면 크기 " + (int)Math.Round(f * 100) + "%", 2000);
        }

        void ApplyZoom(Tab t)
        {
            if (t.Core == null) return;
            double z = ZoomOf(t);
            if (t.View.ZoomFactor != z) t.View.ZoomFactor = z;
        }

        // ---------- 북마크 / 기록 ----------
        const string NotSaved = " (파일에 저장하지 못해 다시 시작하면 되돌아갑니다)";

        void AddBookmark()
        {
            if (current == null) return;
            string url = current.Url;
            if (url == "" || url == "about:blank") return;
            if (IsBookmarked(url)) { ShowMessage("이미 북마크에 있는 주소입니다.", 3000); return; }
            string folder = "", title = AskBookmark(this, "북마크 추가", current.Title == "새 탭" || current.Title == "새 시크릿 탭" ? url : current.Title, ref folder);
            if (string.IsNullOrEmpty(title)) return;
            bookmarks.Add(Core.Bookmark(title, url, folder));
            bool saved = SaveData();
            BookmarksChanged();
            ShowMessage("북마크에 추가했습니다." + (saved ? "" : NotSaved), 3000);
        }

        // 주소창의 별(☆/★), Ctrl+D: 없으면 추가, 이미 있으면 삭제
        void ToggleBookmark()
        {
            if (current == null) return;
            if (IsBookmarked(current.Url)) RemoveBookmarkUrl(current.Url);
            else AddBookmark();
        }

        void RemoveBookmarkUrl(string url)
        {
            bookmarks = bookmarks.Where(b => (string)b["url"] != url).ToList();
            bool saved = SaveData();
            BookmarksChanged();
            ShowMessage("북마크를 삭제했습니다." + (saved ? "" : NotSaved), 3000);
        }

        static string FolderOf(Dictionary<string, object> b)
        {
            object v;
            return b.TryGetValue("folder", out v) ? v as string ?? "" : "";
        }

        // 하나면 이름과 폴더를, 여러 개면 폴더만 바꾼다
        void EditBookmarks(IWin32Window owner, List<Dictionary<string, object>> items)
        {
            if (items.Count == 0) return;
            string folder = FolderOf(items[0]), title = AskBookmark(owner, items.Count == 1 ? "북마크 바꾸기" : "북마크 " + items.Count + "개 폴더 옮기기", items.Count == 1 ? (string)items[0]["title"] : null, ref folder);
            if (title == null || (title == "" && items.Count == 1)) return;
            foreach (var b in items)
            {
                if (items.Count == 1) b["title"] = title;
                b["folder"] = folder;
            }
            bool saved = SaveData();
            BookmarksChanged();
            ShowMessage("북마크를 바꿨습니다." + (saved ? "" : NotSaved), 3000);
        }

        // 다른 브라우저에서 '북마크 내보내기'로 만든 HTML 파일을 읽는다
        void ImportBookmarks()
        {
            string html;
            using (var d = new OpenFileDialog { Title = "크롬·엣지 등에서 내보낸 북마크 HTML 파일 고르기", Filter = "북마크 HTML 파일|*.html;*.htm" })
            {
                if (d.ShowDialog(this) != DialogResult.OK || locked) return;   // 이 창은 잠글 때 닫지 못한다
                try { html = File.ReadAllText(d.FileName); }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    MessageBox.Show(this, "파일을 읽지 못했습니다.\n\n" + ex.Message, "북마크 가져오기", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            AddImported(Core.ParseBookmarks(html));
        }

        void AddImported(List<Dictionary<string, object>> found)
        {
            MessageBox.Show(this, found.Count == 0 ? "이 파일에서 북마크를 찾지 못했습니다.\n다른 브라우저의 북마크 관리자에서 '북마크 내보내기'로 만든 HTML 파일을 골라 주세요." : MergeBookmarks(found), "북마크 가져오기");
        }

        // 없는 주소만 더하고, 사용자에게 보여 줄 결과를 돌려준다
        string MergeBookmarks(List<Dictionary<string, object>> found)
        {
            var have = new HashSet<string>(bookmarks.Select(b => (string)b["url"]));
            var fresh = found.Where(b => have.Add((string)b["url"])).ToList();
            bookmarks.AddRange(fresh);
            bool saved = fresh.Count == 0 || SaveData();
            BookmarksChanged();
            return "북마크 " + fresh.Count + "개를 가져왔습니다." + (found.Count > fresh.Count ? "\n이미 있는 주소 " + (found.Count - fresh.Count) + "개는 건너뛰었습니다." : "") + (saved ? "" : "\n" + NotSaved.Trim());
        }

        // ---------- 백업 ----------
        // 저장 파일은 이 Windows 계정에서만 열리므로(DPAPI), PC 를 바꿀 때는 비밀번호로 잠근 파일로 옮긴다
        const string BackupFilter = "안길 백업|*.ydbackup";

        void MakeBackup()
        {
            if (dataLocked || settingsLocked)
            {
                MessageBox.Show(this, "이번에는 저장 파일을 읽지 못한 채 시작해서 북마크나 설정이 빠진 백업이 됩니다.\n프로그램을 다시 시작한 뒤 백업하세요.", "백업 만들기", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string password = AskPassword("백업 만들기", true);
            if (password == null) return;
            string path;
            using (var d = new SaveFileDialog { Title = "백업 파일을 저장할 곳", Filter = BackupFilter, FileName = "안길_백업_" + DateTime.Now.ToString("yyyy-MM-dd") + ".ydbackup" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (locked)   // 이 창은 잠글 때 닫지 못한다
                {
                    WhenUnlocked(() => MessageBox.Show(this, "화면이 잠겨서 백업을 만들지 않았습니다. 다시 해 주세요.", "백업 만들기", MessageBoxButtons.OK, MessageBoxIcon.Warning));
                    return;
                }
                path = d.FileName;
            }
            string error = SaveBackup(path, password);
            if (error == null) AddLog("백업 파일 만듦");
            MessageBox.Show(this, error != null ? "백업 파일을 저장하지 못했습니다.\n\n" + error
                : "백업했습니다. (북마크 " + bookmarks.Count + "개, 내 바로가기 " + shortcuts.Count + "개, 설정)\n\n" + path + "\n\n새 PC의 안길에서 ⋮ 메뉴 → '백업 불러오기…'로 여세요. 비밀번호를 잊으면 열 수 없습니다.",
                "백업 만들기", MessageBoxButtons.OK, error != null ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }

        // 성공하면 null, 아니면 이유
        string SaveBackup(string path, string password)
        {
            Cursor.Current = Cursors.WaitCursor;   // 비밀번호로 열쇠를 만드는 데 1초 안팎 걸린다
            byte[] file = Core.SealBackup(new Dictionary<string, object>
            {
                { "made", Core.Now() }, { "bookmarks", bookmarks }, { "shortcuts", shortcuts }, { "settings", Settings.Where(kv => !Core.NotInBackup.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value) },
            }, password);
            try
            {
                File.WriteAllBytes(path + ".tmp", file);   // 다 쓴 뒤에 바꿔야 USB 가 꽉 차도 예전 백업이 남는다
                File.Delete(path);
                File.Move(path + ".tmp", path);
                return null;
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                return ex.Message;
            }
        }

        void RestoreBackup()
        {
            byte[] file;
            using (var d = new OpenFileDialog { Title = "백업 파일 고르기", Filter = BackupFilter })
            {
                if (d.ShowDialog(this) != DialogResult.OK || locked) return;
                try { file = new FileInfo(d.FileName).Length > 50000000 ? new byte[0] : File.ReadAllBytes(d.FileName); }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    MessageBox.Show(this, "파일을 읽지 못했습니다.\n\n" + ex.Message, "백업 불러오기", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            if (!Core.IsBackup(file))
            {
                MessageBox.Show(this, "안길의 백업 파일이 아니거나 깨진 파일입니다.", "백업 불러오기", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Dictionary<string, object> data;
            do
            {
                string password = AskPassword("백업 불러오기", false);
                if (password == null) return;
                Cursor.Current = Cursors.WaitCursor;
                data = Core.OpenBackup(file, password);
                if (data == null) MessageBox.Show(this, "비밀번호가 맞지 않거나 파일이 깨졌습니다.", "백업 불러오기", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                if (locked) return;
            } while (data == null);
            object made;
            data.TryGetValue("made", out made);
            if (MessageBox.Show(this, "이 백업을 불러올까요? (" + made + "에 만듦, 북마크 " + Items(data, "bookmarks", "url", "title").Count + "개)\n\n북마크와 내 바로가기는 지금 것에 더하고, 설정은 백업할 때의 값으로 바꿉니다.\n화면 잠금 PIN은 바꾸지 않습니다.",
                "백업 불러오기", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            MessageBox.Show(this, ApplyBackup(data), "백업 불러오기");
        }

        string ApplyBackup(Dictionary<string, object> data)
        {
            var have = new HashSet<string>(shortcuts.Select(x => (string)x["url"]));
            var fresh = Items(data, "shortcuts", "url", "title").Where(x => Core.HasScheme((string)x["url"]) && have.Add((string)x["url"])).ToList();
            string result = MergeBookmarks(Items(data, "bookmarks", "url", "title").Where(b => Core.HasScheme((string)b["url"])).ToList());
            if (fresh.Count > 0)
            {
                shortcuts.AddRange(fresh);
                result += "\n내 바로가기 " + fresh.Count + "개를 더했습니다." + (SaveData() ? "" : NotSaved);
                RefreshStarts();
            }
            object s;
            if (data.TryGetValue("settings", out s) && s is Dictionary<string, object>)
            {
                var mine = Core.NotInBackup.ToDictionary(k => k, k => Settings[k]);
                Core.MergeSettings(Settings, (Dictionary<string, object>)s);
                foreach (var kv in mine) Settings[kv.Key] = kv.Value;
                result += "\n설정을 바꿨습니다." + (SaveAppSettings() ? "" : NotSaved);
                SettingsChanged();
            }
            AddLog("백업 불러옴");
            return result;
        }

        // 백업 비밀번호를 묻는다. 취소하면 null
        string AskPassword(string title, bool create)
        {
            using (var d = new Dialog(title) { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Ui.S(10)) })
            {
                var g = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill };
                Func<string, TextBox> row = label =>
                {
                    var box = new TextBox { UseSystemPasswordChar = true, Width = Ui.S(240), AccessibleName = label };
                    g.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Right });
                    g.Controls.Add(box);
                    return box;
                };
                Action<Control> wide = c => { g.Controls.Add(c); g.SetColumnSpan(c, 2); };
                var pass = row("백업 비밀번호");
                var again = create ? row("한 번 더") : null;
                wide(new Label { AutoSize = true, MaximumSize = new Size(Ui.S(360), 0), ForeColor = Ui.Sub, Margin = new Padding(Ui.S(3), Ui.S(8), Ui.S(3), Ui.S(4)),
                    Text = create ? "북마크, 내 바로가기, 설정을 이 비밀번호로 잠근 파일 하나로 저장합니다. " + Core.BackupPasswordMin + "자 이상으로 정하세요. 잊으면 백업을 열 수 없습니다.\n\n로그인 상태, 저장한 비밀번호, 방문 기록, 열린 탭, 화면 잠금 PIN은 넣지 않습니다."
                        : "백업을 만들 때 정한 비밀번호를 입력하세요." });
                var ok = new Button { Text = "확인", AutoSize = true };
                var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true };
                ok.Click += (s, e) =>
                {
                    string wrong = !create ? null : pass.Text.Length < Core.BackupPasswordMin ? "비밀번호는 " + Core.BackupPasswordMin + "자 이상이어야 합니다." : pass.Text != again.Text ? "비밀번호 두 개가 서로 다릅니다." : null;
                    if (wrong != null) MessageBox.Show(d, wrong, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    else d.DialogResult = DialogResult.OK;
                };
                var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
                buttons.Controls.Add(cancel);
                buttons.Controls.Add(ok);
                wide(buttons);
                d.Controls.Add(g);
                d.AcceptButton = ok;
                d.CancelButton = cancel;
                return d.ShowDialog(this) == DialogResult.OK ? pass.Text : null;
            }
        }

        void BookmarksChanged()
        {
            RefreshBookmarkBar();
            if (current != null) UpdateStar(current.Url);
        }

        void ToggleBookmarkBar()
        {
            Settings["show_bookmark_bar"] = !B("show_bookmark_bar");
            bmBarItem.Checked = B("show_bookmark_bar");
            SaveAppSettings();
            RefreshBookmarkBar();
        }

        void ShowBookmarks() { ShowListDialog("북마크 목록", false); }
        void ShowHistory() { ShowListDialog("방문 기록", true); }

        void ShowListDialog(string title, bool isHistory, string words = "")
        {
            using (var d = new Dialog(title) { FormBorderStyle = FormBorderStyle.Sizable, MinimizeBox = false, Size = new Size(Ui.S(520), Ui.S(560)) })
            {
                var list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, HorizontalScrollbar = true,
                    SelectionMode = isHistory ? SelectionMode.One : SelectionMode.MultiExtended };
                var rows = new List<Dictionary<string, object>>();   // 목록 줄 → 원래 항목 (주소는 표시 글자에서 잘라내지 않음)
                var find = new TextBox { Dock = DockStyle.Top, AccessibleName = "찾을 글자", Text = words };
                var findLabel = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, Ui.S(4)), ForeColor = Ui.Sub,
                    Text = isHistory ? "제목이나 주소로 찾기" : "이름·주소·폴더로 찾기 (Ctrl·Shift를 누르고 여러 개를 고를 수 있습니다)" };
                Func<Dictionary<string, object>, string> text = it =>
                {
                    object t;
                    if (isHistory) return it["time"] + "  " + (it.TryGetValue("title", out t) ? t + "  " : "") + it["url"];
                    return (FolderOf(it) != "" ? "[" + FolderOf(it) + "] " : "") + it["title"] + " (" + it["url"] + ")";
                };
                Action fill = () =>
                {
                    // 최근 것부터, 북마크는 폴더끼리 모아서
                    rows = Enumerable.Reverse(isHistory ? history : bookmarks).Where(it => Core.HasWords(text(it), find.Text)).OrderBy(FolderOf, StringComparer.CurrentCulture).ToList();
                    list.BeginUpdate();
                    list.Items.Clear();
                    list.Items.AddRange(rows.Select(text).ToArray<object>());
                    list.EndUpdate();
                };
                fill();
                find.TextChanged += (s, e) => fill();
                Action open = () =>
                {
                    if (rows.Count == 0 || current == null) return;
                    Navigate(current, (string)rows[Math.Max(0, list.SelectedIndex)]["url"]);   // 고른 줄이 없으면 맨 위
                    d.Close();
                };
                list.DoubleClick += (s, e) => { if (list.SelectedIndex >= 0) open(); };
                var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(Ui.S(6)) };
                var close = new Button { Text = "닫기", AutoSize = true };
                close.Click += (s, e) => d.Close();
                bottom.Controls.Add(close);
                var go = new Button { Text = "열기", AutoSize = true };
                go.Click += (s, e) => open();
                bottom.Controls.Add(go);
                d.AcceptButton = go;   // 찾을 글자를 치고 Enter
                if (isHistory)
                {
                    var clear = new Button { Text = "기록 전체 삭제", AutoSize = true };
                    clear.Click += (s, e) =>
                    {
                        if (MessageBox.Show(d, "방문 기록을 모두 삭제할까요?\n\n쿠키, 사이트별 화면 크기, 보안 로그까지 지우려면 ⋮ 메뉴의 '인터넷 사용 기록 삭제'를 쓰세요.", "기록 삭제", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                        history.Clear();
                        icons.Clear();
                        RefreshStarts();
                        bool saved = SaveData();
                        fill();
                        AddLog("방문 기록 삭제" + (saved ? "" : NotSaved));
                        if (!saved) MessageBox.Show(d, "방문 기록 파일을 지우지 못했습니다. 프로그램을 다시 시작한 뒤 한 번 더 삭제하세요.", "기록 삭제");
                    };
                    bottom.Controls.Add(clear);
                }
                else
                {
                    var del = new Button { Text = "선택 삭제", AutoSize = true };
                    Func<List<Dictionary<string, object>>> picked = () => list.SelectedIndices.Cast<int>().Select(i => rows[i]).ToList();
                    del.Click += (s, e) =>
                    {
                        var gone = picked();
                        if (gone.Count == 0) return;
                        if (gone.Count > 1 && MessageBox.Show(d, "북마크 " + gone.Count + "개를 삭제할까요?", "북마크 삭제", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                        bookmarks = bookmarks.Except(gone).ToList();
                        SaveData();
                        BookmarksChanged();
                        fill();
                    };
                    bottom.Controls.Add(del);
                    var edit = new Button { Text = "이름·폴더 바꾸기…", AutoSize = true };
                    edit.Click += (s, e) => { EditBookmarks(d, picked()); fill(); };
                    bottom.Controls.Add(edit);
                }
                d.Controls.Add(list);
                d.Controls.Add(find);
                d.Controls.Add(findLabel);
                d.Controls.Add(bottom);
                d.Padding = new Padding(Ui.S(8));
                d.Shown += (s, e) => find.Focus();
                d.ShowDialog(this);
            }
        }

        // 열린 탭을 제목이나 주소로 찾아 그 탭으로 간다
        void FindTab()
        {
            Tab chosen = null;
            using (var d = new Dialog("열린 탭 찾기") { FormBorderStyle = FormBorderStyle.Sizable, MinimizeBox = false, Size = new Size(Ui.S(520), Ui.S(420)), Padding = new Padding(Ui.S(8)) })
            {
                var list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, HorizontalScrollbar = true, AccessibleName = "열린 탭" };
                var find = new TextBox { Dock = DockStyle.Top, AccessibleName = "찾을 글자" };
                var label = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, Ui.S(4)), ForeColor = Ui.Sub, Text = "제목이나 주소로 찾기 (↑·↓로 고르고 Enter)" };
                var rows = new List<Tab>();   // 목록 줄 → 탭
                Func<Tab, string> text = t => (t == current ? "[지금 탭] " : "") + (t.Private ? "[시크릿] " : "") + t.Title + "  " + Address(t);
                Action fill = () =>
                {
                    rows = tabs.Where(t => Core.HasWords(t.Title + " " + Address(t), find.Text)).OrderBy(t => t == current).ToList();   // 지금 탭은 맨 뒤
                    list.Items.Clear();
                    list.Items.AddRange(rows.Select(text).ToArray<object>());
                    if (rows.Count > 0) list.SelectedIndex = 0;
                };
                fill();
                find.TextChanged += (s, e) => fill();
                find.KeyDown += (s, e) =>
                {
                    int i = list.SelectedIndex + (e.KeyCode == Keys.Down ? 1 : e.KeyCode == Keys.Up ? -1 : 0);
                    if (e.KeyCode != Keys.Down && e.KeyCode != Keys.Up) return;
                    e.Handled = true;
                    if (i >= 0 && i < rows.Count) list.SelectedIndex = i;
                };
                var go = new Button { Text = "이동", AutoSize = true };
                go.Click += (s, e) => { if (list.SelectedIndex >= 0) { chosen = rows[list.SelectedIndex]; d.DialogResult = DialogResult.OK; } };
                list.DoubleClick += (s, e) => go.PerformClick();
                var close = new Button { Text = "닫기", AutoSize = true, DialogResult = DialogResult.Cancel };
                var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(Ui.S(6)) };
                bottom.Controls.AddRange(new Control[] { close, go });
                d.Controls.AddRange(new Control[] { list, find, label, bottom });
                d.AcceptButton = go;
                d.CancelButton = close;
                d.Shown += (s, e) => find.Focus();
                if (d.ShowDialog(this) != DialogResult.OK) return;
            }
            if (!locked && tabs.Contains(chosen)) Select(chosen);   // 창이 떠 있는 동안 페이지가 스스로 닫은 탭일 수 있다
        }

        // 북마크 이름(name 이 null 이면 묻지 않음)과 폴더를 묻는다. 취소하면 null
        string AskBookmark(IWin32Window owner, string title, string name, ref string folder)
        {
            using (var d = new Dialog(title) { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Ui.S(10)) })
            {
                var box = new TextBox { Text = name ?? "", Width = Ui.S(320) };
                var into = new ComboBox { Width = Ui.S(320), AccessibleName = "폴더" };
                into.Items.AddRange(bookmarks.Select(FolderOf).Where(x => x != "").Distinct().OrderBy(x => x, StringComparer.CurrentCulture).ToArray<object>());
                into.Text = folder;
                var ok = new Button { Text = "확인", DialogResult = DialogResult.OK, AutoSize = true };
                var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true };
                var g = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill };
                if (name != null)
                {
                    g.Controls.Add(new Label { Text = "이름:", AutoSize = true, Anchor = AnchorStyles.Left });
                    g.Controls.Add(box);
                }
                g.Controls.Add(new Label { Text = "폴더:", AutoSize = true, Anchor = AnchorStyles.Left });
                g.Controls.Add(into);
                var hint = new Label { Text = "폴더는 고르거나 새 이름을 적으세요. 비우면 폴더에 넣지 않습니다.", AutoSize = true, ForeColor = Ui.Sub };
                g.Controls.Add(hint);
                g.SetColumnSpan(hint, 2);
                var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
                buttons.Controls.Add(cancel);
                buttons.Controls.Add(ok);
                g.Controls.Add(buttons);
                g.SetColumnSpan(buttons, 2);
                d.Controls.Add(g);
                d.AcceptButton = ok;
                d.CancelButton = cancel;
                if (d.ShowDialog(owner) != DialogResult.OK) return null;
                folder = into.Text.Trim();
                return box.Text.Trim();
            }
        }

        // ---------- 설정 ----------
        void OpenSettings()
        {
            using (var d = new SettingsDialog(this))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                foreach (var kv in d.Values()) Settings[kv.Key] = kv.Value;
                SaveAppSettings();
                AddLog("설정 변경됨");
                SettingsChanged();
            }
        }

        // 바뀐 설정을 지금 화면에 적용한다
        void SettingsChanged()
        {
            ApplyTheme();
            foreach (var t in tabs)
            {
                if (t.Core == null) continue;
                ApplyProfile(t.Core.Profile);
                GuardFiles(t);
                FilterAds(t, t.Core);
            }
            bmBarItem.Checked = B("show_bookmark_bar");
            RefreshBookmarkBar();
            CheckCaptureTools();
            inactiveCover = B("blur_on_inactive") && !Native.OurWindowInFront();
            UpdateCover();
        }

        // ---------- 광고 차단 ----------
        IEnumerable<string> AdAllow(Tab t)
        {
            var saved = ((object[])Settings["adblock_allow"]).OfType<string>();
            return t.Private ? saved.Concat(adAllowPrivate) : saved;
        }

        IEnumerable<string> MoreAds() { return ((object[])Settings["adblock_hosts"]).OfType<string>(); }

        bool IsAd(Tab t, string url) { return Core.IsAd(t.Url, url, AdAllow(t), MoreAds()); }

        // 설정에서 뺀 주소는 알림만 계속 오고 IsAd 가 걸러 막지 않는다
        void FilterAds(Tab t, CoreWebView2 c)
        {
            foreach (string d in Core.AdHosts.Concat(MoreAds()).SelectMany(h => new[] { h + "/*", h + ":*" }))   // 포트가 붙은 주소도
                if (t.AdFilters.Add(d)) c.AddWebResourceRequestedFilter("*" + d, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.Document);
        }

        // 광고와, 아직 허락받지 않은 http 이동의 요청을 막는다
        void BlockRequests(Tab t, CoreWebView2 c, CoreWebView2Environment e)
        {
            c.AddWebResourceRequestedFilter("http://*", CoreWebView2WebResourceContext.Document, CoreWebView2WebResourceRequestSourceKinds.Document);
            // 광고 서버로 가는 요청만 여기로 온다 (모든 요청을 받으면 페이지가 느려진다). 주소의 다른 자리에 이름이 있어도 걸리므로 IsAd 로 다시 본다
            t.AdFilters.Clear();   // 웹 엔진이 죽어 새로 만든 화면이면 다시
            FilterAds(t, c);
            c.WebResourceRequested += (s, a) =>
            {
                if (a.ResourceContext == CoreWebView2WebResourceContext.Document ? !t.Held.Contains(a.Request.Uri)   // 광고를 눌러 이동하는 것은 막지 않는다
                    : !B("adblock") || !IsAd(t, a.Request.Uri)) return;
                a.Response = e.CreateWebResourceResponse(null, 403, "Blocked", "");
            };
            c.FrameNavigationStarting += (s, a) =>
            {
                if (!B("adblock") || !IsAd(t, a.Uri)) return;
                t.Held.Add(a.Uri.Split('#')[0]);   // 요청의 주소에는 # 뒤가 없다
                a.Cancel = true;
            };
        }

        // ⋮ 메뉴: 지금 사이트에서 광고 차단을 끄거나 다시 켠다
        void ToggleAds()
        {
            if (current == null) return;
            string host = Core.HostOf(current.Url);
            if (host == "") return;
            bool off = !Core.HostIn(current.Url, AdAllow(current));
            if (!off)
            {
                adAllowPrivate.RemoveWhere(d => Core.IsUnder(host, d));
                Settings["adblock_allow"] = ((object[])Settings["adblock_allow"]).Where(d => !Core.IsUnder(host, d as string ?? "")).ToArray();
            }
            else
            {
                if (host.StartsWith("www.")) host = host.Substring(4);   // 같은 사이트의 다른 주소(m. 등)에도
                if (current.Private) adAllowPrivate.Add(host);
                else Settings["adblock_allow"] = ((object[])Settings["adblock_allow"]).Concat(new object[] { host }).ToArray();
            }
            SaveAppSettings();
            ShowMessage(off ? "이 사이트에서는 광고를 막지 않습니다." : "이 사이트의 광고를 다시 막습니다.", 3000);
            ReloadPage();
        }

        public void OpenDataFolder() { Process.Start("explorer.exe", "\"" + App.BaseDir + "\""); }

        // ---------- 로그 / 보안 ----------
        void ToggleLogWindow()
        {
            logItem.Checked = !logItem.Checked;
            UpdateCover();
        }

        // 보안 로그에 적을 사이트·파일 이름. 시크릿 탭에서 본 것은 적지 않는다
        static string LogSite(Tab t, string name) { return t.Private ? "시크릿 탭" : name; }

        void AddLog(string message)
        {
            string line = "[" + Core.Now() + "] " + message;
            logView.AppendText((logView.TextLength > 0 ? "\r\n" : "") + line);
            // 프로그램을 꺼도 남도록 파일에도 기록 (너무 커지면 새 파일로 교체)
            Core.RotateLog(logFile);
            try { File.AppendAllText(logFile, line + "\n", new UTF8Encoding(false)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void ToggleProtection()
        {
            if (protectItem.Checked && MessageBox.Show(this, "캡처 방지를 끌까요?\n\n끄면 이 창이 캡처·녹화·화면 공유에 그대로 나오고, '화면 가리기' 설정도 잠시 멈춥니다.\n" +
                "프로그램을 다시 시작하면 자동으로 켜집니다.", "보안 경고", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            SetProtection(!protectItem.Checked);
        }

        void SetProtection(bool on)
        {
            Native.ProtectOn = on;
            bool done = Native.ProtectWindow(Handle) != null;
            if (!done) Native.ProtectOn = true;
            ShowProtection(done ? on : !on);
            UpdateCover();
            AddLog(done ? (on ? "화면 캡처 방지 켬" : "⚠️ 화면 캡처 방지 끔") : "⚠️ 화면 캡처 방지를 " + (on ? "켜지" : "끄지") + " 못했습니다");
            if (!done) FlashAlert("캡처 방지를 " + (on ? "켜지" : "끄지") + " 못했습니다.");
        }

        void ShowProtection(bool on)
        {
            protectItem.Checked = on;
            protectBand.Visible = !on;
        }

        void OnCaptureKey()
        {
            double now = clock.Elapsed.TotalSeconds;
            if (now - lastCaptureKey < 0.5) return;   // 누름·뗌 두 번 오는 것을 한 번으로
            lastCaptureKey = now;
            if (!Native.ProtectOn)   // 일부러 끈 동안에는 알리기만 하고 캡처한 그림은 지우지 않는다
            {
                AddLog("⚠️ 캡처 감지 (PrintScreen, 캡처 방지 꺼짐)");
                FlashAlert("⚠ 캡처 방지가 꺼져 있어 화면이 캡처되었습니다.");
                return;
            }
            AddLog("⚠️ 캡처 시도 감지 (PrintScreen)");
            if (!logItem.Checked) ToggleLogWindow();
            FlashAlert("🚨 보안 경고: 캡처 동작 감지!");
            // 클립보드에 복사된 내용 제거 (캡처 직후 들어오므로 잠시 뒤에 비움)
            var t = new System.Windows.Forms.Timer { Interval = 300 };
            t.Tick += (s, e) =>
            {
                t.Dispose();
                try { Clipboard.Clear(); } catch (ExternalException) { }
            };
            t.Start();
        }

        void CheckCaptureTools()
        {
            string action = S("capture_tool_action");
            var running = action != "off" ? Core.FindCaptureTools() : new List<string>();
            var found = running.Except(((object[])Settings["capture_tool_allow"]).OfType<string>()).ToList();   // 설정에서 예외로 둔 것은 조용히 넘긴다
            var neu = found.Where(f => !detected.Contains(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
            var gone = detected.Where(f => !running.Contains(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (neu.Count > 0)
            {
                string names = string.Join(", ", neu);
                AddLog("⚠️ 녹화·원격 프로그램 감지: " + names);
                if (!logItem.Checked) ToggleLogWindow();
                FlashAlert("🚨 녹화·원격 프로그램이 실행 중입니다: " + names + "  (내가 쓰는 프로그램이면 설정에서 예외로 둘 수 있습니다)", 10000);
            }
            if (gone.Count > 0) AddLog("녹화·원격 프로그램 종료 확인: " + string.Join(", ", gone));
            detected = new HashSet<string>(found);
            captureCoverText = action == "block" && found.Count > 0
                ? "🔒 화면 녹화·원격 프로그램이 감지되어 화면을 가렸습니다.\n\n" + string.Join(", ", found) + "\n\n해당 프로그램을 종료하면 다시 표시됩니다.\n내가 쓰는 프로그램이면 이 화면을 눌러 설정에서 예외로 두세요."
                : "";
            UpdateCover();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x1A && Settings != null && S("theme") == "auto" && Native.WindowsDark() != Ui.Dark) ApplyTheme();   // WM_SETTINGCHANGE: Windows 의 앱 모드를 바꿈
            if (m.Msg == 0x1C)   // WM_ACTIVATEAPP: 이 프로그램의 창 전체가 활성/비활성으로 바뀜
            {
                inactiveCover = Settings != null && B("blur_on_inactive") && m.WParam == IntPtr.Zero;
                UpdateCover();
            }
        }

        // 가림막: 녹화 프로그램 감지가 우선, 그다음 다른 창으로 전환했을 때
        void UpdateCover()
        {
            string text = captureCoverText;
            if (text == "" && inactiveCover) text = "🔒 다른 창으로 전환되어 화면을 가렸습니다.\n\n이 창을 클릭하면 다시 표시됩니다.";
            bool on = text != "" && Native.ProtectOn && !locked;
            if (on) cover.Text = text;
            page.Enabled = !locked;   // 숨기기만 하면 설정 창이 닫히며 잠길 때 포커스가 웹 화면으로 돌아가, 입력한 PIN 이 페이지로 들어간다
            page.Visible = !on && !locked;   // 웹 화면을 숨겨야 가림막 뒤로 비치지 않는다
            logPanel.Visible = logSplit.Visible = logItem.Checked && !locked;   // 로그에도 방문한 사이트 이름이 있다
            cover.Visible = on;
            if (on) cover.BringToFront();
            lockPanel.Visible = locked;
            if (locked) lockPanel.BringToFront();
        }

        // ---------- 화면 잠금 ----------
        Control BuildLockPanel()
        {
            var head = new Label { Text = "화면이 잠겨 있습니다", ForeColor = Color.White, Font = new Font("Malgun Gothic", 16f), TextAlign = ContentAlignment.MiddleCenter };
            var open = new Button { Text = "열기", BackColor = Color.White, Font = new Font("Malgun Gothic", 10f) };
            open.Click += (s, e) => TryUnlock();
            lockBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; TryUnlock(); } };
            lockPanel.Controls.AddRange(new Control[] { head, lockBox, open, lockNote });
            lockPanel.Layout += (s, e) =>
            {
                int w = Ui.S(420), x = (lockPanel.Width - w) / 2, y = lockPanel.Height / 2 - Ui.S(90), bx = (lockPanel.Width - Ui.S(220)) / 2;
                head.SetBounds(x, y, w, Ui.S(40));
                lockBox.SetBounds(bx, y + Ui.S(56), Ui.S(220), lockBox.Height);
                open.SetBounds(bx, lockBox.Bottom + Ui.S(10), Ui.S(220), Ui.S(34));
                lockNote.SetBounds(x, open.Bottom + Ui.S(10), w, Ui.S(28));
            };
            return lockPanel;
        }

        void LockNow()
        {
            if (S("lock_pin") != "" || ChangePin(this)) Lock("직접");
        }

        // 웹 페이지와 다운로드는 뒤에서 계속 돈다 (원격 접속도 끊기지 않는다)
        public void Lock(string why)
        {
            if (locked) return;
            locked = true;
            Text = App.Name + " - 잠김";
            lockBox.Text = lockNote.Text = "";
            suggest.Visible = false;
            UpdateCover();   // 아래에서 무엇이 실패해도 화면은 가려지게 맨 먼저
            AddLog("화면 잠금 (" + why + ")");
            // 따로 떠 있는 창에도 주소가 보이므로 모두 '취소'로 닫는다
            if (ProtectedMenu.Last != null) ProtectedMenu.Last.Close();
            foreach (var d in Application.OpenForms.OfType<Dialog>().ToList()) d.DialogResult = DialogResult.Cancel;
            Native.CancelMessageBoxes();
            CloseEngineWindows();
            lockTimer.Start();
            ActiveControl = lockBox;
            if (fullscreen && WindowState != FormWindowState.Minimized) ToggleFullscreen();   // 최소화한 창이 저절로 펼쳐지지 않게
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (locked) lockBox.Focus();
        }

        // 권한 묻는 창, 다운로드 목록, 화면 속 화면 등은 웹 화면을 숨겨도 남는다
        void CloseEngineWindows()
        {
            try
            {
                var t = tabs.FirstOrDefault(x => x.Core != null);
                if (t != null) Native.CloseWindows(t.Core.BrowserProcessId);
            }
            catch (Exception) { }   // 웹 엔진이 막 꺼진 때 (0.25초마다 부르므로 적지 않는다)
        }

        void TryUnlock()
        {
            double now = clock.Elapsed.TotalSeconds;
            string pin = lockBox.Text;
            lockBox.Text = "";
            if (now < pinWaitUntil)
            {
                lockNote.Text = "여러 번 틀렸습니다. " + (int)Math.Ceiling(pinWaitUntil - now) + "초 뒤에 다시 입력하세요.";
                return;
            }
            if (pin == "") return;
            lockNote.Text = "확인하는 중…";   // 느린 PC 에서는 1초 넘게 걸린다
            lockNote.Refresh();
            if (!Core.CheckPin(S("lock_pin"), pin))
            {
                pinFails++;
                if (pinFails % 5 == 0) pinWaitUntil = now + 30;
                AddLog("⚠️ 잠금 PIN 틀림 (" + pinFails + "번째)");
                lockNote.Text = "PIN이 맞지 않습니다." + (pinFails % 5 == 0 ? " 30초 뒤에 다시 입력하세요." : "");
                return;
            }
            pinFails = 0;
            locked = false;
            lockTimer.Stop();
            AddLog("화면 잠금 해제");
            UpdateCover();
            if (startPending)
            {
                startPending = false;
                OpenStartTabs();
            }
            else if (current != null)
            {
                OnTitleChanged(current);
                FocusTab();
            }
            else Text = App.Name + " - 보안 모드";
        }

        // 자리를 비웠으면 잠근다. 절전에서 깨우는 키 입력은 방금 쓴 것으로 나오므로, 지난 확인 뒤로 지난 시간도 본다
        void CheckIdle()
        {
            double now = clock.Elapsed.TotalSeconds, idle = Math.Max(now - lastIdleCheck, Native.IdleSeconds());
            lastIdleCheck = now;
            if (locked) return;
            int min = int.Parse(S("lock_minutes"));
            if (min > 0 && S("lock_pin") != "" && idle >= min * 60) Lock("자리 비움 " + min + "분");
        }

        // PIN 을 정하거나 바꾸거나 없앤다. PIN 이 정해졌으면 true
        public bool ChangePin(IWin32Window owner)
        {
            using (var d = new PinDialog(S("lock_pin")))
            {
                if (d.ShowDialog(owner) != DialogResult.OK) return false;
                Settings["lock_pin"] = d.Result;
            }
            bool on = S("lock_pin") != "";
            AddLog(on ? "잠금 PIN 정함" : "잠금 PIN 없앰");
            if (!SaveAppSettings()) MessageBox.Show(owner, "설정 파일에 저장하지 못했습니다. 프로그램을 다시 시작하면 이번에 바꾼 PIN이 적용되지 않습니다.", "화면 잠금",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return on;
        }

        // ---------- 사이트 권한 ----------
        static readonly Dictionary<CoreWebView2PermissionKind, string> PermissionNames = new Dictionary<CoreWebView2PermissionKind, string>
        {
            { CoreWebView2PermissionKind.Microphone, "마이크" }, { CoreWebView2PermissionKind.Camera, "카메라" }, { CoreWebView2PermissionKind.Geolocation, "위치" },
            { CoreWebView2PermissionKind.Notifications, "알림" }, { CoreWebView2PermissionKind.OtherSensors, "센서" }, { CoreWebView2PermissionKind.ClipboardRead, "클립보드 읽기" },
            { CoreWebView2PermissionKind.MultipleAutomaticDownloads, "여러 파일 자동 다운로드" }, { CoreWebView2PermissionKind.FileReadWrite, "파일 읽기·쓰기" },
            { CoreWebView2PermissionKind.Autoplay, "자동 재생" }, { CoreWebView2PermissionKind.LocalFonts, "설치된 글꼴" },
            { CoreWebView2PermissionKind.MidiSystemExclusiveMessages, "MIDI 장치" }, { CoreWebView2PermissionKind.WindowManagement, "창 관리" },
            { CoreWebView2PermissionKind.PersistentStorage, "저장 공간 유지" },
        };

        static string PermissionName(CoreWebView2PermissionKind k)
        {
            string name;
            return PermissionNames.TryGetValue(k, out name) ? name : k.ToString();
        }

        // 원격 데스크톱 클립보드는 탭을 열 때마다 다시 허용하므로 바꿀 수 없다
        static bool IsFixedPermission(CoreWebView2PermissionSetting x)
        {
            return x.PermissionKind == CoreWebView2PermissionKind.ClipboardRead && Core.IsRemoteDesktop(x.PermissionOrigin);
        }

        void ShowPermissions()
        {
            using (var d = new Dialog("사이트 권한") { FormBorderStyle = FormBorderStyle.Sizable, MinimizeBox = false, Size = new Size(Ui.S(560), Ui.S(460)), Padding = new Padding(Ui.S(8)) })
            {
                var list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, HorizontalScrollbar = true, SelectionMode = SelectionMode.MultiExtended };
                var rows = new List<CoreWebView2PermissionSetting>();
                var note = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, Ui.S(6)) };
                // change 가 있으면 고른 줄을 바꾼 뒤, 목록을 다시 읽는다
                Action<CoreWebView2PermissionState?> refresh = async change =>
                {
                    try
                    {
                        var picked = list.SelectedIndices.Cast<int>().Select(i => rows[i]).Where(x => !IsFixedPermission(x)).ToList();
                        IReadOnlyList<CoreWebView2PermissionSetting> now = null;
                        await UseProfile(async p =>
                        {
                            if (change != null)
                                foreach (var x in picked) await p.SetPermissionStateAsync(x.PermissionKind, x.PermissionOrigin, change.Value);
                            now = await p.GetNonDefaultPermissionSettingsAsync();
                        });
                        if (change != null && picked.Count > 0) AddLog("사이트 권한 변경 (" + picked.Count + "개)");
                        if (d.IsDisposed) return;
                        rows = now.OrderBy(x => x.PermissionOrigin, StringComparer.Ordinal).ThenBy(x => x.PermissionKind).ToList();
                        list.Items.Clear();
                        foreach (var x in rows)
                            list.Items.Add(x.PermissionOrigin + "   " + PermissionName(x.PermissionKind) + ": " + (x.PermissionState == CoreWebView2PermissionState.Allow ? "허용" : "차단")
                                + (IsFixedPermission(x) ? " (바꿀 수 없음)" : ""));
                        note.Text = rows.Count == 0 ? "허용하거나 차단한 사이트가 없습니다." : "바꿀 줄을 고르고 아래 단추를 누르세요. 이미 열린 페이지는 새로고침해야 적용됩니다.";
                        if (tabs.Any(x => x.Private)) note.Text += "\n시크릿 탭에서 고른 권한은 여기에 나오지 않고, 시크릿 탭을 모두 닫으면 지워집니다.";
                    }
                    catch (Exception ex)
                    {
                        Core.LogError(ex);
                        if (!d.IsDisposed) note.Text = "사이트 권한을 읽거나 바꾸지 못했습니다. 창을 닫고 다시 열어 보세요.";
                    }
                };
                var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(Ui.S(6)) };
                Action<string, Action> button = (text, act) =>
                {
                    var b = new Button { Text = text, AutoSize = true };
                    b.Click += (s, e) => act();
                    bottom.Controls.Add(b);
                };
                button("닫기", d.Close);
                button("지우기 (다음에 다시 묻기)", () => refresh(CoreWebView2PermissionState.Default));
                button("차단", () => refresh(CoreWebView2PermissionState.Deny));
                button("허용", () => refresh(CoreWebView2PermissionState.Allow));
                d.Controls.Add(list);
                d.Controls.Add(note);
                d.Controls.Add(bottom);
                d.Shown += (s, e) => refresh(null);
                d.ShowDialog(this);
            }
        }

        // ---------- 화면 속 화면 / 암호화 안 된 사이트 ----------
        bool BlockPip()
        {
            if (!B("block_pip")) return false;
            ShowMessage("🚫 캡처 방지가 걸리지 않는 '화면 속 화면' 창을 닫았습니다. (설정에서 바꿀 수 있습니다)", 6000);
            return true;
        }

        // 이동을 멈춰 두고 묻는다. 열기로 하면 프로그램을 끌 때까지 그 사이트는 다시 묻지 않는다
        async void AskHttp(Tab t, string url, string host, bool posted)
        {
            while (askingHttp) await Task.Delay(200);   // 탭 여러 개가 함께 열릴 때 하나씩 묻는다
            if (IsDisposed || !tabs.Contains(t) || t.Core == null) { t.AskingHttp = false; return; }
            if (locked) { WhenUnlocked(() => AskHttp(t, url, host, posted)); return; }
            if (!httpAllowed.Contains(host))
            {
                askingHttp = true;
                bool ok;
                try
                {
                    ok = MessageBox.Show(this, "암호화되지 않은 사이트입니다. (http)\n\n" + Core.ShortHost(host) + "\n\n주고받는 내용을 중간에서 보거나 바꿀 수 있습니다. 비밀번호나 개인정보는 입력하지 마세요.\n그래도 열까요? (열면 프로그램을 끌 때까지 이 사이트는 다시 묻지 않습니다)",
                        "연결 경고", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
                }
                finally { askingHttp = false; }
                if (locked) { WhenUnlocked(() => AskHttp(t, url, host, posted)); return; }   // 답한 것이 아니라 자동으로 잠기며 닫혔다
                t.AskingHttp = false;
                t.DeniedHttp = !ok;
                if (!ok)
                {
                    if (!tabs.Contains(t)) return;
                    if (t == current && !omni.Box.Focused) ShowUrl(t.Url);   // 주소창에 친, 열지 않은 주소를 지운다
                    if (!IsBlank(t) || t.Pinned) return;   // 고정 탭은 주소를 남겨 다음에 다시 묻는다
                    t.Pending = null;   // 빈 탭에 주소를 남겨 두면 다음에 탭을 복원할 때 또 묻는다
                    if (tabs.Contains(t.Opener)) CloseToOpener(t);   // 링크가 연 새 탭. 연 탭이 없으면 마지막 탭일 수 있어 시작 페이지(http)를 끝없이 다시 묻게 된다
                    else RememberClosed(t, url);
                    return;
                }
                httpAllowed.Add(host);
            }
            t.AskingHttp = false;
            if (!tabs.Contains(t)) return;
            if (posted)
            {
                if (t.Opener != null && IsBlank(t)) CloseToOpener(t);   // 보내기 단추는 이 탭을 연 페이지에 있다
                ShowMessage("이 사이트를 허용했습니다. 페이지의 보내기 단추를 한 번 더 누르세요.", 7000);
            }
            else Navigate(t, url);
        }

        bool IsAiSite(Tab t) { return Core.IsAiSite(t.Url, ((object[])Settings["ai_sites"]).OfType<string>()); }

        // ---------- AI 사이트 파일 첨부 경고 ----------
        // 파일 고르기 창은 엔진이 열기 전에 알려 준다. 끌어다 놓기는 엔진이 알려 주지 않아 페이지 안에서 묻는다 (지정 단어 같은 것은 페이지에 넘기지 않는다)
        const string DropScript = "if(!window.__ydDrop){window.__ydDrop=1;addEventListener('drop',e=>{const n=e.dataTransfer?e.dataTransfer.files.length:0;" +
            "if(n&&!confirm('파일 '+n+'개가 이 AI 사이트로 전송됩니다.\\n회사 자료나 개인정보가 없는지 확인하세요. 첨부할까요?')){e.preventDefault();e.stopImmediatePropagation();}},true);}";

        // AI 사이트에 있는 동안만 파일 고르기를 가로챈다
        async void GuardFiles(Tab t)
        {
            bool on = B("file_warning") && IsAiSite(t);
            if (on == t.AskFiles) return;
            t.AskFiles = on;
            if (on) { var _ = t.Core.ExecuteScriptAsync(DropScript); }   // 이미 열려 있는 페이지를 설정에서 더했을 때
            await InterceptFiles(t, on);
        }

        static async Task InterceptFiles(Tab t, bool on)
        {
            try
            {
                if (on) await t.Core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
                await t.Core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":" + (on ? "true" : "false") + "}");
            }
            catch (Exception ex) { Core.LogError(ex); }
        }

        async void AskFile(Tab t, string json)
        {
            FollowFocus();   // 화면 분할에서 옆 화면의 단추를 막 눌렀을 때
            if (locked || t != current || askingFile) return;
            string host = Core.HostOf(t.Url);
            askingFile = true;
            bool ok;
            try { ok = MessageBox.Show(this, "AI 사이트(" + host + ")에 파일을 첨부하려고 합니다.\n\n파일 내용은 이 프로그램이 검사하지 못합니다. 회사 자료나 개인정보가 없는지 확인하세요.\n파일을 고를까요?",
                "파일 첨부 경고", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK; }
            finally { askingFile = false; }
            AddLog("⚠️ AI 사이트 파일 첨부 경고 (" + LogSite(t, host) + ") - " + (ok ? "계속" : "취소"));
            if (!ok || !tabs.Contains(t)) return;
            await InterceptFiles(t, false);
            bool opened = false;
            try
            {
                object node;
                if (((Dictionary<string, object>)Core.Js.DeserializeObject(json)).TryGetValue("backendNodeId", out node))
                {
                    // 첨부 단추를 다시 눌러 엔진의 파일 고르기 창을 연다 (고를 수 있는 파일 종류 등이 그대로 적용된다)
                    var found = (Dictionary<string, object>)Core.Js.DeserializeObject(await t.Core.CallDevToolsProtocolMethodAsync("DOM.resolveNode", "{\"backendNodeId\":" + node + "}"));
                    string id = (string)((Dictionary<string, object>)found["object"])["objectId"];
                    await t.Core.CallDevToolsProtocolMethodAsync("Runtime.callFunctionOn", Core.Js.Serialize(new Dictionary<string, object> { { "objectId", id }, { "functionDeclaration", "function(){this.click()}" }, { "userGesture", true } }));
                    opened = true;
                }
            }
            catch (Exception ex) { Core.LogError(ex); }   // 묻는 동안 첨부 칸이 사라졌거나 페이지가 바뀜
            if (!opened && tabs.Contains(t))
            {
                ShowMessage("파일 첨부 단추를 10초 안에 한 번 더 누르세요.", 10000);   // 단추 없이 여는 방식(showOpenFilePicker)도 다시 열어 줄 수 없다
                await Task.Delay(10000);
            }
            if (tabs.Contains(t) && t.AskFiles) await InterceptFiles(t, true);
        }

        // ---------- AI 사이트 붙여넣기 경고 ----------
        // 검사는 웹 페이지가 아니라 여기서 한다 (지정 단어를 페이지가 알 수 없게). 끌어 놓은 글·직접 친 글은 검사하지 못한다
        static string PasteCommand(Keys k)
        {
            return k == (Keys.Control | Keys.V) || k == (Keys.Shift | Keys.Insert) ? "paste" : k == (Keys.Control | Keys.Shift | Keys.V) ? "pasteAndMatchStyle" : null;
        }

        // 붙여 넣기 전에 물어봐야 하면 묻는 동작 (허락하면 붙여 넣는 것까지), 그냥 붙여 넣어도 되면 null
        Action HoldPaste(Tab t, string command)
        {
            if (t == null || t.Core == null || !IsAiSite(t)) return null;
            var risks = new List<string>();
            if (B("file_warning") && Native.IsClipboardFormatAvailable(15)) risks.Add("파일 (내용은 검사하지 못합니다)");   // CF_HDROP: 탐색기에서 복사한 파일
            if (B("paste_warning")) try
            {
                string text = Clipboard.GetText();
                // 다른 프로그램이 잠깐 잡고 있으면 예외 없이 빈 글이 온다 → 글이 있다고 되어 있는데 비었으면 다시 읽고, 그래도면 못 읽은 것 (13 = CF_UNICODETEXT)
                for (int i = 0; i < 5 && text == "" && Native.IsClipboardFormatAvailable(13); i++)
                {
                    Thread.Sleep(50);
                    text = Clipboard.GetText();
                }
                if (text == "" && Native.IsClipboardFormatAvailable(13)) throw new ExternalException();
                risks.AddRange(Core.FindSensitive(text, ((object[])Settings["paste_words"]).OfType<string>()));
                // 서식만 있는 글은 한글이 깨져 읽혀 내용을 검사하지 못한다 → 글자가 있으면 묻는다 (그림만 있으면 그냥 통과)
                if (text == "" && Native.IsClipboardFormatAvailable((uint)DataFormats.GetFormat(DataFormats.Html).Id)
                    && Core.HtmlHasText(Clipboard.GetText(TextDataFormat.Html))) risks.Add("확인하지 못한 내용(서식으로만 된 글)");
            }
            catch (ExternalException) { risks.Add("확인하지 못한 내용(다른 프로그램이 클립보드를 쓰는 중)"); }
            if (risks.Count == 0) return null;
            return () => AskPaste(t, command, string.Join(", ", risks));
        }

        void AskPaste(Tab t, string command, string risks)
        {
            if (askingPaste) return;   // 키를 누르고 있어 여러 번 온 것
            askingPaste = true;
            try
            {
                string host = new Uri(t.Url).Host;
                bool ok = MessageBox.Show(this, "붙여 넣으려는 것에 다음 내용이 있는 것 같습니다.\n\n" + risks + "\n\n붙여 넣으면 AI 사이트(" + host + ")로 전송될 수 있습니다. 그래도 붙여 넣을까요?",
                    "붙여넣기 경고", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
                AddLog("⚠️ AI 사이트 붙여넣기 경고: " + risks + " (" + LogSite(t, host) + ") - " + (ok ? "붙여 넣음" : "취소"));
                if (ok && t == current) Paste(t, command);
            }
            finally { askingPaste = false; }
        }

        async void Paste(Tab t, string command)
        {
            try
            {
                t.View.Focus();
                await t.Core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"rawKeyDown\",\"commands\":[\"" + command + "\"]}");
            }
            catch (Exception ex) { Core.LogError(ex); }
        }

        // 우클릭 메뉴의 붙여넣기를 검사하는 항목으로 바꾼다
        void GuardPasteMenu(Tab t, CoreWebView2Environment e, IList<CoreWebView2ContextMenuItem> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                string command = items[i].Name;
                if (command != "paste" && command != "pasteAndMatchStyle") continue;
                var mine = e.CreateContextMenuItem(items[i].Label, null, CoreWebView2ContextMenuItemKind.Command);
                mine.IsEnabled = items[i].IsEnabled;
                mine.CustomItemSelected += (s, a) => BeginInvoke(HoldPaste(t, command) ?? (() => Paste(t, command)));
                items.RemoveAt(i);
                items.Insert(i, mine);
            }
        }

        // ---------- 업데이트 ----------
        // 켜 둔 동안에도 하루 한 번. 쓰고 있지 않거나 전체 화면이거나 다른 창이 떠 있으면 미룬다
        void DailyUpdateCheck()
        {
            double now = clock.Elapsed.TotalSeconds;
            if (updateWaiting || !B("check_updates") || S("last_update_check") == DateTime.Now.ToString("yyyy-MM-dd") || now < nextUpdateCheck) return;
            if (locked || fullscreen || !CanFocus || !Native.OurWindowInFront()) return;
            nextUpdateCheck = now + 3600;   // 인터넷이 안 되면 한 시간 뒤에 다시
            CheckForUpdates(false);
        }

        public void CheckForUpdates(bool manual)
        {
            if (updating) return;
            Task.Run(() => Updater.LatestJson()).ContinueWith(r => OnUpdateReply(r, manual), TaskScheduler.FromCurrentSynchronizationContext());
        }

        // 3초 뒤에, 잠겨 있으면 잠금을 푼 뒤에 한다
        void WhenUnlocked(Action act)
        {
            var once = new System.Windows.Forms.Timer { Interval = 3000 };
            once.Tick += (s, e) =>
            {
                if (locked) return;
                once.Dispose();
                act();
            };
            once.Start();
        }

        void OnUpdateReply(Task<string> r, bool manual)
        {
            Action later = () =>
            {
                updateWaiting = true;
                WhenUnlocked(() => { updateWaiting = false; OnUpdateReply(r, false); });
            };
            if (!manual && (locked || !CanFocus)) { later(); return; }   // 확인하는 사이에 다른 창이 떴다
            string tag, page, body;
            string[] urls;
            try
            {
                if (r.IsFaulted) throw r.Exception.InnerException;
                var info = (Dictionary<string, object>)Core.Js.DeserializeObject(r.Result);
                Func<string, string> get = k => { object v; return info.TryGetValue(k, out v) && v != null ? v.ToString() : ""; };
                tag = get("tag_name"); page = get("html_url"); body = get("body").Trim();
                urls = Updater.AssetUrls(info, tag);
            }
            catch (Exception)
            {
                if (manual) MessageBox.Show(this, "새 버전 정보를 가져오지 못했습니다.\n인터넷 연결을 확인하거나, 아직 릴리스가 없을 수 있습니다.", "업데이트 확인");
                return;
            }
            Settings["last_update_check"] = DateTime.Now.ToString("yyyy-MM-dd");
            SaveAppSettings();
            if (Core.IsNewer(tag, App.Version))
            {
                if (body.Length > 800) body = body.Substring(0, 800) + "…";
                var answer = MessageBox.Show(this, "새 버전 " + tag + " 이(가) 나왔습니다. (현재 v" + App.Version + ")\n\n" + body + "\n\n" +
                    (urls != null ? "지금 업데이트할까요?\n'확인'을 누르면 프로그램이 꺼졌다가 새 버전으로 다시 켜집니다. 웹 페이지에 쓰던 글은 사라지니 먼저 저장하세요." : "다운로드 페이지를 열까요?"),
                    "새 버전이 있습니다", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2);   // 저절로 뜨는 창이라 글을 치던 키(Enter·Y)로 승낙되지 않게
                if (locked && !manual)   // 답한 것이 아니라 자동으로 잠기며 닫혔다
                {
                    later();
                    return;
                }
                if (answer != DialogResult.OK) return;
                if (urls != null) InstallUpdate(urls, page);
                else OpenReleasePage(page);
            }
            else if (manual) MessageBox.Show(this, "최신 버전입니다. (v" + App.Version + ")", "업데이트 확인");
        }

        // 릴리스 페이지는 이 브라우저가 아닌 기본 브라우저로
        static void OpenReleasePage(string page)
        {
            if (page.StartsWith("https://github.com/")) Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        }

        async void InstallUpdate(string[] urls, string page)
        {
            if (updating) return;
            updating = true;
            ShowMessage("새 버전을 내려받는 중입니다…", 60000);
            string stage;
            try { stage = await Task.Run(() => Updater.Prepare(urls)); }
            catch (Exception ex)
            {
                updating = false;
                Core.LogError(ex);
                AddLog("⚠️ 업데이트 실패: " + ex.Message);
                ShowMessage("업데이트하지 못했습니다.", 5000);
                if (MessageBox.Show(this, "업데이트하지 못했습니다. 지금 버전은 그대로 쓸 수 있습니다.\n\n" + ex.Message + "\n\n다운로드 페이지를 열까요?", App.Name,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes) OpenReleasePage(page);
                return;
            }
            AddLog("업데이트를 내려받음 - 다시 시작함");
            while (!IsDisposed && (!CanFocus || clearing))   // 다른 창이 떠 있거나 기록을 지우는 중이면 끝날 때까지 기다린다
            {
                ShowMessage("열린 창을 닫으면 새 버전으로 다시 시작합니다.", 5000);
                await Task.Delay(500);
            }
            UpdateStage = stage;
            Close();
            if (IsDisposed) return;
            UpdateStage = null;   // 다운로드가 남아 있어 닫기를 취소함
            updating = false;
            ShowMessage("업데이트를 취소했습니다.", 5000);
        }

        // 며칠씩 켜 두면 Windows 가 웹 엔진을 새로 깔아도 옛 엔진을 계속 쓴다
        void OnNewEngine()
        {
            if (!engineReady) AddLog("웹 엔진 새 버전이 준비됨 - 다시 시작하면 적용됩니다");
            engineReady = true;
        }

        // 5초마다. 업데이트 안내와 겹치거나 내려받는 중이면 미루고, '취소'하면 하루 뒤에 다시 묻는다
        void AskEngineRestart()
        {
            if (!engineReady || clock.Elapsed.TotalSeconds < nextEngineAsk || updateWaiting || updating || clearing || restarting) return;
            if (locked || fullscreen || !CanFocus || !Native.OurWindowInFront() || ActiveDownloads() > 0) return;
            string lost = !B("save_history") || dataLocked ? "열어 둔 탭은 저장하지 않는 상태라 다시 열리지 않습니다."
                : "보던 탭은 다시 열립니다." + (tabs.Any(t => t.Private) ? " 시크릿 탭은 다시 열리지 않습니다." : "");
            var answer = MessageBox.Show(this, "웹 엔진(Microsoft Edge WebView2)의 새 버전이 준비됐습니다. 보안 문제를 고친 것일 수 있으니 다시 시작하는 것이 좋습니다.\n\n" +
                "지금 다시 시작할까요?\n" + lost + "\n웹 페이지에 쓰던 글은 사라지니 먼저 저장하세요.\n\n'취소'를 눌러도 다음에 프로그램을 켤 때 적용됩니다.",
                "다시 시작이 필요합니다", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2);
            if (locked) return;   // 답한 것이 아니라 자동으로 잠기며 닫혔다 → 잠금을 풀면 다시 묻는다
            nextEngineAsk = clock.Elapsed.TotalSeconds + 86400;
            if (answer != DialogResult.OK) return;
            AddLog("웹 엔진 새 버전 적용 - 다시 시작함");
            RestartMe = true;
            Close();
            if (!IsDisposed) RestartMe = false;   // 그새 시작된 다운로드가 있어 닫기를 취소함
        }

        // ---------- 창 상태 ----------
        void RestoreWindowBounds()
        {
            object o;
            if (!session.TryGetValue("bounds", out o) || !(o is object[])) return;
            var a = ((object[])o).Select(x => Convert.ToInt32(x)).ToArray();
            if (a.Length != 5) return;
            var r = new Rectangle(a[0], a[1], a[2], a[3]);
            if (r.Width < 300 || r.Height < 200 || !Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(r))) return;
            StartPosition = FormStartPosition.Manual;
            Bounds = r;
            if (a[4] == 1) WindowState = FormWindowState.Maximized;
        }

        static bool IsBlank(Tab t) { return t.Url == "" || t.Url == "about:blank"; }

        // 화면이 막 만들어져 아직 빈 주소이면 열려고 한 주소로
        static string Address(Tab t) { return IsBlank(t) ? t.Pending ?? "" : t.Url; }

        // 열린 탭이 바뀌었으면 저장한다 (강제로 꺼져도 마지막 탭이 남게 주기적으로 부른다)
        public void SaveTabs()
        {
            if (tabs.Count == 0) return;   // 웹 엔진이 시작되기 전이면 지난번 탭을 지우지 않는다
            if (!B("save_history"))
            {
                if (savedTabs == "") return;
                session.Remove("tabs");
                session.Remove("pinned");
                if (SaveData()) savedTabs = "";   // 실패하면 다음에 다시
                return;
            }
            var keep = tabs.Where(t => !t.Private && Address(t) != "").ToList();
            var urls = keep.Select(Address).ToArray();
            int pinned = keep.Count(t => t.Pinned);   // 고정 탭은 늘 맨 앞에 있어 개수만 적는다
            string now = pinned + "\n" + string.Join("\n", urls);
            if (now == savedTabs) return;
            session["tabs"] = urls;
            session["pinned"] = pinned;
            if (SaveData()) savedTabs = now;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            int n = ActiveDownloads();
            if (n > 0 && e.CloseReason != CloseReason.WindowsShutDown && e.CloseReason != CloseReason.TaskManagerClosing
                && MessageBox.Show(this, "내려받는 중인 파일이 " + n + "개 있습니다. 지금 끄면 다운로드가 취소됩니다.\n그래도 끌까요?", App.Name,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            if (fullscreen) SetFullscreen(false);
            var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            session["bounds"] = new object[] { r.X, r.Y, r.Width, r.Height, WindowState == FormWindowState.Maximized ? 1 : 0 };
            SaveTabs();
            SaveData();
            AddLog("브라우저 종료");
            base.OnFormClosing(e);
        }

        // ---------- 단축키 (Chromium 단축키 표 참고) ----------
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Action a = KeyAction(keyData, current);
            if (a != null) { a(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // 웹 화면에 포커스가 있으면 페이지가 받는 키: 웹 앱이 많이 쓴다 (팝업 닫기, 밑줄, 저장, 찾아 바꾸기 등). 엔진은 페이지가 그 키를 썼는지 알려 주지 않는다
        static readonly HashSet<Keys> PageKeys = new HashSet<Keys>
        {
            Keys.Escape, Keys.Control | Keys.K, Keys.Control | Keys.E, Keys.Control | Keys.U, Keys.Control | Keys.S, Keys.Control | Keys.H, Keys.Control | Keys.D,
        };

        // 누른 키로 할 일. null 이면 키를 웹 화면이나 입력 칸에 그대로 보낸다. t: 키를 받은 탭 (화면 분할에서 옆 화면을 막 눌렀으면 아직 current 가 아니다)
        Action KeyAction(Keys k, Tab t)
        {
            if (locked) return null;
            bool inPage = !omni.Box.ContainsFocus && !findBar.ContainsFocus;
            // 원격 화면을 조작하는 중이면 단축키를 원격 컴퓨터로 보낸다 (빠져나올 수 있게 F11 만 남김)
            if (k != Keys.F11 && t != null && Core.IsRemoteDesktop(t.Url) && inPage) return null;
            string paste = inPage ? PasteCommand(k) : null;
            return paste != null ? HoldPaste(t, paste) : Shortcut(k);
        }

        Action Shortcut(Keys k)
        {
            if (locked) return null;
            Keys code = k & Keys.KeyCode, mods = k & Keys.Modifiers;
            bool c = mods == Keys.Control, cs = mods == (Keys.Control | Keys.Shift), al = mods == Keys.Alt, none = mods == Keys.None, sh = mods == Keys.Shift;
            if ((c && (code == Keys.L || code == Keys.E || code == Keys.K)) || (none && code == Keys.F6) || (al && code == Keys.D)) return FocusUrlBar;
            if ((none && code == Keys.F5) || (c && code == Keys.R)) return ReloadPage;
            if ((cs && code == Keys.R) || (c && code == Keys.F5) || (sh && code == Keys.F5)) return HardReload;
            if (al && code == Keys.Left) return GoBack;
            if (al && code == Keys.Right) return GoForward;
            if (al && code == Keys.Home) return GoHome;
            if (c && code == Keys.T) return () => NewTab(null);
            if (cs && code == Keys.N) return () => NewTab(null, isPrivate: true);
            if (k == (Keys.Control | Keys.Alt | Keys.L)) return LockNow;   // Ctrl+Shift+L 은 웹 문서의 왼쪽 정렬
            if (cs && code == Keys.T) return ReopenClosedTab;
            if (cs && code == Keys.A) return FindTab;
            if (c && (code == Keys.W || code == Keys.F4)) return () => CloseTab(tabs.IndexOf(current));
            if (c && (code == Keys.Tab || code == Keys.PageDown)) return () => SwitchTab(1);
            if ((cs && code == Keys.Tab) || (c && code == Keys.PageUp)) return () => SwitchTab(-1);
            if (cs && code == Keys.PageDown) return () => MoveCurrent(1);
            if (cs && code == Keys.PageUp) return () => MoveCurrent(-1);
            if (c && code >= Keys.D1 && code <= Keys.D9) { int n = code - Keys.D0; return () => SelectTabNumber(n); }
            if (c && code == Keys.F) return ShowFindBar;
            if ((none && code == Keys.F3) || (c && code == Keys.G)) return () => FindAgain(false);
            if ((sh && code == Keys.F3) || (cs && code == Keys.G)) return () => FindAgain(true);
            if (c && code == Keys.D) return ToggleBookmark;
            if (c && code == Keys.H) return ShowHistory;
            if (c && code == Keys.J) return ShowDownloads;
            if (c && code == Keys.P) return PrintPage;
            if (c && code == Keys.S) return SavePage;
            if (c && code == Keys.U) return ViewSource;
            if (cs && code == Keys.B) return ToggleBookmarkBar;
            if (cs && code == Keys.Delete) return ClearBrowsingData;
            if (none && code == Keys.F11) return ToggleFullscreen;
            if ((c || cs) && (code == Keys.Oemplus || code == Keys.Add)) return () => Zoom(0.1);
            if (c && (code == Keys.OemMinus || code == Keys.Subtract)) return () => Zoom(-0.1);
            if (c && (code == Keys.D0 || code == Keys.NumPad0)) return () => Zoom(0);
            if (none && code == Keys.Escape && findBar.Visible && !omni.Box.Focused) return HideFindBar;
            if (none && code == Keys.Escape && fullscreen) return ToggleFullscreen;
            return null;
        }

        // 자체 시험용: 단축키가 무엇에 연결되는지
        public bool HasShortcut(Keys k) { return Shortcut(k) != null; }
        public List<Tab> TabList { get { return tabs; } }
        public int BookmarkCount { get { return bookmarks.Count; } }
    }

    // 주소 줄 아래 2픽셀 파란 진행 표시
    class ProgressBarLine : Control
    {
        int value;
        public ProgressBarLine()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Height = Math.Max(2, Ui.S(2));
        }

        public int Value { get { return value; } set { this.value = value; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(value > 0 ? BackColor : Ui.T("#ffffff"));
            if (value > 0) using (var b = new SolidBrush(Ui.T("#1a73e8"))) e.Graphics.FillRectangle(b, 0, 0, Width * value / 100, Height);
        }
    }

    // 잠금 PIN 정하기·바꾸기·없애기
    class PinDialog : Dialog
    {
        public string Result = "";   // 저장할 값 (PIN 을 없애면 빈 글자)

        public PinDialog(string stored) : base("화면 잠금 PIN")
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(Ui.S(10));
            var g = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
            Func<string, TextBox> row = label =>
            {
                var box = new TextBox { UseSystemPasswordChar = true, Width = Ui.S(200), AccessibleName = label };
                g.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Right });
                g.Controls.Add(box);
                return box;
            };
            Action<Control> wide = c => { g.Controls.Add(c); g.SetColumnSpan(c, 2); };
            var old = stored != "" ? row("지금 PIN") : null;
            var pin = row("새 PIN");
            var again = row("새 PIN 한 번 더");
            wide(new Label { AutoSize = true, MaximumSize = new Size(Ui.S(340), 0), ForeColor = Ui.Sub, Margin = new Padding(Ui.S(3), Ui.S(8), Ui.S(3), Ui.S(4)),
                Text = (old != null ? "새 PIN을 비워 두면 잠금을 쓰지 않습니다.\n\n" : "") + "숫자나 글자로 " + Core.PinMin + "자 이상. PIN을 정하면 프로그램을 켤 때도 물어봅니다.\n\n" +
                    "PIN을 잊으면: 프로그램을 끄고 저장 폴더의 settings.json 파일을 지우세요. 북마크와 로그인은 남고 설정만 처음으로 돌아갑니다." });
            var ok = new Button { Text = "확인", AutoSize = true };
            var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true };
            ok.Click += (s, e) =>
            {
                Cursor.Current = Cursors.WaitCursor;
                string wrong = old != null && !Core.CheckPin(stored, old.Text) ? "지금 PIN이 맞지 않습니다."
                    : pin.Text != again.Text ? "새 PIN 두 개가 서로 다릅니다."
                    : pin.Text.Length < Core.PinMin && !(old != null && pin.Text == "") ? "PIN은 " + Core.PinMin + "자 이상이어야 합니다." : null;
                if (wrong != null) { MessageBox.Show(this, wrong, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                Result = pin.Text == "" ? "" : Core.HashPin(pin.Text);
                DialogResult = DialogResult.OK;
            };
            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);
            wide(buttons);
            Controls.Add(g);
            AcceptButton = ok;
            CancelButton = cancel;
        }
    }

    class SettingsDialog : Dialog
    {
        readonly TextBox home, words, aiSites, adHosts;
        readonly ComboBox engine, startMode, capture, tracking, lockTime, sleep, theme;
        readonly CheckedListBox allow;
        readonly CheckBox saveHistory, allowDownloads, blur, checkUpdates, pasteWarning, adblock, blockPip, httpWarning, fileWarning;

        static ComboBox Combo(Dictionary<string, string> items, string value)
        {
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Ui.S(200) };
            foreach (var kv in items) c.Items.Add(kv.Value);
            c.SelectedIndex = Math.Max(0, items.Keys.ToList().IndexOf(value));
            c.MouseWheel += (s, e) =>   // 창을 굴리다가 포인터 아래의 설정 값이 바뀌지 않게, 대신 창을 굴린다
            {
                if (c.DroppedDown) return;
                ((HandledMouseEventArgs)e).Handled = true;
                for (var p = c.Parent; p != null; p = p.Parent)
                {
                    var area = p as Panel;
                    if (area != null && area.AutoScroll) area.AutoScrollPosition = new Point(-area.AutoScrollPosition.X, -area.AutoScrollPosition.Y - e.Delta);
                }
            };
            return c;
        }

        static string Key(Dictionary<string, string> items, ComboBox c) { return items.Keys.ElementAt(c.SelectedIndex); }

        public SettingsDialog(MainForm w) : base("설정")
        {
            var s = w.Settings;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(Ui.S(10));
            // 왼쪽은 일반, 오른쪽은 보안. 화면보다 크면 이 부분만 굴리고 '저장' 줄은 늘 보인다
            var columns = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2 };
            var left = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
            var right = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
            columns.Controls.Add(left);
            columns.Controls.Add(right);
            var g = left;
            Action<string, Control> row = (label, c) =>
            {
                g.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(Ui.S(4), Ui.S(7), Ui.S(8), Ui.S(4)) });
                c.Margin = new Padding(Ui.S(4));
                g.Controls.Add(c);
            };
            home = new TextBox { Text = (string)s["home_url"], Width = Ui.S(280) };
            row("시작 페이지", home);
            engine = Combo(Core.SearchEngines.ToDictionary(kv => kv.Key, kv => kv.Value[0]), (string)s["search_engine"]);
            row("검색 엔진", engine);
            startMode = Combo(Core.StartModes, (string)s["start_mode"]);
            row("시작할 때", startMode);
            saveHistory = new CheckBox { Text = "방문 기록·마지막 탭 저장 (끄면 새 기록만 중단)", AutoSize = true, Checked = (bool)s["save_history"] };
            row("기록", saveHistory);
            allowDownloads = new CheckBox { Text = "다운로드 허용 (끄면 차단)", AutoSize = true, Checked = (bool)s["downloads"] };
            row("다운로드", allowDownloads);
            sleep = Combo(Core.SleepTimes, (string)s["tab_sleep_minutes"]);
            row("안 쓰는 탭 재우기", sleep);
            theme = Combo(Core.Themes, (string)s["theme"]);
            row("화면 색", theme);
            checkUpdates = new CheckBox { Text = "하루 한 번 새 버전 확인 (GitHub에 접속)", AutoSize = true, Checked = (bool)s["check_updates"] };
            row("업데이트", checkUpdates);
            var upd = new Button { Text = "지금 새 버전 확인", AutoSize = true };
            upd.Click += (x, e) => w.CheckForUpdates(true);
            row("", upd);
            var folder = new Button { Text = "저장 폴더 열기 (설정·로그 위치)", AutoSize = true };
            folder.Click += (x, e) => w.OpenDataFolder();
            row("", folder);
            aiSites = SiteBox(s["ai_sites"]);
            row("더할 AI 사이트\n(한 줄에 하나)", aiSites);
            adHosts = SiteBox(s["adblock_hosts"]);
            row("더 막을 광고 주소\n(한 줄에 하나)", adHosts);

            g = right;
            lockTime = Combo(Core.LockTimes, (string)s["lock_minutes"]);
            row("자리를 비우면 화면 잠금", lockTime);
            var pin = new Button { AutoSize = true };
            Action pinText = () =>
            {
                bool on = (string)s["lock_pin"] != "";
                pin.Text = on ? "PIN 바꾸기·없애기" : "PIN 정하기 (정해야 잠깁니다)";
                lockTime.Enabled = on;
            };
            pinText();
            pin.Click += (x, e) => { w.ChangePin(this); pinText(); };
            row("", pin);
            tracking = Combo(Core.TrackingLevels, (string)s["tracking_prevention"]);
            tracking.Width = Ui.S(280);
            row("추적 방지", tracking);
            adblock = new CheckBox { Text = "광고 서버에 접속하지 않기 (사이트별 예외는 ⋮ 메뉴)", AutoSize = true, Checked = (bool)s["adblock"] };
            row("광고 차단", adblock);
            httpWarning = new CheckBox { Text = "암호화 안 된 사이트(http)는 열기 전에 묻기", AutoSize = true, Checked = (bool)s["http_warning"] };
            row("연결 경고", httpWarning);
            pasteWarning = new CheckBox { Text = "주민등록번호·카드번호·지정 단어가 있으면 묻기", AutoSize = true, Checked = (bool)s["paste_warning"] };
            row("AI 사이트에 붙여넣기", pasteWarning);
            fileWarning = new CheckBox { Text = "파일을 첨부하기 전에 묻기", AutoSize = true, Checked = (bool)s["file_warning"] };
            row("AI 사이트에 파일 첨부", fileWarning);
            words = new TextBox { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, Width = Ui.S(280), Height = Ui.S(60),
                Lines = ((object[])s["paste_words"]).OfType<string>().ToArray() };
            row("지정 단어 (한 줄에 하나)", words);
            capture = Combo(Core.CaptureActions, (string)s["capture_tool_action"]);
            row("녹화·원격 프로그램 감지 시", capture);
            allow = new CheckedListBox { CheckOnClick = true, Width = Ui.S(280), Height = Ui.S(96) };
            foreach (string name in Core.CaptureLabels) allow.Items.Add(name, ((object[])s["capture_tool_allow"]).Contains(name));
            row("감지 예외 (알리지 않음)", allow);
            blur = new CheckBox { Text = "다른 창으로 전환하면 화면 가리기", AutoSize = true, Checked = (bool)s["blur_on_inactive"] };
            row("화면 보호", blur);
            blockPip = new CheckBox { Text = "'화면 속 화면' 막기 (캡처 방지가 안 걸리는 창)", AutoSize = true, Checked = (bool)s["block_pip"] };
            row("", blockPip);

            var footer = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Anchor = AnchorStyles.Left | AnchorStyles.Right };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.Controls.Add(new Label { Text = App.Name + " v" + App.Version + "\n개발자: " + App.Author, AutoSize = true, ForeColor = Ui.Sub, Margin = new Padding(Ui.S(4), Ui.S(10), Ui.S(4), Ui.S(4)) });
            var ok = new Button { Text = "저장", DialogResult = DialogResult.OK, AutoSize = true };
            ok.Click += (x, e) =>
            {
                string wrong = Lines(aiSites).Concat(Lines(adHosts)).FirstOrDefault(line => Core.SiteName(line) == "");
                if (wrong == null) return;
                DialogResult = DialogResult.None;
                MessageBox.Show(this, "'더할 AI 사이트'나 '더 막을 광고 주소'에 주소가 아닌 것이 있습니다.\n\n" + Core.Shorten(wrong, 100) + "\n\nexample.com 처럼 적어 주세요. 회사 안 서버는 http://이름 처럼 적습니다.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
            var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true };
            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);
            footer.Controls.Add(buttons);
            var body = new Panel { AutoScroll = true, Margin = new Padding(0) };
            body.Controls.Add(columns);
            var all = new TableLayoutPanel { AutoSize = true, ColumnCount = 1 };
            all.Controls.Add(body);
            all.Controls.Add(footer);
            Controls.Add(all);
            var screen = Screen.FromControl(w).WorkingArea.Size;
            var frame = SizeFromClientSize(Size.Empty);
            body.Size = FitBody(columns.GetPreferredSize(Size.Empty),
                new Size(screen.Width - frame.Width - Padding.Horizontal - all.Margin.Horizontal, screen.Height - frame.Height - Padding.Vertical - all.Margin.Vertical - footer.GetPreferredSize(Size.Empty).Height - footer.Margin.Vertical));
            AcceptButton = ok;
            CancelButton = cancel;
        }

        // 화면에 들어가는 크기. 한쪽이 넘치면 그쪽 스크롤 막대가 차지하는 만큼 다른 쪽을 늘린다
        public static Size FitBody(Size want, Size max)
        {
            bool tall = want.Height > max.Height, wide = want.Width + (tall ? SystemInformation.VerticalScrollBarWidth : 0) > max.Width;
            return new Size(Math.Min(max.Width, want.Width + (tall ? SystemInformation.VerticalScrollBarWidth : 0)),
                Math.Min(max.Height, want.Height + (wide ? SystemInformation.HorizontalScrollBarHeight : 0)));
        }

        // 점이 없는 이름(회사 안 서버)은 http:// 를 붙여 보여 준다. 그래야 다시 저장할 때도 주소로 읽힌다
        static TextBox SiteBox(object saved)
        {
            return new TextBox { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, Width = Ui.S(280), Height = Ui.S(60),
                Lines = ((object[])saved).OfType<string>().Select(x => x.Contains(".") ? x : "http://" + x).ToArray() };
        }

        static IEnumerable<string> Lines(TextBox box) { return box.Lines.Select(x => x.Trim()).Where(x => x != ""); }

        public Dictionary<string, object> Values()
        {
            string h = home.Text.Trim();
            if (h == "") h = (string)Core.DefaultSettings()["home_url"];
            return new Dictionary<string, object>
            {
                { "home_url", Core.HasScheme(h) ? h : Core.ResolveInput(h) },
                { "search_engine", Key(Core.SearchEngines.ToDictionary(kv => kv.Key, kv => kv.Value[0]), engine) },
                { "start_mode", Key(Core.StartModes, startMode) },
                { "save_history", saveHistory.Checked }, { "downloads", allowDownloads.Checked },
                { "capture_tool_action", Key(Core.CaptureActions, capture) }, { "blur_on_inactive", blur.Checked },
                { "check_updates", checkUpdates.Checked }, { "capture_tool_allow", allow.CheckedItems.Cast<object>().ToArray() },
                { "lock_minutes", Key(Core.LockTimes, lockTime) }, { "tracking_prevention", Key(Core.TrackingLevels, tracking) },
                { "tab_sleep_minutes", Key(Core.SleepTimes, sleep) }, { "theme", Key(Core.Themes, theme) }, { "adblock", adblock.Checked }, { "block_pip", blockPip.Checked },
                { "http_warning", httpWarning.Checked }, { "file_warning", fileWarning.Checked },
                { "paste_warning", pasteWarning.Checked }, { "paste_words", Lines(words).Distinct().ToArray<object>() },
                { "adblock_hosts", Lines(adHosts).Select(Core.SiteName).Distinct().ToArray<object>() },
                { "ai_sites", Lines(aiSites).Select(Core.SiteName).Distinct().ToArray<object>() },
            };
        }
    }
}
