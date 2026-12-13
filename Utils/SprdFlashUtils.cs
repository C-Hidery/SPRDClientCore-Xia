using SPRDClientCore.Utils.SprdBspOperator;
using System.Buffers.Binary;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Xml.Linq;
using System.Xml.XPath;

namespace SPRDClientCore.Utils
{
    public partial class SprdFlashUtils
    {
        private IProtocolHandler handler;
        private long nowBytes = 0;
        private static bool isSprd4AfterChangeDiagMode = false;
        public event Action<string>? Log;
        public event Action<int>? UpdatePercentage;
        public event Action<string>? UpdateStatus;
        public ushort PerBlockSize { get; set; } = 0xf800;
        public int Timeout { get => handler.Timeout; set => handler.Timeout = value; }

        /// <summary>
        /// 当前操作的取消令牌。握手重试、读数据重试都会检查它，
        /// 否则「停止操作」要等整段重试跑完才生效。
        /// </summary>
        public CancellationToken CancelToken { get; set; } = CancellationToken.None;

        /// <summary>最近一次 FDL2 握手返回的 DA Info（可能为 null，例如设备直接回 ACK）。</summary>
        public DaInfo? LastDaInfo { get; private set; }
        public double Percentage { get; set; } = 100d;
        public bool Verbose { get => handler.Verbose; set => handler.Verbose = value; }
        public IProtocolHandler Handler { get => handler; }
        public SprdFlashUtils(IProtocolHandler handler, Action<string>? log = null, Action<int>? updatePercentage = null, Action<string>? logSpeed = null)
        {
            this.handler = handler;
            Log = log;
            UpdatePercentage = updatePercentage;
            UpdateStatus = logSpeed;
        }
        public void PowerOnDevice()
        {
            handler.SendPacketAndReceive(BSL_CMD_NORMAL_RESET);
        }
        public void ShutdownDevice()
        {
            handler.SendPacketAndReceive(BSL_CMD_POWER_OFF);
        }
        public bool SetBootloaderLockStatus(bool lockStatus)
        {
            return handler.SendPacketAndReceive(lockStatus ? YCC_CMD_LOCK_BOOTLOADER : YCC_CMD_UNLOCK_BOOTLOADER).Type == YCC_REP_SET_BOOTLOADER_SUCCESS;
        }
        public void ResetToCustomMode(CustomModesToReset mode)
        {
            var t = Log; var t1 = UpdatePercentage; var t2 = UpdateStatus;
            Log = null; UpdatePercentage = null; UpdateStatus = null;
            if (!CheckPartitionExist("misc")) return;
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] data = Encoding.ASCII.GetBytes("boot-recovery");
                ms.Write(data, 0, data.Length);
                ms.Position = 0x40;
                ms.Write(mode switch
                {
                    CustomModesToReset.FactoryReset => Encoding.ASCII.GetBytes("recovery\n--wipe_data\n"),
                    CustomModesToReset.Fastboot => Encoding.ASCII.GetBytes("recovery\n--fastboot\n"),
                    _ => new byte[] { 0 }
                });
                ms.SetLength(0x800);
                WritePartition("misc", ms.ToArray(), 0);
            }
            Log = t; UpdatePercentage = t1; UpdateStatus = t2;
        }
        public void SetActiveSlot(ActiveSlot slot)
        {
            var t = Log; var t1 = UpdatePercentage; var t2 = UpdateStatus;
            Log = null; UpdatePercentage = null; UpdateStatus = null;
            if (!CheckPartitionExist("misc")) return;
            WritePartition("misc", slot switch
            {
                ActiveSlot.SlotA => PayloadOfSlotA,
                ActiveSlot.SlotB => PayloadOfSlotB,
                _ => throw new ArgumentOutOfRangeException(slot.ToString(), "未知的分区槽")
            }, 0x800);
            Log = t; UpdatePercentage = t1; UpdateStatus = t2;
        }
        /// <summary>
        /// 把整个流拷贝到目标，与当前 Position 无关。
        /// 分区读完之后 Position 停在末尾，直接 CopyTo 只会得到 0 字节，
        /// 这条曾经让「关闭 AVB」生成的备份是空文件（刷回去就变砖）。
        /// </summary>
        public static void CopyWholeStream(Stream source, Stream target)
        {
            if (source.Length == 0)
                throw new IOException("读取分区得到 0 字节，未做任何修改，请检查分区大小与连接状态。");

            long position = source.Position;
            try
            {
                source.Position = 0;
                source.CopyTo(target);
                target.Flush();
            }
            finally
            {
                source.Position = position;
            }
        }

        public ActiveSlot GetActiveSlot()
        {
            var t = Log; var t1 = UpdatePercentage; var t2 = UpdateStatus;
            Log = null; UpdatePercentage = null; UpdateStatus = null;
            byte[] buffer = new byte[32];
            using MemoryStream ms = new(buffer);
            try
            {
                if (!CheckPartitionExist("uboot_b"))
                {
                    Log = t; UpdatePercentage = t1; UpdateStatus = t2;
                    return ActiveSlot.NotUsingVAB;
                }
                ReadPartitionCustomize(ms, "misc", 32, 0x800);
            }
            finally
            {
                Log = t; UpdatePercentage = t1; UpdateStatus = t2;
            }
            return (buffer[12] is 0 or 0x6f) ? ActiveSlot.SlotA : ActiveSlot.SlotB;
        }
        public async Task DisableAvbAsync(CancellationToken token, string backupPath = "trustos-backup.img")
        {
            var t = Log; var t1 = UpdatePercentage; var t2 = UpdateStatus;
            Log = null; UpdatePercentage = null; UpdateStatus = null;
            try
            {
                var slot = GetActiveSlot();
                if (!(CheckPartitionExist("vbmeta") || CheckPartitionExist("vbmeta_b")))
                {
                    t?.Invoke("设备未使用AVB"); return;
                }
                string trustosName = slot switch
                {
                    ActiveSlot.SlotA => "trustos_a",
                    ActiveSlot.SlotB => "trustos_b",
                    _ => "trustos"
                };
                string smlName = slot switch
                {
                    ActiveSlot.SlotA => "sml_a",
                    ActiveSlot.SlotB => "sml_b",
                    _ => "sml"
                };
                t?.Invoke($"设备当前使用{slot}；目标分区: {trustosName}");
                if (CheckPartitionExist(trustosName) && CheckPartitionExist(smlName))
                {
                    using (MemoryStream trustos = new())
                    using (MemoryStream sml = new())
                    using (FileStream trustosBackup = File.Create(backupPath))
                    using (MemoryStream bypass = new())
                    {
                        t?.Invoke("开始禁用avb");
                        await ReadPartitionCustomizeAsync(trustos, trustosName, GetPartitionSize(trustosName), token);
                        await ReadPartitionCustomizeAsync(sml, smlName, GetPartitionSize(smlName), token);

                        // 备份：ReadPartitionCustomizeAsync 读完不会复位 Position，
                        // 直接 CopyTo 会从末尾开始拷贝，得到一个 0 字节的“备份”。
                        CopyWholeStream(trustos, trustosBackup);
                        t?.Invoke($"已备份 {trustosName}（{trustos.Length} 字节）");
                        TrustosAvbPatcher patcher = new(trustos);
                        patcher.Log += t;
                        patcher.PatchTrustosAvb();
                        trustos.Position = 0; sml.Position = 0;
                        BspOperator.GetBspBypassedStream(bypass, sml, trustos);
                        await WritePartitionAsync(trustosName, bypass, token);
                        t?.Invoke("avb已禁用");
                    }
                }
                else
                {
                    t?.Invoke($"{trustosName}或{smlName}分区不存在");
                }
            }
            finally
            {
                Log = t; UpdatePercentage = t1; UpdateStatus = t2;
            }
        }
        public void SetDmVerityStatus(bool status, List<Partition> partitions)
        {
            if (!CheckPartitionExist("vbmeta")) return;
            byte[] disableByte = { 1 };
            byte[] enableByte = { 0 };
            WritePartitionWithoutVerify("vbmeta", partitions, status ? enableByte : disableByte, 0x7B);
            Log?.Invoke(status ? "已启用DM-verity" : "已禁用DM-verity");
        }
        public (Stages SprdMode, Stages Stage) ConnectToDevice(bool isReconnected = false)
        {
            var origTimeout = Timeout;
            if (!isReconnected) Timeout = 500;
            Packet packet;
            try
            {
                packet = ProbeDevice(isReconnected);
            }
            finally
            {
                Timeout = origTimeout;
            }
            Log?.Invoke("尝试发送握手包");
            switch (packet.Type)
            {
                default: throw new UnexpectedResponseException(packet.Type);
                case BSL_REP_UNSUPPORTED_COMMAND:
                    Log?.Invoke("已与fdl2握手");
                    // 与 native connect_brom 一致：先按当前（转码）格式发送，设备确认后才关闭转码。
                    if (SendAndCheck(BSL_CMD_DISABLE_TRANSCODE))
                    {
                        handler.Transcode = false;
                        Log?.Invoke("已取消 0x7d 转码");
                    }
                    else
                    {
                        Log?.Invoke("设备未确认取消 0x7d 转码，保持转码模式");
                    }
                    return (Stages.Sprd3, Stages.Fdl2);
                case BSL_REP_VERIFY_ERROR:
                    Log?.Invoke("验证失败");
                    handler.SendPacketAndReceive(BSL_CMD_CONNECT);
                    Log?.Invoke($"已尝试重新与{(handler.UseCrc ? Stages.Brom : Stages.Fdl1)}握手");
                    return (Stages.Sprd3, handler.UseCrc ? Stages.Brom : Stages.Fdl1);
                case BSL_REP_VER:
                    if (!isReconnected) handler.SendPacketAndReceive(BSL_CMD_CONNECT);
                    Log?.Invoke($"已尝试与{(handler.UseCrc ? Stages.Brom : Stages.Fdl1)}握手");
                    return (Encoding.ASCII.GetString(packet.Data).ToLower().Contains("autod") ? Stages.Sprd4 : Stages.Sprd3, handler.UseCrc ? Stages.Brom : Stages.Fdl1);
                case BSL_REP_ACK:
                    Log?.Invoke($"已尝试与{(handler.UseCrc ? Stages.Brom : Stages.Fdl1)}握手");
                    var result = (isSprd4AfterChangeDiagMode ? Stages.Sprd4 : Stages.Sprd3, handler.UseCrc ? Stages.Brom : Stages.Fdl1);
                    isSprd4AfterChangeDiagMode = false;
                    return result;

            }
            throw new ResponseTimeoutReachedException("响应超时");
        }

        /// <summary>
        /// 与 native connect_brom 一致的初始探测：BROM 用 CHECK_BAUD 探测，允许重试；
        /// 多次无响应时才退回 CONNECT（用于设备已经运行 FDL1/FDL2、不响应 CHECK_BAUD 的情况）。
        /// </summary>
        private Packet ProbeDevice(bool isReconnected)
        {
            if (isReconnected) return handler.SendPacketAndReceive(BSL_CMD_CONNECT);

            const int probeAttempts = 3;
            for (int attempt = 0; attempt < probeAttempts; attempt++)
            {
                try
                {
                    return handler.SendPacketAndReceive(BSL_CMD_CHECK_BAUD);
                }
                catch (ResponseTimeoutReachedException)
                {
                    if (attempt < probeAttempts - 1)
                    {
                        Log?.Invoke($"CHECK_BAUD 第 {attempt + 1} 次无响应，重试");
                        Thread.Sleep(200);
                    }
                }
            }

            Log?.Invoke("CHECK_BAUD 无响应，尝试直接发送 CONNECT");
            return handler.SendPacketAndReceive(BSL_CMD_CONNECT);
        }
        [SupportedOSPlatform("windows")]
        public static SprdProtocolHandler ChangeDiagnosticMode(Action<string>? log = null, Action<string>? notify = null, MethodOfChangingDiagnostic mode = MethodOfChangingDiagnostic.CommonMode, ModeToChange modeTo = ModeToChange.DlDiagnostic)
        {
            var handler = new SprdProtocolHandler(new HdlcEncoder());
            ChangeDiagnosticMode(handler);
            return handler;
        }
        [SupportedOSPlatform("windows")]
        public static void ChangeDiagnosticMode(SprdProtocolHandler sprdProtocolHandler, Action<string>? log = null, Action<string>? notify = null, MethodOfChangingDiagnostic mode = MethodOfChangingDiagnostic.CommonMode, ModeToChange modeTo = ModeToChange.DlDiagnostic)
        {
            byte[] firstPacket = { 0x7e, 0, 0, 0, 0, 8, 0, 0xfe, 0, 0x7e };
            byte[] autodloaderPacket = { 0x7e, 0, 0, 0, 0, 0x20, 0,
                0x68, 0, 0x41, 0x54, 0x2b, 0x53, 0x50, 0x52, 0x45
                , 0x46, 0x3d, 0x22, 0x41, 0x55, 0x54, 0x4f,
                0x44, 0x4c, 0x4f, 0x41, 0x44, 0x45, 0x52, 0x22,
                0xd, 0xa, 0x7e };
            bool isInDownloadMode(byte[] bytesReceived) => bytesReceived[2] == (byte)BSL_REP_VER || bytesReceived[2] == (byte)BSL_REP_VERIFY_ERROR || bytesReceived[2] == (byte)BSL_REP_UNSUPPORTED_COMMAND && bytesReceived[2] != (byte)BSL_CMD_CHECK_BAUD;
            bool isDeviceConnected = sprdProtocolHandler.IsPortOpen;
            ComPortMonitor monitor = new(
                isDeviceConnected ? sprdProtocolHandler.PortName : "", () => isDeviceConnected = false);
            Action waitForDeviceDisconnecting = () =>
            {
                while (isDeviceConnected) continue;
                //   sprdProtocolHandler.TryDisconnectChannel();
                log?.Invoke("等待设备连接中");
            };
            Action connectToDevice = () =>
            {
                monitor.Stop();
                string port = SprdProtocolHandler.FindComPort("SPRD U2S DIAG");
                sprdProtocolHandler.TryConnectChannel(port);
                notify?.Invoke($"成功连接端口{port}");
                monitor = new(port, () => isDeviceConnected = false);
                isDeviceConnected = true;
            };
            if (!isDeviceConnected)
                connectToDevice();
            switch (mode)
            {
                case MethodOfChangingDiagnostic.CommonMode:
                    firstPacket[8] = 0x82;
                    break;
                case MethodOfChangingDiagnostic.CustomOneTimeMode:
                    firstPacket[8] = (byte)(0x80 + (ushort)modeTo);
                    break;
            }
            log?.Invoke($"尝试发送0x{firstPacket[8]:x}包");
            byte[] bytesReceived = sprdProtocolHandler.SendBytesAndReceiveBytes(firstPacket);
            if (bytesReceived.Length >= 6 && isInDownloadMode(bytesReceived))
            {
                monitor.Stop();
                return;
            }

            waitForDeviceDisconnecting();
            connectToDevice();

            var temp = sprdProtocolHandler.UseCrc;
            sprdProtocolHandler.UseCrc = true;
            if (mode != MethodOfChangingDiagnostic.CustomOneTimeMode)
                try
                {
                    if ((bytesReceived = sprdProtocolHandler.SendPacketAndReceiveBytes(BSL_CMD_CONNECT, Array.Empty<byte>())).Length >= 6 && isInDownloadMode(bytesReceived))
                    {
                        isSprd4AfterChangeDiagMode = bytesReceived[2] == (byte)BSL_REP_VER && Encoding.ASCII.GetString(bytesReceived.AsSpan(5, bytesReceived.Length - 8)).ToLower().Contains("autod");
                        monitor.Stop();
                        return;
                    }
                }
                catch (TimeoutException)
                {

                }
            sprdProtocolHandler.UseCrc = temp;

            if (modeTo == ModeToChange.DlDiagnostic && mode == MethodOfChangingDiagnostic.CommonMode)
            {
                log?.Invoke($"尝试发送autod包");
                bytesReceived = sprdProtocolHandler.SendBytesAndReceiveBytes(autodloaderPacket);
                waitForDeviceDisconnecting();
                connectToDevice();
            }
            monitor.Stop();
        }
        public void SendFile(FileStream fileData, uint startAddress, uint perBlockSize = 528, bool sendEndData = true)
        {
            long totalSize = fileData.Length;
            byte[] header = new byte[8];
            byte[] buffer = new byte[0xffff];
            SprdCommand response;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), startAddress);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), (uint)totalSize);
            if ((response = handler.SendPacketAndReceive(BSL_CMD_START_DATA, header).Type) != BSL_REP_ACK)
                throw new UnexpectedResponseException(response);

            bool oldVerbose = handler.Verbose;
            long n = 0;
            for (uint offset = 0; offset < totalSize; offset += perBlockSize)
            {
                n = totalSize - offset;
                if (n > perBlockSize) n = perBlockSize;
                fileData.Position = offset;
                fileData.ReadExactly(buffer, 0, (int)n);
                response = handler.SendPacketAndReceive(BSL_CMD_MIDST_DATA, buffer.AsMemory(0, (int)n)).Type;
                if (response != BSL_REP_ACK)
                {
                    throw new UnexpectedResponseException(response);
                }

                UpdatePercentage?.Invoke((int)((float)(offset + n) / totalSize * Percentage));
            }
            handler.Verbose = oldVerbose;
            if (sendEndData)
            {
                response = handler.SendPacketAndReceive(BSL_CMD_END_DATA).Type;
                if (response != BSL_REP_ACK)
                {
                    throw new UnexpectedResponseException(response);
                }
            }
            Log?.Invoke($"成功发送文件至 0x{startAddress:X8}");
        }
        public bool CheckPartitionExist(string partName)
        {
            if (string.IsNullOrWhiteSpace(partName))
                return false;
            var receiveType = handler.SendPacketAndReceive(BSL_CMD_READ_START, CreateSelectPartitionRequest(partName, 0x8)).Type;
            if (receiveType != BSL_REP_ACK)
            {
                // 与 native check_partition 一致：READ_START 失败也要发 READ_END 复位读状态，
                // 否则后续命令可能因为设备停留在“读模式”而失步。
                try { handler.SendPacketAndReceive(BSL_CMD_READ_END); }
                catch (ResponseTimeoutReachedException) { }
                return false;
            }
            uint[] temp = { 0x8, 0 };
            byte[] tempData = new byte[temp.Length * sizeof(uint)];
            Buffer.BlockCopy(temp, 0, tempData, 0, tempData.Length);
            receiveType = handler.SendPacketAndReceive(BSL_CMD_READ_MIDST, tempData).Type;
            handler.SendPacketAndReceive(BSL_CMD_READ_END);
            return receiveType == BSL_REP_READ_FLASH;
        }
        private Task StartStatusMonitor(int intervalMs, ulong size, CancellationToken? cancellation = null)
        {
            return Task.Run(async () =>
            {
                var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
                long lastBytes = nowBytes;
                DateTime lastTime = DateTime.UtcNow;
                while (await timer.WaitForNextTickAsync())
                {
                    if (cancellation?.IsCancellationRequested == true)
                    {
                        UpdateStatus?.Invoke("");
                        nowBytes = 0;
                        cancellation?.ThrowIfCancellationRequested();
                    }
                    DateTime now = DateTime.UtcNow;
                    double speed = (nowBytes - lastBytes) / (now - lastTime).TotalSeconds;
                    lastTime = now;
                    UpdateStatus?.Invoke($"速度：{speed / 1024 / 1024.0:N2} MB/s，已完成：{nowBytes / 1024 / 1024.0:N2}MB / {size / 1024 / 1024.0:N2}MB，剩余时间：{(speed != 0 ? ((size - (ulong)nowBytes) / speed).ToString("n2") : "inf")}秒");
                    lastBytes = nowBytes;
                }
            });
        }
        #region 写入分区
        public void WritePartition(string partName, Stream data, ulong offset)
        {
            byte[] buffer = new byte[data.Length];
            data.ReadExactly(buffer, 0, buffer.Length);
            WritePartition(partName, buffer, offset);
        }
        public void WritePartition(string partName, byte[] data, ulong offset)
        {
            if (!CheckPartitionExist(partName)) return;
            using (MemoryStream ms = new())
            {
                ReadPartitionCustomize(ms, partName, GetPartitionSize(partName));
                if (ms == null) return;
                ms.Position = (long)offset;
                ms.Write(data, 0, data.Length);
                ms.Position = 0;
                WritePartition(partName, ms);
            }

        }
        public void WritePartition(string partName, Stream data)
        {
            CancellationTokenSource cts = new CancellationTokenSource();
            byte[] buffer = new byte[0xffff];
            bool completed = false;
            try
            {
                if (partName.Contains("runtimenv"))
                { ErasePartition(partName); return; }
                if (partName.Contains("calinv")) return;
                Log?.Invoke($"开始写入{partName}分区");
                if (partName.Contains("fixnv1"))
                {
                    uint offset = 0;
                    uint length = 4;
                    byte[] dataBytes = new byte[data.Length];
                    data.ReadExactly(dataBytes, 0, dataBytes.Length);
                    if (dataBytes.Length >= 4 && BitConverter.ToUInt32(dataBytes, 0) == 0x4e56)
                    {
                        offset += 0x200;
                    }
                    ushort[] _temp = { 0, 0 };
                    while (true)
                    {
                        _temp[0] = BitConverter.ToUInt16(dataBytes, (int)(offset + length));
                        _temp[1] = BitConverter.ToUInt16(dataBytes, (int)(offset + length + sizeof(ushort)));
                        if (_temp[1] == 0) throw new Exception("损坏的NV文件");
                        length += _temp[1] + sizeof(ushort) * (uint)_temp.Length;
                        uint tempOffset = (length + 3 & 0xFFFFFFFC) - length;
                        length += tempOffset;
                        _temp[0] = BitConverter.ToUInt16(dataBytes, (int)(offset + length));
                        if (_temp[0] == 0xffff)
                        {
                            length += 8;
                            break;
                        }
                    }
                    byte[] tempBytes = new byte[length - sizeof(ushort)];
                    Buffer.BlockCopy(dataBytes, (int)offset + 2, tempBytes, 0, tempBytes.Length);
                    byte[] crc = BitConverter.GetBytes(new Crc16NvChecksum().Compute(tempBytes));
                    Array.Reverse(crc);
                    Buffer.BlockCopy(crc, 0, dataBytes, (int)offset, crc.Length);
                    byte[] startData = new byte[36 * sizeof(char) + 2 * sizeof(uint)];
                    Buffer.BlockCopy(Encoding.Unicode.GetBytes(partName), 0, startData, 0, partName.Length * sizeof(char));
                    Buffer.BlockCopy(BitConverter.GetBytes(length), 0, startData, 36 * sizeof(char), sizeof(int));
                    uint checksum = 0;
                    for (int i = (int)offset; i < offset + length; i++)
                        checksum += dataBytes[i];
                    Buffer.BlockCopy(BitConverter.GetBytes(checksum), 0, startData, 36 * sizeof(char) + sizeof(int), sizeof(int));
                    Packet packet = handler.SendPacketAndReceive(BSL_CMD_START_DATA, startData);
                    if (packet.Type != BSL_REP_ACK) throw new UnexpectedResponseException(packet.Type);
                    for (uint nowOffset = 0; nowOffset < length;)
                    {
                        uint nowSize = Math.Min(PerBlockSize, length - nowOffset);
                        byte[] block = new byte[nowSize];
                        Buffer.BlockCopy(dataBytes, (int)nowOffset, block, 0, block.Length);
                        packet = handler.SendPacketAndReceive(BSL_CMD_MIDST_DATA, block);
                        if (packet.Type != BSL_REP_ACK)
                            throw new UnexpectedResponseException(packet.Type);
                        nowOffset += nowSize;
                        UpdatePercentage?.Invoke((int)(nowOffset / (float)length * Percentage));
                    }
                    packet = handler.SendPacketAndReceive(BSL_CMD_END_DATA);
                    if (packet.Type != BSL_REP_ACK)
                        throw new UnexpectedResponseException(packet.Type);

                    completed = true;
                    return;
                }
                ulong dataLength = (ulong)data.Length;
                var temp = handler.SendPacketAndReceive(BSL_CMD_START_DATA, CreateSelectPartitionRequest(partName, dataLength)).Type;
                if (temp != BSL_REP_ACK) throw new UnexpectedResponseException(temp);
                StartStatusMonitor(1000, dataLength, cts.Token);
                for (ulong nowOffset = 0; nowOffset < dataLength;)
                {
                    ulong nowSize = Math.Min(PerBlockSize, dataLength - nowOffset);
                    data.Position = (long)nowOffset;
                    data.ReadExactly(buffer, 0, (int)nowSize);
                    //Buffer.BlockCopy(data., (int)nowOffset, chunk, 0, (int)nowSize);
                    temp = handler.SendPacketAndReceive(BSL_CMD_MIDST_DATA, buffer.AsMemory(0, (int)nowSize)).Type;
                    if (temp != BSL_REP_ACK)
                        throw new UnexpectedResponseException(temp);
                    nowBytes += (long)nowSize;
                    nowOffset += nowSize;
                    UpdatePercentage?.Invoke((int)(nowOffset / (float)dataLength * Percentage));
                }
                var __temp = handler.SendPacketAndReceive(BSL_CMD_END_DATA).Type;
                if (__temp != BSL_REP_ACK)
                    throw new UnexpectedResponseException(__temp);

                completed = true;
            }
            finally
            {
                cts.Cancel();
                data.Dispose();
                // 只有正常走完才报「写入完毕」；中途被设备拒绝时 finally 也会执行，
                // 之前在这里无条件打印，导致日志里「写入完毕」和「写入失败」同时出现。
                if (completed) Log?.Invoke($"{partName}分区写入完毕");
            }
        }
        public async Task WritePartitionAsync(string partName, Stream data, CancellationToken token)
        {
            CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            token = cts.Token;
            Task? sendAndReceiveTask = null;
            Task? sendTask = null;

            ushort blocksize = PerBlockSize;
            ulong dataLength = (ulong)data.Length;

            // RD 的 StartData 会把长度向上取偶（if (llSize % 2) llSize++）。
            // 奇数长度直接发，设备会在结束阶段返回 0xA2（BSL_WRITE_ERROR）。
            if ((dataLength & 1) != 0) dataLength++;

            bool use64Mode = dataLength >> 32 != 0;

            var StatusMonitor = StartStatusMonitor(500, dataLength, token);

            Channel<Packet> sendChannel = Channel.CreateBounded<Packet>(new BoundedChannelOptions(20) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
            Channel<Packet> receiveChannel = Channel.CreateUnbounded<Packet>();

            bool completed = false;
            Stopwatch sw = new();
            sw.Start();
            try
            {
                if (partName.Contains("runtimenv"))
                { ErasePartition(partName); return; }
                if (partName.Contains("calinv")) return;
                if (partName.Contains("fixnv1"))
                {
                    WritePartition(partName, data);
                    return;
                }
                Log?.Invoke($"开始写入{partName}分区");
                var temp = handler.SendPacketAndReceive(BSL_CMD_START_DATA, CreateSelectPartitionRequest(partName, dataLength)).Type;
                if (temp != BSL_REP_ACK) throw new UnexpectedResponseException(temp);

                sendAndReceiveTask = handler.SendPacketsAndReceiveAsync(
                    receiveChannel.Writer,
                    sendChannel.Reader,
                    token
                    );

                var checksum = SprdChecksum.Instance;

                sendTask = Task.Run(async () =>
                {
                    for (ulong i = 0; i < dataLength;)
                    {
                        data.Position = (long)i;
                        token.ThrowIfCancellationRequested();
                        ushort nowReadSize = (ushort)Math.Min(dataLength - i, blocksize);
                        byte[] block = new byte[nowReadSize];

                        // 长度取偶后可能比实际文件多 1 字节，读不满就用 0xFF 补齐，
                        // 不能抛 EndOfStream。
                        int filled = 0;
                        while (filled < block.Length)
                        {
                            int read = data.Read(block, filled, block.Length - filled);
                            if (read <= 0) break;
                            filled += read;
                        }
                        if (filled < block.Length) Array.Fill(block, (byte)0xFF, filled, block.Length - filled);

                        await sendChannel.Writer.WriteAsync(new Packet(BSL_CMD_MIDST_DATA, block, checksum), token);
                        i += nowReadSize;
                    }
                    sendChannel.Writer.Complete();
                });

                int packetCounts = 0;
                int expectedPacketsCounts = (int)Math.Ceiling((double)dataLength / blocksize);

                await foreach (var packet in receiveChannel.Reader.ReadAllAsync(token))
                {
                    if (packet.Type != BSL_REP_ACK)
                        throw new UnexpectedResponseException(packet.Type);
                    UpdatePercentage?.Invoke(
                        packetCounts == expectedPacketsCounts ? (int)Percentage : (int)((long)++packetCounts * blocksize / (double)dataLength * Percentage)
                        );
                    nowBytes += blocksize;
                    if (packetCounts >= expectedPacketsCounts)
                        break;

                }

                completed = true;
            }
            finally
            {

                sw.Stop();
                cts.Cancel();
                cts.Dispose();
                try
                {
                    await StatusMonitor;
                }
                catch (OperationCanceledException)
                {

                }
                handler.SendPacketAndReceive(BSL_CMD_END_DATA);

                if (sendAndReceiveTask != null)
                    try
                    {
                        await sendAndReceiveTask;
                    }
                    catch (OperationCanceledException)
                    {

                    }
                if (sendTask != null)
                    try
                    {
                        await sendTask;
                    }
                    catch (OperationCanceledException)
                    {

                    }
                if (completed)
                {
                    Log?.Invoke($"{partName}分区写入完毕");
                    Log?.Invoke($"耗时{sw.Elapsed:g}");
                }
            }
        }
        public async Task WritePartitionWithoutVerifyAsync(string partName, List<Partition> partitions, Stream data, CancellationToken token)
        {
            if (partName == "splloader" || partName == "ubipac" || partName == "sml") return;
            const string forceName = "skip_verify";

            List<Partition> temp = partitions.ToList();

            int index = temp.FindIndex(p => p.Name == partName);

            if (index < 0)
            {
                Log?.Invoke($"分区{partName}不存在，无法写入");
                return;
            }

            var updatedPartition = temp[index];
            updatedPartition.Name = forceName;
            temp[index] = updatedPartition;

            try
            {
                Repartition(temp);
                bool a = CheckPartitionExist(forceName);
                await WritePartitionAsync(forceName, data, token);
            }
            finally
            {
                Repartition(partitions);
            }
        }
        public void WritePartitionWithoutVerify(string partName, List<Partition> partitionListWithoutSplloader, byte[] data, ulong offset = 0)
        {
            using var ms = new MemoryStream(data);
            WritePartitionWithoutVerify(partName, partitionListWithoutSplloader, ms, offset);
        }
        public void WritePartitionWithoutVerify(string partName, List<Partition> partitionListWithoutSplloader, Stream data, ulong offset = 0)
        {
            const string forceName = "skip_verify";

            List<Partition> temp = partitionListWithoutSplloader.ToList();

            int index = temp.FindIndex(p => p.Name == partName);

            if (index < 0)
            {
                Log?.Invoke($"分区{partName}不存在，无法写入");
                return;
            }

            var updatedPartition = temp[index];
            updatedPartition.Name = forceName;
            temp[index] = updatedPartition;

            Repartition(temp);

            if (offset == 0)
                WritePartition(forceName, data);
            else
                WritePartition(forceName, data, offset);

            Repartition(partitionListWithoutSplloader);
        }
        #endregion
        #region 读取分区
        byte[] CreateReadPartitionRequest(uint nowReadSize, ulong nowReadOffset, bool useMode64)
        {
            byte[] result = new byte[useMode64 ? 12 : 8];
            CreateReadPartitionRequest(result, nowReadSize, nowReadOffset, useMode64);
            return result;
        }
        void CreateReadPartitionRequest(Memory<byte> buffer, uint nowReadSize, ulong nowReadOffset, bool use64Mode)
        {
            if (buffer.Length < 8) throw new ArgumentException();
            if (use64Mode && buffer.Length < 12) throw new ArgumentException();
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.Span, nowReadSize);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.Span.Slice(4), (uint)(nowReadOffset & 0xffffffff));
            if (use64Mode) BinaryPrimitives.WriteUInt32LittleEndian(buffer.Span.Slice(8), (uint)(nowReadOffset >> 32));
        }
        public void ReadPartitionCustomize(Stream partDataStream, string partName, ulong size, ulong offset = 0)
        {
            if (!CheckPartitionExist(partName)) return;
            if (partName == "splloader" || partName == "ubipac" || partName == "uboot" || partName == "sml" | partName == "trustos")
                PerBlockSize = 0x1000;
            if (partName.Contains("fixnv1")) partName = partName.Replace('1', '2');
            ushort originBlockSize = PerBlockSize;
            bool useMode64 = size >> 32 != 0;
            Packet readPacket = handler.SendPacketAndReceive(BSL_CMD_READ_START, CreateSelectPartitionRequest(partName, (uint)size));
            CancellationTokenSource cts = new CancellationTokenSource();
            try
            {

                if (readPacket.Type != BSL_REP_ACK)
                    throw new UnexpectedResponseException(readPacket.Type);
                Log?.Invoke($"开始读取{partName}分区");
                StartStatusMonitor(500, size, cts.Token);
                byte[] tempData = new byte[useMode64 ? 12 : 8];
                for (ulong nowOffset = offset; nowOffset < size + offset;)
                {
                    uint nowReadSize = (uint)Math.Min(size + offset - nowOffset, PerBlockSize);
                    CreateReadPartitionRequest(tempData, nowReadSize, nowOffset, useMode64);
                    readPacket = handler.SendPacketAndReceive(BSL_CMD_READ_MIDST, tempData);
                    nowBytes += nowReadSize;
                    if (readPacket.Type != BSL_REP_READ_FLASH) throw new UnexpectedResponseException(readPacket.Type);
                    partDataStream.WriteAsync(readPacket.Data, 0, readPacket.Data.Length);
                    nowOffset += nowReadSize;
                    UpdatePercentage?.Invoke((int)(nowOffset / (float)size * Percentage));
                }
            }
            finally
            {
                cts.Cancel();
                cts.Dispose();
                PerBlockSize = originBlockSize;
                readPacket = handler.SendPacketAndReceive(BSL_CMD_READ_END);
                if (readPacket.Type != BSL_REP_ACK) throw new UnexpectedResponseException(readPacket.Type);
                Log?.Invoke($"{partName}分区读取完毕");
            }
        }
        public async Task ReadPartitionCustomizeAsync(Stream partDataStream, string partName, ulong size, CancellationToken ct, ulong offset = 0)
        {
            if (!CheckPartitionExist(partName))
                return;

            bool useMode64 = size >> 32 != 0;
            ushort originBlockSize = PerBlockSize;
            if (partName == "splloader" || partName == "ubipac" ||
                partName == "uboot")
            {
                PerBlockSize = 0x1000;
            }
            if (partName.Contains("fixnv1"))
                partName = partName.Replace('1', '2');
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ct = cts.Token;
            var statusMonitor = StartStatusMonitor(500, size, ct);
            var sendChannel = Channel.CreateBounded<Packet>(new BoundedChannelOptions(20) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });
            var receiveChannel = Channel.CreateUnbounded<Packet>();
            Task? sendReadPacketsTask = null;
            Task? sendAndReceiveTask = null;
            Stopwatch sw = new();
            sw.Start();
            try
            {


                var ack = handler.SendPacketAndReceive(BSL_CMD_READ_START, CreateSelectPartitionRequest(partName, size + offset));
                if (ack.Type != BSL_REP_ACK)
                    throw new UnexpectedResponseException(ack.Type);
                Log?.Invoke($"开始读取{partName}分区（SPRDClientCore多线程极速读取中）");
                sendAndReceiveTask = handler.SendPacketsAndReceiveAsync(
    receiveChannel.Writer,
    sendChannel.Reader,
    cts.Token
);
                IChecksum checksum = SprdChecksum.Instance;

                sendReadPacketsTask = Task.Run(async () =>
                {
                    for (ulong i = offset; i < size + offset;)
                    {
                        ct.ThrowIfCancellationRequested();
                        uint nowReadSize = (uint)Math.Min(PerBlockSize, size + offset - i);
                        await sendChannel.Writer.WriteAsync(new Packet(BSL_CMD_READ_MIDST, CreateReadPartitionRequest(nowReadSize, i, useMode64), checksum), ct);
                        i += nowReadSize;
                    }
                    sendChannel.Writer.Complete();
                }, ct);
                {
                    int bytesToWrite;
                    await foreach (var packet in receiveChannel.Reader.ReadAllAsync(ct))
                    {
                        if (packet.Type != BSL_REP_READ_FLASH)
                            throw new UnexpectedResponseException(packet.Type);
                        bytesToWrite = (int)Math.Min((ulong)packet.Data.Length, size - (ulong)nowBytes);
                        partDataStream.Write(packet.Data, 0, bytesToWrite);
                        nowBytes += bytesToWrite;
                        UpdatePercentage?.Invoke((int)(nowBytes / (float)size * Percentage));
                        if ((ulong)nowBytes >= size)
                            break;
                    }
                }
                if (ct.IsCancellationRequested)
                    UpdatePercentage?.Invoke(0);
            }
            finally
            {
                sw.Stop();
                cts.Cancel();
                cts.Dispose();

                try
                {
                    await statusMonitor;
                }
                catch (OperationCanceledException) { }

                if (sendReadPacketsTask != null)
                    try
                    {
                        await sendReadPacketsTask;
                    }
                    catch (OperationCanceledException) { }
                if (sendAndReceiveTask != null)
                    try
                    {

                        await sendAndReceiveTask;
                    }
                    catch (OperationCanceledException) { }

                handler.SendPacketAndReceive(BSL_CMD_READ_END);
                PerBlockSize = originBlockSize;
                Log?.Invoke($"耗时{sw.Elapsed.ToString("g")}");
                Log?.Invoke($"读取{partName}分区结束,大小：{size / 1024.0 / 1024.0:0.00}mb,偏移量:0x{offset:x}");
            }

        }
        #endregion
        public void ErasePartition(string partName, int timeout = 40000)
        {
            int originTimeout = handler.Timeout;
            handler.Timeout = timeout;
            if (handler.SendPacketAndReceive(BSL_CMD_ERASE_FLASH, CreateSelectPartitionRequest(partName, 0)).Type != BSL_REP_ACK)
                Log?.Invoke($"擦除{partName}分区失败");
            else Log?.Invoke($"已擦除{partName}分区");
            handler.Timeout = originTimeout;
        }
        public ulong GetPartitionSize(string partName)
        {
            if (partName.Contains("nv1") || partName.Contains("nv2"))
            {
                partName = partName.Replace('1', '2');
                Packet packet = handler.SendPacketAndReceive(BSL_CMD_READ_START, CreateSelectPartitionRequest(partName, 8));

                if (packet.Type != BSL_REP_ACK) throw new UnexpectedResponseException(packet.Type);

                uint[] tempData = { 8, 0 };
                byte[] data = new byte[tempData.Length * sizeof(uint)];
                Buffer.BlockCopy(tempData, 0, data, 0, data.Length);
                packet = handler.SendPacketAndReceive(BSL_CMD_READ_MIDST, data);
                if (packet.Type != BSL_REP_READ_FLASH) throw new UnexpectedResponseException(packet.Type);
                handler.SendPacketAndReceive(BSL_CMD_READ_END);
                uint _temp = BinaryPrimitives.ReadUInt32LittleEndian(packet.Data.AsSpan());
                if (_temp != 0x00004e56)
                    throw new BadPacketException("错误的响应");
                return BinaryPrimitives.ReadUInt32LittleEndian(packet.Data.AsSpan(4));
            }
            int end = 20;
            ulong offset = 0;
            bool incrementing = true;
            var temp = handler.SendPacketAndReceive(BSL_CMD_READ_START, CreateSelectPartitionRequest(partName, 0xffffffff));
            bool nandMode = false;
            if (temp.Type != BSL_REP_ACK)
                nandMode = true;
            else
            {
                uint[] tempData = { 0x200, 0, 0 };
                byte[] data = new byte[tempData.Length * sizeof(uint)];
                Buffer.BlockCopy(tempData, 0, data, 0, data.Length);
                temp = handler.SendPacketAndReceive(BSL_CMD_READ_MIDST, data);
                using BinaryStream bs = new MemoryStream(temp.Data);
                if (temp.Data.Length >= 8 && bs.NowPosUint == 0x42544844)
                {
                    Log?.Invoke("检测为bsp分区");
                    bs.Position = 0x30;
                    return bs.NowPosUint + 0x200 + 0x350;
                }
            }
            if (nandMode)
            {
                handler.SendPacketAndReceive(BSL_CMD_READ_END);
                bool validNandSize(string partName, int validSize)
                {
                    SprdCommand ret = handler.SendPacketAndReceive(BSL_CMD_READ_START, CreateSelectPartitionRequest(partName, (ulong)validSize * 128UL * 1024UL)).Type;
                    handler.SendPacketAndReceive(BSL_CMD_READ_END);
                    return ret == BSL_REP_ACK;
                }
                ;
                int low = 1, high = 1;
                while (validNandSize(partName, high))
                {
                    low = high;
                    high *= 2;
                }
                int i_min = high;
                while (low <= high)
                {
                    int mid = low + (high - low) / 2;
                    if (validNandSize(partName, mid))
                    {
                        low = mid + 1;
                    }
                    else
                    {
                        i_min = mid;
                        high = mid - 1;
                    }
                }
                offset = (ulong)(i_min - 1) * 128 * 1024;
            }
            else
            {
                byte[] data = new byte[3 * sizeof(uint)];
                for (int i = end; i >= end;)
                {
                    ulong trial = offset + (1UL << i) - (1UL << end);
                    uint low = (uint)trial;
                    uint high = (uint)(trial >> 32);
                    Buffer.BlockCopy(new uint[] { 4, low, high }, 0, data, 0, data.Length);

                    var resp = handler.SendPacketAndReceive(BSL_CMD_READ_MIDST, data).Type;

                    if (incrementing)
                    {
                        if (resp != BSL_REP_READ_FLASH)
                        {
                            if (trial == 0) break;
                            offset += 1UL << i - 1;
                            i -= 2;
                            incrementing = false;
                        }
                        else
                        {
                            i = i == 10 ? i + 11 : i + 1;
                        }
                    }
                    else
                    {
                        if (resp == BSL_REP_READ_FLASH)
                            offset += 1UL << i;
                        i--;
                    }
                }
                handler.SendPacketAndReceive(BSL_CMD_READ_END);
            }
            Log?.Invoke($"{partName}分区大小：{offset >> 20}MB");
            return offset;
        }
        public (List<Partition> partitions, GetPartitionsMethod finalMethod) GetPartitionsAndStorageInfo(GetPartitionsMethod method = GetPartitionsMethod.ConvertExtTable, Action<string>? SpecifiedLog = null, Func<Task<bool>>? CheckConfirm = null, CancellationToken token = default)
        {
            List<Partition> partList = new List<Partition>();
            if (CheckPartitionExist("ubipac"))
            {
                Log?.Invoke("检测到设备为nand机型");
                SpecifiedLog?.Invoke("检测到设备为nand机型");
                method = GetPartitionsMethod.TraverseCommonPartitions;
            }
            switch (method)
            {
                default: throw new ArgumentException();
                case GetPartitionsMethod.ConvertExtTable:
                    if (!CheckPartitionExist("user_partition"))
                    {
                        if (CheckConfirm != null)
                            if (!CheckConfirm.Invoke().Result)
                                goto case GetPartitionsMethod.SendReadPartitionPacket;
                            else
                                goto case GetPartitionsMethod.TraverseCommonPartitions;

                        goto case GetPartitionsMethod.SendReadPartitionPacket;
                    }
                    Log?.Invoke("尝试使用方法一获取分区表");
                    SpecifiedLog?.Invoke("尝试使用方法一获取分区表");
                    using (MemoryStream? ms = new MemoryStream())
                    {
                        ReadPartitionCustomize(ms, "user_partition", 32 * 1024);
                        if (ms != null)
                        {
                            var tmp = GptConverter.ParseGptTable(ms, out var storageType);
                            tmp.Insert(0, new Partition() { Name = "splloader", Size = GetPartitionSize("splloader"), IndicesToMB = 20 });
                            return (tmp, GetPartitionsMethod.ConvertExtTable);
                        }
                        else
                        {
                            Log?.Invoke("方法一获取失败");
                            SpecifiedLog?.Invoke("方法一获取失败");
                            goto case GetPartitionsMethod.SendReadPartitionPacket;
                        }
                    }
                case GetPartitionsMethod.SendReadPartitionPacket:
                    Log?.Invoke("尝试使用方法二获取分区表");
                    SpecifiedLog?.Invoke("尝试使用方法二获取分区表");
                    partList.Clear();
                    Packet packet = handler.SendPacketAndReceive(BSL_CMD_READ_PARTITION);
                    if (packet.Type == BSL_REP_READ_PARTITION)
                    {
                        byte[] partNameBytes = new byte[36 * sizeof(char)],
                            partSizeBytes = new byte[sizeof(uint)];
                        int indices = 10; // 1024
                        int partCount = packet.Data.Length / (partNameBytes.Length + partSizeBytes.Length);
                        for (int i = 0; i < packet.Data.Length; i += partNameBytes.Length + partSizeBytes.Length)
                        {
                            while (BinaryPrimitives.ReadUInt32LittleEndian(packet.Data.AsSpan(i + partNameBytes.Length, partSizeBytes.Length)) >> indices == 0)
                                indices--;
                        }
                        partList.Add(new Partition() { Name = "splloader", Size = GetPartitionSize("splloader"), IndicesToMB = 20 });
                        for (int i = 0; i < packet.Data.Length; i += partNameBytes.Length + partSizeBytes.Length)
                        {
                            partList.Add(new Partition
                            {
                                Name = Encoding.Unicode.GetString(packet.Data, i, partNameBytes.Length),
                                Size = BinaryPrimitives.ReadUInt32LittleEndian(packet.Data.AsSpan(i + partNameBytes.Length, partSizeBytes.Length)),
                                IndicesToMB = indices
                            });

                        }
                        return (partList, GetPartitionsMethod.SendReadPartitionPacket);
                    }
                    else
                    {
                        Log?.Invoke($"方法二获取失败：{packet.Type.ToString()}");
                        SpecifiedLog?.Invoke($"方法二获取失败：{packet.Type.ToString()}");
                        goto case GetPartitionsMethod.TraverseCommonPartitions;
                    }
                case GetPartitionsMethod.TraverseCommonPartitions:
                    Log?.Invoke("使用兼容性方法获取分区表");
                    SpecifiedLog?.Invoke("使用兼容性方法获取分区表");
                    partList.Clear();
                    foreach (string partName in Partition.CommonPartitions)
                    {
                        token.ThrowIfCancellationRequested();   // 兼容路径要逐个探测，可能很慢
                        if (CheckPartitionExist(partName))
                        {
                            partList.Add(new Partition { Name = partName, Size = GetPartitionSize(partName), IndicesToMB = 20 });
                        }
                    }
                    return (partList, GetPartitionsMethod.TraverseCommonPartitions);
            }
        }
        public void Repartition(List<Partition> partitions)
        {
            if (partitions[0].Name == "splloader") partitions.RemoveAt(0);
            byte[] repartitionData = new byte[partitions.Count * (36 * sizeof(char) + sizeof(uint))];
            int i = 0;
            foreach (Partition partition in partitions)
            {
                if (partition.Name.Length > 35)
                {
                    Log?.Invoke($"分区{partition.Name}名称过长，无法重新分区");
                    continue;
                }

                CreateSelectPartitionRequest(repartitionData.AsMemory(i), partition.Name, partition.Name == "userdata" ? 0xffffffff : partition.Size >> partition.IndicesToMB);
                i += 36 * sizeof(char) + sizeof(uint);
            }
            var a = handler.SendPacketAndReceive(BSL_CMD_REPARTITION, repartitionData).Type;
            if (a != BSL_REP_ACK)
            {
                throw new UnexpectedResponseException(a);
            }
        }
        private byte[] CreateSelectPartitionRequest(string partName,
                                                    ulong size,
                                                    IChecksum? checksum = null)
        {
            bool useMode64 = size >> 32 != 0;
            byte[] result = new byte[useMode64 ? 80 : 76];
            CreateSelectPartitionRequest(result, partName, size, checksum);
            return result;
        }
        private void CreateSelectPartitionRequest(Memory<byte> partData, string partName, ulong size, IChecksum? checksum = null)
        {
            bool useMode64 = size >> 32 != 0;
            if (partData.Length < 76) throw new ArgumentException();
            if (useMode64 && partData.Length < 80) throw new ArgumentException();
            Encoding.Unicode.GetBytes(partName).CopyTo(partData.Span.Slice(0, 72));
            BinaryPrimitives.WriteUInt32LittleEndian(partData.Span.Slice(72, 4), (uint)size);
            if (useMode64) BinaryPrimitives.WriteUInt32LittleEndian(partData.Span.Slice(76, 4), (uint)(size >> 32));
        }


        public bool SendAndCheck(SprdCommand sendType, SprdCommand expectedType = BSL_REP_ACK)
        {
            Packet res = handler.SendPacketAndReceive(sendType);
            if (res.Type != BSL_REP_VERIFY_ERROR) return res.Type == expectedType;

            // 设备校验失败时说明双方校验算法不一致，切换后重试一次。
            // 如果切换后仍然校验失败，说明问题不在校验算法，必须回滚，否则后续所有包都会用错算法。
            bool originalUseCrc = handler.UseCrc;
            handler.UseCrc = !originalUseCrc;
            res = handler.SendPacketAndReceive(sendType);
            if (res.Type == BSL_REP_VERIFY_ERROR) handler.UseCrc = originalUseCrc;
            return res.Type == expectedType;
        }
        public DaInfo? ExecuteDataAndConnect(Stages stage, bool isAfterSendingExecAddr = false)
        {
            switch (stage)
            {
                default: throw new ArgumentException();
                case Stages.Brom:
                    // native execute_fdl1：若已单独发送 EXEC_ADDR/EXEC_ADDR2 载荷，则不再发送 EXEC_DATA。
                    if (!isAfterSendingExecAddr && !SendAndCheck(BSL_CMD_EXEC_DATA))
                        throw new SprdException("FDL1 未确认执行（BSL_CMD_EXEC_DATA）。");
                    Log?.Invoke("已执行 fdl1");
                    HandshakeFdl1();
                    return null;
                case Stages.Fdl1:
                    return ExecuteFdl2AndHandshake();
            }
        }

        /// <summary>
        /// native execute_fdl1 的收尾流程：清 CRC16 → 反复 CHECK_BAUD 直到收到 BSL_REP_VER → CONNECT → KEEP_CHARGE。
        /// FDL1 刚执行完时设备需要时间启动，单次 CHECK_BAUD 很容易超时。
        /// </summary>
        public void HandshakeFdl1(int retries = 5, int retryDelayMs = 500)
        {
            handler.UseCrc = false;

            // 除了次数，再加一道总时限：单次 CHECK_BAUD 的重试链本身可能耗掉几十秒，
            // 之前一旦设备不再响应，界面就停在这一步且没有任何输出，看起来像卡死。
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            for (int attempt = 0; ; attempt++)
            {
                CancelToken.ThrowIfCancellationRequested();
                Packet? response = null;
                try
                {
                    response = handler.SendPacketAndReceive(BSL_CMD_CHECK_BAUD);
                }
                catch (ResponseTimeoutReachedException)
                {
                    // 与 native 一致：超时属于可重试情况
                }

                if (response?.Type == BSL_REP_VER)
                {
                    Log?.Invoke("FDL1 已响应 CHECK_BAUD");
                    break;
                }

                string detail = response is { } packet ? $"返回 {packet.Type}" : "超时";
                Log?.Invoke($"FDL1 第 {attempt + 1}/{retries} 次 CHECK_BAUD 无响应（{detail}）");

                if (attempt >= retries - 1 || DateTime.UtcNow > deadline)
                    throw new ResponseTimeoutReachedException(
                        $"FDL1 握手失败：{retries} 次 CHECK_BAUD 均未收到版本响应。设备可能未真正启动 FDL1，或已在 reset 后重新枚举。");

                if (CancelToken.CanBeCanceled)
                {
                    if (CancelToken.WaitHandle.WaitOne(retryDelayMs)) CancelToken.ThrowIfCancellationRequested();
                }
                else
                {
                    Thread.Sleep(retryDelayMs);
                }
            }

            if (!SendAndCheck(BSL_CMD_CONNECT))
                throw new SprdException("FDL1 未确认 CONNECT。");
            Log?.Invoke("已与 fdl1 握手");
            if (!SendAndCheck(BSL_CMD_KEEP_CHARGE))
                Log?.Invoke("设备不支持 KEEP_CHARGE，忽略");
            else
                Log?.Invoke("已尝试保持充电状态");
        }

        /// <summary>
        /// native execute_fdl2_or_payload：发送 EXEC_DATA 并等待最多 15 秒；
        /// 设备可能回 ACK，也可能回 BSL_REP_INCOMPATIBLE_PARTITION（载荷即 DA Info）。
        /// 只有在设备确认后才关闭 0x7D 转码，否则会与设备帧格式不一致导致后续命令全部失步。
        /// </summary>
        public DaInfo? ExecuteFdl2AndHandshake(int timeoutMs = 15000)
        {
            CancelToken.ThrowIfCancellationRequested();
            int originTimeout = Timeout;
            Timeout = Math.Max(originTimeout, timeoutMs);
            try
            {
                Packet response = handler.SendPacketAndReceive(BSL_CMD_EXEC_DATA);
                if (response.Type != BSL_REP_ACK && response.Type != BSL_REP_INCOMPATIBLE_PARTITION)
                    throw new UnexpectedResponseException(response.Type);

                DaInfo? daInfo = response.Type == BSL_REP_INCOMPATIBLE_PARTITION
                    ? GetDaInfo(response.Data)
                    : null;
                LastDaInfo = daInfo;
                if (daInfo is { } info)
                    Log?.Invoke($"DA Info：bDisableHDLC={info.bDisableHDLC}，bSupportRawData={info.bSupportRawData}，dwStorageType=0x{info.dwStorageType:X}");

                // 尽量关闭转码以提升传输效率，但必须以设备确认为准。
                if (SendAndCheck(BSL_CMD_DISABLE_TRANSCODE))
                {
                    handler.Transcode = false;
                    Log?.Invoke("已关闭 0x7D 转码");
                }
                else
                {
                    Log?.Invoke("设备未确认关闭 0x7D 转码，保持转码模式");
                }

                Log?.Invoke("已执行 fdl2 并握手");
                return daInfo;
            }
            finally
            {
                Timeout = originTimeout;
            }
        }

        /// <summary>
        /// native execute_fdl1 的 EXEC_ADDR2 分支：FDL1 与 EXEC 载荷之间用 MIDST_DATA 填充 gap。
        /// START_DATA 只声明 FDL1 自身长度，gap 与 EXEC 都以 MIDST_DATA 顺序写入，最后由 EXEC_DATA 启动。
        /// </summary>
        public void SendFileWithExecGap(FileStream fdlFile, uint fdlAddress, FileStream execFile, uint execAddress, uint perBlockSize = 528)
        {
            long fdlLength = fdlFile.Length;
            long execLength = execFile.Length;
            long endOfFdl = fdlAddress + fdlLength;
            if (execAddress < endOfFdl)
                throw new InvalidOperationException(
                    $"EXEC_ADDR2 地址 0x{execAddress:X8} 小于 FDL1 结束地址 0x{endOfFdl:X8}，无法填充 gap。");

            SendFile(fdlFile, fdlAddress, perBlockSize, sendEndData: false);

            long gap = execAddress - endOfFdl;
            if (gap > 0)
            {
                var filler = new byte[perBlockSize];
                long remaining = gap;
                while (remaining > 0)
                {
                    int chunk = (int)Math.Min(remaining, perBlockSize);
                    Packet ack = handler.SendPacketAndReceive(BSL_CMD_MIDST_DATA, filler.AsMemory(0, chunk));
                    if (ack.Type != BSL_REP_ACK) throw new UnexpectedResponseException(ack.Type);
                    remaining -= chunk;
                }
                Log?.Invoke($"已填充 FDL1 与 EXEC_ADDR2 之间的 {gap} 字节 gap");
            }

            if (execLength <= 0) throw new InvalidOperationException("EXEC_ADDR2 文件为空。");
            var execData = new byte[execLength];
            execFile.Position = 0;
            execFile.ReadExactly(execData, 0, execData.Length);
            Packet execAck = handler.SendPacketAndReceive(BSL_CMD_MIDST_DATA, execData);
            if (execAck.Type != BSL_REP_ACK) throw new UnexpectedResponseException(execAck.Type);
            Log?.Invoke($"已发送 EXEC_ADDR2 载荷 {execLength} 字节");
        }

        /// <summary>
        /// miscdata 中记录 BL 解锁状态的区域（对照 tomking062 的 unlock.bat：
        /// `read_part miscdata 8192 64`，64 字节全 0 表示未解锁）。
        /// </summary>
        public const int UnlockStateOffset = 8192;
        public const int UnlockStateLength = 64;

        /// <summary>
        /// 读取 Bootloader 解锁状态。
        /// 返回 raw 便于界面/日志展示，description 是给用户看的一句话。
        /// </summary>
        public (bool unlocked, string description, byte[] raw) ReadBootloaderUnlockState()
        {
            using var buffer = new MemoryStream();
            ReadPartitionCustomize(buffer, "miscdata", UnlockStateLength, UnlockStateOffset);
            byte[] raw = buffer.ToArray();

            if (raw.Length < UnlockStateLength)
                return (false, $"未能读取 miscdata（只读到 {raw.Length} 字节），设备可能不支持该检查。", raw);

            bool allZero = true;
            foreach (byte b in raw)
                if (b != 0) { allZero = false; break; }

            if (allZero)
                return (false, "未解锁（miscdata 全 0）", raw);

            // 已解锁时：前 32 字节是标识字符串，后面 16+16 字节是两组哈希
            string id = Encoding.ASCII.GetString(raw, 0, 32).TrimEnd('\0', ' ');
            string hash1 = Convert.ToHexString(raw, 32, 16);
            string hash2 = Convert.ToHexString(raw, 48, 16);
            string printable = new string(id.Where(c => !char.IsControl(c)).ToArray());
            return (true, $"已解锁：{printable}（{hash1} / {hash2}）", raw);
        }

        /// <summary>
        /// native erase_partition(name="all")：选择名为 erase_all、大小为 0xFFFFFFFF 的分区执行整片擦除。
        /// </summary>
        public void EraseAll(int timeoutMs = 100000)
        {
            int originTimeout = Timeout;
            Timeout = Math.Max(originTimeout, timeoutMs);
            try
            {
                Packet response = handler.SendPacketAndReceive(BSL_CMD_ERASE_FLASH, CreateSelectPartitionRequest("erase_all", 0xffffffff));
                if (response.Type != BSL_REP_ACK)
                    throw new UnexpectedResponseException(response.Type);
                Log?.Invoke("已执行整片擦除");
            }
            finally
            {
                Timeout = originTimeout;
            }
        }
        public static DaInfo GetDaInfo(byte[] data)
        {
            var daInfo = new DaInfo();

            if (data.Length > 6)
            {
                if (data.Length >= 4 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4)) == 0x7477656E)
                {
                    int len = 4;
                    while (len + 4 <= data.Length) // 确保可以读取Type和Length
                    {
                        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(len, 2));
                        ushort length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(len + 2, 2));
                        len += 4; // 移动过Type和Length

                        // 根据Type处理Value，并跳过Length字节
                        switch (type)
                        {
                            case 0: // bDisableHDLC (uint)
                                if (len + 4 <= data.Length)
                                    daInfo.bDisableHDLC = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(len, 4));
                                len += length; // 跳过Length字节
                                break;
                            case 2: // bSupportRawData (byte)
                                if (len < data.Length)
                                    daInfo.bSupportRawData = data[len];
                                len += length;
                                break;
                            case 3: // dwFlushSize (uint)
                                if (len + 4 <= data.Length)
                                    daInfo.dwFlushSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(len, 4));
                                len += length;
                                break;
                            case 6: // dwStorageType (uint)
                                if (len + 4 <= data.Length)
                                    daInfo.dwStorageType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(len, 4));
                                len += length;
                                break;
                            default:
                                len += length; // 跳过未知类型的Value
                                break;
                        }
                    }
                }
                else
                {
                    int offset = 0;
                    if (offset + 4 <= data.Length)
                    {
                        daInfo.dwVersion = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
                        offset += 4;
                    }
                    if (offset + 4 <= data.Length)
                    {
                        daInfo.bDisableHDLC = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
                        offset += 4;
                    }
                    if (offset < data.Length)
                    {
                        daInfo.bIsOldMemory = data[offset++];
                    }
                    if (offset < data.Length)
                    {
                        daInfo.bSupportRawData = data[offset++];
                    }
                    // 预留bReserve[2]
                    if (offset + 2 <= data.Length)
                    {
                        daInfo.bReserve = new byte[2] { data[offset], data[offset + 1] };
                        offset += 2;
                    }
                    if (offset + 4 <= data.Length)
                    {
                        daInfo.dwFlushSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
                        offset += 4;
                    }
                    if (offset + 4 <= data.Length)
                    {
                        daInfo.dwStorageType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
                        offset += 4;
                    }
                    // 预留dwReserve[59]
                    daInfo.dwReserve = new uint[59];
                    for (int i = 0; i < 59 && offset + 4 <= data.Length; i++, offset += 4)
                        daInfo.dwReserve[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
                }
            }

            return daInfo;
        }
        private static byte[] StructToBytes<T>(T obj, int size) where T : struct
        {
            //int size = Marshal.SizeOf(obj);
            byte[] bytes = new byte[size];
            nint ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(obj, ptr, false);
                Marshal.Copy(ptr, bytes, 0, size);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            return bytes;
        }
        public static ulong StringToSize(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
                return 0;
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                string hexPart = s.Substring(2);
                if (uint.TryParse(hexPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hexValue))
                    return hexValue;
                throw new ArgumentException($"无法解析十六进制数：{s}", nameof(s));
            }

            var units = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase)
    {
        { "B", 1UL },
        { "",  1UL },
        { "K", 1024UL },
        { "KB", 1024UL },
        { "M", 1024UL * 1024 },
        { "MB", 1024UL * 1024 },
        { "G", 1024UL * 1024 * 1024 },
        { "GB", 1024UL * 1024 * 1024 },
        { "T", 1024UL * 1024 * 1024 * 1024 },
        { "TB", 1024UL * 1024 * 1024 * 1024 },
    };

            var match = Regex.Match(s, @"^(?<num>\d+)(?<unit>[a-zA-Z]{0,2})$");
            if (!match.Success)
                throw new ArgumentException($"格式不正确：{s}", nameof(s));

            string numPart = match.Groups["num"].Value;
            string unitPart = match.Groups["unit"].Value.ToUpperInvariant();

            if (!ulong.TryParse(numPart, out ulong number))
                throw new ArgumentException($"无法解析数字部分：{numPart}", nameof(s));
            if (!units.TryGetValue(unitPart, out ulong multiplier))
                throw new ArgumentException($"不支持的单位：{unitPart}", nameof(s));

            ulong result = number * multiplier;
            if (result > ulong.MaxValue)
                throw new OverflowException($"结果超过最大值：{result}");

            return result;
        }
        public static void SavePartitionsToXml(List<Partition> partitions, Stream stream)
        {
            if (partitions[0].Name == "splloader") partitions.RemoveAt(0);
            var doc = new XDocument(
                new XElement("Partitions",
                    partitions.Select(p =>
                        new XElement("Partition",
                            new XAttribute("id", p.Name),
                            new XAttribute("size", p.Name == "userdata" ? "0xFFFFFFFF" : Math.Ceiling(p.Size / (double)(1 << p.IndicesToMB)))
                        )
                    )
                )
            );

            doc.Save(stream);
        }
        public static List<Partition> LoadPartitionsXml(string xmlContent)
        {
            Func<string, ulong> ParseSize = (sizeString) =>
            {
                if (sizeString.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    return Convert.ToUInt64(sizeString.Substring(2), 16);
                }
                return Convert.ToUInt64(sizeString);
            };
            var partitions = new List<Partition>();
            var doc = XDocument.Parse(xmlContent);

            var nodes = doc.XPathSelectElements("//Partitions/Partition");

            foreach (var node in nodes)
            {
                var nameAttr = node.Attribute("id");
                var sizeAttr = node.Attribute("size");

                if (nameAttr == null || sizeAttr == null) continue;

                try
                {
                    var partition = new Partition
                    {
                        Name = nameAttr.Value,
                        Size = ParseSize(sizeAttr.Value),
                        IndicesToMB = 0
                    };
                    partitions.Add(partition);
                }
                catch (FormatException)
                {
                }
            }

            return partitions;
        }
    }
}
