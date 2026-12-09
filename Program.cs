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
                // A second launch can arrive before the window exists: wait for it instead of giving up.
                for (int tries = 0; tries < 100 && !form.IsDisposed && !form.IsHandleCreated; tries++)
                    Thread.Sleep(100);
                if (form.IsDisposed) return;
                try { form.BeginInvoke(form.ShowFromTray); }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { /* window not ready or closing: keep listening */ }
            }
        }) { IsBackground = true }.Start();

        Application.Run(form);
    }
}
