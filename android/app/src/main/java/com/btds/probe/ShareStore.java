package com.btds.probe;

import android.content.Context;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.AtomicFile;
import java.io.*;
import java.util.HashSet;
import java.util.Set;
import java.security.GeneralSecurityException;
import java.security.KeyStore;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

final class ShareStore implements ShareSession.Storage {
    private static ShareSession active;
    private static String manualConfiguration;
    static volatile String displayAddress;

    static synchronized ShareSession displaying() { return displayAddress == null ? null : active; }

    static synchronized ShareSession restore(android.content.Context context,
                                             android.content.SharedPreferences preferences, PeerLink.Config manual)
            throws IOException, GeneralSecurityException {
        var store = new ShareStore(context);
        if (!store.exists() && !preferences.contains("share_marks")) return null;
        return open(context, preferences, manual);
    }

    static synchronized ShareSession open(android.content.Context context,
                                          android.content.SharedPreferences preferences, PeerLink.Config manual)
            throws IOException, GeneralSecurityException {
        var store = new ShareStore(context);
        String text = preferences.getString("peer_configuration", "");
        if (active == null) {
            active = new ShareSession(store, manual, preferences.getStringSet("share_marks", Set.of()), marks -> {
                if (!preferences.edit().putStringSet("share_marks", new HashSet<>(marks)).commit())
                    throw new IllegalStateException();
            }, true);
        }
        else if (!text.equals(manualConfiguration)) active.updateManual(manual);
        manualConfiguration = text;
        active.storeFixed = (speaker, value) -> {
            try {
                var ip = java.net.InetAddress.getByAddress(ShareCore.bytes(value)).getHostAddress();
                var local = active.configuration().local;
                String fixed = value.equals("00000000") ? "" : ip.equals(local) ? Multipoint.LOCAL : ip;
                if (!preferences.edit().putString(Multipoint.key(speaker), fixed).commit()) throw new IllegalStateException();
            } catch (IOException failure) { throw new IllegalStateException(failure); }
        };
        var addresses = PeerReceiverService.vpnAddresses(context);
        if (addresses.size() == 1) active.changeAddress(addresses.iterator().next());
        if (active.receipt() != null) active.trigger();
        return active;
    }


    static void speakerRequested(String peer, String speaker) {
        if (active != null) active.speakerRequested(peer, speaker);
    }

    static void updateSpeakers(android.content.SharedPreferences preferences, boolean added)
            throws IOException, GeneralSecurityException {
        var session = active;
        if (session == null || session.snapshot() == null) return;
        var current = session.snapshot();
        var own = current.group.status.getOrDefault(current.self, current.group.joined.get(current.self));
        var speakers = speakers(preferences, java.net.InetAddress.getByAddress(ShareCore.bytes(own.address)).getHostAddress());
        if (added) session.copyFixed(speakers, session.storeFixed);
        var status = session.snapshot().group.status.get(current.self);
        if (status == null || !speakers.equals(status.speakers))
            session.publish(own.address, own.device, own.name, speakers, session.clock.getAsLong(), true);
    }

    static java.util.Map<String, String> speakers(android.content.SharedPreferences preferences, String local) throws IOException {
        var speakers = new java.util.HashMap<String,String>();
        for (var raw : preferences.getStringSet("registered_devices", Set.of())) {
            var id = raw.replace(":", "").toUpperCase(java.util.Locale.ROOT);
            var fixed = preferences.getString(Multipoint.key(id), "");
            speakers.put(id, fixed.isEmpty() ? "00000000" : fixed.equals(Multipoint.LOCAL) ? ShareRecord.hex(java.net.InetAddress.getByName(local).getAddress()) :
                    ShareRecord.hex(java.net.InetAddress.getByName(fixed).getAddress()));
        }
        return speakers;
    }

    private static final String ALIAS = "BTDS/Share-v2";
    private final AtomicFile current, pending;

    ShareStore(Context context) {
        var dir = context.getNoBackupFilesDir();
        current = new AtomicFile(new File(dir, "share-v2"));
        pending = new AtomicFile(new File(dir, "share-v2.pending"));
    }

    boolean exists() { return current.getBaseFile().exists() || pending.getBaseFile().exists(); }

    private SecretKey key(boolean create) throws GeneralSecurityException, IOException {
        var store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.containsAlias(ALIAS)) return (SecretKey) store.getKey(ALIAS, null);
        if (!create) throw new GeneralSecurityException();
        var generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256).build());
        return generator.generateKey();
    }

    private static void write(AtomicFile file, byte[] content) throws IOException {
        var output = file.startWrite();
        try {
            output.write(content);
            output.getFD().sync();
            file.finishWrite(output);
        } catch (IOException failed) {
            file.failWrite(output);
            throw failed;
        }
    }

    private void recover() throws IOException {
        if (pending.getBaseFile().exists()) {
            var data = pending.readFully();
            if (data.length == 0) return;
            write(current, data);
            write(pending, new byte[0]);
        }
    }

    @Override public synchronized byte[] load() throws IOException, GeneralSecurityException {
        recover();
        if (!current.getBaseFile().exists()) return null;
        var data = current.readFully();
        if (data.length < 28) throw new IOException();
        var cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.DECRYPT_MODE, key(false), new GCMParameterSpec(128, data, 0, 12));
        return cipher.doFinal(data, 12, data.length - 12);
    }

    @Override public synchronized void commit(byte[] state, Runnable publishRevocation) throws IOException, GeneralSecurityException {
        recover();
        var cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, key(true));
        if (cipher.getIV().length != 12) throw new GeneralSecurityException();
        var data = ShareCrypto.concat(cipher.getIV(), cipher.doFinal(state));
        write(pending, data);
        publishRevocation.run();
        write(current, data);
        write(pending, new byte[0]);
    }
}
