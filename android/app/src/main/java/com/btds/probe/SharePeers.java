package com.btds.probe;

import java.io.IOException;
import java.net.InetAddress;
import java.security.GeneralSecurityException;
import java.util.*;
import java.util.function.Supplier;

final class SharePeers {
    static final class Row {
        String address, name, identity;
        byte[] manual, shared;
        boolean blocked;
        ShareRecord status;
    }

    private final Map<String, Row> rows = new LinkedHashMap<>();

    SharePeers(ShareCore core, PeerLink.Config manual, Set<String> marks) throws IOException, GeneralSecurityException {
        this(core, manual, marks, null);
    }

    SharePeers(ShareCore core, PeerLink.Config manual, Set<String> marks, SharePeers previous)
            throws IOException, GeneralSecurityException {
        if (manual != null) {
            for (var item : manual.peers.entrySet()) {
                var row = new Row();
                row.address = item.getKey();
                row.name = manual.labels.get(row.address);
                row.blocked = marks.contains(mark(row.address, item.getValue()));
                if (!row.blocked) row.manual = item.getValue();
                rows.put(row.address, row);
            }
        }
        if (core == null) return;
        var group = core.group;
        for (var item : group.roster.representatives.entrySet()) {
            if (item.getKey().equals(group.roster.find(core.self).address())) continue;
            var address = InetAddress.getByAddress(ShareCore.bytes(item.getKey())).getHostAddress();
            var old = previous == null ? null : previous.rows.get(address);
            if (previous != null && (old == null || !item.getValue().equals(old.identity))) continue;
            var row = rows.computeIfAbsent(address, ignored -> new Row());
            row.address = address;
            row.identity = item.getValue();
            row.status = group.status.get(row.identity);
            if (row.manual == null) row.name = (row.status == null ? group.joined.get(row.identity) : row.status).name;
            row.shared = old == null ? core.key(group, row.identity, "PAIR") : old.shared;
        }
    }

    record Notice(String kind, String name, String by, boolean indirect) { }

    private static String nameOf(ShareGroup group, String id) {
        return group.status.getOrDefault(id, group.joined.get(id)).name;
    }

    static List<Notice> notices(ShareGroup before, ShareGroup after, String self) {
        if (!after.roster.members.contains(self)) {
            var cut = after.records.stream().filter(r -> r.kind == 3 && r.id.equals(self)).findFirst().orElse(null);
            var by = cut == null ? after.joined.get(self).author : cut.author;
            return List.of(new Notice("out", nameOf(after, self), by == null ? "" : nameOf(after, by), cut == null));
        }
        var notices = new ArrayList<Notice>();
        for (var id : after.roster.members) if (!before.roster.members.contains(id))
            notices.add(new Notice("added", nameOf(after, id), nameOf(after, after.joined.get(id).author), false));
        return notices;
    }

    static String fixed(ShareGroup group, String self, String speaker) {
        var values = new HashSet<String>();
        for (var status : group.status.values())
            if (!status.id.equals(self) && group.roster.members.contains(status.id) && status.speakers.containsKey(speaker))
                values.add(status.speakers.get(speaker));
        return values.size() == 1 && !values.contains("00000000") ? values.iterator().next() : null;
    }

    static String mark(String address, byte[] manual) throws GeneralSecurityException {
        return address + ":" + ShareRecord.hex(ShareCrypto.hash(manual));
    }

    Collection<Row> list() { return Collections.unmodifiableCollection(rows.values()); }

    List<Row> counted(String speaker) {
        var result = new ArrayList<Row>();
        for (var row : rows.values())
            if (row.manual != null || row.status != null && row.status.speakers.containsKey(speaker)) result.add(row);
        return result;
    }

    List<byte[]> keys(String peer) {
        var row = rows.get(peer);
        var list = new ArrayList<byte[]>();
        if (row != null && row.manual != null) list.add(row.manual);
        if (row != null && row.shared != null) list.add(row.shared);
        return list;
    }

    PeerLink.Config config(String local, Supplier<SharePeers> latest, java.util.function.Function<String, SharePeers> sync) {
        var all = select(local, rows.values(), latest, sync);
        all.forSpeaker = speaker -> select(local, counted(speaker), latest, sync);
        return all;
    }

    private PeerLink.Config select(String local, Collection<Row> chosen, Supplier<SharePeers> latest,
                                   java.util.function.Function<String, SharePeers> sync) {
        var keys = new LinkedHashMap<String, byte[]>();
        var labels = new LinkedHashMap<String, String>();
        for (var row : chosen) {
            if (row.manual == null && row.shared == null) continue;
            keys.put(row.address, row.manual == null ? row.shared : row.manual);
            labels.put(row.address, row.name);
        }
        var config = new PeerLink.Config(local, keys, labels);
        config.route = (peer, command, address, send) -> request(peer, command, send::request, latest, () -> sync.apply(peer));
        return config;
    }

    interface Send { String request(byte[] key) throws IOException; }
    interface Sync { SharePeers update() throws IOException; }

    String request(String peer, String command, Send send, Supplier<SharePeers> latest, Sync sync) throws IOException {
        var keys = keys(peer);
        if (keys.isEmpty()) throw new IOException("Unknown peer.");
        var key = keys.get(0);
        boolean read = command.equals("STATUS") || command.equals("PING") || command.equals("DEVICE_TYPE")
                || command.startsWith("PIN_CHECK_") || command.startsWith("PIN_VERIFY_");
        try {
            if (latest.get().keys(peer).stream().noneMatch(k -> Arrays.equals(k, key))) throw new IOException("Peer revoked.");
            return send.request(key);
        } catch (PeerLink.Closed closed) {
            if (!read) throw closed;
            var current = keys.size() == 2 ? latest.get() : rows.get(peer).shared == null ? null : sync.update();
            if (current == null) throw closed;
            for (var retry : current.keys(peer)) {
                if (keys.size() == 2 && Arrays.equals(key, retry)) continue;
                if (latest.get().keys(peer).stream().anyMatch(k -> Arrays.equals(k, retry))) return send.request(retry);
            }
            throw closed;
        }
    }
}
