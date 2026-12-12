using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ReelPlayer;

/// <summary>A thin seek/volume bar: click or drag anywhere on it.</summary>
public sealed class ThinSlider : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(ThinSlider),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(ThinSlider),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush TrackBrush { get; set; } = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)));

    /// <summary>Movies &amp; TV look: a 2 px grey track and a hollow ring for the handle.</summary>
    public bool HollowThumb { get; set; }

    static readonly Pen RingPen = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)), 2));
    static readonly Pen RingPenActive = FreezePen(new Pen(Brushes.White, 2));

    double Pad => HollowThumb ? 12 : 8;

    public ThinSlider()
    {
        Cursor = Cursors.Hand;
        Focusable = false;
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public Brush FillBrush { get; set; } = Freeze(new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)));

    public bool IsDragging { get; private set; }

    IReadOnlyList<double> _markers = Array.Empty<double>();

    /// <summary>Values to mark with a small gap in the track (chapter starts).</summary>
    public IReadOnlyList<double> Markers
    {
        get => _markers;
        set
        {
            _markers = value;
            InvalidateVisual();
        }
    }

    static readonly Brush GapBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xE0, 0x10, 0x10, 0x10)));

    /// <summary>(value, isFinal): raised while the user drags and once when they let go.</summary>
    public event Action<double, bool>? UserChanged;

    /// <summary>The value under the mouse, or null when the mouse leaves.</summary>
    public event Action<double?>? HoverChanged;

    static Brush Freeze(Brush b)
    {
        b.Freeze();
        return b;
    }

    static Pen FreezePen(Pen p)
    {
        p.Freeze();
        return p;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // whole area is clickable

        bool active = IsMouseOver || IsDragging;
        double thickness = HollowThumb ? (active ? 4 : 2) : (active ? 5 : 3);
        double cy = h / 2;
        double usable = Math.Max(0, w - 2 * Pad);
        double frac = Maximum > 0 ? Math.Clamp(Value / Maximum, 0, 1) : 0;

        dc.DrawRoundedRectangle(TrackBrush, null, new Rect(Pad, cy - thickness / 2, usable, thickness), thickness / 2, thickness / 2);
        if (frac > 0)
            dc.DrawRoundedRectangle(FillBrush, null, new Rect(Pad, cy - thickness / 2, usable * frac, thickness), thickness / 2, thickness / 2);

        if (Maximum > 0)
            foreach (var m in _markers)
            {
                double mf = m / Maximum;
                if (mf <= 0.002 || mf >= 0.998) continue;
                dc.DrawRectangle(GapBrush, null, new Rect(Pad + usable * mf - 1.5, cy - thickness / 2 - 0.5, 3, thickness + 1));
            }

        if (HollowThumb)
        {
            double ring = active ? 10 : 9;
            dc.DrawEllipse(Brushes.Black, active ? RingPenActive : RingPen, new Point(Pad + usable * frac, cy), ring, ring);
            return;
        }
        double r = active ? 8 : 6;
        dc.DrawEllipse(Brushes.White, null, new Point(Pad + usable * frac, cy), r, r);
    }

    double ValueAt(double x)
    {
        double usable = ActualWidth - 2 * Pad;
        if (usable <= 0 || Maximum <= 0) return 0;
        return Math.Clamp((x - Pad) / usable, 0, 1) * Maximum;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (Maximum <= 0) return;
        IsDragging = true;
        CaptureMouse();
        Value = ValueAt(e.GetPosition(this).X);
        UserChanged?.Invoke(Value, false);
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X;
        if (IsDragging)
        {
            Value = ValueAt(x);
            UserChanged?.Invoke(Value, false);
        }
        HoverChanged?.Invoke(ValueAt(x));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsDragging) return;
        e.Handled = true;
        IsDragging = false;
        Value = ValueAt(e.GetPosition(this).X);
        ReleaseMouseCapture();
        UserChanged?.Invoke(Value, true);
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!IsDragging) return;
        IsDragging = false;
        UserChanged?.Invoke(Value, true);
        InvalidateVisual();
    }

    protected override void OnMouseEnter(MouseEventArgs e) => InvalidateVisual();

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        InvalidateVisual();
        HoverChanged?.Invoke(null);
    }
}
