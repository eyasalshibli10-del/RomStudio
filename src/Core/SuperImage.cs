using System.Buffers.Binary;
using System.Text;

namespace RomStudio.Core;

/// <summary>Android dynamic partitions ("super", liblp metadata) as used from Android 10.</summary>
public static class SuperImage
{
    public static bool IsSuper(Stream s) => s.Length > 16384 && U32(At(s, 4096, 4), 0) == 0x616C4467;

    public static List<(string Name, Stream Data)> Partitions(Stream s)
    {
        var h = At(s, 12288, 256);
        if (U32(h, 0) != 0x414C5030) throw new RomException("جدول الأقسام داخل super.img تالف.");
        long tables = 12288 + U32(h, 8);
        byte[] Table(int d, out int count, out int size)
        {
            uint off = U32(h, d), n = U32(h, d + 4), sz = U32(h, d + 8);
            if (n > 4096 || sz is 0 or > 1024) throw new RomException("جدول الأقسام داخل super.img تالف.");
            count = (int)n; size = (int)sz;
            return At(s, tables + off, count * size);
        }
        var parts = Table(80, out int pc, out int ps);
        var exts = Table(92, out int ec, out int es);
        var result = new List<(string, Stream)>();
        for (int i = 0; i < pc; i++)
        {
            int p = i * ps;
            string name = Encoding.ASCII.GetString(parts, p, 36).TrimEnd('\0');
            uint first = U32(parts, p + 40), num = U32(parts, p + 44);
            if (num == 0) continue;
            if ((ulong)first + num > (ulong)ec) throw new RomException("جدول الأقسام داخل super.img تالف.");
            var list = new List<Extent>();
            for (uint k = first; k < first + num; k++)
            {
                int e = (int)k * es;
                long len = BinaryPrimitives.ReadInt64LittleEndian(exts.AsSpan(e)) * 512;
                long src = BinaryPrimitives.ReadInt64LittleEndian(exts.AsSpan(e + 12)) * 512;
                list.Add(new Extent(len, src, U32(exts, e + 8) != 0));
            }
            result.Add((name, new ExtentStream(s, list)));
        }
        return result;
    }

    internal static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    internal static byte[] At(Stream s, long pos, int n)
    { var b = new byte[n]; s.Position = pos; s.ReadExactly(b); return b; }
}
