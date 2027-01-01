using System.Diagnostics;
using RomStudio.Core;

namespace RomStudio.App;

sealed class MainForm : Form
{
    static readonly Color Ink = Color.FromArgb(28, 36, 48), Accent = Color.FromArgb(20, 98, 160), Page = Color.FromArgb(244, 246, 249);
    // ProgramData keeps the path ASCII: the Android emulator fails under Arabic user names.
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RomStudio");
    static readonly string Work = Path.Combine(Root, "work");
    static readonly (string Name, int W, int H, int D)[] Screens = [("S20 مخفّض 1080×2400", 1080, 2400, 420), ("خفيف 720×1600", 720, 1600, 280), ("قديم 1080×1920", 1080, 1920, 420)];

    readonly Phone _phone = new(Root);
    readonly Button _open = Btn("اختر ملف الروم", true), _extract = Btn("استخراج كل الملفات"), _saveApps = Btn("حفظ التطبيقات المحددة"),
        _run = Btn("تشغيل الهاتف", true), _install = Btn("تثبيت المحدد على الهاتف"), _cancel = Btn("إلغاء");
    readonly Label _title = new() { AutoSize = true, Text = "اسحب ملف الروم وأفلته هنا", Font = new Font("Segoe UI", 15, FontStyle.Bold), ForeColor = Ink };
    readonly Label _verdict = new() { AutoSize = true, Text = "يدعم رومات سامسونج: ملف ZIP كامل، أو الملف اللي يبدأ بـ AP_", ForeColor = Ink, Margin = new Padding(3, 4, 3, 8) };
    readonly ListView _info = new() { View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None, Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, RightToLeftLayout = true };
    readonly TextBox _filter = new() { Dock = DockStyle.Fill, PlaceholderText = "ابحث عن تطبيق" };
    readonly CheckedListBox _apps = new() { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
    readonly ComboBox _version = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly ComboBox _screen = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    readonly NumericUpDown _ram = new() { Minimum = 2, Maximum = 16, Value = 4, Width = 60 }, _cores = new() { Minimum = 1, Maximum = 16, Width = 60 };
    readonly ProgressBar _bar = new() { Dock = DockStyle.Fill, Maximum = 1000, RightToLeftLayout = true };
    readonly Label _status = new() { AutoSize = true, Text = "جاهز", ForeColor = Ink };
    readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
    readonly HashSet<RomApp> _checked = [];
    Rom? _rom; CancellationTokenSource? _job; ImageChoice? _running; bool _filling, _closing; string _what = "";

    public MainForm(string? file)
    {
        Text = "RomStudio"; Font = new Font("Segoe UI", 10); BackColor = Page;
        RightToLeft = RightToLeft.Yes; RightToLeftLayout = true; AllowDrop = true;
        AutoScaleMode = AutoScaleMode.Dpi; ClientSize = new Size(980, 720); MinimumSize = new Size(860, 620); StartPosition = FormStartPosition.CenterScreen;
        _info.Columns.Add("", 150); _info.Columns.Add("", 230);
        _screen.Items.AddRange([.. Screens.Select(s => s.Name)]); _screen.SelectedIndex = 0;
        _version.Items.AddRange(["أندرويد 17 مع Google Play", "أندرويد 10 مع Google Play", "نفس إصدار الروم"]); _version.SelectedIndex = 0;
        _cores.Value = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle()); grid.RowStyles.Add(new RowStyle()); grid.RowStyles.Add(new RowStyle());
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); grid.RowStyles.Add(new RowStyle()); grid.RowStyles.Add(new RowStyle());
        grid.RowStyles.Add(new RowStyle()); grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 26)); grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 110));
        var mid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
        mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45)); mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        mid.RowStyles.Add(new RowStyle()); mid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        mid.Controls.Add(Lbl("معلومات الروم"), 0, 0); mid.Controls.Add(_filter, 1, 0); mid.Controls.Add(_info, 0, 1); mid.Controls.Add(_apps, 1, 1);
        grid.Controls.Add(_title); grid.Controls.Add(_verdict); grid.Controls.Add(Row(_open, _extract, _saveApps)); grid.Controls.Add(mid);
        grid.Controls.Add(Row(_run, _install, Lbl("الهاتف"), _version)); grid.Controls.Add(Row(Lbl("الشاشة"), _screen, Lbl("الرام (جيجا)"), _ram, Lbl("الأنوية"), _cores));
        grid.Controls.Add(Row(_cancel, _status)); grid.Controls.Add(_bar); grid.Controls.Add(_log);
        Controls.Add(grid);
        grid.SizeChanged += (_, _) => _verdict.MaximumSize = new Size(grid.ClientSize.Width - 40, 0);

        DragEnter += (_, e) => e.Effect = _job == null && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } f) BeginInvoke(() => OpenRom(f[0])); };
        _open.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "رومات|*.zip;*.md5;*.tar;*.img;*.ext4;*.lz4;*.iso;*.ipsw|كل الملفات|*.*" };
            if (d.ShowDialog(this) == DialogResult.OK) OpenRom(d.FileName);
        };
        _extract.Click += (_, _) => ExtractAll(); _saveApps.Click += (_, _) => SaveApps();
        _run.Click += (_, _) => RunPhone(); _install.Click += (_, _) => InstallApps();
        _cancel.Click += (_, _) => _job?.Cancel();
        _version.SelectedIndexChanged += (_, _) => Buttons();
        _filter.TextChanged += (_, _) => FillApps();
        _apps.ItemCheck += (_, e) =>
        {
            if (_filling) return;
            var a = (RomApp)_apps.Items[e.Index];
            if (e.NewValue == CheckState.Checked) _checked.Add(a); else _checked.Remove(a);
            BeginInvoke(Buttons);
        };
        FormClosing += async (_, e) =>
        {
            if (_closing) return;
            if (_job == null && _running == null) { _rom?.Dispose(); return; }
            e.Cancel = true; _closing = true; _job?.Cancel(); Enabled = false; _status.Text = "جاري الإغلاق...";
            while (_job != null) await Task.Delay(50);
            try { await _phone.StopAsync(); } catch (Exception x) { Log(x.Message); }
            _rom?.Dispose(); Close();
        };
        Shown += (_, _) => { if (file != null) OpenRom(file); };
        Buttons();
    }

    static Label Lbl(string t) => new() { Text = t, AutoSize = true, Anchor = AnchorStyles.None, ForeColor = Ink, Margin = new Padding(6, 6, 3, 6) };
    static Button Btn(string t, bool main = false)
    {
        var b = new Button { Text = t, AutoSize = true, FlatStyle = FlatStyle.Flat, Padding = new Padding(10, 4, 10, 4), Margin = new Padding(3, 3, 6, 6), BackColor = main ? Accent : Color.White, ForeColor = main ? Color.White : Ink };
        b.FlatAppearance.BorderColor = main ? Accent : Color.FromArgb(190, 198, 208);
        b.EnabledChanged += (_, _) => b.BackColor = b.Enabled ? main ? Accent : Color.White : Color.FromArgb(226, 230, 235);
        return b;
    }
    static FlowLayoutPanel Row(params Control[] c)
    {
        var p = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        foreach (var x in c) { x.Anchor = AnchorStyles.None; p.Controls.Add(x); }
        return p;
    }

    void Log(string s)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(() => Log(s)); } catch (InvalidOperationException) { } return; }
        if (_log.TextLength > 200_000) _log.Clear();
        _log.AppendText(s + Environment.NewLine);
    }

    /// <summary>The fixed phone chosen, or null to follow the ROM.</summary>
    ImageChoice? PlayPhone => _version.SelectedIndex switch { 0 => Phone.Android17Play, 1 => Phone.Android10Play, _ => null };

    void Buttons()
    {
        bool idle = _job == null, android = _rom is { Kind: RomKind.Samsung or RomKind.OtherAndroid };
        _open.Enabled = idle; _cancel.Enabled = !idle;
        _extract.Enabled = idle && android;
        _saveApps.Enabled = _install.Enabled = idle && _checked.Count > 0;
        _run.Enabled = idle && (PlayPhone != null || android || _rom?.Kind == RomKind.X86Iso);
        _saveApps.Text = _checked.Count > 0 ? $"حفظ التطبيقات المحددة ({_checked.Count})" : "حفظ التطبيقات المحددة";
    }

    void Step(string text) { _what = text; _bar.Value = 0; _status.Text = text; }

    async Task Job(string what, Func<IProgress<double>, CancellationToken, Task> work)
    {
        if (_job != null) return;
        _job = new CancellationTokenSource(); Buttons(); _bar.Value = 0; Step(what);
        bool live = true;
        var progress = new Progress<double>(v => { if (live) { _bar.Value = (int)(Math.Clamp(v, 0, 1) * 1000); _status.Text = $"{_what} {v * 100:0}%"; } });
        try { await work(progress, _job.Token); live = false; _bar.Value = 0; _status.Text = "تم"; }
        catch (OperationCanceledException) { live = false; _status.Text = "تم الإلغاء"; }
        catch (Exception e)
        {
            live = false; _status.Text = "ما اكتملت العملية"; Log(e.ToString());
            if (!_closing) Ui.Say(this, e is RomException ? e.Message : e is HttpRequestException ? "تعذر الاتصال بخوادم جوجل. تأكد من الإنترنت." : "صار خطأ: " + e.Message);
        }
        finally { live = false; _job.Dispose(); _job = null; if (!IsDisposed) Buttons(); }
    }

    async void OpenRom(string file) => await Job("جاري قراءة الروم...", async (p, ct) =>
    {
        _rom?.Dispose(); _rom = null; _checked.Clear(); _info.Items.Clear(); _apps.Items.Clear();
        _title.Text = Path.GetFileName(file); _verdict.Text = "قراءة روم كامل تاخذ عدة دقائق.";
        try
        {
            _rom = await Task.Run(() =>
            {
                if (Directory.Exists(Work)) Directory.Delete(Work, true); // leftovers of a crash
                return Rom.Open(file, Work, p, ct);
            });
        }
        catch { _verdict.Text = "ما انفتح الملف."; throw; }
        var r = _rom;
        if (r.Model != "") _title.Text = r.ModelName != "" ? $"{r.ModelName} ({r.Model})" : r.Model;
        _verdict.Text = r.Verdict;
        if (r.Kind == RomKind.X86Iso) _version.SelectedIndex = 2; // run the ISO itself
        void Add(string k, string v) { if (v != "") _info.Items.Add(new ListViewItem([k, v])); }
        Add("الموديل", r.Model); Add("رقم البناء", r.Build);
        Add("إصدار أندرويد", r.AndroidVersion); Add("تحديث الأمان", r.SecurityPatch);
        if (r.Partitions.Count > 0) Add("عدد التطبيقات", r.Apps.Count.ToString());
        foreach (var x in r.Partitions) Add("قسم " + x.Name, $"{Rom.SizeText(x.Data.Length)}  {x.Fs}");
        FillApps();
    });

    void FillApps()
    {
        _filling = true; _apps.BeginUpdate(); _apps.Items.Clear();
        foreach (var a in _rom?.Apps ?? [])
            if (a.Name.Contains(_filter.Text.Trim(), StringComparison.OrdinalIgnoreCase)) _apps.Items.Add(a, _checked.Contains(a));
        _apps.EndUpdate(); _filling = false;
    }

    string? Folder(string title)
    {
        using var d = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true };
        return d.ShowDialog(this) == DialogResult.OK ? d.SelectedPath : null;
    }
    string NewDir(string parent, string suffix)
    {
        string b = Path.Combine(parent, Rom.SafeName($"{(_rom!.Model == "" ? "ROM" : _rom.Model)}_{suffix}")), d = b;
        for (int i = 2; Directory.Exists(d) || File.Exists(d); i++) d = $"{b}_{i}";
        return d;
    }

    async void ExtractAll()
    {
        if (Folder("وين تبي تحفظ ملفات الروم؟") is not { } f) return;
        string dir = NewDir(f, "files");
        await Job("جاري الاستخراج...", async (p, ct) =>
        {
            var (n, links) = await Task.Run(() => _rom!.ExtractAll(dir, p, ct));
            Log($"انحفظ {n} ملف في {dir}" + (links > 0 ? $"، و{links} رابط رمزي مكتوبة في ملفات symlinks.txt" : ""));
            Process.Start("explorer.exe", $"\"{dir}\"");
        });
    }

    async void SaveApps()
    {
        if (Folder("وين تبي تحفظ التطبيقات؟") is not { } f) return;
        string dir = NewDir(f, "apps"); var apps = _checked.ToList();
        await Job("جاري حفظ التطبيقات...", async (p, ct) =>
        {
            await Task.Run(() => Rom.ExtractApps(apps, dir, p, ct));
            Log($"انحفظ {apps.Count} تطبيق في {dir}"); Process.Start("explorer.exe", $"\"{dir}\"");
        });
    }

    PhoneOptions Options()
    { var s = Screens[_screen.SelectedIndex]; return new((int)_ram.Value * 1024, (int)_cores.Value, s.W, s.H, s.D); }

    async Task Boot(IProgress<double> p, CancellationToken ct)
    {
        var c = PlayPhone ?? Phone.Choose(_rom!.Sdk);
        if (_phone.Running && _running != c) throw new RomException("فيه هاتف ثاني مفتوح. سكّر نافذته أول، وبعدها شغّل الهاتف الجديد.");
        if (!_phone.Running)
        {
            var need = await _phone.MissingAsync(c, ct);
            if (need.Count > 0)
            {
                if (!LicenseForm.Accept(this, need)) throw new OperationCanceledException();
                Step("جاري تحميل الهاتف الوهمي من جوجل...");
                await _phone.InstallAsync(need, p, ct);
            }
            var (ok, text) = await _phone.AccelerationAsync(ct);
            Log(text);
            if (!ok) throw new RomException("تسريع المحاكاة مقفل، والهاتف الوهمي ما يشتغل بدونه.\n\nالحل:\n1. فعّل Virtualization من إعدادات BIOS.\n2. افتح \"تشغيل ميزات Windows أو إيقاف تشغيلها\" وفعّل Windows Hypervisor Platform.\n3. أعد تشغيل الجهاز.");
            await _phone.StartAsync(_phone.WriteAvd(c, Options()), Log, ct); _running = c;
        }
        Step("الهاتف يقلع، انتظر شوي...");
        await _phone.WaitForBootAsync(TimeSpan.FromMinutes(10), ct);
        Log($"الهاتف جاهز (أندرويد API {c.Api}).");
        if (c.HasPlayStore) Log("افتح Play Store داخل الهاتف وسجّل دخولك بحساب جوجل لتنزيل التطبيقات.");
        if (!c.RunsArmApps) Log("تنبيه: هذا الإصدار ما يشغّل التطبيقات المبنية لمعالجات ARM فقط.");
    }

    async void RunPhone()
    {
        if (PlayPhone == null && _rom!.Kind == RomKind.X86Iso)
        {
            if (Qemu.Find() is not { } q) { Ui.Say(this, "تشغيل ملفات ISO يحتاج برنامج QEMU. ثبته من qemu.org في مكانه الافتراضي ثم جرّب مرة ثانية."); return; }
            await Job("تشغيل QEMU...", (_, _) => { using var x = Process.Start(new ProcessStartInfo(q, Qemu.Args(_rom.SourcePath, Options())) { UseShellExecute = false }); return Task.CompletedTask; });
            return;
        }
        await Job("تشغيل الهاتف...", Boot);
    }

    async void InstallApps()
    {
        var apps = _checked.ToList(); int good = 0;
        await Job("تثبيت التطبيقات...", async (p, ct) =>
        {
            await Boot(p, ct);
            string tmp = Path.Combine(Root, "apk");
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            var files = await Task.Run(() => Rom.ExtractApps(apps, tmp, null, ct));
            Step("تثبيت التطبيقات...");
            for (int i = 0; i < files.Count; i++)
            {
                var (ok, text) = await _phone.InstallApkAsync(files[i], ct);
                if (ok) good++;
                Log($"{apps[i].Name}: {(ok ? "تم التثبيت" : "ما تثبّت. " + text)}");
                p.Report((i + 1.0) / files.Count);
            }
            Directory.Delete(tmp, true);
            Ui.Say(this, $"تثبّت {good} من {files.Count}." + (good < files.Count ? "\nالباقي يعتمد على نظام سامسونج أو غير متوافق. الأسباب في السجل." : ""));
        });
    }
}

