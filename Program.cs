namespace DualAudio;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // One copy only: opening the app again brings the running window back (even from the tray).
        using var mutex = new Mutex(true, @"Local\DualAudio.SingleInstance", out bool first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DualAudio.Show");
        if (!first)
        {
            showSignal.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        var form = new MainForm(startHidden: args.Contains("--tray", StringComparer.OrdinalIgnoreCase));

        new Thread(() =>
        {
            while (showSignal.WaitOne())
            {
                try { if (!form.IsDisposed) form.BeginInvoke(form.ShowFromTray); }
                catch { return; }
            }
        }) { IsBackground = true }.Start();

        Application.Run(form);
    }
}
