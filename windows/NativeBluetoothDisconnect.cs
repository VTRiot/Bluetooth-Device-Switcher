// Codex feasibility probe. The caller must first identify one paired Classic device.
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class NativeBluetoothDisconnect
{
    // bthioctl.h: BTH_CTL(0x03), FILE_DEVICE_BLUETOOTH, buffered, any access.
    private const uint DisconnectDevice = (0x41u << 16) | (0x03u << 2);
    private const int NoMoreItems = 259;

    public static bool CheckSingleRadio()
    {
        using (OpenSingleRadio()) return true;
    }

    public static int Request(ulong address)
    {
        using (SafeFileHandle radio = OpenSingleRadio())
        {
            uint bytesReturned;
            bool accepted = DeviceIoControl(radio, DisconnectDevice, ref address, sizeof(ulong),
                IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);
            return accepted ? 0 : Marshal.GetLastWin32Error();
        }
    }

    private static SafeFileHandle OpenSingleRadio()
    {
        var parameters = new FindRadioParams { Size = Marshal.SizeOf(typeof(FindRadioParams)) };
        SafeFileHandle radio;
        IntPtr search = BluetoothFindFirstRadio(ref parameters, out radio);
        if (search == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            if (radio != null) radio.Dispose();
            throw new Win32Exception(error);
        }
        try
        {
            SafeFileHandle next;
            bool foundAnother = BluetoothFindNextRadio(search, out next);
            int error = Marshal.GetLastWin32Error();
            if (next != null) next.Dispose();
            if (foundAnother) throw new InvalidOperationException("Expected exactly one local Bluetooth radio.");
            if (error != NoMoreItems) throw new Win32Exception(error);
            return radio;
        }
        catch
        {
            radio.Dispose();
            throw;
        }
        finally { BluetoothFindRadioClose(search); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FindRadioParams
    {
        public int Size;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref FindRadioParams parameters, out SafeFileHandle radio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindNextRadio(IntPtr search, out SafeFileHandle radio);

    [DllImport("bthprops.cpl")]
    private static extern bool BluetoothFindRadioClose(IntPtr search);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode,
        ref ulong input, uint inputSize, IntPtr output, uint outputSize, out uint bytesReturned, IntPtr overlapped);
}
