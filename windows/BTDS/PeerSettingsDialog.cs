using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using ZXing;
using ZXing.Common;
using FormatException = System.FormatException;

namespace Btds
{
    internal sealed class PeerSettingsDialog : BtdsDialog
    {
        private readonly MainWindow dashboard;
        private readonly PeerConfig savedConfig;
        private readonly TextBox local = new TextBox { Dock = DockStyle.Fill, AccessibleName = "この PC の Tailscale IPv4" };
        private readonly ListBox endpoints = new ListBox { Dock = DockStyle.Fill, AccessibleName = "切替端末", IntegralHeight = false };
        private readonly Label error = ErrorLabel();
        private readonly Dictionary<string, string> invitationKeys = new Dictionary<string, string>();
        private bool sending;
        internal string Configuration { get; private set; }

        internal PeerSettingsDialog(MainWindow owner, PeerConfig config, string suggestedAddress)
            : base(owner, "切替端末の追加・編集", new Size(650, 425))
        {
            SuspendLayout();
            dashboard = owner;
            savedConfig = config;
            local.Text = config == null ? suggestedAddress : config.Local;
            StyleInput(local);
            StyleList(endpoints);
            if (config != null)
                foreach (var peer in config.Peers)
                    endpoints.Items.Add(new Endpoint
                    {
                        Address = peer.Key, Name = config.Labels[peer.Key] == peer.Key ? "" : config.Labels[peer.Key],
                        Key = BitConverter.ToString(peer.Value).Replace("-", "").ToLowerInvariant()
                    });

            var add = ActionButton("端末を追加", () => EditEndpoint(null));
            var invite = ActionButton("招待を送る", async () => await SendInvite());
            var import = ActionButton("招待ファイル・QR 画像を開く", ImportInvite);
            var edit = ActionButton("編集", () => EditEndpoint(endpoints.SelectedItem as Endpoint));
            var remove = ActionButton("一覧から外す", RemoveEndpoint, true);
            var save = ActionButton("保存", Save);
            var cancel = ActionButton("キャンセル");
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = save;
            CancelButton = cancel;
            endpoints.SelectedIndexChanged += delegate { UpdateActions(add, edit, remove); };
            endpoints.DoubleClick += delegate { if (edit.Enabled) edit.PerformClick(); };
            UpdateActions(add, edit, remove);

            var layout = Stack();
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(Caption("この PC の Tailscale IPv4"), 0, 0);
            layout.Controls.Add(local, 0, 1);
            layout.Controls.Add(Caption("切替端末  ·  表示名と Tailscale IPv4"), 0, 2);
            layout.Controls.Add(endpoints, 0, 3);
            layout.Controls.Add(Actions(invite, import), 0, 4);
            layout.Controls.Add(Actions(add, edit, remove), 0, 5);
            layout.Controls.Add(error, 0, 6);
            var share = ActionButton("共有を設定", owner.OpenSharing);
            layout.Controls.Add(Actions(save, cancel, share), 0, 7);
            Controls.Add(layout);
            ResumeLayout(false);
        }

        private async Task SendInvite()
        {
            if (sending) return;
            string sender;
            try { sender = PeerConfig.TailAddress(local.Text.Trim()); }
            catch (FormatException) { error.Text = "この PC の Tailscale IPv4 を確認してください。"; return; }
            if (!PeerConfig.TunnelAddresses().Contains(sender))
            {
                error.Text = "この PC の Tailscale を接続してください。";
                return;
            }
            sending = true;
            try
            {
                error.Text = "招待を送れる端末を確認しています…";
                Taildrop.Target[] targets;
                var introduced = FindIntroductions();
                string targetNotice = "";
                try
                {
                    targets = (await Task.Run(() => Taildrop.Targets()))
                        .Where(target => target.Address != sender
                            && (endpoints.Items.Count < 32 || ContainsAddress(target.Address))).ToArray();
                }
                catch (IOException)
                {
                    targets = new Taildrop.Target[0];
                    targetNotice = "一覧を取得できませんでした。相手の IPv4 を入力してファイルに保存できます。";
                }
                var known = new HashSet<string>(targets.Select(target => target.Address));
                var extra = (await introduced).SelectMany(list => list)
                    .Where(pair => known.Add(pair.Key) && (endpoints.Items.Count < 32 || ContainsAddress(pair.Key)))
                    .Select(pair => new Taildrop.Target { Address = pair.Key, Name = pair.Value, Introduced = true });
                targets = targets.Concat(extra).ToArray();
                error.Text = "";
                ShowInviteDelivery(sender, targets, targetNotice);
            }
            finally { sending = false; }
        }

