using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using K4os.Compression.LZ4.Streams;

namespace RomStudio.Core;

public enum RomKind { Samsung, OtherAndroid, X86Iso, Unsupported }

public sealed record RomApp(Partition Partition, Node Node)
{
    public string Name => Path.GetFileNameWithoutExtension(Node.Name);
    public override string ToString() => $"{Name}  ({Rom.SizeText(Node.Size)})";
}

public sealed class Partition(string name, Stream data)
{
    public string Name { get; } = name;
    public Stream Data { get; } = data;
    public FsKind Fs { get; } = Ext4.Detect(data);
    Ext4? _ext;
    public Ext4? Files => Fs == FsKind.Ext4 ? _ext ??= new Ext4(Data) : null;
}

public sealed partial class Rom : IDisposable
{
    static readonly string[] Wanted = ["super", "system", "vendor", "product", "odm", "system_ext", "optics", "prism"];
    readonly List<FileStream> _open = [];
    readonly string _work;
    Rom(string path, string work) { SourcePath = path; _work = work; }

    public string SourcePath { get; }
    public RomKind Kind { get; private set; } = RomKind.Unsupported;
    public string Verdict { get; private set; } = "";
    public string Model { get; private set; } = "";
    public string Build { get; private set; } = "";
    public string AndroidVersion { get; private set; } = "";
    public string SecurityPatch { get; private set; } = "";
    public int Sdk { get; private set; }
    public List<Partition> Partitions { get; } = [];
    public List<RomApp> Apps { get; } = [];
    public string ModelName => SamsungNames.FirstOrDefault(m => Model.Replace("SM-", "").StartsWith(m.Code)).Name ?? "";

    static readonly (string Code, string Name)[] SamsungNames =
    [
        ("G980", "Galaxy S20"), ("G981", "Galaxy S20 5G"), ("G985", "Galaxy S20+"), ("G986", "Galaxy S20+ 5G"),
        ("G988", "Galaxy S20 Ultra"), ("G780", "Galaxy S20 FE"), ("G781", "Galaxy S20 FE 5G"),
        ("N980", "Galaxy Note20"), ("N981", "Galaxy Note20 5G"), ("N985", "Galaxy Note20 Ultra"), ("N986", "Galaxy Note20 Ultra 5G"),
        ("G970", "Galaxy S10e"), ("G973", "Galaxy S10"), ("G975", "Galaxy S10+"), ("G977", "Galaxy S10 5G"), ("G770", "Galaxy S10 Lite"),
        ("N970", "Galaxy Note10"), ("N971", "Galaxy Note10 5G"), ("N975", "Galaxy Note10+"), ("N976", "Galaxy Note10+ 5G"), ("N770", "Galaxy Note10 Lite"),
        ("G960", "Galaxy S9"), ("G965", "Galaxy S9+"), ("N960", "Galaxy Note9"), ("G950", "Galaxy S8"), ("G955", "Galaxy S8+"),
        ("N950", "Galaxy Note8"), ("G930", "Galaxy S7"), ("G935", "Galaxy S7 edge"), ("G920", "Galaxy S6"), ("G925", "Galaxy S6 edge"),
        ("G928", "Galaxy S6 edge+"), ("G900", "Galaxy S5"),
    ];

    public static string SizeText(long b) => b >= 1L << 30 ? $"{b / 1073741824.0:0.0} GB" : b >= 1 << 20 ? $"{b / 1048576.0:0.0} MB" : $"{Math.Max(1, b >> 10)} KB";

    public static Rom Open(string path, string workDir, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(workDir);
        var rom = new Rom(path, workDir);
        try { rom.Load(progress, ct); return rom; }
        catch (Exception e)
        {
            rom.Dispose();
            throw e switch
            {
                IOException io when (io.HResult & 0xFFFF) is 112 or 39 or 28 => new RomException("المساحة ما تكفي. فك روم S20 يحتاج 10 جيجا فاضية أو أكثر.", e),
                InvalidDataException or EndOfStreamException => new RomException("الملف تالف أو ناقص، جرّب تحمّله من جديد.", e),
                _ => e
            };
        }
    }

