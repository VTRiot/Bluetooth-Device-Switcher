package com.btds.probe;

import java.io.*;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.text.Normalizer;
import java.util.*;

final class ShareRecord {
    final byte[] body, signature, hash, signing, exchange;
    final String group, id, author, address, name;
    final int kind, device;
    final long number;
    final Set<String> keep = new LinkedHashSet<>();
    final Map<String, String> speakers = new LinkedHashMap<>();

    static void require(boolean valid) throws IOException {
        if (!valid) throw new IOException();
    }

    static byte[] take(DataInputStream reader, int count) throws IOException {
        var data = new byte[count];
        reader.readFully(data);
        return data;
    }

    static String hex(byte[] data) {
        var chars = new char[data.length * 2];
        String digits = "0123456789ABCDEF";
        for (int i = 0; i < data.length; i++) {
            chars[i * 2] = digits.charAt((data[i] & 255) >> 4);
            chars[i * 2 + 1] = digits.charAt(data[i] & 15);
        }
        return new String(chars);
    }

    static String nameOf(DataInputStream reader) throws IOException {
        int length = reader.readUnsignedByte();
        require(length > 0 && length <= 80);
        var data = take(reader, length);
        var name = new String(data, StandardCharsets.UTF_8);
        require(Arrays.equals(data, name.getBytes(StandardCharsets.UTF_8)) &&
                Normalizer.isNormalized(name, Normalizer.Form.NFC) &&
                name.chars().noneMatch(Character::isISOControl));
        int first = name.codePointAt(0), last = name.codePointBefore(name.length());
        require(!Character.isWhitespace(first) && !Character.isWhitespace(last) &&
                !Character.isSpaceChar(first) && !Character.isSpaceChar(last));
        return name;
    }

    ShareRecord(byte[] body, byte[] signature) throws IOException, GeneralSecurityException {
        this.body = body;
        this.signature = signature;
        hash = ShareCrypto.hash(body);
        var reader = new DataInputStream(new ByteArrayInputStream(body));
        kind = reader.readUnsignedByte();
        require(kind >= 1 && kind <= 5 && reader.readUnsignedByte() == 2 && signature.length == (kind == 1 ? 0 : 64));
        group = kind == 1 ? hex(ShareCrypto.id(body)) : hex(take(reader, 16));
        author = kind == 1 ? null : hex(take(reader, 16));
        if (kind <= 2) {
            id = kind == 1 ? group : hex(ShareCrypto.id(body));
            require(!id.equals("00000000000000000000000000000000"));
            signing = take(reader, 65);
            exchange = take(reader, 65);
            require(ShareCrypto.validPoint(signing) && ShareCrypto.validPoint(exchange)
                    && !Arrays.equals(signing, exchange));
        } else {
            id = kind == 3 ? hex(take(reader, 16)) : author;
            signing = exchange = null;
        }
        long recent = kind == 5 ? reader.readLong() : 0;
        address = kind == 4 ? null : hex(take(reader, 4));
        if (kind <= 2 || kind == 5) {
            device = reader.readUnsignedByte();
            require(device >= 1 && device <= 4);
            name = nameOf(reader);
        } else {
            device = 0;
            name = null;
        }
        number = kind == 5 ? recent : reader.readLong();
        if (kind == 1) take(reader, 16);
        if (kind == 3 || kind == 5) {
            int count = reader.readUnsignedShort();
            String previous = null;
            for (int i = 0; i < count; i++) {
                String key = hex(take(reader, kind == 3 ? 16 : 6));
                require(previous == null || previous.compareTo(key) < 0);
                if (kind == 3) keep.add(key);
                else speakers.put(key, hex(take(reader, 4)));
                previous = key;
            }
        }
        require(reader.available() == 0);
    }

    void verify(byte[] key) throws IOException {
        if (kind == 1) return;
        String purpose = new String[]{"", "", "JOIN", "REMOVE", "LEAVE", "STATUS"}[kind];
        require(ShareCrypto.verify(key, "BTDS2-" + purpose, body, signature));
    }

    static ShareRecord parse(byte[] raw) throws IOException, GeneralSecurityException {
        require(raw.length >= 2);
        int length = raw.length - (raw[0] == 1 ? 0 : 64);
        require(length >= 2);
        return new ShareRecord(Arrays.copyOf(raw, length), Arrays.copyOfRange(raw, length, raw.length));
    }
}
