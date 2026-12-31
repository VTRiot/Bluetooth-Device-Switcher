using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Btds
{
    internal static class PeerHandoff
    {
        public static string Release(ulong address, Func<bool> authorized = null)
        {
            BluetoothDevice device = FindPaired(address);
            if (device == null) return "UNREGISTERED";
            if (device.Connected)
            {
                if (authorized != null && !authorized()) return "UNAVAILABLE";
                if (NativeBluetoothDisconnect.Request(address) != 0) return "UNAVAILABLE";
            }

            var clock = Stopwatch.StartNew();
            long detachedSince = -1;
            while (clock.ElapsedMilliseconds < 7500)
            {
                device = FindPaired(address);
                if (device == null) return "UNAVAILABLE";
                long elapsed = clock.ElapsedMilliseconds;
                if (device.Connected) detachedSince = -1;
                else if (detachedSince < 0) detachedSince = elapsed;
                else if (elapsed - detachedSince >= 1000) return "RELEASED";
                Thread.Sleep(200);
            }
            return "UNAVAILABLE";
        }

        public static BluetoothDevice FindPaired(ulong address)
        {
            return BluetoothDevices.ReadPairedAudio().SingleOrDefault(device => device.Address == address);
        }

        public static string FindConnector()
        {
            string bundled = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BluetoothDevicePairing");
            if (File.Exists(Path.Combine(bundled, "BluetoothDevicePairing.zip"))) return bundled;
            string development = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "..", "..", "android", "build", "windows-bt-cli-v14-a0a41775"));
            return File.Exists(Path.Combine(development, "BluetoothDevicePairing.zip")) ? development : null;
        }

        public static string Connect(string address, string directory)
        {
            string result = RunConnector("Connect", address, directory);
            if (result != "UNAVAILABLE" && result != "CONNECT_REJECTED" && result != "LINK_UNCONFIRMED")
                return result;

            // A detached speaker may still be settling after the former link disappears.
            // Revalidate pairing before a single follow-up; the script routes an already connected device.
            if (directory == null || FindPaired(Convert.ToUInt64(address, 16)) == null) return result;
            Thread.Sleep(750);
            return RunConnector("Connect", address, directory);
        }

        public static string Preflight(string address, string directory)
        {
            if (directory == null) return "CONNECTOR_MISSING";
            return RunConnector("Preflight", address, directory);
        }

        public static string ConnectAfterRelease(string address, string directory, Func<string> releaseSource)
        {
            if (directory == null) return "CONNECTOR_MISSING";
            return RunConnector("Connect", address, directory, releaseSource);
        }

        private static string RunConnector(string operation, string address, string directory, Func<string> releaseSource = null)
        {
            string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Measure-BluetoothAudio.ps1");
            string powerShell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string arguments = "-NoProfile -NonInteractive -File \"" + script + "\" -Operation " + operation
                + " -DeviceAddress " + address + " -ResultCodeOnly";
            if (operation == "Connect") arguments += " -SelectOutput";
            if (releaseSource != null) arguments += " -WaitForSource";
            if (directory != null) arguments += " -ReleaseDirectory \"" + directory.TrimEnd('\\') + "\"";
            var start = new ProcessStartInfo(powerShell, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = releaseSource != null,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var process = Process.Start(start))
            {
                var errors = process.StandardError.ReadToEndAsync();
                string firstLine = null;
                if (releaseSource != null)
                {
                    var first = process.StandardOutput.ReadLineAsync();
                    if (!first.Wait(25000))
                    {
                        StopConnector(process);
                        return "CONNECT_TIMED_OUT";
                    }
                    firstLine = first.Result;
                    if (firstLine == "PREPARED")
                    {
                        string release;
                        try { release = releaseSource(); }
                        catch
                        {
                            process.StandardInput.Close();
                            StopConnector(process);
                            throw;
                        }
                        if (release != "RELEASED")
                        {
                            process.StandardInput.Close();
                            StopConnector(process);
                            return release;
                        }
                        process.StandardInput.WriteLine("CONNECT");
                    }
                    process.StandardInput.Close();
                }
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(50000))
                {
                    StopConnector(process);
                    return "CONNECT_TIMED_OUT";
                }
                if (!output.Wait(1000) || !errors.Wait(1000)) return "UNAVAILABLE";
                string result = firstLine == null || firstLine == "PREPARED"
                    ? output.Result.Trim() : (firstLine + "\n" + output.Result).Trim();
                if (process.ExitCode == 0)
                {
                    if (operation == "Preflight") return result == "READY" ? result : "UNAVAILABLE";
                    return result == "ROUTED" || result == "LINK_ONLY" ? result : "UNAVAILABLE";
                }
                if (result == "CONNECT_TIMED_OUT" || result == "CONNECT_REJECTED" || result == "CONNECT_PATH_UNVERIFIED"
                    || result == "LINK_UNCONFIRMED" || result == "CONNECTOR_INVALID" || result == "SOURCE_NOT_RELEASED") return result;
                return string.IsNullOrWhiteSpace(errors.Result) ? "UNAVAILABLE" : "WINDOWS_QUERY_FAILED";
            }
        }

        private static void StopConnector(Process process)
        {
            if (process.WaitForExit(500)) return;
            try { process.Kill(); } catch (InvalidOperationException) { }
        }
    }
}
