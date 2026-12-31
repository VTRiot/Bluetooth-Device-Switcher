using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Btds
{
    internal sealed class ShareServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly HashSet<TcpClient> active = new HashSet<TcpClient>();
        private readonly LinkedList<TcpClient> waiting = new LinkedList<TcpClient>();
        private readonly HashSet<TcpClient> unknown = new HashSet<TcpClient>();
        private readonly Func<SharePeers> table;
        private readonly Action<string, NetworkStream, string> share;
        private readonly Func<string, string, Func<bool>, string> release;
        private readonly Func<string, string> status;
        private readonly Func<string, string, string, string> pin;
        internal Action<string,string> Requested;
        private bool stopped;
        private readonly Func<TcpClient, string> source;
        internal bool Busy { get { lock (active) return active.Count != 0; } }

        internal ShareServer(IPEndPoint bind, Func<SharePeers> table, Action<string, NetworkStream, string> share,
            Func<string, string, Func<bool>, string> release, Func<string, string> status, Func<string, string, string, string> pin,
            Func<TcpClient, string> source = null)
        {
            this.source = source;
            this.table = table;
            this.share = share;
            this.status = status;
            this.release = release;
            this.pin = pin;
            listener = new TcpListener(bind);
            listener.Start();
            Task.Run((Action)Listen);
        }

        internal IPEndPoint Endpoint { get { return (IPEndPoint)listener.LocalEndpoint; } }

        private void Listen()
        {
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }
                string address;
                try
                {
                    address = source == null ? ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString() : source(client);
                }
                catch (IOException) { client.Dispose(); continue; }
                catch (SocketException) { client.Dispose(); continue; }
                lock (active)
                {
                    bool known = table().Keys(address).Length != 0;
                    if (stopped || !known && unknown.Count >= 2) { client.Dispose(); continue; }
                    if (active.Count >= 64)
                    {
                        if (waiting.Count == 0) { client.Dispose(); continue; }
                        var oldest = waiting.First.Value;
                        waiting.RemoveFirst();
                        active.Remove(oldest);
                        unknown.Remove(oldest);
                        oldest.Dispose();
                    }
                    active.Add(client);
                    waiting.AddLast(client);
                    if (!known) unknown.Add(client);
                }
                Task.Run(() => Respond(client, address));
            }
        }

        private void Respond(TcpClient client, string peer)
        {
            try
            {
                using (client)
                {
                    var keys = table().Keys(peer);
                    var stream = client.GetStream();
                    stream.ReadTimeout = 3000;
                    using (var timeout = new System.Threading.Timer(_ =>
                    {
                        lock (active) if (waiting.Contains(client)) client.Dispose();
                    }, null, 3000, System.Threading.Timeout.Infinite))
                    {
                    PeerLink.Respond(stream, keys.FirstOrDefault(), peer, null, status, null, "PC", pin,
                        keys.Skip(1).FirstOrDefault(), key =>
                        {
                            lock (active) waiting.Remove(client);
                            return table().Keys(peer).Any(k => k.SequenceEqual(key));
                        },
                        (connection, challenge) => share(peer, connection, challenge), release, Requested);
                    }
                }
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
            catch (CryptographicException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                lock (active)
                {
                    active.Remove(client);
                    waiting.Remove(client);
                    unknown.Remove(client);
                }
            }
        }

        public void Dispose()
        {
            lock (active)
            {
                stopped = true;
                listener.Stop();
                foreach (var client in active) client.Dispose();
            }
        }
    }
}
