using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;

namespace Btds
{
    internal sealed class BluetoothDevice
    {
        public ulong Address;
        public string Name;
        public bool Connected;

        public override string ToString() { return Name; }
    }

    internal static class BluetoothDevices
    {
        public static List<BluetoothDevice> ReadPairedAudio()
        {
            var devices = new List<BluetoothDevice>();
            var search = new Search
            {
                Size = Marshal.SizeOf(typeof(Search)),
                Authenticated = true,
                Connected = true
            };
            var info = new DeviceInfo { Size = Marshal.SizeOf(typeof(DeviceInfo)) };
            IntPtr handle = BluetoothFindFirstDevice(ref search, ref info);
            if (handle == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 259) return devices; // ERROR_NO_MORE_ITEMS
                throw new Win32Exception(error);
            }
            try
            {
                do
                {
                    // Bluetooth Classic Class of Device major class 0x04: Audio/Video.
                    if (info.Authenticated && ((info.ClassOfDevice >> 8) & 0x1f) == 4)
                    {
                        devices.Add(new BluetoothDevice
                        {
                            Address = info.Address,
                            Name = string.IsNullOrWhiteSpace(info.Name) ? "名称なし" : info.Name,
                            Connected = info.Connected
                        });
                    }
                } while (BluetoothFindNextDevice(handle, ref info));
                int error = Marshal.GetLastWin32Error();
                if (error != 259) throw new Win32Exception(error);
            }
            finally { BluetoothFindDeviceClose(handle); }
            return devices.GroupBy(device => device.Address)
                .Select(group => group.OrderByDescending(device => device.Connected).First())
                .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Search
        {
            public int Size;
            public bool Authenticated;
            public bool Remembered;
            public bool Unknown;
            public bool Connected;
            public bool IssueInquiry;
            public byte TimeoutMultiplier;
            public IntPtr Radio;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemTime
        {
            public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DeviceInfo
        {
            public int Size;
            public ulong Address;
            public uint ClassOfDevice;
            public bool Connected;
            public bool Remembered;
            public bool Authenticated;
            public SystemTime LastSeen;
            public SystemTime LastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
            public string Name;
        }

        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstDevice(ref Search search, ref DeviceInfo info);

        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern bool BluetoothFindNextDevice(IntPtr handle, ref DeviceInfo info);

        [DllImport("bthprops.cpl")]
        private static extern bool BluetoothFindDeviceClose(IntPtr handle);
    }
}
