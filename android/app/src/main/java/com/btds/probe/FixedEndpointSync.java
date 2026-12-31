package com.btds.probe;

import android.content.SharedPreferences;
import android.os.Handler;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Set;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.TimeUnit;
import java.util.function.BooleanSupplier;
import java.util.function.Supplier;
import java.util.stream.Stream;

final class FixedEndpointSync {
    private static final String OFF = "OFF";
    private static final String READY = "PIN_READY";
    private static final String SAVED = "PIN_SAVED";
    static volatile String syncingAddress;

    static String coordinator(PeerLink.Config config) {
        return Stream.concat(Stream.of(config.local), config.peers.keySet().stream()).min(String::compareTo).orElseThrow();
    }

    static String change(PeerLink.Config config, SharedPreferences preferences, Handler handler,
                         String address, String endpoint, BooleanSupplier busy) {
        String target = endpoint.isEmpty() ? OFF : Multipoint.LOCAL.equals(endpoint) ? config.local : endpoint;
        String coordinator = coordinator(config);
        return coordinator.equals(config.local) ? applyToGroup(config, preferences, handler, address, target, busy)
                : request(config, coordinator, "SET", address, target);
    }

    static String report(PeerLink.Config config, SharedPreferences preferences, String address, String endpoint) {
        String target = endpoint.isEmpty() ? OFF : Multipoint.LOCAL.equals(endpoint) ? config.local : endpoint;
        var checks = new java.util.LinkedHashMap<String, CompletableFuture<String>>();
        for (var peer : config.peers.keySet())
            checks.put(peer, CompletableFuture.supplyAsync(() -> request(config, peer, "VERIFY", address, target)));
        var confirmed = new ArrayList<String>();
        var failed = new ArrayList<String>();
        (preferences.getString(Multipoint.key(address), "").equals(endpoint) ? confirmed : failed).add("この端末");
        checks.forEach((peer, reply) -> (READY.equals(reply.join()) ? confirmed : failed).add(config.labels.get(peer)));
        return "確認した端末　" + String.join("、", confirmed)
                + (failed.isEmpty() ? "" : "\n確認できなかった端末　" + String.join("、", failed))
                + "\nこの一覧にない端末への反映は確認できていません。";
    }

    static boolean verify(ShareSession session, PeerLink.Config config, String address, String endpoint,
                          java.util.function.Consumer<String> failed) {
        try {
            return ShareSession.verifyFixed(session, config, endpoint, (peer, command) -> {
                String reply;
                try { reply = PeerLink.request(config, peer, command, address); }
                catch (IOException unavailable) { reply = "UNAVAILABLE"; }
                if (!READY.equals(reply)) failed.accept(config.labels.get(peer));
                return reply;
            });
        } catch (IOException unavailable) { return false; }
    }

    static String receive(PeerLink.Config config, SharedPreferences preferences, Handler handler,
                          String peer, String address, String command, BooleanSupplier busy) {
        int end = command.indexOf('_', 4);
        String action = command.substring(4, end);
        String target = command.substring(end + 1).replace('_', '.');
        if (!target.equals(OFF) && !target.equals(config.local) && !config.peers.containsKey(target)) return "UNAVAILABLE";
        String coordinator = coordinator(config);
        if (action.equals("SET")) {
            return coordinator.equals(config.local) ? applyToGroup(config, preferences, handler, address, target, busy) : "UNAVAILABLE";
        }
        if (action.equals("VERIFY")) {
            return !address.equals(syncingAddress) && registered(preferences, address)
                    && preferences.getString(Multipoint.key(address), "").equals(localValue(config, target)) ? READY : "UNAVAILABLE";
        }
        if (!peer.equals(coordinator)) return "UNAVAILABLE";
        return onMain(handler, () -> {
            if (!registered(preferences, address)) return "UNREGISTERED";
            if (busy.getAsBoolean() || syncingAddress != null) return "BUSY";
            if (action.equals("APPLY") && !save(preferences, address, localValue(config, target))) return "UNAVAILABLE";
            return READY;
        });
    }

    private static String applyToGroup(PeerLink.Config config, SharedPreferences preferences, Handler handler,
                                       String address, String target, BooleanSupplier busy) {
        synchronized (FixedEndpointSync.class) {
            if (syncingAddress != null) return "BUSY";
            syncingAddress = address;
        }
        try {
            if (!READY.equals(onMain(handler, () -> registered(preferences, address) && !busy.getAsBoolean()
                    ? READY : "UNAVAILABLE"))) return "UNAVAILABLE";
            if (!requestGroup(config, config.peers.keySet(), "CHECK", address, target)) return "UNAVAILABLE";
            if (target.equals(config.local) && !storeLocal(preferences, handler, address, Multipoint.LOCAL)) return "UNAVAILABLE";
            if (!target.equals(OFF) && !target.equals(config.local)
                    && !READY.equals(request(config, target, "APPLY", address, target))) return "UNAVAILABLE";
            var remaining = new ArrayList<>(config.peers.keySet());
            remaining.remove(target);
            if (!requestGroup(config, remaining, "APPLY", address, target)) return "UNAVAILABLE";
            return storeLocal(preferences, handler, address, localValue(config, target)) ? SAVED : "UNAVAILABLE";
        } finally {
            syncingAddress = null;
        }
    }

    private static boolean registered(SharedPreferences preferences, String address) {
        return preferences.getStringSet("registered_devices", Set.of()).stream()
                .anyMatch(value -> value.replace(":", "").equalsIgnoreCase(address));
    }

    private static String localValue(PeerLink.Config config, String target) {
        return target.equals(OFF) ? "" : target.equals(config.local) ? Multipoint.LOCAL : target;
    }

    private static boolean requestGroup(PeerLink.Config config, Iterable<String> peers, String action,
                                        String address, String target) {
        var pending = new ArrayList<CompletableFuture<String>>();
        for (String peer : peers) {
            pending.add(CompletableFuture.supplyAsync(() -> request(config, peer, action, address, target)));
        }
        CompletableFuture.allOf(pending.toArray(new CompletableFuture<?>[0])).join();
        return pending.stream().allMatch(result -> READY.equals(result.join()));
    }

    private static String request(PeerLink.Config config, String peer, String action, String address, String target) {
        try { return PeerLink.request(config, peer, "PIN_" + action + "_" + target.replace('.', '_'), address); }
        catch (IOException unavailable) { return "UNAVAILABLE"; }
    }

    private static boolean storeLocal(SharedPreferences preferences, Handler handler, String address, String endpoint) {
        return READY.equals(onMain(handler, () -> save(preferences, address, endpoint) ? READY : "UNAVAILABLE"));
    }

    private static boolean save(SharedPreferences preferences, String address, String endpoint) {
        if (!preferences.edit().putString(Multipoint.key(address), endpoint).commit()) return false;
        try { ShareStore.updateSpeakers(preferences, false); }
        catch (IOException | java.security.GeneralSecurityException failed) { return false; }
        return true;
    }

    private static String onMain(Handler handler, Supplier<String> operation) {
        var result = new CompletableFuture<String>();
        if (!handler.post(() -> {
            if (!result.isDone()) result.complete(operation.get());
        })) return "UNAVAILABLE";
        try { return result.get(2, TimeUnit.SECONDS); }
        catch (InterruptedException error) { Thread.currentThread().interrupt(); }
        catch (java.util.concurrent.ExecutionException | java.util.concurrent.TimeoutException ignored) { }
        finally { result.cancel(false); }
        return "UNAVAILABLE";
    }
}