    void Load(IProgress<double>? progress, CancellationToken ct)
    {
        string file = Path.GetFileName(SourcePath);
        using var raw = File.OpenRead(SourcePath);
        double last = -1;
        using var input = new ProgressStream(raw, p =>
        {
            double v = raw.Length == 0 ? 1 : (double)p / raw.Length;
            if (v - last >= 0.005 || v < last) { last = v; progress?.Report(v); }
        });
        var head = new byte[4];
        input.ReadAtLeast(head, 4, false);
        input.Position = 0;
        ParseFileName(file);

        if (IsIso(raw))
        {
            Kind = RomKind.X86Iso;
            Verdict = "ملف ISO. إذا كان أندرويد x86 فالغالب يشتغل، ويحتاج برنامج QEMU مثبت.";
            return;
        }
        raw.Position = 0;
        if (head is [0x50, 0x4B, _, _])
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
            if (zip.Entries.Any(e => e.Name == "BuildManifest.plist"))
            { Verdict = "روم آيفون (IPSW). ما يشتغل على الكمبيوتر."; return; }
            if (zip.Entries.Any(e => e.Name == "payload.bin"))
            { Verdict = "روم بصيغة payload.bin (شاومي، بكسل، ون بلس...). هذي الصيغة غير مدعومة في هذا الإصدار."; return; }
            var packs = zip.Entries.Where(e => IsTar(e.Name) && (e.Name.StartsWith("AP_") || e.Name.StartsWith("CSC_") || !SamsungPart().IsMatch(e.Name)))
                .OrderBy(e => e.Name.StartsWith("AP_") ? 0 : 1).ToList();
            foreach (var e in packs) { ParseFileName(e.Name); using var s = e.Open(); ReadTar(s, ct); }
            foreach (var e in zip.Entries)
                if (ImageName(e.Name) is { } n) { using var s = e.Open(); AddImage(n, e.Name, s, ct); }
        }
        else if (IsTar(file)) ReadTar(input, ct);
        else AddImage(ImageName(file) ?? "system", file, input, ct);