        private Task<Dictionary<string, string>[]> FindIntroductions()
        {
            if (savedConfig == null || !savedConfig.HasTunnelAddress())
                return Task.FromResult(new Dictionary<string, string>[0]);
            return Task.WhenAll(savedConfig.Peers.Keys.Select(peer => Task.Run(() =>
            {
                try { return PeerLink.RequestDirectory(savedConfig, peer); }
                catch (Exception failure)
                {
                    if (!(failure is IOException || failure is FormatException || failure is System.Net.Sockets.SocketException))
                        throw;
                    return new Dictionary<string, string>();
                }
            })));
        }

        private void ShowInviteDelivery(string sender, Taildrop.Target[] targets, string notice)
        {
            using (var dialog = new BtdsDialog(dashboard, "招待を送る端末", new Size(590, 455)))
            {
                var layout = Stack();
                var list = new ListBox { Dock = DockStyle.Fill, AccessibleName = "招待を送る端末" };
                var address = new TextBox { Dock = DockStyle.Fill, AccessibleName = "招待先の Tailscale IPv4" };
                StyleInput(address);
                list.Items.AddRange(targets);
                dialog.StyleList(list);
                var feedback = Caption(notice);
                var androidHelp = Caption("送信を押したら、相手の Android で Tailscale を開いてください。\n"
                    + "保存先の確認が出たら、受信フォルダを選んで許可します。");
                var send = dialog.ActionButton("送信");
                var qr = dialog.ActionButton("QR を表示");
                var export = dialog.ActionButton("ファイルに保存");
                var cancel = dialog.ActionButton("キャンセル");
                cancel.DialogResult = DialogResult.Cancel;
                bool transferring = false;
                Action refreshButtons = delegate
                {
                    send.Enabled = export.Enabled = qr.Enabled = !transferring && address.TextLength > 0;
                    list.Enabled = address.Enabled = cancel.Enabled = !transferring;
                };
                list.SelectedIndexChanged += delegate
                {
                    var choice = list.SelectedItem as Taildrop.Target;
                    if (choice != null) address.Text = choice.Address;
                };
                address.TextChanged += delegate { refreshButtons(); };
                dialog.FormClosing += delegate(object owner, FormClosingEventArgs e) { if (transferring) e.Cancel = true; };
                dialog.AcceptButton = send;
                dialog.CancelButton = cancel;

                Func<bool, bool, Task> deliver = async (saveToFile, showQr) =>
                {
                    if (transferring) return;
                    string recipient;
                    try { recipient = PeerConfig.TailAddress(address.Text.Trim()); }
                    catch (FormatException) { feedback.Text = "招待先の IPv4 を確認してください。"; return; }
                    if (recipient == sender) { feedback.Text = "相手の端末の IPv4 を入力してください。"; return; }
                    var existing = endpoints.Items.Cast<Endpoint>().FirstOrDefault(peer => peer.Address == recipient);
                    if (existing == null && endpoints.Items.Count >= 32)
                    {
                        feedback.Text = "切替端末は32台まで登録できます。";
                        return;
                    }
                    string previousKey;
                    invitationKeys.TryGetValue(recipient, out previousKey);
                    var invite = PeerInvite.Create(sender, recipient, Environment.MachineName,
                        existing == null ? previousKey : existing.Key.ToLowerInvariant());
                    var target = targets.FirstOrDefault(peer => peer.Address == recipient);
                    string recipientLabel = existing != null && existing.Name.Length != 0 ? existing.Name
                        : target == null ? recipient : target.Name;
                    string fileName = invite.FileName(recipientLabel);
                    invitationKeys[recipient] = invite.Key;
                    transferring = true;
                    refreshButtons();
                    try
                    {
                        if (showQr)
                        {
                            ShowInviteQr(dialog, invite);
                        }
                        else if (saveToFile)
                        {
                            using (var file = new SaveFileDialog
                            {
                                FileName = fileName, Filter = "BTDS 招待ファイル (*.btds)|*.btds",
                                DefaultExt = "btds", AddExtension = true
                            })
                            {
                                if (file.ShowDialog(dialog) != DialogResult.OK) return;
                                invite.WriteFile(file.FileName);
                            }
                        }
                        else
                        {
                            feedback.Text = "相手の受信を待っています（最大 " + Taildrop.SendTimeoutSeconds + " 秒）。";
                            await Task.Run(() => Taildrop.Send(invite, fileName));
                        }
                        if (existing == null)
                        {
                            endpoints.SelectedIndex = endpoints.Items.Add(new Endpoint
                            {
                                Address = recipient, Name = recipientLabel, Key = invite.Key
                            });
                        }
                        error.Text = showQr ? "ここで「保存」を押すと PC 側の登録が完了します。"
                            : saveToFile
                            ? "招待ファイルを保存しました。この設定も保存し、相手の端末でファイルを開いてください。"
                            : "送信済み。ここで「保存」を押してください。\n相手の端末で BTDS に戻り、招待を確認して登録します。";
                    }
                    catch (Exception failure)
                    {
                        if (!(failure is IOException || failure is UnauthorizedAccessException)) throw;
                        feedback.Text = saveToFile ? "招待ファイルを保存できませんでした。別の保存先を選んでください。"
                            : "送信を確認できませんでした。相手の受信操作を確認して再送するか、\n「ファイルに保存」を選んでください。";
                        return;
                    }
                    finally
                    {
                        transferring = false;
                        refreshButtons();
                    }
                    dialog.DialogResult = DialogResult.OK;
                };
                send.Click += async delegate { await deliver(false, false); };
                qr.Click += async delegate { await deliver(false, true); };
                export.Click += async delegate { await deliver(true, false); };
                refreshButtons();
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(Caption("招待を送る端末を選んでください。"), 0, 0);
                layout.Controls.Add(list, 0, 1);
                layout.Controls.Add(Caption("招待先の Tailscale IPv4"), 0, 2);
                layout.Controls.Add(address, 0, 3);
                layout.Controls.Add(androidHelp, 0, 4);
                layout.Controls.Add(feedback, 0, 5);
                layout.Controls.Add(Actions(send, qr, export, cancel), 0, 6);
                dialog.Controls.Add(layout);
                dialog.ShowDialog(this);
            }
        }

