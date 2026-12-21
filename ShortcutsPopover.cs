using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class ShortcutsButton : Button
{
    private bool expanded, hovered;
    private float fill, rotation;

    internal ShortcutsButton()
    {
        AccessibleName = "Keyboard shortcuts";
        BackColor = BatteryPanel.Background;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
    }

    internal void SetExpanded(bool value)
    {
        if (expanded == value) return;
        expanded = value;
        AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
    }

    internal void SetMotion(float color, float angle)
    {
        if (fill == color && rotation == angle) return;
        fill = color;
        rotation = angle;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs args) { base.OnMouseEnter(args); hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs args) { base.OnMouseLeave(args); hovered = false; Invalidate(); }
    protected override void OnGotFocus(EventArgs args) { base.OnGotFocus(args); Invalidate(); }
    protected override void OnLostFocus(EventArgs args) { base.OnLostFocus(args); Invalidate(); }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Enter) return base.ProcessDialogKey(keyData);
        PerformClick();
        return true;
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        Graphics graphics = args.Graphics;
        graphics.Clear(BackColor);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        float inset = Width / 15F;
        var circle = new RectangleF(inset, inset, Width - inset * 2, Height - inset * 2);
        Color idleSurface = Focused && ShowFocusCues ? BatteryPanel.Line :
            hovered ? BatteryPanel.Card : BatteryPanel.Background;
        Color surface = ShortcutsPopover.Mix(idleSurface, BatteryPanel.Accent, fill);
        using (var brush = new SolidBrush(surface)) graphics.FillEllipse(brush, circle);
        var saved = graphics.Save();
        graphics.TranslateTransform(Width / 2F, Height / 2F);
        graphics.RotateTransform(360 * rotation);
        using (var font = new Font("Segoe UI Semibold", Width * .54F, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(ShortcutsPopover.Mix(BatteryPanel.TextColor, BatteryPanel.Background, fill)))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            graphics.DrawString("?", font, brush, new RectangleF(-Width / 2F, -Height / 2F, Width, Height), format);
        graphics.Restore(saved);
    }

    protected override AccessibleObject CreateAccessibilityInstance() { return new ShortcutButtonAccessibleObject(this); }

    private sealed class ShortcutButtonAccessibleObject : ControlAccessibleObject
    {
        private readonly ShortcutsButton button;
        internal ShortcutButtonAccessibleObject(ShortcutsButton button) : base(button) { this.button = button; }
        public override AccessibleRole Role { get { return AccessibleRole.PushButton; } }
        public override AccessibleStates State
        {
            get { return base.State | (button.expanded ? AccessibleStates.Expanded : AccessibleStates.Collapsed); }
        }
        public override string DefaultAction { get { return button.expanded ? "Close" : "Open"; } }
        public override void DoDefaultAction() { button.PerformClick(); }
    }
}

internal sealed class ShortcutsPopover : Control, IMessageFilter
{
    internal const int MinimumPanelHeight = 239;
    private const int PanelWidth = 328, PanelHeight = 174, RowHeight = 37, RowSpacing = 43;
    private const float MockScale = 2F / 3F;
    private const string Hint = "Hold the keys, then scroll";
    private static readonly string[][] Shortcuts = {
        new[] { "Volume", "Adjust Windows volume", "Shift" },
        new[] { "Brightness", "Adjust screen brightness", "Alt" },
        new[] { "Audio output", "Switch playback device", "Alt", "Shift" }
    };
    private static readonly Color PopSurface = Mix(BatteryPanel.Background, BatteryPanel.Card, .72F);
    private static readonly Color PopBorder = Mix(BatteryPanel.Line, BatteryPanel.Accent, .28F);
    private static readonly Color KeyFace = Mix(BatteryPanel.Card, BatteryPanel.Line, .25F);

    private readonly Control cards;
    private readonly ShortcutsButton button;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Font titleFont = new Font("Segoe UI Semibold", 16, GraphicsUnit.Pixel);
    private readonly Font nameFont = new Font("Segoe UI Semibold", 13, GraphicsUnit.Pixel);
    private readonly Font detailFont = new Font("Segoe UI", 10.5F, GraphicsUnit.Pixel);
    private readonly Font keyFont = new Font("Segoe UI Semibold", 11, GraphicsUnit.Pixel);
    private readonly StringFormat text = new StringFormat
    {
        LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
        Trimming = StringTrimming.EllipsisCharacter
    };
    private Bitmap cardImage, softCards;
    private RectangleF panel;
    private PointF origin;
    private float scale;
    private int refreshRate;
    private double started;
    private bool animate, running;
    private Motion from, frame;

