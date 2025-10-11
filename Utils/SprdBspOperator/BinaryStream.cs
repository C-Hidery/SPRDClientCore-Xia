using System.Buffers.Binary;

namespace SPRDClientCore.Utils.SprdBspOperator
{
    public class BinaryStream : Stream
    {
        private Stream baseStream;
        private byte[] buffer = new byte[16];

        public uint NowPosUint
        {
            get
            {
                baseStream.ReadExactly(buffer, 0, 4);
                baseStream.Position -= 4;
                return BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            }
            set
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
                baseStream.Write(buffer.AsSpan(0, 4));
                baseStream.Position -= 4;
            }
        }
        public ulong NowPosUlong
        {
            get
            {
                baseStream.ReadExactly(buffer, 0, 8);
                baseStream.Position -= 8;
                return BinaryPrimitives.ReadUInt64LittleEndian(buffer);
            }
            set
            {
                BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
                baseStream.Write(buffer.AsSpan(0, 8));
                baseStream.Position -= 8;
            }
        }

        public BinaryStream(Stream rawStream)
        {
            if (!rawStream.CanSeek || !rawStream.CanRead)
            {
                throw new ArgumentException("The provided stream must support seeking and reading.");
            }
            baseStream = rawStream;
        }
        public uint ReadUint32(long offset)
        {
            long origOff = baseStream.Position;
            baseStream.Position = offset;
            baseStream.ReadExactly(buffer, 0, 4);
            baseStream.Position = origOff;
            return BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        }
        public void WriteUint32(long offset, uint value)
        {
            long origOff = baseStream.Position;
            baseStream.Position = offset;
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            baseStream.Write(buffer.AsSpan(0, 4));
            baseStream.Position = origOff;
        }
        public ulong ReadUint64(long offset)
        {
            long origOff = baseStream.Position;
            baseStream.Position = offset;
            baseStream.ReadExactly(buffer, 0, 8);
            baseStream.Position = origOff;
            return BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        }
        public void WriteUint64(long offset, ulong value)
        {
            long origOff = baseStream.Position;
            baseStream.Position = offset;
            BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
            baseStream.Write(buffer.AsSpan(0, 8));
            baseStream.Position = origOff;
        }
        public long FindFirstBytesSequence(byte[] pattern, bool searchDown = true , long endPosition = 0, byte wildcard = 0xCC)
        {
            if (endPosition == 0)
                endPosition = baseStream.Length;
            if (pattern == null || pattern.Length == 0)
                throw new ArgumentException("Pattern cannot be null or empty.");
            long originalPos = baseStream.Position;
            const int bufferSize = 512 * 1024;
            byte[] buffer = new byte[bufferSize + pattern.Length - 1];
            int bytesRead;
            while (searchDown ? baseStream.Position < endPosition : baseStream.Position > endPosition)
            {
                bytesRead = baseStream.Read(buffer, 0, bufferSize);
                int scanLength = bytesRead + pattern.Length - 1;
                for (int i = 0; i < scanLength - pattern.Length + 1; i++)
                {
                    bool matched = true;
                    for (int j = 0; j < pattern.Length; j++)
                    {
                        if (pattern[j] != wildcard && buffer[i + j] != pattern[j])
                        {
                            matched = false;
                            break;
                        }
                    }
                    if (matched)
                    {
                        long matchPos = baseStream.Position - bytesRead + i;
                        baseStream.Position = originalPos;
                        return matchPos;
                    }
                }
                baseStream.Position = searchDown ? baseStream.Position : Math.Max(0, baseStream.Position - 2* bufferSize);
                /* if (bytesRead == bufferSize)
                 {
                     Array.Copy(buffer, bufferSize, buffer, 0, pattern.Length - 1);
                     bytesRead = pattern.Length - 1;
                 }*/
            }
            baseStream.Position = originalPos;
            return -1;
        }
        public List<long> FindAllBytesSequences(byte[] pattern, long endPosition = 0, byte wildcard = 0xCC)
        {
            if (endPosition == 0)
                endPosition = baseStream.Length;
            if (pattern == null || pattern.Length == 0)
                throw new ArgumentException("Pattern cannot be null or empty.");

            List<long> matches = new List<long>();
            long originalPos = baseStream.Position;

            const int bufferSize = 512 * 1024;
            byte[] buffer = new byte[bufferSize + pattern.Length - 1];
            int bytesRead;

            while (baseStream.Position < endPosition)
            {
                bytesRead = baseStream.Read(buffer, 0, bufferSize);
                int scanLength = bytesRead + pattern.Length - 1;
                for (int i = 0; i < scanLength - pattern.Length + 1; i++)
                {
                    bool matched = true;
                    for (int j = 0; j < pattern.Length; j++)
                    {
                        if (pattern[j] != wildcard && buffer[i + j] != pattern[j])
                        {
                            matched = false;
                            break;
                        }
                    }
                    if (matched)
                    {
                        matches.Add(baseStream.Position - bytesRead + i);
                    }
                }

/*                if (bytesRead == bufferSize)
                {
                    Array.Copy(buffer, bufferSize, buffer, 0, pattern.Length - 1);
                    bytesRead = pattern.Length - 1;
                }*/
            }

            baseStream.Position = originalPos;
            return matches;
        }

        public static implicit operator BinaryStream(FileStream rawStream)
        {
            return new BinaryStream(rawStream);
        }
        public static implicit operator BinaryStream(MemoryStream rawStream)
        {
            return new BinaryStream(rawStream);
        }
        public override bool CanRead => baseStream.CanRead;
        public override bool CanSeek => baseStream.CanSeek;
        public override bool CanWrite => baseStream.CanWrite;
        public override long Length => baseStream.Length;
        public override long Position
        {
            get => baseStream.Position;
            set => baseStream.Position = value;
        }
        public override void Flush()
        {
            baseStream.Flush();
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            return baseStream.Read(buffer, offset, count);
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            return baseStream.Seek(offset, origin);
        }
        public override void SetLength(long value)
        {
            baseStream.SetLength(value);
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            baseStream.Write(buffer, offset, count);
        }
    }
}
