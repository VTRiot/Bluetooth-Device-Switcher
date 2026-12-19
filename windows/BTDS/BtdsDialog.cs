using System;
using System.Drawing;
using System.Windows.Forms;

namespace Btds
{
    internal class BtdsDialog : Form
    {
        private readonly MainWindow dashboard;
        protected DashboardPalette Colors { get { return dashboard.Colors; } }

        internal BtdsDialog(MainWindow owner, string title, Size size)
        {
            dashboard = owner;
            Text = title;
            ClientSize = size;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font(owner.Font.FontFamily, MainWindow.DashboardFontSize);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            Icon = owner.Icon;
            BackColor = Colors.Background;
            ForeColor = Colors.Text;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            dashboard.ApplyCaptionTo(this);
        }

        internal DashboardButton ActionButton(string text, Action action = null, bool remove = false)
        {
            var button = new DashboardButton
            {
                Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(92, 38), Margin = new Padding(4)
            };
            if (remove) button.SetColors(Colors.Cut, Colors.CutText, Colors.CutBorder, Colors);
            else dashboard.StyleSecondaryButton(button);
            if (action != null) button.Click += delegate { action(); };
            return button;
        }

        internal void StyleList(ListBox list)
        {
            list.BackColor = Colors.Surface;
            list.ForeColor = Colors.Text;
            list.DrawMode = DrawMode.OwnerDrawFixed;
            Action setHeight = () => list.ItemHeight = Math.Max(list.Font.Height + 4, list.LogicalToDeviceUnits(28));
            setHeight();
            list.HandleCreated += delegate { setHeight(); };
            list.DpiChangedAfterParent += delegate { setHeight(); };
            list.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                bool selected = (e.State & DrawItemState.Selected) != 0;
                Color background = selected ? Colors.Selected : Colors.Surface;
                using (var brush = new SolidBrush(background)) e.Graphics.FillRectangle(brush, e.Bounds);
                if (e.Index < 0) return;
                var area = Rectangle.Inflate(e.Bounds, -list.LogicalToDeviceUnits(8), 0);
                TextRenderer.DrawText(e.Graphics, list.Items[e.Index].ToString(), list.Font, area, Colors.Text,
                    TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                if ((e.State & DrawItemState.Focus) != 0)
                    ControlPaint.DrawFocusRectangle(e.Graphics, e.Bounds, Colors.Text, background);
            };
        }

        internal static FlowLayoutPanel Actions(params Control[] buttons)
        {
            var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
            row.Controls.AddRange(buttons);
            return row;
        }

        internal static TableLayoutPanel Stack()
        {
            return new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1 };
        }
    }
}