    internal bool IsOpen { get; private set; }

    internal ShortcutsPopover(Control cards, ShortcutsButton button)
    {
        this.cards = cards;
        this.button = button;
        SetStyle(ControlStyles.Selectable | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint, true);
        BackColor = BatteryPanel.Background;
        Visible = false;
        Enabled = false;
        TabStop = false;
        AccessibleName = "Keyboard shortcuts";
        AccessibleRole = AccessibleRole.Dialog;
        AccessibleDescription = Hint + ". Volume, Shift and Scroll. Brightness, Alt and Scroll. Audio output, Alt, Shift and Scroll.";
    }

    internal void Arrange(Size client, float uiScale, int refresh)
    {
        refreshRate = refresh;
        int inset = (int)Math.Round(5 * uiScale);
        int width = Math.Max(1, client.Width - inset * 2);
        scale = Math.Min(uiScale, Math.Min(width / (PanelWidth + 8F),
            Math.Max(1, client.Height - button.Bottom - inset) / (PanelHeight + 18F)));
        const float top = 9;
        panel = new RectangleF((width / scale - PanelWidth) / 2, top, PanelWidth, PanelHeight);
        origin = new PointF((button.Left + button.Width / 2F - inset) / scale, 0);
        int bottom = Math.Max(cards.Bottom, button.Bottom + (int)Math.Ceiling((panel.Bottom + 9) * scale));
        SetBounds(inset, button.Bottom, width, Math.Max(1, Math.Min(client.Height - inset, bottom) - button.Bottom));
        if (IsOpen || Visible)
        {
            CaptureCards();
            Invalidate();
        }
    }

    internal void SetOpen(bool open, bool returnFocus)
    {
        if (open == IsOpen) return;
        double now = clock.Elapsed.TotalMilliseconds;
        from = Sample(now);
        started = now;
        bool enabled;
        animate = SystemParametersInfo(0x1042, 0, out enabled, 0) ? enabled : SystemInformation.IsMenuAnimationEnabled;
        IsOpen = open;
        button.SetExpanded(open);
        if (open)
        {
            CaptureCards();
            BringToFront();
            Enabled = true;
            Show();
            Application.AddMessageFilter(this);
            Select();
            Focus();
        }
        else
        {
            Application.RemoveMessageFilter(this);
            if (returnFocus)
            {
                button.Select();
                button.Focus();
            }
            else if (Focused)
            {
                Form owner = FindForm();
                if (owner != null) owner.ActiveControl = null;
            }
            Enabled = false;
        }
        SetFrame(now);
        if (animate) AnimateFrames();
    }

    internal void Reset()
    {
        Application.RemoveMessageFilter(this);
        IsOpen = false;
        animate = false;
        from = frame = new Motion();
        button.SetExpanded(false);
        button.SetMotion(0, 0);
        Enabled = false;
        Hide();
        ReleaseCards();
    }

    public bool PreFilterMessage(ref Message message)
    {
        const int LeftDown = 0x201, RightDown = 0x204, MiddleDown = 0x207, ExtraDown = 0x20B;
        if (!IsOpen || (message.Msg != LeftDown && message.Msg != RightDown &&
            message.Msg != MiddleDown && message.Msg != ExtraDown)) return false;
        Control target = FromChildHandle(message.HWnd);
        if (target == button) return false;
        if (target == this)
        {
            Point point = PointToClient(Cursor.Position);
            float size = .5F + frame.PopScale * .5F;
            float offset = -14 * MockScale * (1 - frame.PopScale);
            var visible = new RectangleF(origin.X + (panel.X - origin.X) * size,
                (panel.Y + offset - 7) * size, panel.Width * size, (panel.Height + 7) * size);
            if (visible.Contains(point.X / scale, point.Y / scale)) return false;
        }
        SetOpen(false, false);
        return target == this;
    }

