package com.btds.probe;

import java.io.IOException;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.Collections;
import java.util.Base64;
import java.util.LinkedHashMap;
import java.util.Map;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

final class PeerLink {
    static final class Closed extends IOException {}

    private static final int PORT = 47683;
    private static final int DIRECTORY_FRAME_LIMIT = 16_384;
    private static final SecureRandom RANDOM = new SecureRandom();

    interface Release {
        String request(String peer, String device) throws IOException;
    }

    interface Status {
        String request(String device) throws IOException;
    }

    interface Pin {
        String request(String peer, String device, String command) throws IOException;
    }

    interface Dial { Socket open(String peer) throws IOException; }

    static Socket open(Dial dial, java.net.InetAddress local, String peer, int port) throws IOException {
        if (dial != null) return dial.open(peer);
        var socket = new Socket();
        try {
            socket.bind(new InetSocketAddress(local, 0));
            socket.connect(new InetSocketAddress(peer, port), 3000);
            return socket;
        } catch (IOException failed) {
            socket.close();
            throw failed;
        }
    }

    static final class Config {
        Dial dial;
        final String local;
        final Map<String, byte[]> peers;
        final Map<String, String> labels;

        interface Send { String request(byte[] key) throws IOException; }
        interface Route { String send(String peer, String command, String address, Send send) throws IOException; }
        java.util.function.Function<String, Config> forSpeaker;
        Config source = this;
        Route route;

        Config(String local, Map<String, byte[]> keys, Map<String, String> labels) {
            this.local = tailAddress(local);
            peers = Collections.unmodifiableMap(new LinkedHashMap<>(keys));
            this.labels = Collections.unmodifiableMap(new LinkedHashMap<>(labels));
        }

        Config select(String speaker) {
            if (forSpeaker == null) return this;
            var selected = forSpeaker.apply(speaker);
            selected.source = this;
            return selected;
        }

        Config(String text) {
            String[] lines = text.trim().split("\\R");
            if (lines.length < 2 || lines.length > 33) throw new IllegalArgumentException();
            local = tailAddress(lines[0].trim());
            Map<String, byte[]> entries = new LinkedHashMap<>();
            Map<String, String> names = new LinkedHashMap<>();
            for (int index = 1; index < lines.length; index++) {
                String[] pair = lines[index].trim().split("\\s+", 3);
                if (pair.length < 2 || !pair[1].matches("[0-9a-fA-F]{64}")) throw new IllegalArgumentException();
                String address = tailAddress(pair[0]);
                if (local.equals(address) || entries.putIfAbsent(address, decode(pair[1])) != null) {
                    throw new IllegalArgumentException();
                }
                names.put(address, pair.length == 3 ? pair[2] : address);
            }
            peers = Collections.unmodifiableMap(entries);
            labels = Collections.unmodifiableMap(names);
        }

        static String updatePeer(String text, String address, String name) {
            String[] lines = text.trim().split("\\R");
            var result = new StringBuilder(lines[0]);
            for (int index = 1; index < lines.length; index++) {
                String[] fields = lines[index].trim().split("\\s+", 3);
                if (!fields[0].equals(address)) result.append('\n').append(lines[index]);
                else if (name != null) result.append('\n').append(address).append(' ').append(fields[1]).append(' ').append(name);
            }
            return result.indexOf("\n") < 0 ? "" : result.toString();
        }

        String directoryFor(String requester) {
            var rows = new StringBuilder();
            labels.forEach((address, label) -> {
                if (!address.equals(requester)) {
                    String name = label.replaceAll("\\p{Cc}", " ");
                    rows.append(address).append('\t').append(name, 0, Math.min(name.length(), 80)).append('\n');
                }
            });
            return "D" + Base64.getEncoder().encodeToString(rows.toString().getBytes(StandardCharsets.UTF_8));
        }
    }

    static final class Listener implements java.io.Closeable {
        private final ServerSocket server;
        private Socket active;

        Listener(Config config, Release release) throws IOException {
            this(config, release, device -> "UNKNOWN", null);
        }

        Listener(Config config, Release release, Status status, String deviceKind) throws IOException {
            this(config, release, status, deviceKind, null);
        }

        Listener(Config config, Release release, Status status, String deviceKind, Pin pin) throws IOException {
            server = new ServerSocket();
            try {
                server.setReuseAddress(true);
                server.bind(new InetSocketAddress(config.local, PORT));
            } catch (IOException error) {
                server.close();
                throw error;
            }
            new Thread(() -> listen(config, release, status, deviceKind, pin), "BTDS peer").start();
        }

