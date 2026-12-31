using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;

namespace Btds
{
    internal sealed class SharePeers
    {
        internal sealed class Row
        {
            internal string Address, Name, Identity;
            internal byte[] Manual, Shared;
            internal bool Blocked;
            internal ShareRecord Status;
        }

        private readonly Dictionary<string, Row> rows = new Dictionary<string, Row>();

        internal SharePeers(ShareCore core, PeerConfig manual, ISet<string> marks, SharePeers previous = null)
        {
            if (manual != null)
            {
                foreach (var item in manual.Peers)
                {
                    bool blocked = marks.Contains(Mark(item.Key, item.Value));
                    rows.Add(item.Key, new Row { Address = item.Key, Name = manual.Labels[item.Key],
                        Manual = blocked ? null : item.Value, Blocked = blocked });
                }
            }
            if (core == null) return;
            var group = core.Group;
            foreach (var item in group.Roster.Representatives)
            {
                if (item.Key == group.Roster.Find(core.Self).Address) continue;
                string address = new IPAddress(PeerLink.Decode(item.Key)).ToString();
                Row old = null;
                if (previous != null && (!previous.rows.TryGetValue(address, out old) || old.Identity != item.Value)) continue;
                Row row;
                if (!rows.TryGetValue(address, out row)) rows.Add(address, row = new Row { Address = address });
                row.Identity = item.Value;
                group.Status.TryGetValue(item.Value, out row.Status);
                if (row.Manual == null) row.Name = (row.Status ?? group.Joined[item.Value]).Name;
                row.Shared = old == null ? core.Key(group, item.Value, "PAIR") : old.Shared;
            }
        }

        internal sealed class Notice
        {
            internal readonly string Kind, Name, By;
            internal readonly bool Indirect;
            internal Notice(string kind, string name, string by, bool indirect)
            {
                Kind = kind; Name = name; By = by; Indirect = indirect;
            }
        }

        private static string NameOf(ShareGroup group, string id)
        {
            ShareRecord status;
            return (group.Status.TryGetValue(id, out status) ? status : group.Joined[id]).Name;
        }

        internal static IEnumerable<Notice> Notices(ShareGroup before, ShareGroup after, string self)
        {
            if (!after.Roster.Members.Contains(self))
            {
                var cut = after.Records.FirstOrDefault(r => r.Kind == 3 && r.Id == self);
                var by = cut == null ? after.Joined[self].Author : cut.Author;
                yield return new Notice("out", NameOf(after, self), by == null ? "" : NameOf(after, by), cut == null);
                yield break;
            }
            foreach (var id in after.Roster.Members.Except(before.Roster.Members))
                yield return new Notice("added", NameOf(after, id), NameOf(after, after.Joined[id].Author), false);
        }

        internal static string Fixed(ShareGroup group, string self, string speaker)
        {
            var values = group.Status.Values.Where(r => r.Id != self && group.Roster.Members.Contains(r.Id)
                && r.Speakers.ContainsKey(speaker)).Select(r => r.Speakers[speaker]).Distinct().ToArray();
            return values.Length == 1 && values[0] != "00000000" ? values[0] : null;
        }

        internal static string Mark(string address, byte[] manual)
        {
            return address + ":" + ShareRecord.Hex(ShareCrypto.Hash(manual));
        }

        internal IEnumerable<Row> List { get { return rows.Values; } }
        internal IEnumerable<Row> Counted(string speaker)
        {
            return rows.Values.Where(x => x.Manual != null || x.Status != null && x.Status.Speakers.ContainsKey(speaker));
        }

        internal byte[][] Keys(string peer)
        {
            Row row;
            if (!rows.TryGetValue(peer, out row)) return new byte[0][];
            return new[] { row.Manual, row.Shared }.Where(x => x != null).ToArray();
        }

        internal PeerConfig Config(string local, Func<SharePeers> latest, Func<string, SharePeers> sync)
        {
            Func<IEnumerable<Row>, PeerConfig> make = chosen =>
            {
                var selected = chosen.Where(r => r.Manual != null || r.Shared != null).ToList();
                var config = new PeerConfig(local, selected.ToDictionary(r => r.Address, r => r.Manual ?? r.Shared),
                    selected.ToDictionary(r => r.Address, r => r.Name));
                config.Route = (peer, command, address, send) => Request(peer, command, send, latest, () => sync(peer));
                return config;
            };
            var all = make(rows.Values);
            all.ForSpeaker = speaker => make(Counted(speaker));
            return all;
        }

        internal string Request(string peer, string command, Func<byte[], string> send,
            Func<SharePeers> latest, Func<SharePeers> sync)
        {
            var keys = Keys(peer);
            if (keys.Length == 0) throw new IOException("Unknown peer.");
            var key = keys[0];
            bool read = command == "STATUS" || command == "PING" || command == "DEVICE_TYPE" ||
                command.StartsWith("PIN_CHECK_", StringComparison.Ordinal) ||
                command.StartsWith("PIN_VERIFY_", StringComparison.Ordinal);
            try
            {
                if (!latest().Keys(peer).Any(x => x.SequenceEqual(key))) throw new IOException("Peer revoked.");
                return send(key);
            }
            catch (PeerClosedException)
            {
                if (!read) throw;
                var current = keys.Length == 2 ? latest() : rows[peer].Shared == null ? null : sync();
                if (current == null) throw;
                var allowed = latest().Keys(peer);
                var retry = current.Keys(peer).FirstOrDefault(candidate =>
                    (keys.Length == 1 || !candidate.SequenceEqual(key)) &&
                    allowed.Any(x => x.SequenceEqual(candidate)));
                if (retry == null) throw;
                return send(retry);
            }
        }
    }
}
