using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class FpsButton : Button
{
    private const int MotionMilliseconds = 330;
    private readonly Stopwatch motion = new Stopwatch();
    private float progress, start;
    private bool enabled;

    internal FpsButton()
    {
        AccessibleName = "FPS overlay";
        AccessibleDescription = "Ctrl + Shift + F";
        BackColor = BatteryPanel.Background;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
    }

    internal void SetActive(bool active)
    {
        if (enabled == active) return;
        enabled = active;
        start = progress;
        motion.Restart();
        AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        Invalidate();
    }

    internal bool AdvanceAnimation()
    {
        if (!motion.IsRunning) return false;
        float t = Math.Min(1, (float)(motion.Elapsed.TotalMilliseconds / MotionMilliseconds));
        float eased = t * t * (3 - 2 * t);
        progress = start + ((enabled ? 1 : 0) - start) * eased;
        if (t >= 1) motion.Stop();
        Invalidate();
        return motion.IsRunning;
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        var graphics = args.Graphics;
        graphics.Clear(BackColor);
        if (Width <= 0 || Height <= 0) return;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float unit = Math.Min(Width, Height) / 30F;
        Color surface = ShortcutsPopover.Mix(BackColor, Color.FromArgb(26, 34, 51), progress);
        using (var outline = BatteryPanel.RoundedPath(new RectangleF(2 * unit, 2 * unit,
            Width - 4 * unit, Height - 4 * unit), 7 * unit))
        using (var background = new SolidBrush(surface))
        {
            graphics.FillPath(background, outline);
            if (Focused && ShowFocusCues)
                using (var focus = new Pen(BatteryPanel.Accent, unit)) graphics.DrawPath(focus, outline);
        }

        float x = Width / 2F, y = Height / 2F + unit;
        double angle = (225 + 90 * progress) * Math.PI / 180;
        using (var pen = new Pen(ShortcutsPopover.Mix(BatteryPanel.Muted, BatteryPanel.Accent, progress), 1.35F * unit)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        })
        {
            float radius = 6.1F * unit;
            graphics.DrawArc(pen, x - radius, y - radius, radius * 2, radius * 2, 150, 240);
            float needle = 4.7F * unit;
            graphics.DrawLine(pen, x, y, x + (float)Math.Cos(angle) * needle, y + (float)Math.Sin(angle) * needle);
        }
    }

    protected override void OnGotFocus(EventArgs args) { base.OnGotFocus(args); Invalidate(); }
    protected override void OnLostFocus(EventArgs args) { base.OnLostFocus(args); Invalidate(); }
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Enter) return base.ProcessDialogKey(keyData);
        PerformClick();
        return true;
    }

    protected override AccessibleObject CreateAccessibilityInstance() { return new ToggleAccessibleObject(this); }

    private sealed class ToggleAccessibleObject : ControlAccessibleObject
    {
        private readonly FpsButton button;
        internal ToggleAccessibleObject(FpsButton button) : base(button) { this.button = button; }
        public override AccessibleRole Role { get { return AccessibleRole.CheckButton; } }
        public override AccessibleStates State
        {
            get { return base.State | (button.enabled ? AccessibleStates.Checked : AccessibleStates.None); }
        }
        public override string DefaultAction { get { return button.enabled ? "Turn off" : "Turn on"; } }
        public override void DoDefaultAction() { button.PerformClick(); }
    }
}

internal sealed class FpsOverlay : Form
{
    private const uint NoSize = 0x0001, NoMove = 0x0002, NoZOrder = 0x0004, NoActivate = 0x0010;
    private const uint ShowWindowFlag = 0x0040, HideWindowFlag = 0x0080;
    private readonly Timer timer = new Timer { Interval = 250 };
    private DesktopFrameRate desktop;
    private PresentMonCapture capture;
    private ElevatedFrameTrace elevated;
    private IntPtr target;
    private uint targetPid;
    private static readonly uint OwnPid = GetCurrentProcessId();
    private string caption = "";
    private float scale;
    private Font textFont;
    private bool counterShown;
    internal bool Running { get { return timer.Enabled; } }

