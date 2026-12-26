using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using HtmlAgilityPack;
using IdleMasterExtended.Properties;
using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Steamworks;
using HtmlDocument = HtmlAgilityPack.HtmlDocument;

namespace IdleMasterExtended
{
    /// <summary>
    /// Backend for the WebView2 UI: loads the game/badge list from Steam,
    /// manages the steam-idle processes for the selected games and keeps
    /// the web front-end in sync through JSON web messages.
    /// </summary>
    public class WebBackend : IDisposable
    {
        private const string AssetPrefix = "IdleMasterExtended.WebAssets.";

        private static Dictionary<string, byte[]> _assets;

        private readonly Form host;
        private readonly CoreWebView2 core;
        private readonly Statistics statistics = new Statistics();

        private List<Badge> games = new List<Badge>();

        // Idling queue + scheduler state (mirrors the original frmMain modes)
        private List<int> idleQueue = new List<int>();
        private bool queueActive;
        private bool sleepPrevented;
        private const int MaxSimultaneousCards = 30;
        private readonly List<int> idleAppIds = new List<int>();
        private readonly Dictionary<int, Process> idleProcesses = new Dictionary<int, Process>();
        // Per-game countdown (seconds) until the next drop check, mirroring
        // the original frmMain clock (TimeLeft / tmrCardDropCheck).
        private readonly Dictionary<int, int> idleTimeLeft = new Dictionary<int, int>();


        private bool signedIn;
        private string username = string.Empty;
        private bool idling;
        private bool loading;
        private bool checkBusy;
        private bool fastCycleBusy;
        private bool lastSteamRunning;
        private bool disposed;
        private bool startInProgress;

        private readonly Timer dropCheckTimer;
        private readonly Timer statsTimer;
        private readonly Timer steamTimer;

        /// <summary>Invoked with "dark" or "light" whenever the web UI theme changes.</summary>
        public Action<string> ThemeChanged;
        public Action SettingsChanged;

        public WebBackend(Form hostForm, CoreWebView2 coreWebView)
        {
            host = hostForm;
            core = coreWebView;

            core.WebMessageReceived += Core_WebMessageReceived;

            dropCheckTimer = new Timer { Interval = 1000 };
            dropCheckTimer.Tick += (s, e) => TickIdleClocks();

            statsTimer = new Timer { Interval = 60000 };
            statsTimer.Tick += (s, e) =>
            {
                if (!idling) return;
                statistics.increaseMinutesIdled();
                // The per-second pushes are timers-only deltas now; the
                // session counters reach the UI with this once-a-minute
                // full push.
                PushState();
            };

            steamTimer = new Timer { Interval = 5000 };
            steamTimer.Tick += (s, e) => PushSteamStatus();

            lastSteamRunning = SafeIsSteamRunning();
            steamTimer.Start();
        }

        #region WEB ASSETS

        public static Dictionary<string, byte[]> GetAssets()
        {
            if (_assets == null)
            {
                _assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                var asm = Assembly.GetExecutingAssembly();
                foreach (var name in asm.GetManifestResourceNames())
                {
                    // Only the web UI assets are needed. The legacy forms'
                    // .resources blobs (~1 MB) would otherwise sit in memory
                    // for the whole session and be unpacked to disk on every
                    // start.
                    if (!name.StartsWith(AssetPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                    try
                    {
                        using (var s = asm.GetManifestResourceStream(name))
                        {
                            if (s == null) continue;
                            using (var ms = new MemoryStream())
                            {
                                s.CopyTo(ms);
                                _assets[name.Substring(AssetPrefix.Length)] = ms.ToArray();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Exception(ex, "WebBackend -> GetAssets, resource = " + name);
                    }
                }
            }

            return _assets;
        }

        public static byte[] GetAsset(string path)
        {
            // Exact key only: assets are stored under their WebAssets file
            // name, and a suffix match could serve an unrelated resource.
            byte[] bytes;
            return GetAssets().TryGetValue(path, out bytes) ? bytes : null;
        }

        public static string GetContentType(string path)
        {
            var ext = (Path.GetExtension(path) ?? string.Empty).ToLowerInvariant();
            switch (ext)
            {
                case ".html": return "text/html; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".js": return "application/javascript; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".png": return "image/png";
                case ".ico": return "image/x-icon";
                default: return "application/octet-stream";
            }
        }

        #endregion

        #region LIFECYCLE

        public async Task StartAsync()
        {
            await RefreshAuthStateAsync();
            if (signedIn) await LoadGamesAsync();
            else PushState();
        }

        public void Dispose()
        {
            // Stop any in-flight async work from continuing after close:
            // without this, a drop check resuming mid-await could spawn
            // fresh steam-idle processes after the app is gone.
            disposed = true;
            idling = false;
            queueActive = false;

            // Like the original FormClosed -> StopIdle(): never leave rogue
            // steam-idle processes idling after the app exits.
            foreach (var process in idleProcesses.Values)
            {
                try { if (!process.HasExited) process.Kill(); } catch { /* ignore */ }
                try { process.Dispose(); } catch { /* ignore */ }
            }
            idleProcesses.Clear();
            idleAppIds.Clear();
            idleTimeLeft.Clear();

            dropCheckTimer.Dispose();
            statsTimer.Dispose();
            steamTimer.Dispose();
            if (core != null) core.WebMessageReceived -= Core_WebMessageReceived;
        }

        #endregion

        #region AUTH

        private async Task RefreshAuthStateAsync()
        {
            bool hasCookies = !string.IsNullOrWhiteSpace(Settings.Default.sessionid)
                           && !string.IsNullOrWhiteSpace(Settings.Default.steamLoginSecure);

            if (!hasCookies)
            {
                signedIn = false;
                username = string.Empty;
                games.Clear();
                return;
            }

            try
            {
                signedIn = await CookieClient.IsLogined();
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> RefreshAuthStateAsync");
                signedIn = false;
            }

            if (!signedIn
                && !string.IsNullOrWhiteSpace(Settings.Default.sessionid)
                && !string.IsNullOrWhiteSpace(Settings.Default.steamLoginSecure))
            {
                // The stored cookies survived validation → the request itself
                // failed (network), the session is not proven invalid. Stay
                // signed in and let the game-list fetch report the problem.
                signedIn = true;
            }

            // Sync HTTP with a 100 s default timeout would freeze the whole
            // UI thread — keep it off the UI thread.
            if (signedIn) username = await Task.Run(() => GetUsername());
            else
            {
                username = string.Empty;
                games.Clear();
            }
        }

        private static string GetUsername()
        {
            try
            {
                var full = SteamProfile.GetSignedAs();
                var prefix = localization.strings.signed_in_as;
                if (!string.IsNullOrEmpty(prefix) && full.StartsWith(prefix, StringComparison.Ordinal))
                    return full.Substring(prefix.Length).Trim();
                return full;
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> GetUsername");
                return string.Empty;
            }
        }

        /// <summary>
        /// Mirrors the original frmSettingsAdvanced cookie dialog: store the pasted
        /// cookies, derive the profile URL, validate with the same check and save
        /// only when the session proves valid. Also used by the in-app
        /// "Sign in with Steam" window; the optional cookies are only touched
        /// when the caller provides values (null means "leave unchanged").
        /// </summary>
        private async Task SignInAsync(string sessionid, string steamLoginSecure, string steamparental,
            string steamRememberLogin = null, string steamMachineAuth = null)
        {
            var oldSessionid = Settings.Default.sessionid;
            var oldSteamLoginSecure = Settings.Default.steamLoginSecure;
            var oldSteamparental = Settings.Default.steamparental;
            var oldProfileUrl = Settings.Default.myProfileURL;
            var oldRememberLogin = Settings.Default.steamRememberLogin;
            var oldMachineAuth = Settings.Default.steamMachineAuth;

            Settings.Default.sessionid = (sessionid ?? string.Empty).Trim();
            Settings.Default.steamLoginSecure = (steamLoginSecure ?? string.Empty).Trim();
            Settings.Default.steamparental = (steamparental ?? string.Empty).Trim();
            if (steamRememberLogin != null) Settings.Default.steamRememberLogin = steamRememberLogin.Trim();
            if (steamMachineAuth != null) Settings.Default.steamMachineAuth = steamMachineAuth.Trim();
            Settings.Default.myProfileURL = SteamProfile.GetSteamUrl();

            bool valid;
            try
            {
                valid = await CookieClient.IsLogined();
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> SignInAsync");
                valid = false;
            }

            if (valid)
            {
                Settings.Default.Save();
                signedIn = true;
                username = await Task.Run(() => GetUsername());

                PostMessage(new { type = "loginResult", ok = true, text = string.Empty });
                if (string.IsNullOrWhiteSpace(username))
                    Toast("success", "toast.signedIn", null, "Signed in.");
                else
                    Toast("success", "toast.signedInUser", new { name = username },
                        "Signed in — " + username);
                await LoadGamesAsync();
            }
            else
            {
                // A failed attempt must change nothing
                Settings.Default.sessionid = oldSessionid;
                Settings.Default.steamLoginSecure = oldSteamLoginSecure;
                Settings.Default.steamparental = oldSteamparental;
                Settings.Default.steamRememberLogin = oldRememberLogin;
                Settings.Default.steamMachineAuth = oldMachineAuth;
                Settings.Default.myProfileURL = oldProfileUrl;

                PostMessage(new
                {
                    type = "loginResult",
                    ok = false,
                    key = "login.validationFailed",
                    text = "Validation failed — the cookie values are not valid or the session has expired."
                });
            }
        }

        /// <summary>
        /// Raised when the web UI asks for the in-window "Sign in with
        /// Steam" flow; frmWeb shows its embedded sign-in panel.
        /// </summary>
        public event Action SteamLoginRequested;

        /// <summary>
        /// Completes the in-window Steam sign-in: frmWeb harvested the
        /// session cookies; run them through the usual validation flow.
        /// </summary>
        public void CompleteSteamLogin(string sessionid, string steamLoginSecure, string steamparental,
            string steamRememberLogin, string steamMachineAuth)
        {
            _ = SignInAsync(sessionid, steamLoginSecure, steamparental,
                steamRememberLogin, steamMachineAuth);
        }

        /// <summary>The user closed the embedded sign-in panel without signing in.</summary>
        public void NotifyLoginCancelled()
        {
            PostMessage(new { type = "loginCancelled" });
        }

        /// <summary>
        /// Reports a sign-in problem to the web UI (overlay error box).
        /// The message travels as a translation key with an English fallback.
        /// </summary>
        public void NotifyLoginError(string key, string text)
        {
            PostMessage(new { type = "loginResult", ok = false, key = key ?? string.Empty, text = text ?? string.Empty });
        }

        private static void OpenExternal(string url)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url)) return;
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return;

                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> OpenExternal, url = " + url);
            }
        }

