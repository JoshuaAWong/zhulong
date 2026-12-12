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

    internal DockQuotaRing() => IsHitTestVisible = false;

    internal void Set(double? used, double? pace, bool stale)
    {
        used = Percent(used);
        pace = used.HasValue ? Percent(pace) : null;
        stale &= used.HasValue;
        if (this.used == used && this.pace == pace && this.stale == stale) return;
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
            context.DrawGeometry(null, stale ? Previous : value >= 100 ? Exhausted : value >= 90 ? Critical : Normal, arc);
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
