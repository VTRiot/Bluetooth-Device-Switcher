using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Btds
{
    internal static class ShareCrypto
    {
        private static readonly byte[] Order = PeerLink.Decode(
            "ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551");
        private static readonly byte[] HalfOrder = PeerLink.Decode(
            "7fffffff800000007fffffffffffffffde737d56d38bcf4279dce5617e3192a8");

        internal static byte[] Hash(byte[] bytes)
        {
            using (var hash = SHA256.Create()) return hash.ComputeHash(bytes);
        }

        internal static byte[] Id(byte[] publicKey)
        {
            return Hash(Concat(Domain("ID"), publicKey)).Take(16).ToArray();
        }

        private static byte[] Digest(string purpose, byte[] body)
        {
            return Hash(Encoding.ASCII.GetBytes(purpose + "\0").Concat(body).ToArray());
        }

        private static byte[] PublicBlob(byte[] point, byte algorithm)
        {
            if (point.Length != 65 || point[0] != 4) throw new CryptographicException();
            return new byte[] { 69, 67, algorithm, 49, 32, 0, 0, 0 }.Concat(point.Skip(1)).ToArray();
        }

        internal static bool ValidPoint(byte[] point)
        {
            try
            {
                using (var key = CngKey.Import(PublicBlob(point, 83), CngKeyBlobFormat.EccPublicBlob)) return true;
            }
            catch (CryptographicException) { return false; }
        }

        internal static byte[] Sign(ECDsaCng signer, string purpose, byte[] body)
        {
            var signature = signer.SignHash(Digest(purpose, body));
            if (signature.Length != 64) throw new CryptographicException();
            if (Compare(signature.Skip(32).ToArray(), HalfOrder) > 0)
            {
                int borrow = 0;
                for (int i = 31; i >= 0; i--)
                {
                    int value = Order[i] - signature[32 + i] - borrow;
                    signature[32 + i] = (byte)value;
                    borrow = value < 0 ? 1 : 0;
                }
            }
            return signature;
        }

        internal static int Compare(byte[] left, byte[] right)
        {
            for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
                if (left[i] != right[i]) return left[i].CompareTo(right[i]);
            return left.Length - right.Length;
        }

        internal static bool Verify(byte[] point, string purpose, byte[] body, byte[] signature)
        {
            if (signature.Length != 64 || Compare(signature.Skip(32).ToArray(), HalfOrder) > 0) return false;
            try
            {
                using (var key = CngKey.Import(PublicBlob(point, 83), CngKeyBlobFormat.EccPublicBlob))
                using (var verifier = new ECDsaCng(key))
                    return verifier.VerifyHash(Digest(purpose, body), signature);
            }
            catch (CryptographicException) { return false; }
        }

        internal static byte[] Agreement(ECDiffieHellmanCng local, byte[] remote)
        {
            using (var key = CngKey.Import(PublicBlob(remote, 75), CngKeyBlobFormat.EccPublicBlob))
            {
                local.KeyDerivationFunction = ECDiffieHellmanKeyDerivationFunction.Hash;
                local.HashAlgorithm = CngAlgorithm.Sha256;
                local.SecretPrepend = null;
                local.SecretAppend = null;
                return local.DeriveKeyMaterial(key);
            }
        }

        internal static byte[] Mac(byte[] key, byte[] bytes)
        {
            using (var mac = new HMACSHA256(key)) return mac.ComputeHash(bytes);
        }

        internal static byte[] Concat(params byte[][] inputs)
        {
            return inputs.SelectMany(x => x).ToArray();
        }

        internal static byte[] Domain(string purpose)
        {
            return Encoding.ASCII.GetBytes("BTDS2-" + purpose + "\0");
        }

        internal static byte[] Pair(byte[] ikm, byte[] group, byte[] a, byte[] b, string purpose)
        {
            if (group.Length != 16 || a.Length != 16 || b.Length != 16 || Compare(a, b) == 0 ||
                (purpose != "PAIR" && purpose != "SYNC")) throw new CryptographicException();
            bool first = Compare(a, b) < 0;
            return Expand(ikm, group, Concat(Domain(purpose), first ? a : b, first ? b : a));
        }

        internal static byte[] Add(byte[] ikm, byte[] transcript)
        {
            if (transcript.Length != 32) throw new CryptographicException();
            return Expand(ikm, transcript, Encoding.ASCII.GetBytes("BTDS2-ADD"));
        }

        private static byte[] Expand(byte[] ikm, byte[] salt, byte[] info)
        {
            if (ikm.Length != 32) throw new CryptographicException();
            var prk = Mac(salt, ikm);
            try { return Mac(prk, Concat(info, new byte[] { 1 })); }
            finally { Array.Clear(prk, 0, prk.Length); }
        }
    }
}
