using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Mixer;

/// <summary>Rotary control: drag up/down, scroll, arrow keys; double-click resets to 0.</summary>
public sealed class Knob : FrameworkElement
{
    static DependencyProperty Reg<T>(string n, T d, FrameworkPropertyMetadataOptions o = FrameworkPropertyMetadataOptions.AffectsRender) =>
        DependencyProperty.Register(n, typeof(T), typeof(Knob), new FrameworkPropertyMetadata(d, o));
    public static readonly DependencyProperty ValueProperty = Reg("Value", 0.0,
        FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault);
    public static readonly DependencyProperty MinProperty = Reg("Min", 0.0), MaxProperty = Reg("Max", 10.0), LabelProperty = Reg("Label", "");
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Min { get => (double)GetValue(MinProperty); set => SetValue(MinProperty, value); }
    public double Max { get => (double)GetValue(MaxProperty); set => SetValue(MaxProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

    static Brush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
    static readonly Brush Body = B(0x2E, 0x34, 0x3B), Track = B(0x44, 0x4C, 0x55), On = B(0x5C, 0xC8, 0xB0), Text = B(0xA9, 0xB3, 0xBD), Hi = B(0xF1, 0xF4, 0xF6);
    static readonly Typeface Face = new("Segoe UI");
    double startY, startV;

    public Knob() { Width = 44; Height = 58; Focusable = true; Cursor = Cursors.SizeNS; FocusVisualStyle = null; }

    void To(double v)
    {
        v = Math.Round(Math.Clamp(v, Min, Max), 2);
        if (Math.Abs(v) < (Max - Min) * 0.012) v = 0; // easy to land back on "off"
        SetCurrentValue(ValueProperty, v);
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount == 2) { To(0); return; }
        startY = e.GetPosition(this).Y; startV = Value; CaptureMouse();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    { if (IsMouseCaptured) To(startV + (startY - e.GetPosition(this).Y) / 130 * (Max - Min)); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
    protected override void OnMouseWheel(MouseWheelEventArgs e) { To(Value + Math.Sign(e.Delta) * (Max - Min) / 40); e.Handled = true; }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        int d = e.Key is Key.Up or Key.Right ? 1 : e.Key is Key.Down or Key.Left ? -1 : 0;
        if (d != 0) { To(Value + d * (Max - Min) / 40); e.Handled = true; }
    }
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();
    protected override void OnMouseEnter(MouseEventArgs e) => InvalidateVisual();
    protected override void OnMouseLeave(MouseEventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var c = new Point(ActualWidth / 2, 21);
        double Angle(double v) => -135 + 270 * (v - Min) / (Max - Min);
        Point P(double deg, double r) => new(c.X + r * Math.Sin(deg * Math.PI / 180), c.Y - r * Math.Cos(deg * Math.PI / 180));
        void Arc(double a, double b, Brush br)
        {
            if (a > b) (a, b) = (b, a);
            if (b - a < 0.5) return;
            var g = new StreamGeometry();
            using (var x = g.Open()) { x.BeginFigure(P(a, 18), false, false); x.ArcTo(P(b, 18), new Size(18, 18), 0, b - a > 180, SweepDirection.Clockwise, true, false); }
            dc.DrawGeometry(null, new Pen(br, 3), g);
        }
        Arc(-135, 135, Track); Arc(Angle(0), Angle(Value), On);
        dc.DrawEllipse(Body, IsKeyboardFocused ? new Pen(Hi, 1) : null, c, 13, 13);
        dc.DrawLine(new Pen(Hi, 2), P(Angle(Value), 5), P(Angle(Value), 11));
        string s = IsMouseOver || IsMouseCaptured ? Value.ToString(Min < -1 ? "+0.0;-0.0;0" : "0.0#;-0.0#;0", CultureInfo.InvariantCulture) : Label;
        var ft = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 11, Text, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(ft, new Point(c.X - ft.Width / 2, 41));
    }
}

/// <summary>Stereo peak meter on the same dB scale as the fader next to it.</summary>
public sealed class Meter : FrameworkElement
{
    public bool Horizontal { get; set; }
    double l = -60, r = -60, holdL = -60, holdR = -60;
    static readonly Brush Back = new SolidColorBrush(Color.FromRgb(0x14, 0x17, 0x1A)), HoldBrush = new SolidColorBrush(Color.FromRgb(0xE4, 0xE8, 0xEB));
    static readonly LinearGradientBrush Fill = new(new GradientStopCollection {
        new(Color.FromRgb(0x2F, 0x8F, 0x7C), 0), new(Color.FromRgb(0x5C, 0xC8, 0xB0), 0.62),
        new(Color.FromRgb(0xE6, 0xC2, 0x4F), 0.76), new(Color.FromRgb(0xE8, 0x5D, 0x4A), 0.86) }, new Point(0, 1), new Point(0, 0));

    public void Update((float L, float R) p, double dt)
    {
        Step(ref l, ref holdL, Db.FromLinear(p.L), dt); Step(ref r, ref holdR, Db.FromLinear(p.R), dt);
        InvalidateVisual();
    }
    static void Step(ref double v, ref double h, double now, double dt)
    { v = Math.Max(-60, Math.Max(now, v - 30 * dt)); h = Math.Max(v, h - 9 * dt); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = (ActualWidth - 2) / 2, H = ActualHeight;
        if (Horizontal) // draw upright, then turn it on its side
        {
            w = (ActualHeight - 2) / 2; H = ActualWidth;
            dc.PushTransform(new MatrixTransform(0, 1, -1, 0, H, 0));
        }
        double Y(double db) => H * (1 - Math.Clamp((db + 60) / 72, 0, 1));
        void Bar(double x, double v, double h)
        {
            dc.DrawRectangle(Back, null, new Rect(x, 0, w, H));
            dc.PushClip(new RectangleGeometry(new Rect(x, Y(v), w, H - Y(v))));
            dc.DrawRectangle(Fill, null, new Rect(x, 0, w, H));
            dc.Pop();
            if (h > -59) dc.DrawRectangle(HoldBrush, null, new Rect(x, Y(h), w, 1.5));
        }
        Bar(0, l, holdL); Bar(w + 2, r, holdR);
        if (Horizontal) dc.Pop();
    }
}
