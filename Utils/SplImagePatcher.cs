using System.Buffers.Binary;
using System.Text;

namespace SPRDClientCore.Utils;

/// <summary>
/// SPL（splloader）处理：裁掉 DHTB 尾部填充，并生成可用于解锁的 spl-unlock 镜像。
///
/// 算法来自 tomking062 的 <c>gen_spl-unlock.c</c> / <c>chsize.c</c>（作者已授权使用），
/// 逐行对照移植，行为保持一致：
///   1. 读 DHTB 头（magic 0x42544844 = "DHTB"），按头里的尺寸字段算出真实长度并截断；
///   2. 在 0x200 之后按 4 字节步长扫描 <c>0x34000060</c> 指令，
///      若前一条是 <c>0x94xxxxxx</c>（bl）且 offset+6 处是 <c>0x5280</c>，
///      就把 offset-4 .. offset+8 这 5 条指令全部替换为 NOP（0xD503201F）；
///   3. 截断后的镜像即 u-boot-spl-16k-sign.bin，打过补丁的镜像即 spl-unlock.bin。
/// </summary>
public static class SplImagePatcher
{
    private const uint DhtbMagic = 0x42544844;   // "DHTB"
    private const uint Nop = 0xD503201F;
    private const int HeaderOffset = 0x30;

    /// <summary>按 DHTB 头计算真实长度并截断；不是 DHTB 镜像时原样返回。</summary>
    public static byte[] Trim(byte[] image)
    {
        if (image.Length < HeaderOffset + 4) return image;
        if (BinaryPrimitives.ReadUInt32LittleEndian(image) != DhtbMagic)
            throw new InvalidDataException("不是 SPRD 签名镜像（缺少 DHTB 头）。");

        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(HeaderOffset));
        if (declared == 0)
            throw new InvalidDataException("SPRD 签名镜像已损坏（尺寸字段为 0）。");

        long size = declared + 0x260L;
        if (size >= image.Length) return image;              // 已经是紧凑的
        return image.AsSpan(0, (int)size).ToArray();
    }

    /// <summary>
    /// 生成 spl-unlock 镜像：在 <paramref name="splImage"/> 上 NOP 掉签名校验分支。
    /// 返回打过补丁的新数组，输入不被修改。
    /// </summary>
    public static byte[] MakeSplUnlock(byte[] splImage, out int patchedSites)
    {
        byte[] result = (byte[])splImage.Clone();
        patchedSites = 0;

        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(HeaderOffset));
        int limit = (int)Math.Min((long)result.Length, declared + 0x200L);
        if (limit > result.Length) limit = result.Length;

        for (int offset = 0x200; offset + 12 <= limit; offset += 4)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(offset)) != 0x34000060) continue;

            uint previous = BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(offset - 4));
            if ((previous >> 8) != 0x940000) continue;
            if (BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(offset + 6)) != 0x5280) continue;

            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset - 4), Nop);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset), Nop);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset + 4), Nop);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset + 8), Nop);
            offset += 8;
            patchedSites++;
        }

        return result;
    }

    /// <summary>把字节数组格式化成 hex dump（每行 16 字节），用于日志/调试。</summary>
    public static string ToHexDump(ReadOnlySpan<byte> data, int maxBytes = 256)
    {
        var builder = new StringBuilder();
        int count = Math.Min(data.Length, maxBytes);
        for (int i = 0; i < count; i += 16)
        {
            builder.Append($"{i:X4}  ");
            for (int j = 0; j < 16 && i + j < count; j++)
                builder.Append($"{data[i + j]:X2} ");
            builder.AppendLine();
        }
        if (data.Length > maxBytes) builder.AppendLine($"…（共 {data.Length} 字节）");
        return builder.ToString();
    }
}