        private void ShowInviteQr(Form parent, PeerInvite invite)
        {
            var writer = new BarcodeWriter
            {
                Format = BarcodeFormat.QR_CODE,
                Options = new EncodingOptions { Width = 320, Height = 320, Margin = 4 }
            };
            writer.Options.Hints[EncodeHintType.CHARACTER_SET] = "UTF-8";
            using (var bitmap = writer.Write(invite.Encode()))
            using (var dialog = new BtdsDialog(dashboard, "BTDS 招待 QR コード", new Size(410, 420)))
            {
                var layout = Stack();
                var close = dialog.ActionButton("閉じる");
                close.DialogResult = DialogResult.OK;
                dialog.AcceptButton = dialog.CancelButton = close;
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(Caption("相手の BTDS で\n「招待 QR コードを読み取る」を開きます。"), 0, 0);
                layout.Controls.Add(new PictureBox { Dock = DockStyle.Fill, Image = bitmap, SizeMode = PictureBoxSizeMode.CenterImage,
                    AccessibleName = "BTDS 招待 QR コード" }, 0, 1);
                layout.Controls.Add(Actions(close), 0, 2);
                dialog.Controls.Add(layout);
                dialog.ShowDialog(parent);
            }
        }

        private bool ContainsAddress(string address)
        {
            return endpoints.Items.Cast<Endpoint>().Any(peer => peer.Address == address);
        }

