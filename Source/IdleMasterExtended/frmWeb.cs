using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace IdleMasterExtended
{
    /// <summary>
    /// Modern WebView2-based main window. Hosts the embedded web UI
    /// (served from app://local/) and owns the <see cref="WebBackend"/> service.
    /// </summary>
    public class frmWeb : Form
    {
        private const string AppScheme = "https://appassets.example/";

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_CAPTION_COLOR = 35;
        private const int DWMWA_TEXT_COLOR = 36;
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        private const int DMWB_BACKDROP_NONE = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);

        private WebView2 webView;
        private CoreWebView2Environment environment;
        private int webViewRecoveries = 0;
        private WebBackend backend;
        private NotifyIcon trayIcon;
        private string lastTheme = "dark";
        private bool backendStarted;

        // In-window Steam sign-in panel (never a separate popup window)
        private const string SteamLoginUrl = "https://steamcommunity.com/my";
        private Panel steamLoginPanel;
        private WebView2 steamLoginWeb;
        private Timer steamLoginPoll;
        private bool steamLoginOpen;
        private bool steamLoginBusy;

        public frmWeb()
        {
            Text = "Idle Master Extended Modern";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1280, 840);
            MinimumSize = new Size(960, 600);
            BackColor = Color.FromArgb(15, 17, 21);

            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { /* keep default */ }

            // Tray support for the "Minimize to system tray" setting.
            var menu = new ContextMenuStrip();
            menu.Items.Add("Show window", null, (s, e) => RestoreFromTray());
            menu.Items.Add("Exit", null, (s, e) => Close());
            trayIcon = new NotifyIcon
            {
                Icon = Icon ?? SystemIcons.Application,
                Text = "Idle Master Extended Modern",
                Visible = Properties.Settings.Default.minToTray,
                ContextMenuStrip = menu
            };
            trayIcon.DoubleClick += (s, e) => RestoreFromTray();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            // DWM can drop the caption tint on window state changes; re-apply
            // the last web theme so the title bar stays the same color as
            // the web UI top bar (continuous design).
            ApplyCaptionColor(lastTheme);
            if (trayIcon == null) return;
            trayIcon.Visible = Properties.Settings.Default.minToTray;
            if (WindowState == FormWindowState.Minimized && Properties.Settings.Default.minToTray)
            {
                ShowInTaskbar = false;
                Hide();
            }
        }

        private void RestoreFromTray()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            await InitWebViewAsync();
        }

        private async Task InitWebViewAsync()
        {
            webView = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(webView);

            // Browser cache/profile lives in LocalAppData (it is machine-local
            // data, never Roaming) with a hard cap on the disk cache so the
            // EBWebView folder cannot grow without bound.
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "IdleMasterExtended", "WebView2");
            var envOptions = new CoreWebView2EnvironmentOptions
            {
                // Force sRGB so Chromium does not color-manage the UI through
                // the display ICC profile. The native DWM title bar renders
                // colors raw; without this the web top bar came out ~1 level
                // off the caption and the seam was visible on close inspection.
                AdditionalBrowserArguments = "--disk-cache-size=52428800 --force-color-profile=srgb"
            };

            try
            {
                environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder, envOptions);
                await webView.EnsureCoreWebView2Async(environment);

                webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                // DevTools would expose the postMessage bridge (and with it
                // the raw session cookies returned by getSettings) — keep it
                // closed in the public build.
                webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                webView.CoreWebView2.Settings.IsZoomControlEnabled = false;
                webView.CoreWebView2.ProcessFailed += Web_ProcessFailed;

                backend = new WebBackend(this, webView.CoreWebView2);
                backend.ThemeChanged = ApplyCaptionColor;
                backend.SettingsChanged = () =>
                {
                    if (trayIcon != null) trayIcon.Visible = Properties.Settings.Default.minToTray;
                };
                backend.SteamLoginRequested += ShowSteamLogin;
                ApplyCaptionColor("dark");

                webView.CoreWebView2.WebResourceRequested += ServeEmbeddedAsset;
                webView.CoreWebView2.NavigationCompleted += Core_NavigationCompleted;

                // The UI is served from a physical folder via virtual host mapping:
                // the embedded assets are unpacked outside the build output on every start.
                var wwwFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "IdleMasterExtended", "www");
                Directory.CreateDirectory(wwwFolder);
                foreach (var asset in WebBackend.GetAssets())
                {
                    var target = Path.Combine(wwwFolder, asset.Key);
                    // Only rewrite when the content actually changed.
                    if (!FilesIdentical(target, asset.Value))
                        File.WriteAllBytes(target, asset.Value);
                }

                webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "appassets.example", wwwFolder, CoreWebView2HostResourceAccessKind.Deny);
                webView.CoreWebView2.AddWebResourceRequestedFilter("https://appassets.example/*", CoreWebView2WebResourceContext.All);

                webView.CoreWebView2.Navigate(AppScheme + "index.html");
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "frmWeb -> OnLoad -> WebView2 initialization failed");
                var answer = MessageBox.Show(this,
                    "The WebView2 runtime could not be initialized.\n\n" +
                    "It is preinstalled on Windows 11 and most Windows 10 PCs. " +
                    "If this computer lacks it, install it from Microsoft.\n\n" +
                    "Open the Microsoft download page now?\n\n(" + ex.Message + ")",
                    "Idle Master Extended Modern", MessageBoxButtons.YesNo, MessageBoxIcon.Error);
                if (answer == DialogResult.Yes)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(
                            "https://developer.microsoft.com/microsoft-edge/webview2/")
                            { UseShellExecute = true });
                    }
                    catch { /* best effort */ }
                }
                Close();
            }
        }

        /// <summary>
        /// The Chromium browser process can crash on startup (the classic
        /// fallout of an unclean shutdown is a broken compositor/GPU cache:
        /// the window renders black or partially and never recovers). Without
        /// a handler the app just shows a dead black window; instead, log the
        /// failure and rebuild the web view, dropping the GPU cache first.
        /// </summary>
        private void Web_ProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            Logger.Exception(new Exception("WebView2 browser process failed (" +
                e.ProcessFailedKind + ")"), "frmWeb -> Web_ProcessFailed");
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke((Action)(async () =>
            {
                if (webViewRecoveries >= 2)
                {
                    var retry = MessageBox.Show(this,
                        "The embedded browser keeps crashing.\n\nRetry initializing the interface?",
                        "Idle Master Extended Modern", MessageBoxButtons.RetryCancel, MessageBoxIcon.Error);
                    if (retry != DialogResult.Retry)
                    {
                        Close();
                        return;
                    }
                    webViewRecoveries = 0;
                }
                else
                {
                    webViewRecoveries++;
                }
                await RecoverWebViewAsync();
            }));
        }

        private async Task RecoverWebViewAsync()
        {
            try
            {
                if (webView != null)
                {
                    Controls.Remove(webView);
                    webView.Dispose();
                    webView = null;
                }
            }
            catch { /* best effort */ }

            // A corrupted GPU cache is the usual fallout of an unclean browser
            // kill; deleting it gives the relaunched browser a clean
            // compositor state. It is a cache: nothing user-visible is lost.
            try
            {
                var gpuCache = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "IdleMasterExtended", "WebView2", "EBWebView", "GPU Cache");
                if (Directory.Exists(gpuCache)) Directory.Delete(gpuCache, true);
            }
            catch { /* best effort */ }

            backend = null;
            backendStarted = false;
            await InitWebViewAsync();
        }

        private async void Core_NavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            Trace("NavigationCompleted success=" + e.IsSuccess + " uri=" + SafeSource());
            // Run the backend start exactly once — re-navigating (F5 with
            // DevTools, location changes) must not restart the whole flow.
            if (backend == null || !e.IsSuccess || backendStarted) return;
            backendStarted = true;
            try
            {
                await backend.StartAsync();
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "frmWeb -> Core_NavigationCompleted -> backend.StartAsync");
            }
        }

        private void ServeEmbeddedAsset(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                var uri = e.Request.Uri;
                Trace("WebResourceRequested " + uri);
                if (string.IsNullOrEmpty(uri) || !uri.StartsWith(AppScheme, StringComparison.OrdinalIgnoreCase))
                    return;

                var path = uri.Substring(AppScheme.Length);
                var queryIndex = path.IndexOf('?');
                if (queryIndex >= 0) path = path.Substring(0, queryIndex);
                if (string.IsNullOrWhiteSpace(path)) path = "index.html";

                var bytes = WebBackend.GetAsset(path);
                // The assets are unpacked outside the build output on every
                // start, so they must never be cached between sessions or the
                // UI keeps running stale CSS/JS.
                const string noStore = "\r\nCache-Control: no-store";

                if (bytes == null)
                {
                    Trace("  -> 404 for '" + path + "'");
                    e.Response = webView.CoreWebView2.Environment.CreateWebResourceResponse(
                        null, 404, "Not Found",
                        "Content-Type: text/plain; charset=utf-8" + noStore);
                    return;
                }

                Trace("  -> 200 '" + path + "' (" + bytes.Length + " bytes)");
                e.Response = webView.CoreWebView2.Environment.CreateWebResourceResponse(
                    new MemoryStream(bytes), 200, "OK",
                    "Content-Type: " + WebBackend.GetContentType(path) + noStore);
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "frmWeb -> ServeEmbeddedAsset");
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (backend != null)
            {
                try { backend.Dispose(); } catch { /* ignore */ }
                backend = null;
            }
            if (trayIcon != null)
            {
                try { trayIcon.Visible = false; trayIcon.Dispose(); } catch { /* ignore */ }
                trayIcon = null;
            }
            if (steamLoginPoll != null) { steamLoginPoll.Dispose(); steamLoginPoll = null; }
            if (steamLoginWeb != null) { try { steamLoginWeb.Dispose(); } catch { /* ignore */ } steamLoginWeb = null; }
            steamLoginPanel = null;
            base.OnFormClosed(e);
        }

        private static void Trace(string message)
        {
#if DEBUG
            try
            {
                File.AppendAllText(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ime-webui-debug.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine);
            }
            catch { /* tracing is best-effort */ }
#endif
        }

        /// <summary>True when the file already holds exactly these bytes.</summary>
        private static bool FilesIdentical(string path, byte[] bytes)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var existing = File.ReadAllBytes(path);
                if (existing.Length != bytes.Length) return false;
                for (int i = 0; i < existing.Length; i++)
                    if (existing[i] != bytes[i]) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Paints the native Windows title bar with the same color as the web UI
        /// top bar so window chrome and app look unified. Follows the theme.
        /// </summary>
        private void ApplyCaptionColor(string theme)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;

                lastTheme = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase)
                    ? "light" : "dark";
                bool light = lastTheme == "light";

                // Light caption buttons on dark themes, dark ones on light themes
                int darkMode = light ? 0 : 1;
                DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                // Matches the web UI top bar exactly: dark #171A22, light #FCFDFD
                // (COLORREF is BGR — hence the swapped byte order)
                uint caption = light ? 0x00FDFDFCu : 0x00221A17u;
                DwmSetWindowAttribute(Handle, DWMWA_CAPTION_COLOR, ref caption, sizeof(uint));

                // Dark: #E8EAED, light: #1B2838
                int text = light ? 0x0038281B : 0x00EDEAE8;
                DwmSetWindowAttribute(Handle, DWMWA_TEXT_COLOR, ref text, sizeof(int));

                // Opt out of the Windows 11 Mica backdrop: its transparency
                // lets the wallpaper bleed through the caption tint and
                // breaks the continuous color with the web top bar.
                // Backdrop type 2 = none (fully opaque window).
                int backdropNone = DMWB_BACKDROP_NONE;
                DwmSetWindowAttribute(Handle, DWMWA_SYSTEMBACKDROP_TYPE,
                    ref backdropNone, sizeof(int));
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "frmWeb -> ApplyCaptionColor");
            }
        }

        #region Steam sign-in panel

        /// <summary>
        /// Shows the embedded Steam sign-in panel inside this window (no
        /// popup): the official login page runs in a second WebView2 that
        /// shares the main browser environment, so the session lives in the
        /// app profile and a later sign-in can complete all by itself.
        /// </summary>
        private void ShowSteamLogin()
        {
            // The local-session path raises this event after an await, so the
            // call can arrive off the UI thread.
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(ShowSteamLogin)); } catch { /* form is closing */ }
                return;
            }
            if (steamLoginOpen || IsDisposed) return;
            steamLoginOpen = true;

            if (steamLoginPanel == null)
            {
                steamLoginPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Visible = false };

                steamLoginWeb = new WebView2 { Dock = DockStyle.Fill };

                var back = new Button
                {
                    Text = "← Back",
                    Size = new Size(88, 32),
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.FromArgb(23, 26, 34),
                    ForeColor = Color.White,
                    TabStop = false
                };
                back.FlatAppearance.BorderColor = Color.FromArgb(64, 70, 86);
                back.FlatAppearance.BorderSize = 1;
                back.FlatAppearance.MouseOverBackColor = Color.FromArgb(40, 44, 54);
                back.Click += (s, e) => CloseSteamLoginPanel(notifyCancelled: true);

                steamLoginPanel.Controls.Add(steamLoginWeb);
                steamLoginPanel.Controls.Add(back);
                // The WebView2 docks over the whole panel; without this the
                // button sits behind it and the user can never get back.
                back.BringToFront();

                void PositionBack()
                {
                    back.Location = new Point(
                        Math.Max(8, steamLoginPanel.ClientSize.Width - back.Width - 12),
                        10);
                }
                steamLoginPanel.SizeChanged += (s, e) => PositionBack();
                PositionBack();

                Controls.Add(steamLoginPanel);

                steamLoginPoll = new Timer { Interval = 800 };
                steamLoginPoll.Tick += (s, e) => _ = TryCaptureSteamLoginAsync();
            }

            steamLoginPanel.BringToFront();
            steamLoginPanel.Show();
            _ = InitSteamLoginWebAsync();
        }

        private async Task InitSteamLoginWebAsync()
        {
            try
            {
                if (steamLoginWeb.CoreWebView2 == null)
                {
                    await steamLoginWeb.EnsureCoreWebView2Async(environment);
                    if (!steamLoginOpen || IsDisposed) return;

                    var settings = steamLoginWeb.CoreWebView2.Settings;
                    settings.AreDefaultContextMenusEnabled = false;
                    settings.IsStatusBarEnabled = false;
                    settings.AreDevToolsEnabled = false;
                    steamLoginWeb.CoreWebView2.ProcessFailed += SteamLogin_ProcessFailed;
                    steamLoginWeb.CoreWebView2.NavigationCompleted += (s, a) => _ = TryCaptureSteamLoginAsync();
                }

                if (!steamLoginOpen) return;
                steamLoginWeb.CoreWebView2.Navigate(SteamLoginUrl);
                steamLoginPoll.Start();
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "frmWeb -> InitSteamLoginWebAsync");
                CloseSteamLoginPanel(notifyCancelled: false);
                backend?.NotifyLoginError("login.pageLoadFailed",
                    "The embedded Steam sign-in page could not be loaded.");
            }
        }

        private void SteamLogin_ProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            Logger.Exception(new Exception("Steam sign-in browser process failed (" +
                e.ProcessFailedKind + ")"),
                "frmWeb -> SteamLogin_ProcessFailed");
            if (steamLoginOpen)
            {
                CloseSteamLoginPanel(notifyCancelled: false);
                backend?.NotifyLoginError("login.pageCrashed",
                    "The embedded Steam sign-in page crashed. Please try again.");
            }
        }

        /// <summary>
        /// Polls the shared browser profile for the steamLoginSecure cookie
        /// Steam sets once the login completes (or finds it immediately when
        /// the profile is already signed in) and hands the cookies over.
        /// </summary>
        private async Task TryCaptureSteamLoginAsync()
        {
            if (!steamLoginOpen || steamLoginBusy) return;
            var core = steamLoginWeb != null && !steamLoginWeb.IsDisposed ? steamLoginWeb.CoreWebView2 : null;
            if (core == null) return;

            steamLoginBusy = true;
            try
            {
                IReadOnlyList<CoreWebView2Cookie> cookies;
                try
                {
                    cookies = await core.CookieManager.GetCookiesAsync(SteamLoginUrl);
                }
                catch
                {
                    return; // page still navigating or runtime busy
                }

                CoreWebView2Cookie login = null;
                foreach (var cookie in cookies)
                    if (cookie.Name == "steamLoginSecure" && !string.IsNullOrEmpty(cookie.Value))
                    {
                        login = cookie;
                        break;
                    }
                if (login == null) return;

                var sessionId = string.Empty;
                var steamParental = string.Empty;
                var steamRememberLogin = string.Empty;
                var steamMachineAuth = string.Empty;
                foreach (var cookie in cookies)
                {
                    if (cookie.Name == "sessionid") sessionId = cookie.Value ?? string.Empty;
                    else if (cookie.Name == "steamparental") steamParental = cookie.Value ?? string.Empty;
                    else if (cookie.Name == "steamRememberLogin") steamRememberLogin = cookie.Value ?? string.Empty;
                    else if (cookie.Name.StartsWith("steamMachineAuth", StringComparison.Ordinal)) steamMachineAuth = cookie.Value ?? string.Empty;
                }

                steamLoginPoll.Stop();
                steamLoginOpen = false;
                steamLoginPanel.Visible = false;

                backend?.CompleteSteamLogin(sessionId, login.Value, steamParental,
                    steamRememberLogin, steamMachineAuth);
            }
            finally
            {
                steamLoginBusy = false;
            }
        }

        private void CloseSteamLoginPanel(bool notifyCancelled)
        {
            if (steamLoginPoll != null) steamLoginPoll.Stop();
            steamLoginOpen = false;
            if (steamLoginPanel != null) steamLoginPanel.Visible = false;
            if (notifyCancelled && backend != null) backend.NotifyLoginCancelled();
        }

        #endregion

        private string SafeSource()
        {
            try { return webView == null || webView.CoreWebView2 == null ? "(no core)" : webView.CoreWebView2.Source; }
            catch { return "(unreadable)"; }
        }
    }
}