        private void PostMessage(object payload)
        {
            try
            {
                if (core == null) return;
                core.PostWebMessageAsString(JsonConvert.SerializeObject(payload));
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> PostMessage");
            }
        }

        private void SignOut()
        {
            StopIdling(silent: true);

            Settings.Default.sessionid = string.Empty;
            Settings.Default.steamLoginSecure = string.Empty;
            Settings.Default.steamparental = string.Empty;
            Settings.Default.steamMachineAuth = string.Empty;
            Settings.Default.steamRememberLogin = string.Empty;
            Settings.Default.myProfileURL = string.Empty;
            Settings.Default.Save();

            // Wipe the shared browser profile's cookies as well: the embedded
            // sign-in WebView2 reuses this profile, so a leftover Steam session
            // would make the next "Sign in with Steam" skip the login form and
            // silently restore the previous account.
            try
            {
                core?.CookieManager?.DeleteAllCookies();
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> SignOut, cookie cleanup");
            }

            signedIn = false;
            username = string.Empty;
            games.Clear();

            Toast("info", "toast.signedOut", null, "Signed out.");
            PushState();
        }

        #endregion

        #region GAMES

        public async Task RefreshAsync()
        {
            await RefreshAuthStateAsync();
            if (signedIn)
            {
                await LoadGamesAsync();
                // A manual re-scan can reveal that an idling game just
                // collected its last drops while its process was still
                // running — kill exactly those completed idlers.
                await SweepCompletedIdlersAsync();
            }
            else
            {
                games.Clear();
                PushState();
            }
        }

        public async Task LoadGamesAsync()
        {
            if (loading) return;
            loading = true;
            PushState();

            try
            {
                // Without a profile URL every fetch would build a relative
                // address ("/badges/...") that the HTTP clients reject —
                // sign-in always sets it, so this only guards odd states.
                if (string.IsNullOrWhiteSpace(Settings.Default.myProfileURL))
                {
                    Logger.Info("WebBackend: LoadGamesAsync skipped — profile URL is empty");
                    return;
                }

                Logger.Info("WebBackend: LoadGamesAsync — profile " + Settings.Default.myProfileURL);

                // Discovery walks every page of the owner's badge list.
                var fetched = await LoadBadgePagesAsync();

                games = fetched;
                SortGamesList();
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> LoadGamesAsync, profile = " + Settings.Default.myProfileURL);
                Toast("error", "toast.loadBadgesFailed", new { error = ex.Message },
                    "Could not load your badge list — " + ex.Message);
            }
            finally
            {
                loading = false;
                PushState();
            }
        }