        private void listen(Config config, Release release, Status status, String deviceKind, Pin pin) {
            while (!server.isClosed()) {
                try (Socket socket = server.accept()) {
                    synchronized (this) {
                        if (server.isClosed()) return;
                        active = socket;
                    }
                    String peer = socket.getInetAddress().getHostAddress();
                    byte[] key = config.peers.get(peer);
                    if (key != null) respond(socket, key, peer, release, status, config, deviceKind, pin);
                } catch (IOException ignored) {
                    if (server.isClosed()) return;
                } finally {
                    synchronized (this) { active = null; }
                }
            }
        }

        @Override public synchronized void close() throws IOException {
            try { server.close(); }
            finally { if (active != null) active.close(); }
        }
    }

    static String request(Config config, String peer, String command, String address) throws IOException {
        if (config.route != null)
            return config.route.send(peer, command, address, key -> sendRequest(config, peer, command, address, key));
        return sendRequest(config, peer, command, address, config.peers.get(peer));
    }

    private static String sendRequest(Config config, String peer, String command, String address, byte[] key) throws IOException {
        if (key == null) throw new IOException("Unregistered peer");
        try (Socket socket = open(config.dial, java.net.InetAddress.getByName(config.local), peer, PORT)) {
            return exchange(socket, key, command, address);
        }
    }

    static byte[] shareGreeting(Socket socket) throws IOException {
        var line = read(socket, 3000);
        if (!line.matches("BTDS1 [0-9a-f]{32}")) throw new IOException();
        send(socket, "SHARE");
        if (!read(socket, 3000).equals("READY")) throw new IOException();
        return line.substring(6).getBytes(StandardCharsets.US_ASCII);
    }

    static String exchange(Socket socket, byte[] key, String command, String address) throws IOException {
        String challenge = read(socket, 3_000);
        if (!challenge.matches("BTDS1 [0-9a-f]{32}")) throw new IOException("Invalid challenge");
        String body = challenge.substring(6) + " " + command + " " + address;
        send(socket, command + " " + address + " " + sign(key, "request " + body));
        boolean directory = command.equals("DIRECTORY");
        String[] response = read(socket, command.equals("RELEASE") || command.startsWith("PIN_SET_") ? 23_000 : 4_000,
                directory ? DIRECTORY_FRAME_LIMIT : 128, true).split(" ", -1);
        if (response.length != 2 || !response[0].matches(directory ? "D[A-Za-z0-9+/]*={0,2}" : "[A-Z_]{1,24}")
                || !matches(key, "response " + body + " " + response[0], response[1])) {
            throw new IOException("Invalid response");
        }
        return response[0];
    }

    static void respond(Socket socket, byte[] key, String peer, Release release) throws IOException {
        respond(socket, key, peer, release, device -> "UNKNOWN");
    }

    static void respond(Socket socket, byte[] key, String peer, Release release, Status status) throws IOException {
        respond(socket, key, peer, release, status, null, null, null);
    }

    private static void respond(Socket socket, byte[] key, String peer, Release release, Status status,
            Config config, String deviceKind, Pin pin) throws IOException {
        respond(socket, key, peer, release, status, config, deviceKind, pin, null, null, null, null);
    }

    interface GuardedRelease {
        default void requested(String peer, String speaker) {}
        String request(String peer, String device, java.util.function.BooleanSupplier valid) throws IOException;
    }

    interface Share { void accept(Socket socket, String challenge) throws IOException; }

    static void respond(Socket socket, byte[] key, String peer, Release release, Status status,
                        Config config, String deviceKind, Pin pin, byte[] alternate,
                        java.util.function.Predicate<byte[]> authorized, Share share, GuardedRelease guarded) throws IOException {
        byte[] nonce = new byte[16];
        RANDOM.nextBytes(nonce);
        String challenge = hex(nonce);
        send(socket, "BTDS1 " + challenge);
        String line = read(socket, 3_000);
        if (line.equals("SHARE") && share != null) {
            send(socket, "READY");
            share.accept(socket, challenge);
            return;
        }
        String[] request = line.split(" ", -1);
        boolean pinCommand = request.length == 3 && pin != null
                && request[0].matches("PIN_(SET|CHECK|APPLY|VERIFY)_(OFF|100_[0-9]{1,3}_[0-9]{1,3}_[0-9]{1,3})");
        if (request.length != 3 || !(pinCommand || request[0].equals("PING") || request[0].equals("RELEASE")
                || request[0].equals("STATUS") || (config != null && request[0].equals("DIRECTORY"))
                || (deviceKind != null && request[0].equals("DEVICE_TYPE")))
                || !request[1].matches("[0-9A-F]{12}")) return;
        String body = challenge + " " + request[0] + " " + request[1];
        if (key == null || !matches(key, "request " + body, request[2])) {
            if (alternate == null || !matches(alternate, "request " + body, request[2])) return;
            key = alternate;
        }
        byte[] accepted = key;
        java.util.function.BooleanSupplier valid = () -> authorized == null || authorized.test(accepted);
        if (!valid.getAsBoolean()) return;
        if (guarded != null && !request[0].equals("DIRECTORY")) guarded.requested(peer, request[1]);
        String result = pinCommand ? pin.request(peer, request[1], request[0]) : switch (request[0]) {
            case "PING" -> "READY";
            case "STATUS" -> status.request(request[1]);
            case "DIRECTORY" -> config.directoryFor(peer);
            case "DEVICE_TYPE" -> deviceKind;
            default -> guarded == null ? release.request(peer, request[1]) : guarded.request(peer, request[1], valid);
        };
        send(socket, result + " " + sign(key, "response " + body + " " + result));
    }

