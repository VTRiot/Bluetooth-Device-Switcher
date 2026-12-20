"""Codex: run the Android and Windows peer codecs against each other on loopback.

Requires the local Android Studio JDK and .NET Framework compiler. Uses test
keys, temporary executables under android/build, and no Bluetooth or VPN.
"""

from pathlib import Path
import base64
import hashlib
import hmac
import os
import re
import socket
import subprocess
import tempfile
import time


ROOT = Path(__file__).resolve().parents[1]
CS = r"""
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Btds;
class WireTest {
    static int Main(string[] args) {
        if (args[0] == "invite-create") {
            var invite = PeerInvite.Create("100.64.20.1", "100.64.20.2", "Windows Desktop");
            if (args.Length == 2) invite.WriteFile(args[1]);
            else Console.Write(invite.Encode());
            return 0;
        }
        if (args[0] == "invite-filename") {
            Console.WriteLine(PeerInvite.Create("100.64.20.1", "100.64.20.2", "Test PC").FileName("Test Tablet+"));
            return 0;
        }
        if (args[0] == "invite-read") {
            try {
                var invite = PeerInvite.Parse(Console.In.ReadToEnd());
                Console.WriteLine(invite.Sender + " " + invite.Recipient + " " + invite.Label);
            } catch (FormatException) { Console.WriteLine("REJECTED"); }
            return 0;
        }
        if (args[0] == "config") {
            var config = new PeerConfig("100.64.20.1\n100.64.20.2 " + new string('a', 64) +
                " Windows Desktop\n100.64.20.3 " + new string('b', 64) + " Android Tablet");
            Console.WriteLine(string.Join(",", config.Labels.Values));
            return 0;
        }
        var key = new byte[32];
        key[0] = args[0] == "bad" ? (byte)9 : (byte)7;
        if (args[0] == "serve") {
            var directory = new PeerConfig("100.64.20.1\n100.64.20.2 " + new string('a', 64) +
                " Requesting client\n100.64.20.3 " + new string('b', 64) + " Other tablet");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            File.WriteAllText(args[1], ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
            try {
                using (var client = listener.AcceptTcpClient())
                    PeerLink.Respond(client.GetStream(), key, "loopback", (peer, address) => {
                        Console.WriteLine(address);
                        return address == "001122334455" ? "RELEASED" : "UNREGISTERED";
                    }, address => address == "001122334455" ? "CONNECTED" : "DISCONNECTED",
                    () => (string)typeof(PeerLink).GetMethod("DirectoryFor",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                        .Invoke(null, new object[] { directory, "100.64.20.2" }), "PC", (peer, address, command) => {
                            Console.WriteLine(command + " " + address);
                            return command.StartsWith("PIN_SET_", StringComparison.Ordinal) ? "PIN_SAVED" : "PIN_READY";
                        });
            } finally { listener.Stop(); }
            return 0;
        }
        using (var client = new TcpClient("127.0.0.1", int.Parse(args[1]))) {
            try { Console.WriteLine(PeerLink.Exchange(client.GetStream(), key, args[2], args[3])); }
            catch (IOException) { Console.WriteLine("REJECTED"); }
        }
        return 0;
    }
}
"""
JAVA = r"""
package com.btds.probe;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.file.Files;
import java.nio.file.Path;
import java.io.IOException;
public class WireTest {
    public static void main(String[] args) throws Exception {
        if (args[0].equals("invite-create")) {
            System.out.print(PeerInvite.create("100.64.20.2", "100.64.20.1", "Android Tablet").encode());
            return;
        }
        if (args[0].equals("invite-filename")) {
            System.out.println(PeerInvite.create("100.64.20.1", "100.64.20.2", "Test PC").fileName("Test Tablet+"));
            return;
        }
        if (args[0].equals("invite-read")) {
            try {
                var invite = PeerInvite.parse(new String(System.in.readAllBytes(), java.nio.charset.StandardCharsets.UTF_8));
                String config = PeerInvite.add("", invite.recipient(), invite.sender(), invite.key(), invite.label());
                if (invite.registration(config) != PeerInvite.Registration.SAME) throw new AssertionError("Existing key not recognized");
                String older = config.replace(invite.key(), invite.key().charAt(0) == 'a' ? "b".repeat(64) : "a".repeat(64));
                if (invite.registration(older) != PeerInvite.Registration.DIFFERENT || !invite.receiverConfig(older, true).equals(config))
                    throw new AssertionError("Changed key not recognized or updated");
                try {
                    invite.receiverConfig(older, false);
                    throw new AssertionError("Different key changed without confirmation");
                } catch (IllegalArgumentException expected) { }
                try {
                    PeerInvite.add(config, invite.recipient(), invite.sender(), invite.key(), invite.label());
                    throw new AssertionError("Duplicate invitation changed the existing entry");
                } catch (IllegalArgumentException expected) { }
                System.out.println(invite.sender() + " " + invite.recipient() + " " + invite.label());
            } catch (IllegalArgumentException invalid) { System.out.println("REJECTED"); }
            return;
        }
        if (args[0].equals("config")) {
            var config = new PeerLink.Config("100.64.20.1\n100.64.20.2 " + "a".repeat(64) +
                " Windows Desktop\n100.64.20.3 " + "b".repeat(64) + " Android Tablet");
            System.out.println(String.join(",", config.labels.values()));
            return;
        }
        byte[] key = new byte[32];
        key[0] = (byte) (args[0].equals("bad") ? 9 : 7);
        if (args[0].equals("serve")) {
            var directory = new PeerLink.Config("100.64.20.1\n100.64.20.2 " + "a".repeat(64) +
                    " Requesting client\n100.64.20.3 " + "b".repeat(64) + " Other tablet");
            try (ServerSocket listener = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"))) {
                Files.writeString(Path.of(args[1]), Integer.toString(listener.getLocalPort()));
                try (Socket client = listener.accept()) {
                    var respond = PeerLink.class.getDeclaredMethod("respond", Socket.class, byte[].class, String.class,
                            PeerLink.Release.class, PeerLink.Status.class, PeerLink.Config.class, String.class, PeerLink.Pin.class);
                    respond.setAccessible(true);
                    PeerLink.Release release = (peer, address) -> {
                        System.out.println(address);
                        return address.equals("001122334455") ? "RELEASED" : "UNREGISTERED";
                    };
                    PeerLink.Status status = address -> address.equals("001122334455") ? "CONNECTED" : "DISCONNECTED";
                    PeerLink.Pin pin = (peer, address, command) -> {
                        System.out.println(command + " " + address);
                        return command.startsWith("PIN_SET_") ? "PIN_SAVED" : "PIN_READY";
                    };
                    respond.invoke(null, client, key, "100.64.20.2", release, status, directory, "TABLET", pin);
                }
            }
            return;
        }
        try (Socket client = new Socket("127.0.0.1", Integer.parseInt(args[1]))) {
            try { System.out.println(PeerLink.exchange(client, key, args[2], args[3])); }
            catch (IOException expected) { System.out.println("REJECTED"); }
        }
    }
}
"""


