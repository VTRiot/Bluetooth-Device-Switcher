package com.btds.probe;

import java.io.*;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.security.spec.PKCS8EncodedKeySpec;
import java.util.*;
import java.util.function.Consumer;

import static com.btds.probe.ShareRecord.require;

final class ShareSession {
    interface Storage {
        byte[] load() throws IOException, GeneralSecurityException;
        void commit(byte[] state, Runnable publishRevocation) throws IOException, GeneralSecurityException;
    }

    private final Storage store;
    boolean autoSync;
    private PeerLink.Config manual;
    private final Consumer<Set<String>> writeMarks;
    private ShareMarks marks;
    private ShareCore core;
    private ShareCore pending;
    private ShareGroup receipt;
    private long expires;
    private static final long RETENTION = 30L * 86400;
    private volatile SharePeers peers;
    private volatile boolean overflow;
    private static final String CAPACITY = "overflow";

    ShareSession(Storage store, PeerLink.Config manual, Collection<String> marks, Consumer<Set<String>> writeMarks, boolean autoSync)
            throws IOException, GeneralSecurityException {
        this.store = store;
        this.autoSync = autoSync;
        this.manual = manual;
        this.writeMarks = writeMarks;
        var rows = new HashSet<>(marks);
        var journal = rows.stream().filter(row -> row.startsWith("pending:")).findFirst().orElse(null);
        rows.remove(journal);
        overflow = rows.remove(CAPACITY);
        this.marks = new ShareMarks(rows);
        peers = new SharePeers(null, manual, this.marks.blocked());
        var data = store.load();
        if (data == null || data.length == 0) return;
        try {
            var reader = new DataInputStream(new ByteArrayInputStream(data));
            int pendingLength = reader.readInt();
            require(pendingLength >= 0 && pendingLength <= reader.available());
            if (pendingLength != 0) {
                var bytes = ShareRecord.take(reader, pendingLength);
                try (var old = new DataInputStream(new ByteArrayInputStream(bytes))) {
                    pending = decode(ShareRecord.take(old, old.readInt()));
                    receipt = ShareGroup.read(ShareRecord.take(old, old.available()), true);
                    for (var record : receipt.records)
                        if (record.kind == 4 && record.id.equals(pending.self)) expires = record.number + RETENTION;
                } finally { Arrays.fill(bytes, (byte)0); }
            }
            if (reader.available() == 0) return;
            core = decode(ShareRecord.take(reader, reader.available()));
            boolean tooLarge = overflow || core.group.pack(true).length > ShareWire.MAX_GROUP;
            peers = new SharePeers(tooLarge ? null : core, manual, this.marks.blocked());
            if (tooLarge) notices.add("overflow");
            if (journal != null) {
                var restored = ShareGroup.read(Base64.getDecoder().decode(journal.substring(8)), true);
                require(restored.id.equals(core.group.id));
                apply(core, restored);
                writeMarks.accept(storedMarks());
            }
        } finally { Arrays.fill(data, (byte)0); }
    }

    private static ShareCore decode(byte[] data) throws IOException, GeneralSecurityException {
        try {
            var reader = new DataInputStream(new ByteArrayInputStream(data));
            var self = ShareRecord.hex(ShareRecord.take(reader, 16));
            var signing = ShareRecord.take(reader, reader.readUnsignedShort());
            var exchange = ShareRecord.take(reader, reader.readUnsignedShort());
            try {
                var group = ShareGroup.read(ShareRecord.take(reader, reader.available()), true);
                require(group.joined.containsKey(self));
                var own = group.joined.get(self);
                return new ShareCore(group, self, pair(own.signing, signing), pair(own.exchange, exchange));
            } finally {
                Arrays.fill(signing, (byte)0);
                Arrays.fill(exchange, (byte)0);
            }
        } finally { Arrays.fill(data, (byte)0); }
    }

    private static KeyPair pair(byte[] point, byte[] privateKey) throws GeneralSecurityException {
        var factory = KeyFactory.getInstance("EC");
        return new KeyPair(ShareCrypto.publicKey(point), factory.generatePrivate(new PKCS8EncodedKeySpec(privateKey)));
    }

