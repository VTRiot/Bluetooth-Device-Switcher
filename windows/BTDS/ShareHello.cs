using System;
using System.IO;
using System.Linq;

namespace Btds
{
    internal sealed class ShareHello
    {
        internal readonly byte[] Signing, Exchange, Hash;
        internal readonly string Group, Id, Address, Name;
        internal readonly int Count, Device;

        internal static byte[] Create(System.Security.Cryptography.ECDsaCng signer,
            System.Security.Cryptography.ECDiffieHellmanCng exchange, string group, string self,
            int count, string address, int device, string name, ShareHello previous)
        {
            byte tag = (byte)(previous == null ? 16 : previous.Name == null ? 17 : 18);
            var nonce = new byte[16];
            using (var random = System.Security.Cryptography.RandomNumberGenerator.Create()) random.GetBytes(nonce);
            var fields = tag == 16 ? PeerLink.Decode(address) : ShareCore.Details(address, device, name);
            var body = ShareCrypto.Concat(new byte[] { tag, 2 }, PeerLink.Decode(group), PeerLink.Decode(self),
                tag == 16 ? new byte[0] : new byte[] { 0, (byte)count },
                ShareCore.Point(signer.Key), ShareCore.Point(exchange.Key), fields, nonce,
                previous == null ? new byte[0] : previous.Hash);
            var purpose = tag == 16 ? "QR" : tag == 17 ? "OFFER" : "ACCEPT";
            return ShareCrypto.Concat(body, ShareCrypto.Sign(signer, "BTDS2-" + purpose, body));
        }

        internal static bool DisplayAdds(ShareHello offer, ShareHello accept)
        {
            ShareRecord.Require(offer.Count < 2 || accept.Count < 2 || offer.Group == accept.Group);
            return accept.Count >= offer.Count;
        }

        internal static ShareHello Qr(string encoded)
        {
            byte[] bytes = Convert.FromBase64String(encoded);
            ShareRecord.Require(bytes.Length == 248 && Convert.ToBase64String(bytes) == encoded);
            return new ShareHello(bytes, null);
        }

        internal ShareHello(byte[] bytes, ShareHello previous)
        {
            Hash = ShareCrypto.Hash(bytes);
            using (var reader = new BinaryReader(new MemoryStream(bytes)))
            {
                int tag = reader.ReadByte();
                ShareRecord.Require(tag == (previous == null ? 16 : previous.Name == null ? 17 : 18)
                    && reader.ReadByte() == 2);
                Group = ShareRecord.Hex(ShareRecord.Take(reader, 16));
                Id = ShareRecord.Hex(ShareRecord.Take(reader, 16));
                if (tag != 16) Count = ShareRecord.Count(reader);
                string zero = new string('0', 32);
                ShareRecord.Require((Group == zero) == (Id == zero) && Count <= 32 && (Group != zero || Count == 0));
                Signing = ShareRecord.Take(reader, 65);
                Exchange = ShareRecord.Take(reader, 65);
                ShareRecord.Require(ShareCrypto.ValidPoint(Signing) && ShareCrypto.ValidPoint(Exchange)
                    && !Signing.SequenceEqual(Exchange));
                Address = ShareRecord.Hex(ShareRecord.Take(reader, 4));
                if (tag != 16)
                {
                    Device = reader.ReadByte();
                    ShareRecord.Require(Device >= 1 && Device <= 4);
                    Name = ShareRecord.NameOf(reader);
                }
                ShareRecord.Take(reader, 16);
                if (tag != 16) ShareRecord.Require(ShareRecord.Take(reader, 32).SequenceEqual(previous.Hash));
                var signature = ShareRecord.Take(reader, 64);
                ShareRecord.Require(reader.BaseStream.Position == bytes.Length);
                var purpose = tag == 16 ? "QR" : tag == 17 ? "OFFER" : "ACCEPT";
                ShareRecord.Require(ShareCrypto.Verify(Signing, "BTDS2-" + purpose,
                    bytes.Take(bytes.Length - 64).ToArray(), signature));
            }
        }

        internal static byte[] Transcript(ShareHello qr, ShareHello offer, ShareHello accept)
        {
            ShareRecord.Require(qr.Signing.SequenceEqual(accept.Signing) &&
                qr.Exchange.SequenceEqual(accept.Exchange) && qr.Address == accept.Address);
            return ShareCrypto.Concat(qr.Hash, offer.Hash, accept.Hash);
        }

        internal static string Display(byte[] transcript)
        {
            var hash = ShareCrypto.Hash(ShareCrypto.Concat(ShareCrypto.Domain("CHECK"), transcript));
            return string.Join(" ", Enumerable.Range(0, 4).Select(i =>
                ShareRecord.Hex(hash.Skip(i * 2).Take(2).ToArray()).ToLowerInvariant()));
        }
    }
}