        private void ImportInvite()
        {
            if (sending) return;
            if (endpoints.Items.Count >= 32) { error.Text = "切替端末は32台まで登録できます。"; return; }
            using (var file = new OpenFileDialog
            {
                Filter = "BTDS 招待 (*.btds;*.png;*.jpg;*.jpeg;*.bmp)|*.btds;*.png;*.jpg;*.jpeg;*.bmp",
                CheckFileExists = true
            })
            {
                if (file.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    PeerInvite invitation = ReadInvite(file.FileName);
                    if (!PeerConfig.TunnelAddresses().Contains(invitation.Recipient)
                        || (local.Text.Length != 0 && local.Text.Trim() != invitation.Recipient))
                    {
                        error.Text = "この PC 宛ての招待か、Tailscale の接続を確認してください。";
                        return;
                    }
                    if (ContainsAddress(invitation.Sender)) { error.Text = "この端末はすでに登録されています。"; return; }
                    local.Text = invitation.Recipient;
                    endpoints.SelectedIndex = endpoints.Items.Add(new Endpoint
                    {
                        Address = invitation.Sender, Name = invitation.Label, Key = invitation.Key
                    });
                    error.Text = invitation.Label + " からの招待を読み込みました。保存すると登録されます。";
                }
                catch (Exception failure)
                {
                    if (!(failure is IOException || failure is FormatException || failure is ArgumentException
                        || failure is UnauthorizedAccessException)) throw;
                    error.Text = "招待を読めませんでした。送信元に新しい招待を作ってもらってください。";
                }
            }
        }

        private static PeerInvite ReadInvite(string path)
        {
            if (string.Equals(Path.GetExtension(path), ".btds", StringComparison.OrdinalIgnoreCase))
            {
                var buffer = new char[PeerInvite.MaxBytes + 1];
                using (var reader = new StreamReader(path, new UTF8Encoding(false, true)))
                    return PeerInvite.Parse(new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length)));
            }
            if (new FileInfo(path).Length > 10 * 1024 * 1024) throw new FormatException();
            using (var image = new Bitmap(path))
            {
                if (image.Width > 4096 || image.Height > 4096) throw new FormatException();
                var reader = new BarcodeReader();
                reader.Options.PossibleFormats = new[] { BarcodeFormat.QR_CODE };
                var result = reader.Decode(image);
                if (result == null) throw new FormatException();
                return PeerInvite.Parse(result.Text);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (sending) e.Cancel = true;
            base.OnFormClosing(e);
        }

        private void UpdateActions(Button add, Button edit, Button remove)
        {
            add.Enabled = endpoints.Items.Count < 32;
            edit.Enabled = remove.Enabled = endpoints.SelectedItem != null;
        }

        private void RemoveEndpoint()
        {
            if (sending) return;
            int index = endpoints.SelectedIndex;
            if (index < 0) return;
            endpoints.Items.RemoveAt(index);
            endpoints.SelectedIndex = Math.Min(index, endpoints.Items.Count - 1);
            error.Text = "保存すると、この端末が一覧から外れます。";
        }

        private void EditEndpoint(Endpoint existing)
        {
            if (sending) return;
            using (var editor = new EndpointEditor(dashboard, existing, address =>
                address == local.Text.Trim() || endpoints.Items.Cast<Endpoint>().Any(peer => peer != existing && peer.Address == address)))
            {
                if (editor.ShowDialog(this) != DialogResult.OK) return;
                int index = existing == null ? endpoints.Items.Add(editor.Result) : endpoints.Items.IndexOf(existing);
                if (existing != null) endpoints.Items[index] = editor.Result;
                endpoints.SelectedIndex = index;
                error.Text = "";
            }
        }

