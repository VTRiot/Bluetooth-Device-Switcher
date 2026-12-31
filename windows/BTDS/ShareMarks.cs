using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Btds
{
    internal sealed class ShareMarks
    {
        private readonly Dictionary<string, HashSet<string>> reasons;
        internal ShareMarks() { reasons = new Dictionary<string, HashSet<string>>(); }
        internal ShareMarks(IEnumerable<string> stored) : this()
        {
            foreach (var row in stored)
            {
                string[] fields = row.Split('|');
                ShareRecord.Require(fields.Length == 3);
                Add(fields[0], fields[1] + "|" + fields[2]);
            }
        }

        private void Add(string key, string reason)
        {
            HashSet<string> set;
            if (!reasons.TryGetValue(key, out set)) reasons[key] = set = new HashSet<string>();
            set.Add(reason);
        }

        internal ISet<string> Blocked()
        {
            return new HashSet<string>(reasons.Where(r => r.Value.Count != 0).Select(r => r.Key));
        }

        internal IEnumerable<string> Rows()
        {
            return reasons.SelectMany(row => row.Value.Select(reason => row.Key + "|" + reason));
        }

        internal ShareMarks Apply(ShareGroup before, ShareGroup after, string self, PeerConfig manual)
        {
            var result = new ShareMarks(Rows());
            if (manual == null) return result;
            var lost = after.Records.Where(r => r.Kind == 3 && r.Id == self).Select(r => r.Author).ToList();
            if (lost.Count != 0)
            {
                foreach (var set in result.reasons.Values)
                    set.RemoveWhere(reason => lost.Contains(reason.Split('|')[0]));
            }
            foreach (var record in after.Records.Where(r => r.Kind == 3 && !lost.Contains(r.Author) &&
                !before.Records.Any(old => old.Hash.SequenceEqual(r.Hash))))
                result.Block(manual, record.Address, record);
            foreach (var id in before.Roster.Members)
            {
                if (id == self || !after.Roster.Members.Contains(id)) continue;
                var address = before.Roster.Find(id).Address;
                if (address != after.Roster.Find(id).Address && !after.Roster.Representatives.ContainsKey(address))
                    result.Block(manual, address, after.Status[id]);
            }
            return result;
        }

        private void Block(PeerConfig manual, string address, ShareRecord record)
        {
            var ip = new IPAddress(PeerLink.Decode(address)).ToString();
            byte[] key;
            if (manual.Peers.TryGetValue(ip, out key))
                Add(SharePeers.Mark(ip, key), record.Author + "|" + ShareRecord.Hex(record.Hash));
        }
    }
}
