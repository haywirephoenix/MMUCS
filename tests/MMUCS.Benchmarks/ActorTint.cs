using System.Diagnostics;
using MMUCS.Core;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using MMUCS.Runtime.Scripts;
using SkiaSharp;

namespace MMUCS.Benchmarks;

/// <summary>
/// What tinting a hi-res actor costs on the GPU: the tint shader (each pixel looks up the game pixels round it, their
/// colours on the screen and as painted) against even tint's flat colour filter (<see cref="HiResActor.EvenTint"/>), with
/// the screen's colours steady and changing every frame (a fade, room 9's light), which makes the shader again. Guybrush's
/// hi-res cels from the costume mods beside the game, at night in room 78 (230–255 at 150,200,180), drawn a game window's
/// height, several across a 1920×1080 surface.
/// </summary>
public static class ActorTint
{
    private const int Copies = 4, Warmup = 30, Frames = 300;

    public static void Run()
    {
        using var gpu = GpuSurface.Create(1920, 1080, out string error);
        if (gpu == null)
        {
            Console.WriteLine($"  no GPU surface: {error}");
            return;
        }
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Host.GameFile));
        var store = new ScriptStore(root) { CostumeMods = CostumeCelMods.Load(Host.GameFile) };
        if (store.Costume(2) is not { Data.ModCels: not null } costume)
        {
            Console.WriteLine("  Guybrush (costume 2) has no mod cels beside the game: nothing to tint");
            return;
        }
        var d = costume.Data;
        AkosFrame frame = null;
        for (int dir = 0; dir < d.DirectionCount && frame == null; dir++)
            if (AkosFrames.Compose(d, AkosFrames.ChoreIndex(d, 1, dir), 0) is { IsEmpty: false } f && AkosFrames.HiResPlan(d, f, 255, false) != null) frame = f;
        if (frame == null)
        {
            Console.WriteLine("  no standing frame of Guybrush's with hi-res cels");
            return;
        }

        byte[] Screen(double brightness)
        {
            var screen = new byte[256 * 3];
            for (int i = 0; i < 256 && i < d.ResolvedColors.Length; i++)
            {
                var c = d.ResolvedColors[i];
                (double r, double g, double b) = i >= 230 ? (150 / 255.0, 200 / 255.0, 180 / 255.0) : (1, 1, 1);
                (screen[i * 3], screen[i * 3 + 1], screen[i * 3 + 2]) =
                    ((byte)Math.Round(c.R * 255 * r * brightness), (byte)Math.Round(c.G * 255 * g * brightness), (byte)Math.Round(c.B * 255 * b * brightness));
            }
            return screen;
        }
        var night = Screen(1);
        var picture = new ActorPicture(1, costume, frame, false, 255, 0, 0, 1, false, 0, 0);
        var actor = RoomSceneBuilder.SceneActors([picture], 1, screen: night, indexed: true, fullSize: true)[0];
        if (actor.HiRes == null)
        {
            Console.WriteLine("  Guybrush's frame was drawn without its hi-res cels");
            return;
        }
        // Strips made before the frames are timed: the game makes one per change either way.
        var steady = PaletteImages.Strip(night);
        var fading = Enumerable.Range(0, 16).Select(i => PaletteImages.Strip(Screen(1 - i / 40.0))).ToArray();
        float scale = 1000f / actor.Height; // a 1080-line window's game height
        float width = actor.Width * scale;
        Console.WriteLine($"  Guybrush, {actor.HiRes.Steps.Count(s => s.Art != null)} hi-res cels, drawn {width:F0}×{actor.Height * scale:F0}, {Copies} across 1920×1080");

        foreach (bool changing in new[] { false, true })
            foreach (bool even in new[] { false, true })
            {
                HiResActor.EvenTint = even;
                var canvas = gpu.Surface.Canvas;
                var times = new List<double>();
                for (int n = 0; n < Warmup + Frames; n++)
                {
                    var strip = changing ? fading[n % fading.Length] : steady;
                    long start = Stopwatch.GetTimestamp();
                    canvas.Clear(SKColors.Black);
                    for (int k = 0; k < Copies; k++)
                    {
                        canvas.Save();
                        canvas.Translate(40 + k * (1840f / Copies), 40);
                        canvas.Scale(scale);
                        canvas.Translate(-actor.X, -actor.Y);
                        RoomScene.DrawActor(canvas, actor, null, HiResImage.Sampling, palette: strip);
                        canvas.Restore();
                    }
                    gpu.Finish();
                    if (n >= Warmup) times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                times.Sort();
                Console.WriteLine($"  {(changing ? "colours changing" : "colours steady "),-16} {(even ? "flat (even tint)" : "tint shader     "),-16}  " +
                                  $"median {times[times.Count / 2],6:F2} ms  p95 {times[(int)(times.Count * 0.95)],6:F2} ms  mean {times.Average(),6:F2} ms a frame");
            }
        HiResActor.EvenTint = true;
    }
}
