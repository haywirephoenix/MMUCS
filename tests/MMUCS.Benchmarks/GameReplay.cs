using System.Diagnostics;
using MMUCS.Core.Scumm;
using MMUCS.Player;
using MMUCS.Player.Rooms;
using MMUCS.Player.Text;
using MMUCS.Runtime;
using SkiaSharp;

namespace MMUCS.Benchmarks;

/// <summary>
/// A game window recording played through the window's own drawing: <see cref="ScriptedGame"/> ticked a jiffy
/// at a time, <see cref="ScriptedGame.Present"/> and <see cref="ScriptedView.Capture"/> several times a jiffy
/// (a fast display while the smooth camera moves), each frame drawn on a 1920×1080 raster surface with
/// <c>--draw</c> (slow: on the CPU a hi-res mod's tint shader takes hundreds of ms a frame, which the window's GPU doesn't). Prints, for
/// each room, what capturing and drawing cost and how memory moved, then what's left after a full collection
/// (memory still held then is kept by something; memory freed only then was garbage waiting on the GC).
/// <para>Options after the game: <c>--file F</c> (default: the latest recording), <c>--presents N</c> per jiffy
/// (default 2, a 120 Hz display), <c>--no-smooth</c>, <c>--every S</c> seconds for a memory line within a room
/// (default 10), <c>--collect</c> (a full collection at each line, to show what's held), <c>--seconds S</c> (run on past the recording's end, the game left idle), <c>--draw</c>, <c>--gpu</c> (drawn on the GPU, a surfaceless GL context, each frame waited for: slow first draws of new pictures show as they happen; pictures go up ahead as the window sends them, unless <c>--no-uploads</c>), <c>--trace</c> (each room's time from the change to its first frame, ticks over 8 ms, what the view holds a room for, the time a save's thumbnail takes, and a draw over 30 ms on the GPU split into Render and the GPU, then drawn again), <c>--allocations</c> (what each room allocated, by type, from the runtime's allocation samples), <c>--png FILE</c> (the last frame as drawn, with <c>--draw</c> or <c>--gpu</c>), <c>--actor N</c> (what actor N is drawn from, each time that changes: its game-pixel picture, hi-res layer and shadow), <c>--actor-mods-at S</c> (the costumes' mods off from the start, switched on S seconds in as the mods dialog does), <c>--fast</c> (as fast as it goes, not in real time: scenes built in the
/// background may not arrive). Set up as the game window is: costumes' mods read on workers, rooms' costumes preloaded. Hi-res mods are on when the game's mods folder enables them, as in the window. No sound.</para>
/// </summary>
public static class GameReplay
{
    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        string Opt(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        string file = Opt("--file") ?? InputRecording.Latest();
        if (file == null || !File.Exists(file))
        {
            Console.WriteLine($"no recording (give --file, or record one in {InputRecording.DefaultFolder})");
            return;
        }
        int presents = int.TryParse(Opt("--presents"), out var p) ? Math.Max(1, p) : 2;
        double every = double.TryParse(Opt("--every"), System.Globalization.CultureInfo.InvariantCulture, out var e) ? e : 10;
        bool smooth = !args.Contains("--no-smooth");
        bool trace = args.Contains("--trace");
        // --trace: the game's own notes on its rooms (a room's preload: its costumes, cels and memory, and how long it took) and its
        // music (a cue started, a music mod's track read and how long that took).
        if (trace) MMUCS.Core.Diagnostics.Log.Message += (_, text) => { if (text.StartsWith("Game room") || text.StartsWith("Game music")) Console.WriteLine($"         {text}"); };
        // --allocations: what was allocated in each room, by type (sampled).
        using var sampler = args.Contains("--allocations") ? new AllocationSampler() : null;
        bool gpu = args.Contains("--gpu"), noUploads = args.Contains("--no-uploads"), drawing = gpu || args.Contains("--draw"), fast = args.Contains("--fast");

        var (boot, events) = InputRecording.Read(file);
        long endJiffy = events.Find(x => x.Kind == "end") is { Kind: not null } end ? end.Jiffy : events.Count > 0 ? events[^1].Jiffy + 60 : 600;
        if (double.TryParse(Opt("--seconds"), System.Globalization.CultureInfo.InvariantCulture, out var secs)) endJiffy = (long)(secs * 60);
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Host.GameFile), null);
        // As the game window sets it up: costumes' mods read on workers, rooms' costumes preloaded, actors drawn on workers.
        using var game = new ScriptedGame { CostumeModsInBackground = true };
        game.Load(root, Host.GameFile);
        game.BootParam = boot;
        game.SmoothCamera = smooth;
        game.SmoothWalk = smooth;
        var view = new ScriptedView(game) { RenderActorsOnWorkers = true, PreloadRooms = true, Text = SubtitleRenderer.Create(game.Fonts, SubtitleFontKind.Game, null, true) };
        var hiRes = HiResMods.Load(Host.GameFile);
        Console.WriteLine($"{Path.GetFileName(file)}: {events.Count} inputs over {endJiffy / 60.0:0} s, boot {boot}; {presents} presents a jiffy{(drawing ? ", drawn" : ", not drawn")}, smooth camera {(smooth ? "on" : "off")}; " +
                          $"hi-res mods: {(hiRes.Mods.Count == 0 ? "none" : string.Join(", ", hiRes.Mods))}");
        GameFrame last = null;
        // A save's thumbnail (the F1 menu takes one before it draws itself), as the window takes it (on a worker): timed.
        game.TakeThumbnail = () =>
        {
            if (last == null) return null;
            long t = Stopwatch.GetTimestamp();
            var png = last.PagePngAsync(ScriptedGame.ThumbnailWidth, ScriptedGame.ThumbnailHeight);
            png.ContinueWith(_ => Console.WriteLine($"         thumbnail drawn on a worker in {Stopwatch.GetElapsedTime(t).TotalMilliseconds:0} ms"));
            return png;
        };
        // --actor-mods-at S: the costumes' mods off from the start and switched on S seconds in, as the window's mods dialog does.
        double modsAt = double.TryParse(Opt("--actor-mods-at"), System.Globalization.CultureInfo.InvariantCulture, out var ma) ? ma : -1;
        if (modsAt >= 0) game.Scripts.ReplaceCostumeMods(null);
        // --actor N: what actor N is drawn from each time it changes (its game-pixel picture, hi-res layer and shadow).
        int watched = int.TryParse(Opt("--actor"), out var wa) ? wa : -1;
        string watchedLast = null;
        game.StartReplay(events);
        long traceJiffy = 0;
        string lastTrace = null;
        // --trace: what the view holds a room for, each line once while it lasts.
        if (trace) view.Trace = line => { if (line != lastTrace) Console.WriteLine($"         jiffy {traceJiffy}: {line}"); lastTrace = line; };
        game.Play();

        // On the GPU with --gpu (a surfaceless GL context, as the window draws), else on the CPU.
        string gpuError = null;
        using var gpuSurface = gpu ? GpuSurface.Create(1920, 1080, out gpuError) : null;
        if (gpu && gpuSurface == null)
        {
            Console.WriteLine($"--gpu: {gpuError}");
            return;
        }
        using var cpuSurface = gpu ? null : SKSurface.Create(new SKImageInfo(1920, 1080, SKColorType.Rgba8888, SKAlphaType.Premul));
        var surface = gpuSurface?.Surface ?? cpuSurface;
        var viewport = new SKRect(0, 0, 1920, 1080);
        var proc = Process.GetCurrentProcess();
        var seg = new Segment(game);
        long nextSample = (long)(every * 60);
        var watch = new Stopwatch();
        var clock = Stopwatch.StartNew();
        Console.WriteLine("   room  seconds  captures  capture ms (avg/max)  draw ms (avg/max)  palette changes  MB/s made  GCs 0/1/2, paused  managed MB  working set MB  private MB  shown");
        long entered = -1; // --trace: the clock (ms) when the room changed, until its first frame shows it
        for (long j = 0; j < endJiffy && game.IsPlaying; j++)
        {
            traceJiffy = j;
            if (modsAt >= 0 && j == (long)(modsAt * 60))
            {
                game.ReloadMods();
                view.ReloadMods();
                Console.WriteLine($"         jiffy {j}: costume mods switched on");
            }
            long ticked = Stopwatch.GetTimestamp();
            game.Tick();
            double tick = Stopwatch.GetElapsedTime(ticked).TotalMilliseconds;
            if (trace && tick > 8) Console.WriteLine($"         jiffy {j}: tick {tick:0.0} ms (room {game.CurrentRoom})");
            seg.Scales(game);
            if (game.CurrentRoom != seg.Room)
            {
                seg.Print(proc, "");
                sampler?.Print($"in room {seg.Room}");
                seg = new Segment(game);
                if (trace)
                {
                    Console.WriteLine($"         jiffy {j}: entered room {game.CurrentRoom}");
                    entered = (long)clock.Elapsed.TotalMilliseconds - (long)tick;
                }
            }
            for (int k = 0; k < presents; k++)
            {
                // In real time, as the window runs, so scenes built in the background (hi-res pictures) arrive as they would.
                double due = (j + k / (double)presents) * 1000 / 60;
                if (!fast && clock.Elapsed.TotalMilliseconds < due) Thread.Sleep(TimeSpan.FromMilliseconds(due - clock.Elapsed.TotalMilliseconds));
                game.Present(k / (double)presents);
                watch.Restart();
                var frame = view.Capture();
                double capture = watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                long cacheBefore = 0;
                double recorded = 0;
                if (trace && gpuSurface != null) gpuSurface.Context.GetResourceCacheUsage(out _, out cacheBefore);
                if (drawing)
                {
                    surface.Canvas.Clear(SKColors.Black);
                    frame.Render(surface.Canvas, viewport);
                    recorded = watch.Elapsed.TotalMilliseconds;
                    if (gpuSurface != null) gpuSurface.Finish();
                    else surface.Canvas.Flush();
                }
                double draw = watch.Elapsed.TotalMilliseconds;
                if (trace && entered >= 0 && frame.Room != null && !ReferenceEquals(frame.Room, RoomScene.Blank))
                {
                    Console.WriteLine($"         jiffy {j}: room {game.CurrentRoom} first shown {clock.Elapsed.TotalMilliseconds - entered:0} ms after the change ({frame.Room.Actors.Count} actors)");
                    entered = -1;
                }
                // --trace: a slow draw drawn again at once; fast the second time, the cost was the pictures' first use.
                if (trace && gpuSurface != null && draw > 30)
                {
                    watch.Restart();
                    surface.Canvas.Clear(SKColors.Black);
                    frame.Render(surface.Canvas, viewport);
                    gpuSurface.Finish();
                    gpuSurface.Context.GetResourceCacheUsage(out _, out long cacheAfter);
                    Console.WriteLine($"         jiffy {j}: slow draw {draw:0.0} ms ({recorded:0.0} ms of it in Render, the rest on the GPU; GPU cache {(cacheAfter - cacheBefore) / 1048576.0:+0.0;-0.0} MB); again {watch.Elapsed.TotalMilliseconds:0.0} ms");
                }
                // As the window does after each frame: pictures wanted on the GPU go up (timed apart from the frame).
                if (gpuSurface != null && !noUploads)
                {
                    watch.Restart();
                    int up = GpuUploads.Run(gpuSurface.Context, 4);
                    gpuSurface.Finish();
                    if (watch.Elapsed.TotalMilliseconds > 8) Console.WriteLine($"         jiffy {j}: uploaded {up} pictures in {watch.Elapsed.TotalMilliseconds:0.0} ms");
                }
                // A slow frame on the GPU, as it happens: new pictures uploaded (and their mipmaps made) the first time they're drawn.
                if (gpu && draw > 8) Console.WriteLine($"         jiffy {j}: drew in {draw:0.0} ms (capture {capture:0.0} ms)");
                if (watched >= 0 && frame.Room?.Actors is { } actors)
                {
                    string drawnAs = "not drawn";
                    foreach (var a in actors)
                        if (a.Actor == watched) drawnAs = Described(a);
                    if (drawnAs != watchedLast) Console.WriteLine($"         jiffy {j}: actor {watched}: {drawnAs}");
                    watchedLast = drawnAs;
                }
                if (!ReferenceEquals(last, frame)) last?.Release();
                last = frame;
                seg.Add(capture, draw, frame, game.Camera);
            }
            if (game.Loop != null && game.Loop.Jiffies >= nextSample)
            {
                nextSample += (long)(every * 60);
                seg.Print(proc, "…");
                sampler?.Print($"in room {seg.Room} so far");
            }
        }
        seg.Print(proc, "");
        sampler?.Print($"in room {seg.Room}");
        // --png FILE: the last frame as drawn, 1920×1080 (with --draw or --gpu).
        if (Opt("--png") is { } png && drawing && last != null)
        {
            surface.Canvas.Clear(SKColors.Black);
            last.Render(surface.Canvas, viewport);
            gpuSurface?.Finish();
            using var shot = surface.Snapshot();
            using var data = shot.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(png, data.ToArray());
            Console.WriteLine($"last frame saved to {png}");
        }
        last?.Release();
        Console.WriteLine($"last scene build: {view.Building.Status} {view.Building.Exception?.GetBaseException().Message}");

        proc.Refresh();
        long before = proc.PrivateMemorySize64;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        proc.Refresh();
        Console.WriteLine($"after a full collection: managed {GC.GetTotalMemory(false) >> 20} MB, working set {proc.WorkingSet64 >> 20} MB, " +
                          $"private {proc.PrivateMemorySize64 >> 20} MB (was {before >> 20} MB); {game.Faults} script faults");
    }

    /// <summary>
    /// What a scene actor is drawn from (<c>--actor</c>): its game-pixel picture (size and opaque pixels: with a hi-res layer
    /// it should be holes where the hi-res cels go), its hi-res layer (steps, and the screen colours it draws in) and its shadow layer.
    /// </summary>
    private static string Described(SceneActor a)
    {
        string image = a.Image == null ? "no picture" : $"picture {a.Image.Width}×{a.Image.Height} ({Opaque(a.Image)} opaque)";
        string hiRes = a.HiRes == null ? "no hi-res" : $"hi-res {a.HiRes.Steps.Count} steps over {a.HiRes.Indices.Width}×{a.HiRes.Indices.Height} ({Opaque(a.HiRes.Base)} game pixels)";
        string shadow = a.Shadow == null ? "no shadow" : $"shadow {a.Shadow.Width}×{a.Shadow.Height} at {a.ShadowArea} ({Opaque(a.Shadow)} pixels){(a.ShadowRange is { } r ? $" on colours {r.Start}–{r.End}" : "")}";
        return $"{image}; {hiRes}; {shadow}";

        static int Opaque(SKImage image)
        {
            using var bitmap = new SKBitmap(new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            if (!image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0)) return -1;
            int n = 0;
            var span = bitmap.GetPixelSpan();
            for (int i = 3; i < span.Length; i += 4) if (span[i] != 0) n++;
            return n;
        }
    }

    /// <summary>A stretch of one room: frame costs and memory from its start.</summary>
    private sealed class Segment(ScriptedGame game)
    {
        private readonly ScriptedGame _game = game;
        private readonly long _jiffy = game.Loop?.Jiffies ?? 0;
        private readonly int _palette = game.Vm?.Palette.Version ?? 0;
        private readonly long _allocated = GC.GetTotalAllocatedBytes();
        private readonly int[] _gcs = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        private readonly TimeSpan _paused = GC.GetTotalPauseDuration();
        public int Room { get; } = game.CurrentRoom;
        private int _count;
        private double _capture, _captureMax, _draw, _drawMax;
        private GameFrame _last;
        // The camera drawn, present to present: steps out of line with the steps either side are hitches the eye sees.
        private GamePoint? _camera;
        private double _step1 = -1, _step2 = -1; // the last two steps (room pixels), newest first
        private int _moving, _stalls, _jumps, _held, _scaled;
        private long _scaledFrame = -1;

        /// <summary>Counts the engine frames where an actor's scale changed (each one slid with the smooth walk).</summary>
        public void Scales(ScriptedGame game)
        {
            if (game.Loop is not { } loop || loop.Frames == _scaledFrame) return;
            _scaledFrame = loop.Frames;
            foreach (var p in game.Vm.Actors.Pictures)
                if (p.FromScale != 0 && p.FromScale != p.Scale) _scaled++;
        }

        public void Add(double capture, double draw, GameFrame frame, GamePoint shown)
        {
            _last = frame;
            if (frame.Room != null && frame.Camera != shown) _held++; // a held frame: its camera isn't the game's
            var at = frame.Camera;
            if (_camera is { } before)
            {
                double step = Math.Sqrt((at.X - before.X) * (at.X - before.X) + (at.Y - before.Y) * (at.Y - before.Y));
                if (_step2 >= 0)
                {
                    // The middle step against its neighbours, while the camera moves.
                    double around = (_step2 + step) / 2;
                    if (around > 0.5)
                    {
                        _moving++;
                        if (_step1 < around * 0.4) _stalls++;
                        else if (_step1 > around * 2.5) _jumps++;
                    }
                }
                (_step2, _step1) = (_step1, step);
            }
            _camera = at;
            _count++;
            _capture += capture;
            _draw += draw;
            _captureMax = Math.Max(_captureMax, capture);
            _drawMax = Math.Max(_drawMax, draw);
        }

        public void Print(Process proc, string mark)
        {
            if (_count == 0) return;
            proc.Refresh();
            double seconds = ((_game.Loop?.Jiffies ?? 0) - _jiffy) / 60.0;
            int palette = (_game.Vm?.Palette.Version ?? 0) - _palette;
            Console.WriteLine($"{mark,1} {Room,5}  {seconds,7:0.0}  {_count,8}  {_capture / _count,9:0.00} / {_captureMax,7:0.0}  {_draw / _count,8:0.00} / {_drawMax,6:0.0}  " +
                              $"{palette,15}  {(GC.GetTotalAllocatedBytes() - _allocated) / Math.Max(seconds, 0.001) / (1 << 20),8:0.0}  {GC.CollectionCount(0) - _gcs[0],3}/{GC.CollectionCount(1) - _gcs[1],2}/{GC.CollectionCount(2) - _gcs[2],2} {(GC.GetTotalPauseDuration() - _paused).TotalMilliseconds,6:0} ms  " +
                              $"{GC.GetTotalMemory(false) >> 20,10}  {proc.WorkingSet64 >> 20,14}  {proc.PrivateMemorySize64 >> 20,10}  {Shown(_last)}" +
                              (_moving > 0 || _held > 0 ? $"; camera: {_moving} moving, {_stalls} stalls, {_jumps} jumps, {_held} held" : "") +
                              (_scaled > 0 ? $"; actors' scale changed {_scaled} times" : ""));
            if (Environment.GetCommandLineArgs().Contains("--collect"))
            {
                // What's really held: everything collectable collected and finalized (slows the run at each line).
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                proc.Refresh();
                var gc = GC.GetGCMemoryInfo();
                Console.WriteLine($"         collected: managed {GC.GetTotalMemory(false) >> 20} MB (GC committed {gc.TotalCommittedBytes >> 20} MB, fragmented {gc.FragmentedBytes >> 20} MB), working set {proc.WorkingSet64 >> 20} MB, private {proc.PrivateMemorySize64 >> 20} MB");
            }
        }

        /// <summary>What the last frame showed: a video, black, or the room's hi-res background, objects and actors.</summary>
        private static string Shown(GameFrame f) =>
            f?.Cutscene != null ? "video" : f?.Room is not { } r || ReferenceEquals(r, RoomScene.Blank) ? "black"
            : $"{(r.HiResBackground != null ? "hi-res, " : "")}{r.Objects.Count} objects, {r.Actors.Count} actors";
    }
}
