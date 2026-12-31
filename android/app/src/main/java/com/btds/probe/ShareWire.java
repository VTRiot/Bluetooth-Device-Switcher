package com.btds.probe;

import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.util.Arrays;

final class ShareWire {
    static final int MAX_FRAME = 262144, MAX_GROUP = 262042;

    static int length(byte[] header) throws IOException {
        if (header.length != 4) throw new IOException();
        int n = ByteBuffer.wrap(header).getInt();
        if (n < 2 || n > MAX_FRAME - 4) throw new IOException();
        return n;
    }

    static byte[] read(InputStream input) throws IOException {
        var stream = new DataInputStream(input);
        var header = new byte[4];
        stream.readFully(header);
        var bytes = new byte[length(header)];
        stream.readFully(bytes);
        return ShareCrypto.concat(header, bytes);
    }

    private static byte[] packet(byte[] data) throws IOException {
        if (data.length > MAX_FRAME - 4) throw new IOException();
        return ByteBuffer.allocate(data.length + 4).putInt(data.length).put(data).array();
    }

    private static void check(byte[] data, byte[] request) throws IOException {
        if (data.length < 2 || data[1] != 2) throw new IOException();
        int tag = data[0], size = data.length - 2;
        int prior = request == null ? 0 : request[0];
        boolean valid = switch (tag) {
            case 0x11, 0x12 -> prior == (tag == 0x11 ? 0 : 0x11) && size >= 283 && size <= 362;
            case 0x20 -> prior == 0 && size >= 66 && size <= MAX_GROUP + 64;
            case 0x21, 0x22 -> prior == 0x20 && size >= 2 && size <= MAX_GROUP;
            case 0x30 -> prior == 0 && size == 49 && (data[50] & 255) <= 3;
            case 0x31 -> prior == 0x30 && size == 1 && (data[2] & 255) <= 3;
            case 0x32 -> (prior == 0 || prior == 0x30) && size >= 50 && size <= MAX_GROUP + 48;
            case 0x33 -> prior == 0x32 && size == 1 && data[2] == 3;
            default -> false;
        };
        if (!valid) throw new IOException();
    }

    static byte[] seal(byte[] data, byte[] key, byte[] greeting, byte[] request)
            throws GeneralSecurityException, IOException {
        check(data, request);
        if (data[0] < 0x20) return packet(data);
        if (key.length != 32 || greeting.length != 32) throw new IOException();
        String purpose = (data[0] < 0x30 ? "SYNC" : "ADD") + (request == null ? "-Q" : "-R");
        var input = ShareCrypto.concat(ShareCrypto.domain(purpose), greeting,
                request == null ? new byte[0] : ShareCrypto.hash(request), ShareCrypto.hash(data));
        return packet(ShareCrypto.concat(data, ShareCrypto.mac(key, input)));
    }

    static byte[] open(byte[] packet, byte[] key, byte[] greeting, byte[] request)
            throws GeneralSecurityException, IOException {
        if (length(Arrays.copyOf(packet, 4)) != packet.length - 4) throw new IOException();
        int end = packet.length - (packet[4] < 0x20 ? 0 : 32);
        if (end < 6) throw new IOException();
        var data = Arrays.copyOfRange(packet, 4, end);
        if (!MessageDigest.isEqual(packet, seal(data, key, greeting, request))) throw new GeneralSecurityException();
        return data;
    }
}
