using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using RomStudio.Core;
using Xunit;

// Fixtures come from the real tools (mkfs.ext4, img2simg, lz4, tar), so these run on Linux.
public sealed class RomTests : IDisposable
{
    readonly string _d = Directory.CreateTempSubdirectory("romtest").FullName;
    public void Dispose() => Directory.Delete(_d, true);
    string P(string n) => Path.Combine(_d, n);

    void Sh(string cmd)
    {
        var p = Process.Start(new ProcessStartInfo("bash", ["-ec", cmd]) { WorkingDirectory = _d })!;
        p.WaitForExit(); Assert.Equal(0, p.ExitCode);
    }

    void MakeSystem(string mkfs = "", string brand = "samsung")
    {
        Sh($$"""
            mkdir -p src/system/app/Calc src/system/priv-app/Big src/system/many
            printf 'ro.build.version.release=13\nro.build.version.sdk=33\nro.product.system.manufacturer={{brand}}\nro.product.system.model=SM-G981B\nro.build.version.security_patch=2024-01-01\n' > src/system/build.prop
            head -c 300000 /dev/urandom > src/system/app/Calc/Calc.apk
            head -c 9000000 /dev/urandom > src/system/priv-app/Big/Big.apk
            truncate -s 5M src/system/hole.bin; printf end >> src/system/hole.bin
            for i in $(seq 700); do echo $i > src/system/many/a_rather_long_file_name_$i; done
            ln -s /system/app src/link
            mkfs.ext4 -q -F {{mkfs}} -d src system.img 64M
            """);
    }

    string Pack()
    {
        Sh("""
            img2simg system.img s.img; mv s.img system.img; lz4 -q -B6 --content-size system.img system.img.lz4
            echo x > boot.img; tar -H ustar -cf AP.tar boot.img system.img.lz4
            n=AP_G981BXXSFHWA1_CL123_user_low_ship.tar.md5; mv AP.tar $n; md5sum $n > m; cat m >> $n
            """);
        return P("AP_G981BXXSFHWA1_CL123_user_low_ship.tar.md5");
    }

