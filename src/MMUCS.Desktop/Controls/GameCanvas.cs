using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using MMUCS.Player;
using MMUCS.Runtime;
using SkiaSharp;

namespace MMUCS.Desktop.Controls;

/// <summary>
/// The game window's canvas: hosts the player (MMUCS.Player) by handing its Skia canvas to the current
/// <see cref="Frame"/>, which draws the 16:9 picture letterboxed to fit. Pointer positions go to the game
/// through <see cref="ToGame"/>; <see cref="ToControl"/> and <see cref="PictureRect"/> go the other way.
/// </summary>
public sealed class GameCanvas : Control
{
    public static readonly StyledProperty<GameFrame> FrameProperty =
        AvaloniaProperty.Register<GameCanvas, GameFrame>(nameof(Frame));

    /// <summary>The frame to show (the player captures a new one whenever the game changes).</summary>
    public GameFrame Frame { get => GetValue(FrameProperty); set => SetValue(FrameProperty, value); }

    /// <summary>
    /// Pictures went up to the GPU after a frame (<see cref="GpuUploads"/>), on the UI thread: the game view may now
    /// show a scene it held back for them, so capture again. The canvas draws again by itself while more wait.
    /// </summary>
    public event Action Uploaded;

    private void OnUploaded()
    {
        InvalidateVisual();
        Uploaded?.Invoke();
    }

    static GameCanvas()
    {
        AffectsRender<GameCanvas>(FrameProperty);
        ClipToBoundsProperty.OverrideDefaultValue<GameCanvas>(true);
    }

    private SKRect Viewport => new(0, 0, (float)Bounds.Width, (float)Bounds.Height);

    /// <summary>The picture's rectangle in the control.</summary>
    public Rect PictureRect
    {
        get
        {
            var r = GameView.PictureRect(Viewport);
            return new Rect(r.Left, r.Top, r.Width, r.Height);
        }
    }

    /// <summary>A point in the control in game units (not clamped).</summary>
    public Point ToGame(Point control)
    {
        var p = GameView.ToGame(Viewport, new SKPoint((float)control.X, (float)control.Y));
        return new Point(p.X, p.Y);
    }

    /// <summary>A point in game units in the control.</summary>
    public Point ToControl(Point game)
    {
        var p = GameView.ToView(Viewport, new GamePoint(game.X, game.Y));
        return new Point(p.X, p.Y);
    }

    public override void Render(DrawingContext context)
    {
        if (Frame is { } frame) context.Custom(new FrameDrawOperation(this, new Rect(Bounds.Size), frame));
        else context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
    }

    /// <summary>
    /// Draws a frame on the render thread, onto the Skia canvas Avalonia draws with. It holds the frame's
    /// cutscene picture from when it's made (on the UI thread, while the frame is current) until Avalonia
    /// disposes it, so a picture the game has moved on from isn't freed mid-draw.
    /// </summary>
    private sealed class FrameDrawOperation : ICustomDrawOperation
    {
        private static int _toldRenderer;

        private readonly GameCanvas owner;
        private readonly GameFrame frame;
        private int _disposed;

        public FrameDrawOperation(GameCanvas owner, Rect bounds, GameFrame frame)
        {
            this.owner = owner;
            Bounds = bounds;
            this.frame = frame;
            frame.Cutscene?.Retain();
        }

        public Rect Bounds { get; }
        public bool HitTest(Point p) => Bounds.Contains(p);
        public bool Equals(ICustomDrawOperation other) => false;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0) frame.Cutscene?.Release();
        }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            if (System.Threading.Interlocked.Exchange(ref _toldRenderer, 1) == 0)
            {
                // Rooms and actors are drawn through a palette shader, cheap on a GPU; in software they're coloured on the CPU instead.
                var gpu = lease.SkCanvas.Context;
                MMUCS.Core.Diagnostics.Log.Info(gpu != null ? $"Game window: drawing on the GPU ({gpu.Backend})" : "Game window: drawing in software (no GPU context): rooms are coloured on the CPU");
            }
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            frame.Render(lease.SkCanvas, new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height));
            double drawn = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            double flushed = 0;
            if (FrameStats.Enabled && lease.GrContext is { } gr)
            {
                // What the GPU work queued so far costs (new pictures uploaded, their mipmaps made), which Avalonia would do after.
                start = System.Diagnostics.Stopwatch.GetTimestamp();
                gr.Flush();
                flushed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            FrameStats.Drawn(drawn, flushed, frame.Camera);
            // Pictures the game view wants on the GPU go up now, a few ms' worth a frame, before they're first drawn.
            int up = GpuUploads.Run(lease.GrContext, 4);
            if (up > 0 || GpuUploads.Pending) Dispatcher.UIThread.Post(owner.OnUploaded, DispatcherPriority.Render);
        }
    }
}