        private void Save()
        {
            if (sending) return;
            string address = local.Text.Trim();
            if (endpoints.Items.Count == 0)
            {
                Configuration = "";
                DialogResult = DialogResult.OK;
                return;
            }
            try { PeerConfig.TailAddress(address); }
            catch (FormatException)
            {
                error.Text = "この PC の Tailscale IPv4 を確認してください。";
                local.Focus();
                return;
            }
            var peers = endpoints.Items.Cast<Endpoint>().ToArray();
            if (peers.Any(peer => peer.Address == address))
            {
                error.Text = "この PC と切替端末に同じ IPv4 が使われています。";
                return;
            }
            string text = string.Join("\n", new[] { address }.Concat(peers.Select(peer => peer.Configuration)));
            try { new PeerConfig(text); }
            catch (FormatException)
            {
                error.Text = "切替端末の入力内容を確認してください。";
                return;
            }
            Configuration = text;
            DialogResult = DialogResult.OK;
        }

        private void StyleInput(TextBox input)
        {
            input.BackColor = Colors.Surface;
            input.ForeColor = Colors.Text;
        }

        private static Label Caption(string text)
        {
            return new Label { Text = text, AutoSize = true, Margin = new Padding(3, 7, 3, 4) };
        }

        private static Label ErrorLabel()
        {
            return new Label { AutoSize = true, Margin = new Padding(4) };
        }

        private sealed class Endpoint
        {
            internal string Address, Name, Key;
            internal string Configuration { get { return (Address + " " + Key + " " + Name).TrimEnd(); } }
            public override string ToString() { return Name.Length == 0 ? Address : Name + "  ·  " + Address; }
        }

        private sealed class EndpointEditor : BtdsDialog
        {
            private readonly TextBox address = new TextBox { Dock = DockStyle.Fill, AccessibleName = "相手の Tailscale IPv4" };
            private readonly TextBox name = new TextBox { Dock = DockStyle.Fill, AccessibleName = "表示名" };
            private readonly TextBox key = new TextBox { Dock = DockStyle.Fill, AccessibleName = "共有鍵", UseSystemPasswordChar = true };
            private readonly Label error = ErrorLabel();
            private readonly Func<string, bool> addressInUse;
            internal Endpoint Result { get; private set; }

            internal EndpointEditor(MainWindow owner, Endpoint existing, Func<string, bool> duplicate)
                : base(owner, existing == null ? "切替端末を追加" : "切替端末を編集", new Size(545, 330))
            {
                SuspendLayout();
                addressInUse = duplicate;
                if (existing != null)
                {
                    address.Text = existing.Address;
                    name.Text = existing.Name;
                    key.Text = existing.Key;
                }
                var layout = Stack();
                foreach (var entry in new[]
                {
                    Tuple.Create("表示名（任意）", name),
                    Tuple.Create("相手の Tailscale IPv4", address),
                    Tuple.Create("相手の BTDS と同じ共有鍵（64桁の16進数）", key)
                })
                {
                    entry.Item2.BackColor = Colors.Surface;
                    entry.Item2.ForeColor = Colors.Text;
                    layout.Controls.Add(Caption(entry.Item1));
                    layout.Controls.Add(entry.Item2);
                }
                var apply = ActionButton("確定", Apply);
                var cancel = ActionButton("キャンセル");
                cancel.DialogResult = DialogResult.Cancel;
                AcceptButton = apply;
                CancelButton = cancel;
                layout.Controls.Add(error);
                layout.Controls.Add(Actions(apply, cancel));
                Controls.Add(layout);
                ResumeLayout(false);
            }

            private void Apply()
            {
                string ip = address.Text.Trim();
                try { PeerConfig.TailAddress(ip); }
                catch (FormatException) { error.Text = "相手の Tailscale IPv4 を確認してください。"; address.Focus(); return; }
                if (addressInUse(ip)) { error.Text = "この IPv4 はすでに入力されています。"; address.Focus(); return; }
                string secret = key.Text.Trim();
                if (!Regex.IsMatch(secret, @"\A[0-9a-fA-F]{64}\z"))
                {
                    error.Text = "共有鍵には16進数の文字を64桁入力してください。";
                    key.Focus();
                    return;
                }
                Result = new Endpoint { Address = ip, Name = name.Text.Trim(), Key = secret };
                DialogResult = DialogResult.OK;
            }
        }
    }
}