        ReadDetails(ct);
    }

    static bool IsTar(string n) => n.EndsWith(".tar.md5", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".tar", StringComparison.OrdinalIgnoreCase);

    static bool IsIso(Stream s)
    {
        if (s.Length < 34816) return false;
        return Encoding.ASCII.GetString(SuperImage.At(s, 32769, 5)) == "CD001";
    }

    static string? ImageName(string file)
    {
        var m = ImageFile().Match(Path.GetFileName(file));
        return m.Success && Wanted.Contains(m.Groups[1].Value.ToLowerInvariant()) ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    void ParseFileName(string file)
    {
        if (Model != "") return;
        var m = SamsungBuild().Match(file);
        if (!m.Success) return;
        Model = "SM-" + m.Groups[2].Value; Build = m.Groups[1].Value;
    }

    void ReadTar(Stream s, CancellationToken ct)
    {
        foreach (var (name, data) in Tar.Entries(s))
            if (ImageName(name) is { } n) AddImage(n, name, data, ct);
    }

    void AddImage(string name, string file, Stream data, CancellationToken ct)
    {
        if (Partitions.Any(p => p.Name == name)) return;
        var fs = new FileStream(Path.Combine(_work, $"{_open.Count}_{name}.raw"), FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16, FileOptions.DeleteOnClose);
        _open.Add(fs);
        if (file.EndsWith(".lz4", StringComparison.OrdinalIgnoreCase))
        { using var lz = LZ4Stream.Decode(data, leaveOpen: true); RawImage.Write(lz, fs, ct); }
        else RawImage.Write(data, fs, ct);
        fs.Flush();
        if (SuperImage.IsSuper(fs))
            foreach (var (n, d) in SuperImage.Partitions(fs)) Partitions.Add(new Partition(n, d));
        else Partitions.Add(new Partition(name, fs));
    }

    void ReadDetails(CancellationToken ct)
    {
        if (Partitions.Count == 0)
        { Verdict = "ما لقيت نظام أندرويد داخل الملف. لروم سامسونج افتح ملف ZIP كامل أو الملف اللي يبدأ بـ AP_."; return; }
        var props = new Dictionary<string, string>();
        foreach (var p in Partitions.Where(p => p.Files != null).OrderBy(p => p.Name.StartsWith("system") ? 0 : 1))
        {
            foreach (var path in new[] { "/system/build.prop", "/build.prop", "/etc/build.prop" })
                if (p.Files!.Find(path) is { Type: NodeType.File } n)
                    foreach (var line in Encoding.UTF8.GetString(p.Files.ReadAll(n)).Split('\n'))
                        if (line.IndexOf('=') is > 0 and var eq && line[0] != '#') props.TryAdd(line[..eq].Trim(), line[(eq + 1)..].Trim());
            foreach (var n in p.Files!.Walk())
            {
                ct.ThrowIfCancellationRequested();
                if (n.Type == NodeType.File && n.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && !n.Path.Contains("/overlay/")) Apps.Add(new RomApp(p, n));
            }
        }
        Apps.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        string Get(params string[] keys) => keys.Select(k => props.GetValueOrDefault(k, "")).FirstOrDefault(v => v != "") ?? "";
        AndroidVersion = Get("ro.build.version.release", "ro.system.build.version.release");
        Sdk = int.TryParse(Get("ro.build.version.sdk", "ro.system.build.version.sdk"), out int sdk) ? sdk : 0;
        SecurityPatch = Get("ro.build.version.security_patch");
        string brand = Get("ro.product.system.manufacturer", "ro.product.manufacturer", "ro.product.system.brand", "ro.product.brand");
        if (Model == "") Model = Get("ro.product.system.model", "ro.product.model", "ro.product.vendor.model");
        if (Build == "") Build = Get("ro.build.PDA", "ro.build.display.id", "ro.system.build.id");
        bool samsung = brand.Contains("samsung", StringComparison.OrdinalIgnoreCase) || Model.StartsWith("SM-");
        Kind = samsung ? RomKind.Samsung : RomKind.OtherAndroid;
        Verdict = "نظام هذا الروم ما يقلع على الكمبيوتر لأنه مبني لقطع الهاتف نفسه. تقدر تستخرج ملفاته، وتشغّل هاتف أندرويد وهمي قريب من إصداره وتجرّب تطبيقاته عليه.";
        if (Partitions.Any(p => p.Fs is FsKind.Erofs or FsKind.F2fs))
            Verdict += " بعض الأقسام بصيغة EROFS أو F2FS، وهذي تُحفظ كصورة كاملة بدون فك ملفاتها.";
    }

    /// <summary>Extracts every partition to a folder. Returns (files, symlinks).</summary>
    public (int Files, int Links) ExtractAll(string dest, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        int files = 0, links = 0;
        long total = Math.Max(1, Partitions.Sum(p => p.Fs == FsKind.Ext4 ? p.Files!.Walk().Where(n => n.Type == NodeType.File).Sum(n => n.Size) : p.Data.Length)), done = 0;
        foreach (var p in Partitions)
        {
            string root = Path.Combine(dest, SafeName(p.Name));
            if (p.Files is not { } fs)
            {
                Directory.CreateDirectory(dest);
                using var o = File.Create(root + ".img");
                p.Data.Position = 0;
                var buf = new byte[1 << 20];
                for (int n; (n = p.Data.Read(buf)) > 0;) { ct.ThrowIfCancellationRequested(); o.Write(buf, 0, n); done += n; progress?.Report((double)done / total); }
                files++;
                continue;
            }
            Directory.CreateDirectory(root);
            var map = new Dictionary<string, string> { [""] = root };
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var linkText = new StringBuilder();
            foreach (var n in fs.Walk())
            {
                ct.ThrowIfCancellationRequested();
                string parent = map[n.Path[..n.Path.LastIndexOf('/')]], target = Unique(Path.Combine(parent, SafeName(n.Name)), used);
                if (n.Type == NodeType.Directory) { Directory.CreateDirectory(target); map[n.Path] = target; }
                else if (n.Type == NodeType.File)
                {
                    using (var o = File.Create(target)) fs.CopyTo(n, o, ct);
                    files++; done += n.Size; progress?.Report((double)done / total);
                }
                else if (n.Type == NodeType.Symlink) { linkText.Append(n.Path).Append(" -> ").Append(fs.ReadLink(n)).Append("\r\n"); links++; }
            }
            if (linkText.Length > 0) File.WriteAllText(root + "_symlinks.txt", linkText.ToString());
        }
        return (files, links);
    }

    public static List<string> ExtractApps(IReadOnlyList<RomApp> apps, string dest, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(dest);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var a in apps)
        {
            string t = Unique(Path.Combine(dest, SafeName(a.Node.Name)), used);
            using (var o = File.Create(t)) a.Partition.Files!.CopyTo(a.Node, o, ct);
            result.Add(t); progress?.Report((double)result.Count / apps.Count);
        }
        return result;
    }

    static string Unique(string path, HashSet<string> used)
    {
        string t = path;
        for (int i = 2; !used.Add(t); i++) t = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}~{i}{Path.GetExtension(path)}");
        return t;
    }

    /// <summary>Makes a name taken from the ROM safe on Windows. It can never escape the target folder.</summary>
    public static string SafeName(string n)
    {
        var b = new StringBuilder();
        foreach (char c in n) b.Append(c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        string r = b.ToString().TrimEnd('.', ' ');
        if (r == "") r = "_";
        return Reserved().IsMatch(r) ? "_" + r : r;
    }

    public void Dispose() { foreach (var f in _open) f.Dispose(); _open.Clear(); }

    [GeneratedRegex(@"^(\w+?)\.img(\.ext4)?(\.lz4)?$", RegexOptions.IgnoreCase)] private static partial Regex ImageFile();
    [GeneratedRegex(@"^(AP|BL|CP|CSC|HOME_CSC)_")] private static partial Regex SamsungPart();
    [GeneratedRegex(@"(?:^|_)(([A-Z]\d{3,4}[A-Z0-9]{0,2}?)(?:XX|DX|ZS|ZC|ZH|KS|SQ|UE|OX|VR|TB|UB|JP|DD|JX|XE|ZT|VL|DT|SW)[A-Z0-9]{4,8})(?:_|\.|$)")] private static partial Regex SamsungBuild();
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)] private static partial Regex Reserved();
}