    synchronized void updateManual(PeerLink.Config updated) throws IOException, GeneralSecurityException {
        var next = new SharePeers(overflow ? null : core, updated, marks.blocked());
        manual = updated;
        peers = next;
    }

    SharePeers latest() { return peers; }
    synchronized ShareCore snapshot() { return core; }

    synchronized void install(ShareCore next) throws IOException, GeneralSecurityException {
        save(next, marks);
        if (autoSync) trigger();
    }

    synchronized ShareGroup apply(ShareCore expected, ShareGroup state) throws IOException, GeneralSecurityException {
        require(core != null && core.self.equals(expected.self) && core.group.id.equals(state.id));
        if (expected != core) state = core.group.accept(core.self, state);
        if (Arrays.equals(state.pack(true), core.group.pack(true))) return state;
        var nextMarks = marks.apply(core.group, state, core.self, manual);
        var next = state.roster.members.contains(core.self) ? core.replace(state) : null;
        var own = core.group.status.get(core.self);
        if (next != null && own != null) {
            var updated = next.publish(own.address, own.device, own.name, own.speakers, clock.getAsLong(), false);
            if (updated != state) next = core.replace(updated);
        }
        var before = core.group;
        var notes = SharePeers.notices(core.group, state, core.self);
        save(next, nextMarks);
        if (next == null) lostMembership();
        for (var note : notes) notices.add(note.kind());
        details.addAll(notes);
        if (next != null) correctFixed(before, state, next.self);
        if (next != null && autoSync) trigger();
        return next == null ? state : next.group;
    }

    private interface Write { void run() throws IOException, GeneralSecurityException; }
    private Write retry;

    synchronized boolean needsSave() { return retry != null; }

    synchronized void retrySave() throws IOException, GeneralSecurityException {
        if (retry != null) retry.run();
    }

    private void save(ShareCore next, ShareMarks nextMarks) throws IOException, GeneralSecurityException {
        require(retry == null);
        var union = marks.rows();
        union.addAll(nextMarks.rows());
        // Keep only previously published peers still present at the same address.
        // A new member is usable only once the replacement is durable.
        var blocked = new ShareMarks(union).blocked();
        boolean continuing = !overflow && core != null && next != null && core.self.equals(next.self)
                && core.group.id.equals(next.group.id) && next.group.pack(true).length <= ShareWire.MAX_GROUP;
        peers = new SharePeers(continuing ? next : null, manual, blocked, peers);
        // Keep the signed revocation beside the marks until the protected replacement is durable.
        if (core != null && next != null && core.group.id.equals(next.group.id) &&
                !next.group.roster.members.containsAll(core.group.roster.members))
            union.add("pending:" + Base64.getEncoder().encodeToString(next.group.pack(true)));
        retry = () -> {
            try { writeState(next, nextMarks, union); }
            catch (IOException | GeneralSecurityException | RuntimeException failure) {
                peers = new SharePeers(null, manual, blocked);
                throw failure;
            }
        };
        retry.run();
    }

    private void writeState(ShareCore next, ShareMarks nextMarks, Set<String> union)
            throws IOException, GeneralSecurityException {
        boolean tooLarge = next != null && (overflow || next.group.pack(true).length > ShareWire.MAX_GROUP);
        if (tooLarge) union.add(CAPACITY);
        var target = new SharePeers(tooLarge ? null : next, manual, nextMarks.blocked());
        if (tooLarge) notices.add("overflow");
        var current = next == null ? new byte[0] : next.bytesForStore();
        var old = new byte[0];
        if (pending != null) {
            var bytes = pending.bytesForStore();
            try {
                old = ShareCrypto.concat(java.nio.ByteBuffer.allocate(4).putInt(bytes.length).array(), bytes, receipt.pack(true));
            } finally { Arrays.fill(bytes, (byte)0); }
        }
        var data = ShareCrypto.concat(java.nio.ByteBuffer.allocate(4).putInt(old.length).array(), old, current);
        Arrays.fill(old, (byte)0);
        Arrays.fill(current, (byte)0);
        try {
            writeMarks.accept(union);
            store.commit(data, () -> { core = next; marks = nextMarks; });
            overflow = tooLarge;
            writeMarks.accept(storedMarks());
            peers = target;
            retry = null;
        } finally { Arrays.fill(data, (byte)0); }
    }

