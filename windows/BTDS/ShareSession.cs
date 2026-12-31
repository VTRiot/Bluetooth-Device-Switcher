using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Btds
{
    internal sealed class ShareSession
    {
        private readonly ShareStorage store;
        internal bool autoSync;
        private readonly PeerConfig manual;
        private readonly Action<IEnumerable<string>> writeMarks;
        private readonly object gate = new object();
        private ShareMarks marks;
        private ShareCore core;
        private byte[] sealedKeys;
        private ShareCore pending;
        private ShareGroup receipt;
        private ulong expires;
        private static ulong Seconds() { return (ulong)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; }
        private const ulong Retention = 30 * 24 * 60 * 60;
        private volatile SharePeers peers;
        private volatile bool overflow;
        private const string Capacity = "overflow";

        internal ShareSession(ShareStorage store, PeerConfig manual, IEnumerable<string> marks,
            Action<IEnumerable<string>> writeMarks)
        {
            this.store = store;
            this.manual = manual;
            this.writeMarks = writeMarks;
            var rows = marks.ToArray();
            var journal = rows.SingleOrDefault(x => x.StartsWith("pending:", StringComparison.Ordinal));
            overflow = rows.Contains(Capacity);
            this.marks = new ShareMarks(rows.Where(x => x != journal && x != Capacity));
            peers = new SharePeers(null, manual, this.marks.Blocked());
            var data = store.Load();
            if (data == null || data.Length == 0) return;
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(data)))
                {
                    var pendingLength = reader.ReadInt32();
                    ShareRecord.Require(pendingLength >= 0 && pendingLength <= data.Length - 4);
                    if (pendingLength != 0)
                    {
                        var bytes = ShareRecord.Take(reader, pendingLength);
                        try
                        {
                            using (var old = new BinaryReader(new MemoryStream(bytes)))
                            {
                                var self = ShareRecord.Hex(ShareRecord.Take(old, 16));
                                pendingKeys = ProtectedData.Protect(ShareRecord.Take(old, 208), null, DataProtectionScope.CurrentUser);
                                old.BaseStream.Position = 16;
                                var sign = new ECDsaCng(CngKey.Import(ShareRecord.Take(old, 104), CngKeyBlobFormat.EccPrivateBlob));
                                var exchangeKey = new ECDiffieHellmanCng(CngKey.Import(ShareRecord.Take(old, 104), CngKeyBlobFormat.EccPrivateBlob));
                                var before = ShareGroup.Read(ShareRecord.Take(old, old.ReadInt32()), true);
                                pending = new ShareCore(before, self, sign, exchangeKey);
                                receipt = ShareGroup.Read(ShareRecord.Take(old, checked((int)(old.BaseStream.Length - old.BaseStream.Position))), true);
                                expires = receipt.Records.Single(r => r.Kind == 4 && r.Id == self).Number + Retention;
                            }
                        }
                        finally { Array.Clear(bytes, 0, bytes.Length); }
                    }
                    if (reader.BaseStream.Position == data.Length) return;
                    var id = ShareRecord.Hex(ShareRecord.Take(reader, 16));
                    sealedKeys = ProtectedData.Protect(ShareRecord.Take(reader, 208), null, DataProtectionScope.CurrentUser);
                    reader.BaseStream.Position -= 208;
                    var signing = CngKey.Import(ShareRecord.Take(reader, 104), CngKeyBlobFormat.EccPrivateBlob);
                    var exchange = CngKey.Import(ShareRecord.Take(reader, 104), CngKeyBlobFormat.EccPrivateBlob);
                    var group = ShareGroup.Read(ShareRecord.Take(reader, checked((int)(reader.BaseStream.Length - reader.BaseStream.Position))), true);
                    ShareRecord.Require(reader.BaseStream.Position == data.Length);
                    core = new ShareCore(group, id, new ECDsaCng(signing), new ECDiffieHellmanCng(exchange));
                    bool tooLarge = overflow || group.Pack(true).Length > ShareWire.MaxGroup;
                    peers = new SharePeers(tooLarge ? null : core, manual, this.marks.Blocked());
                    if (tooLarge) Notices.Add("overflow");
                    if (journal != null)
                    {
                        var restored = ShareGroup.Read(Convert.FromBase64String(journal.Substring(8)), true);
                        ShareRecord.Require(restored.Id == group.Id);
                        Apply(core, restored);
                        writeMarks(StoredMarks());
                    }
                }
            }
            finally { Array.Clear(data, 0, data.Length); }
        }

        internal SharePeers Latest() { return peers; }
        internal ShareCore Snapshot { get { lock (gate) return core; } }

        internal void Install(ShareCore next)
        {
            lock (gate) Save(next, marks);
            if (autoSync) Trigger();
        }

        internal ShareGroup Apply(ShareCore expected, ShareGroup state)
        {
            lock (gate)
            {
                ShareRecord.Require(core != null && core.Self == expected.Self && core.Group.Id == state.Id);
                if (expected != core) state = core.Group.Accept(core.Self, state);
                if (state.Pack(true).SequenceEqual(core.Group.Pack(true))) return state;
                var nextMarks = marks.Apply(core.Group, state, core.Self, manual);
                var next = state.Roster.Members.Contains(core.Self) ? core.Replace(state) : null;
                ShareRecord own;
                if (next != null && core.Group.Status.TryGetValue(core.Self, out own))
                {
                    var now = Clock();
                    var updated = next.Publish(own.Address, own.Device, own.Name, own.Speakers, now, false);
                    if (updated != state) next = core.Replace(updated);
                }
                var before = core.Group;
                var notes = SharePeers.Notices(core.Group, state, core.Self).ToList();
                Save(next, nextMarks);
                if (next == null) LostMembership();
                Notices.AddRange(notes.Select(n => n.Kind));
                details.AddRange(notes);
                if (next != null) CorrectFixed(before, state, next.Self);
                if (next != null && autoSync) Trigger();
                return next == null ? state : next.Group;
            }
        }

        private Action retry;
        internal bool NeedsSave { get { lock (gate) return retry != null; } }

        internal void RetrySave()
        {
            lock (gate) if (retry != null) retry();
        }

        private void Save(ShareCore next, ShareMarks nextMarks)
        {
            ShareRecord.Require(retry == null);
            var union = new HashSet<string>(marks.Rows());
            union.UnionWith(nextMarks.Rows());
            // Keep only previously published peers still present at the same address.
            // A new member is usable only once the replacement is durable.
            var blocked = new ShareMarks(union).Blocked();
            bool continuing = !overflow && core != null && next != null && core.Self == next.Self &&
                core.Group.Id == next.Group.Id && next.Group.Pack(true).Length <= ShareWire.MaxGroup;
            peers = new SharePeers(continuing ? next : null, manual, blocked, peers);
            // Keep the signed revocation beside the marks until the protected replacement is durable.
            if (core != null && next != null && core.Group.Id == next.Group.Id &&
                core.Group.Roster.Members.Except(next.Group.Roster.Members).Any())
                union.Add("pending:" + Convert.ToBase64String(next.Group.Pack(true)));
            retry = () =>
            {
                try { WriteState(next, nextMarks, union); }
                catch
                {
                    peers = new SharePeers(null, manual, blocked);
                    throw;
                }
            };
            retry();
        }

        private void WriteState(ShareCore next, ShareMarks nextMarks, HashSet<string> union)
        {
            bool tooLarge = next != null && (overflow || next.Group.Pack(true).Length > ShareWire.MaxGroup);
            if (tooLarge) union.Add(Capacity);
            var target = new SharePeers(tooLarge ? null : next, manual, nextMarks.Blocked());
            if (tooLarge) Notices.Add("overflow");
            var sealedNext = sealedKeys;
            var data = new byte[0];
            if (next != null)
            {
                // A restored CNG key cannot be exported again. A single-member group can
                // join another group with the same keys and a different member ID.
                bool sameKeys = core != null && next.Signer == core.Signer && next.Exchange == core.Exchange;
                var raw = !sameKeys ? next.ExportKeys() :
                    ProtectedData.Unprotect(sealedKeys, null, DataProtectionScope.CurrentUser);
                try
                {
                    sealedNext = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
                    data = ShareCrypto.Concat(PeerLink.Decode(next.Self), raw, next.Group.Pack(true));
                }
                finally { Array.Clear(raw, 0, raw.Length); }
            }
            else sealedNext = null;
            var old = new byte[0];
            if (pending != null && receipt != null)
            {
                var first = pending.Group.Pack(true);
                var keys = ProtectedData.Unprotect(pendingKeys, null, DataProtectionScope.CurrentUser);
                try { old = ShareCrypto.Concat(PeerLink.Decode(pending.Self), keys, BitConverter.GetBytes(first.Length), first, receipt.Pack(true)); }
                finally { Array.Clear(keys, 0, keys.Length); }
            }
            var payload = ShareCrypto.Concat(BitConverter.GetBytes(old.Length), old, data);
            Array.Clear(old, 0, old.Length);
            Array.Clear(data, 0, data.Length);
            data = payload;
            try
            {
                writeMarks(union);
                store.Commit(data, () => { core = next; marks = nextMarks; sealedKeys = sealedNext; });
                overflow = tooLarge;
                writeMarks(StoredMarks());
                peers = target;
                retry = null;
            }
            finally { Array.Clear(data, 0, data.Length); }
        }

        private IEnumerable<string> StoredMarks()
        {
            return overflow ? marks.Rows().Concat(new[] { Capacity }) : marks.Rows();
        }

        private ShareSync ForSync(ShareCore current)
        {
            ShareRecord.Require(!overflow);
            return new ShareSync(current, () =>
            {
                lock (gate)
                {
                    if (core != current) return;
                    overflow = true;
                    peers = new SharePeers(null, manual, marks.Blocked());
                    Notices.Add(Capacity);
                    writeMarks(StoredMarks());
                }
            });
        }

        private byte[] pendingKeys;

        internal void Leave(ulong now)
        {
            lock (gate)
            {
                ShareRecord.Require(core != null);
                LostMembership();
                pending = core;
                pendingKeys = sealedKeys;
                receipt = core.Leave(now);
                expires = now + Retention;
                Save(null, marks);
                Notices.Add("left");
            }
            if (autoSync) Trigger();
        }

        internal PeerConfig Configuration()
        {
            var current = Snapshot;
            if (current == null) return manual == null ? null : Latest().Config(manual.Local, Latest, peer => null);
            var ip = new IPAddress(PeerLink.Decode(current.Group.Roster.Find(current.Self).Address)).ToString();
            return Latest().Config(ip, Latest, peer => Sync(peer) ? Latest() : null);
        }

        private readonly Dictionary<string, object> attempts = new Dictionary<string, object>();
        internal Action<Action> Dispatch = action => System.Threading.Tasks.Task.Run(action);
        internal Func<string, string, byte[], byte[]> Transfer = null;
        internal Func<int, System.Threading.Tasks.Task> Delay = System.Threading.Tasks.Task.Delay;

        internal void Trigger()
        {
            try { RetrySave(); }
            catch (Exception error)
            {
                if (!(error is IOException || error is UnauthorizedAccessException ||
                    error is CryptographicException || error is System.Security.SecurityException)) throw;
                lock (gate) if (!Notices.Contains("save-failed")) Notices.Add("save-failed");
                return;
            }
            var snapshot = Snapshot;
            if (pending != null)
            {
                if (expires <= Clock()) ClearReceipt();
                else Queue(pending);
            }
            if (snapshot != null && snapshot.Group.Pack(true).Length <= ShareWire.MaxGroup) Queue(snapshot);
        }

        private void ClearReceipt()
        {
            lock (gate)
            {
                pending = null;
                receipt = null;
                pendingKeys = null;
                Save(core, marks);
            }
        }

        internal int SyncPort = 47683;
        internal Func<string, TcpClient> Dial = null;
        internal Action Sent = null;

        private void Queue(ShareCore snapshot)
        {
            foreach (var id in snapshot.Group.Roster.Members.Where(x => x != snapshot.Self))
            {
                // Several members may share an address. Keep their retries independent.
                var remote = id;
                var ip = new IPAddress(PeerLink.Decode(snapshot.Group.Roster.Find(remote).Address)).ToString();
                var slot = snapshot.Self + remote;
                var ticket = new object();
                lock (attempts) attempts[slot] = ticket;
                Dispatch(() => SendAttempt(snapshot, remote, ip, slot, ticket));
            }
        }

        private async void SendAttempt(ShareCore source, string remote, string ip, string slot, object ticket)
        {
            try
            {
                foreach (int delay in new[] { 0, 60000, 540000 })
                {
                    if (delay != 0) await Delay(delay).ConfigureAwait(false);
                    lock (attempts) if (!attempts.ContainsKey(slot) || attempts[slot] != ticket) return;
                    if (Sync(ip, source, remote)) return;
                }
            }
            finally
            {
                lock (attempts) if (attempts.ContainsKey(slot) && attempts[slot] == ticket) attempts.Remove(slot);
                if (Sent != null) Sent();
            }
        }

        private bool Sync(string peer)
        {
            var current = Snapshot;
            if (current == null) return false;
            var address = ShareRecord.Hex(IPAddress.Parse(peer).GetAddressBytes());
            bool success = false;
            foreach (var id in current.Group.Roster.Members)
                if (id != current.Self && current.Group.Roster.Find(id).Address == address)
                    success |= Sync(peer, current, id);
            return success;
        }

        private bool Sync(string peer, ShareCore source, string remote)
        {
            if (NeedsSave || overflow) return false;
            var current = source ?? Snapshot;
            ShareGroup outgoing;
            lock (gate)
            {
                if (current != core && current != pending) return true;
                if (current == pending && Clock() >= expires) { ClearReceipt(); return true; }
                outgoing = current == pending ? receipt : null;
            }
            if (current == null) return false;
            try
            {
                var live = current.Group.Roster;
                if (remote == current.Self || !live.Members.Contains(remote)) return false;
                if (Transfer != null)
                {
                    var challenge = Encoding.ASCII.GetBytes(new string('0', 32));
                    var response = ForSync(current).SendPacket(challenge, remote, outgoing,
                        packet => Transfer(live.Find(current.Self).Address, peer, packet));
                    FinishExchange(current, response, outgoing, remote);
                    return true;
                }
                var local = new IPAddress(PeerLink.Decode(live.Find(current.Self).Address));
                using (var client = PeerLink.Open(Dial, local, peer, SyncPort))
                {
                    var stream = client.GetStream();
                    var challenge = PeerLink.ShareGreeting(stream);
                    var state = ForSync(current).Send(stream, challenge, remote, outgoing);
                    FinishExchange(current, state, outgoing, remote);
                    return true;
                }
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (SocketException) { return false; }
            catch (CryptographicException) { return false; }
        }


        internal static PeerConfig PinTable(PeerConfig opened, Func<SharePeers> latest, string speaker)
        {
            return latest().Config(opened.Local, latest, peer => null).Select(speaker);
        }

        internal static bool VerifyFixed(ShareSession session, PeerConfig config, string endpoint,
            Func<string, string, string> send)
        {
            var target = endpoint == Multipoint.Local ? config.Local : endpoint;
            var command = Multipoint.Command("VERIFY", target);
            var requests = config.Peers.Keys.Select(peer => System.Threading.Tasks.Task.Run(() => send(peer, command))).ToArray();
            var results = System.Threading.Tasks.Task.WhenAll(requests).GetAwaiter().GetResult();
            if (results.All(result => result == "PIN_READY")) return true;
            if (session != null)
            {
                lock (session.gate) session.Notices.Add("fixed");
                if (session.autoSync) session.Trigger();
            }
            return false;
        }

        internal static bool Switch(ShareSession session, Dictionary<string, string> states, string endpoint, out string source)
        {
            if (Multipoint.TryPlan(states, endpoint, out source)) return true;
            if (session != null && states.Values.Any(state => state == "NO_REPLY"))
                lock (session.gate) session.Notices.Add("offline");
            return false;
        }

        private readonly List<SharePeers.Notice> details = new List<SharePeers.Notice>();

        internal SharePeers.Notice[] ReadNoticeDetails()
        {
            lock (gate)
            {
                var result = details.ToArray();
                details.Clear();
                return result;
            }
        }

        internal string[] ReadNotices()
        {
            lock (gate)
            {
                var result = Notices.ToArray();
                Notices.Clear();
                return result;
            }
        }

        internal void OpenList()
        {
            if (autoSync) Trigger();
        }

        internal void SpeakerRequested(string peer, string speaker)
        {
            var current = Snapshot;
            if (current == null) return;
            ShareRecord own;
            if (current.Group.Status.TryGetValue(current.Self, out own) && own.Speakers.ContainsKey(speaker)) return;
            if (autoSync && Latest().Keys(peer).Length != 0)
                Dispatch(() => { try { Sync(peer); } finally { if (Sent != null) Sent(); } });
        }

        internal Func<ulong> Clock = Seconds;
        internal readonly List<string> Notices = new List<string>();
        internal ShareGroup Receipt { get { lock (gate) return receipt; } }
        internal void CancelJoin()
        {
            lock (gate)
            {
                if (joining != null) joining.Dispose();
                joining = null;
            }
        }

        internal byte[] Handle(byte[] packet, string remote, byte[] challenge)
        {
            if (packet[4] == 0x20)
            {
                lock (gate)
                {
                    var current = core;
                    ShareRecord.Require(current != null);
                    using (var output = new MemoryStream())
                    {
                        ForSync(current).ReceivePacket(output, challenge, remote,
                            state => Apply(current, state), packet);
                        return output.ToArray();
                    }
                }
            }
            lock (gate)
            {
                ShareRecord.Require(joining != null);
                return joining.Respond(packet, remote, challenge);
            }
        }

        internal string Exchange(string peer, byte[] greeting, Func<byte[], byte[]> send)
        {
            var current = Snapshot ?? pending;
            ShareRecord.Require(current != null && !NeedsSave);
            var outgoing = current == pending ? receipt : null;
            var state = ForSync(current).SendPacket(greeting, peer, outgoing, send);
            return FinishExchange(current, state, outgoing, peer);
        }

        private string FinishExchange(ShareCore current, ShareGroup state, ShareGroup outgoing, string sender = null)
        {
            if (outgoing != null)
            {
                ShareRecord.Require(state.Records.Any(r => r.Kind == 4 && r.Id == current.Self));
                lock (gate) if (pending == current) ClearReceipt();
                return "LEAVE_ACK";
            }
            lock (gate)
            {
                ShareRecord.Require(core != null && core.Self == current.Self && core.Group.Id == state.Id);
                if (current != core && sender != null)
                {
                    ShareRecord.Require(core.Group.Roster.Members.Contains(sender));
                    state = core.Group.Accept(sender, state);
                }
                Apply(core, state);
                return state.Roster.Members.Contains(current.Self) ? "member" : "out";
            }
        }

        internal Action<string, string> StoreFixed;
        private void CorrectFixed(ShareGroup before, ShareGroup after, string self)
        {
            if (StoreFixed == null || !after.Status.ContainsKey(self)) return;
            var own = after.Status[self];
            var speakers = new Dictionary<string, string>(own.Speakers);
            bool changed = false;
            foreach (var item in own.Speakers)
            {
                string id;
                if (!before.Roster.Representatives.TryGetValue(item.Value, out id) || id == self ||
                    after.Roster.Representatives.ContainsKey(item.Value)) continue;
                string next = after.Roster.Members.Contains(id) ? after.Roster.Find(id).Address : "00000000";
                string ip = new IPAddress(PeerLink.Decode(item.Value)).ToString();
                if (next == "00000000" && peers.Keys(ip).Length != 0) continue;
                speakers[item.Key] = next;
                StoreFixed(item.Key, next);
                changed = true;
            }
            if (changed) Publish(own.Address, own.Device, own.Name, speakers, Clock(), true);
        }

        internal void CopyFixed(IDictionary<string,string> speakers, Action<string,string> persist)
        {
            var current = Snapshot;
            if (current == null) return;
            bool changed = false;
            foreach (var id in speakers.Keys.ToArray())
            {
                if (speakers[id] != "00000000") continue;
                var value = SharePeers.Fixed(current.Group, current.Self, id);
                if (value == null) continue;
                persist(id, value);
                speakers[id] = value;
                changed = true;
            }
            if (changed)
            {
                var own = current.Group.Status[current.Self];
                Publish(own.Address, own.Device, own.Name, speakers, Clock(), true);
            }
        }

        private ShareJoin joining;

        internal ShareJoin BeginJoin(string address, int kind, string label, string code,
            IDictionary<string, string> speakers)
        {
            lock (gate)
            {
                ShareRecord.Require(!overflow);
                if (joining != null) joining.Dispose();
                if (autoSync) Trigger();
                var initial = core;
                joining = new ShareJoin(initial, address, kind, label, code, speakers, next =>
                {
                    lock (gate)
                    {
                        ShareRecord.Require(!overflow && (initial == null ? core == null :
                            core != null && core.Self == initial.Self && core.Group.Id == initial.Group.Id));
                        bool joined = core == null || core.Self != next.Self;
                        if (joined)
                        {
                            ShareRecord.Require(core == null || core.Group.Roster.Representatives.Count == 1);
                            Install(next);
                            if (next.Self != next.Group.Id)
                            {
                                Notices.Add("joined");
                                if (StoreFixed != null)
                                    foreach (var item in next.Group.Status[next.Self].Speakers)
                                        if (item.Value != speakers[item.Key]) StoreFixed(item.Key, item.Value);
                            }
                        }
                        else
                        {
                            int before = Notices.Count;
                            int count = details.Count;
                            Apply(core, next.Group);
                            details.RemoveRange(count, details.Count - count);
                            if (Notices.Count > before) Notices.RemoveRange(before, Notices.Count - before);
                        }
                    }
                }, Clock) { Gate = gate, Latest = () => core, InheritFixed = StoreFixed != null };
                return joining;
            }
        }

        private void LostMembership()
        {
            var operation = joining;
            if (operation == null || !operation.LostMembership()) return;
            // The reader normally stops polling on failure. Deliver its final refusal outside the session lock.
            Dispatch(() =>
            {
                try
                {
                    lock (gate) if (joining != operation) return;
                    var local = new IPAddress(PeerLink.Decode(operation.LocalAddress)).ToString();
                    ExchangeJoin(operation, local, false);
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (InvalidDataException) { }
                catch (CryptographicException) { }
                finally { if (Sent != null) Sent(); }
            });
        }

        internal bool ExchangeJoin(string localAddress, bool first)
        {
            return ExchangeJoin(joining, localAddress, first);
        }

        private bool ExchangeJoin(ShareJoin operation, string localAddress, bool first)
        {
            ShareRecord.Require(operation != null);
            var remote = new IPAddress(PeerLink.Decode(operation.Remote));
            using (var client = PeerLink.Open(Dial, IPAddress.Parse(localAddress), remote.ToString(), 47683))
            {
                var stream = client.GetStream();
                var greeting = PeerLink.ShareGreeting(stream);
                Func<byte[], byte[]> send = data =>
                {
                    stream.Write(data, 0, data.Length);
                    return ShareWire.Read(stream);
                };
                if (first && operation.SameGroup != null) return Scan(operation, greeting, send);
                if (!first) return operation.Poll(greeting, send);
                operation.Answer(send(operation.Offer()), operation.Remote);
                return false;
            }
        }

        internal bool Scan(ShareJoin operation, byte[] greeting, Func<byte[], byte[]> send)
        {
            var current = Snapshot;
            var qr = operation.SameGroup;
            ShareRecord.Require(qr != null && operation == joining && current != null);
            var state = ForSync(current).Scan(qr, greeting, send);
            lock (gate)
            {
                ShareRecord.Require(operation == joining && current == core);
                CancelJoin();
                bool outHere = !state.Roster.Members.Contains(current.Self);
                bool outThere = current.Group.Joined.ContainsKey(qr.Id) && !current.Group.Roster.Members.Contains(qr.Id);
                if (outHere && outThere) Notices.Add("mutual-out");
                else if (outThere) Notices.Add("peer-out");
                else if (FinishExchange(current, state, null) == "member") Notices.Add("same-group");
                return true;
            }
        }

        internal void Receive(string address, NetworkStream stream, string greeting)
        {
            var packet = ShareWire.Read(stream);
            var remote = ShareRecord.Hex(IPAddress.Parse(address).GetAddressBytes());
            var challenge = Encoding.ASCII.GetBytes(greeting);
            var response = Handle(packet, remote, challenge);
            stream.Write(response, 0, response.Length);
        }

        internal bool ChangeAddress(string address)
        {
            lock (gate)
            {
                if (core == null || retry != null) return false;
                var next = ShareRecord.Hex(IPAddress.Parse(PeerConfig.TailAddress(address)).GetAddressBytes());
                ShareRecord own;
                if (!core.Group.Status.TryGetValue(core.Self, out own)) own = core.Group.Joined[core.Self];
                if (own.Address == next) return false;
                var speakers = own.Speakers.ToDictionary(x => x.Key, x => x.Value == own.Address ? next : x.Value);
                Publish(next, own.Device, own.Name, speakers, Clock(), true);
                return true;
            }
        }

        internal void Remove(string address, ulong now)
        {
            var current = Snapshot;
            Apply(current, current.Remove(ShareRecord.Hex(IPAddress.Parse(address).GetAddressBytes()), now));
        }

        internal void Publish(string address, int device, string label, IDictionary<string, string> speakers,
            ulong seconds, bool changed)
        {
            var current = Snapshot;
            var state = current.Publish(address, device, label, speakers, seconds, changed);
            if (state != current.Group) Apply(current, state);
        }
    }
}
