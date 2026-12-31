package com.btds.probe;

import java.math.BigInteger;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.AlgorithmParameters;
import java.security.GeneralSecurityException;
import java.security.KeyFactory;
import java.security.MessageDigest;
import java.security.PrivateKey;
import java.security.PublicKey;
import java.security.Signature;
import java.security.spec.ECGenParameterSpec;
import java.security.spec.ECParameterSpec;
import java.security.spec.ECPoint;
import java.security.spec.ECPublicKeySpec;
import java.util.Arrays;
import javax.crypto.KeyAgreement;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

final class ShareCrypto {
    private static final BigInteger ORDER = new BigInteger(
            "ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551", 16);

    static byte[] hash(byte[] bytes) throws GeneralSecurityException {
        return MessageDigest.getInstance("SHA-256").digest(bytes);
    }

    static byte[] id(byte[] point) throws GeneralSecurityException {
        return Arrays.copyOf(hash(concat(domain("ID"), point)), 16);
    }

    static PublicKey publicKey(byte[] point) throws GeneralSecurityException {
        if (point.length != 65 || point[0] != 4) throw new GeneralSecurityException();
        var params = AlgorithmParameters.getInstance("EC");
        params.init(new ECGenParameterSpec("secp256r1"));
        var coordinates = new ECPoint(new BigInteger(1, Arrays.copyOfRange(point, 1, 33)), new BigInteger(1, Arrays.copyOfRange(point, 33, 65)));
        return KeyFactory.getInstance("EC").generatePublic(
                new ECPublicKeySpec(coordinates, params.getParameterSpec(ECParameterSpec.class)));
    }

    static boolean validPoint(byte[] point) {
        try {
            var key = (java.security.interfaces.ECPublicKey) publicKey(point);
            var curve = key.getParams().getCurve();
            var prime = ((java.security.spec.ECFieldFp) curve.getField()).getP();
            var x = key.getW().getAffineX();
            var y = key.getW().getAffineY();
            return x.compareTo(prime) < 0 && y.compareTo(prime) < 0 &&
                    y.multiply(y).mod(prime).equals(x.multiply(x).multiply(x).add(curve.getA().multiply(x))
                            .add(curve.getB()).mod(prime));
        } catch (GeneralSecurityException invalid) {
            return false;
        }
    }

    private static Signature signature(String purpose, byte[] body, PrivateKey signer, PublicKey verifier)
            throws GeneralSecurityException {
        var signature = Signature.getInstance("SHA256withECDSA");
        if (signer != null) signature.initSign(signer);
        else signature.initVerify(verifier);
        signature.update(purpose.getBytes(StandardCharsets.US_ASCII));
        signature.update((byte) 0);
        signature.update(body);
        return signature;
    }

    private static BigInteger readInteger(ByteBuffer der) throws GeneralSecurityException {
        if (der.remaining() < 2 || der.get() != 2) throw new GeneralSecurityException();
        int length = der.get() & 255;
        if (length < 1 || length > 33 || length > der.remaining()) throw new GeneralSecurityException();
        byte[] bytes = new byte[length];
        der.get(bytes);
        var value = new BigInteger(bytes);
        if (value.signum() <= 0 || value.compareTo(ORDER) >= 0 || !Arrays.equals(bytes, value.toByteArray()))
            throw new GeneralSecurityException();
        return value;
    }

    private static void putScalar(ByteBuffer target, BigInteger value) {
        byte[] bytes = value.toByteArray();
        int count = Math.min(32, bytes.length);
        target.position(target.position() + 32 - count);
        target.put(bytes, bytes.length - count, count);
    }

    static byte[] sign(PrivateKey key, String purpose, byte[] body) throws GeneralSecurityException {
        var der = ByteBuffer.wrap(signature(purpose, body, key, null).sign());
        if (der.remaining() < 2 || der.get() != 48 || der.get() != der.remaining())
            throw new GeneralSecurityException();
        var r = readInteger(der);
        var s = readInteger(der);
        if (der.hasRemaining()) throw new GeneralSecurityException();
        var raw = ByteBuffer.allocate(64);
        putScalar(raw, r);
        putScalar(raw, s.min(ORDER.subtract(s)));
        return raw.array();
    }

    static boolean verify(byte[] point, String purpose, byte[] body, byte[] raw) {
        if (raw.length != 64) return false;
        var r = new BigInteger(1, Arrays.copyOfRange(raw, 0, 32));
        var s = new BigInteger(1, Arrays.copyOfRange(raw, 32, 64));
        if (r.signum() == 0 || r.compareTo(ORDER) >= 0 || s.signum() == 0 || s.compareTo(ORDER.shiftRight(1)) > 0)
            return false;
        byte[] a = r.toByteArray(), b = s.toByteArray();
        var der = ByteBuffer.allocate(6 + a.length + b.length);
        der.put((byte) 48).put((byte) (der.capacity() - 2));
        der.put((byte) 2).put((byte) a.length).put(a);
        der.put((byte) 2).put((byte) b.length).put(b);
        try {
            return signature(purpose, body, null, publicKey(point)).verify(der.array());
        } catch (GeneralSecurityException invalid) {
            return false;
        }
    }

    static byte[] agreement(PrivateKey key, byte[] point) throws GeneralSecurityException {
        var agreement = KeyAgreement.getInstance("ECDH");
        agreement.init(key);
        agreement.doPhase(publicKey(point), true);
        byte[] z = agreement.generateSecret();
        try {
            if (z.length != 32) throw new GeneralSecurityException();
            return hash(z);
        } finally {
            Arrays.fill(z, (byte) 0);
        }
    }

    static byte[] mac(byte[] key, byte[] bytes) throws GeneralSecurityException {
        var mac = Mac.getInstance("HmacSHA256");
        mac.init(new SecretKeySpec(key, "HmacSHA256"));
        return mac.doFinal(bytes);
    }

    static byte[] concat(byte[]... inputs) {
        var out = new java.io.ByteArrayOutputStream();
        for (var input : inputs) out.write(input, 0, input.length);
        return out.toByteArray();
    }

    static byte[] domain(String purpose) {
        return ("BTDS2-" + purpose + "\0").getBytes(StandardCharsets.US_ASCII);
    }

    static int compare(byte[] a, byte[] b) {
        for (int i = 0; i < Math.min(a.length, b.length); i++) {
            int difference = (a[i] & 255) - (b[i] & 255);
            if (difference != 0) return difference;
        }
        return a.length - b.length;
    }

    static byte[] pair(byte[] ikm, byte[] group, byte[] a, byte[] b, String purpose)
            throws GeneralSecurityException {
        if (group.length != 16 || a.length != 16 || b.length != 16 || compare(a, b) == 0
                || !(purpose.equals("PAIR") || purpose.equals("SYNC"))) throw new GeneralSecurityException();
        return expand(ikm, group, concat(domain(purpose), compare(a, b) < 0 ? a : b, compare(a, b) < 0 ? b : a));
    }

    static byte[] add(byte[] ikm, byte[] transcript) throws GeneralSecurityException {
        if (transcript.length != 32) throw new GeneralSecurityException();
        return expand(ikm, transcript, "BTDS2-ADD".getBytes(StandardCharsets.US_ASCII));
    }

    private static byte[] expand(byte[] ikm, byte[] salt, byte[] info) throws GeneralSecurityException {
        if (ikm.length != 32) throw new GeneralSecurityException();
        var prk = mac(salt, ikm);
        try { return mac(prk, concat(info, new byte[]{1})); }
        finally { Arrays.fill(prk, (byte) 0); }
    }
}
