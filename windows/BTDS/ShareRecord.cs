using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Btds
{
    internal sealed class ShareRecord
    {
        internal readonly byte[] Body, Signature, Hash, Signing, Exchange;
        internal readonly string Group, Id, Author, Address, Name;
        internal readonly int Kind, Device;
        internal readonly ulong Number;
        internal readonly List<string> Keep = new List<string>();
        internal readonly Dictionary<string, string> Speakers = new Dictionary<string, string>();

        internal static void Require(bool valid)
        {
            if (!valid) throw new InvalidDataException();
        }

        internal static byte[] Take(BinaryReader reader, int count)
        {
            byte[] value = reader.ReadBytes(count);
            Require(value.Length == count);
            return value;
        }

        internal static int Count(BinaryReader reader)
        {
            return reader.ReadByte() * 256 + reader.ReadByte();
        }

        internal static string Hex(byte[] data)
        {
            return BitConverter.ToString(data).Replace("-", "");
        }

        internal static string NameOf(BinaryReader reader)
        {
            int length = reader.ReadByte();
            Require(length > 0 && length <= 80);
            var text = new UTF8Encoding(false, true).GetString(Take(reader, length));
            Require(text == text.Trim() && text.IsNormalized() && !text.Any(char.IsControl));
            return text;
        }

        internal ShareRecord(byte[] body, byte[] signature)
        {
            Body = body;
            Signature = signature;
            Hash = ShareCrypto.Hash(body);
            using (var reader = new BinaryReader(new MemoryStream(body)))
            {
                Kind = reader.ReadByte();
                Require(Kind >= 1 && Kind <= 5 && reader.ReadByte() == 2 && signature.Length == (Kind == 1 ? 0 : 64));
                if (Kind != 1)
                {
                    Group = Hex(Take(reader, 16));
                    Author = Hex(Take(reader, 16));
                }
                if (Kind <= 2)
                {
                    Id = Hex(ShareCrypto.Id(body));
                    Require(Id != new string('0', 32));
                    if (Kind == 1) Group = Id;
                    Signing = Take(reader, 65);
                    Exchange = Take(reader, 65);
                    Require(ShareCrypto.ValidPoint(Signing) && ShareCrypto.ValidPoint(Exchange)
                        && !Signing.SequenceEqual(Exchange));
                }
                if (Kind == 3) Id = Hex(Take(reader, 16));
                if (Kind == 4 || Kind == 5) Id = Author;
                if (Kind == 5) Number = ReadNumber(reader);
                if (Kind != 4) Address = Hex(Take(reader, 4));
                if (Kind <= 2 || Kind == 5)
                {
                    Device = reader.ReadByte();
                    Require(Device >= 1 && Device <= 4);
                    Name = NameOf(reader);
                }
                if (Kind != 5) Number = ReadNumber(reader);
                if (Kind == 1) Take(reader, 16);
                if (Kind == 3 || Kind == 5)
                {
                    int count = Count(reader);
                    string previous = null;
                    for (int i = 0; i < count; i++)
                    {
                        string key = Hex(Take(reader, Kind == 3 ? 16 : 6));
                        Require(string.CompareOrdinal(previous, key) < 0);
                        if (Kind == 3) Keep.Add(key);
                        else Speakers.Add(key, Hex(Take(reader, 4)));
                        previous = key;
                    }
                }
                Require(reader.BaseStream.Position == body.Length);
            }
        }

        private static ulong ReadNumber(BinaryReader reader)
        {
            ulong number = 0;
            for (int i = 0; i < 8; i++) number = (number << 8) | reader.ReadByte();
            return number;
        }

        internal void Verify(byte[] key)
        {
            if (Kind == 1) return;
            string purpose = new[] { "", "", "JOIN", "REMOVE", "LEAVE", "STATUS" }[Kind];
            Require(ShareCrypto.Verify(key, "BTDS2-" + purpose, Body, Signature));
        }

        internal static ShareRecord Parse(byte[] raw)
        {
            int length = raw.Length - (raw[0] == 1 ? 0 : 64);
            Require(length >= 2);
            return new ShareRecord(raw.Take(length).ToArray(), raw.Skip(length).ToArray());
        }
    }

    internal sealed class ShareGroup
    {
        internal readonly string Id;
        internal readonly ShareRoster Roster;
        internal readonly Dictionary<string, ShareRecord> Joined, Status;
        internal readonly List<ShareRecord> Records;

        internal static ShareGroup Read(byte[] data, bool local = false)
        {
            ShareRecord.Require(local || data.Length <= ShareWire.MaxGroup);
            var records = new List<ShareRecord>();
            using (var reader = new BinaryReader(new MemoryStream(data)))
            {
                int count = ShareRecord.Count(reader);
                for (int i = 0; i < count; i++)
                {
                    var body = ShareRecord.Take(reader, ShareRecord.Count(reader));
                    var signature = ShareRecord.Take(reader, reader.ReadByte());
                    var record = new ShareRecord(body, signature);
                    if (records.Count != 0)
                        ShareRecord.Require(ShareCrypto.Compare(records.Last().Hash, record.Hash) < 0);
                    records.Add(record);
                }
                ShareRecord.Require(reader.BaseStream.Position == data.Length);
            }
            return new ShareGroup(records);
        }

        internal ShareGroup(IEnumerable<ShareRecord> input)
        {
            var distinct = new Dictionary<string, ShareRecord>();
            Joined = new Dictionary<string, ShareRecord>();
            Status = new Dictionary<string, ShareRecord>();
            foreach (var record in input)
            {
                string hash = ShareRecord.Hex(record.Hash);
                ShareRecord existing;
                if (distinct.TryGetValue(hash, out existing))
                {
                    ShareRecord.Require(existing.Body.SequenceEqual(record.Body));
                    if (ShareCrypto.Compare(existing.Signature, record.Signature) <= 0) continue;
                }
                distinct[hash] = record;
            }
            Records = distinct.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Value).ToList();
            ShareRecord.Require(Records.Count(x => x.Kind == 1) == 1);
            Id = Records.First(x => x.Kind == 1).Id;
            foreach (var r in Records.Where(x => x.Kind <= 2))
            {
                ShareRecord.Require(!Joined.ContainsKey(r.Id));
                Joined.Add(r.Id, r);
            }
            var cuts = new List<ShareRemoval>();
            var exits = new HashSet<string>();
            foreach (var r in Records)
            {
                ShareRecord.Require(r.Group == Id && Joined.ContainsKey(r.Id));
                if (r.Kind != 1)
                {
                    ShareRecord.Require(Joined.ContainsKey(r.Author));
                    r.Verify(Joined[r.Author].Signing);
                }
                if (r.Kind == 3) cuts.Add(new ShareRemoval(r.Author, r.Id, r.Keep));
                if (r.Kind == 4) exits.Add(r.Id);
                if (r.Kind == 5 && (!Status.ContainsKey(r.Id) || Status[r.Id].Number < r.Number))
                    Status[r.Id] = r;
            }
            Records.RemoveAll(r => r.Kind == 5 && Status[r.Id] != r);
            var members = Joined.Values.Select(r => new ShareMember(r.Id, r.Author,
                Status.ContainsKey(r.Id) ? Status[r.Id].Address : r.Address, r.Number,
                Status.ContainsKey(r.Id) ? Status[r.Id].Number : (ulong?)null));
            Roster = new ShareRoster(members, cuts, exits);
            ShareRecord.Require(Roster.Connected.Count == Joined.Count);
        }

        internal byte[] Pack(bool local = false)
        {
            using (var buffer = new MemoryStream())
            {
                buffer.WriteByte((byte)(Records.Count >> 8));
                buffer.WriteByte((byte)Records.Count);
                foreach (var record in Records)
                {
                    buffer.WriteByte((byte)(record.Body.Length >> 8));
                    buffer.WriteByte((byte)record.Body.Length);
                    buffer.Write(record.Body, 0, record.Body.Length);
                    buffer.WriteByte((byte)record.Signature.Length);
                    buffer.Write(record.Signature, 0, record.Signature.Length);
                }
                ShareRecord.Require(local || buffer.Length <= ShareWire.MaxGroup);
                return buffer.ToArray();
            }
        }

        internal ShareGroup Accept(string sender, ShareGroup incoming, Action overflow = null)
        {
            if (Id != incoming.Id || Roster.Standing(incoming.Roster, sender) != "member") return this;
            var next = new ShareGroup(Records.Concat(incoming.Records));
            if (next.Roster.Representatives.Count > 32 || next.Joined.Count > 129 ||
                next.Pack(true).Length > ShareWire.MaxGroup)
            {
                if (overflow != null) overflow();
                throw new InvalidDataException("Sharing capacity exceeded.");
            }
            return next;
        }
    }
}
