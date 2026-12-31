using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using ZXing;
using ZXing.Common;

namespace Btds
{
    internal sealed partial class MainWindow
    {
        internal void OpenSharing()
        {
            if (switching || pinSettingsBusy) return;
            var addresses = PeerConfig.TunnelAddresses().Take(2).ToArray();
            if (addresses.Length != 1)
            {
                status.Text = "この PC の Tailscale 接続を確認してください。";
                return;
            }
            manualRows = new SharePeers(null, peers, new HashSet<string>());
            using (var dialog = new ShareDialog(this, addresses[0]))
                dialog.ShowDialog(this);
        }

        internal ShareJoin StartShare(string local, string code)
        {
            var current = sharing == null ? null : sharing.Snapshot;
            string label = current == null ? Environment.MachineName : current.Group.Status[current.Self].Name;
            return BeginShare(local, label, code, ShareSpeakers(local));
        }

        private SharePeers manualRows;

        internal IEnumerable<SharePeers.Row> ShareRows()
        {
            if (sharing != null) return sharing.Latest().List;
            return manualRows == null ? Enumerable.Empty<SharePeers.Row>() : manualRows.List;
        }

        internal void FinishShare()
        {
            if (sharing != null) sharing.CancelJoin();
            StartPeerLink();
        }

        private void UpdateSharedList(PeerConfig config)
        {
            var current = endpointList.Items.OfType<PeerEndpoint>().ToArray();
            if (current.Length == config.Labels.Count && current.All(item =>
                config.Labels.ContainsKey(item.Address) && config.Labels[item.Address] == item.Label)) return;
            endpointList.Items.Clear();
            endpointList.Items.Add("この PC");
            foreach (var item in config.Labels)
                endpointList.Items.Add(new PeerEndpoint { Address = item.Key, Label = item.Value });
        }
    }

    internal sealed class ShareDialog : BtdsDialog
    {
        private readonly MainWindow owner;
        private readonly string local;
        private readonly Label message = new Label { AutoSize = true, MaximumSize = new Size(500, 0) };
        private readonly ListBox members = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false };
        private readonly PictureBox image = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
        private readonly DashboardButton show, read, confirm, remove, leave;
        private readonly Label checkValue = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
        private readonly Font codeFont = new Font("Segoe UI", 24, FontStyle.Bold);
        private readonly Label effect = new Label { AutoSize = true, MaximumSize = new Size(500, 0) };
        private readonly Timer timer = new Timer { Interval = 2000 };
        private ShareJoin operation;
        private bool busy, pressed;
        private DateTime expires;

