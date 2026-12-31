package com.btds.probe;

import java.io.IOException;
import java.math.BigInteger;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.KeyPair;
import java.security.SecureRandom;
import java.security.interfaces.ECPublicKey;
import java.util.*;

import static com.btds.probe.ShareRecord.require;

final class ShareCore {
    final ShareGroup group;
    final String self;
    final KeyPair signer, agreement;

    ShareCore(ShareGroup group, String self, KeyPair signer, KeyPair agreement) throws IOException {
        require(group.roster.members.contains(self));
        var record = group.joined.get(self);
        require(Arrays.equals(record.signing, point(signer)) && Arrays.equals(record.exchange, point(agreement)));
        this.group = group;
        this.self = self;
        this.signer = signer;
        this.agreement = agreement;
    }

    ShareCore replace(ShareGroup state) throws IOException {
        return new ShareCore(state, self, signer, agreement);
    }

    byte[] bytesForStore() throws IOException {
        var sign = signer.getPrivate().getEncoded();
        var exchange = agreement.getPrivate().getEncoded();
        try {
            var packed = group.pack(true);
            return ShareCrypto.concat(bytes(self), count(sign.length), sign, count(exchange.length), exchange, packed);
        } finally {
            Arrays.fill(sign, (byte)0);
            Arrays.fill(exchange, (byte)0);
        }
    }

    static byte[] bytes(String hex) throws IOException {
        require(hex.length() % 2 == 0);
        var data = new byte[hex.length() / 2];
        for (int i = 0; i < data.length; i++)
            data[i] = (byte) Integer.parseInt(hex.substring(2 * i, 2 * i + 2), 16);
        return data;
    }

    private static byte[] coordinate(BigInteger value) {
        var source = value.toByteArray();
        var result = new byte[32];
        int length = Math.min(source.length, 32);
        System.arraycopy(source, source.length - length, result, 32 - length, length);
        return result;
    }

    static byte[] point(KeyPair key) {
        var point = ((ECPublicKey) key.getPublic()).getW();
        return ShareCrypto.concat(new byte[]{4}, coordinate(point.getAffineX()), coordinate(point.getAffineY()));
    }

    private static byte[] number(long value) {
        return ByteBuffer.allocate(8).putLong(value).array();
    }

    private static byte[] count(int size) throws IOException {
        require(size <= 65535);
        return new byte[]{(byte)(size >> 8), (byte)size};
    }

    static byte[] details(String address, int device, String name) throws IOException {
        var encoded = name.getBytes(StandardCharsets.UTF_8);
        require(address.length() == 8 && device >= 1 && device <= 4 && encoded.length <= 80);
        return ShareCrypto.concat(bytes(address), new byte[]{(byte)device, (byte)encoded.length}, encoded);
    }

    static ShareCore start(KeyPair signer, KeyPair agreement, String address, int device, String name, long now)
            throws IOException, GeneralSecurityException {
        var nonce = new byte[16];
        new SecureRandom().nextBytes(nonce);
        var body = ShareCrypto.concat(new byte[]{1, 2}, point(signer), point(agreement),
                details(address, device, name), number(now), nonce);
        var group = new ShareGroup(List.of(new ShareRecord(body, new byte[0])));
        return new ShareCore(group, group.id, signer, agreement);
    }

    private ShareRecord signed(int tag, String purpose, byte[]... fields) throws IOException, GeneralSecurityException {
        var body = ShareCrypto.concat(new byte[]{(byte)tag, 2}, bytes(group.id), bytes(self), ShareCrypto.concat(fields));
        require(body.length <= 65535);
        return new ShareRecord(body, ShareCrypto.sign(signer.getPrivate(), "BTDS2-" + purpose, body));
    }

    private ShareGroup extend(ShareRecord record) throws IOException {
        var records = new ArrayList<>(group.records);
        records.add(record);
        var next = new ShareGroup(records);
        require(next.roster.representatives.size() <= 32);
        next.pack();
        return next;
    }

