namespace SPRDClientCore.Utils.SprdBspOperator
{
    public class BspOperator : IDisposable
    {
        private BinaryStream bspFileStream;

        public const uint BspHeaderMagicNumber = 0x42544844;
        public uint ImageWithoutSignSize
        {
            get => bspFileStream.ReadUint32(0x30);
        }
        public uint SignedImageSize
        {
            get => 0x200 + ImageWithoutSignSize + 0x350;
        }

        public BspOperator(BinaryStream rawBspFileStream)
        {
            bspFileStream = rawBspFileStream;
            if (bspFileStream.NowPosUint != BspHeaderMagicNumber || ImageWithoutSignSize == 0)
            {
                throw new ArgumentException("The provided stream is not a valid sprd-bsp file.");
            }
        }
        public void SetStreamToRealSize()
        {
            bspFileStream.SetLength(SignedImageSize);
        }
        public void GetImageWithoutSignStream(Stream outputStream)
        {
            var origPos = bspFileStream.Position;
            bspFileStream.Position += 0x200;
            bspFileStream.CopyTo(outputStream, (int)ImageWithoutSignSize);
            bspFileStream.Position = origPos;
        }
        public static void GetBspBypassedStream(BinaryStream outputStream, BinaryStream origSignedStream, BinaryStream unsignedModifiedStream)
        {
            BspOperator origSignedImage = new(origSignedStream);
            var origPos = outputStream.Position;
            byte[] headerBuf = new byte[0x200];

            origSignedStream.ReadExactly(headerBuf);
            outputStream.Write(headerBuf);
            outputStream.Position -= 0x200;

            var unsignedImageSize = unsignedModifiedStream.Length;
            if (unsignedModifiedStream.NowPosUint == BspHeaderMagicNumber)
            {
                unsignedModifiedStream.Position += 0x30;
                unsignedImageSize = unsignedModifiedStream.NowPosUint;
                unsignedModifiedStream.Position -= 0x30;
                unsignedModifiedStream.Position += 0x200;
            }

            outputStream.Position += 0x30;
            outputStream.NowPosUint += (uint)unsignedImageSize;
            outputStream.Position -= 0x30;

            byte[] unsignedImageBuf = new byte[unsignedImageSize];
            unsignedModifiedStream.ReadExactly(unsignedImageBuf.AsSpan(0,(int)unsignedImageSize));
            outputStream.Position += 0x200;
            outputStream.Write(unsignedImageBuf.AsSpan(0,(int)unsignedImageSize));

            origSignedImage.SetStreamToRealSize();
            origSignedStream.CopyTo(outputStream);

            outputStream.Position = origPos;
            outputStream.Position += 0x200 + unsignedImageSize + origSignedImage.ImageWithoutSignSize + 24;
            outputStream.NowPosUlong += (ulong)unsignedImageSize;
            outputStream.Position += 16;
            outputStream.NowPosUlong += (ulong)unsignedImageSize;
        }
        public void Dispose()
        {
            bspFileStream.Dispose();
        }
    }
}
