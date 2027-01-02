// 자동 업데이트 — GitHub 최신 릴리스의 zip 을 받아 SHA256 이 맞을 때만 교체한다. (Key_Macro 와 같은 방식, 파일이 여러 개인 점만 다름)
// 순서: 내려받기·검증·풀기(Prepare, 창이 떠 있는 동안) → 창 닫기 → 옛 파일 이름 바꾸고 새 파일 넣기(Swap) → 다시 실행 → 옛 파일 정리(Cleanup)
// 실행 중인 exe·DLL 은 지울 수는 없어도 이름은 바꿀 수 있다.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace YDBrowser
{
    static class Updater
    {
        const string ExeName = "YD_Browser.exe", OldSuffix = ".yd_old";
        public static string Api = "https://api.github.com/repos/" + App.Repo + "/releases/latest";   // 시험에서만 바꾼다

        static string StageDir { get { return Path.Combine(App.BaseDir, "update_new"); } }

        static WebClient Client()
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
            var wc = new WebClient { Encoding = Encoding.UTF8 };
            wc.Headers[HttpRequestHeader.UserAgent] = "YD-Browser";
            return wc;
        }

        public static string LatestJson()
        {
            using (var wc = Client())
            {
                wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                return wc.DownloadString(Api);
            }
        }

        // 릴리스에서 zip 과 .sha256 의 주소. 둘 중 하나라도 없으면 null
        public static string[] AssetUrls(Dictionary<string, object> release, string tag)
        {
            object o;
            var urls = new Dictionary<string, string>();
            if (release.TryGetValue("assets", out o) && o is object[])
                foreach (var a in ((object[])o).OfType<Dictionary<string, object>>())
                    if (a.ContainsKey("name") && a.ContainsKey("browser_download_url"))
                        urls[(string)a["name"]] = (string)a["browser_download_url"];
            string zip = "YD_Browser_v" + tag.TrimStart('v', 'V') + ".zip";
            return urls.ContainsKey(zip) && urls.ContainsKey(zip + ".sha256") ? new[] { urls[zip], urls[zip + ".sha256"] } : null;
        }

        public static bool Verified(byte[] data, string shaText)
        {
            string expected = shaText.Trim().Split(' ', '\t', '\r', '\n')[0].ToLowerInvariant();
            if (!Regex.IsMatch(expected, "^[0-9a-f]{64}$")) return false;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant() == expected;
        }

        // 내려받아 검증하고 프로그램 폴더 안 임시 폴더에 풀어 둔다. 여기까지는 쓰던 파일을 건드리지 않는다. 돌려주는 값은 임시 폴더
        public static string Prepare(string[] urls)
        {
            // 폴더 이름에 %20 같은 글자가 있으면 .NET 이 프로그램 위치를 다른 폴더로 알려 준다 → 엉뚱한 곳에 설치하지 않는다
            if (!File.Exists(Application.ExecutablePath)) throw new InvalidOperationException("프로그램 폴더의 위치를 알 수 없습니다. 폴더 이름에 % 가 있으면 빼 주세요.");
            byte[] data;
            string sha;
            using (var wc = Client())
            {
                data = wc.DownloadData(urls[0]);
                sha = Encoding.ASCII.GetString(wc.DownloadData(urls[1]));
            }
            if (!Verified(data, sha)) throw new InvalidDataException("내려받은 파일의 SHA256이 맞지 않아 설치하지 않았습니다.");
            Unpack(data, StageDir, Path.GetFileName(Application.ExecutablePath));
            return StageDir;
        }

        // zip 은 YD_Browser 폴더 바로 아래의 프로그램 파일(exe·dll·txt)만 들어 있어야 한다 → 다른 폴더나 개인 데이터(json·log)를 덮어쓸 수 없다
        public static void Unpack(byte[] zip, string stage, string exeName)
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            Directory.CreateDirectory(stage);
            using (var z = new ZipArchive(new MemoryStream(zip)))
                foreach (var e in z.Entries)
                {
                    var m = Regex.Match(e.FullName, @"^YD_Browser[\\/]([\w.-]+\.(exe|dll|txt))?$");
                    if (!m.Success) throw new InvalidDataException("업데이트 파일의 구성이 예상과 다릅니다: " + e.FullName);
                    string name = m.Groups[1].Value;
                    if (name == "") continue;   // 폴더 항목
                    if (name == ExeName) name = exeName;   // 사용자가 exe 이름을 바꿔 쓰는 경우
                    using (var from = e.Open())
                    using (var to = File.Create(Path.Combine(stage, name)))
                    {
                        from.CopyTo(to);
                        to.Flush(true);   // 옛 파일을 지운 직후 정전돼도 새 파일이 남게 디스크까지 쓴다
                    }
                }
            if (!File.Exists(Path.Combine(stage, exeName))) throw new InvalidDataException("업데이트 파일에 프로그램이 없습니다.");
        }

        static void Move(string from, string to) { Core.Retry(() => { File.Move(from, to); return true; }); }
        static void Delete(string path)
        {
            Core.Retry(() =>
            {
                if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);   // 읽기 전용이면 지울 수 없다
                File.Delete(path);
                return true;
            });
        }

        // 남아 있는 옛 파일. exe 는 항상 마지막 → exe 의 .yd_old 만 없으면 교체나 되돌리기를 하다 만 것 (Recover)
        static IEnumerable<string> OldFiles(string dir)
        {
            return Directory.GetFiles(dir, "*" + OldSuffix).OrderBy(f => f.EndsWith(".exe" + OldSuffix, StringComparison.OrdinalIgnoreCase));
        }

        static string NewName(string old) { return old.Substring(0, old.Length - OldSuffix.Length); }

        // 새 파일로 바꾼다. 하나라도 실패하면 이미 바꾼 것까지 옛 파일로 되돌리고 예외
        public static void Swap(string stage, string dir, string exeName)
        {
            if (!File.Exists(Path.Combine(stage, exeName))) throw new FileNotFoundException("새 프로그램 파일이 없어졌습니다. 백신이 막았을 수 있습니다.");
            foreach (string f in OldFiles(dir)) Delete(f);
            var moved = new List<string>();
            try
            {
                foreach (string name in Directory.GetFiles(stage).Select(Path.GetFileName).OrderBy(n => n == exeName))   // exe 는 마지막
                {
                    string dst = Path.Combine(dir, name);
                    if (File.Exists(dst)) Move(dst, dst + OldSuffix);
                    moved.Add(dst);
                    Move(Path.Combine(stage, name), dst);
                }
            }
            catch (Exception)
            {
                foreach (string dst in Enumerable.Reverse(moved))
                    try
                    {
                        Delete(dst);
                        if (File.Exists(dst + OldSuffix)) Move(dst + OldSuffix, dst);
                    }
                    catch (Exception e) { Core.LogError(e); }   // 나머지 파일은 계속 되돌린다
                throw;
            }
        }

        // 옛 파일을 모두 원래 이름으로 (exe 먼저 → 도중에 꺼져도 다음 시작 때 Recover 가 이어서 한다)
        public static void Restore(string dir)
        {
            foreach (string f in OldFiles(dir).Reverse())
            {
                Delete(NewName(f));
                Move(f, NewName(f));
            }
        }

        // 교체하다 꺼져 옛 파일과 새 파일이 섞였으면 옛 버전으로 되돌린다
        public static void Recover(string dir)
        {
            if (!OldFiles(dir).Any(f => f.EndsWith(".exe" + OldSuffix, StringComparison.OrdinalIgnoreCase))) Restore(dir);
        }

        // 창이 닫힌 뒤: 바꾸고 다시 실행한다. 실패하면 알리고 옛 버전을 다시 실행한다. stage 가 null 이면 바꾸지 않고 다시 실행만
        public static void Finish(string stage, Mutex mutex)
        {
            string exe = Application.ExecutablePath;
            string args = stage == null ? Program.Reopen : "";
            try { if (stage != null) Swap(stage, App.BaseDir, Path.GetFileName(exe)); }
            catch (Exception e)
            {
                Core.LogError(e);
                MessageBox.Show("업데이트하지 못해 이전 버전을 다시 켭니다.\n\n" + e.Message, App.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            mutex.ReleaseMutex();   // 새로 켜지는 쪽이 중복 실행으로 보지 않게
            try
            {
                try { Process.Start(exe, args); }
                catch (Exception e)   // 백신 등이 새 exe 를 막음 → 옛 버전으로
                {
                    Core.LogError(e);
                    Restore(App.BaseDir);
                    Process.Start(exe, args);
                }
            }
            catch (Exception e)
            {
                Core.LogError(e);
                MessageBox.Show("프로그램을 다시 켜지 못했습니다. 직접 실행해 주세요.\n이름 끝이 " + OldSuffix + " 인 파일이 있으면 모두(DLL 포함) 그 글자를 지워 원래 이름으로 바꾸면 이전 버전으로 돌아갑니다.\n\n" + e.Message,
                    App.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 지난 업데이트에서 남은 파일 정리 (옛 프로그램이 끝날 때까지 몇 번 다시 시도). WebView2 DLL 을 읽기 전에 불러야 한다
        public static void Cleanup()
        {
            // 임시 폴더는 여기서 바로 지운다 (뒤로 미루면 새로 내려받는 중인 것을 지울 수 있다)
            try { if (Directory.Exists(StageDir)) Directory.Delete(StageDir, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            try { Recover(App.BaseDir); }
            catch (Exception e) { Core.LogError(e); return; }   // 되돌리지 못했으면 옛 파일을 지우지 않고 다음 시작 때 다시
            Task.Run(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    try
                    {
                        foreach (string f in OldFiles(App.BaseDir))
                            if (File.Exists(NewName(f))) Delete(f);   // 되돌리지 못해 하나만 남은 파일은 지우지 않는다
                        return;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    Thread.Sleep(500);
                }
            });
        }
    }
}
