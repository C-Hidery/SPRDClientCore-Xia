using System.Runtime.InteropServices;

namespace SPRDClientCore.Protocol;

/// <summary>
/// Windows 专有的设备诊断。
/// libusb 只能看到绑定了 WinUSB / libusbK / libusb0 的设备；如果系统里装的是
/// 展锐官方「SPRD U2S Diag」驱动，设备会被它独占，libusb 枚举不到。
/// 这种情况必须能明确告诉用户「设备在，但驱动不对」，否则只会看到「未找到设备」。
/// </summary>
public static class WindowsUsbProbe
{
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;

    private const uint SpdrpHardwareId = 0x00000001;
    private const uint SpdrpDeviceDesc = 0x00000000;
    private const uint SpdrpService = 0x00000004;
    private const uint SpdrpFriendlyName = 0x0000000C;

    // {A5DCBF10-6530-11D2-901F-00C04FB951ED} GUID_DEVINTERFACE_USB_DEVICE
    private static readonly Guid UsbDeviceInterface = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    // {4D36E978-E325-11CE-BFC1-08002BE10318} GUID_DEVCLASS_PORTS
    private static readonly Guid PortsDeviceClass = new("4D36E978-E325-11CE-BFC1-08002BE10318");

    // 这些是 libusb 能接管的驱动
    private static readonly string[] LibUsbCompatibleServices =
    {
        "winusb", "libusbk", "libusb0", "usbdk", "libusb-1.0"
    };

    /// <summary>
    /// 枚举系统里指定 VID/PID 的 USB 设备，返回「设备描述 / 驱动服务」。
    /// 非 Windows 或调用失败都返回空列表，绝不抛异常。
    /// </summary>
    public static IReadOnlyList<(string Description, string Service, bool LibUsbCompatible)> Find(uint vendorId, uint productId)
    {
        var found = new List<(string, string, bool)>();
        if (!OperatingSystem.IsWindows()) return found;

        IntPtr deviceInfoSet = IntPtr.Zero;
        try
        {
            Guid interfaceGuid = UsbDeviceInterface;
            deviceInfoSet = SetupDiGetClassDevs(ref interfaceGuid, null, IntPtr.Zero,
                DigcfPresent | DigcfDeviceInterface);
            if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1)) return found;

            var info = new SpDevInfoData();
            info.cbSize = (uint)Marshal.SizeOf<SpDevInfoData>();

