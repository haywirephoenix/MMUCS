using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Imaging;
using MMUCS.Core.Media;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using MMUCS.Player.Text;
using MMUCS.Runtime;
using MMUCS.Runtime.Scripts;
using SkiaSharp;

namespace MMUCS.Player;

/// <summary>
/// Shows a <see cref="ScriptedGame"/>: <see cref="Capture"/> takes a <see cref="GameFrame"/> of it on the thread
/// that drives the game. The room is drawn as the engine draws it (<see cref="RoomScene"/>), from the room's
/// object slots as the scripts left them, placed by the camera; a new scene is built in the background when
/// the room or what it shows changes (<see cref="Changed"/> says when one is ready). The cursor is the object
/// image the scripts chose (<c>cursor image</c>), shown while the cursor is on and the game has the mouse.
/// The actors are drawn as the engine drew them in its last frame (<see cref="MMUCS.Runtime.Scripts.ActorTable.Pictures"/>).
/// The room is kept in palette indices (<see cref="IndexedRoom"/>), and it, the actors and the texts are drawn
/// in the colours on the screen (<see cref="ScriptVm.Palette"/>), coloured again when the scripts change them
/// (fades, lights, intensity), as the engine shows everything through its one palette.
/// While a script's video plays, its frames are decoded in the background and shown on the page instead,
/// with their text in <see cref="Text"/>.
/// </summary>
public sealed class ScriptedView
{
    public ScriptedView(ScriptedGame game)
    {
        Game = game;
        // A hi-res cel the frame held back for came in on a worker: capture again, on the thread that captures.
        var view = new WeakReference<ScriptedView>(this);
        void loaded()
        {
            if (!view.TryGetTarget(out var v)) HiResImages.Loaded -= loaded;
            else v.CelLoaded();
        }

        HiResImages.Loaded += loaded;
        _actorFrames.Rendered += CelLoaded;
        ModSheets.Decoder ??= HiResImages.DecodeSheet;
    }

    /// <summary>
    /// The game window's way: on entering a room its costumes (those kept in its file, and those on show) have their mod cels
    /// read and every hi-res cel loaded on workers, as much as fits in the cache, once the room is shown; so an animation's
    /// first frame seldom waits for its cels as it plays. The room shows once the cels on show are in, not the rest (a busy
    /// room's come to some 1.4 GB, which held it black for over half a second, and reading them alongside held up those on
    /// show). Off (the default), cels load as they're first drawn.
    /// </summary>
    public bool PreloadRooms { get; set; }

    /// <summary>
    /// Debug: hears a line for each capture that isn't a plain frame (black, held, or with an actor not drawn as it is), saying why.
    /// </summary>
    public Action<string> Trace { get; set; }

    private readonly List<string> _traced = [];

    private GameFrame Traced(GameFrame frame, string kind)
    {
        if (Trace != null && (kind != "frame" || _traced.Count > 0))
            Trace($"{kind} (room {Game.CurrentRoom}){(_traced.Count > 0 ? ": " + string.Join("; ", _traced) : "")}");
        _traced.Clear();
        return frame;
    }

    /// <summary>
    /// Actors' frames rendered on workers (<see cref="ActorFrames"/>), the game window's way: a new frame of an animation no
    /// longer holds up the capture, the actor shown in its last frame for the tick it takes. Off (the default), each is
    /// rendered in <see cref="Capture"/>, so a headless run's every capture has its actors as they are.
    /// </summary>
    public bool RenderActorsOnWorkers { get; set; }

    private readonly Dictionary<int, RoomModel> _rooms = [];
    private readonly Dictionary<(int Object, int Image), RgbaImage> _cursors = [];
    private readonly HashSet<int> _cursorsLoading = []; // objects whose images are loading
    private readonly Dictionary<string, RoomSceneBuilder.ActorImage> _actorImages = [];
    private readonly ActorFrames _actorFrames = new();
    private readonly Dictionary<ScreenText, SubtitleOverlay> _texts = [];
    /// <summary>Each talk line over an actor shown, and how far it's moved: the engine's camera less the camera shown when it first appeared.</summary>
    private readonly Dictionary<ScreenText, GamePoint> _textShifts = [];
    private SubtitleRenderer _textsBy;
    private string _sceneKey, _pendingKey;
    private sealed record Built(IndexedRoom Scene, int Room);
    private Built _built; // one reference, so a build on another thread hands both over at once
    private Built _upgrade; // a new room's hi-res scene, built while its low-res one is shown, waiting for its pictures to go up
    private string _upgradeKey; // the scene key whose low-res scene is shown while its hi-res one builds, or null
    private const double LowResSeconds = 0.25; // the longest a new room stays black for its hi-res pictures before its game pixels show
    private RoomScene _scene;
    private IndexedRoom _sceneOf;
    private int _sceneRoom = -1;
    private GameFrame _held; // the last whole frame shown, held while the next one's scene or blasted images load
    private int _heldRoom = -1;
    private ObjectImageMods _objectMods;
    private HiResMods _hiResMods;
    private readonly Dictionary<(int Object, int Image), HiResImage> _objectHiRes = [];
    private long _settlingSince; // when the frame first had a scene or blasted image loading (Stopwatch ticks), or 0
    private const double HoldSeconds = 0.5; // the longest the last frame is held for a scene or images of the same room
    private const double NewRoomSeconds = 15; // the longest a new room stays black for its images (some go on failing)
    private bool _toldNewRoom; // said that a new room showed before its images were all in
    private float _displayScale = HiResImages.DisplayScale; // the display scale the actors' frames were made for
    private System.Threading.SynchronizationContext _capturing; // the thread that captures (Changed goes there)
    private int _celPosted; // a capture for a loaded cel is on its way
    private int _arrived; // a cel or actor frame came in since the capture began
    private volatile bool _actorsWaiting; // the last capture drew an actor as a stand-in or from its cels in game pixels
    private byte[] _screen;

    /// <summary>How bright the scripts made each of <see cref="_screen"/>'s colours (<see cref="MMUCS.Runtime.Scripts.ScreenPalette.Intensity"/>), taken with it.</summary>
    private byte[] _screenIntensity;

    /// <summary>The room's light on each of <see cref="_screen"/>'s colours (<see cref="MMUCS.Runtime.Scripts.ScreenPalette.Light"/>), taken with it.</summary>
    private short[] _screenLight;
    private int _screenVersion = -1;
    private CutsceneFrame _cutscene;
    private SmushPlayer _cutsceneOf;
    private int _wantedFrame = -1, _shownFrame = -1;
    private bool _decoding;

    /// <summary>What a video's text (subtitles, credits) is drawn with; none without.</summary>
    public SubtitleRenderer Text { get; set; }

    public ScriptedGame Game { get; }