    internal FpsOverlay(bool preview)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Enabled = false;
        BackColor = BatteryPanel.Background;
        Opacity = .94;
        DoubleBuffered = true;
        timer.Tick += (sender, args) => RefreshCounter();
        if (!preview && PresentMonCapture.ConsolePath() != null) elevated = new ElevatedFrameTrace();
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            const int Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
            var parameters = base.CreateParams;
            parameters.ExStyle |= Transparent | ToolWindow | NoActivate;
            return parameters;
        }
    }

    internal void RememberForeground()
    {
        IntPtr foreground = GetForegroundWindow();
        uint pid;
        GetWindowThreadProcessId(foreground, out pid);
        if (pid != 0 && pid != OwnPid)
        {
            target = foreground;
            targetPid = pid;
        }
        else if (target != IntPtr.Zero && !IsWindow(target))
        {
            target = IntPtr.Zero;
            targetPid = 0;
        }
    }

    internal void Start()
    {
        if (elevated != null && elevated.Finished) elevated = null;
        if (elevated == null) capture = PresentMonCapture.Start(PresentMonCapture.ConsolePath());
        RefreshCounter();
        timer.Start();
    }

    internal void Stop()
    {
        timer.Stop();
        HideCounter();
        if (capture != null) capture.Stop(wait: false);
        capture = null;
        if (elevated != null) elevated.Pause();
        StopDesktopCapture();
    }

    private void RefreshCounter()
    {
        IntPtr previousTarget = target;
        RememberForeground();
        Screen screen = target == IntPtr.Zero ? Screen.FromPoint(Cursor.Position) : Screen.FromHandle(target);
        Rectangle display = screen.Bounds;
        if (capture != null && capture.AccessDenied)
        {
            capture.Stop(wait: false);
            capture = null;

        }

        // Desktop duplication only sees the composed display. It cannot count game
        // presents discarded between refreshes, even if the game is uncapped.
        uint shellPid;
        GetWindowThreadProcessId(GetShellWindow(), out shellPid);
        uint appPid = targetPid == shellPid ? 0 : targetPid;
        int? appRate = elevated != null ? elevated.RateFor(appPid)
            : capture != null ? capture.RateFor(appPid) : null;
        int rate;
        if (appPid == 0)
        {
            if (desktop == null || desktop.Display != screen.DeviceName || desktop.ShouldRetry)
            {
                StopDesktopCapture();
                desktop = new DesktopFrameRate(screen.DeviceName);
            }
            rate = desktop.Sample() ?? 0;
        }
        else
        {
            StopDesktopCapture();
            rate = appRate ?? 0;
        }

        string updated = rate.ToString(CultureInfo.CurrentCulture) + " FPS";

        float newScale = BatteryPanel.MonitorScale(new Point(display.Left + 1, display.Top + 1));
        if (textFont == null || scale != newScale)
        {
            if (textFont != null) textFont.Dispose();
            scale = newScale;
            textFont = new Font("Segoe UI Semibold", 15 * scale, GraphicsUnit.Pixel);
            caption = "";
        }

        if (caption != updated)
        {
            caption = updated;
            AccessibleName = caption;
            int width = Math.Max((int)Math.Round(74 * scale),
                TextRenderer.MeasureText(caption, textFont).Width + (int)Math.Round(18 * scale));
            var size = new Size(width, (int)Math.Round(31 * scale));
            if (Size != size)
            {
                Size = size;
                using (var shape = BatteryPanel.RoundedPath(new RectangleF(0, 0, Width, Height), 7 * scale))
                    Region = new Region(shape);
            }
            Invalidate();
        }

        var corner = new Point(display.Left + (int)Math.Round(10 * scale), display.Top + (int)Math.Round(10 * scale));
        if (Location != corner) Location = corner;
        if (!counterShown || previousTarget != target)
        {
            // Keep the panel, game, or other foreground window active when showing the overlay.
            counterShown = SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0,
                NoActivate | NoMove | NoSize | ShowWindowFlag);
        }
    }

    private void HideCounter()
    {
        if (!counterShown) return;
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, NoActivate | NoMove | NoSize | NoZOrder | HideWindowFlag);
        counterShown = false;
    }

    private void StopDesktopCapture()
    {
        if (desktop != null) desktop.Dispose();
        desktop = null;
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        if (textFont == null) return;
        TextRenderer.DrawText(args.Graphics, caption, textFont, ClientRectangle, BatteryPanel.TextColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            if (capture != null) capture.Stop(wait: true);
            capture = null;
            if (elevated != null) elevated.Stop();
            elevated = null;
            StopDesktopCapture();
            if (textFont != null) textFont.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();

}

internal sealed class PresentMonCapture
{
    private readonly object gate = new object();
    private readonly Dictionary<string, FrameWindow> swapChains = new Dictionary<string, FrameWindow>();
    private readonly string session = "BatEye-" + Guid.NewGuid().ToString("N");
    private readonly string executable;
    private Process process;
    private uint targetPid;
    private int pidColumn = -1, chainColumn = -1, intervalColumn = -1;
    internal volatile bool AccessDenied;

    private PresentMonCapture(string path) { executable = path; }

    internal static string ConsolePath()
    {
        string folder = AppDomain.CurrentDomain.BaseDirectory;
        string path = Path.Combine(folder, "PresentMon.exe");
        if (!File.Exists(path)) path = Path.Combine(folder, "PresentMon-2.6.1-x64.exe");
        return File.Exists(path) ? path : null;
    }

    internal static PresentMonCapture Start(string path)
    {
        if (path == null) return null;
        var capture = new PresentMonCapture(path);
        try
        {
            capture.process = Process.Start(capture.Command(
                "--output_stdout --no_console_stats --v1_metrics --no_track_input --no_track_gpu --no_track_display"));
            capture.process.OutputDataReceived += (sender, args) => capture.ReadLine(args.Data);
            capture.process.ErrorDataReceived += (sender, args) =>
            {
                if (args.Data == null) return;
                if (args.Data.IndexOf("access denied", StringComparison.OrdinalIgnoreCase) >= 0)
                    capture.AccessDenied = true;
                Debug.WriteLine(args.Data);
            };
            capture.process.BeginOutputReadLine();
            capture.process.BeginErrorReadLine();
            return capture;
        }
        catch (Win32Exception error) { Debug.WriteLine(error); }
        catch (InvalidOperationException error) { Debug.WriteLine(error); }
        capture.Stop(wait: false);
        return null;
    }

    private ProcessStartInfo Command(string arguments)
    {
        return new ProcessStartInfo(executable, "--session_name " + session + " " + arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
    }

    internal void Stop(bool wait)
    {
        var started = process;
        process = null;
        if (started == null) return;
        if (wait) EndTrace(started);
        else Task.Run(() => EndTrace(started));
    }

    private void EndTrace(Process started)
    {
        using (started)
        {
            try
            {
                if (started.HasExited) return;
                using (var stop = Process.Start(Command("--terminate_existing_session")))
                    if (!stop.WaitForExit(800)) stop.Kill();
                if (!started.WaitForExit(800)) started.Kill();
            }
            catch (Win32Exception error) { Debug.WriteLine(error); }
            catch (InvalidOperationException error) { Debug.WriteLine(error); }
        }
    }

    private void ReadLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        string[] fields = line.Split(',');
        if (pidColumn < 0 || intervalColumn < 0 || chainColumn < 0)
        {
            pidColumn = Array.FindIndex(fields, field => field.Equals("ProcessID", StringComparison.OrdinalIgnoreCase));
            chainColumn = Array.FindIndex(fields, field => field.Equals("SwapChainAddress", StringComparison.OrdinalIgnoreCase));
            intervalColumn = Array.FindIndex(fields, field => field.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase));
            return;
        }
        uint pid;
        double milliseconds;
        if (fields.Length <= Math.Max(pidColumn, Math.Max(chainColumn, intervalColumn))
            || !uint.TryParse(fields[pidColumn], out pid)
            || !double.TryParse(fields[intervalColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out milliseconds)
            || !(milliseconds > 0 && milliseconds <= 1000)) return;

        lock (gate)
        {
            if (pid == 0 || pid != targetPid) return;
            string address = fields[chainColumn];
            FrameWindow window;
            if (!swapChains.TryGetValue(address, out window))
                swapChains[address] = window = new FrameWindow();
            window.Add(Stopwatch.GetTimestamp(), milliseconds);
        }
    }

    internal int? RateFor(uint foregroundPid)
    {
        lock (gate)
        {
            if (targetPid != foregroundPid)
            {
                targetPid = foregroundPid;
                swapChains.Clear();
                return null;
            }

            long now = Stopwatch.GetTimestamp();
            FrameWindow busiest = null;
            foreach (var pair in new List<KeyValuePair<string, FrameWindow>>(swapChains))
            {
                pair.Value.Trim(now);
                if (pair.Value.Count == 0) swapChains.Remove(pair.Key);
                else if (busiest == null || pair.Value.Count > busiest.Count) busiest = pair.Value;
            }
            return busiest == null ? null : busiest.Rate;
        }
    }

    private sealed class FrameWindow
    {
        // A live ETW batch can arrive just over a second after the previous one.
        // Allow one extra delivery interval before declaring the source idle.
        private static readonly long ExpiryTicks = 2 * Stopwatch.Frequency;
        private readonly Queue<double> samples = new Queue<double>();
        private long lastArrival;
        private double duration;
        internal int Count { get { return samples.Count; } }
        internal int? Rate
        {
            get { return Count >= 2 && duration >= 100 ? (int?)Math.Round(1000 * Count / duration) : null; }
        }

        internal void Add(long now, double milliseconds)
        {
            Trim(now);
            lastArrival = now;
            samples.Enqueue(milliseconds);
            duration += milliseconds;
            // PresentMon can deliver a batch of CSV lines in one go. Use the actual
            // presentation intervals for the rolling second, not pipe arrival times.
            while (duration - samples.Peek() >= 1000) duration -= samples.Dequeue();
        }

        internal void Trim(long now)
        {
            if (now - lastArrival <= ExpiryTicks) return;
            samples.Clear();
            duration = 0;
        }
    }
}
