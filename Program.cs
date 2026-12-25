using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Bluetooth;
using DeviceInformation = Windows.Devices.Enumeration.DeviceInformation;
using DeviceInformationKind = Windows.Devices.Enumeration.DeviceInformationKind;
using DeviceWatcher = Windows.Devices.Enumeration.DeviceWatcher;
using DeviceWatcherStatus = Windows.Devices.Enumeration.DeviceWatcherStatus;

[assembly: System.Reflection.AssemblyTitle("BatEye")]
[assembly: System.Reflection.AssemblyProduct("BatEye")]
[assembly: System.Reflection.AssemblyDescription("Windows device battery monitor")]

internal static class Program
{
    internal const string AppName = "BatEye";

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--fps-trace")
        {
            ElevatedFrameTrace.Serve(args[1]);
            return;
        }
        if (args.Contains("--preview"))
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var panel = new BatteryPanel(preview: true))
            {
                var estimates = new BatteryEstimates();
                var rows = new List<Reading>
                {
                    new Reading { Id = DeviceReader.KreoId, Name = "Kreo Chimera V2", Connection = "2.4 GHz dongle", Percent = 82 },
                    new Reading { Id = "earbuds", Name = "OnePlus Nord Buds 3r", Connection = "Bluetooth",
                        Earbuds = new EarbudBattery(40, 73, true, false) },
                    new Reading { Id = "laptop", Name = "Laptop battery", Connection = "System", Percent = 68 }
                };
                for (int minute = 0; minute <= 18; minute++)
                {
                    rows[1].Earbuds = new EarbudBattery(22 + minute, 73, true, false);
                    rows[2].Percent = 74 - minute / 3;
                    estimates.Update(rows, TimeSpan.FromMinutes(minute));
                }
                panel.UpdateRows(rows);
                panel.Present(Cursor.Position);
                Application.Run(panel);
            }
            return;
        }
        if (args.Contains("--dpi"))
        {
            Console.WriteLine(FormatDpi(DeviceReader.ReadKreoDpi()));
            return;
        }
        if (args.Contains("--scan"))
        {
            var rows = Task.Run(() => new DeviceReader().Read(true)).GetAwaiter().GetResult();
            foreach (var row in rows.SelectMany(row => row.DisplayRows()))
                Console.WriteLine("{0} | {1} | {2} | {3}", row.Name, row.Connection,
                    row.Percent.HasValue ? row.Percent.Value + "%" : "—", row.Status);
            return;
        }
        bool first;
        using (var instance = new Mutex(true, @"Local\PeripheralBatteryTray", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApp());
        }
    }

    internal static string FormatDpi(Tuple<int, int> dpi)
    {
        if (dpi == null) return "DPI unavailable";
        if (dpi.Item1 == dpi.Item2) return string.Format("{0:N0} DPI", dpi.Item1);
        return string.Format("{0:N0} X · {1:N0} Y DPI", dpi.Item1, dpi.Item2);
    }
}

internal sealed class TrayApp : ApplicationContext
{
    private const int PollMilliseconds = 60000;
    private const int ConnectDebounceMilliseconds = 120;
    private readonly NotifyIcon tray;
    private readonly Dictionary<BatteryBand, Icon> icons = new Dictionary<BatteryBand, Icon>();
    private readonly CriticalBatteryWindow criticalWindow;
    private readonly BatteryPanel panel;
    private readonly ContextMenuStrip menu;
    private readonly WheelShortcuts wheelShortcuts;
    private readonly System.Windows.Forms.Timer timer;
    private readonly System.Windows.Forms.Timer connectionTimer;
    private readonly List<DeviceWatcher> watchers = new List<DeviceWatcher>();
    private readonly DeviceReader reader = new DeviceReader();
    private readonly BatteryEstimates estimates = new BatteryEstimates();
    private readonly Stopwatch readingClock = Stopwatch.StartNew();
    private SurgeBatteryLink surgeBattery;
    private bool busy, discoveryBusy, batteryPending, suspended, exiting;
    private int topologyVersion;
    private long nextScan;
    private bool criticalShown;
    private List<Reading> displayed = new List<Reading>();