    /// <summary>A hi-res cel or an actor's frame came in (on a worker): a frame held back while they load is captured again.</summary>
    private void CelLoaded()
    {
        _arrived = 1;
        // Only when the frame shown is waiting for it: held, an actor drawn as a stand-in or in game pixels while its cels load.
        if ((_settlingSince == 0 && !_actorsWaiting) || _capturing is not { } capturing || System.Threading.Interlocked.Exchange(ref _celPosted, 1) == 1) return;
        capturing.Post(_ =>
        {
            _celPosted = 0;
            Changed?.Invoke();
        }, null);
    }

    /// <summary>The game file whose mods are drawn: none while the game's image mods are off.</summary>
    private string ModsOf => Game.GameFile;

    /// <summary>
    /// Reads the image mods again (after <see cref="ScriptedGame.ReloadMods"/>, or with image mods switched): the room
    /// is built again, and the actors, cursors and blasted objects drawn again, with the mods there are now.
    /// </summary>
    public void ReloadMods()
    {
        _objectMods = null;
        _hiResMods = null;
        lock (_cursors)
        {
            _cursors.Clear();
            _objectHiRes.Clear();
        }
        _actorImages.Clear();
        _actorFrames.Clear();
        _warmed.Clear();
        _preloadRoom = -1;
        HiResImages.ForgetWanted();
        _sceneKey = null;
        Changed?.Invoke();
    }

    /// <summary>A room scene or cursor image finished loading: capture again.</summary>
    public event Action Changed;

    /// <summary>The scene on show, in the colours on the screen when it was last captured, or null before the first one is built.</summary>
    public RoomScene Scene => _scene;

    /// <summary>The colours the last capture drew in (256 RGB triples), or null before one.</summary>
    public byte[] ScreenColours => _screen;

    /// <summary>A scene being built for what the game shows now (tests wait on it).</summary>
    public Task Building { get; private set; } = Task.CompletedTask;

