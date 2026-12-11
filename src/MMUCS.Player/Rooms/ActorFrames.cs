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
    private readonly Dictionary<int, (int Costume, RoomSceneBuilder.ActorImage Image)> _shown = [];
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
            try { image = render(); }
            catch (Exception ex) { Log.Warn($"Game actor frame: {ex.Message}"); }
            lock (_images)
            {
                _rendering.Remove(key);
                if (generation != _generation) return;
                if (_images.Count >= MaxKept) _images.Clear();
                _images[key] = image;
            }
            Rendered?.Invoke();
        });
    }

    /// <summary>The last frame shown for <paramref name="actor"/> while it wore <paramref name="costume"/>, or null.</summary>
    public RoomSceneBuilder.ActorImage StandIn(int actor, int costume)
    {
        lock (_images) return _shown.TryGetValue(actor, out var shown) && shown.Costume == costume ? shown.Image : null;
    }

    /// <summary>Notes the frame <paramref name="actor"/> is shown in.</summary>
    public void Shown(int actor, int costume, RoomSceneBuilder.ActorImage image)
    {
        lock (_images) _shown[actor] = (costume, image);
    }

    /// <summary>Forgets every frame, and those being rendered (the mods were read again, or the view's way of rendering changed).</summary>
    public void Clear()
    {
        lock (_images)
        {
            _images.Clear();
            _shown.Clear();
            _generation++;
        }
    }
}
