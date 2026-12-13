using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DraftWhiteboard.Controls;

/// <summary>极简取色器：上方是饱和度/明度方块，下方是色相条。拖动即实时生效。</summary>
public sealed class HsvPicker : FrameworkElement
{
    private const double PickerWidth = 216;
    private const double SvHeight = 140;
    private const double Gap = 12;
    private const double HueHeight = 18;

    private static readonly Brush WhiteGradient;
    private static readonly Brush BlackGradient;
    private static readonly Brush HueGradient;
    private static readonly Pen ThumbOuter;
    private static readonly Pen ThumbInner;

    private double _h, _s = 1, _v = 1;   // h: 0..360
    private int _drag;                   // 0 无，1 方块，2 色相条

    public event Action<Color>? ColorChanged;

    static HsvPicker()
    {
        var white = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), new Point(0, 0), new Point(1, 0));
        white.Freeze();
        WhiteGradient = white;

        var black = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, new Point(0, 0), new Point(0, 1));
        black.Freeze();
        BlackGradient = black;

        var hue = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (int i = 0; i <= 6; i++)
            hue.GradientStops.Add(new GradientStop(FromHsv(i * 60 % 360, 1, 1), i / 6.0));
        hue.Freeze();
        HueGradient = hue;

        ThumbOuter = new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)), 1);
        ThumbOuter.Freeze();
        ThumbInner = new Pen(Brushes.White, 2);
        ThumbInner.Freeze();
    }

    public HsvPicker()
    {
        Cursor = Cursors.Cross;
        Focusable = false;
    }

    public Color Color
    {
        get => FromHsv(_h, _s, _v);
        set
        {
            ToHsv(value, out _h, out _s, out _v);
            InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new Size(PickerWidth, SvHeight + Gap + HueHeight);

    protected override void OnRender(DrawingContext dc)
    {
        // 透明底：让间隙区域也能接收指针
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, PickerWidth, SvHeight + Gap + HueHeight));

        var sv = new Rect(0, 0, PickerWidth, SvHeight);
        dc.DrawRoundedRectangle(new SolidColorBrush(FromHsv(_h, 1, 1)), null, sv, 8, 8);
        dc.DrawRoundedRectangle(WhiteGradient, null, sv, 8, 8);
        dc.DrawRoundedRectangle(BlackGradient, null, sv, 8, 8);

        var c = new Point(_s * PickerWidth, (1 - _v) * SvHeight);
        dc.DrawEllipse(new SolidColorBrush(FromHsv(_h, _s, _v)), ThumbInner, c, 7, 7);
        dc.DrawEllipse(null, ThumbOuter, c, 8.5, 8.5);

        var hue = new Rect(0, SvHeight + Gap, PickerWidth, HueHeight);
        dc.DrawRoundedRectangle(HueGradient, null, hue, HueHeight / 2, HueHeight / 2);
        double hx = Math.Clamp(_h / 360.0 * PickerWidth, HueHeight / 2, PickerWidth - HueHeight / 2);
        var hc = new Point(hx, hue.Y + HueHeight / 2);
        dc.DrawEllipse(new SolidColorBrush(FromHsv(_h, 1, 1)), ThumbInner, hc, HueHeight / 2 - 1, HueHeight / 2 - 1);
        dc.DrawEllipse(null, ThumbOuter, hc, HueHeight / 2 + 0.5, HueHeight / 2 + 0.5);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton != MouseButton.Left) return;
        Point p = e.GetPosition(this);
        _drag = p.Y <= SvHeight + Gap / 2 ? 1 : 2;
        CaptureMouse();
        Update(p);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != 0) Update(e.GetPosition(this));
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_drag == 0) return;
        _drag = 0;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _drag = 0;
    }

    private void Update(Point p)
    {
        if (_drag == 1)
        {
            _s = Math.Clamp(p.X / PickerWidth, 0, 1);
            _v = 1 - Math.Clamp(p.Y / SvHeight, 0, 1);
        }
        else
        {
            _h = Math.Clamp(p.X / PickerWidth, 0, 1) * 360;
            if (_h >= 360) _h = 359.999;
        }
        InvalidateVisual();
        ColorChanged?.Invoke(Color);
    }

    public static Color FromHsv(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        double c = v * s;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = v - c;
        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return Color.FromRgb(ToByte(r + m), ToByte(g + m), ToByte(b + m));
    }

    private static byte ToByte(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);

    public static void ToHsv(Color color, out double h, out double s, out double v)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        if (d < 1e-9) h = 0;
        else if (max == r) h = 60 * (((g - b) / d % 6 + 6) % 6);
        else if (max == g) h = 60 * ((b - r) / d + 2);
        else h = 60 * ((r - g) / d + 4);
        s = max < 1e-9 ? 0 : d / max;
        v = max;
    }
}
