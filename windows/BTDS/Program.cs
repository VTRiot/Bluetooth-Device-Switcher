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
[assembly: System.Reflection.AssemblyVersion("1.2.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.2.0.0")]
[assembly: System.Reflection.AssemblyInformationalVersion(Btds.Program.ReleaseVersion)]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace Btds
{
    internal static class Program
    {
        internal const string ReleaseVersion = "1.2.0";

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
        private ShareSession sharing;

        private PeerConfig RestoreSharing(PeerConfig manual, bool opening = false)
        {
            var store = new ShareStore(System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BTDS"));
            string[] rows;
            using (var options = Registry.CurrentUser.OpenSubKey(OptionsKey))
                rows = options == null ? null : options.GetValue("ShareMarks") as string[];
            if (!opening && !store.Exists && rows == null) return manual;
            rows = rows ?? new string[0];
            try
            {
                sharing = new ShareSession(store, manual, rows, marks =>
                {
                    using (var options = Registry.CurrentUser.CreateSubKey(OptionsKey))
                        options.SetValue("ShareMarks", marks.ToArray(), RegistryValueKind.MultiString);
                });
                sharing.StoreFixed = (speaker, value) =>
                {
                    var ip = new System.Net.IPAddress(PeerLink.Decode(value)).ToString();
                    var local = sharing.Configuration().Local;
                    SaveFixedEndpoint(speaker, value == "00000000" ? "" : ip == local ? Multipoint.Local : ip);
                };
                if (sharing.Snapshot != null)
                {
                    var addresses = PeerConfig.TunnelAddresses().Take(2).ToArray();
                    if (addresses.Length == 1) sharing.ChangeAddress(addresses[0]);
                }
                if (sharing.Receipt != null) sharing.Trigger();
                if (opening || sharing.Snapshot != null)
                {
                    sharing.autoSync = true;
                    return sharing.Configuration();
                }
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidDataException || error is CryptographicException)) throw;
                status.Text = "共有の情報を読めません。QR で加わり直してください";
            }
            sharing = null;
            if (manual == null) return null;
            var fallback = new SharePeers(null, manual, new ShareMarks(rows).Blocked());
            return fallback.Config(manual.Local, () => fallback, peer => null);
        }
        private IDisposable peerLink;
        private bool switching;
        private volatile string multipointSwitchAddress;
        private volatile string pinSyncAddress;
        private bool pinSettingsBusy;

        private static string FixedEndpoint(string address)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Multipoint"))
                return key == null ? "" : key.GetValue(address, "") as string ?? "";
        }

        private async void ConfigureMultipoint()
        {
            var device = registeredList.SelectedItem as BluetoothDevice;
            if (device == null || switching) return;
            string address = DeviceKey(device);
            if (sharing != null)
            {
                sharing.OpenList();
                var current = sharing.Configuration();
                if (current != null) UpdateSharedList(current);
            }
            var choices = new List<PeerEndpoint>
            {
                new PeerEndpoint { Address = "", Label = "オフ" },
                new PeerEndpoint { Address = Multipoint.Local, Label = "この PC" }
            };
            choices.AddRange(endpointList.Items.OfType<PeerEndpoint>());
            using (var dialog = new BtdsDialog(this, "接続を残す端末", new Size(520, 350)))
            {
                var layout = BtdsDialog.Stack();
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                var hint = new Label { Text = "マルチポイントを有効にし、参加するすべての BTDS で同じ端末を選んでください。", AutoSize = true, MaximumSize = new Size(450, 0) };
                var list = new ListBox { Dock = DockStyle.Fill, AccessibleName = "固定端末", IntegralHeight = false };
                list.Items.AddRange(choices.ToArray());
                string saved = FixedEndpoint(address);
                list.SelectedIndex = choices.FindIndex(choice => choice.Address == saved);
                var confirm = dialog.ActionButton("保存");
                confirm.DialogResult = DialogResult.OK;
                confirm.Enabled = list.SelectedItem != null;
                list.SelectedIndexChanged += delegate { confirm.Enabled = list.SelectedItem != null; };
                var cancel = dialog.ActionButton("キャンセル");
                cancel.DialogResult = DialogResult.Cancel;
                layout.Controls.Add(hint, 0, 0);
                layout.Controls.Add(list, 0, 1);
                layout.Controls.Add(BtdsDialog.Actions(confirm, cancel), 0, 2);
                dialog.Controls.Add(layout);
                dialog.StyleList(list);
                dialog.AcceptButton = confirm;
                dialog.CancelButton = cancel;
                if (dialog.ShowDialog(this) != DialogResult.OK || list.SelectedItem == null) return;
                await SetFixedEndpoint(((PeerEndpoint)list.SelectedItem).Address);
            }
        }

        private async Task SetFixedEndpoint(string endpoint)
        {
            var device = registeredList.SelectedItem as BluetoothDevice;
            var config = sharing == null ? peers : sharing.Configuration();
            if (device == null || config == null || !config.HasTunnelAddress() || switching || pinSettingsBusy) return;
            string address = DeviceKey(device);
            config = config.Select(address);
            string target = endpoint == Multipoint.Local ? config.Local : endpoint.Length == 0 ? Multipoint.Off : endpoint;
            string coordinator = Multipoint.Coordinator(config);
            pinSettingsBusy = true;
            UpdateActions();
            status.Text = "固定端末の指定を反映しています…";
            string result;
            try
            {
                result = await Task.Run(() =>
                {
                    string saved = coordinator == config.Local
                        ? ApplyFixedToGroup(config, address, target)
                        : RequestPin(config, coordinator, "SET", address, target);
                    if (saved != "PIN_SAVED") return saved;
                    var checks = config.Peers.Keys.ToDictionary(peer => peer, peer => Task.Run(() =>
                        RequestPin(config, peer, "VERIFY", address, target)));
                    Task.WhenAll(checks.Values).GetAwaiter().GetResult();
                    var verified = checks.Where(pair => pair.Value.Result == "PIN_READY").Select(pair => config.Labels[pair.Key]).ToList();
                    var failed = checks.Where(pair => pair.Value.Result != "PIN_READY").Select(pair => config.Labels[pair.Key]).ToList();
                    (FixedEndpoint(address) == LocalFixedValue(config, target) ? verified : failed).Insert(0, "この PC");
                    return "確認した端末　" + string.Join("、", verified) +
                        (failed.Count == 0 ? "" : "\n確認できなかった端末　" + string.Join("、", failed)) +
                        "\nこの一覧にない端末への反映は確認できていません。";
                });
            }
            finally { pinSettingsBusy = false; }
            if (IsDisposed) return;
            if (sharing != null) sharing.Trigger();
            status.Text = result.StartsWith("確認した端末", StringComparison.Ordinal) ? result
                : "固定先を保存できませんでした。一部の端末だけ設定が変わっている可能性があります。\n"
                    + "機器の登録と Tailscale の接続を確認し、「共有を設定」で端末の登録をそろえてください。";
            MessageBox.Show(this, status.Text, "接続を残す端末");
            UpdateActions();
            await RefreshOwners();
        }

        private string PinRequest(PeerConfig config, string peer, string address, string command)
        {
            int end = command.IndexOf('_', 4);
            string action = command.Substring(4, end - 4);
            string target = command.Substring(end + 1).Replace('_', '.');
            if (target != Multipoint.Off && target != config.Local && !config.Peers.ContainsKey(target)) return "UNAVAILABLE";
            string coordinator = Multipoint.Coordinator(config);
            if (action == "SET")
                return coordinator == config.Local ? ApplyFixedToGroup(config, address, target) : "UNAVAILABLE";
            if (action == "VERIFY")
                return pinSyncAddress != address && FixedEndpoint(address) == LocalFixedValue(config, target) ? "PIN_READY" : "UNAVAILABLE";
            if (peer != coordinator || !handoff.Wait(0)) return "BUSY";
            try
            {
                if (!IsRegisteredAddress(address)) return "UNREGISTERED";
                if (action == "APPLY")
                {
                    SaveFixedEndpoint(address, LocalFixedValue(config, target));
                    UpdateShareSpeakers(false);
                }
                return "PIN_READY";
            }
            finally { handoff.Release(); }
        }

        private string ApplyFixedToGroup(PeerConfig config, string address, string target)
        {
            if (!handoff.Wait(0)) return "BUSY";
            pinSyncAddress = address;
            try
            {
                if (!IsRegisteredAddress(address)) return "UNREGISTERED";
                var recipients = config.Peers.Keys.OrderBy(peer => peer != target).ToArray();
                if (!GroupPinRequest(config, recipients, "CHECK", address, target)) return "UNAVAILABLE";
                if (target == config.Local) SaveFixedEndpoint(address, Multipoint.Local);
                if (target != Multipoint.Off && target != config.Local
                    && RequestPin(config, target, "APPLY", address, target) != "PIN_READY") return "UNAVAILABLE";
                if (!GroupPinRequest(config, recipients.Where(peer => peer != target), "APPLY", address, target))
                    return "UNAVAILABLE";
                SaveFixedEndpoint(address, LocalFixedValue(config, target));
                UpdateShareSpeakers(false);
                return "PIN_SAVED";
            }
            finally
            {
                pinSyncAddress = null;
                handoff.Release();
            }
        }

        private static bool GroupPinRequest(PeerConfig config, IEnumerable<string> recipients, string action,
            string address, string target)
        {
            var requests = recipients.Select(peer => Task.Run(() => RequestPin(config, peer, action, address, target))).ToArray();
            return Task.WhenAll(requests).GetAwaiter().GetResult().All(result => result == "PIN_READY");
        }

        private static string RequestPin(PeerConfig config, string peer, string action, string address, string target)
        {
            try { return PeerLink.Request(config, peer, Multipoint.Command(action, target), address); }
            catch (IOException) { return "UNAVAILABLE"; }
            catch (SocketException) { return "UNAVAILABLE"; }
        }

        private static string LocalFixedValue(PeerConfig config, string target)
        {
            return target == Multipoint.Off ? "" : target == config.Local ? Multipoint.Local : target;
        }

        private static void SaveFixedEndpoint(string address, string endpoint)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(OptionsKey + @"\Multipoint"))
                key.SetValue(address, endpoint);
        }

        private static bool IsRegisteredAddress(string address)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Devices"))
                return key != null && key.GetValue(address) != null;
        }
        private bool readingPeers;
        private bool refreshPeersAgain;
        private readonly System.Windows.Forms.Timer ownerRefresh = new System.Windows.Forms.Timer();

        internal MainWindow() : this(false) { }

        internal MainWindow(bool startInTray)
        {
            SuspendLayout();
            Text = "BTDS " + Program.ReleaseVersion;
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
            Activated += delegate
            {
                ApplyTheme();
                if (sharing != null)
                {
                    sharing.OpenList();
                    if (sharing.NeedsSave) status.Text = "共有の保存に失敗しました。再試行します。";
                }
            };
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
                Microsoft.Win32.SystemEvents.PowerModeChanged += SharePowerChanged;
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
                Microsoft.Win32.SystemEvents.PowerModeChanged -= SharePowerChanged;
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
                if (sharing != null)
                {
                    config = sharing.Configuration();
                    if (config != null) UpdateSharedList(config);
                }
                var states = await QueryStates(config == null ? null : config.Select(DeviceKey(device)), DeviceKey(device));
                BluetoothDevice latest = await connected;
                if (IsDisposed || sharing == null && config != peers || device != registeredList.SelectedItem) return;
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
                new KeyValuePair<string, string>(peer, QueryPeerState(config, peer, address))));
            return (await Task.WhenAll(probes).ConfigureAwait(false)).ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        private static string QueryPeerState(PeerConfig config, string peer, string address)
        {
            try { return PeerLink.Request(config, peer, "STATUS", address); }
            catch (PeerReplyException) { return "REPLY_UNVERIFIED"; }
            catch (IOException) { return "NO_REPLY"; }
            catch (SocketException) { return "NO_REPLY"; }
        }

        private string ReadPeerStatus(string address)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Devices"))
                if (key == null || key.GetValue(address) == null) return "UNREGISTERED";
            try
            {
                var device = PeerHandoff.FindPaired(ulong.Parse(address, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                return device == null ? "UNREGISTERED" : Multipoint.Status(FixedEndpoint(address),
                    multipointSwitchAddress == address || pinSyncAddress == address, device.Connected ? "CONNECTED" : "DISCONNECTED");
            }
            catch (Win32Exception) { return "UNKNOWN"; }
        }

        private void UpdateActions()
        {
            var selected = registeredList.SelectedItem as BluetoothDevice;
            UpdateHandoffButtons(selected != null, selected != null && selected.Connected);
            peerSettings.Enabled = !switching && !pinSettingsBusy;
            registeredList.Enabled = !switching && !pinSettingsBusy;
        }

        private void UpdateHandoffButtons(bool selected, bool connected)
        {
            bool available = !switching && !pinSettingsBusy && !reading && selected;
            take.Enabled = available && !connected;
            take.Text = connected ? "この PC で接続済み" : "この PC で使う";
            var device = registeredList.SelectedItem as BluetoothDevice;
            drop.Enabled = available && connected && (device == null || FixedEndpoint(DeviceKey(device)) != Multipoint.Local);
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

        internal ShareJoin BeginShare(string local, string label, string code, IDictionary<string, string> speakers)
        {
            var address = PeerConfig.TailAddress(local);
            if (!PeerConfig.TunnelAddresses().Contains(address)) throw new IOException();
            if (sharing == null)
            {
                string text = ReadPeerConfiguration();
                RestoreSharing(text.Length == 0 ? null : new PeerConfig(text), true);
            }
            if (sharing == null) throw new IOException();
            sharing.OpenList();
            var operation = sharing.BeginJoin(ShareRecord.Hex(System.Net.IPAddress.Parse(address).GetAddressBytes()),
                1, label, code, speakers);
            if (code == null && !(peerLink is ShareServer))
            {
                var snapshot = sharing.Latest().Config(address, sharing.Latest, peer => null);
                AttachShare(snapshot, sharing.Latest, sharing.Receive);
            }
            return operation;
        }

        internal bool ExchangeShare(string local, bool first)
        {
            return sharing.ExchangeJoin(local, first);
        }

        internal void AttachShare(PeerConfig snapshot, Func<SharePeers> latest,
            Action<string, System.Net.Sockets.NetworkStream, string> receive)
        {
            if (peerLink != null) peerLink.Dispose();
            peers = snapshot;
            var server = new ShareServer(new System.Net.IPEndPoint(System.Net.IPAddress.Parse(snapshot.Local), 47683),
                latest, receive, ReleaseForPeer, ReadPeerStatus,
                (peer, address, command) => PinRequest(ShareSession.PinTable(snapshot, latest, address), peer, address, command));
            if (sharing != null) server.Requested = sharing.SpeakerRequested;
            peerLink = server;
            UpdateActions();
            ResetOwnerDisplay();
        }

        private Dictionary<string, string> ShareSpeakers(string local)
        {
            var localAddress = ShareRecord.Hex(System.Net.IPAddress.Parse(local).GetAddressBytes());
            var speakers = new Dictionary<string,string>();
            using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Devices"))
            {
                if (key != null)
                {
                    foreach (var device in paired.Where(d => IsRegistered(key, d)))
                    {
                        var id = DeviceKey(device);
                        var fixedTo = FixedEndpoint(id);
                        speakers[id] = fixedTo == "" ? "00000000" : fixedTo == Multipoint.Local ? localAddress :
                            ShareRecord.Hex(System.Net.IPAddress.Parse(fixedTo).GetAddressBytes());
                    }
                }
            }
            return speakers;
        }

        private void UpdateShareSpeakers(bool added)
        {
            if (sharing == null || sharing.Snapshot == null) return;
            var current = sharing.Snapshot;
            var own = current.Group.Status.ContainsKey(current.Self) ? current.Group.Status[current.Self] : current.Group.Joined[current.Self];
            var speakers = ShareSpeakers(new System.Net.IPAddress(PeerLink.Decode(own.Address)).ToString());
            if (added) sharing.CopyFixed(speakers, sharing.StoreFixed);
            var currentStatus = sharing.Snapshot.Group.Status;
            bool changed = !currentStatus.ContainsKey(current.Self) ||
                !currentStatus[current.Self].Speakers.OrderBy(x => x.Key).SequenceEqual(speakers.OrderBy(x => x.Key));
            if (changed) sharing.Publish(own.Address, own.Device, own.Name, speakers, sharing.Clock(), true);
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
                sharing = null;
                peers = RestoreSharing(text.Length == 0 ? null : new PeerConfig(text));
                if (peers == null) return;
                foreach (var entry in peers.Labels)
                    endpointList.Items.Add(new PeerEndpoint { Address = entry.Key, Label = entry.Value });
                if (!peers.HasTunnelAddress())
                {
                    status.Text = "Tailscale に接続してください。";
                    return;
                }
                var config = peers;
                if (sharing != null)
                {
                    UpdateShareSpeakers(false);
                    AttachShare(config, sharing.Latest, sharing.Receive);
                    sharing.Trigger();
                    return;
                }
                peerLink = new PeerLink(config, ReleaseForPeer, ReadPeerStatus,
                    (peer, address, command) => PinRequest(config, peer, address, command));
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

        private void SharePowerChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs args)
        {
            if (args.Mode == Microsoft.Win32.PowerModes.Resume) PeerNetworkChanged(sender, args);
        }

        internal ShareSession Sharing { get { return sharing; } }

        private void PeerNetworkChanged(object sender, EventArgs e)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (!IsDisposed && sharing != null)
                    {
                        var addresses = PeerConfig.TunnelAddresses().Take(2).ToArray();
                        if (addresses.Length == 1 && sharing.ChangeAddress(addresses[0]))
                        {
                            StartPeerLink();
                            return;
                        }
                        sharing.Trigger();
                    }
                    if (!IsDisposed && peers != null && peers.HasTunnelAddress() != (peerLink != null))
                        StartPeerLink();
                });
            }
            catch (InvalidOperationException) { }
        }

        private string ReleaseForPeer(string peer, string address)
        {
            return ReleaseForPeer(peer, address, null);
        }

        private string ReleaseForPeer(string peer, string address, Func<bool> authorized)
        {
            if (!handoff.Wait(0)) return "BUSY";
            try
            {
                ulong numeric = ulong.Parse(address, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                using (var key = Registry.CurrentUser.OpenSubKey(OptionsKey + @"\Devices"))
                    if (key == null || key.GetValue(address) == null) return "UNREGISTERED";
                if (FixedEndpoint(address) == Multipoint.Local) return "FIXED";
                BluetoothDevice device = PeerHandoff.FindPaired(numeric);
                if (device == null) return "UNREGISTERED";
                Tuple<string, DateTime> reservation;
                if (!device.Connected && reservations.TryGetValue(numeric, out reservation)
                    && reservation.Item1 != peer && DateTime.UtcNow < reservation.Item2) return "BUSY";
                reservations[numeric] = Tuple.Create(peer, DateTime.UtcNow.AddSeconds(30));
                return PeerHandoff.Release(numeric, authorized);
            }
            catch (Win32Exception) { return "UNAVAILABLE"; }
            catch (InvalidOperationException) { return "UNAVAILABLE"; }
            finally { handoff.Release(); }
        }

        private async Task TakeDevice()
        {
            var device = registeredList.SelectedItem as BluetoothDevice;
            if (device == null || device.Connected || !handoff.Wait(0)) return;
            string address = DeviceKey(device);
            string fixedEndpoint = FixedEndpoint(address);
            if (fixedEndpoint.Length != 0) multipointSwitchAddress = address;
            switching = true;
            soundSettings.Visible = false;
            UpdateActions();
            var activePeers = sharing == null ? peers : sharing.Configuration();
            PeerConfig config = activePeers == null ? null : activePeers.Select(address);
            var endpoints = endpointList.Items.OfType<PeerEndpoint>().ToArray();
            var dialog = new SwitchProgress(this);
            dialog.Show(this);
            var stage = new Progress<Tuple<int, string>>(step => dialog.ShowStep(step.Item1, step.Item2));
            IProgress<Tuple<int, string>> progress = stage;
            status.Text = "切替を開始しました…";
            string outcome = "UNAVAILABLE";
            string fixedState = null;
            string blockedPeer = null;
            try
            {
                outcome = await Task.Run(async () =>
                {
                    string connector = PeerHandoff.FindConnector();
                    BluetoothDevice current = PeerHandoff.FindPaired(device.Address);
                    if (current == null) return "UNREGISTERED";
                    if (fixedEndpoint.Length != 0)
                    {
                        string localResult = await TakeMultipoint(config, address, fixedEndpoint, connector, progress,
                            peer => blockedPeer = peer).ConfigureAwait(false);
                        if ((localResult == "ROUTED" || localResult == "LINK_ONLY") && fixedEndpoint != Multipoint.Local)
                        {
                            progress.Report(Tuple.Create(3, "固定端末の接続を確認しています"));
                            fixedState = Multipoint.ConfirmFixedConnection(
                                () => QueryPeerState(config, fixedEndpoint, address), () => Thread.Sleep(1000));
                        }
                        return localResult;
                    }
                    if (!current.Connected)
                    {
                        if (config != null)
                        {
                            if (!config.HasTunnelAddress()) return "PEER_UNAVAILABLE";
                            progress.Report(Tuple.Create(0, "登録端末の接続状態を確認しています"));
                            var states = await QueryStates(config, DeviceKey(device)).ConfigureAwait(false);
                            if (states.Values.Any(Multipoint.IsConfigured)) return "MULTIPOINT_BLOCKED";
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
                multipointSwitchAddress = null;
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
                : outcome == "MULTIPOINT_BLOCKED" ? "接続を残す端末または空き枠を確認できません。参加端末の BTDS、Bluetooth、固定設定を確認してください。"
                : outcome == "FIXED" ? "切替元は接続を残す端末に設定されています。"
                : outcome == "OWNER_UNKNOWN" ? "接続先を確認できません。登録端末の BTDS と Tailscale を確認してください。"
                : outcome == "SOURCE_NOT_RELEASED" || outcome == "PEER_UNAVAILABLE"
                    ? "切替元の解放を確認できませんでした。相手の BTDS と Tailscale を確認してください。"
                : "切替を確認できませんでした。切替元の BTDS、Tailscale と機器の状態を確認してください。";
            string title = outcome == "LINK_ONLY" ? "出力先の確認が必要です" : "切替を確認できませんでした";
            bool fixedWarning = fixedState != null && fixedState != Multipoint.FixedConnected;
            if (fixedWarning)
            {
                result += fixedState == Multipoint.FixedDisconnected
                    ? "\n固定端末の Bluetooth 接続が切れています。"
                    : "\n固定端末の Bluetooth 接続状態を取得できませんでした。";
                if (outcome == "ROUTED")
                    title = fixedState == Multipoint.FixedDisconnected ? "固定端末が切断されました" : "固定端末の状態を確認できませんでした";
            }
            if (outcome == "MULTIPOINT_BLOCKED" && blockedPeer != null)
                result = blockedPeer + " の固定設定を確認できません。「接続を残す端末」で設定を確認してください。";
            if (outcome == "LINK_ONLY") dialog.OfferSoundSettings(OpenSoundSettings);
            dialog.Complete(title, result, outcome == "ROUTED" && !fixedWarning);
            await RefreshDevices();
            if (IsDisposed) return;
            soundSettings.Visible = outcome == "LINK_ONLY";
            status.Text = result;
            UpdateActions();
        }

        private async Task<string> TakeMultipoint(PeerConfig config, string address, string fixedEndpoint,
            string connector, IProgress<Tuple<int, string>> progress, Action<string> failed)
        {
            if (config == null || !config.HasTunnelAddress()) return "MULTIPOINT_BLOCKED";
            progress.Report(Tuple.Create(0, "固定端末と交代する端末の接続状態を確認しています"));
            var session = sharing;
            Func<string, string, string> verify = (peer, command) =>
            {
                string reply;
                try { reply = PeerLink.Request(config, peer, command, address); }
                catch (IOException) { reply = "UNAVAILABLE"; }
                catch (SocketException) { reply = "UNAVAILABLE"; }
                if (reply != "PIN_READY") failed(config.Labels[peer]);
                return reply;
            };
            if (!ShareSession.VerifyFixed(session, config, fixedEndpoint, verify)) return "MULTIPOINT_BLOCKED";
            var states = await QueryStates(config, address).ConfigureAwait(false);
            string source;
            if (!ShareSession.Switch(session, states, fixedEndpoint, out source)) return "MULTIPOINT_BLOCKED";
            return PeerHandoff.ConnectAfterRelease(address, connector, () =>
            {
                if (source != null)
                {
                    progress.Report(Tuple.Create(1, config.Labels[source] + " の切断を待っています"));
                    string released = PeerLink.Request(config, source, "RELEASE", address);
                    if (released != "RELEASED") return released == "UNAVAILABLE" ? "MULTIPOINT_BLOCKED" : released;
                }
                if (!ShareSession.VerifyFixed(session, config, fixedEndpoint, verify)) return "MULTIPOINT_BLOCKED";
                var latest = QueryStates(config, address).GetAwaiter().GetResult();
                string occupied;
                if (!ShareSession.Switch(session, latest, fixedEndpoint, out occupied) || occupied != null)
                    return "MULTIPOINT_BLOCKED";
                progress.Report(Tuple.Create(2, "この PC の Bluetooth 接続と音声出力先を確認しています"));
                return "RELEASED";
            });
        }

        private async Task DropDevice()
        {
            var device = registeredList.SelectedItem as BluetoothDevice;
            if (device == null || FixedEndpoint(DeviceKey(device)) == Multipoint.Local || !handoff.Wait(0)) return;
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
                UpdateShareSpeakers(true);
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
