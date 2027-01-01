// 화면과 무관한 부분: 설정, 주소창 입력 해석, 암호화 저장, 녹화·원격 프로그램 감지, 로그 파일

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace YDBrowser
{
    static class Core
    {
        public const int MaxHistory = 1000;          // 방문 기록 최대 보관 개수 (넘으면 오래된 것부터 삭제)
        public const int MaxTabs = 20;               // 동시에 열 수 있는 탭 수
        public const int BookmarkBarMax = 10;        // 북마크바에 보여줄 북마크 수 (나머지는 » 버튼)
        public const int FolderMenuMax = 30;         // 폴더 메뉴에 보여줄 북마크 수 (수백 개면 메뉴를 여는 데 수십 초 걸린다, 나머지는 목록 창)
        public const int ClosedTabsMax = 10;         // '닫은 탭 다시 열기'로 기억할 탭 수
        public const int SuggestHistoryMax = 300;    // 주소창 추천에 쓸 최근 방문 기록 수
        public const long LogMaxBytes = 1000000;     // 보안 로그가 이 크기를 넘으면 새 파일로 교체
        public const int LogKeep = 3;                // 보관할 지난 로그 파일 개수
        public const int CaptureCheckMs = 5000;      // 녹화·원격 프로그램 확인 주기

        public static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        // ---------------------------------------------------------------- 설정
        public static readonly Dictionary<string, string[]> SearchEngines = new Dictionary<string, string[]>
        {
            { "google", new[] { "구글", "https://www.google.com/search?q=" } },
            { "naver", new[] { "네이버", "https://search.naver.com/search.naver?query=" } },
            { "bing", new[] { "빙", "https://www.bing.com/search?q=" } },
            { "duckduckgo", new[] { "덕덕고", "https://duckduckgo.com/?q=" } },
        };
        public static readonly Dictionary<string, string> CaptureActions = new Dictionary<string, string>
        {
            { "off", "확인 안 함" }, { "warn", "경고만" }, { "block", "화면 가리기" },
        };
        public static readonly Dictionary<string, string> StartModes = new Dictionary<string, string>
        {
            { "home", "시작 페이지" }, { "last", "마지막 탭 복원" },
        };
        public static readonly Dictionary<string, string> TrackingLevels = new Dictionary<string, string>
        {
            { "none", "끔" }, { "basic", "기본" }, { "balanced", "균형 (권장)" }, { "strict", "엄격 (안 되는 사이트가 생길 수 있음)" },
        };
        // 키는 분
        public static readonly Dictionary<string, string> LockTimes = new Dictionary<string, string>
        {
            { "0", "자동으로 잠그지 않음" }, { "1", "1분" }, { "5", "5분" }, { "10", "10분" }, { "30", "30분" },
        };

        public static readonly Dictionary<string, string> SleepTimes = new Dictionary<string, string>
        {
            { "0", "재우지 않음" }, { "30", "30분" }, { "60", "1시간" }, { "120", "2시간" },
        };

        public static Dictionary<string, object> DefaultSettings()
        {
            return new Dictionary<string, object>
            {
                { "home_url", "https://www.google.com" }, { "search_engine", "google" }, { "start_mode", "home" },
                // downloads: v2.2 까지의 allow_downloads(기본 false 가 저장돼 있음)를 이어받지 않으려고 이름을 바꿨다
                { "downloads", true }, { "permissions_reset", false }, { "save_history", true }, { "capture_tool_action", "warn" },
                { "blur_on_inactive", false }, { "show_bookmark_bar", true }, { "check_updates", true },
                { "last_update_check", "" }, { "capture_tool_allow", new object[0] },   // 감지해도 알리지 않을 프로그램 이름들
                { "tracking_prevention", "balanced" }, { "lock_pin", "" }, { "lock_minutes", "5" },   // lock_pin: HashPin 결과, 빈 글자면 잠금 안 씀
                { "paste_warning", true }, { "paste_words", new object[0] }, { "tab_sleep_minutes", "60" },
            };
        }

        // 설정 파일(파이썬판과 같은 settings.json)을 읽는다. 종류가 맞지 않는 값은 기본값을 쓴다.
        // onLocked: 파일이 있는데 잠겨서 못 읽었을 때 (기본값으로 덮어쓰지 않게 알려 준다)
        public static Dictionary<string, object> LoadSettings(string path, Action onLocked = null)
        {
            var s = DefaultSettings();
            bool read = false;
            try
            {
                var data = Js.DeserializeObject(Retry(() => File.ReadAllText(path, Encoding.UTF8))) as Dictionary<string, object>;
                read = data != null;
                if (read)
                    foreach (var key in s.Keys.ToList())
                    {
                        object v;
                        if (data.TryGetValue(key, out v) && v != null && v.GetType() == s[key].GetType()) s[key] = v;
                    }
            }
            catch (Exception e)
            {
                if (!(e is IOException || e is ArgumentException || e is InvalidOperationException || e is UnauthorizedAccessException)) throw;
                if (onLocked != null && IsLocked(e)) onLocked();
            }
            // 파일이 없거나 못 읽어 처음 값이 됐을 뿐이면 v2.2 용 권한 정리(InitTab)를 다시 돌리지 않는다 (직접 '차단'한 사이트까지 지워진다)
            if (!read) s["permissions_reset"] = true;
            if (!SearchEngines.ContainsKey((string)s["search_engine"])) s["search_engine"] = "google";
            if (!CaptureActions.ContainsKey((string)s["capture_tool_action"])) s["capture_tool_action"] = "warn";
            if (!StartModes.ContainsKey((string)s["start_mode"])) s["start_mode"] = "home";
            if (!TrackingLevels.ContainsKey((string)s["tracking_prevention"])) s["tracking_prevention"] = "balanced";
            if (!LockTimes.ContainsKey((string)s["lock_minutes"])) s["lock_minutes"] = "5";
            if (!SleepTimes.ContainsKey((string)s["tab_sleep_minutes"])) s["tab_sleep_minutes"] = "60";
            return s;
        }

        // ---------------------------------------------------------------- 화면 잠금 PIN
        public const int PinMin = 4, PinRounds = 200000;

        // PIN 원문 대신 "반복 횟수:소금:해시" 를 저장한다
        public static string HashPin(string pin)
        {
            var salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            return PinRounds + ":" + Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(Derive(pin, salt, PinRounds));
        }

        static byte[] Derive(string pin, byte[] salt, int rounds)
        {
            using (var k = new Rfc2898DeriveBytes(pin, salt, rounds, HashAlgorithmName.SHA256)) return k.GetBytes(32);
        }

        // 저장된 값이 깨졌으면 맞지 않은 것으로 본다 (잠긴 채로 둔다)
        public static bool CheckPin(string stored, string pin)
        {
            try
            {
                var a = stored.Split(':');
                return Convert.FromBase64String(a[2]).SequenceEqual(Derive(pin, Convert.FromBase64String(a[1]), int.Parse(a[0])));
            }
            catch (Exception e)
            {
                if (e is FormatException || e is ArgumentException || e is IndexOutOfRangeException || e is OverflowException) return false;
                throw;
            }
        }

        // ---------------------------------------------------------------- AI 사이트 붙여넣기 검사
        // shortcut: 목록에 없는 AI 사이트는 검사하지 않음, 요청이 있으면 설정에서 더할 수 있게
        static readonly string[] AiSites =
        {
            "chatgpt.com", "openai.com", "claude.ai", "gemini.google.com", "aistudio.google.com", "notebooklm.google.com",
            "copilot.microsoft.com", "copilot.cloud.microsoft", "m365.cloud.microsoft", "perplexity.ai", "grok.com", "x.ai", "deepseek.com",
            "poe.com", "mistral.ai", "meta.ai", "genspark.ai", "manus.im", "kimi.com", "qwen.ai", "you.com", "character.ai", "wrtn.ai", "clova-x.naver.com",
        };

        public static bool IsAiSite(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
            string host = u.Host.TrimEnd('.').ToLowerInvariant();
            return AiSites.Any(d => host == d || host.EndsWith("." + d));
        }

        // 앞뒤 사이는 하이픈·빈칸, 또는 엑셀의 옆 칸(탭)·줄바꿈
        static readonly Regex JuminRe = new Regex(@"(?<![0-9])[0-9]{2}(0[1-9]|1[0-2])(0[1-9]|[12][0-9]|3[01])(?<gap>[ \u00A0]?[-\u2010-\u2015\u2212]?[ \u00A0]?|\t|\r?\n)[1-8][0-9]{6}(?![0-9])");
        // 소수점 아래로 길게 이어지는 숫자(1.4111111111111111)는 뺀다
        static readonly Regex CardRe = new Regex(@"(?<![0-9])(?!(?<=[0-9]\.)[0-9]{13})([2-69][0-9]{3}([- \u00A0\u2010-\u2015]?)[0-9]{4}\2[0-9]{4}\2[0-9]{4}|3[47][0-9]{2}([- \u00A0\u2010-\u2015]?)[0-9]{6}\3[0-9]{5})(?![0-9])");

        // 붙여 넣을 글에 든 민감한 내용의 종류 (없으면 빈 목록). 찾은 값 자체는 돌려주지 않는다
        public static List<string> FindSensitive(string text, IEnumerable<string> words)
        {
            var found = new List<string>();
            string half = new string(text.Select(c => c >= '\uFF01' && c <= '\uFF5E' ? (char)(c - 0xFEE0) : c).ToArray());   // 전각 숫자·기호를 보통 글자로
            int split = 0, valid = 0;   // 두 칸으로 나뉜 것: 날짜·금액 표도 열에 하나는 검증 숫자가 우연히 맞으므로, 절반 이상 맞아야 주민등록번호로 본다
            bool jumin = false;
            for (var m = JuminRe.Match(half); m.Success && !jumin; m = JuminRe.Match(half, m.Index + 1))
            {
                string gap = m.Groups["gap"].Value;
                var d = m.Value.Where(c => c >= '0' && c <= '9').Select(c => c - '0').ToArray();
                if (gap == "\t" || gap.EndsWith("\n")) { split++; if (JuminCheck(d)) valid++; }
                else jumin = gap != "" || IsJumin(d);   // 하이픈·빈칸으로 나눠 쓴 것은 꼴만 본다
            }
            if (jumin || valid > 0 && valid * 2 >= split) found.Add("주민등록번호");
            for (var m = CardRe.Match(half); m.Success; m = CardRe.Match(half, m.Index + 1))   // 앞의 다른 숫자와 묶여 놓치지 않게 한 글자씩 옮겨 가며
                if (Luhn(m.Value)) { found.Add("카드번호"); break; }
            if (words.Any(w => w != "" && text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) found.Add("지정 단어");
            return found;
        }

        // 붙여 쓴 13자리는 시각(1801011234567)·바코드와 헷갈리므로 생년월일과 검증 숫자까지 본다
        // shortcut: 2020년 10월부터는 번호에 검증 숫자가 없어, 그 뒤에 번호를 바꾼 사람의 것을 하이픈 없이 쓰면 놓칠 수 있다
        static bool IsJumin(int[] d)
        {
            int born = d[0] * 1000 + d[1] * 100 + d[2] * 10 + d[3];   // 년월 네 자리
            if (d[6] == 3 || d[6] == 4 || d[6] >= 7)   // 2000년 뒤에 태어남
            {
                if (born > DateTime.Now.Year % 100 * 100 + DateTime.Now.Month) return false;
                if (born >= 2010) return true;
            }
            return JuminCheck(d);
        }

        static bool JuminCheck(int[] d)
        {
            int sum = 0;
            for (int i = 0; i < 12; i++) sum += d[i] * (i % 8 + 2);
            bool foreign = d[6] >= 5;
            return ((foreign ? 13 : 11) - sum % 11) % 10 == d[12];
        }

        // 클립보드의 HTML 형식에 눈에 보이는 글자가 있는지 (비어 있으면 못 읽은 것이므로 있다고 본다)
        public static bool HtmlHasText(string html)
        {
            string body = html.Substring(Math.Max(0, html.IndexOf("<!--StartFragment", StringComparison.Ordinal)));   // 앞의 머리말·주소는 빼고
            return html == "" || !string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(Regex.Replace(body, "<[^<>]*>", "")));
        }

        // 카드번호 끝자리 검증
        static bool Luhn(string s)
        {
            int sum = 0, n = 0;
            foreach (char c in s.Reverse())
            {
                if (c < '0' || c > '9') continue;
                int d = c - '0';
                if (n++ % 2 == 1 && (d *= 2) > 9) d -= 9;
                sum += d;
            }
            return sum % 10 == 0;
        }

        public static void SaveSettings(string path, Dictionary<string, object> s)
        {
            WriteReplace(path, new UTF8Encoding(false).GetBytes(Js.Serialize(s)));
        }

        // 파일은 있는데 지금 읽을 수 없는 것인지 (백신·동기화 프로그램이 잡고 있음, 권한 없음) — 깨진 파일과 구분
        public static bool IsLocked(Exception e)
        {
            return e is UnauthorizedAccessException || (e is IOException && !(e is FileNotFoundException || e is DirectoryNotFoundException));
        }

        // 잠깐 잠긴 파일은 1초까지 다시 읽어 본다
        public static T Retry<T>(Func<T> read)
        {
            for (int i = 0; ; i++)
            {
                try { return read(); }
                catch (Exception e) { if (i >= 5 || !IsLocked(e)) throw; }
                System.Threading.Thread.Sleep(200);
            }
        }

        // 임시 파일에 쓴 뒤 교체 → 쓰는 도중 종료돼도 원본이 깨지지 않음
        public static void WriteReplace(string path, byte[] bytes)
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        // ---------------------------------------------------------------- 주소창 입력 해석
        // 도메인(또는 localhost, IPv4) + 선택적 포트/경로
        static readonly Regex UrlRe = new Regex(@"^(localhost|(\d{1,3}\.){3}\d{1,3}|([\w-]+\.)+[^\W\d_]{2,})(:\d+)?([/?#].*)?$", RegexOptions.IgnoreCase);
        static readonly Regex LocalRe = new Regex(@"^(localhost|(\d{1,3}\.){3}\d{1,3})(:\d+)?([/?#]|$)", RegexOptions.IgnoreCase);
        static readonly Regex SchemeRe = new Regex(@"^(https?|file)://", RegexOptions.IgnoreCase);

        public static bool HasScheme(string text) { return SchemeRe.IsMatch(text); }

        // 주소창 입력을 이동할 URL로 바꾼다. 주소가 아니면 검색 주소를 돌려준다.
        public static string ResolveInput(string text, string engine = "google")
        {
            text = text.Trim();
            if (HasScheme(text)) return text;
            if (!text.Contains(' ') && UrlRe.IsMatch(text))
                return (LocalRe.IsMatch(text) ? "http://" : "https://") + text;   // 내 컴퓨터/내부망 주소는 보통 https 인증서가 없음
            string[] e;
            if (!SearchEngines.TryGetValue(engine, out e)) e = SearchEngines["google"];
            return e[1] + QuotePlus(text);
        }

        // 파이썬 urllib.parse.quote_plus 와 같은 결과 (UTF-8, 공백은 +)
        public static string QuotePlus(string s)
        {
            var sb = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(s))
            {
                char c = (char)b;
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-' || c == '~') sb.Append(c);
                else if (c == ' ') sb.Append('+');
                else sb.Append('%').Append(b.ToString("X2"));
            }
            return sb.ToString();
        }

        // 'v1.10' > '1.9' 처럼 숫자 단위로 비교
        public static bool IsNewer(string candidate, string current)
        {
            Func<string, int[]> t = v => Regex.Matches(v ?? "", "[0-9]+").Cast<Match>().Select(m => int.Parse(m.Value)).ToArray();
            int[] a = t(candidate), b = t(current);
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                int x = i < a.Length ? a[i] : 0, y = i < b.Length ? b[i] : 0;
                if (x != y) return x > y;
            }
            return false;
        }

        public const string RemoteDesktopOrigin = "https://remotedesktop.google.com";

        // Chrome 원격 데스크톱 웹 주소인지 (클립보드 허용·단축키 전달은 여기에만)
        public static bool IsRemoteDesktop(string url)
        {
            Uri u;
            return Uri.TryCreate(url, UriKind.Absolute, out u) && u.GetLeftPart(UriPartial.Authority) == RemoteDesktopOrigin;
        }

        // 주소 앞에 보여줄 연결 상태 표시: (아이콘, 설명)
        public static string[] SecurityIcon(string url)
        {
            string lower = (url ?? "").ToLowerInvariant();
            if (lower.StartsWith("https://")) return new[] { "🔒", "암호화된 연결(https)입니다." };
            if (lower.StartsWith("http://")) return new[] { "⚠️", "암호화되지 않은 연결(http)입니다. 비밀번호나 개인정보를 입력하지 마세요." };
            return new[] { "", "" };
        }

        // ---------------------------------------------------------------- 북마크
        public static string Shorten(string s, int max) { return s.Length <= max ? s : s.Substring(0, max - 1) + "…"; }

        // 빈칸으로 나눈 낱말이 모두 들어 있는지
        public static bool HasWords(string text, string words)
        {
            return words.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).All(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static Dictionary<string, object> Bookmark(string title, string url, string folder)
        {
            return new Dictionary<string, object> { { "title", title }, { "url", url }, { "folder", folder } };
        }

        const string TagRest = @"(?>(?:""[^""]*""|[^"">])*)>";   // 따옴표 안의 > 는 태그 끝이 아니다
        static readonly Regex BookmarkRe = new Regex(@"<H3(?<h3>" + TagRest + @")(?<folder>.*?)</H3>|<A\s(?<a>" + TagRest + @")(?<title>.*?)</A>|<(?<end>/?)DL\b", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        static readonly Regex HrefRe = new Regex(@"\bHREF=""([^""]*)""", RegexOptions.IgnoreCase);

        // 크롬·엣지·파이어폭스·웨일이 내보내는 북마크 HTML. 겹친 폴더는 "위/아래" 이름 하나로, 북마크바 폴더의 것은 폴더 없이
        public static List<Dictionary<string, object>> ParseBookmarks(string html)
        {
            var found = new List<Dictionary<string, object>>();
            var path = new Stack<string>();
            string next = "";   // 다음 <DL> 의 폴더
            foreach (Match m in BookmarkRe.Matches(html))
            {
                string here = path.Count > 0 ? path.Peek() : "";
                if (m.Groups["h3"].Success)
                {
                    string name = WebUtility.HtmlDecode(m.Groups["folder"].Value).Trim();
                    next = m.Groups["h3"].Value.IndexOf("PERSONAL_TOOLBAR_FOLDER=\"true\"", StringComparison.OrdinalIgnoreCase) >= 0 ? "" : here == "" ? name : here + "/" + name;
                }
                else if (m.Groups["a"].Success)
                {
                    string url = WebUtility.HtmlDecode(HrefRe.Match(m.Groups["a"].Value).Groups[1].Value).Trim(), title = WebUtility.HtmlDecode(m.Groups["title"].Value).Trim();
                    if (HasScheme(url)) found.Add(Bookmark(title != "" ? title : url, url, here));   // javascript: 북마크나 chrome:// 같은 내부 주소는 뺀다
                }
                else if (m.Groups["end"].Value == "") path.Push(next);
                else if (path.Count > 0) path.Pop();
            }
            return found;
        }

        // ---------------------------------------------------------------- 저장 데이터 암호화 (Windows DPAPI)
        // 현재 Windows 사용자 계정으로만 풀 수 있다. 파이썬판(v1.9 이하)과 같은 형식: "YDB1" + DPAPI(JSON).
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("YDB1");

        // JSON을 암호화해 저장한다. 암호화에 성공하면 true, 못 해서 평문으로 저장했으면 false.
        public static bool DumpStore(string path, object obj)
        {
            byte[] raw = new UTF8Encoding(false).GetBytes(Js.Serialize(obj)), payload;
            bool encrypted = true;
            try { payload = Magic.Concat(ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser)).ToArray(); }
            catch (CryptographicException) { payload = raw; encrypted = false; }
            WriteReplace(path, payload);
            return encrypted;
        }

        // 암호화된 파일과 예전 평문 JSON(v1.5 이하)을 모두 읽는다. 못 읽으면 예외.
        public static Dictionary<string, object> LoadStore(string path)
        {
            byte[] payload = Retry(() => File.ReadAllBytes(path));
            if (payload.Length >= 4 && payload.Take(4).SequenceEqual(Magic))
                payload = ProtectedData.Unprotect(payload.Skip(4).ToArray(), null, DataProtectionScope.CurrentUser);
            string text = Encoding.UTF8.GetString(payload).TrimStart((char)0xFEFF);
            var d = Js.DeserializeObject(text) as Dictionary<string, object>;
            if (d == null) throw new FormatException("저장 파일 형식이 아닙니다");
            return d;
        }

        // ---------------------------------------------------------------- 녹화·원격 프로그램 감지
        public static readonly Dictionary<string, string> CaptureTools = new Dictionary<string, string>
        {
            { "obs64.exe", "OBS Studio" }, { "obs32.exe", "OBS Studio" }, { "bandicam.exe", "Bandicam" }, { "sharex.exe", "ShareX" },
            { "greenshot.exe", "Greenshot" }, { "lightshot.exe", "Lightshot" }, { "gyazo.exe", "Gyazo" }, { "snagit32.exe", "Snagit" },
            { "snagiteditor.exe", "Snagit" }, { "camtasia.exe", "Camtasia" }, { "camrecorder.exe", "Camtasia" },
            { "anydesk.exe", "AnyDesk" }, { "teamviewer.exe", "TeamViewer" }, { "teamviewer_service.exe", "TeamViewer" },
            { "rustdesk.exe", "RustDesk" }, { "parsecd.exe", "Parsec" }, { "vncviewer.exe", "VNC" }, { "tvnserver.exe", "VNC" },
            { "winvnc.exe", "VNC" }, { "remoting_host.exe", "Chrome 원격 데스크톱" },
        };
        const string RemoteSession = "원격 데스크톱 세션";

        // 설정의 감지 예외 목록에 보여 줄 이름 전부
        public static string[] CaptureLabels { get { return CaptureTools.Values.Distinct().Concat(new[] { RemoteSession }).ToArray(); } }

        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

        public static HashSet<string> RunningProcessNames()
        {
            var names = new HashSet<string>();
            foreach (var p in Process.GetProcesses())
                using (p) names.Add((p.ProcessName + ".exe").ToLowerInvariant());
            return names;
        }

        // 실행 중인 화면 녹화·캡처·원격 제어 프로그램 이름 목록 (정렬, 중복 없음)
        public static List<string> FindCaptureTools()
        {
            var found = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var n in RunningProcessNames())
                {
                    string label;
                    if (CaptureTools.TryGetValue(n, out label)) found.Add(label);
                }
                if (GetSystemMetrics(0x1000) != 0) found.Add(RemoteSession);   // SM_REMOTESESSION
            }
            catch (Exception) { return new List<string>(); }   // 감지 실패는 감지 안 된 것으로 (파이썬판과 같음)
            return found.ToList();
        }

        // ---------------------------------------------------------------- 로그 파일 관리
        // 로그가 너무 커지면 security.log.1, .2 ... 로 넘기고 오래된 것은 지운다.
        public static void RotateLog(string path, long maxBytes = LogMaxBytes, int keep = LogKeep)
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length < maxBytes) return;
                string oldest = path + "." + keep;
                if (File.Exists(oldest)) File.Delete(oldest);
                for (int i = keep - 1; i > 0; i--)
                {
                    string src = path + "." + i;
                    if (File.Exists(src)) File.Move(src, path + "." + (i + 1));
                }
                File.Move(path, path + ".1");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static string Now() { return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"); }

        // 처리되지 않은 오류를 error.log 에 남긴다
        public static void LogError(Exception e)
        {
            try { File.AppendAllText(Path.Combine(App.BaseDir, "error.log"), "[" + Now() + "] v" + App.Version + "\n" + e + "\n\n", Encoding.UTF8); }
            catch (Exception) { }
        }
    }
}
