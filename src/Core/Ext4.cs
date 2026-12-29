using System.Buffers.Binary;
using System.Text;

namespace RomStudio.Core;

public enum FsKind { Unknown, Ext4, Erofs, F2fs }

public enum NodeType { File, Directory, Symlink, Other }

public sealed record Node(string Path, NodeType Type, long Size, uint Inode)
{ public string Name => Path[(Path.LastIndexOf('/') + 1)..]; }

/// <summary>Read-only ext2/3/4 reader.</summary>
public sealed class Ext4
{
    readonly Stream _s; readonly int _bs, _inodeSize, _descSize; readonly uint _perGroup, _inodes; readonly long _gdt;

    public static FsKind Detect(Stream s)
    {
        if (s.Length < 4096) return FsKind.Unknown;
        var b = SuperImage.At(s, 1024, 64);
        if (BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(56)) == 0xEF53) return FsKind.Ext4;
        return SuperImage.U32(b, 0) switch { 0xE0F5E1E2 => FsKind.Erofs, 0xF2F52010 => FsKind.F2fs, _ => FsKind.Unknown };
    }

    public Ext4(Stream s)
    {
        _s = s;
        var b = SuperImage.At(s, 1024, 1024);
        uint log = SuperImage.U32(b, 24);
        if (BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(56)) != 0xEF53 || log > 6) throw Bad();
        _bs = 1024 << (int)log;
        _inodes = SuperImage.U32(b, 0);
        _perGroup = SuperImage.U32(b, 40);
        _inodeSize = SuperImage.U32(b, 76) == 0 ? 128 : BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(88));
        bool is64 = (SuperImage.U32(b, 96) & 0x80) != 0;
        _descSize = is64 ? Math.Max((int)BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(254)), 32) : 32;
        _gdt = (SuperImage.U32(b, 20) + 1L) * _bs;
        if (_perGroup == 0 || _inodeSize < 128) throw Bad();
    }

    static RomException Bad() => new("نظام الملفات داخل الروم تالف.");

    byte[] ReadInode(uint n)
    {
        if (n == 0 || n > _inodes) throw Bad();
        uint g = (n - 1) / _perGroup, i = (n - 1) % _perGroup;
        var d = SuperImage.At(_s, _gdt + (long)g * _descSize, _descSize);
        long table = SuperImage.U32(d, 8) | (_descSize >= 64 ? (long)SuperImage.U32(d, 40) << 32 : 0);
        return SuperImage.At(_s, table * _bs + (long)i * _inodeSize, _inodeSize);
    }

    static NodeType TypeOf(byte[] ino) => (BinaryPrimitives.ReadUInt16LittleEndian(ino) >> 12) switch
    { 8 => NodeType.File, 4 => NodeType.Directory, 10 => NodeType.Symlink, _ => NodeType.Other };

    static long SizeOf(byte[] ino) => SuperImage.U32(ino, 4) | (long)SuperImage.U32(ino, 108) << 32;

    /// <summary>Physical runs in logical order. Holes are not returned.</summary>
    IEnumerable<(long Logical, long Physical, long Count)> Runs(byte[] ino, long blocks)
    {
        uint flags = SuperImage.U32(ino, 32);
        if ((flags & 0x10000000) != 0) throw new RomException("الروم يستخدم ميزة inline_data غير المدعومة.");
        var root = ino.AsSpan(40, 60).ToArray();
        return (flags & 0x80000) != 0 ? Tree(root, 0) : Indirect(root, blocks);
    }

    IEnumerable<(long, long, long)> Tree(byte[] n, int level)
    {
        if (level > 6 || BinaryPrimitives.ReadUInt16LittleEndian(n) != 0xF30A) throw Bad();
        int count = BinaryPrimitives.ReadUInt16LittleEndian(n.AsSpan(2));
        int depth = BinaryPrimitives.ReadUInt16LittleEndian(n.AsSpan(6));
        if (12 + count * 12 > n.Length) throw Bad();
        for (int i = 0; i < count; i++)
        {
            int e = 12 + i * 12;
            if (depth == 0)
            {
                int len = BinaryPrimitives.ReadUInt16LittleEndian(n.AsSpan(e + 4));
                if (len > 32768) continue; // unwritten extent reads as zeros
                yield return (SuperImage.U32(n, e), SuperImage.U32(n, e + 8) | (long)BinaryPrimitives.ReadUInt16LittleEndian(n.AsSpan(e + 6)) << 32, len);
            }
            else
            {
                long child = SuperImage.U32(n, e + 4) | (long)BinaryPrimitives.ReadUInt16LittleEndian(n.AsSpan(e + 8)) << 32;
                foreach (var r in Tree(SuperImage.At(_s, child * _bs, _bs), level + 1)) yield return r;
            }
        }
    }

    IEnumerable<(long, long, long)> Indirect(byte[] root, long blocks)
    {
        for (int i = 0; i < 12; i++) if (SuperImage.U32(root, i * 4) is var p and not 0) yield return (i, p, 1);
        long logical = 12, span = 1;
        for (int d = 1; d <= 3 && logical < blocks; d++)
        {
            span *= _bs / 4;
            foreach (var r in Level(SuperImage.U32(root, (11 + d) * 4), d, logical, blocks)) yield return r;
            logical += span;
        }
    }

    IEnumerable<(long, long, long)> Level(uint block, int depth, long logical, long blocks)
    {
        if (block == 0) yield break;
        if (depth == 0) { yield return (logical, block, 1); yield break; }
        var t = SuperImage.At(_s, (long)block * _bs, _bs);
        long span = 1;
        for (int i = 1; i < depth; i++) span *= _bs / 4;
        for (int i = 0; i < _bs / 4 && logical < blocks; i++, logical += span)
            foreach (var r in Level(SuperImage.U32(t, i * 4), depth - 1, logical, blocks)) yield return r;
    }

    void CopyInode(byte[] ino, Stream output, CancellationToken ct)
    {
        long size = SizeOf(ino), pos = 0;
        var buf = new byte[1 << 18];
        void Zeros(long upTo)
        {
            Array.Clear(buf);
            while (pos < upTo) { int n = (int)Math.Min(buf.Length, upTo - pos); output.Write(buf, 0, n); pos += n; }
        }
        foreach (var (l, p, c) in Runs(ino, (size + _bs - 1) / _bs))
        {
            long at = l * _bs, end = Math.Min(size, (l + c) * _bs);
            if (at >= size) break;
            if (at < pos) throw Bad();
            Zeros(at);
            _s.Position = p * _bs;
            while (pos < end)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(buf.Length, end - pos);
                _s.ReadExactly(buf, 0, n);
                output.Write(buf, 0, n);
                pos += n;
            }
        }
        Zeros(size);
    }

    public void CopyTo(Node node, Stream output, CancellationToken ct = default) => CopyInode(ReadInode(node.Inode), output, ct);

    public byte[] ReadAll(Node node)
    {
        if (node.Size > 64 << 20) throw Bad();
        var m = new MemoryStream(); CopyTo(node, m); return m.ToArray();
    }

    public string ReadLink(Node node)
    {
        var ino = ReadInode(node.Inode);
        long size = SizeOf(ino);
        if (size < 60) return Encoding.UTF8.GetString(ino, 40, (int)size);
        if (size > 65536) throw Bad();
        var m = new MemoryStream(); CopyInode(ino, m, default);
        return Encoding.UTF8.GetString(m.ToArray());
    }

    public Node Root => new("", NodeType.Directory, 0, 2);

    public List<Node> List(Node dir)
    {
        var ino = ReadInode(dir.Inode);
        if (TypeOf(ino) != NodeType.Directory || SizeOf(ino) > 256 << 20) throw Bad();
        var m = new MemoryStream(); CopyInode(ino, m, default);
        var d = m.ToArray();
        var list = new List<Node>();
        for (int o = 0; o + 8 <= d.Length;)
        {
            uint n = SuperImage.U32(d, o);
            int rec = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 4)), len = d[o + 6];
            if (rec < 8 || o + rec > d.Length) throw Bad();
            if (n != 0 && len > 0 && 8 + len <= rec)
            {
                string name = Encoding.UTF8.GetString(d, o + 8, len);
                if (name is not "." and not ".." && !name.Contains('/') && name[0] != '\0')
                {
                    var child = ReadInode(n);
                    list.Add(new Node(dir.Path + "/" + name, TypeOf(child), SizeOf(child), n));
                }
            }
            o += rec;
        }
        return list;
    }

    public Node? Find(string path)
    {
        Node? cur = Root;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (cur is not { Type: NodeType.Directory }) return null;
            cur = List(cur).FirstOrDefault(n => n.Name == part);
        }
        return cur;
    }

    public IEnumerable<Node> Walk()
    {
        var stack = new Stack<Node>([Root]);
        var seen = new HashSet<uint>();
        while (stack.TryPop(out var dir))
        {
            if (!seen.Add(dir.Inode)) continue;
            foreach (var n in List(dir))
            {
                yield return n;
                if (n.Type == NodeType.Directory) stack.Push(n);
            }
        }
    }
}
