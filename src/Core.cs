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
        public const int OftenMax = 6, OftenMin = 3; // 새 탭에 보여 줄 '자주 간 사이트' 수와, 적어도 간 횟수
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

        public static readonly Dictionary<string, string> Themes = new Dictionary<string, string>
        {
            { "auto", "Windows 설정 따름" }, { "light", "밝게" }, { "dark", "어둡게" },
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
                { "paste_warning", true }, { "paste_words", new object[0] }, { "ai_sites", new object[0] }, { "tab_sleep_minutes", "60" },
                { "theme", "auto" }, { "adblock", true }, { "adblock_allow", new object[0] }, { "adblock_hosts", new object[0] },
                { "block_pip", true }, { "http_warning", true }, { "file_warning", true },   // adblock_allow: 광고를 막지 않을 사이트들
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
                if (read) MergeSettings(s, data);
            }
            catch (Exception e)
            {
                if (!(e is IOException || e is ArgumentException || e is InvalidOperationException || e is UnauthorizedAccessException)) throw;
                if (onLocked != null && IsLocked(e)) onLocked();
            }
            // 파일이 없거나 못 읽어 처음 값이 됐을 뿐이면 v2.2 용 권한 정리(InitTab)를 다시 돌리지 않는다 (직접 '차단'한 사이트까지 지워진다)
            if (!read) s["permissions_reset"] = true;
            return s;
        }

        // data 의 값으로 설정을 바꾼다. 모르는 이름과 종류가 다른 값은 무시하고, 고를 수 없는 값은 처음 값으로
        public static void MergeSettings(Dictionary<string, object> s, Dictionary<string, object> data)
        {
            foreach (var key in s.Keys.ToList())
            {
                object v;
                if (data.TryGetValue(key, out v) && v != null && v.GetType() == s[key].GetType()) s[key] = v;
            }
            if (!HasScheme((string)s["home_url"]) && (string)s["home_url"] != "about:blank") s["home_url"] = "https://www.google.com";   // 남이 준 백업의 javascript: 같은 주소
            if (!SearchEngines.ContainsKey((string)s["search_engine"])) s["search_engine"] = "google";
            if (!CaptureActions.ContainsKey((string)s["capture_tool_action"])) s["capture_tool_action"] = "warn";
            if (!StartModes.ContainsKey((string)s["start_mode"])) s["start_mode"] = "home";
            if (!TrackingLevels.ContainsKey((string)s["tracking_prevention"])) s["tracking_prevention"] = "balanced";
            if (!LockTimes.ContainsKey((string)s["lock_minutes"])) s["lock_minutes"] = "5";
            if (!SleepTimes.ContainsKey((string)s["tab_sleep_minutes"])) s["tab_sleep_minutes"] = "60";
            if (!Themes.ContainsKey((string)s["theme"])) s["theme"] = "auto";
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

        [DllImport("bcrypt.dll")] static extern int BCryptDeriveKeyPBKDF2(IntPtr prf, byte[] password, int passwordSize, byte[] salt, int saltSize, ulong rounds, byte[] key, int keySize, int flags);

        // PBKDF2-SHA256. 결과는 Rfc2898DeriveBytes 와 같고 다섯 배쯤 빠르다
        static byte[] Derive(string pin, byte[] salt, int rounds)
        {
            byte[] text = Encoding.UTF8.GetBytes(pin), key = new byte[32];
            if (rounds < 1 || BCryptDeriveKeyPBKDF2((IntPtr)0xB1, text, text.Length, salt, salt.Length, (ulong)rounds, key, key.Length, 0) != 0) throw new ArgumentException("PBKDF2");   // 0xB1 = BCRYPT_HMAC_SHA256_ALG_HANDLE
            return key;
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
        static readonly string[] AiSites =
        {
            "chatgpt.com", "openai.com", "claude.ai", "gemini.google.com", "aistudio.google.com", "notebooklm.google.com",
            "copilot.microsoft.com", "copilot.cloud.microsoft", "m365.cloud.microsoft", "perplexity.ai", "grok.com", "x.ai", "deepseek.com",
            "poe.com", "mistral.ai", "meta.ai", "genspark.ai", "manus.im", "kimi.com", "qwen.ai", "you.com", "character.ai", "wrtn.ai", "clova-x.naver.com",
        };

        // more: 설정에서 더한 사이트
        public static bool IsAiSite(string url, IEnumerable<string> more) { return HostIn(url, AiSites) || HostIn(url, more); }

        // 설정에 적은 글에서 사이트 이름만 (https://www.example.com/a → example.com). 주소가 아니면 빈 글자
        public static string SiteName(string text)
        {
            string host = HostOf(HasScheme(text) ? text : "https://" + text);
            try { host = new System.Globalization.IdnMapping().GetAscii(host); }   // 웹 엔진은 한글 주소를 xn-- 꼴로 알려 준다
            catch (ArgumentException) { return ""; }
            if (host.StartsWith("www.")) host = host.Substring(4);
            return host.Contains(".") || host == "localhost" || HasScheme(text) ? host : "";   // 사이트 이름만 적은 것(뤼튼)은 받지 않는다
        }

        // 주소의 호스트가 목록에 있는 것이거나 그 아래 것인지
        public static bool HostIn(string url, IEnumerable<string> domains)
        {
            string host = HostOf(url);
            return host != "" && domains.Any(d => IsUnder(host, d));
        }

        public static bool IsUnder(string host, string domain) { return host == domain || host.EndsWith("." + domain, StringComparison.Ordinal); }

        public const double ZoomMin = 0.25, ZoomMax = 5;

        // 저장 파일의 사이트별 화면 크기. 이상한 값은 버린다
        public static Dictionary<string, double> ReadZooms(object saved)
        {
            return (saved as Dictionary<string, object> ?? new Dictionary<string, object>()).Where(z => z.Value is int || z.Value is decimal || z.Value is double)
                .ToDictionary(z => z.Key, z => Convert.ToDouble(z.Value)).Where(z => z.Value >= ZoomMin && z.Value <= ZoomMax).ToDictionary(z => z.Key, z => z.Value);
        }

        // 웹 주소의 호스트 (소문자, 웹 주소가 아니면 빈 글자)
        public static string HostOf(string url)
        {
            Uri u;
            var site = Regex.Match(url ?? "", "^[a-z]+://[^/?#]*", RegexOptions.IgnoreCase);   // 너무 긴 주소(65,519자)는 .NET 이 읽지 못하므로 앞부분만 본다
            return HasScheme(url ?? "") && Uri.TryCreate(site.Success ? site.Value : url, UriKind.Absolute, out u) ? u.Host.TrimEnd('.').ToLowerInvariant() : "";
        }

        // ---------------------------------------------------------------- 암호화 안 된 사이트
        static readonly string[] InternalNames = { "localhost", "local", "lan", "internal", "home.arpa" };

        // 집·회사 안의 주소인지 (공유기, NAS, 장비 화면 등은 보통 https 가 없다)
        public static bool IsInternalHost(string host)
        {
            host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip)) return !host.Contains(".") || InternalNames.Any(d => IsUnder(host, d));   // 점이 없는 이름(http://nas/)은 내부망에서만 쓴다
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            byte[] b = ip.GetAddressBytes();
            if (b.Length == 16) return IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
            return b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] < 128);   // 100.64: VPN(Tailscale 등)
        }

        // 창에 보여 줄 이름. 너무 길면 진짜 도메인이 있는 뒤쪽만
        public static string ShortHost(string host) { return host.Length > 100 ? "…" + host.Substring(host.Length - 100) : host; }

        // 열기 전에 물어볼 주소면 그 호스트, 아니면 빈 글자
        public static string PlainHttpHost(string url)
        {
            url = Regex.Replace(url, "^(http:/*)[^/?#]*@", "$1", RegexOptions.IgnoreCase);   // http://은행.com@나쁜사이트.com 처럼 앞에 적은 이름에 속지 않게
            string host = HostOf(url);
            if (host == "") host = Regex.Match(url, "^http:/*([^/?#]*)", RegexOptions.IgnoreCase).Groups[1].Value;   // .NET 은 못 읽어도 웹 엔진은 여는 이름(a!b.com)
            return url.StartsWith("http:", StringComparison.OrdinalIgnoreCase) && !IsInternalHost(host) ? host : "";
        }

        // ---------------------------------------------------------------- 광고 차단
        // 광고만 보내는 서버들. 공개된 차단 목록을 베낀 것이 아니라 직접 적은 것이다 (라이선스). 광고가 아닌 일도 하는 주소는 넣지 않는다 (사이트가 깨진다)
        // shortcut: 사이트와 같은 주소에서 오는 광고(유튜브 등)는 못 막음, 많이 쓰려면 EasyList 같은 규칙 목록이 필요하다
        public static readonly string[] AdHosts = (
            "doubleclick.net googlesyndication.com googleadservices.com googletagservices.com adservice.google.com adservice.google.co.kr 2mdn.net " +
            "adnxs.com adnxs-simple.com adsrvr.org amazon-adsystem.com criteo.com criteo.net taboola.com outbrain.com outbrainimg.com pubmatic.com rubiconproject.com " +
            "openx.net casalemedia.com indexww.com smartadserver.com sascdn.com adform.net bidswitch.net 3lift.com sharethrough.com teads.tv yieldmo.com gumgum.com media.net " +
            "contextweb.com lijit.com sovrn.com 33across.com sonobi.com undertone.com advertising.com adtechus.com serving-sys.com flashtalking.com moatads.com " +
            "adsafeprotected.com doubleverify.com adroll.com bidr.io mathtag.com rfihub.com zedo.com revcontent.com mgid.com adblade.com propellerads.com popads.net popcash.net " +
            "exoclick.com exosrv.com exdynsrv.com juicyads.com trafficjunky.net adsterra.com hilltopads.net clickadu.com onclickads.net adcash.com bidvertiser.com infolinks.com " +
            "buysellads.com buysellads.net carbonads.com carbonads.net mediavine.com adthrive.com servenobid.com springserve.com spotxchange.com spotx.tv adkernel.com adtelligent.com " +
            "emxdgt.com improvedigital.com inmobi.com yieldlab.net stickyadstv.com tremorhub.com adition.com ad4m.at seedtag.com richaudience.com primis.tech sekindo.com vidoomy.com " +
            "postrelease.com dianomi.com zergnet.com content.ad ads-twitter.com ads.linkedin.com ads.yahoo.com an.yandex.ru popin.cc adingo.jp microad.jp microad.net fout.jp " +
            "genieesspv.jp gmossp-sp.jp impact-ad.jp logly.co.jp ladsp.com nend.net ad-stir.com " +
            "ad.daum.net serv.ds.kakao.com veta.naver.com ads-partners.coupang.com dable.io mobon.net mediacategory.com realclick.co.kr realssp.co.kr adpnut.com adop.cc " +
            "interworksmedia.co.kr cauly.co.kr targetpush.co.kr widerplanet.com nsmartad.com adplex.co.kr exelbid.com meba.kr aedi.ai acrosspf.com").Split(' ');

        // page 에서 부른 url 이 막을 광고인지. 광고 회사 사이트를 직접 연 것이면 막지 않는다. more: 설정에서 더한 주소
        public static bool IsAd(string page, string url, IEnumerable<string> allow, IEnumerable<string> more)
        {
            var hosts = AdHosts.Concat(more);
            return HostIn(url, hosts) && !HostIn(page, hosts) && !HostIn(page, allow);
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

        // 적은 글을 이동할 URL로 바꾼다. 주소가 아니면 빈 글자
        public static string AddressOf(string text)
        {
            text = text.Trim();
            if (HasScheme(text)) return text;
            if (text.Contains(' ') || !UrlRe.IsMatch(text)) return "";
            return (LocalRe.IsMatch(text) ? "http://" : "https://") + text;   // 내 컴퓨터/내부망 주소는 보통 https 인증서가 없음
        }

        // 주소창 입력을 이동할 URL로 바꾼다. 주소가 아니면 검색 주소를 돌려준다.
        public static string ResolveInput(string text, string engine = "google")
        {
            text = text.Trim();
            string address = AddressOf(text);
            if (address != "") return address;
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

        static readonly Regex SiteRe = new Regex(@"^https?://[^/?#@]+(?=[/?#]|$)", RegexOptions.IgnoreCase);

        // 같은 사이트로 보는 이름: naver.com 은 www.naver.com 으로 옮겨 간다
        public static string SiteKey(string url) { return Regex.Replace(HostOf(url), @"^www\.", ""); }

        // 방문 기록의 주소들에서 자주 간 사이트(https://이름)를 많이 간 것부터. mine: 이미 바로가기에 있는 주소
        public static List<string> OftenSites(IEnumerable<string> urls, IEnumerable<string> mine)
        {
            var have = new HashSet<string>(mine.Select(SiteKey));
            return urls.Select(u => SiteRe.Match(u).Value.ToLowerInvariant()).Where(s => s != "" && !have.Contains(SiteKey(s)))
                .GroupBy(s => s).Where(g => g.Count() >= OftenMin).OrderByDescending(g => g.Count()).Take(OftenMax).Select(g => g.Key).ToList();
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

        // ---------------------------------------------------------------- 백업 파일 (다른 PC·계정에서도 비밀번호로 연다)
        public const int BackupPasswordMin = 8;
        public static readonly string[] NotInBackup = { "lock_pin", "last_update_check", "permissions_reset" };   // 이 PC 에만 맞는 설정
        static readonly byte[] BackupMagic = Encoding.ASCII.GetBytes("YDBK1");   // 아래 형식이나 반복 횟수를 바꾸면 숫자를 올린다
        const int BackupRounds = 600000, BackupHead = 5 + 16 + 16;

        // [0] 암호화 열쇠, [1] 위조 검사 열쇠
        static byte[][] BackupKeys(string password, byte[] salt)
        {
            using (var h = new HMACSHA256(Derive(password, salt, BackupRounds))) return new[] { h.ComputeHash(new byte[] { 1 }), h.ComputeHash(new byte[] { 2 }) };
        }

        // 형식: "YDBK1" + 소금(16) + IV(16) + AES-256-CBC(JSON) + 앞 전체의 HMAC-SHA256(32)
        public static byte[] SealBackup(object data, string password)
        {
            byte[] raw = new UTF8Encoding(false).GetBytes(Js.Serialize(data)), salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            var keys = BackupKeys(password, salt);
            using (var aes = Aes.Create())
            using (var enc = aes.CreateEncryptor(keys[0], aes.IV))
            using (var mac = new HMACSHA256(keys[1]))
            {
                byte[] body = BackupMagic.Concat(salt).Concat(aes.IV).Concat(enc.TransformFinalBlock(raw, 0, raw.Length)).ToArray();
                return body.Concat(mac.ComputeHash(body)).ToArray();
            }
        }

        public static bool IsBackup(byte[] file) { return file.Length >= BackupHead + 16 + 32 && file.Take(5).SequenceEqual(BackupMagic); }

        // 비밀번호가 다르거나 파일이 바뀌었으면 null
        public static Dictionary<string, object> OpenBackup(byte[] file, string password)
        {
            byte[] body = file.Take(file.Length - 32).ToArray();
            var keys = BackupKeys(password, body.Skip(5).Take(16).ToArray());
            using (var mac = new HMACSHA256(keys[1])) if (!mac.ComputeHash(body).SequenceEqual(file.Skip(body.Length))) return null;
            using (var aes = Aes.Create())
            using (var dec = aes.CreateDecryptor(keys[0], body.Skip(21).Take(16).ToArray()))
                return Js.DeserializeObject(Encoding.UTF8.GetString(dec.TransformFinalBlock(body, BackupHead, body.Length - BackupHead))) as Dictionary<string, object>;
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

        // 지난 로그까지 모두 지운다. 하나라도 못 지우면 false
        public static bool DeleteLogs(string path)
        {
            bool done = true;
            foreach (string f in new[] { path }.Concat(Enumerable.Range(1, LogKeep).Select(i => path + "." + i)))
                try { Retry(() => { File.Delete(f); return true; }); }
                catch (IOException) { done = false; }
                catch (UnauthorizedAccessException) { done = false; }
            return done;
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
