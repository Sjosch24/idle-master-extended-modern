using System;
using System.Windows.Forms;

namespace steam_idle
{
    public partial class FormSteamIdle : Form
    {
        public FormSteamIdle(long appid)
        {
            InitializeComponent();
            // The window is never displayed (see SetVisibleCore below) and the
            // artwork was purely decorative — skipping the CDN download keeps
            // every idler's startup fast and removes a network failure point.
        }

        private void FormSteamIdle_Load(object sender, EventArgs e)
        {

        }

        // The Web UI shows the idling status on its own header and cards, so
        // the "You're Now In-Game" window is never displayed. The message
        // loop keeps running and the idle session stays alive.
        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(false);
        }
    }
}
