using System.IO.Ports;
using System.Runtime.InteropServices;

namespace SPRDClientCore.Protocol;

public interface IProtocolTransport : IDisposable
{
    string PortName { get; set; }
    bool IsOpen { get; }
    int ReadTimeout { get; set; }
    int WriteTimeout { get; set; }
    void Open();
    int Read(byte[] buffer, int offset, int count);
    void Write(byte[] buffer, int offset, int count);
}

public sealed class SerialProtocolTransport : IProtocolTransport
{
    /// <summary>
    /// SPRD 下载通道的串口参数，对齐 sfd_tool 的 MySerialChannel.cpp：
    /// 115200 / 8N1 / 无流控，且 DTR、RTS 都要拉起来，否则设备不发数据。
    /// 注意 .NET SerialPort 的默认波特率是 9600，不显式设置一定握手失败。
    /// </summary>
    public const int DefaultBaudRate = 115200;

    private SerialPort? _port;
    private string _portName = string.Empty;
    private int _readTimeout = 1000;
    private int _writeTimeout = 1000;

    public SerialProtocolTransport() { }

    public SerialProtocolTransport(string portName)
    {
        PortName = portName;
        Open();
    }

    public string PortName
    {
        get => _port?.PortName ?? _portName;
        set
        {
            _portName = value;
            if (_port is not null && !_port.IsOpen) _port.PortName = value;
        }
    }

    public bool IsOpen => _port?.IsOpen == true;

    /// <summary>波特率，默认 115200。</summary>
    public int BaudRate { get; set; } = DefaultBaudRate;

    public int ReadTimeout
    {
        get => _port?.ReadTimeout ?? _readTimeout;
        set
        {
            _readTimeout = value;
            if (_port is not null) _port.ReadTimeout = value;
        }
    }

    public int WriteTimeout
    {
        get => _port?.WriteTimeout ?? _writeTimeout;
        set
        {
            _writeTimeout = value;
            if (_port is not null) _port.WriteTimeout = value;
        }
    }

    public void Open()
    {
        if (IsOpen) return;
        if (string.IsNullOrWhiteSpace(_portName)) throw new InvalidOperationException("串口名称为空。");
        _port ??= new SerialPort();
        _port.PortName = _portName;
        _port.BaudRate = BaudRate;
        _port.Parity = Parity.None;
        _port.DataBits = 8;
        _port.StopBits = StopBits.One;
        _port.Handshake = Handshake.None;
        _port.DtrEnable = true;
        _port.RtsEnable = true;
        _port.ReadTimeout = _readTimeout;
        _port.WriteTimeout = _writeTimeout;
        _port.Open();
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        try { return _port?.Read(buffer, offset, count) ?? throw new InvalidOperationException("串口未打开。"); }
        catch (TimeoutException) { return 0; }
    }

    public void Write(byte[] buffer, int offset, int count) =>
        (_port ?? throw new InvalidOperationException("串口未打开。")).Write(buffer, offset, count);

    public void Dispose()
    {
        _port?.Dispose();
        _port = null;
    }
}

public sealed class LibUsbProtocolTransport : IProtocolTransport
{
    private const string LibraryName = "libusb-1.0";

    // Linux / Windows / macOS 的 libusb 文件名不同，用 DllImportResolver 统一映射
    static LibUsbProtocolTransport()
    {
        NativeLibrary.SetDllImportResolver(typeof(LibUsbProtocolTransport).Assembly, ResolveLibrary);
    }

