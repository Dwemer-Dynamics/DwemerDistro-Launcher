using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DwemerDistro.Launcher.Wpf.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using UserControl = System.Windows.Controls.UserControl;

namespace DwemerDistro.Launcher.Wpf.Views;

public partial class PloofyView : UserControl
{
    // The launcher renders in software, so effects repaint only the hovered card and only while
    // its rim is still easing toward the cursor; nothing ticks while the mouse is still.
    private readonly DispatcherTimer _ticker = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<PloofyRimAdorner> _rims = [];
    private PloofyRimAdorner? _hovered;

    public PloofyView()
    {
        InitializeComponent();
        _ticker.Tick += (_, _) =>
        {
            if (_hovered?.Step() != true)
            {
                _ticker.Stop();
            }
        };
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url })
        {
            new ProcessRunner().OpenExternalUrl(url);
        }
    }

    private void View_Loaded(object sender, RoutedEventArgs e)
    {
        if (_rims.Count > 0 || AdornerLayer.GetAdornerLayer(Page) is not { } layer)
        {
            return;
        }

        foreach (var card in PloofyRimAdorner.Cards(Page))
        {
            var rim = new PloofyRimAdorner(card, PloofyRimAdorner.Palette[_rims.Count % PloofyRimAdorner.Palette.Length]);
            layer.Add(rim);
            _rims.Add(rim);
        }
    }

    private void View_MouseMove(object sender, MouseEventArgs e)
    {
        var hovered = _rims.FirstOrDefault(rim => new Rect(rim.Card.RenderSize).Contains(e.GetPosition(rim.Card)));
        if (!ReferenceEquals(hovered, _hovered))
        {
            _hovered?.Clear();
            _hovered = hovered;
        }

        if (_hovered is null)
        {
            return;
        }

        _hovered.SetPointer(e.GetPosition(_hovered.Card), SystemParameters.ClientAreaAnimation);
        if (!_ticker.IsEnabled && _hovered.Step())
        {
            _ticker.Start();
        }
    }

    private void View_MouseLeave(object sender, MouseEventArgs e)
    {
        _hovered?.Clear();
        _hovered = null;
        _ticker.Stop();
    }

    private void View_Unloaded(object sender, RoutedEventArgs e) => _ticker.Stop();
}

/// <summary>The site's starfield, drawn once per size: scattered stars linked within 160px.</summary>
public sealed class PloofyConstellation : FrameworkElement
{
    private static readonly Brush StarBrush = Frozen(new SolidColorBrush(Color.FromArgb(173, 90, 211, 246)));
    private static readonly Pen[] LinkPens = Enumerable.Range(1, 8).Select(i =>
    {
        var pen = new Pen(Frozen(new SolidColorBrush(Color.FromArgb((byte)(i / 8.0 * 0.22 * 255), 38, 203, 238))), 0.65);
        pen.Freeze();
        return pen;
    }).ToArray();

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        var random = new Random(7);
        var stars = Enumerable.Range(0, width < 600 ? 25 : 54)
            .Select(_ => (X: random.NextDouble() * width, Y: random.NextDouble() * height, R: 0.7 + random.NextDouble() * 0.8)).ToArray();
        for (var i = 0; i < stars.Length; i++)
        {
            var connections = 0;
            for (var j = i + 1; j < stars.Length && connections < 4; j++)
            {
                var distance = Math.Sqrt(Math.Pow(stars[i].X - stars[j].X, 2) + Math.Pow(stars[i].Y - stars[j].Y, 2));
                if (distance < 160)
                {
                    dc.DrawLine(LinkPens[(int)((1 - distance / 160) * (LinkPens.Length - 1))], new Point(stars[i].X, stars[i].Y), new Point(stars[j].X, stars[j].Y));
                    connections++;
                }
            }

            dc.DrawEllipse(StarBrush, null, new Point(stars[i].X, stars[i].Y), stars[i].R, stars[i].R);
        }
    }

    internal static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// The site's panel rim for one card: a 100px cyan segment rides the border toward the cursor,
