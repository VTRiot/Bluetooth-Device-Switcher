using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Btds
{
    internal sealed class SwitchProgress : Form
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Timer timer = new Timer { Interval = 500 };
        private readonly Label stage = new Label();
        private readonly Label estimate = new Label();
        private readonly Label elapsed = new Label();
        private readonly ProgressBar progress = new ProgressBar();
        private readonly DashboardButton close = new DashboardButton();
        private readonly DashboardButton recovery = new DashboardButton();
        private readonly TableLayoutPanel layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true
        };
        private readonly Dictionary<int, Font> monitorFonts = new Dictionary<int, Font>();
        private int layoutDpi;
        private bool finished;
        private readonly MainWindow dashboard;

        public SwitchProgress(Form owner)
        {
            SuspendLayout();
            dashboard = owner as MainWindow;
            Text = "切替中";
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            ShowIcon = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ControlBox = false;
            AutoScaleMode = AutoScaleMode.None;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Font = owner.Font;
            BackColor = owner.BackColor;
            ForeColor = owner.ForeColor;

            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute));
            stage.Text = "この PC の接続を準備しています";
            estimate.Text = "完了の目安 10〜35秒";
            foreach (Label label in new[] { stage, estimate, elapsed })
            {
                label.AutoSize = true;
            }
            progress.Maximum = 3;
            progress.AccessibleName = "切替の進捗";
            progress.Dock = DockStyle.Fill;
            close.Text = "閉じる";
            close.AutoSize = true;
            close.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            close.Anchor = AnchorStyles.Right;
            close.Enabled = false;
            close.Visible = false;
            if (dashboard != null) dashboard.StyleSecondaryButton(close);
            close.Click += delegate { Close(); };
            recovery.AutoSize = true;
            recovery.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            recovery.Visible = false;
            if (dashboard != null) dashboard.StyleSecondaryButton(recovery);
            var actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft
            };
            actions.Controls.AddRange(new Control[] { close, recovery });
            layout.Controls.Add(stage);
            layout.Controls.Add(progress);
            layout.Controls.Add(estimate);
            layout.Controls.Add(elapsed);
            layout.Controls.Add(actions);
            Controls.Add(layout);
            timer.Tick += delegate { UpdateElapsed(); };
            UpdateElapsed();
            timer.Start();
            int ownerDpi = GetDpiForWindow(owner.Handle);
            ApplyMonitorLayout(ownerDpi > 0 ? ownerDpi : owner.DeviceDpi);
            ResumeLayout(false);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (dashboard != null) dashboard.ApplyCaptionTo(this);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            BeginInvoke((Action)delegate
            {
                if (!IsDisposed)
                {
                    int dpi = GetDpiForWindow(Handle);
                    ApplyMonitorLayout(dpi > 0 ? dpi : e.DeviceDpiNew);
                }
            });
        }

        [DllImport("user32.dll")]
        private static extern int GetDpiForWindow(IntPtr window);

        private void ApplyMonitorLayout(int dpi)
        {
            if (dpi == layoutDpi) return;
            layoutDpi = dpi;
            float scale = dpi / 96f;
            Font scaled;
            if (!monitorFonts.TryGetValue(dpi, out scaled))
            {
                scaled = new Font(Font.FontFamily, MainWindow.DashboardFontSize * dpi / 72f, GraphicsUnit.Pixel);
                monitorFonts.Add(dpi, scaled);
            }
            layout.SuspendLayout();
            Font = scaled;
            layout.Padding = new Padding((int)Math.Round(20 * scale));
            layout.ColumnStyles[0].Width = (int)Math.Round(365 * scale);
            foreach (Label label in new[] { stage, estimate, elapsed })
            {
                label.MaximumSize = new Size((int)Math.Round(355 * scale), 0);
                label.Margin = new Padding((int)Math.Round(3 * scale), (int)Math.Round(7 * scale),
                    (int)Math.Round(3 * scale), (int)Math.Round(7 * scale));
            }
            progress.Height = (int)Math.Round(16 * scale);
            close.MinimumSize = new Size((int)Math.Round(96 * scale), (int)Math.Round(36 * scale));
            recovery.MinimumSize = close.MinimumSize;
            layout.ResumeLayout(true);
        }

        public void ShowStep(int index, string message)
        {
            if (IsDisposed || finished) return;
            progress.Value = index;
            stage.Text = message;
        }

        public void Complete(string title, string message, bool success)
        {
            if (IsDisposed) return;
            finished = true;
            timer.Stop();
            if (success)
            {
                Close();
                return;
            }
            UpdateElapsed();
            Text = title;
            stage.Text = message;
            estimate.Visible = false;
            progress.Visible = false;
            ControlBox = true;
            close.Enabled = true;
            close.Visible = true;
            AcceptButton = close;
        }

        internal void OfferSoundSettings(Action open)
        {
            recovery.Text = "サウンド設定を開く";
            recovery.Click += delegate { open(); Close(); };
            recovery.Visible = true;
        }

        private void UpdateElapsed()
        {
            int seconds = (int)clock.Elapsed.TotalSeconds;
            elapsed.Text = "経過 " + seconds + " 秒";
            if (!finished && seconds >= 35) estimate.Text = "目安を過ぎました。応答を待っています。";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
            if (disposing)
            {
                foreach (Font font in monitorFonts.Values) font.Dispose();
                monitorFonts.Clear();
            }
        }
    }
}