        /// <summary>
        /// Manual-refresh sweep: the re-scan can reveal that an idling game
        /// collected its last drops while its process was still running. Kill
        /// exactly those completed idlers (never the ones with drops left) and
        /// continue the session the same way CheckDropsAsync does after a game
        /// finishes: toast + stats, solo pacing when the whole session was one
        /// game, queue continuation otherwise. The automatic loads (startup,
        /// fast-cycle boundary, completion) do not call this — the original
        /// only discovers finished games at each game's clock expiry.
        /// </summary>
        private async Task SweepCompletedIdlersAsync()
        {
            if (disposed || !idling || checkBusy || fastCycleBusy) return;

            int batchAtEntry = idleAppIds.Count;
            var finished = new List<string>();
            foreach (var appId in idleAppIds.ToList())
            {
                var badge = ResolveBadge(appId);
                // Only games that completed: exactly zero drops left.
                if (badge == null || badge.RemainingCard != 0) continue;
                StopIdleApp(appId);
                finished.Add(string.IsNullOrWhiteSpace(badge.Name) ? "App " + appId : badge.Name);
            }

            if (finished.Count == 0) return;

            foreach (var name in finished)
                Toast("success", "toast.gameDropsCollected", new { name = name },
                    name + ": all card drops collected");

            try { statistics.checkCardRemaining((uint)CardsRemaining()); }
            catch (Exception ex) { Logger.Exception(ex, "WebBackend -> SweepCompletedIdlersAsync -> checkCardRemaining"); }

            if (idleAppIds.Count == 0)
            {
                // Solo pacing, mirroring CheckDropsAsync and the original NextIdle.
                if (batchAtEntry == 1 && queueActive)
                {
                    await Task.Delay(new Random().Next(3, 9) * 1000);
                    if (disposed || !idling) return;
                }

                await ContinueOrCompleteIdlingAsync(finished);
                return;
            }

            PushState();
        }

        /// <summary>
        /// Cookie-mode discovery: walks every page of the owner's badge list.
        /// </summary>
        private async Task<List<Badge>> LoadBadgePagesAsync()
        {
            var fetched = new List<Badge>();
            int totalPages = 1;

            for (int page = 1; page <= totalPages; page++)
            {
                var document = await GetBadgePageAsync(page);
                if (page == 1) totalPages = ExtractTotalBadgePages(document);
                ProcessBadgesOnPage(document, fetched);
            }

            return fetched;
        }

        private static async Task<HtmlDocument> GetBadgePageAsync(int pageNumber)
        {
            var document = new HtmlDocument();
            var profileLink = Settings.Default.myProfileURL + "/badges";
            var pageURL = string.Format("{0}/?p={1}", profileLink, pageNumber);
            var response = await CookieClient.GetHttpAsync(pageURL);

            if (string.IsNullOrEmpty(response))
                throw new Exception("empty response from the Steam badge page (page " + pageNumber + ")");

            document.LoadHtml(response);
            return document;
        }

        private static int ExtractTotalBadgePages(HtmlDocument document)
        {
            var pages = new List<string> { "?p=1" };
            var pageNodes = document.DocumentNode.SelectNodes("//a[@class=\"pagelink\"]");
            if (pageNodes != null)
            {
                pages.AddRange(pageNodes
                    .Select(p => p.Attributes["href"])
                    .Where(a => a != null)
                    .Select(a => a.Value)
                    .Distinct());
                pages = pages.Distinct().ToList();
            }

            string lastpage = pages.Last().ToString().Replace("?p=", "");
            int pagesCount;
            if (!int.TryParse(lastpage, out pagesCount) || pagesCount < 1) pagesCount = 1;
            return pagesCount;
        }

        private static void ProcessBadgesOnPage(HtmlDocument document, List<Badge> target)
        {
            var rows = document.DocumentNode.SelectNodes("//div[@class=\"badge_row is_link\"]");
            if (rows == null) return;

            foreach (var badge in rows)
            {
                var appIdNode = badge.SelectSingleNode(".//a[@class=\"badge_row_overlay\"]");
                if (appIdNode == null) continue;

                var href = appIdNode.Attributes["href"] == null ? string.Empty : appIdNode.Attributes["href"].Value;
                var appid = Regex.Match(href, @"gamecards/(\d+)/").Groups[1].Value;

                var nameNode = badge.SelectSingleNode(".//div[@class=\"badge_title\"]");
                var name = nameNode == null || nameNode.FirstChild == null
                    ? string.Empty
                    : WebUtility.HtmlDecode(nameNode.FirstChild.InnerText).Trim();

                // Event badges (sales, awards…) are no longer shown anywhere,
                // so they are skipped at parse time.
                if (string.IsNullOrWhiteSpace(appid)
                    || Settings.Default.blacklist.Contains(appid)
                    || href.Contains("border=1")
                    || IsEventBadge(appid, name))
                {
                    continue;
                }

                var hoursNode = badge.SelectSingleNode(".//div[@class=\"badge_title_stats_playtime\"]");
                var hours = hoursNode == null ? string.Empty : Regex.Match(hoursNode.InnerText, @"[0-9\.,]+").Value;

                var cardNode = badge.SelectSingleNode(".//span[@class=\"progress_info_bold\"]");
                var cards = cardNode == null ? string.Empty : Regex.Match(cardNode.InnerText, @"[0-9]+").Value;

                // int comparison instead of StringId (which allocates a
                // string per badge per comparison — O(n²) while loading)
                int appIdNum;
                int.TryParse(appid, out appIdNum);
                var existing = target.FirstOrDefault(b => b.AppId == appIdNum);
                if (existing != null) existing.UpdateStats(cards, hours);
                else target.Add(new Badge(appid, name, cards, hours));
            }
        }

        /// <summary>
        /// Badge rows that Steam lists on the badge page like games but are not
        /// games: past sale events (the original app hardcoded 368020/335590) and
        /// the current sale/awards badges. New events get caught by the title
        /// pattern even when their appid is unknown.
        /// </summary>
        private static readonly string[] EventBadgeAppIds =
        {
            "368020", "335590",   // legacy event badges (original hardcoded list)
            "5612210", "4761370", // Winter Sale 2026 / Summer Sale 2026
            "1465680", "566020",  // The Steam Awards - 2020 / The Steam Awards
            "5832930"             // Winter Collection - 2026
        };

        /// <summary>Accent palettes offered by the settings dialog (matches app.js).</summary>
        private static readonly HashSet<string> AccentColors = new HashSet<string>(new[]
        {
            "red", "green", "blue", "white", "pink", "purple"
        });

