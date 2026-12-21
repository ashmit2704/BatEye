using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class AudioOutputPanel : Form
{
    private const int WheelNotch = 120, RowSpacing = 46, CardHeight = 46;
    private const int PanelWidth = 344, PanelHeight = 226, CenterY = 113, RowsTop = 43, RowsBottom = 183;
    private const int FooterTop = 188, FooterHeight = 24;
    private const int OpenDuration = 180, CloseDuration = 135;
    private const double ScrollResponse = 24;
    private static readonly Color Muted = Color.FromArgb(166, 166, 174);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Font titleFont = new Font("Segoe UI Semibold", 17, GraphicsUnit.Pixel);
    private readonly Font nameFont = new Font("Segoe UI Semibold", 15, GraphicsUnit.Pixel);
    private readonly Font detailFont = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
    private readonly Font shortcutFont = new Font("Segoe UI", 11, GraphicsUnit.Pixel);
    private readonly StringFormat textFormat = new StringFormat(StringFormat.GenericDefault)
    {
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap,
        Trimming = StringTrimming.EllipsisCharacter
    };
    private List<AudioOutput> devices = new List<AudioOutput>();
    private int wheelRemainder, targetRow, refreshRate = 60;
    private float scale, panelWidth;
    private double fromRow, fromVelocity, rowStarted, fromPresence, presenceStarted;
    private string playingId;
    private string playingName;
    private bool selecting, animate, framesRunning, rowsNeedPaint;

    internal AudioOutputPanel()
    {
        Text = "Audio output";
        AccessibleName = Text;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = BatteryPanel.Background;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return parameters;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0084) // WM_NCHITTEST
        {
            message.Result = new IntPtr(-1); // HTTRANSPARENT
            return;
        }
        base.WndProc(ref message);
    }

    internal void MoveSelection(short delta)
    {
        if (!selecting) OpenAt(Cursor.Position);
        if (devices.Count < 2) return;
        wheelRemainder += delta;
        int steps = wheelRemainder / WheelNotch;
        wheelRemainder %= WheelNotch;
        if (steps == 0) return;
        double now = clock.Elapsed.TotalMilliseconds;
        double velocity;
        fromRow = RowPosition(now, out velocity);
        fromVelocity = velocity;
        rowStarted = now;
        targetRow -= steps;
        rowsNeedPaint = true;
        if (!animate) Invalidate();
    }

    internal void Commit()
    {
        if (!selecting) return;
        double now = clock.Elapsed.TotalMilliseconds;
        fromPresence = Presence(now);
        presenceStarted = now;
        selecting = false;
        RenderFrame(now);
        if (devices.Count == 0) return;
        AudioOutput selected = devices[Wrap(targetRow, devices.Count)];
        if (selected.Id != playingId && SystemAudio.SetOutput(selected.Id))
        {
            playingId = selected.Id;
            playingName = OutputName(selected);
        }
    }

    private void OpenAt(Point anchor)
    {
        devices = SystemAudio.ReadOutputs(out playingId);
        int current = devices.FindIndex(device => device.Id == playingId);
        playingName = current >= 0 ? OutputName(devices[current]) : null;
        targetRow = Math.Max(0, current);
        fromRow = targetRow;
        fromVelocity = 0;
        wheelRemainder = 0;
        double now = clock.Elapsed.TotalMilliseconds;
        fromPresence = Visible ? Presence(now) : 0;
        animate = SystemInformation.IsMenuAnimationEnabled;
        presenceStarted = now;
        selecting = true;
        Screen screen = Screen.FromPoint(anchor);
        Rectangle area = screen.WorkingArea;
        refreshRate = BatteryPanel.MonitorRefreshRate(screen.DeviceName);
        scale = Math.Min(BatteryPanel.MonitorScale(anchor),
            Math.Min(area.Width / (PanelWidth + 16F), area.Height / (PanelHeight + 16F)));
        int width = (int)Math.Round(PanelWidth * scale);
        int height = (int)Math.Round(PanelHeight * scale);
        panelWidth = width / scale;
        int pad = (int)Math.Round(8 * scale);
        int left = area.Left > screen.Bounds.Left ? area.Left + pad : area.Right - width - pad;
        int top = area.Top > screen.Bounds.Top ? area.Top + pad : area.Bottom - height - pad;
        SetBounds(Math.Max(area.Left, left), Math.Max(area.Top, top), width, height);
        using (var outline = BatteryPanel.RoundedPath(new RectangleF(0, 0, width, height), 13 * scale))
        {
            Region previous = Region;
            Region = new Region(outline);
            if (previous != null) previous.Dispose();
        }
        rowsNeedPaint = true;
        RenderFrame(now);
        Invalidate();
        Show();
        if (animate) AnimateFrames();
    }

    private string OutputName(AudioOutput output)
    {
        if (output.Detail != null && (output.Icon == AudioOutputIcon.Earbuds ||
            devices.Exists(device => device != output &&
                string.Equals(device.Name, output.Name, StringComparison.CurrentCultureIgnoreCase))))
            return output.Detail;
        return output.Name;
    }

    private static int Wrap(int index, int count) { return (index % count + count) % count; }

    private static double Ease(double elapsed, int duration)
    {
        double remaining = 1 - Math.Max(0, Math.Min(1, elapsed / (double)duration));
        return 1 - remaining * remaining * remaining;
    }

    private double RowPosition(double now, out double velocity)
    {
        velocity = 0;
        if (!animate) return targetRow;

        // Keep the current velocity when the wheel changes the destination mid-scroll.
        double elapsed = Math.Max(0, now - rowStarted) / 1000;
        double displacement = fromRow - targetRow;
        double momentum = fromVelocity + ScrollResponse * displacement;
        double decay = Math.Exp(-ScrollResponse * elapsed);
        double offset = (displacement + momentum * elapsed) * decay;
        velocity = (fromVelocity - ScrollResponse * momentum * elapsed) * decay;
        return Math.Abs(offset) < .0005 && Math.Abs(velocity) < .01 ? targetRow : targetRow + offset;
    }

    private double Presence(double now)
    {
        double target = selecting ? 1 : 0;
        return animate ? fromPresence + (target - fromPresence) *
            Ease(now - presenceStarted, selecting ? OpenDuration : CloseDuration) : target;
    }

    private async void AnimateFrames()
    {
        if (framesRunning) return;
        framesRunning = true;
        try
        {
            using (var timer = BatteryPanel.CreateAnimationTimer())
            {
                while (Visible && !IsDisposed && animate)
                {
                    int refresh = refreshRate;
                    if (timer.IsInvalid || !await Task.Run(() => BatteryPanel.WaitForAnimationFrame(timer, refresh)))
                        await Task.Delay(Math.Max(1, 1000 / refresh));
                    if (Visible && !IsDisposed) RenderFrame(clock.Elapsed.TotalMilliseconds);
                }
            }
        }
        finally { framesRunning = false; }
    }

    private void RenderFrame(double now)
    {
        double presence = Presence(now);
        if (!selecting && presence <= 0)
        {
            Hide();
            return;
        }
        if (Math.Abs(Opacity - presence) >= 1 / 255.0 || presence == 1 && Opacity < 1)
            Opacity = presence;
        double velocity;
        double position = RowPosition(now, out velocity);
        bool moving = position != targetRow;
        if (rowsNeedPaint || moving)
            InvalidateBand(RowsTop, RowsBottom);
        rowsNeedPaint = moving;
        if (playingName != null) InvalidateBand(FooterTop, FooterTop + FooterHeight);
    }

    private void InvalidateBand(int top, int bottom)
    {
        int inset = (int)(12 * scale);
        Invalidate(Rectangle.FromLTRB(inset, (int)(top * scale), Width - inset, (int)Math.Ceiling(bottom * scale)));
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        if (scale <= 0) return;
        Graphics graphics = args.Graphics;
        graphics.ScaleTransform(scale, scale);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        if (args.ClipRectangle.Top < RowsTop * scale ||
            args.ClipRectangle.Bottom > (FooterTop + FooterHeight + 1) * scale)
        {
            StrokeRound(graphics, new RectangleF(.5F, .5F, panelWidth - 1, Height / scale - 1), 13, BatteryPanel.Line);
            DrawText(graphics, Text, titleFont, BatteryPanel.TextColor, new RectangleF(16, 10, panelWidth - 147, 27));
            PaintShortcut(graphics);
        }
        double now = clock.Elapsed.TotalMilliseconds;
        if (args.ClipRectangle.Top < RowsBottom * scale && args.ClipRectangle.Bottom > RowsTop * scale)
        {
            double velocity;
            PaintRows(graphics, RowPosition(now, out velocity));
        }
        if (args.ClipRectangle.Bottom > FooterTop * scale) PaintPlaying(graphics, now);
    }

    private void PaintShortcut(Graphics graphics)
    {
        float x = panelWidth - 119;
        PaintKey(graphics, "Alt", x, 27);
        DrawText(graphics, "+", shortcutFont, Muted, new RectangleF(x + 31, 13, 9, 21));
        PaintKey(graphics, "Shift", x + 42, 33);
        DrawText(graphics, "+", shortcutFont, Muted, new RectangleF(x + 79, 13, 9, 21));
        StrokeRound(graphics, new RectangleF(x + 92, 15, 11, 17), 5.5F, Muted, 1.2F);
        using (var wheel = new SolidBrush(BatteryPanel.Accent))
            FillRound(graphics, new RectangleF(x + 96.5F, 18, 2, 4.5F), 1, wheel);
    }

    private void PaintKey(Graphics graphics, string text, float x, int width)
    {
        StrokeRound(graphics, new RectangleF(x, 13, width, 21), 5, BatteryPanel.Line);
        DrawText(graphics, text, shortcutFont, BatteryPanel.TextColor,
            new RectangleF(x + 1, 13, width - 2, 21), StringAlignment.Center);
    }

    private void PaintRows(Graphics graphics, double position)
    {
        int baseRow = (int)Math.Floor(position);
        Color accent = AccentAt(position, baseRow);
        var lens = new RectangleF(16, CenterY - CardHeight / 2F, panelWidth - 32, CardHeight);
        Color fillColor = Blend(BatteryPanel.Card, accent, .16F);
        Color borderColor = Blend(BatteryPanel.Line, accent, .40F);
        using (var fill = new SolidBrush(fillColor)) FillRound(graphics, lens, 12, fill);
        StrokeRound(graphics, lens, 12, borderColor);
        if (devices.Count == 0)
        {
            DrawText(graphics, "No audio outputs available", detailFont, Muted, lens, StringAlignment.Center);
            return;
        }
        var saved = graphics.Save();
        graphics.SetClip(new RectangleF(0, RowsTop, panelWidth, RowsBottom - RowsTop), CombineMode.Intersect);
        for (int row = baseRow - 1; row <= baseRow + 2; row++)
        {
            if (devices.Count == 1 && row != 0) continue;
            float offset = (float)(row - position);
            float distance = Math.Abs(offset);
            float emphasis = 1 - SmoothStep(0F, 1F, distance);
            float opacity = 1 - SmoothStep(.12F, 1.52F, distance);
            // With two devices the upper row fades sooner so the same neighbor isn't repeated at rest.
            if (devices.Count == 2 && offset < 0) opacity *= 1 - SmoothStep(.60F, .98F, distance);
            if (opacity < .004F) continue;
            PaintRow(graphics, devices[Wrap(row, devices.Count)], CenterY + offset * RowSpacing, emphasis, opacity);
        }
        PaintFade(graphics, new RectangleF(0, RowsTop, panelWidth, 34), true);
        PaintFade(graphics, new RectangleF(0, RowsBottom - 34, panelWidth, 34), false);
        graphics.Restore(saved);
    }

    private Color AccentAt(double position, int baseRow)
    {
        if (devices.Count == 0) return BatteryPanel.Accent;
        Color from = DeviceAccent(Wrap(baseRow, devices.Count));
        Color to = DeviceAccent(Wrap(baseRow + 1, devices.Count));
        return Blend(from, to, SmoothStep(0, 1, (float)(position - baseRow)));
    }

    private Color DeviceAccent(int index)
    {
        Color accent = BatteryPanel.DeviceAccent(index);
        if (index > 0 && index == devices.Count - 1 && accent == BatteryPanel.DeviceAccent(0))
            return BatteryPanel.DeviceAccent(1);
        return accent;
    }

    private static float SmoothStep(float from, float to, float value)
    {
        float progress = Math.Max(0, Math.Min(1, (value - from) / (to - from)));
        return progress * progress * (3 - 2 * progress);
    }

    private static Color Blend(Color from, Color to, float progress)
    {
        return Color.FromArgb(
            (int)Math.Round(from.R + (to.R - from.R) * progress),
            (int)Math.Round(from.G + (to.G - from.G) * progress),
            (int)Math.Round(from.B + (to.B - from.B) * progress));
    }

    private void PaintRow(Graphics graphics, AudioOutput output, float y, float emphasis, float opacity)
    {
        const float IconX = 28, TextX = 56;
        Color foreground = Color.FromArgb((int)(opacity * 255), Blend(Muted, BatteryPanel.TextColor, emphasis));
        PaintDeviceIcon(graphics, output.Icon, IconX, y - 9, foreground);
        float textWidth = panelWidth - TextX - 26;
        bool useAdapterName = output.Icon == AudioOutputIcon.Earbuds && output.Detail != null;
        string name = useAdapterName ? output.Detail : output.Name;
        string subtitle = useAdapterName ? output.Name : output.Detail;
        float nameY = y - 10 - (subtitle != null ? 7 * emphasis : 0);
        DrawText(graphics, name, nameFont, foreground, new RectangleF(TextX, nameY, textWidth, 20));
        if (subtitle != null && emphasis > 0)
            DrawText(graphics, subtitle, detailFont, Color.FromArgb((int)(emphasis * opacity * 255), Muted),
                new RectangleF(TextX, y + 3, textWidth, 15));
    }

    private static void PaintDeviceIcon(Graphics graphics, AudioOutputIcon icon, float x, float y, Color color)
    {
        var saved = graphics.Save();
        graphics.TranslateTransform(x, y);
        graphics.ScaleTransform(.75F, .75F);
        using (var pen = new Pen(color, 1.65F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            switch (icon)
            {
                case AudioOutputIcon.Display:
                    graphics.DrawRectangle(pen, 3, 5, 18, 11);
                    graphics.DrawLine(pen, 12, 16, 12, 20);
                    graphics.DrawLine(pen, 8, 20, 16, 20);
                    break;
                case AudioOutputIcon.Earbuds:
                    graphics.DrawArc(pen, 3, 2, 7, 7, 0, 270);
                    graphics.DrawArc(pen, 14, 6, 7, 7, 180, 270);
                    graphics.DrawLine(pen, 10, 5, 10, 16);
                    graphics.DrawLine(pen, 14, 9, 14, 20);
                    break;
                case AudioOutputIcon.Headphones:
                    graphics.DrawArc(pen, 4, 4, 16, 16, 180, 180);
                    graphics.DrawRectangle(pen, 4, 12, 4, 7);
                    graphics.DrawRectangle(pen, 16, 12, 4, 7);
                    break;
                default:
                    graphics.DrawPolygon(pen, new[] { new Point(3, 9), new Point(7, 9), new Point(12, 5),
                        new Point(12, 19), new Point(7, 15), new Point(3, 15) });
                    graphics.DrawArc(pen, 8, 7, 10, 10, -45, 90);
                    graphics.DrawArc(pen, 6, 3, 17, 18, -45, 90);
                    break;
            }
        }
        graphics.Restore(saved);
    }

    private static void PaintFade(Graphics graphics, RectangleF bounds, bool top)
    {
        Color background = BatteryPanel.Background;
        Color transparent = Color.FromArgb(0, background);
        using (var gradient = new LinearGradientBrush(bounds, top ? background : transparent,
            top ? transparent : background, LinearGradientMode.Vertical))
            graphics.FillRectangle(gradient, bounds);
    }

    private void PaintPlaying(Graphics graphics, double now)
    {
        if (playingName == null) return;
        string label = "Playing on " + playingName;
        const float IconWidth = 13, Gap = 8;
        float textWidth = Math.Min(panelWidth - 32 - IconWidth - Gap,
            (float)Math.Ceiling(graphics.MeasureString(label, detailFont).Width));
        float left = (panelWidth - textWidth - IconWidth - Gap) / 2;
        double time = now / 1000;
        using (var brush = new SolidBrush(BatteryPanel.Accent))
        {
            for (int bar = 0; bar < 3; bar++)
            {
                float height = animate ? (float)(10 + 3 * Math.Sin(time * 6.2 + bar * 1.55) +
                    1.5 * Math.Sin(time * 3.7 - bar * 2.2)) : (bar == 1 ? 13 : 9);
                FillRound(graphics, new RectangleF(left + 5 * bar, FooterTop + 17 - height, 3, height), 1.5F, brush);
            }
        }
        DrawText(graphics, label, detailFont, Muted, new RectangleF(left + IconWidth + Gap, FooterTop, textWidth, FooterHeight));
    }

    private void DrawText(Graphics graphics, string text, Font font, Color color, RectangleF bounds,
        StringAlignment alignment = StringAlignment.Near)
    {
        textFormat.Alignment = alignment;
        using (var brush = new SolidBrush(color)) graphics.DrawString(text, font, brush, bounds, textFormat);
    }

    private static void FillRound(Graphics graphics, RectangleF bounds, float radius, Brush brush)
    {
        using (var path = BatteryPanel.RoundedPath(bounds, radius)) graphics.FillPath(brush, path);
    }

    private static void StrokeRound(Graphics graphics, RectangleF bounds, float radius, Color color, float width = 1)
    {
        using (var path = BatteryPanel.RoundedPath(bounds, radius))
        using (var pen = new Pen(color, width))
            graphics.DrawPath(pen, path);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            titleFont.Dispose();
            nameFont.Dispose();
            detailFont.Dispose();
            shortcutFont.Dispose();
            textFormat.Dispose();
        }
        base.Dispose(disposing);
    }
}