def run_case(listener, client, folder, label, mode, command, address, expected, callback):
    port_file = folder / f"{label}.port"
    with subprocess.Popen([*listener, "serve", str(port_file)], stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, text=True) as server:
        try:
            deadline = time.monotonic() + 8
            port = ""
            while not port and server.poll() is None and time.monotonic() < deadline:
                if port_file.exists():
                    port = port_file.read_text().strip()
                if not port:
                    time.sleep(.05)
            assert port.isdecimal(), f"{label}: listener never supplied a port"
            if mode == "replay":
                key = bytes([7]) + bytes(31)
                request = f"{command} {address}"
                old_mac = hmac.new(key, f"request {'0' * 32} {request}".encode(), hashlib.sha256)
                with socket.create_connection(("127.0.0.1", int(port)), 4) as stream:
                    with stream.makefile("rb") as reader:
                        challenge = reader.readline(128)
                        assert challenge.startswith(b"BTDS1 ") and b"0" * 32 not in challenge
                        stream.sendall(f"{request} {old_mac.hexdigest()}\n".encode())
                        assert reader.readline(128) == b""
                response = "REJECTED"
            else:
                response = subprocess.check_output([*client, mode, port, command, address],
                                                   text=True, timeout=8).strip()
            seen, errors = server.communicate(timeout=8)
            assert server.returncode == 0, errors
            assert (response, seen.strip()) == (expected, callback), (label, response, seen)
            print(f"{label}: {response}")
        finally:
            if server.poll() is None:
                server.kill()


