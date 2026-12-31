package com.btds.probe;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collection;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Predicate;

// Only verified public records enter the projection. IDs are canonical hex.
final class ShareRoster {
    record Member(String id, String parent, String address, long joined, Long recent) {}
    record Removal(String by, String target, Set<String> keep) {}

    private final Map<String, Member> nodes = new HashMap<>();
    private final List<Removal> removals;
    private final Set<String> leaves;
    final Set<String> connected, members;
    final Map<String, String> representatives = new HashMap<>();

    ShareRoster(Collection<Member> entries, Collection<Removal> cuts, Collection<String> exits) {
        for (var member : entries)
            if (nodes.put(member.id, member) != null) throw new IllegalArgumentException();
        removals = new ArrayList<>(cuts);
        leaves = new HashSet<>(exits);
        connected = reach(e -> true);
        var counted = new ArrayList<Removal>();
        for (var r : removals)
            if (connected.contains(r.by) && connected.contains(r.target)) counted.add(r);
        members = reach(e -> counted.stream().allMatch(r -> !r.target.equals(e.parent) || r.keep.contains(e.id)));
        members.removeAll(leaves);
        for (var r : counted) members.remove(r.target);
        for (var id : members) {
            var member = nodes.get(id);
            var previous = representatives.get(member.address);
            if (previous == null || newer(member, nodes.get(previous))) representatives.put(member.address, id);
        }
    }

    // The current local address can differ from the last signed status.
    // Null means no new status is required or the unsigned counter is exhausted.
    Long nextStatus(String self, String address, long seconds, boolean changed) {
        if (!members.contains(self)) return null;
        var previous = nodes.get(self).recent;
        long floor = previous == null ? 0 : previous;
        for (var id : members) {
            var peer = nodes.get(id);
            if (!id.equals(self) && peer.address.equals(address) && peer.recent != null &&
                    (previous == null || Long.compareUnsigned(peer.recent, previous) >= 0)) {
                if (Long.compareUnsigned(peer.recent, floor) > 0) floor = peer.recent;
                changed = true;
            }
        }
        if (floor == -1L || (previous != null && !changed)) return null;
        return Long.compareUnsigned(seconds, floor + 1) > 0 ? seconds : floor + 1;
    }

    ShareRoster withStatus(String self, String address, long seconds, boolean changed) {
        var number = nextStatus(self, address, seconds, changed);
        if (number == null) return this;
        var old = nodes.get(self);
        var updated = new HashMap<>(nodes);
        updated.put(self, new Member(self, old.parent, address, old.joined, number));
        return new ShareRoster(updated.values(), removals, leaves);
    }

    ShareRoster merge(String sender, ShareRoster incoming) {
        if (!standing(incoming, sender).equals("member")) return this;
        var merged = new HashMap<>(nodes);
        for (var entry : incoming.nodes.values()) {
            var old = merged.get(entry.id);
            if (old == null || (entry.recent != null && (old.recent == null ||
                    Long.compareUnsigned(entry.recent, old.recent) > 0))) merged.put(entry.id, entry);
        }
        var cuts = new ArrayList<>(removals);
        cuts.addAll(incoming.removals);
        var exits = new HashSet<>(leaves);
        exits.addAll(incoming.leaves);
        return new ShareRoster(merged.values(), cuts, exits);
    }

    ShareRoster addMember(String parent, String id, String address, long joined) {
        if (!members.contains(parent) || nodes.containsKey(id)) throw new IllegalStateException();
        var added = new ArrayList<>(nodes.values());
        added.add(new Member(id, parent, address, joined, null));
        return new ShareRoster(added, removals, leaves);
    }

    Member find(String id) { return nodes.get(id); }

    private Set<String> reach(Predicate<Member> allowed) {
        var visited = new HashSet<String>();
        var queue = new ArrayDeque<String>();
        for (var e : nodes.values()) if (e.parent == null) queue.add(e.id);
        while (!queue.isEmpty()) {
            var id = queue.remove();
            if (!visited.add(id)) continue;
            for (var child : nodes.values())
                if (id.equals(child.parent) && allowed.test(child)) queue.add(child.id);
        }
        return visited;
    }

    private static boolean newer(Member a, Member b) {
        if ((a.recent != null) != (b.recent != null)) return a.recent != null;
        long x = a.recent == null ? a.joined : a.recent;
        long y = b.recent == null ? b.joined : b.recent;
        int order = Long.compareUnsigned(x, y);
        return order > 0 || (order == 0 && a.id.compareTo(b.id) > 0);
    }

    String standing(ShareRoster other, String id) {
        var joined = new ArrayList<>(nodes.values());
        var seen = new HashSet<String>();
        var cursor = id;
        while (!nodes.containsKey(cursor)) {
            var item = other.nodes.get(cursor);
            if (!seen.add(cursor) || item == null || item.parent == null) return "unknown";
            joined.add(item);
            cursor = item.parent;
        }
        var trial = new ShareRoster(joined, removals, leaves);
        return trial.members.contains(id) ? "member" : trial.connected.contains(id) ? "out" : "unknown";
    }
}
