using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MMUCS.Core.Diagnostics;

namespace MMUCS.Player.Rooms;

/// <summary>
/// The game view's rendered actor frames (<see cref="RoomSceneBuilder.SceneActors"/> with <c>frames</c>), each rendered on a
/// worker the first time it shows rather than on the thread that captures: a new frame of an animation took up to 25 ms
/// there (its cels composed in game pixels, its hi-res layer's tint images made), a hitch in a smooth walk. Until it's in,
/// the actor is drawn in its last frame (<see cref="StandIn"/>) where it is now; <see cref="Rendered"/> says when one's in.
/// Thread-safe.
/// </summary>
public sealed class ActorFrames
{
    /// <summary>The most frames kept: all go when there are more (a room's actors' frames come back in a few renders).</summary>
    public const int MaxKept = 512;

    private readonly Dictionary<string, RoomSceneBuilder.ActorImage> _images = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rendering = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (int Costume, RoomSceneBuilder.ActorImage Image, Placement Place)> _shown = [];

    /// <summary>
    /// Where an actor's frame was drawn: its origin in the room (<see cref="X"/>, <see cref="Y"/>), its picture's top left from there
    /// (<see cref="Left"/>, <see cref="Top"/>, room pixels) and its scale to the room across and down.
    /// </summary>
    public readonly record struct Placement(int Costume, float X, float Y, float Left, float Top, float Scale, float ScaleY);
    private int _generation;

    /// <summary>A frame was rendered (on a worker).</summary>
    public event Action Rendered;

    /// <summary>The frame rendered as <paramref name="key"/>, if it's in (null when it draws nothing).</summary>
    public bool TryGet(string key, out RoomSceneBuilder.ActorImage image)
    {
        lock (_images) return _images.TryGetValue(key, out image);
    }

    /// <summary>Renders the frame <paramref name="key"/> with <paramref name="render"/> on a worker, unless it's in or on its way.</summary>
    public void Render(string key, Func<RoomSceneBuilder.ActorImage> render)
    {
        int generation;
        lock (_images)
        {
            if (_images.ContainsKey(key) || !_rendering.Add(key)) return;
            generation = _generation;
        }
        _ = Task.Run(() =>
        {
            RoomSceneBuilder.ActorImage image = null;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { image = render(); }
            catch (Exception ex) { Log.Warn($"Game actor frame: {ex.Message}"); }
            lock (_images)
            {
                _rendering.Remove(key);
                if (generation != _generation) return;
                if (_images.Count >= MaxKept) _images.Clear();
                _images[key] = image;
            }
            double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (ms > 16) Log.Info($"Game actor frame {key}: rendered in {ms:F0} ms{(image?.Image is { } i ? $", {i.Width}×{i.Height}" : "")}{(image?.HiRes != null ? ", hi-res" : "")}");
            Rendered?.Invoke();
        });
    }

    /// <summary>
    /// How long an actor that's just put on a costume may be drawn in its last frame of the one before while the new one's
    /// cels are read or its frame rendered: long enough to hide a load, short enough not to look stuck.
    /// </summary>
    public const double MaxSwitchSeconds = 0.3;

    private readonly Dictionary<int, long> _switching = [];
    private int _standIns, _switches;

    /// <summary>
    /// How many actors were drawn as a stand-in since this was last asked (and starts counting again): the view captures
    /// again when one's frame comes in, as nothing else would until the game next changes.
    /// </summary>
    public int TakeStandIns() => System.Threading.Interlocked.Exchange(ref _standIns, 0); // actor → when it was first stood in for a costume just put on

    /// <summary>
    /// How many stand-ins of a costume before were given out since this was last asked (and starts counting again): the
    /// view holds its whole last frame for them, as the scripts change more than the one actor with a costume (Van Helgen
    /// hidden as Guybrush puts on the glove slap, which draws them both), so his last pose in the new scene isn't the picture.
    /// </summary>
    public int TakeSwitches() => System.Threading.Interlocked.Exchange(ref _switches, 0);

    /// <summary>
    /// What <paramref name="actor"/>, in <paramref name="costume"/>, is drawn as while its frame is on its way: its last frame
    /// shown, in that costume, or, for up to <see cref="MaxSwitchSeconds"/>, in the costume before; else null.
    /// </summary>
    public RoomSceneBuilder.ActorImage StandIn(int actor, int costume)
    {
        lock (_images)
        {
            if (!_shown.TryGetValue(actor, out var shown)) return null;
            if (shown.Costume == costume) return shown.Image;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!_switching.TryGetValue(actor, out long since)) _switching[actor] = since = now;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(since, now).TotalSeconds >= MaxSwitchSeconds) return null;
            System.Threading.Interlocked.Increment(ref _switches);
            return shown.Image;
        }
    }

    /// <summary>
    /// Notes the frame <paramref name="actor"/> is shown in and how it's drawn (<paramref name="left"/>, <paramref name="top"/>: its
    /// picture's top left from its origin at <paramref name="x"/>, <paramref name="y"/>); a stand-in isn't its own: its last frame stays as it was.
    /// </summary>
    public void Shown(int actor, int costume, RoomSceneBuilder.ActorImage image, bool standIn = false, float x = 0, float y = 0, float left = 0, float top = 0,
        float scale = 1, float scaleY = 1)
    {
        if (standIn)
        {
            System.Threading.Interlocked.Increment(ref _standIns);
            return;
        }
        lock (_images)
        {
            _shown[actor] = (costume, image, new Placement(costume, x, y, left, top, scale, scaleY));
            _switching.Remove(actor);
        }
    }

    /// <summary>
    /// Where and how <paramref name="actor"/>'s last frame was drawn: its costume, the place of its origin in the room, its
    /// picture's place from there and its scale to the room, so a stand-in is drawn as it was (a smoothly scaled frame fitted
    /// over the engine's picture too, not scaled about its origin, which moved the boat's pieces in room 10 as each new frame came in). A costume just put on can be drawn at another
    /// scale (Guybrush's pick-up, at 255 where he walks at 207) and from another place (his slap on Bill's back, a costume
    /// drawn from the room's middle with its cels placed about it).
    /// </summary>
    public Placement? ShownAt(int actor)
    {
        lock (_images) return _shown.TryGetValue(actor, out var shown) ? shown.Place : null;
    }

    /// <summary>Keeps a frame rendered elsewhere (in the capture) as <paramref name="key"/>.</summary>
    public void Add(string key, RoomSceneBuilder.ActorImage image)
    {
        lock (_images)
        {
            if (_images.Count >= MaxKept) _images.Clear();
            _images[key] = image;
        }
    }

    /// <summary>Forgets every frame, and those being rendered (the mods were read again, or the view's way of rendering changed).</summary>
    public void Clear()
    {
        lock (_images)
        {
            _images.Clear();
            _shown.Clear();
            _switching.Clear();
            _generation++;
        }
    }
}
