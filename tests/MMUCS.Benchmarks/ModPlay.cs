using System.Diagnostics;
using MMUCS.Core.Scumm;
using MMUCS.Player;
using MMUCS.Runtime;

namespace MMUCS.Benchmarks;

/// <summary>
/// The game booted into a room (<c>--boot N</c>, default 9: the cannon room, Guybrush and the pirates) and run in real time
/// with the image mods beside it, as the window runs it: a jiffy ticked (the engine's step, which the window's thread waits
/// for) and a frame captured every 1/60 s. Run twice: with a costume's mod cels read in the step, as the window did, and read
/// on workers (<see cref="ScriptedGame.CostumeModsInBackground"/>, and actors' frames rendered on workers too, as the window does). Prints the longest ticks and captures (the hitches), and
/// how long the room stayed black. Options after the game: <c>--boot N</c>, <c>--seconds S</c> (default 8), <c>--only step|workers</c>, <c>--hires-min N</c>.
/// </summary>
public static class ModPlay
{
    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        string Opt(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        int boot = int.TryParse(Opt("--boot"), out int b) ? b : 9;
        double seconds = double.TryParse(Opt("--seconds"), System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 8;
        // --replay REC: a recording's inputs drive the game (from its boot param), as the window replays it; --trace prints why each
        // capture that isn't a plain frame (black, held, an actor not drawn as it is) is so.
        if (Opt("--replay") is { } rec)
        {
            var read = InputRecording.Read(rec);
            (boot, _replay) = (read.BootParam, read.Events);
            if (Opt("--seconds") == null) seconds = read.Events.Max(e => e.Jiffy) / 60.0 + 1;
        }
        _trace = Array.IndexOf(args, "--trace") >= 0;
        // --hires-min N: actors scaled below N (of 255) drawn from their cels in game pixels, as the window's Ctrl+R sets it.
        _hiResMin = int.TryParse(Opt("--hires-min"), out int h) ? h : ScriptedView.DefaultHiResMinScale;
        // --on-change: captured only when the game or the view says it changed, as the window does (else every jiffy).
        _onChange = Array.IndexOf(args, "--on-change") >= 0;
        // --shots FROM-TO DIR: each capture in those jiffies saved as DIR/jJIFFY.png (1920×1080), to see what the window drew.
        if (Opt("--shots") is { } range && range.Split('-') is [var from, var to])
            _shots = (long.Parse(from), long.Parse(to), args[Array.IndexOf(args, "--shots") + 2]);
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Host.GameFile), null);
        // The view's line for each room's preload (its costumes and cels in, and when).
        MMUCS.Core.Diagnostics.Log.Message += (_, text) => { if (text.StartsWith("Game room") || text.StartsWith("Costume mods") || text.StartsWith("Game actor") || (_trace && (text.Contains("REPLAY") || text.Contains("replay") || text.Contains("ROOM")))) Console.WriteLine($"    {text}"); };
        // --only step|workers: one way per run, so neither finds the other's pictures already decoded.
        string only = Opt("--only");
        foreach (bool background in new[] { false, true })
            if (only == null || only == (background ? "workers" : "step")) Play(root, boot, seconds, background);
    }

    private static List<InputRecording.Event> _replay;
    private static bool _trace, _onChange;
    private static int _hiResMin;
    private static (long From, long To, string Dir)? _shots;

    /// <summary>The window's UI thread, as far as the view's posts go: run in the loop, between jiffies.</summary>
    private sealed class Posts : SynchronizationContext
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback, object)> Queue = new();
        public override void Post(SendOrPostCallback d, object state) => Queue.Enqueue((d, state));
    }

    private static void Play(ScummBlock root, int boot, double seconds, bool background)
    {
        using var game = new ScriptedGame { BootParam = boot, CostumeModsInBackground = background };
        game.Load(root, Host.GameFile);
        var view = new ScriptedView(game) { RenderActorsOnWorkers = background, PreloadRooms = background, HiResMinScale = _hiResMin };
        long jiffies = 0;
        if (_trace) view.Trace = line => Console.WriteLine($"    jiffy {jiffies}: {line}");
        game.Verbose = _trace;
        if (_replay != null) game.StartReplay(_replay);
        var ticks = new List<double>();
        var captures = new List<double>();
        double firstPicture = -1;
        int black = 0, frames = 0;
        var posts = new Posts();
        SynchronizationContext.SetSynchronizationContext(posts);
        bool dirty = true;
        game.Changed += () => dirty = true;
        view.Changed += () => dirty = true;
        var clock = Stopwatch.StartNew();
        long played = Stopwatch.GetTimestamp();
        game.Play(); // boots: the first room's costumes are given out in this step
        double booting = Stopwatch.GetElapsedTime(played).TotalMilliseconds;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            long due = (long)(clock.Elapsed.TotalSeconds * 60);
            if (jiffies >= due)
            {
                Thread.Sleep(1);
                continue;
            }
            jiffies++;
            long t = Stopwatch.GetTimestamp();
            game.Tick();
            ticks.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            while (posts.Queue.TryDequeue(out var post)) post.Item1(post.Item2);
            if (_onChange && !dirty) continue;
            dirty = false;
            if (_trace && _onChange) Console.WriteLine($"    jiffy {jiffies}: captured");
            t = Stopwatch.GetTimestamp();
            var frame = view.Capture();
            captures.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            if (_shots is { } shots && jiffies >= shots.From && jiffies <= shots.To)
            {
                Directory.CreateDirectory(shots.Dir);
                using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(1920, 1080));
                frame.Render(surface.Canvas, new SkiaSharp.SKRect(0, 0, 1920, 1080));
                using var shot = surface.Snapshot();
                using var png = shot.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(Path.Combine(shots.Dir, $"j{jiffies}.png"), png.ToArray());
            }
            if (captures[^1] > 8 || ticks[^1] > 16)
                Console.WriteLine($"    slow: tick {ticks[^1]:F0} ms, capture {captures[^1]:F0} ms at jiffy {jiffies} ({(frame.Room is { } r && !ReferenceEquals(r, Player.Rooms.RoomScene.Blank) ? $"room, {r.Actors.Count} actors" : "black")})");
            frames++;
            bool shown = frame.Room is { } room && !ReferenceEquals(room, Player.Rooms.RoomScene.Blank) && room.Actors.Count > 0;
            if (!shown) black++;
            else if (firstPicture < 0) firstPicture = clock.Elapsed.TotalSeconds;
        }
        static string Worst(List<double> ms) => ms.Count == 0 ? "-" :
            $"max {ms.Max(),6:F0} ms, p99 {ms.Order().ElementAt((int)(ms.Count * 0.99)),5:F1} ms, over 16 ms {ms.Count(m => m > 16),3}";
        Console.WriteLine($"  costume mods {(background ? "read on workers" : "read in the step   ")}: room {game.CurrentRoom}, {frames} frames in {seconds} s " +
                          $"({jiffies} jiffies, {frames * 1000 / Math.Max(1, clock.ElapsedMilliseconds) * 1.0:F0}/s)");
        Console.WriteLine($"    boot step (Play): {booting:F0} ms");
        Console.WriteLine($"    ticks:    {Worst(ticks)}");
        Console.WriteLine($"    captures: {Worst(captures)}");
        Console.WriteLine($"    first frame with the room and its actors after {firstPicture:F1} s; {black} frames black or without actors");
    }
}
