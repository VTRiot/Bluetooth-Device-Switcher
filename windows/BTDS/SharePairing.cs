using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Btds
{
    internal sealed class SharePairing : IDisposable
    {
        private readonly ShareHello display, reader, guest, host;
        private readonly byte[] transcript, key;
        private readonly bool displayAdds;
        private readonly DateTime deadline;
        private bool local, remote, cancelled;
        private ShareGroup saved;
        internal readonly string Check;

        internal SharePairing(ShareHello qr, ShareHello offer, ShareHello accept,
            ECDiffieHellmanCng agreement, bool isDisplay, DateTime opened)
        {
            display = accept;
            reader = offer;
            displayAdds = ShareHello.DisplayAdds(reader, display);
            host = displayAdds ? display : reader;
            guest = displayAdds ? reader : display;
            var signed = ShareHello.Transcript(qr, reader, display);
            Check = ShareHello.Display(signed);
            transcript = ShareCrypto.Hash(signed);
            deadline = opened.AddMinutes(5);
            var ikm = ShareCrypto.Agreement(agreement, isDisplay ? reader.Exchange : display.Exchange);
            try { key = ShareCrypto.Add(ikm, transcript); }
            finally { Array.Clear(ikm, 0, ikm.Length); }
        }

        internal void Confirm(bool mine, bool accepted, DateTime now)
        {
            if (!accepted || now >= deadline) cancelled = true;
            ShareRecord.Require(!cancelled);
            if (mine) local = true;
            else remote = true;
        }

        internal byte[] Encode(byte[] body, byte[] greeting, byte[] request)
        {
            ShareRecord.Require(!cancelled);
            return ShareWire.Seal(body, key, greeting, request);
        }

        internal byte[] Decode(byte[] packet, byte[] greeting, byte[] request)
        {
            ShareRecord.Require(!cancelled);
            var data = ShareWire.Open(packet, key, greeting, request);
            if (data[0] == 0x30 || data[0] == 0x32)
                ShareRecord.Require(data.Skip(2).Take(32).SequenceEqual(transcript));
            return data;
        }

        internal byte[] State(byte tag, byte state)
        {
            var nonce = new byte[16];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(nonce);
            if (tag == 0x30) return ShareCrypto.Concat(new byte[] { tag, 2 }, transcript, nonce, new[] { state });
            if (tag == 0x32 && saved != null) return ShareCrypto.Concat(new byte[] { tag, 2 }, transcript, nonce, saved.Pack());
            ShareRecord.Require(tag == 0x31 || tag == 0x33);
            return new byte[] { tag, 2, state };
        }

        internal ShareGroup Add(ShareCore core, ulong seconds, Action<ShareGroup> commit)
        {
            ShareRecord.Require(local && remote && !cancelled && core.Group.Id == host.Group && core.Self == host.Id
                && core.Group.Roster.Members.Contains(core.Self));
            int count = core.Group.Roster.Representatives.Count;
            ShareRecord.Require(displayAdds ? count >= guest.Count : count > guest.Count);
            var own = core.Group.Joined[core.Self];
            ShareRecord.Require(own.Signing.SequenceEqual(host.Signing) && own.Exchange.SequenceEqual(host.Exchange));
            if (saved != null) return saved;
            var state = core.Add(guest.Signing, guest.Exchange, guest.Address, guest.Device, guest.Name, seconds);
            commit(state);
            return saved = state;
        }

        internal string Accept(ShareGroup group, Action<ShareGroup, string> commit)
        {
            ShareRecord.Require(local && remote && !cancelled && group.Id == host.Group &&
                group.Roster.Members.Contains(host.Id));
            var join = group.Joined.Values.Single(r => r.Author == host.Id && r.Address == guest.Address &&
                r.Signing.SequenceEqual(guest.Signing) && r.Exchange.SequenceEqual(guest.Exchange)
                && r.Name == guest.Name && r.Device == guest.Device);
            ShareRecord.Require(group.Roster.Members.Contains(join.Id));
            if (saved == null) commit(group, join.Id);
            saved = group;
            return join.Id;
        }

        public void Dispose()
        {
            cancelled = true;
            Array.Clear(key, 0, key.Length);
        }
    }
}
