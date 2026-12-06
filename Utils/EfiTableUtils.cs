using System.Text;
using System.Xml;

namespace SPRDClientCore.Utils
{
    public class GptConverter
    {
        const int SECTOR_SIZE = 512;
        const int MAX_SECTORS = 32;
        public static List<Partition> ParseGptTable(Stream inputFile, out int storageType)
        {
            List<Partition> ptable = new List<Partition>();
            storageType = 0;

            try
            {
                BinaryReader br = new BinaryReader(inputFile);

                byte[] sector = new byte[SECTOR_SIZE];
                int sectorIndex = 0;
                bool found = false;
                EfiHeader header = default;
                while (sectorIndex < MAX_SECTORS)
                {
                    inputFile.Position = sectorIndex * SECTOR_SIZE;
                    int r = br.Read(sector, 0, SECTOR_SIZE);
                    if (r != SECTOR_SIZE)
                    {
                        return ptable;
                    }

                    if (sector[0] == (byte)'E' && sector[1] == (byte)'F' &&
                        sector[2] == (byte)'I' && sector[3] == (byte)' ' &&
                        sector[4] == (byte)'P' && sector[5] == (byte)'A' &&
                        sector[6] == (byte)'R' && sector[7] == (byte)'T')
                    {
                        header = EfiHeader.FromBytes(sector);
                        found = true;
                        break;
                    }

                    sectorIndex++;
                }

                if (!found)
                {
                    return ptable;
                }
                else
                {
                    storageType = (sectorIndex == 1) ? 0x102 : 0x103;
                }
                ulong realSectorSize = SECTOR_SIZE * (ulong)sectorIndex;
                if (realSectorSize == 0) realSectorSize = SECTOR_SIZE; // 防御：避免 0 的情况
                uint entryCount = header.NumberOfPartitionEntries;
                uint entrySize = header.SizeOfPartitionEntry;
                long totalEntriesBytes = (long)entryCount * Math.Max(entrySize, 128u);

                ulong entriesOffset = header.PartitionEntryLba * realSectorSize;

                inputFile.Position = (long)entriesOffset;
                byte[] entriesBuf = new byte[totalEntriesBytes];
                int bytesRead = br.Read(entriesBuf, 0, entriesBuf.Length);
                if (bytesRead != entriesBuf.Length)
                {
                    Console.Error.WriteLine($"only read {bytesRead}/{entriesBuf.Length} bytes for partition entries");
                }

                for (uint i = 0; i < entryCount; i++)
                {
                    long baseOff = (long)i * Math.Max(entrySize, 128u);
                    if (baseOff + 128 > bytesRead) break; // 数据不够

                    ulong startingLba = BitConverter.ToUInt64(entriesBuf, (int)baseOff + 32);
                    ulong endingLba = BitConverter.ToUInt64(entriesBuf, (int)baseOff + 40);
                    ulong lbaCount = endingLba - startingLba + 1;
                    if (startingLba == 0 && endingLba == 0)
                    {
                        break;
                    }

                    int nameOffset = (int)baseOff + 56;
                    int nameBytesLen = 72;
                    if (nameOffset + nameBytesLen > bytesRead) nameBytesLen = Math.Max(0, bytesRead - nameOffset);
                    string name = "";
                    if (nameBytesLen > 0)
                    {
                        name = Encoding.Unicode.GetString(entriesBuf, nameOffset, nameBytesLen).TrimEnd('\0');
                    }

                    ptable.Add(new Partition()
                    {
                        Name = name,
                        Size = lbaCount * realSectorSize,
                        Start = startingLba * realSectorSize,
                        IndicesToMB = 20
                    });
                }

                Console.WriteLine("standard gpt table saved to pgpt.bin");
                Console.WriteLine("skip saving sprd partition list packet");

                return ptable;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Exception in GptInfo: " + ex.Message);
                return ptable;
            }
        }
        struct EfiHeader
        {
            // 只包含我们需要的字段
            public ulong PartitionEntryLba;
            public uint NumberOfPartitionEntries;
            public uint SizeOfPartitionEntry;

            public static EfiHeader FromBytes(byte[] buf)
            {
                // buf 必须至少包含 header 的前 92 字节
                // GPT header layout (offsets little-endian):
                // 0..7    - signature "EFI PART"
                // 8..11   - revision (uint32)
                // 12..15  - header size (uint32)
                // 16..19  - hdr crc32
                // 20..23  - reserved
                // 24..31  - current_lba (uint64)
                // 32..39  - backup_lba (uint64)
                // 40..47  - first_usable_lba (uint64)
                // 48..55  - last_usable_lba (uint64)
                // 56..71  - disk GUID (16)
                // 72..79  - partition_entry_lba (uint64)
                // 80..83  - number_of_partition_entries (uint32)
                // 84..87  - size_of_partition_entry (uint32)
                // 88..91  - partition_entry_array_crc32 (uint32)

                EfiHeader h = new EfiHeader();
                if (buf.Length >= 92)
                {
                    h.PartitionEntryLba = BitConverter.ToUInt64(buf, 72);
                    h.NumberOfPartitionEntries = BitConverter.ToUInt32(buf, 80);
                    h.SizeOfPartitionEntry = BitConverter.ToUInt32(buf, 84);
                }
                else
                {
                    // 防御性默认
                    h.PartitionEntryLba = 0;
                    h.NumberOfPartitionEntries = 0;
                    h.SizeOfPartitionEntry = 128;
                }
                return h;
            }
        }
    }
}