    private Set<String> storedMarks() {
        var rows = marks.rows();
        if (overflow) rows.add(CAPACITY);
        return rows;
    }

    private ShareSync forSync(ShareCore current) throws IOException {
        require(!overflow);
        return new ShareSync(current, () -> {
            synchronized (this) {
                if (core != current) return;
                overflow = true;
                try { peers = new SharePeers(null, manual, marks.blocked()); }
                catch (IOException | GeneralSecurityException error) { throw new IllegalStateException(error); }
                notices.add(CAPACITY);
                writeMarks.accept(storedMarks());
            }
        });
    }

    synchronized void leave(long now) throws IOException, GeneralSecurityException {
        require(core != null);
        lostMembership();
        pending = core;
        receipt = core.leave(now);
        expires = now + RETENTION;
        save(null, marks);
        notices.add("left");
        if (autoSync) trigger();
    }

    private synchronized void clearReceipt() throws IOException, GeneralSecurityException {
        pending = null;
        receipt = null;
        save(core, marks);
    }

    PeerLink.Config configuration() throws IOException {
        var current = snapshot();
        if (current == null) return manual == null ? null : latest().config(manual.local, this::latest, peer -> null);
        var ip = java.net.InetAddress.getByAddress(ShareCore.bytes(current.group.roster.find(current.self).address()));
        return latest().config(ip.getHostAddress(), this::latest, peer -> sync(peer) ? latest() : null);
    }

    private final Map<String, Object> attempts = new HashMap<>();
    Consumer<Runnable> dispatch = action -> new Thread(action, "BTDS share sync").start();
    interface Transfer { byte[] send(String from, String peer, byte[] packet) throws IOException; }
    Transfer transfer;
    interface Delay { void sleep(long ms) throws InterruptedException; }
    Delay delay = Thread::sleep;
    PeerLink.Dial dial;

    void trigger() throws IOException {
        try { retrySave(); }
        catch (IOException | GeneralSecurityException | IllegalStateException | SecurityException failed) {
            synchronized (this) { if (!notices.contains("save-failed")) notices.add("save-failed"); }
            return;
        }
        var current = snapshot();
        if (pending != null) {
            if (expires <= clock.getAsLong()) {
                try { clearReceipt(); } catch (GeneralSecurityException invalid) { throw new IOException(); }
            } else queue(pending);
        }
        if (current != null && current.group.pack(true).length <= ShareWire.MAX_GROUP) queue(current);
    }

    int syncPort = 47683;

    private void queue(ShareCore current) throws IOException {
        for (var id : current.group.roster.members) {
            if (id.equals(current.self)) continue;
            // Several members may share an address. Keep their retries independent.
            var ip = java.net.InetAddress.getByAddress(ShareCore.bytes(current.group.roster.find(id).address())).getHostAddress();
            var slot = current.self + id;
            var ticket = new Object();
            synchronized (attempts) { attempts.put(slot, ticket); }
            dispatch.accept(() -> sendAttempt(current, id, ip, slot, ticket));
        }
    }

    private void sendAttempt(ShareCore source, String remote, String ip, String slot, Object ticket) {
        try {
            for (long wait : new long[]{0, 60000, 540000}) {
                if (wait != 0) delay.sleep(wait);
                synchronized (attempts) { if (attempts.get(slot) != ticket) return; }
                if (sync(ip, source, remote)) return;
            }
        } catch (InterruptedException stopped) { Thread.currentThread().interrupt(); }
        finally { synchronized (attempts) { attempts.remove(slot, ticket); } }
    }

    private boolean sync(String peer) {
        var current = snapshot();
        if (current == null) return false;
        try {
            var address = ShareRecord.hex(java.net.InetAddress.getByName(peer).getAddress());
            boolean success = false;
            for (var id : current.group.roster.members)
                if (!id.equals(current.self) && current.group.roster.find(id).address().equals(address))
                    success |= sync(peer, current, id);
            return success;
        } catch (IOException failed) { return false; }
    }

