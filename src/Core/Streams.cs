using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RomStudio.Core;

/// <summary>خطأ مفهوم للمستخدم، تُعرض رسالته كما هي.</summary>
public sealed class RomException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Reports how much of the underlying file was consumed.</summary>
public sealed class ProgressStream(Stream inner, Action<long> onPosition) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override int Read(byte[] b, int o, int c) { int n = inner.Read(b, o, c); onPosition(inner.Position); return n; }
    public override long Seek(long o, SeekOrigin s) => inner.Seek(o, s);
    public override void Flush() { }
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    protected override void Dispose(bool d) { if (d) inner.Dispose(); base.Dispose(d); }
}

public readonly record struct Extent(long Length, long SourceOffset, bool Zero);

/// <summary>Read-only view made of extents of another stream (a logical partition).</summary>
public sealed class ExtentStream : Stream
{
    readonly Stream _src; readonly Extent[] _ext; readonly long[] _start; long _pos;
    public ExtentStream(Stream src, IEnumerable<Extent> extents)
    {
        _src = src; _ext = extents.ToArray(); _start = new long[_ext.Length];
        long p = 0;
        for (int i = 0; i < _ext.Length; i++) { _start[i] = p; p += _ext[i].Length; }
        Length = p;
    }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }
    public override long Position { get => _pos; set => _pos = value; }
    public override int Read(byte[] b, int o, int c)
    {
        if (_pos >= Length || c == 0) return 0;
        int i = Array.BinarySearch(_start, _pos);
        if (i < 0) i = ~i - 1;
        while (_ext[i].Length == 0 || _pos >= _start[i] + _ext[i].Length) i++;
        var e = _ext[i];
        long rel = _pos - _start[i];
        int n = (int)Math.Min(c, e.Length - rel);
        if (e.Zero) Array.Clear(b, o, n);
        else
        {
            _src.Position = e.SourceOffset + rel;
            n = _src.Read(b, o, n);
        }
        _pos += n;
        return n;
    }
    public override long Seek(long o, SeekOrigin s) => _pos = s switch
    { SeekOrigin.Begin => o, SeekOrigin.Current => _pos + o, _ => Length + o };
    public override void Flush() { }
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

public static class RawImage
{
    const uint SparseMagic = 0xED26FF3A;

    /// <summary>Writes a (possibly Android-sparse) image as a raw image, leaving holes for empty areas.</summary>
    public static void Write(Stream input, FileStream output, CancellationToken ct)
    {
        MarkSparse(output.SafeFileHandle);
        var head = new byte[28];
        int got = input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (got < 28 || BinaryPrimitives.ReadUInt32LittleEndian(head) != SparseMagic)
        {
            long total = CopyWithHoles(head.AsSpan(0, got), output) + Copy(input, output, long.MaxValue, ct);
            output.SetLength(total);
            return;
        }
        int fileHdr = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(8));
        int chunkHdr = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10));
        long block = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
        long blocks = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(16));
        uint chunks = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(20));
        if (fileHdr < 28 || chunkHdr < 12 || block == 0 || block % 4 != 0) throw new RomException("صورة النظام تالفة (رأس sparse غير صحيح).");
        Skip(input, fileHdr - 28);
        var ch = new byte[chunkHdr];
        var fill = new byte[1 << 20];
        long pos = 0;
        for (uint i = 0; i < chunks; i++)
        {
            ct.ThrowIfCancellationRequested();
            input.ReadExactly(ch);
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(ch);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(ch.AsSpan(4)) * block;
            long data = BinaryPrimitives.ReadUInt32LittleEndian(ch.AsSpan(8)) - (long)chunkHdr;
            output.Position = pos;
            switch (type)
            {
                case 0xCAC1:
                    if (data != size || Copy(input, output, size, ct) != size) throw new RomException("صورة النظام ناقصة أو تالفة.");
                    pos += size; break;
                case 0xCAC2:
                    input.ReadExactly(fill.AsSpan(0, 4));
                    if (BinaryPrimitives.ReadUInt32LittleEndian(fill) != 0)
                    {
                        for (int k = 4; k < fill.Length; k++) fill[k] = fill[k - 4];
                        for (long left = size; left > 0; left -= Math.Min(left, fill.Length))
                            output.Write(fill, 0, (int)Math.Min(left, fill.Length));
                    }
                    pos += size; break;
                case 0xCAC3: Skip(input, data); pos += size; break;
                case 0xCAC4: Skip(input, data); break;
                default: throw new RomException("صورة النظام تالفة (جزء غير معروف).");
            }
        }
        output.SetLength(Math.Max(pos, blocks * block));
    }

    static long Copy(Stream input, FileStream output, long max, CancellationToken ct)
    {
        var buf = new byte[1 << 20];
        long total = 0;
        while (total < max)
        {
            ct.ThrowIfCancellationRequested();
            int n = input.ReadAtLeast(buf.AsSpan(0, (int)Math.Min(buf.Length, max - total)), 1, false);
            if (n == 0) break;
            CopyWithHoles(buf.AsSpan(0, n), output);
            total += n;
        }
        return total;
    }

    static long CopyWithHoles(ReadOnlySpan<byte> data, FileStream output)
    {
        if (data.IndexOfAnyExcept((byte)0) < 0) output.Position += data.Length;
        else output.Write(data);
        return data.Length;
    }

    static void Skip(Stream s, long n)
    {
        if (n < 0) throw new RomException("صورة النظام تالفة.");
        var b = new byte[4096];
        while (n > 0) { int k = (int)Math.Min(n, b.Length); s.ReadExactly(b, 0, k); n -= k; }
    }

    /// <summary>NTFS writes real zeros into gaps unless the file is flagged sparse.</summary>
    static void MarkSparse(SafeFileHandle h)
    {
        if (OperatingSystem.IsWindows())
            DeviceIoControl(h, 0x900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr i, int il, IntPtr o, int ol, out int ret, IntPtr ov);
}

