using System.Windows;
using System.Windows.Media;
using Point = System.Windows.Point;

namespace AgentSwitcher.App;

/// <summary>
/// Monotone Cubic Hermite Spline (PCHIP) calculator for time-series charts.
/// Guarantees that curves never loop backwards in time and never overshoot local extrema.
/// </summary>
public static class SplineCalculator
{
    public static (PathGeometry LineGeometry, PathGeometry AreaGeometry) BuildSplines(
        IReadOnlyList<Point> rawPoints,
        double chartBottom,
        double chartTop = 0.0)
    {
        var lineGeometry = new PathGeometry();
        var areaGeometry = new PathGeometry();

        if (rawPoints.Count == 0)
        {
            lineGeometry.Freeze();
            areaGeometry.Freeze();
            return (lineGeometry, areaGeometry);
        }

        // 1. Sort strictly by X and deduplicate points that share the exact same or very close X
        var sorted = rawPoints.OrderBy(p => p.X).ToList();
        var points = new List<Point>();

        foreach (var pt in sorted)
        {
            var clampedY = Math.Clamp(pt.Y, chartTop, chartBottom);
            if (points.Count == 0 || pt.X - points[^1].X > 0.5)
            {
                points.Add(new Point(pt.X, clampedY));
            }
            else
            {
                // Update latest Y for close points
                points[^1] = new Point(points[^1].X, clampedY);
            }
        }

        if (points.Count == 0)
        {
            lineGeometry.Freeze();
            areaGeometry.Freeze();
            return (lineGeometry, areaGeometry);
        }

        if (points.Count == 1)
        {
            var p = points[0];
            var lineFig = new PathFigure { StartPoint = new Point(p.X - 5, p.Y), IsClosed = false };
            lineFig.Segments.Add(new LineSegment(new Point(p.X + 5, p.Y), true));
            lineGeometry.Figures.Add(lineFig);

            var areaFig = new PathFigure { StartPoint = new Point(p.X - 5, chartBottom), IsClosed = true, IsFilled = true };
            areaFig.Segments.Add(new LineSegment(new Point(p.X - 5, p.Y), true));
            areaFig.Segments.Add(new LineSegment(new Point(p.X + 5, p.Y), true));
            areaFig.Segments.Add(new LineSegment(new Point(p.X + 5, chartBottom), true));
            areaGeometry.Figures.Add(areaFig);

            lineGeometry.Freeze();
            areaGeometry.Freeze();
            return (lineGeometry, areaGeometry);
        }

        var lineFigure = new PathFigure { StartPoint = points[0], IsClosed = false };
        var areaFigure = new PathFigure { StartPoint = points[0], IsClosed = true, IsFilled = true };

        var bezierSegments = CalculateMonotoneBezierSegments(points, chartTop, chartBottom);
        foreach (var segment in bezierSegments)
        {
            lineFigure.Segments.Add(segment);
            areaFigure.Segments.Add(segment);
        }

        // Close the area polygon along the chart baseline
        var lastPoint = points[^1];
        var firstPoint = points[0];
        areaFigure.Segments.Add(new LineSegment(new Point(lastPoint.X, chartBottom), false));
        areaFigure.Segments.Add(new LineSegment(new Point(firstPoint.X, chartBottom), false));

        lineGeometry.Figures.Add(lineFigure);
        areaGeometry.Figures.Add(areaFigure);

        lineGeometry.Freeze();
        areaGeometry.Freeze();
        return (lineGeometry, areaGeometry);
    }

    /// <summary>
    /// Calculates cubic Bezier control points using Monotone Cubic Hermite Interpolation (Fritsch-Carlson/PCHIP).
    /// X coordinates of control points are strictly clamped to [x_k, x_{k+1}] with 1/3 spacing,
    /// so the curve is guaranteed to never reverse in time.
    /// </summary>
    private static List<BezierSegment> CalculateMonotoneBezierSegments(IReadOnlyList<Point> points, double chartTop, double chartBottom)
    {
        var segments = new List<BezierSegment>();
        int n = points.Count;

        if (n == 2)
        {
            // Exact linear segment
            segments.Add(new BezierSegment(points[0], points[1], points[1], true));
            return segments;
        }

        // Compute secant slopes between consecutive points: s_k = (y_{k+1} - y_k) / (x_{k+1} - x_k)
        var secants = new double[n - 1];
        var dxs = new double[n - 1];

        for (int i = 0; i < n - 1; i++)
        {
            dxs[i] = Math.Max(1e-4, points[i + 1].X - points[i].X);
            secants[i] = (points[i + 1].Y - points[i].Y) / dxs[i];
        }

        // Compute tangents at each knot using PCHIP harmonic mean
        var tangents = new double[n];

        // Endpoints
        tangents[0] = secants[0];
        tangents[n - 1] = secants[n - 2];

        // Interior knots
        for (int i = 1; i < n - 1; i++)
        {
            var s0 = secants[i - 1];
            var s1 = secants[i];

            if (s0 * s1 <= 0.0)
            {
                // Local extremum (peak/valley) or flat line -> zero tangent to prevent overshoot
                tangents[i] = 0.0;
            }
            else
            {
                // Weighted harmonic mean (Fritsch-Butland)
                var w1 = 2 * dxs[i] + dxs[i - 1];
                var w2 = dxs[i] + 2 * dxs[i - 1];
                tangents[i] = (w1 + w2) / (w1 / s0 + w2 / s1);
            }
        }

        // Build cubic Bezier segments
        for (int i = 0; i < n - 1; i++)
        {
            var p1 = points[i];
            var p2 = points[i + 1];
            var dx = dxs[i];

            // X control points are strictly at 1/3 and 2/3 of the interval
            double cp1X = p1.X + dx / 3.0;
            double cp2X = p2.X - dx / 3.0;

            // Y control points based on PCHIP tangents
            double cp1Y = Math.Clamp(p1.Y + tangents[i] * (dx / 3.0), chartTop, chartBottom);
            double cp2Y = Math.Clamp(p2.Y - tangents[i + 1] * (dx / 3.0), chartTop, chartBottom);

            segments.Add(new BezierSegment(
                new Point(cp1X, cp1Y),
                new Point(cp2X, cp2Y),
                p2,
                true));
        }

        return segments;
    }
}