    private boolean sync(String peer, ShareCore current, String remote) {
        if (needsSave() || overflow) return false;
        ShareGroup outgoing;
        synchronized (this) {
            if (current != core && current != pending) return true;
            if (current == pending && clock.getAsLong() >= expires) {
                try { clearReceipt(); } catch (IOException | GeneralSecurityException failed) { return false; }
                return true;
            }
            outgoing = current == pending ? receipt : null;
        }
        if (current == null) return false;
        try {
            var roster = current.group.roster;
            if (remote.equals(current.self) || !roster.members.contains(remote)) return false;
            if (transfer != null) {
                var challenge = "0".repeat(32).getBytes(StandardCharsets.US_ASCII);
                var response = forSync(current).sendPacket(challenge, remote, outgoing,
                        packet -> transfer.send(roster.find(current.self).address(), peer, packet));
                finishExchange(current, response, outgoing, remote);
                return true;
            }
            var local = java.net.InetAddress.getByAddress(ShareCore.bytes(roster.find(current.self).address()));
            try (var socket = PeerLink.open(dial, local, peer, syncPort)) {
                var greeting = PeerLink.shareGreeting(socket);
                var state = forSync(current).send(socket.getInputStream(), socket.getOutputStream(), greeting, remote, outgoing);
                finishExchange(current, state, outgoing, remote);
                return true;
            }
        } catch (IOException | GeneralSecurityException failed) { return false; }
    }


    static PeerLink.Config pinTable(PeerLink.Config opened, java.util.function.Supplier<SharePeers> latest, String speaker) {
        return latest.get().config(opened.local, latest, peer -> null).select(speaker);
    }

    static boolean verifyFixed(ShareSession session, PeerLink.Config config, String endpoint,
                               java.util.function.BiFunction<String,String,String> send) throws IOException {
        var target = Multipoint.LOCAL.equals(endpoint) ? config.local : endpoint;
        var command = "PIN_VERIFY_" + target.replace('.', '_');
        var requests = new ArrayList<java.util.concurrent.CompletableFuture<String>>();
        for (var peer : config.peers.keySet())
            requests.add(java.util.concurrent.CompletableFuture.supplyAsync(() -> send.apply(peer, command)));
        java.util.concurrent.CompletableFuture.allOf(requests.toArray(new java.util.concurrent.CompletableFuture<?>[0])).join();
        if (requests.stream().allMatch(result -> "PIN_READY".equals(result.join()))) return true;
        if (session != null) {
            synchronized (session) { session.notices.add("fixed"); }
            if (session.autoSync) session.trigger();
        }
        return false;
    }

    static Multipoint.Plan chooseSource(ShareSession session, Map<String,String> states, String endpoint) {
        var plan = Multipoint.plan(states, endpoint);
        if (session != null && !plan.ready() && states.containsValue("NO_REPLY"))
            synchronized (session) { session.notices.add("offline"); }
        return plan;
    }

    private final List<SharePeers.Notice> details = new ArrayList<>();

    synchronized List<SharePeers.Notice> readNoticeDetails() {
        var result = List.copyOf(details);
        details.clear();
        return result;
    }

    synchronized List<String> readNotices() {
        var result = List.copyOf(notices);
        notices.clear();
        return result;
    }

    void openList() throws IOException { if (autoSync) trigger(); }

    void speakerRequested(String peer, String speaker) {
        var current = snapshot();
        if (current == null) return;
        var own = current.group.status.get(current.self);
        if (own != null && own.speakers.containsKey(speaker)) return;
        if (autoSync && !latest().keys(peer).isEmpty()) dispatch.accept(() -> sync(peer));
    }

    java.util.function.LongSupplier clock = () -> System.currentTimeMillis() / 1000;
    final List<String> notices = new ArrayList<>();
    synchronized ShareGroup receipt() { return receipt; }

    synchronized void cancelJoin() {
        if (joining != null) joining.close();
        joining = null;
    }

    synchronized byte[] handle(byte[] packet, String remote, byte[] challenge) throws IOException, GeneralSecurityException {
        if (packet[4] == 0x20) {
            var current = snapshot();
            require(current != null);
            var output = new ByteArrayOutputStream();
            forSync(current).receivePacket(output, challenge, remote, state -> apply(current, state), packet);
            return output.toByteArray();
        }
        synchronized (this) {
            require(joining != null);
            return joining.respond(packet, remote, challenge);
        }
    }

