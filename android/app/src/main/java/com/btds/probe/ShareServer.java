package com.btds.probe;

import java.io.IOException;
import java.net.*;
import java.util.*;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Supplier;

final class ShareServer implements java.io.Closeable {
    interface Share { void receive(String peer, Socket socket, String challenge) throws IOException; }
    private final ServerSocket server;
    private final Set<Socket> active = new HashSet<>();
    private final Set<Socket> waiting = new LinkedHashSet<>();
    private final Set<Socket> unknown = new HashSet<>();
    private final java.util.concurrent.ScheduledExecutorService deadlines = Executors.newSingleThreadScheduledExecutor();
    private final ExecutorService workers = Executors.newCachedThreadPool();
    private final Supplier<SharePeers> table;
    private final Share share;
    private final PeerLink.GuardedRelease release;
    private final PeerLink.Status status;
    private final PeerLink.Pin pin;
    private final String kind;
    java.util.function.BiConsumer<String,String> requested;

    ShareServer(InetSocketAddress bind, Supplier<SharePeers> table, Share share, PeerLink.GuardedRelease release,
                PeerLink.Status status, PeerLink.Pin pin, String kind) throws IOException {
        this(bind, table, share, release, status, pin, kind, null);
    }

    interface Source { String read(Socket socket) throws IOException; }
    private final Source source;
    boolean busy() { synchronized (active) { return !active.isEmpty(); } }

    ShareServer(InetSocketAddress bind, Supplier<SharePeers> table, Share share, PeerLink.GuardedRelease release,
                PeerLink.Status status, PeerLink.Pin pin, String kind, Source source) throws IOException {
        this.source = source;
        this.table = table;
        this.share = share;
        this.release = release;
        this.status = status;
        this.pin = pin;
        this.kind = kind;
        server = new ServerSocket();
        server.bind(bind);
        new Thread(this::listen, "BTDS share listener").start();
    }

    int port() { return server.getLocalPort(); }

    private void listen() {
        while (!server.isClosed()) {
            try {
                var socket = server.accept();
                String peer;
                try {
                    peer = source == null ? socket.getInetAddress().getHostAddress() : source.read(socket);
                } catch (IOException invalid) {
                    socket.close();
                    continue;
                }
                synchronized (active) {
                    boolean known = !table.get().keys(peer).isEmpty();
                    if (server.isClosed() || !known && unknown.size() >= 2) { socket.close(); continue; }
                    if (active.size() >= 64) {
                        if (waiting.isEmpty()) { socket.close(); continue; }
                        var first = waiting.iterator().next();
                        waiting.remove(first);
                        unknown.remove(first);
                        active.remove(first);
                        first.close();
                    }
                    active.add(socket);
                    waiting.add(socket);
                    if (!known) unknown.add(socket);
                    socket.setSoTimeout(3000);
                    deadlines.schedule(() -> {
                        synchronized (active) {
                            if (waiting.contains(socket)) {
                                try { socket.close(); } catch (IOException ignored) { }
                            }
                        }
                    }, 3, java.util.concurrent.TimeUnit.SECONDS);
                    workers.execute(() -> respond(socket, peer));
                }
            } catch (IOException closed) { return; }
        }
    }

    private void respond(Socket socket, String peer) {
        try (socket) {
            var keys = table.get().keys(peer);
            PeerLink.respond(socket, keys.isEmpty() ? null : keys.get(0), peer, null, status, null, kind, pin,
                    keys.size() < 2 ? null : keys.get(1),
                    key -> {
                        synchronized (active) { waiting.remove(socket); }
                        return table.get().keys(peer).stream().anyMatch(k -> Arrays.equals(key, k));
                    },
                    (connection, challenge) -> share.receive(peer, connection, challenge),
                    new PeerLink.GuardedRelease() {
                        public String request(String sender, String speaker, java.util.function.BooleanSupplier valid)
                                throws IOException { return release.request(sender, speaker, valid); }
                        public void requested(String sender, String speaker) {
                            if (requested != null) requested.accept(sender, speaker);
                        }
                    });
        } catch (IOException ignored) {
            // A connection cannot interrupt requests on another socket.
        } finally {
            synchronized (active) {
                active.remove(socket);
                waiting.remove(socket);
                unknown.remove(socket);
            }
        }
    }

    @Override public void close() throws IOException {
        synchronized (active) {
            server.close();
            for (var socket : active) socket.close();
            deadlines.shutdownNow();
            workers.shutdownNow();
        }
    }
}
