package com.btds.probe;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.bluetooth.BluetoothA2dp;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothDevice;
import android.bluetooth.BluetoothHeadset;
import android.bluetooth.BluetoothManager;
import android.bluetooth.BluetoothProfile;
import android.content.ActivityNotFoundException;
import android.content.ClipData;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.content.res.ColorStateList;
import android.content.res.Configuration;
import android.database.Cursor;
import android.graphics.Bitmap;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.InsetDrawable;
import android.graphics.drawable.RippleDrawable;
import android.graphics.drawable.StateListDrawable;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.provider.DocumentsContract;
import android.provider.Settings;
import android.util.Log;
import android.view.View;
import android.view.Gravity;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.widget.AdapterView;
import android.widget.ArrayAdapter;
import android.widget.Button;
import android.widget.EditText;
import android.widget.ImageButton;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.PopupMenu;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.TextView;
import android.widget.Toast;
import android.text.TextUtils;

import com.google.zxing.BarcodeFormat;
import com.google.zxing.EncodeHintType;
import com.google.zxing.WriterException;
import com.google.zxing.integration.android.IntentIntegrator;
import com.google.zxing.qrcode.QRCodeWriter;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.lang.reflect.InvocationTargetException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.EnumMap;
import java.util.EnumSet;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.TimeUnit;

public final class ProbeActivity extends Activity {
    private static final int READ_INVITE = 204;
    private static final int WRITE_INVITE = 205;
    private static final int PICK_INVITE_FOLDER = 206;
    private static final int READ_SHARE = 207;
    private String pendingShare;
    private static final String INVITE_FOLDER_KEY = "taildrop_invite_folder";
    private boolean checkInviteFolderOnResume;
    private boolean skipInviteFolderScanOnce;
    private int inviteScanId;
    private PeerInvite shownFolderInvite;
    private PeerInvite pendingInvite;
    private String pendingInviteLabel;
    private static final int PERMISSION_REQUEST = 1;
    private static final long SAMPLE_INTERVAL_MS = 200;
    private static final long OBSERVATION_LIMIT_MS = 15_000;
    private static final String REGISTERED_KEY = "registered_devices";
    private static final String SELECTED_KEY = "last_selected_device";
    private static final String THEME_KEY = "theme";
    private static final String PEERS_KEY = "peer_configuration";
    private static final String TAILSCALE_APP = "com.tailscale.ipn";

    private final Handler handler = new Handler(Looper.getMainLooper());
    private final List<BluetoothDevice> pairedDevices = new ArrayList<>();
    private final List<BluetoothDevice> registeredDevices = new ArrayList<>();
    private final EnumMap<AudioProfile, BluetoothProfile> proxies = new EnumMap<>(AudioProfile.class);
    private final EnumSet<AudioProfile> requested = EnumSet.noneOf(AudioProfile.class);
    private SharedPreferences preferences;
    private BluetoothAdapter adapter;
    private volatile boolean destroyed;
    private Spinner picker;
    private TextView stateView;
    private TextView headsetStateView;
    private TextView observationView;
    private Button refresh;
    private Button addDevice;
    private Button connect;
    private Button disconnect;
    private Button disconnectHeadset;
    private Button releaseAudio;
    private Button settings;
    private ImageButton menuButton;
    private Button refreshOwnersButton;
    private LinearLayout diagnostics;
    private LinearLayout ownerRows;
    private TextView ownerCaption;
    private Map<String, String> ownerStates = Map.of();
    private Map<String, String> ownerKinds = Map.of();
    private int ownerQuery;
    private boolean ownersLoading;
    private volatile boolean resumed;
    private String shownLocalOwner;
    private long nextOwnerRefresh;
    private PeerLink.Config ownerConfig;
    private BluetoothDevice ownerDevice;
    private TextView receiverStateView;
    private boolean dark;
    private Operation operation;
    private ReleaseOperation releaseOperation;
    private PeerLink.Config peers;
    private ShareSession sharing;
    private java.io.Closeable peerListener;
    private boolean requestingPeer;
    private SwitchProgress switchProgress;
    private record Reservation(String peer, long ends) { }
    private final Map<String, Reservation> reservations = new HashMap<>();

    private final Runnable refreshIdleState = new Runnable() {
        @Override public void run() {
            if (isIdle()) {
                renderState();
                if (peers != null && selectedDevice() != null && !ownersLoading
                        && SystemClock.elapsedRealtime() >= nextOwnerRefresh) refreshOwners();
            }
            handler.postDelayed(this, 1_000);
        }
    };

    private final BluetoothProfile.ServiceListener listener = new BluetoothProfile.ServiceListener() {
        @Override public void onServiceConnected(int profile, BluetoothProfile proxy) {
            if (destroyed) {
                adapter.closeProfileProxy(profile, proxy);
                return;
            }
            proxies.put(AudioProfile.forId(profile), proxy);
            renderState();
        }

        @Override public void onServiceDisconnected(int profile) {
            proxies.remove(AudioProfile.forId(profile));
            renderState();
        }
    };

    @Override protected void onCreate(Bundle savedInstanceState) {
        preferences = getSharedPreferences("btds_devices", MODE_PRIVATE);
        int theme = preferences.getInt(THEME_KEY, 0);
        int night = getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK;
        dark = theme == 2 || (theme == 0 && night == Configuration.UI_MODE_NIGHT_YES);
        setTheme(dark ? R.style.BtdsDark : R.style.BtdsLight);
        super.onCreate(savedInstanceState);
        adapter = getSystemService(BluetoothManager.class).getAdapter();

        LinearLayout screen = new LinearLayout(this);
        screen.setOrientation(LinearLayout.VERTICAL);
        screen.setBackgroundColor(dark ? 0xff171523 : 0xfffaf4ec);
        ScrollView scroll = new ScrollView(this);
        screen.addView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        LinearLayout panel = new LinearLayout(this);
        panel.setOrientation(LinearLayout.VERTICAL);
        int padding = dp(18);
        panel.setPadding(padding, padding, padding, padding);
        scroll.addView(panel);
        screen.setOnApplyWindowInsetsListener((view, insets) -> {
            var bars = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout());
            view.setPadding(bars.left, bars.top, bars.right, bars.bottom);
            return insets;
        });
        LinearLayout header = new LinearLayout(this);
        header.setGravity(Gravity.CENTER_VERTICAL);
        ImageView logo = new ImageView(this);
        logo.setImageResource(R.mipmap.btds_icon);
        logo.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        header.addView(logo, new LinearLayout.LayoutParams(dp(48), dp(48)));
        TextView title = addText(header, "BTDS " + BuildConfig.VERSION_NAME, 26);
        title.setPadding(dp(12), 0, 0, 0);
        title.setTypeface(null, Typeface.BOLD);
        title.setLayoutParams(new LinearLayout.LayoutParams(0, -2, 1));
        menuButton = new ImageButton(this);
        menuButton.setImageResource(R.drawable.ic_menu);
        menuButton.setImageTintList(new ColorStateList(
                new int[][] {{-android.R.attr.state_enabled}, {}},
                new int[] {dark ? 0xff8e839e : 0xff786b8d, dark ? 0xffe7daf8 : 0xff403258}));
        menuButton.setBackgroundTintList(null);
        menuButton.setStateListAnimator(null);
        GradientDrawable menuMask = new GradientDrawable();
        menuMask.setShape(GradientDrawable.OVAL);
        menuMask.setColor(0xffffffff);
        menuButton.setBackground(new RippleDrawable(
                ColorStateList.valueOf(dark ? 0x33bb9bff : 0x26524287), null, menuMask));
        menuButton.setScaleType(ImageView.ScaleType.CENTER);
        menuButton.setContentDescription("BTDS のメニュー");
        menuButton.setOnClickListener(this::showMainMenu);
        header.addView(menuButton, new LinearLayout.LayoutParams(dp(48), dp(48)));
        panel.addView(header);

        LinearLayout selection = addCard(panel);
        addText(selection, "登録済み機器", 18).setTypeface(null, Typeface.BOLD);
        picker = new Spinner(this);
        picker.setContentDescription("登録済み機器");
        picker.setMinimumHeight(dp(48));
        selection.addView(picker, new LinearLayout.LayoutParams(-1, -2));
        stateView = addText(selection, "", 16);
        headsetStateView = addText(selection, "", 16);
        addDevice = addButton(selection, "すべてのペア済み機器から追加", this::showPairedDevices);

        releaseAudio = addButton(selection, "このスマホから切断", this::startRelease);
        styleDisconnect(releaseAudio);

        LinearLayout owners = addCard(panel);
        addText(owners, "登録済み端末", 18).setTypeface(null, Typeface.BOLD);
        ownerCaption = addText(owners, "", 14);
        ownerRows = new LinearLayout(this);
        ownerRows.setOrientation(LinearLayout.VERTICAL);
        owners.addView(ownerRows);
        refreshOwnersButton = addButton(owners, "接続状態を更新", this::refreshOwners);

        diagnostics = addCard(panel);
        diagnostics.setVisibility(View.GONE);
        addText(diagnostics, "詳細・診断", 18).setTypeface(null, Typeface.BOLD);
        observationView = addText(diagnostics, "接続や切断を行うと、要求応答とプロファイルの状態が表示されます。", 16);
        observationView.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        settings = addButton(diagnostics, "Bluetooth 設定を開く",
                () -> startActivity(new Intent(Settings.ACTION_BLUETOOTH_SETTINGS)));
        disconnect = addButton(diagnostics, "メディア音声を切断", () -> start(AudioProfile.A2DP, false));
        disconnectHeadset = addButton(diagnostics, "通話を切断", () -> start(AudioProfile.HFP, false));
        styleDisconnect(disconnect);
        styleDisconnect(disconnectHeadset);
        refresh = addButton(diagnostics, "ペア済み機器を更新", this::requestOrRefresh);
        receiverStateView = addText(diagnostics, "", 15);
        if (!hasPermission()) diagnostics.setVisibility(View.VISIBLE);

