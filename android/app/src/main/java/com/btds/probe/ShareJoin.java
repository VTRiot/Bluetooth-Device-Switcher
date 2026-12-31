package com.btds.probe;

import java.io.IOException;
import java.security.*;
import java.security.spec.ECGenParameterSpec;
import java.util.*;
import static com.btds.probe.ShareRecord.require;

final class ShareJoin implements AutoCloseable {
    interface Save { void commit(ShareCore core) throws IOException, GeneralSecurityException; }
    interface Exchange { byte[] pass(byte[] request) throws IOException; }

    private final ShareCore initial;
    private final KeyPair sign, exchange;
    private final String address, name;
    private final int kind, count;
    private final long opened;
    private final java.util.function.LongSupplier clock;
    private final boolean display;
    private final ShareHello qr;
    private final Save save;
    private final Map<String,String> speakers;
    private ShareHello offer, answer;
    private SharePairing pairing;
    private ShareCore host;
    private byte[] request, reply;
    private boolean confirmed, remote, finished, added, stored;
    final String qrText;

    ShareJoin(ShareCore current, String address, int kind, String name, String code,
              Map<String,String> speakers, Save save) throws IOException, GeneralSecurityException {
        this(current, address, kind, name, code, speakers, save, ShareJoin::now);
    }

    ShareJoin(ShareCore current, String address, int kind, String name, String code,
              Map<String,String> speakers, Save save, java.util.function.LongSupplier clock)
            throws IOException, GeneralSecurityException {
        this.clock = clock;
        this.address = address;
        this.kind = kind;
        this.name = name;
        this.speakers = speakers;
        this.save = save;
        initial = current;
        display = code == null;
        opened = clock.getAsLong();
        count = current == null ? 0 : current.group.roster.representatives.size();
        if (current == null) {
            var generator = KeyPairGenerator.getInstance("EC");
            generator.initialize(new ECGenParameterSpec("secp256r1"));
            sign = generator.generateKeyPair();
            exchange = generator.generateKeyPair();
        } else {
            sign = current.signer;
            exchange = current.agreement;
        }
        if (display) {
            qrText = Base64.getEncoder().encodeToString(hello(null, current));
            qr = ShareHello.qr(qrText);
        } else {
            qrText = null;
            qr = ShareHello.qr(code);
            request = hello(qr, current);
            offer = new ShareHello(request, qr);
        }
    }

    Object gate = new Object();
    java.util.function.Supplier<ShareCore> latest;
    boolean inheritFixed;
    volatile boolean failed;
    boolean completed() { return finished || failed; }
    boolean lostMembership() {
        if (completed() || stored) return false;
        failed = true;
        return !display && pairing != null;
    }
    String localAddress() { return address; }
    String remote() { return qr.address; }
    ShareHello sameGroup() { return !display && initial != null && qr.group.equals(initial.group.id) ? qr : null; }
    String check() { return pairing.check; }
    ShareHello other() { return display ? offer : answer; }
    boolean adds() throws IOException { return display == ShareHello.displayAdds(offer, answer); }

    private byte[] hello(ShareHello previous, ShareCore current) throws IOException, GeneralSecurityException {
        var zero = "00000000000000000000000000000000";
        return ShareHello.create(sign, exchange, current == null ? zero : current.group.id,
                current == null ? zero : current.self, count, address, kind, name, previous);
    }

    private static long now() { return System.currentTimeMillis() / 1000; }
    private void checkTime() throws IOException { require(!finished && clock.getAsLong() < opened + 300); }

    private void bind() throws IOException, GeneralSecurityException {
        pairing = new SharePairing(qr, offer, answer, exchange, display, opened);
        if (initial != null && initial.group.id.equals(other().group))
            throw new IOException("Already sharing. Synchronize before pairing.");
        if (adds() && host == null) host = initial;
        require(!adds() || host != null);
    }

    byte[] offer() throws IOException, GeneralSecurityException {
        checkTime();
        require(!display && pairing == null && sameGroup() == null);
        return ShareWire.seal(request, null, null, null);
    }

    void answer(byte[] packet, String peer) throws IOException, GeneralSecurityException {
        checkTime();
        require(!display && pairing == null && qr.address.equals(peer));
        answer = new ShareHello(ShareWire.open(packet, null, null, request), offer);
        bind();
    }

    void confirm() throws IOException {
        checkTime();
        require(!failed && pairing != null);
        pairing.confirm(true, true, clock.getAsLong());
        confirmed = true;
    }