    static String tailAddress(String value) {
        if (!value.matches("100\\.[0-9]{1,3}\\.[0-9]{1,3}\\.[0-9]{1,3}")) throw new IllegalArgumentException();
        String[] octets = value.split("\\.");
        for (String octet : octets) {
            int number = Integer.parseInt(octet);
            if (number > 255 || !octet.equals(Integer.toString(number))) throw new IllegalArgumentException();
        }
        int range = Integer.parseInt(octets[1]);
        if (range < 64 || range > 127) throw new IllegalArgumentException();
        return value;
    }

    private static String read(Socket socket, int timeout) throws IOException {
        return read(socket, timeout, 128);
    }

    private static String read(Socket socket, int timeout, int limit) throws IOException {
        return read(socket, timeout, limit, false);
    }

    private static String read(Socket socket, int timeout, int limit, boolean response) throws IOException {
        long end = System.nanoTime() + timeout * 1_000_000L;
        StringBuilder line = new StringBuilder();
        while (line.length() < limit) {
            long remaining = (end - System.nanoTime()) / 1_000_000;
            if (remaining <= 0) throw new IOException("Peer deadline");
            socket.setSoTimeout((int) remaining);
            int value = socket.getInputStream().read();
            if (response && value == -1 && line.length() == 0) throw new Closed();
            if (value == '\n') return line.toString();
            if (value < 32 || value > 126) throw new IOException("Invalid frame");
            line.append((char) value);
        }
        throw new IOException("Frame too long");
    }

    static Map<String, String> directory(Config config, String peer) throws IOException {
        String reply = request(config, peer, "DIRECTORY", "000000000000");
        try {
            String list = new String(Base64.getDecoder().decode(reply.substring(1)), StandardCharsets.UTF_8);
            var entries = new LinkedHashMap<String, String>();
            for (String line : list.split("\n", 33)) {
                int separator = line.indexOf('\t');
                if (separator < 0) continue;
                String address = tailAddress(line.substring(0, separator));
                String label = line.substring(separator + 1).trim();
                if (!address.equals(config.local) && !config.peers.containsKey(address)
                        && !label.isEmpty() && label.length() <= 80 && label.chars().noneMatch(Character::isISOControl)) {
                    entries.putIfAbsent(address, label);
                }
            }
            return entries;
        } catch (IllegalArgumentException invalid) {
            throw new IOException("Invalid device directory", invalid);
        }
    }

    private static void send(Socket socket, String line) throws IOException {
        socket.getOutputStream().write((line + "\n").getBytes(StandardCharsets.US_ASCII));
    }

    private static boolean matches(byte[] key, String body, String supplied) {
        return supplied.matches("[0-9a-f]{64}")
                && MessageDigest.isEqual(decode(sign(key, body)), decode(supplied));
    }

    private static String sign(byte[] key, String body) {
        try {
            Mac mac = Mac.getInstance("HmacSHA256");
            mac.init(new SecretKeySpec(key, "HmacSHA256"));
            return hex(mac.doFinal(body.getBytes(StandardCharsets.US_ASCII)));
        } catch (java.security.GeneralSecurityException error) {
            throw new IllegalStateException(error);
        }
    }

    private static String hex(byte[] bytes) {
        StringBuilder text = new StringBuilder(bytes.length * 2);
        for (byte value : bytes) {
            text.append(Character.forDigit((value & 0xff) >> 4, 16));
            text.append(Character.forDigit(value & 15, 16));
        }
        return text.toString();
    }

    private static byte[] decode(String hex) {
        byte[] value = new byte[hex.length() / 2];
        for (int index = 0; index < value.length; index++) {
            value[index] = (byte) Integer.parseInt(hex.substring(index * 2, index * 2 + 2), 16);
        }
        return value;
    }
}
