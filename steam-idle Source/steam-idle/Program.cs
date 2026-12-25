using System;
using System.Windows.Forms;
using Steamworks;

namespace steam_idle
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Never crash on a malformed launch: the parent app logs nothing
            // when this exits silently, but a stack trace dialog would be
            // worse than a no-op.
            if (args == null || args.Length == 0) return;

            long appId;
            if (!long.TryParse(args[0], out appId)) return;

            Environment.SetEnvironmentVariable("SteamAppId", appId.ToString());

            if (!SteamAPI.Init())
            {
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new FormSteamIdle(appId));
        }
    }
}