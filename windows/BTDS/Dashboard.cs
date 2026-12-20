using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Btds
{
    internal sealed partial class MainWindow
    {
        private readonly Panel divider = new Panel();
        private readonly DashboardGlyph speaker = new DashboardGlyph();
        private readonly Label deviceTitle = new Label();
        private readonly Label deviceSummary = new Label();
        private readonly DashboardButton manage = new DashboardButton();
        private readonly ContextMenuStrip preferences = new ContextMenuStrip();
        private readonly ContextMenuStrip endpointMenu = new ContextMenuStrip();
        private readonly ToolStripMenuItem[] themes = new ToolStripMenuItem[3];
        private int appearanceMode;
        private DashboardPalette palette;

        private void BuildDashboard()
        {
            using (var options = Registry.CurrentUser.OpenSubKey(OptionsKey))
            {
                object stored = options == null ? null : options.GetValue("Theme");
                appearanceMode = stored is int && (int)stored >= 0 && (int)stored <= 2 ? (int)stored : 0;
            }

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 1));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 71));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(layout);

            var sidebar = Column(new Padding(18, 19, 18, 16));
            sidebar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sidebar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            sidebar.Controls.Add(Heading("登録済み機器"), 0, 0);
            ConfigureList(registeredList, "登録済み機器", 58);
            sidebar.Controls.Add(registeredList, 0, 1);
            ConfigureButton(manage, "機器・端末を管理", () => preferences.Show(manage, new Point(0, manage.Height)));
            manage.MinimumSize = new Size(0, 52);
            manage.TextAlign = ContentAlignment.MiddleLeft;
            manage.Dock = DockStyle.Fill;
            sidebar.Controls.Add(manage, 0, 2);
            layout.Controls.Add(sidebar, 0, 0);
            divider.Margin = Padding.Empty;
            divider.Dock = DockStyle.Fill;
            layout.Controls.Add(divider, 1, 0);

            var main = Column(new Padding(28, 20, 28, 16));
            main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(main, 2, 0);

            var hero = Column(new Padding(0, 3, 0, 18));
            hero.AutoSize = true;
            hero.RowStyles.Add(new RowStyle(SizeType.Absolute, 65));
            hero.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            hero.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            speaker.Dock = DockStyle.Fill;
            speaker.Margin = Padding.Empty;
            speaker.AccessibleRole = AccessibleRole.Graphic;
            speaker.AccessibleName = "音声機器";
            hero.Controls.Add(speaker, 0, 0);
            deviceTitle.Dock = DockStyle.Fill;
            deviceTitle.TextAlign = ContentAlignment.MiddleCenter;
            deviceTitle.Font = new Font(Font.FontFamily, 24, FontStyle.Bold);
            deviceTitle.AutoSize = true;
            deviceTitle.AutoEllipsis = true;
            hero.Controls.Add(deviceTitle, 0, 1);
            deviceSummary.Dock = DockStyle.Fill;
            deviceSummary.TextAlign = ContentAlignment.TopCenter;
            deviceSummary.Font = new Font(Font.FontFamily, 11, FontStyle.Regular);
            deviceSummary.AutoSize = true;
            hero.Controls.Add(deviceSummary, 0, 2);
            main.Controls.Add(hero, 0, 0);

            var endpointHeader = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty, ColumnCount = 2
            };
            endpointHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            endpointHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            endpointHeader.Controls.Add(Heading("登録済み端末の接続状態"), 0, 0);
            ConfigureButton(refresh, "更新", async delegate { await RefreshDevices(); });
            refresh.MinimumSize = new Size(96, 36);
            refresh.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            refresh.Margin = Padding.Empty;
            endpointHeader.Controls.Add(refresh, 1, 0);
            main.Controls.Add(endpointHeader, 0, 1);
            ConfigureList(endpointList, "登録済み端末・切替元", 54);
            main.Controls.Add(endpointList, 0, 2);
            endpointList.Items.Add("この PC");
            endpointList.SelectionMode = SelectionMode.None;
            endpointList.MouseClick += async delegate(object sender, MouseEventArgs e)
            {
                int index = endpointList.IndexFromPoint(e.Location);
                var device = registeredList.SelectedItem as BluetoothDevice;
                if (e.Button != MouseButtons.Left || index < 0 || device == null || peers == null) return;
                var item = endpointList.Items[index];
                var row = endpointList.GetItemRectangle(index);
                row.Width = endpointList.ClientSize.Width;
                var card = DashboardCard(endpointList, row);
                int width = EndpointBadgeWidth(endpointList, card, EndpointStatus(item));
                var toggle = PinBounds(endpointList, card, width);
                toggle.Inflate(endpointList.LogicalToDeviceUnits(5), endpointList.LogicalToDeviceUnits(10));
                if (!toggle.Contains(e.Location)) return;
                var peer = item as PeerEndpoint;
                string endpoint = peer == null ? Multipoint.Local : peer.Address;
                await SetFixedEndpoint(FixedEndpoint(DeviceKey(device)) == endpoint ? "" : endpoint);
            };
            endpointList.ContextMenuStrip = endpointMenu;
            var copyRow = new ToolStripMenuItem("この行をコピー");
            endpointMenu.Items.Add(copyRow);
            endpointMenu.Items.Add("端末一覧をコピー", null, delegate { CopyEndpoints(endpointList.Items.Cast<object>()); });
            int contextRow = -1;
            endpointMenu.Opening += delegate
            {
                contextRow = endpointList.IndexFromPoint(endpointList.PointToClient(Cursor.Position));
                copyRow.Enabled = contextRow >= 0;
            };
            copyRow.Click += delegate
            {
                if (contextRow >= 0 && contextRow < endpointList.Items.Count)
                    CopyEndpoints(new[] { endpointList.Items[contextRow] });
            };
            endpointList.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (!e.Control || e.KeyCode != Keys.C) return;
                CopyEndpoints(endpointList.Items.Cast<object>());
                e.SuppressKeyPress = true;
            };
            ResizeEnd += delegate
            {
                registeredList.Invalidate();
                endpointList.Invalidate();
            };
            registeredList.SelectedIndexChanged += delegate { ShowDeviceStatus(); };

            status.AutoSize = true;
            status.Margin = new Padding(0, 4, 0, 4);
            main.SizeChanged += delegate { status.MaximumSize = new Size(Math.Max(1, main.DisplayRectangle.Width - 2), 0); };
            main.Controls.Add(status, 0, 3);
            ConfigureButton(take, "この PC で使う", async delegate { await TakeDevice(); });
            take.Font = new Font(Font.FontFamily, 16, FontStyle.Bold);
            take.Dock = DockStyle.Fill;
            take.MinimumSize = new Size(0, 52);
            take.Margin = new Padding(0, 8, 0, 3);
            main.Controls.Add(take, 0, 4);

            var recovery = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            ConfigureButton(drop, "この PC から切断", async delegate { await DropDevice(); });
            ConfigureButton(soundSettings, "サウンド設定を開く", OpenSoundSettings);
            recovery.Controls.AddRange(new Control[] { drop, soundSettings });
            main.Controls.Add(recovery, 0, 5);
            drop.Visible = soundSettings.Visible = false;

            add.Enabled = false;
            add.Click += delegate { ShowPairedDevices(); };
            peerSettings.Click += delegate { ConfigurePeers(); };
            var menuSettings = new ToolStripMenuItem("プリファレンス");
            var themeMenu = new ToolStripMenuItem("配色");
            string[] names = { "システムに合わせる", "ライト", "ダーク" };
            for (int index = 0; index < names.Length; index++)
            {
                int mode = index;
                themes[index] = new ToolStripMenuItem(names[index]);
                themes[index].Click += delegate
                {
                    appearanceMode = mode;
                    using (var options = Registry.CurrentUser.CreateSubKey(OptionsKey))
                        options.SetValue("Theme", mode);
                    ApplyTheme();
                };
                themeMenu.DropDownItems.Add(themes[index]);
            }
            menuSettings.DropDownItems.Add(themeMenu);
            menuSettings.DropDownItems.Add("起動設定", null, delegate { StartupSettings.ShowFor(this); });
            preferences.Items.AddRange(new ToolStripItem[]
            {
                add, peerSettings, new ToolStripMenuItem("接続を残す端末…", null, delegate { ConfigureMultipoint(); }), new ToolStripSeparator(),
                new ToolStripMenuItem("Bluetooth 設定を開く", null, delegate { OpenBluetoothSettings(); }),
                new ToolStripMenuItem("サウンド設定を開く", null, delegate { OpenSoundSettings(); }),
                new ToolStripSeparator(), menuSettings
            });
            manage.ContextMenuStrip = preferences;
            RefreshDashboardSummary();
        }

        private static TableLayoutPanel Column(Padding padding)
        {
            var column = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, Padding = padding, Margin = Padding.Empty
            };
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return column;
        }

        private Label Heading(string title)
        {
            return new Label
            {
                Text = title, Font = new Font(Font.FontFamily, 13, FontStyle.Bold), Dock = DockStyle.Fill, AutoSize = true,
                TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(2, 0, 0, 0)
            };
        }

        private void ConfigureList(ListBox list, string heading, int rowHeight)
        {
            list.AccessibleName = heading;
            list.Dock = DockStyle.Fill;
            list.Margin = Padding.Empty;
            list.IntegralHeight = false;
            list.BorderStyle = BorderStyle.None;
            list.DrawMode = DrawMode.OwnerDrawFixed;
            Action updateRowHeight = () => list.ItemHeight = Math.Min(255, list.LogicalToDeviceUnits(rowHeight));
            updateRowHeight();
            list.HandleCreated += delegate { updateRowHeight(); };
            list.DpiChangedAfterParent += delegate { updateRowHeight(); list.Invalidate(); };
            list.ClientSizeChanged += delegate { list.Invalidate(); };
            list.Font = new Font(Font.FontFamily, 12, FontStyle.Bold);
            list.DrawItem += DrawDashboardRow;
        }

        private void DrawDashboardRow(object sender, DrawItemEventArgs e)
        {
            var list = (ListBox)sender;
            if (e.Index < 0 || e.Index >= list.Items.Count) return;
            Func<int, int> px = list.LogicalToDeviceUnits;
            bool selected = list == registeredList && (e.State & DrawItemState.Selected) != 0;
            // During a resize, the owner-draw notification can describe the previous width.
            var row = new Rectangle(0, e.Bounds.Top, list.ClientSize.Width, e.Bounds.Height);
            using (var clear = new SolidBrush(list.BackColor)) e.Graphics.FillRectangle(clear, row);
            var card = DashboardCard(list, row);
            if (card.Width <= 0 || card.Height <= 0) return;
            var item = list.Items[e.Index];
            bool device = list == registeredList;
            bool local = !device && item is string;
            string hint = device ? "" : EndpointStatus(item);
            bool connected = hint == "接続中";
            Color fill = connected ? (local ? palette.LocalConnection : palette.PeerConnection)
                : selected ? palette.Selected : palette.Surface;
            Color accent = connected ? (local ? palette.LocalConnectionAccent : palette.PeerConnectionAccent)
                : selected ? palette.Accent : palette.Border;
            Drawing.FillCard(e.Graphics, card, px(10), fill, accent);
            var icon = device ? DashboardMark.Speaker : local ? DashboardMark.Computer : DashboardMark.Peer;
            int iconSize = px(23);
            Drawing.DrawMark(e.Graphics, new Rectangle(card.Left + px(13), card.Top + (card.Height - iconSize) / 2, iconSize, iconSize),
                icon, selected || connected ? accent : palette.Muted);
            int hintWidth = hint.Length == 0 ? 0 : EndpointBadgeWidth(list, card, hint);
            var audio = registeredList.SelectedItem as BluetoothDevice;
            bool showPin = !device && audio != null && peers != null;
            int textRight = card.Right - px(12);
            int nameRight = hintWidth == 0 ? textRight : textRight - hintWidth - px(showPin ? 47 : 8);
            int nameX = card.Left + px(42);
            var caption = new Rectangle(nameX, card.Top, Math.Max(1, nameRight - nameX), card.Height);
            TextRenderer.DrawText(e.Graphics, item.ToString(), list.Font, caption, palette.Text,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (hintWidth != 0)
            {
                var badge = new Rectangle(textRight - hintWidth, card.Top, hintWidth, card.Height);
                TextRenderer.DrawText(e.Graphics, hint, Font, badge, connected ? accent : palette.Muted,
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.Right
                    | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            if (showPin)
            {
                var peer = item as PeerEndpoint;
                bool pinned = FixedEndpoint(DeviceKey(audio)) == (peer == null ? Multipoint.Local : peer.Address);
                var track = PinBounds(list, card, hintWidth);
                Color trackColor = pinned ? Color.FromArgb(0xF2, 0x6A, 0x19) : palette.Muted;
                Drawing.FillCard(e.Graphics, track, track.Height / 2, trackColor, trackColor);
                int knobSize = track.Height - px(4);
                int knobX = pinned ? track.Right - knobSize - px(2) : track.Left + px(2);
                using (var knob = new SolidBrush(Color.White))
                    e.Graphics.FillEllipse(knob, knobX, track.Top + px(2), knobSize, knobSize);
            }
            if (device && (e.State & DrawItemState.Focus) != 0)
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(card, -4, -4), palette.Text, palette.Selected);
        }

        private static Rectangle DashboardCard(ListBox list, Rectangle row)
        {
            var card = Rectangle.Inflate(row, -list.LogicalToDeviceUnits(2), -list.LogicalToDeviceUnits(3));
            card.Width--;
            card.Height--;
            return card;
        }

        private int EndpointBadgeWidth(ListBox list, Rectangle card, string hint)
        {
            return Math.Min(card.Width / 2, Math.Max(list.LogicalToDeviceUnits(90),
                TextRenderer.MeasureText(hint, Font).Width + list.LogicalToDeviceUnits(8)));
        }

        private static Rectangle PinBounds(ListBox list, Rectangle card, int statusWidth)
        {
            int height = list.LogicalToDeviceUnits(20);
            return new Rectangle(card.Right - statusWidth - list.LogicalToDeviceUnits(50),
                card.Top + (card.Height - height) / 2, list.LogicalToDeviceUnits(32), height);
        }

        private string EndpointStatus(object item)
        {
            var peer = item as PeerEndpoint;
            var device = registeredList.SelectedItem as BluetoothDevice;
            if (device == null) return "機器を選択";
            if (peer == null) return device.Connected ? "接続中" : "切断中";
            return peer.State == "CONNECTED" || peer.State == "MP_CONNECTED" || peer.State == "FIXED_CONNECTED" ? "接続中"
                : peer.State == "DISCONNECTED" || peer.State == "MP_DISCONNECTED" || peer.State == "FIXED_DISCONNECTED" ? "切断中"
                : peer.State == "MP_BUSY" ? "切替中"
                : peer.State == "UNREGISTERED" ? "未登録"
                : peer.State == "NO_REPLY" ? "BTDS 応答なし"
                : peer.State == "REPLY_UNVERIFIED" ? "BTDS 照合失敗"
                : peer.State == "TAILSCALE_OFF" ? "PC の Tailscale が未接続"
                : "状態未取得";
        }

        private void CopyEndpoints(System.Collections.Generic.IEnumerable<object> rows)
        {
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(row => row + "\t" + EndpointStatus(row))));
                status.Text = "端末の表示をコピーしました。";
            }
            catch (ExternalException) { status.Text = "クリップボードを使えませんでした。もう一度お試しください。"; }
        }

        private void RefreshDashboardSummary()
        {
            var device = registeredList.SelectedItem as BluetoothDevice;
            var owners = endpointList.Items.OfType<PeerEndpoint>().Where(peer =>
                peer.State == "CONNECTED" || peer.State == "MP_CONNECTED" || peer.State == "FIXED_CONNECTED").ToArray();
            bool uncertain = endpointList.Items.OfType<PeerEndpoint>()
                .Any(peer => peer.State != "CONNECTED" && peer.State != "DISCONNECTED" && peer.State != "UNREGISTERED"
                    && peer.State != "MP_CONNECTED" && peer.State != "MP_DISCONNECTED"
                    && peer.State != "FIXED_CONNECTED" && peer.State != "FIXED_DISCONNECTED");
            deviceTitle.Text = device == null ? "機器を選んでください" : device.Name;
            deviceSummary.Text = device == null ? "左の一覧から選択"
                : owners.Length + (device.Connected ? 1 : 0) > 1 ? "複数の端末で接続中"
                : device.Connected ? "この PC と Bluetooth 接続中"
                : owners.Length == 1 ? owners[0].Label + " と接続中"
                : uncertain ? "接続先を確認できません" : "登録端末への接続なし";
            endpointList.Invalidate();
        }

        private static void ConfigureButton(DashboardButton button, string text, Action action)
        {
            button.Text = text;
            button.AutoSize = true;
            button.MinimumSize = new Size(0, 36);
            button.Click += delegate { action(); };
        }

        private void ApplyTheme()
        {
            object systemMode = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
            ApplyPalette(appearanceMode == 2 || (appearanceMode == 0 && Equals(systemMode, 0)));
        }

        private void ApplyPalette(bool darkMode)
        {
            dark = darkMode;
            palette = new DashboardPalette(dark);
            BackColor = palette.Background;
            ForeColor = palette.Text;
            divider.BackColor = palette.Border;
            speaker.ForeColor = palette.Accent;
            speaker.Invalidate();
            deviceTitle.ForeColor = palette.Text;
            deviceSummary.ForeColor = status.ForeColor = palette.Muted;
            registeredList.BackColor = palette.Background;
            endpointList.BackColor = palette.Background;
            registeredList.Invalidate();
            endpointList.Invalidate();
            foreach (DashboardButton quiet in new[] { manage, refresh, soundSettings })
                StyleSecondaryButton(quiet);
            take.SetColors(palette.Green, palette.GreenText, palette.Green, palette);
            drop.SetColors(palette.Cut, palette.CutText, palette.CutBorder, palette);
            preferences.Renderer = new DashboardMenuRenderer(palette);
            endpointMenu.Renderer = new DashboardMenuRenderer(palette);
            if (trayMenu != null) trayMenu.Renderer = new DashboardMenuRenderer(palette);
            for (int index = 0; index < themes.Length; index++) themes[index].Checked = index == appearanceMode;
            if (IsHandleCreated) ApplyCaption();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (palette != null) ApplyCaption();
        }

        private void ApplyCaption() { ApplyCaptionTo(this); }

        internal void StyleSecondaryButton(DashboardButton button)
        {
            button.SetColors(palette.Surface, palette.Text, palette.Border, palette);
        }

        internal DashboardPalette Colors { get { return palette; } }

        internal void ApplyCaptionTo(Form form)
        {
            // Windows 11 applies these native caption attributes. Earlier builds keep their shell caption.
            int immersiveDark = dark ? 1 : 0;
            DwmSetWindowAttribute(form.Handle, 20, ref immersiveDark, sizeof(int));
            int caption = ColorTranslator.ToWin32(palette.Caption);
            int captionText = ColorTranslator.ToWin32(palette.CaptionText);
            DwmSetWindowAttribute(form.Handle, 35, ref caption, sizeof(int));
            DwmSetWindowAttribute(form.Handle, 36, ref captionText, sizeof(int));
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }

    internal sealed class DashboardPalette
    {
        public readonly Color Background, Surface, Text, Muted, Accent, Selected, Border, Caption, CaptionText;
        public readonly Color Green, GreenText, Cut, CutText, CutBorder, Disabled, DisabledText;
        public readonly Color LocalConnection, LocalConnectionAccent, PeerConnection, PeerConnectionAccent;

        public DashboardPalette(bool dark)
        {
            Background = ColorOf(dark ? 0x171523 : 0xfaf4ec);
            Surface = ColorOf(dark ? 0x221f31 : 0xfffcf8);
            Text = ColorOf(dark ? 0xf5f1fc : 0x201b35);
            Muted = ColorOf(dark ? 0xd4c9e4 : 0x55466e);
            Accent = ColorOf(dark ? 0xc6a9ff : 0x52427e);
            Selected = ColorOf(dark ? 0x3a3055 : 0xede7f6);
            Border = ColorOf(dark ? 0x807297 : 0x9b8ab4);
            Caption = ColorOf(dark ? 0x221f32 : 0x2e285f);
            CaptionText = ColorOf(0xfffcf8);
            Green = ColorOf(dark ? 0x83e0a5 : 0x17613b);
            GreenText = ColorOf(dark ? 0x10291b : 0xf8fff9);
            LocalConnection = ColorOf(dark ? 0x19382d : 0xe0f2e6);
            LocalConnectionAccent = ColorOf(dark ? 0x83e0a5 : 0x246b48);
            PeerConnection = ColorOf(dark ? 0x47361c : 0xfff0ce);
            PeerConnectionAccent = ColorOf(dark ? 0xf6c66f : 0x8b5708);
            Cut = ColorOf(dark ? 0x2d2643 : 0xfff8ff);
            CutText = ColorOf(dark ? 0xe982f8 : 0x8d218c);
            CutBorder = ColorOf(dark ? 0xd946ef : 0x8d218c);
            Disabled = ColorOf(dark ? 0x302941 : 0xede7f4);
            DisabledText = ColorOf(dark ? 0xcfc2e0 : 0x594a72);
        }

        private static Color ColorOf(int rgb) { return Color.FromArgb(unchecked((int)0xff000000) | rgb); }
    }

    internal sealed class DashboardButton : Button
    {
        private const TextFormatFlags LabelFlags =
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        private Color outline;
        private DashboardPalette palette;
        private bool pointerOver;

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size text;
            if (IsHandleCreated)
            {
                using (var graphics = CreateGraphics())
                    text = TextRenderer.MeasureText(graphics, Text, Font, Size.Empty, LabelFlags);
            }
            else
            {
                text = TextRenderer.MeasureText(Text, Font, Size.Empty, LabelFlags);
            }
            return new Size(Math.Max(MinimumSize.Width, text.Width + 29),
                Math.Max(MinimumSize.Height, text.Height + 14));
        }

        public void SetColors(Color fill, Color text, Color border, DashboardPalette colors)
        {
            BackColor = fill;
            ForeColor = text;
            outline = border;
            palette = colors;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (palette == null) { base.OnPaint(e); return; }
            var card = new Rectangle(1, 1, Math.Max(1, Width - 3), Math.Max(1, Height - 3));
            using (var parentBrush = new SolidBrush(Parent == null ? palette.Background : Parent.BackColor))
                e.Graphics.FillRectangle(parentBrush, ClientRectangle);
            Color fill = Enabled ? BackColor : palette.Disabled;
            Color text = Enabled ? ForeColor : palette.DisabledText;
            Color border = !Enabled ? palette.Border : pointerOver ? palette.Accent : outline;
            Drawing.FillCard(e.Graphics, card, 10, fill, border);
            var area = Rectangle.Inflate(card, -12, -2);
            TextRenderer.DrawText(e.Graphics, Text, Font, area, text, LabelFlags | TextFormatFlags.VerticalCenter
                | (TextAlign == ContentAlignment.MiddleLeft ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter)
                | TextFormatFlags.EndEllipsis);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(card, -4, -4), text, fill);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            pointerOver = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            pointerOver = false;
            Invalidate();
        }
    }

    internal sealed class DashboardGlyph : Control
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            int size = Math.Min(48, Math.Min(Width, Height));
            Drawing.DrawMark(e.Graphics, new Rectangle((Width - size) / 2, (Height - size) / 2, size, size),
                DashboardMark.Speaker, ForeColor);
        }
    }

    internal enum DashboardMark { Speaker, Computer, Peer }

    internal static class Drawing
    {
        public static void FillCard(Graphics canvas, Rectangle bounds, int radius, Color fill, Color stroke)
        {
            var before = canvas.SmoothingMode;
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            int size = Math.Max(1, Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height)));
            using (var path = new GraphicsPath())
            using (var brush = new SolidBrush(fill))
            using (var pen = new Pen(stroke))
            {
                path.AddArc(bounds.Left, bounds.Top, size, size, 180, 90);
                path.AddArc(bounds.Right - size, bounds.Top, size, size, 270, 90);
                path.AddArc(bounds.Right - size, bounds.Bottom - size, size, size, 0, 90);
                path.AddArc(bounds.Left, bounds.Bottom - size, size, size, 90, 90);
                path.CloseFigure();
                canvas.FillPath(brush, path);
                canvas.DrawPath(pen, path);
            }
            canvas.SmoothingMode = before;
        }

        public static void DrawMark(Graphics canvas, Rectangle bounds, DashboardMark mark, Color color)
        {
            var before = canvas.Save();
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            canvas.TranslateTransform(bounds.Left, bounds.Top);
            canvas.ScaleTransform(bounds.Width / 24f, bounds.Height / 24f);
            using (var pen = new Pen(color, 1.65f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (mark == DashboardMark.Computer)
                {
                    canvas.DrawRectangle(pen, 4, 4, 16, 11);
                    canvas.DrawLines(pen, new[] { new Point(4, 15), new Point(2, 19), new Point(22, 19), new Point(20, 15) });
                }
                else
                {
                    canvas.DrawRectangle(pen, 5, 2, 14, 20);
                    if (mark == DashboardMark.Speaker)
                    {
                        canvas.DrawEllipse(pen, 10, 5, 4, 4);
                        canvas.DrawEllipse(pen, 8, 12, 8, 8);
                    }
                    else canvas.DrawLine(pen, 10, 18, 14, 18);
                }
            }
            canvas.Restore(before);
        }
    }

    internal sealed class DashboardMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly DashboardPalette palette;

        public DashboardMenuRenderer(DashboardPalette colors) : base(new MenuColors(colors))
        {
            palette = colors;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? palette.Text : palette.Muted;
            base.OnRenderItemText(e);
        }

        private sealed class MenuColors : ProfessionalColorTable
        {
            private readonly DashboardPalette palette;
            internal MenuColors(DashboardPalette colors) { palette = colors; }
            public override Color ToolStripDropDownBackground { get { return palette.Surface; } }
            public override Color ImageMarginGradientBegin { get { return palette.Surface; } }
            public override Color ImageMarginGradientMiddle { get { return palette.Surface; } }
            public override Color ImageMarginGradientEnd { get { return palette.Surface; } }
            public override Color MenuItemSelected { get { return palette.Selected; } }
            public override Color MenuItemBorder { get { return palette.Accent; } }
            public override Color MenuBorder { get { return palette.Border; } }
            public override Color SeparatorDark { get { return palette.Border; } }
        }
    }
}
