package com.btds.probe;

import java.io.*;
import java.security.GeneralSecurityException;
import java.security.SecureRandom;
import java.util.Arrays;

import static com.btds.probe.ShareRecord.*;

final class ShareSync {
    private final ShareCore core;
    private final Runnable overflow;
    ShareSync(ShareCore core) { this(core, null); }
    ShareSync(ShareCore core, Runnable overflow) { this.core = core; this.overflow = overflow; }

    interface Save {
        ShareGroup commit(ShareGroup state) throws IOException, GeneralSecurityException;
    }

    ShareGroup send(InputStream input, OutputStream output, byte[] greeting, String peer, ShareGroup receipt)
            throws IOException, GeneralSecurityException {
        return sendPacket(greeting, peer, receipt, packet -> {
            output.write(packet);
            return ShareWire.read(input);
        });
    }

    ShareGroup scan(ShareHello qr, byte[] greeting, ShareJoin.Exchange send) throws IOException, GeneralSecurityException {
        var group = core.group;
        require(qr.group.equals(group.id) && !qr.id.equals(core.self));
        if (group.joined.containsKey(qr.id)) verifyQr(qr, group);
        var packet = buildPacket(greeting, qr.id, group, qr);
        return acceptReply(greeting, qr.id, group, packet, send.pass(packet), qr);
    }

    private static void verifyQr(ShareHello qr, ShareGroup group) throws IOException {
        var joined = group.joined.get(qr.id);
        require(joined != null && Arrays.equals(joined.signing, qr.signing) && Arrays.equals(joined.exchange, qr.exchange)
                && group.roster.find(qr.id).address().equals(qr.address));
    }

    byte[] buildPacket(byte[] greeting, String peer, ShareGroup group) throws IOException, GeneralSecurityException {
        return buildPacket(greeting, peer, group, null);
    }

    private byte[] buildPacket(byte[] greeting, String peer, ShareGroup group, ShareHello qr)
            throws IOException, GeneralSecurityException {
        var key = qr == null ? core.key(group, peer, "SYNC") : core.derive(peer, qr.exchange, "SYNC");
        try {
            var nonce = new byte[16];
            new SecureRandom().nextBytes(nonce);
            var request = ShareCrypto.concat(new byte[]{0x20, 2}, ShareCore.bytes(group.id),
                    ShareCore.bytes(core.self), ShareCore.bytes(peer), nonce, group.pack());
            return ShareWire.seal(request, key, greeting, null);
        } finally { Arrays.fill(key, (byte)0); }
    }

    ShareGroup sendPacket(byte[] greeting, String peer, ShareGroup receipt, ShareJoin.Exchange exchange)
            throws IOException, GeneralSecurityException {
        var group = receipt == null ? core.group : receipt;
        require(group.id.equals(core.group.id) && group.roster.members.contains(peer));
        if (receipt != null) require(receipt.records.stream().anyMatch(r -> r.kind == 4 && r.id.equals(core.self)));
        var packet = buildPacket(greeting, peer, group);
        return acceptReply(greeting, peer, group, packet, exchange.pass(packet));
    }

    ShareGroup acceptReply(byte[] greeting, String peer, ShareGroup group, byte[] packet, byte[] wire)
            throws IOException, GeneralSecurityException {
        return acceptReply(greeting, peer, group, packet, wire, null);
    }

    private ShareGroup acceptReply(byte[] greeting, String peer, ShareGroup group, byte[] packet, byte[] wire, ShareHello qr)
            throws IOException, GeneralSecurityException {
        var key = qr == null ? core.key(group, peer, "SYNC") : core.derive(peer, qr.exchange, "SYNC");
        try {
            var request = ShareWire.open(packet, key, greeting, null);
            var response = ShareWire.open(wire, key, greeting, request);
            require(response[0] == 0x21 || response[0] == 0x22);
            var reply = ShareGroup.read(Arrays.copyOfRange(response, 2, response.length));
            require(reply.id.equals(group.id));
            if (qr != null) verifyQr(qr, reply);
            if (response[0] == 0x22) {
                require(reply.joined.containsKey(core.self) && !reply.roster.members.contains(core.self));
                return reply;
            }
            return group.accept(peer, reply, overflow);
        } finally { Arrays.fill(key, (byte)0); }
    }

    ShareGroup receive(InputStream input, OutputStream output, byte[] greeting, String address, Save save)
            throws IOException, GeneralSecurityException {
        return receivePacket(output, greeting, address, save, ShareWire.read(input));
    }

    ShareGroup receivePacket(OutputStream output, byte[] greeting, String address, Save save, byte[] packet)
            throws IOException, GeneralSecurityException {
        require(packet.length >= 104 && packet[4] == 0x20);
        var sender = hex(Arrays.copyOfRange(packet, 22, 38));
        var incoming = ShareGroup.read(Arrays.copyOfRange(packet, 70, packet.length - 32));
        var group = core.group;
        require(incoming.id.equals(group.id) && incoming.joined.containsKey(sender));
        var key = core.key(incoming, sender, "SYNC");
        try {
            var request = ShareWire.open(packet, key, greeting, null);
            require(hex(Arrays.copyOfRange(request, 2, 18)).equals(group.id) &&
                    hex(Arrays.copyOfRange(request, 34, 50)).equals(core.self) &&
                    incoming.roster.find(sender).address().equals(address));
            var standing = group.roster.standing(incoming.roster, sender);
            require(!standing.equals("unknown"));
            boolean proof = standing.equals("out");
            var next = proof ? group : save.commit(group.accept(sender, incoming, overflow));
            var response = ShareCrypto.concat(new byte[]{proof ? (byte)0x22 : (byte)0x21, 2},
                    (proof ? core.evidence(sender, incoming) : next).pack());
            output.write(ShareWire.seal(response, key, greeting, request));
            return next;
        } finally { Arrays.fill(key, (byte)0); }
    }
}