    String exchange(String peer, byte[] greeting, ShareJoin.Exchange send) throws IOException, GeneralSecurityException {
        var current = snapshot();
        if (current == null) current = pending;
        require(current != null && !needsSave());
        var outgoing = current == pending ? receipt : null;
        var state = forSync(current).sendPacket(greeting, peer, outgoing, send);
        return finishExchange(current, state, outgoing, peer);
    }

    private synchronized String finishExchange(ShareCore current, ShareGroup state, ShareGroup outgoing, String sender)
            throws IOException, GeneralSecurityException {
        if (outgoing != null) {
            require(state.records.stream().anyMatch(r -> r.kind == 4 && r.id.equals(current.self)));
            synchronized (this) { if (pending == current) clearReceipt(); }
            return "LEAVE_ACK";
        }
        require(core != null && core.self.equals(current.self) && core.group.id.equals(state.id));
        if (current != core && sender != null) {
            require(core.group.roster.members.contains(sender));
            state = core.group.accept(sender, state);
        }
        apply(core, state);
        return state.roster.members.contains(current.self) ? "member" : "out";
    }

    java.util.function.BiConsumer<String,String> storeFixed;

    private void correctFixed(ShareGroup before, ShareGroup after, String self)
            throws IOException, GeneralSecurityException {
        if (storeFixed == null || !after.status.containsKey(self)) return;
        var own = after.status.get(self);
        var speakers = new HashMap<>(own.speakers);
        boolean changed = false;
        for (var item : own.speakers.entrySet()) {
            var id = before.roster.representatives.get(item.getValue());
            if (id == null || id.equals(self) || after.roster.representatives.containsKey(item.getValue())) continue;
            var next = after.roster.members.contains(id) ? after.roster.find(id).address() : "00000000";
            var ip = java.net.InetAddress.getByAddress(ShareCore.bytes(item.getValue())).getHostAddress();
            if (next.equals("00000000") && !peers.keys(ip).isEmpty()) continue;
            speakers.put(item.getKey(), next);
            storeFixed.accept(item.getKey(), next);
            changed = true;
        }
        if (changed) publish(own.address, own.device, own.name, speakers, clock.getAsLong(), true);
    }

    void copyFixed(Map<String,String> speakers, java.util.function.BiConsumer<String,String> persist)
            throws IOException, GeneralSecurityException {
        var current = snapshot();
        if (current == null) return;
        boolean changed = false;
        for (var id : speakers.keySet()) {
            if (!speakers.get(id).equals("00000000")) continue;
            var value = SharePeers.fixed(current.group, current.self, id);
            if (value == null) continue;
            persist.accept(id, value);
            speakers.put(id, value);
            changed = true;
        }
        if (changed) {
            var own = current.group.status.get(current.self);
            publish(own.address, own.device, own.name, speakers, clock.getAsLong(), true);
        }
    }

    private ShareJoin joining;

    synchronized ShareJoin beginJoin(String address, int kind, String label, String code, Map<String,String> speakers)
            throws IOException, GeneralSecurityException {
        require(!overflow);
        if (joining != null) joining.close();
        if (autoSync) trigger();
        var initial = core;
        joining = new ShareJoin(core, address, kind, label, code, speakers, next -> {
            synchronized (this) {
                require(!overflow && (initial == null ? core == null :
                        core != null && core.self.equals(initial.self) && core.group.id.equals(initial.group.id)));
                if (core == null || !core.self.equals(next.self)) {
                    require(core == null || core.group.roster.representatives.size() == 1);
                    install(next);
                    if (!next.self.equals(next.group.id)) {
                        notices.add("joined");
                        if (storeFixed != null)
                            next.group.status.get(next.self).speakers.forEach((id, value) -> {
                                if (!value.equals(speakers.get(id))) storeFixed.accept(id, value);
                            });
                    }
                } else {
                    int before = notices.size();
                    int count = details.size();
                    apply(core, next.group);
                    details.subList(count, details.size()).clear();
                    while (notices.size() > before) notices.remove(notices.size() - 1);
                }
            }
        }, clock);
        joining.gate = this;
        joining.latest = this::snapshot;
        joining.inheritFixed = storeFixed != null;
        return joining;
    }