        private static readonly Regex EventTitlePattern = new Regex(
            @"\b(sale|sales|awards|festival|rebajas|premios)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static bool IsEventBadge(string appid, string name)
        {
            if (EventBadgeAppIds.Contains(appid)) return true;
            return !string.IsNullOrWhiteSpace(name) && EventTitlePattern.IsMatch(name);
        }

        /// <summary>
        /// Downloads a badge's detail page and returns its full card set
        /// (owned + missing). Shared by the event scrape and the on-demand
        /// game bubble request.
        /// </summary>
        private static async Task<List<EventCard>> FetchBadgeCardsAsync(string appid)
        {
            try
            {
                var url = Settings.Default.myProfileURL + "/gamecards/" + appid + "/";
                var response = await CookieClient.GetHttpAsync(url);
                if (string.IsNullOrEmpty(response)) return new List<EventCard>();

                var document = new HtmlDocument();
                document.LoadHtml(response);
                return ParseBadgeCardSlots(document);
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> FetchBadgeCardsAsync, appid = " + appid);
                return new List<EventCard>();
            }
        }

        private static List<EventCard> ParseBadgeCardSlots(HtmlDocument document)
        {
            var cards = new List<EventCard>();
            var slots = document.DocumentNode.SelectNodes("//div[contains(@class,\"badge_card_set_card \")]");
            if (slots == null) return cards;

            foreach (var slot in slots)
            {
                var cssClass = slot.Attributes["class"] == null
                    ? string.Empty
                    : slot.Attributes["class"].Value;
                var imgNode = slot.SelectSingleNode(".//img[@class=\"gamecard\"]");
                var image = imgNode == null || imgNode.Attributes["src"] == null
                    ? string.Empty
                    : imgNode.Attributes["src"].Value;
                if (string.IsNullOrWhiteSpace(image)) continue;

                var titleNode = slot.SelectSingleNode(".//div[contains(@class,\"badge_card_set_title\")]");
                cards.Add(new EventCard
                {
                    Owned = cssClass.Split(' ').Contains("owned"),
                    Image = image,
                    Title = titleNode == null
                        ? string.Empty
                        : Regex.Replace(titleNode.InnerText, @"\s+", " ").Trim()
                });
            }
            return cards;
        }

        private sealed class EventCard
        {
            [JsonProperty("owned")] public bool Owned;
            [JsonProperty("image")] public string Image = string.Empty;
            [JsonProperty("title")] public string Title = string.Empty;
        }

        private int CardsRemaining()
        {
            return games.Where(b => b.RemainingCard > 0).Sum(b => b.RemainingCard);
        }

        #endregion

        #region IDLING

        private static string SteamIdleExePath
        {
            get { return Path.Combine(Application.StartupPath, "steam-idle.exe"); }
        }

        /// <summary>Applies the "Idling order" setting to the game list.</summary>
        private void SortGamesList()
        {
            switch (Settings.Default.sort)
            {
                case "mostcards":
                    games = games.OrderByDescending(b => b.RemainingCard).ToList();
                    break;
                case "leastcards":
                    games = games.OrderBy(b => b.RemainingCard).ToList();
                    break;
            }
        }

        private void PreventSleepIfNeeded()
        {
            if (sleepPrevented || !Settings.Default.NoSleep) return;
            sleepPrevented = true;
            NativeMethods.SetThreadExecutionState(
                NativeMethods.ExecutionState.EsContinuous | NativeMethods.ExecutionState.EsSystemRequired);
        }

        private void AllowSleepIfNeeded()
        {
            if (!sleepPrevented) return;
            sleepPrevented = false;
            NativeMethods.SetThreadExecutionState(NativeMethods.ExecutionState.EsContinuous);
        }

        private static void CreateShutdownProcess(string parameters)
        {
            var psi = new ProcessStartInfo("shutdown", parameters)
            {
                CreateNoWindow = true,
                UseShellExecute = false
            };
            Process.Start(psi);
        }

        private static void StartShutdownProcess()
        {
            CreateShutdownProcess("/s /c \"Idle Master Extended Modern is about to shutdown Windows.\" /t 300");
        }

        private static void AbortShutdownProcess()
        {
            CreateShutdownProcess("/a");
        }

        /// <summary>
        /// Drop-check interval in seconds, mirroring the original frmMain
        /// clock: 300 s when a single drop remains, 300 s inside a fast-mode
        /// batch, 360 s inside a normal simultaneous batch and 900 s when
        /// idling one game at a time — the original CheckCardDrops resets a
        /// solo game to 300/900 s even with fast mode on. Idling stops for a
        /// game only when its check finds no drops.
        /// </summary>
        private static int IdleCheckInterval(Badge badge, bool batch)
        {
            if (badge.RemainingCard == 1) return 300;
            if (batch) return Settings.Default.fastMode ? 300 : 360;
            return 900;
        }

        /// <summary>
        /// Ticks the per-game drop-check clocks every second like the original
        /// tmrCardDropCheck: the countdown feeds the UI ("mm:ss") and, when a
        /// game's clock hits zero, its drops are checked and the clock resets.
        /// </summary>
        private void TickIdleClocks()
        {
            // The fast-mode cycle drives its own 5 s solo pacing and stops
            // the clocks while it runs — the per-second tick stays out.
            if (!idling || disposed || fastCycleBusy) return;

            // Idlers that exited on their own (crash, external kill) free
            // their queue slot again instead of idling "in name only".
            PurgeDeadIdleProcesses();

            if (idleAppIds.Count == 0)
            {
                // Every idler died at once: advance the queue or stop cleanly
                // instead of counting "idled" minutes with zero processes.
                if (checkBusy) return;
                if (queueActive && StartIdleBatch() > 0)
                {
                    PushIdleTimers();
                    return;
                }

                queueActive = false;
                idling = false;
                dropCheckTimer.Stop();
                statsTimer.Stop();
                AllowSleepIfNeeded();
                Toast("warn", "toast.idlingNoneStarted", null,
                    "Idling stopped — none of the games could be started.");
                PushState();
                return;
            }

            var due = new List<int>();
            foreach (var appId in idleAppIds.ToList())
            {
                int left;
                if (!idleTimeLeft.TryGetValue(appId, out left)) left = 0;
                left = Math.Max(0, left - 1);
                idleTimeLeft[appId] = left;
                if (left == 0) due.Add(appId);
            }

            // Only the countdowns change between full state pushes — send
            // the small delta instead of re-serializing the whole library.
            PushIdleTimers();

            if (due.Count > 0 && !checkBusy)
            {
                // Original frmMain tick: when several games idle at once in
                // fast mode and the clock runs out, switch to the solo cycle
                // (StartSoloIdleFastMode) instead of a plain drop check.
                if (Settings.Default.fastMode && idleAppIds.Count > 1)
                    _ = RunFastModeCycleAsync();
                else
                    _ = CheckDropsAsync(due);
            }
        }

        /// <summary>
        /// Removes idling entries whose steam-idle process exited on its own,
        /// disposing the process objects so handles don't pile up.
        /// </summary>
        private void PurgeDeadIdleProcesses()
        {
            for (int i = idleAppIds.Count - 1; i >= 0; i--)
            {
                var appId = idleAppIds[i];
                Process process;
                if (!idleProcesses.TryGetValue(appId, out process)) continue;

                bool exited;
                try { exited = process.HasExited; }
                catch { exited = false; }
                if (!exited) continue;

                try { process.Dispose(); } catch { /* ignore */ }
                idleProcesses.Remove(appId);
                idleAppIds.RemoveAt(i);
                idleTimeLeft.Remove(appId);
            }
        }

        /// <summary>
        /// Lightweight per-second update while idling: only the countdowns of
        /// the idling games. A full state push re-serializes the entire game
        /// list; the clock tick doesn't need any of that.
        /// </summary>
        private void PushIdleTimers()
        {
            try
            {
                if (core == null || idleAppIds.Count == 0) return;

                var timers = new List<int[]>(idleAppIds.Count);
                foreach (var appId in idleAppIds)
                {
                    int left;
                    if (!idleTimeLeft.TryGetValue(appId, out left)) left = 0;
                    timers.Add(new[] { appId, left });
                }
                PostMessage(new { type = "timers", t = timers });
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> PushIdleTimers");
            }
        }

        /// <summary>
        /// Starts the next batch of idle processes following the "Idling Behavior"
        /// settings, like the original frmMain scheduler (fast mode, one game at
        /// a time, one-then-many, many-then-one…).
        /// </summary>
        /// <summary>Resolves a queued app id to its badge.</summary>
        private Badge ResolveBadge(int appId)
        {
            return games.FirstOrDefault(b => b.AppId == appId);
        }

        /// <summary>
        /// Queue entries that may still be idled, in queue order — mirrors
        /// the original CanIdleBadges (RemainingCard != 0) plus the fork's
        /// IdleOnlyPlayed filter.
        /// </summary>
        private List<Badge> IdleCandidates()
        {
            return idleQueue
                .Select(ResolveBadge)
                .Where(b => b != null)
                .Where(b => b.RemainingCard != 0)
                .Where(b => !Settings.Default.IdleOnlyPlayed || b.HoursPlayed > 0.0 || b.RemainingCard < 0)
                .ToList();
        }

        private int StartIdleBatch()
        {
            var candidates = IdleCandidates();

            // Same precedence as the original frmMain.StartIdle:
            // OnlyOneGameIdle > OneThenMany > default. Fast mode is not its
            // own branch there — it only widens the default batch to every
            // game ("HoursPlayed < 2 || fastMode") and, with two or more
            // games idling, hands the batch over to the solo cycle.
            List<Badge> batch;
            if (Settings.Default.OnlyOneGameIdle)
            {
                batch = candidates.Count > 0
                    ? new List<Badge> { candidates[0] }
                    : new List<Badge>();
            }
            else if (Settings.Default.OneThenMany)
            {
                var played = candidates.Where(b => b.HoursPlayed >= 2).ToList();
                batch = played.Count >= 1
                    ? new List<Badge> { played[0] }
                    : candidates.Take(MaxSimultaneousCards).ToList();
            }
            else
            {
                var multi = candidates.Where(b => b.HoursPlayed < 2 || Settings.Default.fastMode).ToList();
                batch = multi.Count >= 2
                    ? multi.Take(MaxSimultaneousCards).ToList()
                    : (candidates.Count > 0 ? new List<Badge> { candidates[0] } : new List<Badge>());
            }

            int started = 0;
            foreach (var badge in batch)
            {
                // A steam-idle that exited on its own must not block its game
                // from (re)starting forever.
                Process existing;
                if (idleProcesses.TryGetValue(badge.AppId, out existing))
                {
                    if (!existing.HasExited) continue;
                    try { existing.Dispose(); } catch { /* ignore */ }
                    idleProcesses.Remove(badge.AppId);
                    idleAppIds.Remove(badge.AppId);
                    idleTimeLeft.Remove(badge.AppId);
                }

                try
                {
                    var psi = new ProcessStartInfo(SteamIdleExePath, badge.AppId.ToString())
                    {
                        WindowStyle = ProcessWindowStyle.Hidden,
                        WorkingDirectory = Application.StartupPath,
                        UseShellExecute = false
                    };
                    idleProcesses[badge.AppId] = Process.Start(psi);
                    idleAppIds.Add(badge.AppId);
                    idleTimeLeft[badge.AppId] = IdleCheckInterval(badge, batch.Count > 1);
                    started++;
                }
                catch (Exception ex)
                {
                    Logger.Exception(ex, "WebBackend -> StartIdleBatch, appId = " + badge.AppId);
                }
            }
            return started;
        }

        private async Task StartIdlingAsync(List<int> appIds)
        {
            if (disposed) return;
            if (idling)
            {
                Toast("warn", "toast.alreadyIdling", null, "Already idling — stop idling first.");
                return;
            }
            // A second start request during the awaits below must not race
            // the first one (it would kill the freshly started idlers).
            if (startInProgress) return;
            startInProgress = true;

            try
            {
                if (!signedIn || string.IsNullOrWhiteSpace(Settings.Default.sessionid))
                {
                    Toast("error", "toast.signInFirst", null, "Please sign in to Steam first.");
                    return;
                }

                if (!await CookieClient.IsLogined())
                {
                    bool cookiesSurvived = !string.IsNullOrWhiteSpace(Settings.Default.sessionid)
                                        && !string.IsNullOrWhiteSpace(Settings.Default.steamLoginSecure);
                    if (cookiesSurvived)
                    {
                        // The request failed but the cookies are intact — a
                        // network problem, not an invalid session.
                        Toast("error", "toast.steamUnreachable", null,
                            "Could not reach Steam — check your connection and try again.");
                        return;
                    }

                    Toast("error", "toast.sessionInvalid", null,
                        "Your Steam session is no longer valid — please sign in again.");
                    signedIn = false;
                    username = string.Empty;
                    PushState();
                    return;
                }

                if (games.Count == 0) await LoadGamesAsync();
                if (disposed || idling) return;

                // Prevent rogue processes from interfering with idling time
                foreach (var process in Process.GetProcessesByName("steam-idle"))
                {
                    try { process.Kill(); process.Dispose(); } catch { /* already exited or access denied */ }
                }

                // Queue: the user's selection when there is one, otherwise every
                // idleable game in list order. The behavior settings decide how
                // many games run at once and how the queue advances.
                var pool = games
                    .Where(b => b.RemainingCard != 0)
                    .Where(b => !Settings.Default.IdleOnlyPlayed || b.HoursPlayed > 0.0)
                    .ToList();

                var selectedIds = (appIds ?? new List<int>()).Distinct().ToList();
                var selectedPool = pool.Where(b => selectedIds.Contains(b.AppId)).ToList();
                idleQueue = (selectedPool.Count > 0 ? selectedPool : pool).Select(b => b.AppId).ToList();
                queueActive = idleQueue.Count > 0;

                int started = StartIdleBatch();
                idling = started > 0;

                if (idling)
                {
                    PreventSleepIfNeeded();
                    statistics.setRemainingCards((uint)CardsRemaining());
                    dropCheckTimer.Start();
                    statsTimer.Start();
                    Toast("success", started == 1 ? "toast.idlingStarted.one" : "toast.idlingStarted.many",
                    new { n = started }, "Idling " + started + " game" + (started == 1 ? "" : "s") + "…");
                }
                else
                {
                    queueActive = false;
                    Toast("warn", "toast.nothingToIdle", null,
                        "Nothing to idle — none of the selected games have card drops left.");
                }

                PushState();
            }
            finally
            {
                startInProgress = false;
            }
        }

        public void StopIdling(bool silent = false)
        {
            StopAllIdleApps();

            idling = false;
            queueActive = false;
            dropCheckTimer.Stop();
            statsTimer.Stop();
            AllowSleepIfNeeded();

            if (!silent) Toast("info", "toast.idlingStopped", null, "Idling stopped.");
            PushState();
        }

        /// <summary>
        /// SKIP GAME — a port of the original btnSkip_Click: stop, drop the
        /// current game from the queue and StartIdle() again right away (no
        /// NextIdle pause). With two or more games idling the original
        /// removes nothing (CurrentBadge is null) and simply restarts the
        /// batch; the fork mirrors that. The button is hidden in fast mode,
        /// as in the original ShowInterruptiveButtons.
        /// </summary>
        private async Task SkipCurrentGameAsync()
        {
            if (disposed || !idling || fastCycleBusy) return;

            string soloName = null;
            if (idleAppIds.Count == 1)
            {
                int soloId = idleAppIds[0];
                var solo = ResolveBadge(soloId);
                soloName = solo != null && !string.IsNullOrWhiteSpace(solo.Name)
                    ? solo.Name
                    : "App " + soloId;
                idleQueue.Remove(soloId);   // original: AllBadges.RemoveAll(current)
            }

            StopAllIdleApps();

            if (StartIdleBatch() > 0)
            {
                PushIdleTimers();
                PushState();
                if (soloName != null)
                    Toast("info", "toast.gameSkipped", new { name = soloName },
                        "Skipped: " + soloName + " — moving to the next game.");
                return;
            }

            // Nothing left to start: complete the session like the original
            // does after skipping the last game.
            await ContinueOrCompleteIdlingAsync(new List<string>());
        }

        private void StopIdleApp(int appId)
        {
            Process process;
            if (idleProcesses.TryGetValue(appId, out process))
            {
                try { if (!process.HasExited) process.Kill(); } catch { /* ignore */ }
                idleProcesses.Remove(appId);
            }
            idleAppIds.Remove(appId);
            idleTimeLeft.Remove(appId);
        }

        private async Task CheckDropsAsync(List<int> appIds)
        {
            if (disposed || checkBusy || !idling) return;
            checkBusy = true;
            int batchAtEntry = idleAppIds.Count;

            try
            {
                // The session may have expired while idling.
                if (!await CookieClient.IsLogined())
                {
                    if (disposed) return;

                    bool cookiesSurvived = !string.IsNullOrWhiteSpace(Settings.Default.sessionid)
                                        && !string.IsNullOrWhiteSpace(Settings.Default.steamLoginSecure);
                    if (!cookiesSurvived)
                    {
                        Toast("error", "toast.sessionInvalid", null,
                        "Your Steam session is no longer valid — please sign in again.");
                        signedIn = false;
                        username = string.Empty;
                        PushState();
                        return;
                    }

                    // Validation request failed but the cookies are intact:
                    // a network problem, not an expired session. Don't stop
                    // idling — the next drop check retries on its own.
                    return;
                }

                var finished = new List<string>();

                foreach (var appId in appIds)
                {
                    if (!idleAppIds.Contains(appId)) continue; // stopped meanwhile

                    var badge = ResolveBadge(appId);
                    if (badge == null)
                    {
                        StopIdleApp(appId);
                        continue;
                    }

                    try
                    {
                        await badge.CanCardDrops();
                    }
                    catch (Exception ex)
                    {
                        Logger.Exception(ex, "WebBackend -> CheckDropsAsync, appId = " + appId);
                    }

                    // The user may have stopped idling or closed the app
                    // while the check was in flight.
                    if (disposed || !idling) return;

                    // Only an exact zero ends the game.
                    if (badge.RemainingCard == 0)
                    {
                        // A manual-refresh sweep may have killed this idler a
                        // moment ago (it already toasted): only announce and
                        // count games we are the ones stopping.
                        bool wasIdling = idleAppIds.Contains(appId);
                        StopIdleApp(appId);
                        if (wasIdling)
                            finished.Add(string.IsNullOrWhiteSpace(badge.Name) ? "App " + appId : badge.Name);
                    }
                    else
                    {
                        // Resets the clock based on the number of remaining
                        // drops, like the original CheckCardDrops. The game
                        // may have been stopped during the await above.
                        if (idleAppIds.Contains(appId))
                            idleTimeLeft[appId] = IdleCheckInterval(badge, idleAppIds.Count > 1);
                    }
                }

                // Stopped (or signed out) while the checks were in flight —
                // there is nothing to complete and no shutdown to arm.
                if (!idling) return;

                foreach (var name in finished)
                    Toast("success", "toast.gameDropsCollected", new { name = name },
                        name + ": all card drops collected");

                try { statistics.checkCardRemaining((uint)CardsRemaining()); }
                catch (Exception ex) { Logger.Exception(ex, "WebBackend -> CheckDropsAsync -> checkCardRemaining"); }

                if (idleAppIds.Count == 0)
                {
                    // Solo pacing, mirroring the original NextIdle: after a
                    // game idled one at a time finishes, wait a short random
                    // time (3-9 s) before the next game starts.
                    if (batchAtEntry == 1 && queueActive)
                    {
                        await Task.Delay(new Random().Next(3, 9) * 1000);
                        if (!idling || disposed) return;
                    }

                    await ContinueOrCompleteIdlingAsync(finished);
                    return;
                }

                PushState();
            }
            catch (Exception ex)
            {
                // Fail safe: never leave the UI stuck in a zombie "idling"
                // state (timers running, stats counting, no processes).
                Logger.Exception(ex, "WebBackend -> CheckDropsAsync");
                if (!disposed && idling)
                {
                    StopIdling(silent: true);
                    Toast("error", "toast.idlingError", null, "Idling stopped after an unexpected error.");
                }
            }
            finally
            {
                checkBusy = false;
            }
        }

        /// <summary>
        /// FAST MODE cycle — a port of the original frmMain's
        /// StartMultipleIdleFastMode / StartSoloIdleFastMode pair: when the
        /// clock of a simultaneous fast-mode batch runs out, stop every
        /// idler, wait 5 s, load the badge pages again, idle each game one
        /// at a time for 5 s (up to MaxSimultaneousCards) and go back to
        /// simultaneous idling. The original aborts the cycle on pause; the
        /// fork has no pause button, so a user stop plays that role.
        /// </summary>
        private async Task RunFastModeCycleAsync()
        {
            fastCycleBusy = true;
            try
            {
                // 1. Stop the simultaneous idling — original: StopIdle().
                StopAllIdleApps();
                PushState();

                // 2. Short pause — original: Task.Delay(5 s) behind the
                //    "loading next" status.
                await Task.Delay(5 * 1000);
                if (!idling || disposed) return;

                // 3. Load the badge pages again to see how many new cards
                //    dropped — original: LoadBadgesAsync(). Remember the
                //    games with drops left so the completion toast can name
                //    the ones that finished during the reload.
                var before = idleQueue
                    .Select(ResolveBadge)
                    .Where(b => b != null && b.RemainingCard != 0)
                    .ToDictionary(b => b.AppId, b => b.Name);
                await LoadGamesAsync();
                if (!idling || disposed) return;

                var finished = new List<string>();
                foreach (var pair in before)
                {
                    var badge = ResolveBadge(pair.Key);
                    if (badge != null && badge.RemainingCard == 0)
                        finished.Add(string.IsNullOrWhiteSpace(pair.Value)
                            ? "App " + pair.Key : pair.Value);
                }

                // 4. Idle the games one at a time for 5 s each — original
                //    loop over the first MaxSimultaneousCards badges. Every
                //    slot pushes the full state so its card lights up and the
                //    header pill names the game (the original showed
                //    lblGameName + the countdown here), counts the 5 s down
                //    visibly via the timers delta — the paused per-second
                //    tick stays out — and goes dark again before the next
                //    game opens.
                foreach (var badge in IdleCandidates().Take(MaxSimultaneousCards))
                {
                    StartSoloIdleProcess(badge);
                    PushState();

                    for (int second = 0; second < 5; second++)
                    {
                        await Task.Delay(1000);
                        if (!idling || disposed)
                        {
                            StopAllIdleApps();
                            PushState();
                            return;
                        }
                        int left;
                        if (idleTimeLeft.TryGetValue(badge.AppId, out left))
                            idleTimeLeft[badge.AppId] = Math.Max(0, left - 1);
                        PushIdleTimers();
                    }

                    StopAllIdleApps();   // stop before moving on to the next game
                    PushState();         // card/pill dark until the next slot
                }

                if (!idling || disposed || !queueActive) return;

                // 5. Go back to simultaneous idling — original:
                //    StartMultipleIdleFastMode().
                if (StartIdleBatch() > 0)
                {
                    PushIdleTimers();
                    PushState();
                    return;
                }

                await ContinueOrCompleteIdlingAsync(finished);
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> RunFastModeCycleAsync");
            }
            finally
            {
                fastCycleBusy = false;
            }
        }

        /// <summary>
        /// Kills every running idler without touching the queue state — the
        /// process-level half of the original StopIdle().
        /// </summary>
        private void StopAllIdleApps()
        {
            foreach (var appId in idleAppIds.ToList()) StopIdleApp(appId);
            idleAppIds.Clear();
            idleTimeLeft.Clear();
        }

        /// <summary>
        /// Starts the steam-idle process for a single game during the fast
        /// cycle and registers it like a batch member. The cycle drives the
        /// real 5 s pacing itself and counts the slot down in the UI.
        /// </summary>
        private void StartSoloIdleProcess(Badge badge)
        {
            try
            {
                var psi = new ProcessStartInfo(SteamIdleExePath, badge.AppId.ToString())
                {
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Application.StartupPath,
                    UseShellExecute = false
                };
                idleProcesses[badge.AppId] = Process.Start(psi);
                idleAppIds.Add(badge.AppId);
                idleTimeLeft[badge.AppId] = 5;
                PushIdleTimers();
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> StartSoloIdleProcess, appId = " + badge.AppId);
            }
        }

        /// <summary>
        /// Queue continuation shared by the per-game drop check and the fast
        /// cycle: start the next batch while the queue still holds games,
        /// else run the completion path (toasts, shutdown option, final
        /// reload) — original NextIdle / IdleComplete semantics.
        /// </summary>
        private async Task ContinueOrCompleteIdlingAsync(List<string> finished)
        {
            if (queueActive && StartIdleBatch() > 0)
            {
                PushIdleTimers();
                PushState();
                return;
            }

            queueActive = false;
            idling = false;
            dropCheckTimer.Stop();
            statsTimer.Stop();
            AllowSleepIfNeeded();

            if (finished.Count > 0)
                Toast("success", "toast.idlingComplete", null,
                "Idling complete — no card drops left for the selected games.");

            if (Settings.Default.ShutdownWindowsOnDone)
            {
                Settings.Default.ShutdownWindowsOnDone = false;
                Settings.Default.Save();
                StartShutdownProcess();
                PostMessage(new { type = "shutdownArmed" });
                Toast("info", "toast.shutdownArmed", null,
                "Idling complete — Windows will shut down in 5 minutes unless you cancel.");
            }

            if (!disposed) await LoadGamesAsync(); // pushes state itself
        }

        #endregion

        #region MESSAGING

        private static bool SafeIsSteamRunning()
        {
            try { return SteamAPI.IsSteamRunning() || Settings.Default.ignoreclient; }
            catch { return false; }
        }

        private void PushSteamStatus()
        {
            var running = SafeIsSteamRunning();
            if (running != lastSteamRunning)
            {
                lastSteamRunning = running;
                PushState();
            }
        }

        private void Core_WebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                var json = e.TryGetWebMessageAsString();
                if (string.IsNullOrWhiteSpace(json)) return;

                var msg = JObject.Parse(json);
                var type = (string)msg["type"];

                if (type == "jsError")
                {
                    var text = (string)msg["text"] ?? "unknown";
                    Logger.Exception(new Exception(text), "WebBackend <- Web UI JavaScript error");
                    return;
                }

                if (type != "action") return;

                var action = (string)msg["action"];
                switch (action)
                {
                    case "startIdling":
                        var appIds = msg["appIds"] != null ? msg["appIds"].ToObject<List<int>>() : new List<int>();
                        _ = StartIdlingAsync(appIds);
                        break;

                    case "stopIdling":
                        StopIdling();
                        break;

                    case "skipGame":
                        _ = SkipCurrentGameAsync();
                        break;

                    case "refresh":
                        _ = RefreshAsync();
                        break;

                    case "login":
                        _ = SignInAsync(
                            (string)msg["sessionid"],
                            (string)msg["steamLoginSecure"],
                            (string)msg["steamparental"]);
                        break;

                    case "openSteamLogin":
                        SteamLoginRequested?.Invoke();
                        break;

                    case "openExternal":
                        OpenExternal((string)msg["url"]);
                        break;

                    case "theme":
                        if (ThemeChanged != null) ThemeChanged((string)msg["theme"] ?? "dark");
                        break;

                    case "signOut":
                        SignOut();
                        break;

                    case "toggleFavorite":
                        ToggleFavorite(
                            msg["appId"] != null ? (int)msg["appId"] : 0,
                            msg["value"] != null && (bool)msg["value"]);
                        break;

                    case "loadBadgeCards":
                        _ = SendBadgeCardsAsync(msg["appId"] != null ? (int)msg["appId"] : 0);
                        break;

                    case "getSettings":
                        SendSettings();
                        break;

                    case "saveSettings":
                        SaveSettings(msg);
                        break;

                    case "openAppData":
                        OpenAppData();
                        break;

                    case "abortShutdown":
                        AbortShutdownProcess();
                        Toast("info", "toast.shutdownAborted", null, "Shutdown aborted.");
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> Core_WebMessageReceived");
            }
        }

