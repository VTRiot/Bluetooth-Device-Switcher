using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Btds
{
    internal static class Taildrop
    {
        internal const int SendTimeoutSeconds = 45;

        internal sealed class Target
        {
            internal string Address, Name;
            internal bool Introduced;
            public override string ToString() { return Name + "  ·  " + Address + (Introduced ? "  ·  BTDS から紹介" : ""); }
        }

        internal static Target[] Targets()
        {
            var targets = new List<Target>();
            foreach (string line in Run("file cp --targets", 15000).Split('\n'))
            {
                var match = Regex.Match(line.Trim(), @"\A(\S+)\s+(\S+)\z");
                if (!match.Success) continue;
                string address;
                try { address = PeerConfig.TailAddress(match.Groups[1].Value); }
                catch (FormatException) { continue; }
                targets.Add(new Target { Address = address, Name = match.Groups[2].Value });
            }
            return targets.OrderBy(target => target.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        internal static void Send(PeerInvite invite, string fileName)
        {
            string staged = Path.GetTempFileName();
            try
            {
                invite.WriteFile(staged);
                Run("file cp --update-interval=0 --name \"" + fileName + "\"" +
                    " \"" + staged + "\" " + invite.Recipient + ":", SendTimeoutSeconds * 1000);
            }
            finally
            {
                try { File.Delete(staged); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static string Run(string arguments, int timeoutMilliseconds)
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
            if (!File.Exists(path)) throw new IOException("Windows で Tailscale をインストールしてください。");
            var start = new ProcessStartInfo(path, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            try
            {
                using (var process = Process.Start(start))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    process.BeginErrorReadLine();
                    if (!process.WaitForExit(timeoutMilliseconds))
                    {
                        try { process.Kill(); }
                        catch (InvalidOperationException) { }
                        throw new IOException("Tailscale の応答がありません。相手の Tailscale を確認するか、招待をファイルに保存してください。");
                    }
                    if (process.ExitCode != 0) throw new IOException("Tailscale の接続とファイル送信が有効かを確認してください。");
                    return output.GetAwaiter().GetResult();
                }
            }
            catch (Win32Exception) { throw new IOException("Tailscale を起動できませんでした。"); }
        }
    }
}
