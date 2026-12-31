using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Btds
{
    // Immutable public state. The caller owns the two private keys and commits the returned group.
    internal sealed class ShareCore
    {
        internal readonly ShareGroup Group;
        internal readonly string Self;
        private readonly ECDsaCng signer;
        private readonly ECDiffieHellmanCng agreement;
        internal ECDsaCng Signer { get { return signer; } }
        internal ECDiffieHellmanCng Exchange { get { return agreement; } }

        internal ShareCore Replace(ShareGroup state)
        {
            return new ShareCore(state, Self, signer, agreement);
        }

        internal byte[] ExportKeys()
        {
            var sign = signer.Key.Export(CngKeyBlobFormat.EccPrivateBlob);
            byte[] exchange = null;
            try
            {
                exchange = agreement.Key.Export(CngKeyBlobFormat.EccPrivateBlob);
                return ShareCrypto.Concat(sign, exchange);
            }
            finally
            {
                Array.Clear(sign, 0, sign.Length);
                if (exchange != null) Array.Clear(exchange, 0, exchange.Length);
            }
        }

        internal static CngKey NewKey(CngAlgorithm algorithm)
        {
            return CngKey.Create(algorithm, null, new CngKeyCreationParameters
                { ExportPolicy = CngExportPolicies.AllowPlaintextExport });
        }

        private static byte[] Bytes(string hex) { return PeerLink.Decode(hex); }

        internal ShareCore(ShareGroup group, string self, ECDsaCng signer, ECDiffieHellmanCng agreement)
        {
            ShareRecord.Require(group.Roster.Members.Contains(self));
            var record = group.Joined[self];
            ShareRecord.Require(record.Signing.SequenceEqual(Point(signer.Key)) &&
                record.Exchange.SequenceEqual(Point(agreement.Key)));
            Group = group;
            Self = self;
            this.signer = signer;
            this.agreement = agreement;
        }

        internal static byte[] Point(CngKey key)
        {
            var raw = key.Export(CngKeyBlobFormat.EccPublicBlob);
            return ShareCrypto.Concat(new byte[] { 4 }, raw.Skip(8).ToArray());
        }

        private static byte[] Number(ulong n)
        {
            var data = new byte[8];
            for (int i = 7; i >= 0; i--) { data[i] = (byte)n; n >>= 8; }
            return data;
        }

        private static byte[] Count(int size)
        {
            ShareRecord.Require(size <= 65535);
            return new byte[] { (byte)(size >> 8), (byte)size };
        }

        internal static byte[] Details(string address, int device, string name)
        {
            var encoded = new UTF8Encoding(false, true).GetBytes(name);
            ShareRecord.Require(address.Length == 8 && device >= 1 && device <= 4 && encoded.Length <= 80);
            return ShareCrypto.Concat(Bytes(address), new byte[] { (byte)device, (byte)encoded.Length }, encoded);
        }

        internal static ShareCore Start(ECDsaCng signer, ECDiffieHellmanCng exchange, string address,
            int device, string name, ulong now)
        {
            var nonce = new byte[16];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(nonce);
            var body = ShareCrypto.Concat(new byte[] { 1, 2 }, Point(signer.Key), Point(exchange.Key),
                Details(address, device, name), Number(now), nonce);
            var group = new ShareGroup(new[] { new ShareRecord(body, new byte[0]) });
            return new ShareCore(group, group.Id, signer, exchange);
        }

        private ShareRecord Signed(byte tag, string purpose, params byte[][] fields)
        {
            var body = ShareCrypto.Concat(new byte[] { tag, 2 }, Bytes(Group.Id), Bytes(Self),
                ShareCrypto.Concat(fields));
            ShareRecord.Require(body.Length <= 65535);
            return new ShareRecord(body, ShareCrypto.Sign(signer, "BTDS2-" + purpose, body));
        }

        internal ShareGroup Add(byte[] signing, byte[] exchange, string address, int device, string name, ulong now)
        {
            ShareRecord.Require(Group.Joined.Count - 1 < 128);
            var record = Signed(2, "JOIN", signing, exchange, Details(address, device, name), Number(now));
            var next = new ShareGroup(Group.Records.Concat(new[] { record }));
            ShareRecord.Require(next.Roster.Representatives.Count <= 32);
            next.Pack();
            return next;
        }

        internal ShareGroup Publish(string address, int device, string name, IDictionary<string, string> speakers,
            ulong now, bool changed)
        {
            var number = Group.Roster.NextStatus(Self, address, now, changed);
            if (!number.HasValue) return Group;
            var fields = speakers.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => ShareCrypto.Concat(Bytes(x.Key), Bytes(x.Value))).ToArray();
            var record = Signed(5, "STATUS", Number(number.Value), Details(address, device, name),
                Count(fields.Length), ShareCrypto.Concat(fields));
            var next = new ShareGroup(Group.Records.Concat(new[] { record }));
            next.Pack();
            return next;
        }

        internal ShareGroup Remove(string address, ulong now)
        {
            var cuts = new List<ShareRecord>();
            foreach (var id in Group.Roster.Members)
            {
                if (id == Self || Group.Roster.Find(id).Address != address) continue;
                var keep = Group.Joined.Values.Where(x => x.Author == id).Select(x => x.Id)
                    .OrderBy(x => x, StringComparer.Ordinal).Select(Bytes).ToArray();
                cuts.Add(Signed(3, "REMOVE", Bytes(id), Bytes(address), Number(now), Count(keep.Length),
                    ShareCrypto.Concat(keep)));
            }
            ShareRecord.Require(cuts.Count > 0);
            return new ShareGroup(Group.Records.Concat(cuts));
        }

        internal ShareGroup Leave(ulong now)
        {
            return new ShareGroup(Group.Records.Concat(new[] { Signed(4, "LEAVE", Number(now)) }));
        }

        internal byte[] Key(ShareGroup known, string peer, string purpose)
        {
            ShareRecord.Require(known.Id == Group.Id && peer != Self);
            if (purpose == "PAIR")
            {
                ShareRecord.Require(Group.Roster.Members.Contains(peer));
                var member = Group.Roster.Find(peer);
                ShareRecord.Require(Group.Roster.Representatives[member.Address] == peer);
            }
            return Derive(peer, known.Joined[peer].Exchange, purpose);
        }

        internal byte[] Derive(string peer, byte[] point, string purpose)
        {
            ShareRecord.Require(peer != Self);
            var ikm = ShareCrypto.Agreement(agreement, point);
            try { return ShareCrypto.Pair(ikm, Bytes(Group.Id), Bytes(Self), Bytes(peer), purpose); }
            finally { Array.Clear(ikm, 0, ikm.Length); }
        }

        internal ShareGroup Evidence(string target, ShareGroup incoming = null)
        {
            if (!Group.Joined.ContainsKey(target))
            {
                ShareRecord.Require(incoming != null && incoming.Id == Group.Id);
                var chain = new List<ShareRecord>();
                for (var id = target; !Group.Joined.ContainsKey(id); id = incoming.Joined[id].Author)
                    chain.Add(incoming.Joined[id]);
                return Replace(new ShareGroup(Group.Records.Concat(chain))).Evidence(target);
            }
            ShareRecord.Require(Group.Joined.ContainsKey(target) && !Group.Roster.Members.Contains(target));
            var path = new HashSet<string>();
            for (string id = target; id != null; id = Group.Joined[id].Author) path.Add(id);
            var evidence = Group.Records.Where(r => r.Kind == 4 && r.Id == target ||
                r.Kind == 3 && (r.Id == target || path.Contains(r.Id) &&
                Group.Joined.Values.Any(child => child.Author == r.Id && path.Contains(child.Id) &&
                    !r.Keep.Contains(child.Id)))).ToList();
            foreach (var cut in evidence)
                for (string id = cut.Author; id != null; id = Group.Joined[id].Author) path.Add(id);
            // The responder's chain authenticates an unfamiliar QR. It adds no other removals.
            for (string id = Self; id != null; id = Group.Joined[id].Author) path.Add(id);
            var proof = new ShareGroup(Group.Joined.Values.Where(r => path.Contains(r.Id)).Concat(evidence));
            ShareRecord.Require(!proof.Roster.Members.Contains(target));
            return proof;
        }
    }
}
