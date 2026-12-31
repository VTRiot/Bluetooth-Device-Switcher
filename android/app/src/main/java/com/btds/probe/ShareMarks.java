package com.btds.probe;

import java.io.IOException;
import java.net.InetAddress;
import java.security.GeneralSecurityException;
import java.util.*;

final class ShareMarks {
    private final Map<String, Set<String>> reasons = new HashMap<>();

    ShareMarks(Collection<String> stored) throws IOException {
        for (var row : stored) {
            var fields = row.split("\\|");
            ShareRecord.require(fields.length == 3);
            add(fields[0], fields[1] + "|" + fields[2]);
        }
    }

    private void add(String key, String reason) {
        reasons.computeIfAbsent(key, ignored -> new HashSet<>()).add(reason);
    }

    Set<String> blocked() {
        var result = new HashSet<String>();
        reasons.forEach((key, values) -> { if (!values.isEmpty()) result.add(key); });
        return result;
    }

    Set<String> rows() {
        var result = new HashSet<String>();
        reasons.forEach((key, values) -> values.forEach(reason -> result.add(key + "|" + reason)));
        return result;
    }

    ShareMarks apply(ShareGroup before, ShareGroup after, String self, PeerLink.Config manual)
            throws IOException, GeneralSecurityException {
        var result = new ShareMarks(rows());
        if (manual == null) return result;
        var lost = new HashSet<String>();
        for (var record : after.records)
            if (record.kind == 3 && record.id.equals(self)) lost.add(record.author);
        if (!lost.isEmpty()) {
            for (var set : result.reasons.values())
                set.removeIf(reason -> lost.contains(reason.split("\\|")[0]));
        }
        for (var record : after.records)
            if (record.kind == 3 && !lost.contains(record.author) &&
                    before.records.stream().noneMatch(old -> Arrays.equals(old.hash, record.hash)))
                result.block(manual, record.address, record);
        for (var id : before.roster.members) {
            if (self.equals(id) || !after.roster.members.contains(id)) continue;
            var address = before.roster.find(id).address();
            if (!address.equals(after.roster.find(id).address()) && !after.roster.representatives.containsKey(address))
                result.block(manual, address, after.status.get(id));
        }
        return result;
    }

    private void block(PeerLink.Config manual, String address, ShareRecord record)
            throws IOException, GeneralSecurityException {
        var ip = InetAddress.getByAddress(ShareCore.bytes(address)).getHostAddress();
        var key = manual.peers.get(ip);
        if (key != null) add(SharePeers.mark(ip, key), record.author + "|" + ShareRecord.hex(record.hash));
    }
}
