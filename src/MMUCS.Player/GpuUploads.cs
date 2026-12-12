using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using SkiaSharp;

namespace MMUCS.Player;

/// <summary>
/// Pictures sent to the GPU before they're first drawn. The first draw of a picture on a GPU canvas uploads it there and
/// then (a hi-res room's background takes some 25 ms, a hi-res actor cel a few), on the render thread, in the frame that
/// shows it. A host that draws on the GPU calls <see cref="Run"/> after each frame it draws: it uploads what's wanted
/// (<see cref="Want"/>) within a time budget, and Skia keeps each upload in its texture cache, where the picture's own
/// draw later finds it. The game view holds a new scene back until its pictures are up (<see cref="IsUp"/>), and warms
/// the cels of the costumes on show. With no host running it (a CPU canvas, the tests), nothing is ever waited for.
/// </summary>
public static class GpuUploads
{
    private static readonly ConcurrentQueue<(SKImage Image, bool Mipmaps)> Queue = new();
    private static readonly ConditionalWeakTable<SKImage, object> Wanted = [], Up = [];
    private static readonly object Yes = new(), WithMipmaps = new();
    private static long _lastRun = long.MinValue;

    /// <summary>Whether a host uploads (it ran in the last second): only then is a picture worth waiting for.</summary>
    public static bool Active => _lastRun != long.MinValue && Stopwatch.GetElapsedTime(_lastRun).TotalSeconds < 1;

    /// <summary>Whether pictures are waiting to go up (the host draws again to send them).</summary>
    public static bool Pending => !Queue.IsEmpty;

    /// <summary>
    /// Asks for <paramref name="image"/> (a raster picture) to go up, with its mipmaps when <paramref name="mipmaps"/>; again
    /// for one asked for already does nothing.
    /// </summary>
    public static void Want(SKImage image, bool mipmaps = false)
    {
        if (image == null || image.IsTextureBacked) return;
        lock (Wanted)
        {
            if (Wanted.TryGetValue(image, out var wanted) && (wanted == WithMipmaps || !mipmaps)) return;
            Wanted.AddOrUpdate(image, mipmaps ? WithMipmaps : Yes);
        }
        Queue.Enqueue((image, mipmaps));
    }

    /// <summary>
    /// Whether <paramref name="image"/>'s mipmaps are on the GPU, asking for them if not; always true while no host uploads.
    /// A picture drawn at under half its size samples them once they're up: drawn from them before, Skia makes them on the
    /// CPU and sends the picture again, in the frame (7–8 ms for a 4× cel of a small actor).
    /// </summary>
    public static bool MipmapsUp(SKImage image)
    {
        if (image == null || image.IsTextureBacked || !Active) return true;
        lock (Up) if (Up.TryGetValue(image, out var up) && up == WithMipmaps) return true;
        Want(image, mipmaps: true);
        return false;
    }

    /// <summary>Whether <paramref name="image"/> is on the GPU, asking for it if not; always true while no host uploads.</summary>
    public static bool IsUp(SKImage image)
    {
        if (image == null || !Active) return true;
        lock (Up) if (Up.TryGetValue(image, out _)) return true;
        Want(image);
        return false;
    }

    /// <summary>
    /// The host, on its render thread with <paramref name="context"/> current: uploads wanted pictures for up to
    /// <paramref name="budgetMs"/> (at least one, however long it takes). Returns how many went up.
    /// </summary>
    public static int Run(GRContext context, double budgetMs)
    {
        if (context == null) return 0;
        _lastRun = Stopwatch.GetTimestamp();
        long start = _lastRun;
        int count = 0;
        while ((count == 0 || Stopwatch.GetElapsedTime(start).TotalMilliseconds < budgetMs) && Queue.TryDequeue(out var wanted))
        {
            var (image, mipmaps) = wanted;
            lock (Up)
                if (Up.TryGetValue(image, out var up) && (up == WithMipmaps || !mipmaps)) continue; // up already (asked for twice)
            // The texture made stays in Skia's cache under the picture's key, for its own draw to find; this handle goes.
            using (image.ToTextureImage(context, mipmaps)) { }
            lock (Up) Up.AddOrUpdate(image, mipmaps ? WithMipmaps : Yes);
            count++;
        }
        if (count > 0) context.Flush();
        return count;
    }
}