    internal TrayApp()
    {
        panel = new BatteryPanel();
        // Keep a live window handle for Power/Device broadcasts and the UI synchronization context.
        var handle = panel.Handle;
        panel.HardwareChanged += OnHardwareChanged;
        panel.Suspending += OnSuspend;
        panel.Resumed += OnResume;
        panel.OpenShortcutPressed += ShowPanel;
        foreach (BatteryBand state in Enum.GetValues(typeof(BatteryBand)))
            icons.Add(state, BatteryCapsule.CreateIcon(state, Math.Max(16, SystemInformation.SmallIconSize.Width)));
        criticalWindow = new CriticalBatteryWindow(ShowPanel);
        menu = new ContextMenuStrip { Renderer = new TrayMenuRenderer(), ForeColor = BatteryPanel.TextColor,
            ShowImageMargin = false, Font = new Font("Segoe UI", 9F) };
        menu.Items.Add("Open " + Program.AppName, null, (sender, args) => ShowPanel());
        menu.Items.Add("Exit", null, (sender, args) => ExitThread());
        tray = new NotifyIcon { Icon = icons[BatteryBand.Unknown], Text = Program.AppName, ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += (sender, args) => { if (args.Button == MouseButtons.Left) ShowPanel(); };
        timer = new System.Windows.Forms.Timer();
        timer.Tick += (sender, args) => Refresh();
        connectionTimer = new System.Windows.Forms.Timer { Interval = ConnectDebounceMilliseconds };
        connectionTimer.Tick += (sender, args) => RefreshConnections();
        Watch(BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
        Watch(BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected), true);
        wheelShortcuts = new WheelShortcuts(SynchronizationContext.Current);
        Schedule(250);
    }

    private void OnSuspend()
    {
        suspended = true;
        topologyVersion++;
        timer.Stop();
        connectionTimer.Stop();
        estimates.EndRuns();
        if (surgeBattery != null) surgeBattery.Close();
        surgeBattery = null;
    }

    private void OnResume()
    {
        if (!suspended || exiting) return;
        suspended = false;
        if (busy) batteryPending = true;
        else Schedule(200);
    }

    private void Watch(string selector, bool lowEnergy = false)
    {
        try
        {
            var connectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, bool> notify = (id, isConnected) =>
            {
                if (lowEnergy && SurgeUltra.IsCompanionEndpoint(id)) return;
                bool changed;
                lock (connectedIds) changed = isConnected ? connectedIds.Add(id) : connectedIds.Remove(id);
                if (changed) PostHardwareChange();
            };
            var watcher = DeviceInformation.CreateWatcher(selector, new[] { DeviceReader.AepConnected },
                DeviceInformationKind.AssociationEndpoint);
            watcher.Added += (sender, info) =>
            {
                object connected;
                if (info.Properties.TryGetValue(DeviceReader.AepConnected, out connected) && connected is bool)
                    notify(info.Id, (bool)connected);
            };
            watcher.Updated += (sender, info) =>
            {
                object connected;
                if (info.Properties.TryGetValue(DeviceReader.AepConnected, out connected) && connected is bool)
                    notify(info.Id, (bool)connected);
            };
            watcher.Removed += (sender, info) => notify(info.Id, false);
            watcher.Start();
            watchers.Add(watcher);
        }
        catch (System.Runtime.InteropServices.COMException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.IO.FileNotFoundException) { }
        catch (Exception error)
        {
            if (error.HResult != unchecked((int)0x80070490)) throw;
        }
    }

    private void PostHardwareChange()
    {
        try { panel.BeginInvoke((Action)OnHardwareChanged); }
        catch (InvalidOperationException) { } // The window is closing.
    }

    private void OnHardwareChanged()
    {
        if (exiting || suspended) return;
        topologyVersion++;
        if (!discoveryBusy && !connectionTimer.Enabled) connectionTimer.Start();
    }

    private async void RefreshConnections()
    {
        connectionTimer.Stop();
        if (exiting || suspended || discoveryBusy) return;
        int version = topologyVersion;
        discoveryBusy = true;
        try
        {
            var snapshot = await Task.Run(() => reader.Discover());
            if (exiting || version != topologyVersion) return;
            var merged = MergeConnections(snapshot, displayed);
            bool added = merged.Any(row => !displayed.Any(old => SameConnection(old, row)));
            bool changed = added || merged.Count != displayed.Count
                || !merged.Select(row => row.Name).SequenceEqual(displayed.Select(row => row.Name));
            if (changed)
            {
                version = ++topologyVersion;
                foreach (Reading old in displayed.Where(old => !merged.Any(row => SameConnection(old, row))))
                    estimates.EndRun(old);
                Publish(merged);
            }
            if (added)
            {
                if (busy) batteryPending = true;
                else if (nextScan - Stopwatch.GetTimestamp() > Stopwatch.Frequency / 5) Schedule(200);
            }
        }
        catch (Exception error) { Debug.WriteLine(error); }
        finally
        {
            discoveryBusy = false;
            if (!exiting && !suspended && version != topologyVersion && !connectionTimer.Enabled) connectionTimer.Start();
        }
    }

    internal static List<Reading> MergeConnections(Connections snapshot, List<Reading> current)
    {
        foreach (var old in current)
        {
            Reading row;
            if (snapshot.Rows.TryGetValue(old.Id, out row))
            {
                row.Percent = old.Percent;
                row.Charging = old.Charging;
                row.LastKnown = old.LastKnown || old.Connection != row.Connection;
                row.Status = old.Status;
                row.Earbuds = old.Earbuds;
                row.EarbudsLastKnown = old.EarbudsLastKnown || old.Connection != row.Connection;
                row.OnExternalPower = old.OnExternalPower;
                row.TimeEstimate = old.TimeEstimate;
                row.LeftTimeEstimate = old.LeftTimeEstimate;
                row.RightTimeEstimate = old.RightTimeEstimate;
            }
            else if ((old.Connection == "Bluetooth" && snapshot.Classic == null)
                || (old.Connection == "Bluetooth LE" && snapshot.LowEnergy == null)
                || ((old.Connection == "USB" || old.Connection == "2.4 GHz dongle") && snapshot.HidPaths == null))
                snapshot.Rows[old.Id] = old;
        }
        return snapshot.SortedRows();
    }

    private static bool SameConnection(Reading left, Reading right)
    {
        return string.Equals(left.Id, right.Id, StringComparison.OrdinalIgnoreCase) && left.Connection == right.Connection;
    }

    private void Publish(List<Reading> rows)
    {
        UpdateSurgeBattery(rows);
        displayed = rows;
        UpdateIndicator(rows);
        panel.UpdateRows(rows);
    }

    private void UpdateSurgeBattery(List<Reading> rows)
    {
        var controller = rows.FirstOrDefault(row => row.Name == SurgeUltra.DeviceName &&
            SurgeUltra.ClassicId(row.Id) != null);
        if (surgeBattery != null && controller != null && surgeBattery.Id == controller.Id &&
            (!surgeBattery.Unavailable || displayed.Any(row => SameConnection(row, controller)))) return;
        if (surgeBattery != null) surgeBattery.Close();
        surgeBattery = controller == null ? null : new SurgeBatteryLink(controller.Id);
        if (surgeBattery == null) return;
        if (busy) batteryPending = true;
        else Schedule(200);
    }

    private void ShowPanel()
    {
        if (panel.Visible) { panel.Activate(); return; }
        panel.Present(Cursor.Position);
    }

    private async void Refresh()
    {
        if (exiting || suspended || busy) return;
        var elapsed = Stopwatch.StartNew();
        int version = topologyVersion;
        timer.Stop();
        busy = true;
        panel.SetBusy(true);
        try
        {
            var link = surgeBattery;
            var rows = await Task.Run(() => reader.Read(false, link));
            if (!exiting && version == topologyVersion)
            {
                estimates.Update(rows, readingClock.Elapsed);
                Publish(rows);
            }
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
        }
        finally
        {
            busy = false;
            if (!exiting)
            {
                panel.SetBusy(false);
                int remaining = (int)Math.Max(1, PollMilliseconds - elapsed.ElapsedMilliseconds);
                if (!suspended)
                    Schedule(batteryPending || version != topologyVersion ? Math.Min(remaining, 200) : remaining);
                batteryPending = false;
            }
        }
    }

    private void UpdateIndicator(IEnumerable<Reading> devices)
    {
        var rows = devices.SelectMany(row => row.DisplayRows()).ToList();
        Reading lowest = BatteryCapsule.Lowest(rows);
        Reading tooltip = BatteryCapsule.Lowest(rows, includeLastKnown: true);
        tray.Icon = icons[BatteryCapsule.Band(tooltip == null ? null : tooltip.Percent)];
        tray.Text = tooltip == null ? Program.AppName
            : ShortTooltip(tooltip.Percent + "% · " + tooltip.Name + (tooltip.LastKnown ? " (last known)" : ""));
        bool critical = lowest != null && BatteryCapsule.Band(lowest.Percent) == BatteryBand.Critical;
        if (critical)
        {
            criticalWindow.Text = Program.AppName + " · " + lowest.Name + " " + lowest.Percent + "%";
            if (!criticalShown) criticalWindow.ShowMinimized();
        }
        else if (criticalShown)
            criticalWindow.Hide();

        criticalShown = critical;
    }

    private static string ShortTooltip(string text)
    {
        if (text.Length <= 63) return text;
        int length = char.IsHighSurrogate(text[62]) ? 62 : 63;
        return text.Substring(0, length);
    }

    private void Schedule(int milliseconds)
    {
        timer.Stop();
        nextScan = Stopwatch.GetTimestamp() + Stopwatch.Frequency * milliseconds / 1000;
        timer.Interval = milliseconds;
        timer.Start();
    }

    protected override void ExitThreadCore()
    {
        exiting = true;
        wheelShortcuts.Dispose();
        if (surgeBattery != null) surgeBattery.Close();
        foreach (var watcher in watchers)
            if (watcher.Status == DeviceWatcherStatus.Started || watcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        timer.Dispose();
        connectionTimer.Dispose();
        tray.Visible = false;
        tray.Dispose();
        criticalWindow.Dispose();
        panel.Dispose();
        menu.Dispose();
        foreach (Icon icon in icons.Values) icon.Dispose();
        base.ExitThreadCore();
    }

    private sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
    {
        internal TrayMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return BatteryPanel.Background; } }
        public override Color MenuItemSelected { get { return BatteryPanel.Card; } }
        public override Color MenuItemBorder { get { return BatteryPanel.Line; } }
        public override Color MenuBorder { get { return BatteryPanel.Line; } }
        public override Color ImageMarginGradientBegin { get { return BatteryPanel.Background; } }
        public override Color ImageMarginGradientMiddle { get { return BatteryPanel.Background; } }
        public override Color ImageMarginGradientEnd { get { return BatteryPanel.Background; } }
    }
}

internal enum BatteryBand { Unknown, Normal, Warning, Critical }

internal static class BatteryCapsule
{
    internal static Reading Lowest(IEnumerable<Reading> devices, bool includeLastKnown = false)
    {
        Reading lowest = null;
        foreach (Reading device in devices)
            if (device.Percent.HasValue && (includeLastKnown || !device.LastKnown)
                && (lowest == null || device.Percent < lowest.Percent
                    || (device.Percent == lowest.Percent && lowest.LastKnown && !device.LastKnown)))
                lowest = device;
        return lowest;
    }

    internal static BatteryBand Band(int? percent)
    {
        if (!percent.HasValue) return BatteryBand.Unknown;
        if (percent.Value < 30) return BatteryBand.Critical;
        if (percent.Value <= 50) return BatteryBand.Warning;
        return BatteryBand.Normal;
    }

    internal static Color BandColor(BatteryBand band)
    {
        switch (band)
        {
            case BatteryBand.Critical: return Color.FromArgb(255, 96, 108);
            case BatteryBand.Warning: return Color.FromArgb(255, 209, 84);
            case BatteryBand.Normal: return BatteryPanel.Accent;
            default: return Color.FromArgb(148, 151, 166);
        }
    }

    internal static Icon CreateIcon(BatteryBand band, int size)
    {
        using (var bitmap = new Bitmap(size, size))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var capsule = new GraphicsPath())
        using (var fill = new SolidBrush(BandColor(band)))
        using (var edge = new Pen(Color.FromArgb(70, 15, 15, 20), 0.75F))
        {
            graphics.ScaleTransform(size / 16F, size / 16F);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            capsule.AddArc(1, 4.5F, 7, 7, 90, 180);
            capsule.AddArc(8, 4.5F, 7, 7, 270, 180);
            capsule.CloseFigure();
            graphics.FillPath(fill, capsule);
            graphics.DrawPath(edge, capsule);
            IntPtr handle = bitmap.GetHicon();
            try { using (var borrowed = Icon.FromHandle(handle)) return (Icon)borrowed.Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr iconHandle);
}

internal sealed class CriticalBatteryWindow : Form
{
    private const int RestoreCommand = 0xf120;
    private readonly Icon capsule;
    private readonly Action openPanel;
    private bool tracking, redirectPending;

    internal CriticalBatteryWindow(Action openPanel)
    {
        this.openPanel = openPanel;
        capsule = BatteryCapsule.CreateIcon(BatteryBand.Critical, Math.Max(32, SystemInformation.IconSize.Width));
        Icon = capsule;
        Text = Program.AppName;
        ShowInTaskbar = true;
        WindowState = FormWindowState.Minimized;
        Size = new Size(320, 120);
        BackColor = BatteryPanel.Background;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    internal void ShowMinimized()
    {
        if (Visible) return;
        WindowState = FormWindowState.Minimized;
        Show();
        ShowWindow(Handle, 7); // SW_SHOWMINNOACTIVE
        tracking = true;
    }

    protected override void WndProc(ref Message message)
    {
        if (tracking && message.Msg == 0x0112 && (message.WParam.ToInt64() & 0xfff0) == RestoreCommand)
        {
            QueuePanel();
            return;
        }
        base.WndProc(ref message);
    }

    protected override void OnResize(EventArgs args)
    {
        base.OnResize(args);
        if (tracking && Visible && WindowState != FormWindowState.Minimized) QueuePanel();
    }

    private void QueuePanel()
    {
        if (redirectPending) return;
        redirectPending = true;
        BeginInvoke((Action)(() =>
        {
            redirectPending = false;
            if (!Visible) return;
            if (WindowState != FormWindowState.Minimized) ShowWindow(Handle, 7);
            openPanel();
        }));
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        base.OnFormClosing(args);
        if (args.CloseReason != CloseReason.UserClosing) return;
        args.Cancel = true;
        Hide();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && capsule != null) capsule.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);
}

internal sealed class BatteryPanel : Form
{
    internal static readonly Color Background = Color.FromArgb(12, 12, 14);
    internal static readonly Color Card = Color.FromArgb(22, 22, 26);
    internal static readonly Color Line = Color.FromArgb(45, 45, 53);
    internal static readonly Color TextColor = Color.FromArgb(243, 243, 247);
    internal static readonly Color Accent = Color.FromArgb(125, 177, 255);
    internal static readonly Color Muted = Color.FromArgb(159, 159, 173);
    private static readonly Color[] DeviceColors = {
        Accent, Color.FromArgb(200, 157, 255), Color.FromArgb(235, 161, 111),
        Color.FromArgb(109, 216, 187), Color.FromArgb(241, 151, 191),
        Color.FromArgb(222, 201, 110), Color.FromArgb(111, 205, 241),
        Color.FromArgb(248, 139, 143), Color.FromArgb(170, 208, 128)
    };