/// easing around corners, over a faint sheen. Cards opt in with Tag="fx".
/// </summary>
public sealed class PloofyRimAdorner : Adorner
{
    internal static readonly Color[] Palette = [Color.FromRgb(0, 229, 255), Color.FromRgb(50, 200, 255), Color.FromRgb(101, 179, 255), Color.FromRgb(32, 212, 238)];

    private readonly Color _color;
    private Size _size;
    private double _radius, _perimeter, _target;
    private double? _current;
    private Point[] _points = [];
    private double[] _lengths = [];
    private Point? _pointer;
    private bool _animate;

    public PloofyRimAdorner(System.Windows.Controls.Border card, Color color) : base(card)
    {
        Card = card;
        _color = color;
        IsHitTestVisible = false;
    }

    public System.Windows.Controls.Border Card { get; }

    internal static IEnumerable<System.Windows.Controls.Border> Cards(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.Border { Tag: "fx" } card)
            {
                yield return card;
            }

            foreach (var nested in Cards(child))
            {
                yield return nested;
            }
        }
    }

    public void SetPointer(Point pointer, bool animate)
    {
        _pointer = pointer;
        _animate = animate;
        MeasurePath();
        _target = PerimeterPosition(pointer);
        if (_current is null || !animate)
        {
            _current = _target;
        }
    }

    public void Clear()
    {
        _pointer = null;
        _current = null;
        InvalidateVisual();
    }

    // Eases one frame toward the cursor and repaints; returns whether more frames are needed.
    public bool Step()
    {
        if (_pointer is null || _current is not { } current)
        {
            return false;
        }

        var total = _perimeter;
        var delta = ((_target - current + total / 2) % total + total) % total - total / 2;
        var moving = _animate && Math.Abs(delta) > 0.15;
        _current = moving ? current + delta * 0.11 : _target;
        InvalidateVisual();
        return moving;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_pointer is not { } pointer || _current is not { } current || _perimeter <= 0)
        {
            return;
        }

        var sheen = new RadialGradientBrush(Color.FromArgb(14, _color.R, _color.G, _color.B), Color.FromArgb(0, _color.R, _color.G, _color.B))
        {
            MappingMode = BrushMappingMode.Absolute,
            Center = pointer,
            GradientOrigin = pointer,
            RadiusX = 260,
            RadiusY = 260
        };
        dc.DrawRoundedRectangle(sheen, null, new Rect(_size), _radius, _radius);

        var length = Math.Min(100, _perimeter * 0.4);
        var from = current - length / 2;
        var start = PointAt(from);
        var end = PointAt(from + length);
        var segment = new StreamGeometry();
        using (var context = segment.Open())
        {
            context.BeginFigure(start, false, false);
            for (var d = 2.0; d < length; d += 2)
            {
                context.LineTo(PointAt(from + d), true, true);
            }

            context.LineTo(end, true, true);
        }

        segment.Freeze();
        var gradient = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = start, EndPoint = end };
        foreach (var (offset, opacity) in new[] { (0.0, 0.0), (0.18, 0.2), (0.5, 0.88), (0.82, 0.2), (1.0, 0.0) })
        {
            gradient.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(opacity * 255), _color.R, _color.G, _color.B), offset));
        }

        // Wide faint strokes stand in for the site's 5px CSS blur under the crisp rim line.
        foreach (var (width, opacity) in new[] { (9.0, 0.14), (4.5, 0.24), (1.4, 0.85) })
        {
            dc.PushOpacity(opacity);
            dc.DrawGeometry(null, new Pen(gradient, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, segment);
            dc.Pop();
        }
    }

    // Flattens the card's rounded border once per size, clockwise from the end of the top-left corner, like the site's SVG path.
    private void MeasurePath()
    {
        var size = Card.RenderSize;
        if (_size == size && _points.Length > 0)
        {
            return;
        }

        double w = size.Width, h = size.Height;
        var r = Math.Clamp(Card.CornerRadius.TopLeft, 0, Math.Min(w, h) / 2);
        var arc = new Size(r, r);
        var figure = new PathFigure { StartPoint = new Point(r, 0), IsClosed = true };
        figure.Segments.Add(new LineSegment(new Point(w - r, 0), true));
        figure.Segments.Add(new ArcSegment(new Point(w, r), arc, 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new LineSegment(new Point(w, h - r), true));
        figure.Segments.Add(new ArcSegment(new Point(w - r, h), arc, 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new LineSegment(new Point(r, h), true));
        figure.Segments.Add(new ArcSegment(new Point(0, h - r), arc, 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new LineSegment(new Point(0, r), true));
        figure.Segments.Add(new ArcSegment(new Point(r, 0), arc, 0, false, SweepDirection.Clockwise, true));
        var flat = new PathGeometry([figure]).GetFlattenedPathGeometry(0.25, ToleranceType.Absolute).Figures[0];
        var points = new List<Point> { flat.StartPoint };
        foreach (var segment in flat.Segments)
        {
            if (segment is PolyLineSegment poly)
            {
                points.AddRange(poly.Points);
            }
            else if (segment is LineSegment line)
            {
                points.Add(line.Point);
            }
        }

        points.Add(points[0]);
        var lengths = new double[points.Count];
        for (var i = 1; i < points.Count; i++)
        {
            lengths[i] = lengths[i - 1] + (points[i] - points[i - 1]).Length;
        }

        _size = size;
        _radius = r;
        _points = points.ToArray();
        _lengths = lengths;
        _perimeter = lengths[^1];
        _current = null;
    }

    private Point PointAt(double distance)
    {
        distance = (distance % _perimeter + _perimeter) % _perimeter;
        var index = Array.BinarySearch(_lengths, distance);
        if (index >= 0)
        {
            return _points[index];
        }

        index = ~index;
        var span = _lengths[index] - _lengths[index - 1];
        var t = span <= 0 ? 0 : (distance - _lengths[index - 1]) / span;
        return _points[index - 1] + (_points[index] - _points[index - 1]) * t;
    }

    // Projects the ray from the card centre through the cursor onto the rounded perimeter (the site's perimeterPosition).
    private double PerimeterPosition(Point pointer)
    {
        double w = _size.Width, h = _size.Height, r = _radius;
        double dx = pointer.X - w / 2, dy = pointer.Y - h / 2;
        if (Math.Abs(dx) + Math.Abs(dy) < 0.1)
        {
            dx = 1;
            dy = -0.5;
        }

        var t = Math.Min(w / 2 / Math.Max(0.0001, Math.Abs(dx)), h / 2 / Math.Max(0.0001, Math.Abs(dy)));
        double x = w / 2 + dx * t, y = h / 2 + dy * t;
        if (r > 0 && (x < r || x > w - r) && (y < r || y > h - r))
        {
            double cx = dx > 0 ? w / 2 - r : -w / 2 + r, cy = dy > 0 ? h / 2 - r : -h / 2 + r;
            double a = dx * dx + dy * dy, b = -2 * (dx * cx + dy * cy), c = cx * cx + cy * cy - r * r;
            var hit = (-b + Math.Sqrt(Math.Max(0, b * b - 4 * a * c))) / (2 * a);
            x = w / 2 + dx * hit;
            y = h / 2 + dy * hit;
        }

        double top = w - 2 * r, side = h - 2 * r, quarter = Math.PI * r / 2;
        if (y <= 0.01) return Math.Clamp(x - r, 0, top);
        if (x >= w - 0.01) return top + quarter + Math.Clamp(y - r, 0, side);
        if (y >= h - 0.01) return top + 2 * quarter + side + Math.Clamp(w - r - x, 0, top);
        if (x <= 0.01) return 2 * top + 3 * quarter + side + Math.Clamp(h - r - y, 0, side);
        if (x > w - r && y < r) return top + r * (Math.Atan2(y - r, x - w + r) + Math.PI / 2);
        if (x > w - r && y > h - r) return top + quarter + side + r * Math.Atan2(y - h + r, x - w + r);
        if (x < r && y > h - r) return 2 * top + 2 * quarter + side + r * (Math.Atan2(y - h + r, x - r) - Math.PI / 2);
        var angle = Math.Atan2(y - r, x - r);
        if (angle < 0) angle += 2 * Math.PI;
        return 2 * top + 3 * quarter + 2 * side + r * (angle - Math.PI);
    }
}
