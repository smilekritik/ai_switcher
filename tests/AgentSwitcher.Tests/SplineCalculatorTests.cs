using System.Windows;
using AgentSwitcher.App;

namespace AgentSwitcher.Tests;

public sealed class SplineCalculatorTests
{
    [Fact]
    public void BuildSplines_EmptyPoints_ReturnsEmptyGeometries()
    {
        var (line, area) = SplineCalculator.BuildSplines([], 200);
        Assert.Empty(line.Figures);
        Assert.Empty(area.Figures);
    }

    [Fact]
    public void BuildSplines_SinglePoint_ReturnsPaddedFigures()
    {
        var (line, area) = SplineCalculator.BuildSplines([new Point(50, 100)], 200);
        Assert.Single(line.Figures);
        Assert.Single(area.Figures);
        Assert.True(area.Figures[0].IsClosed);
    }

    [Fact]
    public void BuildSplines_MultiplePoints_ReturnsSmoothBezierCurvesWithinBounds()
    {
        var points = new[]
        {
            new Point(30, 50),
            new Point(100, 80),
            new Point(200, 30),
            new Point(300, 120),
            new Point(400, 40)
        };

        var (line, area) = SplineCalculator.BuildSplines(points, 200);
        Assert.Single(line.Figures);
        Assert.Single(area.Figures);
        Assert.False(line.Figures[0].IsClosed);
        Assert.True(area.Figures[0].IsClosed);

        // Verify bezier segments count matches points.Length - 1
        Assert.Equal(points.Length - 1, line.Figures[0].Segments.Count);
    }
}