/// <summary>Minimal forward-only tar reader. Stops at the end marker, so Samsung's trailing MD5 is ignored.</summary>
public static class Tar
{
    public static IEnumerable<(string Name, Stream Data)> Entries(Stream s)
    {
        var h = new byte[512];
        string? longName = null;
        while (s.ReadAtLeast(h, 512, false) == 512)
        {
            if (h.AsSpan().IndexOfAnyExcept((byte)0) < 0) yield break;
            if (!ChecksumOk(h)) throw new RomException("ملف tar تالف أو غير مكتمل التحميل.");
            long size = Number(h.AsSpan(124, 12));
            string name = Text(h.AsSpan(0, 100));
            using var body = new Bounded(s, size);
            char type = (char)h[156];
            if (type == 'L')
            {
                if (size > 65536) throw new RomException("ملف tar تالف.");
                var b = new byte[size]; body.ReadExactly(b); longName = Text(b);
            }
            else
            {
                if (type is '0' or '\0' or '7') yield return (longName ?? name, body);
                longName = null;
            }
            body.Drain((512 - size % 512) % 512);
        }
    }
    static bool ChecksumOk(byte[] h)
    {
        long sum = 0;
        for (int i = 0; i < 512; i++) sum += i is >= 148 and < 156 ? 32 : h[i];
        return sum == Number(h.AsSpan(148, 8));
    }
    static long Number(ReadOnlySpan<byte> f)
    {
        long v = 0;
        if ((f[0] & 0x80) != 0) { v = f[0] & 0x3F; foreach (var b in f[1..]) v = v << 8 | b; return v; }
        foreach (var b in f) if (b is >= 48 and <= 55) v = v * 8 + b - 48; else if (v > 0) break;
        return v;
    }
    static string Text(ReadOnlySpan<byte> b)
    { int z = b.IndexOf((byte)0); return System.Text.Encoding.UTF8.GetString(z < 0 ? b : b[..z]); }

    sealed class Bounded(Stream s, long left) : Stream
    {
        public override int Read(byte[] b, int o, int c)
        {
            if (left == 0 || c == 0) return 0;
            int n = s.Read(b, o, (int)Math.Min(c, left));
            if (n == 0) throw new RomException("الملف ناقص، غالبًا التحميل ما اكتمل.");
            left -= n; return n;
        }
        public void Drain(long pad)
        {
            var b = new byte[1 << 16];
            left += pad;
            if (s.CanSeek) { s.Position += left; left = 0; return; }
            while (left > 0) _ = Read(b, 0, b.Length);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin g) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
