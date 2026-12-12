using System.Windows;
using System.Windows.Media;

namespace Zhulong.Desktop;

internal sealed class DockQuotaRing : FrameworkElement
{
    const double Thickness = 2, Inset = .5 + Thickness / 2;
    static readonly Pen Track = Stroke(75, 98, 98), Normal = Stroke(109, 220, 250),
        Critical = Stroke(255, 196, 107), Exhausted = Stroke(255, 145, 99),
        Previous = Stroke(192, 205, 203, dashed: true), Edge = Stroke(24, 36, 34, .65);
    static readonly Geometry Diamond = MakeDiamond();
    double? used, pace;
    bool stale;

    internal FrameworkElement Strip { get; }

    internal DockQuotaRing()
    {
        IsHitTestVisible = false;
        Strip = new QuotaStrip(this) { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        RenderOptions.SetEdgeMode(Strip, EdgeMode.Aliased);
    }

    internal void Set(double? used, double? pace, bool stale)
    {
        used = Percent(used);
        pace = used.HasValue ? Percent(pace) : null;
        stale &= used.HasValue;
        if (this.used == used && this.pace == pace && this.stale == stale) return;
        if (this.used != used || this.stale != stale)
        {
            Strip.Visibility = used.HasValue ? Visibility.Visible : Visibility.Collapsed;
            Strip.InvalidateVisual();
        }
        this.used = used;
        this.pace = pace;
        this.stale = stale;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        if (used is not { } value || RenderSize.Width < 10 || RenderSize.Height < RenderSize.Width) return;
        var track = new Rect(Inset, Inset, RenderSize.Width - 2 * Inset, RenderSize.Height - 2 * Inset);
        context.DrawRoundedRectangle(null, Track, track, track.Width / 2, track.Width / 2);
        if (value > 0)
        {
            var arc = new StreamGeometry();
            Point end;
            using (var path = arc.Open()) end = Trace(value, path);
            arc.Freeze();
            context.DrawGeometry(null, Progress(value), arc);
            context.DrawEllipse(Brushes.White, null, end - NormalAt(end) * .3, 1.3, 1.3);
        }
        if (pace is { } reference)
        {
            var point = Trace(reference, null);
            // 菱形长轴沿切线旋转，连同描边向内收，避免贴边时被工作区裁掉。
            var n = NormalAt(point);
            var marker = point - n * 1.5;
            context.PushTransform(new MatrixTransform(n.X, n.Y, -n.Y, n.X, marker.X, marker.Y));
            context.DrawGeometry(Brushes.NavajoWhite, Edge, Diamond);
            context.Pop();
        }
    }

    Vector NormalAt(Point point)
    {
        var x = RenderSize.Width / 2;
        var center = new Point(x, Math.Clamp(point.Y, x, RenderSize.Height - x));
        return (point - center) / (x - Inset);
    }

    // 从十二点顺时针，按弧长而非角度定位，进度和匀速参考共用同一条路径。
    Point Trace(double percent, StreamGeometryContext? path)
    {
        var center = RenderSize.Width / 2;
        var radius = center - Inset;
        var straight = RenderSize.Height - RenderSize.Width;
        var left = 2 * (Math.PI * radius + straight) * percent / 100;
        var point = new Point(center, Inset);
        path?.BeginFigure(point, false, false);
        Arc(center, -Math.PI / 2, Math.PI / 2);
        Line(1);
        Arc(center + straight, 0, Math.PI);
        Line(-1);
        Arc(center, Math.PI, Math.PI / 2);
        return point;

        void Arc(double y, double start, double sweep)
        {
            if (left <= 0) return;
            var angle = start + Math.Min(sweep, left / radius);
            point = new Point(center + radius * Math.Cos(angle), y + radius * Math.Sin(angle));
            path?.ArcTo(point, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, true);
            left -= sweep * radius;
        }

        void Line(int direction)
        {
            if (left <= 0) return;
            point.Y += direction * Math.Min(left, straight);
            path?.LineTo(point, true, true);
            left -= straight;
        }
    }

    Pen Progress(double value) => stale ? Previous : value >= 100 ? Exhausted : value >= 90 ? Critical : Normal;

    // 与环共用同一份读数。按设备像素对齐，避免缩放后细线变宽或发虚。
    sealed class QuotaStrip(DockQuotaRing ring) : FrameworkElement
    {
        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext context)
        {
            if (ring.used is not { } value) return;
            var dpi = VisualTreeHelper.GetDpi(this);
            var pixel = 1 / dpi.DpiScaleX;
            var height = (int)Math.Round(RenderSize.Height * dpi.DpiScaleY);
            if (height < 2) return;
            context.DrawRectangle(Track.Brush, null, new Rect(pixel, 0, pixel, RenderSize.Height));
            if (value == 0) return;
            var fill = value == 100 ? height : Math.Clamp((int)Math.Round(height * value / 100), 1, height - 1);
            var brush = ring.Progress(value).Brush;
            void Segment(int y, int end) =>
                context.DrawRectangle(brush, null, new Rect(pixel, (height - end) / dpi.DpiScaleY,
                    pixel, (end - y) / dpi.DpiScaleY));
            if (!ring.stale) Segment(0, fill);
            else for (var y = 0; y < fill; y += 4) Segment(y, Math.Min(y + 3, fill));
        }
    }

    static double? Percent(double? value) => value is { } n && double.IsFinite(n) ? Math.Clamp(n, 0, 100) : null;

    static Pen Stroke(byte r, byte g, byte b, double width = Thickness, bool dashed = false)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(r, g, b)), width);
        if (dashed) pen.DashStyle = new DashStyle([2.5, 1.5], 0);
        pen.Freeze();
        return pen;
    }

    static Geometry MakeDiamond()
    {
        var shape = Geometry.Parse("M0,-3.3 L2.1,0 0,3.3 -2.1,0 Z");
        shape.Freeze();
        return shape;
    }
}
