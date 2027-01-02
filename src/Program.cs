// 안길 (v2.8까지 YD Browser) - 화면 캡처를 막고 보안 로그를 남기는 Windows 용 브라우저 (C# + Microsoft Edge WebView2)
// 실행: YD_Browser.exe, 자체 시험: YD_Browser.exe --selftest (빌드 때 실행)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

[assembly: System.Reflection.AssemblyTitle("안길")]
[assembly: System.Reflection.AssemblyProduct("안길")]
[assembly: System.Reflection.AssemblyCompany("KIM YEONGDO")]
[assembly: System.Reflection.AssemblyCopyright("Copyright (c) 2026 KIM YEONGDO")]
[assembly: System.Reflection.AssemblyVersion("2.15.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("2.15.0.0")]

namespace YDBrowser
{
    static class App
    {
        // 보이는 이름만 안길. exe·zip·저장소 이름을 바꾸면 v2.8 이하 사용자의 자동 업데이트가 끊긴다
        public const string Name = "안길";
        public const string Author = "KIM YEONGDO";
        public const string Repo = "Dubitnarae/secure_browser";

        // "2.0" 처럼 (세 번째 숫자는 0 이 아닐 때만)
        public static string Version
        {
            get
            {
                var v = typeof(App).Assembly.GetName().Version;
                return v.Major + "." + v.Minor + (v.Build > 0 ? "." + v.Build : "");
            }
        }

        // 데이터 파일은 실행 위치와 상관없이 프로그램이 있는 폴더에 저장
        public static string BaseDir { get { return Path.GetDirectoryName(Application.ExecutablePath); } }
    }

    static class Program
    {
        public const string Reopen = "--reopen";   // 스스로 다시 켤 때: 보던 탭을 연다

        [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int v);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            try { SetProcessDpiAwareness(1); }   // 화면 배율에 맞춰 선명하게
            catch (Exception) { try { SetProcessDPIAware(); } catch (Exception) { } }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Native.GuardBoxes();
            try { return args.Contains("--selftest") ? SelfTest.Run() : Start(args.Contains(Reopen)); }
            finally { Native.UnguardBoxes(); }
        }

        static int Start(bool reopen)
        {
            // 처리되지 않은 오류는 error.log 에 남기고, 프로그램이 갑자기 꺼지지 않게 한다
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Core.LogError(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Core.LogError(e.ExceptionObject as Exception);
            // 같은 폴더의 프로그램을 둘 켜면 나중에 저장한 쪽이 북마크를 덮어쓰므로 하나만 켠다 (다른 폴더에 둔 것은 따로 켜짐)
            Mutex mutex = null;
            try { mutex = new Mutex(false, MutexName(App.BaseDir)); }
            catch (UnauthorizedAccessException) { }   // 관리자 권한으로 이미 켜져 있음
            if (mutex == null || !WaitMyTurn(mutex))
            {
                if (!ShowRunning()) MessageBox.Show(App.Name + "이 이미 실행 중입니다.", App.Name);
                return 0;
            }
            Updater.Cleanup();
            var form = new MainForm { ReopenTabs = reopen };
            Application.Run(form);
            Native.StopWatching();
            if (form.RestartMe) WaitEngineExit((int)form.EnginePid);
            if (form.UpdateStage != null || form.RestartMe) Updater.Finish(form.UpdateStage, mutex);
            GC.KeepAlive(mutex);
            return 0;
        }

        // 옛 엔진이 남아 있으면 새로 켠 프로그램이 거기에 붙어 옛 버전을 계속 쓸 수 있다
        static void WaitEngineExit(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) p.WaitForExit(10000); }
            catch (ArgumentException) { }   // 이미 꺼짐
            catch (Exception e) { Core.LogError(e); }   // 기다리지 못해도 다시 켜기는 한다
        }

        public static string MutexName(string dir)
        {
            using (var sha = SHA256.Create())
                return "Local\\YDBrowser_" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(dir.TrimEnd('\\').ToLowerInvariant()))).Replace("-", "");
        }

        // 켜져 있는 창이 있으면 바로 false. 창이 없으면 막 닫히는 중일 수 있으니 3초까지 기다린다
        static bool WaitMyTurn(Mutex mutex)
        {
            for (int i = 0; i < 15; i++)
            {
                try { if (mutex.WaitOne(i == 0 ? 0 : 200)) return true; }
                catch (AbandonedMutexException) { return true; }   // 먼저 켠 쪽이 강제로 꺼짐
                if (RunningWindow() != IntPtr.Zero) return false;
            }
            return false;
        }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetLastActivePopup(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);

        static IntPtr RunningWindow()
        {
            using (var me = Process.GetCurrentProcess())
                foreach (var p in Process.GetProcessesByName(me.ProcessName))
                    using (p)
                        try
                        {
                            if (p.Id != me.Id && string.Equals(p.MainModule.FileName, me.MainModule.FileName, StringComparison.OrdinalIgnoreCase)
                                && p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle;
                        }
                        catch (Exception) { }   // 권한이 다르거나 그새 꺼진 프로세스
            return IntPtr.Zero;
        }

        // 이미 켜져 있는 창을 앞으로 (설정 같은 창이 열려 있으면 그 창을)
        static bool ShowRunning()
        {
            var h = RunningWindow();
            if (h == IntPtr.Zero) return false;
            if (IsIconic(h)) ShowWindow(h, 9);   // SW_RESTORE
            SetForegroundWindow(GetLastActivePopup(h));
            return true;
        }
    }

    // 자체 시험 — 파이썬판 test_core.py 를 옮긴 것. 실패하면 build.ps1 이 빌드를 막는다
    static class SelfTest
    {
        [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string title);
        static int fails;
        static readonly StringBuilder log = new StringBuilder();

        static void Check(bool ok, string what)
        {
            if (!ok) fails++;
            log.AppendLine((ok ? "  ok   " : "  FAIL ") + what);
        }

        public static int Run()
        {
            var tests = new Dictionary<string, Action>
            {
                { "주소창 입력 해석", Resolve }, { "버전·연결 표시", VersionsAndIcon }, { "암호화 저장", Store }, { "잠긴 파일", LockedFiles },
                { "설정 검사", SettingsCheck }, { "잠금 PIN", Pin }, { "AI 붙여넣기 검사", Paste }, { "자동 업데이트", Update }, { "탭 저장", Tabs }, { "로그 교체", Rotate }, { "프로그램 감지", ProcessScan }, { "북마크 가져오기", Bookmarks }, { "백업", Backup }, { "광고 차단", Ads }, { "http 경고", Http },
                { "웹 엔진", Engine }, { "화면·단축키", Window },
            };
            foreach (var t in tests)
            {
                log.AppendLine("[" + t.Key + "]");
                try { t.Value(); }
                catch (Exception e) { Check(false, "예외: " + e); }
            }
            log.AppendLine(fails == 0 ? "SELFTEST OK" : "SELFTEST FAILED: " + fails);
            var bytes = Encoding.UTF8.GetBytes(log.ToString());   // 창 프로그램이라 콘솔 인코딩을 못 바꾼다 — 바이트로 직접
            using (var o = Console.OpenStandardOutput()) o.Write(bytes, 0, bytes.Length);
            return fails == 0 ? 0 : 1;
        }

        static string TempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "yd_browser_selftest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        static void Resolve()
        {
            Func<string, string> r = s => Core.ResolveInput(s);
            Check(r("localhost:8000") == "http://localhost:8000", "localhost 는 http");
            Check(r("192.168.0.1:80/x") == "http://192.168.0.1:80/x", "IP 는 http");
            Check(r("naver.com") == "https://naver.com", "도메인은 https");
            Check(r("https://x.com/a") == "https://x.com/a", "주소 그대로");
            Check(r("3.5").StartsWith("https://www.google.com/search?q="), "숫자는 검색");
            Check(r("a.b").StartsWith("https://www.google.com/search?q="), "한 글자 끝은 검색");
            Check(Core.ResolveInput("C++ & C#", "naver") == "https://search.naver.com/search.naver?query=C%2B%2B+%26+C%23", "검색어 인코딩");
            Check(r("한글 검색") == "https://www.google.com/search?q=%ED%95%9C%EA%B8%80+%EA%B2%80%EC%83%89", "한글 검색어");
        }

        static void VersionsAndIcon()
        {
            Check(Core.IsNewer("v1.10", "1.9") && Core.IsNewer("v2.10", "2.9") && !Core.IsNewer("v1.7", App.Version), "버전 비교");
            Check(App.Version == "2.15", "버전 표기 " + App.Version);
            Check(Core.SecurityIcon("https://a.com")[0] == "🔒" && Core.SecurityIcon("http://a.com")[0] == "⚠️" && Core.SecurityIcon("about:blank")[0] == "", "연결 표시");
            Check(Core.IsRemoteDesktop("https://remotedesktop.google.com/access/session/x") && !Core.IsRemoteDesktop("http://remotedesktop.google.com/")
                && !Core.IsRemoteDesktop("https://remotedesktop.google.com.evil.com/") && !Core.IsRemoteDesktop("https://a@evil.com/remotedesktop.google.com")
                && !Core.IsRemoteDesktop("https://remotedesktop.google.com:8443/") && !Core.IsRemoteDesktop(""), "원격 데스크톱 주소 구분");
            Check(App.Author == "KIM YEONGDO", "개발자 표기");
            Check(Application.ProductVersion == typeof(App).Assembly.GetName().Version.ToString(), "버전 두 줄이 같음");   // 다르면 업데이트가 매일 되풀이된다
        }

        static void Store()
        {
            string d = TempDir(), p = Path.Combine(d, "x.json");
            var obj = new Dictionary<string, object>
            {
                { "bookmarks", new[] { new Dictionary<string, object> { { "title", "한글(제목)" }, { "url", "https://secret.example.com" } } } },
                { "history", new object[0] }, { "session", new Dictionary<string, object>() },
            };
            Check(Core.DumpStore(p, obj), "암호화 성공");
            Core.DumpStore(p, new Dictionary<string, object> { { "zoom", new Dictionary<string, object> { { "a.com", 1.25 }, { "b.com", 2 }, { "c.com", 99 }, { "d.com", "x" }, { "e.com", 0 } } } });
            var zooms = Core.ReadZooms(Core.LoadStore(p)["zoom"]);
            Check(zooms.Count == 2 && zooms["a.com"] == 1.25 && zooms["b.com"] == 2 && Core.ReadZooms(null).Count == 0, "사이트별 화면 크기 읽기");
            var visits = new[] { "https://www.Naver.com/a", "https://www.naver.com/b?q=1", "https://www.naver.com", "https://www.naver.com#x", "http://nas:5000/", "http://nas:5000/x", "http://nas:5000/y",
                "https://mail.test/", "https://mail.test/1", "https://mail.test/2", "https://two.test/", "https://two.test/1", "https://a@bad.test/", "https://a@bad.test/", "https://a@bad.test/", "file:///c:/x", "file:///c:/x", "file:///c:/x", "", "", "" };
            Check(string.Join(" ", Core.OftenSites(visits, new[] { "https://mail.test/inbox" })) == "https://www.naver.com http://nas:5000" && !Core.OftenSites(visits, new[] { "https://naver.com" }).Contains("https://www.naver.com"), "자주 간 사이트: " + string.Join(" ", Core.OftenSites(visits, new string[0])));
            Check(Core.SiteKey("https://www.Naver.com:443/a") == "naver.com" && Core.SiteKey("about:blank") == "" && Core.SiteKey("") == "", "아이콘·자주 간 사이트의 이름");
            Check(Core.AddressOf(" naver.com/a ") == "https://naver.com/a" && Core.AddressOf("네이버") == "" && Core.AddressOf("") == "" && Core.AddressOf("javascript:alert(1)") == "" && Core.AddressOf("192.168.0.1") == "http://192.168.0.1", "바로가기 주소");
            Core.DumpStore(p, obj);
            byte[] raw = File.ReadAllBytes(p);
            Check(Encoding.ASCII.GetString(raw, 0, 4) == "YDB1" && !Encoding.UTF8.GetString(raw).Contains("secret.example.com"), "파일에 주소가 보이지 않음");
            Func<Dictionary<string, object>, string> title = x => (string)((Dictionary<string, object>)((object[])x["bookmarks"])[0])["title"];
            Check(title(Core.LoadStore(p)) == "한글(제목)", "다시 읽기");
            File.WriteAllText(p, Core.Js.Serialize(obj), new UTF8Encoding(true));   // v1.5 이하 평문 파일 (BOM 포함)
            Check(title(Core.LoadStore(p)) == "한글(제목)", "예전 평문 파일 읽기");
            File.WriteAllBytes(p, Encoding.ASCII.GetBytes("YDB1garbage"));
            bool threw = false;
            try { Core.LoadStore(p); } catch (Exception) { threw = true; }
            Check(threw, "깨진 파일은 예외");
            Directory.Delete(d, true);
        }

        static void LockedFiles()
        {
            string d = TempDir(), p = Path.Combine(d, "browser_data.json"), sp = Path.Combine(d, "settings.json");
            Core.DumpStore(p, new Dictionary<string, object> { { "bookmarks", new[] { new Dictionary<string, object> { { "title", "a" }, { "url", "https://a.com" } } } } });
            File.WriteAllText(sp, "{\"home_url\":\"https://a.com\"}");
            byte[] before = File.ReadAllBytes(p);
            MainForm f;
            using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.None)) f = new MainForm(d);
            using (f)
            {
                Check(f.BookmarkCount == 0 && !f.SaveData(), "잠긴 파일이면 저장하지 않음");
                Check(File.ReadAllBytes(p).SequenceEqual(before) && Directory.GetFiles(d, "*.broken_*").Length == 0, "잠긴 파일이어도 북마크가 남는다");
            }
            using (f = new MainForm(d)) Check(f.BookmarkCount == 1 && f.SaveData(), "잠금이 풀리면 다시 읽고 저장");
            bool locked = false;
            using (new FileStream(sp, FileMode.Open, FileAccess.Read, FileShare.None)) Core.LoadSettings(sp, () => locked = true);
            Check(locked, "잠긴 설정 파일 알림");
            locked = false;
            Core.LoadSettings(Path.Combine(d, "none.json"), () => locked = true);
            Check(!locked, "없는 설정 파일은 잠김이 아님");
            File.WriteAllText(p, "YDB1garbage");
            using (f = new MainForm(d)) Check(f.SaveData() && Directory.GetFiles(d, "*.broken_*").Length == 1, "깨진 파일은 따로 보관하고 새로 저장");
            Directory.Delete(d, true);
        }

        static void SettingsCheck()
        {
            string d = TempDir(), p = Path.Combine(d, "s.json");
            var s = Core.DefaultSettings();
            s["search_engine"] = "zzz"; s["downloads"] = false; s["save_history"] = "yes"; s["capture_tool_allow"] = new object[] { "VNC" };
            Core.SaveSettings(p, s);
            var l = Core.LoadSettings(p);
            Check((string)l["search_engine"] == "google" && !(bool)l["downloads"] && (bool)l["save_history"], "잘못된 값은 기본값");
            Check(((object[])l["capture_tool_allow"]).SequenceEqual(new object[] { "VNC" }), "감지 예외 저장");
            var none = Core.LoadSettings(Path.Combine(d, "none.json"));
            Check((bool)none["permissions_reset"], "파일 없으면 예전 권한 정리를 하지 않음");
            none["permissions_reset"] = false;
            Check(Core.Js.Serialize(none) == Core.Js.Serialize(Core.DefaultSettings()), "파일 없으면 기본값");
            // 파이썬판이 쓴 settings.json (들여쓰기·한글)
            File.WriteAllText(p, "{\n    \"home_url\": \"https://www.naver.com\",\n    \"start_mode\": \"last\",\n    \"allow_downloads\": false,\n    \"blur_on_inactive\": true\n}", Encoding.UTF8);
            l = Core.LoadSettings(p);
            Check((string)l["home_url"] == "https://www.naver.com" && (string)l["start_mode"] == "last" && (bool)l["blur_on_inactive"], "파이썬판 설정 읽기");
            Check((bool)l["downloads"], "예전 다운로드 차단 기본값은 이어받지 않음");
            Directory.Delete(d, true);
        }

        static void Pin()
        {
            string h = Core.HashPin("1234");
            Check(Core.CheckPin(h, "1234") && !Core.CheckPin(h, "1235") && !Core.CheckPin(h, ""), "PIN 맞고 틀림");
            Check(!Core.HashPin("비밀번호").Contains("비밀번호") && Core.HashPin("1234") != h, "원문을 저장하지 않음, 같은 PIN 도 값이 다름");
            Check(Core.CheckPin("1000:AAECAwQFBgcICQoLDA0ODw==:" + Convert.ToBase64String(new Rfc2898DeriveBytes("핀1234", Enumerable.Range(0, 16).Select(i => (byte)i).ToArray(), 1000, HashAlgorithmName.SHA256).GetBytes(32)), "핀1234"), "v2.6 까지 정한 PIN 도 맞음");
            Check(!Core.CheckPin("-5:AAAAAAAAAAA=:AA==", "1") && !Core.CheckPin("", "") && !Core.CheckPin("x", "x") && !Core.CheckPin("1:!!:!!", "1") && !Core.CheckPin("0:AAAAAAAAAAA=:AA==", "1"), "깨진 값은 열리지 않음");
            string d = TempDir();
            File.WriteAllText(Path.Combine(d, "settings.json"), "{broken");
            Check((bool)Core.LoadSettings(Path.Combine(d, "settings.json"))["permissions_reset"] && (bool)Core.LoadSettings(Path.Combine(d, "none.json"))["permissions_reset"], "설정을 못 읽었을 때 사이트 권한을 지우지 않음");
            File.WriteAllText(Path.Combine(d, "settings.json"), Core.Js.Serialize(new Dictionary<string, object> { { "lock_pin", h }, { "lock_minutes", "7" } }));
            using (var f = new MainForm(d))
            {
                Check((string)f.Settings["lock_pin"] == h && (string)f.Settings["lock_minutes"] == "5", "설정 읽기, 없는 시간은 기본값");
                f.Lock("시험");
                Check(!f.HasShortcut(Keys.Control | Keys.T) && !f.HasShortcut(Keys.Control | Keys.H) && !f.HasShortcut(Keys.F5), "잠긴 동안 단축키 막음");
            }
            Directory.Delete(d, true);
        }

        static void Paste()
        {
            Func<string, string> f = s => string.Join(",", Core.FindSensitive(s, new[] { "프로젝트K", "" }));
            Check(f("번호 900101-1234567 입니다") == "주민등록번호" && f("9001011234568") == "주민등록번호" && f("9001015234561") == "주민등록번호" && f("2011013234567") == "주민등록번호" && f("900101 - 5234567") == "주민등록번호", "주민등록번호");
            Check(f("900101\t1234568") == "주민등록번호" && f("1\t900101\r\n1234568") == "주민등록번호" && f("９００１０１－１２３４５６７") == "주민등록번호"
                && f("1.900101-1234567") == "주민등록번호" && f("1.9001011234568") == "주민등록번호" && f("1801011234567 9001011234568") == "주민등록번호", "나뉜 칸·전각·목록 번호 뒤의 주민등록번호");
            Check(f("1801011234567") == "" && f("8801043014816") == "" && f("900101\t1234567") == "" && f("0.9001011234567") == "" && f("260115\t3500000\r\n260116\t4200000") == "" && f("260115.3500000") == "" && f("1.4111111111111111") == "", "시각·바코드·실수·날짜와 금액 표는 아님");
            Check(Core.HtmlHasText("") && Core.HtmlHasText("SourceURL:x\n<!--StartFragment--><b>가</b><!--EndFragment-->")
                && !Core.HtmlHasText("SourceURL:x\n<html><!--StartFragment--><img src=\"a\">&nbsp;<!--EndFragment--></html>"), "서식으로만 된 글");
            Check(f("901301-1234567") == "" && f("900101-9234567") == "" && f("1900101-1234567") == "" && f("900101-12345678") == "" && f("900101-1******") == "", "주민등록번호가 아닌 것");
            Check(f("4111 1111 1111 1111 12/27") == "카드번호" && f("2027 4111-1111-1111-1111") == "카드번호" && f("2027 4111 1111 1111 1111") == "카드번호"
                && f("378282246310005") == "카드번호" && f("3782 822463 10005") == "카드번호" && f("4111\u00a01111\u00a01111\u00a01111") == "카드번호", "카드번호");
            Check(f("4111 1111 1111 1112") == "" && f("41111111111111111") == "" && f("010-1234-5678") == "" && f("1735689600000") == "", "카드번호가 아닌 것");
            Check(f("이것은 프로젝트k 자료") == "지정 단어" && f("보통 글") == "", "지정 단어 (대소문자 무시, 빈 단어 무시)");
            Func<string, bool> ai = u => Core.IsAiSite(u, new[] { "my.example.com", "" });
            Check(ai("https://chatgpt.com/c/1") && ai("https://www.perplexity.ai/") && ai("https://CLAUDE.ai./new") && ai("https://a.my.example.com/")
                && !ai("https://notclaude.ai/") && !ai("https://claude.ai.evil.com/") && !ai("https://www.google.com/") && !ai("https://example.com/") && !ai("about:blank") && !ai(""), "AI 사이트 구분");
            Check(Core.SiteName("https://www.Example.com:8080/chat?q=1") == "example.com" && Core.SiteName("192.168.0.5:3000") == "192.168.0.5" && Core.SiteName("localhost:3000") == "localhost" && Core.SiteName("http://ai-server:3000") == "ai-server" && Core.SiteName("ai-server") == "" && Core.SiteName("http://") == ""
                && Core.IsAiSite("http://[::1]:3000/a", new[] { Core.SiteName("http://[::1]:3000") }) && Core.SiteName("한글.com") == "xn--bj0bj06e.com"
                && Core.SiteName("뤼튼") == "" && Core.SiteName("my ai.com") == "" && Core.SiteName("*.a.com") == "" && Core.SiteName("") == "" && Core.SiteName("a..com") == "", "설정에 적은 사이트 이름");
        }

        static void Http()
        {
            Check(new[] { "http://localhost/", "http://127.0.0.1:8080/", "http://10.1.2.3/", "http://172.16.0.1/", "http://172.31.9.9/", "http://192.168.0.1/", "http://169.254.1.1/", "http://100.100.1.1/", "http://nas/", "http://Dubit-NAS:5000/",
                "http://printer.local/", "http://a.home.arpa/", "http://[::1]/", "http://[fd00::1]/", "http://[fe80::1]/", "http://[::ffff:192.168.0.1]/", "http://3232235521/" }.All(u => Core.PlainHttpHost(u) == ""), "내부망 주소는 묻지 않음");
            Check(new[] { "http://example.com/", "HTTP://Example.com/", "http://172.15.0.1/", "http://172.32.0.1/", "http://192.169.0.1/", "http://11.0.0.1/", "http://100.128.0.1/", "http://8.8.8.8/", "http://local.example.com/", "http://notlocal.com/",
                "http://[2001:db8::1]/", "http://[::ffff:8.8.8.8]/", "http://192.168.0.1.evil.com/", "http://nas@evil.com/", "http://a!b.evil.com/", "http://evil.com/" + new string('a', 70000) }.All(u => Core.PlainHttpHost(u) != ""), "밖의 http 주소는 물음");
            Check(Core.PlainHttpHost("https://example.com/") == "" && Core.PlainHttpHost("about:blank") == "" && Core.PlainHttpHost("") == "" && Core.PlainHttpHost("http://Example.com./") == "example.com"
                && Core.PlainHttpHost("http://www.naver.com@a!b.evil.com/") == "a!b.evil.com" && Core.PlainHttpHost("http://" + new string('a', 70000) + "@[2001:db8::1]/") != "", "https 와 웹 주소가 아닌 것");
        }

        static byte[] Zip(params string[] names)
        {
            var ms = new MemoryStream();
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create))
                foreach (string n in names)
                    using (var w = new StreamWriter(z.CreateEntry(n).Open())) w.Write("new");
            return ms.ToArray();
        }

        static void Update()
        {
            string d = TempDir(), stage = Path.Combine(d, "stage");
            Func<string, string> read = n => File.ReadAllText(Path.Combine(d, n));
            Func<byte[], bool> refused = z => { try { Updater.Unpack(z, stage, "a.exe"); return false; } catch (InvalidDataException) { return true; } };
            byte[] good = Zip("YD_Browser\\YD_Browser.exe", "YD_Browser\\A.dll", "YD_Browser/B.dll");
            string sha;
            using (var h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(good)).Replace("-", "");
            Check(Updater.Verified(good, sha + "  x.zip\r\n") && !Updater.Verified(new byte[1], sha) && !Updater.Verified(good, ""), "SHA256 대조");
            Check(refused(Zip("YD_Browser/YD_Browser.exe", "YD_Browser/../x.exe")) && refused(Zip("YD_Browser/YD_Browser.exe", "YD_Browser/settings.json"))
                && refused(Zip("YD_Browser/A.dll")), "구성이 다른 zip 은 거부");
            var rel = (Dictionary<string, object>)Core.Js.DeserializeObject("{\"assets\":[{\"name\":\"YD_Browser_v9.1.zip\",\"browser_download_url\":\"u1\"},{\"name\":\"YD_Browser_v9.1.zip.sha256\",\"browser_download_url\":\"u2\"}]}");
            Check(Updater.AssetUrls(rel, "v9.1").SequenceEqual(new[] { "u1", "u2" }) && Updater.AssetUrls(rel, "v9.2") == null, "릴리스 파일 찾기");

            foreach (string n in new[] { "a.exe", "A.dll", "settings.json" }) File.WriteAllText(Path.Combine(d, n), "old");
            Updater.Unpack(good, stage, "a.exe");
            using (new FileStream(Path.Combine(d, "a.exe"), FileMode.Open, FileAccess.Read, FileShare.None))   // exe 가 마지막이라 DLL 은 이미 바뀐 상태에서 실패
            {
                bool threw = false;
                try { Updater.Swap(stage, d, "a.exe"); } catch (IOException) { threw = true; }
                Check(threw && read("A.dll") == "old" && !File.Exists(Path.Combine(d, "B.dll")), "실패하면 옛 파일로 되돌림");
            }
            Updater.Unpack(good, stage, "a.exe");
            File.Delete(Path.Combine(stage, "a.exe"));
            bool missing = false;
            try { Updater.Swap(stage, d, "a.exe"); } catch (FileNotFoundException) { missing = true; }
            Check(missing && read("A.dll") == "old", "새 exe 가 없어졌으면 아무것도 바꾸지 않음");
            File.Move(Path.Combine(d, "A.dll"), Path.Combine(d, "A.dll.yd_old"));   // DLL 만 바꾸고 꺼진 상태
            File.WriteAllText(Path.Combine(d, "A.dll"), "new");
            Updater.Recover(d);
            Check(read("A.dll") == "old" && !File.Exists(Path.Combine(d, "A.dll.yd_old")), "교체하다 꺼지면 다음 시작 때 되돌림");
            Updater.Unpack(good, stage, "a.exe");
            Updater.Swap(stage, d, "a.exe");
            Updater.Recover(d);   // 다 바꾼 뒤에는 되돌리지 않는다
            Check(read("a.exe") == "new" && read("A.dll") == "new" && read("B.dll") == "new" && read("a.exe.yd_old") == "old" && read("settings.json") == "old", "교체, 개인 데이터는 그대로");
            File.SetAttributes(Path.Combine(d, "a.exe.yd_old"), FileAttributes.ReadOnly);
            Updater.Unpack(good, stage, "a.exe");
            Updater.Swap(stage, d, "a.exe");
            Check(read("a.exe.yd_old") == "new", "읽기 전용 옛 파일이 남아 있어도 교체");
            File.WriteAllText(Path.Combine(d, "A.dll.yd_old"), "old");
            Updater.Restore(d);
            Check(read("a.exe") == "new" && read("A.dll") == "old" && Directory.GetFiles(d, "*.yd_old").Length == 0, "새 버전이 안 켜지면 모두 되돌림");
            Directory.Delete(d, true);
        }

        static void Tabs()
        {
            string d = TempDir(), p = Path.Combine(d, "browser_data.json");
            Func<object> saved = () => { object v; ((Dictionary<string, object>)Core.LoadStore(p)["session"]).TryGetValue("tabs", out v); return v; };
            using (var f = new MainForm(d))
            {
                f.TabList.Add(new Tab { Pending = "https://a.com/" });
                f.SaveTabs();
                Check(((object[])saved()).SequenceEqual(new object[] { "https://a.com/" }), "열린 탭 저장");
                f.TabList.Add(new Tab(true) { Pending = "https://secret.com/" });
                f.SaveTabs();
                Check(((object[])saved()).SequenceEqual(new object[] { "https://a.com/" }), "시크릿 탭은 저장하지 않음");
                f.TabList.Insert(0, new Tab { Pending = "https://pin.com/", Pinned = true });
                f.SaveTabs();
                Check(((object[])saved()).SequenceEqual(new object[] { "https://pin.com/", "https://a.com/" }) && ((Dictionary<string, object>)Core.LoadStore(p)["session"])["pinned"].Equals(1), "고정 탭 수 저장");
                f.Settings["save_history"] = false;
                f.SaveTabs();
                Check(saved() == null, "기록 저장을 끄면 탭도 저장하지 않음");
                f.Settings["save_history"] = true;
                using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read)) f.SaveTabs();
                bool kept = saved() == null;
                f.SaveTabs();
                Check(kept && saved() != null, "저장에 실패한 탭은 다음에 다시 저장");
            }
            Directory.Delete(d, true);
        }

        static void Bookmarks()
        {
            string html = "<!DOCTYPE NETSCAPE-Bookmark-file-1>\n<TITLE>Bookmarks</TITLE>\n<H1>Bookmarks</H1>\n<DL><p>\n" +
                "  <DT><H3 ADD_DATE=\"1\" PERSONAL_TOOLBAR_FOLDER=\"true\">북마크바</H3>\n  <DL><p>\n" +
                "    <DT><A HREF=\"https://a.com/?x=1&amp;y=2\" ADD_DATE=\"1\" ICON=\"data:image/png;base64,AA==\">가 &lt;나&gt; &amp; 다</A>\n" +
                "    <DT><H3>일</H3>\n    <DL><p>\n      <DT><A HREF=\"https://b.com/\"></A>\n      <DT><H3>자료</H3>\n      <DL><p>\n        <DT><A HREF=\"http://c.com/\">C</A>\n      </DL><p>\n" +
                "      <DT><A HREF=\"https://d.com/\">D</A>\n    </DL><p>\n    <DT><A HREF=\"javascript:if(1>0)alert('x')\">스크립트</A>\n    <DT><A HREF=\"chrome://settings/\">설정</A>\n  </DL><p>\n" +
                "  <dt><a href=\"https://e.com/\">E</a>\n</DL><p>\n";
            var l = Core.ParseBookmarks(html);
            Check(string.Join("|", l.Select(b => b["folder"] + ">" + b["title"] + ">" + b["url"])) ==
                ">가 <나> & 다>https://a.com/?x=1&y=2|일>https://b.com/>https://b.com/|일/자료>C>http://c.com/|일>D>https://d.com/|>E>https://e.com/", "크롬 형식 읽기 (폴더·글자·뺄 주소)");
            Check(Core.ParseBookmarks("").Count == 0 && Core.ParseBookmarks("<html><body><a href='x'>그냥 웹 문서</a></DL></DL>").Count == 0, "북마크 파일이 아닌 것");
            Check(Core.ParseBookmarks("<A " + new string('"', 200001) + new string('<', 200000)).Count == 0, "깨진 파일에서 멈추지 않음");
            Check(Core.HasWords("2027-01-01  네이버 지도  https://map.naver.com", "지도 NAVER") && !Core.HasWords("네이버 지도", "지도 구글") && Core.HasWords("x", " "), "목록에서 찾기");
        }

        static void Backup()
        {
            var data = new Dictionary<string, object> { { "bookmarks", new[] { Core.Bookmark("한글", "https://secret.example.com/", "일") } } };
            byte[] file = Core.SealBackup(data, "비밀번호12345");
            Check(Core.IsBackup(file) && !Encoding.UTF8.GetString(file).Contains("secret.example.com"), "백업에 주소가 보이지 않음");
            var back = Core.OpenBackup(file, "비밀번호12345");
            Check(back != null && Core.Js.Serialize(back) == Core.Js.Serialize(data), "비밀번호로 다시 열기");
            Check(Core.OpenBackup(file, "비밀번호12346") == null, "비밀번호가 다르면 열리지 않음");
            bool refused = true;
            foreach (int at in new[] { 6, 22, 40, file.Length - 1 })   // 소금, IV, 내용, 검사 값
            {
                var bad = (byte[])file.Clone();
                bad[at] ^= 1;
                refused &= Core.OpenBackup(bad, "비밀번호12345") == null;
            }
            Check(refused && !Core.IsBackup(new byte[0]) && !Core.IsBackup(Encoding.ASCII.GetBytes("YDBK1")) && !Core.IsBackup(new byte[200]), "바뀌거나 깨진 파일은 열리지 않음");
            var s = Core.DefaultSettings();
            Check(Core.NotInBackup.All(s.ContainsKey), "백업에서 빼는 설정 이름");
            Core.MergeSettings(s, new Dictionary<string, object> { { "theme", "pink" }, { "home_url", "javascript:alert(1)" }, { "downloads", false }, { "save_history", "no" }, { "unknown", 1 } });
            Check((string)s["theme"] == "auto" && (string)s["home_url"] == "https://www.google.com" && !(bool)s["downloads"] && (bool)s["save_history"] && !s.ContainsKey("unknown"), "백업 설정의 잘못된 값은 쓰지 않음");
        }

        static void Ads()
        {
            var none = new string[0];
            Check(Core.IsAd("https://news.com/a", "https://x.doubleclick.net/i?u=1", none, none) && Core.IsAd("https://news.com/", "https://AD.daum.net/", none, none), "광고 서버");
            Check(!Core.IsAd("https://news.com/", "https://notdoubleclick.net/", none, none) && !Core.IsAd("https://news.com/", "https://cdn.com/?u=https://x.doubleclick.net/", none, none) && !Core.IsAd("", "", none, none), "광고 서버가 아닌 것");
            Check(!Core.IsAd("https://www.news.com/", "https://x.doubleclick.net/", new[] { "news.com" }, none) && Core.IsAd("https://badnews.com/", "https://x.doubleclick.net/", new[] { "news.com" }, none), "사이트 예외");
            Check(!Core.IsAd("https://www.criteo.com/", "https://static.criteo.net/a.js", none, none), "광고 회사 사이트는 그대로");
            var more = new[] { "ads.example.com" };
            Check(Core.IsAd("https://news.com/", "https://x.ads.example.com/", none, more) && !Core.IsAd("https://news.com/", "https://example.com/", none, more) && !Core.IsAd("https://news.com/", "https://x.ads.example.com/", new[] { "news.com" }, more)
                && !Core.IsAd("https://ads.example.com/", "https://ads.example.com/a.js", none, more), "설정에서 더한 광고 주소");
            Check(Core.AdHosts.Distinct().Count() == Core.AdHosts.Length && Core.AdHosts.All(h => h.Contains(".") && h == h.Trim().ToLowerInvariant())
                && new[] { "https://accounts.google.com/", "https://remotedesktop.google.com/", "https://www.gstatic.com/", "https://apis.google.com/", "https://www.naver.com/", "https://www.daum.net/", "https://www.kakao.com/",
                    "https://www.coupang.com/", "https://www.youtube.com/", "https://github.com/" }.All(u => !Core.HostIn(u, Core.AdHosts)), "목록에 일반 사이트가 없음");
        }

        static void Rotate()
        {
            string d = TempDir(), p = Path.Combine(d, "log");
            for (int i = 0; i < 8; i++)
            {
                File.AppendAllText(p, new string('y', 60));
                Core.RotateLog(p, 100, 3);
            }
            var names = new HashSet<string>(Directory.GetFiles(d).Select(Path.GetFileName));
            Check(names.Contains("log.1") && names.Contains("log.2") && names.Contains("log.3") && !names.Contains("log.4"), "지난 파일은 3개까지만");
            using (new FileStream(p + ".2", FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(!Core.DeleteLogs(p) && Directory.GetFiles(d).Length == 1, "잠긴 로그는 못 지웠다고 알림");
            Check(Core.DeleteLogs(p) && Directory.GetFiles(d).Length == 0 && Core.DeleteLogs(p), "지난 로그까지 모두 삭제");
            Directory.Delete(d, true);
        }

        static void ProcessScan()
        {
            Check(Core.RunningProcessNames().Count > 5, "프로세스 목록");
            Check(Core.FindCaptureTools() != null && Core.CaptureLabels.Contains("Chrome 원격 데스크톱") && Core.CaptureLabels.Distinct().Count() == Core.CaptureLabels.Length, "감지 목록");
        }

        static void Engine()
        {
            string v = null;
            try { v = CoreWebView2Environment.GetAvailableBrowserVersionString(); } catch (Exception) { }
            Check(!string.IsNullOrEmpty(v), "WebView2 런타임 " + v);
        }

        static void Window()
        {
            Check(Native.FreshF11(true, 1000) && !Native.FreshF11(true, 1500) && !Native.FreshF11(true, 1530) && !Native.FreshF11(false, 1600)
                && Native.FreshF11(true, 1700) && Native.FreshF11(true, 4000) && !Native.FreshF11(false, 4100), "F11 길게 눌러도 한 번만");
            int bar = SystemInformation.VerticalScrollBarWidth, hbar = SystemInformation.HorizontalScrollBarHeight;
            Check(SettingsDialog.FitBody(new Size(900, 500), new Size(1000, 600)) == new Size(900, 500) && SettingsDialog.FitBody(new Size(900, 700), new Size(1000, 600)) == new Size(900 + bar, 600)
                && SettingsDialog.FitBody(new Size(1100, 500), new Size(1000, 600)) == new Size(1000, 500 + hbar) && SettingsDialog.FitBody(new Size(1000, 700), new Size(1000, 600)) == new Size(1000, 600), "설정 창은 화면 안에");
            var times = new List<double>();
            Check(!MainForm.TooManyCrashes(times, 1) && !MainForm.TooManyCrashes(times, 2) && !MainForm.TooManyCrashes(times, 3) && MainForm.TooManyCrashes(times, 4)
                && !MainForm.TooManyCrashes(times, 100), "계속 멈추면 다시 열기 중단");
            Check(Program.MutexName("C:\\A") == Program.MutexName("c:\\a\\") && Program.MutexName("C:\\A") != Program.MutexName("C:\\B"), "중복 실행은 폴더별로 구분");
            using (var f = new MainForm())
            {
                var h = f.Handle;
                Check(f.HasShortcut(Keys.Control | Keys.T) && f.HasShortcut(Keys.Control | Keys.Shift | Keys.T) && f.HasShortcut(Keys.F5)
                    && f.HasShortcut(Keys.Control | Keys.D9) && f.HasShortcut(Keys.Alt | Keys.Left), "단축키 연결");
                Check(f.HasShortcut(Keys.Control | Keys.S) && f.HasShortcut(Keys.Control | Keys.P) && f.HasShortcut(Keys.Control | Keys.U)
                    && f.HasShortcut(Keys.Control | Keys.J), "저장·인쇄·소스 보기·다운로드 목록");
                Check(f.HasShortcut(Keys.Control | Keys.Shift | Keys.N) && f.HasShortcut(Keys.Control | Keys.Alt | Keys.L), "시크릿 탭·화면 잠금");
                Check(f.HasShortcut(Keys.Control | Keys.Shift | Keys.A), "열린 탭 찾기");
                uint a;
                Check(Native.ProtectWindow(h) != null && GetWindowDisplayAffinity(h, out a) && a != 0, "캡처 방지 적용");
                Native.ProtectOn = false;
                Check(Native.ProtectWindow(h) != null && GetWindowDisplayAffinity(h, out a) && a == 0, "캡처 방지 끄기");
                Native.ProtectOn = true;
                Check(Native.ProtectWindow(h) != null && GetWindowDisplayAffinity(h, out a) && a != 0, "캡처 방지 다시 켜기");
            }
            // 메시지 상자는 Windows 가 만드는 창이라 GuardBoxes 가 걸어 준다
            uint box = 0;
            bool shown = false;
            using (var t = new System.Windows.Forms.Timer { Interval = 50 })
            {
                t.Tick += (s, e) =>
                {
                    var b = FindWindowW("#32770", "안길 자체 시험");
                    if (b == IntPtr.Zero) return;
                    shown = GetWindowDisplayAffinity(b, out box);
                    Native.CancelMessageBoxes();
                };
                t.Start();
                MessageBox.Show("저절로 닫힙니다.", "안길 자체 시험", MessageBoxButtons.YesNo);
            }
            Check(shown && box != 0, "메시지 상자에도 캡처 방지");
        }
    }
}