    internal static Color DeviceAccent(int index) { return DeviceColors[index % DeviceColors.Length]; }
    private readonly Label title, footer;
    private readonly Button close, previousPage, nextPage;
    private readonly Panel cards;
    private readonly ShortcutsButton shortcutsButton;
    private readonly ShortcutsPopover shortcuts;
    private readonly FpsButton fpsButton;
    private readonly FpsOverlay fpsOverlay;
    private readonly HeaderToolTip headerToolTip;
    private readonly System.Windows.Forms.Timer glowTimer;
    private readonly Stopwatch glowClock = new Stopwatch();
    private bool animationFramesRunning, fillOnFirstRows;
    private long openingFillStarted;
    private const int OpeningFillMilliseconds = 440;
    private int displayRefreshRate = 60;
    private readonly bool preview;
    private List<Reading> rows = new List<Reading>();
    private bool busy;
    private float scale = 1;
    private float fontScale;
    private Font titleFont, controlFont;
    private Rectangle workArea;
    private Screen screen;
    private IntPtr deviceNotifications;
    private bool openHotKeyRegistered, fpsHotKeyRegistered;
    private int page, pageSize = 5;
    private const int MarginSize = 20, RowHeight = 62, Gap = 8;
    private const int OpenHotKeyId = 1, FpsHotKeyId = 2;
    internal event Action HardwareChanged;
    internal event Action Suspending;
    internal event Action Resumed;
    internal event Action OpenShortcutPressed;

