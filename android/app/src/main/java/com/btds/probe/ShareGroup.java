package com.btds.probe;

import java.io.*;
import java.security.GeneralSecurityException;
import java.util.*;

import static com.btds.probe.ShareRecord.require;

final class ShareGroup {
    final String id;
    final ShareRoster roster;
    final Map<String, ShareRecord> joined = new HashMap<>(), status = new HashMap<>();
    final List<ShareRecord> records;

    static ShareGroup read(byte[] data) throws IOException, GeneralSecurityException {
        return read(data, false);
    }

    static ShareGroup read(byte[] data, boolean local) throws IOException, GeneralSecurityException {
        require(local || data.length <= ShareWire.MAX_GROUP);
        var records = new ArrayList<ShareRecord>();
        var reader = new DataInputStream(new ByteArrayInputStream(data));
        int count = reader.readUnsignedShort();
        for (int i = 0; i < count; i++) {
            var body = ShareRecord.take(reader, reader.readUnsignedShort());
            var signature = ShareRecord.take(reader, reader.readUnsignedByte());
            var record = new ShareRecord(body, signature);
            if (i != 0) require(ShareCrypto.compare(records.get(i - 1).hash, record.hash) < 0);
            records.add(record);
        }
        require(reader.available() == 0);
        return new ShareGroup(records);
    }

    ShareGroup(Collection<ShareRecord> input) throws IOException {
        var distinct = new TreeMap<String, ShareRecord>();
        for (var record : input) {
            String hash = ShareRecord.hex(record.hash);
            var existing = distinct.get(hash);
            if (existing != null) {
                require(Arrays.equals(existing.body, record.body));
                if (ShareCrypto.compare(existing.signature, record.signature) <= 0) continue;
            }
            distinct.put(hash, record);
        }
        records = new ArrayList<>(distinct.values());
        String start = null;
        for (var record : records) {
            if (record.kind == 1) {
                require(start == null);
                start = record.id;
            }
            if (record.kind <= 2) require(joined.put(record.id, record) == null);
        }
        require(start != null);
        id = start;
        var cuts = new ArrayList<ShareRoster.Removal>();
        var exits = new HashSet<String>();
        for (var record : records) {
            require(id.equals(record.group) && joined.containsKey(record.id));
            if (record.kind != 1) {
                require(joined.containsKey(record.author));
                record.verify(joined.get(record.author).signing);
            }
            if (record.kind == 3) cuts.add(new ShareRoster.Removal(record.author, record.id, record.keep));
            if (record.kind == 4) exits.add(record.id);
            var existing = status.get(record.id);
            if (record.kind == 5 && (existing == null || Long.compareUnsigned(record.number, existing.number) > 0))
                status.put(record.id, record);
        }
        records.removeIf(r -> r.kind == 5 && status.get(r.id) != r);
        var members = new ArrayList<ShareRoster.Member>();
        for (var record : joined.values()) {
            var current = status.get(record.id);
            members.add(new ShareRoster.Member(record.id, record.author,
                    current == null ? record.address : current.address, record.number,
                    current == null ? null : current.number));
        }
        roster = new ShareRoster(members, cuts, exits);
        require(roster.connected.size() == joined.size());
    }

    byte[] pack() throws IOException { return pack(false); }

    byte[] pack(boolean local) throws IOException {
        var buffer = new ByteArrayOutputStream();
        var writer = new DataOutputStream(buffer);
        writer.writeShort(records.size());
        for (var record : records) {
            writer.writeShort(record.body.length);
            writer.write(record.body);
            writer.writeByte(record.signature.length);
            writer.write(record.signature);
        }
        require(local || buffer.size() <= ShareWire.MAX_GROUP);
        return buffer.toByteArray();
    }

    ShareGroup accept(String sender, ShareGroup incoming) throws IOException {
        return accept(sender, incoming, null);
    }

    ShareGroup accept(String sender, ShareGroup incoming, Runnable overflow) throws IOException {
        if (!id.equals(incoming.id) || !roster.standing(incoming.roster, sender).equals("member")) return this;
        var combined = new ArrayList<>(records);
        combined.addAll(incoming.records);
        var next = new ShareGroup(combined);
        if (next.roster.representatives.size() > 32 || next.joined.size() > 129 ||
                next.pack(true).length > ShareWire.MAX_GROUP) {
            if (overflow != null) overflow.run();
            throw new IOException("Sharing capacity exceeded.");
        }
        return next;
    }
}