    private void store(ShareGroup state, String id) throws IOException, GeneralSecurityException {
        var core = new ShareCore(state, id, sign, exchange);
        var values = new HashMap<>(speakers);
        if (inheritFixed) {
            for (var item : speakers.entrySet()) {
                if (!item.getValue().equals("00000000")) continue;
                var fixed = SharePeers.fixed(state, id, item.getKey());
                if (fixed != null) values.put(item.getKey(), fixed);
            }
        }
        var status = core.publish(address, kind, name, values, clock.getAsLong(), false);
        save.commit(core.replace(status));
        stored = true;
    }

    byte[] respond(byte[] packet, String peer, byte[] greeting) throws IOException, GeneralSecurityException {
        checkTime();
        require(display);
        if (packet.length > 4 && packet[4] == 0x11) {
            var data = ShareWire.open(packet, null, null, null);
            if (request != null) {
                if (!offer.address.equals(peer) || !Arrays.equals(data, request)) { close(); throw new IOException(); }
                return reply;
            }
            offer = new ShareHello(data, qr);
            require(offer.address.equals(peer));
            request = data;
            host = initial;
            if (count == 0 && offer.count == 0) {
                host = ShareCore.start(sign, exchange, address, kind, name, clock.getAsLong() - 1);
                host = host.replace(host.publish(address, kind, name, speakers, clock.getAsLong() - 1, false));
            }
            var body = hello(offer, host);
            answer = new ShareHello(body, offer);
            try { bind(); }
            catch (IOException invalid) { failed = true; throw invalid; }
            reply = ShareWire.seal(body, null, null, data);
            return reply;
        }
        require(offer != null && peer.equals(offer.address));
        var incoming = pairing.decode(packet, greeting, null);
        byte[] outgoing;
        if (failed) {
            require(incoming[0] == 0x30);
            return pairing.encode(pairing.state(0x31, 2), greeting, incoming);
        }
        if (incoming[0] == 0x32) {
            require(!adds() && confirmed && remote);
            pairing.accept(ShareGroup.read(Arrays.copyOfRange(incoming, 50, incoming.length)), this::store);
            outgoing = pairing.state(0x33, 3);
            finished = true;
        } else {
            require(incoming[0] == 0x30);
            int status = incoming[50];
            if (status == 2) { failed = true; outgoing = pairing.state(0x31, 2); }
            else if (status == 3) {
                require(added);
                outgoing = pairing.state(0x31, 3);
                finished = true;
            } else {
                if (status == 1) { remote = true; pairing.confirm(false, true, clock.getAsLong()); }
                if (adds() && confirmed && remote) {
                    outgoing = add() ? pairing.state(0x32, 0) : pairing.state(0x31, 2);
                } else outgoing = pairing.state(0x31, confirmed ? 1 : 0);
            }
        }
        return pairing.encode(outgoing, greeting, incoming);
    }

    private boolean add() {
        synchronized (gate) {
            if (added) return true;
            if (failed) return false;
            try {
                var current = latest == null ? host : latest.get();
                if (initial == null && current == null) current = host;
                require(current != null);
                var source = current;
                pairing.add(source, clock.getAsLong(), (state, id) -> save.commit(source.replace(state)));
                return added = true;
            } catch (IOException | GeneralSecurityException | IllegalStateException invalid) {
                failed = true;
                return false;
            }
        }
    }

    boolean poll(byte[] greeting, Exchange pass) throws IOException, GeneralSecurityException {
        checkTime();
        require(!display);
        byte[] outgoing;
        if (stored) outgoing = pairing.state(0x30, 3);
        else if (failed) outgoing = pairing.state(0x30, 2);
        else if (adds() && remote && confirmed)
            outgoing = add() ? pairing.state(0x32, 0) : pairing.state(0x30, 2); else outgoing = pairing.state(0x30, confirmed ? 1 : 0);
        var incoming = pairing.decode(pass.pass(pairing.encode(outgoing, greeting, null)), greeting, outgoing);
        if (incoming[0] == 0x32) {
            require(!adds() && confirmed);
            pairing.confirm(false, true, clock.getAsLong());
            pairing.accept(ShareGroup.read(Arrays.copyOfRange(incoming, 50, incoming.length)), this::store);
        } else if (incoming[0] == 0x31 && incoming[2] == 2) {
            if (stored) finished = true;
            else failed = true;
        } else if (incoming[0] == 0x33 || stored && incoming[0] == 0x31 && incoming[2] == 3) finished = true;
        else {
            require(incoming[0] == 0x31 && incoming[2] < 2);
            if (incoming[2] == 1) { remote = true; pairing.confirm(false, true, clock.getAsLong()); }
        }
        return completed();
    }

    @Override public void close() {
        finished = true;
        if (pairing != null) pairing.close();
    }
}
