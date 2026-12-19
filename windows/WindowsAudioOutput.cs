using System;
using System.Runtime.InteropServices;

public static class WindowsAudioOutput
{
    public static void SetDefaultPlayback(string endpoint)
    {
        object policy = new PolicyConfig();
        try
        {
            var api = (IPolicyConfig)policy;
            Marshal.ThrowExceptionForHR(api.SetDefaultEndpoint(endpoint, 0));
            Marshal.ThrowExceptionForHR(api.SetDefaultEndpoint(endpoint, 1));
        }
        finally { Marshal.ReleaseComObject(policy); }
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfig { }

    // The first ten slots are required by the IPolicyConfig ABI and are not called here.
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string endpoint, int role);
    }
}
