using System;
using System.Diagnostics;
using MMUCS.Core.Diagnostics;
using MMUCS.Runtime;

namespace MMUCS.Desktop.Controls;

/// <summary>
/// The game window's frame timing, logged every two seconds while <see cref="Enabled"/> (Ctrl+F, or <c>--frame-stats</c>):
/// how evenly the window's animation frames come (the UI thread, where the game runs) and the frames are drawn
/// (the render thread, nearest to what reaches the screen), what each costs, and how evenly the camera drawn moves:
/// a step much shorter or longer than the ones either side of it is a hitch the eye sees as a stutter. The last
/// <see cref="HistoryLength"/> frames are kept for the window's frame graph (<see cref="FrameGraph"/>).
/// </summary>
public static class FrameStats
{
    public static bool Enabled { get; set; }

    private static readonly object Gate = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static double _since;
    private static readonly Series Ticks = new(), Draws = new();
    private static GamePoint? _camera;
    private static double _step1 = -1, _step2 = -1;
    private static int _moving, _stalls, _jumps;
    private static int[] _gcs = [0, 0, 0];
    private static TimeSpan _paused;
    private static double _pauseMax;
    private static long _gcIndex;

    /// <summary>How many of the latest frames <see cref="CopyHistory"/> gives.</summary>
    public const int HistoryLength = 120;
    private static readonly double[] Intervals = new double[HistoryLength], Updates = new double[HistoryLength], DrawTimes = new double[HistoryLength];
    private static int _ticksKept, _drawsKept;

    /// <summary>An animation frame on the UI thread: Avalonia's frame time, and how long running and capturing the game took.</summary>
    public static void Ticked(TimeSpan frameTime, double ms, long jiffy)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            // A long wait since the last frame is logged as it happens, at the game's time (as --verbose and mprobe boot show it).
            double gap = Ticks.Since(frameTime.TotalMilliseconds);
            if (gap > 40) Log.Info($"Frame stats: {gap:0} ms without a frame before jiffy {jiffy}");
            if (gap > 0)
            {
                Intervals[_ticksKept % HistoryLength] = gap;
                Updates[_ticksKept % HistoryLength] = ms;
                _ticksKept++;
            }
            Ticks.Add(frameTime.TotalMilliseconds, ms);
            var info = GC.GetGCMemoryInfo(GCKind.Any);
            if (info.Index != _gcIndex)
            {
                _gcIndex = info.Index;
                foreach (var pause in info.PauseDurations) _pauseMax = Math.Max(_pauseMax, pause.TotalMilliseconds);
            }
        }
        Report();
    }

    /// <summary>A frame drawn on the render thread: how long it took, and where its camera was.</summary>
    public static void Drawn(double ms, double flushMs, GamePoint camera)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            if (flushMs + ms > 20) Log.Info($"Frame stats: a frame took {ms:0} ms to draw and {flushMs:0} ms to flush to the GPU");
            Draws.Add(Clock.Elapsed.TotalMilliseconds, ms);
            DrawTimes[_drawsKept++ % HistoryLength] = ms + flushMs;
            if (_camera is { } before)
            {
                double step = Math.Sqrt((camera.X - before.X) * (camera.X - before.X) + (camera.Y - before.Y) * (camera.Y - before.Y));
                if (_step2 >= 0 && (_step2 + step) / 2 is var around and > 0.5)
                {
                    _moving++;
                    if (_step1 < around * 0.4) _stalls++;
                    else if (_step1 > around * 2.5) _jumps++;
                }
                (_step2, _step1) = (_step1, step);
            }
            _camera = camera;
        }
    }

    /// <summary>
    /// Copies the latest frames, oldest first, into arrays <see cref="HistoryLength"/> long: the time between the window's
    /// animation frames, what running the game took in each, and what drawing it took. Returns how many of each there are.
    /// </summary>
    public static (int Ticks, int Draws) CopyHistory(double[] intervals, double[] updates, double[] draws)
    {
        lock (Gate)
        {
            Copy(Updates, _ticksKept, updates);
            return (Copy(Intervals, _ticksKept, intervals), Copy(DrawTimes, _drawsKept, draws));
        }

        static int Copy(double[] ring, int kept, double[] to)
        {
            int count = Math.Min(kept, HistoryLength);
            for (int i = 0; i < count; i++) to[i] = ring[(kept - count + i) % HistoryLength];
            return count;
        }
    }

    /// <summary>Forgets the kept frames (the graph starts afresh when it's shown again).</summary>
    public static void ClearHistory()
    {
        lock (Gate) _ticksKept = _drawsKept = 0;
    }

    private static void Report()
    {
        double now = Clock.Elapsed.TotalSeconds;
        string line;
        lock (Gate)
        {
            if (now - _since < 2) return;
            _since = now;
            int[] gcs = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
            var paused = GC.GetTotalPauseDuration();
            line = $"Frame stats: animation frames {Ticks}; drawn {Draws}; camera {_moving} moving, {_stalls} stalls, {_jumps} jumps; " +
                   $"GCs {gcs[0] - _gcs[0]}/{gcs[1] - _gcs[1]}/{gcs[2] - _gcs[2]}, paused {(paused - _paused).TotalMilliseconds:0} ms (longest {_pauseMax:0} ms)";
            (_gcs, _paused, _pauseMax) = (gcs, paused, 0);
            Ticks.Clear();
            Draws.Clear();
            _moving = _stalls = _jumps = 0;
        }
        Log.Info(line);
    }

    /// <summary>Intervals between events (ms) and the cost of each.</summary>
    private sealed class Series
    {
        private double _last = double.NaN, _intervalMax, _intervalMin = double.MaxValue, _cost, _costMax;
        private int _count, _intervals, _late, _early;

        /// <summary>How long since the last event, or 0 before one.</summary>
        public double Since(double at) => double.IsNaN(_last) ? 0 : at - _last;

        public void Add(double at, double cost)
        {
            if (!double.IsNaN(_last))
            {
                double interval = at - _last;
                _intervals++;
                _intervalMax = Math.Max(_intervalMax, interval);
                _intervalMin = Math.Min(_intervalMin, interval);
                if (interval > 16.67 * 1.5) _late++;
                else if (interval < 16.67 * 0.5) _early++;
            }
            _last = at;
            _count++;
            _cost += cost;
            _costMax = Math.Max(_costMax, cost);
        }

        public void Clear()
        {
            // The last event's time is kept, so a gap across the report is still seen.
            (_intervalMax, _intervalMin, _cost, _costMax, _count, _intervals, _late, _early) = (0, double.MaxValue, 0, 0, 0, 0, 0, 0);
        }

        public override string ToString() => _count == 0 ? "none" :
            $"{_count} ({(_intervals > 0 ? $"{_intervalMin:0.0}–{_intervalMax:0.0} ms apart, {_late} late, {_early} early" : "")}), {_cost / _count:0.00}/{_costMax:0.0} ms each";
    }
}