        LinearLayout footer = new LinearLayout(this);
        footer.setOrientation(LinearLayout.VERTICAL);
        footer.setPadding(padding, 0, padding, dp(8));
        screen.addView(footer);
        connect = addButton(footer, "このスマホで接続を試す", this::chooseSource);
        setActionColors(connect, dark ? 0xff83e0a5 : 0xff17613b, dark ? 0xff10291b : 0xfff8fff9);
        picker.setOnItemSelectedListener(new AdapterView.OnItemSelectedListener() {
            @Override public void onItemSelected(AdapterView<?> parent, View view, int position, long id) {
                BluetoothDevice device = selectedDevice();
                if (device != null) {
                    preferences.edit().putString(SELECTED_KEY, device.getAddress()).apply();
                }
                renderState();
                refreshOwners();
            }

            @Override public void onNothingSelected(AdapterView<?> parent) {
                renderState();
                refreshOwners();
            }
        });
        setContentView(screen);
    }

    int dp(int value) {
        return Math.round(value * getResources().getDisplayMetrics().density);
    }

    private void setActionColors(Button button, int background, int text) {
        int[][] states = {{-android.R.attr.state_enabled}, {}};
        button.setBackgroundTintList(new ColorStateList(states,
                new int[] {dark ? 0xff3a3055 : 0xffede7f6, background}));
        button.setTextColor(new ColorStateList(states,
                new int[] {dark ? 0xffc6bbd9 : 0xff594a72, text}));
    }

    private void styleDisconnect(Button button) {
        int[] disabled = {-android.R.attr.state_enabled};
        int accent = dark ? 0xffd946ef : 0xff8d218c;
        int label = dark ? 0xffe982f8 : 0xff8d218c;
        GradientDrawable enabled = disconnectShape(dark ? 0xff2d2643 : 0xfffff8ff, accent);
        StateListDrawable states = new StateListDrawable();
        states.addState(disabled, disconnectShape(dark ? 0xff3a3055 : 0xffede7f6,
                dark ? 0xff5c5075 : 0xffc7bada));
        states.addState(new int[0], new RippleDrawable(ColorStateList.valueOf(0x33d946ef), enabled, null));
        button.setBackground(new InsetDrawable(states, dp(3), dp(5), dp(3), dp(5)));
        button.setPadding(dp(14), dp(10), dp(14), dp(10));
        button.setTextColor(new ColorStateList(new int[][] {disabled, {}},
                new int[] {dark ? 0xffc6bbd9 : 0xff594a72, label}));
    }

    private GradientDrawable disconnectShape(int fill, int outline) {
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(fill);
        shape.setStroke(dp(1), outline);
        shape.setCornerRadius(dp(10));
        return shape;
    }

    private LinearLayout addCard(LinearLayout parent) {
        LinearLayout card = new LinearLayout(this);
        card.setOrientation(LinearLayout.VERTICAL);
        int padding = dp(14);
        card.setPadding(padding, padding, padding, padding);
        GradientDrawable background = new GradientDrawable();
        background.setColor(dark ? 0xff221f31 : 0xfffffcf8);
        background.setCornerRadius(dp(16));
        card.setBackground(background);
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(-1, -2);
        params.topMargin = dp(12);
        parent.addView(card, params);
        return card;
    }

    private void showThemeOptions() {
        new AlertDialog.Builder(this)
                .setTitle("外観")
                .setSingleChoiceItems(new String[] {"端末に合わせる", "ライト", "ダーク"},
                        preferences.getInt(THEME_KEY, 0), (dialog, mode) -> {
                            dialog.dismiss();
                            preferences.edit().putInt(THEME_KEY, mode).apply();
                            recreate();
                        })
                .setNegativeButton("閉じる", null)
                .show();
    }

    @Override protected void onResume() {
        super.onResume();
        resumed = true;
        if (isIdle()) {
            loadPairedDevices();
        }
        startPeerListener();
        refreshOwners();
        handler.postDelayed(refreshIdleState, 1_000);
        if (pendingShare != null) {
            String code = pendingShare;
            pendingShare = null;
            openShare(code);
        }
        if (!skipInviteFolderScanOnce) checkInviteFolder(checkInviteFolderOnResume);
        skipInviteFolderScanOnce = false;
        checkInviteFolderOnResume = false;
    }

    @Override protected void onPause() {
        resumed = false;
        ownerQuery++;
        ownersLoading = false;
        inviteScanId++;
        closePeerListener();
        handler.removeCallbacks(refreshIdleState);
        super.onPause();
    }

    @Override protected void onDestroy() {
        destroyed = true;
        PeerReceiverService.localBusy = false;
        PeerReceiverService.multipointSwitchAddress = null;
        if (switchProgress != null) switchProgress.close();
        if (releaseOperation != null) releaseOperation.result.complete("UNAVAILABLE");
        handler.removeCallbacksAndMessages(null);
        var closing = new java.util.HashMap<>(proxies);
        proxies.clear();
        closing.forEach((profile, proxy) -> adapter.closeProfileProxy(profile.id, proxy));
        super.onDestroy();
    }

    private void requestOrRefresh() {
        if (hasPermission()) {
            loadPairedDevices();
        } else {
            requestPermissions(new String[]{Manifest.permission.BLUETOOTH_CONNECT}, PERMISSION_REQUEST);
        }
    }

    @Override public void onRequestPermissionsResult(int code, String[] permissions, int[] results) {
        super.onRequestPermissionsResult(code, permissions, results);
        if (code == PERMISSION_REQUEST) {
            loadPairedDevices();
            startPeerListener();
            refreshOwners();
        }
    }

    private void showMainMenu(View anchor) {
        PopupMenu popup = new PopupMenu(this, anchor);
        boolean enabled = preferences.getBoolean(PeerReceiverService.BACKGROUND_KEY, true);
        popup.getMenu().add(0, 1, 0, "切替端末を追加・設定");
        popup.getMenu().add(0, 2, 0, "登録済み端末を編集").setEnabled(!preferences.getString(PEERS_KEY, "").isEmpty());
        popup.getMenu().add(0, 9, 0, "共有を設定").setEnabled(isIdle() && !pinSettingsBusy);
        popup.getMenu().add(0, 7, 0, "切替元の電源が切れているとき")
                .setEnabled(canConnectLocally(selectedDevice()));
        popup.getMenu().add(0, 3, 0, "外観");
        popup.getMenu().add(0, 4, 0, enabled ? "常駐受信を停止" : "常駐受信を開始");
        popup.getMenu().add(0, 5, 0, diagnostics.getVisibility() == View.VISIBLE ? "詳細・診断を閉じる" : "詳細・診断を開く");
        popup.getMenu().add(0, 6, 0, "Bluetooth 設定");
        var fixed = popup.getMenu().add(0, 8, 0, "接続を残す端末…");
        fixed.setEnabled(selectedDevice() != null);
        popup.setOnMenuItemClickListener(item -> {
            switch (item.getItemId()) {
                case 1 -> showPeerMenu();
                case 2 -> showManagePeers();
                case 3 -> showThemeOptions();
                case 4 -> toggleBackgroundReception();
                case 5 -> diagnostics.setVisibility(diagnostics.getVisibility() == View.VISIBLE ? View.GONE : View.VISIBLE);
                case 6 -> startActivity(new Intent(Settings.ACTION_BLUETOOTH_SETTINGS));
                case 7 -> confirmLocalConnection(selectedDevice());
                case 8 -> configureMultipoint();
                case 9 -> openShare(null);
                default -> { return false; }
            }
            return true;
        });
        popup.show();
    }

    private String fixedEndpoint(BluetoothDevice device) {
        return device == null ? "" : preferences.getString(Multipoint.key(deviceAddress(device)), "");
    }

    private boolean pinSettingsBusy;
    private String shownFixedEndpoint;

    private void configureMultipoint() {
        BluetoothDevice device = selectedDevice();
        if (!isIdle() || device == null) return;
        if (sharing != null) {
            try { sharing.openList(); } catch (IOException ignored) { }
        }
        PeerLink.Config config = peers == null ? null : peers.select(deviceAddress(device));
        var addresses = new java.util.ArrayList<String>();
        var names = new java.util.ArrayList<String>();
        addresses.add("");
        names.add("オフ");
        addresses.add(Multipoint.LOCAL);
        names.add("この Android 端末");
        if (config != null) config.labels.forEach((address, name) -> {
            addresses.add(address);
            names.add(name);
        });
        int[] selected = {addresses.indexOf(fixedEndpoint(device))};
        new AlertDialog.Builder(this).setTitle("接続を残す端末\n全端末で同じ端末を選択")
                .setSingleChoiceItems(names.toArray(new String[0]), selected[0], (list, index) -> selected[0] = index)
                .setNegativeButton("キャンセル", null)
                .setPositiveButton("保存", (dialog, which) -> {
                    if (selected[0] < 0 || !isIdle() || (config == null ? peers != null : config.source != peers) || !device.equals(selectedDevice())) return;
                    setFixedEndpoint(addresses.get(selected[0]));
                })
                .show();
    }

    private void setFixedEndpoint(String endpoint) {
        var device = selectedDevice();
        if (sharing != null) {
            try { peers = sharing.configuration(); } catch (IOException failed) { return; }
        }
        var config = peers == null || device == null ? peers : peers.select(deviceAddress(device));
        if (!isIdle() || pinSettingsBusy || config == null || device == null || !hasVpnAddress(config.local)) {
            Toast.makeText(this, "切替端末と Tailscale の接続を確認してください。", Toast.LENGTH_SHORT).show();
            return;
        }
        pinSettingsBusy = true;
        renderOwners(shownLocalOwner);
        renderState();
        new Thread(() -> {
            String result = FixedEndpointSync.change(config, preferences, handler, deviceAddress(device), endpoint,
                    this::bluetoothBusy);
            String report = "PIN_SAVED".equals(result)
                    ? FixedEndpointSync.report(config, preferences, deviceAddress(device), endpoint)
                    : "固定先を保存できませんでした。一部の端末だけ設定が変わっている可能性があります。\n"
                        + "機器の登録と Tailscale の接続を確認し、「共有を設定」で端末の登録をそろえてください。";
            handler.post(() -> {
                if (destroyed) return;
                pinSettingsBusy = false;
                if (sharing != null && !"PIN_SAVED".equals(result)) {
                    try { sharing.trigger(); } catch (IOException ignored) { }
                }
                shownLocalOwner = null;
                if (resumed) showInviteMessage("接続を残す端末", report);
                else observationView.setText(report);
                refreshOwners();
            });
        }, "BTDS fixed endpoint").start();
    }

    private void renderOwners(String local) {
        shownLocalOwner = local;
        shownFixedEndpoint = fixedEndpoint(selectedDevice());
        ownerCaption.setText(selectedDevice() == null ? "Bluetooth 機器を選んでください"
                : label(selectedDevice()) + " の Bluetooth 接続状態");
        ownerRows.removeAllViews();
        addOwnerRow("この端末", selectedDevice() == null ? "機器を選択" : ownerStatusLabel(local),
                local, PeerReceiverService.deviceKind(this), Multipoint.LOCAL);
        if (peers == null) return;
        for (var peer : peers.labels.entrySet()) {
            String state = ownerStates.get(peer.getKey());
            String label = selectedDevice() == null ? "機器を選択" : state == null && ownersLoading
                    ? "確認中…" : ownerStatusLabel(state);
            addOwnerRow(peer.getValue(), label, state, ownerKinds.get(peer.getKey()), peer.getKey());
        }
    }

    private void addOwnerRow(String name, String description, String state, String kind, String endpoint) {
        boolean local = Multipoint.LOCAL.equals(endpoint);
        boolean connected = "CONNECTED".equals(state) || "MP_CONNECTED".equals(state) || "FIXED_CONNECTED".equals(state);
        LinearLayout row = new LinearLayout(this);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(dp(48));
        row.setPadding(dp(10), dp(6), dp(10), dp(6));
        GradientDrawable background = new GradientDrawable();
        background.setColor(dark ? 0xff221f31 : 0xfffffcf8);
        background.setCornerRadius(dp(10));
        background.setStroke(dp(1), dark ? 0xff514664 : 0xffd9cde6);
        row.setBackground(background);
        LinearLayout.LayoutParams frame = new LinearLayout.LayoutParams(-1, -2);
        frame.topMargin = dp(6);
        ownerRows.addView(row, frame);

        int labelColor = dark ? 0xfff5f1fc : 0xff201b35;
        int statusColor = dark ? 0xffc6bbd9 : 0xff594a72;
        if (connected) {
            statusColor = local ? (dark ? 0xff83e0a5 : 0xff17613b) : (dark ? 0xffffca72 : 0xff865006);
        }
        ImageView icon = new ImageView(this);
        int image = switch (kind == null ? "" : kind) {
            case "PC" -> R.drawable.ic_endpoint_pc;
            case "PHONE" -> R.drawable.ic_endpoint_phone;
            case "TABLET" -> R.drawable.ic_endpoint_tablet;
            default -> R.drawable.ic_endpoint_unknown;
        };
        icon.setImageResource(image);
        icon.setImageTintList(ColorStateList.valueOf(labelColor));
        icon.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        row.addView(icon, new LinearLayout.LayoutParams(dp(22), dp(22)));

        TextView title = new TextView(this);
        title.setText(name);
        title.setTextSize(16);
        title.setTextColor(labelColor);
        title.setMaxLines(2);
        title.setEllipsize(TextUtils.TruncateAt.END);
        LinearLayout.LayoutParams titleSlot = new LinearLayout.LayoutParams(0, -2, 1);
        titleSlot.setMarginStart(dp(8));
        titleSlot.setMarginEnd(dp(8));
        row.addView(title, titleSlot);

        if (selectedDevice() != null && peers != null) {
            var pin = new android.widget.Switch(this);
            int[][] states = { {android.R.attr.state_checked}, {} };
            pin.setTrackTintList(new ColorStateList(states, new int[] {0xfff26a19, statusColor}));
            pin.setThumbTintList(ColorStateList.valueOf(0xffffffff));
            pin.setShowText(false);
            boolean checked = endpoint.equals(shownFixedEndpoint);
            pin.setChecked(checked);
            pin.setContentDescription(name + " の接続を残す");
            pin.setEnabled(!pinSettingsBusy);
            pin.setOnClickListener(view -> {
                pin.setChecked(checked);
                setFixedEndpoint(checked ? "" : endpoint);
            });
            row.addView(pin, new LinearLayout.LayoutParams(-2, dp(48)));
        }

        TextView status = new TextView(this);
        status.setText(description);
        status.setTextSize(14);
        status.setTextColor(statusColor);
        status.setGravity(Gravity.END);
        if (connected) status.setTypeface(null, Typeface.BOLD);
        row.addView(status, new LinearLayout.LayoutParams(dp(100), -2));
    }

    private static String ownerStatusLabel(String state) {
        if (state == null) return "未確認";
        return switch (state) {
            case "CONNECTED" -> "接続中";
            case "DISCONNECTED" -> "切断中";
            case "FIXED_CONNECTED" -> "接続中";
            case "FIXED_DISCONNECTED" -> "切断中";
            case "MP_CONNECTED" -> "接続中";
            case "MP_DISCONNECTED" -> "切断中";
            case "MP_BUSY" -> "切替中";
            case "UNREGISTERED" -> "機器が未登録";
            case "TAILSCALE_OFF" -> "Tailscale 未接続";
            case "NO_REPLY" -> "BTDS 応答なし・照合失敗";
            default -> "未確認";
        };
    }

    private void refreshOwners() {
        if (!resumed) return;
        if (sharing != null && ShareStore.displayAddress == null) {
            try {
                var latest = sharing.configuration();
                if (peers == null || latest == null || !peers.labels.equals(latest.labels) || !peers.local.equals(latest.local))
                    peers = latest;
            } catch (IOException error) { return; }
        }
        BluetoothDevice device = selectedDevice();
        PeerLink.Config config = peers;
        boolean configChanged = config != ownerConfig;
        boolean selectionChanged = configChanged || !java.util.Objects.equals(device, ownerDevice);
        if (!selectionChanged && ownersLoading) return;
        int query = ++ownerQuery;
        if (selectionChanged) ownerStates = Map.of();
        if (configChanged) ownerKinds = Map.of();
        ownerConfig = config;
        ownerDevice = device;
        nextOwnerRefresh = SystemClock.elapsedRealtime() + 10_000;
        ownersLoading = config != null && device != null && hasVpnAddress(config.local);
        if (config != null && device != null && !ownersLoading) {
            var states = new HashMap<String, String>();
            config.peers.keySet().forEach(peer -> states.put(peer, "TAILSCALE_OFF"));
            if (!ownerStates.equals(states)) shownLocalOwner = null;
            ownerStates = states;
        }
        if (selectionChanged) shownLocalOwner = null;
        renderState();
        if (!ownersLoading) return;
        String address = deviceAddress(device);
        var requests = new ArrayList<CompletableFuture<OwnerState>>();
        var selected = config.select(address);
        for (String peer : selected.peers.keySet()) {
            String previousKind = ownerKinds.get(peer);
            requests.add(CompletableFuture.supplyAsync(() -> queryOwner(selected, peer, address, previousKind)));
        }
        CompletableFuture.allOf(requests.toArray(new CompletableFuture<?>[0])).thenRun(() -> handler.post(() -> {
            if (destroyed || query != ownerQuery) return;
            var states = new HashMap<String, String>();
            var kinds = new HashMap<String, String>();
            requests.forEach(request -> {
                var result = request.join();
                states.put(result.peer(), result.status());
                if (result.kind() != null) kinds.put(result.peer(), result.kind());
            });
            if (!states.equals(ownerStates) || !kinds.equals(ownerKinds)) shownLocalOwner = null;
            ownerStates = states;
            ownerKinds = kinds;
            ownersLoading = false;
            renderState();
        }));
    }

    private record OwnerState(String peer, String status, String kind) { }

    private static OwnerState queryOwner(PeerLink.Config config, String peer, String address, String kind) {
        String status = queryOwnerStatus(config, peer, address);
        if (kind == null && !"NO_REPLY".equals(status)) {
            try { kind = PeerLink.request(config, peer, "DEVICE_TYPE", "000000000000"); }
            catch (IOException oldOrUnavailable) { kind = "UNKNOWN"; }
        }
        return new OwnerState(peer, status, kind);
    }

    private static String queryOwnerStatus(PeerLink.Config config, String peer, String address) {
        try { return PeerLink.request(config, peer, "STATUS", address); }
        catch (IOException failed) { return "NO_REPLY"; }
    }

    private void showManagePeers() {
        if (peers == null) return;
        String before = preferences.getString(PEERS_KEY, "");
        if (before.isEmpty()) return;
        var manual = new PeerLink.Config(before);
        String[] addresses = manual.peers.keySet().toArray(new String[0]);
        String[] names = manual.labels.values().toArray(new String[0]);
        new AlertDialog.Builder(this).setTitle("登録済み端末を編集")
                .setItems(names, (list, index) -> editPeer(addresses[index], names[index], before))
                .setNegativeButton("閉じる", null).show();
    }

    private void editPeer(String address, String name, String before) {
        EditText input = new EditText(this);
        input.setSingleLine(true);
        input.setHint("この端末に表示する名前");
        input.setText(name);
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle("端末の表示名を変更")
                .setView(input)
                .setNeutralButton("一覧から外す", (closed, which) -> new AlertDialog.Builder(this)
                        .setTitle(name + " を外しますか")
                        .setMessage("この端末の BTDS の登録一覧から外します。")
                        .setNegativeButton("キャンセル", null)
                        .setPositiveButton("一覧から外す", (confirm, action) -> updatePeer(before, address, null)).show())
                .setNegativeButton("キャンセル", null)
                .setPositiveButton("保存", null).create();
        dialog.setOnShowListener(unused -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            String label = input.getText().toString().trim();
            if (label.isEmpty() || label.length() > 80 || label.chars().anyMatch(Character::isISOControl)) {
                input.setError("1〜80文字で入力してください。");
                return;
            }
            updatePeer(before, address, label);
            dialog.dismiss();
        }));
        dialog.show();
    }

    private void updatePeer(String before, String address, String label) {
        if (!isIdle() || !before.equals(preferences.getString(PEERS_KEY, ""))) {
            showInviteMessage("端末の一覧を開き直してください。");
            return;
        }
        savePeerConfiguration(PeerLink.Config.updatePeer(before, address, label));
    }

    private boolean hasPermission() {
        return checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED;
    }

    private void loadPairedDevices() {
        pairedDevices.clear();
        boolean loaded = false;
        if (adapter != null && hasPermission()) {
            try {
                if (adapter.isEnabled()) {
                    pairedDevices.addAll(adapter.getBondedDevices());
                    pairedDevices.sort(Comparator.comparing(ProbeActivity::label));
                    loaded = true;
                    for (AudioProfile profile : AudioProfile.values()) {
                        if (!requested.contains(profile) && adapter.getProfileProxy(this, listener, profile.id)) {
                            requested.add(profile);
                        }
                    }
                }
            } catch (SecurityException | IllegalStateException unavailable) {
                pairedDevices.clear();
                loaded = false;
            }
        }
        if (loaded) registerTrialDefault();
        refreshRegisteredDevices(loaded);
    }

    private void registerTrialDefault() {
        if (preferences.contains(REGISTERED_KEY)) return;
        List<BluetoothDevice> matches = new ArrayList<>();
        for (BluetoothDevice device : pairedDevices) {
            String name = deviceName(device);
            if (name == null) continue;
            String normalized = name.toLowerCase(Locale.ROOT).replaceAll("\\s+", "");
            if (normalized.equals("miatoneboompro") || normalized.equals("boompro")) {
                matches.add(device);
            }
        }
        if (matches.size() == 1) registerAndSelect(matches.get(0));
    }

    private Set<String> registeredAddresses() {
        return preferences.getStringSet(REGISTERED_KEY, Set.of());
    }

    private void registerAndSelect(BluetoothDevice device) {
        String address = device.getAddress();
        Set<String> addresses = new HashSet<>(registeredAddresses());
        addresses.add(address);
        preferences.edit().putStringSet(REGISTERED_KEY, addresses).putString(SELECTED_KEY, address).apply();
        if (sharing != null) {
            try { ShareStore.updateSpeakers(preferences, true); }
            catch (IOException | java.security.GeneralSecurityException failed) {
                observationView.setText("共有の情報を保存できませんでした");
            }
        }
    }

    private void refreshRegisteredDevices(boolean loaded) {
        registeredDevices.clear();
        Set<String> addresses = registeredAddresses();
        for (BluetoothDevice device : pairedDevices) {
            if (addresses.contains(device.getAddress())) registeredDevices.add(device);
        }

        List<String> labels = new ArrayList<>();
        if (!loaded) {
            labels.add("機器一覧を取得できません");
        } else if (registeredDevices.isEmpty()) {
            labels.add("BTDS に登録したペア済み機器がありません");
        } else {
            labels.add("対象機器を選ぶ");
            for (BluetoothDevice device : registeredDevices) labels.add(label(device));
        }
        String selectedAddress = preferences.getString(SELECTED_KEY, "");
        int position = registeredDevices.size() == 1 ? 1 : 0;
        for (int i = 0; i < registeredDevices.size(); i++) {
            if (registeredDevices.get(i).getAddress().equals(selectedAddress)) {
                position = i + 1;
                break;
            }
        }
        picker.setAdapter(new ArrayAdapter<>(this, android.R.layout.simple_spinner_dropdown_item, labels));
        picker.setSelection(position);
        renderState();
    }

    private void showPairedDevices() {
        loadPairedDevices();
        if (pairedDevices.isEmpty()) {
            Toast.makeText(this, "ペア済み機器を取得できません", Toast.LENGTH_SHORT).show();
            return;
        }
        List<BluetoothDevice> choices = List.copyOf(pairedDevices);
        Set<String> addresses = registeredAddresses();
        String[] labels = new String[choices.size()];
        for (int i = 0; i < choices.size(); i++) {
            BluetoothDevice device = choices.get(i);
            labels[i] = label(device) + (addresses.contains(device.getAddress()) ? " · 登録済み" : "");
        }
        new AlertDialog.Builder(this)
                .setTitle("BTDS の一覧に追加")
                .setItems(labels, (dialog, index) -> addPairedDevice(choices.get(index)))
                .setNegativeButton("閉じる", null)
                .show();
    }

    private void addPairedDevice(BluetoothDevice chosen) {
        loadPairedDevices();
        if (!pairedDevices.contains(chosen)) {
            Toast.makeText(this, "ペア済み機器を確認できません", Toast.LENGTH_SHORT).show();
            return;
        }
        registerAndSelect(chosen);
        refreshRegisteredDevices(true);
    }

    private BluetoothDevice selectedDevice() {
        int index = picker.getSelectedItemPosition() - 1;
        return index >= 0 && index < registeredDevices.size() ? registeredDevices.get(index) : null;
    }

    private void renderState() {
        PeerReceiverService.localBusy = operation != null || releaseOperation != null || requestingPeer;
        BluetoothDevice device = selectedDevice();
        String availability = unavailableReason();
        int a2dpState = availability == null ? profileState(AudioProfile.A2DP, device) : -1;
        int headsetState = availability == null ? profileState(AudioProfile.HFP, device) : -1;
        stateView.setText("A2DP · " + stateText(availability, device, a2dpState));
        headsetStateView.setText("HFP · " + stateText(availability, device, headsetState));
        boolean idle = isIdle() && !pinSettingsBusy;
        refresh.setEnabled(idle);
        addDevice.setEnabled(idle && !pairedDevices.isEmpty());
        settings.setEnabled(idle);
        menuButton.setEnabled(idle);
        refreshOwnersButton.setEnabled(idle && device != null && peers != null);
        String local = Multipoint.status(fixedEndpoint(device), false,
                PeerReceiverService.readStatus(releaseState(a2dpState), releaseState(headsetState)));
        if (!local.equals(shownLocalOwner) || !fixedEndpoint(device).equals(shownFixedEndpoint)) renderOwners(local);
        boolean receiveInBackground = preferences.getBoolean(PeerReceiverService.BACKGROUND_KEY, true);
        receiverStateView.setVisibility(receiveInBackground ? View.VISIBLE : View.GONE);
        receiverStateView.setText(receiveInBackground ? PeerReceiverService.receiverStatus : "");
        picker.setEnabled(idle && !registeredDevices.isEmpty());
        if (!idle && (requestingPeer || (operation != null && operation.target == BluetoothProfile.STATE_CONNECTED))) {
            connect.setText("切替中…");
        } else if (a2dpState == BluetoothProfile.STATE_CONNECTED) {
            connect.setText("このスマホで接続済み");
        } else {
            connect.setText(peers == null ? "このスマホで接続を試す" : "このスマホで使う");
        }
        connect.setEnabled(idle && a2dpState == BluetoothProfile.STATE_DISCONNECTED);
        boolean canRelease = idle && !Multipoint.LOCAL.equals(fixedEndpoint(device));
        disconnect.setEnabled(canRelease && a2dpState == BluetoothProfile.STATE_CONNECTED);
        disconnectHeadset.setEnabled(canRelease && headsetState == BluetoothProfile.STATE_CONNECTED);
        releaseAudio.setEnabled(canRelease && a2dpState >= 0 && headsetState >= 0
                && (a2dpState == BluetoothProfile.STATE_CONNECTED
                    || headsetState == BluetoothProfile.STATE_CONNECTED));
    }

    private static String stateText(String availability, BluetoothDevice device, int state) {
        if (availability != null) return availability;
        if (device == null) return "対象を選択してください";
        return stateName(state);
    }

    private String unavailableReason() {
        if (adapter == null) return "Bluetooth 非対応";
        if (!hasPermission()) return "「ペア済み機器を更新」から付近のデバイスを許可してください";
        try {
            if (!adapter.isEnabled()) return "Bluetooth がオフです";
        } catch (SecurityException denied) {
            return "Bluetooth の状態を取得する権限がありません";
        }
        return null;
    }

    private int profileState(AudioProfile profile, BluetoothDevice device) {
        BluetoothProfile proxy = proxies.get(profile);
        if (device == null || proxy == null || !hasPermission()) return -1;
        try {
            if (adapter.isEnabled() && device.getBondState() == BluetoothDevice.BOND_BONDED) {
                return proxy.getConnectionState(device);
            }
        } catch (SecurityException | IllegalStateException unavailable) {
            return -1;
        }
        return -1;
    }

    private void start(AudioProfile profile, boolean connecting) {
        if (!isIdle()) return;
        BluetoothDevice device = selectedDevice();
        if (!connecting && Multipoint.LOCAL.equals(fixedEndpoint(device))) return;
        int expected = connecting ? BluetoothProfile.STATE_DISCONNECTED : BluetoothProfile.STATE_CONNECTED;
        if (profileState(profile, device) != expected) {
            String message = "直前に Bluetooth の状態が変わりました。機器の状態を確認してください。";
            observationView.setText(message);
            if (connecting) finishSwitch(false, message);
            renderState();
            return;
        }

        String method = connecting ? "connect" : "disconnect";
        int target = connecting ? BluetoothProfile.STATE_CONNECTED : BluetoothProfile.STATE_DISCONNECTED;
        String deviceLabel = label(device);
        long started = SystemClock.elapsedRealtime();
        String response = requestProfileOperation(profile, method, device);
        operation = new Operation(profile, device, target, started, expected,
                deviceLabel + " · " + method + "\n要求応答  " + response + " (" + elapsed(started) + " ms)");
        sample();
    }

    private String requestProfileOperation(AudioProfile profile, String method, BluetoothDevice device) {
        try {
            Object result = profile.api.getMethod(method, BluetoothDevice.class).invoke(proxies.get(profile), device);
            if (Boolean.TRUE.equals(result)) return "受付 (true)";
            if (Boolean.FALSE.equals(result)) return "拒否 (false)";
            return "未判定の戻り値";
        } catch (NoSuchMethodException unavailable) {
            return "メソッド不可視 (NoSuchMethodException)";
        } catch (InvocationTargetException failed) {
            return "呼出先例外 (" + failed.getCause().getClass().getSimpleName() + ")";
        } catch (IllegalAccessException | SecurityException denied) {
            return "呼出拒否 (" + denied.getClass().getSimpleName() + ")";
        }
    }

    private boolean isIdle() {
        return !bluetoothBusy() && FixedEndpointSync.syncingAddress == null;
    }

    private boolean bluetoothBusy() {
        return operation != null || releaseOperation != null || requestingPeer || PeerReceiverService.remoteBusy;
    }

    private void startRelease() {
        if (!isIdle()) return;
        BluetoothDevice device = selectedDevice();
        if (device == null || Multipoint.LOCAL.equals(fixedEndpoint(device))) return;
        releaseOperation = new ReleaseOperation(device, label(device), null);
        sampleRelease();
    }

    private void sampleRelease() {
        ReleaseOperation current = releaseOperation;
        int a2dp = profileState(AudioProfile.A2DP, current.device);
        int hfp = profileState(AudioProfile.HFP, current.device);
        long elapsed = elapsed(current.started);
        AudioRelease.Step step = current.sequence.observe(releaseState(a2dp), releaseState(hfp), elapsed);
        AudioProfile profile = switch (step) {
            case DISCONNECT_A2DP -> AudioProfile.A2DP;
            case DISCONNECT_HFP -> AudioProfile.HFP;
            default -> null;
        };
        if (profile != null && !current.valid.getAsBoolean()) {
            releaseOperation = null;
            current.result.complete("UNAVAILABLE");
            renderState();
            return;
        }
        if (profile != null) {
            current.requests.append(profile.name()).append(" 切断要求 · ")
                    .append(requestProfileOperation(profile, "disconnect", current.device))
                    .append(" (").append(elapsed(current.started)).append(" ms)\n");
        }
        String outcome;
        if (step == AudioRelease.Step.RELEASED) {
            outcome = "両方の切断を確認 (" + elapsed + " ms)\n移動先の端末で接続し、音を確認してください。";
            current.result.complete("RELEASED");
            releaseOperation = null;
        } else if (step == AudioRelease.Step.TIMED_OUT) {
            outcome = "切断を確認できませんでした。Bluetooth 設定を開き、この機器を切断してください。";
            current.result.complete("UNAVAILABLE");
            releaseOperation = null;
        } else {
            outcome = "切断状態を確認中 (" + elapsed + " ms)";
            handler.postDelayed(this::sampleRelease, Math.min(SAMPLE_INTERVAL_MS, AudioRelease.LIMIT_MS - elapsed));
        }
        observationView.setText(current.label + "\n" + current.requests
                + "A2DP · " + stateName(a2dp) + "\nHFP · " + stateName(hfp) + "\n" + outcome);
        renderState();
    }

    private void showPeerMenu() {
        inviteScanId++;
        new AlertDialog.Builder(this).setTitle("切替端末を追加・設定")
                .setItems(new String[]{"Taildrop の招待を確認", "Taildrop 受信フォルダを設定",
                        "招待ファイルを開く", "招待 QR コードを読み取る", "他の端末を招待",
                        "登録済み端末から候補を探す", "手動設定"}, (dialog, item) -> {
                    if (item == 0) {
                        checkInviteFolder(true);
                    } else if (item == 1) {
                        selectInviteFolder();
                    } else if (item == 2) {
                        Intent open = new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*")
                                .addCategory(Intent.CATEGORY_OPENABLE);
                        startActivityForResult(open, READ_INVITE);
                    } else if (item == 3) {
                        new IntentIntegrator(this).setDesiredBarcodeFormats(IntentIntegrator.QR_CODE)
                                .setCaptureActivity(PortraitQrActivity.class)
                                .setPrompt("BTDS の招待 QR コードを枠に合わせてください")
                                .setOrientationLocked(false).setBeepEnabled(false).initiateScan();
                    } else if (item == 4) {
                        showCreateInvite();
                    } else if (item == 5) {
                        showIntroductions();
                    } else {
                        showPeerOptions();
                    }
                }).setNegativeButton("閉じる", null).show();
    }

    private void showCreateInvite() {
        showCreateInvite("", "");
    }

    private void showIntroductions() {
        PeerLink.Config config = peers;
        if (config == null || !hasVpnAddress(config.local)) {
            showInviteMessage("登録済み端末と Tailscale の接続を確認してください。");
            return;
        }
        AlertDialog scan = new AlertDialog.Builder(this).setTitle("端末の候補を検索中")
                .setMessage("登録済み端末に問い合わせています。")
                .setNegativeButton("閉じる", null).show();
        var requests = new ArrayList<CompletableFuture<Map<String, String>>>();
        for (String peer : config.peers.keySet()) {
            requests.add(CompletableFuture.supplyAsync(() -> {
                try { return PeerLink.directory(config, peer); }
                catch (IOException ignored) { return Map.of(); }
            }));
        }
        CompletableFuture.allOf(requests.toArray(new CompletableFuture<?>[0])).thenRun(() -> handler.post(() -> {
            if (destroyed || !scan.isShowing()) return;
            scan.dismiss();
            if (!resumed || config != peers) return;
            var found = new LinkedHashMap<String, String>();
            requests.forEach(request -> request.join().forEach(found::putIfAbsent));
            if (found.isEmpty()) {
                showInviteMessage("端末の候補が見つかりませんでした", "登録済み端末が起動し、端末紹介に対応した BTDS を使っているか確認してください。");
                return;
            }
            var addresses = found.keySet().toArray(new String[0]);
            var labels = found.values().toArray(new String[0]);
            String[] rows = new String[addresses.length];
            for (int index = 0; index < rows.length; index++) rows[index] = labels[index] + "  ·  " + addresses[index];
            new AlertDialog.Builder(this).setTitle("招待できる端末の候補")
                    .setItems(rows, (list, index) -> showCreateInvite(addresses[index], labels[index]))
                    .setNegativeButton("閉じる", null).show();
        }));
    }

    private void showCreateInvite(String suggestedAddress, String suggestedLabel) {
        Set<String> addresses = PeerReceiverService.vpnAddresses(this);
        String local = peers != null ? peers.local : addresses.size() == 1 ? addresses.iterator().next() : "";
        if (!addresses.contains(local)) {
            showInviteMessage("Tailscale を接続してから招待してください。");
            return;
        }
        LinearLayout form = new LinearLayout(this);
        form.setOrientation(LinearLayout.VERTICAL);
        form.setPadding(dp(20), 0, dp(20), 0);
        EditText remote = new EditText(this);
        remote.setSingleLine(true);
        remote.setHint("相手の Tailscale IPv4");
        remote.setText(suggestedAddress);
        form.addView(remote);
        EditText name = new EditText(this);
        name.setSingleLine(true);
        name.setHint("相手の表示名（任意）");
        name.setText(suggestedLabel);
        form.addView(name);
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle("他の端末を招待").setView(form)
                .setPositiveButton("招待ファイルを作る", null).setNeutralButton("QR を表示", null)
                .setNegativeButton("キャンセル", null).create();
        View.OnClickListener create = view -> {
            String address = remote.getText().toString().trim();
            String label = name.getText().toString().trim();
            if (label.isEmpty()) label = address;
            PeerInvite invite;
            String createdConfig;
            try {
                if (label.length() > 80 || label.chars().anyMatch(Character::isISOControl)) {
                    name.setError("表示名は80文字までです。");
                    return;
                }
                invite = PeerInvite.create(local, address, Build.MODEL, peers == null ? null : peers.peers.get(address));
                createdConfig = invite.senderConfig(preferences.getString(PEERS_KEY, ""), label);
            } catch (IllegalArgumentException invalid) {
                remote.setError("相手の Tailscale IPv4 を確認してください。");
                return;
            }
            boolean showQr = view == dialog.getButton(AlertDialog.BUTTON_NEUTRAL);
            dialog.dismiss();
            if (showQr) {
                showInviteQr(invite, createdConfig);
                return;
            }
            pendingInvite = invite;
            pendingInviteLabel = label;
            Intent save = new Intent(Intent.ACTION_CREATE_DOCUMENT).setType("application/octet-stream")
                    .addCategory(Intent.CATEGORY_OPENABLE).putExtra(Intent.EXTRA_TITLE, pendingInvite.fileName(pendingInviteLabel));
            startActivityForResult(save, WRITE_INVITE);
        };
        dialog.setOnShowListener(ignored -> {
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(create);
            dialog.getButton(AlertDialog.BUTTON_NEUTRAL).setOnClickListener(create);
        });
        dialog.show();
    }

    private void showInviteQr(PeerInvite invite, String config) {
        Bitmap image;
        try {
            var qr = new QRCodeWriter().encode(invite.encode(), BarcodeFormat.QR_CODE, 352, 352,
                    Map.of(EncodeHintType.CHARACTER_SET, "UTF-8"));
            int[] pixels = new int[qr.getWidth() * qr.getHeight()];
            for (int y = 0; y < qr.getHeight(); y++) {
                for (int x = 0; x < qr.getWidth(); x++) pixels[y * qr.getWidth() + x] = qr.get(x, y) ? 0xff000000 : 0xffffffff;
            }
            image = Bitmap.createBitmap(pixels, qr.getWidth(), qr.getHeight(), Bitmap.Config.ARGB_8888);
        } catch (WriterException invalid) {
            showInviteMessage("招待 QR コードを作れませんでした。");
            return;
        }
        savePeerConfiguration(config);
        ImageView view = new ImageView(this);
        view.setImageBitmap(image);
        view.setAdjustViewBounds(true);
        view.setMaxHeight(dp(300));
        view.setContentDescription("相手の端末で読み取る BTDS 招待 QR コード");
        AlertDialog qr = new AlertDialog.Builder(this).setTitle("相手の端末で読み取る")
                .setView(view).setPositiveButton("閉じる", null).create();
        qr.getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        qr.show();
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request == READ_SHARE) {
            var scan = IntentIntegrator.parseActivityResult(IntentIntegrator.REQUEST_CODE, result, data);
            if (scan != null && scan.getContents() != null) {
                pendingShare = scan.getContents();
                skipInviteFolderScanOnce = true;
            }
        } else if (request == IntentIntegrator.REQUEST_CODE) {
            var scan = IntentIntegrator.parseActivityResult(request, result, data);
            if (scan == null || scan.getContents() == null) return;
            skipInviteFolderScanOnce = true;
            try { confirmInvite(PeerInvite.parse(scan.getContents())); }
            catch (IllegalArgumentException invalid) { showInviteMessage("有効な BTDS の招待 QR コードではありません。"); }
        } else if (request == WRITE_INVITE) {
            PeerInvite invite = pendingInvite;
            String label = pendingInviteLabel;
            pendingInvite = null;
            pendingInviteLabel = null;
            if (result == RESULT_OK && data != null && data.getData() != null) {
                if (invite == null) showInviteMessage("もう一度招待を作ってください。");
                else writeInvite(data.getData(), invite, label);
            }
        } else if (request == READ_INVITE && result == RESULT_OK && data != null && data.getData() != null) {
            checkInviteFolderOnResume = false;
            skipInviteFolderScanOnce = true;
            readInvite(data.getData());
        } else if (request == PICK_INVITE_FOLDER && result == RESULT_OK && data != null && data.getData() != null) {
            Uri folder = data.getData();
            try {
                getContentResolver().takePersistableUriPermission(folder, Intent.FLAG_GRANT_READ_URI_PERMISSION);
                String previous = preferences.getString(INVITE_FOLDER_KEY, "");
                preferences.edit().putString(INVITE_FOLDER_KEY, folder.toString()).apply();
                if (!previous.isEmpty() && !previous.equals(folder.toString())) {
                    try {
                        getContentResolver().releasePersistableUriPermission(Uri.parse(previous),
                                Intent.FLAG_GRANT_READ_URI_PERMISSION);
                    } catch (SecurityException ignored) { }
                }
                shownFolderInvite = null;
                checkInviteFolderOnResume = true;
            } catch (IllegalArgumentException | SecurityException failed) {
                showInviteMessage("フォルダを設定できませんでした", "端末内にある Tailscale の受信フォルダを選び直してください。");
            }
        }
    }

    private void selectInviteFolder() {
        new AlertDialog.Builder(this).setTitle("Taildrop 受信フォルダを設定")
                .setMessage("Tailscale で選んだ受信フォルダと同じフォルダを選び、「このフォルダを使用」を押してください。")
                .setPositiveButton("フォルダを選ぶ", (dialog, which) -> {
                    Intent pick = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE)
                            .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION)
                            .putExtra(DocumentsContract.EXTRA_INITIAL_URI, DocumentsContract.buildRootUri(
                                    "com.android.externalstorage.documents", "primary"));
                    startActivityForResult(pick, PICK_INVITE_FOLDER);
                }).setNegativeButton("キャンセル", null).show();
    }

    private void checkInviteFolder(boolean interactive) {
        String configured = preferences.getString(INVITE_FOLDER_KEY, "");
        if (configured.isEmpty()) {
            if (interactive) selectInviteFolder();
            return;
        }
        Set<String> local = PeerReceiverService.vpnAddresses(this);
        if (local.isEmpty()) {
            if (interactive) showInviteMessage("Tailscale を接続してください",
                    "接続後に BTDS に戻ると、この端末宛ての招待を確認できます。");
            return;
        }
        int scan = ++inviteScanId;
        String config = preferences.getString(PEERS_KEY, "");
        CompletableFuture.supplyAsync(() -> findFolderInvite(Uri.parse(configured), local, config, interactive))
                .whenComplete((invite, failure) -> handler.post(() -> {
                    if (destroyed || scan != inviteScanId || isFinishing()) return;
                    if (failure != null) {
                        if (interactive) showInviteMessage("受信フォルダを開けません",
                                "「Taildrop 受信フォルダを設定」から選び直してください。");
                    } else if (invite == null) {
                        if (interactive) showInviteMessage("開ける招待がありません",
                                "Tailscale と同じ受信フォルダか、この端末宛ての新しい招待が届いたかを確認してください。");
                    } else if (!isIdle()) {
                        if (interactive) showInviteMessage("切替が終わってから招待を開いてください。");
                    } else if (interactive || !invite.equals(shownFolderInvite)) {
                        shownFolderInvite = invite;
                        confirmInvite(invite);
                    }
                }));
    }

    private record InviteFile(Uri uri, String name, long modified) { }

    private PeerInvite findFolderInvite(Uri folder, Set<String> local, String config, boolean interactive) {
        var columns = new String[]{DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                DocumentsContract.Document.COLUMN_DISPLAY_NAME, DocumentsContract.Document.COLUMN_LAST_MODIFIED};
        Uri children = DocumentsContract.buildChildDocumentsUriUsingTree(folder, DocumentsContract.getTreeDocumentId(folder));
        List<InviteFile> files = new ArrayList<>();
        try (Cursor cursor = getContentResolver().query(children, columns, null, null, null)) {
            if (cursor == null) throw new IllegalStateException("Taildrop folder is unavailable");
            while (cursor.moveToNext()) {
                String name = cursor.getString(1);
                if (name != null && name.toLowerCase(Locale.ROOT).endsWith(".btds")) {
                    files.add(new InviteFile(DocumentsContract.buildDocumentUriUsingTree(folder, cursor.getString(0)),
                            name, cursor.getLong(2)));
                }
            }
        }
        files.sort(Comparator.comparingLong(InviteFile::modified).thenComparing(InviteFile::name).reversed());
        for (InviteFile file : files) {
            try {
                PeerInvite invite = parseInviteFile(file.uri());
                if (local.contains(invite.recipient())
                        && (interactive || invite.registration(config) != PeerInvite.Registration.SAME)) return invite;
            } catch (IOException | IllegalArgumentException | SecurityException invalid) {
                // Skip expired, unreadable or unrelated files in the receiver folder.
            }
        }
        return null;
    }

    private void writeInvite(Uri uri, PeerInvite invite, String label) {
        if (!isIdle()) {
            showInviteMessage("切替が終わってから招待してください。");
            return;
        }
        try {
            PeerInvite.parse(invite.encode());
            String config = invite.senderConfig(preferences.getString(PEERS_KEY, ""), label);
            try (OutputStream output = getContentResolver().openOutputStream(uri, "wt")) {
                if (output == null) throw new IOException();
                output.write(invite.encode().getBytes(StandardCharsets.UTF_8));
            }
            savePeerConfiguration(config);
        } catch (IOException | IllegalArgumentException | SecurityException failed) {
            showInviteMessage("招待ファイルを保存できませんでした。");
            return;
        }
        Intent send = new Intent(Intent.ACTION_SEND).setType("application/octet-stream")
                .putExtra(Intent.EXTRA_STREAM, uri).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        send.setClipData(ClipData.newRawUri("BTDS 招待", uri));
        startActivity(Intent.createChooser(send, "Tailscale を選んで招待を送る"));
    }

    private PeerInvite parseInviteFile(Uri uri) throws IOException {
        try (InputStream input = getContentResolver().openInputStream(uri)) {
            if (input == null) throw new IOException();
            byte[] buffer = new byte[PeerInvite.MAX_BYTES + 1];
            int length = 0;
            while (length < buffer.length) {
                int count = input.read(buffer, length, buffer.length - length);
                if (count < 0) break;
                length += count;
            }
            if (length > PeerInvite.MAX_BYTES) throw new IOException();
            return PeerInvite.parse(StandardCharsets.UTF_8.newDecoder()
                    .decode(ByteBuffer.wrap(buffer, 0, length)).toString());
        }
    }

    private void readInvite(Uri uri) {
        try {
            confirmInvite(parseInviteFile(uri));
        } catch (IOException | IllegalArgumentException | SecurityException invalid) {
            showInviteMessage("この招待を開けません。送信元から新しい招待を受け取ってください。");
            return;
        }
    }

    private void confirmInvite(PeerInvite invitation) {
        Set<String> addresses = PeerReceiverService.vpnAddresses(this);
        if (addresses.isEmpty()) {
            showInviteMessage("登録できませんでした", "この端末の Tailscale を接続してから、同じ招待を開いてください。");
            return;
        }
        if (!addresses.contains(invitation.recipient())) {
            showInviteMessage("別の端末宛ての招待です", "送信元にこの端末を選んで招待してもらってください。");
            return;
        }
        String before = preferences.getString(PEERS_KEY, "");
        PeerInvite.Registration registration;
        try { registration = invitation.registration(before); }
        catch (IllegalArgumentException invalid) {
            showInviteMessage("登録できませんでした", "この端末の切替端末設定を確認してください。");
            return;
        }
        if (registration == PeerInvite.Registration.SAME) {
            showInviteMessage("登録済みです", invitation.label() + " は同じ設定で登録済みです。この招待での変更はありません。");
            return;
        }
        boolean replace = registration == PeerInvite.Registration.DIFFERENT;
        new AlertDialog.Builder(this).setTitle(replace ? "登録を更新しますか" : "切替端末を登録")
                .setMessage(invitation.label() + "（" + invitation.sender() + "）" + (replace
                        ? " の招待は保存済みの設定と鍵が違います。今回の招待を使う場合は、この端末の登録を更新してください。"
                        : " を登録しますか。"))
                .setPositiveButton(replace ? "この端末の登録を更新" : "登録", (dialog, which) -> {
                    if (!isIdle()) {
                        showInviteMessage("切替が終わってから登録してください。");
                        return;
                    }
                    if (!before.equals(preferences.getString(PEERS_KEY, ""))) {
                        showInviteMessage("登録内容が変わりました", "招待をもう一度開いてください。");
                        return;
                    }
                    try {
                        PeerInvite.parse(invitation.encode());
                        savePeerConfiguration(invitation.receiverConfig(before, replace));
                        String done = replace ? "登録を更新しました" : "登録が完了しました";
                        observationView.setText(invitation.label() + " の" + done + "。");
                        String next = preferences.getBoolean(PeerReceiverService.BACKGROUND_KEY, true)
                                ? "PC 側の「更新」で接続状態を確認できます。"
                                : "画面を閉じて受信する場合は「常駐受信を開始」を押してください。";
                        showInviteMessage(done, invitation.label() + " を切替端末として保存しました。" + next);
                    } catch (IllegalArgumentException invalid) {
                        showInviteMessage("登録できませんでした", "招待の期限と、登録できる台数（32台まで）を確認してください。");
                    }
                }).setNegativeButton("キャンセル", null).show();
    }

    private void showInviteMessage(String text) {
        showInviteMessage("BTDS の招待", text);
    }

    private void showInviteMessage(String title, String text) {
        new AlertDialog.Builder(this).setTitle(title).setMessage(text)
                .setPositiveButton("閉じる", null).show();
    }

    private void savePeerConfiguration(String config) {
        preferences.edit().putString(PEERS_KEY, config).apply();
        startPeerListener();
        refreshOwners();
    }

    private void showPeerOptions() {
        EditText input = new EditText(this);
        input.setSingleLine(false);
        input.setText(preferences.getString(PEERS_KEY, ""));
        AlertDialog dialog = new AlertDialog.Builder(this)
                .setTitle("切替端末を設定")
                .setMessage("1行目はこの端末の Tailnet IPv4。2行目からは相手の IPv4、64桁の共有鍵、表示名（任意）を1台ずつ入力します。空欄で解除します。")
                .setView(input)
                .setNegativeButton("閉じる", null)
                .setPositiveButton("保存", null)
                .create();
        dialog.setOnShowListener(unused -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            String config = input.getText().toString().trim();
            try {
                if (!config.isEmpty()) new PeerLink.Config(config);
            } catch (IllegalArgumentException invalid) {
                input.setError("Tailnet IPv4 と共有鍵の形式を確認してください");
                return;
            }
            savePeerConfiguration(config);
            dialog.dismiss();
        }));
        dialog.show();
    }

    private boolean hasVpnAddress(String address) {
        return PeerReceiverService.hasVpnAddress(this, address);
    }

    private void toggleBackgroundReception() {
        boolean enabled = preferences.getBoolean(PeerReceiverService.BACKGROUND_KEY, true);
        if (!enabled && (peers == null || !hasPermission())) {
            showInviteMessage("切替端末の登録と Bluetooth の権限許可を済ませてください。");
            return;
        }
        preferences.edit().putBoolean(PeerReceiverService.BACKGROUND_KEY, !enabled).apply();
        if (enabled) {
            stopService(new Intent(this, PeerReceiverService.class));
            receiverStateView.setVisibility(View.GONE);
            handler.postDelayed(() -> { if (!destroyed && resumed) startPeerListener(); }, 250);
            return;
        }
        startPeerListener();
        if (android.os.Build.VERSION.SDK_INT >= 33
                && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, 203);
        }
    }

    private void openShare(String code) {
        var addresses = PeerReceiverService.vpnAddresses(this);
        if (addresses.size() != 1 || !isIdle() || pinSettingsBusy) {
            shareMessage("Tailscale の接続を確認し、切替が終わってから開いてください。");
            return;
        }
        var dialog = new ShareDialog(this, addresses.iterator().next());
        if (code == null) dialog.open();
        else dialog.begin(code);
    }

    void shareMessage(String text) {
        if (!destroyed) showInviteMessage("この端末をすべての端末で共有", text);
    }

    void scanShare() {
        new IntentIntegrator(this).setRequestCode(READ_SHARE).setDesiredBarcodeFormats(IntentIntegrator.QR_CODE)
                .setCaptureActivity(PortraitQrActivity.class).setPrompt("共有 QR を枠に合わせてください")
                .setOrientationLocked(false).setBeepEnabled(false).initiateScan();
    }

    ShareJoin startShare(String local, String code) throws IOException, java.security.GeneralSecurityException {
        var current = sharing == null ? null : sharing.snapshot();
        String name = current == null ? Build.MODEL.trim() : current.group.status.get(current.self).name;
        return beginShare(local, name, code, ShareStore.speakers(preferences, local));
    }

    void finishShare() {
        if (sharing != null) sharing.cancelJoin();
        ShareStore.displayAddress = null;
        if (!destroyed && resumed) {
            startPeerListener();
            refreshOwners();
        }
    }

    ShareJoin beginShare(String local, String label, String code, Map<String,String> speakers)
            throws IOException, java.security.GeneralSecurityException {
        if (!hasVpnAddress(local)) throw new IOException();
        var text = preferences.getString(PEERS_KEY, "");
        var manual = text.isEmpty() ? null : new PeerLink.Config(text);
        sharing = ShareStore.open(this, preferences, manual);
        var address = ShareRecord.hex(java.net.InetAddress.getByName(local).getAddress());
        sharing.openList();
        var operation = sharing.beginJoin(address, 2, label, code, speakers);
        if (code == null) {
            var snapshot = sharing.latest().config(local, sharing::latest, peer -> null);
            if (preferences.getBoolean(PeerReceiverService.BACKGROUND_KEY, true) && hasPermission()) {
                ShareStore.displayAddress = local;
                startForegroundService(new Intent(this, PeerReceiverService.class));
            } else if (!(peerListener instanceof ShareServer)) {
                attachShare(snapshot, sharing::latest, sharing::receive);
            }
        }
        return operation;
    }

    ShareSession sharing() { return sharing; }

    java.util.Collection<SharePeers.Row> shareRows() throws IOException, java.security.GeneralSecurityException {
        if (sharing != null) return sharing.latest().list();
        return new SharePeers(null, peers, Set.of()).list();
    }

    boolean exchangeShare(String local, boolean first) throws IOException, java.security.GeneralSecurityException {
        return sharing.exchangeJoin(local, first);
    }

    void attachShare(PeerLink.Config snapshot, java.util.function.Supplier<SharePeers> latest,
                     ShareServer.Share receive) throws IOException {
        closePeerListener();
        peers = snapshot;
        var server = new ShareServer(new java.net.InetSocketAddress(snapshot.local, 47683), latest, receive,
                this::releaseForPeer, this::statusForPeer,
                (peer, address, command) -> FixedEndpointSync.receive(ShareSession.pinTable(snapshot, latest, address), preferences, handler,
                        peer, address, command, this::bluetoothBusy), PeerReceiverService.deviceKind(this));
        if (sharing != null) server.requested = sharing::speakerRequested;
        peerListener = server;
        refreshOwners();
    }

    private void startPeerListener() {
        closePeerListener();
        String text = preferences.getString(PEERS_KEY, "");
        peers = text.isEmpty() ? null : new PeerLink.Config(text);
        sharing = null;
        try {
            sharing = ShareStore.restore(this, preferences, peers);
            if (sharing != null) {
                ShareStore.updateSpeakers(preferences, false);
                peers = sharing.configuration();
                sharing.trigger();
            }
        } catch (IOException | java.security.GeneralSecurityException invalid) {
            observationView.setText("共有の情報を読めません。QR で加わり直してください");
            peers = null;
        }
        boolean background = preferences.getBoolean(PeerReceiverService.BACKGROUND_KEY, true);
        connect.setText(peers == null ? "このスマホで接続を試す" : "このスマホで使う");
        if (peers == null) {
            if (background) stopService(new Intent(this, PeerReceiverService.class));
            return;
        }
        if (background && hasPermission()) {
            startForegroundService(new Intent(this, PeerReceiverService.class));
            return;
        }
        if (!hasVpnAddress(peers.local)) {
            observationView.setText("この端末の Tailscale を接続し、BTDS を開き直してください。");
            return;
        }
        try {
            var config = peers;
            if (sharing != null && sharing.snapshot() != null) {
                attachShare(config, sharing::latest, sharing::receive);
                sharing.trigger();
                return;
            }
            peerListener = new PeerLink.Listener(config, this::releaseForPeer, this::statusForPeer,
                    PeerReceiverService.deviceKind(this),
                    (peer, address, command) -> FixedEndpointSync.receive(config, preferences, handler, peer, address,
                            command, this::bluetoothBusy));
        } catch (IOException failed) {
            observationView.setText("端末間の待ち受けを開始できません。Tailnet の接続を確認してください。");
        }
    }

    private String statusForPeer(String address) {
        CompletableFuture<String> result = new CompletableFuture<>();
        handler.post(() -> {
            BluetoothDevice device = registeredDevices.stream()
                    .filter(candidate -> deviceAddress(candidate).equals(address)).findFirst().orElse(null);
            if (device == null) {
                boolean registered = registeredAddresses().stream()
                        .anyMatch(candidate -> candidate.replace(":", "").equalsIgnoreCase(address));
                result.complete(registered ? "UNKNOWN" : "UNREGISTERED");
            } else {
                result.complete(Multipoint.status(fixedEndpoint(device),
                        address.equals(PeerReceiverService.multipointSwitchAddress) || address.equals(FixedEndpointSync.syncingAddress),
                        PeerReceiverService.readStatus(
                        releaseState(profileState(AudioProfile.A2DP, device)),
                        releaseState(profileState(AudioProfile.HFP, device)))));
            }
        });
        try { return result.get(3, TimeUnit.SECONDS); }
        catch (InterruptedException error) { Thread.currentThread().interrupt(); }
        catch (java.util.concurrent.TimeoutException | java.util.concurrent.ExecutionException unavailable) { }
        return "UNKNOWN";
    }

    private void closePeerListener() {
        if (peerListener == null) return;
        try { peerListener.close(); } catch (IOException ignored) { }
        peerListener = null;
    }

    private String releaseForPeer(String peer, String address) {
        return releaseForPeer(peer, address, () -> true);
    }

    private String releaseForPeer(String peer, String address, java.util.function.BooleanSupplier valid) {
        CompletableFuture<String> result = new CompletableFuture<>();
        handler.post(() -> {
            if (result.isDone() || destroyed || peerListener == null || !isIdle()) {
                result.complete("BUSY");
                return;
            }
            if (Multipoint.LOCAL.equals(preferences.getString(Multipoint.key(address), ""))) {
                result.complete("FIXED");
                return;
            }
            BluetoothDevice device = registeredDevices.stream()
                    .filter(candidate -> deviceAddress(candidate).equals(address)).findFirst().orElse(null);
            if (device == null) {
                result.complete("UNREGISTERED");
                return;
            }
            Reservation reservation = reservations.get(address);
            if (reservation != null && !peer.equals(reservation.peer())
                    && SystemClock.elapsedRealtime() < reservation.ends()
                    && profileState(AudioProfile.A2DP, device) != BluetoothProfile.STATE_CONNECTED
                    && profileState(AudioProfile.HFP, device) != BluetoothProfile.STATE_CONNECTED) {
                result.complete("BUSY");
                return;
            }
            reservations.put(address, new Reservation(peer, SystemClock.elapsedRealtime() + 30_000));
            releaseOperation = new ReleaseOperation(device, label(device), result);
            releaseOperation.valid = valid;
            sampleRelease();
        });
        try { return result.get(17, TimeUnit.SECONDS); }
        catch (InterruptedException stopped) {
            Thread.currentThread().interrupt();
            return "UNAVAILABLE";
        } catch (java.util.concurrent.TimeoutException | java.util.concurrent.ExecutionException failed) {
            return "UNAVAILABLE";
        } finally {
            result.cancel(false);
        }
    }

    private void chooseSource() {
        Log.d("BTDS", "Take button pressed");
        BluetoothDevice device = selectedDevice();
        if (!isIdle() || device == null) return;
        if (sharing != null) {
            try { peers = sharing.configuration(); } catch (IOException failed) { return; }
        }
        PeerLink.Config config = peers == null ? null : peers.select(deviceAddress(device));
        String fixed = fixedEndpoint(device);
        if (!fixed.isEmpty()) {
            chooseMultipoint(config, device, fixed);
            return;
        }
        if (config == null) {
            connectLocally();
            return;
        }
        switchProgress = new SwitchProgress(this, true);
        if (!hasVpnAddress(config.local)) {
            showTailscaleRecovery();
            return;
        }
        requestingPeer = true;
        switchProgress.step(0, "登録端末の Bluetooth 接続を確認しています");
        observationView.setText("スピーカーの接続先を確認しています…");
        renderState();
        String address = deviceAddress(device);
        var requests = new LinkedHashMap<String, CompletableFuture<String>>();
        config.peers.keySet().forEach(peer -> requests.put(peer,
                CompletableFuture.supplyAsync(() -> queryOwnerStatus(config, peer, address))));
        CompletableFuture.allOf(requests.values().toArray(new CompletableFuture<?>[0]))
                .whenComplete((done, error) -> handler.post(() -> {
                    if (destroyed) return;
                    requestingPeer = false;
                    try {
                        if (!resumed) {
                            switchProgress.close();
                        } else if (!canContinueSwitch(config, device)) {
                            return;
                        } else if (!hasVpnAddress(config.local)) {
                            showTailscaleRecovery();
                        } else if (error != null) {
                            finishSwitch(false, "登録端末の接続状態を取得できませんでした。");
                        } else {
                            var states = new LinkedHashMap<String, String>();
                            requests.forEach((peer, status) -> states.put(peer, status.join()));
                            if (states.values().stream().anyMatch(Multipoint::isConfigured)) {
                                finishSwitch(false, MULTIPOINT_BLOCKED);
                                return;
                            }
                            SwitchSource source = SwitchSource.from(states);
                            switch (source.action()) {
                                case RELEASE -> takeFrom(config, device, source.candidates().get(0));
                                case CONNECT -> connectAfterLookup(device, "登録端末から切断済みです。この端末に接続しています");
                                case CHOOSE_CONNECTED, CHOOSE_UNVERIFIED ->
                                        showSourceChoices(config, device, source, states);
                            }
                        }
                    } finally {
                        renderState();
                    }
                }));
    }

    private static final String MULTIPOINT_BLOCKED =
            "接続を残す端末または空き枠を確認できません。参加端末の BTDS、Bluetooth、固定設定を確認してください。";

    private void chooseMultipoint(PeerLink.Config config, BluetoothDevice device, String fixed) {
        switchProgress = new SwitchProgress(this, true);
        if (config == null) {
            finishSwitch(false, MULTIPOINT_BLOCKED);
            return;
        }
        if (!hasVpnAddress(config.local)) {
            showTailscaleRecovery();
            return;
        }
        String address = deviceAddress(device);
        PeerReceiverService.multipointSwitchAddress = address;
        requestingPeer = true;
        switchProgress.step(0, "固定端末と交代する端末の接続状態を確認しています");
        renderState();
        new Thread(() -> {
            var blocked = new java.util.concurrent.atomic.AtomicReference<String>();
            boolean ready = prepareMultipoint(config, address, fixed, blocked::set);
            handler.post(() -> {
                if (destroyed) return;
                requestingPeer = false;
                if (!resumed) {
                    PeerReceiverService.multipointSwitchAddress = null;
                    switchProgress.close();
                } else if (canContinueSwitch(config, device)) {
                    if (ready) connectAfterLookup(device, "空き枠を確認しました。このスマホに接続しています");
                    else finishSwitch(false, blocked.get() == null ? MULTIPOINT_BLOCKED :
                            blocked.get() + " の固定設定を確認できません。「接続を残す端末」で設定を確認してください。");
                }
                renderState();
            });
        }, "BTDS multipoint switch").start();
    }

    private boolean prepareMultipoint(PeerLink.Config config, String address, String fixed,
                                      java.util.function.Consumer<String> blockedPeer) {
        var session = sharing;
        if (!FixedEndpointSync.verify(session, config, address, fixed, blockedPeer)) return false;
        Multipoint.Plan plan = ShareSession.chooseSource(session, queryMultipointStates(config, address), fixed);
        if (!plan.ready() || destroyed || !resumed) return false;
        if (plan.source() != null) {
            handler.post(() -> {
                if (!destroyed) switchProgress.step(1, config.labels.get(plan.source()) + " の切断を待っています");
            });
            try {
                if (!"RELEASED".equals(PeerLink.request(config, plan.source(), "RELEASE", address))) return false;
            } catch (IOException failed) {
                return false;
            }
        }
        if (!FixedEndpointSync.verify(session, config, address, fixed, blockedPeer)) return false;
        Multipoint.Plan latest = ShareSession.chooseSource(session, queryMultipointStates(config, address), fixed);
        return latest.ready() && latest.source() == null;
    }

    private static Map<String, String> queryMultipointStates(PeerLink.Config config, String address) {
        var requests = new LinkedHashMap<String, CompletableFuture<String>>();
        config.peers.keySet().forEach(peer -> requests.put(peer,
                CompletableFuture.supplyAsync(() -> queryOwnerStatus(config, peer, address))));
        var states = new LinkedHashMap<String, String>();
        requests.forEach((peer, status) -> states.put(peer, status.join()));
        return states;
    }

    private void showSourceChoices(PeerLink.Config config, BluetoothDevice device, SwitchSource source,
                                   Map<String, String> states) {
        switchProgress.close();
        boolean multiple = source.action() == SwitchSource.Action.CHOOSE_CONNECTED;
        String title = multiple ? "複数の端末で接続中" : "接続先を特定できません";
        observationView.setText(title + "。切替元を確認してください。");
        String[] choices = source.candidates().stream()
                .map(peer -> config.labels.get(peer) + " · " + ownerStatusLabel(states.get(peer)))
                .toArray(String[]::new);
        var dialog = new AlertDialog.Builder(this).setTitle(title)
                .setItems(choices, (unused, index) -> {
                    if (!resumed || !isIdle() || config.source != peers || !device.equals(selectedDevice())) return;
                    String peer = source.candidates().get(index);
                    if ("UNREGISTERED".equals(states.get(peer))) {
                        showInviteMessage("切替元の BTDS にもこの機器を登録してください。");
                        return;
                    }
                    switchProgress = new SwitchProgress(this, true);
                    takeFrom(config, device, peer);
                }).setNegativeButton("閉じる", null);
        if (!multiple) dialog.setNeutralButton("直接接続", (unused, index) -> confirmLocalConnection(device));
        dialog.show();
    }

    private boolean canContinueSwitch(PeerLink.Config config, BluetoothDevice device) {
        if (config.source != peers || !device.equals(selectedDevice())) {
            finishSwitch(false, "選んだ機器または切替端末が変わりました。選び直してください。");
            return false;
        }
        if (!isIdle()) {
            finishSwitch(false, "別の切替が進行中です。完了後にもう一度お試しください。");
            return false;
        }
        return true;
    }

    private boolean canConnectLocally(BluetoothDevice device) {
        return isIdle() && device != null && hasPermission()
                && fixedEndpoint(device).isEmpty()
                && (!device.equals(ownerDevice) || ownerStates.values().stream().noneMatch(Multipoint::isConfigured))
                && profileState(AudioProfile.A2DP, device) == BluetoothProfile.STATE_DISCONNECTED;
    }

    private void confirmLocalConnection(BluetoothDevice device) {
        if (!canConnectLocally(device)) return;
        new AlertDialog.Builder(this).setTitle("この端末から直接接続")
                .setMessage("切替元の電源が切れているか、切替元でスピーカーを切断済みの場合に使います。"
                        + "\n\n" + label(device) + " への Bluetooth 接続を試します。"
                        + " スピーカーが前の接続を保持している場合は、スピーカーの電源を入れ直してから再試行してください。")
                .setPositiveButton("接続を試す", (dialog, which) -> {
                    if (device.equals(selectedDevice()) && canConnectLocally(device)) connectLocally();
                })
                .setNegativeButton("キャンセル", null).show();
    }

    private void connectLocally() {
        switchProgress = new SwitchProgress(this, false);
        switchProgress.step(1, "この端末の Bluetooth に接続しています");
        start(AudioProfile.A2DP, true);
    }

    private void connectAfterLookup(BluetoothDevice device, String detail) {
        if (profileState(AudioProfile.A2DP, device) == BluetoothProfile.STATE_CONNECTED) {
            confirmConnected(device);
        } else {
            switchProgress.step(2, detail);
            start(AudioProfile.A2DP, true);
        }
    }

    private void takeFrom(PeerLink.Config config, BluetoothDevice device, String peer) {
        if (!hasVpnAddress(config.local)) {
            showTailscaleRecovery();
            return;
        }
        requestingPeer = true;
        switchProgress.step(1, config.labels.get(peer) + " が音声機器を切断するのを待っています");
        observationView.setText("切替元の切断を確認しています…");
        renderState();
        new Thread(() -> {
            String result;
            try { result = PeerLink.request(config, peer, "RELEASE", deviceAddress(device)); }
            catch (IOException failed) { result = "UNAVAILABLE"; }
            String response = result;
            handler.post(() -> {
                if (destroyed) return;
                requestingPeer = false;
                if (!canContinueSwitch(config, device)) {
                    renderState();
                    return;
                }
                if (response.equals("RELEASED")) {
                    connectAfterLookup(device, "切替元の切断を確認。このスマホに接続しています");
                } else if (response.equals("UNAVAILABLE") && !hasVpnAddress(config.local)) {
                    showTailscaleRecovery();
                } else if (response.equals("UNAVAILABLE") && canConnectLocally(device)) {
                    String reason = "切替元の解放を確認できませんでした。切替元の電源が切れている場合は、この端末から直接接続を試せます。";
                    observationView.setText(reason);
                    switchProgress.finishWithRecovery(reason, "直接接続", () -> confirmLocalConnection(device));
                } else {
                    String reason = switch (response) {
                        case "BUSY" -> "切替元で別の操作が進行中です。";
                        case "UNREGISTERED" -> "切替元にもこの機器を登録してください。";
                        default -> "切替元の切断を確認できませんでした。相手の BTDS と Tailscale を確認してください。";
                    };
                    observationView.setText(reason);
                    finishSwitch(false, reason);
                }
                renderState();
            });
        }, "BTDS switch").start();
    }

    private void finishSwitch(boolean success, String message) {
        finishSwitch(success, message, "切替を確認できませんでした");
    }

    private void finishSwitch(boolean success, String message, String warningTitle) {
        PeerReceiverService.multipointSwitchAddress = null;
        if (switchProgress != null) switchProgress.finish(success, message, warningTitle);
        nextOwnerRefresh = 0;
    }

    private void confirmConnected(BluetoothDevice device) {
        String message = "このスマホで接続しました。音を確認してください。";
        String fixed = fixedEndpoint(device);
        if (fixed.isEmpty() || Multipoint.LOCAL.equals(fixed) || PeerReceiverService.multipointSwitchAddress == null) {
            finishSwitch(true, message);
            return;
        }
        String address = deviceAddress(device);
        PeerLink.Config config = peers == null ? null : peers.select(address);
        requestingPeer = true;
        switchProgress.step(2, "固定端末の接続が維持されているか確認しています");
        new Thread(() -> {
            String fixedState = Multipoint.confirmFixedConnection(
                    () -> queryOwnerStatus(config, fixed, address), () -> SystemClock.sleep(1_000));
            boolean maintained = Multipoint.FIXED_CONNECTED.equals(fixedState);
            handler.post(() -> {
                if (destroyed) return;
                requestingPeer = false;
                boolean disconnected = Multipoint.FIXED_DISCONNECTED.equals(fixedState);
                String result = maintained ? message : message + (disconnected
                        ? "\n固定端末の Bluetooth 接続が切れています。"
                        : "\n固定端末の Bluetooth 接続状態を取得できませんでした。");
                observationView.setText(result);
                finishSwitch(maintained, result,
                        disconnected ? "固定端末が切断されました" : "固定端末の状態を確認できませんでした");
                renderState();
            });
        }, "BTDS multipoint confirmation").start();
    }

    private void showTailscaleRecovery() {
        String message = "このスマホで Tailscale を接続し、BTDS に戻ってもう一度お試しください。";
        observationView.setText(message);
        Intent tailscale = getPackageManager().getLaunchIntentForPackage(TAILSCALE_APP);
        String action = tailscale != null ? "Tailscale を開く" : "VPN 設定を開く";
        switchProgress.finishWithRecovery(message, action, () -> openVpnRecovery(tailscale));
    }

    private void openVpnRecovery(Intent tailscale) {
        if (tailscale != null) {
            try {
                startActivity(tailscale);
                return;
            } catch (ActivityNotFoundException | SecurityException unavailable) {
                // The app may have changed between displaying the action and tapping it.
            }
        }
        try {
            startActivity(new Intent(Settings.ACTION_VPN_SETTINGS));
        } catch (ActivityNotFoundException | SecurityException unavailable) {
            Toast.makeText(this, "Android の設定から VPN を開いてください。", Toast.LENGTH_LONG).show();
        }
    }

    private static String deviceAddress(BluetoothDevice device) {
        return device.getAddress().replace(":", "").toUpperCase(Locale.ROOT);
    }

    static AudioRelease.State releaseState(int state) {
        return switch (state) {
            case BluetoothProfile.STATE_CONNECTED -> AudioRelease.State.CONNECTED;
            case BluetoothProfile.STATE_DISCONNECTED -> AudioRelease.State.DISCONNECTED;
            case BluetoothProfile.STATE_CONNECTING, BluetoothProfile.STATE_DISCONNECTING ->
                AudioRelease.State.TRANSITIONING;
            default -> AudioRelease.State.UNKNOWN;
        };
    }

    private void sample() {
        Operation current = operation;
        int state = profileState(current.profile, current.device);
        long elapsed = elapsed(current.started);
        if (state != current.lastState) {
            current.transitions.append(" → ").append(stateName(state)).append(" (").append(elapsed).append(" ms)");
            current.lastState = state;
        }
        String outcome;
        if (state == current.target) {
            outcome = "目標状態を観測 (" + elapsed + " ms)";
            operation = null;
            if (current.target == BluetoothProfile.STATE_CONNECTED) {
                confirmConnected(current.device);
            }
        } else if (elapsed >= OBSERVATION_LIMIT_MS) {
            outcome = "観測期限切れ (" + elapsed + " ms)";
            operation = null;
            if (current.target == BluetoothProfile.STATE_CONNECTED) {
                finishSwitch(false, "このスマホの Bluetooth 接続を確認できませんでした。Bluetooth 設定で機器の状態を確認してください。");
            }
        } else {
            outcome = "観測中";
            handler.postDelayed(this::sample, Math.min(SAMPLE_INTERVAL_MS, OBSERVATION_LIMIT_MS - elapsed));
        }
        observationView.setText(current.request + "\n" + current.profile.name() + "  " + current.transitions + "\n" + outcome
                + "\n実音  記録してください");
        renderState();
    }

    private static long elapsed(long started) {
        return SystemClock.elapsedRealtime() - started;
    }

    private static String label(BluetoothDevice device) {
        String name = deviceName(device);
        String address = device.getAddress();
        return (name == null ? "名称なし" : name) + " (…" + address.substring(address.length() - 5) + ")";
    }

    private static String deviceName(BluetoothDevice device) {
        try {
            return device.getName();
        } catch (SecurityException denied) {
            return null;
        }
    }

    private static String stateName(int state) {
        return switch (state) {
            case BluetoothProfile.STATE_CONNECTED -> "CONNECTED";
            case BluetoothProfile.STATE_CONNECTING -> "CONNECTING";
            case BluetoothProfile.STATE_DISCONNECTED -> "DISCONNECTED";
            case BluetoothProfile.STATE_DISCONNECTING -> "DISCONNECTING";
            default -> "UNKNOWN";
        };
    }

    private TextView addText(LinearLayout panel, String text, int size) {
        TextView view = new TextView(this);
        view.setText(text);
        view.setTextSize(size);
        panel.addView(view);
        return view;
    }

    private Button addButton(LinearLayout panel, String text, Runnable action) {
        Button button = new Button(this);
        button.setText(text);
        button.setOnClickListener(view -> action.run());
        panel.addView(button);
        return button;
    }

    private enum AudioProfile {
        A2DP(BluetoothProfile.A2DP, BluetoothA2dp.class),
        HFP(BluetoothProfile.HEADSET, BluetoothHeadset.class);

        final int id;
        final Class<? extends BluetoothProfile> api;

        AudioProfile(int id, Class<? extends BluetoothProfile> api) {
            this.id = id;
            this.api = api;
        }

        static AudioProfile forId(int id) {
            return switch (id) {
                case BluetoothProfile.A2DP -> A2DP;
                case BluetoothProfile.HEADSET -> HFP;
                default -> throw new IllegalArgumentException("Unexpected profile ID: " + id);
            };
        }
    }

    private static final class Operation {
        final AudioProfile profile;
        final BluetoothDevice device;
        final int target;
        final long started;
        final String request;
        final StringBuilder transitions;
        int lastState;

        Operation(AudioProfile profile, BluetoothDevice device, int target, long started, int initial, String request) {
            this.profile = profile;
            this.device = device;
            this.target = target;
            this.started = started;
            this.request = request;
            lastState = initial;
            transitions = new StringBuilder(stateName(initial));
        }
    }

    private static final class ReleaseOperation {
        final BluetoothDevice device;
        final String label;
        final long started = SystemClock.elapsedRealtime();
        final AudioRelease sequence = new AudioRelease();
        java.util.function.BooleanSupplier valid = () -> true;
        final StringBuilder requests = new StringBuilder();
        final CompletableFuture<String> result;

        ReleaseOperation(BluetoothDevice device, String label, CompletableFuture<String> result) {
            this.device = device;
            this.label = label;
            this.result = result == null ? new CompletableFuture<>() : result;
        }
    }
}
