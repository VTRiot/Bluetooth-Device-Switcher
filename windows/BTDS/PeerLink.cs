using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Btds
{
    internal sealed class PeerReplyException : IOException
    {
        internal PeerReplyException(string message, IOException cause = null) : base(message, cause) { }
    }

    internal sealed class PeerConfig
    {
        public readonly string Local;
        public readonly Dictionary<string, byte[]> Peers = new Dictionary<string, byte[]>();
        public readonly Dictionary<string, string> Labels = new Dictionary<string, string>();

        public PeerConfig(string text)
        {
            string[] lines = Regex.Split(text.Trim(), "\\r\\n|\\n|\\r");
            if (lines.Length < 2 || lines.Length > 33) throw new FormatException();
            Local = TailAddress(lines[0].Trim());
            foreach (string line in lines.Skip(1))
            {
                string[] pair = new Regex(@"\s+").Split(line.Trim(), 3);
                if (pair.Length < 2 || !Regex.IsMatch(pair[1], @"\A[0-9a-fA-F]{64}\z")) throw new FormatException();
                string address = TailAddress(pair[0]);
                if (address == Local || Peers.ContainsKey(address)) throw new FormatException();
                Peers.Add(address, PeerLink.Decode(pair[1]));
                Labels.Add(address, pair.Length == 3 ? pair[2] : address);
            }
        }

        public bool HasTunnelAddress()
        {
            return TunnelAddresses().Contains(Local);
        }

        internal static IEnumerable<string> TunnelAddresses()
        {
            return NetworkInterface.GetAllNetworkInterfaces().Where(network =>
                network.OperationalStatus == OperationalStatus.Up &&
                (network.Name.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 network.Description.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0))
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Where(ip => ip.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(ip => ip.Address.ToString()).Distinct();
        }

        internal static string TailAddress(string value)
        {
            IPAddress address;
            if (!IPAddress.TryParse(value, out address) || address.AddressFamily != AddressFamily.InterNetwork ||
                value != address.ToString()) throw new FormatException();
            byte[] bytes = address.GetAddressBytes();
            if (bytes[0] != 100 || bytes[1] < 64 || bytes[1] > 127) throw new FormatException();
            return value;
        }
    }

    internal sealed class PeerLink : IDisposable
    {
        private const int DirectoryFrameLimit = 16384;
        private const int Port = 47683;
        private readonly TcpListener listener;
        private readonly object sync = new object();
        private TcpClient active;
        private volatile bool stopped;

        public PeerLink(PeerConfig config, Func<string, string, string> release, Func<string, string> status = null,
            Func<string, string, string, string> pin = null)
        {
            listener = new TcpListener(IPAddress.Parse(config.Local), Port);
            listener.Start();
            Task.Run(() => Listen(config, release, status, pin));
        }

        private void Listen(PeerConfig config, Func<string, string, string> release, Func<string, string> status,
            Func<string, string, string, string> pin)
        {
            while (!stopped)
            {
                try
                {
                    using (var client = listener.AcceptTcpClient())
                    {
                        lock (sync)
                        {
                            if (stopped) return;
                            active = client;
                        }
                        string peer = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                        byte[] key;
                        if (config.Peers.TryGetValue(peer, out key))
                            Respond(client.GetStream(), key, peer, release, status, () => DirectoryFor(config, peer), "PC", pin);
                    }
                }
                catch (IOException) { if (stopped) return; }
                catch (SocketException) { if (stopped) return; }
                catch (ObjectDisposedException) { if (stopped) return; }
                finally { lock (sync) { active = null; } }
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                stopped = true;
                listener.Stop();
                if (active != null) active.Dispose();
            }
        }

        public static string Request(PeerConfig config, string peer, string command, string address)
        {
            using (var client = new TcpClient(new IPEndPoint(IPAddress.Parse(config.Local), 0)))
            {
                var pending = client.BeginConnect(IPAddress.Parse(peer), Port, null, null);
                using (var signal = pending.AsyncWaitHandle)
                    if (!signal.WaitOne(3000)) throw new IOException("Peer connection timed out.");
                client.EndConnect(pending);
                return Exchange(client.GetStream(), config.Peers[peer], command, address);
            }
        }

        internal static Dictionary<string, string> RequestDirectory(PeerConfig config, string peer)
        {
            string result = Request(config, peer, "DIRECTORY", "000000000000");
            var found = new Dictionary<string, string>();
            string[] rows = Encoding.UTF8.GetString(Convert.FromBase64String(result.Substring(1))).Split('\n');
            foreach (string row in rows.Take(32))
            {
                int separator = row.IndexOf('\t');
                if (separator < 0) continue;
                string address = PeerConfig.TailAddress(row.Substring(0, separator));
                string label = row.Substring(separator + 1).Trim();
                if (address != config.Local && !config.Peers.ContainsKey(address) && label.Length > 0
                    && label.Length <= 80 && !label.Any(char.IsControl) && !found.ContainsKey(address))
                    found.Add(address, label);
            }
            return found;
        }

        internal static string Exchange(NetworkStream stream, byte[] key, string command, string address)
        {
            string challenge = Read(stream, 3000);
            if (!Regex.IsMatch(challenge, @"\ABTDS1 [0-9a-f]{32}\z")) throw new IOException("Invalid challenge.");
            string body = challenge.Substring(6) + " " + command + " " + address;
            string[] result;
            bool directory = command == "DIRECTORY";
            try
            {
                Send(stream, command + " " + address + " " + Sign(key, "request " + body));
                result = Read(stream, command == "RELEASE" || command.StartsWith("PIN_SET_", StringComparison.Ordinal)
                    ? 23000 : 4000, directory ? DirectoryFrameLimit : 128).Split(' ');
            }
            catch (IOException failed) { throw new PeerReplyException("Peer did not complete the exchange.", failed); }
            if (result.Length != 2 || !Regex.IsMatch(result[0], directory ? @"\AD[A-Za-z0-9+/]*={0,2}\z" : @"\A[A-Z_]{1,24}\z") ||
                !Matches(key, "response " + body + " " + result[0], result[1])) throw new PeerReplyException("Invalid response.");
            return result[0];
        }

        internal static void Respond(NetworkStream stream, byte[] key, string peer, Func<string, string, string> release,
            Func<string, string> status = null, Func<string> directory = null, string deviceKind = null,
            Func<string, string, string, string> pin = null)
        {
            byte[] nonce = new byte[16];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(nonce);
            string challenge = Hex(nonce);
            Send(stream, "BTDS1 " + challenge);
            string[] request = Read(stream, 3000).Split(' ');
            bool pinCommand = request.Length == 3 && pin != null
                && Regex.IsMatch(request[0], @"\APIN_(SET|CHECK|APPLY|VERIFY)_(OFF|100_[0-9]{1,3}_[0-9]{1,3}_[0-9]{1,3})\z");
            if (request.Length != 3 || (!pinCommand && request[0] != "PING" && request[0] != "RELEASE" && request[0] != "STATUS"
                && (request[0] != "DIRECTORY" || directory == null) && (request[0] != "DEVICE_TYPE" || deviceKind == null)) ||
                !Regex.IsMatch(request[1], @"\A[0-9A-F]{12}\z")) return;
            string body = challenge + " " + request[0] + " " + request[1];
            if (!Matches(key, "request " + body, request[2])) return;
            string result = pinCommand ? pin(peer, request[1], request[0])
                : request[0] == "DEVICE_TYPE" ? deviceKind : request[0] == "DIRECTORY" ? directory()
                : request[0] == "PING" ? "READY" : request[0] == "STATUS"
                ? (status == null ? "UNKNOWN" : status(request[1])) : release(peer, request[1]);
            Send(stream, result + " " + Sign(key, "response " + body + " " + result));
        }

        private static string DirectoryFor(PeerConfig config, string requester)
        {
            var rows = new StringBuilder();
            foreach (var entry in config.Labels)
            {
                if (entry.Key == requester) continue;
                string name = Regex.Replace(entry.Value, @"\p{Cc}", " ");
                rows.Append(entry.Key).Append('\t').Append(name, 0, Math.Min(name.Length, 80)).Append('\n');
            }
            return "D" + Convert.ToBase64String(Encoding.UTF8.GetBytes(rows.ToString()));
        }

        private static string Read(NetworkStream stream, int timeout, int limit = 128)
        {
            var clock = Stopwatch.StartNew();
            var line = new StringBuilder();
            while (line.Length < limit)
            {
                int remaining = timeout - (int)clock.ElapsedMilliseconds;
                if (remaining <= 0) throw new IOException("Peer deadline.");
                stream.ReadTimeout = remaining;
                int value = stream.ReadByte();
                if (value == '\n') return line.ToString();
                if (value < 32 || value > 126) throw new IOException("Invalid frame.");
                line.Append((char)value);
            }
            throw new IOException("Frame too long.");
        }

        private static void Send(NetworkStream stream, string line)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(line + "\n");
            stream.WriteTimeout = 3000;
            stream.Write(bytes, 0, bytes.Length);
        }

        private static bool Matches(byte[] key, string body, string supplied)
        {
            if (!Regex.IsMatch(supplied, @"\A[0-9a-f]{64}\z")) return false;
            string expected = Sign(key, body);
            int difference = 0;
            for (int index = 0; index < expected.Length; index++) difference |= expected[index] ^ supplied[index];
            return difference == 0;
        }

        private static string Sign(byte[] key, string input)
        {
            using (var mac = new HMACSHA256(key)) return Hex(mac.ComputeHash(Encoding.ASCII.GetBytes(input)));
        }

        private static string Hex(byte[] value)
        {
            return BitConverter.ToString(value).Replace("-", "").ToLowerInvariant();
        }

        internal static byte[] Decode(string value)
        {
            byte[] bytes = new byte[value.Length / 2];
            for (int index = 0; index < bytes.Length; index++) bytes[index] = Convert.ToByte(value.Substring(index * 2, 2), 16);
            return bytes;
        }
    }
}