    private void CaptureCards()
    {
        ReleaseCards();
        if (cards.Width == 0 || cards.Height == 0) return;
        cardImage = new Bitmap(cards.Width, cards.Height, PixelFormat.Format32bppPArgb);
        cards.DrawToBitmap(cardImage, new Rectangle(Point.Empty, cards.Size));
        if (!animate) return;
        // Cache the softened view so frames only composite two images.
        int shrink = Math.Max(2, (int)Math.Round(scale * 2));
        softCards = new Bitmap(Math.Max(1, cards.Width / shrink), Math.Max(1, cards.Height / shrink),
            PixelFormat.Format32bppPArgb);
        using (Graphics graphics = Graphics.FromImage(softCards))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            graphics.DrawImage(cardImage, 0, 0, softCards.Width, softCards.Height);
        }
    }

    private void ReleaseCards()
    {
        if (cardImage != null) cardImage.Dispose();
        if (softCards != null) softCards.Dispose();
        cardImage = softCards = null;
    }

    private async void AnimateFrames()
    {
        if (running) return;
        running = true;
        try
        {
            using (var timer = BatteryPanel.CreateAnimationTimer())
            {
                while (Visible && !IsDisposed && animate)
                {
                    int refresh = Math.Max(60, refreshRate);
                    if (timer.IsInvalid || !await Task.Run(() => BatteryPanel.WaitForAnimationFrame(timer, refresh)))
                        await Task.Delay(Math.Max(1, 1000 / refresh));
                    if (Visible && !IsDisposed) SetFrame(clock.Elapsed.TotalMilliseconds);
                }
            }
        }
        finally { running = false; }
    }

    private void SetFrame(double now)
    {
        frame = Sample(now);
        button.SetMotion(frame.ButtonFill, frame.ButtonRotate);
        if (!IsOpen && (!animate || now - started >= 550))
        {
            Hide();
            ReleaseCards();
        }
        else if (IsOpen && animate && now - started > 820)
        {
            for (int i = 0; i < Shortcuts.Length; i++)
            {
                float x = panel.Right - 66, y = panel.Top + 44 + i * RowSpacing;
                Invalidate(Rectangle.FromLTRB((int)(x * scale), (int)(y * scale),
                    (int)Math.Ceiling((x + 12) * scale), (int)Math.Ceiling((y + 17) * scale)));
            }
        }
        else Invalidate();
    }

    private Motion Sample(double now)
    {
        if (!animate) return new Motion(IsOpen ? 1 : 0);
        double time = now - started;
        float goal = IsOpen ? 1 : 0;
        var value = new Motion
        {
            PopAlpha = Tween(from.PopAlpha, goal, time, 220, Ease),
            PopScale = Tween(from.PopScale, goal, time, 550, Spring),
            ButtonFill = Tween(from.ButtonFill, goal, time, 350, Ease),
            ButtonRotate = Tween(from.ButtonRotate, goal, time, 500, Spring),
            CardDim = Tween(from.CardDim, goal, time, 450, Ease),
            CardScale = Tween(from.CardScale, goal, time, 550, EaseOut)
        };
        value.First = RowMotion(from.First, goal, time - (IsOpen ? 160 : 0));
        value.Second = RowMotion(from.Second, goal, time - (IsOpen ? 240 : 0));
        value.Third = RowMotion(from.Third, goal, time - (IsOpen ? 320 : 0));
        if (IsOpen && time >= 600)
        {
            double cycle = (time - 600) % 1500 / 1500;
            if (cycle < .60)
            {
                float roll = Wheel.At(cycle / .60);
                value.WheelOffset = 7 * MockScale * roll;
                value.WheelAlpha = 1 - roll;
            }
            else
            {
                float roll = Wheel.At((cycle - .61) / .39);
                value.WheelOffset = -MockScale * (1 - roll);
                value.WheelAlpha = roll;
            }
        }
        else
        {
            value.WheelOffset = Tween(from.WheelOffset, 0, time, 150, Ease);
            value.WheelAlpha = Tween(from.WheelAlpha, 1, time, 150, Ease);
        }
        return value;
    }

    private static PointF RowMotion(PointF previous, float goal, double time)
    {
        return new PointF(Tween(previous.X, goal, time, 300, Ease), Tween(previous.Y, goal, time, 500, EaseOut));
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        Graphics graphics = args.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        PaintCards(graphics);
        if (frame.PopAlpha <= 0) return;
        graphics.ScaleTransform(scale, scale);
        graphics.TranslateTransform(origin.X, origin.Y);
        float size = .5F + frame.PopScale * .5F;
        graphics.ScaleTransform(size, size);
        graphics.TranslateTransform(-origin.X, -origin.Y - 14 * MockScale * (1 - frame.PopScale));

        for (int i = 4; i > 0; i--)
        {
            var shadow = panel;
            shadow.Inflate(i * 1.2F, i * 1.2F);
            shadow.Offset(0, 2);
            Shape(graphics, shadow, 15, Color.FromArgb(28, Color.Black), Color.Empty, frame.PopAlpha);
        }
        Shape(graphics, panel, 13, PopSurface, PopBorder, frame.PopAlpha);
        PaintArrow(graphics);
        DrawText(graphics, "Shortcuts", titleFont, BatteryPanel.TextColor,
            new RectangleF(panel.Left + 13, panel.Top + 9, 108, 20), frame.PopAlpha);
        DrawText(graphics, Hint, detailFont, BatteryPanel.Muted,
            new RectangleF(panel.Left + 124, panel.Top + 9, PanelWidth - 137, 20), frame.PopAlpha, StringAlignment.Far);
        PaintRow(graphics, 0, frame.First);
        PaintRow(graphics, 1, frame.Second);
        PaintRow(graphics, 2, frame.Third);
    }

    private void PaintCards(Graphics graphics)
    {
        if (cardImage == null) return;
        var bounds = new RectangleF(cards.Left - Left, cards.Top - Top, cards.Width, cards.Height);
        float size = 1 - .015F * frame.CardScale;
        bounds.Inflate(-bounds.Width * (1 - size) / 2, -bounds.Height * (1 - size) / 2);
        float opacity = 1 - .65F * frame.CardDim;
        float blur = softCards == null ? 0 : frame.CardDim;
        graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
        float softOpacity = opacity * blur;
        DrawImage(graphics, cardImage, bounds, softOpacity < 1 ? (opacity - softOpacity) / (1 - softOpacity) : 0);
        if (blur > 0) DrawImage(graphics, softCards, bounds, softOpacity);
    }

    private static void DrawImage(Graphics graphics, Bitmap image, RectangleF bounds, float opacity)
    {
        if (opacity <= 0) return;
        if (opacity >= 1)
        {
            graphics.DrawImage(image, bounds);
            return;
        }
        using (var attributes = new ImageAttributes())
        {
            attributes.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
            var corners = new[] { bounds.Location, new PointF(bounds.Right, bounds.Top), new PointF(bounds.Left, bounds.Bottom) };
            graphics.DrawImage(image, corners, new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel, attributes);
        }
    }

    private void PaintArrow(Graphics graphics)
    {
        float x = origin.X, y = panel.Top;
        var points = new[] { new PointF(x - 7, y + .5F), new PointF(x, y - 7), new PointF(x + 7, y + .5F) };
        using (var brush = new SolidBrush(Alpha(PopSurface, frame.PopAlpha))) graphics.FillPolygon(brush, points);
        using (var pen = new Pen(Alpha(PopBorder, frame.PopAlpha)) { LineJoin = LineJoin.Round })
            graphics.DrawLines(pen, points);
    }

    private void PaintRow(Graphics graphics, int index, PointF motion)
    {
        float opacity = motion.X * frame.PopAlpha;
        if (opacity <= 0) return;
        float y = panel.Top + 35 + index * RowSpacing + 14 * MockScale * (1 - motion.Y);
        var row = new RectangleF(panel.Left + 11, y, PanelWidth - 22, RowHeight);
        Shape(graphics, row, 9, BatteryPanel.Card, BatteryPanel.Line, opacity);
        string[] shortcut = Shortcuts[index];
        float keysRight = row.Right - 9;
        float keyX = keysRight - 52;
        var key = new RectangleF(keyX, y + 7, 52, 23);
        PaintKey(graphics, key, "Scroll", opacity, true);
        for (int i = shortcut.Length - 1; i >= 2; i--)
        {
            keyX -= 14;
            DrawText(graphics, "+", detailFont, BatteryPanel.Muted, new RectangleF(keyX, y + 7, 14, 23),
                opacity, StringAlignment.Center);
            float width = shortcut[i] == "Alt" ? 27 : 33;
            keyX -= width;
            PaintKey(graphics, new RectangleF(keyX, y + 7, width, 23), shortcut[i], opacity, false);
        }
        float labelX = row.Left + 10, labelWidth = keyX - labelX - 7;
        DrawText(graphics, shortcut[0], nameFont, BatteryPanel.TextColor,
            new RectangleF(labelX, y + 3, labelWidth, 16), opacity);
        DrawText(graphics, shortcut[1], detailFont, BatteryPanel.Muted,
            new RectangleF(labelX, y + 19, labelWidth, 13), opacity);
    }

    private void PaintKey(Graphics graphics, RectangleF key, string label, float opacity, bool mouse)
    {
        Shape(graphics, key, 5, BatteryPanel.Line, BatteryPanel.Line, opacity);
        var cap = new RectangleF(key.X, key.Y, key.Width, key.Height - 2);
        Shape(graphics, cap, 5, KeyFace, BatteryPanel.Line, opacity);
        if (mouse)
        {
            var shell = new RectangleF(key.X + 6, key.Y + 4, 8, 13);
            Shape(graphics, shell, 4, Color.Empty, BatteryPanel.Muted, opacity);
            using (var brush = new SolidBrush(Alpha(BatteryPanel.Accent, opacity * frame.WheelAlpha)))
            using (var dot = BatteryPanel.RoundedPath(new RectangleF(shell.X + 3.2F, shell.Y + 2.3F +
                frame.WheelOffset, 1.6F, 3.2F), .8F))
                graphics.FillPath(brush, dot);
            cap.X += 13;
            cap.Width -= 13;
        }
        DrawText(graphics, label, keyFont, BatteryPanel.TextColor, cap, opacity, StringAlignment.Center);
    }

    private void DrawText(Graphics graphics, string label, Font font, Color color, RectangleF bounds,
        float opacity, StringAlignment alignment = StringAlignment.Near)
    {
        text.Alignment = alignment;
        using (var brush = new SolidBrush(Alpha(color, opacity))) graphics.DrawString(label, font, brush, bounds, text);
    }

    private static void Shape(Graphics graphics, RectangleF bounds, float radius, Color fill, Color border, float opacity)
    {
        using (var path = BatteryPanel.RoundedPath(bounds, radius))
        {
            if (!fill.IsEmpty)
                using (var brush = new SolidBrush(Alpha(fill, opacity))) graphics.FillPath(brush, path);
            if (!border.IsEmpty)
                using (var pen = new Pen(Alpha(border, opacity))) graphics.DrawPath(pen, path);
        }
    }

    private static Color Alpha(Color color, float opacity) { return Color.FromArgb((int)Math.Round(color.A * opacity), color); }

    internal static Color Mix(Color from, Color to, float amount)
    {
        return Color.FromArgb((int)(from.R + (to.R - from.R) * amount),
            (int)(from.G + (to.G - from.G) * amount), (int)(from.B + (to.B - from.B) * amount));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.RemoveMessageFilter(this);
            ReleaseCards();
            titleFont.Dispose();
            nameFont.Dispose();
            detailFont.Dispose();
            keyFont.Dispose();
            text.Dispose();
        }
        base.Dispose(disposing);
    }

    private static readonly Curve Ease = new Curve(.25, .1, .25, 1);
    private static readonly Curve EaseOut = new Curve(.22, 1, .36, 1);
    private static readonly Curve Spring = new Curve(.34, 1.56, .64, 1);
    private static readonly Curve Wheel = new Curve(.45, 0, .55, 1);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint parameter,
        [MarshalAs(UnmanagedType.Bool)] out bool enabled, uint flags);

    private static float Tween(float a, float b, double elapsed, int duration, Curve curve)
    {
        return a == b ? a : a + (b - a) * curve.At(elapsed / duration);
    }

    private struct Motion
    {
        internal float PopAlpha, PopScale, ButtonFill, ButtonRotate, CardDim, CardScale, WheelAlpha, WheelOffset;
        internal PointF First, Second, Third;

        internal Motion(float value)
        {
            PopAlpha = PopScale = ButtonFill = ButtonRotate = CardDim = CardScale = value;
            First = Second = Third = new PointF(value, value);
            WheelAlpha = 1;
            WheelOffset = 0;
        }
    }

    private struct Curve
    {
        private readonly double x1, y1, x2, y2;
        internal Curve(double x1, double y1, double x2, double y2)
        {
            this.x1 = x1; this.y1 = y1; this.x2 = x2; this.y2 = y2;
        }

        internal float At(double progress)
        {
            if (progress <= 0) return 0;
            if (progress >= 1) return 1;
            double low = 0, high = 1;
            for (int i = 0; i < 14; i++)
            {
                double t = (low + high) / 2;
                if (Bezier(x1, x2, t) < progress) low = t;
                else high = t;
            }
            return (float)Bezier(y1, y2, (low + high) / 2);
        }

        private static double Bezier(double a, double b, double t)
        {
            double inverse = 1 - t;
            return 3 * inverse * inverse * t * a + 3 * inverse * t * t * b + t * t * t;
        }
    }
}