    private static IntPtr ResolveLibrary(string name, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(name, LibraryName, StringComparison.Ordinal)) return IntPtr.Zero;
        foreach (var candidate in LibraryFileNames)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out var handle)) return handle;
        }
        return IntPtr.Zero;
    }

    private static IEnumerable<string> LibraryFileNames
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                // 随程序分发的 libusb-1.0.dll（x64）
                yield return "libusb-1.0.dll";
            }
            else if (OperatingSystem.IsMacOS())
            {
                yield return "libusb-1.0.dylib";
            }
            else
            {
                yield return "libusb-1.0.so.0";
                yield return "libusb-1.0.so";
            }
        }
    }

    /// <summary>当前平台是否支持 libusb 传输。</summary>
    public static bool IsSupportedPlatform =>
        OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private static string PlatformHint => OperatingSystem.IsWindows()
        ? "请确认 libusb-1.0.dll 与程序在同一目录"
        : OperatingSystem.IsMacOS() ? "请安装 libusb（brew install libusb）" : "请安装 libusb-1.0-0";
    private const int LibUsbSuccess = 0;
    private const int LibUsbErrorTimeout = -7;
    private const int LibUsbErrorNoDevice = -4;
    private const int VendorId = 0x1782;
    private const int ProductId = 0x4D00;

    private IntPtr _context;
    private IntPtr _device;
    private IntPtr _handle;
    private int _interfaceNumber = -1;
    private byte _endpointIn;
    private byte _endpointOut;
    private ushort _endpointOutPacketSize;
    private int _readTimeout = 1000;
    private int _writeTimeout = 1000;
    private bool _disposed;

    private LibUsbProtocolTransport() { }

    public string PortName { get; set; } = "USB 1782:4D00";
    public bool IsOpen => _handle != IntPtr.Zero;
    public int ReadTimeout { get => _readTimeout; set => _readTimeout = Math.Max(1, value); }
    public int WriteTimeout { get => _writeTimeout; set => _writeTimeout = Math.Max(1, value); }

    /// <summary>端点/接口信息，便于日志排查。</summary>
    public string EndpointSummary =>
        $"接口 {_interfaceNumber}，IN 0x{_endpointIn:X2}，OUT 0x{_endpointOut:X2}（包大小 {_endpointOutPacketSize}）";

    public static bool TryOpenUnisoc(out LibUsbProtocolTransport? transport, out string? error)
    {
        transport = null;
        error = null;
        if (!IsSupportedPlatform) return false;

        try
        {
            transport = OpenUnisoc();
            return true;
        }
        catch (DllNotFoundException)
        {
            error = $"系统未找到 libusb 动态库。{PlatformHint}。";
        }
        catch (EntryPointNotFoundException ex)
        {
            error = $"当前 libusb 版本过旧，缺少必要符号：{ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            error = OperatingSystem.IsWindows()
                ? $"没有权限访问 SPRD USB 设备：{ex.Message}。请用 Zadig 给 1782:4D00 安装 WinUSB 驱动。"
                : $"没有权限访问 SPRD USB 设备：{ex.Message}。请配置 udev 规则（scripts/install-udev.sh）。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            error = ex.Message;
        }

        return false;
    }

    private static LibUsbProtocolTransport OpenUnisoc()
    {
        var transport = new LibUsbProtocolTransport();
        try
        {
            Check(LibUsbInit(out transport._context), "初始化 libusb");
            var device = FindDevice(transport._context, VendorId, ProductId);
            if (device == IntPtr.Zero)
            {
                // Windows 上常见情况：设备在，但绑的是展锐官方驱动，libusb 看不到
                string? diagnosis = OperatingSystem.IsWindows()
                    ? WindowsUsbProbe.Describe(VendorId, ProductId)
                    : null;
                throw new IOException(diagnosis ?? "未找到 SPRD USB 设备 1782:4D00。");
            }

            transport._device = device;
            Check(LibUsbOpen(device, out transport._handle), "打开 SPRD USB 设备");
            ConfigureEndpoints(transport, device);
            Check(LibUsbControlTransfer(transport._handle, 0x21, 34, 0x601, 0, IntPtr.Zero, 0, (uint)transport.WriteTimeout), "初始化 SPRD USB 通道");
            return transport;
        }
        catch
        {
            transport.Dispose();
            throw;
        }
    }

    public void Open() => throw new NotSupportedException("libusb 传输在创建时打开。");

    /// <summary>
    /// 只枚举、不打开设备的在线判断。
    /// 「句柄还开着但设备其实已经重启/拔掉」时，打开设备会失败（被自己占用），
    /// 但枚举仍能准确看到 1782:4D00 是否还在总线上。
    /// </summary>
    public static bool IsUnisocDevicePresent()
    {
        if (!IsSupportedPlatform) return false;

        try
        {
            if (LibUsbInit(out var context) != LibUsbSuccess) return false;
            try
            {
                var count = LibUsbGetDeviceList(context, out var list);
                if (count < 0) return false;

                try
                {
                    for (var index = 0; index < count; index++)
                    {
                        var device = Marshal.ReadIntPtr(list, index * IntPtr.Size);
                        if (device == IntPtr.Zero) continue;
                        if (LibUsbGetDeviceDescriptor(device, out var descriptor) != 0) continue;
                        if (descriptor.IdVendor == VendorId && descriptor.IdProduct == ProductId) return true;
                    }
                }
                finally
                {
                    LibUsbFreeDeviceList(list, 1);
                }
            }
            finally
            {
                LibUsbExit(context);
            }
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// 诊断用：列出 libusb 能看到的 SPRD USB 设备，并逐个尝试打开（不会 claim 接口）。
    /// 用于区分「设备不可见」与「设备可见但无权限/被占用」。
    /// </summary>
    public static IReadOnlyList<string> ProbeDevices(bool allDevices = false)
    {
        var lines = new List<string>();
        if (!IsSupportedPlatform)
        {
            lines.Add("当前平台不支持 libusb 传输。");
            return lines;
        }

        try
        {
            Check(LibUsbInit(out var context), "初始化 libusb");
            try
            {
                var count = LibUsbGetDeviceList(context, out var list);
                if (count < 0)
                {
                    lines.Add($"枚举 USB 设备失败：{DescribeError((int)count)}");
                    return lines;
                }

                try
                {
                    for (var index = 0; index < count; index++)
                    {
                        var device = Marshal.ReadIntPtr(list, index * IntPtr.Size);
                        if (device == IntPtr.Zero) continue;
                        if (LibUsbGetDeviceDescriptor(device, out var descriptor) != 0) continue;
                        if (!allDevices && (descriptor.IdVendor != VendorId || descriptor.IdProduct != ProductId)) continue;

                        var bus = LibUsbGetBusNumber(device);
                        var address = LibUsbGetDeviceAddress(device);
                        var openResult = LibUsbOpen(device, out var handle);
                        if (openResult == LibUsbSuccess)
                        {
                            LibUsbClose(handle);
                            lines.Add($"Bus {bus:D3} Device {address:D3}  {descriptor.IdVendor:X4}:{descriptor.IdProduct:X4}  打开成功");
                        }
                        else
                        {
                            lines.Add($"Bus {bus:D3} Device {address:D3}  {descriptor.IdVendor:X4}:{descriptor.IdProduct:X4}  打开失败：{DescribeError(openResult)}");
                        }
                    }
                }
                finally
                {
                    LibUsbFreeDeviceList(list, 1);
                }
            }
            finally
            {
                LibUsbExit(context);
            }
        }
        catch (DllNotFoundException)
        {
            lines.Add($"系统未找到 libusb 动态库，{PlatformHint}。");
        }
        catch (Exception ex)
        {
            lines.Add(ex.Message);
        }

        if (lines.Count == 0)
        {
            lines.Add("libusb 没有看到 1782:4D00 设备。");
            if (OperatingSystem.IsWindows())
            {
                string? diagnosis = WindowsUsbProbe.Describe(VendorId, ProductId);
                if (diagnosis is not null) lines.Add(diagnosis);
            }
        }
        return lines;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        EnsureOpen();
        if (count <= 0) return 0;
        if (offset != 0)
        {
            var temporary = new byte[count];
            var result = Read(temporary, 0, count);
            Buffer.BlockCopy(temporary, 0, buffer, offset, result);
            return result;
        }

        var resultCode = LibUsbBulkTransfer(_handle, _endpointIn, buffer, count, out var transferred, (uint)ReadTimeout);
        if (resultCode == LibUsbErrorTimeout) return 0;
        CheckTransfer(resultCode, "接收 USB 数据");
        return transferred;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        EnsureOpen();
        if (count <= 0) return;
        byte[] payload;
        if (offset == 0) payload = buffer;
        else
        {
            payload = new byte[count];
            Buffer.BlockCopy(buffer, offset, payload, 0, count);
        }

        var resultCode = LibUsbBulkTransfer(_handle, _endpointOut, payload, count, out var transferred, (uint)WriteTimeout);
        CheckTransfer(resultCode, "发送 USB 数据");
        if (transferred != count) throw new IOException($"USB 数据发送不完整：{transferred}/{count} 字节。");

        // 与 native usb_transport.cpp 的 SpdioUsbTransport::send 保持一致：
        // 长度正好是端点包大小整数倍时补发一个零长度包，否则部分机型（UMS9117）会等待。
        if (_endpointOutPacketSize > 0 && count % _endpointOutPacketSize == 0)
        {
            var empty = new byte[1];
            LibUsbBulkTransfer(_handle, _endpointOut, empty, 0, out _, (uint)WriteTimeout);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_interfaceNumber >= 0 && _handle != IntPtr.Zero)
            LibUsbReleaseInterface(_handle, _interfaceNumber);
        if (_handle != IntPtr.Zero) LibUsbClose(_handle);
        if (_device != IntPtr.Zero) LibUsbUnrefDevice(_device);
        if (_context != IntPtr.Zero) LibUsbExit(_context);
        _handle = IntPtr.Zero;
        _device = IntPtr.Zero;
        _context = IntPtr.Zero;
        _interfaceNumber = -1;
    }

    private void EnsureOpen()
    {
        if (_disposed || _handle == IntPtr.Zero) throw new IOException("SPRD USB 设备未打开。");
    }

    private static IntPtr FindDevice(IntPtr context, int vendorId, int productId)
    {
        var count = LibUsbGetDeviceList(context, out var list);
        if (count < 0) Check((int)count, "枚举 USB 设备");
        try
        {
            for (var index = 0; index < count; index++)
            {
                var device = Marshal.ReadIntPtr(list, index * IntPtr.Size);
                if (device == IntPtr.Zero) continue;
                if (LibUsbGetDeviceDescriptor(device, out var descriptor) == 0 &&
                    descriptor.IdVendor == vendorId && descriptor.IdProduct == productId)
                {
                    LibUsbRefDevice(device);
                    return device;
                }
            }
            return IntPtr.Zero;
        }
        finally
        {
            if (list != IntPtr.Zero) LibUsbFreeDeviceList(list, 1);
        }
    }

    private static void ConfigureEndpoints(LibUsbProtocolTransport transport, IntPtr device)
    {
        Check(LibUsbGetConfigDescriptor(device, 0, out var configPointer), "读取 USB 配置");
        try
        {
            var config = Marshal.PtrToStructure<LibUsbConfigDescriptor>(configPointer);
            for (var interfaceIndex = 0; interfaceIndex < config.NumInterfaces; interfaceIndex++)
            {
                var interfacePointer = IntPtr.Add(config.Interface, interfaceIndex * Marshal.SizeOf<LibUsbInterface>());
                var usbInterface = Marshal.PtrToStructure<LibUsbInterface>(interfacePointer);
                for (var alternateIndex = 0; alternateIndex < usbInterface.NumAltSettings; alternateIndex++)
                {
                    var descriptorPointer = IntPtr.Add(usbInterface.AltSetting, alternateIndex * Marshal.SizeOf<LibUsbInterfaceDescriptor>());
                    var descriptor = Marshal.PtrToStructure<LibUsbInterfaceDescriptor>(descriptorPointer);
                    byte? endpointIn = null;
                    byte? endpointOut = null;
                    ushort outPacketSize = 0;
                    for (var endpointIndex = 0; endpointIndex < descriptor.NumEndpoints; endpointIndex++)
                    {
                        var endpointPointer = IntPtr.Add(descriptor.Endpoint, endpointIndex * Marshal.SizeOf<LibUsbEndpointDescriptor>());
                        var endpoint = Marshal.PtrToStructure<LibUsbEndpointDescriptor>(endpointPointer);
                        if ((endpoint.Attributes & 0x03) != 0x02) continue;
                        if ((endpoint.Address & 0x80) != 0) endpointIn ??= endpoint.Address;
                        else if (endpointOut is null)
                        {
                            endpointOut = endpoint.Address;
                            outPacketSize = endpoint.MaxPacketSize;
                        }
                    }

                    if (endpointIn is null || endpointOut is null) continue;
                    transport._interfaceNumber = descriptor.InterfaceNumber;
                    transport._endpointIn = endpointIn.Value;
                    transport._endpointOut = endpointOut.Value;
                    transport._endpointOutPacketSize = outPacketSize;
                    var active = LibUsbKernelDriverActive(transport._handle, transport._interfaceNumber);
                    if (active > 0) Check(LibUsbDetachKernelDriver(transport._handle, transport._interfaceNumber), "解除 USB 内核驱动占用");
                    Check(LibUsbClaimInterface(transport._handle, transport._interfaceNumber), "占用 SPRD USB 接口");
                    return;
                }
            }
        }
        finally
        {
            LibUsbFreeConfigDescriptor(configPointer);
        }

        throw new IOException("SPRD USB 设备没有找到成对的 Bulk IN/OUT 端点。");
    }

    private static void Check(int result, string operation)
    {
        if (result == LibUsbSuccess) return;
        var description = $"{operation}失败（{DescribeError(result)}）";
        if (result == -3) throw new UnauthorizedAccessException(description);
        if (result == -6) throw new IOException($"{description}，接口已被其他程序占用。");
        throw new IOException(description);
    }

    private static void CheckTransfer(int result, string operation)
    {
        if (result == LibUsbSuccess) return;
        if (result == LibUsbErrorNoDevice) throw new IOException($"{operation}失败：设备已断开。");
        throw new IOException($"{operation}失败（{DescribeError(result)}）。");
    }

    private static string DescribeError(int code) => code switch
    {
        -1 => "libusb 错误 -1 IO",
        -2 => "libusb 错误 -2 INVALID_PARAM",
        -3 => "libusb 错误 -3 ACCESS：没有权限，请配置 udev 规则",
        -4 => "libusb 错误 -4 NO_DEVICE：设备已断开",
        -5 => "libusb 错误 -5 NOT_FOUND",
        -6 => "libusb 错误 -6 BUSY",
        -7 => "libusb 错误 -7 TIMEOUT",
        -8 => "libusb 错误 -8 OVERFLOW",
        -9 => "libusb 错误 -9 PIPE：端点已停止（管道错误）",
        -10 => "libusb 错误 -10 INTERRUPTED",
        -11 => "libusb 错误 -11 NO_MEM",
        -12 => "libusb 错误 -12 NOT_SUPPORTED：设备不支持该操作",
        -99 => "libusb 错误 -99 OTHER",
        _ => $"libusb 错误码 {code}"
    };

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct LibUsbDeviceDescriptor
    {
        public byte Length, DescriptorType;
        public ushort UsbVersion;
        public byte DeviceClass, DeviceSubClass, DeviceProtocol, MaxPacketSize;
        public ushort IdVendor, IdProduct, DeviceVersion;
        public byte Manufacturer, Product, SerialNumber, NumConfigurations;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LibUsbConfigDescriptor
    {
        public byte Length, DescriptorType;
        public ushort TotalLength;
        public byte NumInterfaces, ConfigurationValue, Configuration, Attributes, MaxPower;
        public IntPtr Interface, Extra;
        public int ExtraLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LibUsbInterface
    {
        public IntPtr AltSetting;
        public int NumAltSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LibUsbInterfaceDescriptor
    {
        public byte Length, DescriptorType, InterfaceNumber, AlternateSetting, NumEndpoints, InterfaceClass, InterfaceSubClass, InterfaceProtocol, Interface;
        public IntPtr Endpoint, Extra;
        public int ExtraLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LibUsbEndpointDescriptor
    {
        public byte Length, DescriptorType, Address, Attributes;
        public ushort MaxPacketSize;
        public byte Interval, Refresh, SynchAddress;
        public IntPtr Extra;
        public int ExtraLength;
    }

    // 注意：libusb 导出的是 snake_case 符号（libusb_init 等），必须显式指定 EntryPoint，
    // 否则 P/Invoke 会按 C# 方法名去找 LibUsbInit 并抛 EntryPointNotFoundException。
    [DllImport(LibraryName, EntryPoint = "libusb_init", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbInit(out IntPtr context);
    [DllImport(LibraryName, EntryPoint = "libusb_exit", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern void LibUsbExit(IntPtr context);
    [DllImport(LibraryName, EntryPoint = "libusb_get_device_list", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern nint LibUsbGetDeviceList(IntPtr context, out IntPtr list);
    [DllImport(LibraryName, EntryPoint = "libusb_free_device_list", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern void LibUsbFreeDeviceList(IntPtr list, int unrefDevices);
    [DllImport(LibraryName, EntryPoint = "libusb_ref_device", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern IntPtr LibUsbRefDevice(IntPtr device);
    [DllImport(LibraryName, EntryPoint = "libusb_unref_device", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern void LibUsbUnrefDevice(IntPtr device);
    [DllImport(LibraryName, EntryPoint = "libusb_get_device_descriptor", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbGetDeviceDescriptor(IntPtr device, out LibUsbDeviceDescriptor descriptor);
    [DllImport(LibraryName, EntryPoint = "libusb_open", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbOpen(IntPtr device, out IntPtr handle);
    [DllImport(LibraryName, EntryPoint = "libusb_get_bus_number", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern byte LibUsbGetBusNumber(IntPtr device);
    [DllImport(LibraryName, EntryPoint = "libusb_get_device_address", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern byte LibUsbGetDeviceAddress(IntPtr device);
    [DllImport(LibraryName, EntryPoint = "libusb_close", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern void LibUsbClose(IntPtr handle);
    [DllImport(LibraryName, EntryPoint = "libusb_get_config_descriptor", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbGetConfigDescriptor(IntPtr device, byte index, out IntPtr config);
    [DllImport(LibraryName, EntryPoint = "libusb_free_config_descriptor", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern void LibUsbFreeConfigDescriptor(IntPtr config);
    [DllImport(LibraryName, EntryPoint = "libusb_kernel_driver_active", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbKernelDriverActive(IntPtr handle, int interfaceNumber);
    [DllImport(LibraryName, EntryPoint = "libusb_detach_kernel_driver", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbDetachKernelDriver(IntPtr handle, int interfaceNumber);
    [DllImport(LibraryName, EntryPoint = "libusb_claim_interface", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbClaimInterface(IntPtr handle, int interfaceNumber);
    [DllImport(LibraryName, EntryPoint = "libusb_release_interface", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbReleaseInterface(IntPtr handle, int interfaceNumber);
    [DllImport(LibraryName, EntryPoint = "libusb_control_transfer", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbControlTransfer(IntPtr handle, byte requestType, byte request, ushort value, ushort index, IntPtr data, ushort length, uint timeout);
    [DllImport(LibraryName, EntryPoint = "libusb_bulk_transfer", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] private static extern int LibUsbBulkTransfer(IntPtr handle, byte endpoint, byte[] data, int length, out int transferred, uint timeout);
}
