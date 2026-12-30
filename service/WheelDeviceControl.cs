using System.Runtime.InteropServices;

namespace VirtualWheelService;

/// <summary>
/// Finds the root-enumerated VirtualWheel device (hardware ID root\VirtualWheel)
/// and enables/disables it. Disabling the root device makes Windows tear down
/// its three HID children, so DirectInput/joy.cpl and games no longer see the
/// G920. Enabling it brings the same device back without reinstalling anything.
/// </summary>
internal static class WheelDeviceControl
{
    private const string HardwareId = @"root\VirtualWheel";
    private const uint DIGCF_ALLCLASSES = 0x00000004;
    private const uint SPDRP_HARDWAREID = 0x00000001;
    private const int ERROR_NO_MORE_ITEMS = 259;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    public static bool SetEnabled(bool enable, out string error)
    {
        error = string.Empty;

        if (!TryFindDevice(out uint devInst, out string instanceId, out error))
        {
            return false;
        }

        uint result = enable
            ? CM_Enable_DevNode(devInst, 0)
            : CM_Disable_DevNode(devInst, 0);

        if (result != 0)
        {
            error = $"{(enable ? "Enabling" : "Disabling")} {instanceId} failed (CONFIGRET 0x{result:X})";
            return false;
        }

        return true;
    }

    private static bool TryFindDevice(out uint devInst, out string instanceId, out string error)
    {
        devInst = 0;
        instanceId = string.Empty;
        error = string.Empty;

        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, DIGCF_ALLCLASSES);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
        {
            int code = Marshal.GetLastWin32Error();
            error = $"SetupDiGetClassDevs failed (Win32 error {code})";
            return false;
        }

        try
        {
            var data = new SP_DEVINFO_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
            };

            for (uint index = 0; ; index++)
            {
                data.cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>();
                if (!SetupDiEnumDeviceInfo(set, index, ref data))
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code == ERROR_NO_MORE_ITEMS)
                    {
                        error = "No root-enumerated device with hardware ID root\\VirtualWheel was found";
                    }
                    else
                    {
                        error = $"SetupDiEnumDeviceInfo failed (Win32 error {code})";
                    }

                    return false;
                }

                if (!HasMatchingHardwareId(set, ref data))
                {
                    continue;
                }

                devInst = data.DevInst;
                instanceId = GetInstanceId(set, ref data);
                return true;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool HasMatchingHardwareId(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        uint regType;
        int required;
        byte[] buffer = new byte[512];

        if (!SetupDiGetDeviceRegistryProperty(
                set,
                ref data,
                SPDRP_HARDWAREID,
                out regType,
                buffer,
                (uint)buffer.Length,
                out required))
        {
            int code = Marshal.GetLastWin32Error();
            if (code != ERROR_INSUFFICIENT_BUFFER || required <= 0)
            {
                return false;
            }

            buffer = new byte[required];
            if (!SetupDiGetDeviceRegistryProperty(
                    set,
                    ref data,
                    SPDRP_HARDWAREID,
                    out regType,
                    buffer,
                    (uint)buffer.Length,
                    out required))
            {
                return false;
            }
        }

        string multiSz = System.Text.Encoding.Unicode.GetString(buffer, 0, Math.Min(buffer.Length, Math.Max(0, required)));
        foreach (string value in multiSz.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(value, HardwareId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetInstanceId(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var builder = new System.Text.StringBuilder(256);
        return SetupDiGetDeviceInstanceId(set, ref data, builder, (uint)builder.Capacity, out _)
            ? builder.ToString()
            : "(unknown)";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        IntPtr classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        [Out] byte[] propertyBuffer,
        uint propertyBufferSize,
        out int requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceId(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        [Out] System.Text.StringBuilder deviceInstanceId,
        uint deviceInstanceIdSize,
        out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Enable_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Disable_DevNode(uint devInst, uint flags);
}

