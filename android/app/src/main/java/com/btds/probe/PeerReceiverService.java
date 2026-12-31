package com.btds.probe;

import android.Manifest;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.bluetooth.BluetoothA2dp;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothDevice;
import android.bluetooth.BluetoothHeadset;
import android.bluetooth.BluetoothManager;
import android.bluetooth.BluetoothProfile;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.content.pm.ServiceInfo;
import android.net.ConnectivityManager;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.NetworkRequest;
import android.os.Handler;
import android.os.Build;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Log;

import java.io.IOException;
import java.util.HashMap;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.TimeUnit;

public final class PeerReceiverService extends Service {
    static final String BACKGROUND_KEY = "receive_in_background";
    private static final String CHANNEL = "btds-receiver";
    private static final String STOP = "com.btds.probe.STOP_RECEIVER";
    private static final int NOTIFICATION = 73;
    private static final String LOG_TAG = "BTDSReceiver";
    private static final String CHECKING = "Tailscale と切替端末を確認中";
    private static final String READY = "画面を閉じても切替要求を受け付けます";

    // These guards are written on the Android main looper by the Activity and service.
    static boolean localBusy;
    static String multipointSwitchAddress;
    static boolean remoteBusy;
    static String receiverStatus = CHECKING;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final Map<Integer, BluetoothProfile> proxies = new HashMap<>();
    private BluetoothAdapter adapter;
    private ConnectivityManager network;
    private SharedPreferences preferences;
    private java.io.Closeable listener;
    private final android.content.BroadcastReceiver wake = new android.content.BroadcastReceiver() {
        @Override public void onReceive(Context context, Intent intent) { reconcile(); }
    };
    private String activeConfig;
    private boolean stopped;
    private boolean monitoring;
    private boolean retriedBind;
    private final Runnable retryBind = this::reconcile;
    private CompletableFuture<String> activeRelease;
    private final Map<String, Reservation> reservations = new HashMap<>();
    private record Reservation(String peer, long until) { }

    private final ConnectivityManager.NetworkCallback vpnChanges = new ConnectivityManager.NetworkCallback() {
        @Override public void onAvailable(Network available) { handler.post(PeerReceiverService.this::reconcile); }
        @Override public void onLost(Network lost) { handler.post(PeerReceiverService.this::reconcile); }
        @Override public void onLinkPropertiesChanged(Network changed, LinkProperties properties) {
            handler.post(PeerReceiverService.this::reconcile);
        }
    };

    private final BluetoothProfile.ServiceListener profileListener = new BluetoothProfile.ServiceListener() {
        @Override public void onServiceConnected(int profile, BluetoothProfile proxy) {
            if (stopped) adapter.closeProfileProxy(profile, proxy);
            else proxies.put(profile, proxy);
        }
        @Override public void onServiceDisconnected(int profile) { proxies.remove(profile); }
    };