    internal BatteryPanel(bool preview = false)
    {
        this.preview = preview;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = preview;
        StartPosition = FormStartPosition.Manual;
        TopMost = !preview;
        BackColor = Background;
        ForeColor = TextColor;
        Text = preview ? Program.AppName + " Preview" : Program.AppName;
        DoubleBuffered = true;
        title = new Label { Text = Text,
            ForeColor = TextColor, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        footer = new Label { ForeColor = Muted, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        close = new CloseButton();
        close.Click += (sender, args) => Dismiss();
        previousPage = MakeButton("‹", () => ChangePage(-1));
        nextPage = MakeButton("›", () => ChangePage(1));
        previousPage.AccessibleName = "Previous devices";
        nextPage.AccessibleName = "More devices";
        cards = new Panel();
        fpsOverlay = new FpsOverlay(preview);
        fpsButton = new FpsButton();
        fpsButton.Click += (sender, args) => ToggleFps();
        shortcutsButton = new ShortcutsButton();
        headerToolTip = new HeaderToolTip(AnimateFrames);
        headerToolTip.Attach(fpsButton, "FPS");
        headerToolTip.Attach(shortcutsButton, "Help");
        headerToolTip.Attach(close, "Close");
        shortcuts = new ShortcutsPopover(cards, shortcutsButton, CheckPanelFocus, AnimateFrames);
        shortcutsButton.Click += (sender, args) => shortcuts.SetOpen(!shortcuts.IsOpen, true);
        Controls.AddRange(new Control[] { title, fpsButton, shortcutsButton, close, cards, footer, previousPage,
            nextPage, shortcuts });
        Deactivate += (sender, args) =>
        {
            headerToolTip.Dismiss();
            CheckPanelFocus();
        };
        VisibleChanged += (sender, args) => { if (!Visible) headerToolTip.Dismiss(); };
        LocationChanged += (sender, args) => headerToolTip.Dismiss();
        MouseWheel += (sender, args) => { if (args.Delta != 0) ChangePage(args.Delta < 0 ? 1 : -1); };
        glowTimer = new System.Windows.Forms.Timer { Interval = 40 };
        glowTimer.Tick += (sender, args) =>
        {
            long frame = glowClock.ElapsedMilliseconds;
            foreach (Control control in cards.Controls)
            {
                var card = control as BatteryCard;
                if (card != null) card.UpdateGlow(frame);
            }
        };
        VisibleChanged += OnGlowVisibilityChanged;
    }

    private void Dismiss()
    {
        if (preview) Close();
        else Hide();
    }

    private void CheckPanelFocus()
    {
        if (!IsHandleCreated || IsDisposed) return;
        BeginInvoke((Action)(() =>
        {
            if (IsDisposed || !Visible || ContainsFocus || shortcuts.WindowHasFocus) return;
            if (preview) shortcuts.SetOpen(false, false);
            else Hide();
        }));
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (!fpsHotKeyRegistered && keyData == (Keys.Control | Keys.Shift | Keys.F))
        {
            ToggleFps();
            return true;
        }
        if ((keyData & Keys.KeyCode) != Keys.Escape) return base.ProcessCmdKey(ref message, keyData);
        if (shortcuts.IsOpen) shortcuts.SetOpen(false, true);
        else Dismiss();
        return true;
    }

    private static Button MakeButton(string label, Action action)
    {
        var control = new Button { Text = label, ForeColor = TextColor, BackColor = Card, FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false, Margin = Padding.Empty };
        control.FlatAppearance.BorderColor = Line;
        control.FlatAppearance.MouseOverBackColor = Line;
        control.Click += (sender, args) => action();
        return control;
    }

    internal void Present(Point anchor)
    {
        fpsOverlay.RememberForeground();
        screen = Screen.FromPoint(anchor);
        workArea = screen.WorkingArea;
        scale = MonitorScale(anchor);
        displayRefreshRate = MonitorRefreshRate(screen.DeviceName);
        Arrange();
        fillOnFirstRows = rows.Count == 0;
        if (!fillOnFirstRows) StartOpeningFill();
        Show();
        AnimateFrames();
        Activate();
    }

    internal void SetBusy(bool value)
    {
        if (busy == value) return;
        busy = value;
        if (Visible && rows.Count == 0) Arrange();
    }

    internal void UpdateRows(List<Reading> updated)
    {
        rows = updated;
        if (!Visible) return;
        Arrange();
        if (fillOnFirstRows && rows.Count > 0)
        {
            fillOnFirstRows = false;
            StartOpeningFill();
            AnimateFrames();
        }
    }

    private void ChangePage(int increment)
    {
        int newPage = Math.Max(0, Math.Min(PageCount - 1, page + increment));
        if (newPage == page) return;
        page = newPage;
        Arrange();
    }

    private int PageCount { get { return Math.Max(1, (rows.Count + pageSize - 1) / pageSize); } }
    private int Pixels(int value) { return (int)Math.Round(value * scale); }

    private void Arrange()
    {
        if (screen == null) return;
        SuspendLayout();
        if (scale != fontScale)
        {
            var oldTitle = titleFont;
            var oldControl = controlFont;
            titleFont = new Font("Segoe UI Semibold", 19 * scale, GraphicsUnit.Pixel);
            controlFont = new Font("Segoe UI", 12 * scale, GraphicsUnit.Pixel);
            title.Font = titleFont;
            Font = controlFont;
            if (oldTitle != null) oldTitle.Dispose();
            if (oldControl != null) oldControl.Dispose();
            fontScale = scale;
        }
        int width = Math.Min(workArea.Width, Pixels(368));
        pageSize = Math.Max(1, Math.Min(6, (workArea.Height - Pixels(124)) / Pixels(RowHeight + Gap)));
        page = Math.Min(page, PageCount - 1);
        int shown = Math.Min(pageSize, rows.Count - page * pageSize);
        int margin = Pixels(MarginSize);
        int contentWidth = width - 2 * margin;
        int cardsHeight = Pixels(Math.Max(1, shown) * (RowHeight + Gap) - Gap);
        bool showFooter = PageCount > 1;
        int height = Pixels(showFooter ? 106 : 76) + cardsHeight;
        bool trayOnLeft = workArea.Left > screen.Bounds.Left;
        bool trayOnTop = workArea.Top > screen.Bounds.Top;
        int left = trayOnLeft ? workArea.Left + Pixels(8) : workArea.Right - width - Pixels(8);
        int top = trayOnTop ? workArea.Top + Pixels(8) : workArea.Bottom - height - Pixels(8);
        SetBounds(Math.Max(workArea.Left, left), Math.Max(workArea.Top, top), width, height);
        using (var outline = RoundedPath(new RectangleF(0, 0, Width, Height), Pixels(13)))
            Region = new Region(outline);
        int headingTop = Pixels(15);
        int headingHeight = Pixels(30);
        close.SetBounds(width - margin - headingHeight, headingTop, headingHeight, headingHeight);
        shortcutsButton.SetBounds(close.Left - Pixels(33), headingTop, headingHeight, headingHeight);
        fpsButton.SetBounds(shortcutsButton.Left - Pixels(33), headingTop, headingHeight, headingHeight);
        title.SetBounds(margin, headingTop, Math.Max(0, fpsButton.Left - margin - Pixels(8)), headingHeight);
        cards.SetBounds(margin, Pixels(56), contentWidth, cardsHeight);
        int footerTop = cards.Bottom + Pixels(7);
        footer.SetBounds(margin, footerTop, contentWidth - (PageCount > 1 ? Pixels(65) : 0), Pixels(26));
        previousPage.SetBounds(width - margin - Pixels(58), footerTop, Pixels(26), Pixels(26));
        nextPage.SetBounds(width - margin - Pixels(26), footerTop, Pixels(26), Pixels(26));
        footer.Visible = showFooter;
        footer.Text = (page + 1) + " / " + PageCount;
        previousPage.Visible = nextPage.Visible = PageCount > 1;
        previousPage.Enabled = page > 0;
        nextPage.Enabled = page + 1 < PageCount;
        bool reuseCards = shown > 0 && cards.Controls.Count == shown;
        for (int i = 0; reuseCards && i < shown; i++)
        {
            int index = page * pageSize + i;
            var card = cards.Controls[i] as BatteryCard;
            reuseCards = card != null && card.Matches(rows[index], scale, index);
        }
        if (!reuseCards)
            while (cards.Controls.Count > 0) cards.Controls[0].Dispose();
        if (shown == 0)
        {
            cards.Controls.Add(new Label { Text = busy ? "Checking connected devices…" : "No connected devices",
                TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill, BackColor = Card, ForeColor = Muted });
        }
        else
        {
            float fillProgress = OpeningFillProgress();
            for (int i = 0; i < shown; i++)
            {
                int index = page * pageSize + i;
                BatteryCard card;
                if (reuseCards)
                {
                    card = (BatteryCard)cards.Controls[i];
                    card.UpdateReading(rows[index]);
                }
                else
                {
                    card = new BatteryCard(rows[index], scale, DeviceAccent(index), index,
                        preview, AnimateFrames);
                    card.MouseWheel += (sender, args) => { if (args.Delta != 0) ChangePage(args.Delta < 0 ? 1 : -1); };
                }
                card.SetBounds(0, Pixels(i * (RowHeight + Gap)), contentWidth, Pixels(RowHeight));
                card.SetFillProgress(fillProgress);
                if (!reuseCards) cards.Controls.Add(card);
                if (Visible) card.RestorePointerHover();
            }
        }
        shortcuts.Arrange(this, workArea, scale);
        ResumeLayout();
        SetGlowState();
        Invalidate();
    }

    private void SetGlowState()
    {
        if (Visible && rows.Count > 0)
        {
            glowClock.Start();
            glowTimer.Start();
        }
        else
        {
            glowTimer.Stop();
            glowClock.Stop();
        }
    }

    private void StartOpeningFill()
    {
        foreach (BatteryCard card in cards.Controls.OfType<BatteryCard>()) card.SetFillProgress(0);
        openingFillStarted = Stopwatch.GetTimestamp();
    }

    private float OpeningFillProgress()
    {
        if (openingFillStarted == 0) return 1;
        double elapsed = (Stopwatch.GetTimestamp() - openingFillStarted) * 1000.0 / Stopwatch.Frequency;
        float remaining = Math.Max(0, 1 - (float)(elapsed / OpeningFillMilliseconds));
        return 1 - remaining * remaining * remaining;
    }

    private void ToggleFps()
    {
        bool active = !fpsOverlay.Running;
        if (active) fpsOverlay.Start();
        else fpsOverlay.Stop();
        fpsButton.SetActive(active);
        AnimateFrames();
    }

    private async void AnimateFrames()
    {
        if (animationFramesRunning || !Visible || IsDisposed) return;
        animationFramesRunning = true;
        try
        {
            // One outstanding wait per panel keeps the UI queue clear when a frame is late.
            using (var frameTimer = CreateAnimationTimer())
            {
                while (Visible && !IsDisposed)
                {
                    float fillProgress = OpeningFillProgress();
                    bool moving = fillProgress < 1;
                    moving |= shortcutsButton.AdvanceAnimation();
                    moving |= shortcuts.AdvanceAnimation();
                    moving |= fpsButton.AdvanceAnimation();
                    moving |= headerToolTip.AdvanceAnimation();
                    foreach (BatteryCard card in cards.Controls.OfType<BatteryCard>())
                    {
                        card.SetFillProgress(fillProgress);
                        card.UpdateHoverAnimation();
                        moving |= card.HoverAnimating;
                    }
                    if (fillProgress >= 1) openingFillStarted = 0;
                    if (!moving) break;
                    int refresh = displayRefreshRate;
                    if (frameTimer.IsInvalid || !await Task.Run(() => WaitForAnimationFrame(frameTimer, refresh)))
                        await Task.Delay(Math.Max(1, 1000 / refresh));
                }
            }
        }
        finally { animationFramesRunning = false; }
    }

    internal static SafeWaitHandle CreateAnimationTimer()
    {
        return CreateWaitableTimerEx(IntPtr.Zero, null, 2, 0x00100002);
    }

    internal static bool WaitForAnimationFrame(SafeWaitHandle timer, int refresh)
    {
        long dueTime = -10000000L / refresh;
        return SetWaitableTimer(timer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false) &&
            WaitForSingleObject(timer, 50) == 0;
    }

    internal static int MonitorRefreshRate(string deviceName)
    {
        var mode = new DisplayMode { Size = 220 };
        return EnumDisplaySettings(deviceName, -1, ref mode) && mode.Frequency > 1
            ? (int)Math.Min(1000U, mode.Frequency) : 60;
    }

    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] internal ushort Size;
        [FieldOffset(184)] internal uint Frequency;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeIndex, ref DisplayMode mode);

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);

    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period,
        IntPtr completion, IntPtr argument, bool resume);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    private void OnGlowVisibilityChanged(object sender, EventArgs args)
    {
        if (!Visible)
        {
            openingFillStarted = 0;
            shortcuts.Reset();
        }
        SetGlowState();
    }

    internal static GraphicsPath RoundedPath(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        float diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (diameter < 1)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(Line))
        using (var outline = RoundedPath(new RectangleF(0.5F, 0.5F, Width - 1, Height - 1), Pixels(13)))
            args.Graphics.DrawPath(pen, outline);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) VisibleChanged -= OnGlowVisibilityChanged;
        if (disposing) glowTimer.Dispose();
        if (disposing) shortcuts.Dispose();
        if (disposing) headerToolTip.Dispose();
        if (disposing) fpsOverlay.Dispose();
        base.Dispose(disposing);
        if (disposing)
        {
            if (titleFont != null) titleFont.Dispose();
            if (controlFont != null) controlFont.Dispose();
        }
    }

    protected override void WndProc(ref Message message)
    {
        const int DeviceChange = 0x0219, PowerBroadcast = 0x0218, DpiChanged = 0x02E0, HotKey = 0x0312;
        if (message.Msg == HotKey && message.WParam.ToInt64() == OpenHotKeyId)
        {
            var open = OpenShortcutPressed;
            if (open != null) open();
            return;
        }
        if (message.Msg == HotKey && message.WParam.ToInt64() == FpsHotKeyId)
        {
            ToggleFps();
            return;
        }
        base.WndProc(ref message);
        long reason = message.WParam.ToInt64();
        if (message.Msg == PowerBroadcast && reason == 4)
        {
            var suspending = Suspending;
            if (suspending != null) suspending();
        }
        if (message.Msg == PowerBroadcast && (reason == 7 || reason == 18))
        {
            var resumed = Resumed;
            if (resumed != null) resumed();
        }
        if ((message.Msg == DeviceChange && ((reason == 7 && deviceNotifications == IntPtr.Zero)
            || ((reason == 0x8000 || reason == 0x8004) && IsTrackedHidNotification(message.LParam))))
            || (message.Msg == PowerBroadcast && (reason == 7 || reason == 18)))
        {
            var changed = HardwareChanged;
            if (changed != null) changed();
        }
        if (message.Msg == DpiChanged && Visible)
        {
            scale = (reason & 0xffff) / 96F;
            BeginInvoke((Action)Arrange);
        }
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        if (preview) return;
        const uint ModControl = 0x0002, ModShift = 0x0004, ModNoRepeat = 0x4000;
        openHotKeyRegistered = RegisterHotKey(Handle, OpenHotKeyId, ModControl | ModShift | ModNoRepeat, (uint)Keys.X);
        fpsHotKeyRegistered = RegisterHotKey(Handle, FpsHotKeyId, ModControl | ModShift | ModNoRepeat, (uint)Keys.F);
        var filter = new DeviceInterfaceFilter {
            Size = Marshal.SizeOf(typeof(DeviceInterfaceFilter)), Type = 5, Class = DeviceReader.HidInterfaceClass
        };
        deviceNotifications = RegisterDeviceNotification(Handle, ref filter, 0);
    }

    protected override void OnHandleDestroyed(EventArgs args)
    {
        if (openHotKeyRegistered)
        {
            UnregisterHotKey(Handle, OpenHotKeyId);
            openHotKeyRegistered = false;
        }
        if (fpsHotKeyRegistered)
        {
            UnregisterHotKey(Handle, FpsHotKeyId);
            fpsHotKeyRegistered = false;
        }
        if (deviceNotifications != IntPtr.Zero)
        {
            UnregisterDeviceNotification(deviceNotifications);
            deviceNotifications = IntPtr.Zero;
        }
        base.OnHandleDestroyed(args);
    }

    private static bool IsTrackedHidNotification(IntPtr data)
    {
        const int NameOffset = 28;
        if (data == IntPtr.Zero || Marshal.ReadInt32(data, 4) != 5) return false;
        int length = Marshal.ReadInt32(data);
        if (length < NameOffset + 2 || length > 65536) return false;
        string path = Marshal.PtrToStringUni(IntPtr.Add(data, NameOffset), (length - NameOffset) / 2);
        return DeviceReader.HasInterface(path, DeviceReader.KreoInterface)
            || DeviceReader.HasInterface(path, DeviceReader.AulaInterface)
            || DeviceReader.HasInterface(path, DeviceReader.SurgeInterface);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterfaceFilter
    {
        internal int Size, Type, Reserved;
        internal Guid Class;
        internal short Name;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterDeviceNotification(IntPtr recipient, ref DeviceInterfaceFilter filter, int flags);

    [DllImport("user32.dll")]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    internal static float MonitorScale(Point point)
    {
        try
        {
            uint x, y;
            if (GetDpiForMonitor(MonitorFromPoint(point, 2), 0, out x, out y) == 0 && x > 0) return x / 96F;
        }
        catch (EntryPointNotFoundException) { }
        return 1;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [System.Runtime.InteropServices.DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    private sealed class HeaderToolTip : Form
    {
        private const uint NoSize = 0x0001, NoMove = 0x0002, NoZOrder = 0x0004, NoActivate = 0x0010;
        private const uint ShowWindow = 0x0040, HideWindow = 0x0080;
        private const int PopMilliseconds = 180;
        private const double StartOpacity = .12, SettledOpacity = .98;
        private const TextFormatFlags LabelFormat = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
        private readonly System.Windows.Forms.Timer delay = new System.Windows.Forms.Timer { Interval = 400 };
        private readonly Action animateFrames;
        private readonly Stopwatch motion = new Stopwatch();
        private Control anchor;
        private string caption;
        private Font captionFont;
        private float scale;
        private bool shown;
        private int settledTop, rise;

        internal HeaderToolTip(Action animateFrames)
        {
            this.animateFrames = animateFrames;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Enabled = false;
            BackColor = Color.FromArgb(36, 36, 41);
            DoubleBuffered = true;
            delay.Tick += (sender, args) =>
            {
                delay.Stop();
                if (anchor != null && anchor.Visible && anchor.ClientRectangle.Contains(anchor.PointToClient(Cursor.Position)))
                    ShowLabel(anchor.RectangleToScreen(anchor.ClientRectangle));
            };
        }

        internal void Attach(Control button, string label)
        {
            button.MouseEnter += (sender, args) =>
            {
                Dismiss();
                anchor = button;
                caption = label;
                delay.Start();
            };
            button.MouseLeave += (sender, args) => { if (anchor == button) Dismiss(); };
            button.MouseDown += (sender, args) => Dismiss();
        }

        internal void Dismiss()
        {
            if (IsDisposed) return;
            delay.Stop();
            motion.Reset();
            anchor = null;
            if (!shown) return;
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, NoMove | NoSize | NoZOrder | NoActivate | HideWindow);
            shown = false;
        }

        private void ShowLabel(Rectangle button)
        {
            float buttonScale = MonitorScale(button.Location);
            if (captionFont == null || scale != buttonScale)
            {
                if (captionFont != null) captionFont.Dispose();
                scale = buttonScale;
                captionFont = new Font("Segoe UI", 12 * scale, GraphicsUnit.Pixel);
            }

            var display = Screen.FromRectangle(button).Bounds;
            var textSize = TextRenderer.MeasureText(caption, captionFont, Size.Empty, LabelFormat);
            int width = Math.Min(display.Width, textSize.Width + (int)Math.Round(16 * scale));
            int available = button.Top - display.Top;
            rise = Math.Min((int)Math.Round(8 * scale), Math.Max(0, available - textSize.Height));
            int height = Math.Min((int)Math.Round(28 * scale), available - rise);
            if (height < textSize.Height) return;
            int x = Math.Max(display.Left, Math.Min(button.Left + (button.Width - width) / 2, display.Right - width));
            settledTop = button.Top - height - rise;
            Opacity = StartOpacity;
            Bounds = new Rectangle(x, settledTop + rise, width, height);
            using (var outline = RoundedPath(new RectangleF(0, 0, Width, Height), 6 * scale))
                Region = new Region(outline);
            Invalidate();
            shown = SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, NoMove | NoSize | NoActivate | ShowWindow);
            if (shown)
            {
                motion.Restart();
                animateFrames();
            }
        }

        internal bool AdvanceAnimation()
        {
            if (!motion.IsRunning) return false;
            double remaining = Math.Max(0, 1 - motion.Elapsed.TotalMilliseconds / PopMilliseconds);
            double eased = 1 - remaining * remaining * remaining;
            int top = settledTop + (int)Math.Round((1 - eased) * rise);
            if (Top != top)
                SetWindowPos(Handle, IntPtr.Zero, Left, top, 0, 0, NoSize | NoZOrder | NoActivate);
            Opacity = StartOpacity + (SettledOpacity - StartOpacity) * eased;
            if (remaining == 0) motion.Stop();
            return motion.IsRunning;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                const int ToolWindow = 0x0080, NoActivateStyle = 0x08000000;
                parameters.ExStyle |= ToolWindow | NoActivateStyle;
                return parameters;
            }
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            if (captionFont == null) return;
            args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var outline = RoundedPath(new RectangleF(.5F, .5F, Width - 1, Height - 1), 6 * scale))
            using (var pen = new Pen(Line))
                args.Graphics.DrawPath(pen, outline);
            TextRenderer.DrawText(args.Graphics, caption, captionFont, ClientRectangle, TextColor, LabelFormat);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                delay.Dispose();
                if (captionFont != null) captionFont.Dispose();
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    }

    private sealed class CloseButton : Button
    {
        internal CloseButton()
        {
            AccessibleName = "Hide battery panel";
            BackColor = Background;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            FlatAppearance.MouseOverBackColor = Card;
            FlatAppearance.MouseDownBackColor = Line;
            UseVisualStyleBackColor = false;
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            base.OnPaint(args);
            float half = Width * 0.15F;
            float x = Width / 2F;
            float y = Height / 2F;
            args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(TextColor, Math.Max(1.25F, Width / 20F)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                args.Graphics.DrawLine(pen, x - half, y - half, x + half, y + half);
                args.Graphics.DrawLine(pen, x - half, y + half, x + half, y - half);
            }
        }
    }

    private sealed class BatteryCard : Control
    {
        private Reading row;
        private readonly float scale;
        private readonly Color color, fillTop, fillBottom;
        private readonly int phaseOffset;
        private readonly Font nameFont, levelFont, detailFont;
        private readonly bool preview;
        private readonly Action animateFrames;
        private readonly bool isKreo;
        private readonly System.Windows.Forms.Timer specRefreshTimer;
        private bool readingSpecs;
        private string dpiText = "\u2013", pollingText = "\u2013";
        private string timeText, leftTimeText, rightTimeText;
        private bool hovered;
        private bool dockExpanded;
        private Point? hoverEntry;
        private Size hoverOutlineSize;
        private PointF[] hoverOutlinePoints;
        private float[] hoverOutlineOffsets;
        private float hoverOutlineOrigin;
        private const float DockDuration = 475, DockReturnDuration = 180, HoverOutlineDuration = 380;
        private float dockTime, dockTimeFrom, dockPresence = 1, dockPresenceFrom = 1;
        private long hoverStarted, hoverOutlineStarted;
        private float hoverOutlineProgress = 1;
        private float glow = -1, dockGlow, fillProgress = 1;
        private static readonly Color Track = Color.FromArgb(34, 34, 41);
        private const TextFormatFlags TextFlags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;

        internal BatteryCard(Reading row, float scale, Color accent, int index, bool preview = false, Action animateFrames = null)
        {
            this.scale = scale;
            this.preview = preview;
            this.animateFrames = animateFrames;
            isKreo = row.Id == DeviceReader.KreoId;
            color = accent;
            fillTop = ControlPaint.Light(accent, 0.16F);
            fillBottom = Color.FromArgb(accent.R * 88 / 100, accent.G * 88 / 100, accent.B * 88 / 100);
            phaseOffset = index * 235;
            nameFont = new Font("Segoe UI Semibold", 14F * scale, GraphicsUnit.Pixel);
            levelFont = new Font("Segoe UI Semibold", 12F * scale, GraphicsUnit.Pixel);
            detailFont = new Font("Segoe UI", 11F * scale, GraphicsUnit.Pixel);
            AccessibleRole = AccessibleRole.StaticText;
            UpdateReading(row);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            if (isKreo && !preview)
            {
                specRefreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                specRefreshTimer.Tick += (sender, args) => RefreshMouseSpecs();
            }
            BackColor = Background;
        }

        internal bool Matches(Reading updated, float currentScale, int index)
        {
            return scale == currentScale && phaseOffset == index * 235 &&
                string.Equals(row.Id, updated.Id, StringComparison.OrdinalIgnoreCase) && row.Connection == updated.Connection;
        }

        internal void UpdateReading(Reading row)
        {
            this.row = row;
            timeText = row.TimeEstimate;
            leftTimeText = row.LeftTimeEstimate;
            rightTimeText = row.RightTimeEstimate;
            AccessibleName = row.Name + ", " + row.Connection + (row.Earbuds == null
                ? (row.Percent.HasValue ? ", " + row.Percent.Value + "%" : "") +
                    (row.Charging && !row.LastKnown ? ", charging" : "")
                : ", left " + FormatLevel(row.Earbuds.Left) +
                    (row.Earbuds.LeftCharging && !row.EarbudsLastKnown ? " charging" : "") +
                    ", right " + FormatLevel(row.Earbuds.Right) +
                    (row.Earbuds.RightCharging && !row.EarbudsLastKnown ? " charging" : ""));
            UpdateAccessibleDescription();
            Invalidate();
        }

        private void UpdateAccessibleDescription()
        {
            string estimate = row.Earbuds == null ? timeText : string.Join(", ", new[] {
                leftTimeText == null ? null : "Left: " + leftTimeText,
                rightTimeText == null ? null : "Right: " + rightTimeText
            }.Where(text => text != null));
            AccessibleDescription = isKreo
                ? (estimate == null ? "" : estimate + ", ") + "DPI " + dpiText + ", polling " + pollingText
                : estimate;
        }

        internal void RestorePointerHover()
        {
            Point pointer = PointToClient(Cursor.Position);
            if (ClientRectangle.Contains(pointer)) BeginPointerHover(pointer);
        }

        protected override void OnMouseEnter(EventArgs args)
        {
            base.OnMouseEnter(args);
            BeginPointerHover(PointToClient(Cursor.Position));
        }

        private void BeginPointerHover(Point pointer)
        {
            if (hovered) return;
            StartHoverOutline(pointer);
            hovered = true;
            if (dockExpanded)
            {
                Invalidate();
                if (animateFrames != null) animateFrames();
                return;
            }
            UpdateDockState();
        }

        private void StartHoverOutline(Point? pointer)
        {
            hoverEntry = pointer;
            hoverOutlinePoints = null;
            hoverOutlineProgress = 0;
            hoverOutlineStarted = Stopwatch.GetTimestamp();
        }

        protected override void OnMouseLeave(EventArgs args)
        {
            hovered = false;
            UpdateDockState();
            base.OnMouseLeave(args);
        }

        protected override void OnGotFocus(EventArgs args)
        {
            base.OnGotFocus(args);
            UpdateDockState();
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs args)
        {
            base.OnLostFocus(args);
            UpdateDockState();
            Invalidate();
        }

        protected override void OnChangeUICues(UICuesEventArgs args)
        {
            base.OnChangeUICues(args);
            if (args.ChangeFocus) UpdateDockState();
        }

        protected override void OnVisibleChanged(EventArgs args)
        {
            base.OnVisibleChanged(args);
            if (Visible) return;
            hovered = false;
            dockExpanded = false;
            dockTime = 0;
            dockPresence = 1;
            hoverEntry = null;
            hoverOutlinePoints = null;
            if (specRefreshTimer != null && !Disposing) specRefreshTimer.Stop();
        }

        private void UpdateDockState()
        {
            if (!Visible || Disposing || IsDisposed) return;
            bool expand = hovered || (Focused && ShowFocusCues);
            if (expand == dockExpanded) return;
            UpdateHoverAnimation();
            dockTimeFrom = dockTime;
            dockPresenceFrom = dockPresence;
            dockExpanded = expand;
            hoverStarted = Stopwatch.GetTimestamp();
            if (expand && !hovered) StartHoverOutline(null);
            if (animateFrames != null) animateFrames();
            if (isKreo && expand) RefreshMouseSpecs();
            else if (specRefreshTimer != null) specRefreshTimer.Stop();
        }

        private async void RefreshMouseSpecs()
        {
            if (!dockExpanded || !Visible || Disposing || IsDisposed || readingSpecs) return;
            if (specRefreshTimer != null) specRefreshTimer.Stop();
            readingSpecs = true;
            try
            {
                var specs = preview
                    ? new KreoMouseSpecs(Tuple.Create(1600, 1600), 1000)
                    : await Task.Run(() => DeviceReader.ReadKreoSpecs());
                if (Disposing || IsDisposed || specs == null) return;
                string previousDpi = dpiText, previousPolling = pollingText;
                var dpi = specs.Dpi;
                if (dpi != null)
                    dpiText = dpi.Item1 == dpi.Item2 ? dpi.Item1.ToString() : dpi.Item1 + " / " + dpi.Item2;
                if (specs.PollingRateHz.HasValue) pollingText = specs.PollingRateHz.Value + " Hz";
                if (previousDpi != dpiText || previousPolling != pollingText)
                {
                    UpdateAccessibleDescription();
                    if (Visible && dockExpanded) Invalidate();
                }
            }
            finally
            {
                readingSpecs = false;
                if (specRefreshTimer != null && dockExpanded && Visible && !Disposing && !IsDisposed)
                    specRefreshTimer.Start();
            }
        }

        internal bool HoverAnimating
        {
            get
            {
                return dockExpanded
                    ? dockTime < DockDuration || dockPresence < 1 || hoverOutlineProgress < 1
                    : dockTime > 0;
            }
        }

        internal void UpdateHoverAnimation()
        {
            if (!HoverAnimating) return;
            long now = Stopwatch.GetTimestamp();
            float elapsed = (float)((now - hoverStarted) * 1000.0 / Stopwatch.Frequency);
            float remaining = Math.Max(0, 1 - elapsed / DockReturnDuration);
            float easeOutRemaining = remaining * remaining;
            if (dockExpanded)
            {
                dockTime = Math.Min(DockDuration, dockTimeFrom + elapsed);
                dockPresence = 1 - (1 - dockPresenceFrom) * easeOutRemaining;
                float traceElapsed = (float)((now - hoverOutlineStarted) * 1000.0 / Stopwatch.Frequency);
                hoverOutlineProgress = Math.Min(1, traceElapsed / HoverOutlineDuration);
            }
            else
            {
                // Fade and return every element immediately from its current position.
                dockPresence = dockPresenceFrom * easeOutRemaining;
                if (remaining == 0)
                {
                    dockTime = 0;
                    dockPresence = 1;
                    if (!hovered)
                    {
                        hoverEntry = null;
                        hoverOutlinePoints = null;
                    }
                }
            }
            Invalidate();
        }

        private float DockProgress(float delay, float duration)
        {
            return DockEase((dockTime - delay) / duration) * dockPresence;
        }

        private Color CardSurface
        {
            get
            {
                if (dockTime == 0) return Card;
                int lift = (int)Math.Round(5 * DockProgress(0, 280));
                return Color.FromArgb(Card.R + lift, Card.G + lift, Card.B + lift);
            }
        }

        private int Px(int value) { return (int)Math.Round(value * scale); }

        private RectangleF DockBarBounds(Rectangle rest, float dock, int edgeLeft, int edgeRight)
        {
            float left = rest.Left + (edgeLeft - rest.Left) * dock;
            float right = rest.Right + (edgeRight - rest.Right) * dock;
            float bottom = rest.Bottom + (Height - rest.Bottom) * dock;
            float height = rest.Height + (3 * scale - rest.Height) * dock;
            return new RectangleF(left, bottom - height, right - left, height);
        }

        private Rectangle BatteryArea
        {
            get { return Rectangle.FromLTRB(Px(13), Px(28), Width - Px(13), Px(53)); }
        }

        private Rectangle SideBounds(bool right)
        {
            Rectangle area = BatteryArea;
            int middle = Width / 2;
            int innerGap = Px(10);
            return right
                ? Rectangle.FromLTRB(middle + innerGap, area.Top, area.Right, area.Bottom)
                : Rectangle.FromLTRB(area.Left, area.Top, middle - innerGap, area.Bottom);
        }

        private Rectangle EarbudBar(Rectangle side)
        {
            return TrackBounds(side, Px(28));
        }

        private Rectangle TrackBounds(Rectangle area, int leadingSpace)
        {
            int start = area.Left + leadingSpace;
            int end = LevelBounds(area).Left - Px(7);
            int height = Px(53) - Px(48);
            return new Rectangle(start, area.Top + (area.Height - height) / 2, Math.Max(0, end - start), height);
        }

        private Rectangle LevelBounds(Rectangle area)
        {
            int width = Px(31);
            return new Rectangle(area.Right - width, area.Top, width, area.Height);
        }

        internal void UpdateGlow(long milliseconds)
        {
            long phase = (milliseconds + phaseOffset) % 2300;
            float position = phase < 1700 ? phase / 1700F : -1;
            dockGlow = phase / 2300F;
            if (position == glow && dockTime == 0) return;
            glow = position;
            if (!HoverAnimating) InvalidateBars();
            if (IsCharging) Invalidate(ChargingBoltBounds);
        }

        private bool IsCharging
        {
            get
            {
                return row.Earbuds == null ? row.Charging && !row.LastKnown :
                    !row.EarbudsLastKnown && (row.Earbuds.LeftCharging || row.Earbuds.RightCharging);
            }
        }

        private Rectangle ChargingBoltBounds
        {
            get { return new Rectangle(Width - Px(26), Px(10), Px(11), Px(12)); }
        }

        private void PaintChargingBolt(Graphics graphics)
        {
            Rectangle bounds = ChargingBoltBounds;
            float x = bounds.X, y = bounds.Y, w = bounds.Width, h = bounds.Height;
            using (var bolt = new GraphicsPath())
            using (var paint = new SolidBrush(color))
            {
                bolt.AddPolygon(new[] {
                    new PointF(x + w * .58F, y), new PointF(x + w * .14F, y + h * .58F),
                    new PointF(x + w * .44F, y + h * .58F), new PointF(x + w * .38F, y + h),
                    new PointF(x + w * .88F, y + h * .37F), new PointF(x + w * .56F, y + h * .37F)
                });
                graphics.FillPath(paint, bolt);
                if (glow < 0) return;
                float bandHeight = h * .65F;
                var band = new RectangleF(x, y - bandHeight + glow * (h + bandHeight), w, bandHeight);
                var saved = graphics.Save();
                graphics.SetClip(bolt, CombineMode.Intersect);
                Color transparent = Color.FromArgb(0, Color.White);
                using (var light = new LinearGradientBrush(band, transparent, transparent, LinearGradientMode.Vertical))
                {
                    light.InterpolationColors = new ColorBlend
                    {
                        Positions = new[] { 0F, .5F, 1F },
                        Colors = new[] { transparent, Color.FromArgb(135, Color.White), transparent }
                    };
                    graphics.FillRectangle(light, band);
                }
                graphics.Restore(saved);
            }
        }

        internal void SetFillProgress(float progress)
        {
            if (fillProgress == progress) return;
            fillProgress = progress;
            if (!HoverAnimating) InvalidateBars();
        }

        private void InvalidateBars()
        {
            if (dockTime > 0) Invalidate(new Rectangle(0, Height - (int)Math.Ceiling(3 * scale) - 1,
                Width, (int)Math.Ceiling(3 * scale) + 1));
            else if (row.Earbuds == null) Invalidate(TrackBounds(BatteryArea, 0));
            else
            {
                Invalidate(EarbudBar(SideBounds(false)));
                Invalidate(EarbudBar(SideBounds(true)));
            }
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            var graphics = args.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            bool barOnly = dockTime == 0 && (row.Earbuds == null ?
                TrackBounds(BatteryArea, 0).Contains(args.ClipRectangle) :
                EarbudBar(SideBounds(false)).Contains(args.ClipRectangle) ||
                EarbudBar(SideBounds(true)).Contains(args.ClipRectangle));
            if (barOnly)
            {
                PaintBars(graphics);
                return;
            }
            using (var shape = CardOutline())
            using (var brush = new SolidBrush(CardSurface))
            using (var outline = new Pen(Focused && ShowFocusCues ? color : Line))
            {
                graphics.FillPath(brush, shape);
                graphics.DrawPath(outline, shape);
            }
            int pad = Px(13);
            int contentWidth = Width - 2 * pad;
            bool charging = IsCharging;
            var measureBounds = new Size(contentWidth, Px(20));
            const TextFormatFlags measureFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            int chargingWidth = charging ? Px(18) : 0;
            int connectionWidth = Math.Min(contentWidth / 2 - chargingWidth,
                TextRenderer.MeasureText(graphics, row.Connection, detailFont, measureBounds, measureFlags).Width + Px(4));
            int nameWidth = Math.Max(0, contentWidth - connectionWidth - chargingWidth - Px(12));
            TextRenderer.DrawText(graphics, row.Name, nameFont, new Rectangle(pad, Px(6), nameWidth, Px(20)),
                TextColor, TextFlags);
            if (connectionWidth > 0)
                TextRenderer.DrawText(graphics, row.Connection, detailFont,
                    new Rectangle(Width - pad - chargingWidth - connectionWidth, Px(6), connectionWidth, Px(20)),
                    Muted, TextFlags | TextFormatFlags.Right);
            if (charging) PaintChargingBolt(graphics);
            if (row.Earbuds == null) PaintLevel(graphics, LevelBounds(BatteryArea), row.Percent);
            else
            {
                PaintEarbud(graphics, SideBounds(false), "L", row.Earbuds.Left, row.Earbuds.LeftCharging);
                PaintEarbud(graphics, SideBounds(true), "R", row.Earbuds.Right, row.Earbuds.RightCharging);
            }
            PaintBars(graphics);
            if (dockTime > 0) PaintHoverOutline(graphics);
            if (dockTime > 50)
            {
                Rectangle area = BatteryArea;
                if (row.Earbuds == null)
                {
                    Rectangle dock = TrackBounds(area, 0);
                    dock.Y = area.Top;
                    dock.Height = area.Height;
                    if (isKreo)
                    {
                        int timeWidth = timeText == null ? 0 : Math.Min(dock.Width,
                            TextRenderer.MeasureText(graphics, timeText, detailFont, measureBounds, measureFlags).Width + Px(8));
                        var timeArea = new Rectangle(dock.Right - timeWidth, dock.Top, timeWidth, dock.Height);
                        PaintDockSpecs(graphics, Rectangle.FromLTRB(dock.Left, dock.Top, timeArea.Left - Px(5), dock.Bottom));
                        dock = timeArea;
                    }
                    PaintTime(graphics, dock, timeText, charging, isKreo ? 95 : 50, isKreo);
                }
                else
                {
                    PaintEarbudTime(graphics, SideBounds(false), leftTimeText, row.Earbuds.LeftCharging, 50);
                    PaintEarbudTime(graphics, SideBounds(true), rightTimeText, row.Earbuds.RightCharging, 95);
                }
            }
        }

        private void PaintEarbudTime(Graphics graphics, Rectangle side, string time, bool charging, float delay)
        {
            var bounds = Rectangle.FromLTRB(side.Left + Px(28), side.Top, LevelBounds(side).Left, side.Bottom);
            PaintTime(graphics, bounds, time, charging && !row.EarbudsLastKnown, delay);
        }

        private void PaintTime(Graphics graphics, Rectangle bounds, string time, bool charging, float delay,
            bool rightAligned = false)
        {
            if (bounds.Width <= 0 || string.IsNullOrEmpty(time)) return;
            var saved = graphics.Save();
            try
            {
                graphics.SetClip(bounds, CombineMode.Intersect);
                using (var format = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = rightAligned ? StringAlignment.Far : StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                })
                using (var brush = new SolidBrush(Color.FromArgb((int)(255 * DockProgress(delay + 10, 260)),
                    charging ? color : TextColor)))
                    graphics.DrawString(time, detailFont, brush,
                        new RectangleF(bounds.Left, bounds.Top + DockSlide(delay), bounds.Width, bounds.Height), format);
            }
            finally { graphics.Restore(saved); }
        }

        private void PaintDockSpecs(Graphics graphics, Rectangle bounds)
        {
            if (bounds.Width <= 0) return;
            var saved = graphics.Save();
            try
            {
                graphics.SetClip(bounds, CombineMode.Intersect);
                using (var format = new StringFormat(StringFormat.GenericTypographic)
                {
                    LineAlignment = StringAlignment.Center,
                    FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
                })
                {
                    float dpiWidth = graphics.MeasureString("DPI", detailFont, PointF.Empty, format).Width +
                        graphics.MeasureString(dpiText, levelFont, PointF.Empty, format).Width + Px(14);
                    float next = bounds.Left + Math.Min(dpiWidth, bounds.Width / 2F);
                    PaintDockSpec(graphics, bounds, bounds.Left, next - Px(4), "DPI", dpiText, 50, format);
                    int dividerAlpha = (int)(36 * DockProgress(85, 260));
                    float dividerTop = bounds.Top + (bounds.Height - Px(12)) / 2F + DockSlide(75);
                    using (var divider = new Pen(Color.FromArgb(dividerAlpha, Color.White)))
                        graphics.DrawLine(divider, next, dividerTop, next, dividerTop + Px(12));
                    PaintDockSpec(graphics, bounds, next + Px(6), bounds.Right, "POLLING", pollingText, 95, format);
                }
            }
            finally { graphics.Restore(saved); }
        }

        private void PaintDockSpec(Graphics graphics, Rectangle bounds, float x, float right, string label,
            string value, float delay, StringFormat format)
        {
            int alpha = (int)(255 * DockProgress(delay + 10, 260));
            float y = bounds.Top + DockSlide(delay);
            float valueX = x + graphics.MeasureString(label, detailFont, PointF.Empty, format).Width + Px(6);
            using (var labelBrush = new SolidBrush(Color.FromArgb(alpha, Muted)))
            using (var valueBrush = new SolidBrush(Color.FromArgb(alpha, TextColor)))
            {
                graphics.DrawString(label, detailFont, labelBrush,
                    new RectangleF(x, y, Math.Max(1, right - x), bounds.Height), format);
                graphics.DrawString(value, levelFont, valueBrush,
                    new RectangleF(valueX, y, Math.Max(1, right - valueX), bounds.Height), format);
            }
        }

        private float DockSlide(float delay)
        {
            return -Px(16) * (1 - DockProgress(delay, 380));
        }

        private static float DockEase(float time)
        {
            if (time <= 0) return 0;
            if (time >= 1) return 1;
            // Solve the x component of cubic-bezier(.22, 1, .36, 1) for the timeline position.
            float low = 0, high = 1;
            for (int i = 0; i < 12; i++)
            {
                float t = (low + high) / 2;
                float u = 1 - t;
                float x = .66F * u * u * t + 1.08F * u * t * t + t * t * t;
                if (x < time) low = t;
                else high = t;
            }
            float remaining = 1 - (low + high) / 2;
            return 1 - remaining * remaining * remaining;
        }

        private static string FormatLevel(int? percent)
        {
            return percent.HasValue ? percent.Value + "%" : "-";
        }

        private void PaintEarbud(Graphics graphics, Rectangle side, string label, int? percent, bool charging)
        {
            Color badgeColor = charging && !row.EarbudsLastKnown ? color : TextColor;
            int diameter = Px(20);
            var badge = new Rectangle(side.Left, side.Top + (side.Height - diameter) / 2, diameter, diameter);
            using (var fill = new SolidBrush(Background))
            using (var outline = new Pen(charging && !row.EarbudsLastKnown ? color : Line, Math.Max(1, scale)))
            {
                graphics.FillEllipse(fill, badge);
                graphics.DrawEllipse(outline, badge);
            }
            TextRenderer.DrawText(graphics, label, detailFont, badge, badgeColor, TextFlags | TextFormatFlags.HorizontalCenter);
            PaintLevel(graphics, LevelBounds(side), percent);
        }

        private void PaintLevel(Graphics graphics, Rectangle area, int? percent)
        {
            TextRenderer.DrawText(graphics, FormatLevel(percent), levelFont, area,
                percent.HasValue ? BatteryCapsule.BandColor(BatteryCapsule.Band(percent)) : Muted,
                TextFlags | TextFormatFlags.Right);
        }

        private void PaintBars(Graphics graphics)
        {
            if (dockTime > 0)
            {
                float dock = DockProgress(0, 420);
                using (var outline = CardOutline())
                {
                    var saved = graphics.Save();
                    try
                    {
                        graphics.SetClip(outline, CombineMode.Intersect);
                        if (row.Earbuds == null)
                            PaintBar(graphics, DockBarBounds(TrackBounds(BatteryArea, 0), dock, 0, Width), row.Percent, dock);
                        else
                        {
                            int middle = Width / 2;
                            PaintBar(graphics, DockBarBounds(EarbudBar(SideBounds(false)), dock, 0, middle - Px(2)),
                                row.Earbuds.Left, dock);
                            PaintBar(graphics, DockBarBounds(EarbudBar(SideBounds(true)), dock, middle + Px(2), Width),
                                row.Earbuds.Right, dock);
                        }
                    }
                    finally { graphics.Restore(saved); }
                }
                return;
            }
            if (row.Earbuds == null)
                PaintBar(graphics, TrackBounds(BatteryArea, 0), row.Percent);
            else
            {
                PaintBar(graphics, EarbudBar(SideBounds(false)), row.Earbuds.Left);
                PaintBar(graphics, EarbudBar(SideBounds(true)), row.Earbuds.Right);
            }
        }

        private void PaintHoverOutline(Graphics graphics)
        {
            // Start with a short segment centered on the entry point.
            float progress = Math.Max(.008F, hoverOutlineProgress);
            float width = Math.Max(1, scale);
            using (var outline = CardOutline(width / 2))
            using (var trace = progress < 1 ? TraceHoverOutline(outline, progress) : null)
            using (var edge = new Pen(Color.FromArgb((int)(100 * dockPresence), color), width))
            {
                edge.StartCap = edge.EndCap = LineCap.Round;
                graphics.DrawPath(edge, trace ?? outline);
            }
        }

        private GraphicsPath TraceHoverOutline(GraphicsPath outline, float progress)
        {
            if (hoverOutlinePoints == null || hoverOutlineSize != ClientSize)
                MeasureHoverOutline(outline);

            int count = hoverOutlinePoints.Length;
            float perimeter = hoverOutlineOffsets[count];
            float length = perimeter * progress;
            float start = (hoverOutlineOrigin + perimeter - length / 2) % perimeter;
            float end = start + length;
            var trace = new GraphicsPath();
            for (int lap = 0; lap <= 1 && end > lap * perimeter; lap++)
            {
                for (int i = 0; i < count; i++)
                {
                    float from = hoverOutlineOffsets[i] + lap * perimeter;
                    float to = hoverOutlineOffsets[i + 1] + lap * perimeter;
                    float visibleFrom = Math.Max(from, start), visibleTo = Math.Min(to, end);
                    if (visibleFrom >= visibleTo) continue;
                    PointF a = hoverOutlinePoints[i], b = hoverOutlinePoints[(i + 1) % count];
                    trace.AddLine(AlongEdge(a, b, (visibleFrom - from) / (to - from)),
                        AlongEdge(a, b, (visibleTo - from) / (to - from)));
                }
            }
            return trace;
        }

        private void MeasureHoverOutline(GraphicsPath outline)
        {
            using (var flattened = (GraphicsPath)outline.Clone())
            {
                flattened.Flatten(null, .3F);
                hoverOutlinePoints = flattened.PathPoints;
            }
            hoverOutlineSize = ClientSize;
            int count = hoverOutlinePoints.Length;
            hoverOutlineOffsets = new float[count + 1];
            var pointer = hoverEntry ?? new Point(Width / 2, 0);
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                PointF a = hoverOutlinePoints[i], b = hoverOutlinePoints[(i + 1) % count];
                float x = b.X - a.X, y = b.Y - a.Y;
                float squaredLength = x * x + y * y;
                float length = (float)Math.Sqrt(squaredLength);
                hoverOutlineOffsets[i + 1] = hoverOutlineOffsets[i] + length;
                if (length == 0) continue;
                float fraction = Math.Max(0, Math.Min(1,
                    ((pointer.X - a.X) * x + (pointer.Y - a.Y) * y) / squaredLength));
                PointF point = AlongEdge(a, b, fraction);
                float dx = point.X - pointer.X, dy = point.Y - pointer.Y;
                float distance = dx * dx + dy * dy;
                if (distance >= nearest) continue;
                nearest = distance;
                hoverOutlineOrigin = hoverOutlineOffsets[i] + fraction * length;
            }
        }

        private static PointF AlongEdge(PointF a, PointF b, float fraction)
        {
            return new PointF(a.X + (b.X - a.X) * fraction, a.Y + (b.Y - a.Y) * fraction);
        }

        private GraphicsPath CardOutline(float inset = 0)
        {
            return RoundedPath(new RectangleF(0.5F + inset, 0.5F + inset,
                Width - 1 - 2 * inset, Height - 1 - 2 * inset), Px(12) - inset);
        }

        private void PaintBar(Graphics graphics, RectangleF bar, int? percent, float dock = 0)
        {
            if (bar.Width <= 2 || bar.Height <= 2) return;
            float rounded = 1 - dock;
            if (dock == 0)
            {
                using (var background = new SolidBrush(CardSurface)) graphics.FillRectangle(background, bar);
            }
            var trackBounds = RectangleF.Inflate(bar, -.5F * rounded, -.5F * rounded);
            int trackAlpha = (int)(255 * rounded);
            if (trackAlpha > 0)
            {
                using (var track = new SolidBrush(Color.FromArgb(trackAlpha, Track)))
                using (var outline = new Pen(Color.FromArgb(trackAlpha, Line)))
                using (var trackShape = RoundedPath(trackBounds, trackBounds.Height / 2F * rounded))
                {
                    graphics.FillPath(track, trackShape);
                    graphics.DrawPath(outline, trackShape);
                }
            }

            var inner = RectangleF.Inflate(bar, 0, -rounded);
            float targetWidth = (float)Math.Floor(inner.Width * percent.GetValueOrDefault() / 100);
            float fillWidth = targetWidth * fillProgress;
            if (targetWidth > 0 && fillWidth < 1) return;
            RectangleF level = targetWidth > 0 ? new RectangleF(inner.X, inner.Y, fillWidth, inner.Height) : inner;
            using (var shape = RoundedPath(level, level.Height / 2F * rounded))
            {
                if (fillWidth > 0)
                {
                    using (var fill = new LinearGradientBrush(level, fillTop, fillBottom, LinearGradientMode.Vertical))
                        graphics.FillPath(fill, shape);
                }
                float sweep = dock > 0 ? dockGlow : glow;
                if (sweep >= 0 && (fillWidth > 0 || trackAlpha > 0))
                    PaintGlow(graphics, level, shape, fillWidth > 0, sweep, dock);
            }
        }

        private void PaintGlow(Graphics graphics, RectangleF level, GraphicsPath shape, bool hasFill, float sweepPosition, float dock)
        {
            float glowWidth = Math.Min(Px(48), Math.Max(Px(10), level.Width / 3F));
            float left = level.Left - glowWidth + sweepPosition * (level.Width + glowWidth);
            var sweep = new RectangleF(left, level.Top, glowWidth, level.Height);
            var saved = graphics.Save();
            try
            {
                graphics.SetClip(shape, CombineMode.Intersect);
                Color shine = hasFill ? Color.White : color;
                Color clear = Color.FromArgb(0, shine);
                float opacity = hasFill ? 1 : 1 - dock;
                using (var light = new LinearGradientBrush(sweep, clear, clear, LinearGradientMode.Horizontal))
                {
                    light.InterpolationColors = new ColorBlend
                    {
                        Positions = new[] { 0F, 0.30F, 0.52F, 0.72F, 1F },
                        Colors = new[] { clear, Color.FromArgb((int)((24 + 26 * dock) * opacity), shine),
                            Color.FromArgb((int)((98 + 85 * dock) * opacity), shine),
                            Color.FromArgb((int)((32 + 28 * dock) * opacity), shine), clear }
                    };
                    graphics.FillRectangle(light, sweep);
                }
            }
            finally { graphics.Restore(saved); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                nameFont.Dispose();
                levelFont.Dispose();
                detailFont.Dispose();
                if (specRefreshTimer != null) specRefreshTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