sealed class LicenseForm : Form
{
    public static bool Accept(IWin32Window owner, IReadOnlyList<SdkPackage> packages)
    {
        using var f = new LicenseForm(packages);
        return f.ShowDialog(owner) == DialogResult.OK;
    }
    LicenseForm(IReadOnlyList<SdkPackage> packages)
    {
        Text = "تحميل الهاتف الوهمي"; Font = new Font("Segoe UI", 10); ClientSize = new Size(700, 540); StartPosition = FormStartPosition.CenterParent;
        RightToLeft = RightToLeft.Yes; RightToLeftLayout = true; MinimizeBox = MaximizeBox = false; Padding = new Padding(14);
        string text = string.Join("\r\n\r\n", packages.GroupBy(p => p.LicenseId).Select(g => $"[{string.Join(", ", g.Select(p => p.Path))}]\r\n\r\n{g.First().LicenseText.ReplaceLineEndings("\r\n")}"));
        var top = new Label { Dock = DockStyle.Top, Height = 58, Text = $"بينزل محاكي أندرويد الرسمي من جوجل، وحجمه {Rom.SizeText(packages.Sum(p => p.Size))}، مرة وحدة لكل إصدار.\nاقرأ اتفاقية جوجل، وإذا وافقت عليها يبدأ التحميل." };
        var box = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, RightToLeft = RightToLeft.No, Text = text };
        var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(0, 8, 0, 0) };
        var yes = new Button { Text = "أوافق، ابدأ التحميل", AutoSize = true, DialogResult = DialogResult.OK };
        var no = new Button { Text = "إلغاء", AutoSize = true, DialogResult = DialogResult.Cancel };
        row.Controls.Add(yes); row.Controls.Add(no);
        Controls.Add(box); Controls.Add(top); Controls.Add(row);
        CancelButton = no; Shown += (_, _) => { box.Select(0, 0); no.Focus(); };
    }
}
