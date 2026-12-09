using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace DualAudio;

public sealed class MainForm : Form
{
    static readonly Color Bg = Color.FromArgb(246, 247, 249);
    static readonly Color Accent = Color.FromArgb(37, 99, 235);
    static readonly Color Muted = Color.FromArgb(100, 106, 115);

    readonly MMDeviceEnumerator enumerator = new();
    readonly DeviceWatcher watcher = new();
    readonly AudioRouter router = new();
    readonly AppSettings settings = AppSettings.Load();
    List<MMDevice> devices = new();

    bool wantRunning;   // the user wants mirroring on: keep it on across device changes
    bool reallyExit;
    bool startHidden;
    bool shownTrayHint;
    bool building;

    readonly System.Windows.Forms.Timer deviceDebounce = new() { Interval = 1200 };
    readonly System.Windows.Forms.Timer saveDebounce = new() { Interval = 800 };
    readonly System.Windows.Forms.Timer retryTimer = new() { Interval = 4000 };
    readonly ToolTip tips = new();
    Font boldFont;

    readonly ComboBox sourceBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 0, 0) };
    readonly FlowLayoutPanel rows = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Margin = new Padding(0) };
    readonly Button startButton = new() { Width = 120, Height = 36, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, Cursor = Cursors.Hand };
    readonly Button resetAllButton = new() { Text = "Reset all", Width = 90, Height = 36, FlatStyle = FlatStyle.Flat, BackColor = Color.White, Cursor = Cursors.Hand };
    readonly Label status = new() { AutoSize = true, Padding = new Padding(8, 10, 0, 0), ForeColor = Muted };
    readonly CheckBox startWithWindows = new() { AutoSize = true, Text = "Start with Windows" };
    readonly CheckBox autoStart = new() { AutoSize = true, Text = "Start mirroring when DualAudio opens", Margin = new Padding(16, 3, 3, 3) };
    readonly NotifyIcon tray = new() { Text = "DualAudio" };
    readonly ToolStripMenuItem trayToggle = new();

    public const int DefaultDelayMs = 200;
    public const float DefaultVolume = 1f;

    public MainForm(bool startHidden)
    {
        this.startHidden = startHidden;
        Text = "DualAudio";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        tray.Icon = Icon;
        Size = new Size(780, 720);
        MinimumSize = new Size(700, 560);
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Bg;
        StartPosition = FormStartPosition.CenterScreen;

        BuildLayout();
        WireEvents();

        startWithWindows.Checked = StartupEntry.IsOn;
        autoStart.Checked = settings.AutoStart;
        tray.Visible = true;

        LoadDevices();
        UpdateRunningUi();
    }

    Font BoldFont => boldFont ??= new Font(Font, FontStyle.Bold);

    void BuildLayout()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 14, 20, 14), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(new Label { AutoSize = true, Text = "DualAudio", Font = new Font("Segoe UI Semibold", 16f) });
        layout.Controls.Add(new Label
        {
            AutoSize = true, ForeColor = Muted, Margin = new Padding(3, 0, 3, 14),
            Text = "Play the same sound on Bluetooth and wired earphones at the same time.",
        });
        layout.Controls.Add(rows);

        var options = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 6) };
        options.Controls.AddRange(new Control[] { startWithWindows, autoStart });
        layout.Controls.Add(options);

        var bottom = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        startButton.FlatAppearance.BorderSize = 0;
        startButton.Font = new Font("Segoe UI Semibold", 10f);
        resetAllButton.FlatAppearance.BorderColor = Color.FromArgb(210, 214, 220);
        tips.SetToolTip(resetAllButton, $"Set every other output back to {DefaultDelayMs} ms delay and {ResetVolumePercent}% volume, unmuted.");
        bottom.Controls.AddRange(new Control[] { startButton, resetAllButton, status });
        layout.Controls.Add(bottom);

        Controls.Add(layout);

        trayToggle.Click += (_, _) => ToggleRunning();
        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Open DualAudio", null, (_, _) => ShowFromTray());
        tray.ContextMenuStrip.Items.Add(trayToggle);
        tray.ContextMenuStrip.Items.Add(new ToolStripSeparator());
        tray.ContextMenuStrip.Items.Add("Exit", null, (_, _) => ExitApp());
        tray.DoubleClick += (_, _) => ShowFromTray();
    }

    void WireEvents()
    {
        startButton.Click += (_, _) => ToggleRunning();
        resetAllButton.Click += (_, _) =>
        {
            var source = ResolvedSource();
            foreach (var t in settings.Targets) { t.DelayMs = DefaultDelayMs; t.Volume = DefaultVolume; }
            foreach (var d in devices.Where(d => d.ID != source?.ID)) ResetDeviceVolume(d);
            QueueSave();
            BuildRows();
            SetStatus($"Other outputs reset to {DefaultDelayMs} ms delay and {ResetVolumePercent}% volume.");
        };
        sourceBox.SelectedIndexChanged += (_, _) =>
        {
            if (building) return;
            settings.SourceId = (sourceBox.SelectedItem as SourceItem)?.Device?.ID ?? "";
            QueueSave();
            BuildRows();
            if (wantRunning) RestartRouting();
        };
        startWithWindows.CheckedChanged += (_, _) => StartupEntry.Set(startWithWindows.Checked);
        autoStart.CheckedChanged += (_, _) => { settings.AutoStart = autoStart.Checked; QueueSave(); };
        rows.Resize += (_, _) => FitRows();

        saveDebounce.Tick += (_, _) => { saveDebounce.Stop(); settings.Save(); };
        deviceDebounce.Tick += (_, _) =>
        {
            deviceDebounce.Stop();
            string before = RouteSignature();
            LoadDevices();
            // Events also fire for microphones, webcams and other unrelated devices:
            // only interrupt the sound when the source or the set of outputs really changed.
            if (wantRunning && (!router.Running || RouteSignature() != before)) RestartRouting();
        };

        // If the source stream dies without any device event (sample rate changed in Sound settings,
        // an app took exclusive mode), keep trying until it plays again.
        retryTimer.Tick += (_, _) =>
        {
            if (wantRunning && !router.Running) { StartRouting(); UpdateRunningUi(); }
        };
        retryTimer.Start();

        // Device plugged/unplugged, Bluetooth connected, default changed: refresh and re-route.
        watcher.Changed += () =>
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(() => { deviceDebounce.Stop(); deviceDebounce.Start(); });
        };
        enumerator.RegisterEndpointNotificationCallback(watcher);

        router.Problem += (msg, isSource) =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke(() =>
            {
                if (isSource) router.Stop();
                // wantRunning stays on, so mirroring resumes when the device comes back.
                SetStatus(msg + (isSource ? " Waiting for it to come back…" : ""), true);
                UpdateRunningUi();
            });
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (settings.AutoStart && settings.Targets.Any(t => t.Enabled))
            BeginInvoke(() => { wantRunning = true; StartRouting(); UpdateRunningUi(); });
    }

    // Starts in the tray (no window) when launched with --tray, such as at sign-in.
    protected override void SetVisibleCore(bool value)
    {
        if (startHidden)
        {
            startHidden = false;
            if (!IsHandleCreated) CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    // ---------- devices ----------

    // Endpoint properties that name the driver/device the endpoint belongs to.
    static readonly PropertyKey[] DriverKeys =
    {
        new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2),   // device instance path
        new(new Guid("233164c8-1b2c-4c7d-bc68-b671687a2567"), 1),   // device interface path
        new(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), 6),   // driver name
    };

    /// <summary>
    /// False for Bluetooth Hands-Free (call mode) endpoints: opening one switches the headset out of
    /// music mode and the quality drops. Detected by the Bluetooth Hands-Free profile, so it works
    /// in every Windows language; the English name is a fallback.
    /// </summary>
    static bool Usable(MMDevice d)
    {
        try
        {
            var props = d.Properties;
            foreach (var key in DriverKeys)
            {
                if (!props.Contains(key)) continue;
                var v = props[key].Value?.ToString() ?? "";
                if (v.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase) ||
                    v.Contains("bthhfaud", StringComparison.OrdinalIgnoreCase) ||
                    v.Contains("0000111e-0000-1000-8000-00805f9b34fb", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        catch { }
        return !d.FriendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What is being mirrored where: if this is unchanged, there is no need to restart.</summary>
    string RouteSignature()
    {
        var source = ResolvedSource();
        var targets = devices.Where(d => d.ID != source?.ID && settings.For(d.ID, d.FriendlyName).Enabled).Select(d => d.ID).OrderBy(x => x);
        return source?.ID + "|" + string.Join(",", targets);
    }

    MMDevice DefaultDevice()
    {
        try { return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); } catch { return null; }
    }

    MMDevice ResolvedSource()
    {
        var item = sourceBox.SelectedItem as SourceItem;
        if (item?.Device != null) return item.Device;
        var def = DefaultDevice();
        return def == null ? null : devices.FirstOrDefault(d => d.ID == def.ID) ?? def;
    }

    void LoadDevices()
    {
        building = true;
        devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Where(Usable).ToList();
        var def = DefaultDevice();

        sourceBox.BeginUpdate();
        sourceBox.Items.Clear();
        sourceBox.Items.Add(new SourceItem(null, def?.FriendlyName));
        foreach (var d in devices) sourceBox.Items.Add(new SourceItem(d, null));
        int pick = string.IsNullOrEmpty(settings.SourceId) ? 0 : devices.FindIndex(d => d.ID == settings.SourceId) + 1;
        sourceBox.SelectedIndex = pick; // a saved device that is not connected falls back to "Windows default"
        sourceBox.EndUpdate();
        building = false;

        BuildRows();
        if (!router.Running && !wantRunning) SetStatus($"{devices.Count} output device(s) found.");
    }

    // Volume notifications from Windows, removed when the cards are rebuilt.
    readonly List<Action> volumeUnsubscribers = new();
    const int ResetVolumePercent = 50; // safe level: resetting a real device to 100% could be painfully loud

    void BuildRows()
    {
        rows.SuspendLayout();
        foreach (var unsub in volumeUnsubscribers) { try { unsub(); } catch { } }
        volumeUnsubscribers.Clear();
        sourceBox.Parent?.Controls.Remove(sourceBox); // it lives in the main card; keep it when the cards are rebuilt
        foreach (Control c in rows.Controls.Cast<Control>().ToList()) c.Dispose();
        rows.Controls.Clear();

        var source = ResolvedSource();
        rows.Controls.Add(MakeSourceCard(source));
        rows.Controls.Add(new Label
        {
            AutoSize = true, Margin = new Padding(0, 10, 0, 2), Font = BoldFont,
            Text = "Also play on",
        });
        rows.Controls.Add(new Label
        {
            AutoSize = true, ForeColor = Muted, Margin = new Padding(0, 0, 0, 8), Tag = "wrap",
            Text = "Tick each output to copy the sound to. Bluetooth plays later than wired, so make Bluetooth the main " +
                   $"output and give the wired one a delay (start at {DefaultDelayMs} ms), then fine-tune by ear.",
        });

        int targets = 0;
        foreach (var d in devices.Where(d => d.ID != source?.ID))
        {
            rows.Controls.Add(MakeRow(d, settings.For(d.ID, d.FriendlyName)));
            targets++;
        }

        if (targets == 0)
            rows.Controls.Add(new Label { AutoSize = true, ForeColor = Muted, Padding = new Padding(0, 8, 0, 0),
                Text = "No other outputs connected. Plug in or connect your earphones; they will appear here automatically." });
        rows.ResumeLayout();
        FitRows();
    }

    void FitRows()
    {
        int w = rows.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2;
        foreach (Control c in rows.Controls)
        {
            if (c is TableLayoutPanel) c.Width = Math.Max(w, 420);
            else if (c is Label l && (string)l.Tag == "wrap") l.MaximumSize = new Size(Math.Max(w, 420), 0);
        }
    }

    /// <summary>Pixels at 100% scaling to pixels on this screen (125%, 150% and so on).</summary>
    int Px(float logical) => (int)Math.Round(logical * DeviceDpi / 96f);

    TableLayoutPanel NewCard(params float[] columns)
    {
        var card = new TableLayoutPanel
        {
            Height = Px(88), ColumnCount = columns.Length, RowCount = 2, BackColor = Color.White,
            Padding = new Padding(12, 8, 12, 6), Margin = new Padding(0, 0, 0, 8),
        };
        card.RowStyles.Add(new RowStyle(SizeType.Absolute, Px(34)));
        card.RowStyles.Add(new RowStyle(SizeType.Absolute, Px(38)));
        // positive = fixed pixels, negative = percent share
        foreach (var c in columns)
            card.ColumnStyles.Add(c >= 0 ? new ColumnStyle(SizeType.Absolute, Px(c)) : new ColumnStyle(SizeType.Percent, -c));
        return card;
    }

    static Label SmallLabel(string text, ContentAlignment align = ContentAlignment.MiddleLeft) =>
        new() { Text = text, Dock = DockStyle.Fill, TextAlign = align, ForeColor = Muted, AutoSize = false, Margin = new Padding(0) };

    /// <summary>The main output: which device it is, and its volume.</summary>
    Control MakeSourceCard(MMDevice d)
    {
        // columns: label | slider | value | mute | spare (lines up with the reset column below)
        var card = NewCard(110, -100, 62, 80, 56);
        var title = new Label { Text = "Main output", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = BoldFont, Margin = new Padding(0) };
        card.Controls.Add(title, 0, 0);
        card.Controls.Add(sourceBox, 1, 0);
        card.SetColumnSpan(sourceBox, 4);

        card.Controls.Add(SmallLabel("Volume"), 0, 1);
        if (d != null)
        {
            var (bar, label, mute) = BindDeviceVolume(d);
            card.Controls.Add(bar, 1, 1);
            card.Controls.Add(label, 2, 1);
            card.Controls.Add(mute, 3, 1);
        }
        return card;
    }

    Control MakeRow(MMDevice d, SinkSettings s)
    {
        s.Volume = 1f; // the copy always plays at full level; the device's own volume slider sets loudness
        // columns: label | delay | value | label | volume | value | mute | reset
        var card = NewCard(56, -55, 66, 66, -45, 62, 80, 56);

        var check = new CheckBox { Text = "  " + s.Name, Checked = s.Enabled, AutoEllipsis = true, Dock = DockStyle.Fill, Font = BoldFont, Margin = new Padding(0) };
        var delay = new TrackBar { Minimum = OutputSink.MinDelayMs, Maximum = 600, SmallChange = 5, LargeChange = 25, TickStyle = TickStyle.None, Value = Math.Clamp(s.DelayMs, OutputSink.MinDelayMs, 600), Dock = DockStyle.Fill };
        var delayValue = new Label { Text = $"{delay.Value} ms", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0) };
        var (vol, volValue, mute) = BindDeviceVolume(d);

        var reset = new LinkLabel { Text = "Reset", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, LinkColor = Accent, ActiveLinkColor = Accent, LinkBehavior = LinkBehavior.HoverUnderline, Margin = new Padding(0) };
        reset.LinkClicked += (_, _) => { delay.Value = DefaultDelayMs; ResetDeviceVolume(d); };

        tips.SetToolTip(reset, $"Back to {DefaultDelayMs} ms delay and {ResetVolumePercent}% volume, unmuted.");
        tips.SetToolTip(delay, "How much later this output plays. Raise it if this output sounds ahead of the main one.");

        check.CheckedChanged += (_, _) => { s.Enabled = check.Checked; QueueSave(); if (wantRunning) RestartRouting(); };
        delay.ValueChanged += (_, _) => { s.DelayMs = delay.Value; delayValue.Text = $"{delay.Value} ms"; QueueSave(); };

        card.Controls.Add(check, 0, 0);
        card.SetColumnSpan(check, 8);
        card.Controls.Add(SmallLabel("Delay"), 0, 1);
        card.Controls.Add(delay, 1, 1);
        card.Controls.Add(delayValue, 2, 1);
        card.Controls.Add(SmallLabel("Volume", ContentAlignment.MiddleRight), 3, 1);
        card.Controls.Add(vol, 4, 1);
        card.Controls.Add(volValue, 5, 1);
        card.Controls.Add(mute, 6, 1);
        card.Controls.Add(reset, 7, 1);
        return card;
    }

    /// <summary>
    /// A slider, value label and mute button tied to the device's own Windows volume.
    /// They stay in step when the volume is changed elsewhere (keyboard keys, Windows flyout).
    /// </summary>
    (TrackBar bar, Label value, Button mute) BindDeviceVolume(MMDevice d)
    {
        var bar = new TrackBar { Minimum = 0, Maximum = 100, SmallChange = 2, LargeChange = 10, TickStyle = TickStyle.None, Dock = DockStyle.Fill };
        var value = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(4, 0, 0, 0) };
        var mute = new Button { Size = new Size(Px(72), Px(28)), Anchor = AnchorStyles.Left, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, Margin = new Padding(2, 0, 2, 0), Font = new Font("Segoe UI", 8.5f) };
        mute.FlatAppearance.BorderColor = Color.FromArgb(210, 214, 220);

        AudioEndpointVolume ep;
        try { ep = d.AudioEndpointVolume; }
        catch
        {
            bar.Enabled = mute.Enabled = false;
            value.Text = "n/a";
            mute.Text = "Mute";
            return (bar, value, mute);
        }

        bool syncing = false;
        void Refresh()
        {
            try
            {
                syncing = true;
                int v = (int)Math.Round(ep.MasterVolumeLevelScalar * 100);
                bar.Value = Math.Clamp(v, 0, 100);
                bool muted = ep.Mute;
                value.Text = muted ? "muted" : $"{v}%";
                value.ForeColor = muted ? Color.Firebrick : ForeColor;
                mute.Text = muted ? "Unmute" : "Mute";
                mute.BackColor = muted ? Color.FromArgb(254, 226, 226) : Color.White;
            }
            catch { }
            finally { syncing = false; }
        }

        Refresh();
        bar.ValueChanged += (_, _) =>
        {
            if (syncing) return;
            try { ep.MasterVolumeLevelScalar = bar.Value / 100f; } catch { }
            Refresh();
        };
        mute.Click += (_, _) => { try { ep.Mute = !ep.Mute; } catch { } Refresh(); };

        AudioEndpointVolumeNotificationDelegate onChange = _ =>
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(() => { if (!bar.IsDisposed) Refresh(); });
        };
        ep.OnVolumeNotification += onChange;
        volumeUnsubscribers.Add(() => ep.OnVolumeNotification -= onChange);

        tips.SetToolTip(bar, "This device's Windows volume.");
        return (bar, value, mute);
    }

    static void ResetDeviceVolume(MMDevice d)
    {
        try
        {
            d.AudioEndpointVolume.MasterVolumeLevelScalar = ResetVolumePercent / 100f;
            d.AudioEndpointVolume.Mute = false;
        }
        catch { }
    }

    // ---------- routing ----------

    void ToggleRunning()
    {
        if (wantRunning)
        {
            wantRunning = false;
            router.Stop();
            SetStatus("Stopped.");
        }
        else
        {
            wantRunning = true;
            StartRouting();
        }
        UpdateRunningUi();
    }

    void RestartRouting()
    {
        router.Stop();
        StartRouting();
        UpdateRunningUi();
    }

    void StartRouting()
    {
        var source = ResolvedSource();
        if (source == null) { SetStatus("No output device found. Waiting for one…", true); return; }
        var targets = devices
            .Where(d => d.ID != source.ID)
            .Select(d => (d, settings.For(d.ID, d.FriendlyName)))
            .Where(t => t.Item2.Enabled)
            .ToList();
        if (targets.Count == 0)
        {
            SetStatus("Tick at least one output to play on.", true);
            return;
        }
        try
        {
            router.Start(source, targets);
            var failed = router.FailedOutputs;
            if (failed.Count == 0)
                SetStatus($"Playing on {source.FriendlyName} + {targets.Count} more.");
            else
                SetStatus($"Playing on {source.FriendlyName} + {targets.Count - failed.Count} more. Couldn't open: {string.Join("; ", failed)}", true);
        }
        catch (Exception ex)
        {
            SetStatus("Couldn't start: " + ex.Message, true);
        }
    }

    void UpdateRunningUi()
    {
        startButton.Text = wantRunning ? "Stop" : "Start";
        startButton.BackColor = wantRunning ? Color.FromArgb(220, 38, 38) : Accent;
        trayToggle.Text = wantRunning ? "Stop mirroring" : "Start mirroring";
        string t = router.Running ? "DualAudio: mirroring on" : wantRunning ? "DualAudio: waiting for device" : "DualAudio: off";
        tray.Text = t;
    }

    void SetStatus(string text, bool error = false)
    {
        status.Text = text;
        status.ForeColor = error ? Color.Firebrick : Muted;
    }

    void QueueSave()
    {
        saveDebounce.Stop();
        saveDebounce.Start();
    }

    // ---------- window / tray ----------

    public void ShowFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    void ExitApp()
    {
        reallyExit = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The close button hides to the tray, so the sound keeps playing. Use Exit in the tray menu to quit.
        if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!shownTrayHint)
            {
                shownTrayHint = true;
                tray.ShowBalloonTip(3000, "DualAudio is still running",
                    "It's in the tray by the clock. Right-click the icon to exit.", ToolTipIcon.Info);
            }
            return;
        }
        settings.Save();
        retryTimer.Stop();
        try { enumerator.UnregisterEndpointNotificationCallback(watcher); } catch { }
        router.Dispose();
        tray.Visible = false;
        tray.Dispose();
        base.OnFormClosing(e);
    }

    sealed record SourceItem(MMDevice Device, string DefaultName)
    {
        public override string ToString() =>
            Device?.FriendlyName ?? $"Windows default  ({DefaultName ?? "none"})";
    }
}

/// <summary>Tells the app when audio devices are connected, removed or the default changes.</summary>
sealed class DeviceWatcher : IMMNotificationClient
{
    public event Action Changed;
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Changed?.Invoke();
    public void OnDeviceAdded(string pwstrDeviceId) => Changed?.Invoke();
    public void OnDeviceRemoved(string deviceId) => Changed?.Invoke();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia) Changed?.Invoke();
    }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
}

/// <summary>The "Start with Windows" entry in the current user's Run key.</summary>
static class StartupEntry
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "DualAudio";

    public static bool IsOn
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Name) is string v && v.Contains(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(Name, $"\"{Application.ExecutablePath}\" --tray");
        else k.DeleteValue(Name, false);
    }
}
