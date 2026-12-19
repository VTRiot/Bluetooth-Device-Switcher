using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Bluetooth Device Switcher")]
[assembly: System.Reflection.AssemblyProduct("Bluetooth Device Switcher")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace Btds
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 2 && args[0] == "--check")
            {
                using (var form = new MainWindow())
                {
                    var devices = BluetoothDevices.ReadPairedAudio();
                    File.WriteAllLines(args[1], new[]
                    {
                        "Window icon: " + form.HasWindowIcon,
                        "Paired Classic audio devices: " + devices.Count,
                        "Light and dark layouts: " + form.CheckLayout()
                    });
                }
                return 0;
            }
            bool first;
            bool startInTray = args.Contains("--tray");
            using (var open = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\BTDS.Open"))
            using (var instance = new Mutex(true, @"Local\BTDS.Switcher", out first))
            {
                if (!first)
                {
                    if (!startInTray) open.Set();
                    return 0;
                }
                try
                {
                    using (var main = new MainWindow(startInTray))
                    {
                        main.QueueStartup();
                        var registration = ThreadPool.RegisterWaitForSingleObject(open, (_, timedOut) =>
                        {
                            try { main.BeginInvoke((Action)main.ShowFromTray); }
                            catch (InvalidOperationException) { }
                        }, null, Timeout.Infinite, false);
                        try { Application.Run(main); }
                        finally { registration.Unregister(null); }
                    }
                }
                finally { instance.ReleaseMutex(); }
            }
            return 0;
        }
    }

    internal sealed partial class MainWindow : Form
    {
        internal const float DashboardFontSize = 11f;
        private sealed class PeerEndpoint
        {
            public string Address;
            public string Label;
            public string State = "UNKNOWN";
            public override string ToString() { return Label; }
        }

        private const string OptionsKey = @"Software\BTDS";
        private readonly Icon windowIcon;
        private readonly ListBox registeredList = new ListBox();
        private readonly ListBox endpointList = new ListBox();
        private readonly Label status = new Label();
        private readonly ToolStripMenuItem add = new ToolStripMenuItem("ペア済み機器から追加");
        private readonly DashboardButton refresh = new DashboardButton();
        private readonly DashboardButton soundSettings = new DashboardButton();
        private readonly DashboardButton take = new DashboardButton();
        private readonly DashboardButton drop = new DashboardButton();
        private readonly ToolStripMenuItem peerSettings = new ToolStripMenuItem("切替端末の追加・編集");
        private List<BluetoothDevice> paired = new List<BluetoothDevice>();
        private bool reading;
        private bool dark;
        private readonly SemaphoreSlim handoff = new SemaphoreSlim(1);
        private readonly Dictionary<ulong, Tuple<string, DateTime>> reservations
            = new Dictionary<ulong, Tuple<string, DateTime>>();
        private PeerConfig peers;
        private PeerLink peerLink;
        private bool switching;
        private bool readingPeers;
        private bool refreshPeersAgain;
        private readonly System.Windows.Forms.Timer ownerRefresh = new System.Windows.Forms.Timer();

        internal MainWindow() : this(false) { }

        internal MainWindow(bool startInTray)
        {
            SuspendLayout();
            Version version = typeof(Program).Assembly.GetName().Version;
            Text = "BTDS " + version.ToString(2);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Yu Gothic UI", DashboardFontSize);
            MinimumSize = new Size(820, 520);
            ClientSize = new Size(930, 625);
            StartPosition = FormStartPosition.CenterScreen;
            windowIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Icon = windowIcon;
            ShowIcon = true;
            ShowInTaskbar = true;

            BuildDashboard();

            ApplyTheme();
            InitializeTray(startInTray);
            ownerRefresh.Interval = 10000;
            ownerRefresh.Tick += async delegate { await RefreshOwners(); };
            VisibleChanged += delegate { ownerRefresh.Enabled = Visible && !IsDisposed; };
            VisibleChanged += async delegate { if (Visible) await RefreshOwners(); };
            Activated += delegate { ApplyTheme(); };
            AutoScaleDimensions = new SizeF(96, 96);
            ResumeLayout(false);
        }

        internal void QueueStartup()
        {
            CreateHandle();
            BeginInvoke((Action)(async delegate
            {
                tray.Visible = true;
                NetworkChange.NetworkAddressChanged += PeerNetworkChanged;
                StartPeerLink();
                await RefreshDevices();
            }));
        }

        internal bool HasWindowIcon { get { return Icon != null && Icon.Width > 0 && ShowInTaskbar; } }

        internal bool CheckLayout()
        {
            PerformLayout();
            ApplyPalette(false);
            bool light = BackColor.ToArgb() == unchecked((int)0xfffaf4ec) && registeredList.Width > 0;
            ApplyPalette(true);
            return light && BackColor.ToArgb() == unchecked((int)0xff171523) && endpointList.Width > 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                NetworkChange.NetworkAddressChanged -= PeerNetworkChanged;
                ownerRefresh.Stop();
                if (peerLink != null) peerLink.Dispose();
                preferences.Dispose();
                endpointMenu.Dispose();
                DisposeTray();
                ownerRefresh.Dispose();
            }
            base.Dispose(disposing);
            if (disposing && windowIcon != null) windowIcon.Dispose();
        }

        private async Task RefreshDevices()
        {
            if (reading) return;
            reading = true;
            refresh.Enabled = add.Enabled = false;
            status.Text = "この PC の Bluetooth 状態を確認中…";
            try
            {
                var devices = await Task.Run(() => BluetoothDevices.ReadPairedAudio());
                if (IsDisposed) return;
                paired = devices;
                UpdateRegistered(null);
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                if (IsDisposed) return;
                paired.Clear();
                registeredList.Items.Clear();
                status.Text = "Bluetooth 設定で利用可否を確認してください（Windows " + error.NativeErrorCode + "）。";
            }
            finally
            {
                reading = false;
                if (!IsDisposed)
                {
                    refresh.Enabled = true;
                    add.Enabled = paired.Count > 0;
                    UpdateActions();
                }
            }
            await RefreshOwners(true);
        }

        private static string DeviceKey(BluetoothDevice device)
        {
            return device.Address.ToString("X12", CultureInfo.InvariantCulture);
        }

        private static bool IsRegistered(RegistryKey key, BluetoothDevice device)
        {
            return key != null && key.GetValue(DeviceKey(device)) != null;
        }

        private void UpdateRegistered(BluetoothDevice requested)
        {
            var selection = requested ?? registeredList.SelectedItem as BluetoothDevice;
            using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Devices"))
            {
                registeredList.BeginUpdate();
                try
                {
                    registeredList.Items.Clear();
                    foreach (BluetoothDevice device in paired.Where(device => IsRegistered(key, device)))
                    {
                        int index = registeredList.Items.Add(device);
                        if (selection != null && selection.Address == device.Address) registeredList.SelectedIndex = index;
                    }
                    if (registeredList.SelectedIndex < 0 && registeredList.Items.Count > 0) registeredList.SelectedIndex = 0;
                }
                finally { registeredList.EndUpdate(); }
            }
            ShowDeviceStatus();
        }

        private void ShowDeviceStatus()
        {
            UpdateActions();
            var device = registeredList.SelectedItem as BluetoothDevice;
            RefreshDashboardSummary();
            status.Text = device == null
                ? (paired.Count == 0 ? "Windows の Bluetooth 設定で音声機器をペアリングしてください。"
                    : "左下の「機器・端末を管理」から音声機器を追加できます。")
                : "";
            if (!reading && !switching && Visible) ResetOwnerDisplay();
        }

        private async void ResetOwnerDisplay()
        {
            foreach (PeerEndpoint endpoint in endpointList.Items.OfType<PeerEndpoint>()) endpoint.State = "UNKNOWN";
            RefreshDashboardSummary();
            await RefreshOwners();
        }

        private async Task RefreshOwners(bool requested = false)
        {
            var device = registeredList.SelectedItem as BluetoothDevice;
            PeerConfig config = peers;
            if (device == null || reading || switching || !Visible || IsDisposed || Disposing) return;
            if (readingPeers)
            {
                if (requested) refreshPeersAgain = true;
                return;
            }
            readingPeers = true;
            try
            {
                var connected = Task.Run(() =>
                {
                    try { return PeerHandoff.FindPaired(device.Address); }
                    catch (Win32Exception) { return null; }
                });
                var states = await QueryStates(config, DeviceKey(device));
                BluetoothDevice latest = await connected;
                if (IsDisposed || config != peers || device != registeredList.SelectedItem) return;
                if (latest != null)
                {
                    device.Connected = latest.Connected;
                    registeredList.Invalidate();
                    UpdateActions();
                }
                foreach (PeerEndpoint endpoint in endpointList.Items.OfType<PeerEndpoint>())
                {
                    string state;
                    endpoint.State = states.TryGetValue(endpoint.Address, out state) ? state : "UNKNOWN";
                }
                RefreshDashboardSummary();
            }
            finally
            {
                readingPeers = false;
                if (refreshPeersAgain && !IsDisposed && !Disposing)
                {
                    refreshPeersAgain = false;
                    BeginInvoke((Action)(async delegate { await RefreshOwners(); }));
                }
            }
        }

        private static async Task<Dictionary<string, string>> QueryStates(PeerConfig config, string address)
        {
            if (config == null) return new Dictionary<string, string>();
            if (!config.HasTunnelAddress())
                return config.Peers.Keys.ToDictionary(peer => peer, peer => "TAILSCALE_OFF");
            var probes = config.Peers.Keys.Select(peer => Task.Run(() =>
            {
                string status;
                try { status = PeerLink.Request(config, peer, "STATUS", address); }
                catch (PeerReplyException) { status = "REPLY_UNVERIFIED"; }
                catch (IOException) { status = "NO_REPLY"; }
                catch (SocketException) { status = "NO_REPLY"; }
                return new KeyValuePair<string, string>(peer, status);
            }));
            return (await Task.WhenAll(probes).ConfigureAwait(false)).ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        private string ReadPeerStatus(string address)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Devices"))
                if (key == null || key.GetValue(address) == null) return "UNREGISTERED";
            try
            {
                var device = PeerHandoff.FindPaired(ulong.Parse(address, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                return device == null ? "UNREGISTERED" : device.Connected ? "CONNECTED" : "DISCONNECTED";
            }
            catch (Win32Exception) { return "UNKNOWN"; }
        }

        private void UpdateActions()
        {
            var selected = registeredList.SelectedItem as BluetoothDevice;
            UpdateHandoffButtons(selected != null, selected != null && selected.Connected);
            peerSettings.Enabled = !switching;
            registeredList.Enabled = !switching;
        }

        private void UpdateHandoffButtons(bool selected, bool connected)
        {
            bool available = !switching && !reading && selected;
            take.Enabled = available && !connected;
            take.Text = connected ? "この PC で接続済み" : "この PC で使う";
            drop.Enabled = available && connected;
            drop.Visible = connected;
        }

        private static string ReadPeerConfiguration()
        {
            using (var options = Registry.CurrentUser.OpenSubKey(OptionsKey))
            {
                var data = options == null ? null : options.GetValue("Peers") as byte[];
                return data == null ? "" : Encoding.UTF8.GetString(
                    ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser));
            }
        }

        private void ConfigurePeers()
        {
            PeerConfig config;
            try
            {
                string saved = ReadPeerConfiguration();
                config = saved.Length == 0 ? null : new PeerConfig(saved);
            }
            catch (Exception error)
            {
                if (!(error is FormatException || error is CryptographicException)) throw;
                status.Text = "保存済みの切替端末の設定を読み込めませんでした。";
                return;
            }

            string[] tunnelAddresses = config == null ? PeerConfig.TunnelAddresses().Take(2).ToArray() : new string[0];
            using (var dialog = new PeerSettingsDialog(this, config, tunnelAddresses.Length == 1 ? tunnelAddresses[0] : ""))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                using (var options = Registry.CurrentUser.CreateSubKey(OptionsKey))
                    options.SetValue("Peers", ProtectedData.Protect(Encoding.UTF8.GetBytes(dialog.Configuration),
                        null, DataProtectionScope.CurrentUser));
            }
            StartPeerLink();
        }

        private void StartPeerLink()
        {
            if (peerLink != null) peerLink.Dispose();
            peerLink = null;
            peers = null;
            endpointList.Items.Clear();
            endpointList.Items.Add("この PC");
            try
            {
                string text = ReadPeerConfiguration();
                if (text.Length == 0) return;
                peers = new PeerConfig(text);
                foreach (var entry in peers.Labels)
                    endpointList.Items.Add(new PeerEndpoint { Address = entry.Key, Label = entry.Value });
                if (!peers.HasTunnelAddress())
                {
                    status.Text = "Tailscale に接続してください。";
                    return;
                }
                peerLink = new PeerLink(peers, ReleaseForPeer, ReadPeerStatus);
                status.Text = "";
            }
            catch (Exception error)
            {
                if (!(error is FormatException || error is SocketException || error is CryptographicException)) throw;
                status.Text = "端末間の待ち受けを開始できません。切替端末の設定を確認してください。";
            }
            finally
            {
                UpdateActions();
                ResetOwnerDisplay();
            }
        }

        private void PeerNetworkChanged(object sender, EventArgs e)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (!IsDisposed && peers != null && peers.HasTunnelAddress() != (peerLink != null))
                        StartPeerLink();
                });
            }
            catch (InvalidOperationException) { }
        }

        private string ReleaseForPeer(string peer, string address)
        {
            if (!handoff.Wait(0)) return "BUSY";
            try
            {
                ulong numeric = ulong.Parse(address, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Devices"))
                    if (key == null || key.GetValue(address) == null) return "UNREGISTERED";
                BluetoothDevice device = PeerHandoff.FindPaired(numeric);
                if (device == null) return "UNREGISTERED";
                Tuple<string, DateTime> reservation;
                if (!device.Connected && reservations.TryGetValue(numeric, out reservation)
                    && reservation.Item1 != peer && DateTime.UtcNow < reservation.Item2) return "BUSY";
                reservations[numeric] = Tuple.Create(peer, DateTime.UtcNow.AddSeconds(30));
                return PeerHandoff.Release(numeric);
            }
            catch (Win32Exception) { return "UNAVAILABLE"; }
            catch (InvalidOperationException) { return "UNAVAILABLE"; }
            finally { handoff.Release(); }
        }

        private async Task TakeDevice()
        {
            var device = registeredList.SelectedItem as BluetoothDevice;
            if (device == null || device.Connected || !handoff.Wait(0)) return;
            switching = true;
            soundSettings.Visible = false;
            UpdateActions();
            PeerConfig config = peers;
            var endpoints = endpointList.Items.OfType<PeerEndpoint>().ToArray();
            var dialog = new SwitchProgress(this);
            dialog.Show(this);
            var stage = new Progress<Tuple<int, string>>(step => dialog.ShowStep(step.Item1, step.Item2));
            IProgress<Tuple<int, string>> progress = stage;
            status.Text = "切替を開始しました…";
            string outcome = "UNAVAILABLE";
            try
            {
                outcome = await Task.Run(async () =>
                {
                    string connector = PeerHandoff.FindConnector();
                    BluetoothDevice current = PeerHandoff.FindPaired(device.Address);
                    if (current == null) return "UNREGISTERED";
                    if (!current.Connected)
                    {
                        if (config != null)
                        {
                            if (!config.HasTunnelAddress()) return "PEER_UNAVAILABLE";
                            progress.Report(Tuple.Create(0, "登録端末の接続状態を確認しています"));
                            var states = await QueryStates(config, DeviceKey(device)).ConfigureAwait(false);
                            var owners = states.Where(pair => pair.Value == "CONNECTED").Select(pair => pair.Key).ToArray();
                            if (owners.Length > 1) return "MULTIPLE_OWNERS";
                            bool uncertain = states.Values.Any(state => state != "CONNECTED" && state != "DISCONNECTED" && state != "UNREGISTERED");
                            if (owners.Length == 0 && uncertain && config.Peers.Count > 1) return "OWNER_UNKNOWN";
                            string source = owners.Length == 1 ? owners[0]
                                : uncertain && config.Peers.Count == 1 ? config.Peers.Keys.Single() : null;
                            if (source != null) return PeerHandoff.ConnectAfterRelease(DeviceKey(device), connector, () =>
                            {
                                var endpoint = endpoints.FirstOrDefault(item => item.Address == source);
                                progress.Report(Tuple.Create(1, (endpoint == null ? "接続元" : endpoint.Label) + " が音声機器を切断するのを待っています"));
                                string response = PeerLink.Request(config, source, "RELEASE", DeviceKey(device));
                                if (response == "RELEASED")
                                    progress.Report(Tuple.Create(2, "この PC の Bluetooth 接続と音声出力先を確認しています"));
                                return response;
                            });
                        }
                    }
                    progress.Report(Tuple.Create(2, "この PC の Bluetooth 接続と音声出力先を確認しています"));
                    return PeerHandoff.Connect(DeviceKey(device), connector);
                });
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is SocketException || error is Win32Exception)) throw;
                outcome = "UNAVAILABLE";
            }
            finally
            {
                handoff.Release();
                switching = false;
            }
            if (IsDisposed) return;
            string result = outcome == "ROUTED" ? "Windows の音声出力が選択した機器に切り替わりました。音を確認してください。"
                : outcome == "LINK_ONLY" ? "Bluetooth 接続は完了しました。音声出力先の自動設定を確認できませんでした。サウンド設定で対象の機器を選んでください。"
                : outcome == "CONNECTOR_MISSING" ? "接続用ファイルを読み込めません。Bluetooth 設定から接続してください。"
                : outcome == "CONNECTOR_INVALID" ? "接続用ファイルの検証に失敗しました。BTDS を再インストールしてください。"
                : outcome == "BUSY" ? "切替元が別の切替を処理中です。"
                : outcome == "UNREGISTERED" ? "両方の端末でこの機器を登録してください。"
                : outcome == "CONNECT_TIMED_OUT" ? "Windows からの接続要求が時間切れになりました。Bluetooth 設定で状態を確認してください。"
                : outcome == "CONNECT_REJECTED" ? "Windows で接続要求が失敗しました。Bluetooth 設定で機器を確認してください。"
                : outcome == "CONNECT_PATH_UNVERIFIED" ? "ペア済み機器への接続を確認できませんでした。Bluetooth 設定で状態を確認してください。"
                : outcome == "LINK_UNCONFIRMED" ? "Windows で Bluetooth 接続の成立を確認できませんでした。"
                : outcome == "WINDOWS_QUERY_FAILED" ? "Windows の Bluetooth または音声状態を取得できませんでした。"
                : outcome == "MULTIPLE_OWNERS" ? "複数の端末で接続中です。使わない端末から機器を切断してください。"
                : outcome == "OWNER_UNKNOWN" ? "接続先を確認できません。登録端末の BTDS と Tailscale を確認してください。"
                : outcome == "SOURCE_NOT_RELEASED" || outcome == "PEER_UNAVAILABLE"
                    ? "切替元の解放を確認できませんでした。相手の BTDS と Tailscale を確認してください。"
                : "切替を確認できませんでした。切替元の BTDS、Tailscale と機器の状態を確認してください。";
            string title = outcome == "LINK_ONLY" ? "出力先の確認が必要です" : "切替を確認できませんでした";
            if (outcome == "LINK_ONLY") dialog.OfferSoundSettings(OpenSoundSettings);
            dialog.Complete(title, result, outcome == "ROUTED");
            await RefreshDevices();
            if (IsDisposed) return;
            soundSettings.Visible = outcome == "LINK_ONLY";
            status.Text = result;
            UpdateActions();
        }

        private async Task DropDevice()
        {
            var device = registeredList.SelectedItem as BluetoothDevice;
            if (device == null || !handoff.Wait(0)) return;
            switching = true;
            UpdateActions();
            status.Text = "この PC の切断を確認しています…";
            string outcome = "UNAVAILABLE";
            try { outcome = await Task.Run(() => PeerHandoff.Release(device.Address)); }
            catch (Win32Exception) { }
            catch (InvalidOperationException) { }
            finally
            {
                switching = false;
                handoff.Release();
            }
            if (IsDisposed) return;
            await RefreshDevices();
            status.Text = outcome == "RELEASED" ? "この PC から切断しました。"
                : "切断を確認できませんでした。Bluetooth 設定で機器を切断してください。";
            UpdateActions();
        }

        private void ShowPairedDevices()
        {
            using (var dialog = new BtdsDialog(this, "BTDS の一覧に追加", new Size(500, 330)))
            {
                var list = new ListBox { Dock = DockStyle.Fill, AccessibleName = "ペア済み音声機器", IntegralHeight = false };
                var confirm = dialog.ActionButton("追加");
                confirm.DialogResult = DialogResult.OK;
                confirm.Enabled = false;
                var cancel = dialog.ActionButton("キャンセル");
                cancel.DialogResult = DialogResult.Cancel;
                var layout = BtdsDialog.Stack();
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(list, 0, 0);
                layout.Controls.Add(BtdsDialog.Actions(confirm, cancel), 0, 1);
                dialog.Controls.Add(layout);
                dialog.StyleList(list);
                using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Devices"))
                    foreach (BluetoothDevice device in paired.Where(device => !IsRegistered(key, device))) list.Items.Add(device);
                if (list.Items.Count == 0)
                {
                    status.Text = "ペア済みの音声機器はすべて追加済みです。";
                    return;
                }
                list.SelectedIndexChanged += delegate { confirm.Enabled = list.SelectedItem != null; };
                dialog.AcceptButton = confirm;
                dialog.CancelButton = cancel;
                if (dialog.ShowDialog(this) != DialogResult.OK || list.SelectedItem == null) return;
                var selected = (BluetoothDevice)list.SelectedItem;
                using (var key = Registry.CurrentUser.CreateSubKey(OptionsKey + @"\Devices"))
                    key.SetValue(DeviceKey(selected), 1);
                UpdateRegistered(selected);
            }
        }

        private void OpenBluetoothSettings()
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception)
            {
                status.Text = "Windows の設定から Bluetooth とデバイスを開いてください。";
            }
        }

        private void OpenSoundSettings()
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true }); }
            catch (Win32Exception) { status.Text = "Windows の設定からシステムのサウンドを開いてください。"; }
        }
    }
}
