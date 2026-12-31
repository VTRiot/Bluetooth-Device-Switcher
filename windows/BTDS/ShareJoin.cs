using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Btds
{
    // A single QR conversation. Each connection carries exactly one request and one reply.
    internal sealed class ShareJoin : IDisposable
    {
        private readonly ShareCore initial;
        private readonly ECDsaCng sign;
        private readonly ECDiffieHellmanCng exchange;
        private readonly string address, name;
        private readonly int kind, count;
        private readonly DateTime opened;
        private DateTime Time() { return new DateTime(1970, 1, 1).AddSeconds(clock()); }
        private readonly Func<ulong> clock;
        private readonly bool display;
        private readonly ShareHello qr;
        private readonly Action<ShareCore> save;
        private readonly IDictionary<string, string> speakers;
        private ShareHello offer, answer;
        private SharePairing pairing;
        private ShareCore host;
        private byte[] request, reply;
        private bool confirmed, remote, finished, stored;
        internal object Gate = new object();
        internal Func<ShareCore> Latest;
        internal bool InheritFixed;
        internal volatile bool Failed;
        internal bool Completed { get { return finished || Failed; } }
        internal bool LostMembership()
        {
            if (Completed || stored) return false;
            Failed = true;
            return !display && pairing != null;
        }
        internal string LocalAddress { get { return address; } }
        internal string Remote { get { return qr.Address; } }
        internal ShareHello SameGroup { get { return !display && initial != null && qr.Group == initial.Group.Id ? qr : null; } }
        internal string QrText { get; private set; }
        internal string Check { get { return pairing.Check; } }
        internal ShareHello Other { get { return display ? offer : answer; } }
        internal bool Adds { get { return display == ShareHello.DisplayAdds(offer, answer); } }

        internal ShareJoin(ShareCore current, string address, int kind, string name, string code,
            IDictionary<string, string> speakers, Action<ShareCore> save, Func<ulong> clock = null)
        {
            this.address = address;
            this.kind = kind;
            this.name = name;
            this.speakers = speakers;
            this.save = save;
            this.clock = clock ?? Now;
            initial = current;
            display = code == null;
            opened = Time();
            count = current == null ? 0 : current.Group.Roster.Representatives.Count;
            sign = current == null ? new ECDsaCng(ShareCore.NewKey(CngAlgorithm.ECDsaP256)) : current.Signer;
            exchange = current == null ? new ECDiffieHellmanCng(ShareCore.NewKey(CngAlgorithm.ECDiffieHellmanP256)) : current.Exchange;
            if (display)
            {
                QrText = Convert.ToBase64String(Hello(null, current));
                qr = ShareHello.Qr(QrText);
            }
            else
            {
                qr = ShareHello.Qr(code);
                request = Hello(qr, current);
                offer = new ShareHello(request, qr);
            }
        }

        private byte[] Hello(ShareHello previous, ShareCore current)
        {
            var zero = new string('0', 32);
            return ShareHello.Create(sign, exchange, current == null ? zero : current.Group.Id,
                current == null ? zero : current.Self, count, address, kind, name, previous);
        }

        private static ulong Now()
        {
            return (ulong)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
        }

        private void CheckTime()
        {
            ShareRecord.Require(!finished && Time() < opened.AddMinutes(5));
        }

        private void Bind()
        {
            pairing = new SharePairing(qr, offer, answer, exchange, display, opened);
            if (initial != null && initial.Group.Id == Other.Group)
                throw new InvalidDataException("Already sharing. Synchronize before pairing.");
            if (Adds && host == null) host = initial;
            ShareRecord.Require(!Adds || host != null);
        }

        internal byte[] Offer()
        {
            CheckTime();
            ShareRecord.Require(!display && pairing == null && SameGroup == null);
            return ShareWire.Seal(request, null, null, null);
        }

        internal void Answer(byte[] packet, string peer)
        {
            CheckTime();
            ShareRecord.Require(!display && pairing == null && qr.Address == peer);
            answer = new ShareHello(ShareWire.Open(packet, null, null, request), offer);
            Bind();
        }

        internal void Confirm()
        {
            CheckTime();
            ShareRecord.Require(!Failed && pairing != null);
            pairing.Confirm(true, true, Time());
            confirmed = true;
        }

        private void Store(ShareGroup state, string id)
        {
            var core = new ShareCore(state, id, sign, exchange);
            var values = new Dictionary<string, string>(speakers);
            if (InheritFixed)
                foreach (var speaker in speakers.Where(x => x.Value == "00000000"))
                    values[speaker.Key] = SharePeers.Fixed(state, id, speaker.Key) ?? speaker.Value;
            var status = core.Publish(address, kind, name, values, clock(), false);
            save(core.Replace(status));
            stored = true;
        }

        internal byte[] Respond(byte[] packet, string peer, byte[] greeting)
        {
            CheckTime();
            ShareRecord.Require(display);
            if (packet.Length > 4 && packet[4] == 0x11)
            {
                var data = ShareWire.Open(packet, null, null, null);
                if (request != null)
                {
                    if (offer.Address != peer || !data.SequenceEqual(request)) { Dispose(); throw new InvalidDataException(); }
                    return reply;
                }
                offer = new ShareHello(data, qr);
                ShareRecord.Require(offer.Address == peer);
                request = data;
                host = initial;
                if (count == 0 && offer.Count == 0)
                {
                    host = ShareCore.Start(sign, exchange, address, kind, name, clock() - 1);
                    host = host.Replace(host.Publish(address, kind, name, speakers, clock() - 1, false));
                }
                var body = Hello(offer, host);
                answer = new ShareHello(body, offer);
                try { Bind(); }
                catch (InvalidDataException) { Failed = true; throw; }
                return reply = ShareWire.Seal(body, null, null, data);
            }
            ShareRecord.Require(offer != null && peer == offer.Address);
            var incoming = pairing.Decode(packet, greeting, null);
            byte[] outgoing;
            if (Failed)
            {
                ShareRecord.Require(incoming[0] == 0x30);
                return pairing.Encode(pairing.State(0x31, 2), greeting, incoming);
            }
            if (incoming[0] == 0x32)
            {
                ShareRecord.Require(!Adds && confirmed && remote);
                pairing.Accept(ShareGroup.Read(incoming.Skip(50).ToArray()), Store);
                outgoing = pairing.State(0x33, 3);
                finished = true;
            }
            else
            {
                ShareRecord.Require(incoming[0] == 0x30);
                byte state = incoming[50];
                if (state == 2) { Failed = true; outgoing = pairing.State(0x31, 2); }
                else if (state == 3)
                {
                    ShareRecord.Require(Added);
                    outgoing = pairing.State(0x31, 3);
                    finished = true;
                }
                else
                {
                    if (state == 1) { remote = true; pairing.Confirm(false, true, Time()); }
                    if (Adds && confirmed && remote)
                    {
                        outgoing = Add() ? pairing.State(0x32, 0) : pairing.State(0x31, 2);
                    }
                    else outgoing = pairing.State(0x31, confirmed ? (byte)1 : (byte)0);
                }
            }
            return pairing.Encode(outgoing, greeting, incoming);
        }

        private bool Added;
        private bool Add()
        {
            lock (Gate)
            {
                if (Added) return true;
                if (Failed) return false;
                try
                {
                    var current = Latest == null ? host : Latest();
                    if (initial == null && current == null) current = host;
                    ShareRecord.Require(current != null);
                    pairing.Add(current, clock(), state => save(current.Replace(state)));
                    return Added = true;
                }
                catch (Exception error)
                {
                    if (!(error is InvalidDataException || error is IOException || error is CryptographicException ||
                        error is InvalidOperationException || error is UnauthorizedAccessException)) throw;
                    Failed = true;
                    return false;
                }
            }
        }

        internal bool Poll(byte[] greeting, Func<byte[], byte[]> exchangePacket)
        {
            CheckTime();
            ShareRecord.Require(!display);
            byte[] outgoing;
            if (stored) outgoing = pairing.State(0x30, 3);
            else if (Failed) outgoing = pairing.State(0x30, 2);
            else if (Adds && remote && confirmed)
                outgoing = Add() ? pairing.State(0x32, 0) : pairing.State(0x30, 2);
            else outgoing = pairing.State(0x30, confirmed ? (byte)1 : (byte)0);
            var incoming = pairing.Decode(exchangePacket(pairing.Encode(outgoing, greeting, null)), greeting, outgoing);
            if (incoming[0] == 0x32)
            {
                ShareRecord.Require(!Adds && confirmed);
                pairing.Confirm(false, true, Time());
                pairing.Accept(ShareGroup.Read(incoming.Skip(50).ToArray()), Store);
            }
            else if (incoming[0] == 0x31 && incoming[2] == 2)
            {
                if (stored) finished = true;
                else Failed = true;
            }
            else if (incoming[0] == 0x33 || stored && incoming[0] == 0x31 && incoming[2] == 3) finished = true;
            else
            {
                ShareRecord.Require(incoming[0] == 0x31 && incoming[2] < 2);
                if (incoming[2] == 1) { remote = true; pairing.Confirm(false, true, Time()); }
            }
            return Completed;
        }

        public void Dispose()
        {
            finished = true;
            if (pairing != null) pairing.Dispose();
        }
    }
}
