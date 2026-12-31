using System;
using System.Collections.Generic;
using System.Linq;

namespace Btds
{
    // Only verified public records enter the projection. IDs are canonical hex.
    internal sealed class ShareMember
    {
        internal readonly string Id, Parent, Address;
        internal readonly ulong Joined;
        internal readonly ulong? Recent;

        internal ShareMember(string id, string parent, string address, ulong joined, ulong? recent)
        {
            Id = id;
            Parent = parent;
            Address = address;
            Joined = joined;
            Recent = recent;
        }
    }

    internal sealed class ShareRemoval
    {
        internal readonly string By, Target;
        internal readonly HashSet<string> Keep;
        internal ShareRemoval(string by, string target, IEnumerable<string> keep)
        {
            By = by;
            Target = target;
            Keep = new HashSet<string>(keep);
        }
    }

    internal sealed class ShareRoster
    {
        private readonly Dictionary<string, ShareMember> nodes;
        private readonly List<ShareRemoval> removals;
        private readonly HashSet<string> leaves;
        internal readonly HashSet<string> Connected, Members;
        internal readonly Dictionary<string, string> Representatives = new Dictionary<string, string>();

        internal ShareRoster(IEnumerable<ShareMember> entries, IEnumerable<ShareRemoval> cuts, IEnumerable<string> exits)
        {
            nodes = entries.ToDictionary(e => e.Id);
            removals = cuts.ToList();
            leaves = new HashSet<string>(exits);
            Connected = Reach(e => true);
            var counted = removals.Where(r => Connected.Contains(r.By) && Connected.Contains(r.Target)).ToList();
            var reachable = Reach(e => counted.All(r => r.Target != e.Parent || r.Keep.Contains(e.Id)));
            Members = new HashSet<string>(reachable.Where(id => !leaves.Contains(id) && counted.All(r => r.Target != id)));
            foreach (var id in Members)
            {
                var member = nodes[id];
                string previous;
                if (!Representatives.TryGetValue(member.Address, out previous) || Newer(member, nodes[previous]))
                    Representatives[member.Address] = id;
            }
        }

        // Use the current local address even when the last signed status has an old address.
        // A null result means the existing status remains current or the counter is exhausted.
        internal ulong? NextStatus(string self, string address, ulong seconds, bool changed)
        {
            if (!Members.Contains(self)) return null;
            var previous = nodes[self].Recent;
            ulong floor = previous ?? 0;
            foreach (var id in Members)
            {
                var peer = nodes[id];
                if (id != self && peer.Address == address && peer.Recent.HasValue &&
                    (!previous.HasValue || peer.Recent.Value >= previous.Value))
                {
                    floor = Math.Max(floor, peer.Recent.Value);
                    changed = true;
                }
            }
            if (floor == ulong.MaxValue || (previous.HasValue && !changed)) return null;
            return Math.Max(seconds, floor + 1);
        }

        internal ShareRoster WithStatus(string self, string address, ulong seconds, bool changed)
        {
            var number = NextStatus(self, address, seconds, changed);
            if (!number.HasValue) return this;
            var old = nodes[self];
            var updated = new ShareMember(self, old.Parent, address, old.Joined, number);
            return new ShareRoster(nodes.Values.Where(e => e.Id != self).Concat(new[] { updated }), removals, leaves);
        }

        internal ShareRoster Merge(string sender, ShareRoster incoming)
        {
            if (Standing(incoming, sender) != "member") return this;
            var merged = new Dictionary<string, ShareMember>(nodes);
            foreach (var entry in incoming.nodes.Values)
            {
                ShareMember old;
                if (!merged.TryGetValue(entry.Id, out old) || entry.Recent > (old.Recent ?? 0) ||
                    (!old.Recent.HasValue && entry.Recent.HasValue))
                    merged[entry.Id] = entry;
            }
            return new ShareRoster(merged.Values, removals.Concat(incoming.removals), leaves.Union(incoming.leaves));
        }

        internal ShareRoster AddMember(string parent, string id, string address, ulong joined)
        {
            if (!Members.Contains(parent) || nodes.ContainsKey(id)) throw new InvalidOperationException();
            var member = new ShareMember(id, parent, address, joined, null);
            return new ShareRoster(nodes.Values.Concat(new[] { member }), removals, leaves);
        }

        internal ShareMember Find(string id) { return nodes[id]; }

        private HashSet<string> Reach(Func<ShareMember, bool> allowed)
        {
            var visited = new HashSet<string>();
            var queue = new Queue<string>(nodes.Values.Where(e => e.Parent == null).Select(e => e.Id));
            while (queue.Count != 0)
            {
                var id = queue.Dequeue();
                if (!visited.Add(id)) continue;
                foreach (var child in nodes.Values)
                    if (child.Parent == id && allowed(child)) queue.Enqueue(child.Id);
            }
            return visited;
        }

        private static bool Newer(ShareMember a, ShareMember b)
        {
            if (a.Recent.HasValue != b.Recent.HasValue) return a.Recent.HasValue;
            var x = a.Recent ?? a.Joined;
            var y = b.Recent ?? b.Joined;
            return x > y || (x == y && string.CompareOrdinal(a.Id, b.Id) > 0);
        }

        internal string Standing(ShareRoster other, string id)
        {
            var joined = new List<ShareMember>(nodes.Values);
            var seen = new HashSet<string>();
            var cursor = id;
            while (!nodes.ContainsKey(cursor))
            {
                ShareMember item;
                if (!seen.Add(cursor) || !other.nodes.TryGetValue(cursor, out item) || item.Parent == null)
                    return "unknown";
                joined.Add(item);
                cursor = item.Parent;
            }
            var trial = new ShareRoster(joined, removals, leaves);
            return trial.Members.Contains(id) ? "member" : trial.Connected.Contains(id) ? "out" : "unknown";
        }
    }
}
