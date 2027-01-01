using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace RomStudio.Core;

public sealed record SdkPackage(string Path, string Url, long Size, string Sha1, string LicenseId, string LicenseText, string InstallDir);
/// <summary>A Google system image. Api is a string because newer releases have minor versions ("37.2").</summary>
public sealed record ImageChoice(string Api, string Abi, string Tag = "google_apis")
{
    public bool HasPlayStore => Tag == "google_apis_playstore";
    public string Folder => $"system-images/android-{Api}/{Tag}/{Abi}";
    /// <summary>API 28 x86 and 30+ images can also run ARM apps.</summary>
    public bool RunsArmApps => int.Parse(Api.Split('.')[0]) is 28 or >= 30;
}
public sealed record PhoneOptions(int RamMb, int Cores, int Width, int Height, int Density);

/// <summary>Downloads Google's official emulator and runs a virtual phone with it.</summary>
public sealed class Phone(string root, HttpClient? http = null)
{
    const string Base = "https://dl.google.com/android/repository/";
    const int Port = 5584, AdbPort = 5038; // own adb server, so other Android tools are left alone
    readonly HttpClient _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    Process? _emulator;
    static string Host => OperatingSystem.IsWindows() ? "windows" : "linux";
    static string Exe(string n) => OperatingSystem.IsWindows() ? n + ".exe" : n;

    public string SdkDir => Path.Combine(root, "sdk");
    string AvdHome => Path.Combine(root, "avd");
    string EmulatorExe => Path.Combine(SdkDir, "emulator", Exe("emulator"));
    string AdbExe => Path.Combine(SdkDir, "platform-tools", Exe("adb"));
    string AdbKey => Path.Combine(root, "home", "adbkey");
    bool _adbStarted;
    public bool Running => _emulator is { HasExited: false };

    /// <summary>Android 17 with the Google Play Store.</summary>
    public static readonly ImageChoice Android17Play = new("37.2", "x86_64", "google_apis_playstore");

    /// <summary>Android 10 with the Google Play Store.</summary>
    public static readonly ImageChoice Android10Play = new("29", "x86_64", "google_apis_playstore");

    /// <summary>Google image closest to the ROM.</summary>
    public static ImageChoice Choose(int sdk) => Math.Clamp(sdk == 0 ? 30 : sdk, 21, 34) switch
    { 27 => new("27", "x86"), 28 => new("28", "x86"), var n => new($"{n}", "x86_64") };

    public static List<SdkPackage> Parse(string xml, string baseUrl, params string[] paths)
    {
        var doc = XDocument.Parse(xml).Root!;
        var licenses = doc.Elements("license").ToDictionary(l => (string)l.Attribute("id")!, l => l.Value.Trim());
        var found = new List<SdkPackage>();
        foreach (var path in paths)
        {
            var hit = doc.Elements("remotePackage")
                .Where(p => (string?)p.Attribute("path") == path && (string?)p.Element("channelRef")?.Attribute("ref") == "channel-0")
                .Select(p => (Pkg: p, Arc: p.Descendants("archive").FirstOrDefault(a => a.Element("host-os") is not { } os || os.Value == Host)))
                .FirstOrDefault(x => x.Arc != null);
            if (hit.Pkg == null) throw new RomException($"الحزمة {path} غير متوفرة عند جوجل حاليًا.");
            var c = hit.Arc!.Element("complete")!;
            string id = (string)hit.Pkg.Element("uses-license")!.Attribute("ref")!;
            found.Add(new SdkPackage(path, baseUrl + c.Element("url")!.Value, (long)c.Element("size")!, c.Element("checksum")!.Value.Trim(), id,
                licenses.GetValueOrDefault(id, id), path.Replace(';', '/')));
        }
        return found;
    }

    bool Installed(string dir) => File.Exists(Path.Combine(SdkDir, dir, ".romstudio-ok"));

    public async Task<List<SdkPackage>> MissingAsync(ImageChoice c, CancellationToken ct)
    {
        var result = new List<SdkPackage>();
        var tools = new[] { "emulator", "platform-tools" }.Where(p => !Installed(p)).ToArray();
        if (tools.Length > 0) result.AddRange(Parse(await _http.GetStringAsync(Base + "repository2-3.xml", ct), Base, tools));
        if (!Installed(c.Folder))
            result.AddRange(Parse(await _http.GetStringAsync($"{Base}sys-img/{c.Tag}/sys-img2-3.xml", ct), $"{Base}sys-img/{c.Tag}/", c.Folder.Replace('/', ';')));
        return result;
    }