    /// <summary>The object image being loaded (the cursor's or a blasted object's), if any (tests wait on it).</summary>
    public Task CursorLoading { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Whether the last capture wasn't the game as it is: black or held while a room's scene or images load, or an actor drawn
    /// as a stand-in or from its cels in game pixels while its hi-res ones load (tests capture again until it's false).
    /// </summary>
    public bool IsWaiting => _settlingSince != 0 || _actorsWaiting;

    /// <summary>What the game shows now, ready to draw on any thread.</summary>
    public GameFrame Capture()
    {
        var game = Game;
        if (!game.IsLoaded) return new GameFrame { IsRunning = false };
        if (game.IsVideoPlaying)
        {
            // A video covers everything (black while it loads).
            UpdateCutscene(game.Video);
            _cutscene?.Retain();
            return new GameFrame { IsRunning = game.IsPlaying, Cutscene = _cutscene, Room = RoomScene.Blank };
        }
        UpdateCutscene(null);
        _capturing ??= System.Threading.SynchronizationContext.Current;
        if (HiResImages.DisplayScale != _displayScale)
        {
            // Shown larger than before: the actors' frames made again, their hi-res cels at the size it needs.
            _displayScale = HiResImages.DisplayScale;
            _actorImages.Clear();
            _actorFrames.Clear();
            _warmed.Clear();
        }
        UpdateScene();
        Upgrade();
        UpdateColours();
        // Every layer of a frame is shown together: the room's scene, its actors' hi-res cels and the page's blasted objects,
        // stamps and texts are held as they were while a new scene or image loads, so the F1 menu's controls don't show over
        // black before its picture, nor the inventory's icons before its background (the cursor stays live). A room just
        // entered stays black until it's all in (up to NewRoomSeconds); in the room shown, the last frame is held up to
        // HoldSeconds, then what's in is shown (an actor whose hi-res cels are loading drawn from its cels in game pixels).
        int current = game.CurrentRoom;
        bool inRoom = _sceneRoom == current && current != 0;
        bool pending = _pendingKey != null;
        WarmCostumes();
        // Once the room's shown: before, its costumes' mods and cels, read and decoded all at once (Guybrush's 688 cels, the
        // room's variants of him), held up those on show, which the room waits for (room 13's map, 1.2 s black).
        if (_heldRoom == current) Preloading(current);
        if (pending && !inRoom)
        {
            Settling(true);
            return Traced(Black(), "black: scene building"); // a new room: black until its scene is built, as the engine shows it
        }

        // Black (not the window's empty stage) in room 0 or when the room's scene couldn't be built.
        RoomScene room = RoomScene.Blank, upper = null;
        var loading = new System.Runtime.CompilerServices.StrongBox<int>();
        System.Threading.Volatile.Write(ref _arrived, 0);
        if (inRoom)
        {
            bool showing = _held != null && _heldRoom == current; // the room's on screen: an actor with no frame yet is rendered here
            room = _scene.WithActors(SceneActors(_scene, game.Vm.Actors.Pictures, loading, showing));
            upper = game.Vm.Actors.UpperPictures.Count > 0
                ? new RoomScene { Width = _scene.Width, Height = _scene.Height, ZMasks = _scene.ZMasks, Palette = _scene.Palette, Fade = _scene.Fade, Light = _scene.Light, Actors = SceneActors(_scene, game.Vm.Actors.UpperPictures, loading, showing) }
                : null;
        }
        // The page's layers (the scene, blasted objects) hold any frame; the actors' cels and the room's preload hold only a room
        // just entered: in the room shown an actor whose cels are loading stays in its last frame, the rest of the picture going on.
        bool sameRoom = _held != null && _heldRoom == current;
        bool page = pending | BlastsLoading() | NotUploaded(current);
        _actorsWaiting = loading.Value > 0 | _actorFrames.TakeStandIns() > 0;
        if (_actorsWaiting && System.Threading.Volatile.Read(ref _arrived) == 1) CelLoaded(); // one came in while this capture drew
        bool actors = loading.Value > 0 | ActorsNotUploaded(room, upper);
        // A room entered between frames (the console) has no actors yet if its entry put them on in a script it started: shown
        // before its first frame (its scene built in time, its mods read cold), it showed bare and its preload found nothing on
        // show. Paused, it's shown as it is.
        bool entering = game.IsPlaying && game.Loop?.RoomJustEntered == true;
        // An actor that's just put on a costume whose frame is on its way: the whole last frame is held (up to
        // ActorFrames.MaxSwitchSeconds), as the scripts change the scene round it with the costume.
        bool switching = _actorFrames.TakeSwitches() > 0;
        bool settling = page || (!sameRoom && (actors || entering)) || (sameRoom && switching);
        Settling(settling);
        if (settling)
        {
            double waited = System.Diagnostics.Stopwatch.GetElapsedTime(_settlingSince).TotalSeconds;
            if (waited < (sameRoom ? HoldSeconds : NewRoomSeconds))
                return sameRoom ? Traced(Held(), $"held: {(pending ? "scene building " : "")}{(page ? "page " : "")}{(switching ? "costume switch " : "")}") : Traced(Black(), $"black: new room{(page ? ", page" : "")}{(actors ? ", actors" : "")}{(entering ? ", entering" : "")}");
            if (!sameRoom && !_toldNewRoom)
            {
                _toldNewRoom = true;
                Log.Warn($"Game room {current}: shown after {NewRoomSeconds} s with images still loading ({loading.Value} actors' cels)");
            }
        }
        var shifts = new List<GamePoint>();
        var frame = new GameFrame
        {
            IsRunning = game.IsPlaying,
            Room = room,
            UpperActors = upper,
            Blasts = [.. BlastFrames(), .. StampFrames()],
            Camera = game.Camera,
            PageOnly = game.IsPageOnly,
            Texts = ScreenTexts(overActor: false),
            RoomTexts = ScreenTexts(overActor: true, shifts),
            RoomTextShifts = shifts,
            Cursor = CursorFrame(),
        };
        (_held, _heldRoom) = (frame, current);
        return Traced(frame, "frame");
    }

    /// <summary>
    /// Puts a new room's hi-res scene in place of the low-res one shown while it built, once its pictures are on the GPU
    /// (<see cref="GpuUploads"/>), so the frames go on meanwhile rather than holding for the upload.
    /// </summary>
    private void Upgrade()
    {
        if (_upgradeKey != _sceneKey) (_upgrade, _upgradeKey) = (null, null); // the scene's changed since: its own build has the hi-res pictures
        if (_upgrade is not { } upgrade) return;
        bool up = true;
        foreach (var picture in upgrade.Scene.Pictures()) up &= GpuUploads.IsUp(picture);
        if (!up) return;
        _built = upgrade;
        (_upgrade, _upgradeKey) = (null, null);
    }

    /// <summary>Notes when the frame started waiting for something to load (or that it isn't waiting).</summary>
    private void Settling(bool settling)
    {
        if (!settling) (_settlingSince, _toldNewRoom) = (0, false);
        else if (_settlingSince == 0) _settlingSince = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    /// <summary>The last whole frame again, with the cursor where it is now.</summary>
    private GameFrame Held() => new()
    {
        IsRunning = Game.IsPlaying,
        Room = _held.Room,
        UpperActors = _held.UpperActors,
        Blasts = _held.Blasts,
        Camera = _held.Camera,
        PageOnly = _held.PageOnly,
        RoomTextShifts = _held.RoomTextShifts,
        Texts = _held.Texts,
        RoomTexts = _held.RoomTexts,
        Cursor = CursorFrame(),
    };

    /// <summary>A black page with only the cursor on it.</summary>
    private GameFrame Black() => new()
    {
        IsRunning = Game.IsPlaying,
        Room = RoomScene.Blank,
        Camera = Game.Camera,
        PageOnly = Game.IsPageOnly,
        Cursor = CursorFrame(),
    };

    /// <summary>Whether a blasted object's image is still loading (starting its load if it hasn't started).</summary>
    private bool BlastsLoading()
    {
        var vm = Game.Vm;
        bool loading = false;
        foreach (var b in vm.BlastObjects)
        {
            bool have;
            lock (_cursors) have = _cursors.ContainsKey((b.Object, b.Image));
            if (have) continue;
            int room = vm.State.Objects.IsObject(b.Object) ? vm.State.Objects.Room(b.Object) : 0;
            ObjectImage(b.Object, room, b.Image);
            loading = true;
        }
        return loading;
    }

    /// <summary>
    /// Whether a hi-res picture of the room's new scene, or of an object blasted on the page, isn't on the GPU yet
    /// (<see cref="GpuUploads"/>): the frame is held while it goes up, so its first draw doesn't stall a frame.
    /// </summary>
    private bool NotUploaded(int room)
    {
        if (!GpuUploads.Active) return false;
        bool waiting = false;
        if (_built is { } built && built.Room == room)
            foreach (var picture in built.Scene.Pictures()) waiting |= !GpuUploads.IsUp(picture);
        foreach (var b in Game.Vm.BlastObjects)
        {
            HiResImage hiRes;
            lock (_cursors) hiRes = _objectHiRes.GetValueOrDefault((b.Object, b.Image));
            if (hiRes != null) waiting |= !GpuUploads.IsUp(hiRes.Image);
        }
        return waiting;
    }

    /// <summary>Whether a picture of the actors on show (their own, and their hi-res cels') isn't on the GPU yet (asking for it), so a room's first frame doesn't stall drawing them.</summary>
    private static bool ActorsNotUploaded(RoomScene scene, RoomScene upper)
    {
        if (!GpuUploads.Active) return false;
        return NotUploaded(scene?.Actors) | NotUploaded(upper?.Actors);
    }

    private static bool NotUploaded(IReadOnlyList<SceneActor> actors)
    {
        bool waiting = false;
        for (int i = 0; actors != null && i < actors.Count; i++)
        {
            var a = actors[i];
            waiting |= !GpuUploads.IsUp(a.Image) | !GpuUploads.IsUp(a.Shadow) | !GpuUploads.IsUp(a.Light);
            if (a.HiRes is { } hiRes)
                foreach (var picture in hiRes.Pictures()) waiting |= !GpuUploads.IsUp(picture);
        }
        return waiting;
    }

    private int _preloadRoom = -1;
    private List<int> _roomCostumes; // the costumes kept in the room's file, once a worker has listed them (and read their mods)
    private readonly HashSet<int> _preloaded = []; // costumes whose cels are asked for (or that have none, or don't fit)
    private readonly List<(AkosHiResCel Cel, int Level)> _preloadCels = [];
    private long _preloadBytes;
    private bool _preloadDone;

    /// <summary>The share of the hi-res cache a room's costumes may fill when it's entered: the rest load as they're drawn.</summary>
    private const double PreloadShare = 0.75;

    /// <summary>
    /// Whether the costumes of <paramref name="room"/> (<see cref="PreloadRooms"/>) are still being read or their hi-res cels
    /// loaded: the costumes on show first, then those kept in the room's file, each whole while they fit in the cache's
    /// <see cref="PreloadShare"/>. Started the first time it's asked for a room, once it's shown. Nothing waits on it: its cels
    /// load behind those a frame asks for (warmed), so the ones on show come first.
    /// </summary>
    private bool Preloading(int room)
    {
        var store = Game.Scripts;
        if (!PreloadRooms || room == 0 || store?.CostumeMods is not { Mods.Count: > 0 }) return false; // no costume mods: nothing to load
        if (room != _preloadRoom)
        {
            (_preloadRoom, _roomCostumes, _preloadBytes, _preloadDone) = (room, null, 0, false);
            _preloaded.Clear();
            _preloadParsing.Clear();
            _preloadChecked = 0;
            _preloadCels.Clear();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            // Listed off this thread (a room can keep sixty); their mods' cels read once the preload's done (ReadAhead).
            _ = Task.Run(() => store.RoomCostumes(room)).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && _preloadRoom == room) _roomCostumes = t.Result;
            }, TaskScheduler.Default);
            _preloadStarted = started;
        }
        if (_preloadDone)
        {
            if (_readAheadRoom != room && _roomCostumes is { } listed) ReadAhead(room, listed);
            // A costume locked since (a room's script locking its own as it opens): loaded too, the room going on meanwhile.
            foreach (int n in Game.Vm.State.LockedCostumes)
                if (!_preloaded.Contains(n))
                {
                    _preloadDone = false;
                    break;
                }
            if (_preloadDone) return false;
        }
        bool waiting = false;
        long budget = (long)(HiResImages.MaxBytes * PreloadShare);
        var vm = Game.Vm;
        // The costumes on show, then those the game holds locked (the verb coin, Guybrush). Not the rest of the room's: which
        // its scripts put on can hang on the game's state (room 13's Guybrush is costume 64, or 65 tarred and feathered), and
        // all of them came to 451 cels, a GB; one put on later loads as it's drawn, the actor in its last frame meanwhile.
        // A locked one neither on show nor the room's is loaded behind the room (Guybrush, on the title). Each costume's
        // cels at the size the largest actor in it shows them (HiResImages.LevelFor): the map's tiny Guybrush, much smaller.
        // An actor off the screen (room 15's actor 17 at 0,0, costume 83's 142 MB) isn't: loaded as it comes into view.
        // A locked one off the screen still at its actor's scale (not whole: Guybrush's, 532 MB).
        var (scales, offScreen) = (new Dictionary<int, int>(), new Dictionary<int, int>());
        var view = CameraView();
        foreach (var p in vm.Actors.Pictures.Concat(vm.Actors.UpperPictures))
            if (p.Costume?.Number is int c and > 0)
            {
                var into = RoomSceneBuilder.InView(p, view) ? scales : offScreen;
                into[c] = Math.Max(into.GetValueOrDefault(c), p.Scale);
            }
        var locked = vm.State.LockedCostumes.ToArray();
        foreach (int n in scales.Keys.Concat(locked))
        {
            if (n <= 0 || _preloaded.Contains(n)) continue;
            bool behind = Array.IndexOf(locked, n) >= 0 && !scales.ContainsKey(n) && _roomCostumes?.Contains(n) != true;
            int scale = scales.TryGetValue(n, out int shown) ? shown : offScreen.GetValueOrDefault(n, 255);
            // Made on a worker if it isn't yet: parsing a costume takes a capture's time (Guybrush's, 20 ms).
            if (!store.TryCostume(n, out var costume))
            {
                if (_preloadParsing.Add(n)) _ = Task.Run(() => store.Costume(n));
                waiting |= !behind;
                continue;
            }
            if (costume is { ModsPending: true })
            {
                waiting |= !behind; // its mods' cels are being read
                continue;
            }
            _preloaded.Add(n);
            if (costume?.Data?.ModCels is not { } cels) continue;
            // Drawn below HiResMinScale it's drawn from its cels in game pixels: none of its hi-res cels wanted (room 13's map
            // Guybrush, a thousand). One that grows past it later loads them as it's drawn, its last frame standing in meanwhile.
            if (scale < HiResMinScale) continue;
            long bytes = 0;
            foreach (var cel in cels.Values)
                if (cel.HiRes is { } h) bytes += ((long)h.Width * h.Height * h.Scale * h.Scale * 4) >> (2 * HiResImages.LevelFor(h, scale));
            if (bytes == 0 || _preloadBytes + bytes > budget) continue; // too much for the cache: loaded as it's drawn
            _preloadBytes += bytes;
            foreach (var cel in cels.Values)
                if (cel.HiRes != null)
                {
                    int level = HiResImages.LevelFor(cel.HiRes, scale);
                    HiResImages.Want(cel.HiRes, level, warm: true);
                    if (!behind) _preloadCels.Add((cel.HiRes, level));
                }
        }
        // Checked on from the first not in last time: one looked up checks its file now and then (each of a room's thousand).
        if (!waiting)
            for (; _preloadChecked < _preloadCels.Count; _preloadChecked++)
                if (!HiResImages.TryCel(_preloadCels[_preloadChecked].Cel, _preloadCels[_preloadChecked].Level, out _, warm: true))
                {
                    waiting = true;
                    break;
                }
        if (!waiting)
        {
            _preloadDone = true;
            if (_preloadTold != room) Log.Info($"Game room {room}: {_preloaded.Count} costumes, {_preloadCels.Count} hi-res cels ({_preloadBytes >> 20} MB) in, " +
                     $"{System.Diagnostics.Stopwatch.GetElapsedTime(_preloadStarted).TotalSeconds:F1} s after entering");
            _preloadTold = room;
        }
        return waiting;
    }

    private int _readAheadRoom = -1;

    /// <summary>
    /// The mods' cels of <paramref name="room"/>'s other costumes (<paramref name="costumes"/>, those its scripts may put on)
    /// read on a worker one at a time, so one put on later is ready: not as the room's entered, when they were read all at
    /// once (room 15's four, 0.6 s each) beside the frames on show.
    /// </summary>
    private void ReadAhead(int room, List<int> costumes)
    {
        _readAheadRoom = room;
        var store = Game.Scripts;
        _ = Task.Run(async () =>
        {
            foreach (int n in costumes)
            {
                if (_preloadRoom != room) return;
                if (store.TryCostume(n, out _)) continue; // made already (on show, or read before)
                var costume = store.Costume(n);
                while (costume is { ModsPending: true } && _preloadRoom == room)
                {
                    await Task.Delay(50);
                    store.TryCostume(n, out costume);
                }
            }
        });
    }

    private long _preloadStarted;
    private int _preloadTold = -1; // the room whose preload was logged (once: a costume locked later loads behind it)
    private readonly HashSet<int> _preloadParsing = []; // costumes a worker was asked to make for the preload
    private int _preloadChecked; // the preload's cels up to here are in

    private readonly HashSet<(int Costume, int Cel)> _warmed = []; // costumes (cel -1) whose every cel was asked for

    /// <summary>How many cels either side of one on show are loaded and sent to the GPU ahead: an animation's cels are mostly numbered together.</summary>
    private const int WarmAround = 12;

    /// <summary>
    /// Loads hi-res cels of the costumes on show ahead of their being drawn, on workers (<see cref="HiResImages.Want"/>), so a
    /// walk's or a talk's next cels are in before they're needed rather than each holding up its first frame: every cel of a
    /// costume whose cels fit easily in the cache, else the cels numbered near the ones on show (a 4× costume's every cel
    /// can come to a GB, more than the cache, and loading them all would push out the ones being drawn).
    /// </summary>
    private void WarmCostumes()
    {
        ProtectCostumes();
        Warm(Game.Vm.Actors.Pictures);
        Warm(Game.Vm.Actors.UpperPictures);
        if (_warmed.Count > 20000) _warmed.Clear();
    }

    /// <summary><see cref="WarmCostumes"/> for one list of pictures (walked by index: each capture, a foreach over the list made garbage).</summary>
    private void Warm(IReadOnlyList<ActorPicture> pictures)
    {
        for (int i = 0; i < pictures.Count; i++)
        {
            var p = pictures[i];
            if (p.Costume is not { ModsPending: false, Data.ModCels: { } cels } costume) continue;
            if (p.Scale < HiResMinScale) continue; // drawn from its cels in game pixels: no hi-res cels to warm
            // Every cel at the size this actor shows them (HiResImages.LevelFor): asked for again at another size.
            if (_warmed.Add((costume.Number, -1 - CostumeLevel(cels, p.Scale))))
            {
                long bytes = 0;
                foreach (var cel in cels.Values)
                    if (cel.HiRes is { } h) bytes += ((long)h.Width * h.Height * h.Scale * h.Scale * 4) >> (2 * HiResImages.LevelFor(h, p.Scale));
                if (bytes > 0 && bytes <= HiResImages.MaxBytes / 4)
                    foreach (var cel in cels.Values)
                        if (cel.HiRes != null) HiResImages.Want(cel.HiRes, HiResImages.LevelFor(cel.HiRes, p.Scale), warm: true);
            }
            // The cels numbered near those on show: loaded if they aren't, and sent to the GPU once they are (only these: a
            // room's preloaded cels are more than its texture cache holds), so an animation's next cel is up before it's drawn.
            foreach (var placed in p.Frame?.Cels ?? [])
                for (int n = placed.Cel - WarmAround; n <= placed.Cel + WarmAround; n++)
                {
                    if (!cels.TryGetValue(n, out var cel) || cel.HiRes == null) continue;
                    if (HiResImages.TryCel(cel.HiRes, HiResImages.LevelFor(cel.HiRes, p.Scale), out var image, warm: true) && image != null && GpuUploads.Active)
                        GpuUploads.Want(image);
                }
        }
    }

    /// <summary>
    /// The level (<see cref="HiResImages.LevelFor"/>) a costume's cels are shown at by an actor at <paramref name="scale"/>: its
    /// first hi-res cel's, whose scale is found once for the costume's cels (asked each capture: looking through them made garbage).
    /// </summary>
    private static int CostumeLevel(IReadOnlyDictionary<int, AkosModCel> cels, int scale) =>
        scale >= 255 ? 0 : HiResImages.LevelFor(CelScales.GetValue(cels, static c =>
        {
            foreach (var (_, cel) in c)
                if (cel.HiRes != null) return new System.Runtime.CompilerServices.StrongBox<int>(cel.HiRes.Scale);
            return new System.Runtime.CompilerServices.StrongBox<int>(1);
        }).Value, scale);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyDictionary<int, AkosModCel>, System.Runtime.CompilerServices.StrongBox<int>> CelScales = [];

    private readonly HashSet<int> _protectedCostumes = [];
    private readonly HashSet<int> _protectNow = []; // ProtectCostumes's costumes, made again each capture in the same set
    private int _protectRetry; // captures until costumes whose mods weren't in yet are looked at again (0: none waiting)

    /// <summary>
    /// Has the hi-res cache keep the cels of the costumes on show and those the game holds (<see cref="HiResImages.Protect"/>):
    /// Guybrush's, the verb coin's. Told again when they change, and once each costume's mods are in.
    /// </summary>
    private void ProtectCostumes()
    {
        var vm = Game.Vm;
        var store = Game.Scripts;
        if (store?.CostumeMods is not { Mods.Count: > 0 }) return;
        var now = _protectNow;
        now.Clear();
        foreach (int n in vm.State.LockedCostumes) now.Add(n);
        for (int i = 0; i < vm.Actors.Pictures.Count; i++) if (vm.Actors.Pictures[i].Costume is { } c) now.Add(c.Number);
        for (int i = 0; i < vm.Actors.UpperPictures.Count; i++) if (vm.Actors.UpperPictures[i].Costume is { } c) now.Add(c.Number);
        if (now.SetEquals(_protectedCostumes) && (_protectRetry == 0 || --_protectRetry > 0)) return;
        var folders = new List<string>();
        var known = new HashSet<int>();
        foreach (int n in now)
            if (store.TryCostume(n, out var costume) && costume is { ModsPending: false })
            {
                known.Add(n);
                if (costume.Data?.ModCels?.Values.FirstOrDefault(c => c.HiRes != null) is { } cel) folders.Add(System.IO.Path.GetDirectoryName(cel.HiRes.File));
            }
        HiResImages.Protect(folders);
        _protectedCostumes.Clear();
        _protectedCostumes.UnionWith(now);
        // One whose mods aren't in yet (or that isn't made) is looked at again a little later.
        _protectRetry = known.Count < now.Count ? 30 : 0;
    }

    /// <summary>The video frames being decoded (tests wait on it).</summary>
    public Task Decoding { get; private set; } = Task.CompletedTask;

    /// <summary>Keeps decoding the frame the video's clock is at; drops the picture when the video is over.</summary>
    private void UpdateCutscene(SmushPlayer video)
    {
        if (!ReferenceEquals(video, _cutsceneOf))
        {
            _cutscene?.Release();
            _cutscene = null;
            _cutsceneOf = video;
            _shownFrame = -1;
        }
        if (video == null) return;
        _wantedFrame = video.FrameAt(Game.VideoTime);
        if (!_decoding && _wantedFrame != _shownFrame) Decoding = Decode(video);
    }

    /// <summary>Decodes the wanted frame on a worker, one at a time, going on while a newer one is wanted.</summary>
    private async Task Decode(SmushPlayer video)
    {
        _decoding = true;
        try
        {
            while (ReferenceEquals(video, _cutsceneOf) && _wantedFrame >= 0 && _wantedFrame != _shownFrame)
            {
                int index = _wantedFrame;
                bool havePicture = _cutscene != null;
                // Voice mode 0 (speech only) shows no subtitles over the videos either (ScummVM's SMUSH channel flag 0).
                var text = Game.Vm?.State[EngineVars.VoiceMode] == 0 ? null : Text;
                // Null when the picture didn't change (held shots, frames that only play sound).
                var picture = await Task.Run(() =>
                {
                    video.ShowFrame(index);
                    return havePicture && !video.PictureChanged ? null : CutsceneFrame.From(video, text);
                });
                if (!ReferenceEquals(video, _cutsceneOf))
                {
                    picture?.Release();
                    return;
                }
                if (picture != null)
                {
                    _cutscene?.Release();
                    _cutscene = picture;
                }
                _shownFrame = index;
                if (picture != null) Changed?.Invoke();
            }
        }
        catch (Exception ex) { Log.Warn($"Game video frame {_wantedFrame}: {ex.Message}"); }
        finally { _decoding = false; }
    }

    // The objects drawn (and their states) at the last capture and this one, and the scene key they made: a capture whose
    // objects are as they were makes nothing (the key, a string of them all, was made every capture).
    private List<(int Id, int State)> _drawnNow = [], _drawnLast = [];
    private int _drawnRoom;
    private string _drawnKey;

    /// <summary>Starts a new scene when the room, or a drawn object or its image, changed.</summary>
    private void UpdateScene()
    {
        var vm = Game.Vm;
        int room = vm.CurrentRoom;
        if (room == 0) return;
        _drawnNow.Clear();
        var objects = vm.RoomObjects;
        for (int i = 0; i < objects.Count; i++)
        {
            int id = objects[i].Id;
            if (vm.IsDrawn(id)) _drawnNow.Add((id, vm.LocalState(id)));
        }
        if (room == _drawnRoom && _drawnKey != null && (_drawnKey == _sceneKey || _drawnKey == _pendingKey) &&
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_drawnNow).SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_drawnLast)))
            return;
        var drawn = new Dictionary<int, int>();
        foreach (var (id, state) in _drawnNow) drawn[id] = state;
        string key = room + ":" + string.Join(",", drawn.Select(kv => $"{kv.Key}/{kv.Value}"));
        (_drawnRoom, _drawnKey) = (room, key);
        (_drawnLast, _drawnNow) = (_drawnNow, _drawnLast);
        if (key == _sceneKey || key == _pendingKey) return;
        if (RoomModelOf(room) is not { } model) return;

        _pendingKey = key;
        // Each object's state worked out here, on the game's thread, so the build can run wholly on a worker.
        var scripts = Game.Scripts;
        var states = new Dictionary<RoomObject, int>();
        foreach (var o in model.Objects) states[o] = drawn.GetValueOrDefault(scripts.ObjectId(o.Name));
        Building = Build(model, o => states.GetValueOrDefault(o), key, room);
    }

    private async Task Build(RoomModel model, Func<RoomObject, int> stateOf, string key, int room)
    {
        try
        {
            _objectMods ??= ObjectImageMods.Load(ModsOf);
            _hiResMods ??= HiResMods.Load(ModsOf);
            // On a worker throughout: run here, its steps between awaits (the z-plane masks, palette mods' images) would
            // come back to the window's thread and hold up its frames, a hitch in a moving camera.
            var (objectMods, hiResMods) = (_objectMods, _hiResMods);
            // A mod image's shadow is darkened by the game's shadow tables as they are now, as the costumes' are.
            byte[] shadowTables = [.. Game.Vm.Palette.ShadowFactors];
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Task<IndexedRoom> Make(HiResMods hiRes) => Task.Run(async () =>
                (await RoomSceneBuilder.BuildIndexedAsync(model, stateOf, mods: objectMods, shadowTables: shadowTables, hiRes: hiRes)).Prepare());
            var full = Make(hiResMods);
            // A new room with hi-res pictures: its scene in the game's pixels too, built alongside (its images are quick), and
            // shown if the hi-res one isn't in by LowResSeconds; the hi-res one takes its place when it's in and on the GPU.
            if (room != _sceneRoom && await Task.Run(() => hiResMods.HasRoom(model)))
            {
                var low = Make(null);
                if (await Task.WhenAny(full, low) == low && low.IsCompletedSuccessfully)
                {
                    var left = TimeSpan.FromSeconds(LowResSeconds) - System.Diagnostics.Stopwatch.GetElapsedTime(started);
                    if (left > TimeSpan.Zero) await Task.WhenAny(full, Task.Delay(left));
                    if (!full.IsCompleted && _pendingKey == key)
                    {
                        _built = new Built(low.Result, room);
                        (_sceneKey, _pendingKey, _upgrade, _upgradeKey) = (key, null, null, key);
                        Trace?.Invoke($"low-res scene shown while its hi-res pictures load (room {room})");
                        Changed?.Invoke();
                    }
                }
            }
            var scene = await full;
            foreach (var problems in new[] { _objectMods.Problems, _hiResMods.Problems })
                lock (problems)
                {
                    foreach (var problem in problems) Log.Warn($"Object mods: {problem}");
                    problems.Clear();
                }
            if (_pendingKey == null && _sceneKey == key && _upgradeKey == key)
            {
                _upgrade = new Built(scene, room); // shown in place of the low-res scene once its pictures are up (Upgrade)
                Changed?.Invoke();
                return;
            }
            if (_pendingKey != key) return; // something newer is on its way
            _built = new Built(scene, room);
            (_sceneKey, _pendingKey, _upgrade, _upgradeKey) = (key, null, null, null);
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn($"Game room {room}: {ex.Message}");
            if (_pendingKey == key) _pendingKey = null;
            _sceneKey = key; // don't try the same again every frame
        }
    }

    /// <summary>
    /// Takes the screen's colours when they changed, and gives the room them when they or the room did. The
    /// room and the actors are index images drawn through the colours (<see cref="IndexedRoom.Paletted"/>), so a
    /// change (a fade, a flickering fire every frame) costs a palette strip; it drops the texts, made in the old colours.
    /// </summary>
    private void UpdateColours()
    {
        var palette = Game.Vm.Palette;
        if (_screen == null || palette.Version != _screenVersion)
        {
            _screen = palette.Snapshot();
            _screenIntensity = (byte[])palette.Intensity.Clone();
            _screenLight = (short[])palette.Light.Clone();
            _screenVersion = palette.Version;
            _texts.Clear();
            _sceneOf = null;
        }
        if (_built is { } built && !ReferenceEquals(built.Scene, _sceneOf))
        {
            _scene = built.Scene.Paletted(_screen, _screenIntensity, _screenLight);
            _sceneOf = built.Scene;
            _sceneRoom = built.Room;
        }
    }

    /// <summary>
    /// The texts the last frame drew, in the screen's colours and <see cref="Text"/>'s fonts, each made once
    /// while it's shown (old ones are left to the finalizer: a frame may still be drawing one).
    /// </summary>
    /// <remarks>
    /// With <paramref name="shifts"/>, each text's shift (<see cref="GameFrame.RoomTextShifts"/>) is added to it:
    /// the engine places a talk line on the screen once, over the actor's head, where it stays while the camera
    /// moves, so its shift is taken when it first appears (putting it over the head where the camera shown is
    /// then) and kept. Taken every frame, the engine camera's steps against the smooth camera's glide shook it.
    /// </remarks>
    private List<SubtitleOverlay> ScreenTexts(bool overActor, List<GamePoint> shifts = null)
    {
        var texts = Game.Vm.ScreenTexts;
        if (shifts != null && _textShifts.Count > 0) ForgetTextShifts(texts);
        if (texts.Count == 0 || Text == null) return [];
        if (_screen == null) return [];
        if (!ReferenceEquals(_textsBy, Text) || _texts.Count > 256)
        {
            _texts.Clear();
            _textsBy = Text;
        }
        var list = new List<SubtitleOverlay>(texts.Count);
        foreach (var t in texts)
        {
            if (t.OverActor != overActor) continue;
            if (!_texts.TryGetValue(t, out var overlay))
            {
                var flags = (t.Center ? Core.Smush.SmushTextFlags.Center : 0) | (t.Wrap ? Core.Smush.SmushTextFlags.Wrap : 0);
                overlay = Text.BuildText(new Core.Smush.SmushText { X = t.X, Y = t.Y, Flags = flags, Font = t.Charset, Color = t.Color, Text = t.Text },
                    _screen, (int)GameState.PageSize.Width, (int)GameState.PageSize.Height, Game.Vm.ViewSides);
                _texts[t] = overlay;
            }
            if (overlay == null) continue;
            list.Add(overlay);
            if (shifts == null) continue;
            if (!_textShifts.TryGetValue(t, out var shift))
                _textShifts[t] = shift = new(Game.EngineCamera.X - Game.Camera.X, Game.EngineCamera.Y - Game.Camera.Y);
            shifts.Add(shift);
        }
        return list;
    }

    /// <summary>Drops the shifts of talk lines no longer shown.</summary>
    private void ForgetTextShifts(IReadOnlyList<ScreenText> shown)
    {
        List<ScreenText> gone = null;
        foreach (var t in _textShifts.Keys)
            if (!shown.Contains(t)) (gone ??= []).Add(t);
        if (gone != null) foreach (var t in gone) _textShifts.Remove(t);
    }

    /// <summary>
    /// A debug view: each actor keeps the animation frame it had when this was switched on (per costume), while it
    /// still moves, turns and scales, to tell a walk's cel steps from its movement and scaling.
    /// </summary>
    public bool HoldActorFrames
    {
        get => _holdActorFrames;
        set
        {
            _holdActorFrames = value;
            _heldFrames.Clear();
        }
    }

    /// <summary>
    /// Actors rendered at full size and scaled as they're drawn (on by default), not through the engine's scale table,
    /// whose skipped rows and columns change at every scale step, so a figure walking towards or away from the camera
    /// flickers in shape; drawn from full size it scales evenly and keeps its detail.
    /// </summary>
    public bool FullSizeActors { get; set; } = true;

    /// <summary>
    /// The scale (of 255) below which an actor is drawn from its costume's cels in game pixels, not a mod's hi-res cels (0: hi-res at
    /// every scale). Any actor, whatever its costume: a small one shows little of its hi-res detail for the cels it costs.
    /// </summary>
    public int HiResMinScale { get; set; } = DefaultHiResMinScale;

    /// <summary><see cref="HiResMinScale"/> until it's set: hi-res cels from about three eighths of full size up.</summary>
    public const int DefaultHiResMinScale = 96;

    private bool _holdActorFrames;
    private readonly Dictionary<(int Actor, int Costume), AkosFrame> _heldFrames = [];

    /// <summary>The actors as the engine drew them in the last frame, each frame rendered once (in indices, for any colours) and kept while it's shown.</summary>
    private List<SceneActor> SceneActors(RoomScene scene, IReadOnlyList<ActorPicture> pictures, System.Runtime.CompilerServices.StrongBox<int> loading, bool showing = true)
    {
        if (_actorImages.Count > 512) _actorImages.Clear();
        if (_holdActorFrames) pictures = [.. pictures.Select(Held)];
        return RoomSceneBuilder.SceneActors(pictures, scene.ZMasks.Count, _actorImages, Game.ActorSlide, _screen, Game.Vm.Palette.ShadowFactors, indexed: true,
            shadowGains: Game.Vm.Palette.ShadowGains, fullSize: FullSizeActors, loading: loading, frames: RenderActorsOnWorkers ? _actorFrames : null,
            trace: Trace == null ? null : (actor, what) => _traced.Add($"actor {actor} {what}"), renderMissing: showing, view: CameraView(), hiResMinScale: HiResMinScale,
            shadowRanges: Game.Vm.Palette.ShadowRanges);
    }

    /// <summary>How far past the screen's edges an actor still counts as on it: its frames made before it walks in.</summary>
    private const int ViewMargin = 160;

    /// <summary>The room the screen shows, where the camera is and where it's going (the smooth camera trails the engine's), and <see cref="ViewMargin"/> round it.</summary>
    private SKRect CameraView()
    {
        var (now, target) = (Game.Camera, Game.CameraTarget);
        float half = (float)GameState.PageSize.Width / 2 + ViewMargin, halfDown = (float)GameState.PageSize.Height / 2 + ViewMargin;
        return new SKRect((float)Math.Min(now.X, target.X) - half, (float)Math.Min(now.Y, target.Y) - halfDown,
            (float)Math.Max(now.X, target.X) + half, (float)Math.Max(now.Y, target.Y) + halfDown);
    }

    /// <summary>The picture with the frame its actor had first in this costume while frames are held.</summary>
    private ActorPicture Held(ActorPicture p)
    {
        var id = (p.Actor, p.Costume.Number);
        if (!_heldFrames.TryGetValue(id, out var frame)) _heldFrames[id] = frame = p.Frame;
        return ReferenceEquals(frame, p.Frame) ? p
            : new ActorPicture(p.Actor, p.Costume, frame, p.Mirrored, p.Scale, p.X, p.Y, p.ZPlane, p.FromBox, p.FromX, p.FromY, p.Remap, p.ShadowMode, p.FromScale,
                p.BoxScaled, p.JustShown);
    }

    private readonly Dictionary<(int Slot, int Brightness), (object Source, SKImage Image)> _thumbnails = [];

    /// <summary>
    /// The save thumbnails the F1 menu stamped, on the page over its blasted objects: slot 0's from the menu's
    /// snapshot, the others from their save files, dimmed by the stamp's brightness. A slot without one shows
    /// nothing (the menu's frame stays empty).
    /// </summary>
    private List<FrameImage> StampFrames()
    {
        var stamps = Game.Vm.SaveStamps;
        if (stamps.Count == 0) return [];
        var list = new List<FrameImage>(stamps.Count);
        var page = GameState.PageOrigin;
        foreach (var stamp in stamps)
            if (Thumbnail(stamp.Slot, stamp.Brightness) is { } image)
                list.Add(new FrameImage(image, new GameRect(page.X + stamp.X, page.Y + stamp.Y, stamp.Width, stamp.Height)));
        return list;
    }

    private Task<byte[]> _thumbnailAwaited;

    /// <summary>A slot's thumbnail at a brightness, decoded once for each save written (its file's time) or snapshot taken.</summary>
    private SKImage Thumbnail(int slot, int brightness)
    {
        object source;
        if (slot == 0)
        {
            source = Game.Snapshot?.ThumbnailIfDrawn;
            // Drawn on a worker: the menu shows its frame empty until it's in, then is captured again.
            if (source == null && Game.Snapshot?.Thumbnail is { IsCompleted: false } drawing && !ReferenceEquals(drawing, _thumbnailAwaited))
            {
                _thumbnailAwaited = drawing;
                _ = drawing.ContinueWith(_ =>
                {
                    if (_capturing is { } capturing) capturing.Post(_ => Changed?.Invoke(), null);
                    else Changed?.Invoke();
                }, TaskScheduler.Default);
            }
        }
        else
        {
            string path = Game.Saves?.SlotPath(slot);
            source = path != null && System.IO.File.Exists(path) ? System.IO.File.GetLastWriteTimeUtc(path) : null;
        }
        var key = (slot, brightness);
        if (source == null) return null;
        if (_thumbnails.TryGetValue(key, out var cached) && Equals(cached.Source, source)) return cached.Image;
        byte[] png = slot == 0 ? (byte[])source : Game.Saves.SlotThumbnail(slot);
        SKImage image = null;
        if (png != null)
        {
            using var decoded = SKImage.FromEncodedData(png);
            if (decoded != null) image = Dimmed(decoded, Math.Clamp(brightness, 0, 255) / 255f);
        }
        // The image replaced isn't disposed: a frame drawn on another thread may still hold it.
        _thumbnails[key] = (source, image);
        return image;
    }

    private static SKImage Dimmed(SKImage image, float brightness)
    {
        using var surface = SKSurface.Create(new SKImageInfo(image.Width, image.Height));
        using var paint = new SKPaint
        {
            ColorFilter = SKColorFilter.CreateColorMatrix([brightness, 0, 0, 0, 0, 0, brightness, 0, 0, 0, 0, 0, brightness, 0, 0, 0, 0, 0, 1, 0]),
        };
        surface.Canvas.DrawImage(image, 0, 0, paint);
        return surface.Snapshot();
    }

    /// <summary>
    /// The objects the last frame blasted, on the page, each image loaded in the background the first time
    /// (from the object's home room, in that room's palette, as the cursor's).
    /// </summary>
    private List<FrameImage> BlastFrames()
    {
        var vm = Game.Vm;
        var blasts = vm.BlastObjects;
        if (blasts.Count == 0) return [];
        var list = new List<FrameImage>(blasts.Count);
        var page = GameState.PageOrigin;
        foreach (var b in blasts)
        {
            int room = vm.State.Objects.IsObject(b.Object) ? vm.State.Objects.Room(b.Object) : 0;
            if (ObjectImage(b.Object, room, b.Image) is not { } rgba) continue;
            HiResImage hiRes;
            lock (_cursors) hiRes = _objectHiRes.GetValueOrDefault((b.Object, b.Image));
            if (hiRes != null)
            {
                // A hi-res mod's picture of the object, over the game image's place and size.
                list.Add(new FrameImage(hiRes.Image, new GameRect(page.X + b.X, page.Y + b.Y, rgba.Width * b.ScaleX / 255.0, rgba.Height * b.ScaleY / 255.0), Smooth: true));
                continue;
            }
            list.Add(new FrameImage(SkiaImages.Of(rgba), new GameRect(page.X + b.X, page.Y + b.Y, rgba.Width * b.ScaleX / 255.0, rgba.Height * b.ScaleY / 255.0)));
        }
        return list;
    }

    /// <summary>A blasted object's image, loaded now (for a tool drawing one frame), or null.</summary>
    public static Core.Imaging.RgbaImage BlastImage(ScriptVm vm, BlastObject b)
    {
        int room = vm.State.Objects.IsObject(b.Object) ? vm.State.Objects.Room(b.Object) : 0;
        if (vm.Scripts.RoomBlock(room) is not { } lflf || !RoomModel.TryCreate(lflf, out var model)) return null;
        string name = RoomScripts.ObjectName(lflf, b.Object);
        return model.Objects.FirstOrDefault(o => o.Name == name) is { } ro
            ? RoomSceneBuilder.ObjectImageAsync(model, ro, Math.Max(0, b.Image - 1)).GetAwaiter().GetResult()
            : null;
    }

    private RoomModel RoomModelOf(int room)
    {
        if (_rooms.TryGetValue(room, out var model)) return model;
        if (Game.Scripts.RoomBlock(room) is { } lflf && RoomModel.TryCreate(lflf, out model)) return _rooms[room] = model;
        return _rooms[room] = null;
    }

    /// <summary>
    /// The cursor's image: image <i>frame</i> of the object the scripts named, from its room, or a hi-res mod's
    /// picture of it (drawn over the game image's size). It's held at the hotspot the scripts set, or at its centre
    /// while they've set none, in game pixels either way.
    /// </summary>
    private FrameImage? CursorFrame()
    {
        var game = Game;
        var vm = game.Vm;
        if (!(game.IsMouseCaptured || game.IsReplaying) || vm.CursorLevel <= 0) return null;
        var (obj, room, image) = vm.CursorImage;
        if (obj <= 0 || ObjectImage(obj, room, image) is not { } rgba) return null;
        var hotspot = vm.CursorHotspot is { X: 0, Y: 0 } ? new GamePoint(rgba.Width / 2.0, rgba.Height / 2.0) : new GamePoint(vm.CursorHotspot.X, vm.CursorHotspot.Y);
        var bounds = new GameRect(game.CursorPosition - hotspot, new GameSize(rgba.Width, rgba.Height));
        HiResImage hiRes;
        lock (_cursors) hiRes = _objectHiRes.GetValueOrDefault((obj, image));
        return hiRes != null ? new FrameImage(hiRes.Image, bounds, Smooth: true) : new FrameImage(SkiaImages.Of(rgba), bounds);
    }

    /// <summary>
    /// Image <paramref name="image"/> (from 1) of an object of <paramref name="room"/>, once loaded. The first ask
    /// loads all the object's images together, so an animated one (the inventory's gold tooth, states 3–6) has
    /// its next frame ready rather than missing for a frame while it loads.
    /// </summary>
    private RgbaImage ObjectImage(int obj, int room, int image)
    {
        lock (_cursors)
        {
            if (_cursors.TryGetValue((obj, image), out var rgba)) return rgba;
            if (_cursorsLoading.Add(obj)) CursorLoading = LoadCursor(obj, room, image);
            return null;
        }
    }

    private async Task LoadCursor(int obj, int room, int image)
    {
        var images = new Dictionary<int, RgbaImage>();
        var hiRes = new Dictionary<int, HiResImage>();
        try
        {
            string name = RoomScripts.ObjectName(Game.Root, obj);
            if (RoomModelOf(room) is { } model && model.Objects.FirstOrDefault(o => o.Name == name) is { } ro)
            {
                _hiResMods ??= HiResMods.Load(ModsOf);
                for (int i = 1; i <= Math.Max(ro.ImageCount, image); i++)
                {
                    bool has;
                    lock (_cursors) has = _cursors.ContainsKey((obj, i));
                    if (has) continue;
                    var rgba = images[i] = await RoomSceneBuilder.ObjectImageAsync(model, ro, i - 1);
                    // A hi-res mod's picture of the image, for the cursor and blasted objects.
                    if (rgba != null && _hiResMods.Object(model, ro, i - 1) is { } mod &&
                        await Task.Run(() => HiResImages.Get(mod.File)) is { } picture)
                        hiRes[i] = new HiResImage(picture, 0, 0, rgba.Width, rgba.Height);
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Game cursor {obj}: {ex.Message}"); }
        lock (_cursors)
        {
            if (!_cursors.ContainsKey((obj, image))) images.TryAdd(image, null); // asked for and not there: don't ask again
            foreach (var (i, rgba) in images) _cursors[(obj, i)] = rgba;
            foreach (var (i, picture) in hiRes) _objectHiRes[(obj, i)] = picture;
            _cursorsLoading.Remove(obj);
        }
        Changed?.Invoke();
    }
}