            for (uint index = 0; SetupDiEnumDeviceInfo(deviceInfoSet, index, ref info); index++)
            {
                string hardwareIds = ReadProperty(deviceInfoSet, ref info, SpdrpHardwareId);
                if (!Matches(hardwareIds, vendorId, productId)) continue;

                info.cbSize = (uint)Marshal.SizeOf<SpDevInfoData>();
                string description = ReadProperty(deviceInfoSet, ref info, SpdrpDeviceDesc);
                info.cbSize = (uint)Marshal.SizeOf<SpDevInfoData>();
                string service = ReadProperty(deviceInfoSet, ref info, SpdrpService);

                bool compatible = LibUsbCompatibleServices.Any(name =>
                    service.Contains(name, StringComparison.OrdinalIgnoreCase));

                found.Add((string.IsNullOrWhiteSpace(description) ? "未知 USB 设备" : description,
                           string.IsNullOrWhiteSpace(service) ? "未知" : service,
                           compatible));
            }
        }
        catch (Exception)
        {
            // 诊断失败不影响主流程
        }
        finally
        {
            if (deviceInfoSet != IntPtr.Zero && deviceInfoSet != new IntPtr(-1)) SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return found;
    }

    /// <summary>
    /// 找展锐官方驱动暴露出来的串口（友好名形如 "SPRD U2S Diag (COM12)"）。
    /// 做法与 sfd_tool 的 FindPort(GUID_DEVCLASS_PORTS + SPDRP_FRIENDLYNAME) 一致。
    /// 非 Windows 或无匹配返回空列表。
    /// </summary>
    public static IReadOnlyList<string> FindSprdSerialPorts(params string[] friendlyNameKeywords)
    {
        var ports = new List<string>();
        if (!OperatingSystem.IsWindows()) return ports;

        string[] keywords = friendlyNameKeywords.Length > 0
            ? friendlyNameKeywords
            : new[] { "SPRD", "Spreadtrum", "UNISOC" };

        IntPtr deviceInfoSet = IntPtr.Zero;
        try
        {
            Guid portsClass = PortsDeviceClass;
            deviceInfoSet = SetupDiGetClassDevs(ref portsClass, null, IntPtr.Zero, DigcfPresent);
            if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1)) return ports;

            var info = new SpDevInfoData();
            info.cbSize = (uint)Marshal.SizeOf<SpDevInfoData>();

            for (uint index = 0; SetupDiEnumDeviceInfo(deviceInfoSet, index, ref info); index++)
            {
                info.cbSize = (uint)Marshal.SizeOf<SpDevInfoData>();
                string friendlyName = ReadProperty(deviceInfoSet, ref info, SpdrpFriendlyName);
                if (string.IsNullOrWhiteSpace(friendlyName)) continue;
                if (!keywords.Any(word => friendlyName.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;

                // 友好名里取 COM 号："SPRD U2S Diag (COM12)" → COM12
                int open = friendlyName.LastIndexOf("(COM", StringComparison.OrdinalIgnoreCase);
                if (open < 0) continue;
                int close = friendlyName.IndexOf(')', open);
                if (close < 0) continue;
                string port = friendlyName[(open + 1)..close].Trim();
                if (!ports.Contains(port, StringComparer.OrdinalIgnoreCase)) ports.Add(port);
            }
        }
        catch (Exception)
        {
            // 诊断失败不影响主流程
        }
        finally
        {
            if (deviceInfoSet != IntPtr.Zero && deviceInfoSet != new IntPtr(-1)) SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return ports;
    }

    /// <summary>把诊断结果拼成人话，用于「未找到设备」时的提示。</summary>
    public static string? Describe(uint vendorId, uint productId)
    {
        var devices = Find(vendorId, productId);
        if (devices.Count == 0) return null;

        if (devices.All(device => device.LibUsbCompatible))
            return $"系统里存在 {devices.Count} 个 1782:4D00 设备且驱动兼容，但 libusb 仍打不开，可能是设备已被其他程序占用。";

        var lines = new List<string>
        {
            "系统里能看到 1782:4D00，但驱动不是 libusb 能接管的类型："
        };
        foreach (var device in devices)
            lines.Add($"  · {device.Description}（驱动服务 {device.Service}）{(device.LibUsbCompatible ? "" : " ← 不兼容")}");
        lines.Add("请用 Zadig 选中该设备，把驱动换成 WinUSB（或 libusbK），然后重新插拔设备。");
        return string.Join(Environment.NewLine, lines);
    }

    private static bool Matches(string hardwareIds, uint vendorId, uint productId)
    {
        if (string.IsNullOrWhiteSpace(hardwareIds)) return false;
        string wanted = $"VID_{vendorId:X4}&PID_{productId:X4}";
        return hardwareIds.Contains(wanted, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadProperty(IntPtr set, ref SpDevInfoData info, uint property)
    {
        // 先问长度，再读内容（REG_MULTI_SZ 也用同一套接口）
        SetupDiGetDeviceRegistryProperty(set, ref info, property, out _, null, 0, out uint size);
        if (size == 0) return string.Empty;

        var buffer = new byte[size];
        if (!SetupDiGetDeviceRegistryProperty(set, ref info, property, out _, buffer, size, out size))
            return string.Empty;

        var text = System.Text.Encoding.Unicode.GetString(buffer);
        return text.Replace("\0", " ").Trim();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
        uint property, out uint propertyRegDataType, byte[]? propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
}