    @Override public void onCreate() {
        super.onCreate();
        preferences = getSharedPreferences("btds_devices", MODE_PRIVATE);
        registerReceiver(wake, new android.content.IntentFilter(Intent.ACTION_SCREEN_ON));
        adapter = getSystemService(BluetoothManager.class).getAdapter();
        network = getSystemService(ConnectivityManager.class);
        getSystemService(NotificationManager.class).createNotificationChannel(
                new NotificationChannel(CHANNEL, "BTDS の待ち受け", NotificationManager.IMPORTANCE_LOW));
    }

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null && STOP.equals(intent.getAction())) {
            preferences.edit().putBoolean(BACKGROUND_KEY, false).apply();
            stopSelf();
            return START_NOT_STICKY;
        }
        if (!preferences.getBoolean(BACKGROUND_KEY, true) || !hasBluetoothPermission() || adapter == null) {
            stopSelf();
            return START_NOT_STICKY;
        }
        startForeground(NOTIFICATION, notification(receiverStatus), ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE);
        if (!monitoring) {
            monitoring = true;
            network.registerNetworkCallback(new NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_VPN)
                    .removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN).build(), vpnChanges);
            adapter.getProfileProxy(this, profileListener, BluetoothProfile.A2DP);
            adapter.getProfileProxy(this, profileListener, BluetoothProfile.HEADSET);
        }
        reconcile();
        return START_STICKY;
    }

    @Override public IBinder onBind(Intent intent) { return null; }

    @Override public void onDestroy() {
        stopped = true;
        unregisterReceiver(wake);
        closeListener();
        receiverStatus = CHECKING;
        if (monitoring) network.unregisterNetworkCallback(vpnChanges);
        if (activeRelease != null) activeRelease.complete("UNAVAILABLE");
        remoteBusy = false;
        handler.removeCallbacksAndMessages(null);
        // Closing a profile may synchronously invoke onServiceDisconnected.
        var closing = new HashMap<>(proxies);
        proxies.clear();
        if (adapter != null) closing.forEach(adapter::closeProfileProxy);
        super.onDestroy();
    }

    static boolean hasVpnAddress(Context context, String address) {
        return vpnAddresses(context).contains(address);
    }

    static String deviceKind(Context context) {
        return context.getResources().getConfiguration().smallestScreenWidthDp >= 600 ? "TABLET" : "PHONE";
    }

    static Set<String> vpnAddresses(Context context) {
        ConnectivityManager manager = context.getSystemService(ConnectivityManager.class);
        var addresses = new java.util.HashSet<String>();
        for (Network candidate : manager.getAllNetworks()) {
            var capabilities = manager.getNetworkCapabilities(candidate);
            var properties = manager.getLinkProperties(candidate);
            if (capabilities != null && capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
                    && properties != null) {
                for (var link : properties.getLinkAddresses()) {
                    try { addresses.add(PeerLink.tailAddress(link.getAddress().getHostAddress())); }
                    catch (IllegalArgumentException ignored) { }
                }
            }
        }
        return addresses;
    }

    void attachShare(PeerLink.Config snapshot, java.util.function.Supplier<SharePeers> latest,
                     ShareServer.Share receive) throws IOException {
        closeListener();
        var server = new ShareServer(new java.net.InetSocketAddress(snapshot.local, 47683), latest, receive,
                this::release, this::status, (peer, address, command) -> FixedEndpointSync.receive(
                        ShareSession.pinTable(snapshot, latest, address), preferences, handler, peer, address, command,
                        () -> stopped || remoteBusy || localBusy), deviceKind(this));
        server.requested = ShareStore::speakerRequested;
        listener = server;
        showReceiverStatus(READY);
    }

    private void reconcile() {
        if (stopped) return;
        String text = preferences.getString("peer_configuration", "");
        PeerLink.Config config;
        try {
            var manual = text.isEmpty() ? null : new PeerLink.Config(text);
            var session = ShareStore.displaying();
            if (session != null) {
                String local = ShareStore.displayAddress;
                if (local == null || !hasVpnAddress(this, local)) { closeListener(); return; }
                if (!(listener instanceof ShareServer) || !(text + "|" + local).equals(activeConfig)) {
                    attachShare(session.latest().config(local, session::latest, peer -> null), session::latest, session::receive);
                    activeConfig = text + "|" + local;
                }
                return;
            }
            session = ShareStore.restore(this, preferences, manual);
            config = session == null ? manual : session.configuration();
            if (config == null) { closeListener(); return; }
            if (session != null && session.snapshot() != null) {
                if (listener != null && (text + "|" + config.local).equals(activeConfig)) { session.trigger(); return; }
                if (!hasVpnAddress(this, config.local)) { closeListener(); return; }
                attachShare(config, session::latest, session::receive);
                activeConfig = text + "|" + config.local;
                session.trigger();
                return;
            }
        } catch (IllegalArgumentException | IOException | java.security.GeneralSecurityException invalid) {
            closeListener();
            showReceiverStatus("BTDS の切替端末の設定を確認してください");
            return;
        }
        if (!hasVpnAddress(this, config.local)) {
            closeListener();
            retriedBind = false;
            showReceiverStatus("この端末の Tailscale 接続を待っています");
            return;
        }
        if (listener != null && text.equals(activeConfig)) return;
        closeListener();
        try {
            listener = new PeerLink.Listener(config, this::release, this::status, deviceKind(this),
                    (peer, address, command) -> FixedEndpointSync.receive(config, preferences, handler, peer, address,
                            command, () -> stopped || remoteBusy || localBusy));
            activeConfig = text;
            retriedBind = false;
            handler.removeCallbacks(retryBind);
            showReceiverStatus(READY);
        } catch (IOException unavailable) {
            Log.w(LOG_TAG, "Listener bind failed: " + unavailable.getClass().getSimpleName());
            showReceiverStatus("切替要求の受信口を開けませんでした");
            if (!retriedBind) {
                retriedBind = true;
                handler.postDelayed(retryBind, 500);
            }
        }
    }

    private void showReceiverStatus(String text) {
        receiverStatus = text;
        Log.i(LOG_TAG, text);
        if (Build.VERSION.SDK_INT < 33
                || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) {
            getSystemService(NotificationManager.class).notify(NOTIFICATION, notification(text));
        }
    }

    private Notification notification(String text) {
        int flags = PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT;
        PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, ProbeActivity.class), flags);
        PendingIntent stop = PendingIntent.getService(this, 1, new Intent(this, PeerReceiverService.class).setAction(STOP), flags);
        return new Notification.Builder(this, CHANNEL).setSmallIcon(R.mipmap.btds_icon)
                .setContentTitle("BTDS 待ち受け").setContentText(text).setContentIntent(open)
                .setOnlyAlertOnce(true).setOngoing(true)
                .addAction(new Notification.Action.Builder(null, "待ち受けを停止", stop).build())
                .build();
    }

    private void closeListener() {
        if (listener != null) {
            try { listener.close(); } catch (IOException ignored) { }
            listener = null;
        }
    }

    private String status(String address) {
        CompletableFuture<String> result = new CompletableFuture<>();
        handler.post(() -> {
            BluetoothDevice device = findDevice(address);
            result.complete(device == null ? absentStatus(address)
                    : Multipoint.status(preferences.getString(Multipoint.key(address), ""),
                            address.equals(multipointSwitchAddress) || address.equals(FixedEndpointSync.syncingAddress),
                            readStatus(state(BluetoothProfile.A2DP, device), state(BluetoothProfile.HEADSET, device))));
        });
        return await(result, 3_000);
    }

    private String release(String peer, String address) {
        return release(peer, address, () -> true);
    }

    private String release(String peer, String address, java.util.function.BooleanSupplier valid) {
        CompletableFuture<String> result = new CompletableFuture<>();
        handler.post(() -> {
            if (result.isDone() || stopped || listener == null || localBusy || remoteBusy
                    || FixedEndpointSync.syncingAddress != null) {
                result.complete("BUSY");
                return;
            }
            if (Multipoint.LOCAL.equals(preferences.getString(Multipoint.key(address), ""))) {
                result.complete("FIXED");
                return;
            }
            BluetoothDevice device = findDevice(address);
            if (device == null) {
                result.complete(absentStatus(address));
                return;
            }
            Reservation reservation = reservations.get(address);
            if (reservation != null && !peer.equals(reservation.peer()) && SystemClock.elapsedRealtime() < reservation.until()
                    && !readStatus(state(BluetoothProfile.A2DP, device), state(BluetoothProfile.HEADSET, device)).equals("CONNECTED")) {
                result.complete("BUSY");
                return;
            }
            reservations.put(address, new Reservation(peer, SystemClock.elapsedRealtime() + 30_000));
            remoteBusy = true;
            activeRelease = result;
            sample(device, new AudioRelease(), SystemClock.elapsedRealtime(), result, valid);
        });
        return await(result, 17_000);
    }

    private static String await(CompletableFuture<String> result, long ms) {
        try { return result.get(ms, TimeUnit.MILLISECONDS); }
        catch (InterruptedException error) { Thread.currentThread().interrupt(); }
        catch (java.util.concurrent.ExecutionException | java.util.concurrent.TimeoutException ignored) { }
        finally { result.cancel(false); }
        return "UNAVAILABLE";
    }

    private void sample(BluetoothDevice device, AudioRelease release, long start, CompletableFuture<String> result,
                        java.util.function.BooleanSupplier valid) {
        AudioRelease.Step step = release.observe(state(BluetoothProfile.A2DP, device),
                state(BluetoothProfile.HEADSET, device), SystemClock.elapsedRealtime() - start);
        if (step == AudioRelease.Step.RELEASED || step == AudioRelease.Step.TIMED_OUT || result.isDone()) {
            activeRelease = null;
            remoteBusy = false;
            result.complete(step == AudioRelease.Step.RELEASED ? "RELEASED" : "UNAVAILABLE");
            return;
        }
        if ((step == AudioRelease.Step.DISCONNECT_A2DP || step == AudioRelease.Step.DISCONNECT_HFP)
                && !valid.getAsBoolean()) {
            activeRelease = null;
            remoteBusy = false;
            result.complete("UNAVAILABLE");
            return;
        }
        if (step == AudioRelease.Step.DISCONNECT_A2DP) disconnect(BluetoothProfile.A2DP, BluetoothA2dp.class, device);
        if (step == AudioRelease.Step.DISCONNECT_HFP) disconnect(BluetoothProfile.HEADSET, BluetoothHeadset.class, device);
        handler.postDelayed(() -> sample(device, release, start, result, valid), 200);
    }

    private void disconnect(int id, Class<?> api, BluetoothDevice device) {
        try { api.getMethod("disconnect", BluetoothDevice.class).invoke(proxies.get(id), device); }
        catch (ReflectiveOperationException | SecurityException ignored) { }
    }

    private BluetoothDevice findDevice(String address) {
        if (adapter == null || !registered(address) || !hasBluetoothPermission()) return null;
        try {
            return adapter.getBondedDevices().stream().filter(device -> cleanAddress(device.getAddress()).equals(address))
                    .findFirst().orElse(null);
        } catch (IllegalStateException | SecurityException unavailable) { return null; }
    }

    private boolean registered(String address) {
        return preferences.getStringSet("registered_devices", Set.of()).stream()
                .anyMatch(value -> cleanAddress(value).equals(address));
    }

    private static String cleanAddress(String address) {
        return address.replace(":", "").toUpperCase(Locale.ROOT);
    }

    private String absentStatus(String address) { return registered(address) ? "UNKNOWN" : "UNREGISTERED"; }

    private boolean hasBluetoothPermission() {
        return checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED;
    }

    private AudioRelease.State state(int profile, BluetoothDevice device) {
        BluetoothProfile proxy = proxies.get(profile);
        if (proxy == null || !hasBluetoothPermission()) return AudioRelease.State.UNKNOWN;
        try {
            if (!adapter.isEnabled() || device.getBondState() != BluetoothDevice.BOND_BONDED) return AudioRelease.State.UNKNOWN;
            return ProbeActivity.releaseState(proxy.getConnectionState(device));
        } catch (SecurityException | IllegalStateException ignored) { return AudioRelease.State.UNKNOWN; }
    }

    static String readStatus(AudioRelease.State a2dp, AudioRelease.State hfp) {
        if (a2dp == AudioRelease.State.CONNECTED || hfp == AudioRelease.State.CONNECTED) return "CONNECTED";
        if (a2dp == AudioRelease.State.DISCONNECTED && hfp == AudioRelease.State.DISCONNECTED) return "DISCONNECTED";
        return "UNKNOWN";
    }
}
