using System;
using System.IO;
using System.Security.Cryptography;

namespace Btds
{
    // One owner per store. Journal contains a complete replacement, including revocations.
    internal interface ShareStorage
    {
        byte[] Load();
        void Commit(byte[] state, Action publishRevocation, Action<int> checkpoint = null);
    }

    internal sealed class ShareStore : ShareStorage
    {
        private readonly string file;
        private readonly object gate = new object();

        internal ShareStore(string directory)
        {
            file = Path.Combine(directory, "share-v2");
        }

        internal bool Exists { get { return File.Exists(file) || File.Exists(file + ".pending"); } }

        private static void Write(string path, byte[] data)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N");
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(data, 0, data.Length);
                output.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        private void Recover()
        {
            string pending = file + ".pending";
            if (!File.Exists(pending)) return;
            var data = File.ReadAllBytes(pending);
            if (data.Length == 0) return;
            Write(file, data);
            Write(pending, new byte[0]);
        }

        public byte[] Load()
        {
            lock (gate)
            {
                Recover();
                return File.Exists(file) ? ProtectedData.Unprotect(File.ReadAllBytes(file), null,
                    DataProtectionScope.CurrentUser) : null;
            }
        }

        public void Commit(byte[] state, Action publishRevocation, Action<int> checkpoint = null)
        {
            lock (gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                Recover();
                var data = ProtectedData.Protect(state, null, DataProtectionScope.CurrentUser);
                Write(file + ".pending", data);
                publishRevocation();
                if (checkpoint != null) checkpoint(1);
                Write(file, data);
                if (checkpoint != null) checkpoint(2);
                Write(file + ".pending", new byte[0]);
            }
        }
    }
}
