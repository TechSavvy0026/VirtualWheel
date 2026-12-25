using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace VirtualWheelClient;

/// <summary>
/// Finds the virtual G920's vendor output collection through SetupAPI and
/// sends 20-byte control reports (Report ID 0x11 + 19-byte payload) to it.
///
/// The G920 report descriptor declares three top-level collections, and
/// Windows exposes each one as its own HID device interface:
///   - Col01: joystick (Generic Desktop / Joystick, Report ID 0x01, input only)
///   - Col02: vendor 0xFF43 / usage 0x0602 (Report ID 0x11, 19-byte in/out)
///   - Col03: vendor 0xFF43 / usage 0x0604 (Report ID 0x12, 63-byte in/out)
/// The client pushes wheel state through Col02 using the output report 0x11
/// that the real device already declares for vendor traffic.
/// </summary>
internal sealed class HidWheelDevice : IDisposable
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const int ERROR_NO_MORE_ITEMS = 259;

    private const ushort VendorUsagePage = 0xFF43;
    private const ushort OutputCollectionUsage = 0x0602;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    private readonly SafeFileHandle _handle;

    public string DevicePath { get; }
    public string ProductName { get; }
    public ushort VendorId { get; }
    public ushort ProductId { get; }

    private HidWheelDevice(SafeFileHandle handle, string path, string productName, ushort vendorId, ushort productId)
    {
        _handle = handle;
        DevicePath = path;
        ProductName = productName;
        VendorId = vendorId;
        ProductId = productId;
    }

    /// <summary>
    /// Enumerates present HID interfaces and opens the one matching
    /// vendor/product ID that exposes the G920 vendor output collection
    /// (usage page 0xFF43, usage 0x0602, 20-byte output report = Report ID
    /// 0x11 + 19-byte payload). Returns false (with a human-readable error)
    /// when the wheel is not installed or not present.
    /// </summary>
    public static bool TryOpen(int vendorId, int productId, out HidWheelDevice? device, out string error)
    {
        device = null;
        error = string.Empty;

        HidD_GetHidGuid(out Guid hidGuid);

        IntPtr set = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == InvalidHandleValue)
        {
            int openError = Marshal.GetLastWin32Error();
            error = "HID enumeration failed: " + new Win32Exception(openError).Message;
            return false;
        }

        try
        {
            var interfaceData = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            for (uint index = 0; ; index++)
            {
                interfaceData.cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>();

                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref interfaceData))
                {
                    int enumError = Marshal.GetLastWin32Error();
                    if (enumError != ERROR_NO_MORE_ITEMS)
                    {
                        error = "HID enumeration failed: " + new Win32Exception(enumError).Message;
                    }

                    break;
                }

                string? path = GetDeviceInterfacePath(set, ref interfaceData);
                if (path == null)
                {
                    continue;
                }

                // HID devices must be opened with share flags, otherwise another
                // process (or the game's own read handle) would block us.
                SafeFileHandle handle = CreateFile(
                    path,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    continue;
                }

                var attributes = new HIDD_ATTRIBUTES
                {
                    Size = Marshal.SizeOf<HIDD_ATTRIBUTES>()
                };

                if (!HidD_GetAttributes(handle, ref attributes) ||
                    attributes.VendorID != vendorId ||
                    attributes.ProductID != productId ||
                    !IsControlCollection(handle))
                {
                    handle.Dispose();
                    continue;
                }

                string product = GetProductString(handle);
                device = new HidWheelDevice(handle, path, product, attributes.VendorID, attributes.ProductID);
                return true;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        if (error.Length == 0)
        {
            error = $"Virtual wheel HID control collection not found (looking for VID_{vendorId:X4}&PID_{productId:X4}, " +
                    $"usage page 0x{VendorUsagePage:X4} usage 0x{OutputCollectionUsage:X4}). " +
                    "Install the driver and check Device Manager under Human Interface Devices.";
        }

        return false;
    }

    /// <summary>
    /// Sends one 20-byte control output report. The buffer already starts with
    /// the vendor Report ID 0x11, as required by the G920 descriptor: HIDClass
    /// routes it to the vendor collection and the minidriver receives all 20
    /// bytes (Report ID + 19-byte payload) in HID_XFER_PACKET.reportBuffer.
    /// </summary>
    public void Send(ReadOnlySpan<byte> report)
    {
        if (report.Length != WheelProtocol.ControlReportLength)
        {
            throw new ArgumentException(
                $"Report must be exactly {WheelProtocol.ControlReportLength} bytes.",
                nameof(report));
        }

        if (report[0] != WheelProtocol.ControlReportId)
        {
            throw new ArgumentException(
                $"Report must start with Report ID 0x{WheelProtocol.ControlReportId:X2}.",
                nameof(report));
        }

        byte[] buffer = report.ToArray();

        if (!WriteFile(_handle, buffer, (uint)buffer.Length, out uint written, IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            throw new IOException(
                $"Writing the wheel report failed: {new Win32Exception(error).Message} (error {error}).");
        }

        if (written != buffer.Length)
        {
            throw new IOException(
                $"The wheel report was only partly written ({written} of {buffer.Length} bytes).");
        }
    }

    public void Dispose()
    {
        _handle.Dispose();
    }

    /// <summary>
    /// True when the opened top-level collection is the G920 vendor report
    /// collection for Report ID 0x11 (usage page 0xFF43, usage 0x0602, and a
    /// 20-byte output report: Report ID + 19 payload bytes).
    /// </summary>
    private static bool IsControlCollection(SafeFileHandle handle)
    {
        if (!HidD_GetPreparsedData(handle, out IntPtr preparsedData) || preparsedData == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            int status = HidP_GetCaps(preparsedData, out HIDP_CAPS caps);
            return status >= 0 &&
                   caps.UsagePage == VendorUsagePage &&
                   caps.Usage == OutputCollectionUsage &&
                   caps.OutputReportByteLength == WheelProtocol.ControlReportLength;
        }
        finally
        {
            HidD_FreePreparsedData(preparsedData);
        }
    }

    private static string? GetDeviceInterfacePath(IntPtr set, ref SP_DEVICE_INTERFACE_DATA interfaceData)
    {
        // First call obtains the required size (fails with ERROR_INSUFFICIENT_BUFFER).
        if (SetupDiGetDeviceInterfaceDetail(set, ref interfaceData, IntPtr.Zero, 0, out int requiredSize, IntPtr.Zero))
        {
            return null;
        }

        if (requiredSize <= 0)
        {
            return null;
        }

        IntPtr detail = Marshal.AllocHGlobal(requiredSize);
        try
        {
            // cbSize is 8 on 64-bit and 6 on 32-bit Windows.
            Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);

            if (!SetupDiGetDeviceInterfaceDetail(set, ref interfaceData, detail, requiredSize, out _, IntPtr.Zero))
            {
                return null;
            }

            return Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(detail);
        }
    }

    private static string GetProductString(SafeFileHandle handle)
    {
        try
        {
            var builder = new StringBuilder(128);
            if (HidD_GetProductString(handle, builder, (uint)(builder.Capacity * 2)))
            {
                string product = builder.ToString().TrimEnd('\0');
                if (product.Length > 0)
                {
                    return product;
                }
            }
        }
        catch
        {
            // Product string is only cosmetic.
        }

        return string.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;

        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetProductString(
        SafeFileHandle hidDeviceObject,
        [Out] StringBuilder buffer,
        uint bufferLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        ref Guid classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        int deviceInterfaceDetailDataSize,
        out int requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(
        SafeFileHandle hFile,
        byte[] buffer,
        uint numberOfBytesToWrite,
        out uint numberOfBytesWritten,
        IntPtr overlapped);
}