        /// <summary>Pushes a game's card set to the web UI for its info bubble.</summary>
        private async Task SendBadgeCardsAsync(int appId)
        {
            try
            {
                var cards = await FetchBadgeCardsAsync(appId.ToString());
                if (core == null) return;
                core.PostWebMessageAsString(JsonConvert.SerializeObject(new
                {
                    type = "badgeCards",
                    appId,
                    cards
                }));
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> SendBadgeCardsAsync");
            }
        }

        /// <summary>Toggles a game's favorites flag and persists it.</summary>
        private void ToggleFavorite(int appId, bool value)
        {
            try
            {
                var appid = appId.ToString();
                var list = Settings.Default.favorites;
                if (value)
                {
                    if (!list.Contains(appid)) list.Add(appid);
                }
                else if (list.Contains(appid))
                {
                    list.Remove(appid);
                }
                Settings.Default.Save();
                PushState();
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> ToggleFavorite");
            }
        }

        /// <summary>Sends the settings dialog snapshot (including auth cookies).</summary>
        private void SendSettings()
        {
            try
            {
                PostMessage(new
                {
                    type = "settings",
                    sort = Settings.Default.sort,
                    fastMode = Settings.Default.fastMode,
                    oneThenMany = Settings.Default.OneThenMany,
                    onlyOneGameIdle = Settings.Default.OnlyOneGameIdle,
                    minToTray = Settings.Default.minToTray,
                    ignoreclient = Settings.Default.ignoreclient,
                    showUsername = Settings.Default.showUsername,
                    noSleep = Settings.Default.NoSleep,
                    shutdownOnDone = Settings.Default.ShutdownWindowsOnDone,
                    idleOnlyPlayed = Settings.Default.IdleOnlyPlayed,
                    sessionid = Settings.Default.sessionid,
                    steamLoginSecure = Settings.Default.steamLoginSecure,
                    steamparental = Settings.Default.steamparental,
                    accent = Settings.Default.accentColor,
                    language = Settings.Default.language
                });
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> SendSettings");
            }
        }

