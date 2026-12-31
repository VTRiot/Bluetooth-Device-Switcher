package com.btds.probe;

import java.io.IOException;
import java.security.GeneralSecurityException;
import java.security.KeyPair;
import java.security.SecureRandom;
import java.util.Arrays;

import static com.btds.probe.ShareRecord.require;

final class SharePairing implements AutoCloseable {
    interface Save { void commit(ShareGroup group, String id) throws IOException, GeneralSecurityException; }

    private final ShareHello guest, host;
    private final boolean displayAdds;
    private final byte[] transcript, key;
    private final long deadline;
    private boolean local, remote, cancelled;
    private ShareGroup saved;
    final String check;

    SharePairing(ShareHello qr, ShareHello offer, ShareHello accept, KeyPair agreement, boolean isDisplay, long opened)
            throws IOException, GeneralSecurityException {
        displayAdds = ShareHello.displayAdds(offer, accept);
        host = displayAdds ? accept : offer;
        guest = displayAdds ? offer : accept;
        var signed = ShareHello.transcript(qr, offer, accept);
        check = ShareHello.display(signed);
        transcript = ShareCrypto.hash(signed);
        deadline = opened + 300;
        var ikm = ShareCrypto.agreement(agreement.getPrivate(), isDisplay ? offer.exchange : accept.exchange);
        try { key = ShareCrypto.add(ikm, transcript); }
        finally { Arrays.fill(ikm, (byte)0); }
    }

    void confirm(boolean mine, boolean accepted, long now) throws IOException {
        if (!accepted || now >= deadline) cancelled = true;
        require(!cancelled);
        if (mine) local = true;
        else remote = true;
    }

    byte[] encode(byte[] body, byte[] greeting, byte[] request) throws IOException, GeneralSecurityException {
        require(!cancelled);
        return ShareWire.seal(body, key, greeting, request);
    }

    byte[] decode(byte[] packet, byte[] greeting, byte[] request) throws IOException, GeneralSecurityException {
        require(!cancelled);
        var data = ShareWire.open(packet, key, greeting, request);
        if (data[0] == 0x30 || data[0] == 0x32)
            require(Arrays.equals(Arrays.copyOfRange(data, 2, 34), transcript));
        return data;
    }

    byte[] state(int tag, int status) throws IOException {
        var nonce = new byte[16];
        new SecureRandom().nextBytes(nonce);
        if (tag == 0x30) return ShareCrypto.concat(new byte[]{0x30, 2}, transcript, nonce, new byte[]{(byte)status});
        if (tag == 0x32 && saved != null)
            return ShareCrypto.concat(new byte[]{0x32, 2}, transcript, nonce, saved.pack());
        require(tag == 0x31 || tag == 0x33);
        return new byte[]{(byte)tag, 2, (byte)status};
    }

    ShareGroup add(ShareCore core, long seconds, Save commit) throws IOException, GeneralSecurityException {
        require(local && remote && !cancelled && core.group.id.equals(host.group) && core.self.equals(host.id)
                && core.group.roster.members.contains(core.self));
        int count = core.group.roster.representatives.size();
        require(displayAdds ? count >= guest.count : count > guest.count);
        var own = core.group.joined.get(core.self);
        require(Arrays.equals(own.signing, host.signing) && Arrays.equals(own.exchange, host.exchange));
        if (saved != null) return saved;
        var state = core.add(guest.signing, guest.exchange, guest.address, guest.device, guest.name, seconds);
        commit.commit(state, core.self);
        saved = state;
        return state;
    }

    String accept(ShareGroup group, Save commit) throws IOException, GeneralSecurityException {
        require(local && remote && !cancelled && group.id.equals(host.group) && group.roster.members.contains(host.id));
        var joined = group.joined.values().stream().filter(r -> host.id.equals(r.author) && r.address.equals(guest.address)
                && Arrays.equals(r.signing, guest.signing) && Arrays.equals(r.exchange, guest.exchange)
                && r.name.equals(guest.name) && r.device == guest.device).findFirst().orElseThrow(IOException::new);
        require(group.roster.members.contains(joined.id));
        if (saved == null) commit.commit(group, joined.id);
        saved = group;
        return joined.id;
    }

    @Override public void close() {
        cancelled = true;
        Arrays.fill(key, (byte)0);
    }
}
