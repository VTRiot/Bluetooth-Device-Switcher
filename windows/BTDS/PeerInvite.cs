using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Btds
{
    internal sealed class PeerInvite
    {
        private const string Header = "BTDS-INVITE-1";
        private const int LifetimeSeconds = 1800;
        internal const int MaxBytes = 1024;
        internal readonly string Sender, Recipient, Key, Label;
        private readonly long expires;

        private PeerInvite(string sender, string recipient, string key, string label, long expires)
        {
            Sender = PeerConfig.TailAddress(sender);
            Recipient = PeerConfig.TailAddress(recipient);
            if (Sender == Recipient || !Regex.IsMatch(key, @"\A[0-9a-f]{64}\z")
                || label.Length == 0 || label.Length > 80 || label.Any(char.IsControl)) throw new FormatException();
            Key = key;
            Label = label;
            this.expires = expires;
        }

        internal static PeerInvite Create(string sender, string recipient, string label, string existingKey = null)
        {
            if (existingKey == null)
            {
                var key = new byte[32];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(key);
                existingKey = BitConverter.ToString(key).Replace("-", "").ToLowerInvariant();
            }
            return new PeerInvite(sender, recipient, existingKey,
                label.Trim(), DateTimeOffset.UtcNow.ToUnixTimeSeconds() + LifetimeSeconds);
        }

        internal string Encode()
        {
            return string.Join("\n", Header, Sender, Recipient, expires.ToString(CultureInfo.InvariantCulture), Key, Label);
        }

        internal string FileName(string recipientLabel)
        {
            string when = DateTimeOffset.FromUnixTimeSeconds(expires - LifetimeSeconds).ToLocalTime()
                .ToString("yyMMdd_HHmm", CultureInfo.InvariantCulture);
            return "BTDS_" + FilePart(Label) + "_to_" + FilePart(recipientLabel) + "_" + when + ".btds";
        }

        private static string FilePart(string value)
        {
            string clean = Regex.Replace(value.Normalize(NormalizationForm.FormKC), @"[^\p{L}\p{Nd}]+", "-").Trim('-');
            if (clean.Length == 0) return "device";
            return clean.Substring(0, Math.Min(40, clean.Length)).TrimEnd('-');
        }

        internal void WriteFile(string path)
        {
            File.WriteAllText(path, Encode(), new UTF8Encoding(false));
        }

        internal static PeerInvite Parse(string input)
        {
            string[] fields = input.TrimEnd('\r', '\n').Replace("\r\n", "\n").Split('\n');
            long expiry;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (input.Length > MaxBytes || fields.Length != 6 || fields[0] != Header
                || !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out expiry)
                || expiry < now || expiry > now + LifetimeSeconds + 60) throw new FormatException();
            return new PeerInvite(fields[1], fields[2], fields[4], fields[5], expiry);
        }
    }
}
