using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MMUCS.Desktop.Controls;

/// <summary>
/// The game window's frame readout (the Options' Frame graph, Ctrl+F), drawn in its debug box in place of Avalonia's own
/// overlay, whose colours can't be changed: the frame rate and what running and drawing the game take, over a bar for each
/// of the latest frames (<see cref="FrameStats.HistoryLength"/>) as tall as the time since the one before, with the time
/// drawing took as a line across them and a 60 fps mark. The window calls <see cref="Refresh"/> once a frame.
/// </summary>
public sealed class FrameGraph : Control
{
    private const double GraphHeight = 40, BarWidth = 2, TextHeight = 16, Ceiling = 50; // ms at the graph's top
    private const double Target = 1000 / 60.0;

    private readonly double[] _intervals = new double[FrameStats.HistoryLength];
    private readonly double[] _updates = new double[FrameStats.HistoryLength];
    private readonly double[] _draws = new double[FrameStats.HistoryLength];
    private int _ticks, _drawn;

    public FrameGraph()
    {
        Width = FrameStats.HistoryLength * BarWidth;
        Height = TextHeight + GraphHeight;
        IsHitTestVisible = false;
    }

    /// <summary>Takes the latest frames and draws them again (while shown).</summary>
    public void Refresh()
    {
        if (!IsEffectivelyVisible) return;
        (_ticks, _drawn) = FrameStats.CopyHistory(_intervals, _updates, _draws);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var text = this.FindBrush("GamePanelTextBrush");
        var face = new Typeface(this.TryFindResource("MonoFont", ActualThemeVariant, out var font) && font is FontFamily family ? family : FontFamily.Default);
        string line = _ticks == 0 ? "waiting for frames…"
            : $"{1000 / Average(_intervals, _ticks):0} fps · game {Average(_updates, _ticks):0.0} ms · draw {Average(_draws, _drawn):0.0} ms";
        context.DrawText(new FormattedText(line, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, 11, text), new Point(0, 0));

        double bottom = TextHeight + GraphHeight;
        double Y(double ms) => bottom - Math.Min(ms, Ceiling) / Ceiling * GraphHeight;

        var good = this.FindBrush("FrameGraphGoodBrush");
        var late = this.FindBrush("FrameGraphLateBrush");
        var slow = this.FindBrush("FrameGraphSlowBrush");
        int offset = FrameStats.HistoryLength - _ticks; // the newest at the right edge
        for (int i = 0; i < _ticks; i++)
        {
            double ms = _intervals[i];
            var brush = ms <= Target * 1.5 ? good : ms <= Target * 2.5 ? late : slow;
            double top = Y(ms);
            context.FillRectangle(brush, new Rect((offset + i) * BarWidth, top, BarWidth - 0.5, bottom - top));
        }

        var mark = new Pen(text, 1, new DashStyle([2, 2], 0));
        context.DrawLine(mark, new Point(0, Y(Target)), new Point(Bounds.Width, Y(Target)));

        if (_drawn < 2) return;
        var drawPen = new Pen(this.FindBrush("FrameGraphDrawBrush"), 1);
        offset = FrameStats.HistoryLength - _drawn;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(offset * BarWidth, Y(_draws[0])), false);
            for (int i = 1; i < _drawn; i++) g.LineTo(new Point((offset + i) * BarWidth, Y(_draws[i])));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, drawPen, geometry);
    }

    private static double Average(double[] values, int count)
    {
        if (count == 0) return 0;
        double sum = 0;
        for (int i = 0; i < count; i++) sum += values[i];
        return sum / count;
    }
}
