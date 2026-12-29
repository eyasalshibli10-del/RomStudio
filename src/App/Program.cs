namespace RomStudio.App;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var one = new Mutex(true, "RomStudio.SingleInstance", out bool first);
        ApplicationConfiguration.Initialize();
        if (!first) { Ui.Say(null, "البرنامج مفتوح من قبل."); return; }
        Application.ThreadException += (_, e) => Ui.Say(null, "صار خطأ غير متوقع:\n" + e.Exception.Message);
        Application.Run(new MainForm(args.FirstOrDefault(File.Exists)));
    }
}

static class Ui
{
    const MessageBoxOptions Rtl = MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign;
    public static void Say(IWin32Window? w, string text) => MessageBox.Show(w, text, "RomStudio", MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, Rtl);
}
