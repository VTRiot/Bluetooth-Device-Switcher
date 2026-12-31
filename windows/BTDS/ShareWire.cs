using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Btds
{
    internal static class ShareWire
    {
        internal const int MaxFrame = 262144, MaxGroup = 262042;

        internal static int Length(byte[] header)
        {
            if (header.Length != 4 || header[0] != 0) throw new InvalidDataException();
            int length = (header[1] << 16) | (header[2] << 8) | header[3];
            if (length < 2 || length > MaxFrame - 4) throw new InvalidDataException();
            return length;
        }

        private static byte[] ReadExact(Stream stream, int length)
        {
            var bytes = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int count = stream.Read(bytes, offset, length - offset);
                if (count == 0) throw new EndOfStreamException();
                offset += count;
            }
            return bytes;
        }

        internal static byte[] Read(Stream stream)
        {
            var header = ReadExact(stream, 4);
            return ShareCrypto.Concat(header, ReadExact(stream, Length(header)));
        }

        private static byte[] Packet(byte[] data)
        {
            if (data.Length > MaxFrame - 4) throw new InvalidDataException();
            int n = data.Length;
            return ShareCrypto.Concat(new byte[] { 0, (byte)(n >> 16), (byte)(n >> 8), (byte)n }, data);
        }

        private static void Check(byte[] data, byte[] request)
        {
            if (data.Length < 2 || data[1] != 2) throw new InvalidDataException();
            int tag = data[0], size = data.Length - 2;
            int prior = request == null ? 0 : request[0];
            bool valid = (tag == 0x11 && prior == 0 || tag == 0x12 && prior == 0x11) && size >= 283 && size <= 362
                || tag == 0x20 && prior == 0 && size >= 66 && size <= MaxGroup + 64
                || (tag == 0x21 || tag == 0x22) && prior == 0x20 && size >= 2 && size <= MaxGroup
                || tag == 0x30 && prior == 0 && size == 49 && data[50] <= 3
                || tag == 0x31 && prior == 0x30 && size == 1 && data[2] <= 3
                || tag == 0x32 && (prior == 0 || prior == 0x30) && size >= 50 && size <= MaxGroup + 48
                || tag == 0x33 && prior == 0x32 && size == 1 && data[2] == 3;
            if (!valid) throw new InvalidDataException();
        }

        internal static byte[] Seal(byte[] data, byte[] key, byte[] greeting, byte[] request)
        {
            Check(data, request);
            if (data[0] < 0x20) return Packet(data);
            if (key.Length != 32 || greeting.Length != 32) throw new InvalidDataException();
            string purpose = (data[0] < 0x30 ? "SYNC" : "ADD") + (request == null ? "-Q" : "-R");
            var input = ShareCrypto.Concat(ShareCrypto.Domain(purpose), greeting,
                request == null ? new byte[0] : ShareCrypto.Hash(request), ShareCrypto.Hash(data));
            return Packet(ShareCrypto.Concat(data, ShareCrypto.Mac(key, input)));
        }

        internal static byte[] Open(byte[] packet, byte[] key, byte[] greeting, byte[] request)
        {
            if (Length(packet.Take(4).ToArray()) != packet.Length - 4) throw new InvalidDataException();
            var data = packet.Skip(4).Take(packet.Length - (packet[4] < 0x20 ? 4 : 36)).ToArray();
            var canonical = Seal(data, key, greeting, request);
            int difference = 0;
            for (int i = 0; i < packet.Length; i++) difference |= packet[i] ^ canonical[i];
            if (difference != 0) throw new CryptographicException();
            return data;
        }
    }
}
