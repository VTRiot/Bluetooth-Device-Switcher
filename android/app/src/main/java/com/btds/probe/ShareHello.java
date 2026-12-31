package com.btds.probe;

import java.io.*;
import java.security.GeneralSecurityException;
import java.util.Arrays;
import java.util.Base64;
import java.util.Locale;

import static com.btds.probe.ShareRecord.*;

final class ShareHello {
    final byte[] signing, exchange, hash;
    final String group, id, address, name;
    final int count, device;

    static byte[] create(java.security.KeyPair signer, java.security.KeyPair exchange, String group, String self,
                         int count, String address, int device, String name, ShareHello previous)
            throws IOException, GeneralSecurityException {
        int tag = previous == null ? 16 : previous.name == null ? 17 : 18;
        var nonce = new byte[16];
        new java.security.SecureRandom().nextBytes(nonce);
        var fields = tag == 16 ? ShareCore.bytes(address) : ShareCore.details(address, device, name);
        var body = ShareCrypto.concat(new byte[]{(byte)tag, 2}, ShareCore.bytes(group), ShareCore.bytes(self),
                tag == 16 ? new byte[0] : new byte[]{0, (byte)count}, ShareCore.point(signer),
                ShareCore.point(exchange), fields, nonce, previous == null ? new byte[0] : previous.hash);
        var purpose = tag == 16 ? "QR" : tag == 17 ? "OFFER" : "ACCEPT";
        return ShareCrypto.concat(body, ShareCrypto.sign(signer.getPrivate(), "BTDS2-" + purpose, body));
    }

    static boolean displayAdds(ShareHello offer, ShareHello accept) throws IOException {
        require(offer.count < 2 || accept.count < 2 || offer.group.equals(accept.group));
        return accept.count >= offer.count;
    }

    static ShareHello qr(String encoded) throws IOException, GeneralSecurityException {
        var bytes = Base64.getDecoder().decode(encoded);
        require(bytes.length == 248 && Base64.getEncoder().encodeToString(bytes).equals(encoded));
        return new ShareHello(bytes, null);
    }

    ShareHello(byte[] bytes, ShareHello previous) throws IOException, GeneralSecurityException {
        hash = ShareCrypto.hash(bytes);
        var reader = new DataInputStream(new ByteArrayInputStream(bytes));
        int tag = reader.readUnsignedByte();
        require(tag == (previous == null ? 16 : previous.name == null ? 17 : 18) && reader.readUnsignedByte() == 2);
        group = hex(take(reader, 16));
        id = hex(take(reader, 16));
        count = tag == 16 ? 0 : reader.readUnsignedShort();
        String zero = "00000000000000000000000000000000";
        require(group.equals(zero) == id.equals(zero) && count <= 32 && (!group.equals(zero) || count == 0));
        signing = take(reader, 65);
        exchange = take(reader, 65);
        require(ShareCrypto.validPoint(signing) && ShareCrypto.validPoint(exchange) && !Arrays.equals(signing, exchange));
        address = hex(take(reader, 4));
        device = tag == 16 ? 0 : reader.readUnsignedByte();
        if (tag != 16) require(device >= 1 && device <= 4);
        name = tag == 16 ? null : nameOf(reader);
        take(reader, 16);
        if (tag != 16) require(Arrays.equals(take(reader, 32), previous.hash));
        var signature = take(reader, 64);
        require(reader.available() == 0);
        String purpose = tag == 16 ? "QR" : tag == 17 ? "OFFER" : "ACCEPT";
        require(ShareCrypto.verify(signing, "BTDS2-" + purpose, Arrays.copyOf(bytes, bytes.length - 64), signature));
    }

    static byte[] transcript(ShareHello qr, ShareHello offer, ShareHello accept) throws IOException {
        require(Arrays.equals(qr.signing, accept.signing) && Arrays.equals(qr.exchange, accept.exchange)
                && qr.address.equals(accept.address));
        return ShareCrypto.concat(qr.hash, offer.hash, accept.hash);
    }

    static String display(byte[] transcript) throws GeneralSecurityException {
        var hash = ShareCrypto.hash(ShareCrypto.concat(ShareCrypto.domain("CHECK"), transcript));
        var text = hex(Arrays.copyOf(hash, 8)).toLowerCase(Locale.ROOT);
        return String.join(" ", text.substring(0, 4), text.substring(4, 8), text.substring(8, 12), text.substring(12));
    }
}