        /// <summary>Applies the settings dialog snapshot and persists it.</summary>
        private void SaveSettings(JObject msg)
        {
            try
            {
                Settings.Default.sort = (string)msg["sort"] ?? "default";
                Settings.Default.language = NormalizeUiLanguage((string)msg["language"]);

                var mode = (string)msg["mode"] ?? "fast";
                Settings.Default.fastMode = mode == "fast";
                Settings.Default.OneThenMany = mode == "onethenmany";
                Settings.Default.OnlyOneGameIdle = mode == "one";

                Settings.Default.minToTray = msg["minToTray"] != null && (bool)msg["minToTray"];
                Settings.Default.ignoreclient = msg["ignoreclient"] != null && (bool)msg["ignoreclient"];
                Settings.Default.showUsername = msg["showUsername"] != null && (bool)msg["showUsername"];
                Settings.Default.NoSleep = msg["noSleep"] != null && (bool)msg["noSleep"];
                Settings.Default.ShutdownWindowsOnDone = msg["shutdownOnDone"] != null && (bool)msg["shutdownOnDone"];
                Settings.Default.IdleOnlyPlayed = msg["idleOnlyPlayed"] != null && (bool)msg["idleOnlyPlayed"];

                var accent = (string)msg["accent"] ?? "blue";
                Settings.Default.accentColor = AccentColors.Contains(accent) ? accent : "blue";

                Settings.Default.Save();
                SortGamesList();

                if (idling) PreventSleepIfNeeded(); else AllowSleepIfNeeded();
                PushSteamStatus();
                if (SettingsChanged != null) SettingsChanged();
                Toast("success", "toast.settingsSaved", null, "Settings saved.");
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> SaveSettings");
                Toast("error", "toast.settingsSaveFailed", null, "Could not save the settings.");
            }

            PushState();
        }

