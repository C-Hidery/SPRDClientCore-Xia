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
        public event Action<string>? Log;
        public void PatchTrustosAvb()
        {
            var temp = trustosStream.FindAllBytesSequences(bytesOnMostDevices);
            var temp1 = trustosStream.FindAllBytesSequences(bytesOnNewDevices);
            Log?.Invoke($"Found [{temp.Count}] items for old method byteSecs.");
            Log?.Invoke($"Found [{temp1.Count}] items for new method byteSecs.");
            foreach (var item in temp)
            {
                trustosStream.Position = item;
                trustosStream.NowPosUint = 0b1010010100000000000000000000000;
                Log?.Invoke($"Patched [mov w0,??] to [mov w0,#0] at 0x{item:X} for old method.");
            }
            foreach (var item in temp1)
            {
                trustosStream.Position = item;
                trustosStream.NowPosUint = 0b1010010100000000000000000000000;
                Log?.Invoke($"Patched [mov w0,w20] to [mov w0,#0] at 0x{item:X} for new method.");
            }
            Log?.Invoke($"Patched trustos for {temp.Count + temp1.Count} functions.");
        }
    }
}
