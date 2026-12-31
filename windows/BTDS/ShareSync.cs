using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Btds
{
    internal sealed class ShareSync
    {
        private readonly ShareCore core;
        private readonly Action overflow;
        internal ShareSync(ShareCore core, Action overflow = null)
        {
            this.core = core;
            this.overflow = overflow;
        }

        private static byte[] Nonce()
        {
            var nonce = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            return nonce;
        }

        internal ShareGroup Send(Stream stream, byte[] greeting, string peer, ShareGroup receipt = null)
        {
            return SendPacket(greeting, peer, receipt, packet =>
            {
                stream.Write(packet, 0, packet.Length);
                return ShareWire.Read(stream);
            });
        }

        internal ShareGroup Scan(ShareHello qr, byte[] greeting, Func<byte[], byte[]> send)
        {
            var group = core.Group;
            ShareRecord.Require(qr.Group == group.Id && qr.Id != core.Self);
            if (group.Joined.ContainsKey(qr.Id)) VerifyQr(qr, group);
            var packet = BuildPacket(greeting, qr.Id, group, qr);
            return AcceptReply(greeting, qr.Id, group, packet, send(packet), qr);
        }

        private static void VerifyQr(ShareHello qr, ShareGroup group)
        {
            ShareRecord.Require(group.Joined.ContainsKey(qr.Id));
            var joined = group.Joined[qr.Id];
            ShareRecord.Require(joined.Signing.SequenceEqual(qr.Signing) && joined.Exchange.SequenceEqual(qr.Exchange)
                && group.Roster.Find(qr.Id).Address == qr.Address);
        }

        internal byte[] BuildPacket(byte[] greeting, string peer, ShareGroup group, ShareHello qr = null)
        {
            byte[] key = qr == null ? core.Key(group, peer, "SYNC") : core.Derive(peer, qr.Exchange, "SYNC");
            try
            {
                var request = ShareCrypto.Concat(new byte[] { 0x20, 2 }, PeerLink.Decode(group.Id),
                    PeerLink.Decode(core.Self), PeerLink.Decode(peer), Nonce(), group.Pack());
                return ShareWire.Seal(request, key, greeting, null);
            }
            finally { Array.Clear(key, 0, key.Length); }
        }

        internal ShareGroup SendPacket(byte[] greeting, string peer, ShareGroup receipt, Func<byte[], byte[]> exchange)
        {
            var group = receipt ?? core.Group;
            ShareRecord.Require(group.Id == core.Group.Id && group.Roster.Members.Contains(peer));
            if (receipt != null) ShareRecord.Require(receipt.Records.Any(r => r.Kind == 4 && r.Id == core.Self));
            var packet = BuildPacket(greeting, peer, group);
            return AcceptReply(greeting, peer, group, packet, exchange(packet));
        }

        internal ShareGroup AcceptReply(byte[] greeting, string peer, ShareGroup group, byte[] packet, byte[] wire, ShareHello qr = null)
        {
            byte[] key = qr == null ? core.Key(group, peer, "SYNC") : core.Derive(peer, qr.Exchange, "SYNC");
            try
            {
                var request = ShareWire.Open(packet, key, greeting, null);
                var response = ShareWire.Open(wire, key, greeting, request);
                ShareRecord.Require(response[0] == 0x21 || response[0] == 0x22);
                var reply = ShareGroup.Read(response.Skip(2).ToArray());
                ShareRecord.Require(reply.Id == group.Id);
                if (qr != null) VerifyQr(qr, reply);
                if (response[0] == 0x22)
                {
                    ShareRecord.Require(reply.Joined.ContainsKey(core.Self) &&
                        !reply.Roster.Members.Contains(core.Self));
                    return reply;
                }
                return group.Accept(peer, reply, overflow);
            }
            finally { Array.Clear(key, 0, key.Length); }
        }

        internal ShareGroup Receive(Stream stream, byte[] greeting, string address, Func<ShareGroup, ShareGroup> save)
        {
            return ReceivePacket(stream, greeting, address, save, ShareWire.Read(stream));
        }

        internal ShareGroup ReceivePacket(Stream stream, byte[] greeting, string address,
            Func<ShareGroup, ShareGroup> save, byte[] packet)
        {
            ShareRecord.Require(packet.Length >= 104 && packet[4] == 0x20);
            var sender = ShareRecord.Hex(packet.Skip(22).Take(16).ToArray());
            var incoming = ShareGroup.Read(packet.Skip(70).Take(packet.Length - 102).ToArray());
            var group = core.Group;
            ShareRecord.Require(incoming.Id == group.Id && incoming.Joined.ContainsKey(sender));
            var key = core.Key(incoming, sender, "SYNC");
            try
            {
                var request = ShareWire.Open(packet, key, greeting, null);
                ShareRecord.Require(ShareRecord.Hex(request.Skip(2).Take(16).ToArray()) == group.Id &&
                    ShareRecord.Hex(request.Skip(34).Take(16).ToArray()) == core.Self &&
                    incoming.Roster.Find(sender).Address == address);
                string standing = group.Roster.Standing(incoming.Roster, sender);
                ShareRecord.Require(standing != "unknown");
                var next = group;
                var proof = standing == "out";
                if (!proof) next = save(group.Accept(sender, incoming, overflow));
                var response = ShareCrypto.Concat(new byte[] { proof ? (byte)0x22 : (byte)0x21, 2 },
                    (proof ? core.Evidence(sender, incoming) : next).Pack());
                var reply = ShareWire.Seal(response, key, greeting, request);
                stream.Write(reply, 0, reply.Length);
                return next;
            }
            finally { Array.Clear(key, 0, key.Length); }
        }
    }
}