        /// <summary>
        /// The language list offered by the legacy WinForms settings dialog.
        /// Values are stored in Settings.Default.language and shared with
        /// the light variant; an unknown or missing value keeps the current
        /// selection, "" means "system default".
        /// </summary>
        private static readonly string[] UiLanguages =
        {
            "English",
            "Chinese (Simplified, China)",
            "Chinese (Traditional, China)",
            "Czech",
            "Dutch",
            "Finnish",
            "French",
            "German",
            "Greek",
            "Hungarian",
            "Italian",
            "Japanese",
            "Korean",
            "Norwegian",
            "Polish",
            "Portuguese",
            "Portuguese (Brazil)",
            "Romanian",
            "Russian",
            "Spanish",
            "Swedish",
            "Thai",
            "Turkish",
            "Ukrainian",
            "Croatian"
        };

        private static string NormalizeUiLanguage(string value)
        {
            if (value == null) return Settings.Default.language;
            if (value.Length == 0) return string.Empty;   // system default
            foreach (var lang in UiLanguages)
                if (lang == value) return value;
            return Settings.Default.language;
        }

        /// <summary>Opens the LocalApplicationData folder like the original dialog's link.</summary>
        private static void OpenAppData()
        {
            try
            {
                Process.Start("explorer.exe",
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "\\IdleMasterExtended");
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> OpenAppData");
            }
        }