def main():
    work = ROOT / "android" / "build"
    work.mkdir(parents=True, exist_ok=True)
    folder = Path(tempfile.mkdtemp(prefix="wire-check-", dir=work))
    cs = folder / "WireTest.cs"
    java = folder / "WireTest.java"
    cs.write_text(CS, encoding="utf-8")
    java.write_text(JAVA, encoding="utf-8")
    csc = Path(os.environ["SystemRoot"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    jdk = Path(os.environ["ProgramFiles"]) / "Android/Android Studio/jbr/bin"
    windows = folder / "WireTest.exe"
    subprocess.run([str(csc), "/nologo", f"/out:{windows}", str(cs),
                    str(ROOT / "windows/BTDS/PeerLink.cs"),
                    str(ROOT / "windows/BTDS/PeerInvite.cs")], check=True, timeout=20)
    subprocess.run([str(jdk / "javac.exe"), "-d", str(folder), str(java),
                    str(ROOT / "android/app/src/main/java/com/btds/probe/PeerLink.java"),
                    str(ROOT / "android/app/src/main/java/com/btds/probe/PeerInvite.java")],
                   check=True, timeout=20)
    android = [str(jdk / "java.exe"), "-cp", str(folder), "com.btds.probe.WireTest"]
    for app in ([str(windows)], android):
        name = subprocess.check_output([*app, "invite-filename"], text=True, timeout=8).strip()
        assert re.fullmatch(r"BTDS_Test-PC_to_Test-Tablet_\d{6}_\d{4}\.btds", name), name
    print("invite filename and timestamp: verified")
    for source, receiver, expected in [
        ([str(windows)], android, "100.64.20.1 100.64.20.2 Windows Desktop"),
        (android, [str(windows)], "100.64.20.2 100.64.20.1 Android Tablet"),
    ]:
        invite = subprocess.check_output([*source, "invite-create"], text=True, timeout=8)
        read = subprocess.check_output([*receiver, "invite-read"], input=invite, text=True, timeout=8).strip()
        assert read == expected, read
        fields = invite.splitlines()
        fields[3] = "0"
        expired = subprocess.check_output([*receiver, "invite-read"], input="\n".join(fields),
                                          text=True, timeout=8).strip()
        assert expired == "REJECTED", expired
        print("invite cross-platform and expiry: verified")
    exported = folder / "BTDS-invite.btds"
    subprocess.run([str(windows), "invite-create", str(exported)], check=True, timeout=8)
    file_invite = exported.read_text(encoding="utf-8")
    imported = subprocess.check_output([*android, "invite-read"], input=file_invite,
                                       text=True, timeout=8).strip()
    assert imported == "100.64.20.1 100.64.20.2 Windows Desktop", imported
    print("exported Windows invitation file accepted by Android")
    for name, listener, client in [("windows", [str(windows)], android),
                                   ("android", android, [str(windows)])]:
        labels = subprocess.check_output([*listener, "config"], text=True, timeout=8).strip()
        assert set(labels.split(",")) == {"Windows Desktop", "Android Tablet"}
        print(f"{name}-multi-peer: verified")
        run_case(listener, client, folder, f"{name}-ping", "good", "PING",
                 "001122334455", "READY", "")
        run_case(listener, client, folder, f"{name}-connected", "good", "STATUS",
                 "001122334455", "CONNECTED", "")
        run_case(listener, client, folder, f"{name}-disconnected", "good", "STATUS",
                 "001122334466", "DISCONNECTED", "")
        run_case(listener, client, folder, f"{name}-device-type", "good", "DEVICE_TYPE",
                 "000000000000", "PC" if name == "windows" else "TABLET", "")
        run_case(listener, client, folder, f"{name}-device-type-bad-key", "bad", "DEVICE_TYPE",
                 "000000000000", "REJECTED", "")
        run_case(listener, client, folder, f"{name}-status-bad-key", "bad", "STATUS",
                 "001122334455", "REJECTED", "")
        for action, target, expected in [("SET", "100_64_20_3", "PIN_SAVED"), ("CHECK", "100_64_20_3", "PIN_READY"),
                                         ("APPLY", "OFF", "PIN_READY"), ("VERIFY", "100_64_20_3", "PIN_READY")]:
            command = f"PIN_{action}_{target}"
            run_case(listener, client, folder, f"{name}-pin-{action.lower()}", "good", command,
                     "001122334455", expected, f"{command} 001122334455")
        run_case(listener, client, folder, f"{name}-pin-invalid", "good", "PIN_SET_UNKNOWN",
                 "001122334455", "REJECTED", "")
        directory = "D" + base64.b64encode(b"100.64.20.3\tOther tablet\n").decode("ascii")
        run_case(listener, client, folder, f"{name}-directory", "good", "DIRECTORY",
                 "000000000000", directory, "")
        run_case(listener, client, folder, f"{name}-directory-bad-key", "bad", "DIRECTORY",
                 "000000000000", "REJECTED", "")
        run_case(listener, client, folder, f"{name}-release", "good", "RELEASE",
                 "001122334455", "RELEASED", "001122334455")
        run_case(listener, client, folder, f"{name}-unregistered", "good", "RELEASE",
                 "001122334466", "UNREGISTERED", "001122334466")
        run_case(listener, client, folder, f"{name}-bad-key", "bad", "RELEASE",
                 "001122334455", "REJECTED", "")
        run_case(listener, client, folder, f"{name}-replay", "replay", "RELEASE",
                 "001122334455", "REJECTED", "")


if __name__ == "__main__":
    main()
