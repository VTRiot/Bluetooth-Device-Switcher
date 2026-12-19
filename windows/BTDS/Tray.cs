using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Btds
{
    internal sealed partial class MainWindow
    {
        private NotifyIcon tray;
        private ContextMenuStrip trayMenu;
        private bool exiting;
        private bool trayStartup;

        private void InitializeTray(bool startInTray)
        {
            trayStartup = startInTray;
            trayMenu = new ContextMenuStrip { Renderer = new DashboardMenuRenderer(Colors) };
            trayMenu.Items.Add("BTDS を開く", null, delegate { ShowFromTray(); });
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("Exit", null, delegate { exiting = true; Close(); });
            tray = new NotifyIcon { Icon = windowIcon, Text = Text, ContextMenuStrip = trayMenu };
            tray.DoubleClick += delegate { ShowFromTray(); };
            Resize += delegate
            {
                if (tray.Visible && WindowState == FormWindowState.Minimized) Hide();
            };
        }

        protected override void SetVisibleCore(bool value)
        {
            // Keep the window hidden at sign-in without giving it minimized restore bounds.
            if (value && trayStartup) return;
            base.SetVisibleCore(value);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && tray != null && tray.Visible && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
            base.OnFormClosing(e);
        }

        internal void ShowFromTray()
        {
            trayStartup = false;
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            RestoreToScreen();
            Show();
            RestoreToScreen();
            Activate();
        }

        private void RestoreToScreen()
        {
            var caption = new Rectangle(Left, Top, Width, SystemInformation.CaptionHeight);
            if (Screen.AllScreens.Any(screen =>
            {
                var visible = Rectangle.Intersect(caption, screen.WorkingArea);
                return visible.Width >= SystemInformation.MinimumWindowSize.Width
                    && visible.Height >= caption.Height;
            })) return;

            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2),
                area.Top + Math.Max(0, (area.Height - Height) / 2));
        }

        private void DisposeTray()
        {
            if (tray == null) return;
            tray.Visible = false;
            tray.Dispose();
            trayMenu.Dispose();
            tray = null;
        }
    }
}
