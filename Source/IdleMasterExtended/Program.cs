using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace IdleMasterExtended
{
    static class Program
    {
        private const string SingleInstanceMutex = "IdleMasterExtended_SingleInstance";

        private const int SW_RESTORE = 9;

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // Single instance: a second launch would fight over the shared
            // WebView2 folder and the user settings, and both instances
            // would kill each other's steam-idle processes.
            using (var mutex = new Mutex(true, SingleInstanceMutex, out bool createdNew))
            {
                if (!createdNew)
                {
                    ActivateRunningInstance();
                    return;
                }

                // One-time DPAPI migration: re-encrypt legacy plaintext credentials in
                // user.config before any UI code reads them, so the file at rest holds
                // ciphertext for the sensitive keys (see SecureSettings).
                try
                {
                    if (Properties.Settings.Default.MigrateSensitiveSettingsToCipher())
                        Properties.Settings.Default.Save();
                }
                catch (Exception ex)
                {
                    // Best effort: plaintext values still work via the pass-through path.
                    Logger.Exception(ex, "DPAPI migration failed");
                }

                Application.ThreadException += (o, a) => Logger.Exception(a.Exception);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                Application.Run(new frmWeb());
            }
        }

        /// <summary>Brings the already-running instance's window to the front.</summary>
        private static void ActivateRunningInstance()
        {
            try
            {
                foreach (var process in Process.GetProcessesByName("IdleMasterExtended"))
                {
                    // This second instance has no window yet — skip it.
                    process.Refresh();
                    if (process.MainWindowHandle == IntPtr.Zero) continue;

                    ShowWindow(process.MainWindowHandle, SW_RESTORE);
                    SetForegroundWindow(process.MainWindowHandle);
                    return;
                }
            }
            catch { /* best effort — the second instance just exits */ }
        }
    }
}