    ShareGroup add(byte[] signing, byte[] exchange, String address, int device, String name, long now)
            throws IOException, GeneralSecurityException {
        require(group.joined.size() - 1 < 128);
        return extend(signed(2, "JOIN", signing, exchange, details(address, device, name), number(now)));
    }

    ShareGroup publish(String address, int device, String name, Map<String, String> speakers, long now, boolean changed)
            throws IOException, GeneralSecurityException {
        var number = group.roster.nextStatus(self, address, now, changed);
        if (number == null) return group;
        var fields = new ArrayList<byte[]>();
        for (var item : new TreeMap<>(speakers).entrySet())
            fields.add(ShareCrypto.concat(bytes(item.getKey()), bytes(item.getValue())));
        return extend(signed(5, "STATUS", number(number), details(address, device, name), count(fields.size()),
                ShareCrypto.concat(fields.toArray(new byte[0][]))));
    }

    ShareGroup remove(String address, long now) throws IOException, GeneralSecurityException {
        var records = new ArrayList<>(group.records);
        for (var id : group.roster.members) {
            if (id.equals(self) || !group.roster.find(id).address().equals(address)) continue;
            var keep = new ArrayList<byte[]>();
            for (var child : new TreeMap<>(group.joined).values())
                if (id.equals(child.author)) keep.add(bytes(child.id));
            records.add(signed(3, "REMOVE", bytes(id), bytes(address), number(now), count(keep.size()),
                    ShareCrypto.concat(keep.toArray(new byte[0][]))));
        }
        require(records.size() > group.records.size());
        return new ShareGroup(records);
    }

    ShareGroup leave(long now) throws IOException, GeneralSecurityException {
        return extend(signed(4, "LEAVE", number(now)));
    }

    byte[] key(ShareGroup known, String peer, String purpose) throws IOException, GeneralSecurityException {
        require(known.id.equals(group.id) && !peer.equals(self));
        if (purpose.equals("PAIR")) {
            require(group.roster.members.contains(peer));
            var member = group.roster.find(peer);
            require(peer.equals(group.roster.representatives.get(member.address())));
        }
        return derive(peer, known.joined.get(peer).exchange, purpose);
    }

    byte[] derive(String peer, byte[] point, String purpose) throws IOException, GeneralSecurityException {
        require(!peer.equals(self));
        var ikm = ShareCrypto.agreement(agreement.getPrivate(), point);
        try { return ShareCrypto.pair(ikm, bytes(group.id), bytes(self), bytes(peer), purpose); }
        finally { Arrays.fill(ikm, (byte)0); }
    }

    ShareGroup evidence(String target) throws IOException { return evidence(target, null); }

    ShareGroup evidence(String target, ShareGroup incoming) throws IOException {
        if (!group.joined.containsKey(target)) {
            require(incoming != null && incoming.id.equals(group.id));
            var chain = new ArrayList<>(group.records);
            for (var id = target; !group.joined.containsKey(id); id = incoming.joined.get(id).author)
                chain.add(incoming.joined.get(id));
            return replace(new ShareGroup(chain)).evidence(target);
        }
        require(!group.roster.members.contains(target));
        var path = new HashSet<String>();
        for (String id = target; id != null; id = group.joined.get(id).author) path.add(id);
        var records = new ArrayList<ShareRecord>();
        for (var record : group.records) {
            if (record.kind == 4 && record.id.equals(target)) records.add(record);
            if (record.kind != 3 || !path.contains(record.id)) continue;
            if (record.id.equals(target) || group.joined.values().stream().anyMatch(child ->
                    record.id.equals(child.author) && path.contains(child.id) && !record.keep.contains(child.id)))
                records.add(record);
        }
        for (var cut : records)
            for (String id = cut.author; id != null; id = group.joined.get(id).author) path.add(id);
        // The responder's chain authenticates an unfamiliar QR. It adds no other removals.
        for (String id = self; id != null; id = group.joined.get(id).author) path.add(id);
        for (var id : path) records.add(group.joined.get(id));
        var proof = new ShareGroup(records);
        require(!proof.roster.members.contains(target));
        return proof;
    }
}