    public async Task InstallAsync(IReadOnlyList<SdkPackage> packages, IProgress<double>? progress, CancellationToken ct)
    {
        long total = Math.Max(1, packages.Sum(p => p.Size)), before = 0;
        Directory.CreateDirectory(Path.Combine(SdkDir, "platforms"));
        foreach (var p in packages)
        {
            string zip = Path.Combine(root, p.Sha1 + ".zip");
            await DownloadAsync(p, zip, n => progress?.Report((double)(before + n) / total), ct);
            await Task.Run(() => Unpack(p, zip), ct);
            before += p.Size;
        }
    }

    async Task DownloadAsync(SdkPackage p, string file, Action<long> report, CancellationToken ct)
    {
        await using (var o = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write))
        {
            if (o.Length > p.Size) o.SetLength(0);
            if (o.Length < p.Size)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, p.Url);
                if (o.Length > 0) req.Headers.Range = new(o.Length, null);
                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                res.EnsureSuccessStatusCode();
                if (res.StatusCode != System.Net.HttpStatusCode.PartialContent) o.SetLength(0);
                o.Position = o.Length;
                await using var s = await res.Content.ReadAsStreamAsync(ct);
                var buf = new byte[1 << 17];
                for (int n; (n = await s.ReadAsync(buf, ct)) > 0;) { await o.WriteAsync(buf.AsMemory(0, n), ct); report(o.Length); }
            }
        }
        string sha;
        await using (var i = File.OpenRead(file)) sha = Convert.ToHexString(await SHA1.HashDataAsync(i, ct));
        if (!sha.Equals(p.Sha1, StringComparison.OrdinalIgnoreCase))
        { File.Delete(file); throw new RomException("الملف المحمّل من جوجل تالف. جرّب مرة ثانية."); }
    }

    void Unpack(SdkPackage p, string zip)
    {
        string target = Path.Combine(SdkDir, p.InstallDir), tmp = Path.Combine(root, "unpack");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        ZipFile.ExtractToDirectory(zip, tmp);
        string inner = Directory.GetDirectories(tmp) is [var only] && Directory.GetFiles(tmp).Length == 0 ? only : tmp;
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(inner, target);
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        File.WriteAllText(Path.Combine(target, ".romstudio-ok"), p.Url);
        File.Delete(zip);
    }

    public string WriteAvd(ImageChoice c, PhoneOptions o)
    {
        string name = $"RomStudio_{c.Api}" + (c.HasPlayStore ? "_play" : ""), dir = Path.Combine(AvdHome, name + ".avd");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(AvdHome, name + ".ini"), ["avd.ini.encoding=UTF-8", $"path={dir}", $"target=android-{c.Api}"]);
        File.WriteAllLines(Path.Combine(dir, "config.ini"),
        [
            $"AvdId={name}", "avd.ini.encoding=UTF-8", $"avd.ini.displayname={name}", $"PlayStore.enabled={(c.HasPlayStore ? "yes" : "no")}",
            $"abi.type={c.Abi}", $"hw.cpu.arch={c.Abi}", $"hw.cpu.ncore={o.Cores}", $"hw.ramSize={o.RamMb}", "vm.heapSize=256",
            "disk.dataPartition.size=8G", "hw.gpu.enabled=yes", "hw.gpu.mode=auto", "hw.keyboard=yes", "hw.mainKeys=no",
            $"hw.lcd.width={o.Width}", $"hw.lcd.height={o.Height}", $"hw.lcd.density={o.Density}", "showDeviceFrame=no",
            $"image.sysdir.1={c.Folder}/", $"tag.id={c.Tag}", $"tag.display={(c.HasPlayStore ? "Google Play" : "Google APIs")}",
        ]);
        return name;
    }

    ProcessStartInfo Info(string exe, params string[] args)
    {
        var i = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        i.Environment["ANDROID_SDK_ROOT"] = i.Environment["ANDROID_HOME"] = SdkDir;
        i.Environment["ANDROID_AVD_HOME"] = AvdHome;
        i.Environment["ANDROID_USER_HOME"] = i.Environment["ANDROID_EMULATOR_HOME"] = Path.Combine(root, "home");
        // Google Play images only accept the key the emulator was started with.
        i.Environment["ADB_VENDOR_KEYS"] = AdbKey;
        i.Environment["ANDROID_ADB_SERVER_PORT"] = $"{AdbPort}";
        return i;
    }

    async Task<(int Code, string Text)> RunAsync(string exe, TimeSpan limit, CancellationToken ct, params string[] args)
    {
        using var p = Process.Start(Info(exe, args))!;
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(limit);
        try
        {
            var a = p.StandardOutput.ReadToEndAsync(t.Token); var b = p.StandardError.ReadToEndAsync(t.Token);
            await p.WaitForExitAsync(t.Token);
            return (p.ExitCode, (await a + "\n" + await b).Trim());
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return (-1, "انتهى الوقت");
        }
    }

    public async Task<(bool Ok, string Text)> AccelerationAsync(CancellationToken ct)
    { var r = await RunAsync(EmulatorExe, TimeSpan.FromSeconds(30), ct, "-accel-check"); return (r.Code == 0, r.Text); }

    public async Task StartAsync(string avd, Action<string> log, CancellationToken ct, params string[] extra)
    {
        if (Running) return;
        Directory.CreateDirectory(Path.Combine(root, "home"));
        if (!File.Exists(AdbKey) || !File.Exists(AdbKey + ".pub")) await RunAsync(AdbExe, TimeSpan.FromSeconds(30), ct, "keygen", AdbKey);
        var p = new Process { StartInfo = Info(EmulatorExe, ["-avd", avd, "-port", $"{Port}", "-no-snapshot", "-no-boot-anim", "-no-metrics", .. extra]) };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) log(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) log(e.Data); };
        p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
        _emulator = p;
    }

    Task<(int Code, string Text)> Adb(TimeSpan limit, CancellationToken ct, params string[] a) => RunAsync(AdbExe, limit, ct, ["-s", $"emulator-{Port}", .. a]);

    public async Task WaitForBootAsync(TimeSpan limit, CancellationToken ct)
    {
        // The adb server outlives its parent and would keep our redirected pipes open.
        var i = Info(AdbExe, "start-server"); i.RedirectStandardOutput = i.RedirectStandardError = false;
        using (var s = Process.Start(i)!) await s.WaitForExitAsync(ct);
        _adbStarted = true;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            if (!Running) throw new RomException("المحاكي تقفل قبل ما يكتمل الإقلاع. شوف السجل تحت لمعرفة السبب.");
            var r = await Adb(TimeSpan.FromSeconds(10), ct, "shell", "getprop", "sys.boot_completed");
            if (r.Code == 0 && r.Text.Trim() == "1") return;
            await Task.Delay(2000, ct);
        }
        throw new RomException("الهاتف تأخر كثير في الإقلاع.");
    }

    public async Task<(bool Ok, string Text)> InstallApkAsync(string apk, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            await WaitForServiceAsync("package", ct);
            var r = await Adb(TimeSpan.FromMinutes(5), ct, "install", "-r", "-g", apk);
            bool restarted = r.Text.Contains("find service") || r.Text.Contains("Broken pipe");
            if (attempt == 1 && restarted) continue; // Android's system process restarted
            return (r.Code == 0 && r.Text.Contains("Success"), r.Text);
        }
    }

    async Task WaitForServiceAsync(string name, CancellationToken ct)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromMinutes(3) && Running;)
        {
            var r = await Adb(TimeSpan.FromSeconds(15), ct, "shell", "service", "check", name);
            if (r.Code == 0 && r.Text.Contains(": found")) return;
            await Task.Delay(2000, ct);
        }
    }

    public async Task StopAsync()
    {
        if (Running)
        {
            await Adb(TimeSpan.FromSeconds(10), default, "emu", "kill");
            using var t = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await _emulator!.WaitForExitAsync(t.Token); } catch (OperationCanceledException) { _emulator!.Kill(true); }
        }
        if (_adbStarted) { await RunAsync(AdbExe, TimeSpan.FromSeconds(10), default, "kill-server"); _adbStarted = false; }
    }
}

public static class Qemu
{
    public static string? Find() => new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
        .Select(f => Path.Combine(Environment.GetFolderPath(f), "qemu", "qemu-system-x86_64.exe")).FirstOrDefault(File.Exists);

    public static string[] Args(string iso, PhoneOptions o) =>
        ["-accel", "whpx,kernel-irqchip=off", "-accel", "tcg", "-m", $"{o.RamMb}", "-smp", $"{o.Cores}", "-vga", "std", "-usb", "-device", "usb-tablet",
         "-netdev", "user,id=n", "-device", "e1000,netdev=n", "-boot", "d", "-drive", $"file={iso.Replace(",", ",,")},media=cdrom,readonly=on"];
}