    private void lostMembership() {
        var operation = joining;
        if (operation == null || !operation.lostMembership()) return;
        // The reader normally stops polling on failure. Deliver its final refusal outside the session lock.
        dispatch.accept(() -> {
            synchronized (this) {
                if (joining != operation) return;
            }
            try {
                var local = java.net.InetAddress.getByAddress(ShareCore.bytes(operation.localAddress())).getHostAddress();
                exchangeJoin(operation, local, false);
            } catch (IOException | GeneralSecurityException unavailable) {
                // The local failure remains final even when the other device is unavailable.
            }
        });
    }

    boolean exchangeJoin(String localAddress, boolean first) throws IOException, GeneralSecurityException {
        return exchangeJoin(joining, localAddress, first);
    }

    private boolean exchangeJoin(ShareJoin operation, String localAddress, boolean first)
            throws IOException, GeneralSecurityException {
        require(operation != null);
        var remote = java.net.InetAddress.getByAddress(ShareCore.bytes(operation.remote()));
        try (var socket = PeerLink.open(dial, java.net.InetAddress.getByName(localAddress), remote.getHostAddress(), 47683)) {
            var greeting = PeerLink.shareGreeting(socket);
            ShareJoin.Exchange send = data -> {
                socket.getOutputStream().write(data);
                return ShareWire.read(socket.getInputStream());
            };
            if (first && operation.sameGroup() != null) return scan(operation, greeting, send);
            if (!first) return operation.poll(greeting, send);
            operation.answer(send.pass(operation.offer()), operation.remote());
            return false;
        }
    }

    boolean scan(ShareJoin operation, byte[] greeting, ShareJoin.Exchange send) throws IOException, GeneralSecurityException {
        var current = snapshot();
        var qr = operation.sameGroup();
        require(qr != null && operation == joining && current != null);
        var state = forSync(current).scan(qr, greeting, send);
        synchronized (this) {
            require(operation == joining && current == core);
            cancelJoin();
            boolean outHere = !state.roster.members.contains(current.self);
            boolean outThere = current.group.joined.containsKey(qr.id) && !current.group.roster.members.contains(qr.id);
            if (outHere && outThere) notices.add("mutual-out");
            else if (outThere) notices.add("peer-out");
            else if (finishExchange(current, state, null, qr.id).equals("member")) notices.add("same-group");
            return true;
        }
    }

    void receive(String address, Socket socket, String greeting) throws IOException {
        try {
            var packet = ShareWire.read(socket.getInputStream());
            var remote = ShareRecord.hex(java.net.InetAddress.getByName(PeerLink.tailAddress(address)).getAddress());
            var challenge = greeting.getBytes(StandardCharsets.US_ASCII);
            socket.getOutputStream().write(handle(packet, remote, challenge));
        } catch (GeneralSecurityException invalid) { throw new IOException(); }
    }

    synchronized boolean changeAddress(String address) throws IOException, GeneralSecurityException {
        if (core == null || retry != null) return false;
        var next = ShareRecord.hex(java.net.InetAddress.getByName(PeerLink.tailAddress(address)).getAddress());
        var own = core.group.status.getOrDefault(core.self, core.group.joined.get(core.self));
        if (own.address.equals(next)) return false;
        var speakers = new HashMap<>(own.speakers);
        speakers.replaceAll((id, value) -> value.equals(own.address) ? next : value);
        publish(next, own.device, own.name, speakers, clock.getAsLong(), true);
        return true;
    }

    void remove(String address, long now) throws IOException, GeneralSecurityException {
        var current = snapshot();
        apply(current, current.remove(address, now));
    }

    void publish(String address, int device, String label, Map<String, String> speakers, long seconds, boolean changed)
            throws IOException, GeneralSecurityException {
        var current = snapshot();
        var state = current.publish(address, device, label, speakers, seconds, changed);
        if (state != current.group) apply(current, state);
    }
}
