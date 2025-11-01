namespace SPRDClientCore.Utils.SprdBspOperator
{
    public class TrustosAvbPatcher(BinaryStream trustos)
    {
        private BinaryStream trustosStream = trustos;
        private static readonly byte[] bytesOnNewDevices = {
                0xE0,0x03,0x14,0x2a,//MOV             W0, W20
                0xF3,0x53,0x41,0xa9,//LDP             X19, X20
                0xF5,0x5B,0x42,0xa9,//LDP             X21, X22
                0xF7,0x63,0x43,0xa9,//LDP             X23, X24
                0xF9,0x6B,0x44,0xa9,//LDP             X25, X26
                0xFB,0x73,0x45,0xa9,//LDP             X27, X28
                0xFD,0x7B,0xDF,0xA8,//LDP             X29, X30
                0xc0,0x03,0x5f,0xd6 //ret
            };
        private static readonly byte[] bytesOnMostDevices = {
                0xE0,0x03,0xcc,0xcc,//mov w0,??
                0xcc,0xcc,0xcc,0xa9,//ldp ??
                0xcc,0xcc,0xcc,0xa9,//ldp ??
                0xcc,0xcc,0xcc,0xa9,//ldp ??
                0xcc,0xcc,0xcc,0xa9,//ldp ??
                0xcc,0xcc,0xcc,0xa9,//ldp ??
                0xcc,0xcc,0xcc,0xcc,//ldp ??
                0xff,0xcc,0xcc,0x91,//add sp,sp,??
                0xc0,0x03,0x5f,0xd6 //ret
            };
        private static readonly byte[] stpCommand = {
            0xfd, 0x7b, 0xcc, 0xa9
        };
        private static readonly byte[] blCommand = {
            0x00, 0x94
        };
        private static readonly byte[] cbzCommand ={
            0x00, 0xb4
        };
        public event Action<string>? Log;
        public void PatchTrustosAvb()
        {
            trustosStream.Position = 0;
            var temp = trustosStream.FindAllBytesSequences(bytesOnMostDevices);
            temp.AddRange(trustosStream.FindAllBytesSequences(bytesOnNewDevices));
            temp.Sort();
            long loadVbmetaFuncAddr = 0;
            long avbSlotVerifyFuncAddr = 0;

            if (temp.Count >= 3)
            {

                long maxDiff = long.MaxValue;
                for (var i = 0; i < temp.Count - 1; i++)
                {
                    var diff = temp[i + 1] - temp[i];
                    if (diff < maxDiff && diff > 0x1000)
                    {
                        maxDiff = diff;
                        loadVbmetaFuncAddr = temp[i];
                        avbSlotVerifyFuncAddr = temp[i + 1];
                    }
                }

            }
            else if (temp.Count == 2)
            {
                loadVbmetaFuncAddr = temp[0];
                avbSlotVerifyFuncAddr = temp[1];
            }
            else if (temp.Count == 1)
            {
                loadVbmetaFuncAddr = temp[0];
            }
            if (loadVbmetaFuncAddr != 0)
            {
                trustosStream.Position = loadVbmetaFuncAddr;
                trustosStream.NowPosUint = 0b1010010100000000000000000000000;
                Log?.Invoke($"[TrustosAvbPatcher] Patched load_and_verify_vbmeta() function at 0x{loadVbmetaFuncAddr:X}.");
            }
            if (avbSlotVerifyFuncAddr != 0)
            {
                trustosStream.Position = avbSlotVerifyFuncAddr;
                trustosStream.NowPosUint = 0b1010010100000000000000000000000;
                Log?.Invoke($"[TrustosAvbPatcher] Patched avb_slot_verify() function at 0x{avbSlotVerifyFuncAddr:X}.");
            }
        }
    }
}