    void SameTree(string outRoot)
    {
        foreach (var f in Directory.GetFiles(P("src"), "*", SearchOption.AllDirectories).Where(f => new FileInfo(f).LinkTarget == null))
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(f)), SHA256.HashData(File.ReadAllBytes(Path.Combine(outRoot, Path.GetRelativePath(P("src"), f)))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-b 1024")]
    [InlineData("-O ^extents,^64bit,^metadata_csum")]
    [InlineData("-b 1024 -O ^extents,^64bit -I 128")]
    public void Samsung_ap_is_read_and_extracted_byte_for_byte(string mkfs)
    {
        MakeSystem(mkfs);
        using var rom = Rom.Open(Pack(), P("w"));
        Assert.Equal(RomKind.Samsung, rom.Kind);
        Assert.Equal(("SM-G981B", "G981BXXSFHWA1", "Galaxy S20 5G"), (rom.Model, rom.Build, rom.ModelName));
        Assert.Equal(("13", 33, "2024-01-01"), (rom.AndroidVersion, rom.Sdk, rom.SecurityPatch));
        Assert.Equal(["Big", "Calc"], rom.Apps.Select(a => a.Name));
        rom.ExtractAll(P("out"));
        SameTree(P("out/system"));
        Assert.Contains("/link -> /system/app", File.ReadAllText(P("out/system_symlinks.txt")));
        var apk = Rom.ExtractApps(rom.Apps, P("apk"));
        Assert.Equal(File.ReadAllBytes(P("src/system/app/Calc/Calc.apk")), File.ReadAllBytes(apk[1]));
    }

    [Fact]
    public void Full_zip_works_and_work_files_are_removed()
    {
        MakeSystem(); Pack();
        Sh("echo junk > BL_x.tar.md5");
        using (var z = ZipFile.Open(P("fw.zip"), ZipArchiveMode.Create))
            foreach (var f in Directory.GetFiles(_d, "*.md5")) z.CreateEntryFromFile(f, Path.GetFileName(f), CompressionLevel.Fastest);
        using (var rom = Rom.Open(P("fw.zip"), P("w"))) { Assert.Equal("SM-G981B", rom.Model); Assert.Equal(2, rom.Apps.Count); }
        Assert.Empty(Directory.GetFiles(P("w")));
    }

    [Fact]
    public void Truncated_download_is_reported_clearly()
    {
        MakeSystem(); var f = Pack();
        using (var s = File.OpenWrite(f)) s.SetLength(s.Length / 2);
        Assert.Throws<RomException>(() => Rom.Open(f, P("w")));
        Assert.Empty(Directory.GetFiles(P("w")));
    }

    [Fact]
    public void Iphone_and_payload_and_unknown_files_are_rejected()
    {
        foreach (var (entry, word) in new[] { ("BuildManifest.plist", "آيفون"), ("payload.bin", "payload.bin"), ("x.txt", "ما لقيت") })
        {
            File.Delete(P("a.zip"));
            using (var z = ZipFile.Open(P("a.zip"), ZipArchiveMode.Create)) z.CreateEntry(entry);
            using var rom = Rom.Open(P("a.zip"), P("w"));
            Assert.Equal(RomKind.Unsupported, rom.Kind); Assert.Contains(word, rom.Verdict);
        }
    }

    [Theory]
    [InlineData("..", "_")] [InlineData("a:b", "a_b")] [InlineData("con.txt", "_con.txt")] [InlineData(@"..\x", ".._x")] [InlineData("ok.apk", "ok.apk")]
    public void Names_are_safe_on_windows(string i, string o) => Assert.Equal(o, Rom.SafeName(i));

    [Theory]
    [InlineData("AP_G973FXXSGHWC1_CL1_QB1.tar.md5", "SM-G973F")] [InlineData("AP_G988BXXUIHWK2_CL.tar", "SM-G988B")]
    [InlineData("AP_G981USQS4HWC1_CL.tar", "SM-G981U")] [InlineData("AP_G986NKSU3HWI1_CL.tar", "SM-G986N")]
    [InlineData("AP_G9810ZCS5HWL1_CL.tar", "SM-G9810")] [InlineData("AP_G965FXXUHFVG4_CL.tar", "SM-G965F")] [InlineData("AP_G981U1UES5HWC1_CL.tar", "SM-G981U1")]
    public void Model_from_name(string name, string model)
    {
        File.WriteAllBytes(P(name), new byte[1024]);
        using var rom = Rom.Open(P(name), P("w"));
        Assert.Equal(model, rom.Model);
    }

    [Theory]
    [InlineData(33, 33, "x86_64")] [InlineData(28, 28, "x86")] [InlineData(27, 27, "x86")] [InlineData(19, 21, "x86_64")] [InlineData(0, 30, "x86_64")] [InlineData(36, 34, "x86_64")]
    public void Image_choice(int sdk, int api, string abi) => Assert.Equal(new ImageChoice($"{api}", abi), Phone.Choose(sdk));

    [Fact]
    public void Phones_keep_separate_data()
    {
        var o = new PhoneOptions(4096, 4, 1080, 2400, 420); var ph = new Phone(_d);
        var names = new[] { Phone.Android17Play, Phone.Android10Play, Phone.Choose(29) }.Select(c => ph.WriteAvd(c, o)).ToList();
        Assert.Equal(3, names.Distinct().Count());
        File.WriteAllText(P($"avd/{names[0]}.avd/userdata"), "mine");
        ph.WriteAvd(Phone.Android10Play, o); ph.WriteAvd(Phone.Android17Play, o);
        Assert.Equal("mine", File.ReadAllText(P($"avd/{names[0]}.avd/userdata")));
    }

    [Fact]
    public void Android_17_phone_has_play_store()
    {
        var c = Phone.Android17Play;
        Assert.Equal("system-images/android-37.2/google_apis_playstore/x86_64", c.Folder);
        Assert.True(c.RunsArmApps);
        var name = new Phone(_d).WriteAvd(c, new(4096, 4, 1080, 2400, 420));
        var ini = File.ReadAllLines(P($"avd/{name}.avd/config.ini"));
        Assert.Contains("PlayStore.enabled=yes", ini);
        Assert.Contains("tag.id=google_apis_playstore", ini);
        Assert.Contains($"image.sysdir.1={c.Folder}/", ini);
        Assert.DoesNotContain(Phone.Choose(30).Folder, c.Folder);
    }

    // Real Android 11 image from Google; contains a "super" partition written by Google's own lpmake.
    [Fact]
    public void Real_android_super_image()
    {
        var real = Environment.GetEnvironmentVariable("REAL_SUPER");
        if (string.IsNullOrEmpty(real)) return;
        using var rom = Rom.Open(real, P("w"));
        Assert.Equal(("11", 30), (rom.AndroidVersion, rom.Sdk));
        Assert.Contains(rom.Partitions, p => p.Name.StartsWith("vendor") && p.Fs == FsKind.Ext4);
        Assert.True(rom.Apps.Count > 50);
        foreach (var a in Rom.ExtractApps(rom.Apps, P("apk"))) { using var z = ZipFile.OpenRead(a); Assert.NotNull(z.GetEntry("AndroidManifest.xml")); }
    }
}