        /// <summary>
        /// Pushes a toast to the web UI. The message travels as a translation
        /// key (+ optional params) with the English text as fallback, so the
        /// frontend renders it in the user's language.
        /// </summary>
        public void Toast(string level, string key, object prm = null, string fallback = null)
        {
            try
            {
                if (core == null) return;
                var payload = new
                {
                    type = "toast",
                    level = level ?? "info",
                    key = key ?? string.Empty,
                    prm,
                    text = fallback ?? string.Empty
                };
                core.PostWebMessageAsString(JsonConvert.SerializeObject(payload));
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> Toast");
            }
        }

        public void PushState()
        {
            try
            {
                if (core == null) return;

                var gamesJson = games.Select(b => new
                {
                    appId = b.AppId,
                    name = string.IsNullOrWhiteSpace(b.Name) ? "App " + b.AppId : b.Name,
                    hours = Math.Round(b.HoursPlayed, 1),
                    remaining = b.RemainingCard,
                    idling = idleAppIds.Contains(b.AppId),
                    idleTimeLeft = idleTimeLeft.TryGetValue(b.AppId, out var timeLeft) ? timeLeft : 0
                }).ToList();

                var payload = new
                {
                    type = "state",
                    signedIn,
                    username,
                    language = Settings.Default.language,
                    showUsername = Settings.Default.showUsername,
                    steamRunning = lastSteamRunning,
                    idling,
                    fastMode = Settings.Default.fastMode,
                    loading,
                    games = gamesJson,
                    favorites = Settings.Default.favorites.Cast<string>().ToList(),
                    cardsRemaining = CardsRemaining(),
                    idlingCount = idleAppIds.Count,
                    session = new
                    {
                        minutes = statistics.getSessionMinutesIdled(),
                        cards = statistics.getSessionCardIdled()
                    }
                };

                core.PostWebMessageAsString(JsonConvert.SerializeObject(payload));
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "WebBackend -> PushState");
            }
        }

        #endregion
    }

    // Sleep-prevention P/Invoke, moved here from the removed legacy frmMain.cs
    // (the idling engine itself lives in this backend now).
    internal static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        internal static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);
        [FlagsAttribute]
        internal enum ExecutionState : uint
        {
            EsAwaymodeRequired = 0x00000040,
            EsContinuous = 0x80000000,
            EsDisplayRequired = 0x00000002,
            EsSystemRequired = 0x00000001
        }
    }
}