        internal ShareDialog(MainWindow owner, string local)
            : base(owner, "この端末をすべての端末で共有", new Size(550, 490))
        {
            this.owner = owner;
            this.local = local;
            show = ActionButton("共有 QR を表示", () => Begin(null));
            read = ActionButton("共有 QR を読み取る", Read);
            confirm = ActionButton("確認", Confirm);
            remove = ActionButton("外す", RemoveMember, true);
            leave = ActionButton("共有をやめる", LeaveShare);
            var close = ActionButton("閉じる", Close);
            CancelButton = close;
            var layout = Stack();
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(message, 0, 0);
            var content = new Panel { Dock = DockStyle.Fill };
            content.Controls.Add(members);
            content.Controls.Add(image);
            checkValue.Font = codeFont;
            checkValue.BackColor = Colors.Background;
            checkValue.ForeColor = Colors.Accent;
            checkValue.AccessibleName = "照合値";
            content.Controls.Add(checkValue);
            confirm.SetColors(Colors.Green, Colors.GreenText, Colors.Green, Colors);
            layout.Controls.Add(content, 0, 1);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(effect, 0, 2);
            layout.Controls.Add(Actions(show, read), 0, 3);
            var actions = Actions(remove, leave, close, confirm);
            actions.FlowDirection = FlowDirection.RightToLeft;
            layout.Controls.Add(actions, 0, 4);
            Controls.Add(layout);
            StyleList(members);
            members.SelectedIndexChanged += delegate { remove.Enabled = members.SelectedIndex >= 0; };
            timer.Tick += async delegate
            {
                if (operation == null)
                {
                    var latest = owner.ShareRows();
                    if (!rows.SequenceEqual(latest)) Display("端末の一覧が更新されました。");
                }
                else await Poll(false);
            };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (busy) { e.Cancel = true; return; }
                timer.Stop();
                if (operation != null) owner.FinishShare();
                if (image.Image != null) image.Image.Dispose();
                timer.Dispose();
                codeFont.Dispose();
            };
            if (owner.Sharing != null) owner.Sharing.OpenList();
            Display("手元の2台で QR を読み取り、両方で確認します。ほかの端末は自動で同期します。");
            timer.Start();
        }

        private readonly List<SharePeers.Row> rows = new List<SharePeers.Row>();

        private void Display(string text)
        {
            message.Text = text;
            bool joining = operation != null;
            show.Visible = read.Visible = !joining;
            bool checking = joining && operation.Other != null && !operation.Failed;
            confirm.Visible = checking && !pressed;
            effect.Visible = checking;
            checkValue.Visible = checking;
            message.TextAlign = checking ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft;
            message.Dock = checking ? DockStyle.Fill : DockStyle.None;
            if (checking)
            {
                checkValue.Text = operation.Check;
                effect.Text = operation.Adds
                    ? operation.Other.Name + " が、この PC の共有に加わります。"
                    : "この PC が、" + operation.Other.Name + " の共有に加わります。";
                checkValue.BringToFront();
            }
            else
            {
                checkValue.Text = "";
                effect.Text = "";
            }
            members.Visible = !joining;
            image.Visible = joining && operation.Other == null && image.Image != null;
            if (image.Visible) image.BringToFront();
            if (joining) { remove.Visible = leave.Visible = false; return; }
            if (image.Image != null) { image.Image.Dispose(); image.Image = null; }
            members.Items.Clear();
            rows.Clear();
            var session = owner.Sharing;
            leave.Visible = session != null && session.Snapshot != null;
            remove.Visible = leave.Visible;
            remove.Enabled = false;
            rows.AddRange(owner.ShareRows());
            foreach (var row in rows)
                members.Items.Add(row.Name + (row.Shared == null ? (row.Blocked ? "　除外済み" : "　手動登録") : "　共有中"));
        }

        private void Read()
        {
            using (var picker = new OpenFileDialog { Filter = "QR 画像|*.png;*.jpg;*.jpeg;*.bmp" })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using (var bitmap = new Bitmap(picker.FileName))
                    {
                        var reader = new BarcodeReader();
                        reader.Options.PossibleFormats = new[] { BarcodeFormat.QR_CODE };
                        var result = reader.Decode(bitmap);
                        if (result == null) throw new InvalidDataException();
                        Begin(result.Text);
                    }
                }
                catch (Exception error)
                {
                    if (!(error is ArgumentException || error is IOException || error is InvalidDataException)) throw;
                    message.Text = "共有 QR を読み取れません。新しい画像を選んでください。";
                }
            }
        }

        private async void Begin(string code)
        {
            try
            {
                operation = owner.StartShare(local, code);
                expires = DateTime.UtcNow.AddMinutes(5);
                pressed = false;
                if (code == null)
                {
                    var writer = new BarcodeWriter { Format = BarcodeFormat.QR_CODE,
                        Options = new EncodingOptions { Width = 350, Height = 350, Margin = 4 } };
                    image.Image = writer.Write(operation.QrText);
                    Display("相手の「共有 QR を読み取る」で読み取ってください。");
                }
                else
                {
                    Display("相手に接続しています…");
                    await Poll(true);
                }
                if (operation != null) timer.Start();
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidDataException ||
                error is System.Security.Cryptography.CryptographicException || error is System.Net.Sockets.SocketException ||
                error is System.FormatException || error is ArgumentException)) throw;
                Finish("共有を始められません。Tailscale と QR を確認してください。");
            }
        }

        private void Confirm()
        {
            try
            {
                operation.Confirm();
                pressed = true;
                Display("もう一方の端末で「" + (operation.Adds ? "加わる" : "加える") + "」が押されるのを待っています。");
            }
            catch (InvalidDataException) { Finish("確認できませんでした。もう一度 QR を読み取ってください。"); }
        }

        private async Task Poll(bool first)
        {
            if (busy || operation == null) return;
            if (operation.Failed || DateTime.UtcNow >= expires) { Finish("共有できませんでした。新しい QR でやり直してください。"); return; }
            busy = true;
            try
            {
                if (operation.QrText == null && !operation.Completed)
                {
                    bool done = await Task.Run(() => owner.ExchangeShare(local, first));
                    if (first && done) { Finish("共有の状態を確認しました。"); return; }
                }
                if (operation.Failed) Finish("共有できませんでした。新しい QR でやり直してください。");
                else if (operation.Completed) Finish(operation.Adds ? "端末を加えました。" : "共有に加わりました。");
                else if (operation.Other != null && !pressed)
                {
                    confirm.Text = operation.Adds ? "加える" : "加わる";
                    var kind = operation.Other.Device == 1 ? "Windows" : operation.Other.Device == 2 ? "Android" : "Mac";
                    Display("もう一方の端末の画面と、次の照合値が同じか確かめてください。\n"
                        + operation.Other.Name + "（" + kind + "）");
                }
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidDataException ||
                error is System.Security.Cryptography.CryptographicException || error is System.Net.Sockets.SocketException)) throw;
                if (first || error is InvalidDataException) Finish("共有できませんでした。Tailscale と QR を確認してください。");
                else message.Text = "相手への接続を再試行しています…";
            }
            finally { busy = false; }
        }

        private void Finish(string text)
        {
            timer.Stop();
            operation = null;
            owner.FinishShare();
            Display(text);
            timer.Start();
        }

        private void RemoveMember()
        {
            if (members.SelectedIndex < 0) return;
            var row = rows[members.SelectedIndex];
            if (row.Shared == null) { message.Text = "手動登録は「切替端末の追加・編集」で変更します。"; return; }
            if (MessageBox.Show(this, row.Name + " を共有から外します。手動登録も使えなくなります。休止中の端末には次の同期で伝わります。",
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            ChangeMembership(row);
        }

        private void LeaveShare()
        {
            if (MessageBox.Show(this, "この PC の共有をやめますか？", Text, MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            ChangeMembership(null);
        }

        private void ChangeMembership(SharePeers.Row row)
        {
            var session = owner.Sharing;
            if (session == null || session.Snapshot == null) return;
            try
            {
                if (row == null) session.Leave(session.Clock());
                else session.Remove(row.Address, session.Clock());
                Finish(row == null ? "共有をやめました。" : "端末を外しました。");
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidDataException ||
                    error is System.Security.Cryptography.CryptographicException || error is UnauthorizedAccessException)) throw;
                message.Text = "共有の変更を保存できませんでした。";
            }
        }
    }
}
